using System.Threading.Channels;
using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Control;

/// <summary>Controls the camera and overlays and reports loading and input events for a map.</summary>
public sealed partial class MapModel
{
    private static readonly AsyncLocal<AdapterOperationContext?> AdapterContext = new();
    [ThreadStatic]
    private static MapModel? s_cancellingModel;

    private readonly object _gate = new();
    private readonly IMapPresentationAdapter _adapter;
    private readonly IMapInputOriginCapability? _inputOriginCapability;
    private readonly Channel<LifecycleCommand> _commands;
    private readonly Task _worker;
    private readonly Queue<Action> _events = new();
    private readonly HashSet<ulong> _callbackFaultRevisions = new();
    private readonly Queue<ulong> _callbackFaultOrder = new();
    private bool _eventDrainScheduled;
    private LifecycleState _state;
    private MapSnapshot _snapshot;
    private TaskCompletionSource? _startCompletion;
    private TaskCompletionSource? _restartCompletion;
    private TaskCompletionSource? _stopCompletion;
    private readonly TaskCompletionSource _disposeCompletion = NewCompletion();
    private CancellationTokenSource? _runCancellation;
    private ulong _generation;
    private ulong _wheelCameraRevision;
    private ulong _animationViewportRevision;
    private MapSnapshot? _pendingApply;
    private bool _applyScheduled;
    private Task _applyCompletion = Task.CompletedTask;
    private ulong _lastInputSequence;
    private bool _hasInputSequence;
    private ulong _lastFrameSequence;
    private bool _hasFrameSequence;
    private ulong _frameRevision;
    private bool _adapterDisposed;
    private bool _adapterStopped = true;
    internal Action<ulong>? BeforeInputGateForTesting { get; set; }
    internal Action? BeforeInputExceptionPostGateForTesting { get; set; }
    internal Action<MapInputOriginResult>? BeforeInputOriginNotificationForTesting { get; set; }

    internal MapModel(IMapPresentationAdapter adapter, MapCamera camera, MapViewport viewport)
    {
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _inputOriginCapability = adapter as IMapInputOriginCapability;
        MapCamera.Validate(camera);
        MapViewport.Validate(viewport);
        var empty = new AttributionResolution(AttributionComplianceState.Resolved,
            Array.Empty<AttributionEntry>(), Array.Empty<AttributionIssue>(), Array.Empty<AttributionResourceKey>());
        // The host's range is read and the handle installed in one step, so no
        // range request can fall between them.
        var zoomRange = adapter is IMapZoomRangeInputAdapter rangeAdapter
            ? rangeAdapter.ZoomRangeInput.Bind(SetZoomRange, ValidateZoomRange)
            : MapZoomRange.Physical;
        _snapshot = MapSnapshot.Create(0, false, ClampToRange(camera, zoomRange), viewport, null, Array.Empty<string>(),
            new AttributionSnapshot(0, empty), Array.AsReadOnly(Array.Empty<MapOverlay>()), null, zoomRange);
        _state = LifecycleState.Stopped;
        _commands = Channel.CreateUnbounded<LifecycleCommand>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        _adapter.FrameInvalidated += OnFrameInvalidated;
        _adapter.CameraRequested += OnCameraRequested;
        _adapter.ViewportRequested += OnViewportRequested;
        if (_adapter is IMapRelativeZoomInputAdapter relativeZoomAdapter)
            relativeZoomAdapter.RelativeZoomRequested += OnRelativeZoomRequested;
        if (_adapter is IMapWheelStepInputAdapter wheelAdapter)
            wheelAdapter.WheelStepInput.Bind(ReadWheelVersion, SetWheelSteps);
        if (_adapter is IMapConditionalCameraInputAdapter conditionalCameraAdapter)
            conditionalCameraAdapter.ConditionalCameraInput.Bind(ReadConditionalCameraStart, SetConditionalCamera);
        if (_adapter is IMapTouchCameraInputAdapter touchCameraAdapter)
            touchCameraAdapter.TouchCameraInput.Bind(ReadTouchCameraBasis, SetTouchCamera);
        _worker = Task.Run(WorkerAsync);
    }

    /// <summary>Current camera, including changes made by user interaction.</summary>
    public MapCamera Camera => Snapshot.Camera;
    internal MapSnapshot Snapshot { get { lock (_gate) return _snapshot; } }
    internal event EventHandler<MapSnapshotChangedEventArgs>? SnapshotChanged;
    internal event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated;
    internal event EventHandler<MapPresentationFaultedEventArgs>? PresentationFaulted;

    /// <summary>Moves the map to a camera position. A zoom outside 0 to 30 is rejected; a zoom outside the map's <c>MinimumZoom</c> to <c>MaximumZoom</c> range is clamped to that range, keeping the center. When <c>MinimumZoom</c> is greater than <c>MaximumZoom</c>, <c>MinimumZoom</c> is used as the upper limit.</summary>
    /// <param name="value">The new center and zoom.</param>
    /// <returns>The revision of the map model after the call. It is unchanged when the clamped camera equals the current one.</returns>
    public ulong SetCamera(MapCamera value) { MapCamera.Validate(value); return SetSnapshot(value, null, null); }
    internal ulong SetViewport(MapViewport value) { MapViewport.Validate(value); return SetSnapshot(null, value, null); }
    internal ulong SetContent(MapContent? value) => SetSnapshot(null, null, new OptionalContent(value));

    /// <summary>
    /// Changes the effective zoom range. The camera is moved into the new range in
    /// the same snapshot; a range-only change still publishes a new revision.
    /// </summary>
    internal ulong SetZoomRange(MapZoomRange value) => SetSnapshot(null, null, null, value);

    /// <summary>
    /// Throws what <see cref="SetZoomRange"/> would throw for this range (an attribution
    /// policy rejection), without changing anything.
    /// </summary>
    internal void ValidateZoomRange(MapZoomRange value)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var current = _snapshot;
            var camera = ClampToRange(current.Camera, value);
            if (camera.Zoom == current.Camera.Zoom) return;
            ThrowIfAttributionRejected(current.Content, Resolve(current.Content, camera.Zoom).Resolution);
        }
    }

    /// <summary>Adds an overlay with a unique ID.</summary>
    /// <param name="overlay">The overlay to add. Its <see cref="MapOverlay.Id"/> must not be in use.</param>
    /// <returns>The revision of the map model after the call. It increases when the call changes the model, so you can compare the values returned by successive calls.</returns>
    /// <exception cref="ArgumentException">The ID is already present.</exception>
    public ulong AddOverlay(MapOverlay overlay)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(overlay);
        return MutateOverlays(current =>
        {
            if (current.Any(value => string.Equals(value.Id, overlay.Id, StringComparison.Ordinal)))
                throw new ArgumentException("An overlay with the same id already exists.", nameof(overlay));
            var next = current.Concat(new[] { overlay }).ToArray();
            return OverlayValidation.Snapshot(next, nameof(overlay));
        });
    }

    /// <summary>Replaces the overlay with the same ID.</summary>
    /// <param name="overlay">The new overlay. It replaces the overlay that has the same <see cref="MapOverlay.Id"/>.</param>
    /// <returns>The revision of the map model after the call. It increases when the call changes the model, so you can compare the values returned by successive calls.</returns>
    /// <exception cref="ArgumentException">No overlay has this ID.</exception>
    public ulong UpdateOverlay(MapOverlay overlay)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(overlay);
        return MutateOverlays(current =>
        {
            var index = IndexOf(current, overlay.Id);
            if (index < 0) throw new ArgumentException("The overlay does not exist.", nameof(overlay));
            var next = current.ToArray(); next[index] = overlay;
            return OverlayValidation.Snapshot(next, nameof(overlay));
        });
    }

    /// <summary>Removes the overlay with the ID, if there is one.</summary>
    /// <param name="id">The ID of the overlay to remove.</param>
    /// <returns>The revision of the map model after the call. It is unchanged when no overlay had the ID.</returns>
    public ulong RemoveOverlay(string id)
    {
        EnsureNotDisposed();
        OverlayValidation.Id(id, nameof(id));
        return MutateOverlays(current =>
        {
            var index = IndexOf(current, id);
            if (index < 0) return null;
            var next = current.Where((_, position) => position != index).ToArray();
            return OverlayValidation.Snapshot(next, nameof(id));
        });
    }

    /// <summary>Replaces all overlays. Use an empty list to remove them all.</summary>
    /// <remarks>Use unique IDs and at most 4096 overlays, 65,536 positions and 4096 polygon rings in total.</remarks>
    /// <param name="overlays">The overlays to show, each with a unique ID.</param>
    /// <returns>The revision of the map model after the call. It increases when the call changes the model, so you can compare the values returned by successive calls.</returns>
    public ulong ReplaceOverlays(IReadOnlyList<MapOverlay> overlays)
    {
        EnsureNotDisposed();
        var replacement = OverlayValidation.Snapshot(overlays, nameof(overlays));
        return MutateOverlays(_ => replacement);
    }

    internal ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task task;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_state == LifecycleState.Running) return ValueTask.CompletedTask;
            if (_state == LifecycleState.Stopping)
            {
                if (_restartCompletion is null)
                {
                    _restartCompletion = NewCompletion();
                    _commands.Writer.TryWrite(new LifecycleCommand(LifecycleCommandKind.Start, _restartCompletion));
                }
                task = _restartCompletion.Task;
            }
            else
            {
                if (_startCompletion is null)
                {
                    _startCompletion = NewCompletion();
                    _state = LifecycleState.Starting;
                    _commands.Writer.TryWrite(new LifecycleCommand(LifecycleCommandKind.Start, _startCompletion));
                }
                task = _startCompletion.Task;
            }
        }
        return IsAdapterReentry()
            ? ValueTask.CompletedTask
            : new ValueTask(WaitCallerAsync(task, cancellationToken));
    }

    internal ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task task; CancellationTokenSource? cancel = null;
        lock (_gate)
        {
            if (_state is LifecycleState.Disposing or LifecycleState.Disposed or LifecycleState.Stopped)
                return ValueTask.CompletedTask;
            if (_stopCompletion is null)
            {
                _stopCompletion = NewCompletion();
                _state = LifecycleState.Stopping;
                cancel = _runCancellation;
                _commands.Writer.TryWrite(new LifecycleCommand(LifecycleCommandKind.Stop, _stopCompletion));
            }
            task = _stopCompletion.Task;
        }
        CancelSafely(cancel);
        return IsAdapterReentry()
            ? ValueTask.CompletedTask
            : new ValueTask(WaitCallerAsync(task, cancellationToken));
    }

    internal ValueTask DisposeAsync()
    {
        CancellationTokenSource? cancel;
        lock (_gate)
        {
            if (_state == LifecycleState.Disposed)
                return new ValueTask(_disposeCompletion.Task);
            if (_state == LifecycleState.Disposing)
                return ReferenceEquals(s_cancellingModel, this) || IsAdapterReentry()
                    ? ValueTask.CompletedTask
                    : new ValueTask(_disposeCompletion.Task);
            _state = LifecycleState.Disposing;
            _adapter.FrameInvalidated -= OnFrameInvalidated;
            _adapter.CameraRequested -= OnCameraRequested;
            _adapter.ViewportRequested -= OnViewportRequested;
            if (_adapter is IMapRelativeZoomInputAdapter relativeZoomAdapter)
                relativeZoomAdapter.RelativeZoomRequested -= OnRelativeZoomRequested;
            if (_adapter is IMapWheelStepInputAdapter wheelAdapter)
                wheelAdapter.WheelStepInput.Unbind();
            if (_adapter is IMapConditionalCameraInputAdapter conditionalCameraAdapter)
                conditionalCameraAdapter.ConditionalCameraInput.Unbind();
            if (_adapter is IMapTouchCameraInputAdapter touchCameraAdapter)
                touchCameraAdapter.TouchCameraInput.Unbind();
            if (_adapter is IMapZoomRangeInputAdapter rangeAdapter)
                rangeAdapter.ZoomRangeInput.Unbind();
            cancel = _runCancellation;
            _commands.Writer.TryWrite(new LifecycleCommand(LifecycleCommandKind.Dispose, null));
        }
        CancelSafely(cancel);
        return IsAdapterReentry() ? ValueTask.CompletedTask : new ValueTask(_disposeCompletion.Task);
    }

    private ulong SetSnapshot(MapCamera? camera, MapViewport? viewport, OptionalContent? content,
        MapZoomRange? zoomRange = null)
    {
        var tracking = IsInputOriginTrackingEnabled;
        SnapshotMutation mutation;
        lock (_gate)
        {
            mutation = SetSnapshotLocked(camera, viewport, content, null, tracking, zoomRange);
        }
        NotifyInputOriginResult(mutation.Superseded);
        return mutation.Revision;
    }

    private SnapshotMutation SetSnapshotLocked(MapCamera? camera, MapViewport? viewport, OptionalContent? content,
        ulong? inputOriginSequence, bool tracking, MapZoomRange? zoomRange = null)
    {
        ThrowIfDisposed();
        var previous = _snapshot;
        var nextRange = zoomRange ?? previous.ZoomRange;
        // The central invariant: every published camera is inside its snapshot's
        // range. Relative inputs already solved their anchor at an in-range zoom;
        // absolute cameras keep their center and only have the zoom clamped.
        var nextCamera = ClampToRange(camera ?? previous.Camera, nextRange);
        var nextViewport = viewport ?? previous.Viewport;
        var nextContent = content is null ? previous.Content : content.Value.Value;
        if (nextRange == previous.ZoomRange
            && (camera is not null && nextCamera.Equals(previous.Camera)
                || viewport is not null && viewport.Value.Equals(previous.Viewport)
                || content is not null && SameContent(nextContent, previous.Content)
                || zoomRange is not null))
            return new SnapshotMutation(previous.Revision, false, null);

        var revision = checked(previous.Revision + 1);
        var resolved = Resolve(nextContent, nextCamera.Zoom);
        ThrowIfAttributionRejected(nextContent, resolved.Resolution);

        var attribution = AttributionSnapshot.Create(revision, resolved.Resolution, nextContent?.SupplementalEntry,
            nextContent?.GetSourceGaps(resolved.Visible, resolved.Resolution));
        var current = MapSnapshot.CreateWithReuseCandidate(revision, previous.IsRunning, nextCamera, nextViewport,
            nextContent, resolved.Visible, attribution, previous.Overlays,
            previous.TryGetMaterializedOverlayPlan(), nextRange, tracking ? inputOriginSequence : null);
        var nextCameraRevision = nextCamera != previous.Camera
            ? checked(_wheelCameraRevision + 1)
            : _wheelCameraRevision;
        var nextViewportRevision = nextViewport != previous.Viewport
            ? checked(_animationViewportRevision + 1)
            : _animationViewportRevision;
        _snapshot = current;
        _wheelCameraRevision = nextCameraRevision;
        _animationViewportRevision = nextViewportRevision;
        MapInputOriginResult? superseded = null;
        if (_state == LifecycleState.Running)
            superseded = QueueApplyLocked(current, tracking);
        EnqueueEventLocked(() => InvokeSafely(SnapshotChanged, new MapSnapshotChangedEventArgs(previous, current), current.Revision));
        return new SnapshotMutation(current.Revision, true, superseded);
    }

    private ulong MutateOverlays(Func<IReadOnlyList<MapOverlay>, IReadOnlyList<MapOverlay>?> mutation)
    {
        var tracking = IsInputOriginTrackingEnabled;
        MapSnapshot current;
        MapInputOriginResult? superseded = null;
        lock (_gate)
        {
            ThrowIfDisposed();
            var previous = _snapshot;
            var overlays = mutation(previous.Overlays);
            if (overlays is null) return previous.Revision;
            if (_prepareOwnedOverlays is { } prepare) prepare(overlays);
            else if (overlays.Any(static item => item is MapMarker { Icon: not null } or MapMarker { Text: not null }))
                throw new ArgumentException("Marker images and text require a map owned by a compatible control.");
            var revision = checked(previous.Revision + 1);
            current = MapSnapshot.CreateWithReuseCandidate(revision, previous.IsRunning, previous.Camera, previous.Viewport,
                previous.Content, previous.VisibleSourceIds, previous.Attribution, overlays,
                previous.TryGetMaterializedOverlayPlan(), previous.ZoomRange);
            _snapshot = current;
            if (_state == LifecycleState.Running)
                superseded = QueueApplyLocked(current, tracking);
            EnqueueEventLocked(() => InvokeSafely(SnapshotChanged, new MapSnapshotChangedEventArgs(previous, current), current.Revision));
        }
        NotifyInputOriginResult(superseded);
        return current.Revision;
    }

    private void EnsureNotDisposed()
    {
        lock (_gate) ThrowIfDisposed();
    }

    private static int IndexOf(IReadOnlyList<MapOverlay> overlays, string id)
    {
        for (var i = 0; i < overlays.Count; i++) if (string.Equals(overlays[i].Id, id, StringComparison.Ordinal)) return i;
        return -1;
    }

    private static void ThrowIfAttributionRejected(MapContent? content, AttributionResolution resolution)
    {
        if (content?.AttributionPolicy == AttributionPolicy.RequireResolved
            && resolution.ComplianceState != AttributionComplianceState.Resolved)
            throw new InvalidOperationException("Attribution policy rejected the proposed map state.");
    }

    private static MapCamera ClampToRange(MapCamera camera, MapZoomRange range) =>
        range.Contains(camera.Zoom) ? camera : new MapCamera(camera.Center, range.Clamp(camera.Zoom));

    private static (IReadOnlyList<string> Visible, AttributionResolution Resolution) Resolve(MapContent? content, double zoom)
    {
        if (content is not null) return content.Resolve(zoom);
        return (Array.Empty<string>(), new AttributionResolution(AttributionComplianceState.Resolved,
            Array.Empty<AttributionEntry>(), Array.Empty<AttributionIssue>(), Array.Empty<AttributionResourceKey>()));
    }

    private async Task WorkerAsync()
    {
        await foreach (var command in _commands.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (command.Kind == LifecycleCommandKind.Start) await ExecuteStartAsync(command.Completion!).ConfigureAwait(false);
            else if (command.Kind == LifecycleCommandKind.Stop) await ExecuteStopAsync(false, command.Completion).ConfigureAwait(false);
            else { await ExecuteStopAsync(true, null).ConfigureAwait(false); await ExecuteDisposeAsync().ConfigureAwait(false); return; }
        }
    }

    private Task ExecuteStartAsync(TaskCompletionSource completion)
    {
        var tracking = IsInputOriginTrackingEnabled;
        MapSnapshot previous; MapSnapshot current; CancellationTokenSource? cancel = null;
        MapInputOriginResult? superseded;
        lock (_gate)
        {
            if (_state is LifecycleState.Disposing or LifecycleState.Disposed) { completion.TrySetException(new ObjectDisposedException(nameof(MapModel))); return Task.CompletedTask; }
            _generation = checked(_generation + 1); _runCancellation = new CancellationTokenSource(); _lastFrameSequence = 0; _hasFrameSequence = false; _adapterStopped = false;
            previous = _snapshot;
            current = MapSnapshot.CreateWithReuseCandidate(previous.Revision, true, previous.Camera, previous.Viewport, previous.Content,
                previous.VisibleSourceIds, previous.Attribution, previous.Overlays,
                previous.TryGetMaterializedOverlayPlan(), previous.ZoomRange);
            _snapshot = current; _state = LifecycleState.Running;
            if (ReferenceEquals(_startCompletion, completion)) _startCompletion = null;
            if (ReferenceEquals(_restartCompletion, completion)) _restartCompletion = null;
            superseded = QueueApplyLocked(current, tracking);
            if (_stopCompletion is not null) cancel = _runCancellation;
            EnqueueEventLocked(() => InvokeSafely(SnapshotChanged, new MapSnapshotChangedEventArgs(previous, current), current.Revision));
        }
        NotifyInputOriginResult(superseded);
        completion?.TrySetResult();
        if (cancel is not null) _ = Task.Run(() => CancelSafely(cancel));
        return Task.CompletedTask;
    }

    private async Task ExecuteStopAsync(bool disposing, TaskCompletionSource? commandCompletion)
    {
        Task apply; CancellationTokenSource? run; TaskCompletionSource? completion; bool stopAdapter;
        lock (_gate) { run = _runCancellation; apply = _applyCompletion; completion = commandCompletion; stopAdapter = !_adapterStopped; }
        try { await apply.ConfigureAwait(false); } catch { }
        if (stopAdapter)
        {
            try { await InvokeAdapterAsync(AdapterOperationKind.Stop, () => _adapter.StopAsync(CancellationToken.None)).ConfigureAwait(false); }
            catch (Exception ex) { RaiseFault(ex); }
            finally { lock (_gate) _adapterStopped = true; }
        }
        var tracking = IsInputOriginTrackingEnabled;
        MapInputOriginResult? superseded = null;
        MapSnapshot? previous = null, current = null;
        lock (_gate)
        {
            run?.Dispose(); if (ReferenceEquals(_runCancellation, run)) _runCancellation = null;
            if (tracking && _pendingApply?.InputOriginSequence is ulong inputSequence)
                superseded = MapInputOriginResult.Superseded(inputSequence, _pendingApply);
            _pendingApply = null; _applyScheduled = false;
            if (_snapshot.IsRunning)
            {
                previous = _snapshot; current = MapSnapshot.CreateWithReuseCandidate(previous.Revision, false, previous.Camera, previous.Viewport,
                    previous.Content, previous.VisibleSourceIds, previous.Attribution, previous.Overlays,
                    previous.TryGetMaterializedOverlayPlan(), previous.ZoomRange); _snapshot = current;
                EnqueueEventLocked(() => InvokeSafely(SnapshotChanged, new MapSnapshotChangedEventArgs(previous, current), current.Revision));
            }
            if (!disposing && _state != LifecycleState.Disposing) _state = LifecycleState.Stopped;
            if (ReferenceEquals(_stopCompletion, commandCompletion)) _stopCompletion = null;
        }
        NotifyInputOriginResult(superseded);
        completion?.TrySetResult();
    }

    private async Task ExecuteDisposeAsync()
    {
        try
        {
            if (!_adapterDisposed) { _adapterDisposed = true; await InvokeAdapterAsync(AdapterOperationKind.Dispose, _adapter.DisposeAsync).ConfigureAwait(false); }
        }
        catch (Exception ex) { RaiseFault(ex); }
        finally
        {
            lock (_gate) { _state = LifecycleState.Disposed; _commands.Writer.TryComplete(); }
            _disposeCompletion.TrySetResult();
        }
    }

    private MapInputOriginResult? QueueApplyLocked(MapSnapshot snapshot, bool tracking)
    {
        MapInputOriginResult? superseded = null;
        var replaced = _pendingApply;
        if (tracking && replaced is not null && !ReferenceEquals(replaced, snapshot)
            && replaced.InputOriginSequence is ulong inputSequence)
            superseded = MapInputOriginResult.Superseded(inputSequence, replaced);

        _pendingApply = snapshot;
        if (_applyScheduled) return superseded;
        _applyScheduled = true;
        var generation = _generation;
        _applyCompletion = Task.Run(() => ApplyLoopAsync(generation));
        return superseded;
    }

    private async Task ApplyLoopAsync(ulong generation)
    {
        while (true)
        {
            MapSnapshot snapshot; CancellationToken token;
            lock (_gate)
            {
                if (_state != LifecycleState.Running || generation != _generation || _pendingApply is null) { _applyScheduled = false; return; }
                snapshot = _pendingApply; _pendingApply = null; token = _runCancellation!.Token;
            }
            try { await InvokeAdapterAsync(AdapterOperationKind.Apply, () => _adapter.ApplyAsync(snapshot, token)).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                bool current;
                lock (_gate) current = _state == LifecycleState.Running && generation == _generation;
                if (current)
                {
                    RaiseFault(ex, snapshot.Revision);
                    if (ex is not OperationCanceledException) AdapterApplyFailed?.Invoke(this, snapshot);
                }
            }
        }
    }

    internal event EventHandler<MapSnapshot>? AdapterApplyFailed;

    private void OnCameraRequested(object? sender, MapCameraRequestedEventArgs args) =>
        HandleInput(args.InputSequence, args.Camera, null, null, default);

    private void OnViewportRequested(object? sender, MapViewportRequestedEventArgs args) =>
        HandleInput(args.InputSequence, null, args.Viewport, null, default);

    private void OnRelativeZoomRequested(object? sender, MapRelativeZoomRequestedEventArgs args) =>
        HandleInput(args.InputSequence, null, null, args.ZoomDelta, args.Anchor);

    private SnapshotMutation SetRelativeZoomLocked(double zoomDelta, ScreenPoint anchor,
        ulong? inputOriginSequence, bool tracking)
    {
        // HandleInput holds _gate: the desired camera, viewport and update are
        // one linearized operation, independent of delayed presentation applies.
        var current = _snapshot;
        var zoom = current.ZoomRange.Clamp(current.Camera.Zoom + zoomDelta);
        if (zoom == current.Camera.Zoom) return new SnapshotMutation(current.Revision, false, null);
        var metrics = new ViewportMetrics(
            new SizeD(current.Viewport.Width, current.Viewport.Height), current.Viewport.DeviceScale);
        var center = WebMercator.Project(current.Camera.Center);
        var before = new ScreenProjector(new ViewportSnapshot(
            new CameraState(center, current.Camera.Zoom, 0, Insets.Zero), metrics));
        var after = new ScreenProjector(new ViewportSnapshot(
            new CameraState(center, zoom, 0, Insets.Zero), metrics));
        var oldAnchor = before.Unproject(anchor);
        var newAnchor = after.Unproject(anchor);
        var nextCenter = WebMercator.Unproject(new WorldXY(
            center.X + oldAnchor.X - newAnchor.X,
            center.Y + oldAnchor.Y - newAnchor.Y));
        return SetSnapshotLocked(new MapCamera(nextCenter, zoom), null, null, inputOriginSequence, tracking);
    }

    private WheelCameraVersion CurrentWheelVersion => new(_generation, _wheelCameraRevision);

    private WheelCameraVersion? ReadWheelVersion()
    {
        lock (_gate)
            return _state == LifecycleState.Running ? CurrentWheelVersion : null;
    }

    private WheelStepResult? SetWheelSteps(ulong sequence, WheelStepRequest request) =>
        HandleInput(sequence, null, null, null, request.Anchor, request).Wheel;

    private ConditionalCameraStart ReadConditionalCameraStartLocked() => new(_snapshot.Camera, _snapshot.Viewport,
        new(_generation, _wheelCameraRevision, _animationViewportRevision));

    private ConditionalCameraStart? ReadConditionalCameraStart()
    {
        lock (_gate)
            return _state == LifecycleState.Running ? ReadConditionalCameraStartLocked() : null;
    }

    private ConditionalCameraResult? SetConditionalCamera(ulong sequence, ConditionalCameraRequest frame) =>
        HandleInput(sequence, null, null, null, default, conditionalCamera: frame).Animation;

    private TouchCameraBasis ReadTouchCameraBasisLocked() => new(_generation, _snapshot);

    private bool MatchesTouchBasisLocked(TouchCameraBasis expected) =>
        expected.Run == _generation
        && expected.Snapshot is { } snapshot
        && snapshot.Camera == _snapshot.Camera
        && snapshot.Viewport == _snapshot.Viewport
        && ReferenceEquals(snapshot.Content, _snapshot.Content)
        && snapshot.ZoomRange == _snapshot.ZoomRange;

    private TouchCameraBasis? ReadTouchCameraBasis()
    {
        lock (_gate)
            return _state == LifecycleState.Running ? ReadTouchCameraBasisLocked() : null;
    }

    private TouchCameraResult SetTouchCamera(ulong sequence, TouchCameraRequest request) =>
        HandleInput(sequence, null, null, null, default, touch: request).Touch!.Value;

    private (WheelStepResult? Wheel, ConditionalCameraResult? Animation, TouchCameraResult? Touch) HandleInput(
        ulong sequence, MapCamera? camera, MapViewport? viewport,
        double? zoomDelta, ScreenPoint anchor, WheelStepRequest? wheel = null,
        ConditionalCameraRequest? conditionalCamera = null, TouchCameraRequest? touch = null)
    {
        var tracking = IsInputOriginTrackingEnabled;
        BeforeInputGateForTesting?.Invoke(sequence);
        MapInputOriginResult? result = null;
        MapInputOriginResult? superseded = null;
        Exception? inputException = null;
        WheelStepResult? wheelResult = null;
        ConditionalCameraResult? conditionalResult = null;
        TouchCameraResult? touchResult = null;
        lock (_gate)
        {
            if (_state != LifecycleState.Running || (_hasInputSequence && sequence <= _lastInputSequence))
            {
                if (tracking) result = MapInputOriginResult.Rejected(sequence);
                if (conditionalCamera.HasValue)
                    conditionalResult = new(ConditionalCameraOutcome.Rejected, ReadConditionalCameraStartLocked(), _snapshot.Revision);
                if (touch.HasValue) touchResult = new(ConditionalCameraOutcome.Rejected, ReadTouchCameraBasisLocked());
            }
            else
            {
                _lastInputSequence = sequence;
                _hasInputSequence = true;
                try
                {
                    SnapshotMutation mutation;
                    if (touch is { } gesture)
                    {
                        if (!MatchesTouchBasisLocked(gesture.Expected))
                        {
                            touchResult = new(ConditionalCameraOutcome.ConditionNotMet, ReadTouchCameraBasisLocked());
                            mutation = new SnapshotMutation(_snapshot.Revision, false, null);
                        }
                        else
                        {
                            var target = MapTouchCamera.Apply(_snapshot.Camera, _snapshot.Viewport,
                                gesture.From, gesture.To, gesture.ZoomDelta, _snapshot.ZoomRange);
                            mutation = SetSnapshotLocked(target, null, null, tracking ? sequence : null, tracking);
                            touchResult = new(mutation.Changed ? ConditionalCameraOutcome.Applied : ConditionalCameraOutcome.NoOp,
                                ReadTouchCameraBasisLocked());
                        }
                    }
                    else if (conditionalCamera is { } frame)
                    {
                        var state = ReadConditionalCameraStartLocked();
                        if (state.Version != frame.ExpectedVersion)
                        {
                            conditionalResult = new(ConditionalCameraOutcome.ConditionNotMet, state, _snapshot.Revision);
                            mutation = new SnapshotMutation(_snapshot.Revision, false, null);
                        }
                        else
                        {
                            MapCamera.Validate(frame.Target);
                            mutation = SetSnapshotLocked(frame.Target, null, null, tracking ? sequence : null, tracking);
                            conditionalResult = new(mutation.Changed ? ConditionalCameraOutcome.Applied : ConditionalCameraOutcome.NoOp,
                                ReadConditionalCameraStartLocked(), mutation.Revision);
                        }
                    }
                    else if (wheel is { } step)
                    {
                        var accumulated = step.ExactZoomDelta == 0 && step.Version == CurrentWheelVersion;
                        var target = MapWheelStepCamera.Apply(_snapshot.Camera, _snapshot.Viewport, step, accumulated,
                            _snapshot.ZoomRange);
                        mutation = SetSnapshotLocked(target, null, null, tracking ? sequence : null, tracking);
                        wheelResult = new(accumulated, CurrentWheelVersion, mutation.Changed,
                            mutation.Revision, _snapshot.Camera, _snapshot.Viewport);
                    }
                    else if (zoomDelta is double delta)
                        mutation = SetRelativeZoomLocked(delta, anchor, tracking ? sequence : null, tracking);
                    else if (camera is MapCamera requestedCamera)
                    {
                        MapCamera.Validate(requestedCamera);
                        mutation = SetSnapshotLocked(requestedCamera, null, null, tracking ? sequence : null, tracking);
                    }
                    else if (viewport is MapViewport requestedViewport)
                    {
                        MapViewport.Validate(requestedViewport);
                        mutation = SetSnapshotLocked(null, requestedViewport, null, tracking ? sequence : null, tracking);
                    }
                    else
                    {
                        throw new InvalidOperationException("An input must specify a camera, viewport, or relative zoom.");
                    }

                    superseded = mutation.Superseded;
                    if (tracking)
                        result = conditionalResult is { Outcome: ConditionalCameraOutcome.ConditionNotMet }
                            || touchResult is { Outcome: ConditionalCameraOutcome.ConditionNotMet }
                            ? MapInputOriginResult.Rejected(sequence, InputRejectionReason.ConditionalCameraVersionMismatch)
                            : mutation.Changed
                            ? MapInputOriginResult.Changed(sequence, _snapshot)
                            : MapInputOriginResult.NoOp(sequence);
                }
                catch (Exception ex)
                {
                    inputException = ex;
                    if (conditionalCamera.HasValue)
                        conditionalResult = new(ConditionalCameraOutcome.Rejected, ReadConditionalCameraStartLocked(), _snapshot.Revision);
                    if (touch.HasValue) touchResult = new(ConditionalCameraOutcome.Rejected, ReadTouchCameraBasisLocked());
                    if (tracking)
                        result = _snapshot.InputOriginSequence == sequence
                            ? MapInputOriginResult.Changed(sequence, _snapshot)
                            : MapInputOriginResult.Rejected(sequence);
                    if (_state == LifecycleState.Running)
                        superseded ??= QueueApplyLocked(_snapshot, tracking);
                    RaiseFaultLocked(ex, _snapshot.Revision);
                }
            }
        }

        if (inputException is not null) BeforeInputExceptionPostGateForTesting?.Invoke();
        NotifyInputOriginResult(superseded);
        NotifyInputOriginResult(result);
        return (wheelResult, conditionalResult, touchResult);
    }

    private bool IsInputOriginTrackingEnabled =>
        _inputOriginCapability?.IsInputOriginTrackingEnabled == true;

    private void NotifyInputOriginResult(MapInputOriginResult? result)
    {
        if (result is not { } captured || _inputOriginCapability is not { } capability) return;

        BeforeInputOriginNotificationForTesting?.Invoke(captured);
        try
        {
            capability.OnInputOriginResult(captured);
        }
        catch
        {
            try { capability.OnInputOriginCallbackFailure(captured.InputSequence); }
            catch { }
        }
    }

    private void OnFrameInvalidated(object? sender, MapFrameInvalidatedEventArgs args)
    {
        lock (_gate)
        {
            if (_state != LifecycleState.Running || args.Revision != _snapshot.Revision) return;
            if (_frameRevision != args.Revision) { _frameRevision = args.Revision; _hasFrameSequence = false; }
            if (_hasFrameSequence && args.Sequence <= _lastFrameSequence) return;
            _lastFrameSequence = args.Sequence; _hasFrameSequence = true;
            EnqueueEventLocked(() => InvokeSafely(FrameInvalidated, args, args.Revision));
        }
    }

    private void RaiseFault(Exception exception, ulong? revision = null)
    {
        lock (_gate)
            RaiseFaultLocked(exception, revision ?? _snapshot.Revision);
    }

    private void RaiseFaultLocked(Exception exception, ulong revision)
    {
        var args = new MapPresentationFaultedEventArgs(revision, exception);
        EnqueueEventLocked(() => { try { PresentationFaulted?.Invoke(this, args); } catch { } });
    }

    private void EnqueueEventLocked(Action action)
    {
        _events.Enqueue(action);
        if (_eventDrainScheduled) return;
        _eventDrainScheduled = true;
        _ = Task.Run(DrainEvents);
    }

    private void DrainEvents()
    {
        while (true)
        {
            Action action;
            lock (_gate) { if (_events.Count == 0) { _eventDrainScheduled = false; return; } action = _events.Dequeue(); }
            try { action(); } catch { }
        }
    }

    private void InvokeSafely<T>(EventHandler<T>? handler, T args, ulong revision) where T : EventArgs
    {
        if (handler is null) return;
        foreach (EventHandler<T> subscriber in handler.GetInvocationList())
            try { subscriber(this, args); } catch (Exception ex) { if (typeof(T) != typeof(MapPresentationFaultedEventArgs)) RaiseCallbackFault(ex, revision); }
    }

    private void RaiseCallbackFault(Exception exception, ulong revision)
    {
        lock (_gate)
        {
            if (!_callbackFaultRevisions.Add(revision)) return;
            _callbackFaultOrder.Enqueue(revision);
            while (_callbackFaultOrder.Count > 128) _callbackFaultRevisions.Remove(_callbackFaultOrder.Dequeue());
            var args = new MapPresentationFaultedEventArgs(revision, exception);
            EnqueueEventLocked(() => { try { PresentationFaulted?.Invoke(this, args); } catch { } });
        }
    }

    private void ThrowIfDisposed()
    {
        if (_state is LifecycleState.Disposing or LifecycleState.Disposed) throw new ObjectDisposedException(nameof(MapModel));
    }

    private void CancelSafely(CancellationTokenSource? cancellation)
    {
        if (cancellation is null) return;
        try
        {
            s_cancellingModel = this;
            cancellation.Cancel(throwOnFirstException: false);
        }
        catch (Exception ex) { RaiseFault(ex); }
        finally { s_cancellingModel = null; }
    }

    private static bool SameContent(MapContent? left, MapContent? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.AttributionPolicy != right.AttributionPolicy
            || !Equals(left.SupplementalEntry, right.SupplementalEntry)
            || !ReferenceEquals(left.Style.Style, right.Style.Style) || !ReferenceEquals(left.RuntimeBinding, right.RuntimeBinding)
            || left.Sources.Count != right.Sources.Count || left.Assets.Count != right.Assets.Count) return false;
        return BindingValueEquals(left.Style.ResourceKey, left.Style.Inputs, right.Style.ResourceKey, right.Style.Inputs)
            && left.Sources.Zip(right.Sources).All(pair =>
                ReferenceEquals(pair.First.Source, pair.Second.Source)
                && string.Equals(pair.First.StyleSourceId, pair.Second.StyleSourceId, StringComparison.Ordinal)
                && BindingValueEquals(pair.First.ResourceKey, pair.First.Inputs, pair.Second.ResourceKey, pair.Second.Inputs))
            && left.Assets.Zip(right.Assets).All(pair => pair.First.Kind == pair.Second.Kind
                && BindingValueEquals(pair.First.ResourceKey, pair.First.Inputs, pair.Second.ResourceKey, pair.Second.Inputs));
    }

    private static bool BindingValueEquals(AttributionResourceKey leftKey, IReadOnlyList<AttributionContribution> left,
        AttributionResourceKey rightKey, IReadOnlyList<AttributionContribution> right) =>
        leftKey.Equals(rightKey) && left.Count == right.Count && left.Zip(right).All(pair => ContributionEquals(pair.First, pair.Second));

    private static bool ContributionEquals(AttributionContribution left, AttributionContribution right) =>
        left.Key.Equals(right.Key) && left.InputKind == right.InputKind && left.InputSequence == right.InputSequence
        && left.Declaration.Kind == right.Declaration.Kind
        && string.Equals(left.Declaration.Reason, right.Declaration.Reason, StringComparison.Ordinal)
        && left.Declaration.Entries.SequenceEqual(right.Declaration.Entries);

    private bool IsAdapterReentry(AdapterOperationKind? kind = null) =>
        AdapterContext.Value is { Model: var model, Kind: var current, Lease.IsActive: true }
        && ReferenceEquals(model, this) && (kind is null || current == kind);

    private async ValueTask InvokeAdapterAsync(AdapterOperationKind kind, Func<ValueTask> operation)
    {
        var previous = AdapterContext.Value;
        var lease = new AdapterOperationLease();
        AdapterContext.Value = new AdapterOperationContext(this, kind, lease);
        try { await operation().ConfigureAwait(false); }
        finally
        {
            lease.Deactivate();
            AdapterContext.Value = previous;
        }
    }

    private static TaskCompletionSource NewCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task WaitCallerAsync(Task task, CancellationToken token) { if (!token.CanBeCanceled) { await task.ConfigureAwait(false); return; } await task.WaitAsync(token).ConfigureAwait(false); }
    private readonly record struct OptionalContent(MapContent? Value);
    private readonly record struct SnapshotMutation(ulong Revision, bool Changed, MapInputOriginResult? Superseded);
    private readonly record struct LifecycleCommand(LifecycleCommandKind Kind, TaskCompletionSource? Completion);
    private enum LifecycleCommandKind { Start, Stop, Dispose }
    private enum LifecycleState { Stopped, Starting, Running, Stopping, Disposing, Disposed }
    private enum AdapterOperationKind { Apply, Stop, Dispose }
    private sealed record AdapterOperationContext(MapModel Model, AdapterOperationKind Kind, AdapterOperationLease Lease);

    private sealed class AdapterOperationLease
    {
        private int _active = 1;
        internal bool IsActive => Volatile.Read(ref _active) != 0;
        internal void Deactivate() => Interlocked.Exchange(ref _active, 0);
    }
}
