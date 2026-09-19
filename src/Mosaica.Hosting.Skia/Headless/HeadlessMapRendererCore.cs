using System.Diagnostics;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using SkiaSharp;

namespace Mosaica.Hosting.Skia;

internal sealed class HeadlessMapRendererCore : IAsyncDisposable
{
    private const int MaximumQueuedCalls = 64;
    private const long MaximumPixels = 67_108_864;
    private static readonly TimeSpan MaximumTimeout = TimeSpan.FromHours(24);
    private static readonly AsyncLocal<OwnedWorkScope?> WorkFlowScope = new();

    private readonly object _gate = new();
    private readonly LinkedList<RenderCall> _queue = [];
    private readonly HashSet<RenderCall> _pendingPublications = [];
    private readonly SemaphoreSlim _queueSignal = new(0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HeadlessCoreTestHooks? _hooks;
    private readonly HeadlessOwnedSurfaceCache _surfaceCache;
    private readonly Task _worker;
    private RenderCall? _active;
    private RenderCall? _lastCallForTesting;
    private long _nextCallId;
    private int _queuedCount;
    private bool _disposed;
    private bool _workerWakeScheduled;

    internal HeadlessMapRendererCore(HeadlessCoreTestHooks? hooks = null)
    {
        _hooks = hooks;
        _surfaceCache = new HeadlessOwnedSurfaceCache(hooks?.SurfaceDiagnostics);
        _worker = Task.Run(WorkerAsync);
    }

    internal int PhysicalQueuedNodeCountForTesting { get { lock (_gate) return _queue.Count; } }
    internal int LivePendingCountForTesting { get { lock (_gate) return _queue.Count(static call => call.State == CallState.Pending); } }
    internal int QueuedCapacityCountForTesting { get { lock (_gate) return _queuedCount; } }
    internal bool HasActiveCallForTesting { get { lock (_gate) return _active is not null; } }
    internal bool WorkerWakeScheduledForTesting { get { lock (_gate) return _workerWakeScheduled; } }
    internal int WorkerSignalCountForTesting => _queueSignal.CurrentCount;
    internal bool IsGateEnteredForTesting => Monitor.IsEntered(_gate);
    // Internal-only deterministic seam for stale owned-scope tests. The callback
    // is invoked after the one-shot scope has been atomically deactivated and
    // never while the renderer gate is held.
    internal Action<string>? ScopeDeactivatedForTesting { get; set; }
    internal void ThrowIfDisposed()
    {
        lock (_gate) ThrowIfDisposedLocked();
    }
    internal bool TimeoutCallForTesting(long callId)
    {
        RenderCall? call;
        lock (_gate)
        {
            call = _active?.Id == callId
                ? _active
                : _queue.FirstOrDefault(candidate => candidate.Id == callId)
                  ?? (_lastCallForTesting?.Id == callId ? _lastCallForTesting : null);
        }
        if (call is null) return false;
        OnTimedOut(call);
        return true;
    }

    internal ValueTask<HeadlessCoreRenderResult> RenderAsync(
        MapSnapshot snapshot,
        HeadlessCoreRenderOptions options,
        CancellationToken cancellationToken = default)
    {
        lock (_gate) ThrowIfDisposedLocked();
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        var request = SnapshotAndValidate(snapshot, options);
        RenderCall call;
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (_queuedCount >= MaximumQueuedCalls)
            {
                throw new InvalidOperationException("The headless render queue is full.");
            }

            call = new RenderCall(checked(++_nextCallId), request, cancellationToken, ReadMonotonicTime());
            _lastCallForTesting = call;
            call.Node = _queue.AddLast(call);
            _queuedCount++;
        }

        _hooks?.RequestAdmitted?.Invoke(call.Id, request.Width, request.Height);
        _hooks?.AfterQueueAdmission?.Invoke(call.Id);
        var deadlineTimer = new Timer(
            static state => ((DeadlineCallback)state!).Owner.OnTimedOut(((DeadlineCallback)state).Call),
            new DeadlineCallback(this, call),
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        var installed = false;
        lock (_gate)
        {
            if (!_disposed && call.State == CallState.Pending)
            {
                call.CallerRegistration = cancellationToken.Register(
                    static state => ((CancellationCallback)state!).Owner.OnCallerCanceled(
                        ((CancellationCallback)state).Call),
                    new CancellationCallback(this, call));
                call.DeadlineTimer = deadlineTimer;
                installed = true;
            }
        }
        if (!installed)
        {
            deadlineTimer.Dispose();
            return new ValueTask<HeadlessCoreRenderResult>(call.Completion.Task);
        }

        _hooks?.AfterDeadlineTimerInstalledBeforeArm?.Invoke(call.Id);
        var remaining = request.Timeout - (ReadMonotonicTime() - call.AdmittedAt);
        var timedOutBeforeArm = false;
        lock (_gate)
        {
            if (!_disposed && call.State == CallState.Pending)
            {
                if (remaining <= TimeSpan.Zero)
                {
                    if (!TryReserveTerminalLocked(call, TerminalKind.TimedOut,
                            new TimeoutException("The headless render call timed out.")))
                    {
                        throw new InvalidOperationException("The pending deadline could not be reserved.");
                    }
                    var node = call.Node ?? throw new InvalidOperationException("Pending call lost its queue node.");
                    _queue.Remove(node);
                    call.Node = null;
                    _queuedCount--;
                    _pendingPublications.Add(call);
                    timedOutBeforeArm = true;
                }
                else
                {
                    ArmDeadlineTimer(deadlineTimer, remaining);
                    ScheduleWorkerWakeLocked();
                }
            }
        }
        if (timedOutBeforeArm) QueuePendingCompletion(call);
        return new ValueTask<HeadlessCoreRenderResult>(call.Completion.Task);
    }

    public ValueTask DisposeAsync()
    {
        List<RenderCall>? pending = null;
        RenderCall? active = null;
        Task[] pendingPublications;
        var currentScope = WorkFlowScope.Value;
        var reentrantFromOwnedWork = currentScope is not null
            && ReferenceEquals(currentScope.Owner, this)
            && currentScope.IsActive;
        lock (_gate)
        {
            if (_disposed)
            {
                return reentrantFromOwnedWork
                    ? ValueTask.CompletedTask
                    : new ValueTask(_disposeCompletion.Task);
            }
            _disposed = true;
            pending = [];
            while (_queue.First is { } node)
            {
                var call = node.Value;
                _queue.Remove(node);
                call.Node = null;
                _queuedCount--;
                if (TryReserveTerminalLocked(call, TerminalKind.Disposed,
                        new ObjectDisposedException("HeadlessMapRenderer")))
                {
                    _pendingPublications.Add(call);
                    pending.Add(call);
                }
            }
            active = _active;
            if (active is not null)
            {
                TryReserveTerminalLocked(active, TerminalKind.Disposed,
                    new ObjectDisposedException("HeadlessMapRenderer"));
            }
            pendingPublications = _pendingPublications
                .Select(static call => call.PendingPublicationCompletion.Task).ToArray();
            ScheduleWorkerWakeLocked();
        }

        foreach (var call in pending) QueuePendingCompletion(call);
        CancelSafely(active?.WorkCancellation);
        try { _lifetime.Cancel(throwOnFirstException: false); } catch { }
        _ = FinishDisposeAsync(pendingPublications);
        return reentrantFromOwnedWork
            ? ValueTask.CompletedTask
            : new ValueTask(_disposeCompletion.Task);
    }

    private async Task FinishDisposeAsync(Task[] pendingPublications)
    {
        try
        {
            await _worker.ConfigureAwait(false);
            var priorWorkFlowScope = WorkFlowScope.Value;
            var ownedScope = new OwnedWorkScope(this);
            WorkFlowScope.Value = ownedScope;
            try
            {
                try { _hooks?.AfterWorkerStoppedDuringDispose?.Invoke(); }
                catch (Exception exception) when (!IsProcessFatal(exception)) { }
            }
            finally
            {
                DeactivateOwnedScope(ownedScope, "worker-stopped");
                WorkFlowScope.Value = priorWorkFlowScope;
            }
            await Task.WhenAll(pendingPublications).ConfigureAwait(false);
            _surfaceCache.Dispose();
            _disposeCompletion.TrySetResult();
        }
        catch (Exception exception)
        {
            _disposeCompletion.TrySetException(exception);
        }
        finally
        {
            try { _surfaceCache.Dispose(); }
            finally
            {
                try { _lifetime.Dispose(); }
                finally { _queueSignal.Dispose(); }
            }
        }
    }

    private async Task WorkerAsync()
    {
        while (true)
        {
            await _queueSignal.WaitAsync().ConfigureAwait(false);
            RenderCall? call;
            lock (_gate)
            {
                _workerWakeScheduled = false;
                if (_active is not null) continue;
                if (_queue.First is not { } node)
                {
                    if (_disposed) return;
                    continue;
                }
                call = node.Value;
                _queue.RemoveFirst();
                call.Node = null;
                _queuedCount--;
                call.State = CallState.Active;
                _active = call;
                if (_queue.Count != 0)
                {
                    ScheduleWorkerWakeLocked();
                }
            }

            await ExecuteCallAsync(call).ConfigureAwait(false);
        }
    }

    private async Task ExecuteCallAsync(RenderCall call)
    {
        var priorWorkFlowScope = WorkFlowScope.Value;
        var ownedScope = new OwnedWorkScope(this);
        WorkFlowScope.Value = ownedScope;
        try
        {
            HeadlessCoreRenderResult? candidate = null;
            Exception? workFault = null;
            MultiSourceMapSession? session = null;
            MultiSourceMapFrame? frame = null;
            SkiaRenderSurface? surface = null;
            HeadlessOwnedSurfaceCache.Rental? surfaceRental = null;
            EventHandler<MultiSourceFrameInvalidatedEventArgs>? invalidated = null;
            try
            {
                _hooks?.BeforeCallStart?.Invoke(call.Id);
                call.WorkCancellation.Token.ThrowIfCancellationRequested();
                if (_hooks?.ExecuteOverride is { } executeOverride)
                {
                    candidate = await executeOverride(call.Id, call.WorkCancellation.Token).ConfigureAwait(false);
                }
                else
                {
                    _hooks?.BeforeSessionCreate?.Invoke(call.Id);
                    session = new MultiSourceMapSession(call.Request.Viewport);
                    var pulse = new InvalidationPulse();
                    invalidated = (_, _) => pulse.Signal();
                    session.FrameInvalidated += invalidated;
                    session.SetContent(call.Request.Content.Style.Style, call.Request.Content.RuntimeBinding,
                        call.Request.Content.Sources.Select(static source => new MultiSourceBranchBinding(
                            new CompositeSourceIdentity(source.ResourceKey.BindingId, source.StyleSourceId),
                            source.Source)).ToArray());
                    session.Start();
                    var expectedGeneration = session.Generation;
                    var expectedSubmission = session.SubmissionRevision;

                    while (true)
                    {
                        call.WorkCancellation.Token.ThrowIfCancellationRequested();
                        var observed = pulse.Version;
                        var acquired = session.TryAcquireFrame();
                        if (acquired is not null)
                        {
                            var identity = _hooks?.FrameIdentity?.Invoke(call.Id, acquired)
                                ?? (acquired.Generation, acquired.SubmissionRevision);
                            if (identity.Generation != expectedGeneration
                                || identity.Submission != expectedSubmission)
                            {
                                acquired.Dispose();
                                _hooks?.FrameRejected?.Invoke(call.Id, acquired);
                                if (_hooks?.SignalAfterRejectedFrame == true)
                                    session.QueueInvalidationForTesting(session.Generation);
                            }
                            else if ((call.Request.Readiness == HeadlessCoreFrameReadiness.FirstMatchingFrame
                                      || acquired.IsComplete)
                                     && (_hooks?.FrameAdmission?.Invoke(call.Id, acquired) ?? true))
                            {
                                frame = acquired;
                                _hooks?.FrameAccepted?.Invoke(call.Id, frame);
                                break;
                            }
                            else
                            {
                                acquired.Dispose();
                            }
                        }
                        await pulse.WaitForChangeAsync(observed, call.WorkCancellation.Token).ConfigureAwait(false);
                    }

                    surfaceRental = _surfaceCache.Rent(call.Request.Width, call.Request.Height);
                    surface = surfaceRental.Surface;
                    _hooks?.AfterSurfaceCreate?.Invoke(call.Id);
                    surface.Canvas.Clear(SKColors.Transparent);
                    frame.Render(surface);
                    SkiaOverlayRenderer.Render(surface, call.Request.Viewport, call.Request.OverlayPlan,
                        call.Request.Overlays);
                    call.Request.AttributionPlan?.Burn(surface.Canvas);
                    _hooks?.BeforeSnapshot?.Invoke(call.Id);
                    using var image = surface.OwnedSurface!.Snapshot();
                    _hooks?.SurfaceDiagnostics?.RecordSnapshot();
                    _hooks?.BeforeEncode?.Invoke(call.Id);
                    using var encoded = image.Encode(SKEncodedImageFormat.Png, 100)
                        ?? throw new InvalidOperationException("Skia could not encode the rendered image as PNG.");
                    _hooks?.SurfaceDiagnostics?.RecordPngEncode();
                    _hooks?.BeforeEncodedDataCopy?.Invoke(call.Id);
                    var imageBytes = encoded.ToArray();
                    _hooks?.SurfaceDiagnostics?.RecordEncodedDataCopy();
                    candidate = new HeadlessCoreRenderResult(
                        imageBytes, call.Request.Width, call.Request.Height,
                        call.Request.Revision, call.Request.Attribution, frame.IsComplete,
                        call.Request.AttributionPlan?.AdjacentManifest);
                }
            }
            catch (Exception exception) when (!IsProcessFatal(exception))
            {
                workFault = exception is OperationCanceledException && !HasReservedCancellation(call)
                    ? new InvalidOperationException("Internal headless render work was canceled unexpectedly.", exception)
                    : exception;
                ReserveTerminal(call, TerminalKind.Faulted, workFault);
            }
            finally
            {
                Exception? cleanupFault = null;
                void Cleanup(Action action)
                {
                    try { action(); }
                    catch (Exception exception) when (!IsProcessFatal(exception)) { cleanupFault ??= exception; }
                }
                if (invalidated is not null && session is not null) Cleanup(() =>
                {
                    session.FrameInvalidated -= invalidated;
                    _hooks?.CleanupObserved?.Invoke(call.Id, "handler");
                });
                if (frame is not null) Cleanup(() => { frame.Dispose(); _hooks?.CleanupObserved?.Invoke(call.Id, "frame"); });
                if (surfaceRental is not null) Cleanup(() => _hooks?.CleanupObserved?.Invoke(call.Id, "surface"));
                if (session is not null) Cleanup(() =>
                {
                    session.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    _hooks?.CleanupObserved?.Invoke(call.Id, "session");
                });
                Cleanup(() => _hooks?.AfterOwnedCleanup?.Invoke(call.Id));
                if (cleanupFault is not null)
                {
                    ReserveTerminal(call, TerminalKind.Faulted, cleanupFault);
                    surfaceRental?.Retire();
                }
                else if (candidate is not null)
                {
                    var successReserved = false;
                    try
                    {
                        _hooks?.BeforeSuccessReservation?.Invoke(call.Id);
                        successReserved = ReserveTerminal(call, TerminalKind.Succeeded, candidate);
                    }
                    catch (Exception exception) when (!IsProcessFatal(exception))
                    {
                        ReserveTerminal(call, TerminalKind.Faulted, exception);
                    }

                    if (successReserved) surfaceRental?.CommitReturn();
                    else surfaceRental?.Retire();
                }
                else if (!HasTerminal(call) && workFault is null)
                {
                    ReserveTerminal(call, TerminalKind.Faulted,
                        new InvalidOperationException("Headless render ended without a result."));
                    surfaceRental?.Retire();
                }
                else
                {
                    surfaceRental?.Retire();
                }
            }

            CompleteActive(call);
        }
        finally
        {
            DeactivateOwnedScope(ownedScope, "execute");
            WorkFlowScope.Value = priorWorkFlowScope;
        }
    }

    private void OnCallerCanceled(RenderCall call)
    {
        if (!ReserveTerminal(call, TerminalKind.CallerCanceled,
                new OperationCanceledException(call.CallerToken))) return;
        if (call.State == CallState.TerminalReserved && call.WasActiveAtReservation)
            CancelSafely(call.WorkCancellation);
        else
            QueuePendingCompletion(call);
    }

    private void OnTimedOut(RenderCall call)
    {
        if (!ReserveTerminal(call, TerminalKind.TimedOut,
                new TimeoutException("The headless render call timed out."))) return;
        if (call.State == CallState.TerminalReserved && call.WasActiveAtReservation)
            CancelSafely(call.WorkCancellation);
        else
            QueuePendingCompletion(call);
    }

    private bool ReserveTerminal(RenderCall call, TerminalKind kind, object payload)
    {
        lock (_gate)
        {
            if (!TryReserveTerminalLocked(call, kind, payload)) return false;
            if (call.State == CallState.TerminalReserved && !call.WasActiveAtReservation)
            {
                var node = call.Node ?? throw new InvalidOperationException("Pending call lost its queue node.");
                _queue.Remove(node);
                call.Node = null;
                _queuedCount--;
                _pendingPublications.Add(call);
            }
            return true;
        }
    }

    private static bool TryReserveTerminalLocked(RenderCall call, TerminalKind kind, object payload)
    {
        if (call.State is CallState.TerminalReserved or CallState.Completed) return false;
        call.WasActiveAtReservation = call.State == CallState.Active;
        call.State = CallState.TerminalReserved;
        call.TerminalKind = kind;
        call.TerminalPayload = payload;
        return true;
    }

    private void CompleteActive(RenderCall call)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_active, call))
                throw new InvalidOperationException("The active headless call changed unexpectedly.");
            _active = null;
            call.State = CallState.Completed;
        }
        PublishCompletion(call);
    }

    private void QueuePendingCompletion(RenderCall call)
    {
        _ = Task.Run(() =>
        {
            var priorWorkFlowScope = WorkFlowScope.Value;
            var ownedScope = new OwnedWorkScope(this);
            WorkFlowScope.Value = ownedScope;
            try
            {
                lock (_gate)
                {
                    if (call.State != CallState.TerminalReserved || call.WasActiveAtReservation) return;
                    call.State = CallState.Completed;
                }
                try { PublishCompletion(call); }
                finally
                {
                    lock (_gate) _pendingPublications.Remove(call);
                    call.PendingPublicationCompletion.TrySetResult();
                }
            }
            finally
            {
                DeactivateOwnedScope(ownedScope, "pending-publication");
                WorkFlowScope.Value = priorWorkFlowScope;
            }
        });
    }

    private void PublishCompletion(RenderCall call)
    {
        try { _hooks?.BeforeCompletionPublication?.Invoke(call.Id); }
        catch (Exception exception) when (!IsProcessFatal(exception)) { }
        call.CallerRegistration.Dispose();
        ObserveCallResourceCleanup(call.Id, "caller-registration");
        call.DeadlineTimer?.Dispose();
        ObserveCallResourceCleanup(call.Id, "deadline-timer");
        call.WorkCancellation.Dispose();
        ObserveCallResourceCleanup(call.Id, "work-cancellation");
        if (call.TerminalKind == TerminalKind.Succeeded)
            call.Completion.TrySetResult((HeadlessCoreRenderResult)call.TerminalPayload!);
        else
            call.Completion.TrySetException((Exception)call.TerminalPayload!);
    }

    private bool HasReservedCancellation(RenderCall call)
    {
        lock (_gate)
        {
            return call.TerminalKind is TerminalKind.CallerCanceled
                or TerminalKind.TimedOut or TerminalKind.Disposed;
        }
    }

    private bool HasTerminal(RenderCall call)
    {
        lock (_gate) return call.State is CallState.TerminalReserved or CallState.Completed;
    }

    private static RenderRequest SnapshotAndValidate(
        MapSnapshot snapshot,
        HeadlessCoreRenderOptions options)
    {
        if (!Enum.IsDefined(options.Readiness)) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.Timeout <= TimeSpan.Zero || options.Timeout > MaximumTimeout)
            throw new ArgumentOutOfRangeException(nameof(options));
        if (!snapshot.IsRunning || snapshot.Content is null)
            throw new InvalidOperationException("A running map content snapshot is required.");
        // Overlay-only revisions deliberately retain the already-resolved attribution
        // snapshot. A future attribution revision is impossible for an admitted map
        // snapshot and still indicates an incoherent request.
        if (snapshot.Attribution.Revision > snapshot.Revision)
            throw new InvalidOperationException("Attribution revision must not exceed the map snapshot revision.");
        if (snapshot.Content.AttributionPolicy == AttributionPolicy.RequireResolved
            && snapshot.Attribution.ComplianceState != AttributionComplianceState.Resolved)
            throw new InvalidOperationException("The map snapshot attribution is not resolved.");

        var width = CheckedDimension(snapshot.Viewport.Width, snapshot.Viewport.DeviceScale, nameof(snapshot));
        var height = CheckedDimension(snapshot.Viewport.Height, snapshot.Viewport.DeviceScale, nameof(snapshot));
        if (checked((long)width * height) > MaximumPixels)
            throw new ArgumentOutOfRangeException(nameof(snapshot), "The headless surface exceeds the pixel limit.");
        var viewport = new ViewportSnapshot(
            new CameraState(WebMercator.Project(snapshot.Camera.Center), snapshot.Camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(snapshot.Viewport.Width, snapshot.Viewport.Height), snapshot.Viewport.DeviceScale));
        var overlayPlan = SkiaOverlayRenderer.CreatePlan(snapshot);
        return new RenderRequest(snapshot.Revision, snapshot.Attribution, snapshot.Content,
            options.Readiness, options.Timeout, width, height, viewport, snapshot.Overlays,
            overlayPlan, options.AttributionPlan);
    }

    private static int CheckedDimension(double logical, double scale, string parameterName)
    {
        var physical = logical * scale;
        if (!double.IsFinite(physical) || physical <= 0 || physical > 8192)
            throw new ArgumentOutOfRangeException(parameterName, "The physical headless dimension is outside 1..8192.");
        var value = checked((int)Math.Ceiling(physical));
        if (value is < 1 or > 8192)
            throw new ArgumentOutOfRangeException(parameterName, "The physical headless dimension is outside 1..8192.");
        return value;
    }

    private void ThrowIfDisposedLocked()
    {
        if (_disposed) throw new ObjectDisposedException("HeadlessMapRenderer");
    }

    private TimeSpan ReadMonotonicTime() =>
        _hooks?.MonotonicNow?.Invoke() ?? TimeSpan.FromSeconds(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);

    private static void ArmDeadlineTimer(Timer timer, TimeSpan remaining)
    {
        if (!timer.Change(remaining, Timeout.InfiniteTimeSpan))
            throw new ObjectDisposedException(nameof(Timer));
    }

    private void ScheduleWorkerWakeLocked()
    {
        if (_workerWakeScheduled) return;
        _workerWakeScheduled = true;
        _queueSignal.Release();
    }

    private void ObserveCallResourceCleanup(long callId, string resource)
    {
        try { _hooks?.CallResourceCleanupObserved?.Invoke(callId, resource); }
        catch (Exception exception) when (!IsProcessFatal(exception)) { }
    }

    private void DeactivateOwnedScope(OwnedWorkScope scope, string site)
    {
        scope.Deactivate();
        NotifyScopeDeactivatedForTesting(site, scope);
    }

    private void NotifyScopeDeactivatedForTesting(string site, OwnedWorkScope scope)
    {
        if (scope.IsActive) return;
        try { ScopeDeactivatedForTesting?.Invoke(site); }
        catch (Exception exception) when (!IsProcessFatal(exception)) { }
    }

    private static void CancelSafely(CancellationTokenSource? source)
    {
        if (source is null) return;
        try { source.Cancel(throwOnFirstException: false); } catch { }
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException or StackOverflowException or AccessViolationException or BadImageFormatException;

    private sealed class OwnedWorkScope(HeadlessMapRendererCore owner)
    {
        private int _active = 1;

        internal HeadlessMapRendererCore Owner { get; } = owner;
        internal bool IsActive => Volatile.Read(ref _active) != 0;
        internal void Deactivate() => Interlocked.Exchange(ref _active, 0);
    }

    private enum CallState { Pending, Active, TerminalReserved, Completed }
    private enum TerminalKind { None, Disposed, CallerCanceled, TimedOut, Faulted, Succeeded }

    private sealed class RenderCall(
        long id,
        RenderRequest request,
        CancellationToken callerToken,
        TimeSpan admittedAt)
    {
        internal long Id { get; } = id;
        internal RenderRequest Request { get; } = request;
        internal CancellationToken CallerToken { get; } = callerToken;
        internal TimeSpan AdmittedAt { get; } = admittedAt;
        internal TaskCompletionSource<HeadlessCoreRenderResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource PendingPublicationCompletion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationTokenSource WorkCancellation { get; } = new();
        internal LinkedListNode<RenderCall>? Node { get; set; }
        internal CancellationTokenRegistration CallerRegistration { get; set; }
        internal Timer? DeadlineTimer { get; set; }
        internal CallState State { get; set; } = CallState.Pending;
        internal TerminalKind TerminalKind { get; set; }
        internal object? TerminalPayload { get; set; }
        internal bool WasActiveAtReservation { get; set; }
    }

    private sealed record RenderRequest(
        ulong Revision,
        AttributionSnapshot Attribution,
        MapContent Content,
        HeadlessCoreFrameReadiness Readiness,
        TimeSpan Timeout,
        int Width,
        int Height,
        ViewportSnapshot Viewport,
        IReadOnlyList<MapOverlay> Overlays,
        ProjectedOverlayPlan OverlayPlan,
        HeadlessAttributionRenderPlan? AttributionPlan);

    private sealed record CancellationCallback(HeadlessMapRendererCore Owner, RenderCall Call);
    private sealed record DeadlineCallback(HeadlessMapRendererCore Owner, RenderCall Call);

    private sealed class InvalidationPulse
    {
        private readonly object _gate = new();
        private long _version;
        private TaskCompletionSource _changed = NewCompletion();
        internal long Version { get { lock (_gate) return _version; } }
        internal void Signal()
        {
            TaskCompletionSource completion;
            lock (_gate)
            {
                _version++;
                completion = _changed;
                _changed = NewCompletion();
            }
            completion.TrySetResult();
        }
        internal Task WaitForChangeAsync(long observed, CancellationToken token)
        {
            lock (_gate)
            {
                return _version != observed ? Task.CompletedTask : _changed.Task.WaitAsync(token);
            }
        }
        private static TaskCompletionSource NewCompletion() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
