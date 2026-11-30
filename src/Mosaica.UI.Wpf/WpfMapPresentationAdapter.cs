using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using ControlFrameInvalidatedEventArgs = Mosaica.Control.MapFrameInvalidatedEventArgs;

namespace Mosaica.UI.Wpf;

internal sealed class WpfMapRenderIdentity : IEquatable<WpfMapRenderIdentity>
{
    private readonly Guid[] _bindingIds;
    private readonly string[] _visibleSourceIds;

    internal WpfMapRenderIdentity(
        MapContent content,
        IReadOnlyList<Guid> bindingIds,
        MapCamera camera,
        MapViewport viewport,
        long generation,
        long submissionRevision)
        : this(
            content,
            content?.Sources.Select(static source => source.StyleSourceId).ToArray()
                ?? throw new ArgumentNullException(nameof(content)),
            bindingIds,
            camera,
            viewport,
            generation,
            submissionRevision)
    {
    }

    internal WpfMapRenderIdentity(
        MapContent content,
        IReadOnlyList<string> visibleSourceIds,
        IReadOnlyList<Guid> bindingIds,
        MapCamera camera,
        MapViewport viewport,
        long generation,
        long submissionRevision)
    {
        Content = content ?? throw new ArgumentNullException(nameof(content));
        ArgumentNullException.ThrowIfNull(visibleSourceIds);
        ArgumentNullException.ThrowIfNull(bindingIds);
        _visibleSourceIds = visibleSourceIds.ToArray();
        _bindingIds = bindingIds.ToArray();
        Camera = camera;
        Viewport = viewport;
        Generation = generation;
        SubmissionRevision = submissionRevision;
    }

    internal MapContent Content { get; }
    internal IReadOnlyList<string> VisibleSourceIds => _visibleSourceIds;
    internal IReadOnlyList<Guid> BindingIds => _bindingIds;
    internal MapCamera Camera { get; }
    internal MapViewport Viewport { get; }
    internal long Generation { get; }
    internal long SubmissionRevision { get; }

    public bool Equals(WpfMapRenderIdentity? other)
    {
        if (other is null || !ReferenceEquals(Content, other.Content)
            || Camera != other.Camera || Viewport != other.Viewport
            || Generation != other.Generation || SubmissionRevision != other.SubmissionRevision) return false;
        if (_visibleSourceIds.Length != other._visibleSourceIds.Length) return false;
        for (var index = 0; index < _visibleSourceIds.Length; index++)
            if (!string.Equals(_visibleSourceIds[index], other._visibleSourceIds[index], StringComparison.Ordinal))
                return false;
        if (_bindingIds.Length != other._bindingIds.Length) return false;
        for (var index = 0; index < _bindingIds.Length; index++)
            if (_bindingIds[index] != other._bindingIds[index]) return false;
        return true;
    }

    public override bool Equals(object? obj) => obj is WpfMapRenderIdentity other && Equals(other);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(RuntimeHelpers.GetHashCode(Content));
        hash.Add(Camera); hash.Add(Viewport); hash.Add(Generation); hash.Add(SubmissionRevision);
        foreach (var sourceId in _visibleSourceIds) hash.Add(sourceId, StringComparer.Ordinal);
        foreach (var bindingId in _bindingIds) hash.Add(bindingId);
        return hash.ToHashCode();
    }
}

internal sealed class WpfAcceptedPresentation
{
    internal WpfAcceptedPresentation(
        WpfSkiaBackBuffer baseMap,
        WpfSkiaBackBuffer presentation,
        WpfMapRenderIdentity identity,
        MapSnapshot snapshot,
        WpfAttributionLayout attributionLayout,
        long invalidationSequence,
        bool complete)
    {
        BaseMap = baseMap ?? throw new ArgumentNullException(nameof(baseMap));
        Presentation = presentation ?? throw new ArgumentNullException(nameof(presentation));
        Identity = identity ?? throw new ArgumentNullException(nameof(identity));
        Snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        AttributionLayout = attributionLayout ?? throw new ArgumentNullException(nameof(attributionLayout));
        InvalidationSequence = invalidationSequence;
        IsComplete = complete;
    }

    internal WpfSkiaBackBuffer BaseMap { get; }
    internal WpfSkiaBackBuffer Presentation { get; }
    internal WpfMapRenderIdentity Identity { get; }
    internal MapSnapshot Snapshot { get; }
    internal AttributionSnapshot Attribution => Snapshot.Attribution;
    internal WpfAttributionLayout AttributionLayout { get; }
    internal ulong Revision => Snapshot.Revision;
    internal long InvalidationSequence { get; }
    internal bool IsComplete { get; }
    internal System.Windows.Media.Imaging.WriteableBitmap? Bitmap => Presentation.Bitmap;
}

/// <summary>
/// Immutable description of the configuration last submitted to Hosting.  It
/// is intentionally independent from the presentation currently on screen:
/// a delayed frame must never cause configuration to be repeated merely
/// because the accepted tuple still belongs to an older submission.
/// </summary>
internal sealed class WpfConfiguredSessionState
{
    internal WpfConfiguredSessionState(
        MapContent content,
        long generation,
        long submissionRevision,
        IReadOnlyList<string> visibleSourceIds,
        IReadOnlyList<Guid> bindingIds,
        MapCamera camera,
        MapViewport viewport)
    {
        Content = content ?? throw new ArgumentNullException(nameof(content));
        VisibleSourceIds = visibleSourceIds?.ToArray()
            ?? throw new ArgumentNullException(nameof(visibleSourceIds));
        BindingIds = bindingIds?.ToArray()
            ?? throw new ArgumentNullException(nameof(bindingIds));
        Generation = generation;
        SubmissionRevision = submissionRevision;
        Camera = camera;
        Viewport = viewport;
    }

    internal MapContent Content { get; }
    internal long Generation { get; }
    internal long SubmissionRevision { get; }
    internal IReadOnlyList<string> VisibleSourceIds { get; }
    internal IReadOnlyList<Guid> BindingIds { get; }
    internal MapCamera Camera { get; }
    internal MapViewport Viewport { get; }

    internal bool Matches(MapSnapshot snapshot) =>
        ReferenceEquals(Content, snapshot.Content)
        && Camera == snapshot.Camera
        && Viewport == snapshot.Viewport
        && SequenceEqual(VisibleSourceIds, snapshot.VisibleSourceIds)
        && SequenceEqual(BindingIds, snapshot.Content?.Sources.Select(static source => source.ResourceKey.BindingId));

    internal bool Matches(WpfConfiguredSessionState other) =>
        ReferenceEquals(Content, other.Content)
        && Camera == other.Camera
        && Viewport == other.Viewport
        && SequenceEqual(VisibleSourceIds, other.VisibleSourceIds)
        && SequenceEqual(BindingIds, other.BindingIds);

    private static bool SequenceEqual<T>(IReadOnlyList<T> left, IEnumerable<T>? right)
    {
        if (right is null) return false;
        var array = right as IReadOnlyList<T> ?? right.ToArray();
        if (left.Count != array.Count) return false;
        for (var index = 0; index < left.Count; index++)
        {
            if (!EqualityComparer<T>.Default.Equals(left[index], array[index])) return false;
        }
        return true;
    }
}

/// <summary>Single current submission capture; no submission history is retained.</summary>
internal sealed class WpfConfiguredSubmissionCapture
{
    internal WpfConfiguredSubmissionCapture(WpfConfiguredSessionState state)
    {
        Content = state?.Content ?? throw new ArgumentNullException(nameof(state));
        Generation = state.Generation;
        SubmissionRevision = state.SubmissionRevision;
        VisibleSourceIds = state.VisibleSourceIds.ToArray();
        BindingIds = state.BindingIds.ToArray();
    }

    internal MapContent Content { get; }
    internal long Generation { get; }
    internal long SubmissionRevision { get; }
    internal IReadOnlyList<string> VisibleSourceIds { get; }
    internal IReadOnlyList<Guid> BindingIds { get; }

    internal bool Matches(long generation, long submissionRevision) =>
        Generation == generation && SubmissionRevision == submissionRevision;
}

internal sealed class WpfFrameCandidate
{
    private string[] _visibleSourceIds;
    private Guid[] _bindingIds;

    internal WpfFrameCandidate(
        MultiSourceMapFrame frame,
        WpfConfiguredSubmissionCapture capture)
    {
        Frame = frame ?? throw new ArgumentNullException(nameof(frame));
        Generation = capture?.Generation ?? throw new ArgumentNullException(nameof(capture));
        SubmissionRevision = capture.SubmissionRevision;
        _visibleSourceIds = capture.VisibleSourceIds.ToArray();
        _bindingIds = capture.BindingIds.ToArray();
    }

    internal MultiSourceMapFrame Frame { get; }
    internal long Generation { get; }
    internal long SubmissionRevision { get; }
    internal IReadOnlyList<string> VisibleSourceIds => _visibleSourceIds;
    internal IReadOnlyList<Guid> BindingIds => _bindingIds;

    internal void OverrideColumnsForTesting(
        IReadOnlyList<string> visibleSourceIds,
        IReadOnlyList<Guid> bindingIds)
    {
        _visibleSourceIds = visibleSourceIds?.ToArray()
            ?? throw new ArgumentNullException(nameof(visibleSourceIds));
        _bindingIds = bindingIds?.ToArray()
            ?? throw new ArgumentNullException(nameof(bindingIds));
    }
}

internal sealed class WpfMapPresentationAdapter : IMapPresentationAdapter, IMapWheelStepInputAdapter
{
    private readonly MapWheelStepInput _wheelStepInput = new();
    MapWheelStepInput IMapWheelStepInputAdapter.WheelStepInput => _wheelStepInput;
    internal WheelCameraVersion? ReadWheelVersion() => _wheelStepInput.ReadVersion();
    internal WheelStepResult? RequestWheelSteps(WheelStepRequest request) =>
        _wheelStepInput.IsBound && TryAllocateInput(null, out var sequence) ? _wheelStepInput.Submit(sequence, request) : null;
    private readonly object _gate = new();
    private readonly Dispatcher _dispatcher;
    private readonly WpfMapControl? _control;
    private readonly MultiSourceMapSession _session;
    private readonly Func<WpfSkiaBackBuffer> _bufferFactory;
    private int _disposeStarted;
    private bool _disposed;
    private bool _attached;
    private bool _stopped = true;
    private bool _unavailable;
    private ulong _inputSequence;
    private bool _inputExhausted;
    private MapViewport? _lastViewportInput;
    private WpfConfiguredSessionState? _configured;
    private WpfConfiguredSubmissionCapture? _submissionCapture;
    private bool _sessionRunning;
    private int _setContentCount;
    private int _startCount;
    private int _stopCount;
    private ulong _acceptedRevision;
    private int _frameAcquireCount;
    private int _disposeExecutionCount;
    private MapSnapshot? _snapshot;
    private WpfAcceptedPresentation? _accepted;
    private WpfSkiaBackBuffer? _baseBuffer;
    private WpfSkiaBackBuffer? _presentationBuffer;
    private Exception? _fault;
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly AsyncLocal<WpfMapPresentationAdapter?> DisposeContext = new();

    // Internal-only seam used by the admission tests to inject a candidate
    // column mutation after capture and before the final gate.
    internal static Action<WpfFrameCandidate>? CandidateMutationForTesting { get; set; }

    internal WpfMapPresentationAdapter(
        Dispatcher dispatcher,
        WpfMapControl? control = null,
        MultiSourceMapSession? session = null,
        Func<WpfSkiaBackBuffer>? bufferFactory = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _control = control;
        _session = session ?? new MultiSourceMapSession(DefaultViewport());
        _bufferFactory = bufferFactory ?? (() => new WpfSkiaBackBuffer());
        _session.FrameInvalidated += OnFrameInvalidated;
    }

    internal WpfMapPresentationAdapter(WpfMapControl control)
        : this(Dispatcher.CurrentDispatcher, control) { }

    public event EventHandler<ControlFrameInvalidatedEventArgs>? FrameInvalidated;
    public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested;
    public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested;

    internal MultiSourceMapSession SessionForTesting => _session;
    internal WpfAcceptedPresentation? AcceptedForTesting { get { lock (_gate) return _accepted; } }
    internal MapSnapshot? SnapshotForTesting { get { lock (_gate) return _snapshot; } }
    internal ulong InputSequenceForTesting { get { lock (_gate) return _inputSequence; } }
    internal int FrameAcquireCountForTesting => Volatile.Read(ref _frameAcquireCount);
    internal int DisposeExecutionCountForTesting => Volatile.Read(ref _disposeExecutionCount);
    internal bool IsAttachedForTesting { get { lock (_gate) return _attached; } }
    internal bool IsStoppedForTesting { get { lock (_gate) return _stopped; } }
    internal WpfConfiguredSessionState? ConfiguredSessionStateForTesting { get { lock (_gate) return _configured; } }
    internal WpfConfiguredSubmissionCapture? SubmissionCaptureForTesting { get { lock (_gate) return _submissionCapture; } }
    internal int SetContentCountForTesting => Volatile.Read(ref _setContentCount);
    internal int StartCountForTesting => Volatile.Read(ref _startCount);
    internal int StopCountForTesting => Volatile.Read(ref _stopCount);
    internal int SubmissionCaptureCountForTesting { get { lock (_gate) return _submissionCapture is null ? 0 : 1; } }
    internal Exception? FaultForTesting { get { lock (_gate) return _fault; } }
    internal bool IsGateEnteredForTesting => Monitor.IsEntered(_gate);
    internal Task DisposeCompletionForTesting => _disposeCompletion.Task;
    internal Func<AttributionSnapshot, Size, WpfAttributionLayout>? AttributionLayoutFactoryForTesting { get; set; }

    /// <summary>
    /// A frame candidate is self-contained only while the single captured
    /// submission still describes the configured state that is current.  The
    /// check is kept as a value-only seam so the A/B barrier tests can observe
    /// both the pre-capture and post-update rejection without reconstructing
    /// candidate columns from mutable adapter state.
    /// </summary>
    internal static bool IsSubmissionCaptureCurrentForTesting(
        WpfConfiguredSubmissionCapture? capture,
        WpfConfiguredSessionState? configured) =>
        capture is not null
        && configured is not null
        && ReferenceEquals(capture.Content, configured.Content)
        && capture.Generation == configured.Generation
        && capture.SubmissionRevision == configured.SubmissionRevision
        && SequenceEqual(capture.VisibleSourceIds, configured.VisibleSourceIds)
        && SequenceEqual(capture.BindingIds, configured.BindingIds);

    /// <summary>
    /// Compares every candidate column directly with both the immutable
    /// submission capture and the currently configured columns.  A frame may
    /// only be admitted when count, order, and every ordinal value agree in
    /// both snapshots; checking only generation/revision is insufficient.
    /// </summary>
    internal static bool AreCandidateColumnsCurrentForTesting(
        IReadOnlyList<string>? candidateVisibleSourceIds,
        IReadOnlyList<Guid>? candidateBindingIds,
        WpfConfiguredSubmissionCapture? capture,
        WpfConfiguredSessionState? configured)
    {
        if (candidateVisibleSourceIds is null || candidateBindingIds is null
            || capture is null || configured is null)
            return false;
        return SequenceEqual(candidateVisibleSourceIds, capture.VisibleSourceIds)
            && SequenceEqual(candidateBindingIds, capture.BindingIds)
            && SequenceEqual(candidateVisibleSourceIds, configured.VisibleSourceIds)
            && SequenceEqual(candidateBindingIds, configured.BindingIds);
    }

    internal static bool IsCandidateCurrentForTesting(
        WpfFrameCandidate? candidate,
        WpfConfiguredSubmissionCapture? capture,
        WpfConfiguredSessionState? configured) =>
        candidate is not null
        && capture is not null
        && candidate.Generation == capture.Generation
        && candidate.SubmissionRevision == capture.SubmissionRevision
        && AreCandidateColumnsCurrentForTesting(
            candidate.VisibleSourceIds,
            candidate.BindingIds,
            capture,
            configured);

    internal void SetInputReadyForTesting()
    {
        lock (_gate)
        {
            if (_disposed || _unavailable) return;
            _attached = true;
            _stopped = false;
        }
    }

    internal void SetAttached(bool attached)
    {
        lock (_gate)
        {
            if (_disposed || _unavailable) return;
            _attached = attached;
        }
        _control?.RequestInvalidateForTesting();
    }

    internal bool RequestCamera(MapCamera camera) => EmitInput(camera, null);
    internal bool RequestViewport(MapViewport viewport) => EmitInput(null, viewport);

    internal bool TryActivateAttribution(Point point)
    {
        WpfAcceptedPresentation? accepted;
        lock (_gate)
        {
            if (_disposed || !_attached || _accepted is null) return false;
            accepted = _accepted;
        }
        return _control?.TryActivateAttributionForTesting(point, accepted.Revision) == true;
    }

    public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask(DispatchAsync(() => ApplyOnUi(snapshot, cancellationToken)));
    }

    public ValueTask StopAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask(DispatchAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_disposed) return;
                _stopped = true;
            }
            _control?.ResetWheelAfterStop();
            if (_sessionRunning)
            {
                _session.Stop();
                _sessionRunning = false;
                Interlocked.Increment(ref _stopCount);
            }
            lock (_gate) _submissionCapture = null;
            _control?.RequestInvalidateForTesting();
        }));
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposeStarted, 1, 0) != 0)
        {
            return ReferenceEquals(DisposeContext.Value, this) || _dispatcher.CheckAccess()
                ? ValueTask.CompletedTask
                : new ValueTask(_disposeCompletion.Task);
        }
        return new ValueTask(DisposeCoreAsync());
    }

    internal void MakeUnavailable()
    {
        lock (_gate)
        {
            _unavailable = true;
            _attached = false;
            _stopped = true;
        }
    }

    private async Task DisposeCoreAsync()
    {
        Interlocked.Increment(ref _disposeExecutionCount);
        var previous = DisposeContext.Value;
        DisposeContext.Value = this;
        try
        {
            await DispatchAsync(() =>
            {
                var wasRunning = false;
                lock (_gate)
                {
                    wasRunning = _sessionRunning;
                    _disposed = true;
                    _attached = false;
                    _stopped = true;
                    _configured = null;
                    _submissionCapture = null;
                    _sessionRunning = false;
                }
                _session.FrameInvalidated -= OnFrameInvalidated;
                try
                {
                    if (wasRunning)
                    {
                        _session.Stop();
                        Interlocked.Increment(ref _stopCount);
                    }
                }
                catch (Exception exception) { RecordFault(exception); }
                _control?.RequestInvalidateForTesting();
            }, allowUnavailable: true).ConfigureAwait(false);
            try { await _session.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { RecordFault(exception); }
        }
        catch (Exception exception) { RecordFault(exception); }
        finally
        {
            lock (_gate)
            {
                _baseBuffer?.Dispose();
                _presentationBuffer?.Dispose();
                _baseBuffer = null;
                _presentationBuffer = null;
                _accepted = null;
                _configured = null;
                _submissionCapture = null;
                _sessionRunning = false;
            }
            DisposeContext.Value = previous;
            _disposeCompletion.TrySetResult();
        }
    }

    private void ApplyOnUi(
        MapSnapshot snapshot,
        CancellationToken cancellationToken,
        bool forceFrame = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WpfMapPresentationAdapter));
            if (_unavailable) throw new InvalidOperationException("The WPF adapter is unavailable.");
            if (_accepted is not null && snapshot.Revision < _acceptedRevision) return;
            _snapshot = snapshot;
            _acceptedRevision = snapshot.Revision;
            _stopped = !snapshot.IsRunning || snapshot.Content is null;
        }

        var viewport = ToViewport(snapshot);
        var previous = AcceptedForTesting;

        if (snapshot.Content is null)
        {
            if (_sessionRunning)
            {
                _session.Stop();
                _sessionRunning = false;
                Interlocked.Increment(ref _stopCount);
            }
            lock (_gate) _submissionCapture = null;
            _control?.RequestInvalidateForTesting();
            return;
        }

        var visibleSourceIds = snapshot.VisibleSourceIds.ToArray();
        var bindingIds = snapshot.Content.Sources
            .Select(static source => source.ResourceKey.BindingId)
            .ToArray();
        WpfConfiguredSessionState? configured;
        lock (_gate) configured = _configured;
        var configMatches = configured is not null
            && configured.Matches(snapshot)
            && SequenceEqual(configured.VisibleSourceIds, visibleSourceIds)
            && SequenceEqual(configured.BindingIds, bindingIds);
        if (!configMatches)
        {
            if (configured is null
                || configured.Camera != snapshot.Camera
                || configured.Viewport != snapshot.Viewport)
                _session.SetViewport(viewport);
            if (configured is null
                || !ReferenceEquals(configured.Content, snapshot.Content)
                || !SequenceEqual(configured.VisibleSourceIds, visibleSourceIds)
                || !SequenceEqual(configured.BindingIds, bindingIds))
            {
                SetSessionContent(_session, snapshot.Content);
                Interlocked.Increment(ref _setContentCount);
            }
            CaptureConfiguredState(snapshot.Content, snapshot, visibleSourceIds, bindingIds);
        }

        if (snapshot.IsRunning && !_sessionRunning)
        {
            _session.Start();
            _sessionRunning = true;
            Interlocked.Increment(ref _startCount);
            CaptureConfiguredState(snapshot.Content, snapshot, visibleSourceIds, bindingIds);
        }
        else if (!snapshot.IsRunning && _sessionRunning)
        {
            _session.Stop();
            _sessionRunning = false;
            Interlocked.Increment(ref _stopCount);
            lock (_gate) _submissionCapture = null;
        }

        var identity = new WpfMapRenderIdentity(
            snapshot.Content,
            visibleSourceIds,
            bindingIds,
            snapshot.Camera,
            snapshot.Viewport,
            _session.Generation,
            _session.SubmissionRevision);
        var mapIdentitySame = previous is not null && previous.Identity.Equals(identity);

        MultiSourceMapFrame? frame = null;
        WpfFrameCandidate? candidate = null;
        if (forceFrame || !mapIdentitySame)
        {
            Interlocked.Increment(ref _frameAcquireCount);
            frame = _session.TryAcquireFrame();
        }
        try
        {
            if (frame is not null && !IsAdmissibleFrame(frame, identity, previous))
                return;
            if (frame is not null)
            {
                lock (_gate)
                {
                    if (_submissionCapture is null
                        || !_submissionCapture.Matches(frame.Generation, frame.SubmissionRevision)
                        || !IsSubmissionCaptureCurrentForTesting(_submissionCapture, _configured))
                        return;
                    candidate = new WpfFrameCandidate(frame, _submissionCapture);
                    if (!IsCandidateCurrentForTesting(candidate, _submissionCapture, _configured))
                        return;
                }
                CandidateMutationForTesting?.Invoke(candidate);
            }
            if (!BuildAccepted(snapshot, identity, previous, candidate, mapIdentitySame, forceFrame, out var accepted) || accepted is null)
                return;
            WpfAcceptedPresentation? retired;
            lock (_gate)
            {
                if (_disposed || _snapshot?.Revision != snapshot.Revision
                    || candidate is not null
                        && !IsCandidateCurrentForTesting(candidate, _submissionCapture, _configured))
                {
                    accepted.BaseMap.Dispose();
                    accepted.Presentation.Dispose();
                    return;
                }
                retired = _accepted;
                _accepted = accepted;
                _baseBuffer = accepted.BaseMap;
                _presentationBuffer = accepted.Presentation;
            }
            if (retired is not null)
            {
                retired.BaseMap.Dispose();
                retired.Presentation.Dispose();
            }
            _control?.CommitPresentationForTesting(accepted);
        }
        finally
        {
            frame?.Dispose();
        }
    }

    private void CaptureConfiguredState(
        MapContent content,
        MapSnapshot snapshot,
        IReadOnlyList<string> visibleSourceIds,
        IReadOnlyList<Guid> bindingIds)
    {
        var state = new WpfConfiguredSessionState(
            content,
            _session.Generation,
            _session.SubmissionRevision,
            visibleSourceIds,
            bindingIds,
            snapshot.Camera,
            snapshot.Viewport);
        lock (_gate)
        {
            _configured = state;
            _submissionCapture = _sessionRunning
                ? new WpfConfiguredSubmissionCapture(state)
                : null;
        }
    }

    private static bool SequenceEqual<T>(IReadOnlyList<T> left, IReadOnlyList<T> right)
    {
        if (left.Count != right.Count) return false;
        for (var index = 0; index < left.Count; index++)
        {
            if (!EqualityComparer<T>.Default.Equals(left[index], right[index])) return false;
        }
        return true;
    }

    private bool BuildAccepted(
        MapSnapshot snapshot,
        WpfMapRenderIdentity identity,
        WpfAcceptedPresentation? previous,
        WpfFrameCandidate? candidate,
        bool mapIdentitySame,
        bool forceFrame,
        out WpfAcceptedPresentation? accepted)
    {
        accepted = null;
        var baseBuffer = _bufferFactory()
            ?? throw new InvalidOperationException("The WPF buffer factory returned null.");
        var baseOk = mapIdentitySame && !forceFrame && previous is not null
            ? previous.BaseMap.CopyAcceptedTo(baseBuffer)
            : candidate is not null
                && baseBuffer.Render(
                    new SizeD(snapshot.Viewport.Width, snapshot.Viewport.Height),
                    snapshot.Viewport.DeviceScale,
                    surface => candidate.Frame.Render(surface),
                    out _);
        if (!baseOk)
        {
            baseBuffer.Dispose();
            return false;
        }

        var presentation = _bufferFactory()
            ?? throw new InvalidOperationException("The WPF buffer factory returned null.");
        if (!baseBuffer.CopyAcceptedTo(presentation))
        {
            baseBuffer.Dispose();
            presentation.Dispose();
            return false;
        }

        var overlayOk = presentation.RenderAccepted(
            new SizeD(snapshot.Viewport.Width, snapshot.Viewport.Height),
            snapshot.Viewport.DeviceScale,
            surface => SkiaOverlayRenderer.Render(surface, ToViewport(snapshot), snapshot));
        if (!overlayOk)
        {
            baseBuffer.Dispose();
            presentation.Dispose();
            return false;
        }

        WpfAttributionLayout attributionLayout;
        try
        {
            var layoutFactory = AttributionLayoutFactoryForTesting;
            attributionLayout = layoutFactory is null
                ? WpfAttributionPresentation.CreateLayout(
                    snapshot.Attribution,
                    new Size(snapshot.Viewport.Width, snapshot.Viewport.Height))
                : layoutFactory(
                    snapshot.Attribution,
                    new Size(snapshot.Viewport.Width, snapshot.Viewport.Height));
        }
        catch
        {
            baseBuffer.Dispose();
            presentation.Dispose();
            return false;
        }

        accepted = new WpfAcceptedPresentation(
            baseBuffer,
            presentation,
            identity,
            snapshot,
            attributionLayout,
            candidate?.Frame.InvalidationSequence ?? previous?.InvalidationSequence ?? _session.InvalidationSequence,
            candidate?.Frame.IsComplete ?? previous?.IsComplete ?? true);
        return true;
    }

    private static bool IsAdmissibleFrame(
        MultiSourceMapFrame frame,
        WpfMapRenderIdentity identity,
        WpfAcceptedPresentation? previous)
    {
        return IsFrameProgressionAdmissibleForTesting(
            frame.Generation,
            frame.SubmissionRevision,
            frame.InvalidationSequence,
            frame.IsComplete,
            identity.Generation,
            identity.SubmissionRevision,
            previous is not null && previous.Identity.Equals(identity),
            previous?.InvalidationSequence ?? long.MinValue,
            previous?.IsComplete ?? false);
    }

    internal static bool IsFrameProgressionAdmissibleForTesting(
        long frameGeneration,
        long frameSubmissionRevision,
        long frameInvalidationSequence,
        bool frameComplete,
        long identityGeneration,
        long identitySubmissionRevision,
        bool sameMapIdentity,
        long previousInvalidationSequence,
        bool previousComplete)
    {
        if (frameGeneration != identityGeneration || frameSubmissionRevision != identitySubmissionRevision)
            return false;
        if (sameMapIdentity)
        {
            if (frameInvalidationSequence <= previousInvalidationSequence)
                return false;
            if (previousComplete && !frameComplete)
                return false;
        }
        return true;
    }

    private void OnFrameInvalidated(object? sender, MultiSourceFrameInvalidatedEventArgs args)
    {
        _ = sender;
        _dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            MapSnapshot? snapshot;
            lock (_gate)
            {
                if (_disposed || _stopped || _snapshot is null) return;
                snapshot = _snapshot;
            }
            try
            {
                ApplyOnUi(snapshot, CancellationToken.None, forceFrame: true);
                var sequence = _session.InvalidationSequence;
                if (sequence >= 0)
                    InvokeSafely(FrameInvalidated, new ControlFrameInvalidatedEventArgs(
                        snapshot.Revision, checked((ulong)sequence)));
            }
            catch (Exception exception) { RecordFault(exception); }
        }));
    }

    private bool TryAllocateInput(MapViewport? viewport, out ulong sequence)
    {
        sequence = 0;
        lock (_gate)
        {
            if (_disposed || _unavailable || _stopped || !_attached || _inputExhausted) return false;
            if (viewport is { } viewportValue
                && _lastViewportInput is { } lastViewport
                && viewportValue == lastViewport)
                return false;
            if (_inputSequence == ulong.MaxValue)
            {
                _inputExhausted = true;
                _fault ??= new OverflowException("The WPF input sequence is exhausted.");
                return false;
            }
            sequence = ++_inputSequence;
            if (viewport is { } acceptedViewport)
                _lastViewportInput = acceptedViewport;
        }
        return true;
    }

    private bool EmitInput(MapCamera? camera, MapViewport? viewport)
    {
        if (!TryAllocateInput(viewport, out var sequence)) return false;
        try
        {
            if (camera is { } cameraValue)
                InvokeSafely(CameraRequested, new MapCameraRequestedEventArgs(cameraValue, sequence));
            else
                InvokeSafely(ViewportRequested, new MapViewportRequestedEventArgs(viewport!.Value, sequence));
            return true;
        }
        catch (Exception exception)
        {
            RecordFault(exception);
            return false;
        }
    }

    private void InvokeSafely<T>(EventHandler<T>? handlers, T args) where T : EventArgs
    {
        if (handlers is null) return;
        foreach (EventHandler<T> handler in handlers.GetInvocationList())
        {
            try { handler(this, args); }
            catch (Exception exception) { RecordFault(exception); }
        }
    }

    private void RecordFault(Exception exception)
    {
        lock (_gate) _fault ??= exception;
    }

    private Task DispatchAsync(Action action, bool allowUnavailable = false)
    {
        if (_dispatcher.CheckAccess())
        {
            if (!allowUnavailable)
            {
                lock (_gate)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(WpfMapPresentationAdapter));
                    if (_unavailable) throw new InvalidOperationException("The WPF adapter is unavailable.");
                }
            }
            action();
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            try
            {
                if (!allowUnavailable)
                {
                    lock (_gate)
                    {
                        if (_disposed) throw new ObjectDisposedException(nameof(WpfMapPresentationAdapter));
                        if (_unavailable) throw new InvalidOperationException("The WPF adapter is unavailable.");
                    }
                }
                action();
                completion.TrySetResult();
            }
            catch (Exception exception) { completion.TrySetException(exception); }
        }));
        return completion.Task;
    }

    private static ViewportSnapshot ToViewport(MapSnapshot snapshot) => new(
        new CameraState(
            WebMercator.Project(snapshot.Camera.Center),
            snapshot.Camera.Zoom,
            0,
            Insets.Zero),
        new ViewportMetrics(
            new SizeD(snapshot.Viewport.Width, snapshot.Viewport.Height),
            snapshot.Viewport.DeviceScale));

    private static ViewportSnapshot DefaultViewport() => new(
        new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(0, 0), 1));

    private static void SetSessionContent(MultiSourceMapSession session, MapContent content)
    {
        var bindings = content.Sources
            .Select(static source => MultiSourceBranchBinding.Create(
                source.ResourceKey.BindingId,
                source.StyleSourceId,
                source.Source))
            .ToArray();
        session.SetContent(content.Style.Style, content.RuntimeBinding, bindings);
    }
}
