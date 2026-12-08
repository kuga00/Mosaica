using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia;

/// <summary>
/// UI-framework-independent owner of Skia tile generations and frame leases.
/// Caller-owned source, style, binding, renderer, and viewport inputs are
/// never disposed by this type.
/// </summary>
internal sealed class MapSession : IAsyncDisposable, IMapSessionDiagnosticsBridge
{
    private readonly object _gate = new();
    private readonly SkiaTileRenderer _renderer;
    private TileLoadCoordinatorOptions? _coordinatorOptions;
    private readonly TimeProvider _timeProvider;
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<Task> _shutdowns = [];
    private Exception? _firstShutdownFault;
    private readonly CancellationTokenSource _monitorLifetime = new();
    private readonly SemaphoreSlim _monitorSignal = new(0, 1);
    private readonly Task _monitorPump;

    private ViewportSnapshot _viewport;
    private IMvtTileSource? _source;
    private CompiledStyle? _style;
    private StyleRuntimeBinding? _runtimeBinding;
    private RuntimeOwner? _runtimeOwner;
    private TileLoadCoordinator<SkiaPreparedTile>? _coordinator;
    private TileSnapshotHandle<SkiaPreparedTile>? _currentHandle;
    private SuccessfulSubmissionCorrelation? _successfulSubmissionCorrelation;
    private IReadOnlyList<TilePlacement> _targetPlacements = Array.Empty<TilePlacement>();
    private IReadOnlyList<TilePlacement> _stablePlacements = Array.Empty<TilePlacement>();
    private IReadOnlyList<TilePlacement> _submittedPlacements = Array.Empty<TilePlacement>();
    private IReadOnlyList<MapPresentationPlacement> _drawablePlacements =
        Array.Empty<MapPresentationPlacement>();
    private MonitorCapture? _monitorCapture;
    private CancellationTokenSource? _monitorTargetCancellation;
    private long _monitorVersion;
    private int _readyMonitorCancellationCount;
    private int _readyMonitorCancellationDisposeCount;
    private int _monitorLifetimeDisposeCount;
    private int _monitorSignalDisposeCount;
    private long _tryAcquireFrameCount;
    private Action? _readyMonitorBeforeCaptureForTesting;
    private Action? _readyMonitorBeforePromotionForTesting;
    private Action? _shutdownContinuationBeforeGateForTesting;
    private Action? _monitorPumpBeforeExitForTesting;
    private Func<Exception?>? _submissionFailureForTesting;
    private bool _running;
    private bool _disposed;
    private LinePhasePresentationToken? _currentLinePhaseToken;
    private readonly List<LinePhasePresentationToken> _retainedLinePhaseTokens = [];
    private ulong _nextLinePhaseTokenIdentity;
    private long _suppressedLinePhasePromotionRevision;
    private ulong _suppressedLinePhasePromotionInputDigest;
    private ulong _linePhaseReadmissionTicketCounter;
    private ulong _activeLinePhaseReadmissionTicket;
    private bool _linePhaseReadmissionScheduled;
    private Func<Action, bool>? _linePhaseReadmissionQueueForTesting;
    private Action? _beforeLinePhaseReadmissionForTesting;
    private Action? _linePhaseReadmissionInvalidationQueuedForTesting;
    private PointLabelCandidatePlannerTestHooks? _lineCandidateHooksForTesting;
    private long _preparedAcquireCountForTesting;
    private long _generation;
    private long _submissionRevision;
    private long _presentationRevision;
    private Func<StyleRuntimeBinding, Action, object>? _runtimeFactory;
    private Action<IReadOnlyList<MapSessionFrameObservation>>? _frameObserver;

    public MapSession(ViewportSnapshot viewport)
        : this(viewport, renderer: null)
    {
    }

    public MapSession(ViewportSnapshot viewport, SkiaTileRenderer? renderer)
        : this(viewport, renderer, coordinatorOptions: null, timeProvider: null)
    {
    }

    internal MapSession(
        ViewportSnapshot viewport,
        SkiaTileRenderer? renderer,
        TileLoadCoordinatorOptions? coordinatorOptions,
        TimeProvider? timeProvider)
    {
        _viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        _renderer = renderer ?? new SkiaTileRenderer();
        _coordinatorOptions = coordinatorOptions;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _monitorPump = Task.Run(MonitorPumpAsync);
    }

    public ViewportSnapshot Viewport { get { lock (_gate) return _viewport; } }
    public IMvtTileSource? Source { get { lock (_gate) return _source; } }
    public CompiledStyle? Style { get { lock (_gate) return _style; } }
    public StyleRuntimeBinding? RuntimeBinding { get { lock (_gate) return _runtimeBinding; } }
    public bool IsRunning { get { lock (_gate) return _running && !_disposed; } }
    public long Generation { get { lock (_gate) return _generation; } }
    public long SubmissionRevision { get { lock (_gate) return _submissionRevision; } }
    public SkiaTileRenderer Renderer => _renderer;

    internal TileSnapshotHandle<SkiaPreparedTile>? CurrentHandleForTesting
    {
        get { lock (_gate) return _currentHandle; }
    }

    internal IReadOnlyList<TilePlacement> PlacementsForTesting
    {
        get { lock (_gate) return _drawablePlacements.Select(static item => item.Placement).ToArray(); }
    }

    internal IReadOnlyList<TilePlacement> TargetPlacementsForTesting
    {
        get { lock (_gate) return _targetPlacements.ToArray(); }
    }

    internal IReadOnlyList<TilePlacement> StablePlacementsForTesting
    {
        get { lock (_gate) return _stablePlacements.ToArray(); }
    }

    internal IReadOnlyList<TilePlacement> SubmittedPlacementsForTesting
    {
        get { lock (_gate) return _submittedPlacements.ToArray(); }
    }

    internal long PresentationRevisionForTesting
    {
        get { lock (_gate) return _presentationRevision; }
    }

    internal int MonitorPumpCountForTesting => 1;

    internal SymbolPreparationRuntime? RuntimeForTesting
    {
        get { lock (_gate) return _runtimeOwner?.Runtime; }
    }

    internal int ActiveTargetCancellationCountForTesting
    {
        get { lock (_gate) return _monitorTargetCancellation is null ? 0 : 1; }
    }

    internal int ReadyMonitorCancellationCountForTesting =>
        Volatile.Read(ref _readyMonitorCancellationCount);

    internal int ReadyMonitorCancellationDisposeCountForTesting =>
        Volatile.Read(ref _readyMonitorCancellationDisposeCount);

    internal int MonitorLifetimeDisposeCountForTesting =>
        Volatile.Read(ref _monitorLifetimeDisposeCount);

    internal int MonitorSignalDisposeCountForTesting =>
        Volatile.Read(ref _monitorSignalDisposeCount);

    internal bool MonitorLifetimeDisposedForTesting
    {
        get
        {
            try { _ = _monitorLifetime.Token; return false; }
            catch (ObjectDisposedException) { return true; }
        }
    }

    internal bool MonitorSignalDisposedForTesting
    {
        get
        {
            try { _ = _monitorSignal.AvailableWaitHandle; return false; }
            catch (ObjectDisposedException) { return true; }
        }
    }

    internal long TryAcquireFrameCountForTesting =>
        Interlocked.Read(ref _tryAcquireFrameCount);

    internal Func<Exception?>? SubmissionFailureForTesting
    {
        get { lock (_gate) return _submissionFailureForTesting; }
        set { lock (_gate) _submissionFailureForTesting = value; }
    }

    internal LinePhasePresentationToken? CurrentLinePhaseTokenForTesting
    {
        get { lock (_gate) return _currentLinePhaseToken; }
    }

    internal int RetainedLinePhaseTokenCountForTesting
    {
        get { lock (_gate) return _retainedLinePhaseTokens.Count; }
    }

    internal long SuppressedLinePhasePromotionRevisionForTesting
    {
        get { lock (_gate) return _suppressedLinePhasePromotionRevision; }
    }

    internal ulong LinePhaseReadmissionTicketCounterForTesting
    {
        get { lock (_gate) return _linePhaseReadmissionTicketCounter; }
    }

    internal ulong ActiveLinePhaseReadmissionTicketForTesting
    {
        get { lock (_gate) return _activeLinePhaseReadmissionTicket; }
    }

    internal bool LinePhaseReadmissionScheduledForTesting
    {
        get { lock (_gate) return _linePhaseReadmissionScheduled; }
    }

    internal long PreparedAcquireCountForTesting => Volatile.Read(ref _preparedAcquireCountForTesting);

    internal Func<Action, bool>? LinePhaseReadmissionQueueForTesting
    {
        get { lock (_gate) return _linePhaseReadmissionQueueForTesting; }
        set { lock (_gate) _linePhaseReadmissionQueueForTesting = value; }
    }

    internal Action? BeforeLinePhaseReadmissionForTesting
    {
        get { lock (_gate) return _beforeLinePhaseReadmissionForTesting; }
        set { lock (_gate) _beforeLinePhaseReadmissionForTesting = value; }
    }

    internal Action? LinePhaseReadmissionInvalidationQueuedForTesting
    {
        get { lock (_gate) return _linePhaseReadmissionInvalidationQueuedForTesting; }
        set { lock (_gate) _linePhaseReadmissionInvalidationQueuedForTesting = value; }
    }

    internal PointLabelCandidatePlannerTestHooks? LineCandidateHooksForTesting
    {
        get { lock (_gate) return _lineCandidateHooksForTesting; }
        set { lock (_gate) _lineCandidateHooksForTesting = value; }
    }

    internal void PromoteLinePhaseTokenForTesting(long presentationRevision)
    {
        lock (_gate)
        {
            if (_disposed || !_running || _runtimeOwner is null)
            {
                throw new InvalidOperationException("The session is not active.");
            }

            ReplaceLinePhaseTokenLocked(_generation, presentationRevision, unchecked((ulong)presentationRevision));
        }
    }

    internal void SetLinePhaseReadmissionTicketCounterForTesting(ulong value)
    {
        if (value == ulong.MaxValue) throw new ArgumentOutOfRangeException(nameof(value));
        lock (_gate)
        {
            if (_linePhaseReadmissionScheduled)
            {
                throw new InvalidOperationException("A readmission ticket is active.");
            }

            _linePhaseReadmissionTicketCounter = value;
        }
    }

    internal int RawShutdownTaskCountForTesting
    {
        get { lock (_gate) return _shutdowns.Count; }
    }

    internal int MonitorCaptureRetentionCountForTesting
    {
        get { lock (_gate) return _monitorCapture is null ? 0 : 1; }
    }

    internal Action? ReadyMonitorBeforeCaptureForTesting
    {
        get
        {
            lock (_gate) return _readyMonitorBeforeCaptureForTesting;
        }
        set
        {
            lock (_gate) _readyMonitorBeforeCaptureForTesting = value;
        }
    }

    internal Action? ReadyMonitorBeforePromotionForTesting
    {
        get { lock (_gate) return _readyMonitorBeforePromotionForTesting; }
        set { lock (_gate) _readyMonitorBeforePromotionForTesting = value; }
    }

    internal Action? ShutdownContinuationBeforeGateForTesting
    {
        get { lock (_gate) return _shutdownContinuationBeforeGateForTesting; }
        set { lock (_gate) _shutdownContinuationBeforeGateForTesting = value; }
    }

    internal Action? MonitorPumpBeforeExitForTesting
    {
        get { lock (_gate) return _monitorPumpBeforeExitForTesting; }
        set { lock (_gate) _monitorPumpBeforeExitForTesting = value; }
    }

    internal void TrackShutdownForTesting(Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_gate) TrackShutdownLocked(task);
    }

    MapSessionPresentationSnapshot IMapSessionDiagnosticsBridge.PresentationSnapshot
    {
        get
        {
            lock (_gate)
            {
                return CapturePresentationLocked();
            }
        }
    }

    object? IMapSessionDiagnosticsBridge.CurrentHandleObject
    {
        get { lock (_gate) return _currentHandle; }
    }

    object? IMapSessionDiagnosticsBridge.CoordinatorObject
    {
        get { lock (_gate) return _coordinator; }
    }

    object? IMapSessionDiagnosticsBridge.RuntimeObject
    {
        get { lock (_gate) return _runtimeOwner?.Runtime; }
    }

    IReadOnlyList<TilePlacement> IMapSessionDiagnosticsBridge.Placements
    {
        get { lock (_gate) return _drawablePlacements.Select(static item => item.Placement).ToArray(); }
    }

    bool IMapSessionDiagnosticsBridge.IsRunning => IsRunning;
    bool IMapSessionDiagnosticsBridge.IsDisposed
    {
        get { lock (_gate) return _disposed; }
    }
    long IMapSessionDiagnosticsBridge.Generation => Generation;
    long IMapSessionDiagnosticsBridge.SubmissionRevision => SubmissionRevision;

    IReadOnlyList<Task> IMapSessionDiagnosticsBridge.ShutdownTasks
    {
        get
        {
            lock (_gate)
            {
                _shutdowns.RemoveWhere(static task => task.IsCompleted);
                return _shutdowns.ToArray();
            }
        }
    }

    void IMapSessionDiagnosticsBridge.SetCoordinatorOptions(
        TileLoadCoordinatorOptions? options)
    {
        lock (_gate)
        {
            if (_coordinator is not null)
            {
                throw new InvalidOperationException("Coordinator options are already in use.");
            }

            _coordinatorOptions = options;
        }
    }

    void IMapSessionDiagnosticsBridge.SetRuntimeFactory(
        Func<StyleRuntimeBinding, Action, object>? factory)
    {
        lock (_gate)
        {
            _runtimeFactory = factory;
        }
    }

    void IMapSessionDiagnosticsBridge.SetFrameObserver(
        Action<IReadOnlyList<MapSessionFrameObservation>>? observer)
    {
        lock (_gate)
        {
            _frameObserver = observer;
        }
    }

    public event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated;

    public void Start()
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (_running) return;
            var nextGeneration = CheckedNext(_generation);
            var nextRevision = _source is not null && _style is not null
                ? CheckedNext(_submissionRevision)
                : (long?)null;

            _generation = nextGeneration;
            _running = true;
            SubmitCoverageLocked(nextRevision);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (!_running) return;
            _running = false;
            _currentHandle = null;
            _successfulSubmissionCorrelation = null;
            ClearPresentationLocked();
            CancelMonitorCaptureLocked();
            StopCoordinatorLocked();
            RetireRuntimeOwnerLocked();
        }
    }

    public void SetSource(IMvtTileSource? source)
    {
        SetSourceCore(source, refresh: true);
    }

    void IMapSessionDiagnosticsBridge.SetSource(IMvtTileSource? source, bool refresh)
    {
        SetSourceCore(source, refresh);
    }

    private void SetSourceCore(IMvtTileSource? source, bool refresh)
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (ReferenceEquals(_source, source)) return;
            var nextGeneration = CheckedNext(_generation);
            var nextRevision = _running && refresh && source is not null && _style is not null
                ? CheckedNext(_submissionRevision)
                : (long?)null;

            _generation = nextGeneration;
            _source = source;
            _currentHandle = null;
            _successfulSubmissionCorrelation = null;
            ClearPresentationLocked();
            CancelMonitorCaptureLocked();
            StopCoordinatorLocked();
            RetireRuntimeOwnerLocked();
            if (_running && refresh) SubmitCoverageLocked(nextRevision);
        }
    }

    public void SetStyle(CompiledStyle? style)
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            var detachBinding = _runtimeBinding is not null
                && !ReferenceEquals(_runtimeBinding.Context.Style, style);
            if (!detachBinding && ReferenceEquals(_style, style)) return;

            var nextGeneration = CheckedNext(_generation);
            var nextRevision = _running && _source is not null && style is not null
                ? CheckedNext(_submissionRevision)
                : (long?)null;

            _generation = nextGeneration;
            if (detachBinding) _runtimeBinding = null;
            _style = style;
            _currentHandle = null;
            _successfulSubmissionCorrelation = null;
            ClearPresentationLocked();
            CancelMonitorCaptureLocked();
            StopCoordinatorLocked();
            RetireRuntimeOwnerLocked();
            if (_running) SubmitCoverageLocked(nextRevision);
        }
    }

    public void SetRuntimeBinding(StyleRuntimeBinding? binding)
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (ReferenceEquals(_runtimeBinding, binding)) return;
            var nextGeneration = CheckedNext(_generation);
            var boundStyle = binding?.Context.Style ?? _style;
            var nextRevision = _running && _source is not null && boundStyle is not null
                ? CheckedNext(_submissionRevision)
                : (long?)null;

            _generation = nextGeneration;
            _runtimeBinding = binding;
            if (binding is not null)
            {
                _style = binding.Context.Style;
            }
            _currentHandle = null;
            _successfulSubmissionCorrelation = null;
            ClearPresentationLocked();
            CancelMonitorCaptureLocked();
            StopCoordinatorLocked();
            RetireRuntimeOwnerLocked();
            if (binding is not null)
            {
                // Keep the bound runtime available even before a source is
                // attached.  The session still owns it; coverage submission
                // merely decides when the coordinator/preparer begins work.
                EnsureRuntimeOwnerLocked();
            }
            if (_running) SubmitCoverageLocked(nextRevision);
        }
    }

    public void SetCamera(CameraState camera) => SetCameraCore(camera, refreshCoverage: true);

    void IMapSessionDiagnosticsBridge.SetCamera(CameraState camera, bool refreshCoverage) =>
        SetCameraCore(camera, refreshCoverage);

    private void SetCameraCore(CameraState camera, bool refreshCoverage)
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (_viewport.Camera == camera) return;
            var nextRevision = refreshCoverage && HasCoverageInputsLocked()
                ? CheckedNext(_submissionRevision)
                : (long?)null;
            _viewport = new ViewportSnapshot(camera, _viewport.Metrics);
            if (_running && refreshCoverage) SubmitCoverageLocked(nextRevision);
        }
    }

    internal bool SetCameraWithCorrelation(CameraState camera, R0SubmissionCorrelation correlation)
    {
        R0SubmissionCapture? submitted = null;
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (_viewport.Camera == camera) return false;

            var nextRevision = HasCoverageInputsLocked()
                ? CheckedNext(_submissionRevision)
                : (long?)null;
            _viewport = new ViewportSnapshot(camera, _viewport.Metrics);
            if (_running)
                submitted = SubmitCoverageLocked(nextRevision, correlation);
        }

        if (submitted is { } capture)
            capture.TryWriteSessionSubmitted();
        return submitted.HasValue;
    }

    public void SetViewportMetrics(ViewportMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (_viewport.Metrics == metrics) return;
            var logicalChanged = !_viewport.Metrics.LogicalSize.Equals(metrics.LogicalSize);
            var deviceScaleChanged = _viewport.Metrics.DeviceScale != metrics.DeviceScale;
            var nextRevision = _running && (logicalChanged || deviceScaleChanged)
                && _source is not null && _style is not null
                ? CheckedNext(_submissionRevision)
                : (long?)null;
            _viewport = _viewport.WithMetrics(metrics);
            if (_running && (logicalChanged || deviceScaleChanged))
            {
                SubmitCoverageLocked(nextRevision);
            }
        }
    }

    public void Refresh()
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            var nextRevision = HasCoverageInputsLocked()
                ? CheckedNext(_submissionRevision)
                : (long?)null;
            if (_running) SubmitCoverageLocked(nextRevision);
        }
    }

    internal bool RefreshWithCorrelation(R0SubmissionCorrelation correlation)
    {
        R0SubmissionCapture? submitted = null;
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (_running)
            {
                var nextRevision = HasCoverageInputsLocked()
                    ? CheckedNext(_submissionRevision)
                    : (long?)null;
                submitted = SubmitCoverageLocked(nextRevision, correlation);
            }
        }

        if (submitted is { } capture)
            capture.TryWriteSessionSubmitted();
        return submitted.HasValue;
    }

    /// <summary>Returns a fully resolved frame without waiting for tile work.</summary>
    public MapFrame? TryAcquireFrame()
    {
        Interlocked.Increment(ref _tryAcquireFrameCount);
        BuildCapture? capture;
        R0SubmissionCapture? mismatchedCorrelation = null;
        lock (_gate)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(MapSession));
            }

            var backgrounds = _style?.EvaluateBackgrounds(_viewport.Camera.Zoom) ?? [];
            if (!_running || _style is null || backgrounds.Length == 0
                && (_source is null || _coordinator is null || _currentHandle is null || _drawablePlacements.Count == 0))
            {
                return null;
            }

            if (_currentLinePhaseToken is null
                && _suppressedLinePhasePromotionRevision != 0
                && _linePhaseReadmissionTicketCounter == ulong.MaxValue)
            {
                _ = TryAdmitLinePhaseTokenLocked();
            }

            FrameBuildPermit? permit = null;
            if (_runtimeOwner is not null
                && !_runtimeOwner.Runtime.TryAcquireFrameBuildPermit(out permit))
            {
                return null;
            }

            // Phase identity is a rendering contract and must not disappear
            // when the optional diagnostic collector/lease is absent.
            var hostingFrame = _runtimeOwner is not null || _successfulSubmissionCorrelation is not null
                ? HostingFrameId.Create(
                    _generation,
                    _submissionRevision,
                    _presentationRevision,
                    _viewport)
                : (HostingFrameId?)null;
            var presentationScope = hostingFrame is { } admittedFrame
                ? _runtimeOwner?.Runtime.LabelPathCollector?.BeginPresentation(admittedFrame)
                : null;
            var presentationCapability = presentationScope is not null
                ? new LabelPathPresentationTerminalCapability(
                    presentationScope,
                    _runtimeOwner?.Runtime.LabelPathCollector)
                : null;
            var presentationLease = presentationScope?.Lease;
            R0SubmissionCapture? requestCorrelation = null;
            if (_successfulSubmissionCorrelation is { } submitted)
            {
                var matches = ReferenceEquals(submitted.Handle, _currentHandle)
                    && submitted.Generation == _generation
                    && submitted.SubmissionRevision == _submissionRevision
                    && Equals(submitted.Viewport, _viewport);
                if (matches && hostingFrame is not null)
                {
                    requestCorrelation = submitted.EventCapture;
                }
                else
                {
                    mismatchedCorrelation = submitted.EventCapture;
                    _successfulSubmissionCorrelation = null;
                }
            }

            capture = new BuildCapture(
                _generation,
                _submissionRevision,
                hostingFrame,
                presentationCapability,
                presentationLease,
                _viewport,
                _targetPlacements.ToArray(),
                _drawablePlacements.ToArray(),
                _currentHandle,
                _coordinator,
                _runtimeOwner,
                permit,
                _currentLinePhaseToken,
                requestCorrelation,
                _style,
                backgrounds,
                _source?.Descriptor.Pyramid.MaxZoom);
        }

        if (mismatchedCorrelation is { } mismatch)
            R0InternalEvent.RecordRequestCorrelationLossNoThrow(mismatch.EventQueue);

        LineRepeatPhaseBuildContext? linePhaseContext = null;
        var leases = new Dictionary<TileId, PreparedTileLease<SkiaPreparedTile>>();
        var items = new List<MapFrame.FrameItem>();
        var observations = new List<MapSessionFrameObservation>();
        ResolvedLabelFramePlan<SkiaPreparedTile>? labelPlan = null;
        MapPresentationOrigin[] labelOrigins = [];
        try
        {
            if (capture.RuntimeOwner is not null
                && capture.Permit is not null
                && capture.LinePhaseToken is { } capturedLinePhaseToken)
            {
                if (!capturedLinePhaseToken.TryAcquireBuildAttempt(
                        out var capturedLineBuildOwner,
                        out var capturedBuildAttemptSequence)
                    || capturedLineBuildOwner is null)
                {
                    capture.PresentationCapability?.Abort(
                        LabelPresentationTerminalReason.FrameUnavailable);
                    return null;
                }

                linePhaseContext = new LineRepeatPhaseBuildContext(
                    capturedLinePhaseToken,
                    capturedLineBuildOwner,
                    capturedBuildAttemptSequence,
                    capture.RuntimeOwner.Runtime.LineLabelPrerequisiteRevision);
            }

            foreach (var group in capture.DrawablePlacements.GroupBy(static placement => placement.Placement.Tile))
            {
                Interlocked.Increment(ref _preparedAcquireCountForTesting);
                var acquired = capture.Handle!.TryAcquire(group.Key);
                foreach (var placement in group)
                {
                    if (placement.Origin == MapPresentationOrigin.Target)
                    {
                        observations.Add(new MapSessionFrameObservation(
                            placement.Placement,
                            acquired.Outcome,
                            acquired.IsReady && acquired.Lease is not null));
                    }
                }
                if (!acquired.IsReady || acquired.Lease is null) continue;
                leases.Add(group.Key, acquired.Lease);
                foreach (var placement in group)
                {
                    items.Add(new MapFrame.FrameItem(
                        placement.Placement,
                        acquired.Lease,
                        placement.Origin));
                }
            }

            if (items.Count == 0 && capture.Backgrounds.Length == 0)
            {
                foreach (var lease in leases.Values.Reverse()) lease.Dispose();
                leases.Clear();
                capture.PresentationCapability?.Abort(
                    LabelPresentationTerminalReason.FrameUnavailable);
                NotifyFrameObserver(observations);
                return null;
            }

            if (capture.RuntimeOwner is not null && capture.Permit is not null)
            {
                var labelItems = items
                    .OrderByDescending(static item => item.Origin)
                    .Select(item => new LabelFrameItem<SkiaPreparedTile>(
                        item.Placement,
                        item.Lease,
                        item.Origin,
                        capture.SourceMaxZoom))
                    .ToArray();
                labelOrigins = items
                    .OrderByDescending(static item => item.Origin)
                    .Select(static item => item.Origin)
                    .ToArray();
                using var phaseScope = linePhaseContext is null
                    ? null
                    : capture.RuntimeOwner.Runtime.EnterLineRepeatPhaseBuildContext(linePhaseContext);
                try
                {
                    labelPlan = capture.RuntimeOwner.Pass.Planner.PrepareFrame(
                        labelItems,
                        capture.Viewport,
                        capture.PresentationLease,
                        capture.Permit,
                        CancellationToken.None);
                }
                finally
                {
                    linePhaseContext?.ReleaseUnconsumed();
                }

                if (capture.LinePhaseToken is { } completedLinePhaseToken
                    && capture.HostingFrame is { } completedHostingFrame
                    && labelPlan.LinePhaseAttempt == LinePhaseAttemptResult.NoDescriptors)
                {
                    CommitEmptyLinePhase(new EmptyLinePhaseCommit(
                        capture.RuntimeOwner.Runtime,
                        completedHostingFrame,
                        completedLinePhaseToken.PromotionInputDigest));
                }

            }

            MapFrame frame;
            try
            {
                frame = new MapFrame(
                    capture.Generation,
                    capture.SubmissionRevision,
                    capture.Viewport,
                    _renderer,
                    items.OrderBy(static item => item.Origin).ToArray(),
                    leases.Values.ToArray(),
                    labelPlan,
                    labelPlan is null ? null : capture.Viewport,
                    labelOrigins,
                    capture.HostingFrame,
                    capture.RuntimeOwner?.Runtime.LabelPathCollector,
                    capture.PresentationLease,
                    presentationScope: null,
                    requestCorrelation: capture.RequestCorrelation,
                    backgrounds: capture.Backgrounds);
            }
            catch
            {
                capture.PresentationCapability?.Abort(
                    LabelPresentationTerminalReason.ConstructorFailure);
                throw;
            }
            // Ownership has moved to the frame. All later failure paths must
            // dispose that frame, never the same plan/leases a second time.
            leases.Clear();
            labelPlan = null;
            try
            {
                if (capture.PresentationCapability is not null)
                    frame.AdoptPresentationLifetime(capture.PresentationCapability);
                bool current;
                lock (_gate) current = !_disposed && _running && _generation == capture.Generation
                    && _submissionRevision == capture.SubmissionRevision && ReferenceEquals(_style, capture.Style)
                    && Equals(_viewport, capture.Viewport);
                if (!current) { frame.Dispose(); return null; }
            }
            catch { frame.Dispose(); throw; }
            NotifyFrameObserver(observations);
            if (capture.RequestCorrelation is { } requestCorrelation
                && capture.HostingFrame is { } acquiredHostingFrame)
            {
                requestCorrelation.TryWriteFrameAcquired(
                    acquiredHostingFrame.PresentationRevision,
                    acquiredHostingFrame);
            }
            return frame;
        }
        catch (ObjectDisposedException)
        {
            labelPlan?.Dispose();
            foreach (var lease in leases.Values.Reverse()) lease.Dispose();
            capture.PresentationCapability?.Abort(
                LabelPresentationTerminalReason.FrameBuildAborted);
            return null;
        }
        catch
        {
            labelPlan?.Dispose();
            foreach (var lease in leases.Values.Reverse()) lease.Dispose();
            capture.PresentationCapability?.Abort(
                LabelPresentationTerminalReason.FrameBuildAborted);
            throw;
        }
        finally
        {
            linePhaseContext?.ReleaseUnconsumed();
            capture.Permit?.Dispose();
        }
    }

    private void NotifyFrameObserver(IReadOnlyList<MapSessionFrameObservation> observations)
    {
        Action<IReadOnlyList<MapSessionFrameObservation>>? observer;
        lock (_gate)
        {
            observer = _frameObserver;
        }

        if (observer is null || observations.Count == 0)
        {
            return;
        }

        try
        {
            observer(observations);
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            // Diagnostics are advisory and must never change frame ownership.
        }
    }

    public ValueTask DisposeAsync()
    {
        var first = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return new ValueTask(_disposeCompletion.Task);
            }

            _disposed = true;
            _running = false;
            _linePhaseReadmissionScheduled = false;
            _activeLinePhaseReadmissionTicket = 0;
            _suppressedLinePhasePromotionRevision = 0;
            _suppressedLinePhasePromotionInputDigest = 0;
            _currentHandle = null;
            _successfulSubmissionCorrelation = null;
            ClearPresentationLocked();
            CancelMonitorCaptureLocked();
            StopCoordinatorLocked();
            RetireRuntimeOwnerLocked();
            first = true;
        }

        if (first)
        {
            try { _monitorLifetime.Cancel(); }
            catch (ObjectDisposedException) { }
            TryWakeMonitor();
            _ = CompleteDisposeAsync();
        }

        return new ValueTask(_disposeCompletion.Task);
    }

    private async Task CompleteDisposeAsync()
    {
        Exception? firstFault = null;
        try
        {
            Task[] tasks;
            lock (_gate) tasks = _shutdowns.ToArray();
            if (tasks.Length > 0)
            {
                try { await Task.WhenAll(tasks).ConfigureAwait(false); }
                catch (Exception exception) when (!IsProcessFatal(exception))
                {
                    firstFault = exception;
                }
            }

            try { await _monitorPump.ConfigureAwait(false); }
            catch (Exception exception) when (!IsProcessFatal(exception))
            {
                firstFault ??= exception;
            }

            Task[] linePhaseDrains;
            lock (_gate)
            {
                linePhaseDrains = _retainedLinePhaseTokens
                    .Select(static token => token.DrainCompletion)
                    .ToArray();
            }

            if (linePhaseDrains.Length > 0)
            {
                await Task.WhenAll(linePhaseDrains).ConfigureAwait(false);
            }

            lock (_gate)
            {
                _shutdowns.RemoveWhere(static task => task.IsCompleted);
                firstFault ??= _firstShutdownFault;
                _monitorCapture = null;
                _monitorTargetCancellation = null;
                _retainedLinePhaseTokens.Clear();
            }
        }
        catch (Exception exception)
        {
            firstFault ??= exception;
        }
        finally
        {
            try
            {
                _monitorLifetime.Dispose();
                Interlocked.Increment(ref _monitorLifetimeDisposeCount);
            }
            catch (ObjectDisposedException) { }

            try
            {
                _monitorSignal.Dispose();
                Interlocked.Increment(ref _monitorSignalDisposeCount);
            }
            catch (ObjectDisposedException) { }

            if (firstFault is null) _disposeCompletion.TrySetResult();
            else _disposeCompletion.TrySetException(firstFault);
        }
    }

    private R0SubmissionCapture? SubmitCoverageLocked(
        long? reservedRevision = null,
        R0SubmissionCorrelation correlation = default)
    {
        if (_running && _source is null && _style is not null
            && _style.EvaluateBackgrounds(_viewport.Camera.Zoom).Length != 0)
        {
            _submissionRevision = reservedRevision ?? CheckedNext(_submissionRevision);
            _currentHandle = null;
            _successfulSubmissionCorrelation = null;
            ClearPresentationLocked();
            CancelMonitorCaptureLocked();
            EnsureRuntimeOwnerLocked();
            var backgroundRevision = _submissionRevision;
            var backgroundGeneration = _generation;
            ThreadPool.QueueUserWorkItem(_ => RaiseInvalidated(backgroundRevision, backgroundGeneration));
            return null;
        }
        if (!_running || _source is null || _style is null)
        {
            _currentHandle = null;
            _successfulSubmissionCorrelation = null;
            ClearPresentationLocked();
            CancelMonitorCaptureLocked();
            return null;
        }

        var nextRevision = reservedRevision ?? CheckedNext(_submissionRevision);

        EnsureRuntimeOwnerLocked();
        if (_coordinator is null)
        {
            var preparer = _runtimeOwner?.Preparer;
            _coordinator = preparer is null
                ? new TileLoadCoordinator<SkiaPreparedTile>(_renderer, _source, _coordinatorOptions)
                : new TileLoadCoordinator<SkiaPreparedTile>(preparer, _source, _coordinatorOptions);
        }

        var target = TileCoverage.ComputeNorthUp(
            _viewport.Camera.CenterWorld,
            _viewport.Camera.Zoom,
            _viewport.Metrics,
            _source.Descriptor.Pyramid).ToArray();
        var targetSet = target.ToHashSet();
        var stableOnly = _stablePlacements
            .Where(placement => !targetSet.Contains(placement))
            .ToArray();
        var submitted = target.Concat(stableOnly).ToArray();
        if (submitted.Length > checked(2 * TileCoverage.MaxTileCount))
        {
            throw new InvalidOperationException("Interactive coverage exceeded the bounded presentation union.");
        }

        _submissionRevision = nextRevision;
        _targetPlacements = target;
        _submittedPlacements = submitted;
        _drawablePlacements = stableOnly
            .Select(static placement => new MapPresentationPlacement(
                placement,
                MapPresentationOrigin.StableFallback))
            .Concat(target.Select(static placement => new MapPresentationPlacement(
                placement,
                MapPresentationOrigin.Target)))
            .ToArray();
        RetireCurrentLinePhaseTokenLocked();
        _presentationRevision = CheckedNext(_presentationRevision);
        var injectedFailure = _submissionFailureForTesting?.Invoke();
        if (injectedFailure is not null) throw injectedFailure;
        var handle = _coordinator.SubmitSnapshot(
            target.Select(static placement => new TileSnapshotItem(placement, 0))
                .Concat(stableOnly.Select(static placement => new TileSnapshotItem(placement, 1))),
            _style);
        _currentHandle = handle;
        _successfulSubmissionCorrelation = null;
        R0SubmissionCapture? submittedCorrelation = null;
        if (correlation.TryCaptureSubmission(_generation, _submissionRevision, out var eventCapture))
        {
            _successfulSubmissionCorrelation = new SuccessfulSubmissionCorrelation(
                handle,
                _generation,
                _submissionRevision,
                _viewport,
                eventCapture);
            submittedCorrelation = eventCapture;
        }
        var monitorVersion = CheckedNext(_monitorVersion);
        SetMonitorCaptureLocked(new MonitorCapture(
            _generation,
            _submissionRevision,
            _currentHandle,
            target,
            target.Select(static placement => placement.Tile).Distinct().ToArray(),
            monitorVersion));
        _monitorVersion = monitorVersion;
        return submittedCorrelation;
    }

    private MapSessionPresentationSnapshot CapturePresentationLocked() =>
        new(
            _generation,
            _submissionRevision,
            _presentationRevision,
            _currentHandle,
            _coordinator,
            _runtimeOwner?.Runtime,
            _targetPlacements,
            _drawablePlacements);

    private void ClearPresentationLocked()
    {
        RetireCurrentLinePhaseTokenLocked();
        _targetPlacements = Array.Empty<TilePlacement>();
        _stablePlacements = Array.Empty<TilePlacement>();
        _submittedPlacements = Array.Empty<TilePlacement>();
        _drawablePlacements = Array.Empty<MapPresentationPlacement>();
        if (_presentationRevision != long.MaxValue)
        {
            _presentationRevision++;
        }
    }

    private void ReplaceLinePhaseTokenLocked(
        long generation,
        long presentationRevision,
        ulong promotionInputDigest)
    {
        RetireCurrentLinePhaseTokenLocked();
        PruneDrainedLinePhaseTokensLocked();
        if (_runtimeOwner is null
            || _nextLinePhaseTokenIdentity == ulong.MaxValue)
        {
            _suppressedLinePhasePromotionRevision = 0;
            _suppressedLinePhasePromotionInputDigest = 0;
            return;
        }

        if (_retainedLinePhaseTokens.Count >= 16)
        {
            _suppressedLinePhasePromotionRevision = presentationRevision;
            _suppressedLinePhasePromotionInputDigest = promotionInputDigest;
            return;
        }

        _nextLinePhaseTokenIdentity++;
        _currentLinePhaseToken = new LinePhasePresentationToken(
            _nextLinePhaseTokenIdentity,
            _runtimeOwner.Runtime.RuntimeGeneration,
            presentationRevision,
            promotionInputDigest: promotionInputDigest);
        _suppressedLinePhasePromotionRevision = 0;
        _suppressedLinePhasePromotionInputDigest = 0;
    }

    private void RetireCurrentLinePhaseTokenLocked()
    {
        var token = _currentLinePhaseToken;
        _currentLinePhaseToken = null;
        if (token is null) return;
        token.RequestRetire();
        _retainedLinePhaseTokens.Add(token);
        _ = token.DrainCompletion.ContinueWith(
            static (_, state) => ((MapSession)state!).RequestLinePhaseReadmission(),
            this,
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
        PruneDrainedLinePhaseTokensLocked();
    }

    private void PruneDrainedLinePhaseTokensLocked() =>
        _retainedLinePhaseTokens.RemoveAll(static token => token.DrainCompletion.IsCompleted);

    private bool TryAdmitLinePhaseTokenLocked()
    {
        PruneDrainedLinePhaseTokensLocked();
        if (_disposed
            || !_running
            || _runtimeOwner is null
            || _suppressedLinePhasePromotionRevision == 0
            || _currentLinePhaseToken is not null
            || _retainedLinePhaseTokens.Count >= 16
            || _nextLinePhaseTokenIdentity == ulong.MaxValue)
        {
            return false;
        }

        _nextLinePhaseTokenIdentity++;
        _currentLinePhaseToken = new LinePhasePresentationToken(
            _nextLinePhaseTokenIdentity,
            _runtimeOwner.Runtime.RuntimeGeneration,
            _suppressedLinePhasePromotionRevision,
            promotionInputDigest: _suppressedLinePhasePromotionInputDigest);
        _suppressedLinePhasePromotionRevision = 0;
        _suppressedLinePhasePromotionInputDigest = 0;
        return true;
    }

    private void RequestLinePhaseReadmission()
    {
        Action? beforeReadmission;
        lock (_gate) beforeReadmission = _beforeLinePhaseReadmissionForTesting;
        beforeReadmission?.Invoke();

        Action? worker = null;
        ulong ticket = 0;
        bool admitted = false;
        lock (_gate)
        {
            if (_disposed || !_running || _suppressedLinePhasePromotionRevision == 0) return;
            if (_linePhaseReadmissionTicketCounter == ulong.MaxValue)
            {
                admitted = TryAdmitLinePhaseTokenLocked();
            }
            else if (!_linePhaseReadmissionScheduled)
            {
                _linePhaseReadmissionTicketCounter++;
                ticket = _linePhaseReadmissionTicketCounter;
                _activeLinePhaseReadmissionTicket = ticket;
                _linePhaseReadmissionScheduled = true;
                worker = () => RunLinePhaseReadmission(ticket);
            }
        }

        if (admitted)
        {
            RaiseInvalidated(SubmissionRevision);
            return;
        }

        if (worker is null) return;
        var accepted = false;
        try
        {
            accepted = TryQueueLinePhaseReadmission(worker);
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            System.Diagnostics.Debug.WriteLine(exception);
        }

        if (!accepted) CleanupRejectedLinePhaseReadmission(ticket);
    }

    private bool TryQueueLinePhaseReadmission(Action worker)
    {
        Func<Action, bool>? seam;
        lock (_gate) seam = _linePhaseReadmissionQueueForTesting;
        if (seam is not null) return seam(worker);
        _ = Task.Run(worker);
        return true;
    }

    private void CleanupRejectedLinePhaseReadmission(ulong ticket)
    {
        var admitted = false;
        lock (_gate)
        {
            if (!_linePhaseReadmissionScheduled
                || _activeLinePhaseReadmissionTicket != ticket)
            {
                return;
            }

            _linePhaseReadmissionScheduled = false;
            _activeLinePhaseReadmissionTicket = 0;
            admitted = TryAdmitLinePhaseTokenLocked();
        }

        if (admitted) QueueLinePhaseReadmissionInvalidation();
    }

    private void RunLinePhaseReadmission(ulong ticket)
    {
        var admitted = false;
        lock (_gate)
        {
            if (_disposed
                || !_linePhaseReadmissionScheduled
                || _activeLinePhaseReadmissionTicket != ticket)
            {
                return;
            }

            _linePhaseReadmissionScheduled = false;
            _activeLinePhaseReadmissionTicket = 0;
            admitted = TryAdmitLinePhaseTokenLocked();
        }

        if (admitted) QueueLinePhaseReadmissionInvalidation();
    }

    private void QueueLinePhaseReadmissionInvalidation()
    {
        Action? observer;
        long submissionRevision;
        lock (_gate)
        {
            observer = _linePhaseReadmissionInvalidationQueuedForTesting;
            submissionRevision = _submissionRevision;
        }
        try { observer?.Invoke(); }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            System.Diagnostics.Debug.WriteLine(exception);
        }
        RaiseInvalidated(submissionRevision);
    }

    private void SetMonitorCaptureLocked(MonitorCapture capture)
    {
        _monitorCapture = capture;
        TryWakeMonitor();
    }

    private void CancelMonitorCaptureLocked()
    {
        var hadWork = _monitorCapture is not null || _monitorTargetCancellation is not null;
        _monitorCapture = null;
        _monitorVersion = CheckedNext(_monitorVersion);
        if (hadWork)
        {
            TryWakeMonitor();
        }
    }

    private void TryWakeMonitor()
    {
        try
        {
            if (_monitorSignal.CurrentCount == 0) _monitorSignal.Release();
        }
        catch (ObjectDisposedException) { }
        catch (SemaphoreFullException) { }
    }

    private async Task MonitorPumpAsync()
    {
        try
        {
            long observedVersion = -1;
            while (true)
            {
                MonitorCapture? capture;
                lock (_gate)
                {
                    capture = _monitorCapture;
                }

                if (capture is null || capture.Version == observedVersion)
                {
                    await _monitorSignal.WaitAsync(_monitorLifetime.Token).ConfigureAwait(false);
                    continue;
                }

                observedVersion = capture.Version;
                CancellationTokenSource cancellation;
                lock (_gate)
                {
                    if (_disposed || !ReferenceEquals(_monitorCapture, capture))
                    {
                        continue;
                    }

                    cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                        _monitorLifetime.Token);
                    _monitorTargetCancellation = cancellation;
                }

                try
                {
                    _ = await MonitorTargetAsync(capture, cancellation).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (ObjectDisposedException) { }
                catch (Exception exception) when (!IsProcessFatal(exception))
                {
                    System.Diagnostics.Debug.WriteLine($"MapSession monitor failed: {exception}");
                }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_monitorTargetCancellation, cancellation))
                        {
                            _monitorTargetCancellation = null;
                        }
                    }

                    Interlocked.Increment(ref _readyMonitorCancellationDisposeCount);
                    cancellation.Dispose();
                }
            }
        }
        catch (OperationCanceledException) when (_monitorLifetime.IsCancellationRequested)
        {
            MonitorPumpBeforeExitForTesting?.Invoke();
        }
    }

    private async Task<bool> MonitorTargetAsync(
        MonitorCapture capture,
        CancellationTokenSource cancellation)
    {
        var pending = capture.TargetTiles
            .Select(tile => (Tile: tile, Task: capture.Handle
                .WaitForOutcomeAsync(tile, cancellation.Token).AsTask()))
            .ToList();
        var outcomes = new Dictionary<TileId, TileLoadOutcome>();
        var updateWaitCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            _monitorLifetime.Token);
        var superseded = _monitorSignal.WaitAsync(updateWaitCancellation.Token);
        try
        {
            while (pending.Count > 0)
            {
                if (superseded.IsCompleted)
                {
                    lock (_gate)
                    {
                        if (IsCurrentCaptureLocked(capture))
                        {
                            updateWaitCancellation.Dispose();
                            updateWaitCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                                _monitorLifetime.Token);
                            superseded = _monitorSignal.WaitAsync(updateWaitCancellation.Token);
                            continue;
                        }
                    }

                    Interlocked.Increment(ref _readyMonitorCancellationCount);
                    cancellation.Cancel();
                    return true;
                }

                var completed = await Task.WhenAny(
                        pending.Select(static item => item.Task).Append(superseded))
                    .ConfigureAwait(false);
                if (ReferenceEquals(completed, superseded))
                {
                    continue;
                }

                var index = pending.FindIndex(item => ReferenceEquals(item.Task, completed));
                var item = pending[index];
                pending.RemoveAt(index);
                var outcome = await item.Task.ConfigureAwait(false);
                outcomes[item.Tile] = outcome;
                if (outcome.Kind == TileLoadOutcomeKind.Ready)
                {
                    NotifyReadyForCapture(capture);
                }

            }

            TryPromoteCapture(capture, outcomes);
            if (superseded.IsCompleted)
            {
                bool replaced;
                lock (_gate)
                {
                    replaced = !IsCurrentCaptureLocked(capture);
                }

                if (replaced)
                {
                    Interlocked.Increment(ref _readyMonitorCancellationCount);
                    cancellation.Cancel();
                    return true;
                }
            }

            return false;
        }
        finally
        {
            if (!superseded.IsCompleted)
            {
                updateWaitCancellation.Cancel();
            }

            updateWaitCancellation.Dispose();
        }
    }

    private void NotifyReadyForCapture(MonitorCapture capture)
    {
        var beforeCapture = ReadyMonitorBeforeCaptureForTesting;
        beforeCapture?.Invoke();

        EventHandler<MapFrameInvalidatedEventArgs>? handlers;
        MapFrameInvalidatedEventArgs? args;
        lock (_gate)
        {
            if (!IsCurrentCaptureLocked(capture))
            {
                return;
            }

            handlers = FrameInvalidated;
            args = new MapFrameInvalidatedEventArgs(capture.Generation, capture.SubmissionRevision);
        }

        DeliverInvalidation(handlers, args);
    }

    private void TryPromoteCapture(
        MonitorCapture capture,
        IReadOnlyDictionary<TileId, TileLoadOutcome> outcomes)
    {
        ReadyMonitorBeforePromotionForTesting?.Invoke();
        EventHandler<MapFrameInvalidatedEventArgs>? handlers = null;
        MapFrameInvalidatedEventArgs? args = null;
        EmptyLinePhaseCommit? emptyLinePhaseCommit = null;
        lock (_gate)
        {
            if (!IsCurrentCaptureLocked(capture)
                || outcomes.Count != capture.TargetTiles.Count
                || outcomes.Values.Any(static outcome =>
                    outcome.Kind is not (TileLoadOutcomeKind.Ready or TileLoadOutcomeKind.NoData)))
            {
                return;
            }

            var readyTiles = outcomes
                .Where(static pair => pair.Value.Kind == TileLoadOutcomeKind.Ready)
                .Select(static pair => pair.Key)
                .ToHashSet();
            _stablePlacements = capture.TargetPlacements
                .Where(placement => readyTiles.Contains(placement.Tile))
                .ToArray();
            _drawablePlacements = _stablePlacements
                .Select(static placement => new MapPresentationPlacement(
                    placement,
                    MapPresentationOrigin.Target))
                .ToArray();
            _presentationRevision = CheckedNext(_presentationRevision);
            var promotionInputDigest = ComputeLinePhasePromotionInputDigest(
                capture.TargetPlacements,
                outcomes);
            ReplaceLinePhaseTokenLocked(
                capture.Generation,
                _presentationRevision,
                promotionInputDigest);
            if (readyTiles.Count == 0 && _runtimeOwner is not null)
            {
                emptyLinePhaseCommit = new EmptyLinePhaseCommit(
                    _runtimeOwner.Runtime,
                    HostingFrameId.Create(
                        capture.Generation,
                        capture.SubmissionRevision,
                        _presentationRevision,
                        _viewport),
                    promotionInputDigest);
            }
            handlers = FrameInvalidated;
            args = new MapFrameInvalidatedEventArgs(capture.Generation, capture.SubmissionRevision);
        }

        if (emptyLinePhaseCommit is { } emptyCommit)
        {
            CommitEmptyLinePhase(emptyCommit);
        }
        DeliverInvalidation(handlers, args);
    }

    private static void CommitEmptyLinePhase(EmptyLinePhaseCommit capture)
    {
        var inputDigest = HashLinePhaseValue(
            capture.Runtime.LineLabelPrerequisiteRevision,
            capture.PromotionInputDigest);
        var hosted = capture.HostingFrame;
        var viewportDigest = HashLinePhaseOrdinal(
            hosted.CameraDigest,
            HashLinePhaseOrdinal(hosted.ViewportDigest, 14695981039346656037UL));
        var frameKey = new LineRepeatPhaseFrameKey(
            capture.Runtime.RuntimeGeneration,
            hosted.SubmissionRevision,
            hosted.PresentationRevision,
            viewportDigest,
            capture.Runtime.GetLineRepeatPhaseInputRevision(hosted, inputDigest),
            LineRepeatPhaseInputState.Committed,
            inputDigest);
        using var resolved = capture.Runtime.LineRepeatPhaseRegistry.Resolve(
            frameKey,
            Array.Empty<LineRepeatPhaseDescriptor>());
    }

    private bool IsCurrentCaptureLocked(MonitorCapture capture) =>
        !_disposed
        && _running
        && _generation == capture.Generation
        && _submissionRevision == capture.SubmissionRevision
        && ReferenceEquals(_currentHandle, capture.Handle)
        && _monitorCapture?.Version == capture.Version;

    private bool HasCoverageInputsLocked() =>
        _running && _source is not null && _style is not null;

    private static long CheckedNext(long value) =>
        value == long.MaxValue
            ? throw new OverflowException("MapSession counter reached Int64.MaxValue.")
            : value + 1;

    private static ulong ComputeLinePhasePromotionInputDigest(
        IReadOnlyList<TilePlacement> placements,
        IReadOnlyDictionary<TileId, TileLoadOutcome> outcomes)
    {
        var hash = 14695981039346656037UL;
        foreach (var placement in placements
                     .OrderBy(static placement => placement.Tile.Z)
                     .ThenBy(static placement => placement.Tile.X)
                     .ThenBy(static placement => placement.Tile.Y)
                     .ThenBy(static placement => placement.Wrap))
        {
            hash = HashLinePhaseValue(unchecked((ulong)placement.Tile.Z), hash);
            hash = HashLinePhaseValue(unchecked((ulong)placement.Tile.X), hash);
            hash = HashLinePhaseValue(unchecked((ulong)placement.Tile.Y), hash);
            hash = HashLinePhaseValue(unchecked((ulong)placement.Wrap), hash);
            var outcome = outcomes.TryGetValue(placement.Tile, out var value)
                ? value.Kind
                : TileLoadOutcomeKind.NotRequested;
            hash = HashLinePhaseValue((ulong)outcome, hash);
        }

        return hash;
    }

    private static ulong HashLinePhaseValue(ulong value, ulong hash)
    {
        for (var shift = 0; shift < 64; shift += 8)
        {
            hash ^= (byte)(value >> shift);
            hash *= 1099511628211UL;
        }

        return hash;
    }

    private static ulong HashLinePhaseOrdinal(string value, ulong hash)
    {
        foreach (var character in value)
        {
            hash ^= character;
            hash *= 1099511628211UL;
        }

        hash ^= 0xFF;
        return hash * 1099511628211UL;
    }

    private void EnsureRuntimeOwnerLocked()
    {
        if (_runtimeOwner is not null || _runtimeBinding is null) return;
        _runtimeOwner = new RuntimeOwner(
            _runtimeBinding,
            _renderer,
            RaiseInvalidatedForOwner,
            _generation,
            _runtimeFactory,
            _lineCandidateHooksForTesting);
    }

    private void StopCoordinatorLocked()
    {
        var coordinator = _coordinator;
        _coordinator = null;
        if (coordinator is null) return;
        var task = coordinator.DisposeAsync().AsTask();
        TrackShutdownLocked(task);
        _runtimeOwner?.TrackShutdown(task);
    }

    private void RetireRuntimeOwnerLocked()
    {
        var owner = _runtimeOwner;
        _runtimeOwner = null;
        if (owner is null) return;
        owner.Retire();
        TrackShutdownLocked(owner.Completion);
    }

    private void TrackShutdownLocked(Task task)
    {
        if (!_shutdowns.Add(task)) return;
        _ = Task.Run(async () =>
        {
            Exception? fault = null;
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception exception) when (!IsProcessFatal(exception))
            {
                fault = exception;
            }

            ShutdownContinuationBeforeGateForTesting?.Invoke();

            lock (_gate)
            {
                _shutdowns.Remove(task);
                _firstShutdownFault ??= fault;
            }
        });
    }

    private void RaiseInvalidated(long revision, long? expectedGeneration = null)
    {
        EventHandler<MapFrameInvalidatedEventArgs>? handlers;
        long generation;
        lock (_gate)
        {
            if (_disposed || !_running || expectedGeneration is { } expected
                && (expected != _generation || revision != _submissionRevision)) return;
            generation = _generation;
            handlers = FrameInvalidated;
        }

        if (handlers is null) return;
        var args = new MapFrameInvalidatedEventArgs(generation, revision);
        foreach (EventHandler<MapFrameInvalidatedEventArgs> handler in handlers.GetInvocationList())
        {
            try { handler(this, args); }
            catch (Exception exception) when (!IsProcessFatal(exception)) { System.Diagnostics.Debug.WriteLine(exception); }
        }
    }

    private void RaiseInvalidatedForOwner(RuntimeOwner owner)
    {
        EventHandler<MapFrameInvalidatedEventArgs>? handlers;
        MapFrameInvalidatedEventArgs args;
        lock (_gate)
        {
            if (_disposed || !_running
                || !ReferenceEquals(_runtimeOwner, owner)
                || _generation != owner.Generation)
            {
                return;
            }

            handlers = FrameInvalidated;
            args = new MapFrameInvalidatedEventArgs(_generation, _submissionRevision);
        }

        DeliverInvalidation(handlers, args);
    }

    private void DeliverInvalidation(
        EventHandler<MapFrameInvalidatedEventArgs>? handlers,
        MapFrameInvalidatedEventArgs args)
    {
        if (handlers is null) return;
        foreach (EventHandler<MapFrameInvalidatedEventArgs> handler in handlers.GetInvocationList())
        {
            try { handler(this, args); }
            catch (Exception exception) when (!IsProcessFatal(exception))
            {
                System.Diagnostics.Debug.WriteLine(exception);
            }
        }
    }

    private void ThrowIfDisposedLocked()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(MapSession));
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException or StackOverflowException or AccessViolationException;

    private sealed record BuildCapture(
        long Generation,
        long SubmissionRevision,
        HostingFrameId? HostingFrame,
        LabelPathPresentationTerminalCapability? PresentationCapability,
        LabelPathPresentationLease? PresentationLease,
        ViewportSnapshot Viewport,
        IReadOnlyList<TilePlacement> TargetPlacements,
        IReadOnlyList<MapPresentationPlacement> DrawablePlacements,
        TileSnapshotHandle<SkiaPreparedTile>? Handle,
        TileLoadCoordinator<SkiaPreparedTile>? Coordinator,
        RuntimeOwner? RuntimeOwner,
        FrameBuildPermit? Permit,
        LinePhasePresentationToken? LinePhaseToken,
        R0SubmissionCapture? RequestCorrelation,
        CompiledStyle Style,
        BackgroundPaint[] Backgrounds,
        int? SourceMaxZoom);

    private sealed record SuccessfulSubmissionCorrelation(
        TileSnapshotHandle<SkiaPreparedTile> Handle,
        long Generation,
        long SubmissionRevision,
        ViewportSnapshot Viewport,
        R0SubmissionCapture EventCapture);

    private sealed record MonitorCapture(
        long Generation,
        long SubmissionRevision,
        TileSnapshotHandle<SkiaPreparedTile> Handle,
        IReadOnlyList<TilePlacement> TargetPlacements,
        IReadOnlyList<TileId> TargetTiles,
        long Version);

    private sealed record EmptyLinePhaseCommit(
        SymbolPreparationRuntime Runtime,
        HostingFrameId HostingFrame,
        ulong PromotionInputDigest);

    private sealed class RuntimeOwner
    {
        private readonly object _gate = new();
        private readonly HashSet<Task> _shutdowns = [];
        private readonly TaskCompletionSource _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _retired;

        internal RuntimeOwner(
            StyleRuntimeBinding binding,
            SkiaTileRenderer renderer,
            Action<RuntimeOwner> invalidate,
            long generation,
            Func<StyleRuntimeBinding, Action, object>? runtimeFactory,
            PointLabelCandidatePlannerTestHooks? candidateHooks)
        {
            Generation = generation;
            Runtime = CreateRuntime(binding, () => invalidate(this), runtimeFactory);
            Preparer = new SkiaSymbolTilePreparer(renderer, Runtime);
            Pass = new SkiaLabelFramePass(Runtime, renderer, candidateHooks);
            _ = Runtime.ExternalRetirementCompletion.ContinueWith(
                static (_, state) => ((RuntimeOwner)state!).TryComplete(),
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        internal SymbolPreparationRuntime Runtime { get; }
        internal SkiaSymbolTilePreparer Preparer { get; }
        internal SkiaLabelFramePass Pass { get; }
        internal long Generation { get; }
        internal Task Completion => _completion.Task;

        private static SymbolPreparationRuntime CreateRuntime(
            StyleRuntimeBinding binding,
            Action invalidate,
            Func<StyleRuntimeBinding, Action, object>? factory)
        {
            if (factory is not null
                && factory(binding, invalidate) is SymbolPreparationRuntime custom)
            {
                return custom;
            }

            return new SymbolPreparationRuntime(
                binding.Context,
                binding.AssetResolver,
                GlyphBitmapLayout.Create(binding.GlyphPaddingX, binding.GlyphPaddingY),
                invalidate,
                binding.DiagnosticSink);
        }

        internal void TrackShutdown(Task task)
        {
            lock (_gate) _shutdowns.Add(task);
            _ = task.ContinueWith(
                static (_, state) => ((RuntimeOwner)state!).TryComplete(),
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        internal void Retire()
        {
            lock (_gate)
            {
                if (_retired) return;
                _retired = true;
            }

            Runtime.RequestExternalRetirement();
            TryComplete();
        }

        private void TryComplete()
        {
            bool done;
            lock (_gate)
            {
                _shutdowns.RemoveWhere(static task => task.IsCompleted);
                done = _retired && _shutdowns.Count == 0 && Runtime.ExternalRetirementCompletion.IsCompleted;
            }

            if (done) _completion.TrySetResult();
        }
    }
}

internal sealed class MapFrameInvalidatedEventArgs : EventArgs
{
    public MapFrameInvalidatedEventArgs(long generation, long submissionRevision)
    {
        Generation = generation;
        SubmissionRevision = submissionRevision;
    }

    public long Generation { get; }
    public long SubmissionRevision { get; }
}
