using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;

namespace Mosaica.UI.Avalonia;

internal enum MapPresentationMode
{
    Unclaimed,
    Legacy,
    AdapterVacant,
    AdapterLive,
    Unavailable,
    Disposed,
}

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
    AttributionSnapshot Attribution);

internal sealed class AvaloniaMapPresentationAdapter : IMapPresentationAdapter
{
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
    private bool _disposed;
    private bool _unavailable;
    private int _disposeStarted;
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly AsyncLocal<AvaloniaMapPresentationAdapter?> DisposeContext = new();
    private Exception? _fault;
    private MapViewport? _lastInputViewport;

    internal AvaloniaMapPresentationAdapter(MapControl control, bool attached)
    {
        _control = control ?? throw new ArgumentNullException(nameof(control));
        _attached = attached;
        _session = new MultiSourceMapSession(CreateViewport(new MapCamera(new LngLat(0, 0), 0), new MapViewport(0, 0, 1)));
        _session.FrameInvalidated += OnFrameInvalidated;
    }

    public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated;
    public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested;
    public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested;

    internal ulong? AcceptedRevision { get { lock (_gate) return _acceptedRevision; } }
    internal bool IsInputEnabled { get { lock (_gate) return !_disposed && !_unavailable && _attached && !_stopped && _snapshot?.IsRunning == true; } }
    internal int BranchCount => _session.BranchCount;
    internal MultiSourceMapSession SessionForTesting => _session;
    internal AcceptedFrameLifetime? TryCreateFrameLifetimeForTesting()
    {
        var frame = _session.TryAcquireFrame();
        return frame is null ? null : new AcceptedFrameLifetime(frame);
    }
    internal bool IsSessionRunningForTesting => _session.IsRunningForTesting;
    internal ulong InputSequenceForTesting { get { lock (_gate) return _inputSequence; } }
    internal bool IsStoppedForTesting { get { lock (_gate) return _stopped; } }
    internal long SessionGenerationForTesting { get { lock (_gate) return _sessionGeneration; } }
    internal long CurrentSessionGenerationForTesting => _session.Generation;
    internal long SessionSubmissionRevisionForTesting => _session.SubmissionRevision;
    internal bool IsGateEnteredForTesting => Monitor.IsEntered(_gate);
    internal Action? AfterFrameAcquiredForTesting { get; set; }
    internal Action? RejectedFrameDisposeObserverForTesting { get; set; }
    internal int LastRejectedFrameDisposeCountForTesting { get; private set; }
    internal Func<Task>? BeforeSessionDisposeForTesting { get; set; }
    internal Exception? FaultForTesting { get { lock (_gate) return _fault; } }
    internal MapSnapshot? SnapshotForTesting { get { lock (_gate) return _snapshot; } }
    internal ViewportSnapshot SessionViewportForTesting => _session.ViewportForTesting;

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
            lock (_gate)
            {
                _stopped = true;
                _sessionContentRetired = true;
            }
            _session.Stop();
            _control.RetireAdapterFrame();
        }).ConfigureAwait(false);
    }

    internal void SetAttached(bool attached)
    {
        MapSnapshot? snapshot = null;
        lock (_gate)
        {
            if (_disposed || _unavailable) return;
            _attached = attached;
            if (attached && !_stopped && _snapshot is { IsRunning: true, Content: not null } current)
                snapshot = current;
        }
        if (snapshot is null) _control.RetireAdapterOverlay();
        else _control.CommitAdapterOverlay(snapshot);
    }

    internal bool RequestCamera(MapCamera camera) =>
        EmitInput(camera, null);

    internal bool RequestViewport(MapViewport viewport) =>
        EmitInput(null, viewport);

    internal MultiSourceMapFrame? TryAcquireFrame() => TryAcquireFrameCandidate()?.Frame;

    internal AdapterFrameCandidate? TryAcquireFrameCandidate()
    {
        lock (_gate)
        {
            if (_disposed || _unavailable || _stopped || _snapshot?.IsRunning != true || _content is null)
            {
                return null;
            }
        }

        var frame = _session.TryAcquireFrame();
        if (frame is null) return null;
        AfterFrameAcquiredForTesting?.Invoke();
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
        var rejected = false;
        lock (_gate)
        {
            if (_acceptedRevision is not { } revision || _content is null)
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
                attribution = _snapshot!.Attribution;
            }
        }
        if (rejected)
        {
            RejectedFrameDisposeObserverForTesting?.Invoke();
            frame.Dispose();
            LastRejectedFrameDisposeCountForTesting = frame.DisposeCountForTesting;
            return null;
        }
        return new AdapterFrameCandidate(frame, identity, attribution!);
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
            if (_disposed || _unavailable || _stopped || !_attached || _snapshot?.IsRunning != true
                || _content is null || _acceptedRevision != identity.SnapshotRevision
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
            _stopped = true;
            _attached = false;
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
                    lock (_gate)
                    {
                        _disposed = true;
                        _stopped = true;
                        _attached = false;
                    }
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
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfUnavailable();

        lock (_gate)
        {
            if (_acceptedRevision is { } revision && snapshot.Revision < revision) return;
        }

        var equal = false;
        MapContent? previousContent;
        MapSnapshot? previousSnapshot;
        bool sessionContentRetired;
        bool attached;
        lock (_gate)
        {
            equal = _acceptedRevision == snapshot.Revision;
            previousSnapshot = _snapshot;
            previousContent = _content;
            sessionContentRetired = _sessionContentRetired;
            _acceptedRevision = snapshot.Revision;
            _snapshot = snapshot;
            _content = snapshot.Content;
            _stopped = !snapshot.IsRunning || snapshot.Content is null;
            _lastInputViewport = snapshot.Viewport;
            attached = _attached;
        }

        _control.ApplyAdapterCamera(snapshot.Camera);
        var viewport = CreateViewport(snapshot.Camera, snapshot.Viewport);
        _session.SetViewport(viewport);

        if (snapshot.Content is null)
        {
            lock (_gate) _sessionContentRetired = true;
            _session.Stop();
            _control.CommitAdapterBlankPresentation(snapshot.Attribution);
            return;
        }

        var overlayOnly = previousSnapshot is not null
            && ReferenceEquals(previousSnapshot.Content, snapshot.Content)
            && previousSnapshot.Camera == snapshot.Camera
            && previousSnapshot.Viewport == snapshot.Viewport
            && SourceIdsEqual(previousSnapshot.VisibleSourceIds, snapshot.VisibleSourceIds)
            && ReferenceEquals(previousSnapshot.Attribution, snapshot.Attribution);
        if (sessionContentRetired || (!equal && !overlayOnly) || !ReferenceEquals(previousContent, snapshot.Content))
        {
            var bindings = snapshot.Content.Sources
                .Select(static source => new MultiSourceBranchBinding(
                    new CompositeSourceIdentity(source.ResourceKey.BindingId, source.StyleSourceId),
                    source.Source))
                .ToArray();
            _session.SetContent(snapshot.Content.Style.Style, snapshot.Content.RuntimeBinding, bindings);
            lock (_gate)
            {
                _sessionContentRetired = false;
                _sessionGeneration = _session.Generation;
            }
        }

        if (snapshot.IsRunning)
        {
            _session.Start();
            lock (_gate)
            {
                _stopped = false;
                _sessionGeneration = _session.Generation;
            }
            if (attached) _control.CommitAdapterOverlay(snapshot);
            else _control.RetireAdapterOverlay();
            _control.CommitAdapterLoadingPresentation(snapshot.Attribution);
        }
        else
        {
            lock (_gate) _sessionContentRetired = true;
            _session.Stop();
            _control.CommitAdapterBlankPresentation(snapshot.Attribution);
        }
    }

    private bool EmitInput(MapCamera? camera, MapViewport? viewport)
    {
        ulong sequence;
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
                return false;
            }
            if (viewport is { } viewportValue)
            {
                if (_lastInputViewport == viewportValue) return false;
                _lastInputViewport = viewportValue;
            }
            sequence = ++_inputSequence;
        }

        if (camera is { } cameraValue)
        {
            InvokeSafely(CameraRequested, new MapCameraRequestedEventArgs(cameraValue, sequence));
        }
        else
        {
            InvokeSafely(ViewportRequested, new MapViewportRequestedEventArgs(viewport!.Value, sequence));
        }
        return true;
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
            if (_disposed || _unavailable || _stopped || args.Generation != _sessionGeneration || _acceptedRevision is not { } current)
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
    private MapPresentationMode _presentationMode;
    private AvaloniaMapPresentationAdapter? _presentationAdapter;
    private bool _adapterApply;
    private FrameDrawOperation? _adapterDrawOperation;
    private AcceptedFrameLifetime? _adapterFrameOwner;
    private OverlayDrawOperation? _adapterOverlayOperation;
    private AdapterFrameIdentity? _adapterFrameIdentity;
    private Action<FrameDrawOperation>? _transferPresentationInjectionForTesting;
    private Action<Exception>? _transferFailureObserverForTesting;

    internal MapPresentationMode PresentationModeForTesting => _presentationMode;
    /// <summary>
    /// Optional deterministic sink used by acceptance tests.  The production
    /// path leaves this null and passes the real compositor's
    /// <c>DrawingContext.Custom</c> to the shared transfer helper.
    /// </summary>
    internal Action<FrameDrawOperation>? CustomSinkForTesting { get; set; }
    internal object? AdapterDrawOperationForTesting => _adapterDrawOperation;
    internal AcceptedFrameLifetime? AdapterFrameLifetimeForTesting => _adapterFrameOwner;
    internal OverlayDrawOperation? AdapterOverlayOperationForTesting => _adapterOverlayOperation;
    internal AdapterFrameIdentity? AdapterFrameIdentityForTesting => _adapterFrameIdentity;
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
    public IMapPresentationAdapter CreatePresentationAdapter()
        => CreatePresentationAdapterCore();

    private AvaloniaMapPresentationAdapter CreatePresentationAdapterCore()
    {
        EnsureUiThread();
        if (_disposed || _presentationMode is MapPresentationMode.Disposed or MapPresentationMode.Unavailable)
            throw new ObjectDisposedException(nameof(MapControl));
        if (_presentationMode == MapPresentationMode.Legacy)
            throw new InvalidOperationException("Legacy presentation already owns this control.");
        if (_presentationMode == MapPresentationMode.AdapterLive)
            throw new InvalidOperationException("A presentation adapter is already live.");
        if (MinimumZoom != 0 || MaximumZoom != TileId.MaxZoomLevel)
            throw new InvalidOperationException("Adapter mode requires canonical zoom bounds.");

        var adapter = new AvaloniaMapPresentationAdapter(this, this.IsAttachedToVisualTree());
        _presentationAdapter = adapter;
        _presentationMode = MapPresentationMode.AdapterLive;
        _interactiveRefresh.CancelWithoutRefresh();
        _controller.Detach();
        RetireAdapterFrame();
        return adapter;
    }

    private void ClaimLegacyForTesting(bool synchronizeCamera = true)
    {
        if (_presentationMode is MapPresentationMode.AdapterLive or MapPresentationMode.AdapterVacant)
            throw new InvalidOperationException("Adapter presentation already owns this control.");
        if (_presentationMode != MapPresentationMode.Unclaimed) return;
        _presentationMode = MapPresentationMode.Legacy;
        if (synchronizeCamera) CommitCamera();
    }

    private void ClaimLegacyProperty<T>(T? value) where T : class
    {
        if (_presentationMode is MapPresentationMode.AdapterLive or MapPresentationMode.AdapterVacant)
            throw new InvalidOperationException("Legacy properties cannot be used after adapter mode begins.");
        if (value is null || _presentationMode != MapPresentationMode.Unclaimed) return;
        _presentationMode = MapPresentationMode.Legacy;
        CommitCamera();
    }

    private T? CoerceLegacyProperty<T>(T? value) where T : class
    {
        if (_presentationMode is MapPresentationMode.AdapterLive or MapPresentationMode.AdapterVacant)
        {
            throw new InvalidOperationException("Legacy properties cannot be used after adapter mode begins.");
        }
        return value;
    }

    private bool AttachPresentationAdapter()
    {
        if (_presentationMode != MapPresentationMode.AdapterLive) return false;
        _presentationAdapter!.SetAttached(true);
        return true;
    }

    private bool DetachPresentationAdapter()
    {
        if (_presentationMode != MapPresentationMode.AdapterLive) return false;
        _presentationAdapter!.SetAttached(false);
        return true;
    }

    private bool TryRenderPresentationAdapter(DrawingContext context)
    {
        if (_presentationMode != MapPresentationMode.AdapterLive) return false;
        var candidate = _presentationAdapter!.TryAcquireFrameCandidate();
        if (candidate is null)
        {
            RenderRetainedAdapterFrame(context);
            return true;
        }

        AcceptedFrameLifetime? lifetime = null;
        FrameDrawOperation? owner = null;
        var committed = false;
        var transferAttempted = false;
        var transferSucceeded = false;
        try
        {
            lifetime = new AcceptedFrameLifetime(candidate.Frame);
            owner = new FrameDrawOperation(lifetime.AcquireOwnerReference());
            if (!CanAdmitAdapterFrame(candidate.Identity))
            {
                owner.Dispose();
                owner = null;
                lifetime = null;
                RenderRetainedAdapterFrame(context);
                return true;
            }

            // The compositor owns and disposes the submitted operation.  The
            // operation owns a presentation ref; the adapter keeps a separate
            // owner ref in the retained marker until it is retired.
            var presentationReference = lifetime.TryAcquirePresentationReference()
                ?? throw new InvalidOperationException("The accepted frame was retired before transfer.");
            FrameDrawOperation presentation;
            try
            {
                presentation = new FrameDrawOperation(presentationReference);
            }
            catch
            {
                presentationReference.Dispose();
                throw;
            }
            transferAttempted = true;
            TransferCandidatePresentation(presentation, CustomSinkForTesting ?? context.Custom);
            transferSucceeded = true;

            var previous = _adapterDrawOperation;
            var previousLifetime = _adapterFrameOwner;
            _adapterDrawOperation = owner;
            _adapterFrameOwner = lifetime;
            _adapterFrameIdentity = candidate.Identity;
            committed = true;
            owner = null;

            // Release the previous owner before any external callback can
            // observe the new accepted identity.  Presentation refs already
            // transferred from that owner remain valid in their holder.
            AttributionPresentationCommit? attributionCommit = null;
            try
            {
                attributionCommit = BeginAttributionPresentation(candidate.Attribution);
            }
            finally
            {
                ReleaseAcceptedFrame(previous, previousLifetime);
            }

            InvokeRenderStageObserverNoThrow("map-labels");
            if (attributionCommit is { } commit)
                PublishAttributionPresentation(commit);
        }
        catch (Exception exception)
        {
            // A Custom transfer failure is part of the adapter boundary. Keep
            // the first non-fatal fault for diagnostics.  The compositor
            // callback boundary absorbs recoverable callback faults; the
            // previous accepted owner remains authoritative for the next
            // render pass.
            var processFatal = AvaloniaMapPresentationAdapter.IsProcessFatal(exception);
            if (!processFatal)
            {
                _presentationAdapter?.RecordRenderStageFault(exception);
            }

            if (!committed)
            {
                try { owner?.Dispose(); }
                catch { lifetime?.ReleaseOwnerReference(); }
            }
            if (transferAttempted && !transferSucceeded && !processFatal)
            {
                InvokeTransferFailureObserverNoThrow(exception);
            }
            if (!processFatal) return true;
            throw;
        }
        return true;
    }

    private void RenderRetainedAdapterFrame(DrawingContext context)
    {
        if (_adapterFrameOwner is { } lifetime)
        {
            var presentationReference = lifetime.TryAcquirePresentationReference();
            if (presentationReference is null) return;
            FrameDrawOperation presentation;
            try
            {
                presentation = new FrameDrawOperation(presentationReference);
            }
            catch
            {
                presentationReference.Dispose();
                throw;
            }
            try
            {
                TransferPresentation(presentation, CustomSinkForTesting ?? context.Custom);
            }
            catch (Exception exception) when (!AvaloniaMapPresentationAdapter.IsProcessFatal(exception))
            {
                _presentationAdapter?.RecordRenderStageFault(exception);
                return;
            }
            InvokeRenderStageObserverNoThrow("map-labels");
            return;
        }

        // The deterministic adapter seam installs an operation directly.  It
        // is not backed by a compositor-owned frame and remains compatible
        // with the existing state-machine tests.
        if (_adapterDrawOperation is { } retained)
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

    internal void CommitAdapterOverlay(MapSnapshot snapshot)
    {
        EnsureUiThread();
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_adapterOverlayOperation is { } current
            && current.SnapshotRevision == snapshot.Revision
            && ReferenceEquals(current.CapturedOverlays, snapshot.Overlays))
            return;
        var operation = snapshot.Overlays.Count == 0 ? null : new OverlayDrawOperation(snapshot);
        var previous = _adapterOverlayOperation;
        _adapterOverlayOperation = operation;
        previous?.Dispose();
        RequestInvalidate();
    }

    internal void RetireAdapterOverlay()
    {
        EnsureUiThread();
        var operation = _adapterOverlayOperation;
        _adapterOverlayOperation = null;
        operation?.Dispose();
        RequestInvalidate();
    }

    internal void RenderAdapterOverlay(DrawingContext context)
    {
        if (_adapterOverlayOperation is not { } operation) return;
        context.Custom(operation);
        InvokeRenderStageObserverNoThrow("overlay");
    }

    internal void ApplyAdapterCamera(MapCamera camera)
    {
        EnsureUiThread();
        _adapterApply = true;
        _cameraBatch = true;
        try
        {
            SetValue(CenterProperty, camera.Center);
            SetValue(ZoomProperty, camera.Zoom);
        }
        finally
        {
            _cameraBatch = false;
            _adapterApply = false;
        }
        RequestInvalidate();
    }

    internal void RetireAdapterFrame()
    {
        EnsureUiThread();
        HideAttributionOverlay();
        var operation = _adapterDrawOperation;
        var frameOwner = _adapterFrameOwner;
        var overlay = _adapterOverlayOperation;
        _adapterDrawOperation = null;
        _adapterFrameOwner = null;
        _adapterOverlayOperation = null;
        _adapterFrameIdentity = null;
        ReleaseAcceptedFrame(operation, frameOwner);
        overlay?.Dispose();
        RequestInvalidate();
    }

    internal void RequestAdapterInvalidate()
    {
        if (_disposed || _presentationMode != MapPresentationMode.AdapterLive) return;
        RequestInvalidate();
    }

    internal void ReleasePresentationAdapter(AvaloniaMapPresentationAdapter adapter)
    {
        EnsureUiThread();
        if (!ReferenceEquals(_presentationAdapter, adapter)) return;
        RetireAdapterFrame();
        _presentationAdapter = null;
        if (!_disposed) _presentationMode = MapPresentationMode.AdapterVacant;
    }

    private bool NotifyAdapterCameraPropertyChanged()
    {
        if (_adapterApply || _cameraBatch) return true;
        if (_presentationMode == MapPresentationMode.AdapterLive)
        {
            _presentationAdapter!.RequestCamera(new MapCamera(Center, Zoom));
            return true;
        }
        return _presentationMode is MapPresentationMode.AdapterVacant or MapPresentationMode.Unclaimed;
    }

    private bool RequestAdapterCamera(LngLat center, double zoom)
    {
        if (_presentationMode != MapPresentationMode.AdapterLive) return false;
        _presentationAdapter!.RequestCamera(new MapCamera(center, zoom));
        return true;
    }

    private bool RequestAdapterViewport(SizeD size, double scale)
    {
        if (_presentationMode != MapPresentationMode.AdapterLive) return false;
        _presentationAdapter!.RequestViewport(new MapViewport(size.Width, size.Height, scale));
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
        _adapterDrawOperation = operation;
        _adapterFrameOwner = null;
        _adapterFrameIdentity = identity;
        ReleaseAcceptedFrame(previous, previousFrameOwner);
        if (attributionCommit is { } commit)
            PublishAttributionPresentation(commit);
        return true;
    }

    private static void TransferPresentation(
        FrameDrawOperation operation,
        Action<FrameDrawOperation> sink) =>
        FrameDrawOwnership.Transfer(operation, sink, operation.Dispose);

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

    private bool CanAdmitAdapterFrame(
        AdapterFrameIdentity candidate,
        bool allowNewerIncomplete = false)
    {
        if (_disposed || _presentationMode != MapPresentationMode.AdapterLive
            || !_presentationAdapter!.IsFrameCurrent(candidate))
        {
            return false;
        }
        if (!candidate.IsComplete && candidate.Richness == 0) return false;
        if (_adapterFrameIdentity is not { } current) return true;
        // Once a complete frame is being presented, an incomplete refresh
        // candidate must never replace it.  The compositor keeps the accepted
        // operation retained until the next complete generation is ready.
        if (current.IsComplete && !candidate.IsComplete
            && !(allowNewerIncomplete && candidate.SnapshotRevision > current.SnapshotRevision))
        {
            return false;
        }
        if (candidate.SnapshotRevision < current.SnapshotRevision) return false;
        if (candidate.SnapshotRevision == current.SnapshotRevision)
        {
            if (candidate.SessionGeneration != current.SessionGeneration
                || !BindingIdsEqual(candidate.BindingIds, current.BindingIds))
            {
                return false;
            }
            if (candidate.InvalidationSequence <= current.InvalidationSequence) return false;
            if (!current.IsComplete && !candidate.IsComplete && candidate.Richness <= current.Richness) return false;
        }
        return true;
    }

    private static bool BindingIdsEqual(IReadOnlyList<Guid> left, IReadOnlyList<Guid> right)
    {
        if (left.Count != right.Count) return false;
        for (var index = 0; index < left.Count; index++)
        {
            if (left[index] != right[index]) return false;
        }
        return true;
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
        if (_presentationMode != MapPresentationMode.AdapterLive) return _controller.Viewport;
        return new ViewportSnapshot(
            CreateCamera(Center, Zoom),
            new ViewportMetrics(new SizeD(Bounds.Width, Bounds.Height), GetRenderScaling()));
    }
}
