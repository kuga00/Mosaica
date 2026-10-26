using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.Hosting.Skia;

// Explicit CPU raster experiment. Caller owns frame/surface and must not use them concurrently.
// No borrowed images escape: gate covers retirement, the whole draw, and owner disposal.
internal sealed class TileLayerPresentationContext : IDisposable
{
    private readonly object _gate = new();
    private readonly SkiaTileLayerImages _images;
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
    internal (long Bytes, int Scenes) SceneProtectionForTesting => _sceneBudget.Used;

    // The caller holds the frame lifetime, checks content/identity and owns the
    // returned scene. Never wait behind raster generation or create pixels here.
    internal SkiaTileImageScene? TryAcquireCompleteScene(MultiSourceMapFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!Monitor.TryEnter(_gate)) return null;
        try
        {
            if (_disposed || _active || !frame.IsComplete || frame.Items.Count == 0) return null;
            var view = frame.Viewport;
            var camera = view.Camera;
            if (_colorType != SKColorType.Rgba8888 || !double.IsFinite(camera.Zoom)
                || camera.Zoom < 0 || camera.Zoom > 30 || camera.Zoom != Math.Truncate(camera.Zoom)
                || camera.BearingDegrees != 0 || camera.PaddingLogical != Insets.Zero
                || !TryLayout(view, out _)) return null;
            _images.SetRasterScale(view.Metrics.DeviceScale);
            var projector = new ScreenProjector(view);
            foreach (var item in frame.Items)
            {
                if (item.Placement.Tile.Z != camera.Zoom) return null;
                var world = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0), new TileGeometryContext(item.Placement, 512));
                var point = projector.Project(new RenderInputPoint.World(world));
                if (!float.IsFinite((float)point.X) || !float.IsFinite((float)point.Y)) return null;
            }
            var groups = frame.GetGeometryGroups();
            if (groups is not null) return _images.TryAcquireGroupScene(groups, _sceneBudget);
            return _images.TryAcquireScene(frame.Items.Select(item => new SkiaTileLayerLeasePresentationItem(
                item.Lease, item.Placement, item.DocumentLayerIndex)).ToArray(), _sceneBudget);
        }
        finally { Monitor.Exit(_gate); }
    }

    internal TileLayerPresentationContext(SkiaTileRenderer renderer, SKColorType colorType,
        long maxRetainedPixelBytes = 64L * 1024 * 1024,
        long maxScenePixelBytes = 64L * 1024 * 1024)
    {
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

    internal bool TryPresent(MultiSourceMapFrame frame, SkiaRenderSurface surface)
        => TryPresentCore(frame, surface, null, null);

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
            if (_disposed || !IsEligible(frame, surface))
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
        if (!double.IsFinite(camera.Zoom) || camera.Zoom < 0 || camera.Zoom > 30
            || camera.Zoom != Math.Truncate(camera.Zoom)) return Reject("Zoom");
        if (!TryLayout(viewport, out var layout)) return Reject("RasterLayout");
        if (_maxRetainedPixelBytes < layout.PixelBytes) return Reject("Budget");
        if (camera.BearingDegrees != 0) return Reject("Bearing");
        if (camera.PaddingLogical != Insets.Zero) return Reject("Padding");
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
            if (item.Placement.Tile.Z != camera.Zoom) return Reject("TileZoom", item.Placement.ToString());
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
        get { lock (_gate) return (_images.GeneratedImageCount, _images.RetainedPixelBytes); }
    }

    // UI diagnostics must never wait behind raster generation holding this gate.
    internal string? TryGetComparisonSummary()
    {
        if (!Monitor.TryEnter(_gate)) return null;
        try
        {
            return $"tiles=on 累積:採用={_admittedPresentations}/fallback={_fallbackPresentations} "
                + $"生成={_images.GeneratedImageCount}/一時={_images.TemporaryImageCount} "
                + $"保持={_images.RetainedPixelBytes / 1048576.0:F1}MiB 拒否={_lastRejection ?? "none"}";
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
                _images.SetRasterScale(frame.Viewport.Metrics.DeviceScale);
                FrameRenderObsolescence.Check(isObsolete);
                BeforeRetirementForTesting?.Invoke();
                FrameRenderObsolescence.Check(isObsolete);
                Action? checkCurrent = isObsolete is null ? null : () => FrameRenderObsolescence.Check(isObsolete);
                if (groups is null) _images.PrepareBoundedWorkingSet(items, checkCurrent, retainOffscreen: true);
                else _images.PrepareBoundedGroupWorkingSet(groups, checkCurrent, retainOffscreen: true);
                if (labelSurface is null) frame.RenderWithRetainedTilesForTesting(surface, _images, bounded: true, groups: groups);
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
            _images.Dispose();
        }
        finally { Monitor.Exit(_gate); }
    }

    private void EnterGate()
    {
        if (Monitor.TryEnter(_gate)) return;
        ContentionForTesting?.Invoke();
        Monitor.Enter(_gate);
    }

    private static bool TryLayout(ViewportSnapshot view, out TileRasterLayout layout)
    {
        layout = default;
        var z = view.Camera.Zoom;
        if (!double.IsFinite(z) || z < 0 || z > 30 || z != Math.Truncate(z)) return false;
        try { layout = new TileRasterLayout(z, (int)z, view.Metrics.DeviceScale); return true; }
        catch (ArgumentOutOfRangeException) { return false; }
    }
}
