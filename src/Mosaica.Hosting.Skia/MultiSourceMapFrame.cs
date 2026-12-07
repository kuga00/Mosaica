using System.Runtime.ExceptionServices;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia;

internal sealed record FrameLoadObservation(long Generation, long Submission, long Sequence,
    IReadOnlyList<MapLoadFailure> Failures);

internal sealed class MultiSourceMapFrame : IDisposable
{
    private static readonly AsyncLocal<MultiSourceMapFrame?> CurrentRender = new();
    internal static Action<string>? RenderStageObserverForTesting { get; set; }
    internal static Action? CanonicalGeometryFallbackObserverForTesting { get; set; }
    private static readonly AsyncLocal<Action<string>?> GeometryRasterPathObserver = new();
    internal static Action<string>? GeometryRasterPathObserverForTesting
    {
        get => GeometryRasterPathObserver.Value;
        set => GeometryRasterPathObserver.Value = value;
    }
    internal static Action? GeometryRasterLeaseCleanupObserverForTesting { get; set; }
    internal static Action<string>? CleanupStageObserverForTesting { get; set; }
    internal static Action? ConstructorObserverForTesting { get; set; }
    internal static Action? AdoptPresentationObserverForTesting { get; set; }
    internal Action? AfterPresentationTerminalForTesting { get; set; }
    private readonly object _gate = new();
    private readonly SkiaTileRenderer _renderer;
    private readonly TileLayerPresentationContext? _tileLayerContext;
    private readonly GeometryRasterCache _geometryRasterCache;
    private readonly GeometryRasterBuilder _geometryRasterBuilder;
    private readonly object _styleIdentity;
    private readonly BackgroundPaint[] _backgrounds;
    internal IReadOnlyList<BackgroundPaint> Backgrounds => _backgrounds;
    private readonly GeometryRasterSourceBindingIdentity _sourceBindingIdentity;
    private readonly SourceLayerFrameItem<SkiaPreparedTile>[] _items;
    private SkiaTileGroupLeaseItem[]? _geometryGroups;
    private bool _geometryGroupsCreated;
    // Frame lifetime is held by the context. Cache only the managed plan, never pixels.
    internal SkiaTileGroupLeaseItem[]? GetGeometryGroups()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposeRequested, this);
            if (!_geometryGroupsCreated)
            {
                _geometryGroups = TileGeometryGroups.TryCreate(_items, Viewport.Camera.Zoom);
                _geometryGroupsCreated = true;
            }
            return _geometryGroups;
        }
    }
    private readonly PreparedTileLease<SkiaPreparedTile>[] _leases;
    private readonly ResolvedLabelFramePlan<SkiaPreparedTile> _labelPlan;
    private readonly LabelPathDiagnosticCollector? _diagnostics;
    private readonly LabelPathPresentationLease? _presentationLease;
    private LabelPathPresentationScope? _presentationScope;
    private readonly TaskCompletionSource<ExceptionDispatchInfo?> _cleanupCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _renderActive;
    private bool _disposeRequested;
    private bool _cleanupClaimed;
    private bool _presentationAdoptionStarted;
    private int _disposed;
    private int _disposeCount;

    internal MultiSourceMapFrame(
        long generation,
        long submissionRevision,
        long invalidationSequence,
        bool isComplete,
        ViewportSnapshot viewport,
        SkiaTileRenderer renderer,
        GeometryRasterCache geometryRasterCache,
        GeometryRasterBuilder geometryRasterBuilder,
        object styleIdentity,
        GeometryRasterSourceBindingIdentity sourceBindingIdentity,
        IReadOnlyList<SourceLayerFrameItem<SkiaPreparedTile>> items,
        IReadOnlyList<PreparedTileLease<SkiaPreparedTile>> leases,
        ResolvedLabelFramePlan<SkiaPreparedTile> labelPlan,
        HostingFrameId hostingFrame,
        R0SubmissionCapture? requestCorrelation,
        LabelPathDiagnosticCollector? diagnostics,
        LabelPathPresentationLease? presentationLease,
        CompositePointFrameBuildAttempt attempt,
        TileLayerPresentationContext? tileLayerContext = null)
    {
        ConstructorObserverForTesting?.Invoke();
        Generation = generation;
        SubmissionRevision = submissionRevision;
        InvalidationSequence = invalidationSequence;
        IsComplete = isComplete;
        Viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _tileLayerContext = tileLayerContext;
        _geometryRasterCache = geometryRasterCache ?? throw new ArgumentNullException(nameof(geometryRasterCache));
        _geometryRasterBuilder = geometryRasterBuilder ?? throw new ArgumentNullException(nameof(geometryRasterBuilder));
        _styleIdentity = styleIdentity ?? throw new ArgumentNullException(nameof(styleIdentity));
        _backgrounds = styleIdentity is CompiledStyle style ? style.EvaluateBackgrounds(viewport.Camera.Zoom) : [];
        _sourceBindingIdentity = sourceBindingIdentity ?? throw new ArgumentNullException(nameof(sourceBindingIdentity));
        _items = items?.ToArray() ?? throw new ArgumentNullException(nameof(items));
        _leases = leases?.ToArray() ?? throw new ArgumentNullException(nameof(leases));
        _labelPlan = labelPlan ?? throw new ArgumentNullException(nameof(labelPlan));
        HostingFrame = hostingFrame;
        RequestCorrelationForTesting = requestCorrelation;
        _diagnostics = diagnostics;
        _presentationLease = presentationLease;
        FrameBuildAttemptForTesting = attempt ?? throw new ArgumentNullException(nameof(attempt));
    }

    internal long Generation { get; }
    internal long SubmissionRevision { get; }
    internal long InvalidationSequence { get; }
    internal bool IsComplete { get; }
    // null means still pending or this acquisition did not opt into notifications.
    internal IReadOnlyList<MapLoadFailure>? LoadFailures { get; set; }
    internal ViewportSnapshot Viewport { get; }
    internal IReadOnlyList<SourceLayerFrameItem<SkiaPreparedTile>> Items => _items;
    internal int DisposeCountForTesting => Volatile.Read(ref _disposeCount);
    internal int LeaseCountForTesting => _leases.Length;
    internal HostingFrameId HostingFrame { get; }
    internal R0SubmissionCapture? RequestCorrelationForTesting { get; }
    internal ResolvedLabelFramePlan<SkiaPreparedTile> LabelPlanForTesting => _labelPlan;
    internal LabelPathPresentationLease? PresentationLeaseForTesting => _presentationLease;
    internal CompositePointFrameBuildAttempt FrameBuildAttemptForTesting { get; }

    internal void AdoptPresentationLifetime(LabelPathPresentationTerminalCapability capability)
    {
        ArgumentNullException.ThrowIfNull(capability);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposeRequested, this);
            if (_presentationScope is not null || _presentationAdoptionStarted)
            {
                throw new InvalidOperationException("Presentation lifetime was already adopted.");
            }
            if (!ReferenceEquals(capability.Lease, _presentationLease))
            {
                throw new InvalidOperationException("Presentation lease does not match the captured frame lifetime.");
            }
            _presentationAdoptionStarted = true;
        }

        LabelPathPresentationScope? adopted = null;
        try
        {
            AdoptPresentationObserverForTesting?.Invoke();
            adopted = capability.AdoptPresentationLifetime()
                ?? throw new InvalidOperationException("Presentation lifetime was already moved.");
            lock (_gate)
            {
                _presentationAdoptionStarted = false;
                if (!_disposeRequested)
                {
                    _presentationScope = adopted;
                    adopted = null;
                }
            }
        }
        catch
        {
            lock (_gate) _presentationAdoptionStarted = false;
            throw;
        }

        if (adopted is not null)
        {
            adopted.CompletePresentation(LabelPresentationTerminalReason.DisposedBeforeExecution);
            throw new ObjectDisposedException(nameof(MultiSourceMapFrame));
        }
    }

    internal void Render(SkiaRenderSurface surface, Func<bool>? isObsolete = null)
    {
        if (surface is not null && _tileLayerContext?.TryPresent(this, surface, isObsolete) == true) return;
        RenderCore(surface!, null, isObsolete: isObsolete);
    }

    /// <summary>
    /// Draws geometry and labels/icons in one frame transaction to distinct owned CPU targets.
    /// The caller clears both targets to transparent and discards BOTH outputs on any failure.
    /// This method does not create, retain, or publish presentation images.
    /// </summary>
    internal void RenderSeparated(SkiaRenderSurface geometrySurface, SkiaRenderSurface labelSurface,
        Func<bool>? isObsolete = null)
    {
        ArgumentNullException.ThrowIfNull(geometrySurface);
        ArgumentNullException.ThrowIfNull(labelSurface);
        if (ReferenceEquals(geometrySurface, labelSurface))
            throw new ArgumentException("Separated rendering requires distinct targets.", nameof(labelSurface));
        ValidateSeparatedTarget(geometrySurface);
        ValidateSeparatedTarget(labelSurface);
        if (_tileLayerContext?.TryPresentSeparated(this, geometrySurface, labelSurface, isObsolete) == true) return;
        RenderCore(geometrySurface, null, labelSurface, isObsolete);
    }

    private void ValidateSeparatedTarget(SkiaRenderSurface surface)
    {
        surface.ThrowIfDisposed();
        var physical = Viewport.Metrics.PhysicalSize;
        // PhysicalSize is the unrounded projection extent, whereas owned CPU
        // rasters use CreateOwned's ceil-and-minimum-one allocation contract.
        if (!double.IsFinite(physical.Width) || !double.IsFinite(physical.Height)
            || physical.Width < 0 || physical.Height < 0
            || physical.Width > int.MaxValue || physical.Height > int.MaxValue)
            throw new ArgumentException("Separated target dimensions must fit an owned CPU raster.", nameof(surface));
        var width = Math.Max(1, checked((int)Math.Ceiling(physical.Width)));
        var height = Math.Max(1, checked((int)Math.Ceiling(physical.Height)));
        if (!surface.IsOwned || surface.OwnedSurface is not { } owned
            || surface.IsFrameActive || surface.IsFaulted || surface.CanvasHasDeviceScale
            || surface.ViewportOriginPhysical != new PhysicalPoint(0, 0)
            || surface.BackingSize != new SizeD(width, height) || !surface.Adapter.TotalMatrix.Equals(SKMatrix.Identity)
            || !surface.Adapter.IsClipRect)
            throw new ArgumentException("Separated targets must be inactive, origin-zero, identity owned rasters.", nameof(surface));
        using var pixels = owned.PeekPixels();
        if (pixels is null || pixels.Info.ColorType != SKColorType.Rgba8888
            || pixels.Info.AlphaType != SKAlphaType.Premul || pixels.Info.ColorSpace is not null
            || pixels.Width != width || pixels.Height != height
            || surface.Adapter.DeviceClipBounds != SKRectI.Create(pixels.Width, pixels.Height))
            throw new ArgumentException("Separated targets require unclipped RGBA premultiplied CPU pixels without a color space.", nameof(surface));
    }

    // Fixed identity/origin-zero/DPI-1 surface experiment only. Caller owns the owner;
    // no default path or session lifetime is changed by this explicit test entry point.
    internal void RenderWithRetainedTilesForTesting(SkiaRenderSurface surface, SkiaTileLayerImages owner,
        bool bounded = false, IReadOnlyList<SkiaTileGroupLeaseItem>? groups = null, Func<bool>? isObsolete = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        RenderCore(surface, owner, isObsolete: isObsolete, bounded: bounded, groups: groups);
    }

    // Targets have already passed RenderSeparated's validation. Context holds
    // the image owner's gate through this entire shared frame transaction.
    internal void RenderSeparatedWithRetainedTiles(SkiaRenderSurface geometrySurface,
        SkiaRenderSurface labelSurface, SkiaTileLayerImages owner, Func<bool>? isObsolete,
        IReadOnlyList<SkiaTileGroupLeaseItem>? groups = null)
        => RenderCore(geometrySurface, owner, labelSurface, isObsolete, bounded: true, groups: groups);

    internal void RenderWithSubregions(SkiaRenderSurface surface, SkiaRenderSurface? labelSurface,
        Func<bool>? isObsolete, Action<SKCanvas> drawGeometry)
        => RenderCore(surface, null, labelSurface, isObsolete, drawGeometry: drawGeometry);

    private void RenderCore(SkiaRenderSurface surface, SkiaTileLayerImages? retainedTiles,
        SkiaRenderSurface? labelSurface = null, Func<bool>? isObsolete = null, bool bounded = false,
        IReadOnlyList<SkiaTileGroupLeaseItem>? groups = null, Action<SKCanvas>? drawGeometry = null)
    {
        if (surface is null)
        {
            LabelPathPresentationScope? presentation;
            lock (_gate) presentation = _presentationScope;
            presentation?.AbortPresentation(LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels);
            throw new ArgumentNullException(nameof(surface));
        }
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposeRequested, this);
            if (_renderActive)
            {
                throw new InvalidOperationException("This frame is already rendering.");
            }
            _renderActive = true;
        }

        var priorRender = CurrentRender.Value;
        CurrentRender.Value = this;
        SkiaRenderFrame? frame = null;
        ExceptionDispatchInfo? primary = null;
        var labelsStarted = false;
        var terminal = LabelPresentationTerminalReason.None;
        LabelPathPresentationScope? presentationScope;
        lock (_gate)
        {
            presentationScope = _presentationScope;
        }
        RecordDrawEvent(R0InternalEventKind.SkiaDrawStarted);
        var clock = new R0RenderClock(RequestCorrelationForTesting?.EventQueue);
        GeometryTimingCapture? geometryTiming = RequestCorrelationForTesting is { } captured
            ? new GeometryTimingCapture(captured.EventQueue.RecordProducerFailure)
            : null;
        var placementCount = RequestCorrelationForTesting is not null ? _labelPlan.Placements.Count : 0;
        var totalStart = clock.Read();
        long? beginTicks = null, geometryTicks = null, labelsTicks = null, terminalTicks = null;
        bool? noOp = null;
        var beginStart = clock.Read();
        long? geometryStart = null, labelsStart = null;
        var startMatrix = default(SKMatrix);
        try
        {
            FrameRenderObsolescence.Check(isObsolete);
            startMatrix = surface.Adapter.TotalMatrix;
            RenderStageObserverForTesting?.Invoke("BeginFrame");
            frame = _renderer.BeginFrame(surface, Viewport);
            beginTicks = clock.Elapsed(beginStart);
            beginStart = null;
            noOp = frame.IsNoOp;
            if (!frame.IsNoOp)
            {
                SkiaBackgroundRenderer.Draw(frame, _backgrounds);
                geometryStart = clock.Read();
                if (retainedTiles is not null || drawGeometry is not null)
                {
                    // BeginFrame applies DPI for canonical logical-coordinate drawing.
                    // Retained tile source/destination rectangles are physical pixels.
                    var saved = surface.Canvas.Save();
                    try
                    {
                        surface.Canvas.Scale((float)(1 / Viewport.Metrics.DeviceScale));
                        Action? checkCurrent = isObsolete is null ? null : () => FrameRenderObsolescence.Check(isObsolete);
                        if (drawGeometry is not null) drawGeometry(surface.Canvas);
                        else if (groups is not null)
                            SkiaTileLayerPresentation.DrawGroups(surface.Canvas, Viewport, retainedTiles!, groups, checkCurrent,
                                bounded, static error => error is ObsoleteFrameRenderException);
                        else
                        {
                            var items = _items.Select(item => new SkiaTileLayerLeasePresentationItem(
                                item.Lease, item.Placement, item.DocumentLayerIndex)).ToArray();
                            SkiaTileLayerPresentation.Draw(surface.Canvas, Viewport, retainedTiles!, items, checkCurrent,
                                bounded, static error => error is ObsoleteFrameRenderException);
                        }
                    }
                    finally { surface.Canvas.RestoreToCount(saved); }
                }
                else if (!TryRenderGeometryRaster(surface, startMatrix, geometryTiming, isObsolete))
                    DrawCanonicalGeometry(frame, geometryTiming, isObsolete);
                geometryTicks = clock.Elapsed(geometryStart);
                geometryStart = null;

                labelsStart = clock.Read();
                FrameRenderObsolescence.Check(isObsolete);
                if (labelSurface is not null)
                {
                    // Charge geometry disposal and the second BeginFrame to the labels stage.
                    // Clear before disposing so a throwing Dispose is never retried.
                    var geometryFrame = frame;
                    frame = null;
                    geometryFrame.Dispose();
                    RenderStageObserverForTesting?.Invoke("BeginLabelFrame");
                    frame = _renderer.BeginFrame(labelSurface, Viewport);
                }
                labelsStarted = true;
                RenderStageObserverForTesting?.Invoke("DrawLabels");
                if (_presentationLease is { } presentationLease)
                {
                    _diagnostics?.RecordFrame(
                        presentationLease,
                        LabelDiagnosticOutcome.Reached,
                        LabelDiagnosticReason.CommandBuilt,
                        count: _labelPlan.Placements.Count,
                        detail: "composite label plan handed to Skia");
                }
                _renderer.DrawLabels(frame, _labelPlan, _diagnostics, _presentationLease);
                labelsTicks = clock.Elapsed(labelsStart);
                labelsStart = null;
                terminal = _labelPlan.Placements.Count == 0
                    ? LabelPresentationTerminalReason.NoLabelPlacements
                    : LabelPresentationTerminalReason.RenderCompleted;
            }
            else
            {
                terminal = LabelPresentationTerminalReason.NoOpSurface;
            }
        }
        catch (Exception exception)
        {
            primary = ExceptionDispatchInfo.Capture(exception);
            terminal = labelsStarted
                ? LabelPresentationTerminalReason.LabelDrawFailed
                : LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels;
        }
        finally
        {
            // Capture even partially executed stages, before entering the existing terminal sequence.
            if (beginStart is not null) beginTicks = clock.Elapsed(beginStart);
            if (geometryStart is not null) geometryTicks = clock.Elapsed(geometryStart);
            if (labelsStart is not null) labelsTicks = clock.Elapsed(labelsStart);
            var terminalStart = clock.Read();
            if (frame is not null)
            {
                try { frame.Dispose(); }
                catch (Exception exception) { FrameRenderObsolescence.Capture(ref primary, exception, isObsolete is not null); }
            }
            // Preserve the legacy single-target terminal semantics. A separated pair is successful
            // only after BOTH frame boundaries have disposed successfully.
            if (labelSurface is not null && primary is not null)
                terminal = labelsStarted ? LabelPresentationTerminalReason.LabelDrawFailed
                    : LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels;
            if (terminal != LabelPresentationTerminalReason.None)
            {
                try
                {
                    if (terminal is LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels
                        or LabelPresentationTerminalReason.LabelDrawFailed)
                    {
                        presentationScope?.AbortPresentation(terminal);
                    }
                    else
                    {
                        presentationScope?.CompletePresentation(terminal);
                    }
                    AfterPresentationTerminalForTesting?.Invoke();
                }
                catch (Exception exception)
                {
                    FrameRenderObsolescence.Capture(ref primary, exception, isObsolete is not null);
                }
            }

            CurrentRender.Value = priorRender;
            var ownsCleanup = false;
            lock (_gate)
            {
                _renderActive = false;
                if (_disposeRequested && !_cleanupClaimed)
                {
                    _cleanupClaimed = true;
                    ownsCleanup = true;
                }
            }
            if (ownsCleanup)
            {
                if (isObsolete is null) primary ??= RunCleanupAndPublish();
                else
                {
                    var cleanupFailure = RunCleanupAndPublish();
                    if (cleanupFailure is not null)
                        FrameRenderObsolescence.Capture(ref primary, cleanupFailure.SourceException, true);
                }
            }
            terminalTicks = clock.Elapsed(terminalStart);
        }

        var totalTicks = clock.Elapsed(totalStart);
        var geometrySnapshot = geometryTiming?.Snapshot(geometryTicks, _items.Length);
        R0RenderTiming? timing = totalTicks is { } total
            ? new R0RenderTiming(beginTicks, geometryTicks, labelsTicks, terminalTicks,
                total, _items.Length, placementCount, IsComplete, noOp,
                primary is not null && primary.SourceException is not ObsoleteFrameRenderException,
                geometrySnapshot?.Valid ?? false, geometrySnapshot?.PrepareTicks,
                geometrySnapshot?.DrawTicks, geometrySnapshot?.CleanupTicks,
                geometrySnapshot?.PrepareCount ?? 0, geometrySnapshot?.DrawCount ?? 0, geometrySnapshot?.CleanupCount ?? 0)
            : null;
        RecordDrawEvent(primary is null
            ? R0InternalEventKind.SkiaDrawCompleted
            : primary.SourceException is ObsoleteFrameRenderException
                ? R0InternalEventKind.SkiaDrawAborted : R0InternalEventKind.DrawFault, timing);
        primary?.Throw();
    }

    private bool TryRenderGeometryRaster(
        SkiaRenderSurface surface,
        SKMatrix startMatrix,
        GeometryTimingCapture? geometryTiming, Func<bool>? isObsolete)
    {
        FrameRenderObsolescence.Check(isObsolete);
        var logicalSize = Viewport.Metrics.LogicalSize;
        var physicalSize = Viewport.Metrics.PhysicalSize;
        if (!TryPixelDimension(physicalSize.Width, out var pixelWidth)
            || !TryPixelDimension(physicalSize.Height, out var pixelHeight)
            || !SkiaGeometryRasterCompositor.IsSupportedTarget(
                surface,
                startMatrix,
                Viewport.Metrics.DeviceScale,
                logicalSize,
                pixelWidth,
                pixelHeight))
        {
            GeometryRasterPathObserverForTesting?.Invoke("Unsupported");
            return false;
        }

        var descriptor = new GeometryRasterDescriptor(
            pixelWidth,
            pixelHeight,
            surface.ViewportOriginPhysical.X,
            surface.ViewportOriginPhysical.Y,
            surface.CanvasHasDeviceScale,
            SKColorType.Rgba8888,
            SKAlphaType.Premul,
            GeometryRasterDescriptor.SupportedColorSpaceIdentity);
        var slices = _items.Select(static item => new GeometryRasterBuildSlice(item)).ToArray();
        var snapshot = new GeometryRasterBuildSnapshot(
            Generation,
            SubmissionRevision,
            _styleIdentity,
            _sourceBindingIdentity,
            Viewport,
            descriptor,
            slices);
        var key = snapshot.CreateKey();
        var borrowed = _geometryRasterCache.Borrow(key);
        if (borrowed is not null)
        {
            ExceptionDispatchInfo? failure = null;
            try
            {
                GeometryRasterPathObserverForTesting?.Invoke("Hit");
                FrameRenderObsolescence.Check(isObsolete);
                SkiaGeometryRasterCompositor.Compose(surface, borrowed.Image, logicalSize, pixelWidth, pixelHeight);
                GeometryRasterPathObserverForTesting?.Invoke("Composite");
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            try { GeometryRasterLeaseCleanupObserverForTesting?.Invoke(); }
            catch (Exception exception) { FrameRenderObsolescence.Capture(ref failure, exception, isObsolete is not null); }
            try { borrowed.Dispose(); }
            catch (Exception exception) { FrameRenderObsolescence.Capture(ref failure, exception, isObsolete is not null); }
            failure?.Throw();
            return true;
        }

        GeometryRasterPathObserverForTesting?.Invoke("Miss");
        var built = _geometryRasterBuilder.TryBuild(snapshot, geometryTiming, isObsolete);
        if (built is null)
        {
            GeometryRasterPathObserverForTesting?.Invoke("BuildRefused");
            return false;
        }

        ExceptionDispatchInfo? buildFailure = null;
        try
        {
            FrameRenderObsolescence.Check(isObsolete);
            SkiaGeometryRasterCompositor.Compose(surface, built.Image, logicalSize, pixelWidth, pixelHeight);
            GeometryRasterPathObserverForTesting?.Invoke("Composite");
            FrameRenderObsolescence.Check(isObsolete);
            var published = built.TryTransferToCache();
            GeometryRasterPathObserverForTesting?.Invoke(published ? "Published" : "StaleRegistrationRejected");
        }
        catch (Exception exception)
        {
            buildFailure = ExceptionDispatchInfo.Capture(exception);
        }

        try { built.Dispose(); }
        catch (Exception cleanupFailure)
        {
            FrameRenderObsolescence.Capture(ref buildFailure, cleanupFailure, isObsolete is not null);
            built.RetainFailedCleanupForRetry();
        }
        buildFailure?.Throw();
        return true;
    }

    private void DrawCanonicalGeometry(SkiaRenderFrame frame, GeometryTimingCapture? geometryTiming,
        Func<bool>? isObsolete)
    {
        CanonicalGeometryFallbackObserverForTesting?.Invoke();
        foreach (var item in _items)
        {
            FrameRenderObsolescence.Check(isObsolete);
            RenderStageObserverForTesting?.Invoke("DrawTileLayerSlice");
            _renderer.DrawTileLayerSlice(
                frame,
                item.Lease,
                item.Placement,
                item.DocumentLayerIndex,
                geometryTiming);
        }
    }

    private static bool TryPixelDimension(double physicalSize, out int dimension)
    {
        dimension = 0;
        if (!double.IsFinite(physicalSize) || physicalSize <= 0 || physicalSize > int.MaxValue)
            return false;
        var ceiling = Math.Ceiling(physicalSize);
        if (ceiling != physicalSize) return false;
        dimension = checked((int)ceiling);
        return dimension > 0;
    }

    private void RecordDrawEvent(R0InternalEventKind kind, R0RenderTiming? timing = null)
    {
        if (RequestCorrelationForTesting is not { } correlation)
            return;

        R0InternalEvent.TryWriteIfEnabled(
            correlation.EventQueue,
            kind,
            correlation.RequestKey,
            correlation.Generation,
            correlation.SubmissionRevision,
            HostingFrame.PresentationRevision,
            HostingFrame,
            timing);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Interlocked.Increment(ref _disposeCount);
        var ownsCleanup = false;
        var waitForCleanup = false;
        lock (_gate)
        {
            _disposeRequested = true;
            if (!_renderActive && !_cleanupClaimed)
            {
                _cleanupClaimed = true;
                ownsCleanup = true;
            }
            else if (_renderActive && CurrentRender.Value != this)
            {
                waitForCleanup = true;
            }
        }

        var failure = ownsCleanup
            ? RunCleanupAndPublish()
            : waitForCleanup
                ? _cleanupCompletion.Task.GetAwaiter().GetResult()
                : null;
        failure?.Throw();
    }

    private ExceptionDispatchInfo? RunCleanupAndPublish()
    {
        ExceptionDispatchInfo? first = null;
        IDisposable? category = null;
        void Continue(Action action)
        {
            try { action(); }
            catch (Exception exception) { first ??= ExceptionDispatchInfo.Capture(exception); }
        }
        try
        {
            Continue(() =>
                category = PreparedTileLease<SkiaPreparedTile>.BeginReleaseCategoryForTesting(
                    PreparedTileLeaseReleaseCategory.FrameOwnership));

            Continue(() => CleanupStageObserverForTesting?.Invoke("DisposeLabelPlan"));
            Continue(_labelPlan.Dispose);
            for (var index = _leases.Length - 1; index >= 0; index--)
            {
                var lease = _leases[index];
                Continue(() => CleanupStageObserverForTesting?.Invoke("DisposeTileLease"));
                Continue(lease.Dispose);
            }
            Continue(() =>
            {
                CleanupStageObserverForTesting?.Invoke("CompletePresentation");
                LabelPathPresentationScope? presentation;
                lock (_gate) presentation = _presentationScope;
                presentation?.CompletePresentation(
                    LabelPresentationTerminalReason.DisposedBeforeExecution);
            });
            Continue(() => category?.Dispose());
            return first;
        }
        finally
        {
            _cleanupCompletion.TrySetResult(first);
        }
    }
}
