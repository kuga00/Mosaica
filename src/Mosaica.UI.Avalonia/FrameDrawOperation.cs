using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia;

/// <summary>A draw item for one placement. The item references, but does not own, its lease.</summary>
internal readonly record struct FrameDrawItem(
    TilePlacement Placement,
    PreparedTileLease<SkiaPreparedTile> Lease);

/// <summary>Maps the whole captured raster into logical display coordinates.</summary>
internal readonly record struct RetainedImageTransform(Rect Destination, double TargetZoom)
{
    internal static bool TryCreate(
        ViewportSnapshot source, ViewportSnapshot target, out RetainedImageTransform transform,
        bool allowExtendedZoom = false)
    {
        transform = default;
        var scale = Math.Pow(2, target.Camera.Zoom - source.Camera.Zoom);
        if (!double.IsFinite(scale) || scale <= 0 || !allowExtendedZoom && (scale < 0.5 || scale > 2)
            || source.Camera.BearingDegrees != target.Camera.BearingDegrees
            || source.Metrics.DeviceScale != target.Metrics.DeviceScale)
            return false;

        // Project the same world anchor in both viewports. This accounts for
        // buffered margins and padding without treating either as a DPI scale.
        var center = source.Camera.CenterWorld;
        var worldWidth = 2 * WebMercator.WorldExtentMeters;
        var turns = Math.Round((target.Camera.CenterWorld.X - center.X) / worldWidth);
        var original = new ScreenProjector(source).Project(new RenderInputPoint.World(center));
        var moved = new ScreenProjector(target).Project(new RenderInputPoint.World(
            new WorldXY(center.X + turns * worldWidth, center.Y)));
        var destination = new Rect(
            moved.X - scale * original.X, moved.Y - scale * original.Y,
            scale * source.Metrics.LogicalSize.Width,
            scale * source.Metrics.LogicalSize.Height);
        if (!double.IsFinite(destination.X) || !double.IsFinite(destination.Y)
            || !double.IsFinite(destination.Width) || !double.IsFinite(destination.Height)
            || destination.Width <= 0 || destination.Height <= 0)
            return false;
        transform = new RetainedImageTransform(destination, target.Camera.Zoom);
        return true;
    }

    internal bool Intersects(Size visible) => Destination.Right > 0 && Destination.Bottom > 0
        && Destination.X < visible.Width && Destination.Y < visible.Height;
}

/// <summary>
/// Lifetime shared by the accepted-frame owner and every compositor
/// presentation operation.  The owner and presentation references are
/// deliberately distinct: retiring the accepted owner cannot dispose the
/// frame while an operation that has already crossed <c>context.Custom</c>
/// is still waiting for Render (or is being disposed before Render).
/// </summary>
internal sealed class AcceptedFrameLifetime
{
    internal MapLoadDrawTicket? LoadTicket { get; set; }
    private readonly object _gate = new();
    private readonly object _renderGate = new();
    private MultiSourceMapFrame? _frame;
    private SKImage? _bufferedImage;
    private bool _bufferedGenerationAborted;
    private SKImage? _labelImage;
    private readonly RetainedImageBudget? _imageBudget;
    private readonly bool _isSeparated;
    private RetainedImageBudget.Reservation? _imageReservation;
    private bool _separatedGenerationStarted;
    private bool _preferCleanupFault;
    private int _referenceCount = 1;
    private bool _ownerReferenceCreated;
    private bool _ownerReferenceReleased;
    private int _baseDisposeCount;

    internal AcceptedFrameLifetime(MultiSourceMapFrame frame) =>
        _frame = frame ?? throw new ArgumentNullException(nameof(frame));

    internal AcceptedFrameLifetime(MultiSourceMapFrame frame, RetainedImageBudget budget,
        RetainedImageBudget.Reservation reservation, bool separated = true) : this(frame)
    {
        _imageBudget = budget;
        _imageReservation = reservation;
        _isSeparated = separated;
    }

    internal bool IsSeparated => _isSeparated;
    internal bool IsWorkerImage => _imageBudget is not null;
    internal RetainedImageBudget.Reservation? ImageReservation => _imageReservation;

    internal void GenerateSingleImage(Func<bool> isObsolete)
    {
        lock (_renderGate)
        {
            if (IsSeparated || _imageBudget is null || _separatedGenerationStarted)
                throw new InvalidOperationException("Single generation is a single attempt.");
            _separatedGenerationStarted = true;
            _preferCleanupFault = true;
            SKImage? image = null;
            try
            {
                FrameRenderObsolescence.Check(isObsolete);
                using (var surface = SkiaRenderSurface.CreateOwned(Frame.Viewport.Metrics))
                {
                    FrameRenderObsolescence.Check(isObsolete);
                    Frame.Render(surface, isObsolete);
                    surface.Canvas.Flush();
                    image = surface.OwnedSurface!.Snapshot();
                }
                FrameRenderObsolescence.Check(isObsolete);
                _imageReservation!.ReduceTo(checked((long)image.Width * image.Height));
                _bufferedImage = image;
                image = null;
            }
            finally { image?.Dispose(); }
        }
    }
    // Cheap readiness hint only. The caller must still acquire a presentation
    // reference and use TryGetReadyImages before borrowing any pixels.
    internal bool HasReadyImages => Volatile.Read(ref _bufferedImage) is not null
        && (!IsSeparated || Volatile.Read(ref _labelImage) is not null);
    // Borrowed resources, for instance-local boundary tests only. Callbacks
    // must not dispose them; normal generation has no callback installed.
    internal Action<SkiaRenderSurface, SkiaRenderSurface>? BeforeSeparatedSnapshotsForTesting { get; set; }
    internal Action<SKImage>? AfterGeometrySnapshotForTesting { get; set; }
    internal Action<string>? AfterSeparatedCleanupForTesting { get; set; }

    internal RetainedImageBudget.Reservation? ReservePanCapture(long pixels) =>
        _imageBudget is null ? null : _imageBudget.TryReserveForPresentation(checked(2 * pixels))
            ?? throw new InvalidOperationException("Separated pan capture capacity is unavailable.");

    // Called once by a worker which owns an accepted-frame reference. Nothing
    // is published until both snapshots exist and their surfaces are disposed.
    internal void GenerateSeparatedImages()
    {
        // Keep the original no-probe execution and exception contract unchanged.
        lock (_renderGate)
        {
            if (!IsSeparated || _separatedGenerationStarted)
                throw new InvalidOperationException("Separated generation is a single attempt.");
            _separatedGenerationStarted = true;
            SKImage? geometry = null;
            SKImage? labels = null;
            try
            {
                var metrics = Frame.Viewport.Metrics;
                using (var geometrySurface = SkiaRenderSurface.CreateOwned(metrics))
                using (var labelSurface = SkiaRenderSurface.CreateOwned(metrics))
                {
                    geometrySurface.Canvas.Clear(SKColors.Transparent);
                    labelSurface.Canvas.Clear(SKColors.Transparent);
                    Frame.RenderSeparated(geometrySurface, labelSurface);
                    BeforeSeparatedSnapshotsForTesting?.Invoke(geometrySurface, labelSurface);
                    geometrySurface.Canvas.Flush();
                    labelSurface.Canvas.Flush();
                    geometry = geometrySurface.OwnedSurface!.Snapshot();
                    AfterGeometrySnapshotForTesting?.Invoke(geometry);
                    labels = labelSurface.OwnedSurface!.Snapshot();
                }
                _imageReservation!.ReduceTo(checked(2L * geometry.Width * geometry.Height));
                _bufferedImage = geometry;
                _labelImage = labels;
                geometry = null;
                labels = null;
            }
            finally
            {
                try { geometry?.Dispose(); }
                finally { labels?.Dispose(); }
            }
        }
    }

    internal void GenerateSeparatedImages(Func<bool>? isObsolete)
    {
        if (isObsolete is null) { GenerateSeparatedImages(); return; }
        lock (_renderGate)
        {
            if (!IsSeparated || _separatedGenerationStarted)
                throw new InvalidOperationException("Separated generation is a single attempt.");
            _separatedGenerationStarted = true;
            _preferCleanupFault = isObsolete is not null;
            SKImage? geometry = null;
            SKImage? labels = null;
            SkiaRenderSurface? geometrySurface = null;
            SkiaRenderSurface? labelSurface = null;
            ExceptionDispatchInfo? failure = null;
            try
            {
                FrameRenderObsolescence.Check(isObsolete);
                var metrics = Frame.Viewport.Metrics;
                geometrySurface = SkiaRenderSurface.CreateOwned(metrics);
                labelSurface = SkiaRenderSurface.CreateOwned(metrics);
                geometrySurface.Canvas.Clear(SKColors.Transparent);
                labelSurface.Canvas.Clear(SKColors.Transparent);
                FrameRenderObsolescence.Check(isObsolete);
                Frame.RenderSeparated(geometrySurface, labelSurface, isObsolete);
                BeforeSeparatedSnapshotsForTesting?.Invoke(geometrySurface, labelSurface);
                FrameRenderObsolescence.Check(isObsolete);
                geometrySurface.Canvas.Flush();
                labelSurface.Canvas.Flush();
                geometry = geometrySurface.OwnedSurface!.Snapshot();
                AfterGeometrySnapshotForTesting?.Invoke(geometry);
                FrameRenderObsolescence.Check(isObsolete);
                labels = labelSurface.OwnedSurface!.Snapshot();
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally
            {
                FrameRenderObsolescence.Cleanup(ref failure, () =>
                {
                    labelSurface?.Dispose();
                    AfterSeparatedCleanupForTesting?.Invoke("label-surface");
                });
                FrameRenderObsolescence.Cleanup(ref failure, () =>
                {
                    geometrySurface?.Dispose();
                    AfterSeparatedCleanupForTesting?.Invoke("geometry-surface");
                });
            }
            try
            {
                failure?.Throw();
                FrameRenderObsolescence.Check(isObsolete);
                _imageReservation!.ReduceTo(checked(2L * geometry!.Width * geometry.Height));
                _bufferedImage = geometry;
                _labelImage = labels;
                geometry = null;
                labels = null;
            }
            catch (Exception error) { FrameRenderObsolescence.Capture(ref failure, error, true); }
            finally
            {
                FrameRenderObsolescence.Cleanup(ref failure, () =>
                {
                    if (geometry is null) return;
                    geometry.Dispose();
                    AfterSeparatedCleanupForTesting?.Invoke("geometry-image");
                });
                FrameRenderObsolescence.Cleanup(ref failure, () =>
                {
                    if (labels is null) return;
                    labels.Dispose();
                    AfterSeparatedCleanupForTesting?.Invoke("label-image");
                });
            }
            failure?.Throw();
        }
    }

    internal MultiSourceMapFrame Frame
    {
        get
        {
            lock (_gate)
            {
                return _frame ?? throw new ObjectDisposedException(nameof(AcceptedFrameLifetime));
            }
        }
    }

    internal int ReferenceCountForTesting
    {
        get { lock (_gate) return _referenceCount; }
    }

    internal bool IsRetiredForTesting
    {
        get { lock (_gate) return _ownerReferenceReleased; }
    }

    internal bool IsFrameDisposedForTesting
    {
        get { lock (_gate) return _frame is null; }
    }

    internal int BaseDisposeCountForTesting => Volatile.Read(ref _baseDisposeCount);

    internal AcceptedFrameReference AcquireOwnerReference()
    {
        lock (_gate)
        {
            if (_frame is null || _ownerReferenceReleased || _ownerReferenceCreated)
                throw new InvalidOperationException("The accepted-frame owner reference is unavailable.");
            _ownerReferenceCreated = true;
            return new AcceptedFrameReference(this, isOwner: true);
        }
    }

    internal AcceptedFrameReference? TryAcquirePresentationReference()
    {
        lock (_gate)
        {
            if (_frame is null || _ownerReferenceReleased) return null;
            checked { _referenceCount++; }
            return new AcceptedFrameReference(this, isOwner: false);
        }
    }

    internal void Render(SkiaRenderSurface surface)
    {
        lock (_renderGate)
        {
            if (IsSeparated)
                throw new InvalidOperationException("Separated frames must display their prepared images.");
            Frame.Render(surface);
        }
    }

    internal SKImage GetBufferedImage() => GetBufferedImage(null);

    internal SKImage GetBufferedImage(Func<bool>? isObsolete)
    {
        lock (_renderGate)
        {
            if (_bufferedGenerationAborted) throw new ObsoleteFrameRenderException();
            if (IsSeparated)
                throw new InvalidOperationException("Separated frames cannot generate a single raster.");
            if (_bufferedImage is not null) return _bufferedImage;
            if (_imageBudget is not null)
                throw new InvalidOperationException("Worker single image is not ready.");
            if (isObsolete is null)
            {
                using var direct = SkiaRenderSurface.CreateOwned(Frame.Viewport.Metrics);
                Frame.Render(direct);
                direct.Canvas.Flush();
                return _bufferedImage = direct.OwnedSurface!.Snapshot();
            }
            SKImage? image = null;
            ExceptionDispatchInfo? failure = null;
            SkiaRenderSurface? surface = null;
            try
            {
                FrameRenderObsolescence.Check(isObsolete);
                surface = SkiaRenderSurface.CreateOwned(Frame.Viewport.Metrics);
                FrameRenderObsolescence.Check(isObsolete);
                Frame.Render(surface, isObsolete);
                surface.Canvas.Flush();
                image = surface.OwnedSurface!.Snapshot();
                FrameRenderObsolescence.Check(isObsolete);
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally
            {
                if (surface is not null) FrameRenderObsolescence.Cleanup(ref failure, surface.Dispose, isObsolete is not null);
            }
            if (failure is not null)
            {
                if (isObsolete is not null) _bufferedGenerationAborted = true;
                if (image is not null) FrameRenderObsolescence.Cleanup(ref failure, image.Dispose, isObsolete is not null);
                failure!.Throw();
            }
            return _bufferedImage = image!;
        }
    }

    // Caller must keep an AcceptedFrameReference alive while using the returned image.
    // Never wait for generation and never initiate it from the input/retained-image path.
    internal bool TryGetAlreadyBufferedImage(out SKImage? image)
    {
        image = null;
        if (!Monitor.TryEnter(_renderGate, 0)) return false;
        try { image = IsSeparated ? null : _bufferedImage; return image is not null; }
        finally { Monitor.Exit(_renderGate); }
    }

    internal bool TryGetReadyImages(out SKImage? geometry, out SKImage? labels)
    {
        geometry = labels = null;
        if (!Monitor.TryEnter(_renderGate, 0)) return false;
        try
        {
            if (_bufferedImage is null || IsSeparated && _labelImage is null) return false;
            geometry = _bufferedImage;
            labels = _labelImage;
            return true;
        }
        finally { Monitor.Exit(_renderGate); }
    }

    internal void DrawBuffered(SKCanvas canvas, SKRect source, SKRect destination)
    {
        lock (_renderGate)
        {
            if (!IsSeparated) canvas.DrawImage(GetBufferedImage(), source, destination);
            else
            {
                if (_bufferedImage is null || _labelImage is null)
                    throw new InvalidOperationException("Separated images are not ready.");
                canvas.DrawImage(_bufferedImage, source, destination);
                canvas.DrawImage(_labelImage, source, destination);
            }
        }
    }

    internal void ReleaseOwnerReference() => Release(isOwner: true);

    internal void ReleasePresentationReference() => Release(isOwner: false);

    private void Release(bool isOwner)
    {
        MultiSourceMapFrame? frameToDispose = null;
        SKImage? imageToDispose = null;
        SKImage? labelsToDispose = null;
        RetainedImageBudget.Reservation? reservation = null;
        lock (_gate)
        {
            if (isOwner)
            {
                if (_ownerReferenceReleased) return;
                _ownerReferenceReleased = true;
            }

            if (_referenceCount <= 0) return;
            _referenceCount--;
            if (_referenceCount == 0)
            {
                frameToDispose = _frame;
                _frame = null;
                imageToDispose = _bufferedImage;
                _bufferedImage = null;
                labelsToDispose = _labelImage;
                _labelImage = null;
                reservation = _imageReservation;
                _imageReservation = null;
                Interlocked.Increment(ref _baseDisposeCount);
            }
        }

        // Never invoke user/hosting cleanup while holding the holder gate.
        if (_preferCleanupFault)
        {
            ExceptionDispatchInfo? failure = null;
            FrameRenderObsolescence.Cleanup(ref failure, () => frameToDispose?.Dispose());
            FrameRenderObsolescence.Cleanup(ref failure, () => imageToDispose?.Dispose());
            FrameRenderObsolescence.Cleanup(ref failure, () => labelsToDispose?.Dispose());
            FrameRenderObsolescence.Cleanup(ref failure, () => reservation?.Dispose());
            failure?.Throw();
            return;
        }
        try { frameToDispose?.Dispose(); }
        finally
        {
            try { imageToDispose?.Dispose(); }
            finally
            {
                try { labelsToDispose?.Dispose(); }
                finally { reservation?.Dispose(); }
            }
        }
    }
}

/// <summary>One idempotent owner or presentation reference to an accepted frame.</summary>
internal sealed class AcceptedFrameReference : IDisposable
{
    private AcceptedFrameLifetime? _lifetime;
    private readonly bool _isOwner;
    private int _disposeCount;

    internal AcceptedFrameReference(AcceptedFrameLifetime lifetime, bool isOwner)
    {
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _isOwner = isOwner;
    }

    internal MultiSourceMapFrame Frame =>
        (_lifetime ?? throw new ObjectDisposedException(nameof(AcceptedFrameReference))).Frame;

    internal void Render(SkiaRenderSurface surface) =>
        (_lifetime ?? throw new ObjectDisposedException(nameof(AcceptedFrameReference))).Render(surface);

    internal SKImage GetBufferedImage() =>
        (_lifetime ?? throw new ObjectDisposedException(nameof(AcceptedFrameReference))).GetBufferedImage();

    internal SKImage GetBufferedImage(Func<bool>? isObsolete) =>
        (_lifetime ?? throw new ObjectDisposedException(nameof(AcceptedFrameReference))).GetBufferedImage(isObsolete);

    internal bool TryGetAlreadyBufferedImage(out SKImage? image) =>
        (_lifetime ?? throw new ObjectDisposedException(nameof(AcceptedFrameReference))).TryGetAlreadyBufferedImage(out image);

    internal bool TryGetReadyImages(out SKImage? geometry, out SKImage? labels) =>
        (_lifetime ?? throw new ObjectDisposedException(nameof(AcceptedFrameReference))).TryGetReadyImages(out geometry, out labels);

    internal bool IsSeparated => (_lifetime ?? throw new ObjectDisposedException(nameof(AcceptedFrameReference))).IsSeparated;
    internal bool IsWorkerImage => (_lifetime ?? throw new ObjectDisposedException(nameof(AcceptedFrameReference))).IsWorkerImage;

    internal RetainedImageBudget.Reservation? ReservePanCapture(long pixels) =>
        (_lifetime ?? throw new ObjectDisposedException(nameof(AcceptedFrameReference))).ReservePanCapture(pixels);

    internal void DrawBuffered(SKCanvas canvas, SKRect source, SKRect destination) =>
        (_lifetime ?? throw new ObjectDisposedException(nameof(AcceptedFrameReference))).DrawBuffered(canvas, source, destination);

    internal AcceptedFrameLifetime Lifetime =>
        _lifetime ?? throw new ObjectDisposedException(nameof(AcceptedFrameReference));
    internal AcceptedFrameLifetime LifetimeForTesting => Lifetime;

    internal bool IsOwnerForTesting => _isOwner;
    internal int DisposeCountForTesting => Volatile.Read(ref _disposeCount);

    public void Dispose()
    {
        var lifetime = Interlocked.Exchange(ref _lifetime, null);
        if (lifetime is null) return;
        Interlocked.Increment(ref _disposeCount);
        if (_isOwner) lifetime.ReleaseOwnerReference();
        else lifetime.ReleasePresentationReference();
    }
}

/// <summary>
/// Immutable Avalonia custom operation. It owns one lease per canonical TileId
/// and serializes Render and Dispose so Avalonia may call either concurrently.
/// </summary>
internal sealed class FrameDrawOperation : ICustomDrawOperation
{
    private readonly object _gate = new();
    private readonly ViewportSnapshot _viewport;
    private readonly FrameDrawItem[] _items;
    private readonly AvaloniaLabelFramePass? _labelPass;
    private readonly LabelFrameItem<SkiaPreparedTile>[]? _labelItems;
    private readonly PreparedTileLease<SkiaPreparedTile>[] _leases;
    private readonly SkiaTileRenderer _renderer;
    private readonly MapFrame? _mapFrame;
    private readonly AcceptedFrameReference? _acceptedFrameReference;
    private readonly SizeD? _acceptedVisibleSize;
    private readonly SKImage? _readyImage;
    private readonly SKImage? _readyLabels;
    private readonly RetainedImageTransform? _imageTransform;
    private readonly PanPreviewDisplayEligibility? _imageEligibility;
    private Action? _imageDrawSucceeded;
    internal Action? FinalInertiaFrameDrawn { get; set; }
    internal MapLoadDrawTicket? LoadTicket { get; set; }
    internal Action? BeforeReadyLabelsDrawForTesting { get; set; }
    private readonly SizeD _backingSize;
    private readonly PhysicalPoint _viewportOriginPhysical;
    private bool _disposed;
    private readonly LabelPathDiagnosticCollector? _labelPathDiagnostics = null;
    private readonly HostingFrameId? _hostingFrame = null;
    private readonly R0SubmissionCapture? _requestCorrelation;
    private readonly UiRenderAttemptId? _renderAttempt;
    private readonly LabelPathUiScope? _uiScope;
    private readonly FrameTraceContext? _traceContext = null;
    private readonly Action<FrameTraceRecord>? _trace = null;
    private int _executionStarted;
    private int _disposeCount;

    public FrameDrawOperation(
        ViewportSnapshot viewport,
        IEnumerable<FrameDrawItem> items,
        IEnumerable<PreparedTileLease<SkiaPreparedTile>> leases)
        : this(
            viewport,
            items,
            leases,
            new SkiaTileRenderer(),
            new SizeD(
                Math.Max(1.0, viewport.Metrics.PhysicalSize.Width),
                Math.Max(1.0, viewport.Metrics.PhysicalSize.Height)),
            new PhysicalPoint(0, 0),
            labelPass: null)
    {
    }

    internal FrameDrawOperation(
        ViewportSnapshot viewport,
        IEnumerable<FrameDrawItem> items,
        IEnumerable<PreparedTileLease<SkiaPreparedTile>> leases,
        SkiaTileRenderer renderer,
        SizeD backingSize,
        PhysicalPoint viewportOriginPhysical,
        AvaloniaLabelFramePass? labelPass = null)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(leases);
        ArgumentNullException.ThrowIfNull(renderer);
        _viewport = viewport;
        _items = items.ToArray();
        _labelPass = labelPass;
        _labelItems = labelPass is null
            ? null
            : _items
                .Select(static item => new LabelFrameItem<SkiaPreparedTile>(item.Placement, item.Lease))
                .ToArray();
        var uniqueLeases = new List<PreparedTileLease<SkiaPreparedTile>>();
        var seenLeases = new HashSet<PreparedTileLease<SkiaPreparedTile>>(ReferenceEqualityComparer.Instance);
        foreach (var lease in leases)
        {
            if (seenLeases.Add(lease))
            {
                uniqueLeases.Add(lease);
            }
        }

        _leases = uniqueLeases.ToArray();
        _renderer = renderer;
        _acceptedFrameReference = null;
        _backingSize = backingSize;
        _viewportOriginPhysical = viewportOriginPhysical;
        Bounds = new Rect(
            0,
            0,
            viewport.Metrics.LogicalSize.Width,
            viewport.Metrics.LogicalSize.Height);
    }

    /// <summary>
    /// Hosting-backed adapter path.  The frame is already fully resolved;
    /// Avalonia only borrows its canvas and delegates rendering.
    /// </summary>
    internal FrameDrawOperation(
        MapFrame frame,
        UiRenderAttemptId? renderAttempt = null,
        LabelPathUiScope? uiScope = null)
    {
        _mapFrame = frame ?? throw new ArgumentNullException(nameof(frame));
        _acceptedFrameReference = null;
        _viewport = frame.Viewport;
        _items = Array.Empty<FrameDrawItem>();
        _labelPass = null;
        _labelItems = null;
        _leases = Array.Empty<PreparedTileLease<SkiaPreparedTile>>();
        _renderer = new SkiaTileRenderer();
        _backingSize = new SizeD(
            Math.Max(1.0, frame.Viewport.Metrics.PhysicalSize.Width),
            Math.Max(1.0, frame.Viewport.Metrics.PhysicalSize.Height));
        _viewportOriginPhysical = new PhysicalPoint(0, 0);
        _hostingFrame = frame.HostingFrame;
        _requestCorrelation = frame.RequestCorrelationForTesting;
        _labelPathDiagnostics = frame.LabelPathDiagnostics;
        _renderAttempt = renderAttempt;
        _uiScope = uiScope;
        Bounds = new Rect(
            0,
            0,
            frame.Viewport.Metrics.LogicalSize.Width,
            frame.Viewport.Metrics.LogicalSize.Height);
    }

    internal FrameDrawOperation(MultiSourceMapFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var lifetime = new AcceptedFrameLifetime(frame);
        _acceptedFrameReference = lifetime.AcquireOwnerReference();
        _viewport = frame.Viewport;
        _hostingFrame = frame.HostingFrame;
        _requestCorrelation = frame.RequestCorrelationForTesting;
        _items = Array.Empty<FrameDrawItem>();
        _labelPass = null;
        _labelItems = null;
        _leases = Array.Empty<PreparedTileLease<SkiaPreparedTile>>();
        _renderer = new SkiaTileRenderer();
        _backingSize = new SizeD(
            Math.Max(1.0, frame.Viewport.Metrics.PhysicalSize.Width),
            Math.Max(1.0, frame.Viewport.Metrics.PhysicalSize.Height));
        _viewportOriginPhysical = new PhysicalPoint(0, 0);
        Bounds = new Rect(0, 0, frame.Viewport.Metrics.LogicalSize.Width, frame.Viewport.Metrics.LogicalSize.Height);
    }

    internal FrameDrawOperation(
        AcceptedFrameReference frameReference,
        SizeD? visibleSize = null,
        FrameTraceContext? traceContext = null,
        Action<FrameTraceRecord>? trace = null,
        SKImage? readyImage = null,
        RetainedImageTransform? imageTransform = null,
        PanPreviewDisplayEligibility? imageEligibility = null,
        SKImage? readyLabels = null,
        bool showReadyLabels = true,
        Action? imageDrawSucceeded = null)
    {
        _acceptedFrameReference = frameReference ?? throw new ArgumentNullException(nameof(frameReference));
        if ((readyImage is not null || imageTransform is not null || imageEligibility is not null)
            && (readyImage is null || imageTransform is null || imageEligibility is null || visibleSize is null))
            throw new ArgumentException("Retained image presentation requires pixels, transform, eligibility and visible size.");
        _readyImage = readyImage;
        // The reference still pins both planes even when labels are omitted.
        _readyLabels = showReadyLabels ? readyLabels : null;
        _imageTransform = imageTransform;
        _imageEligibility = imageEligibility;
        _imageDrawSucceeded = imageDrawSucceeded;
        _acceptedVisibleSize = visibleSize;
        _traceContext = traceContext;
        _trace = trace;
        var frame = frameReference.Frame;
        _viewport = frame.Viewport;
        _hostingFrame = frame.HostingFrame;
        _requestCorrelation = frame.RequestCorrelationForTesting;
        _items = Array.Empty<FrameDrawItem>();
        _labelPass = null;
        _labelItems = null;
        _leases = Array.Empty<PreparedTileLease<SkiaPreparedTile>>();
        _renderer = new SkiaTileRenderer();
        _backingSize = new SizeD(
            Math.Max(1.0, frame.Viewport.Metrics.PhysicalSize.Width),
            Math.Max(1.0, frame.Viewport.Metrics.PhysicalSize.Height));
        _viewportOriginPhysical = new PhysicalPoint(0, 0);
        Bounds = imageTransform is not null && visibleSize is { } visible
            ? new Rect(0, 0, visible.Width, visible.Height)
            : new Rect(0, 0, frame.Viewport.Metrics.LogicalSize.Width, frame.Viewport.Metrics.LogicalSize.Height);
    }

    public Rect Bounds { get; }

    internal IReadOnlyList<FrameDrawItem> ItemsForTesting => _items;
    internal AvaloniaLabelFramePass? LabelPassForTesting => _labelPass;
    internal IReadOnlyList<LabelFrameItem<SkiaPreparedTile>>? LabelItemsForTesting => _labelItems;
    internal IReadOnlyList<PreparedTileLease<SkiaPreparedTile>> LeasesForTesting => _leases;
    internal bool UsesHostingMapFrameForTesting => _mapFrame is not null;
    internal int DisposeCountForTesting => Volatile.Read(ref _disposeCount);
    internal bool ExecutionStartedForTesting => Volatile.Read(ref _executionStarted) != 0;
    internal AcceptedFrameReference? AcceptedFrameReferenceForTesting => _acceptedFrameReference;
    internal RetainedImageTransform? ImageTransformForTesting => _imageTransform;
    internal AcceptedFrameLifetime? AcceptedFrameLifetimeForTesting =>
        _acceptedFrameReference?.LifetimeForTesting;
    internal HostingFrameId? HostingFrameForTesting => _hostingFrame;

    internal bool TryWriteAdapterAccepted()
    {
        if (_requestCorrelation is not { } correlation
            || _hostingFrame is not { } hostingFrame)
            return false;

        return R0InternalEvent.TryWriteIfEnabled(
            correlation.EventQueue,
            R0InternalEventKind.AdapterAccepted,
            correlation.RequestKey,
            correlation.Generation,
            correlation.SubmissionRevision,
            hostingFrame.PresentationRevision,
            hostingFrame);
    }

    internal static Action<string>? RenderStageObserverForTesting { get; set; }
    internal static Action<FrameDrawOperation>? RenderOperationObserverForTesting { get; set; }
    internal static Action<Exception>? RenderFailureObserverForTesting { get; set; }
    internal static Action<FrameDrawOperation>? TransferBeforeCustomForTesting { get; set; }
    internal static Action<string>? CleanupDiagnosticObserverForTesting { get; set; }
    internal static Action<IReadOnlyList<PreparedTileLease<SkiaPreparedTile>>>?
        RenderLeaseStateObserverForTesting { get; set; }

    internal static bool TestingHooksActive =>
        RenderStageObserverForTesting is not null
        || RenderOperationObserverForTesting is not null
        || RenderFailureObserverForTesting is not null
        || TransferBeforeCustomForTesting is not null
        || CleanupDiagnosticObserverForTesting is not null
        || RenderLeaseStateObserverForTesting is not null
        || FeatureLookupForTesting is not null
        || CanvasMatrixForTesting is not null;

    private static Func<
        global::Avalonia.Media.ImmediateDrawingContext,
        ISkiaSharpApiLeaseFeature?>? FeatureLookupObserver;

    internal static Func<
        global::Avalonia.Media.ImmediateDrawingContext,
        ISkiaSharpApiLeaseFeature?>? FeatureLookupForTesting
    {
        get => Volatile.Read(ref FeatureLookupObserver);
        set => Volatile.Write(ref FeatureLookupObserver, value);
    }

    public bool HitTest(Point p) => Bounds.Contains(p);

    public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

    public void Render(global::Avalonia.Media.ImmediateDrawingContext context)
    {
        lock (_gate) RenderLocked(() =>
        {
            ArgumentNullException.ThrowIfNull(context);
            return ResolveFeature(context);
        });
    }

    // Both production and the feature-injection seam use the same diagnostics,
    // exception propagation, disposed gate and idempotent UI-scope completion.
    private void RenderLocked(Func<ISkiaSharpApiLeaseFeature?> resolveFeature)
    {
        {
            if (_traceContext is null || _trace is null)
            {
                RenderUntracedLocked(resolveFeature);
                return;
            }

            Interlocked.Exchange(ref _executionStarted, 1);
            Trace(FrameTraceStage.RenderStart, FrameTraceReason.Started);
            var failed = false;
            var failureKind = FrameTraceErrorKind.None;
            if (_hostingFrame is { } startedFrame && _renderAttempt is { } startedAttempt)
            {
                _labelPathDiagnostics?.RecordUiRender(
                    startedAttempt,
                    LabelDiagnosticOutcome.ExecutionStarted,
                    LabelDiagnosticReason.Drawn,
                    startedFrame,
                    detail: "Avalonia custom operation started");
            }

            try
            {
                if (_disposed)
                    Trace(FrameTraceStage.Skip, FrameTraceReason.OperationDisposed);
                RunRenderBodyLocked(() =>
                {
                    RenderOperationObserverForTesting?.Invoke(this);
                    RenderWithLoadObservation(resolveFeature());
                });
                if (_hostingFrame is { } completedFrame && _renderAttempt is { } completedAttempt)
                {
                    _labelPathDiagnostics?.RecordUiRender(
                        completedAttempt,
                        LabelDiagnosticOutcome.ExecutionCompleted,
                        LabelDiagnosticReason.Drawn,
                        completedFrame,
                        detail: "Avalonia custom operation completed");
                }
            }
            catch (Exception exception)
            {
                failed = true;
                failureKind = FrameTraceClassification.Classify(exception);
                Trace(FrameTraceStage.RenderException, FrameTraceReason.Failed, failureKind);
                if (_hostingFrame is { } failedFrame && _renderAttempt is { } failedAttempt)
                {
                    _labelPathDiagnostics?.RecordUiRender(
                        failedAttempt,
                        LabelDiagnosticOutcome.ExecutionFailed,
                        LabelDiagnosticReason.DrawException,
                        failedFrame,
                        detail: "Avalonia custom operation failed");
                }

                throw;
            }
            finally
            {
                // The UI scope is owned by this operation after frame
                // submission.  Its token makes completion idempotent and
                // guarantees active=0 on success, failure, or an early return
                // from RenderCore (for example a missing Skia feature).
                try
                {
                    _uiScope?.Complete();
                }
                catch (Exception cleanupException)
                {
                    failureKind = FrameTraceClassification.Classify(cleanupException);
                    Trace(FrameTraceStage.RenderException, FrameTraceReason.Failed, failureKind);
                    Trace(FrameTraceStage.RenderEnd, FrameTraceReason.Failed, failureKind);
                    throw;
                }

                Trace(
                    FrameTraceStage.RenderEnd,
                    failed ? FrameTraceReason.Failed : FrameTraceReason.Completed,
                    failureKind);
            }
        }
    }

    private void RenderUntracedLocked(Func<ISkiaSharpApiLeaseFeature?> resolveFeature)
    {
        Interlocked.Exchange(ref _executionStarted, 1);
        if (_hostingFrame is { } startedFrame && _renderAttempt is { } startedAttempt)
        {
            _labelPathDiagnostics?.RecordUiRender(
                startedAttempt,
                LabelDiagnosticOutcome.ExecutionStarted,
                LabelDiagnosticReason.Drawn,
                startedFrame,
                detail: "Avalonia custom operation started");
        }

        try
        {
            RunRenderBodyLocked(() =>
            {
                RenderOperationObserverForTesting?.Invoke(this);
                RenderWithLoadObservation(resolveFeature());
            });
            if (_hostingFrame is { } completedFrame && _renderAttempt is { } completedAttempt)
            {
                _labelPathDiagnostics?.RecordUiRender(
                    completedAttempt,
                    LabelDiagnosticOutcome.ExecutionCompleted,
                    LabelDiagnosticReason.Drawn,
                    completedFrame,
                    detail: "Avalonia custom operation completed");
            }
        }
        catch
        {
            if (_hostingFrame is { } failedFrame && _renderAttempt is { } failedAttempt)
            {
                _labelPathDiagnostics?.RecordUiRender(
                    failedAttempt,
                    LabelDiagnosticOutcome.ExecutionFailed,
                    LabelDiagnosticReason.DrawException,
                    failedFrame,
                    detail: "Avalonia custom operation failed");
            }
            throw;
        }
        finally
        {
            _uiScope?.Complete();
        }
    }

    private static ISkiaSharpApiLeaseFeature? ResolveFeature(
        global::Avalonia.Media.ImmediateDrawingContext context)
    {
        var featureLookup = FeatureLookupForTesting;
        return featureLookup is null
            ? context.TryGetFeature<ISkiaSharpApiLeaseFeature>()
            : featureLookup(context);
    }

    private void RenderWithLoadObservation(ISkiaSharpApiLeaseFeature? feature)
    {
        try { RenderCore(feature); }
        catch (Exception ex) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(ex))
        {
            if (ex is not (OperationCanceledException or ObsoleteFrameRenderException)) LoadTicket?.DrawFailed();
            throw;
        }
    }

    private void RenderCore(ISkiaSharpApiLeaseFeature? feature)
    {
        var tracing = _traceContext is not null && _trace is not null;
        if (feature is null)
        {
            if (tracing) Trace(FrameTraceStage.Skip, FrameTraceReason.MissingSkia);
            return;
        }

        var multiSourceFrame = _acceptedFrameReference?.Frame;
        if (_imageTransform is { } transform)
        {
            var drawSucceeded = false;
            using (var apiLease = feature.Lease())
            {
            // Pixels are borrowed from the accepted reference, not regenerated.
            // Revocation and the draw share the token gate (no check/draw race).
            var drawAttempted = false;
            try
            {
                var drawn = _imageEligibility!.TryDraw(() =>
                {
                    var canvas = apiLease.SkCanvas;
                    var checkpoint = canvas.Save();
                    try
                    {
                        canvas.ClipRect(SKRect.Create(0, 0, (float)Bounds.Width, (float)Bounds.Height));
                        var rect = transform.Destination;
                        drawAttempted = true;
                        canvas.DrawImage(_readyImage!, SKRect.Create(
                            (float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height));
                        if (_readyLabels is not null)
                        {
                            BeforeReadyLabelsDrawForTesting?.Invoke();
                            canvas.DrawImage(_readyLabels, SKRect.Create(
                                (float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height));
                        }
                    }
                    finally { canvas.RestoreToCount(checkpoint); }
                });
                drawSucceeded = drawn;
                if (!drawn && tracing) Trace(FrameTraceStage.Skip, FrameTraceReason.Stale);
            }
            finally
            {
                // Record the decision made inside the token, but never call an
                // external trace sink while holding its gate (adapter reentry).
                if (drawAttempted && tracing) Trace(FrameTraceStage.Draw, FrameTraceReason.Drawn);
            }
            }
            // After DrawImage, canvas restoration and lease cleanup succeeded,
            // outside the eligibility lock. Missing/stale/failed draws cannot commit.
            if (drawSucceeded)
            {
                Interlocked.Exchange(ref _imageDrawSucceeded, null)?.Invoke();
                LoadTicket?.Drawn();
            }
            return;
        }
        if (_mapFrame is not null || multiSourceFrame is not null)
        {
            if (tracing) Trace(FrameTraceStage.Draw, FrameTraceReason.Drawn);
            if (multiSourceFrame is not null
                && (_acceptedFrameReference!.IsWorkerImage || _acceptedVisibleSize is { } crop
                    && (crop.Width < _viewport.Metrics.LogicalSize.Width
                        || crop.Height < _viewport.Metrics.LogicalSize.Height)))
            {
                var visible = _acceptedVisibleSize ?? _viewport.Metrics.LogicalSize;
                using var apiLease = feature.Lease();
                var dx = (_viewport.Metrics.LogicalSize.Width - visible.Width) / 2;
                var dy = (_viewport.Metrics.LogicalSize.Height - visible.Height) / 2;
                var canvas = apiLease.SkCanvas;
                var checkpoint = canvas.Save();
                try
                {
                    canvas.ClipRect(SKRect.Create(0, 0, (float)visible.Width, (float)visible.Height));
                    _acceptedFrameReference!.DrawBuffered(canvas,
                        SKRect.Create(
                            (float)(dx * _viewport.Metrics.DeviceScale),
                            (float)(dy * _viewport.Metrics.DeviceScale),
                            (float)(visible.Width * _viewport.Metrics.DeviceScale),
                            (float)(visible.Height * _viewport.Metrics.DeviceScale)),
                        SKRect.Create(0, 0, (float)visible.Width, (float)visible.Height));
                }
                finally
                {
                    canvas.RestoreToCount(checkpoint);
                }
                LoadTicket?.Drawn();
                FinalInertiaFrameDrawn?.Invoke();
                return;
            }
            IDisposable? mapApiLeaseForCleanup = null;
            SkiaRenderSurface? mapSurfaceForCleanup = null;
            ExceptionDispatchInfo? mapPrimary = null;
            try
            {
                var apiLease = feature.Lease();
                mapApiLeaseForCleanup = apiLease;
                var surface = SkiaRenderSurface.Borrow(
                    apiLease.SkCanvas,
                    _backingSize,
                    _viewportOriginPhysical,
                    canvasHasDeviceScale: true);
                mapSurfaceForCleanup = surface;
                if (multiSourceFrame is not null)
                {
                    _acceptedFrameReference!.Render(surface);
                }
                else
                {
                    _mapFrame!.Render(surface);
                }
            }
            catch (Exception exception)
            {
                mapPrimary = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                try { mapSurfaceForCleanup?.Dispose(); }
                catch (Exception exception) { mapPrimary ??= ExceptionDispatchInfo.Capture(exception); }
                try { mapApiLeaseForCleanup?.Dispose(); }
                catch (Exception exception) { mapPrimary ??= ExceptionDispatchInfo.Capture(exception); }
            }

            mapPrimary?.Throw();
            LoadTicket?.Drawn();
            FinalInertiaFrameDrawn?.Invoke();
            return;
        }

        ResolvedLabelFramePlan<SkiaPreparedTile>? labelPlan = null;
        IDisposable? apiLeaseForCleanup = null;
        SkiaRenderSurface? surfaceForCleanup = null;
        SkiaRenderFrame? frameForCleanup = null;
        ExceptionDispatchInfo? primary = null;
        ExceptionDispatchInfo? cleanupFailure = null;
        ExceptionDispatchInfo? fatalCleanup = null;
        try
        {
            if (_labelPass is not null)
            {
                RenderStageObserverForTesting?.Invoke("PrepareFrame");
                labelPlan = _labelPass.Planner.PrepareFrame(
                    _labelItems!,
                    _viewport,
                    CancellationToken.None);
            }

            RenderStageObserverForTesting?.Invoke("FeatureLease");
            var apiLease = feature.Lease();
            apiLeaseForCleanup = apiLease;
            CanvasMatrixForTesting?.Invoke(
                apiLease.SkCanvas.TotalMatrix,
                apiLease.SkCanvas.DeviceClipBounds,
                false);
            RenderStageObserverForTesting?.Invoke("SurfaceBorrow");
            var surface = SkiaRenderSurface.Borrow(
                apiLease.SkCanvas,
                _backingSize,
                _viewportOriginPhysical,
                canvasHasDeviceScale: true);
            surfaceForCleanup = surface;
            var frame = _renderer.BeginFrame(surface, _viewport);
            frameForCleanup = frame;
            RenderStageObserverForTesting?.Invoke("BeginFrame");
            CanvasMatrixForTesting?.Invoke(
                apiLease.SkCanvas.TotalMatrix,
                apiLease.SkCanvas.DeviceClipBounds,
                true);
            if (!frame.IsNoOp)
            {
                if (tracing) Trace(FrameTraceStage.Draw, FrameTraceReason.Drawn);
                foreach (var item in _items)
                {
                    RenderStageObserverForTesting?.Invoke("DrawTile");
                    _renderer.DrawTile(frame, item.Lease, item.Placement);
                }

                if (_labelPass is not null)
                {
                    RenderStageObserverForTesting?.Invoke("DrawLabels");
                    _labelPass.Renderer.DrawLabels(frame, labelPlan!);
                }
            }
            else
            {
                if (tracing) Trace(FrameTraceStage.Skip, FrameTraceReason.NoDrawWork);
            }
        }
        catch (Exception exception)
        {
            primary = ExceptionDispatchInfo.Capture(exception);
        }
        finally
        {
            if (frameForCleanup is not null)
            {
                try
                {
                    frameForCleanup.Dispose();
                }
                catch (Exception cleanup)
                {
                    CaptureCleanupFailure(ref cleanupFailure, ref fatalCleanup, cleanup);
                }
            }

            if (surfaceForCleanup is not null)
            {
                try
                {
                    surfaceForCleanup.Dispose();
                }
                catch (Exception cleanup)
                {
                    CaptureCleanupFailure(ref cleanupFailure, ref fatalCleanup, cleanup);
                }
            }

            if (apiLeaseForCleanup is not null)
            {
                try
                {
                    apiLeaseForCleanup.Dispose();
                }
                catch (Exception cleanup)
                {
                    CaptureCleanupFailure(ref cleanupFailure, ref fatalCleanup, cleanup);
                }
            }

            if (labelPlan is not null)
            {
                try
                {
                    RenderStageObserverForTesting?.Invoke("PlanDispose");
                }
                catch (Exception observerFailure)
                {
                    CaptureCleanupFailure(ref cleanupFailure, ref fatalCleanup, observerFailure);
                }

                try
                {
                    labelPlan.Dispose();
                }
                catch (Exception cleanup)
                {
                    CaptureCleanupFailure(ref cleanupFailure, ref fatalCleanup, cleanup);
                }
            }
        }

        if (fatalCleanup is not null)
        {
            InvokeRenderFailureObserverNoThrow(fatalCleanup.SourceException);
            fatalCleanup.Throw();
        }

        try
        {
            RenderLeaseStateObserverForTesting?.Invoke(_leases);
        }
        catch (Exception observerFailure)
        {
            CaptureCleanupFailure(ref cleanupFailure, ref fatalCleanup, observerFailure);
        }

        if (fatalCleanup is not null)
        {
            InvokeRenderFailureObserverNoThrow(fatalCleanup.SourceException);
            fatalCleanup.Throw();
        }

        if (primary is not null)
        {
            if (cleanupFailure is not null)
            {
                ReportCleanupFailureNoThrow(
                    "Render resource cleanup failed after render failure",
                    cleanupFailure.SourceException);
            }

            InvokeRenderFailureObserverNoThrow(primary.SourceException);
            primary.Throw();
        }

        if (cleanupFailure is not null)
        {
            InvokeRenderFailureObserverNoThrow(cleanupFailure.SourceException);
            cleanupFailure.Throw();
        }
    }

    private static void CaptureCleanupFailure(
        ref ExceptionDispatchInfo? firstNonFatal,
        ref ExceptionDispatchInfo? firstFatal,
        Exception exception)
    {
        if (IsProcessFatal(exception))
        {
            firstFatal ??= ExceptionDispatchInfo.Capture(exception);
        }
        else
        {
            firstNonFatal ??= ExceptionDispatchInfo.Capture(exception);
        }
    }

    private static void InvokeRenderFailureObserverNoThrow(Exception exception)
    {
        try
        {
            RenderFailureObserverForTesting?.Invoke(exception);
        }
        catch
        {
            // Failure observers are diagnostics and cannot replace the
            // render or cleanup exception that is being delivered.
        }
    }

    /// <summary>
    /// Executes an observable canvas body through the exact same disposed/gate
    /// guard as Render. This is an internal deterministic seam for asserting
    /// that a disposed operation performs zero canvas work.
    /// </summary>
    internal void RenderForTesting(Action canvasBody)
    {
        ArgumentNullException.ThrowIfNull(canvasBody);
        lock (_gate)
        {
            RunRenderBodyLocked(canvasBody);
        }
    }

    /// <summary>
    /// Runs the same render-body and operation gate as production Render while
    /// injecting only the Skia lease feature.  The caller owns the feature's
    /// surface; this entry never replaces accepted identity, frame, or matrix.
    /// </summary>
    internal void RenderForTesting(ISkiaSharpApiLeaseFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        lock (_gate)
        {
            RenderLocked(() => feature);
        }
    }

    /// <summary>
    /// Test-only barrier invoked while the same gate used by Render is held.
    /// It lets the race contract be exercised without manufacturing an
    /// Avalonia ImmediateDrawingContext.
    /// </summary>
    internal Action? BeforeRenderForTesting { get; set; }
    internal FrameTraceContext? FrameTraceContextForTesting => _traceContext;

    /// <summary>
    /// Test-only observation of the leased canvas matrix and device clip immediately before
    /// borrowing it and immediately after <see cref="SkiaTileRenderer.BeginFrame"/>.
    /// The boolean argument is <see langword="true"/> for the latter observation.
    /// </summary>
    internal static Action<SKMatrix, SKRectI, bool>? CanvasMatrixForTesting { get; set; }

    /// <summary>Test-only notification emitted before Dispose waits on _gate.</summary>
    internal Action? BeforeDisposeLockForTesting { get; set; }
    internal Action? AfterDisposeLockForTesting { get; set; }

    public void Dispose()
    {
        BeforeDisposeLockForTesting?.Invoke();
        lock (_gate)
        {
            AfterDisposeLockForTesting?.Invoke();
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Interlocked.Increment(ref _disposeCount);
            if (Volatile.Read(ref _executionStarted) == 0
                && _hostingFrame is { } disposedFrame
                && _renderAttempt is { } disposedAttempt)
            {
                _labelPathDiagnostics?.RecordUiRender(
                    disposedAttempt,
                    LabelDiagnosticOutcome.DisposedBeforeExecution,
                    LabelDiagnosticReason.NoRenderBeforeRetire,
                    disposedFrame,
                    detail: "Avalonia custom operation disposed before execution");
            }
            if (Volatile.Read(ref _executionStarted) == 0)
            {
                _uiScope?.Abort();
            }
            try
            {
                _mapFrame?.Dispose();
                _acceptedFrameReference?.Dispose();
            }
            catch (Exception exception) when (!IsProcessFatal(exception))
            {
                ReportCleanupFailureNoThrow("MapFrame disposal failed", exception);
            }
            ExceptionDispatchInfo? fatal = null;
            foreach (var lease in _leases)
            {
                try
                {
                    lease.Dispose();
                }
                catch (Exception exception) when (!IsProcessFatal(exception))
                {
                    ReportCleanupFailureNoThrow("Prepared tile lease disposal failed", exception);
                }
                catch (Exception exception)
                {
                    fatal ??= ExceptionDispatchInfo.Capture(exception);
                }
            }

            fatal?.Throw();
        }
    }

    private void RunRenderBodyLocked(Action body)
    {
        if (_disposed)
        {
            return;
        }

        BeforeRenderForTesting?.Invoke();
        body();
    }

    private void Trace(
        FrameTraceStage stage,
        FrameTraceReason reason,
        FrameTraceErrorKind error = FrameTraceErrorKind.None)
    {
        if (_traceContext is not { } context || _trace is null) return;
        try { _trace(context.Event(stage, reason, imagePresent: _acceptedFrameReference is not null, error: error)); }
        catch { }
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or BadImageFormatException;

    private static void ReportCleanupFailureNoThrow(string prefix, Exception exception)
    {
        try
        {
            string formatted;
            try
            {
                // Exception.ToString is user-overridable and may throw.
                formatted = exception.ToString();
            }
            catch
            {
                formatted = exception.GetType().FullName ?? "Exception";
            }

            try
            {
                var diagnostic = prefix + ": " + formatted;
                CleanupDiagnosticObserverForTesting?.Invoke(diagnostic);

                Debug.WriteLine(diagnostic);
            }
            catch
            {
                // Debug/Trace listeners are external code.  A listener failure
                // must never replace the render primary or interrupt cleanup.
            }
        }
        catch
        {
            // Formatting/diagnostic code is strictly best effort.
        }
    }
}

/// <summary>
/// Shared grouping/ownership path used by MapController and deterministic
/// failure-injection tests. A canonical tile is acquired at most once per
/// operation; every ready placement then references that one lease.
/// </summary>
internal static class FrameDrawPlanBuilder
{
    internal static FrameDrawPlan? Build(
        ViewportSnapshot viewport,
        IReadOnlyList<TilePlacement> placements,
        Func<TileId, TileAcquireResult<SkiaPreparedTile>> tryAcquire,
        SkiaTileRenderer renderer,
        SizeD backingSize,
        PhysicalPoint viewportOriginPhysical,
        FrameDrawPlanBuildHooks? hooks = null,
        AvaloniaLabelFramePass? labelPass = null)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(placements);
        ArgumentNullException.ThrowIfNull(tryAcquire);
        ArgumentNullException.ThrowIfNull(renderer);

        var byTile = new Dictionary<TileId, PreparedTileLease<SkiaPreparedTile>>();
        List<TileVisibilityFrameObservation>? frameObservations =
            hooks?.ObserveFrame is not null ? new List<TileVisibilityFrameObservation>() : null;
        FrameDrawOperation? operation = null;
        try
        {
            var items = new List<FrameDrawItem>();
            var groups = hooks?.GroupPlacements is { } groupFactory
                ? groupFactory(placements)
                : placements.GroupBy(static placement => placement.Tile);
            foreach (var group in groups)
            {
                var result = tryAcquire(group.Key);
                if (frameObservations is not null)
                {
                    foreach (var placement in group)
                    {
                        frameObservations.Add(new TileVisibilityFrameObservation(
                            placement,
                            result.Outcome,
                            result.IsReady && result.Lease is not null));
                    }
                }

                if (!result.IsReady || result.Lease is null)
                {
                    continue;
                }

                var lease = result.Lease;
                try
                {
                    hooks?.BeforeDictionaryAdd?.Invoke(group.Key, lease);
                    byTile.Add(group.Key, lease);
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }

                foreach (var placement in group)
                {
                    items.Add(new FrameDrawItem(placement, lease));
                }
            }

            hooks?.ObserveFrame?.Invoke(frameObservations!);

            if (items.Count == 0)
            {
                return null;
            }

            operation = hooks?.CreateOperation is { } operationFactory
                ? operationFactory(
                    viewport,
                    items,
                    byTile.Values,
                    renderer,
                    backingSize,
                    viewportOriginPhysical)
                : new FrameDrawOperation(
                    viewport,
                    items,
                    byTile.Values,
                    renderer,
                    backingSize,
                    viewportOriginPhysical,
                    labelPass);
            return new FrameDrawPlan(operation, byTile.Values);
        }
        catch
        {
            if (operation is not null)
            {
                operation.Dispose();
            }
            else
            {
                foreach (var lease in byTile.Values)
                {
                    lease.Dispose();
                }
            }

            throw;
        }
    }
}

/// <summary>
/// Internal Avalonia adapter for the S6c-3 frame label pass. It owns exactly
/// one planner/renderer pair for one runtime generation and is intentionally
/// replaced by the real Skia label renderer in S6d.
/// </summary>
internal sealed class AvaloniaLabelFramePass
{
    internal AvaloniaLabelFramePass(
        ILabelFramePlanner<SkiaPreparedTile> planner,
        ILabelRenderer<SkiaPreparedTile, SkiaRenderFrame> renderer)
    {
        Planner = planner ?? throw new ArgumentNullException(nameof(planner));
        Renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
    }

    internal ILabelFramePlanner<SkiaPreparedTile> Planner { get; }
    internal ILabelRenderer<SkiaPreparedTile, SkiaRenderFrame> Renderer { get; }

    internal static AvaloniaLabelFramePass Create(
        SymbolPreparationRuntime runtime,
        SkiaTileRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(renderer);
        return new AvaloniaLabelFramePass(
            new PointTextLabelFramePlanner<SkiaPreparedTile>(
                new PointLabelCandidatePlanner(runtime),
                static tile => tile.IsDisposed ? null : tile.PreparedSymbols),
            renderer);
    }
}

/// <summary>
/// Compatibility-only rendering seam for deterministic Avalonia tests.  The
/// controller delegates this obsolete plan builder to keep production
/// ownership in <see cref="MapSession"/> while the old operation tests retain
/// their injected failure points.
/// </summary>
internal sealed class MapControllerFrameAdapter
{
    private readonly SkiaTileRenderer _renderer;

    internal MapControllerFrameAdapter(SkiaTileRenderer renderer) =>
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));

    internal SymbolPreparationRuntime? Runtime { get; private set; }
    internal AvaloniaLabelFramePass? LabelPass { get; private set; }

    internal Task? RuntimeOwnerCompletion => Runtime?.ExternalRetirementCompletion;

    internal void SetRuntime(
        SymbolPreparationRuntime? runtime,
        Func<SymbolPreparationRuntime, AvaloniaLabelFramePass>? labelFactory)
    {
        Runtime = runtime;
        LabelPass = runtime is null
            ? null
            : labelFactory?.Invoke(runtime) ?? AvaloniaLabelFramePass.Create(runtime, _renderer);
    }

    internal void ClearRuntime()
    {
        Runtime = null;
        LabelPass = null;
    }

    internal FrameDrawPlan? BuildLegacyPlan(
        ViewportSnapshot viewport,
        IReadOnlyList<TilePlacement> placements,
        Func<TileId, TileAcquireResult<SkiaPreparedTile>> tryAcquire,
        SizeD backingSize,
        PhysicalPoint viewportOriginPhysical,
        FrameDrawPlanBuildHooks? hooks)
    {
        return FrameDrawPlanBuilder.Build(
            viewport,
            placements,
            tryAcquire,
            _renderer,
            backingSize,
            viewportOriginPhysical,
            hooks,
            LabelPass);
    }
}

/// <summary>Deterministic failure-injection points for ownership tests.</summary>
internal sealed class FrameDrawPlanBuildHooks
{
    internal Func<IReadOnlyList<TilePlacement>, IEnumerable<IGrouping<TileId, TilePlacement>>>? GroupPlacements { get; init; }

    internal Action<TileId, PreparedTileLease<SkiaPreparedTile>>? BeforeDictionaryAdd { get; init; }

    internal Action<IReadOnlyList<TileVisibilityFrameObservation>>? ObserveFrame { get; init; }

    internal Func<
        ViewportSnapshot,
        IEnumerable<FrameDrawItem>,
        IEnumerable<PreparedTileLease<SkiaPreparedTile>>,
        SkiaTileRenderer,
        SizeD,
        PhysicalPoint,
        FrameDrawOperation>? CreateOperation { get; init; }
}

/// <summary>
/// Applies the Custom ownership-transfer rule used by MapControl.Render.
/// The transfer flag is set before disposing after a Custom failure so the
/// caller's fallback cleanup cannot release a lease twice.
/// </summary>
internal static class FrameDrawOwnership
{
    internal static void Transfer(
        FrameDrawOperation operation,
        Action<FrameDrawOperation> custom,
        Action disposeUntransferred)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(custom);
        ArgumentNullException.ThrowIfNull(disposeUntransferred);

        var transferred = false;
        try
        {
            FrameDrawOperation.TransferBeforeCustomForTesting?.Invoke(operation);
            custom(operation);
            transferred = true;
        }
        catch
        {
            transferred = true;
            operation.Dispose();
            throw;
        }
        finally
        {
            if (!transferred)
            {
                disposeUntransferred();
            }
        }
    }
}
