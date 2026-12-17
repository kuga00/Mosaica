using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Hosting.Skia;

// Explicit CPU raster experiment. Caller owns frame/surface and must not use them concurrently.
// No borrowed images escape: gate covers retirement, the whole draw, and owner disposal.
internal sealed class TileLayerPresentationContext : IDisposable
{
    private readonly object _gate = new();
    private SkiaTileLayerImages _images;
    private SkiaTileSubregionImages? _subregions;
    private readonly SkiaTileRenderer _renderer;
    private int _retiredGenerations;
    private int _retiredTemporaries;
    internal const int MaxSubregionItems = 4096;
    private readonly TileSceneBudget _sceneBudget;
    private bool _active;
    private bool _disposed;
    private int _activeThreadId;
    private readonly SKColorType _colorType;
    private readonly long _maxRetainedPixelBytes;
    private long _admittedPresentations;
    private long _fallbackPresentations;
    private string? _lastRejection;
    internal string AdmissionDiagnosticForTesting
    {
        get { lock (_gate) return $"admitted={_admittedPresentations} fallback={_fallbackPresentations} lastRejection={_lastRejection ?? "none"}"; }
    }
    internal (long Admitted, long Fallback) PathCountsForTesting
    {
        get { lock (_gate) return (_admittedPresentations, _fallbackPresentations); }
    }
    internal Action? ContentionForTesting { get; set; }
    internal Action? BeforeRetirementForTesting { get; set; }
    internal Action? BeforeOwnerCreationForTesting { get; set; }
    internal SkiaTileRasterTestHooks? SubregionRasterHooksForTesting { get; set; }
    internal bool UsesSubregionsForTesting { get { lock (_gate) return _subregions is not null; } }
    internal (long Bytes, int Scenes) SceneProtectionForTesting => _sceneBudget.Used;

    // The caller holds the frame lifetime, checks content/identity and owns the
    // returned scene. Never wait behind raster generation or create pixels here.
    internal SkiaTileImageScene? TryAcquireCompleteScene(MultiSourceMapFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!Monitor.TryEnter(_gate)) return null;
        var activated = false;
        try
        {
            if (_disposed || _active || !frame.IsComplete || frame.Items.Count == 0) return null;
            _active = true;
            activated = true;
            Volatile.Write(ref _activeThreadId, Environment.CurrentManagedThreadId);
            var view = frame.Viewport;
            var camera = view.Camera;
            if (_colorType != SKColorType.Rgba8888 || !double.IsFinite(camera.Zoom)
                || camera.Zoom < 0 || camera.Zoom > 30
                || camera.BearingDegrees != 0 || camera.PaddingLogical != Insets.Zero) return null;
            var groups = frame.GetGeometryGroups(); // Pin/classification faults must propagate.
            SubregionPlan? plan;
            try { plan = PlanSubregions(frame, groups); }
            catch (ArgumentOutOfRangeException) { return null; }
            if (plan is not null)
                return _subregions is null ? null : TryAcquireSubregionScene(plan.Work, frame.Backgrounds);
            if (_subregions is not null || !TryLayouts(frame, out _)) return null;
            _images.SetRasterViewport(camera.Zoom, view.Metrics.DeviceScale);
            var projector = new ScreenProjector(view);
            foreach (var item in frame.Items)
            {
                var world = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0), new TileGeometryContext(item.Placement, 512));
                var point = projector.Project(new RenderInputPoint.World(world));
                if (!float.IsFinite((float)point.X) || !float.IsFinite((float)point.Y)) return null;
            }
            if (groups is not null) return _images.TryAcquireGroupScene(groups, _sceneBudget, frame.Backgrounds);
            return _images.TryAcquireScene(frame.Items.Select(item => new SkiaTileLayerLeasePresentationItem(
                item.Lease, item.Placement, item.DocumentLayerIndex)).ToArray(), _sceneBudget, frame.Backgrounds);
        }
        finally
        {
            if (activated) { Volatile.Write(ref _activeThreadId, 0); _active = false; }
            Monitor.Exit(_gate);
        }
    }

    private SkiaTileImageScene? TryAcquireSubregionScene(SubregionWork[] plan, IReadOnlyList<BackgroundPaint> backgrounds)
    {
        if (plan.Length == 0) return null;
        var acquired = new List<SkiaTileImageScene.SubregionItem>();
        try
        {
            foreach (var item in plan)
            {
                var reference = _subregions!.TryAcquireCached(item.Group.Lease, item.Group.Placement, item.Layers, item.Layout);
                if (reference is null) return null;
                try { acquired.Add(new(reference, item.Group.Placement, item.Layout)); }
                catch { reference.Dispose(); throw; }
            }
            var scene = SkiaTileImageScene.TryCreateSubregions(acquired, _sceneBudget, backgrounds);
            if (scene is not null) acquired.Clear(); // Successful factory alone consumes references.
            return scene;
        }
        finally { foreach (var item in acquired) item.Reference.Dispose(); }
    }

    internal TileLayerPresentationContext(SkiaTileRenderer renderer, SKColorType colorType,
        long maxRetainedPixelBytes = 64L * 1024 * 1024,
        long maxScenePixelBytes = 64L * 1024 * 1024)
    {
        _renderer = renderer;
        _images = SkiaTileLayerImages.CreateForSerializedAccess(renderer, colorType, _gate, maxRetainedPixelBytes);
        _colorType = colorType;
        _maxRetainedPixelBytes = maxRetainedPixelBytes;
        ArgumentOutOfRangeException.ThrowIfNegative(maxScenePixelBytes);
        _sceneBudget = new TileSceneBudget(maxScenePixelBytes);
    }

    // Must run before session state changes and without acquiring the session or context gate.
    internal void ThrowIfPresentationReentry()
    {
        if (Volatile.Read(ref _activeThreadId) == Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Session disposal cannot reenter its active presentation.");
    }

    internal bool TryPresent(MultiSourceMapFrame frame, SkiaRenderSurface surface, Func<bool>? isObsolete = null)
        => TryPresentCore(frame, surface, null, isObsolete);

    internal bool TryPresentSeparated(MultiSourceMapFrame frame, SkiaRenderSurface geometrySurface,
        SkiaRenderSurface labelSurface, Func<bool>? isObsolete)
        => TryPresentCore(frame, geometrySurface, labelSurface, isObsolete);

    private bool TryPresentCore(MultiSourceMapFrame frame, SkiaRenderSurface surface,
        SkiaRenderSurface? labelSurface, Func<bool>? isObsolete)
    {
        EnterGate();
        try
        {
            if (_active) throw new InvalidOperationException("Presentation cannot reenter this context.");
            if (_disposed) _lastRejection = "Disposed; inputs not evaluated";
            var eligible = false;
            if (!_disposed)
            {
                // Admission now inspects group leases too; protect callbacks just like drawing.
                _active = true;
                Volatile.Write(ref _activeThreadId, Environment.CurrentManagedThreadId);
                try { eligible = IsEligible(frame, surface); }
                finally { Volatile.Write(ref _activeThreadId, 0); _active = false; }
            }
            if (!eligible)
            {
                _fallbackPresentations++;
                return false;
            }
            _admittedPresentations++; // Admission only, not successful completion or a performance claim.
            Present(frame, surface, labelSurface, isObsolete);
            return true;
        }
        finally { Monitor.Exit(_gate); }
    }

    private bool IsEligible(MultiSourceMapFrame frame, SkiaRenderSurface surface)
    {
        var viewport = frame.Viewport;
        var camera = viewport.Camera;
        var size = viewport.Metrics.PhysicalSize;
        bool Reject(string reason, string? detail = null)
        {
            // Only managed frame inputs already evaluated above; never inspect canvas/pixels here.
            _lastRejection = FormattableString.Invariant($"{reason}; logical={viewport.Metrics.LogicalSize.Width:R}x{viewport.Metrics.LogicalSize.Height:R} physical={size.Width:R}x{size.Height:R} dpi={viewport.Metrics.DeviceScale:R} zoom={camera.Zoom:R} center=({camera.CenterWorld.X:R},{camera.CenterWorld.Y:R}); {detail ?? "later inputs not evaluated"}");
            return false;
        }
        if (frame.Items.Count == 0) return Reject("Empty");
        if (!double.IsFinite(camera.Zoom) || camera.Zoom < 0 || camera.Zoom > 30) return Reject("Zoom");
        if (camera.BearingDegrees != 0) return Reject("Bearing");
        if (camera.PaddingLogical != Insets.Zero) return Reject("Padding");
        // Classification may invoke lease callbacks and validate drawing data. Those faults
        // must propagate; only the pure layout/count calculation is a capacity rejection.
        var geometryGroups = frame.GetGeometryGroups();
        try
        {
            if (PlanSubregions(frame, geometryGroups) is null && !TryLayouts(frame, out var layoutRejection))
                return Reject(layoutRejection!);
        }
        catch (ArgumentOutOfRangeException) { return Reject("SubregionLayoutOrCount"); }
        if (surface.IsFaulted) return Reject("FaultedSurface");
        if (surface.OwnedSurface is not { } owned) return Reject("BorrowedSurface");
        if (surface.ViewportOriginPhysical != new PhysicalPoint(0, 0)) return Reject("SurfaceOrigin", surface.ViewportOriginPhysical.ToString());
        // Projection uses the exact extent; allocation and clip use CreateOwned's ceil extent.
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height)
            || size.Width <= 0 || size.Height <= 0
            || Math.Ceiling(size.Width) > int.MaxValue || Math.Ceiling(size.Height) > int.MaxValue)
            return Reject("PixelDimensions");
        var pixelWidth = Math.Max(1, checked((int)Math.Ceiling(size.Width)));
        var pixelHeight = Math.Max(1, checked((int)Math.Ceiling(size.Height)));
        if (surface.BackingSize != new SizeD(pixelWidth, pixelHeight)) return Reject("BackingSize", surface.BackingSize.ToString());
        if (surface.Canvas.TotalMatrix != SKMatrix.Identity) return Reject("Matrix");
        if (!surface.Canvas.IsClipRect) return Reject("NonRectangularClip");
        if (surface.Canvas.DeviceClipBounds != new SKRectI(0, 0, pixelWidth, pixelHeight)) return Reject("ClipBounds");
        using var pixels = owned.PeekPixels();
        if (pixels is null) return Reject("NoPixels");
        if (pixels.Info.ColorType != _colorType) return Reject("ColorType", pixels.Info.ColorType.ToString());
        if (pixels.Info.AlphaType != SKAlphaType.Premul) return Reject("AlphaType", pixels.Info.AlphaType.ToString());
        if (pixels.Info.ColorSpace is not null) return Reject("ColorSpace");
        var projector = new ScreenProjector(viewport);
        foreach (var item in frame.Items)
        {
            var world = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0), new TileGeometryContext(item.Placement, 512));
            var point = projector.Project(new RenderInputPoint.World(world));
            var x = (float)point.X; var y = (float)point.Y;
            if (!float.IsFinite(x) || !float.IsFinite(y))
                return Reject("TileOrigin", FormattableString.Invariant($"tile={item.Placement} double=({point.X:R},{point.Y:R}) float=({x:R},{y:R})"));
        }
        return true;
    }

    internal (int GeneratedImages, long RetainedBytes) DiagnosticsForTesting
    {
        get
        {
            lock (_gate) return (_retiredGenerations + (_subregions?.GeneratedImageCount ?? _images.GeneratedImageCount),
                _subregions?.RetainedPixelBytes ?? _images.RetainedPixelBytes);
        }
    }

    // UI diagnostics must never wait behind raster generation holding this gate.
    internal string? TryGetComparisonSummary()
    {
        if (!Monitor.TryEnter(_gate)) return null;
        try
        {
            return $"tiles=on totals: admitted={_admittedPresentations}/fallback={_fallbackPresentations} "
                + $"generated={DiagnosticsForTesting.GeneratedImages}/temporary={_retiredTemporaries + (_subregions is null ? _images.TemporaryImageCount : 0)} "
                + $"retained={DiagnosticsForTesting.RetainedBytes / 1048576.0:F1}MiB rejection={_lastRejection ?? "none"}";
        }
        finally { Monitor.Exit(_gate); }
    }

    internal void Present(MultiSourceMapFrame frame, SkiaRenderSurface surface,
        SkiaRenderSurface? labelSurface = null, Func<bool>? isObsolete = null)
    {
        EnterGate();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active) throw new InvalidOperationException("Presentation cannot reenter this context.");
            ArgumentNullException.ThrowIfNull(frame);
            ArgumentNullException.ThrowIfNull(surface);
            _active = true;
            Volatile.Write(ref _activeThreadId, Environment.CurrentManagedThreadId);
            try
            {
                var items = frame.Items.Select(item => new SkiaTileLayerLeasePresentationItem(
                    item.Lease, item.Placement, item.DocumentLayerIndex)).ToArray();
                var groups = frame.GetGeometryGroups();
                var subregionPlan = PlanSubregions(frame, groups);
                FrameRenderObsolescence.Check(isObsolete);
                SwitchOwner(subregionPlan is not null);
                if (subregionPlan is not null)
                {
                    frame.RenderWithSubregions(surface, labelSurface, isObsolete,
                        canvas => DrawSubregions(canvas, frame.Viewport, subregionPlan, isObsolete));
                    return;
                }
                _images.SetRasterViewport(frame.Viewport.Camera.Zoom, frame.Viewport.Metrics.DeviceScale);
                BeforeRetirementForTesting?.Invoke();
                FrameRenderObsolescence.Check(isObsolete);
                Action? checkCurrent = isObsolete is null ? null : () => FrameRenderObsolescence.Check(isObsolete);
                if (groups is null) _images.PrepareBoundedWorkingSet(items, checkCurrent, retainOffscreen: true);
                else _images.PrepareBoundedGroupWorkingSet(groups, checkCurrent, retainOffscreen: true);
                if (labelSurface is null) frame.RenderWithRetainedTilesForTesting(surface, _images, bounded: true, groups: groups, isObsolete: isObsolete);
                else frame.RenderSeparatedWithRetainedTiles(surface, labelSurface, _images, isObsolete, groups);
            }
            finally { Volatile.Write(ref _activeThreadId, 0); _active = false; }
        }
        finally { Monitor.Exit(_gate); }
    }

    public void Dispose()
    {
        EnterGate();
        try
        {
            if (_active) throw new InvalidOperationException("Disposal cannot reenter an active presentation.");
            if (_disposed) return;
            _disposed = true;
            if (_subregions is not null) _subregions.Dispose();
            else _images.Dispose();
        }
        finally { Monitor.Exit(_gate); }
    }

    private void EnterGate()
    {
        if (Monitor.TryEnter(_gate)) return;
        ContentionForTesting?.Invoke();
        Monitor.Enter(_gate);
    }

    private sealed record SubregionWork(SkiaTileGroupLeaseItem Group, int[] Layers, TileSubregionLayout Layout);
    private sealed record SubregionPlan(TileSubregionScreenGrid Grid, SubregionWork[] Work);

    private static SubregionPlan? PlanSubregions(MultiSourceMapFrame frame, SkiaTileGroupLeaseItem[]? groups)
    {
        if (groups is null || groups.Length == 0
            || groups.Any(group => frame.Viewport.Camera.Zoom < group.Placement.Tile.Z + 1)) return null;
        var work = new List<SubregionWork>();
        var grid = new TileSubregionScreenGrid(frame.Viewport);
        foreach (var group in groups)
        {
            var layouts = TileSubregionSelection.Select(frame.Viewport, group.Placement, MaxSubregionItems - work.Count, grid);
            var layers = Enumerable.Range(group.FirstLayer, checked(group.LastLayer - group.FirstLayer + 1)).ToArray();
            foreach (var layout in layouts) work.Add(new(group, layers, layout));
        }
        return new(grid, work.ToArray());
    }

    private void SwitchOwner(bool subregions)
    {
        if (subregions == (_subregions is not null)) return;
        BeforeOwnerCreationForTesting?.Invoke();
        if (subregions)
        {
            var next = SkiaTileSubregionImages.CreateForSerializedAccess(_renderer, _colorType, _gate, _maxRetainedPixelBytes);
            _retiredGenerations += _images.GeneratedImageCount;
            _retiredTemporaries += _images.TemporaryImageCount;
            _images.Dispose();
            _subregions = next;
        }
        else
        {
            var next = SkiaTileLayerImages.CreateForSerializedAccess(_renderer, _colorType, _gate, _maxRetainedPixelBytes);
            _retiredGenerations += _subregions!.GeneratedImageCount;
            _subregions.Dispose();
            _subregions = null;
            _images = next;
        }
    }

    private void DrawSubregions(SKCanvas canvas, ViewportSnapshot viewport, SubregionPlan plan, Func<bool>? isObsolete)
    {
        foreach (var item in plan.Work)
        {
            FrameRenderObsolescence.Check(isObsolete);
            using var reference = _subregions!.Acquire(item.Group.Lease, item.Group.Placement, item.Layers,
                item.Layout, SubregionRasterHooksForTesting);
            FrameRenderObsolescence.Check(isObsolete);
            SkiaTileSubregionPresentation.Draw(canvas, viewport,
                [new(reference.Image, item.Group.Placement, item.Layout)],
                () => FrameRenderObsolescence.Check(isObsolete), plan.Grid);
        }
    }

    private bool TryLayouts(MultiSourceMapFrame frame, out string? rejection)
    {
        rejection = null;
        foreach (var item in frame.Items)
        {
            TileRasterLayout layout;
            try { layout = new TileRasterLayout(frame.Viewport.Camera.Zoom, item.Placement.Tile.Z,
                frame.Viewport.Metrics.DeviceScale); }
            catch (ArgumentOutOfRangeException) { rejection = "RasterLayout"; return false; }
            if (layout.PixelBytes > _maxRetainedPixelBytes) { rejection = "Budget"; return false; }
        }
        return true;
    }
}
