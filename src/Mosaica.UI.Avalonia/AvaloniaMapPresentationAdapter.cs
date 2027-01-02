using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia;

internal enum MapPresentationMode
{
    Unclaimed,
    AdapterVacant,
    AdapterLive,
    Unavailable,
    Disposed,
}

// Borrowed pixels: the caller must pin Source for the entire lookup/capture.
internal sealed record ReadyImageDisplay(AcceptedFrameReference Source, SKImage Geometry, SKImage? Labels,
    ViewportSnapshot Target, RetainedImageTransform Transform, MapSnapshot Snapshot,
    PanPreviewDisplayEligibility Eligibility);

internal sealed record ReadyPreviewDisplay(PanPreviewImage Source, ViewportSnapshot Target,
    Rect Destination, MapSnapshot Snapshot, PanPreviewDisplayEligibility Eligibility);

internal sealed record PreviewRenderMapping(Rect Destination, PanPreviewDisplayEligibility Eligibility,
    PanPreviewDisplayEligibility SourceEligibility, Action? DrawSucceeded);

internal readonly record struct CandidatePreviewCaptureResult(
    AdapterFrameIdentity Identity, bool? Current, bool? Intersects, bool Published);

internal readonly record struct AdapterFrameIdentity(
    ulong SnapshotRevision,
    long SessionGeneration,
    long SubmissionRevision,
    long InvalidationSequence,
    bool IsComplete,
    int ItemCount,
    int LabelPlacementCount,
    IReadOnlyList<Guid> BindingIds)
{
    internal int Richness => checked(ItemCount + LabelPlacementCount);
}

internal sealed record AdapterFrameCandidate(
    MultiSourceMapFrame Frame,
    AdapterFrameIdentity Identity,
    AttributionSnapshot Attribution,
    MapSnapshot Snapshot);

internal sealed class AvaloniaMapPresentationAdapter : HostingInputOriginParticipant, IMapPresentationAdapter, IMapRelativeZoomInputAdapter, IMapWheelStepInputAdapter, IMapConditionalCameraInputAdapter, IMapTouchCameraInputAdapter, IMapZoomRangeInputAdapter
{
    private const int MaxPendingR0RequestKeys = R0CorrelationCollector.DefaultCapacity;
    private readonly record struct PendingR0Input(
        ulong InputSequence,
        MapCamera Camera,
        MapViewport Viewport,
        bool ExpectedCameraChange,
        bool ExpectedStateChange,
        R0RequestKey? RequestKey,
        bool ResultSeen = false,
        ulong? ResultRevision = null,
        bool Applied = false,
        ulong? AppliedRevision = null,
        bool LossRecorded = false,
        bool AwaitActual = false,
        bool CanChangeCamera = false,
        bool IsWheelStep = false,
        bool IsConditionalCamera = false);

    private readonly MapConditionalCameraInput _conditionalCameraInput = new();
    MapConditionalCameraInput IMapConditionalCameraInputAdapter.ConditionalCameraInput => _conditionalCameraInput;
    internal ConditionalCameraStart? ReadConditionalCameraStart() => _conditionalCameraInput.Read();
    private readonly MapTouchCameraInput _touchCameraInput = new();
    MapTouchCameraInput IMapTouchCameraInputAdapter.TouchCameraInput => _touchCameraInput;
    internal TouchCameraBasis? ReadTouchCameraBasis() => _touchCameraInput.Read();
    private readonly MapWheelStepInput _wheelStepInput = new();
    MapWheelStepInput IMapWheelStepInputAdapter.WheelStepInput => _wheelStepInput;
    internal WheelCameraVersion? ReadWheelVersion() => _wheelStepInput.ReadVersion();
    private readonly MapZoomRangeInput _zoomRangeInput = new();
    MapZoomRangeInput IMapZoomRangeInputAdapter.ZoomRangeInput => _zoomRangeInput;
    // The control's effective range; a bound model receives it in the same call.
    internal void SubmitZoomRange(MapZoomRange range) => _zoomRangeInput.Submit(range);
    internal void ValidateZoomRange(MapZoomRange range) => _zoomRangeInput.Validate(range);

    private readonly object _gate = new();
    private readonly MapControl _control;
    private readonly MultiSourceMapSession _session;
    private ulong? _acceptedRevision;
    private MapSnapshot? _snapshot;
    private MapContent? _content;
    private long _sessionGeneration;
    private ulong _inputSequence;
    private bool _inputExhausted;
    private bool _attached;
    private bool _stopped = true;
    private bool _sessionContentRetired = true;
    private MapContent? _sessionConfiguredContent;
    private MapSnapshot? _lastSuccessfullyAppliedSnapshot;
    // The last model change reported for an input, independent of R0 and of
    // whether its Apply has reached the UI yet. NoOp/Rejected inherit it.
    private (ulong Sequence, ulong Revision, MapCamera Camera, MapViewport Viewport)? _lastModelChange;
    internal MapSnapshot? LastSuccessfullyAppliedSnapshot { get { lock (_gate) return _lastSuccessfullyAppliedSnapshot; } }
    private bool _sessionContentReuseEligible;
    private bool _forceSetContentAfterFailedApply;
    private ulong? _activeApplyRevision;
    private ulong _rasterRevisionFloor;
    private long _applyAttempt;
    private bool _hasOutstandingPanBufferSubmission;
    private long? _committedPanViewportGeneration;
    private (ulong Input, long Generation)? _failedPanViewportRestore;
    private bool _disposed;
    private bool _unavailable;
    private int _disposeStarted;
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly AsyncLocal<AvaloniaMapPresentationAdapter?> DisposeContext = new();
    private Exception? _fault;
    private MapViewport? _lastInputViewport;
    private MapCamera? _r0PredictedCamera;
    private MapViewport? _r0PredictedViewport;
    private List<PendingR0Input>? _pendingR0Inputs;
    private ulong _retiredR0InputSequence;
    private MapSnapshot? _retainedR0SnapshotIdentity;
    private ulong? _retainedR0OriginSequence;
    private R0RequestKey? _retainedR0RequestKey;
    private IR0InternalEventQueue? _retainedR0EventQueue;
    private long? _panBufferGeneration;
    private enum ImageInputState { Suppressed, Pending, Changed }
    private ImageInputState _imageInputState;
    private HostingInputOriginResult? _imageInputResult;
    private MapSnapshot? _imageAppliedSnapshot;
    private PanPreviewDisplayEligibility? _imageEligibility;
    private sealed record DrawnMapping(AcceptedFrameLifetime Source, MapSnapshot Accepted,
        ViewportSnapshot Target, Size Visible, RetainedImageTransform Transform, bool ShowLabels, long Ordinal);
    private AcceptedFrameLifetime? _mappingSource;
    private DrawnMapping? _drawnMapping;
    private PanPreviewDisplayEligibility? _heldMappingEligibility;
    private long _mappingOrdinal;
    private sealed record PreviewContext(PanPreviewImage Source, MapSnapshot Accepted, Size Visible, LngLat? VisualCenter);
    private sealed record PreviewDrawnMapping(PreviewContext Context, Rect Destination, long Ordinal);
    private PreviewContext? _previewContext;
    private PreviewDrawnMapping? _previewDrawnMapping;
    private PanPreviewDisplayEligibility? _previewSourceEligibility;
    private PanPreviewDisplayEligibility? _previewHeldEligibility;
    private long _previewOrdinal;

    private void ClearPreviewDrawnMappingLocked()
    {
        _previewSourceEligibility?.Invalidate();
        _previewHeldEligibility?.Invalidate();
        _previewSourceEligibility = null;
        _previewHeldEligibility = null;
        _previewContext = null;
        _previewDrawnMapping = null;
        _previewOrdinal = 0;
    }

    internal void ClearPreviewDrawnMapping()
    {
        lock (_gate) ClearPreviewDrawnMappingLocked();
    }

    private void ClearDrawnMappingLocked()
    {
        _heldMappingEligibility?.Invalidate();
        _heldMappingEligibility = null;
        _drawnMapping = null;
        _mappingSource = null;
        _mappingOrdinal = 0;
    }

    internal void ClearDrawnMappingForPan()
    {
        lock (_gate) { ClearDrawnMappingLocked(); ClearPreviewDrawnMappingLocked(); }
    }

    private static bool SameMappingInputs(MapSnapshot a, MapSnapshot b) =>
        a.IsRunning && b.IsRunning && ReferenceEquals(a.Content, b.Content)
        && a.Viewport == b.Viewport && a.Overlays.Count == 0 && b.Overlays.Count == 0
        && a.VisibleSourceIds.SequenceEqual(b.VisibleSourceIds);

    private void RetireHeldMappingIfAlignedLocked()
    {
        if (_imageInputState == ImageInputState.Changed && _imageInputResult is { } result
            && _imageAppliedSnapshot is { } applied && result.InputSequence == _inputSequence
            && ReferenceEquals(applied, _snapshot) && ImageOriginMatches(applied, result))
        {
            _heldMappingEligibility?.Invalidate();
            _heldMappingEligibility = null;
            _previewHeldEligibility?.Invalidate();
            _previewHeldEligibility = null;
        }
    }

    internal AvaloniaMapPresentationAdapter(MapControl control, bool attached)
    {
        _control = control ?? throw new ArgumentNullException(nameof(control));
        _attached = attached;
        _session = new MultiSourceMapSession(CreateViewport(new MapCamera(new LngLat(0, 0), 0), new MapViewport(0, 0, 1)),
            coordinatorOptions: new TileLoadCoordinatorOptions
            {
                MaxOffscreenReadyTiles = RetainedTileCachePolicy.MaxOffscreenReadyTiles
            },
            enableRetainedTilePresentation: true,
            retainedTilePixelBudget: RetainedTileCachePolicy.TileImageBytes,
            retainedScenePixelBudget: RetainedTileCachePolicy.SceneProtectionBytes);
        _session.FrameInvalidated += OnFrameInvalidated;
    }

    // Origin acknowledgement is required for presentation correctness even
    // when R0 instrumentation (queues, predicted cameras and events) is off.
    protected override bool IsInputOriginTrackingEnabled => true;

    private void RevokeImageDisplayLocked()
    {
        _imageEligibility?.Invalidate();
        _imageEligibility = null;
    }

    private void SuppressImageInputLocked()
    {
        ClearDrawnMappingLocked();
        ClearPreviewDrawnMappingLocked();
        RevokeImageDisplayLocked();
        _imageInputState = ImageInputState.Suppressed;
        _imageInputResult = null;
        _imageAppliedSnapshot = null;
    }

    internal void RevokeRetainedImageDisplay()
    {
        lock (_gate) { RevokeImageDisplayLocked(); ClearDrawnMappingLocked(); ClearPreviewDrawnMappingLocked(); }
    }

    // Called only on the UI thread after the handler's successful-draw Post has
    // passed the control's epoch/revision test. No adapter callback runs on composition.
    internal void RecordCompositionDrawn(object resource, MapSnapshot? accepted,
        PresentationPacket packet, PresentationDrawn drawn, LngLat? visualCenter)
    {
        if (accepted is null) return;
        lock (_gate)
        {
            if (_disposed || _unavailable || !_attached || _stopped) return;
            if (resource is AcceptedFrameLifetime lifetime)
            {
                _mappingSource = lifetime;
                var target = new ViewportSnapshot(new CameraState(drawn.Position.Center, drawn.Position.Zoom, 0, Insets.Zero),
                    new ViewportMetrics(drawn.Position.LogicalSize, drawn.Position.DeviceScale));
                var rect = packet.Destination;
                if (packet.Stamp != drawn.Stamp) return; // never combine another revision's crop with this Post
                var ratio = rect.Width / packet.Source.Width;
                var fullDestination = new Rect(rect.X - packet.Source.X * ratio, rect.Y - packet.Source.Y * ratio,
                    lifetime.Frame.Viewport.Metrics.PhysicalSize.Width * ratio,
                    lifetime.Frame.Viewport.Metrics.PhysicalSize.Height * ratio);
                _drawnMapping = new(lifetime, accepted, target,
                    new Size(drawn.Position.LogicalSize.Width, drawn.Position.LogicalSize.Height),
                    new(fullDestination, target.Camera.Zoom), packet.ShowLabels, drawn.Stamp.Revision);
                _heldMappingEligibility ??= new PanPreviewDisplayEligibility();
            }
            else if (resource is PanPreviewImage preview)
            {
                if (packet.Stamp != drawn.Stamp) return;
                var visible = new Size(drawn.Position.LogicalSize.Width, drawn.Position.LogicalSize.Height);
                var context = _previewContext;
                if (context is null || !ReferenceEquals(context.Source, preview))
                    _previewContext = context = new(preview, accepted, visible, visualCenter);
                var rect = packet.Destination;
                _previewDrawnMapping = new(context, new Rect(rect.X, rect.Y, rect.Width, rect.Height), drawn.Stamp.Revision);
                _previewHeldEligibility ??= new PanPreviewDisplayEligibility();
            }
        }
    }

    // An overlay change can replace the input's snapshot before it is applied. The
    // later snapshot has no origin, but still shows the camera this input resolved to.
    private static bool ImageOriginMatches(MapSnapshot snapshot, HostingInputOriginResult result) =>
        (TryReadOrigin(snapshot, out var origin)
            ? origin.InputSequence == result.InputSequence && snapshot.Revision == result.Revision
            : snapshot.Revision > result.Revision)
        && snapshot.Camera == result.Camera && snapshot.Viewport == result.Viewport;

    // The input whose camera this snapshot shows, also after an overlay change replaced it.
    internal ulong? ResolvedInputOf(MapSnapshot snapshot)
    {
        lock (_gate)
            return snapshot.InputOriginSequence ?? (_lastModelChange is { } last && snapshot.Revision > last.Revision
                && snapshot.Camera == last.Camera && snapshot.Viewport == last.Viewport ? last.Sequence : null);
    }

    private bool AppliesCurrentImageInputLocked(MapSnapshot snapshot) => ResolvedInputOf(snapshot) == _inputSequence;

    internal bool AppliesCurrentImageInput(MapSnapshot snapshot)
    {
        lock (_gate) return AppliesCurrentImageInputLocked(snapshot);
    }

    private void HandleImageInputResult(HostingInputOriginResult result)
    {
        lock (_gate)
        {
            if (_disposed || _unavailable || !_attached || _stopped
                || result.InputSequence != _inputSequence)
                return;
            if (_imageInputState == ImageInputState.Suppressed)
            {
                // Display eligibility can already be revoked by apply, while
                // the immutable Single still needs its matching input result.
            }
            else if (result.Outcome == HostingInputOriginOutcome.Superseded && _imageAppliedSnapshot is null
                && _imageInputResult is { } changed && changed.Revision == result.Revision)
            {
                // The input did change the map. Apply decides whether its replacement keeps the camera.
            }
            else if (result.Outcome != HostingInputOriginOutcome.Changed
                || (_imageInputResult is { } prior && prior != result)
                || (_imageAppliedSnapshot is { } applied && applied.Revision >= result.Revision
                    && !ImageOriginMatches(applied, result)))
                SuppressImageInputLocked();
            else
            {
                _imageInputResult = result;
                _imageInputState = ImageInputState.Changed;
                RetireHeldMappingIfAlignedLocked();
            }
        }
        Dispatcher.UIThread.Post(() =>
        {
            lock (_gate)
            {
                if (_disposed || _unavailable || !_attached || _stopped) return;
                if (result.InputSequence != _inputSequence) return;
            }
            _control.ResolveSingleInput(result);
            _control.RequestAdapterInvalidate();
        });
    }

    internal FrameDrawOperation? TryCreateRetainedImagePresentation(
        AcceptedFrameReference reference, MapSnapshot? accepted, Size visible,
        FrameTraceContext? trace, Action<FrameTraceRecord>? sink)
    {
        lock (_gate)
        {
            var display = TryGetReadyImageDisplay(reference, accepted, visible);
            if (display is not null)
            {
                _heldMappingEligibility?.Invalidate();
                _heldMappingEligibility = null;
                Action? succeeded = null;
                if (_mappingOrdinal < long.MaxValue)
                {
                    var source = reference.Lifetime;
                    if (!ReferenceEquals(_mappingSource, source))
                    {
                        ClearDrawnMappingLocked();
                        _mappingSource = source;
                    }
                    var ordinal = ++_mappingOrdinal;
                    var sequence = _inputSequence;
                    var targetSnapshot = display.Snapshot;
                    var token = display.Eligibility;
                    var mapping = new DrawnMapping(source, accepted!, display.Target, visible, display.Transform,
                        display.Labels is not null, ordinal);
                    succeeded = () =>
                    {
                        lock (_gate)
                        {
                            if (ReferenceEquals(_mappingSource, source) && sequence == _inputSequence
                                && IsImageTargetCurrent(targetSnapshot, token)
                                && (_drawnMapping is null || ordinal > _drawnMapping.Ordinal))
                                _drawnMapping = mapping;
                        }
                    };
                }
                return new FrameDrawOperation(reference, new SizeD(visible.Width, visible.Height),
                    trace, sink, display.Geometry, display.Transform, display.Eligibility, display.Labels,
                    imageDrawSucceeded: succeeded);
            }
            if (_drawnMapping is not { } held || _heldMappingEligibility is not { } eligibility
                || !eligibility.IsEligible || !ReferenceEquals(held.Source, reference.Lifetime)
                || _disposed || _unavailable || !_attached || _stopped || _snapshot is null || accepted is null
                || _imageInputState == ImageInputState.Suppressed || held.Visible != visible
                || !SameMappingInputs(held.Accepted, accepted) || !SameMappingInputs(held.Accepted, _snapshot)
                || !reference.TryGetReadyImages(out var image, out var labels)
                || (held.ShowLabels && labels is null)) return null;
            return new FrameDrawOperation(reference, new SizeD(visible.Width, visible.Height),
                trace, sink, image, held.Transform, eligibility, held.ShowLabels ? labels : null);
        }
    }

    internal ReadyImageDisplay? TryGetReadyImageDisplay(
        AcceptedFrameReference reference, MapSnapshot? accepted, Size visible, bool compositionWheel = false)
    {
        lock (_gate)
        {
            if (!TryGetImageTargetLocked(accepted, visible, out var target, compositionWheel)
                || !reference.TryGetReadyImages(out var image, out var labels)) return null;
            var viewport = CreateViewport(target!.Camera, target.Viewport);
            if (!RetainedImageTransform.TryCreate(reference.Frame.Viewport, viewport, out var transform,
                    allowExtendedZoom: true)
                || !transform.Intersects(visible)) return null;
            _imageEligibility ??= new PanPreviewDisplayEligibility();
            return new ReadyImageDisplay(reference, image!,
                Math.Abs(viewport.Camera.Zoom - reference.Frame.Viewport.Camera.Zoom) <= 1 ? labels : null,
                viewport, transform, target, _imageEligibility);
        }
    }

    internal bool TryGetCompositionImagePlacement(AcceptedFrameReference reference,
        MapSnapshot? accepted, Size visible, out RetainedImageTransform? transform) =>
        TryGetCompositionImagePlacement(reference, accepted, visible, out transform, out _);

    // `eligibility` is the revocable right that proves the placement: the ready
    // display's, or the held mapping's.
    internal bool TryGetCompositionImagePlacement(AcceptedFrameReference reference,
        MapSnapshot? accepted, Size visible, out RetainedImageTransform? transform,
        out PanPreviewDisplayEligibility? eligibility)
    {
        lock (_gate)
        {
            transform = null;
            eligibility = null;
            var current = TryGetReadyImageDisplay(reference, accepted, visible);
            if (current is not null) { transform = current.Transform; eligibility = current.Eligibility; return true; }
            if (_drawnMapping is not { } held || _heldMappingEligibility is not { IsEligible: true }
                || !ReferenceEquals(held.Source, reference.Lifetime) || _disposed || _unavailable || !_attached || _stopped
                || _imageInputState == ImageInputState.Suppressed || held.Visible != visible
                || accepted is null || _snapshot is null || !SameMappingInputs(held.Accepted, accepted)
                || !SameMappingInputs(held.Accepted, _snapshot)) return false;
            transform = held.Transform;
            eligibility = _heldMappingEligibility;
            return true;
        }
    }

    internal Rect? TryGetCompositionPreviewPlacement(PanPreviewImage preview, MapSnapshot? accepted,
        Size visible, LngLat? visualCenter)
    {
        lock (_gate)
        {
            if (_disposed || _unavailable || !_attached || _stopped || accepted is null
                || _snapshot is null || !SameMappingInputs(accepted, _snapshot) || !preview.IsDisplayEligible)
                return null;
            if (_previewContext is not { } context || !ReferenceEquals(context.Source, preview)
                || !ReferenceEquals(context.Accepted, accepted) || context.Visible != visible || context.VisualCenter != visualCenter)
            {
                ClearPreviewDrawnMappingLocked();
                _previewContext = context = new(preview, accepted, visible, visualCenter);
            }
            if (TryGetPreviewDisplay(preview, accepted, visible, visualCenter) is { } display)
                return display.Destination;
            return _previewDrawnMapping is { } held && ReferenceEquals(held.Context, context)
                && _previewHeldEligibility is { IsEligible: true } && _imageInputState != ImageInputState.Suppressed
                ? held.Destination : null;
        }
    }

    private bool TryGetImageTargetLocked(MapSnapshot? accepted, Size visible, out MapSnapshot? target,
        bool compositionWheel = false, bool forDragContinuation = false)
    {
        target = _imageAppliedSnapshot;
        if (_disposed || _unavailable || !_attached || _stopped
            || _imageInputState != ImageInputState.Changed
            || _imageInputResult is not { } result || result.InputSequence != _inputSequence
            || target is null || !(compositionWheel ? IsRasterSnapshotCurrentLocked(target) : ReferenceEquals(target, _snapshot))
            || !ImageOriginMatches(target, result) || accepted is null
            || target.Viewport.Width != visible.Width || target.Viewport.Height != visible.Height)
            return false;
        if (forDragContinuation) return accepted.SameMapPreviewInputs(target);
        return ReferenceEquals(accepted.Content, target.Content)
            && (compositionWheel || accepted.Overlays.Count == 0 && target.Overlays.Count == 0)
            && accepted.Viewport == target.Viewport
            && accepted.VisibleSourceIds.SequenceEqual(target.VisibleSourceIds);
    }

    internal ReadyPreviewDisplay? TryGetPreviewDisplay(PanPreviewImage preview, MapSnapshot? accepted, Size visible,
        LngLat? visualCenter, bool forDragContinuation = false)
    {
        lock (_gate)
        {
            if (!TryGetImageTargetLocked(accepted, visible, out var target, forDragContinuation: forDragContinuation)
                || !preview.IsDisplayEligible) return null;
            // A press during a pending wheel follows the picture the compositor actually drew.
            if (forDragContinuation && target!.Overlays.Count != 0 && preview.Viewport.Camera.Zoom != target.Camera.Zoom)
                return null;
            var viewport = CreateViewport(target!.Camera, target.Viewport);
            // Pixels keep their captured world origin. The target camera already
            // includes the pan, so replacing this origin with visualCenter would
            // cancel that translation when the pointer is released.
            var source = preview.Viewport;
            if (!RetainedImageTransform.TryCreate(source, viewport, out var transform, allowExtendedZoom: true)) return null;
            var scale = transform.Destination.Width / preview.Viewport.Metrics.LogicalSize.Width;
            var pixels = preview.RasterBounds;
            var rect = new Rect(transform.Destination.X + pixels.X * scale,
                transform.Destination.Y + pixels.Y * scale, pixels.Width * scale, pixels.Height * scale);
            if (!new RetainedImageTransform(rect, viewport.Camera.Zoom).Intersects(visible)) return null;
            _imageEligibility ??= new PanPreviewDisplayEligibility();
            return new ReadyPreviewDisplay(preview, viewport, rect, target, _imageEligibility);
        }
    }

    // Render-only: a held rectangle never masquerades as a current capture target.
    internal PreviewRenderMapping? TryGetPreviewRenderMapping(PanPreviewImage preview, MapSnapshot? accepted,
        Size visible, LngLat? visualCenter)
    {
        lock (_gate)
        {
            if (_disposed || _unavailable || !_attached || _stopped || accepted is null
                || _snapshot is null || !SameMappingInputs(accepted, _snapshot) || !preview.IsDisplayEligible)
                return null;
            if (_previewContext is not { } context || !ReferenceEquals(context.Source, preview)
                || !ReferenceEquals(context.Accepted, accepted) || context.Visible != visible || context.VisualCenter != visualCenter)
            {
                ClearPreviewDrawnMappingLocked();
                _previewContext = context = new PreviewContext(preview, accepted, visible, visualCenter);
                _previewSourceEligibility = new PanPreviewDisplayEligibility();
            }
            var sourceToken = _previewSourceEligibility!;
            var display = TryGetPreviewDisplay(preview, accepted, visible, visualCenter);
            if (display is not null)
            {
                _previewHeldEligibility?.Invalidate();
                _previewHeldEligibility = null;
                Action? succeeded = null;
                if (_previewOrdinal < long.MaxValue)
                {
                    var ordinal = ++_previewOrdinal;
                    var sequence = _inputSequence;
                    var snapshot = display.Snapshot;
                    var targetToken = display.Eligibility;
                    var destination = display.Destination;
                    succeeded = () =>
                    {
                        lock (_gate)
                        {
                            if (ReferenceEquals(_previewContext, context) && sourceToken.IsEligible
                                && sequence == _inputSequence && IsImageTargetCurrent(snapshot, targetToken)
                                && (_previewDrawnMapping is null || ordinal > _previewDrawnMapping.Ordinal))
                                _previewDrawnMapping = new PreviewDrawnMapping(context, destination, ordinal);
                        }
                    };
                }
                return new PreviewRenderMapping(display.Destination, display.Eligibility, sourceToken, succeeded);
            }
            if (_previewDrawnMapping is { } held && ReferenceEquals(held.Context, context)
                && _previewHeldEligibility is { IsEligible: true } heldToken
                && _imageInputState != ImageInputState.Suppressed)
                return new PreviewRenderMapping(held.Destination, heldToken, sourceToken, null);
            return null;
        }
    }

    internal bool IsReadyImageDisplayCurrent(ReadyImageDisplay display)
        => IsImageTargetCurrent(display.Snapshot, display.Eligibility);

    internal bool IsPreviewDisplayCurrent(ReadyPreviewDisplay display)
        => IsImageTargetCurrent(display.Snapshot, display.Eligibility);

    internal bool IsImageTargetCurrent(MapSnapshot snapshot, PanPreviewDisplayEligibility eligibility)
    {
        lock (_gate)
            return !_disposed && !_unavailable && !_stopped && _attached
                && IsRasterSnapshotCurrentLocked(snapshot)
                && _imageAppliedSnapshot is not null
                && _imageInputState == ImageInputState.Changed
                && _imageInputResult is { } result && result.InputSequence == _inputSequence
                && ImageOriginMatches(snapshot, result) && eligibility.IsEligible;
    }

    protected override void OnHostingInputOriginResult(HostingInputOriginResult result)
    {
        BeforeInputOriginResultForTesting?.Invoke(result);
        RecordHoldInputResult(result);
        if (result.Outcome is not HostingInputOriginOutcome.Changed)
            _control.RetireFailedPressInput(this, result.InputSequence);
        HandleImageInputResult(result);
        var lossCount = 0L;
        lock (_gate)
        {
            if (!_control.IsR0CorrelationEnabled) return;
            var index = FindPendingR0InputLocked(result.InputSequence);
            if (index < 0)
            {
                if (!RetainedR0CorrelationMatchesResultLocked(result))
                {
                    lossCount = RetireRetainedR0CorrelationForOriginLocked(result.InputSequence);
                    if (result.InputSequence > _retiredR0InputSequence)
                    {
                        _retiredR0InputSequence = result.InputSequence;
                        lossCount = Math.Max(lossCount, 1);
                    }
                }
            }
            else
            {
                var pending = _pendingR0Inputs![index];
                switch (result.Outcome)
                {
                    case HostingInputOriginOutcome.Changed:
                        pending = ResolveR0ActualLocked(pending, result, ref lossCount);
                        _pendingR0Inputs[index] = pending;
                        if (!pending.ExpectedStateChange
                            || result.Camera != pending.Camera || result.Viewport != pending.Viewport
                            || pending.ResultSeen && pending.ResultRevision != result.Revision
                            || pending.Applied && pending.AppliedRevision != result.Revision)
                        {
                            lossCount += RetirePendingR0InputAsLossLocked(index, force: true);
                        }
                        else if (pending.ResultSeen)
                        {
                            // Duplicate notification for the same immutable origin is idempotent.
                        }
                        else
                        {
                            pending = pending with { ResultSeen = true, ResultRevision = result.Revision };
                            if (pending.Applied)
                                RetirePendingR0InputLocked(index);
                            else
                                _pendingR0Inputs[index] = pending;
                        }
                        break;
                    case HostingInputOriginOutcome.NoOp:
                        if (pending.AwaitActual)
                            RetirePendingR0InputLocked(index);
                        else
                            lossCount += RetirePendingR0InputAsLossLocked(index, force: false);
                        break;
                    case HostingInputOriginOutcome.Rejected:
                        if (pending.IsConditionalCamera && pending.AwaitActual && !pending.ResultSeen
                            && !pending.Applied && pending.RequestKey is null
                            && result.RejectionReason is InputRejectionReason.ConditionalCameraVersionMismatch
                                or InputRejectionReason.ConditionalCameraCancelledBeforeSend)
                            RetirePendingR0InputLocked(index);
                        else
                            lossCount += RetirePendingR0InputAsLossLocked(index, force: true);
                        break;
                    case HostingInputOriginOutcome.Superseded:
                        if (pending.Applied)
                            lossCount += RetirePendingR0InputAsLossLocked(index, force: true);
                        else
                        {
                            var inputSequence = pending.InputSequence;
                            RetirePendingR0InputLocked(index);
                            lossCount += RetireRetainedR0CorrelationForOriginLocked(inputSequence);
                        }
                        break;
                    default:
                        lossCount += RetirePendingR0InputAsLossLocked(index, force: true);
                        break;
                }
            }
        }
        if (lossCount > 0) _control.RecordR0RequestCorrelationLoss(lossCount);
    }

    private void RecordHoldInputResult(HostingInputOriginResult result)
    {
        ulong required;
        ulong? origin;
        MapCamera camera;
        MapViewport viewport;
        lock (_gate)
        {
            if (result.Outcome == HostingInputOriginOutcome.Changed
                && (_lastModelChange is not { } last || result.Revision >= last.Revision))
                _lastModelChange = (result.InputSequence, result.Revision, result.Camera, result.Viewport);
            if (_disposed || _unavailable || !_attached || _stopped || result.InputSequence != _inputSequence) return;
            if (result.Outcome == HostingInputOriginOutcome.Superseded
                || result.Outcome is HostingInputOriginOutcome.NoOp or HostingInputOriginOutcome.Rejected
                    && _lastModelChange is null && _lastSuccessfullyAppliedSnapshot is null)
            {
                PostHoldInputUnresolved(result.InputSequence);
                return;
            }
            switch (result.Outcome)
            {
                case HostingInputOriginOutcome.Changed:
                    (required, origin, camera, viewport) = (result.Revision, result.InputSequence, result.Camera, result.Viewport);
                    break;
                case HostingInputOriginOutcome.NoOp or HostingInputOriginOutcome.Rejected:
                    if (_lastModelChange is { } change)
                        (required, origin, camera, viewport) = (change.Revision, change.Sequence, change.Camera, change.Viewport);
                    else if (_lastSuccessfullyAppliedSnapshot is { } applied)
                        (required, origin, camera, viewport) = (applied.Revision, applied.InputOriginSequence, applied.Camera, applied.Viewport);
                    else return;
                    break;
                default:
                    return;
            }
        }
        var sequence = result.InputSequence;
        var restorePanViewport = result.Outcome is HostingInputOriginOutcome.NoOp or HostingInputOriginOutcome.Rejected;
        Dispatcher.UIThread.Post(() =>
        {
            lock (_gate)
                if (_disposed || _unavailable || !_attached || _stopped || sequence != _inputSequence) return;
            if (restorePanViewport) _control.RestoreCommittedPanViewport(this, sequence);
            _control.OnHoldInputResolved(this, sequence, required, origin, camera, viewport);
        });
    }

    private void PostHoldInputUnresolved(ulong sequence) =>
        Dispatcher.UIThread.Post(() => _control.OnHoldInputUnresolved(this, sequence));

    protected override void OnHostingInputOriginCallbackFailure(ulong inputSequence)
    {
        PostHoldInputUnresolved(inputSequence);
        _control.RetireFailedPressInput(this, inputSequence);
        var lossCount = 0L;
        lock (_gate)
        {
            if (inputSequence == _inputSequence) SuppressImageInputLocked();
            if (!_control.IsR0CorrelationEnabled) return;
            var index = FindPendingR0InputLocked(inputSequence);
            if (index >= 0)
            {
                lossCount += RetirePendingR0InputAsLossLocked(index, force: true);
            }
            else
            {
                lossCount = RetireRetainedR0CorrelationForOriginLocked(inputSequence);
                if (inputSequence > _retiredR0InputSequence)
                {
                    _retiredR0InputSequence = inputSequence;
                    lossCount = Math.Max(lossCount, 1);
                }
            }
        }
        if (lossCount > 0) _control.RecordR0RequestCorrelationLoss(lossCount);
    }

    public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated;
    public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested;
    public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested;
    public event EventHandler<MapRelativeZoomRequestedEventArgs>? RelativeZoomRequested;

    internal ulong? AcceptedRevision { get { lock (_gate) return _acceptedRevision; } }
    internal bool IsInputEnabled { get { lock (_gate) return !_disposed && !_unavailable && _attached && !_stopped && _snapshot?.IsRunning == true; } }
    internal bool IsAttachedForTesting { get { lock (_gate) return _attached; } }
    internal int BranchCount => _session.BranchCount;
    internal MultiSourceMapSession SessionForTesting => _session;
    internal (MapSnapshot? SnapshotIdentity, ulong? OriginSequence, R0RequestKey? RequestKey)
        RetainedR0CorrelationForTesting
    {
        get
        {
            lock (_gate)
                return (_retainedR0SnapshotIdentity, _retainedR0OriginSequence, _retainedR0RequestKey);
        }
    }
    internal AcceptedFrameLifetime? TryCreateFrameLifetimeForTesting()
    {
        var frame = _session.TryAcquireFrame();
        return frame is null ? null : new AcceptedFrameLifetime(frame);
    }
    internal bool IsSessionRunningForTesting => _session.IsRunningForTesting;
    internal ulong InputSequenceForTesting { get { lock (_gate) return _inputSequence; } }
    internal int PendingR0InputCountForTesting { get { lock (_gate) return _pendingR0Inputs?.Count ?? 0; } }
    internal bool IsStoppedForTesting { get { lock (_gate) return _stopped; } }
    internal long SessionGenerationForTesting { get { lock (_gate) return _sessionGeneration; } }
    internal long CurrentSessionGenerationForTesting => _session.Generation;
    internal long SessionSubmissionRevisionForTesting => _session.SubmissionRevision;
    internal AdapterFrameIdentity GetFrameTraceRequestIdentity()
    {
        lock (_gate)
        {
            if (FrameTraceRequestIdentityOverrideForTesting is { } overridden)
                return overridden;
            return new AdapterFrameIdentity(
                _snapshot?.Revision ?? _acceptedRevision ?? 0,
                _sessionGeneration,
                _session.SubmissionRevision,
                0,
                false,
                0,
                0,
                Array.Empty<Guid>());
        }
    }
    internal AdapterFrameIdentity? FrameTraceRequestIdentityOverrideForTesting { get; set; }
    internal bool IsGateEnteredForTesting => Monitor.IsEntered(_gate);
    internal Func<bool>? AllowFrameCandidateAcquisitionForTesting { get; set; }
    internal Action? BeforeSynchronousFrameCandidateAcquisitionForTesting { get; set; }
    internal Action<AcquisitionRequest>? BeforeRequestedFrameForTesting { get; set; }
    internal Action? AfterFrameAcquiredForTesting { get; set; }
    internal Action? RejectedFrameDisposeObserverForTesting { get; set; }
    internal int LastRejectedFrameDisposeCountForTesting { get; private set; }
    internal Func<Task>? BeforeSessionDisposeForTesting { get; set; }
    internal Exception? FaultForTesting { get { lock (_gate) return _fault; } }
    internal MapSnapshot? SnapshotForTesting { get { lock (_gate) return _snapshot; } }
    // Observes the R0 predicted target camera of each input (called under the adapter gate).
    internal Action<MapCamera>? R0PredictionObserverForTesting { get; set; }
    internal MapSnapshot? SnapshotForPanRelease { get { lock (_gate) return _snapshot; } }
    internal Action<MapSnapshot>? BeforeApplyOnUiForTesting { get; set; }
    internal Action<HostingInputOriginResult>? BeforeInputOriginResultForTesting { get; set; }
    internal Action? BeforeTouchSendForTesting { get; set; }
    internal ViewportSnapshot SessionViewportForTesting => _session.ViewportForTesting;

    internal void DeliverInputOriginResultForTesting(HostingInputOriginResult result) =>
        OnHostingInputOriginResult(result);

    internal void DeliverInputOriginCallbackFailureForTesting(ulong sequence) =>
        OnHostingInputOriginCallbackFailure(sequence);

    internal void SetInputSequenceForTesting(ulong value)
    {
        lock (_gate)
        {
            _inputSequence = value;
            _inputExhausted = false;
        }
    }

    internal void DeliverInvalidationForTesting(long generation, long submissionRevision, long sequence) =>
        OnFrameInvalidated(this, new MultiSourceFrameInvalidatedEventArgs(generation, submissionRevision, sequence));

    internal void RetireAcceptedContentForTesting()
    {
        lock (_gate)
        {
            _acceptedRevision = null;
            _content = null;
        }
    }

    public async ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        await DispatchAsync(() => ApplyOnUi(snapshot, cancellationToken)).ConfigureAwait(false);
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await DispatchAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfUnavailable();
            long lostOrigins;
            lock (_gate)
            {
                _stopped = true;
                SuppressImageInputLocked();
                _sessionContentRetired = true;
                AdvanceApplyAttemptLocked();
                ClearSessionContentReuseLocked();
                lostOrigins = RetirePendingR0InputsLocked();
                ClearRetainedR0CorrelationLocked();
            }
            if (lostOrigins > 0) _control.RecordR0RequestCorrelationLoss(lostOrigins);
            _control.CancelDoubleClickCandidate();
            if (!_control.EndPanInertia(commit: false)) _control.ResetWheelInput();
            _session.Stop();
            _control.RetireAdapterFrame();
        }).ConfigureAwait(false);
    }

    internal void SetAttached(bool attached)
    {
        if (!attached)
        {
            _control.CancelDoubleClickCandidate();
            _control.ClearPendingPanCenter();
            _control.OnCompositionAdapterAttachmentChanged(false);
        }
        if (!attached && _control.TryAbortAdapterTransactionForDetach())
        {
            // The detach abort restores the last accepted frame/capture and
            // retires only the compositor operation.  Do not expose the
            // desired snapshot while the control is detached.
        }

        MapSnapshot? acceptedSnapshot = null;
        lock (_gate)
        {
            if (_disposed || _unavailable) return;
            _attached = attached;
            if (!attached) SuppressImageInputLocked();
            if (attached && !_stopped)
                acceptedSnapshot = _control.AdapterAcceptedSnapshotForTesting;
        }
        if (attached) _control.OnCompositionAdapterAttachmentChanged(true);
        if (!attached)
        {
            _control.RetireAdapterOverlay();
        }
        else if (acceptedSnapshot is not null)
        {
            _control.RestoreAcceptedAdapterOverlay(acceptedSnapshot);
        }
        else if (!_control.IsAttachedToVisualTreeForTesting)
        {
            _control.RestorePendingAdapterOverlayForTesting();
        }
        else
        {
            // A first candidate has not been accepted yet.  Loading
            // attribution is allowed, but an overlay has no base frame to
            // belong to and therefore stays hidden.
            _control.RetireAdapterOverlay();
        }
    }

    internal bool RequestCamera(MapCamera camera) =>
        EmitInput(camera, null, null);

    // The app changed Center or Zoom: the shown picture follows at once, like a wheel step.
    internal bool RequestAppCamera(MapCamera camera) =>
        EmitInput(camera, null, null, appCamera: true);

    internal bool RequestReleaseCamera(MapCamera camera) =>
        EmitInput(camera, null, null, ordinaryRelease: true);

    internal bool RequestViewport(MapViewport viewport) =>
        EmitInput(null, viewport, null);

    // True when this viewport is the adapter's latest viewport input, either
    // because it was just sent or because it was already current. False when
    // the adapter refused it, for example before the session has started.
    internal bool HoldsViewport(MapViewport viewport)
    {
        lock (_gate) return _lastInputViewport == viewport;
    }

    internal bool RequestRelativeZoom(double zoomDelta, ScreenPoint anchor)
    {
        if (!double.IsFinite(zoomDelta)) throw new ArgumentOutOfRangeException(nameof(zoomDelta));
        if (!double.IsFinite(anchor.X) || !double.IsFinite(anchor.Y))
            throw new ArgumentOutOfRangeException(nameof(anchor));
        return EmitInput(null, null, (zoomDelta, anchor));
    }

    internal WheelStepResult? RequestWheelSteps(WheelStepRequest request)
    {
        if (!_wheelStepInput.IsBound) return null;
        WheelStepResult? result = null;
        EmitInput(null, null, null, wheel: request, onWheelResult: value => result = value);
        return result;
    }

    internal ConditionalCameraResult? RequestConditionalPanRelease(ConditionalCameraRequest frame, Func<bool> stillCurrent)
    {
        ConditionalCameraResult? result = null;
        EmitInput(null, null, null, ordinaryRelease: true, conditionalCamera: frame, conditionalStillCurrent: stillCurrent,
            onConditionalResult: value => result = value);
        return result;
    }

    internal TouchCameraResult? RequestTouchCamera(TouchCameraRequest request, Func<bool> stillCurrent)
    {
        TouchCameraResult? result = null;
        EmitInput(null, null, null, conditionalStillCurrent: stillCurrent, touch: request,
            onTouchResult: value => result = value);
        return result;
    }

    internal bool IsCurrentPanBufferCenter(LngLat center)
    {
        var camera = _session.ViewportForTesting.Camera;
        var target = WebMercator.Project(center);
        var worldWidth = 2 * WebMercator.WorldExtentMeters;
        var dx = target.X - camera.CenterWorld.X;
        dx -= Math.Round(dx / worldWidth) * worldWidth;
        // A pointer round trip can differ by a few floating-point ulps.
        var epsilon = worldWidth / (512 * Math.Pow(2, camera.Zoom)) * 1e-6;
        return Math.Abs(dx) <= epsilon && Math.Abs(target.Y - camera.CenterWorld.Y) <= epsilon;
    }

    internal bool RestoreCommittedPanViewport(ulong sequence, out bool failed)
    {
        failed = false;
        MapSnapshot snapshot;
        lock (_gate)
        {
            if (_disposed || _unavailable || _stopped || !_attached || sequence != _inputSequence
                || _activeApplyRevision is not null || !_hasOutstandingPanBufferSubmission
                || _failedPanViewportRestore == (sequence, _sessionGeneration)
                || _snapshot is not { IsRunning: true } current
                || !ReferenceEquals(current, _lastSuccessfullyAppliedSnapshot)) return false;
            snapshot = current;
        }

        // This is a formal frame at the committed camera, using the existing content.
        try
        {
            if (!IsCurrentPanBufferCenter(snapshot.Camera.Center))
                _session.SetViewport(PanBufferViewport.Create(snapshot));
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            RecordRenderStageFault(exception);
            lock (_gate) _failedPanViewportRestore = (sequence, _sessionGeneration);
            failed = true;
            return false;
        }
        lock (_gate)
        {
            _sessionGeneration = _session.Generation;
            _panBufferGeneration = null;
            _hasOutstandingPanBufferSubmission = false;
            _committedPanViewportGeneration = _sessionGeneration;
        }
        return true;
    }

    internal bool IsCommittedPanViewportFrame(AdapterFrameIdentity identity)
    {
        lock (_gate)
            return identity.IsComplete && identity.SessionGeneration == _committedPanViewportGeneration
                && IsFrameCurrentLocked(identity);
    }

    internal bool RequestPanBuffer(LngLat center, Func<bool>? deferredStillCurrent = null, bool renewPresentation = false)
    {
        MapSnapshot? snapshot;
        lock (_gate)
        {
            if (_disposed || _unavailable || _stopped || !_attached || _panBufferGeneration is not null)
                return false;
            snapshot = _snapshot;
        }
        if (snapshot?.Content is null) return false;
        var viewport = PanBufferViewport.Create(
            new MapCamera(center, snapshot.Camera.Zoom), snapshot.Viewport, snapshot.Content);
        _control.RetainTemporaryPanPreviewForPanBuffer(keepDisjointBasis: deferredStillCurrent is not null);
        // Preview retirement can synchronously call the composition sink.
        if (deferredStillCurrent is not null && !deferredStillCurrent()) return false;
        _session.SetViewportWithCorrelation(viewport, default, renewPresentation: renewPresentation);
        lock (_gate)
        {
            _sessionGeneration = _session.Generation;
            _panBufferGeneration = _sessionGeneration;
            _hasOutstandingPanBufferSubmission = true;
            _committedPanViewportGeneration = null;
        }
        return true;
    }

    internal bool IsPanBufferCandidate(AdapterFrameCandidate candidate)
    {
        lock (_gate)
            return _panBufferGeneration == candidate.Identity.SessionGeneration
                && candidate.Identity.IsComplete
                && IsPanRasterCurrentLocked(candidate);
    }

    internal bool IsPanRasterCurrent(AdapterFrameCandidate candidate)
    {
        lock (_gate) return IsPanRasterCurrentLocked(candidate);
    }

    private bool IsPanRasterCurrentLocked(AdapterFrameCandidate candidate) =>
        _snapshot is { } current && candidate.Snapshot.SameMapPosition(current)
        && IsFrameCurrentLocked(candidate.Identity, requireRevision: false);

    internal void CompletePanBufferCandidate(long generation)
    {
        lock (_gate)
            if (_panBufferGeneration == generation) _panBufferGeneration = null;
    }

    internal long? PanBufferGenerationForTesting { get { lock (_gate) return _panBufferGeneration; } }

    internal MultiSourceMapFrame? TryAcquireFrame() => TryAcquireFrameCandidate()?.Frame;

    internal readonly record struct AcquisitionRequest(
        long Generation, long Submission, long Sequence, MapSnapshot Snapshot)
    {
        // The session issues a frame once per sequence. A marker-only snapshot
        // does not make the same request worth another acquisition.
        internal bool IsSameFrame(AcquisitionRequest? other) => other is { } request
            && Generation == request.Generation && Submission == request.Submission && Sequence == request.Sequence
            && Snapshot.SameMapPosition(request.Snapshot);
    }

    internal AcquisitionRequest? GetAcquisitionRequest()
    {
        lock (_gate)
        {
            if (_disposed || _unavailable || _stopped || !_attached
                || _activeApplyRevision is not null
                || _snapshot is not { IsRunning: true } snapshot || _content is null
                || _session.GetFrameRequest() is not { } frame) return null;
            return new AcquisitionRequest(frame.Generation, frame.Submission, frame.Sequence, snapshot);
        }
    }

    internal bool HasUnappliedPresentationInput
    {
        get
        {
            lock (_gate)
                return _imageInputState == ImageInputState.Pending
                    || _imageInputState == ImageInputState.Changed && (_imageAppliedSnapshot is not { } applied || !IsRasterSnapshotCurrentLocked(applied));
        }
    }

    internal bool IsRetainedOverlayWheelApplyPending(ulong input)
    {
        lock (_gate)
            return !_disposed && !_unavailable && !_stopped && _attached && _inputSequence == input
                && _imageInputState != ImageInputState.Suppressed
                && (_activeApplyRevision is not null || _imageInputState == ImageInputState.Pending
                    || (_imageAppliedSnapshot is not { } applied || !IsRasterSnapshotCurrentLocked(applied)));
    }

    internal bool RetryAcquisition(AcquisitionRequest request)
    {
        lock (_gate)
            return request.IsSameFrame(GetAcquisitionRequest())
                && _session.RetryFrameRequest(request.Generation, request.Submission, request.Sequence);
    }

    internal void AbandonPanBuffer(long? generation)
    {
        if (generation is { } value) CompletePanBufferCandidate(value);
    }

    internal long? PanBufferGeneration { get { lock (_gate) return _panBufferGeneration; } }

    internal bool HasOutstandingPanBufferSubmission { get { lock (_gate) return _hasOutstandingPanBufferSubmission; } }

    internal AdapterFrameCandidate? TryAcquireFrameCandidate()
    {
        BeforeSynchronousFrameCandidateAcquisitionForTesting?.Invoke();
        return AllowFrameCandidateAcquisitionForTesting?.Invoke() == false ? null : AcquireFrameCandidate(null, out _);
    }

    internal AdapterFrameCandidate? TryAcquireRequestedCandidate(AcquisitionRequest request)
        => TryAcquireRequestedCandidate(request, out _);

    internal AdapterFrameCandidate? TryAcquireRequestedCandidate(AcquisitionRequest request, out bool rejectedBeforeSession,
        Action<MultiSourceMapFrame, MapSnapshot>? offerLateFrame = null)
        => AcquireFrameCandidate(request, out rejectedBeforeSession, offerLateFrame);

    private AdapterFrameCandidate? AcquireFrameCandidate(AcquisitionRequest? expectedRequest, out bool rejectedBeforeSession,
        Action<MultiSourceMapFrame, MapSnapshot>? offerLateFrame = null)
    {
        rejectedBeforeSession = false;
        MapSnapshot capturedSnapshot;
        long capturedGeneration;
        long capturedSubmission;
        lock (_gate)
        {
            if (_disposed || _unavailable || _stopped || _snapshot?.IsRunning != true || _content is null
                || expectedRequest is not null && (_activeApplyRevision is not null
                    || GetAcquisitionRequest() is not { } live
                    || live.Generation != expectedRequest.Value.Generation || live.Submission != expectedRequest.Value.Submission
                    || live.Sequence != expectedRequest.Value.Sequence || !IsRasterSnapshotCurrentLocked(expectedRequest.Value.Snapshot)))
            {
                rejectedBeforeSession = true;
                return null;
            }
            capturedSnapshot = _snapshot;
            capturedGeneration = _sessionGeneration;
            capturedSubmission = _session.SubmissionRevision;
        }

        Action<FrameLoadObservation>? observe = capturedSnapshot.Content is { } content && OwnedMapContent.Find(content) is not null
            ? observation => ObserveLoadAcquisitionFailure(capturedSnapshot, observation) : null;
        if (expectedRequest is { } request) BeforeRequestedFrameForTesting?.Invoke(request);
        MultiSourceMapFrame? frame;
        if (expectedRequest is not { } expected)
            frame = _session.TryAcquireFrameWithLoadObservation(observe);
        else if (offerLateFrame is null)
            frame = _session.TryAcquireRequestedFrameWithLoadObservation(expected.Generation, expected.Submission, observe);
        else
        {
            frame = _session.TryAcquireRequestedFrameWithLateFallback(expected.Generation, expected.Submission, observe, out var lateFrame);
            if (lateFrame is not null) offerLateFrame(lateFrame, capturedSnapshot);
        }
        if (frame is null) return null;
        try { AfterFrameAcquiredForTesting?.Invoke(); }
        catch
        {
            frame.Dispose();
            throw;
        }
        // A background caller owns an immutable request. Return its tuple even
        // if Apply overtook the build; UI admission will discard it and can
        // explicitly renew a consumed sequence rather than silently lose it.
        if (expectedRequest is not null)
            return new AdapterFrameCandidate(frame,
                new AdapterFrameIdentity(capturedSnapshot.Revision, frame.Generation,
                    frame.SubmissionRevision, frame.InvalidationSequence, frame.IsComplete,
                    frame.Items.Count, frame.LabelPlanForTesting.Placements.Count,
                    capturedSnapshot.Content!.Sources.Select(static source => source.ResourceKey.BindingId).ToArray()),
                capturedSnapshot.Attribution, capturedSnapshot);
        var stale = false;
        lock (_gate)
        {
            if (_disposed || _unavailable || _stopped || frame.Generation != _sessionGeneration)
            {
                stale = true;
            }
        }
        if (stale)
        {
            RejectedFrameDisposeObserverForTesting?.Invoke();
            frame.Dispose();
            LastRejectedFrameDisposeCountForTesting = frame.DisposeCountForTesting;
            return null;
        }
        AdapterFrameIdentity identity = default;
        AttributionSnapshot? attribution = null;
        MapSnapshot? snapshot = null;
        var rejected = false;
        lock (_gate)
        {
            if (_acceptedRevision is not { } revision || _content is null
                || !ReferenceEquals(capturedSnapshot, _snapshot)
                || capturedGeneration != _sessionGeneration || frame.Generation != capturedGeneration
                || frame.SubmissionRevision != capturedSubmission)
            {
                rejected = true;
            }
            else
            {
                identity = new AdapterFrameIdentity(
                    revision,
                    frame.Generation,
                    frame.SubmissionRevision,
                    frame.InvalidationSequence,
                    frame.IsComplete,
                    frame.Items.Count,
                    frame.LabelPlanForTesting.Placements.Count,
                    _content.Sources.Select(static source => source.ResourceKey.BindingId).ToArray());
                snapshot = _snapshot;
                attribution = snapshot?.Attribution;
            }
        }
        if (rejected)
        {
            RejectedFrameDisposeObserverForTesting?.Invoke();
            frame.Dispose();
            LastRejectedFrameDisposeCountForTesting = frame.DisposeCountForTesting;
            return null;
        }
        if (snapshot is null)
        {
            frame.Dispose();
            return null;
        }
        return new AdapterFrameCandidate(frame, identity, attribution!, snapshot);
    }

    private void ObserveLoadAcquisitionFailure(MapSnapshot snapshot, FrameLoadObservation observation) =>
        _control.ObserveMapLoadResult(snapshot, MapLoadState.Failed, observation.Failures,
            () => IsLoadObservationCurrent(snapshot, observation.Generation, observation.Submission, observation.Sequence));

    internal bool IsLoadObservationCurrent(MapSnapshot snapshot, long generation, long submission, long? sequence = null)
    {
        lock (_gate)
            return !_disposed && !_unavailable && !_stopped && _attached && IsRasterSnapshotCurrentLocked(snapshot)
                && _session.GetFrameRequest() is { } current && current.Generation == generation
                && current.Submission == submission && (sequence is null || sequence == current.Sequence);
    }

    internal AdapterFrameIdentity CreateFrameIdentityForTesting(
        bool isComplete,
        int itemCount,
        int labelPlacementCount,
        long invalidationSequence,
        ulong? snapshotRevision = null,
        long? sessionGeneration = null,
        long? submissionRevision = null,
        IReadOnlyList<Guid>? bindingIds = null)
    {
        lock (_gate)
        {
            return new AdapterFrameIdentity(
                snapshotRevision ?? _acceptedRevision ?? 0,
                sessionGeneration ?? _sessionGeneration,
                submissionRevision ?? _session.SubmissionRevision,
                invalidationSequence,
                isComplete,
                itemCount,
                labelPlacementCount,
                bindingIds ?? _content?.Sources.Select(static source => source.ResourceKey.BindingId).ToArray()
                    ?? Array.Empty<Guid>());
        }
    }

    internal bool IsFrameCurrent(AdapterFrameIdentity identity)
    {
        lock (_gate)
        {
            return IsFrameCurrentLocked(identity);
        }
    }

    internal bool IsSeparatedFrameCurrent(AdapterFrameIdentity identity)
    {
        lock (_gate)
            return IsFrameCurrentLocked(identity)
                && _session.InvalidationSequence == identity.InvalidationSequence;
    }

    internal bool IsSeparatedRasterCurrent(AdapterFrameIdentity identity)
    {
        lock (_gate)
            return IsRasterRevisionCurrentLocked(identity.SnapshotRevision)
                && IsFrameCurrentLocked(identity, requireRevision: false)
                && _session.InvalidationSequence == identity.InvalidationSequence;
    }

    private bool IsRasterRevisionCurrentLocked(ulong revision) =>
        revision >= _rasterRevisionFloor && revision <= _acceptedRevision;

    internal bool MatchesRasterInput(MapSnapshot snapshot, HostingInputOriginResult result)
    {
        lock (_gate)
            return result.Revision >= _rasterRevisionFloor && result.Revision <= snapshot.Revision
                && snapshot.Camera == result.Camera && snapshot.Viewport == result.Viewport
                && IsRasterSnapshotCurrentLocked(snapshot);
    }

    internal bool IsRasterSnapshotCurrent(MapSnapshot snapshot)
    {
        lock (_gate) return IsRasterSnapshotCurrentLocked(snapshot);
    }

    private bool IsRasterSnapshotCurrentLocked(MapSnapshot snapshot) =>
        ReferenceEquals(snapshot, _snapshot)
        || _snapshot is { } current && snapshot.Revision >= _rasterRevisionFloor && snapshot.Revision < current.Revision
            && snapshot.SameMapPosition(current) && ReferenceEquals(snapshot.Attribution, current.Attribution);

    internal AdapterFrameCandidate RefreshRasterSnapshot(AdapterFrameCandidate candidate)
    {
        lock (_gate)
        {
            if (_snapshot is not { } latest || ReferenceEquals(candidate.Snapshot, latest)
                || !IsRasterSnapshotCurrentLocked(candidate.Snapshot)
                || !IsFrameCurrentLocked(candidate.Identity, requireRevision: false))
                return candidate;
            return candidate with { Snapshot = latest, Identity = candidate.Identity with { SnapshotRevision = latest.Revision } };
        }
    }

    internal bool IsFrameCurrentWithNewerData(AdapterFrameCandidate candidate)
    {
        lock (_gate)
            return ReferenceEquals(_snapshot, candidate.Snapshot) && IsFrameCurrentLocked(candidate.Identity)
                && _session.InvalidationSequence > candidate.Identity.InvalidationSequence;
    }

    internal bool IsFrameCurrentForPreview(AdapterFrameIdentity identity, CameraState viewportCamera)
    {
        lock (_gate)
        {
            if (!IsRasterRevisionCurrentLocked(identity.SnapshotRevision)
                || !IsFrameCurrentLocked(identity, requireRevision: false)
                || _snapshot is not { } snapshot) return false;
            return viewportCamera.Zoom == snapshot.Camera.Zoom
                && viewportCamera.BearingDegrees == 0
                && viewportCamera.PaddingLogical == Insets.Zero;
        }
    }

    private bool IsFrameCurrentLocked(AdapterFrameIdentity identity, bool requireRevision = true)
    {
        if (_disposed || _unavailable || _stopped || !_attached || _snapshot?.IsRunning != true
            || _content is null || requireRevision && _acceptedRevision != identity.SnapshotRevision
            || _sessionGeneration != identity.SessionGeneration
            || _session.SubmissionRevision != identity.SubmissionRevision)
        {
            return false;
        }
        var sources = _content.Sources;
        if (sources.Count != identity.BindingIds.Count) return false;
        for (var index = 0; index < sources.Count; index++)
        {
            if (sources[index].ResourceKey.BindingId != identity.BindingIds[index]) return false;
        }
        return true;
    }

    internal (bool Acquired, bool IsComplete, int ItemCount) TryAcquireFrameSnapshotForTesting()
    {
        var frame = TryAcquireFrame();
        if (frame is null) return (false, false, 0);
        try { return (true, frame.IsComplete, frame.Items.Count); }
        finally { frame.Dispose(); }
    }

    internal bool TryAcquireAndDisposeFrameForTesting()
    {
        var frame = TryAcquireFrame();
        if (frame is null) return false;
        frame.Dispose();
        return true;
    }

    internal void MakeUnavailable()
    {
        lock (_gate)
        {
            _unavailable = true;
            SuppressImageInputLocked();
            _stopped = true;
            _attached = false;
            AdvanceApplyAttemptLocked();
            ClearSessionContentReuseLocked();
            ClearRetainedR0CorrelationLocked();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposeStarted, 1, 0) != 0)
        {
            return ReferenceEquals(DisposeContext.Value, this)
                ? ValueTask.CompletedTask
                : new ValueTask(_disposeCompletion.Task);
        }
        return new ValueTask(DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        var priorContext = DisposeContext.Value;
        DisposeContext.Value = this;
        try
        {
            try
            {
                await DispatchAsync(() =>
                {
                    long lostOrigins;
                    lock (_gate)
                    {
                        _disposed = true;
                        SuppressImageInputLocked();
                        _stopped = true;
                        _attached = false;
                        AdvanceApplyAttemptLocked();
                        ClearSessionContentReuseLocked();
                        lostOrigins = RetirePendingR0InputsLocked();
                        ClearRetainedR0CorrelationLocked();
                    }
                    if (lostOrigins > 0) _control.RecordR0RequestCorrelationLoss(lostOrigins);
                    _session.FrameInvalidated -= OnFrameInvalidated;
                    _session.Stop();
                    _control.ReleasePresentationAdapter(this);
                }, allowUnavailable: true).ConfigureAwait(false);
            }
            catch (Exception exception) when (!IsProcessFatal(exception)) { RecordFault(exception); }

            if (BeforeSessionDisposeForTesting is { } barrier)
            {
                try { await barrier().ConfigureAwait(false); }
                catch (Exception exception) when (!IsProcessFatal(exception)) { RecordFault(exception); }
            }

            try
            {
                await _session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (!IsProcessFatal(exception)) { RecordFault(exception); }
        }
        finally
        {
            DisposeContext.Value = priorContext;
            _disposeCompletion.TrySetResult();
        }
    }

    private void ApplyOnUi(MapSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (snapshot.Content is { } content && OwnedMapContent.Find(content) is not null
            && !_control.IsDesiredStyleEntryContent(content)) return;
        var (applyAttempt, ownsApplyAttempt) = BeginApplyAttempt(snapshot);
        try
        {
            ApplyOnUiCore(snapshot, cancellationToken, applyAttempt);
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            lock (_gate)
            {
                if (IsCurrentApplyLocked(applyAttempt)) SuppressImageInputLocked();
            }
            InvalidateContentReuseAfterFailure(applyAttempt);
            if (IsCurrentApply(applyAttempt)) _control.RetireResumedDragAfterFailedApply(this, snapshot);
            var lossCount = RetireOriginForFailedApply(snapshot);
            if (lossCount > 0) _control.RecordR0RequestCorrelationLoss(lossCount);
            throw;
        }
        finally
        {
            CompleteApplyAttempt(applyAttempt, ownsApplyAttempt);
        }
    }

    private void ApplyOnUiCore(MapSnapshot snapshot, CancellationToken cancellationToken, long applyAttempt)
    {
        BeforeApplyOnUiForTesting?.Invoke(snapshot);
        if (!IsCurrentApplyRevision(applyAttempt, snapshot.Revision)) return;
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfUnavailable();

        // A sink/property callback may synchronously apply a newer desired
        // snapshot while an accepted candidate is being handed off.  Keep
        // that update on the pending-render side of the transaction so the
        // candidate that follows the handoff cannot be lost.
        _control.MarkAdapterPresentationPendingRender();
        if (!IsCurrentApply(applyAttempt)) return;

        long staleOriginLoss = 0;
        var staleRevision = false;
        // Keep stale filtering in this single existing gate. Correlation-only
        // retirement is opt-in and must not add another OFF-path gate.
        lock (_gate)
        {
            if (!IsCurrentApplyLocked(applyAttempt)) return;
            staleRevision = _acceptedRevision is { } revision && snapshot.Revision < revision;
            if (staleRevision && _control.IsR0CorrelationEnabled)
                staleOriginLoss = RetireOriginForRejectedApplyLocked(snapshot);
        }
        if (staleRevision)
        {
            if (staleOriginLoss > 0)
                _control.RecordR0RequestCorrelationLoss(staleOriginLoss);
            return;
        }

        // Keep the session submission and in-flight pixels across overlay-only revisions.
        var preserveRaster = SnapshotForTesting is { IsRunning: true, Content: not null } prior
            && ReferenceEquals(prior, LastSuccessfullyAppliedSnapshot) && prior.SameMapPosition(snapshot)
            && ReferenceEquals(prior.Attribution, snapshot.Attribution)
            && !ReferenceEquals(prior.Overlays, snapshot.Overlays);
        if (!preserveRaster && !ReferenceEquals(SnapshotForTesting, snapshot)) _control.ClearPendingPanCenter();
        if (!preserveRaster) _control.InvalidateWheelFrameAcquisitionForSnapshot(snapshot);
        if (!IsCurrentApply(applyAttempt)) return;
        _control.RetireTemporaryPanPreviewForAppliedSnapshot(snapshot);
        if (!IsCurrentApply(applyAttempt)) return;

        var equal = false;
        MapContent? previousContent;
        bool sessionContentRetired;
        bool forceSetContentAfterFailure;
        bool panBufferActive;
        bool renewPresentation;
        bool attached;
        R0RequestKey? requestKey;
        R0SubmissionCorrelation correlation;
        long originLoss;
        lock (_gate)
        {
            if (!IsCurrentApplyLocked(applyAttempt)) return;
            equal = _acceptedRevision == snapshot.Revision;
            previousContent = _content;
            sessionContentRetired = _sessionContentRetired;
            forceSetContentAfterFailure = _forceSetContentAfterFailedApply;
            panBufferActive = _panBufferGeneration is not null || _hasOutstandingPanBufferSubmission;
            renewPresentation = panBufferActive && CanSkipSetContentLocked(
                snapshot, equal, overlayOnly: false, sessionContentRetired,
                forceSetContentAfterFailure, panBufferActive);
            requestKey = TakePendingR0RequestKeyLocked(snapshot, out originLoss);
            correlation = ResolveR0SubmissionCorrelationLocked(snapshot, requestKey);
            // An applied wheel origin still proves the same placement after an overlay apply.
            if (!preserveRaster)
            {
                RevokeImageDisplayLocked();
                _imageAppliedSnapshot = null;
                if (_drawnMapping is { } held && (!SameMappingInputs(held.Accepted, snapshot)
                    || !TryReadOrigin(snapshot, out var heldOrigin) || heldOrigin.InputSequence != _inputSequence))
                    ClearDrawnMappingLocked();
                if (_previewContext is { } previewContext && (!SameMappingInputs(previewContext.Accepted, snapshot)
                    || !TryReadOrigin(snapshot, out var previewOrigin) || previewOrigin.InputSequence != _inputSequence))
                    ClearPreviewDrawnMappingLocked();
                if (_imageInputResult is { } imageResult
                    ? snapshot.Revision >= imageResult.Revision && !ImageOriginMatches(snapshot, imageResult)
                    : !TryReadOrigin(snapshot, out _))
                    SuppressImageInputLocked();
            }
            if (!ReferenceEquals(_snapshot?.Content, snapshot.Content) || _snapshot?.Viewport != snapshot.Viewport)
                _control.ClearWheelEarlyImage();
            if (!equal && (!preserveRaster || !_control.CanRefreshRaster))
                _rasterRevisionFloor = snapshot.Revision;
            _acceptedRevision = snapshot.Revision;
            _snapshot = snapshot;
            _content = snapshot.Content;
            _stopped = !snapshot.IsRunning || snapshot.Content is null;
            // This field is part of ordinary duplicate-viewport suppression.
            // Keep it synchronized regardless of whether instrumentation has
            // outstanding correlation records.
            _lastInputViewport = snapshot.Viewport;
            if (!preserveRaster)
            {
                _panBufferGeneration = null;
                _committedPanViewportGeneration = null;
            }
            attached = _attached;
            if (!snapshot.IsRunning || snapshot.Content is null)
            {
                _sessionContentRetired = true;
                ClearSessionContentReuseLocked();
            }
        }
        if (originLoss > 0) _control.RecordR0RequestCorrelationLoss(originLoss);
        if (!IsCurrentApply(applyAttempt)) return;

        var appliedCamera = _control.ApplyAdapterCamera(snapshot.Camera, requestKey);
        if (!IsCurrentApply(applyAttempt)) return;
        if (appliedCamera) _control.ObserveStyleCamera(this, snapshot.Camera);
        var viewport = PanBufferViewport.Create(snapshot);
        if (!preserveRaster) _session.SetViewportWithCorrelation(viewport, correlation, renewPresentation);
        if (!IsCurrentApply(applyAttempt)) return;

        if (snapshot.Content is null)
        {
            lock (_gate)
            {
                if (!IsCurrentApplyLocked(applyAttempt)) return;
                _sessionContentRetired = true;
                ClearSessionContentReuseLocked();
            }
            _session.Stop();
            if (!IsCurrentApply(applyAttempt)) return;
            _control.CommitAdapterBlankPresentation(snapshot.Attribution);
            if (!IsCurrentApply(applyAttempt)) return;
            return;
        }

        // Overlay-only is defined against the currently visible accepted
        // capture, not merely against the previous desired snapshot.  A
        // content update followed immediately by an overlay update can be
        // coalesced into two ApplyOnUi calls; treating the second one as
        // overlay-only would otherwise publish B's overlay over A's frame.
        var acceptedSnapshot = _control.AdapterAcceptedSnapshotForTesting;
        var overlayOnly = acceptedSnapshot is not null
            && ReferenceEquals(acceptedSnapshot.Content, snapshot.Content)
            && acceptedSnapshot.Camera == snapshot.Camera
            && acceptedSnapshot.Viewport == snapshot.Viewport
            && SourceIdsEqual(acceptedSnapshot.VisibleSourceIds, snapshot.VisibleSourceIds)
            && ReferenceEquals(acceptedSnapshot.Attribution, snapshot.Attribution);
        var setContentRequired = forceSetContentAfterFailure
            || sessionContentRetired
            || (!equal && !overlayOnly && !preserveRaster)
            || !ReferenceEquals(previousContent, snapshot.Content);
        var skipSetContent = false;
        lock (_gate)
        {
            if (!IsCurrentApplyLocked(applyAttempt)) return;
            skipSetContent = CanSkipSetContentLocked(
                snapshot, equal, overlayOnly, sessionContentRetired,
                forceSetContentAfterFailure, panBufferActive);
        }
        if (setContentRequired && !skipSetContent)
        {
            var bindings = snapshot.Content.Sources
                .Select(static source => new MultiSourceBranchBinding(
                    new CompositeSourceIdentity(source.ResourceKey.BindingId, source.StyleSourceId),
                    source.Source))
                .ToArray();
            if (!IsCurrentApply(applyAttempt)) return;
            _session.SetContentWithCorrelation(
                snapshot.Content.Style.Style,
                snapshot.Content.RuntimeBinding,
                bindings,
                correlation,
                OwnedMapContent.Find(snapshot.Content));
            if (!IsCurrentApply(applyAttempt)) return;
            lock (_gate)
            {
                if (!IsCurrentApplyLocked(applyAttempt)) return;
                _sessionContentRetired = false;
                _sessionConfiguredContent = snapshot.Content;
                _sessionContentReuseEligible = false;
                _sessionGeneration = _session.Generation;
            }
        }

        if (snapshot.IsRunning)
        {
            _session.StartWithCorrelation(correlation);
            if (!IsCurrentApply(applyAttempt)) return;
            lock (_gate)
            {
                if (!IsCurrentApplyLocked(applyAttempt)) return;
                _stopped = false;
                _sessionGeneration = _session.Generation;
            }
            if (overlayOnly)
            {
                // Overlay-only changes are the one exception to the
                // accepted-candidate rule: the existing frame may be reused,
                // but the frame and the new overlay capture are still swapped
                // as one accepted presentation.
                _control.CommitAdapterOverlay(snapshot);
                if (!IsCurrentApply(applyAttempt)) return;
            }
            else if (_control.AdapterAcceptedSnapshotForTesting is null)
            {
                if (!attached) _control.RetireAdapterOverlay();
                else _control.CommitAdapterOverlay(snapshot);
                if (!IsCurrentApply(applyAttempt)) return;
            }
            else if (!attached)
            {
                // An accepted capture survives detachment, while its
                // compositor operation is retired by SetAttached(false).
                _control.RetireAdapterOverlay();
                if (!IsCurrentApply(applyAttempt)) return;
            }
            _control.CommitAdapterLoadingPresentation(snapshot.Attribution);
            if (!IsCurrentApply(applyAttempt)) return;
            lock (_gate)
            {
                if (!IsCurrentApplyLocked(applyAttempt)) return;
                if (!_sessionContentRetired
                    && ReferenceEquals(_sessionConfiguredContent, snapshot.Content))
                {
                    _lastSuccessfullyAppliedSnapshot = snapshot;
                    _sessionContentReuseEligible = true;
                    _forceSetContentAfterFailedApply = false;
                    if (!preserveRaster) _hasOutstandingPanBufferSubmission = false;
                }
                // Publish only after camera/property/session callbacks completed.
                // A reentrant newer Apply/input cannot revive an old target.
                if (ReferenceEquals(_snapshot, snapshot) && _attached && !_stopped
                    && AppliesCurrentImageInputLocked(snapshot)
                    && _imageInputState != ImageInputState.Suppressed)
                    _imageAppliedSnapshot = snapshot;
                RetireHeldMappingIfAlignedLocked();
            }
            if (IsCurrentApply(applyAttempt) && ReferenceEquals(SnapshotForTesting, snapshot))
            {
                _control.OnHoldApplyCompleted(this, snapshot);
                if (preserveRaster && IsCurrentApply(applyAttempt)) _control.RefreshWheelOverlayAfterApply();
            }
            if (IsCurrentApply(applyAttempt) && AppliesCurrentImageInput(snapshot))
            {
                var input = InputSequenceForTesting;
                _control.TrySendInertiaWheelPreview(this, snapshot, input);
                _control.TrySendWheelEarlyImageAfterApply(this, snapshot, input);
            }
        }
        else
        {
            lock (_gate)
            {
                if (!IsCurrentApplyLocked(applyAttempt)) return;
                _sessionContentRetired = true;
                ClearSessionContentReuseLocked();
            }
            _session.Stop();
            if (!IsCurrentApply(applyAttempt)) return;
            _control.CommitAdapterBlankPresentation(snapshot.Attribution);
        }
    }

    private (long Attempt, bool OwnsAttempt) BeginApplyAttempt(MapSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_activeApplyRevision is { } activeRevision && snapshot.Revision < activeRevision)
                return (_applyAttempt, false);

            AdvanceApplyAttemptLocked();
            _activeApplyRevision = snapshot.Revision;
            return (_applyAttempt, true);
        }
    }

    private void AdvanceApplyAttemptLocked()
    {
        _applyAttempt = checked(_applyAttempt + 1);
        _activeApplyRevision = null;
    }

    private void CompleteApplyAttempt(long applyAttempt, bool ownsApplyAttempt)
    {
        if (!ownsApplyAttempt) return;
        lock (_gate)
        {
            if (IsCurrentApplyLocked(applyAttempt))
                _activeApplyRevision = null;
        }
        _control.ResumeFrameAcquisition();
    }

    private bool IsCurrentApply(long applyAttempt)
    {
        lock (_gate) return IsCurrentApplyLocked(applyAttempt);
    }

    private bool IsCurrentApplyLocked(long applyAttempt) =>
        applyAttempt == _applyAttempt && !_disposed && !_unavailable;

    private bool IsCurrentApplyRevision(long applyAttempt, ulong revision)
    {
        lock (_gate)
        {
            return IsCurrentApplyLocked(applyAttempt)
                && (_activeApplyRevision is not { } activeRevision || revision >= activeRevision);
        }
    }

    private bool CanSkipSetContentLocked(
        MapSnapshot snapshot,
        bool equal,
        bool overlayOnly,
        bool sessionContentRetired,
        bool forceSetContentAfterFailure,
        bool panBufferActive)
    {
        var previous = _lastSuccessfullyAppliedSnapshot;
        return !equal
            && !overlayOnly
            && !sessionContentRetired
            && !forceSetContentAfterFailure
            && (!panBufferActive || (snapshot.Content?.Sources.Count == 1
                && previous is not null && previous.Camera.Zoom == snapshot.Camera.Zoom
                && previous.Viewport == snapshot.Viewport))
            && _sessionContentReuseEligible
            && !_sessionContentRetired
            && !_forceSetContentAfterFailedApply
            && snapshot.IsRunning
            && snapshot.Content is not null
            && previous is { IsRunning: true, Content: not null }
            && ReferenceEquals(previous.Content, snapshot.Content)
            && ReferenceEquals(_sessionConfiguredContent, snapshot.Content)
            && (previous.Camera != snapshot.Camera || previous.Viewport != snapshot.Viewport);
    }

    private void InvalidateContentReuseAfterFailure(long applyAttempt)
    {
        lock (_gate)
        {
            if (!IsCurrentApplyLocked(applyAttempt)) return;
            _sessionContentReuseEligible = false;
            _forceSetContentAfterFailedApply = true;
        }
    }

    private void ClearSessionContentReuseLocked()
    {
        _sessionConfiguredContent = null;
        _lastSuccessfullyAppliedSnapshot = null;
        _lastModelChange = null;
        _committedPanViewportGeneration = null;
        _sessionContentReuseEligible = false;
        _forceSetContentAfterFailedApply = false;
        _hasOutstandingPanBufferSubmission = false;
    }

    private bool EmitInput(MapCamera? camera, MapViewport? viewport, (double ZoomDelta, ScreenPoint Anchor)? relativeZoom,
        bool ordinaryRelease = false, WheelStepRequest? wheel = null, Action<WheelStepResult?>? onWheelResult = null,
        ConditionalCameraRequest? conditionalCamera = null, Func<bool>? conditionalStillCurrent = null,
        Action<ConditionalCameraResult?>? onConditionalResult = null,
        TouchCameraRequest? touch = null, Action<TouchCameraResult?>? onTouchResult = null, bool appCamera = false)
    {
        ulong sequence = 0;
        long originLoss = 0;
        var sequenceExhausted = false;
        lock (_gate)
        {
            if (_disposed || _unavailable || _stopped || !_attached || _snapshot?.IsRunning != true || _inputExhausted)
            {
                return false;
            }
            if (_inputSequence == ulong.MaxValue)
            {
                _inputExhausted = true;
                _fault ??= new OverflowException("The adapter input sequence is exhausted.");
                sequenceExhausted = true;
                if (_control.IsR0CorrelationEnabled)
                    originLoss = 1;
            }
            else if (viewport is { } viewportValue)
            {
                if (_lastInputViewport == viewportValue) return false;
                _lastInputViewport = viewportValue;
            }
            if (!sequenceExhausted)
            {
                sequence = ++_inputSequence;
                RevokeImageDisplayLocked();
                _heldMappingEligibility?.Invalidate();
                _heldMappingEligibility = null;
                _previewHeldEligibility?.Invalidate();
                _previewHeldEligibility = null;
                if (viewport is not null) ClearDrawnMappingLocked();
                else if (_drawnMapping is not null) _heldMappingEligibility = new PanPreviewDisplayEligibility();
                if (viewport is not null) ClearPreviewDrawnMappingLocked();
                else if (_previewDrawnMapping is not null) _previewHeldEligibility = new PanPreviewDisplayEligibility();
                _imageInputState = ImageInputState.Pending;
                _imageInputResult = null;
                _imageAppliedSnapshot = null;

                if (_control.IsR0CorrelationEnabled)
                    originLoss = TrackR0InputLocked(camera, viewport, relativeZoom, sequence, wheel, conditionalCamera, touch.HasValue);
            }
        }

        if (originLoss > 0) _control.RecordR0RequestCorrelationLoss(originLoss);
        if (sequenceExhausted) return false;

        try
        {
            _control.BeginSingleInput(sequence, viewport is not null);
            _control.RequestCompositionInputInvalidation(sequence, viewport, camera, ordinaryRelease ? conditionalCamera?.Target ?? camera : null,
                relativeZoom: relativeZoom is not null || wheel is not null, touch: touch.HasValue, appCamera: appCamera);
            _control.RetireTemporaryPanPreviewForNewRequest(preserveSingle: true, inputSequence: sequence);
            if (touch.HasValue) BeforeTouchSendForTesting?.Invoke();
        }
        catch (Exception ex) when ((conditionalCamera.HasValue || touch.HasValue) && !IsProcessFatal(ex))
        {
            // The model never received this sequence. Resolve the provisional
            // image/Single/R0 state as a failure, not as normal flight cancellation.
            OnHostingInputOriginResult(new(sequence, HostingInputOriginOutcome.Rejected, 0, default, default));
            throw;
        }

        if (touch is { } gesture)
        {
            if (conditionalStillCurrent?.Invoke() != true || InputSequenceForTesting != sequence)
            {
                OnHostingInputOriginResult(new(sequence, HostingInputOriginOutcome.Rejected, 0,
                    default, default, InputRejectionReason.ConditionalCameraCancelledBeforeSend));
                return false;
            }
            var result = _touchCameraInput.Submit(sequence, gesture);
            if (result is null)
                OnHostingInputOriginResult(new(sequence, HostingInputOriginOutcome.Rejected, 0, default, default));
            onTouchResult?.Invoke(result);
        }
        else if (conditionalCamera is { } frame)
        {
            // Transfer and preview retirement above can synchronously interrupt
            // this flight without making another model request.
            if (conditionalStillCurrent?.Invoke() != true || InputSequenceForTesting != sequence)
            {
                OnHostingInputOriginResult(new(sequence, HostingInputOriginOutcome.Rejected, 0,
                    default, default, InputRejectionReason.ConditionalCameraCancelledBeforeSend));
                return false;
            }
            var result = _conditionalCameraInput.Submit(sequence, frame);
            if (result is null)
                OnHostingInputOriginResult(new(sequence, HostingInputOriginOutcome.Rejected, 0, default, default));
            else if (_control.IsR0CorrelationEnabled && result.Value.Outcome != ConditionalCameraOutcome.Rejected)
            {
                var actual = result.Value;
                lock (_gate)
                {
                    if (sequence == _inputSequence && (!_acceptedRevision.HasValue || _acceptedRevision.Value <= actual.Revision))
                    {
                        _r0PredictedCamera = actual.State.Camera;
                        _r0PredictedViewport = actual.State.Viewport;
                    }
                }
            }
            onConditionalResult?.Invoke(result);
        }
        else if (wheel is { } step)
        {
            var result = _wheelStepInput.Submit(sequence, step);
            if (result is { } actual && _control.IsR0CorrelationEnabled)
            {
                lock (_gate)
                {
                    if (sequence == _inputSequence && (!_acceptedRevision.HasValue || _acceptedRevision.Value <= actual.Revision))
                    {
                        _r0PredictedCamera = actual.Camera;
                        _r0PredictedViewport = actual.Viewport;
                    }
                }
            }
            onWheelResult?.Invoke(result);
        }
        else if (camera is { } cameraValue)
        {
            InvokeSafely(CameraRequested, new MapCameraRequestedEventArgs(cameraValue, sequence));
        }
        else if (relativeZoom is { } zoom)
        {
            InvokeSafely(RelativeZoomRequested,
                new MapRelativeZoomRequestedEventArgs(zoom.ZoomDelta, zoom.Anchor, sequence));
        }
        else
        {
            InvokeSafely(ViewportRequested, new MapViewportRequestedEventArgs(viewport!.Value, sequence));
        }
        return true;
    }

    private long TrackR0InputLocked(
        MapCamera? camera,
        MapViewport? viewport,
        (double ZoomDelta, ScreenPoint Anchor)? relativeZoom,
        ulong inputSequence,
        WheelStepRequest? wheel, ConditionalCameraRequest? conditionalCamera, bool touch)
    {
        var currentCamera = _r0PredictedCamera ?? _snapshot!.Camera;
        var currentViewport = _r0PredictedViewport ?? _snapshot!.Viewport;
        // Predict with the range of the snapshot this prediction is based on; the
        // actual input result wins if the model's range changed meanwhile.
        var zoomRange = _snapshot?.ZoomRange ?? MapZoomRange.Physical;
        var targetCamera = conditionalCamera?.Target ?? camera ?? currentCamera;
        var targetViewport = viewport ?? currentViewport;
        if (relativeZoom is { } zoom)
            targetCamera = ApplyRelativeZoom(currentCamera, currentViewport, zoom, zoomRange);
        if (wheel is { } step)
            targetCamera = MapWheelStepCamera.Apply(currentCamera, currentViewport, step, accumulated: true, zoomRange);

        R0PredictionObserverForTesting?.Invoke(targetCamera);
        var cameraChanged = touch || targetCamera != currentCamera;
        var stateChanged = cameraChanged || targetViewport != currentViewport;
        var awaitActual = touch || wheel is not null || conditionalCamera is not null || _pendingR0Inputs?.Exists(input => input.AwaitActual) == true;
        R0RequestKey? requestKey = null;
        var lossRecorded = false;
        var lossCount = 0L;
        if (cameraChanged && !awaitActual)
        {
            if (_control.TryCreateR0RequestKey(targetCamera, targetViewport, out var key))
            {
                requestKey = key;
            }
            else
            {
                lossCount = 1;
                lossRecorded = true;
            }
        }

        _pendingR0Inputs ??= new List<PendingR0Input>();
        if (_pendingR0Inputs.Count == MaxPendingR0RequestKeys)
        {
            var dropped = _pendingR0Inputs[0];
            _pendingR0Inputs.RemoveAt(0);
            RetireR0SequenceLocked(dropped.InputSequence);
            if (dropped.ExpectedCameraChange && !dropped.LossRecorded)
                lossCount++;
        }
        _pendingR0Inputs.Add(new PendingR0Input(
            inputSequence,
            targetCamera,
            targetViewport,
            cameraChanged,
            stateChanged,
            requestKey,
            LossRecorded: lossRecorded, AwaitActual: awaitActual,
            CanChangeCamera: viewport is null, IsWheelStep: wheel is not null, IsConditionalCamera: touch || conditionalCamera is not null));
        if (!awaitActual)
        {
            _r0PredictedCamera = targetCamera;
            _r0PredictedViewport = targetViewport;
        }
        return lossCount;
    }

    private int FindPendingR0InputLocked(ulong inputSequence)
    {
        if (_pendingR0Inputs is not { } pending) return -1;
        for (var index = 0; index < pending.Count; index++)
            if (pending[index].InputSequence == inputSequence) return index;
        return -1;
    }

    private R0RequestKey? TakePendingR0RequestKeyLocked(MapSnapshot snapshot, out long lossCount)
    {
        lossCount = 0;
        if (!_control.IsR0CorrelationEnabled) return null;

        if (!HostingInputOriginParticipant.TryReadOrigin(snapshot, out var origin))
        {
            if (_pendingR0Inputs is null)
            {
                _r0PredictedCamera = snapshot.Camera;
                _r0PredictedViewport = snapshot.Viewport;
            }
            return null;
        }

        var index = FindPendingR0InputLocked(origin.InputSequence);
        if (index < 0)
        {
            if (origin.InputSequence > _retiredR0InputSequence)
            {
                _retiredR0InputSequence = origin.InputSequence;
                lossCount = 1;
            }
            return null;
        }

        var pending = ResolveR0ActualLocked(_pendingR0Inputs![index], origin, ref lossCount);
        _pendingR0Inputs[index] = pending;
        if (!pending.ExpectedStateChange
            || pending.Camera != origin.Camera
            || pending.Viewport != origin.Viewport
            || pending.ResultSeen && pending.ResultRevision != origin.Revision
            || pending.Applied && pending.AppliedRevision != origin.Revision)
        {
            lossCount += RetirePendingR0InputAsLossLocked(index, force: true);
            return null;
        }

        if (pending.Applied) return null;

        var requestKey = pending.RequestKey;
        pending = pending with { Applied = true, AppliedRevision = origin.Revision };
        if (pending.ResultSeen)
            RetirePendingR0InputLocked(index);
        else
            _pendingR0Inputs[index] = pending;
        return requestKey;
    }

    private PendingR0Input ResolveR0ActualLocked(PendingR0Input pending,
        HostingInputOriginResult actual, ref long lossCount)
    {
        if (!pending.AwaitActual) return pending;
        if (pending.InputSequence == _inputSequence)
        {
            _r0PredictedCamera = actual.Camera;
            _r0PredictedViewport = actual.Viewport;
        }
        R0RequestKey? key = null;
        var cameraChanged = pending.IsWheelStep || pending.IsConditionalCamera || pending.CanChangeCamera && _snapshot?.Camera != actual.Camera;
        var loss = false;
        if (cameraChanged)
        {
            if (_control.TryCreateR0RequestKey(actual.Camera, actual.Viewport, out var created))
                key = created;
            else
                loss = true;
        }
        if (loss) lossCount++;
        return pending with { Camera = actual.Camera, Viewport = actual.Viewport,
            ExpectedStateChange = true, ExpectedCameraChange = cameraChanged, AwaitActual = false,
            RequestKey = key, LossRecorded = loss };
    }

    private R0SubmissionCorrelation ResolveR0SubmissionCorrelationLocked(
        MapSnapshot snapshot,
        R0RequestKey? requestKey)
    {
        if (!_control.IsR0CorrelationEnabled)
        {
            ClearRetainedR0CorrelationLocked();
            return default;
        }

        var eventQueue = _control.R0CorrelationCollectorForTesting;
        if (eventQueue is null)
        {
            ClearRetainedR0CorrelationLocked();
            return default;
        }

        var hasSnapshotOrigin = HostingInputOriginParticipant.TryReadOrigin(snapshot, out var snapshotOrigin);
        ulong? originSequence = hasSnapshotOrigin ? snapshotOrigin.InputSequence : null;
        if (requestKey is { } currentKey)
        {
            if (originSequence is null)
            {
                ClearRetainedR0CorrelationLocked();
                return default;
            }

            _retainedR0SnapshotIdentity = snapshot;
            _retainedR0OriginSequence = originSequence;
            _retainedR0RequestKey = currentKey;
            _retainedR0EventQueue = eventQueue;
            return new R0SubmissionCorrelation(
                currentKey,
                eventQueue,
                new R0SubmissionOrigin(snapshot.Revision, originSequence.Value));
        }

        if (ReferenceEquals(_retainedR0SnapshotIdentity, snapshot)
            && _retainedR0OriginSequence == originSequence
            && _retainedR0RequestKey is { } retainedKey
            && _retainedR0EventQueue is { } retainedQueue
            && originSequence is { } retainedSequence)
        {
            return new R0SubmissionCorrelation(
                retainedKey,
                retainedQueue,
                new R0SubmissionOrigin(snapshot.Revision, retainedSequence));
        }

        ClearRetainedR0CorrelationLocked();
        return default;
    }

    private void ClearRetainedR0CorrelationLocked()
    {
        _retainedR0SnapshotIdentity = null;
        _retainedR0OriginSequence = null;
        _retainedR0RequestKey = null;
        _retainedR0EventQueue = null;
    }

    private long RetireOriginForRejectedApplyLocked(MapSnapshot snapshot)
    {
        if (!_control.IsR0CorrelationEnabled
            || !HostingInputOriginParticipant.TryReadOrigin(snapshot, out var origin))
            return 0;

        return RetireOriginForApplyFailureLocked(origin.InputSequence);
    }

    private long RetireOriginForFailedApply(MapSnapshot snapshot)
    {
        if (!_control.IsR0CorrelationEnabled
            || !HostingInputOriginParticipant.TryReadOrigin(snapshot, out var origin))
            return 0;

        lock (_gate)
            return RetireOriginForApplyFailureLocked(origin.InputSequence);
    }

    private long RetireOriginForApplyFailureLocked(ulong inputSequence)
    {
        var index = FindPendingR0InputLocked(inputSequence);
        var lossCount = 0L;
        if (index >= 0)
        {
            lossCount = MarkPendingR0LossLocked(index, force: true);
            RetirePendingR0InputLocked(index);
        }

        lossCount = Math.Max(lossCount, RetireRetainedR0CorrelationForOriginLocked(inputSequence));
        if (index < 0 && inputSequence > _retiredR0InputSequence)
        {
            _retiredR0InputSequence = inputSequence;
            lossCount = Math.Max(lossCount, 1);
        }
        return lossCount;
    }

    private long RetirePendingR0InputAsLossLocked(int index, bool force)
    {
        var inputSequence = _pendingR0Inputs![index].InputSequence;
        var lossCount = MarkPendingR0LossLocked(index, force);
        RetirePendingR0InputLocked(index);
        return Math.Max(lossCount, RetireRetainedR0CorrelationForOriginLocked(inputSequence));
    }

    private long RetireRetainedR0CorrelationForOriginLocked(ulong inputSequence)
    {
        if (_retainedR0OriginSequence != inputSequence || _retainedR0RequestKey is null)
            return 0;

        ClearRetainedR0CorrelationLocked();
        return 1;
    }

    private bool RetainedR0CorrelationMatchesResultLocked(HostingInputOriginResult result)
    {
        if (result.Outcome != HostingInputOriginOutcome.Changed
            || _retainedR0OriginSequence != result.InputSequence
            || _retainedR0SnapshotIdentity is not { } snapshot)
            return false;

        return snapshot.Revision == result.Revision
            && snapshot.Camera == result.Camera
            && snapshot.Viewport == result.Viewport
            && HostingInputOriginParticipant.TryReadOrigin(snapshot, out var origin)
            && origin.InputSequence == result.InputSequence;
    }

    private long MarkPendingR0LossLocked(int index, bool force = false)
    {
        var pending = _pendingR0Inputs![index];
        if (pending.LossRecorded || !force && !pending.ExpectedCameraChange) return 0;
        _pendingR0Inputs[index] = pending with { LossRecorded = true };
        return 1;
    }

    private void RetirePendingR0InputLocked(int index)
    {
        var pending = _pendingR0Inputs![index];
        _pendingR0Inputs.RemoveAt(index);
        RetireR0SequenceLocked(pending.InputSequence);
        if (_pendingR0Inputs.Count == 0)
            _pendingR0Inputs = null;
    }

    private void RetireR0SequenceLocked(ulong inputSequence)
    {
        if (inputSequence > _retiredR0InputSequence)
            _retiredR0InputSequence = inputSequence;
    }

    private long RetirePendingR0InputsLocked()
    {
        if (_pendingR0Inputs is not { } pending)
        {
            _r0PredictedCamera = null;
            _r0PredictedViewport = null;
            return 0;
        }
        var lossCount = 0L;
        foreach (var input in pending)
        {
            if (input.ExpectedCameraChange && !input.LossRecorded)
                lossCount++;
            RetireR0SequenceLocked(input.InputSequence);
        }
        _pendingR0Inputs = null;
        _r0PredictedCamera = null;
        _r0PredictedViewport = null;
        return lossCount;
    }

    private static MapCamera ApplyRelativeZoom(
        MapCamera current,
        MapViewport viewport,
        (double ZoomDelta, ScreenPoint Anchor) request,
        MapZoomRange range)
    {
        var zoom = range.Clamp(current.Zoom + request.ZoomDelta);
        if (zoom == current.Zoom)
            return current;

        var metrics = new ViewportMetrics(new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale);
        var center = WebMercator.Project(current.Center);
        var before = new ScreenProjector(new ViewportSnapshot(
            new CameraState(center, current.Zoom, 0, Insets.Zero), metrics));
        var after = new ScreenProjector(new ViewportSnapshot(
            new CameraState(center, zoom, 0, Insets.Zero), metrics));
        var oldAnchor = before.Unproject(request.Anchor);
        var newAnchor = after.Unproject(request.Anchor);
        var nextCenter = WebMercator.Unproject(new WorldXY(
            center.X + oldAnchor.X - newAnchor.X,
            center.Y + oldAnchor.Y - newAnchor.Y));
        return new MapCamera(nextCenter, zoom);
    }

    private static bool SourceIdsEqual(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count) return false;
        for (var index = 0; index < left.Count; index++)
            if (!string.Equals(left[index], right[index], StringComparison.Ordinal)) return false;
        return true;
    }

    private void OnFrameInvalidated(object? sender, MultiSourceFrameInvalidatedEventArgs args)
    {
        ulong revision;
        lock (_gate)
        {
            // Session notifications can arrive before the UI Apply synchronizes
            // _sessionGeneration. Validate generation on the posted UI turn below.
            if (_disposed || _unavailable || _stopped || _acceptedRevision is not { } current)
            {
                return;
            }
            revision = current;
        }

        Dispatcher.UIThread.Post(() =>
        {
            ulong sequence;
            lock (_gate)
            {
                if (_disposed || _unavailable || _stopped || args.Generation != _sessionGeneration || _acceptedRevision != revision)
                {
                    return;
                }
                sequence = checked((ulong)args.Sequence);
            }
            InvokeSafely(FrameInvalidated, new Mosaica.Control.MapFrameInvalidatedEventArgs(revision, sequence));
            _control.RequestAdapterInvalidate();
        });
    }

    private Task DispatchAsync(Action action, bool allowUnavailable = false)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (!allowUnavailable) ThrowIfUnavailable();
            action();
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (!allowUnavailable) ThrowIfUnavailable();
                action();
                completion.TrySetResult();
            }
            catch (Exception exception) { completion.TrySetException(exception); }
        });
        return completion.Task;
    }

    private void ThrowIfUnavailable()
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(AvaloniaMapPresentationAdapter));
            if (_unavailable) throw new ObjectDisposedException(nameof(MapControl));
        }
    }

    private void InvokeSafely<T>(EventHandler<T>? handlers, T args) where T : EventArgs
    {
        if (handlers is null) return;
        foreach (EventHandler<T> handler in handlers.GetInvocationList())
        {
            try { handler(this, args); }
            catch (Exception exception) when (!IsProcessFatal(exception)) { RecordFault(exception); }
        }
    }

    private void RecordFault(Exception exception)
    {
        lock (_gate) _fault ??= exception;
    }

    internal void RecordRenderStageFault(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        RecordFault(exception);
    }

    private static ViewportSnapshot CreateViewport(MapCamera camera, MapViewport viewport) =>
        new(
            new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale));

    internal static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException or StackOverflowException or AccessViolationException or BadImageFormatException;
}

public sealed partial class MapControl
{
    private enum AdapterTransactionOutcome
    {
        Active,
        Committed,
        RolledBack,
        TerminalAborted,
        Detached,
    }

    private sealed class AdapterPresentationTransaction
    {
        internal AdapterPresentationTransaction(
            FrameDrawOperation candidateOwner,
            AcceptedFrameLifetime candidateLifetime,
            OverlayDrawOperation? candidateOverlay,
            AdapterFrameIdentity candidateIdentity,
            MapSnapshot candidateSnapshot,
            FrameDrawOperation? previousOwner,
            AcceptedFrameLifetime? previousLifetime,
            OverlayDrawOperation? previousOverlay,
            AdapterFrameIdentity? previousIdentity,
            MapSnapshot? previousSnapshot,
            MapSnapshot? previousFrameSnapshot,
            AttributionPresentationCommit? attributionCommit)
        {
            CandidateOwner = candidateOwner;
            CandidateLifetime = candidateLifetime;
            CandidateOverlay = candidateOverlay;
            CandidateIdentity = candidateIdentity;
            CandidateSnapshot = candidateSnapshot;
            PreviousOwner = previousOwner;
            PreviousLifetime = previousLifetime;
            PreviousOverlay = previousOverlay;
            PreviousIdentity = previousIdentity;
            PreviousSnapshot = previousSnapshot;
            PreviousFrameSnapshot = previousFrameSnapshot;
            AttributionCommit = attributionCommit;
        }

        internal FrameDrawOperation CandidateOwner { get; }
        internal AcceptedFrameLifetime CandidateLifetime { get; }
        internal OverlayDrawOperation? CandidateOverlay { get; }
        internal AdapterFrameIdentity CandidateIdentity { get; }
        internal MapSnapshot CandidateSnapshot { get; }
        internal FrameDrawOperation? PreviousOwner { get; set; }
        internal AcceptedFrameLifetime? PreviousLifetime { get; set; }
        internal OverlayDrawOperation? PreviousOverlay { get; set; }
        internal AdapterFrameIdentity? PreviousIdentity { get; }
        internal MapSnapshot? PreviousSnapshot { get; }
        internal IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? PreviousOverlayImages { get; init; }
        internal MapSnapshot? PreviousFrameSnapshot { get; }
        internal AttributionPresentationCommit? AttributionCommit { get; }
        internal AdapterTransactionOutcome Outcome { get; set; }
    }

    private MapPresentationMode _presentationMode;
    private AvaloniaMapPresentationAdapter? _presentationAdapter;
    private bool _adapterApply;
    private FrameDrawOperation? _adapterDrawOperation;
    private AcceptedFrameLifetime? _adapterFrameOwner;
    private OverlayDrawOperation? _adapterOverlayOperation;
    private AdapterFrameIdentity? _adapterFrameIdentity;
    private MapSnapshot? _adapterAcceptedSnapshot;
    // The accepted capture can outlive its retired draw operation across detach.
    private IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? _adapterAcceptedOverlayImages;
    // The immutable snapshot that produced the currently retained base frame.
    // Overlay-only commits advance _adapterAcceptedSnapshot without replacing
    // this capture, so a visual render cannot churn an identical session frame.
    private MapSnapshot? _adapterFrameSnapshot;
    private MapSnapshot? _adapterPendingOverlaySnapshot;
    private AdapterPresentationTransaction? _adapterPresentationTransaction;
    private bool _adapterPendingRender;
    private bool _adapterTransferInProgress;
    private Action<FrameDrawOperation>? _transferPresentationInjectionForTesting;
    private Action<Exception>? _transferFailureObserverForTesting;

    internal MapPresentationMode PresentationModeForTesting => _presentationMode;
    /// <summary>
    /// Optional deterministic sink used by acceptance tests.  The production
    /// path leaves this null and passes the real compositor's
    /// <c>DrawingContext.Custom</c> to the shared transfer helper.
    /// </summary>
    internal Action<FrameDrawOperation>? CustomSinkForTesting { get; set; }
    internal Action<PanPreviewDrawOperation>? PanPreviewCustomSinkForTesting { get; set; }
    internal object? AdapterDrawOperationForTesting => _adapterDrawOperation;
    internal AcceptedFrameLifetime? AdapterFrameLifetimeForTesting => _adapterFrameOwner;
    internal OverlayDrawOperation? AdapterOverlayOperationForTesting => _adapterOverlayOperation;
    internal AdapterFrameIdentity? AdapterFrameIdentityForTesting => _adapterFrameIdentity;
    // Composited frames carry a load ticket with the pixels across overlay updates.
    internal bool CanRefreshRaster => HasCompositionPresentationForTesting && !DirectAdapterFramesForTesting
        || _adapterFrameIdentity is { IsComplete: true }
        || _isPanning || _touchDisplay is not null || _compositionHold is not null
        || _panPreviewImage is not null || _wheelAcquisitionTarget is not null;

    internal MapSnapshot? AdapterAcceptedSnapshotForTesting => _adapterAcceptedSnapshot;
    internal bool IsAttachedToVisualTreeForTesting => this.IsAttachedToVisualTree();
    internal bool PanPreviewActiveForTesting => _panPreviewImage is not null;
    internal PanPreviewImage? PanPreviewImageForTesting => _panPreviewImage;
    internal AdapterFrameIdentity? PanPreviewCandidateIdentityForTesting => _panPreviewCandidateIdentity;
    internal ViewportSnapshot? PanPreviewViewportForTesting => _panPreviewImage?.Viewport;
    internal LngLat? PanPreviewVisualCenterForTesting => _panPreviewVisualCenter;
    internal LngLat? PanPreviewCenterForTesting => _panPreviewCenter;
    internal bool PanPreviewIntersectsForTesting =>
        _panPreviewImage is { } preview
        && PanPreviewIntersects(preview, _panPreviewVisualCenter ?? Center);
    internal Point? PanPreviewOffsetForTesting => _panPreviewImage is { } preview
        ? PanPreviewOffset(preview.Viewport, _panPreviewVisualCenter ?? Center)
        : null;

    internal void SeedPanPreviewForTesting(
        global::SkiaSharp.SKImage image,
        ViewportSnapshot viewport,
        LngLat visualCenter,
        LngLat? requestedCenter = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        ClearPanPreview();
        SetPanPreviewImage(PanPreviewImage.CreateForTesting(image, viewport));
        _panPreviewCenter = requestedCenter ?? visualCenter;
        _panPreviewVisualCenter = visualCenter;
    }
    internal int PanPreviewSkippedIncompleteForTesting { get; private set; }
    internal int PanPreviewCompositedIncompleteForTesting { get; private set; }

    internal void MarkAdapterPresentationPendingRender()
    {
        EnsureUiThread();
        if (_adapterPresentationTransaction is { Outcome: AdapterTransactionOutcome.Active })
            _adapterPendingRender = true;
    }

    /// <summary>
    /// Instance-local failure injection immediately inside this control's
    /// candidate presentation transfer.  The production path leaves this null
    /// and therefore does not allocate a transfer wrapper.
    /// </summary>
    internal Action<FrameDrawOperation>? TransferPresentationInjectionForTesting
    {
        get => _transferPresentationInjectionForTesting;
        set => _transferPresentationInjectionForTesting = value;
    }

    /// <summary>
    /// Instance-local observation of recoverable candidate transfer failures.
    /// The callback is invoked after candidate cleanup and outside the adapter
    /// gate; non-fatal callback exceptions are retained as secondary faults.
    /// </summary>
    internal Action<Exception>? TransferFailureObserverForTesting
    {
        get => _transferFailureObserverForTesting;
        set => _transferFailureObserverForTesting = value;
    }
    internal AvaloniaMapPresentationAdapter CreatePresentationAdapterForTesting()
        => CreatePresentationAdapterCore();

    /// <summary>Creates the framework-neutral presentation adapter owned by a MapModel.</summary>
    internal IMapPresentationAdapter CreatePresentationAdapter()
        => CreatePresentationAdapterCore();

    private AvaloniaMapPresentationAdapter CreatePresentationAdapterCore()
    {
        EnsureUiThread();
        if (_disposed || _presentationMode is MapPresentationMode.Disposed or MapPresentationMode.Unavailable)
            throw new ObjectDisposedException(nameof(MapControl));
        if (_presentationMode == MapPresentationMode.AdapterLive)
            throw new InvalidOperationException("A presentation adapter is already live.");
        var adapter = new AvaloniaMapPresentationAdapter(this, this.IsAttachedToVisualTree());
        // No model is bound yet: this only records the range the model starts with.
        adapter.SubmitZoomRange(EffectiveZoomRange);
        _presentationAdapter = adapter;
        _presentationMode = MapPresentationMode.AdapterLive;
        RetireAdapterFrame();
        EnsureCompositionPresentation();
        return adapter;
    }

    private void AttachPresentationAdapter()
    {
        if (_presentationMode != MapPresentationMode.AdapterLive) return;
        _presentationAdapter!.SetAttached(true);
        EnsureCompositionPresentation();
    }

    private void DetachPresentationAdapter()
    {
        if (_presentationMode != MapPresentationMode.AdapterLive) return;
        EndCompositionPresentation(PresentationInvalidation.Detach);
        ClearPanPreview();
        _presentationAdapter!.SetAttached(false);
    }

    private bool TryRenderPresentationAdapter(DrawingContext context)
    {
        if (_presentationMode != MapPresentationMode.AdapterLive) return false;
        RefreshLateSingleTarget();
        if (TryRenderTouchPresentation(context)) return true;
        DrainPanWork();
        DrainTemporaryPreview();
        var resumed = _resumedDrag is { } drag && IsResumedDragCurrent(drag) ? drag : null;
        if (resumed is null && _frameAcquisition is { } acquisition && acquisition.Task?.IsCompleted != true
            && !(_panInertia is { } active && CanUseInertiaPanBuffer(active))
            && !CanDisplayAcquisitionPreview())
        {
            // Do not race the in-flight acquisition or submit obsolete pixels
            // through an earlier retained/separated presentation branch.
            acquisition.Invalidate(abandonBuffer: true);
            RenderInertiaRelease(context);
            return true;
        }

        // A compositor/sink callback may synchronously request another render.
        // While an accepted transaction is in flight the candidate admission
        // point is deliberately closed; the already-linearized tuple is the
        // only tuple that may be drawn and the next desired generation is
        // retried by the invalidation issued when the transaction ends.
        if (_adapterTransferInProgress
            || _adapterPresentationTransaction is { Outcome: AdapterTransactionOutcome.Active })
        {
            if (_frameTraceCollector is not null)
            {
                var requested = _presentationAdapter!.GetFrameTraceRequestIdentity();
                var requestContext = CreateFrameTraceContext(
                    requested, allocateOperation: false, kind: FrameTraceKind.Request)!.Value;
                RecordFrameTrace(requestContext.Event(
                    FrameTraceStage.Request, FrameTraceReason.None,
                    identityOverride: FrameTraceIdentity.From(requested)));
                RecordFrameTrace(requestContext.Event(
                    FrameTraceStage.Candidate, FrameTraceReason.TransferInProgress));
            }
            _adapterPendingRender = true;
            if (_panInertia is null) RenderRetainedAdapterFrame(context);
            return true;
        }

        if (resumed is not null)
        {
            // Resumed drags bypass ordinary adoption. Drain the old worker so the
            // pending center can be posted, but keep drawing the drag preview.
            if (TryTakeHeldFrame(out var obsolete) && obsolete is not null)
            {
                resumed.DiscardedRequest = _lastWorkerRequest;
                obsolete.Frame.Dispose();
            }
            RenderResumedDrag(context, resumed);
            return true;
        }

        if (_panInertia is { } inertia)
        {
            // Inertia never adopts a normal frame, but a completed raster
            // still owns the slot needed by the pending inertia request.
            if (_pendingPanCenter is { Inertia: var run } pending && ReferenceEquals(run, inertia)
                && IsCurrentPanCenterContext(pending) && pending.Adapter.GetAcquisitionRequest() is not null)
            {
                if (_readySingleWork is { } ready) FinishSeparatedFrame(ready);
                if (_separatedFrameWork is { Ready: true, Task.IsCompleted: true } completed)
                    FinishSeparatedFrame(completed);
            }
            RenderInertialPan(context, inertia);
            return true;
        }

        if (HoldRunningWheelAcquisition()) return true;

        if (_readySingleWork is { } held)
        {
            if (_singlePendingInput is not null)
            { RenderRetainedOrPanPreview(context); return true; }
            if (!IsSeparatedWorkCurrent(held))
                RetireObsoleteReadyFrame(held);
            else if (!_isPanning)
            {
                return AdoptAdapterFrame(context, held.Candidate, CreateFrameTraceContext(held.Candidate.Identity), held);
            }
        }
        if (_separatedFrameWork is { IsLateAssembly: false } separated)
        {
            if (!separated.Ready || separated.Task?.IsCompleted != true)
            {
                RenderRetainedOrPanPreview(context);
                return true;
            }
            if (IsSeparatedWorkCurrent(separated))
            {
                if (!separated.Lifetime.IsSeparated && _singlePendingInput is not null)
                { RenderRetainedOrPanPreview(context); return true; }
                if (!separated.Lifetime.IsSeparated && _isPanning)
                {
                    _separatedFrameWork = null;
                    _readySingleWork = separated;
                    RenderRetainedOrPanPreview(context);
                    return true;
                }
                var trace = CreateFrameTraceContext(separated.Candidate.Identity);
                return AdoptAdapterFrame(context, separated.Candidate, trace, separated);
            }
            RetireObsoleteReadyFrame(separated);
        }

        if (TryResumeCapacityCandidate(context)) return true;

        // An in-flight candidate belongs exclusively to the worker. Do not
        // acquire more session frames or wait on its raster lock from the UI.
        if (_panBufferWork is { Progress: null } && _isPanning && _panPreviewImage is not null)
        {
            if (!TryRenderRetainedTilePreview(context)) RenderPanPreview(context);
            return true;
        }

        var traceRequestIdentity = _frameTraceCollector is null
            ? default
            : _presentationAdapter!.GetFrameTraceRequestIdentity();
        if (WaitForWheelRetry()) return true;
        AdapterFrameCandidate? candidate;
        if (TryTakeHeldFrame(out var heldCandidate))
        {
            // Still running: continue exactly as if no candidate were ready, so
            // the existing retained/pending displays keep updating.
            candidate = heldCandidate;
        }
        else if (TryTakeWheelFrame(out candidate))
        {
            if (candidate is null) return true;
        }
        else if (!TryAcquirePanFrame(out candidate))
        {
            if (TryStartWheelFrame()) return true;
            StartHeldOrOrdinaryFrame();
            candidate = null;
        }
        if (_acquisitionDisplayUnavailable)
        {
            RenderInertiaRelease(context);
            return true;
        }
        if (CompatibleInertiaRelease() is { } release
            && (candidate is null || !candidate.Identity.IsComplete || !IsInertiaFinalFrame(release, candidate.Snapshot)))
        {
            candidate?.Frame.Dispose();
            RenderRetainedAdapterFrame(context);
            return true;
        }
        var candidateTraceKind = _frameTraceCollector is null || candidate is null
            ? FrameTraceKind.Request
            : _panPreviewImage is not null && (_isPanning || !candidate.Identity.IsComplete)
                ? FrameTraceKind.Preview
                : FrameTraceKind.Accepted;
        var candidateTraceContext = _frameTraceCollector is null
            ? null
            : candidate is null
                ? CreateFrameTraceContext(
                    traceRequestIdentity, allocateOperation: false, kind: FrameTraceKind.Request)
                : CreateFrameTraceContext(candidate.Identity, kind: candidateTraceKind);
        if (candidateTraceContext is { } acquisitionTrace)
        {
            RecordFrameTrace(acquisitionTrace.Event(
                FrameTraceStage.Request,
                FrameTraceReason.None,
                identityOverride: FrameTraceIdentity.From(traceRequestIdentity)));
            RecordFrameTrace(acquisitionTrace.Event(
                FrameTraceStage.Candidate,
                candidate is null ? FrameTraceReason.CandidateAbsent : FrameTraceReason.CandidateAcquired));
        }
        // These scalar snapshots are trace-only. Capture them before any branch
        // can dispose the candidate or replace the retained preview.
        double? traceRequestZoom = _frameTraceCollector is null ? null : Zoom;
        double? traceCandidateZoom = _frameTraceCollector is null || candidate is null
            ? null
            : candidate.Frame.Viewport.Camera.Zoom;
        double? tracePreviewZoom = _frameTraceCollector is null || _panPreviewImage is not { } tracePreview
            ? null
            : tracePreview.Viewport.Camera.Zoom;
        bool? holdSuppressedForDecision = null;
        bool? previewIntersectsForDecision = null;
        bool? candidateCurrentForDecision = null;
        bool? centerMatchesForDecision = null;
        bool? requestZoomMatchesForDecision = null;
        bool? metricsMatchForDecision = null;
        bool? previewZoomMatchesForDecision = null;
        bool? bearingMatchesForDecision = null;
        bool? paddingMatchesForDecision = null;
        if (candidate is { Identity.IsComplete: true })
        {
            // A stale completion cannot preempt a newer preview. Cancel generation
            // independently of the displayed image, retired on transfer or expiry.
            if (_presentationAdapter!.IsSeparatedFrameCurrent(candidate.Identity))
                CancelTemporaryPreview();
            if (_panBufferWork is { Progress: not null } progressWork) progressWork.Invalidate();
            ClearPendingProgress();
        }
        if (_panBufferWork is null && _panPreviewImage is not null
            && _isPanning
            && candidate is not null
            && candidate.Identity.IsComplete
            && candidate.Frame.Viewport.Camera.Zoom == _panPreviewImage.Viewport.Camera.Zoom
            && (_presentationAdapter!.IsPanBufferCandidate(candidate)
                || (candidate.Identity.SnapshotRevision == _adapterFrameIdentity?.SnapshotRevision
                    && candidate.Frame.Viewport == _panPreviewImage.Viewport
                    && (candidateTraceContext is { } currentTrace1
                        ? IsFrameCurrentWithTrace(candidate.Identity, currentTrace1)
                        : _presentationAdapter.IsFrameCurrent(candidate.Identity)))))
        {
            StartPanBufferGeneration(candidate, candidateTraceContext);
            if (!TryRenderRetainedTilePreview(context)) RenderPanPreview(context);
            return true;
        }
        var retainOlderPreview = false;
        var decisionReason = FrameTracePreviewReason.CandidateIncomplete;
        if (candidate is { Identity: { IsComplete: false } } progressCandidate)
        {
            var holdSuppressed =
                System.Threading.Volatile.Read(ref _suppressRetainedFrameForPanPreview) != 0;
            if (candidateTraceContext is not null)
                holdSuppressedForDecision = holdSuppressed;
            var fallbackRequired = holdSuppressed && !_panPreviewHeldForBuffer;
            if (!fallbackRequired && _panPreviewImage is { } offscreenPreview)
            {
                var previewIntersects = PanPreviewIntersects(
                    offscreenPreview, _panPreviewVisualCenter ?? Center);
                if (candidateTraceContext is not null)
                    previewIntersectsForDecision = previewIntersects;
                fallbackRequired = !previewIntersects;
            }

            var retainedPreview = fallbackRequired ? null : _panPreviewImage;
            var isMoving = retainedPreview is not null && _isPanning;
            var canFillBlank = false;
            if (retainedPreview is not null && !isMoving && _panReleaseSnapshot is null)
            {
                candidateCurrentForDecision = candidateTraceContext is { } currentTrace2
                    ? IsFrameCurrentWithTrace(progressCandidate.Identity, currentTrace2)
                    : _presentationAdapter!.IsFrameCurrent(progressCandidate.Identity);
                if (candidateCurrentForDecision.Value)
                {
                    var previewMatches = _frameTraceCollector is null
                        ? PanPreviewMatches(progressCandidate.Frame.Viewport)
                        : PanPreviewMatchesForTrace(
                            progressCandidate.Frame.Viewport,
                            out centerMatchesForDecision,
                            out requestZoomMatchesForDecision);
                    var basis = _panPreviewRetainedBase ?? retainedPreview;
                    canFillBlank = previewMatches && (_frameTraceCollector is null
                        ? PanPreviewPolicy.CanCompositeProgress(basis.Viewport, progressCandidate.Frame.Viewport)
                        : CanCompositeProgressForTrace(
                            basis.Viewport, progressCandidate.Frame.Viewport,
                            out metricsMatchForDecision, out previewZoomMatchesForDecision,
                            out bearingMatchesForDecision, out paddingMatchesForDecision));
                }
            }

            // A composite uses the captured basis. Otherwise use the preview still selected after tracing.
            var previousUsable = !fallbackRequired && (canFillBlank || _panPreviewImage is not null);
            var action = PanPreviewPolicy.ChoosePartial(previousUsable, isMoving, canFillBlank);
            switch (action)
            {
                case PanPreviewAction.Replace when fallbackRequired:
                {
                    // This branch handles only incomplete candidates. Do not rasterize
                    // one on the UI thread over a live inertia-wheel placement: it
                    // can contain only the new background and overlays. The next
                    // readiness notification still permits a complete replacement.
                    if (HasCurrentInertiaWheelPlacement())
                    {
                        progressCandidate.Frame.Dispose();
                        return true;
                    }
                    // Once the old raster is wholly outside the viewport, never blend
                    // it into or submit it instead of a current candidate. After a
                    // temporary fallback expires, keep the accepted owner alive but
                    // suppress its old pixels until a current frame is accepted.
                    if (candidateTraceContext is { } fallbackTrace)
                    {
                        var fallbackReason = holdSuppressedForDecision == true
                            ? FrameTracePreviewReason.Suppressed
                            : FrameTracePreviewReason.Offscreen;
                        RecordFrameTracePreviewDecision(fallbackTrace, new FrameTracePreviewDecision(
                            FrameTracePreviewSelection.CandidateFallback,
                            fallbackReason,
                            traceRequestZoom,
                            traceCandidateZoom,
                            tracePreviewZoom,
                            previewIntersectsForDecision,
                            holdSuppressedForDecision,
                            centerMatchesForDecision,
                            requestZoomMatchesForDecision,
                            metricsMatchForDecision,
                            previewZoomMatchesForDecision,
                            bearingMatchesForDecision,
                            paddingMatchesForDecision,
                            candidateCurrentForDecision));
                    }
                    System.Threading.Interlocked.Exchange(ref _suppressRetainedFrameForPanPreview, 1);
                    QueueTemporaryPreview(progressCandidate);
                    RenderWhileWaitingForPreview(context);
                    return true;
                }
                case PanPreviewAction.FillBlank:
                    if (candidateTraceContext is { } compositeTrace)
                        RecordFrameTracePreviewDecision(compositeTrace, new FrameTracePreviewDecision(
                            FrameTracePreviewSelection.CompositeProgress,
                            FrameTracePreviewReason.CompositeEligible,
                            traceRequestZoom,
                            traceCandidateZoom,
                            tracePreviewZoom,
                            previewIntersectsForDecision,
                            holdSuppressedForDecision,
                            centerMatchesForDecision,
                            requestZoomMatchesForDecision,
                            metricsMatchForDecision,
                            previewZoomMatchesForDecision,
                            bearingMatchesForDecision,
                            paddingMatchesForDecision,
                            candidateCurrentForDecision));
                    QueueProgressCapture(progressCandidate);
                    RenderPanPreview(context);
                    return true;
                case PanPreviewAction.KeepPrevious:
                    retainOlderPreview = true;
                    if (_isPanning)
                        decisionReason = FrameTracePreviewReason.Panning;
                    else if (candidateTraceContext is not null)
                        decisionReason = DetermineIncompletePreviewReason(
                            candidateCurrentForDecision,
                            holdSuppressedForDecision,
                            previewIntersectsForDecision,
                            centerMatchesForDecision,
                            requestZoomMatchesForDecision,
                            metricsMatchForDecision,
                            previewZoomMatchesForDecision,
                            bearingMatchesForDecision,
                            paddingMatchesForDecision);
                    break;
            }
        }
        else if (_panPreviewImage is not null)
        {
            if (_isPanning)
            {
                // The old drag pixels can stay visible while a complete programmatic
                // camera change prepares its own raster for selection on release.
                if (candidate is { Snapshot.InputOriginSequence: null } pending
                    && pending.Frame.Viewport.Camera.Zoom != _panPreviewImage.Viewport.Camera.Zoom
                    && TryStartImageFrame(pending, forceSingle: true))
                {
                    RenderRetainedOrPanPreview(context);
                    return true;
                }
                retainOlderPreview = true;
                decisionReason = FrameTracePreviewReason.Panning;
            }
            else if (candidate is null)
            {
                retainOlderPreview = true;
                decisionReason = FrameTracePreviewReason.CandidateAbsent;
            }
            else
            {
                candidateCurrentForDecision = candidateTraceContext is { } currentTrace3
                    ? IsFrameCurrentWithTrace(candidate.Identity, currentTrace3)
                    : _presentationAdapter!.IsFrameCurrent(candidate.Identity);
                retainOlderPreview = !candidateCurrentForDecision.Value;
                if (retainOlderPreview)
                    decisionReason = FrameTracePreviewReason.CandidateStale;
            }
        }
        if (retainOlderPreview)
        {
            if (candidateTraceContext is { } retainedTrace)
                RecordFrameTracePreviewDecision(retainedTrace, new FrameTracePreviewDecision(
                    FrameTracePreviewSelection.RetainedPreview,
                    decisionReason,
                    traceRequestZoom,
                    traceCandidateZoom,
                    tracePreviewZoom,
                    previewIntersectsForDecision,
                    holdSuppressedForDecision,
                    centerMatchesForDecision,
                    requestZoomMatchesForDecision,
                    metricsMatchForDecision,
                    previewZoomMatchesForDecision,
                    bearingMatchesForDecision,
                    paddingMatchesForDecision,
                    candidateCurrentForDecision));
            if (!_isPanning && candidate is { Identity: { IsComplete: false } })
                PanPreviewSkippedIncompleteForTesting++;
            candidate?.Frame.Dispose();
            RenderPanPreview(context);
            return true;
        }
        if (candidate is null)
        {
            RenderRetainedAdapterFrame(context);
            return true;
        }

        if (TryStartSeparatedFrame(candidate))
        {
            RenderRetainedOrPanPreview(context);
            return true;
        }
        return AdoptAdapterFrame(context, candidate, candidateTraceContext);
    }

    private void RenderInertialPan(DrawingContext context, PanInertiaRun run)
    {
        if (run.Ending) return;
        var before = _compositionPacket;
        if (!CanShowInertiaPreview(run))
        {
            RevokeInertiaPacketEligibility();
            if (before?.DrawEligibility is not null) InvalidateCompositionSelection(PresentationInvalidation.Input);
            return;
        }
        if (TryAcquirePanFrame(out var candidate, panBufferOnly: true) && candidate is not null)
        {
            if (CanUseInertiaPanBuffer(run) && _panBufferWork is null
                && run.BufferGeneration == candidate.Identity.SessionGeneration
                && candidate.Identity.IsComplete
                && candidate.Frame.Viewport.Camera.Zoom == run.Basis.Camera.Zoom
                && run.Adapter.IsPanBufferCandidate(candidate))
                StartPanBufferGeneration(candidate, CreateFrameTraceContext(candidate.Identity));
            else
            {
                candidate.Frame.Dispose();
                if (candidate.Identity.IsComplete)
                    run.Adapter.CompletePanBufferCandidate(candidate.Identity.SessionGeneration);
            }
        }
        if (!IsCurrentInertia(run) || run.Ending) return;
        if ((run.TileBasis is not null ? RenderInertiaTileBasis(context, run) : RenderPanPreview(context))
            || RenderInertiaBackground(context, run)) return;
        if (IsCurrentInertia(run) && before?.DrawEligibility is not null && ReferenceEquals(_compositionPacket, before))
        {
            RevokeInertiaPacketEligibility();
            InvalidateCompositionSelection(PresentationInvalidation.Input);
        }
    }

    private bool AdoptAdapterFrame(DrawingContext context, AdapterFrameCandidate candidate,
        FrameTraceContext? candidateTraceContext, SeparatedFrameWork? separated = null, bool touchOnly = false)
    {
        var touch = touchOnly ? _touchDisplay : null;
        var frameOrigin = candidate.Snapshot.InputOriginSequence;
        candidate = _presentationAdapter!.RefreshRasterSnapshot(candidate);
        bool TouchCurrent() => !touchOnly || touch is not null && IsCurrentTouchCandidate(touch, candidate);
        void RenderFallback()
        {
            if (!touchOnly) RenderRetainedOrPanPreview(context);
            else if (touch is not null) RenderTouchRaster(touch);
        }

        AcceptedFrameLifetime? lifetime = null;
        FrameDrawOperation? owner = null;
        FrameDrawOperation? presentation = null;
        AdapterPresentationTransaction? transaction = null;
        var committed = false;
        var transferAttempted = false;
        var transferSucceeded = false;
        var keepSeparated = false;
        try
        {
            if (!touchOnly && CompatibleInertiaRelease() is { } hold
                && (!candidate.Identity.IsComplete || !IsInertiaFinalFrame(hold, candidate.Snapshot)))
            {
                if (separated is null) candidate.Frame.Dispose();
                RenderInertiaRelease(context);
                return true;
            }
            if (separated is { Lifetime.IsSeparated: false } && _singlePendingInput is not null)
            {
                keepSeparated = true;
                RenderFallback();
                return true;
            }
            lifetime = separated?.Lifetime ?? new AcceptedFrameLifetime(candidate.Frame);
            // A worker retains its original owner through the reentrant boundary.
            // Transfer it only after the final pending/current checks pass.
            if (separated is null) owner = new FrameDrawOperation(lifetime.AcquireOwnerReference());
            if (!TouchCurrent() || !CanAdmitAdapterFrame(candidate, candidateTraceContext)
                || separated is not null && !IsSeparatedWorkCurrent(separated))
            {
                if (separated is not null && !IsSeparatedWorkCurrent(separated)) PublishLateSingle(separated);
                owner?.Dispose();
                owner = null;
                lifetime = null;
                RenderFallback();
                return true;
            }

            // The compositor owns and disposes the submitted operation.  The
            // operation owns a presentation ref; the adapter keeps a separate
            // owner ref in the retained marker until it is retired.
            var presentationReference = lifetime.TryAcquirePresentationReference()
                ?? throw new InvalidOperationException("The accepted frame was retired before transfer.");
            try
            {
                presentation = new FrameDrawOperation(
                    presentationReference,
                    new SizeD(Bounds.Width, Bounds.Height),
                    candidateTraceContext,
                    FrameTraceSink);
                if (CompatibleInertiaRelease() is { } release && IsInertiaFinalFrame(release, candidate.Snapshot))
                    presentation.FinalInertiaFrameDrawn = () => ClearInertiaRelease(release);
            }
            catch
            {
                presentationReference.Dispose();
                throw;
            }
            transferAttempted = true;
            // The test injection is the pre-handoff external boundary.  It
            // may change the desired state or throw; the accepted tuple is
            // not changed until the final current check below succeeds.
            var presentationOperation = presentation!;
            var priorTransferState = _adapterTransferInProgress;
            _adapterTransferInProgress = true;
            try
            {
                InvokeTransferPresentationInjection(presentationOperation);
            }
            finally
            {
                _adapterTransferInProgress = priorTransferState;
            }
            candidate = _presentationAdapter!.RefreshRasterSnapshot(candidate);
            if (!TouchCurrent() || !CanAdmitAdapterFrame(candidate, candidateTraceContext)
                || separated is not null && !IsSeparatedWorkCurrent(separated))
            {
                if (separated is not null && !IsSeparatedWorkCurrent(separated)) PublishLateSingle(separated);
                presentationOperation.Dispose();
                owner?.Dispose();
                owner = null;
                lifetime = null;
                var retry = _adapterPendingRender;
                _adapterPendingRender = false;
                if (retry) RequestAdapterInvalidateAfterRender();
                RenderFallback();
                return true;
            }

            if (separated is { Lifetime.IsSeparated: false } && _singlePendingInput is not null)
            {
                // Keep the original worker ownership and consumed sequence.
                keepSeparated = true;
                presentationOperation.Dispose();
                owner?.Dispose();
                owner = null;
                lifetime = null;
                RenderFallback();
                return true;
            }
            // A reentrant overlay apply may have advanced the candidate during pre-transfer.
            lifetime.LoadTicket = presentationOperation.LoadTicket = CreateLoadDrawTicket(candidate, lifetime);
            owner ??= new FrameDrawOperation(separated!.TakeOwner());
            var candidateOverlay = CreateAdapterOverlay(candidate.Snapshot);
            var previous = _adapterDrawOperation;
            var previousLifetime = _adapterFrameOwner;
            var previousOverlay = _adapterOverlayOperation;
            var previousIdentity = _adapterFrameIdentity;
            var previousSnapshot = _adapterAcceptedSnapshot;
            var previousFrameSnapshot = _adapterFrameSnapshot;
            var attributionCommit = BeginAttributionPresentation(candidate.Attribution);
            transaction = new AdapterPresentationTransaction(
                owner,
                lifetime,
                candidateOverlay,
                candidate.Identity,
                candidate.Snapshot,
                previous,
                previousLifetime,
                previousOverlay,
                previousIdentity,
                previousSnapshot,
                previousFrameSnapshot,
                attributionCommit)
            {
                PreviousOverlayImages = _adapterAcceptedOverlayImages,
            };
            _adapterPresentationTransaction = transaction;

            // This is the accepted linearization point.  No external
            // callback is placed between these assignments and the sink
            // handoff, so a sink observes one coherent B tuple.
            _presentationAdapter?.RevokeRetainedImageDisplay();
            _adapterDrawOperation = owner;
            _adapterFrameOwner = lifetime;
            _adapterFrameIdentity = candidate.Identity;
            _adapterAcceptedSnapshot = candidate.Snapshot;
            _adapterAcceptedOverlayImages = candidateOverlay?.MarkerImages;
            _adapterFrameSnapshot = candidate.Snapshot;
            _adapterPendingOverlaySnapshot = null;
            _adapterOverlayOperation = candidateOverlay;

            if (candidateTraceContext is { } imageTrace)
                RecordFrameTrace(imageTrace.Event(
                    FrameTraceStage.Image,
                    FrameTraceReason.ImagePresent,
                    imagePresent: true,
                    intersects: TraceRectIntersects(
                        new Size(
                            candidate.Frame.Viewport.Metrics.LogicalSize.Width,
                            candidate.Frame.Viewport.Metrics.LogicalSize.Height),
                        Bounds.Size)));
            if (candidateTraceContext is { } transferTrace)
                RecordFrameTrace(transferTrace.Event(FrameTraceStage.Transfer, FrameTraceReason.Started));
            if (HasCompositionPresentationForTesting && !DirectAdapterFramesForTesting)
            {
                if (!SendCompositionFrame(lifetime, candidate.Snapshot, newCandidate: true, frameOrigin: frameOrigin))
                    throw new InvalidOperationException("Candidate images were not ready for composition.");
                presentationOperation.Dispose();
            }
            else TransferAdapterPresentation(presentationOperation, CustomSinkForTesting ?? context.Custom);
            transferSucceeded = true;
            if (candidateTraceContext is { } transferredTrace)
                RecordFrameTrace(transferredTrace.Event(
                    FrameTraceStage.Transfer, FrameTraceReason.TransferSuccess));

            if (!ReferenceEquals(_adapterPresentationTransaction, transaction)
                || transaction.Outcome != AdapterTransactionOutcome.Active)
            {
                // A sink-side terminal/detach callback already resolved the
                // transaction and its resources.  The outer handoff cannot
                // resurrect them.
                owner = null;
                lifetime = null;
                committed = true;
                return true;
            }

            CommitAdapterPresentationTransaction(transaction);
            if (transaction.Outcome == AdapterTransactionOutcome.Committed
                && ReferenceEquals(_adapterFrameOwner, lifetime)
                && _panPreviewImage is not null)
                ClearPanPreview(suppressAcceptedFrame: false);
            committed = true;
            owner = null;
            lifetime = null;
        }
        catch (Exception exception)
        {
            if (separated is not null && _pairRequest == separated.Request)
                _pairFaultSuppressed = true;
            // A Custom transfer failure is part of the adapter boundary. Keep
            // the first non-fatal fault for diagnostics.  The compositor
            // callback boundary absorbs recoverable callback faults; the
            // previous accepted owner remains authoritative for the next
            // render pass.
            var processFatal = AvaloniaMapPresentationAdapter.IsProcessFatal(exception);
            if (!processFatal)
            {
                _presentationAdapter?.RecordRenderStageFault(exception);
                if (exception is not OperationCanceledException && _presentationAdapter is { } adapter)
                    ObserveMapLoadResult(candidate.Snapshot, MapLoadState.Failed, [new(MapLoadFailureKind.Rendering)],
                        () => ReferenceEquals(adapter, _presentationAdapter) && adapter.IsLoadObservationCurrent(
                            candidate.Snapshot, candidate.Identity.SessionGeneration, candidate.Identity.SubmissionRevision,
                            candidate.Identity.InvalidationSequence));
            }
            if (transferAttempted && !transferSucceeded && candidateTraceContext is { } failedTransferTrace)
                RecordFrameTrace(failedTransferTrace.Event(
                    FrameTraceStage.Transfer,
                    FrameTraceReason.TransferFailure,
                    error: FrameTraceClassification.Classify(exception)));

            if (transaction is { Outcome: AdapterTransactionOutcome.Active } active)
            {
                RollbackAdapterPresentationTransaction(active);
                owner = null;
                lifetime = null;
                committed = true;
            }
            else if (!committed && transaction is null)
            {
                try { presentation?.Dispose(); }
                catch { }
                try { owner?.Dispose(); }
                catch { lifetime?.ReleaseOwnerReference(); }
            }
            if (transaction is null && _adapterPendingRender)
            {
                _adapterPendingRender = false;
                RequestAdapterInvalidateAfterRender();
            }
            if (transferAttempted && !transferSucceeded && !processFatal)
            {
                // The observer's existing contract is post-cleanup. A worker
                // still owns the candidate when its pre-handoff hook fails.
                if (separated is not null)
                {
                    try { FinishSeparatedFrame(separated); }
                    catch (Exception cleanup) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(cleanup))
                    { _presentationAdapter?.RecordRenderStageFault(cleanup); }
                }
                InvokeTransferFailureObserverNoThrow(exception);
            }
            if (!processFatal && !touchOnly && _panPreviewImage is not null)
            {
                try { RenderPanPreview(context); }
                catch (Exception previewException) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(previewException))
                {
                    _presentationAdapter?.RecordRenderStageFault(previewException);
                }
            }
            if (!processFatal) return true;
            throw;
        }
        finally
        {
            // A composition send uses only the ready images' independent box;
            // the legacy pre-handoff marker must also be released when that
            // send throws after the accepted transaction has been installed.
            if (!transferSucceeded) presentation?.Dispose();
            if (separated is not null && !keepSeparated)
            {
                FinishSeparatedFrame(separated);
                if (!separated.Lifetime.IsSeparated && !candidate.Identity.IsComplete
                    && ReferenceEquals(separated.Adapter, _presentationAdapter)
                    && separated.Adapter.IsFrameCurrentWithNewerData(candidate))
                    RequestAdapterInvalidateAfterRender();
            }
        }
        return true;
    }

    private void RenderRetainedOrPanPreview(DrawingContext context)
    {
        if (_panPreviewImage is not null) RenderPanPreview(context);
        else RenderRetainedAdapterFrame(context);
    }

    internal void RenderRetainedAdapterFrame(DrawingContext context)
    {
        // A custom sink can synchronously re-enter Render.  The outer sink is
        // already presenting the accepted tuple, so submitting it again
        // would recurse indefinitely (and could admit a newer candidate).
        // Record the retry and let the outer transaction schedule the next
        // pass instead.
        if (_adapterTransferInProgress)
        {
            _adapterPendingRender = true;
            return;
        }

        var hold = CompatibleInertiaRelease();
        if (hold is not null && (_adapterAcceptedSnapshot is not { } accepted
            || !IsInertiaFinalFrame(hold, accepted) || _adapterFrameIdentity?.IsComplete != true)
            && RenderInertiaRelease(context))
            return;

        if (_adapterFrameOwner is { } lifetime)
        {
            if (HasCompositionPresentationForTesting && !DirectAdapterFramesForTesting)
            {
                if (KeepsInertiaWheelHold() || KeepsPictureForNextInput()) return;
                if (_compositionPacket?.WheelOverlay is not null
                    || _adapterAcceptedSnapshot is { Overlays.Count: > 0 } && _wheelRetainedInputPacket is not null)
                {
                    RetryPendingWheelOverlayPreview();
                    if (KeepCurrentWheelOverlayPreview(lifetime)) return;
                }
                if (TryGetRetainedOverlayWheel(out _, out _)) return;
                using var reference = lifetime.TryAcquirePresentationReference();
                if (reference is null || _adapterAcceptedSnapshot is not { } snapshot) return;
                _presentationAdapter!.TryGetCompositionImagePlacement(reference, snapshot, Bounds.Size, out var transform,
                    out var placementEligibility);
                if (transform is null && System.Threading.Volatile.Read(ref _suppressRetainedFrameForPanPreview) != 0) return;
                SendCompositionFrame(lifetime, snapshot, transform, reuseCurrentWheelPreview: true,
                    provisionalEligibility: placementEligibility);
                return;
            }
            var presentationReference = lifetime.TryAcquirePresentationReference();
            if (presentationReference is null) return;
            var traceContext = _frameTraceCollector is not null && _adapterFrameIdentity is { } identity
                ? CreateFrameTraceContext(identity)
                : null;
            FrameDrawOperation presentation;
            try
            {
                var transformed = _presentationAdapter?.TryCreateRetainedImagePresentation(
                    presentationReference, _adapterAcceptedSnapshot, Bounds.Size, traceContext, FrameTraceSink);
                if (transformed is null && System.Threading.Volatile.Read(ref _suppressRetainedFrameForPanPreview) != 0)
                {
                    presentationReference.Dispose();
                    return;
                }
                presentation = transformed ?? new FrameDrawOperation(
                    presentationReference,
                    new SizeD(Bounds.Width, Bounds.Height),
                    traceContext,
                    FrameTraceSink);
                if (hold is null) presentation.LoadTicket = lifetime.LoadTicket;
                if (hold is not null && transformed is null)
                    presentation.FinalInertiaFrameDrawn = () => ClearInertiaRelease(hold);
            }
            catch
            {
                presentationReference.Dispose();
                throw;
            }
            if (traceContext is { } imageTrace)
                RecordFrameTrace(imageTrace.Event(
                    FrameTraceStage.Image,
                    FrameTraceReason.ImagePresent,
                    imagePresent: true,
                    intersects: presentation.ImageTransformForTesting is { } imageTransform
                        ? imageTransform.Intersects(Bounds.Size) : TraceRectIntersects(
                        new Size(
                            lifetime.Frame.Viewport.Metrics.LogicalSize.Width,
                            lifetime.Frame.Viewport.Metrics.LogicalSize.Height),
                        Bounds.Size)));
            if (traceContext is { } startTrace)
                RecordFrameTrace(startTrace.Event(FrameTraceStage.Transfer, FrameTraceReason.Started));
            try
            {
                TransferAdapterPresentation(presentation, CustomSinkForTesting ?? context.Custom);
                if (traceContext is { } successTrace)
                    RecordFrameTrace(successTrace.Event(
                        FrameTraceStage.Transfer, FrameTraceReason.TransferSuccess));
            }
            catch (Exception exception) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(exception))
            {
                if (traceContext is { } failedTrace)
                    RecordFrameTrace(failedTrace.Event(
                        FrameTraceStage.Transfer,
                        FrameTraceReason.TransferFailure,
                        error: FrameTraceClassification.Classify(exception)));
                _presentationAdapter?.RecordRenderStageFault(exception);
                return;
            }
            InvokeRenderStageObserverNoThrow("map-labels");
            return;
        }

        // The deterministic adapter seam installs an operation directly.  It
        // is not backed by a compositor-owned frame and remains compatible
        // with the existing state-machine tests.
        if (System.Threading.Volatile.Read(ref _suppressRetainedFrameForPanPreview) == 0
            && _adapterDrawOperation is { } retained)
        {
            try
            {
                context.Custom(retained);
            }
            catch (Exception exception) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(exception))
            {
                _presentationAdapter?.RecordRenderStageFault(exception);
                return;
            }
            InvokeRenderStageObserverNoThrow("map-labels");
        }
    }

    // Borrowed completed image; tests must not dispose or retain ownership.
    internal Action<PanPreviewImage>? AfterDisplayedPanCaptureForTesting { get; set; }

    private enum PanPreviewCaptureResult { Captured, Deferred, Faulted }

    private PanPreviewCaptureResult TryCapturePanPreview()
    {
        if (_presentationMode != MapPresentationMode.AdapterLive
            || _adapterFrameOwner is not { } lifetime)
            return PanPreviewCaptureResult.Deferred;

        FrameTraceContext? traceContext = null;
        PanPreviewImage? captured = null;
        try
        {
            traceContext = _frameTraceCollector is not null && _adapterFrameIdentity is { } identity
                ? CreateFrameTraceContext(identity, kind: FrameTraceKind.Preview)
                : null;
            using var reference = lifetime.TryAcquirePresentationReference();
            if (reference is null) return PanPreviewCaptureResult.Deferred;
            var accepted = _adapterAcceptedSnapshot;
            if (accepted is not null && _presentationAdapter?.SnapshotForTesting is { } current
                && !accepted.SameMapPreviewInputs(current))
                return PanPreviewCaptureResult.Deferred;
            InvalidatePanBufferGeneration();
            var display = _presentationAdapter?.TryGetReadyImageDisplay(reference, accepted, Bounds.Size);
            if (display is not null)
            {
                captured = PanPreviewImage.CaptureDisplayed(display, traceContext);
                AfterDisplayedPanCaptureForTesting?.Invoke(captured);
                if (!ReferenceEquals(lifetime, _adapterFrameOwner)
                    || _disposed || _presentationMode != MapPresentationMode.AdapterLive
                    || _presentationAdapter?.IsReadyImageDisplayCurrent(display) != true) return PanPreviewCaptureResult.Deferred;
            }
            else
            {
                // Never turn a pending scaled presentation back into an
                // unscaled capture merely because its ready gate is closed.
                if (accepted is null || accepted.Camera.Center != Center || accepted.Camera.Zoom != Zoom)
                    return PanPreviewCaptureResult.Deferred;
                captured = PanPreviewImage.TryCaptureReady(reference, accepted, traceContext);
                if (captured is null)
                {
                    // A ready hint may race a compositor draw holding the gate.
                    // Retry on a later move; never generate or wait in input.
                    return PanPreviewCaptureResult.Deferred;
                }
                if (!ReferenceEquals(lifetime, _adapterFrameOwner) || _disposed
                    || _presentationMode != MapPresentationMode.AdapterLive
                    || !ReferenceEquals(accepted, _adapterAcceptedSnapshot)
                    || accepted.Camera.Center != Center || accepted.Camera.Zoom != Zoom) return PanPreviewCaptureResult.Deferred;
            }
            // Publish without an external callback between the final check and
            // exchange. Retire the old pixels/tokens only after the new tuple.
            var previous = _panPreviewImage;
            var retainedBase = _panPreviewRetainedBase;
            var previousEligibility = _panPreviewDisplayEligibility;
            var previousWasTemporary = _panPreviewCandidateIdentity is not null || previousEligibility is not null;
            _panPreviewRetainedBase = null;
            _panPreviewDisplayEligibility = null;
            _panPreviewCandidateIdentity = null;
            _panPreviewHeldForBuffer = false;
            _panReleaseSnapshot = null;
            _panReleaseCamera = null;
            _panPreviewCenter = null;
            SetPanPreviewImage(captured);
            captured = null;
            _panPreviewVisualCenter = WebMercator.Unproject(_panPreviewImage!.Viewport.Camera.CenterWorld);
            previousEligibility?.Invalidate();
            if (previousWasTemporary) previous?.InvalidateDisplayEligibility();
            previous?.Dispose();
            retainedBase?.Dispose();
            return PanPreviewCaptureResult.Captured;
        }
        catch (Exception exception) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(exception))
        {
            if (traceContext is { } failedCaptureTrace)
                RecordFrameTrace(failedCaptureTrace.Event(
                    FrameTraceStage.Image,
                    FrameTraceReason.ImageAbsent,
                    error: FrameTraceClassification.Classify(exception)));
            _presentationAdapter?.RecordRenderStageFault(exception);
            return PanPreviewCaptureResult.Faulted;
        }
        finally { captured?.Dispose(); }
    }

    private void ClearPanPreview(bool suppressAcceptedFrame = true, bool preserveSingle = false) =>
        ClearPanPreviewCore(suppressAcceptedFrame, preserveSingle, null);

    private void ClearPanPreviewCore(bool suppressAcceptedFrame, bool preserveSingle, PanInertiaRun? handoffRun,
        ulong? keepHoldOfInput = null)
    {
        RetireTilePreview();
        InvalidatePanBufferGeneration(preserveSingle: preserveSingle, handoffRun: handoffRun);
        var preview = _panPreviewImage;
        var retainedBase = _panPreviewRetainedBase;
        var displayEligibility = System.Threading.Interlocked.Exchange(
            ref _panPreviewDisplayEligibility, null);
        var wasTemporaryCandidatePreview = _panPreviewCandidateIdentity is not null
            || displayEligibility is not null;
        SetPanPreviewImage(null);
        _panPreviewRetainedBase = null;
        _panPreviewCandidateIdentity = null;
        _panPreviewHeldForBuffer = false;
        _panReleaseSnapshot = null;
        _panReleaseCamera = null;
        _panPreviewCenter = null;
        _panPreviewVisualCenter = null;
        if (wasTemporaryCandidatePreview && suppressAcceptedFrame)
            System.Threading.Interlocked.Exchange(ref _suppressRetainedFrameForPanPreview, 1);
        displayEligibility?.Invalidate();
        if (wasTemporaryCandidatePreview)
            preview?.InvalidateDisplayEligibility();
        preview?.Dispose();
        retainedBase?.Dispose();
        // The temporary candidate has no valid accepted-frame fallback. Its
        // old eligibility bit is no longer consulted by native composition;
        // carry that loss of display permission through the one message stream.
        if (wasTemporaryCandidatePreview && suppressAcceptedFrame)
            InvalidateCompositionSelection(PresentationInvalidation.Input, keepHoldOfInput);
    }


    private bool CanRenderCandidatePreview(AdapterFrameIdentity identity, CameraState sourceCamera) =>
        !_disposed
        && _presentationMode == MapPresentationMode.AdapterLive
        && _presentationAdapter is { } adapter
        && adapter.IsFrameCurrentForPreview(identity, sourceCamera)
        && adapter.IsSeparatedRasterCurrent(identity)
        && _temporaryPreviewBounds == Bounds.Size && _temporaryPreviewScale == GetRenderScaling();

    private bool PanPreviewIntersects(PanPreviewImage preview, LngLat desiredCenter)
    {
        if (!preview.HasImage
            || preview.Viewport.Metrics.LogicalSize.Width < Bounds.Width
            || preview.Viewport.Metrics.LogicalSize.Height < Bounds.Height)
        {
            return false;
        }
        var offset = PanPreviewOffset(preview.Viewport, desiredCenter);
        var imageRect = PanPreviewDrawOperation.ImageRect(preview, offset, Bounds.Size);
        return PreviewIntersectsViewport(imageRect, Bounds.Size);
    }

    private bool PanPreviewMatches(ViewportSnapshot viewport) =>
        _panPreviewCenter is { } center
        && viewport.Camera.CenterWorld == WebMercator.Project(center)
        && viewport.Camera.Zoom == Zoom;

    private bool PanPreviewMatchesForTrace(
        ViewportSnapshot viewport,
        out bool? centerMatches,
        out bool? requestZoomMatches)
    {
        // Mirror the existing short-circuit predicate so trace mode records
        // the evaluated prefix without running a comparison a second time.
        requestZoomMatches = null;
        if (_panPreviewCenter is not { } center)
        {
            centerMatches = false;
            return false;
        }

        centerMatches = viewport.Camera.CenterWorld == WebMercator.Project(center);
        if (!centerMatches.Value) return false;
        requestZoomMatches = viewport.Camera.Zoom == Zoom;
        return requestZoomMatches.Value;
    }

    private static bool CanCompositeProgressForTrace(
        ViewportSnapshot previous,
        ViewportSnapshot candidate,
        out bool? metricsMatch,
        out bool? zoomMatches,
        out bool? bearingMatches,
        out bool? paddingMatches)
    {
        // Keep CanCompositeProgress's comparison order and stop at its first
        // failure; skipped facts stay null rather than being reported false.
        metricsMatch = previous.Metrics == candidate.Metrics;
        zoomMatches = null;
        bearingMatches = null;
        paddingMatches = null;
        if (!metricsMatch.Value) return false;

        zoomMatches = previous.Camera.Zoom == candidate.Camera.Zoom;
        if (!zoomMatches.Value) return false;

        bearingMatches = previous.Camera.BearingDegrees == candidate.Camera.BearingDegrees;
        if (!bearingMatches.Value) return false;

        paddingMatches = previous.Camera.PaddingLogical == candidate.Camera.PaddingLogical;
        return paddingMatches.Value;
    }

    private static FrameTracePreviewReason DetermineIncompletePreviewReason(
        bool? candidateCurrent,
        bool? holdSuppressed,
        bool? previewIntersects,
        bool? centerMatches,
        bool? requestZoomMatches,
        bool? metricsMatch,
        bool? previewZoomMatches,
        bool? bearingMatches,
        bool? paddingMatches)
    {
        if (candidateCurrent == false) return FrameTracePreviewReason.CandidateStale;
        if (holdSuppressed == true) return FrameTracePreviewReason.Suppressed;
        if (previewIntersects == false) return FrameTracePreviewReason.Offscreen;
        if (centerMatches == false) return FrameTracePreviewReason.CenterMismatch;
        if (requestZoomMatches == false) return FrameTracePreviewReason.RequestZoomMismatch;
        if (metricsMatch == false) return FrameTracePreviewReason.MetricsMismatch;
        if (previewZoomMatches == false) return FrameTracePreviewReason.PreviewZoomMismatch;
        if (bearingMatches == false) return FrameTracePreviewReason.BearingMismatch;
        if (paddingMatches == false) return FrameTracePreviewReason.PaddingMismatch;
        return FrameTracePreviewReason.CandidateIncomplete;
    }

    private void MovePanPreviewVisualCenter(Point previous, Point current)
    {
        UpdateTilePreviewPosition();
        if (_panPreviewImage is not { } preview) return;
        _presentationAdapter?.ClearPreviewDrawnMapping();
        var visualCenter = _panPreviewVisualCenter
            ?? WebMercator.Unproject(preview.Viewport.Camera.CenterWorld);
        var viewport = new ViewportSnapshot(
            CreateCamera(visualCenter, preview.Viewport.Camera.Zoom), preview.Viewport.Metrics);
        var projector = new ScreenProjector(viewport);
        var previousWorld = projector.Unproject(new ScreenPoint(previous.X, previous.Y));
        var currentWorld = projector.Unproject(new ScreenPoint(current.X, current.Y));
        var oldCenter = viewport.Camera.CenterWorld;
        _panPreviewVisualCenter = WebMercator.Unproject(new WorldXY(
            oldCenter.X + previousWorld.X - currentWorld.X,
            oldCenter.Y + previousWorld.Y - currentWorld.Y));
    }

    private Point PanPreviewOffset(ViewportSnapshot source, LngLat desired)
    {
        // The preview is an image at its captured zoom. While a relative
        // zoom is pending, keep showing the moved image at that same scale
        // until a complete frame for the new camera is admitted.
        var offset = PanImagePlacement.Translation(source, desired);
        return new Point(offset.X, offset.Y);
    }

    private enum PressPreviewPreparation { Ready, Unavailable, Aborted }

    private bool CanCaptureOrdinaryPressPreview()
    {
        if (_adapterAcceptedSnapshot is { } accepted && accepted.Camera.Center == Center && accepted.Camera.Zoom == Zoom)
            return true;
        // The ready-image path can also capture a transformed raster without markers.
        using var reference = _adapterFrameOwner?.TryAcquirePresentationReference();
        return reference is not null
            && _presentationAdapter?.TryGetReadyImageDisplay(reference, _adapterAcceptedSnapshot, Bounds.Size) is not null;
    }

    private PressPreviewPreparation PrepareRetainedPreviewForPress()
    {
        if (_panPreviewImage is not { } preview || _panPreviewCandidateIdentity is not null) return PressPreviewPreparation.Ready;
        if (preview.InputSnapshot is { } basis && _presentationAdapter?.SnapshotForTesting is { } current
            && !basis.SameMapPreviewInputs(current))
        {
            ClearPanPreview(preserveSingle: true);
            return PressPreviewPreparation.Ready;
        }
        var display = _presentationAdapter?.TryGetPreviewDisplay(preview, _adapterAcceptedSnapshot, Bounds.Size,
            _panPreviewVisualCenter, forDragContinuation: true);
        if (display is null) return preview.Viewport.Camera.Zoom == Zoom
            && (_panPreviewVisualCenter ?? WebMercator.Unproject(preview.Viewport.Camera.CenterWorld)) == Center
            ? PressPreviewPreparation.Ready : PressPreviewPreparation.Unavailable;
        if (preview.Viewport.Camera.Zoom == display.Target.Camera.Zoom
            && (_panPreviewVisualCenter ?? WebMercator.Unproject(preview.Viewport.Camera.CenterWorld))
                == WebMercator.Unproject(display.Target.Camera.CenterWorld)) return PressPreviewPreparation.Ready;
        if (!preview.TryAcquire()) return PressPreviewPreparation.Unavailable;
        PanPreviewImage? captured = null;
        try
        {
            captured = preview.CaptureTransformed(display, preview.TraceContext);
            AfterDisplayedPanCaptureForTesting?.Invoke(captured);
            if (!ReferenceEquals(preview, _panPreviewImage) || _disposed
                || _presentationAdapter?.IsPreviewDisplayCurrent(display) != true) return PressPreviewPreparation.Aborted;
            SetPanPreviewImage(captured);
            captured = null;
            _panPreviewVisualCenter = WebMercator.Unproject(_panPreviewImage.Viewport.Camera.CenterWorld);
            _panPreviewCenter = _panPreviewVisualCenter;
            _panPreviewHeldForBuffer = false;
            _panReleaseSnapshot = null;
            _panReleaseCamera = null;
            var oldDisplayEligibility = _panPreviewDisplayEligibility;
            var oldRetainedBase = _panPreviewRetainedBase;
            _panPreviewDisplayEligibility = null;
            _panPreviewRetainedBase = null;
            oldDisplayEligibility?.Invalidate();
            oldRetainedBase?.Dispose();
            preview.Dispose();
            return PressPreviewPreparation.Ready;
        }
        catch (Exception exception) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(exception))
        { _presentationAdapter?.RecordRenderStageFault(exception); return PressPreviewPreparation.Aborted; }
        finally { captured?.Dispose(); preview.Dispose(); }
    }

    private bool RenderPanPreview(DrawingContext context)
    {
        if (RenderInertiaRelease(context)) return true;
        if (_panPreviewImage is not { } preview) return false;
        if (!preview.IsDisplayEligible
            || (_panPreviewCandidateIdentity is { } candidateIdentity
                && !CanRenderCandidatePreview(candidateIdentity, preview.Viewport.Camera)))
        {
            if (_panPreviewCandidateIdentity is not null) DiscardPreviewPixels();
            else ClearPanPreviewCore(true, false, null, _compositionHold?.Input);
            return false;
        }
        var traceContext = _frameTraceCollector is null ? null : CreateFrameTraceContext(preview);
        var desired = _panPreviewVisualCenter ?? Center;
        var source = preview.Viewport;
        if (source.Metrics.LogicalSize.Width < Bounds.Width
            || source.Metrics.LogicalSize.Height < Bounds.Height)
        {
            if (traceContext is { } tooSmallTrace)
                RecordFrameTrace(tooSmallTrace.Event(
                    FrameTraceStage.Skip, FrameTraceReason.NoDrawWork,
                    imagePresent: preview.HasImage));
            if (_panPreviewCandidateIdentity is not null)
            {
                ClearPanPreview();
                return false;
            }
            if (_panInertia is null) RenderRetainedAdapterFrame(context);
            return false;
        }

        var offset = PanPreviewOffset(source, desired);
        var display = (!_isPanning || _panPreviewMovementDisabled) && _panPreviewCandidateIdentity is null
            ? _presentationAdapter?.TryGetPreviewDisplay(preview, _adapterAcceptedSnapshot, Bounds.Size, _panPreviewVisualCenter)
            : null;
        var ordinaryPreview = !_isPanning && !_panPreviewMovementDisabled
            && _panPreviewCandidateIdentity is null && !_panPreviewHeldForBuffer && _panReleaseSnapshot is null;
        if (!ordinaryPreview) _presentationAdapter?.ClearPreviewDrawnMapping();
        var composition = HasCompositionPresentationForTesting && !DirectAdapterFramesForTesting;
        var mapping = ordinaryPreview && !composition ? _presentationAdapter?.TryGetPreviewRenderMapping(
            preview, _adapterAcceptedSnapshot, Bounds.Size, _panPreviewVisualCenter) : null;
        var compositionRect = ordinaryPreview && composition
            ? _presentationAdapter?.TryGetCompositionPreviewPlacement(preview, _adapterAcceptedSnapshot, Bounds.Size, _panPreviewVisualCenter)
            : null;
        if (_panPreviewMovementDisabled && display is null) return false;
        var imageRect = compositionRect ?? mapping?.Destination ?? display?.Destination ?? PanPreviewDrawOperation.ImageRect(preview, offset, Bounds.Size);
        var intersects = PreviewIntersectsViewport(imageRect, Bounds.Size);
        if (traceContext is { } imageTrace)
            RecordFrameTrace(imageTrace.Event(
                FrameTraceStage.Image,
                preview.HasImage ? FrameTraceReason.ImagePresent : FrameTraceReason.ImageAbsent,
                imagePresent: preview.HasImage,
                intersects: intersects));
        if (!preview.HasImage || !intersects)
        {
            if (traceContext is { } skipTrace)
                RecordFrameTrace(skipTrace.Event(
                    FrameTraceStage.Skip,
                    preview.HasImage ? FrameTraceReason.Outside : FrameTraceReason.ImageAbsent,
                    imagePresent: preview.HasImage));
            return false;
        }
        if (_panPreviewCandidateIdentity is { } latestCandidateIdentity)
        {
            BeforeCandidatePreviewHandoffForTesting?.Invoke();
            desired = _panPreviewVisualCenter ?? Center;
            offset = PanPreviewOffset(source, desired);
            imageRect = PanPreviewDrawOperation.ImageRect(preview, offset, Bounds.Size);
            intersects = PreviewIntersectsViewport(imageRect, Bounds.Size);
            if (!CanRenderCandidatePreview(latestCandidateIdentity, preview.Viewport.Camera)
                || !preview.HasImage
                || !intersects)
            {
                DiscardPreviewPixels();
                return false;
            }
        }
        PanPreviewDrawOperation? operation = null;
        var isTemporaryCandidatePreview = _panPreviewCandidateIdentity is not null;
        if (traceContext is { } transferTrace)
            RecordFrameTrace(transferTrace.Event(FrameTraceStage.Transfer, FrameTraceReason.Started));
        try
        {
            if (HasCompositionPresentationForTesting && !DirectAdapterFramesForTesting)
            {
                if (!SendCompositionPreview(preview, imageRect)) return false;
            }
            else
            {
                var run = _panInertia is { Ending: false } active ? active : null;
                var destination = new PresentationRect(imageRect.X, imageRect.Y, imageRect.Width, imageRect.Height);
                var raster = preview.RasterBounds;
                var target = CompositionTargetFromImage(preview.Viewport, destination,
                    new(raster.X, raster.Y, raster.Width, raster.Height), new(Bounds.Width, Bounds.Height));
                var overlay = CurrentPreviewOverlay(preview.InputSnapshot ?? _adapterAcceptedSnapshot);
                var plan = PresentationPacket.PrepareOverlay(overlay, target);
                var markers = ReferenceEquals(overlay?.Overlays, _adapterAcceptedSnapshot?.Overlays)
                    ? _adapterAcceptedOverlayImages : SkiaMarkerAdornments.CaptureImages(overlay?.Overlays);
                Action? recordDrawn = null;
                if (run is not null)
                {
                    recordDrawn = () =>
                    {
                        if (PresentationImages.TryCreate(preview) is not { } images) return;
                        run.RecordDirect(desired, target, images, new(0, 0, images.Geometry.Width, images.Geometry.Height),
                            destination, overlay: overlay, plan: plan, markers: markers);
                    };
                }
                operation = new PanPreviewDrawOperation(preview, offset, Bounds.Size,
                    traceContext, FrameTraceSink, display, mapping, GetInertiaPacketEligibility(),
                    recordDrawn, run?.Background, overlay is { Overlays.Count: > 0 }
                        ? canvas => PresentationRenderer.RenderOverlay(overlay, plan, markers, canvas)
                        : null);
                (PanPreviewCustomSinkForTesting ?? context.Custom)(operation);
            }
            if (traceContext is { } successTrace)
                RecordFrameTrace(successTrace.Event(
                    FrameTraceStage.Transfer, FrameTraceReason.TransferSuccess));
        }
        catch (Exception exception)
        {
            operation?.Dispose();
            if (traceContext is { } failedTrace)
                RecordFrameTrace(failedTrace.Event(
                    FrameTraceStage.Transfer,
                    FrameTraceReason.TransferFailure,
                    error: FrameTraceClassification.Classify(exception)));
            if (isTemporaryCandidatePreview)
            {
                // A failed compositor handoff must not escape Avalonia's render
                // dispatcher. Keep the owned image for a later redraw retry.
                _presentationAdapter?.RecordRenderStageFault(exception);
                return false;
            }
            throw;
        }
        return true;
    }

    private void CommitAdapterPresentationTransaction(AdapterPresentationTransaction transaction)
    {
        if (transaction.Outcome != AdapterTransactionOutcome.Active
            || !ReferenceEquals(_adapterPresentationTransaction, transaction))
        {
            return;
        }

        var priorTransferState = _adapterTransferInProgress;
        _adapterTransferInProgress = true;
        try
        {
            InvokeRenderStageObserverNoThrow("map-labels");
            if (transaction.Outcome == AdapterTransactionOutcome.Active
                && ReferenceEquals(_adapterPresentationTransaction, transaction))
            {
                // Keep the token active across the observer boundary.  A
                // render-stage observer may synchronously terminal-abort the
                // candidate; in that case it rolls back the un-published
                // attribution commit and owns all candidate cleanup.
                var previousOwner = transaction.PreviousOwner;
                var previousLifetime = transaction.PreviousLifetime;
                var previousOverlay = transaction.PreviousOverlay;
                transaction.PreviousOwner = null;
                transaction.PreviousLifetime = null;
                transaction.PreviousOverlay = null;

                // Keep A rollback-capable across the observer boundary.  Once
                // the observer returns with the token still current, B is
                // committed and the retained A owner/overlay is retired once.
                ReleaseAcceptedFrame(previousOwner, previousLifetime);
                previousOverlay?.Dispose();
                transaction.Outcome = AdapterTransactionOutcome.Committed;
                _adapterPresentationTransaction = null;
                if (ReferenceEquals(_adapterDrawOperation, transaction.CandidateOwner)
                    && ReferenceEquals(_adapterFrameOwner, transaction.CandidateLifetime)
                    && _adapterFrameIdentity == transaction.CandidateIdentity
                    && ReferenceEquals(_adapterAcceptedSnapshot, transaction.CandidateSnapshot))
                {
                    if (transaction.CandidateIdentity.IsComplete) _compositionHandler?.SetLateSingle(null);
                    transaction.CandidateOwner.TryWriteAdapterAccepted();
                    transaction.CandidateLifetime.LoadTicket?.Commit();
                }

                if (transaction.AttributionCommit is { } commit
                    && ReferenceEquals(_adapterAcceptedSnapshot, transaction.CandidateSnapshot)
                    && ReferenceEquals(_adapterFrameOwner, transaction.CandidateLifetime)
                    && ReferenceEquals(_currentAttribution, commit.Current))
                {
                    PublishAttributionPresentation(commit);
                }
            }
        }
        finally
        {
            _adapterTransferInProgress = priorTransferState;
        }

        var candidateStillAccepted = ReferenceEquals(_adapterAcceptedSnapshot, transaction.CandidateSnapshot)
            && ReferenceEquals(_adapterFrameOwner, transaction.CandidateLifetime)
            && _adapterFrameIdentity == transaction.CandidateIdentity;
        if (candidateStillAccepted)
            System.Threading.Interlocked.Exchange(ref _suppressRetainedFrameForPanPreview, 0);
        if (_adapterPendingRender)
        {
            _adapterPendingRender = false;
            if (candidateStillAccepted)
                RequestAdapterInvalidateAfterRender();
        }
    }

    private void RollbackAdapterPresentationTransaction(AdapterPresentationTransaction transaction)
    {
        if (transaction.Outcome != AdapterTransactionOutcome.Active
            || !ReferenceEquals(_adapterPresentationTransaction, transaction))
        {
            return;
        }

        _adapterPresentationTransaction = null;
        if (transaction.AttributionCommit is { } commit)
            RollbackAttributionPresentation(commit);

        _adapterDrawOperation = transaction.PreviousOwner;
        _adapterFrameOwner = transaction.PreviousLifetime;
        _adapterFrameIdentity = transaction.PreviousIdentity;
        _adapterAcceptedSnapshot = transaction.PreviousSnapshot;
        _adapterAcceptedOverlayImages = transaction.PreviousOverlayImages;
        _adapterFrameSnapshot = transaction.PreviousFrameSnapshot;
        _adapterOverlayOperation = transaction.PreviousOverlay;

        transaction.Outcome = AdapterTransactionOutcome.RolledBack;
        transaction.CandidateOverlay?.Dispose();
        transaction.CandidateOwner.Dispose();

        if (_adapterPendingRender)
        {
            _adapterPendingRender = false;
            RequestAdapterInvalidateAfterRender();
        }
    }

    private void DetachAdapterPresentationTransaction(AdapterPresentationTransaction transaction)
    {
        if (transaction.Outcome != AdapterTransactionOutcome.Active
            || !ReferenceEquals(_adapterPresentationTransaction, transaction))
        {
            return;
        }

        _adapterPresentationTransaction = null;
        if (transaction.AttributionCommit is { } commit)
            RollbackAttributionPresentation(commit);

        // Keep the accepted A frame/capture, but detach retires every
        // compositor overlay operation.  Reattach creates a fresh operation
        // from the restored immutable capture.
        _adapterDrawOperation = transaction.PreviousOwner;
        _adapterFrameOwner = transaction.PreviousLifetime;
        _adapterFrameIdentity = transaction.PreviousIdentity;
        _adapterAcceptedSnapshot = transaction.PreviousSnapshot;
        _adapterAcceptedOverlayImages = transaction.PreviousOverlayImages;
        _adapterFrameSnapshot = transaction.PreviousFrameSnapshot;
        _adapterOverlayOperation = null;

        transaction.Outcome = AdapterTransactionOutcome.Detached;
        _adapterPendingRender = false;
        transaction.CandidateOwner.Dispose();
        transaction.CandidateOverlay?.Dispose();
        transaction.PreviousOverlay?.Dispose();
    }

    private void AbortAdapterPresentationTransaction(AdapterPresentationTransaction transaction)
    {
        if (transaction.Outcome != AdapterTransactionOutcome.Active
            || !ReferenceEquals(_adapterPresentationTransaction, transaction))
        {
            return;
        }

        _adapterPresentationTransaction = null;
        if (transaction.AttributionCommit is { } commit)
            RollbackAttributionPresentation(commit);

        var currentOwner = _adapterDrawOperation;
        var currentLifetime = _adapterFrameOwner;
        var currentOverlay = _adapterOverlayOperation;
        _adapterDrawOperation = null;
        _adapterFrameOwner = null;
        _adapterOverlayOperation = null;
        _adapterFrameIdentity = null;
        _adapterAcceptedSnapshot = null;
        _adapterAcceptedOverlayImages = null;
        _adapterFrameSnapshot = null;
        _adapterPendingRender = false;
        transaction.Outcome = AdapterTransactionOutcome.TerminalAborted;

        // Both the old accepted tuple and the candidate tuple are
        // invalidated by a terminal transition.  Operations are idempotent,
        // which also covers a sink that is concurrently disposing its
        // transferred presentation reference.
        ReleaseAcceptedFrame(currentOwner, currentLifetime);
        var previousOwner = transaction.PreviousOwner;
        var previousLifetime = transaction.PreviousLifetime;
        transaction.PreviousOwner = null;
        transaction.PreviousLifetime = null;
        ReleaseAcceptedFrame(previousOwner, previousLifetime);
        currentOverlay?.Dispose();
        transaction.PreviousOverlay?.Dispose();
    }

    internal void CommitAdapterOverlay(MapSnapshot snapshot)
    {
        _presentationAdapter?.RevokeRetainedImageDisplay();
        EnsureUiThread();
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_adapterPresentationTransaction is { Outcome: AdapterTransactionOutcome.Active })
        {
            // A nested desired update must not mutate the tuple currently
            // being handed to the compositor.  Its candidate is admitted by
            // the invalidation scheduled when the outer transaction ends.
            _adapterPendingRender = true;
            return;
        }

        // There is no accepted frame to which an overlay can belong yet.  In
        // particular, an initial loading snapshot attached to a visual must
        // not publish markers ahead of its first frame candidate.  A control
        // that has not entered a visual tree can still use this method as a
        // deterministic, non-visible overlay bookkeeping seam; that pending
        // operation is retired when a visual is attached or a frame is
        // retired, and it never becomes part of the accepted capture.
        var hasAcceptedSnapshot = _adapterAcceptedSnapshot is not null;
        if (!hasAcceptedSnapshot && this.IsAttachedToVisualTree()) return;

        var images = SkiaMarkerAdornments.CaptureImages(snapshot.Overlays);
        var operation = _presentationAdapter?.IsAttachedForTesting == true
            ? CreateAdapterOverlay(snapshot, images)
            : null;
        var previous = _adapterOverlayOperation;
        if (hasAcceptedSnapshot)
        {
            _adapterAcceptedSnapshot = snapshot;
            _adapterAcceptedOverlayImages = images;
            _adapterPendingOverlaySnapshot = null;
        }
        else
            _adapterPendingOverlaySnapshot = snapshot;
        if (ReferenceEquals(previous?.CapturedOverlays, snapshot.Overlays)
            && previous?.SnapshotRevision == snapshot.Revision)
        {
            operation?.Dispose();
            return;
        }
        _adapterOverlayOperation = operation;
        previous?.Dispose();
        RequestAdapterInvalidateSafe();
    }

    private static OverlayDrawOperation? CreateAdapterOverlay(MapSnapshot snapshot) =>
        CreateAdapterOverlay(snapshot, SkiaMarkerAdornments.CaptureImages(snapshot.Overlays));

    private static OverlayDrawOperation? CreateAdapterOverlay(MapSnapshot snapshot,
        IReadOnlyDictionary<MapMarkerIcon, SkiaMarkerAdornments.Image>? images) =>
        snapshot.Overlays.Count == 0 ? null : new OverlayDrawOperation(snapshot, images);

    /// <summary>
    /// Recreates only the compositor operation from the last accepted
    /// immutable capture.  The desired adapter snapshot is intentionally not
    /// consulted, so a detached adapter cannot display pending B overlays on
    /// an accepted A frame after reattach.
    /// </summary>
    internal void RestoreAcceptedAdapterOverlay(MapSnapshot acceptedSnapshot)
    {
        EnsureUiThread();
        ArgumentNullException.ThrowIfNull(acceptedSnapshot);
        if (!ReferenceEquals(_adapterAcceptedSnapshot, acceptedSnapshot)) return;
        var operation = CreateAdapterOverlay(acceptedSnapshot, _adapterAcceptedOverlayImages);
        var previous = _adapterOverlayOperation;
        _adapterPendingOverlaySnapshot = null;
        _adapterOverlayOperation = operation;
        previous?.Dispose();
        RequestAdapterInvalidateSafe();
    }

    internal void RestorePendingAdapterOverlayForTesting()
    {
        EnsureUiThread();
        if (_adapterAcceptedSnapshot is not null
            || this.IsAttachedToVisualTree()
            || _adapterPendingOverlaySnapshot is not { } pending)
        {
            return;
        }

        var operation = CreateAdapterOverlay(pending);
        var previous = _adapterOverlayOperation;
        _adapterOverlayOperation = operation;
        previous?.Dispose();
        RequestAdapterInvalidateSafe();
    }

    internal bool TryAbortAdapterTransactionForDetach()
    {
        EnsureUiThread();
        if (_adapterPresentationTransaction is not { Outcome: AdapterTransactionOutcome.Active } transaction)
            return false;
        DetachAdapterPresentationTransaction(transaction);
        return true;
    }

    internal void RetireAdapterOverlay()
    {
        EnsureUiThread();
        var operation = _adapterOverlayOperation;
        _adapterOverlayOperation = null;
        if (this.IsAttachedToVisualTree())
            _adapterPendingOverlaySnapshot = null;
        operation?.Dispose();
        RequestAdapterInvalidateSafe();
    }

    internal void RenderAdapterOverlay(DrawingContext context)
    {
        if (HasCompositionPresentationForTesting && !DirectAdapterFramesForTesting) return;
        if (_panPreviewImage is not null) return;
        if (_adapterOverlayOperation is not { } operation) return;
        context.Custom(operation);
        InvokeRenderStageObserverNoThrow("overlay");
    }

    private long _adapterCameraApplySequence;

    internal void ApplyAdapterCamera(MapCamera camera)
        => ApplyAdapterCamera(camera, requestKey: null);

    internal bool ApplyAdapterCamera(MapCamera camera, R0RequestKey? requestKey)
    {
        EnsureUiThread();
        var changed = Center != camera.Center || Zoom != camera.Zoom;
        var cameraApplySequence = checked(++_adapterCameraApplySequence);
        _adapterApply = true;
        _cameraBatch = true;
        try
        {
            SetValue(CenterProperty, camera.Center);
            // A synchronous property callback can complete a newer camera
            // application, even when it restores this same Center value.
            if (cameraApplySequence != _adapterCameraApplySequence) return false;
            SetValue(ZoomProperty, camera.Zoom);
        }
        finally
        {
            _cameraBatch = false;
            _adapterApply = false;
        }

        RefreshLateSingleTarget();
        if (changed && requestKey is { } key)
        {
            R0InternalEvent.TryWriteIfEnabled(
                Volatile.Read(ref _r0CorrelationCollector),
                R0InternalEventKind.CameraCommitted,
                key);
        }
        RequestAdapterInvalidateSafe();
        return cameraApplySequence == _adapterCameraApplySequence;
    }

    internal void RetireAdapterFrame()
    {
        EnsureUiThread();
        ClearPendingPanCenter();
        InvalidateWheelFrameAcquisition(terminal: true);
        InvalidateHeldFrameAcquisition();
        _compositionHandler?.SetLateSingle(null);
        InvalidateCompositionSelection(PresentationInvalidation.Stop);
        _singlePendingInput = null;
        _presentationAdapter?.RevokeRetainedImageDisplay();
        ClearPanPreview();
        if (_adapterPresentationTransaction is { Outcome: AdapterTransactionOutcome.Active } transaction)
        {
            HideAttributionOverlay();
            AbortAdapterPresentationTransaction(transaction);
            return;
        }

        HideAttributionOverlay();
        var operation = _adapterDrawOperation;
        var frameOwner = _adapterFrameOwner;
        var overlay = _adapterOverlayOperation;
        _adapterDrawOperation = null;
        _adapterFrameOwner = null;
        _adapterOverlayOperation = null;
        _adapterFrameIdentity = null;
        _adapterAcceptedSnapshot = null;
        _adapterAcceptedOverlayImages = null;
        _adapterFrameSnapshot = null;
        _adapterPendingRender = false;
        _adapterPendingOverlaySnapshot = null;
        ReleaseAcceptedFrame(operation, frameOwner);
        overlay?.Dispose();
        RequestAdapterInvalidateSafe();
    }

    internal void RequestAdapterInvalidate()
    {
        if (_disposed || _presentationMode != MapPresentationMode.AdapterLive) return;
        if (_adapterTransferInProgress)
        {
            _adapterPendingRender = true;
            return;
        }
        RequestInvalidate();
    }

    private void RequestAdapterInvalidateSafe()
    {
        if (_adapterTransferInProgress)
        {
            _adapterPendingRender = true;
            return;
        }

        RequestInvalidate();
    }

    private void RequestAdapterInvalidateAfterRender()
    {
        // Avalonia rejects InvalidateVisual while a visual is in its render
        // callback.  Candidate completion/rollback can discover a pending
        // desired generation from the compositor sink, so defer exactly one
        // retry to the dispatcher rather than invalidating recursively.
        Dispatcher.UIThread.Post(RequestAdapterInvalidate);
    }

    internal void ReleasePresentationAdapter(AvaloniaMapPresentationAdapter adapter)
    {
        EnsureUiThread();
        if (!ReferenceEquals(_presentationAdapter, adapter)) return;
        CancelDoubleClickCandidate();
        EndCompositionPresentation(PresentationInvalidation.Dispose);
        RetireAdapterFrame();
        _presentationAdapter = null;
        if (!_disposed) _presentationMode = MapPresentationMode.AdapterVacant;
    }

    private void NotifyAdapterCameraPropertyChanged()
    {
        if (_adapterApply || _cameraBatch) return;
        if (_presentationMode == MapPresentationMode.AdapterLive)
        {
            if (_panPreviewCandidateIdentity is not null || !_isPanning)
                ClearPanPreview();
            _presentationAdapter!.RequestAppCamera(new MapCamera(Center, Zoom));
        }
    }

    private bool RequestAdapterCamera(LngLat center, double zoom)
    {
        if (_presentationMode != MapPresentationMode.AdapterLive) return false;
        if (_panPreviewCandidateIdentity is not null)
            ClearPanPreview();
        _presentationAdapter!.RequestCamera(new MapCamera(center, zoom));
        return true;
    }

    private bool RequestAdapterViewport(SizeD size, double scale, out bool delivered)
    {
        delivered = false;
        if (_presentationMode != MapPresentationMode.AdapterLive) return false;
        var viewport = new MapViewport(size.Width, size.Height, scale);
        if (_presentationAdapter!.RequestViewport(viewport)
            && _panPreviewImage is not null)
            ClearPanPreview();
        delivered = _presentationAdapter.HoldsViewport(viewport);
        return true;
    }

    internal bool AdmitAdapterFrameForTesting(
        AdapterFrameIdentity identity,
        FrameDrawOperation operation,
        AttributionSnapshot? attribution = null)
    {
        EnsureUiThread();
        ArgumentNullException.ThrowIfNull(operation);
        // The deterministic seam also drives attribution-only transitions
        // with a synthetic incomplete operation at a newer snapshot.  The
        // production compositor path below keeps the complete-frame guard.
        if (!CanAdmitAdapterFrame(identity, allowNewerIncomplete: true))
        {
            operation.Dispose();
            return false;
        }
        var previous = _adapterDrawOperation;
        var previousFrameOwner = _adapterFrameOwner;
        var attributionCommit = attribution is null ? null : BeginAttributionPresentation(attribution);
        var acceptedSnapshot = _presentationAdapter?.SnapshotForTesting;
        _adapterDrawOperation = operation;
        _adapterFrameOwner = null;
        _adapterFrameIdentity = identity;
        if (acceptedSnapshot?.Revision == identity.SnapshotRevision)
        {
            _adapterAcceptedSnapshot = acceptedSnapshot;
            _adapterAcceptedOverlayImages = SkiaMarkerAdornments.CaptureImages(acceptedSnapshot.Overlays);
            _adapterFrameSnapshot = acceptedSnapshot;
            _adapterPendingOverlaySnapshot = null;
        }
        ReleaseAcceptedFrame(previous, previousFrameOwner);
        if (attributionCommit is { } commit)
            PublishAttributionPresentation(commit);
        return true;
    }

    internal bool CanAdmitAdapterFrameForTesting(
        AdapterFrameIdentity identity,
        MapSnapshot snapshot,
        FrameTraceContext? traceContext = null)
    {
        EnsureUiThread();
        ArgumentNullException.ThrowIfNull(snapshot);
        return CanAdmitAdapterFrame(identity, snapshot, traceContext: traceContext);
    }

    private static void TransferPresentation(
        FrameDrawOperation operation,
        Action<FrameDrawOperation> sink) =>
        FrameDrawOwnership.Transfer(operation, sink, operation.Dispose);

    private void TransferAdapterPresentation(
        FrameDrawOperation operation,
        Action<FrameDrawOperation> sink)
    {
        if (_adapterTransferInProgress)
        {
            // This path is normally prevented by RenderRetainedAdapterFrame;
            // keep ownership deterministic if a future caller reaches it.
            operation.Dispose();
            return;
        }

        _adapterTransferInProgress = true;
        try
        {
            TransferPresentation(operation, sink);
        }
        finally
        {
            _adapterTransferInProgress = false;
            if (_pendingProgressCandidate is not null && _adapterPendingRender
                && _adapterPresentationTransaction is not { Outcome: AdapterTransactionOutcome.Active })
            {
                _adapterPendingRender = false;
                RequestAdapterInvalidateAfterRender();
            }
        }
    }

    private void InvokeTransferPresentationInjection(FrameDrawOperation operation)
    {
        try
        {
            TransferPresentationInjectionForTesting?.Invoke(operation);
        }
        catch
        {
            // The enclosing transfer boundary owns cleanup and diagnostics;
            // this method deliberately keeps the injection itself outside the
            // accepted tuple transaction.
            throw;
        }
    }

    private void TransferCandidatePresentation(
        FrameDrawOperation operation,
        Action<FrameDrawOperation> sink)
    {
        var injection = TransferPresentationInjectionForTesting;
        if (injection is null)
        {
            TransferPresentation(operation, sink);
            return;
        }

        TransferPresentation(operation, transferredOperation =>
        {
            injection(transferredOperation);
            sink(transferredOperation);
        });
    }

    private static void ReleaseAcceptedFrame(
        FrameDrawOperation? ownerOperation,
        AcceptedFrameLifetime? ownerLifetime)
    {
        if (ownerOperation is not null)
        {
            ownerOperation.Dispose();
            return;
        }

        ownerLifetime?.ReleaseOwnerReference();
    }

    private void InvokeRenderStageObserverNoThrow(string stage)
    {
        try
        {
            AttributionRenderStageObserverForTesting?.Invoke(stage);
        }
        catch (Exception exception) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(exception))
        {
            _presentationAdapter?.RecordRenderStageFault(exception);
        }
    }

    private void InvokeTransferFailureObserverNoThrow(Exception exception)
    {
        try
        {
            TransferFailureObserverForTesting?.Invoke(exception);
        }
        catch (Exception callbackException) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(callbackException))
        {
            // The transfer exception has already been recorded.  A diagnostic
            // callback cannot replace it or escape the render callback.
            _presentationAdapter?.RecordRenderStageFault(callbackException);
        }
    }

    /// <summary>
    /// Exercises the production admission predicate with an old-generation
    /// identity without creating or publishing a synthetic frame.  This seam
    /// is consumed by the sample continuity acceptance to make the stale
    /// checkpoint explicit while the adapter remains the owner of identity
    /// ordering.
    /// </summary>
    internal bool RejectStaleAdapterFrameForTesting()
    {
        EnsureUiThread();
        if (_presentationAdapter is not { } adapter
            || _adapterFrameIdentity is not { } current)
        {
            return false;
        }

        var stale = current with
        {
            SessionGeneration = current.SessionGeneration == long.MinValue
                ? long.MaxValue
                : current.SessionGeneration - 1,
        };
        return !CanAdmitAdapterFrame(stale);
    }

    private bool CanAdmitAdapterFrame(AdapterFrameCandidate candidate, FrameTraceContext? traceContext = null) =>
        CanAdmitAdapterFrame(candidate.Identity, candidate.Snapshot, traceContext: traceContext);

    internal Action? BeforeAdmissionCurrentCheckForTesting { get; set; }

    private bool CanAdmitAdapterFrame(
        AdapterFrameIdentity candidate,
        MapSnapshot? snapshot = null,
        bool allowNewerIncomplete = false,
        FrameTraceContext? traceContext = null)
    {
        var reason = EvaluateFrameAdmission(candidate, snapshot, allowNewerIncomplete);
        if (traceContext is { } context)
        {
            var admission = ToFrameTraceReason(reason);
            var current = reason switch
            {
                FrameAdmissionReason.OverlayOnly => FrameTraceReason.NotCheckedOverlay,
                FrameAdmissionReason.Disposed or FrameAdmissionReason.NotAdapter or FrameAdmissionReason.Stale => admission,
                _ => FrameTraceReason.Current,
            };
            RecordFrameTrace(context.Event(FrameTraceStage.Current, current));
            RecordFrameTrace(context.Event(FrameTraceStage.Admission, admission));
        }
        return reason == FrameAdmissionReason.Admitted;
    }

    private FrameAdmissionReason EvaluateFrameAdmission(
        AdapterFrameIdentity candidate, MapSnapshot? snapshot, bool allowNewerIncomplete)
    {
        if (FrameAdmissionPolicy.RejectEntry(
            snapshot is not null && IsOverlayOnlyFrameCandidate(candidate, snapshot),
            _disposed, _presentationMode == MapPresentationMode.AdapterLive) is { } early)
            return early;

        // Only this path may enter the live adapter's gate. Re-evaluate
        // after any callback at the existing admission boundaries.
        BeforeAdmissionCurrentCheckForTesting?.Invoke();
        var adapter = _presentationAdapter!;
        var isCurrent = adapter.IsFrameCurrent(candidate);
        var identity = ToAdmissionIdentity(candidate);
        if (FrameAdmissionPolicy.RejectCandidate(isCurrent, identity) is { } rejected)
            return rejected;
        FrameAdmissionIdentity? previous = _adapterFrameIdentity is { } accepted ? ToAdmissionIdentity(accepted) : null;
        // A pan round trip can complete at the same model revision under a new session generation.
        if (previous is { } displayed && displayed.SnapshotRevision == identity.SnapshotRevision
            && adapter.IsCommittedPanViewportFrame(candidate))
            previous = displayed with { SessionGeneration = identity.SessionGeneration };
        return FrameAdmissionPolicy.Compare(identity, previous, allowNewerIncomplete);
    }

    private static FrameAdmissionIdentity ToAdmissionIdentity(AdapterFrameIdentity identity) =>
        new(identity.SnapshotRevision, identity.SessionGeneration, identity.InvalidationSequence,
            identity.IsComplete, identity.ItemCount, identity.LabelPlacementCount, identity.BindingIds);

    private static FrameTraceReason ToFrameTraceReason(FrameAdmissionReason reason) => reason switch
    {
        FrameAdmissionReason.Admitted => FrameTraceReason.Admitted,
        FrameAdmissionReason.OverlayOnly => FrameTraceReason.OverlayOnly,
        FrameAdmissionReason.Disposed => FrameTraceReason.Disposed,
        FrameAdmissionReason.NotAdapter => FrameTraceReason.NotAdapter,
        FrameAdmissionReason.Stale => FrameTraceReason.Stale,
        FrameAdmissionReason.IncompleteEmpty => FrameTraceReason.IncompleteEmpty,
        FrameAdmissionReason.CompleteRetained => FrameTraceReason.CompleteRetained,
        FrameAdmissionReason.OlderRevision => FrameTraceReason.OlderRevision,
        FrameAdmissionReason.SessionMismatch => FrameTraceReason.SessionMismatch,
        FrameAdmissionReason.InvalidationNotNewer => FrameTraceReason.InvalidationNotNewer,
        FrameAdmissionReason.NotRicher => FrameTraceReason.NotRicher,
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    private bool IsOverlayOnlyFrameCandidate(
        AdapterFrameIdentity identity,
        MapSnapshot candidateSnapshot)
    {
        if (_adapterFrameIdentity is not { } acceptedIdentity
            || _adapterFrameSnapshot is not { } acceptedFrameSnapshot)
        {
            return false;
        }

        if (identity.SnapshotRevision <= acceptedIdentity.SnapshotRevision
            || identity.SessionGeneration != acceptedIdentity.SessionGeneration
            || identity.SubmissionRevision != acceptedIdentity.SubmissionRevision
            || identity.InvalidationSequence != acceptedIdentity.InvalidationSequence
            || identity.IsComplete != acceptedIdentity.IsComplete
            || identity.ItemCount != acceptedIdentity.ItemCount
            || identity.LabelPlacementCount != acceptedIdentity.LabelPlacementCount
            || !FrameAdmissionPolicy.BindingIdsEqual(identity.BindingIds, acceptedIdentity.BindingIds))
        {
            return false;
        }

        // The frame is reusable only when every map/session input is the same
        // and the snapshot's sole changed column is the overlay collection.
        // Camera/content/source/attribution changes must continue through the
        // normal candidate admission path and obtain a fresh frame.
        return acceptedFrameSnapshot.IsRunning == candidateSnapshot.IsRunning
            && ReferenceEquals(acceptedFrameSnapshot.Content, candidateSnapshot.Content)
            && acceptedFrameSnapshot.Camera == candidateSnapshot.Camera
            && acceptedFrameSnapshot.Viewport == candidateSnapshot.Viewport
            && acceptedFrameSnapshot.VisibleSourceIds.SequenceEqual(
                candidateSnapshot.VisibleSourceIds,
                StringComparer.Ordinal)
            && ReferenceEquals(acceptedFrameSnapshot.Attribution, candidateSnapshot.Attribution);
    }

    private void NotifyPresentationControlDisposed()
    {
        _transferPresentationInjectionForTesting = null;
        _transferFailureObserverForTesting = null;
        _presentationMode = MapPresentationMode.Disposed;
        if (_presentationAdapter is { } adapter)
        {
            adapter.MakeUnavailable();
            _adapterControlDisposeTask = adapter.DisposeAsync().AsTask();
        }
        RetireAdapterFrame();
    }

    private bool CanStartPointerInput() =>
        _presentationMode switch
        {
            MapPresentationMode.AdapterLive => _presentationAdapter!.IsInputEnabled,
            MapPresentationMode.AdapterVacant or MapPresentationMode.Unavailable or MapPresentationMode.Disposed => false,
            _ => true,
        };

    private ViewportSnapshot GetInputViewport()
    {
        if (_presentationMode != MapPresentationMode.AdapterLive)
            return new ViewportSnapshot(CreateCamera(Center, Zoom),
                new ViewportMetrics(new SizeD(Bounds.Width, Bounds.Height), GetRenderScaling()));
        var dragCenter = _isPanning ? _panInputCenter ?? _compositionHandler?.PressHold?.VisiblePictureDragCamera?.Center : null;
        return new ViewportSnapshot(
            CreateCamera(dragCenter
                ?? (_panPreviewMovementDisabled ? null : _panPreviewCenter) ?? Center, Zoom),
            new ViewportMetrics(new SizeD(Bounds.Width, Bounds.Height), GetRenderScaling()));
    }
}
