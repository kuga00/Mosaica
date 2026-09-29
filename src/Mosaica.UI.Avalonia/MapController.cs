using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Encodings.Web;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.UI.Avalonia;

/// <summary>
/// UI-independent orchestration for the Avalonia map adapter.
/// </summary>
/// <remarks>
/// The controller is a thin Avalonia diagnostic/reducer adapter over the
/// framework-independent <see cref="MapSession"/> owner. It never owns the
/// caller supplied source or style. All methods are synchronous state
/// transitions; tile work continues on the session's coordinator workers.
/// </remarks>
internal sealed class MapController : IAsyncDisposable
{
    private static long _nextDiagnosticControllerInstanceId;
    private readonly long _diagnosticControllerInstanceId =
        Interlocked.Increment(ref _nextDiagnosticControllerInstanceId);
    private readonly object _gate = new();
    private readonly MapSession _session;
    private readonly SkiaTileRenderer _renderer;
    private readonly TileLoadCoordinatorOptions? _coordinatorOptions;
    private readonly Action<ReadyNotification>? _readyNotification;
    private readonly Action<TileVisibilityNotification>? _tileVisibilityNotification;
    private readonly Action<bool>? _tileVisibilityMonitorPathObserver;
    private readonly Action<long>? _runtimeInvalidate;
    private readonly TimeProvider _timeProvider;
    private TileVisibilityReducer? _tileVisibilityReducer;
    private readonly List<Task> _shutdownTasks = new();

    private ViewportSnapshot _viewport;
    private IReadOnlyList<TilePlacement> _placements = Array.Empty<TilePlacement>();
    private IReadOnlyList<TilePlacement> _targetPlacements = Array.Empty<TilePlacement>();
    private CameraState? _coverageCamera;
    private IMvtTileSource? _source;
    private CompiledStyle? _style;
    private StyleRuntimeBinding? _styleRuntimeBinding;
    private readonly MapControllerFrameAdapter _frameAdapter;
    private string? _sourceStyleDiagnostic;
    private TileLoadCoordinator<SkiaPreparedTile>? _coordinator;
    private TileSnapshotHandle<SkiaPreparedTile>? _currentHandle;
    private bool _attached;
    private bool _disposed;
    private long _epoch;
    private long _submitCount;
    private CancellationTokenSource? _readyMonitorCts;
    private Task? _readyMonitorTask;
    private CancellationTokenSource? _tileVisibilityPollCts;
    private Task? _tileVisibilityPollTask;
    private readonly List<Task> _tileVisibilityPollTasks = new();
    private static readonly AsyncLocal<Func<StyleRuntimeBinding, Action, SymbolPreparationRuntime>?> RuntimeFactoryObserver = new();
    private static readonly AsyncLocal<Action?> UiCommitBeforeCollectorObserver = new();

    private TileVisibilitySnapshot? _tileVisibilitySnapshot;
    private long _tileVisibilityRevision;
    private long _runtimeGeneration;
    private long _presentationRevision = -1;
    private bool _tileVisibilityDiagnosticsEnabled;
    private LabelPathDiagnosticCollector? _labelPathCollector;
    private long _readyNotificationSequence;
    private long _renderSequence;
    private PendingR0CameraRequest? _pendingR0CameraRequest;
    private readonly Queue<(UiInvalidationTraceId Identity, long Sequence, UiInvalidationAdmissionToken? Token)> _acceptedInvalidations = [];
    private int _droppedPendingAcceptedSincePreviousRender;
    private readonly Dictionary<long, LabelPathUiScope> _uiScopes = [];

    private enum TileVisibilityResetMode
    {
        FreshInitialize,
        ReconcileSameContext,
    }

    private readonly record struct PendingR0CameraRequest(
        CameraState Camera,
        R0SubmissionCorrelation Correlation);

    private sealed record UiRetirementCapture(
        LabelPathDiagnosticCollector? Collector,
        IReadOnlyList<UiRetirementWork> Invalidations,
        IReadOnlyList<LabelPathUiScope> Scopes,
        LabelDiagnosticReason Reason,
        long Epoch,
        int DroppedPendingAccepted);

    internal static readonly TimeSpan TileVisibilityPollInterval = TimeSpan.FromSeconds(1);

    internal static Func<StyleRuntimeBinding, Action, SymbolPreparationRuntime>? RuntimeFactoryForTesting
    {
        get => RuntimeFactoryObserver.Value;
        set => RuntimeFactoryObserver.Value = value;
    }

    /// <summary>
    /// Test-only seam at the production admission/sequence/commit boundary.
    /// The callback is invoked after the canonical admission has been
    /// captured and before the collector commit is attempted; it is never
    /// invoked while either controller or collector gate is held.
    /// </summary>
    internal static Action? UiCommitBeforeCollectorObserverForTesting
    {
        get => UiCommitBeforeCollectorObserver.Value;
        set => UiCommitBeforeCollectorObserver.Value = value;
    }

    private static readonly AsyncLocal<Func<SymbolPreparationRuntime, AvaloniaLabelFramePass>?>
        LabelPassFactoryObserver = new();

    internal static Func<SymbolPreparationRuntime, AvaloniaLabelFramePass>? LabelPassFactoryForTesting
    {
        get => LabelPassFactoryObserver.Value;
        set => LabelPassFactoryObserver.Value = value;
    }

    internal readonly record struct ReadyNotification(
        long Epoch,
        TileSnapshotHandle<SkiaPreparedTile> Handle,
        IMvtTileSource Source,
        CompiledStyle Style,
        UiInvalidationTraceId? Invalidation = null);

    public MapController()
        : this(
            new ViewportSnapshot(
                new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(0, 0), 1)),
            renderer: null)
    {
    }

    public MapController(ViewportSnapshot viewport, SkiaTileRenderer? renderer = null)
        : this(viewport, renderer, coordinatorOptions: null)
    {
    }

    public MapController(
        ViewportSnapshot viewport,
        SkiaTileRenderer? renderer,
        TileLoadCoordinatorOptions? coordinatorOptions)
        : this(viewport, renderer, coordinatorOptions, readyNotification: null)
    {
    }

    internal MapController(
        ViewportSnapshot viewport,
        SkiaTileRenderer? renderer,
        TileLoadCoordinatorOptions? coordinatorOptions,
        Action<ReadyNotification>? readyNotification,
        TimeProvider? timeProvider = null,
        Action<TileVisibilityNotification>? tileVisibilityNotification = null,
        Action<bool>? tileVisibilityMonitorPathObserver = null,
        Action<long>? runtimeInvalidate = null)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        _viewport = viewport;
        _renderer = renderer ?? new SkiaTileRenderer();
        _frameAdapter = new MapControllerFrameAdapter(_renderer);
        _session = new MapSession(viewport, _renderer);
        _session.FrameInvalidated += OnSessionFrameInvalidated;
        _sessionBridge = (IMapSessionDiagnosticsBridge)_session;
        _sessionBridge.SetCoordinatorOptions(coordinatorOptions);
        _sessionBridge.SetFrameObserver(OnSessionFrameObserved);
        _coordinatorOptions = coordinatorOptions;
        _readyNotification = readyNotification;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tileVisibilityNotification = tileVisibilityNotification;
        _tileVisibilityMonitorPathObserver = tileVisibilityMonitorPathObserver;
        _runtimeInvalidate = runtimeInvalidate;
    }

    private readonly IMapSessionDiagnosticsBridge? _sessionBridge;

    public ViewportSnapshot Viewport
    {
        get { lock (_gate) return _viewport; }
    }

    public IReadOnlyList<TilePlacement> Placements
    {
        get { lock (_gate) return _placements; }
    }

    public IMvtTileSource? Source
    {
        get { lock (_gate) return _source; }
    }

    public CompiledStyle? Style
    {
        get { lock (_gate) return _style; }
    }

    internal StyleRuntimeBinding? StyleRuntimeBinding
    {
        get { lock (_gate) return _styleRuntimeBinding; }
    }

    internal SymbolPreparationRuntime? SymbolRuntime
    {
        get
        {
            lock (_gate)
            {
                return _sessionBridge?.RuntimeObject as SymbolPreparationRuntime
                    ?? _frameAdapter.Runtime;
            }
        }
    }

    internal AvaloniaLabelFramePass? LabelPassForTesting
    {
        get { lock (_gate) return _frameAdapter.LabelPass; }
    }

    internal SkiaTileRenderer RendererForTesting => _renderer;

    internal Task? RuntimeOwnerCompletion
    {
        get
        {
            lock (_gate)
            {
                return _frameAdapter.RuntimeOwnerCompletion;
            }
        }
    }

    internal int UncompletedShutdownTaskCount
    {
        get
        {
            lock (_gate)
            {
                return _sessionBridge?.ShutdownTasks.Count(static task => !task.IsCompleted)
                    ?? _shutdownTasks.Count(static task => !task.IsCompleted);
            }
        }
    }

    internal IReadOnlyList<Task> ShutdownTasksForTesting
    {
        get
        {
            lock (_gate)
            {
                return _sessionBridge?.ShutdownTasks ?? _shutdownTasks.ToArray();
            }
        }
    }

    internal long RuntimeGeneration
    {
        get { lock (_gate) return _runtimeGeneration; }
    }

    internal PreparedSymbolTileData? GetPreparedSymbolsForTesting(SkiaPreparedTile tile)
    {
        ArgumentNullException.ThrowIfNull(tile);
        return tile.PreparedSymbols;
    }

    internal string? SourceStyleDiagnostic
    {
        get { lock (_gate) return _sourceStyleDiagnostic; }
    }

    public TileSnapshotHandle<SkiaPreparedTile>? CurrentHandle
    {
        get
        {
            lock (_gate)
            {
                return _sessionBridge?.CurrentHandleObject as TileSnapshotHandle<SkiaPreparedTile>
                    ?? _currentHandle;
            }
        }
    }

    public SkiaTileRenderer Renderer => _renderer;

    public bool IsAttached
    {
        get { lock (_gate) return _attached; }
    }

    public bool IsDisposed
    {
        get { lock (_gate) return _disposed; }
    }

    public long Epoch
    {
        get { lock (_gate) return _epoch; }
    }

    public long SubmitCount
    {
        get { lock (_gate) return _submitCount; }
    }

    internal long SessionGenerationForTesting => _sessionBridge!.Generation;
    internal bool HasPendingR0CameraRequestForTesting
    {
        get { lock (_gate) return _pendingR0CameraRequest is not null; }
    }

    internal MapSession SessionForTesting => _session;

    internal MapFrame? TryAcquireFrameForTesting() => _session.TryAcquireFrame();

    internal LabelPathDiagnosticCollector? LabelPathCollectorForTesting => _labelPathCollector;
    internal int ActiveUiScopeCountForTesting => _labelPathCollector?.ActiveUiOperationCount ?? 0;

    internal void RaiseCurrentSessionFrameInvalidatedForTesting()
    {
        var bridge = _sessionBridge!;
        OnSessionFrameInvalidated(
            _session,
            new MapFrameInvalidatedEventArgs(bridge.Generation, bridge.SubmissionRevision));
    }

    internal void SetTileVisibilityDiagnosticsEnabled(bool enabled)
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (_tileVisibilityDiagnosticsEnabled == enabled)
            {
                return;
            }

            _tileVisibilityDiagnosticsEnabled = enabled;
            if (!enabled)
            {
                CancelTileVisibilityPollLocked();
                ClearTileVisibilityLocked();
                return;
            }

            if (_currentHandle is { } handle
                && _coordinator is { } coordinator)
            {
                FreshInitializeTileVisibilityLocked(handle, coordinator);
            }
        }
    }

    public int PendingShutdownCount
    {
        get
        {
            lock (_gate)
            {
                return _sessionBridge?.ShutdownTasks.Count(static task => !task.IsCompleted)
                    ?? _shutdownTasks.Count(static task => !task.IsCompleted);
            }
        }
    }

    internal int PendingReadyMonitorCount
    {
        get
        {
            lock (_gate)
            {
                return _readyMonitorTask is { IsCompleted: false } ? 1 : 0;
            }
        }
    }

    internal bool IsTileVisibilityDiagnosticsEnabled
    {
        get { lock (_gate) return _tileVisibilityDiagnosticsEnabled; }
    }

    internal TileVisibilitySnapshot? TileVisibilitySnapshot
    {
        get { lock (_gate) return _tileVisibilitySnapshot; }
    }

    internal int PendingTileVisibilityPollCount
    {
        get
        {
            lock (_gate)
            {
                RemoveCompletedTileVisibilityPollsLocked();
                return _tileVisibilityPollTasks.Count;
            }
        }
    }

    /// <summary>
    /// Awaits the current ready monitor and its cleanup continuation without
    /// relying on a time delay. This is an internal deterministic test seam.
    /// </summary>
    internal async Task WaitForReadyMonitorQuiescenceForTesting()
    {
        while (true)
        {
            Task? monitor;
            lock (_gate)
            {
                monitor = _readyMonitorTask;
            }

            if (monitor is null)
            {
                return;
            }

            await monitor.ConfigureAwait(false);
            await Task.Yield();
        }
    }

    /// <summary>Attaches the controller to its visual host.</summary>
    public void Attach()
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (_attached)
            {
                return;
            }

            _attached = true;
            _session.Start();
            SyncSessionLocked(TileVisibilityResetMode.FreshInitialize);
        }
    }

    /// <summary>Detaches the controller and starts coordinator shutdown.</summary>
    public void Detach()
    {
        UiRetirementCapture? retirement = null;
        IR0InternalEventQueue? retiredCorrelationQueue = null;
        try
        {
            lock (_gate)
            {
                if (_disposed || !_attached)
                {
                    return;
                }

                _attached = false;
                retiredCorrelationQueue = RetirePendingR0CameraRequestLocked();
                checked { _epoch++; }
                retirement = RetireUiStateLocked(LabelDiagnosticReason.RejectedStaleEpoch);
                _session.Stop();
                SyncSessionLocked(TileVisibilityResetMode.FreshInitialize);
            }
        }
        finally
        {
            RecordRetiredR0CorrelationLoss(retiredCorrelationQueue);
        }

        ApplyUiRetirement(retirement);
    }

    /// <summary>Replaces the caller-owned source without disposing it.</summary>
    public void SetSource(IMvtTileSource? source)
        => SetSource(source, refresh: true);

    /// <summary>
    /// Replaces the source and optionally defers coverage submission. The
    /// deferred form lets MapControl clamp a source-dependent zoom and commit
    /// the new camera in the same transaction.
    /// </summary>
    internal void SetSource(IMvtTileSource? source, bool refresh)
    {
        UiRetirementCapture? retirement = null;
        IR0InternalEventQueue? retiredCorrelationQueue = null;
        try
        {
            lock (_gate)
            {
                ThrowIfDisposedLocked();
                if (ReferenceEquals(_source, source))
                {
                    return;
                }

                retiredCorrelationQueue = RetirePendingR0CameraRequestLocked();
                checked { _epoch++; }
                retirement = RetireUiStateLocked(LabelDiagnosticReason.RejectedStaleSource);
                _source = source;
                UpdateSourceStyleDiagnosticLocked();
                _sessionBridge!.SetSource(source, refresh);
                if (!refresh && _attached)
                {
                    // The public session boundary keeps source changes atomic. A
                    // deferred UI refresh is represented by clearing only the
                    // adapter's diagnostic snapshot until the next camera refresh.
                    ClearTileVisibilityLocked();
                }

                SyncSessionLocked(refresh
                    ? TileVisibilityResetMode.FreshInitialize
                    : TileVisibilityResetMode.ReconcileSameContext);
            }
        }
        finally
        {
            RecordRetiredR0CorrelationLoss(retiredCorrelationQueue);
        }

        ApplyUiRetirement(retirement);
    }

    /// <summary>Replaces the caller-owned compiled style.</summary>
    public void SetStyle(CompiledStyle? style)
    {
        UiRetirementCapture? retirement = null;
        IR0InternalEventQueue? retiredCorrelationQueue = null;
        try
        {
            lock (_gate)
            {
                ThrowIfDisposedLocked();

                if (ReferenceEquals(_style, style))
                {
                    return;
                }

                retiredCorrelationQueue = RetirePendingR0CameraRequestLocked();
                checked { _epoch++; }
                retirement = RetireUiStateLocked(LabelDiagnosticReason.RejectedStaleStyle);
                _style = style;
                if (_styleRuntimeBinding is not null
                    && !ReferenceEquals(_styleRuntimeBinding.Context.Style, style))
                {
                    _styleRuntimeBinding = null;
                    _labelPathCollector = null;
                    _frameAdapter.ClearRuntime();
                }
                UpdateSourceStyleDiagnosticLocked();
                _session.SetStyle(style);
                if (style is null)
                {
                    // Keep the adapter's terminal empty-coverage snapshot while
                    // the session owns coordinator disposal and the handle.
                    checked { _submitCount++; }
                    _placements = Array.Empty<TilePlacement>();
                    _targetPlacements = Array.Empty<TilePlacement>();
                    _coverageCamera = null;
                    _currentHandle = null;
                    _coordinator = null;
                    CancelTileVisibilityPollLocked();
                    if (_tileVisibilityDiagnosticsEnabled)
                    {
                        var reducer = _tileVisibilityReducer ??= new TileVisibilityReducer();
                        reducer.FreshInitialize(
                            _submitCount,
                            handleGeneration: 0,
                            Array.Empty<TilePlacement>(),
                            _timeProvider.GetUtcNow(),
                            coverageCamera: null);
                        PublishTileVisibilityLocked(reducer.Snapshot, handle: null);
                    }
                    else
                    {
                        ClearTileVisibilityLocked();
                    }
                }
                else
                {
                    SyncSessionLocked(TileVisibilityResetMode.FreshInitialize);
                }
            }
        }
        finally
        {
            RecordRetiredR0CorrelationLoss(retiredCorrelationQueue);
        }
        ApplyUiRetirement(retirement);
    }

    internal void SetStyleRuntimeBinding(StyleRuntimeBinding? binding)
    {
        UiRetirementCapture? retirement = null;
        IR0InternalEventQueue? retiredCorrelationQueue = null;
        try
        {
            lock (_gate)
            {
                ThrowIfDisposedLocked();
                if (ReferenceEquals(_styleRuntimeBinding, binding))
                {
                    return;
                }

                retiredCorrelationQueue = RetirePendingR0CameraRequestLocked();
                retirement = RetireUiStateLocked(LabelDiagnosticReason.RejectedStaleStyle);
                _styleRuntimeBinding = binding;
                _labelPathCollector = binding?.LabelPathCollector;
                if (binding is not null)
                {
                    _style = binding.Context.Style;
                    var generation = checked(++_runtimeGeneration);
                    _ = generation;
                }

                UpdateSourceStyleDiagnosticLocked();
                var runtimeFactory = RuntimeFactoryForTesting;
                _sessionBridge!.SetRuntimeFactory(
                    runtimeFactory is null
                        ? null
                        : (current, invalidate) => runtimeFactory(current, invalidate));
                _session.SetRuntimeBinding(binding);
                SyncRuntimeTestPassLocked();
                SyncSessionLocked(TileVisibilityResetMode.FreshInitialize);
            }
        }
        finally
        {
            RecordRetiredR0CorrelationLoss(retiredCorrelationQueue);
        }

        ApplyUiRetirement(retirement);
    }

    /// <summary>Commits a camera transaction and refreshes coverage once.</summary>
    public void SetCamera(CameraState camera) => SetCamera(camera, refreshCoverage: true);

    /// <summary>
    /// Commits a camera transaction, optionally deferring coverage submission.
    /// The deferred form is used only by interactive input coalescing; the
    /// public programmatic path retains its immediate refresh behavior.
    /// </summary>
    internal void SetCamera(CameraState camera, bool refreshCoverage)
        => SetCamera(camera, refreshCoverage, correlationQueue: null, requestKey: null);

    internal void SetCamera(
        CameraState camera,
        bool refreshCoverage,
        IR0InternalEventQueue? correlationQueue,
        R0RequestKey? requestKey)
    {
        IR0InternalEventQueue? retiredCorrelationQueue;
        var rejectedRequestCount = 0L;
        var correlatedSubmissionSucceeded = false;
        ExceptionDispatchInfo? failure = null;
        var correlation = CreateR0SubmissionCorrelation(correlationQueue, requestKey);
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            retiredCorrelationQueue = RetirePendingR0CameraRequestLocked();
            if (_viewport.Camera == camera)
            {
                if (correlation.RequestKey is not null)
                    rejectedRequestCount = 1;
            }
            else
            {
                _viewport = new ViewportSnapshot(camera, _viewport.Metrics);
                if (requestKey is { } key)
                {
                    R0InternalEvent.TryWriteIfEnabled(
                        correlationQueue,
                        R0InternalEventKind.CameraCommitted,
                        key);
                }

                try
                {
                    if (refreshCoverage)
                    {
                        if (correlation.RequestKey is not null)
                        {
                            correlatedSubmissionSucceeded = _session.SetCameraWithCorrelation(camera, correlation);
                            if (!correlatedSubmissionSucceeded)
                                rejectedRequestCount = 1;
                        }
                        else
                        {
                            _sessionBridge!.SetCamera(camera, refreshCoverage: true);
                        }

                        SyncSessionLocked(TileVisibilityResetMode.ReconcileSameContext);
                    }
                    else
                    {
                        _sessionBridge!.SetCamera(camera, refreshCoverage: false);
                        if (correlation.RequestKey is not null)
                        {
                            if (_attached)
                                _pendingR0CameraRequest = new PendingR0CameraRequest(camera, correlation);
                            else
                                rejectedRequestCount = 1;
                        }
                    }
                }
                catch (Exception exception) when (!IsProcessFatal(exception))
                {
                    if (correlation.RequestKey is not null && !correlatedSubmissionSucceeded)
                        rejectedRequestCount = 1;
                    failure = ExceptionDispatchInfo.Capture(exception);
                }
            }
        }

        if (retiredCorrelationQueue is not null)
            R0InternalEvent.RecordRequestCorrelationLossNoThrow(retiredCorrelationQueue);
        if (rejectedRequestCount > 0 && correlationQueue is not null)
            R0InternalEvent.RecordRequestCorrelationLossNoThrow(correlationQueue, rejectedRequestCount);
        failure?.Throw();
    }

    /// <summary>
    /// Replaces viewport metrics while retaining the exact camera state. A
    /// logical-size or device-scale change publishes a new session snapshot.
    /// Device scale does not alter tile coverage, but it does alter frame
    /// planning/rendering metrics and therefore advances submission identity.
    /// </summary>
    public void SetViewportMetrics(ViewportMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        IR0InternalEventQueue? retiredCorrelationQueue = null;
        try
        {
            lock (_gate)
            {
                ThrowIfDisposedLocked();
                var oldMetrics = _viewport.Metrics;
                if (oldMetrics == metrics)
                {
                    return;
                }

                retiredCorrelationQueue = RetirePendingR0CameraRequestLocked();
                _viewport = _viewport.WithMetrics(metrics);
                _session.SetViewportMetrics(metrics);
                if (!oldMetrics.LogicalSize.Equals(metrics.LogicalSize)
                    || oldMetrics.DeviceScale != metrics.DeviceScale)
                {
                    SyncSessionLocked(TileVisibilityResetMode.ReconcileSameContext);
                }
            }
        }
        finally
        {
            RecordRetiredR0CorrelationLoss(retiredCorrelationQueue);
        }
    }

    /// <summary>Submits the current logical viewport, if the map is active.</summary>
    public void Refresh()
    {
        IR0InternalEventQueue? retiredCorrelationQueue = null;
        var rejectedRequestCount = 0L;
        var correlatedSubmissionSucceeded = false;
        ExceptionDispatchInfo? failure = null;
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            var pending = _pendingR0CameraRequest;
            _pendingR0CameraRequest = null;
            if (pending is { } request)
                retiredCorrelationQueue = request.Correlation.EventQueue;

            try
            {
                if (pending is { } deferred
                    && _attached
                    && deferred.Camera == _viewport.Camera)
                {
                    correlatedSubmissionSucceeded = _session.RefreshWithCorrelation(deferred.Correlation);
                    if (!correlatedSubmissionSucceeded)
                        rejectedRequestCount = 1;
                }
                else
                {
                    if (pending is not null)
                        rejectedRequestCount = 1;
                    _session.Refresh();
                }
                SyncSessionLocked(TileVisibilityResetMode.ReconcileSameContext);
            }
            catch (Exception exception) when (!IsProcessFatal(exception))
            {
                if (pending is not null && !correlatedSubmissionSucceeded)
                    rejectedRequestCount = Math.Max(rejectedRequestCount, 1);
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        }

        if (retiredCorrelationQueue is not null && rejectedRequestCount > 0)
            R0InternalEvent.RecordRequestCorrelationLossNoThrow(
                retiredCorrelationQueue,
                rejectedRequestCount);
        failure?.Throw();
    }

    private IR0InternalEventQueue? RetirePendingR0CameraRequestLocked()
    {
        var correlationQueue = _pendingR0CameraRequest?.Correlation.EventQueue;
        _pendingR0CameraRequest = null;
        return correlationQueue;
    }

    private static void RecordRetiredR0CorrelationLoss(IR0InternalEventQueue? queue)
    {
        if (queue is not null)
            R0InternalEvent.RecordRequestCorrelationLossNoThrow(queue);
    }

    private static R0SubmissionCorrelation CreateR0SubmissionCorrelation(
        IR0InternalEventQueue? correlationQueue,
        R0RequestKey? requestKey)
    {
        if (correlationQueue is null || requestKey is not { } key)
            return default;

        // Legacy single-source input has no MapSnapshot origin.  The explicit
        // request sequence is its origin identity; no camera/value inference is
        // used to create or recover the key.
        return new R0SubmissionCorrelation(
            key,
            correlationQueue,
            new R0SubmissionOrigin(0, checked((ulong)key.Sequence)));
    }

    /// <summary>
    /// Legacy test-compatibility draw plan. Production MapControl rendering
    /// uses <see cref="TryCreateMapFramePlan"/>; this seam remains for the
    /// pre-session operation contract tests.
    /// </summary>
    internal FrameDrawPlan? TryCreateFramePlan()
    {
        lock (_gate)
        {
            if (_disposed || !_attached || _source is null || _style is null
                || _currentHandle is null || _placements.Count == 0)
            {
                return null;
            }

            var metrics = _viewport.Metrics;
            var backing = new SizeD(
                Math.Max(1.0, metrics.PhysicalSize.Width),
                Math.Max(1.0, metrics.PhysicalSize.Height));
            var hooks = _tileVisibilityDiagnosticsEnabled
                ? new FrameDrawPlanBuildHooks
                {
                    ObserveFrame = observations =>
                        ApplyTileVisibilityFrameLocked(_currentHandle!, observations),
                }
                : null;
            return _frameAdapter.BuildLegacyPlan(
                _viewport,
                _placements,
                _currentHandle.TryAcquire,
                backing,
                new PhysicalPoint(0, 0),
                hooks);
        }
    }

    /// <summary>Captures the UI-thread render watermark only when tracing is enabled.</summary>
    internal UiRenderAttemptId? BeginUiRenderAttempt()
    {
        LabelPathDiagnosticCollector? collector;
        LabelPathUiScope? scope;
        (UiInvalidationTraceId Identity, long Sequence)[] accepted;
        UiRenderAttemptId attempt;
        IReadOnlyList<UiTransferWork> transferWork;
        lock (_gate)
        {
            collector = _labelPathCollector;
            if (collector is null)
            {
                return null;
            }

            // An admitted entry is not renderable until its request sequence
            // has committed. Keep uncommitted entries in the canonical queue
            // so retirement can seal them with a null sequence.
            var committed = _acceptedInvalidations
                .Where(static item => item.Token?.RequestSequence is not null)
                .Select(static item => (
                    item.Identity,
                    Sequence: item.Token!.RequestSequence!.Value,
                    item.Token))
                .ToArray();
            var uncommitted = _acceptedInvalidations
                .Where(static item => item.Token?.RequestSequence is null)
                .ToArray();

            long? first = null;
            long? last = null;
            var count = 0;
            foreach (var item in committed)
            {
                first ??= item.Sequence;
                last = item.Sequence;
                count = checked(count + 1);
            }

            accepted = committed
                .Select(static item => (item.Identity, item.Sequence))
                .ToArray();
            _acceptedInvalidations.Clear();
            foreach (var item in uncommitted)
            {
                _acceptedInvalidations.Enqueue(item);
            }
            attempt = new UiRenderAttemptId(
                _epoch,
                checked(++_renderSequence),
                first,
                last,
                count,
                _droppedPendingAcceptedSincePreviousRender);
            _droppedPendingAcceptedSincePreviousRender = 0;
            scope = collector.BeginUi(attempt);
            if (!scope.IsNoOp)
            {
                _uiScopes[attempt.RenderSequence] = scope;
            }
            transferWork = collector.CapturePendingUiToScope(scope, accepted);
        }

        // Admission and scope bookkeeping are captured under the controller
        // gate, but event materialization/transfer runs after that gate has
        // been released. This prevents the combined UI/collector gates from
        // invoking the event factory or any downstream callback.
        collector.CompletePendingUiToScope(scope, transferWork);
        return attempt;
    }

    internal bool RecordUiInvalidationRequest(
        UiInvalidationTraceId identity,
        long requestSequence)
        => RecordUiInvalidationRequest(identity, requestSequence, token: null);

    internal bool RecordUiInvalidationRequest(
        UiInvalidationTraceId identity,
        long requestSequence,
        UiInvalidationAdmissionToken? token)
    {
        LabelPathDiagnosticCollector? collector;
        UiInvalidationAdmissionToken? effectiveToken = token;

        // Phase 1: capture/admit the canonical entry.  This is deliberately
        // separate from the sequence commit so retirement and Begin can win
        // the accepted-but-uncommitted interval without ever observing a
        // sequence of zero.
        lock (_gate)
        {
            collector = _labelPathCollector;
            if (collector is null
                || _disposed
                || (identity.ApplyEpoch != _epoch && token is not null))
            {
                if (effectiveToken is not null)
                {
                    RemoveAcceptedTokenLocked(effectiveToken);
                }
                return false;
            }

            if (effectiveToken is null)
            {
                effectiveToken = _acceptedInvalidations
                    .FirstOrDefault(item => item.Identity == identity)
                    .Token;
            }

            effectiveToken ??= collector.AdmitUiInvalidation(identity);
            if (effectiveToken is null
                || !ReferenceEquals(effectiveToken.Owner, collector)
                || effectiveToken.Identity != identity
                || effectiveToken.State != UiCanonicalEntryState.Accepted)
            {
                if (effectiveToken is not null)
                {
                    RemoveAcceptedTokenLocked(effectiveToken);
                }
                return false;
            }

            if (effectiveToken.RequestSequence is not null)
            {
                // A canonical request sequence is immutable. The caller will
                // still invalidate its visual surface, but this duplicate
                // request cannot rewrite the accepted entry.
                return false;
            }

            if (!_acceptedInvalidations.Any(item => ReferenceEquals(item.Token, effectiveToken)))
            {
                DropOldestAcceptedLocked(collector);
                _acceptedInvalidations.Enqueue((identity, 0, effectiveToken));
            }
        }

        // This observer is intentionally outside both gates.  It models the
        // real production boundary after admission/sequence allocation and
        // before CommitInvalidateRequest, allowing deterministic commit-vs-
        // retirement races without reentrant callbacks under a lock.
        UiCommitBeforeCollectorObserverForTesting?.Invoke();

        // Phase 2: commit the sequence at the same controller -> collector
        // lock order used by Begin/retirement.  Losing the race removes the
        // uncommitted queue entry and leaves the retirement event sequence
        // nullable; no stale zero is ever transferred.
        lock (_gate)
        {
            collector = _labelPathCollector;
            if (collector is null
                || _disposed
                || (identity.ApplyEpoch != _epoch && token is not null)
                || !ReferenceEquals(effectiveToken.Owner, collector)
                || effectiveToken.State != UiCanonicalEntryState.Accepted)
            {
                RemoveAcceptedTokenLocked(effectiveToken);
                return false;
            }

            if (effectiveToken.RequestSequence is not null)
            {
                // Another caller committed this canonical token while this
                // caller was outside the gate.  This is a duplicate no-op:
                // preserve the winner's queue entry and sequence.
                return false;
            }

            if (!collector.CommitUiInvalidation(effectiveToken, requestSequence))
            {
                RemoveAcceptedTokenLocked(effectiveToken);
                return false;
            }

            var snapshot = _acceptedInvalidations.ToArray();
            var index = Array.FindIndex(
                snapshot,
                item => ReferenceEquals(item.Token, effectiveToken));
            if (index >= 0 && effectiveToken.State == UiCanonicalEntryState.Accepted)
            {
                snapshot[index] = (snapshot[index].Identity, requestSequence, effectiveToken);
                _acceptedInvalidations.Clear();
                foreach (var item in snapshot)
                {
                    _acceptedInvalidations.Enqueue(item);
                }
            }

            return true;
        }
    }

    private void RemoveAcceptedTokenLocked(UiInvalidationAdmissionToken token)
    {
        if (_acceptedInvalidations.Count == 0)
        {
            return;
        }

        var retained = _acceptedInvalidations
            .Where(item => !ReferenceEquals(item.Token, token))
            .ToArray();
        _acceptedInvalidations.Clear();
        foreach (var item in retained)
        {
            _acceptedInvalidations.Enqueue(item);
        }
    }

    private void DropOldestAcceptedLocked(LabelPathDiagnosticCollector collector)
    {
        if (_acceptedInvalidations.Count < LabelPathDiagnosticCollector.MaxRetainedUiInvalidations)
        {
            return;
        }

        var dropped = _acceptedInvalidations.Dequeue();
        if (dropped.Token is { } droppedToken)
        {
            droppedToken.State = UiCanonicalEntryState.Dropped;
        }

        collector.DropPendingUiInvalidation(dropped.Identity);
        _droppedPendingAcceptedSincePreviousRender =
            Math.Min(int.MaxValue, _droppedPendingAcceptedSincePreviousRender + 1);
    }

    /// <summary>Creates the session-owned immutable frame for production UI rendering.</summary>
    internal FrameDrawPlan? TryCreateMapFramePlan(UiRenderAttemptId? renderAttempt = null)
    {
        LabelPathUiScope? uiScope = null;
        if (renderAttempt is { } capturedAttempt)
        {
            lock (_gate)
            {
                _uiScopes.Remove(capturedAttempt.RenderSequence, out uiScope);
            }
        }

        MapFrame? frame = null;
        var ownershipTransferred = false;
        try
        {
            // Existing operation tests install deterministic observers/factories;
            // keep their legacy stage contract isolated from the production path.
            if (FrameDrawOperation.TestingHooksActive || LabelPassFactoryForTesting is not null)
            {
                var legacyPlan = TryCreateFramePlan();
                if (renderAttempt is { } legacyAttempt)
                {
                    _labelPathCollector?.RecordUiRender(
                        legacyAttempt,
                        legacyPlan is null
                            ? LabelDiagnosticOutcome.NoFrame
                            : LabelDiagnosticOutcome.Accepted,
                        legacyPlan is null
                            ? LabelDiagnosticReason.FrameUnavailable
                            : legacyAttempt.InvalidateCount > 0
                                ? LabelDiagnosticReason.Coalesced
                                : LabelDiagnosticReason.ExternalRender);
                }

                uiScope?.Complete();
                uiScope = null;
                return legacyPlan;
            }

            LabelPathDiagnosticCollector? collector;
            long capturedEpoch;
            IMvtTileSource? capturedSource;
            CompiledStyle? capturedStyle;
            lock (_gate)
            {
                collector = _labelPathCollector;
                capturedEpoch = _epoch;
                capturedSource = _source;
                capturedStyle = _style;
            }

            // Session/frame construction can run planner, lease, and
            // diagnostic code.  Do not invoke it while the controller gate is
            // held: a diagnostic callback is allowed to re-enter controller
            // APIs, and the controller gate is only for state capture.
            var noFrame = capturedSource is null || capturedStyle is null;
            if (!noFrame)
            {
                frame = _session.TryAcquireFrame();
                noFrame = frame is null;
            }

            if (!noFrame && frame is not null)
            {
                var stale = false;
                lock (_gate)
                {
                    stale = _disposed
                        || !_attached
                        || _epoch != capturedEpoch
                        || !ReferenceEquals(_source, capturedSource)
                        || !ReferenceEquals(_style, capturedStyle);
                }

                if (stale)
                {
                    frame.Dispose();
                    frame = null;
                    noFrame = true;
                }
            }

            if (noFrame || frame is null)
            {
                if (renderAttempt is { } unavailableAttempt)
                {
                    collector?.RecordUiRender(
                        unavailableAttempt,
                        LabelDiagnosticOutcome.NoFrame,
                        LabelDiagnosticReason.FrameUnavailable);
                }

                uiScope?.Complete();
                uiScope = null;
                return null;
            }

            if (renderAttempt is { } attempt)
            {
                if (frame.HostingFrame is { } hostingFrame)
                {
                    collector?.AttachUiFrameEnvelope(
                        new UiFrameEnvelopeId(attempt, hostingFrame),
                        attempt.DroppedPendingAcceptedSincePreviousRender);
                }
                collector?.RecordUiRender(
                    attempt,
                    LabelDiagnosticOutcome.Accepted,
                    attempt.InvalidateCount > 0
                        ? LabelDiagnosticReason.Coalesced
                        : LabelDiagnosticReason.ExternalRender,
                    frame.HostingFrame,
                    detail: "map frame submitted");
            }

            var operation = new FrameDrawOperation(frame, renderAttempt, uiScope);
            var result = new FrameDrawPlan(operation, frame);
            ownershipTransferred = true;
            uiScope = null;
            frame = null;
            return result;
        }
        catch
        {
            uiScope?.Abort();
            if (!ownershipTransferred)
            {
                frame?.Dispose();
            }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? readyMonitor;
        Task[] tileVisibilityPolls;
        Task sessionDispose;
        UiRetirementCapture? retirement = null;
        IR0InternalEventQueue? retiredCorrelationQueue = null;
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                _attached = false;
                retiredCorrelationQueue = RetirePendingR0CameraRequestLocked();
                checked { _epoch++; }
                retirement = RetireUiStateLocked(LabelDiagnosticReason.RejectedStaleEpoch);
                ClearTileVisibilityLocked();
                _currentHandle = null;
                _coordinator = null;
                _frameAdapter.ClearRuntime();
            }

            readyMonitor = _readyMonitorTask;
            RemoveCompletedTileVisibilityPollsLocked();
            tileVisibilityPolls = _tileVisibilityPollTasks.ToArray();
        }

        if (retiredCorrelationQueue is not null)
            R0InternalEvent.RecordRequestCorrelationLossNoThrow(retiredCorrelationQueue);
        ApplyUiRetirement(retirement);

        // Cancel the session-owned ready monitor/coordinator before awaiting
        // the adapter's view of that monitor.  The session is the lifecycle
        // owner; awaiting the adapter monitor first would deadlock on a source
        // that is still waiting for its session cancellation token.
        sessionDispose = _session.DisposeAsync().AsTask();

        if (readyMonitor is not null)
        {
            await readyMonitor.ConfigureAwait(false);
        }

        if (tileVisibilityPolls.Length > 0)
        {
            await Task.WhenAll(tileVisibilityPolls).ConfigureAwait(false);
        }

        await sessionDispose.ConfigureAwait(false);
    }

    private void SyncSessionLocked(TileVisibilityResetMode resetMode)
    {
        var bridge = _sessionBridge!;
        var presentation = bridge.PresentationSnapshot;
        var previousHandle = _currentHandle;
        var previousPresentationRevision = _presentationRevision;
        _currentHandle = presentation.SubmittedHandleObject as TileSnapshotHandle<SkiaPreparedTile>;
        _coordinator = presentation.CoordinatorObject as TileLoadCoordinator<SkiaPreparedTile>;
        _targetPlacements = presentation.TargetPlacements.ToArray();
        _placements = presentation.DrawablePlacements
            .Select(static item => item.Placement)
            .ToArray();
        _presentationRevision = presentation.PresentationRevision;
        _coverageCamera = _targetPlacements.Count == 0 ? null : _viewport.Camera;

        var sessionRuntime = presentation.RuntimeObject as SymbolPreparationRuntime;
        if (!ReferenceEquals(sessionRuntime, _frameAdapter.Runtime))
        {
            _frameAdapter.SetRuntime(sessionRuntime, LabelPassFactoryForTesting);
        }

        if (ReferenceEquals(previousHandle, _currentHandle))
        {
            if (previousPresentationRevision != _presentationRevision
                && _tileVisibilityDiagnosticsEnabled
                && _currentHandle is not null
                && _coordinator is not null)
            {
                ApplyTileVisibilityCaptureLocked(_currentHandle, _coordinator);
            }
            return;
        }

        CancelReadyMonitorLocked();
        if (_currentHandle is null || _coordinator is null || _source is null || _style is null)
        {
            ClearTileVisibilityLocked();
            return;
        }

        checked { _submitCount++; }
        if (resetMode == TileVisibilityResetMode.FreshInitialize)
        {
            FreshInitializeTileVisibilityLocked(_currentHandle, _coordinator);
        }
        else
        {
            ReconcileTileVisibilityLocked(_currentHandle, _coordinator);
        }

        StartReadyMonitorLocked(
            _currentHandle,
            _source,
            _style,
            _targetPlacements.Select(static placement => placement.Tile).Distinct().ToArray());
    }

    private void SyncRuntimeTestPassLocked()
    {
        var runtime = _sessionBridge?.RuntimeObject as SymbolPreparationRuntime;
        _frameAdapter.SetRuntime(runtime, LabelPassFactoryForTesting);
    }

    private void OnSessionFrameObserved(IReadOnlyList<MapSessionFrameObservation> observations)
    {
        lock (_gate)
        {
            if (!_tileVisibilityDiagnosticsEnabled || _currentHandle is null)
            {
                return;
            }

            var converted = observations
                .Select(static observation => new TileVisibilityFrameObservation(
                    observation.Placement,
                    observation.Outcome,
                    observation.Included))
                .ToArray();
            ApplyTileVisibilityFrameLocked(_currentHandle, converted);
        }
    }

    private void OnSessionFrameInvalidated(object? sender, MapFrameInvalidatedEventArgs args)
    {
        Action<ReadyNotification>? callback;
        TileSnapshotHandle<SkiaPreparedTile>? handle;
        IMvtTileSource? source;
        CompiledStyle? style;
        long notificationEpoch;
        UiInvalidationTraceId? invalidation = null;
        UiInvalidationTraceId? rejected = null;
        lock (_gate)
        {
            var bridge = _sessionBridge!;
            var diagnosticsEnabled = _labelPathCollector is not null;
            SyncSessionLocked(TileVisibilityResetMode.ReconcileSameContext);
            if (_disposed
                || !_attached
                || _currentHandle is not { } current
                || args.Generation != bridge.Generation
                || args.SubmissionRevision != bridge.SubmissionRevision)
            {
                if (diagnosticsEnabled)
                {
                    rejected = new UiInvalidationTraceId(
                        _diagnosticControllerInstanceId,
                        _epoch,
                        checked(++_readyNotificationSequence),
                        _epoch,
                        _currentHandle?.Generation ?? 0,
                        args.Generation,
                        args.SubmissionRevision);
                }
                callback = null;
                handle = null;
                source = null;
                style = null;
                notificationEpoch = _epoch;
            }
            else
            {
                callback = _readyNotification;
                handle = current;
                source = _source;
                style = _style;
                notificationEpoch = _epoch;
                if (diagnosticsEnabled)
                {
                    invalidation = new UiInvalidationTraceId(
                        _diagnosticControllerInstanceId,
                        _epoch,
                        checked(++_readyNotificationSequence),
                        notificationEpoch,
                        handle.Generation,
                        args.Generation,
                        args.SubmissionRevision);
                }
            }
        }

        if (rejected is { } rejectedIdentity)
        {
            _labelPathCollector?.RecordUiInvalidation(
                rejectedIdentity,
                LabelDiagnosticOutcome.Rejected,
                LabelDiagnosticReason.RejectedStaleRevision,
                detail: "session frame invalidation stale");
            return;
        }

        if (callback is null || handle is null || source is null || style is null)
        {
            return;
        }

        try
        {
            callback(new ReadyNotification(notificationEpoch, handle, source, style, invalidation));
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            Debug.WriteLine($"Ready notification callback failed: {exception}");
        }
    }

    private void UpdateSourceStyleDiagnosticLocked() =>
        _sourceStyleDiagnostic = ComputeSourceStyleDiagnostic(_source, _style);

    private static string? ComputeSourceStyleDiagnostic(
        IMvtTileSource? source,
        CompiledStyle? style)
    {
        if (source is null || style is null)
        {
            return null;
        }

        var sourceId = source.Descriptor.Id;
        if (style.Layers.Any(layer =>
                string.Equals(layer.SourceId, sourceId, StringComparison.Ordinal)))
        {
            return null;
        }

        var layerSourceIds = OrderedUniqueIds(style.Layers.Select(static layer => layer.SourceId));
        var declaredSourceIds = OrderedUniqueIds(style.Sources.Select(static declaration => declaration.Id));
        var layerPart = layerSourceIds.Count == 0
            ? "The style has no layers."
            : $"Layer source ids: {string.Join(", ", layerSourceIds.Select(Quote))}.";
        var declaredPart = declaredSourceIds.Count == 0
            ? "The style declares no sources."
            : $"Declared source ids: {string.Join(", ", declaredSourceIds.Select(Quote))}.";

        return $"Source {Quote(sourceId)} has no matching style layers. {layerPart} {declaredPart}";
    }

    private static List<string> OrderedUniqueIds(IEnumerable<string> source)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        foreach (var id in source)
        {
            if (seen.Add(id))
            {
                ordered.Add(id);
            }
        }

        return ordered;
    }

    private static string Quote(string id) =>
        "\"" + JavaScriptEncoder.UnsafeRelaxedJsonEscaping.Encode(id) + "\"";

    /// <summary>Moves all accepted UI work out of the current epoch.</summary>
    private UiRetirementCapture RetireUiStateLocked(LabelDiagnosticReason reason)
    {
        var capture = new UiRetirementCapture(
            _labelPathCollector,
            Array.Empty<UiRetirementWork>(),
            _uiScopes.Values.ToArray(),
            reason,
            _epoch,
            _droppedPendingAcceptedSincePreviousRender);

        // Linearize each canonical pending entry with the controller
        // transition before releasing the gate. The collector captures only
        // state and a reserved terminal sequence here; event construction
        // and completion are performed by ApplyUiRetirement after the gate.
        if (capture.Collector is { } collector)
        {
            var works = new List<UiRetirementWork>(_acceptedInvalidations.Count);
            foreach (var item in _acceptedInvalidations)
            {
                if (collector.CaptureUiInvalidationRetirement(
                        item.Identity,
                        item.Token?.RequestSequence,
                        reason,
                        out var work))
                {
                    works.Add(work);
                }
                else if (item.Token is not null)
                {
                    item.Token.State = UiCanonicalEntryState.Retired;
                }
            }

            capture = capture with { Invalidations = works.ToArray() };
        }

        _acceptedInvalidations.Clear();
        _uiScopes.Clear();
        _droppedPendingAcceptedSincePreviousRender = 0;
        return capture;
    }

    private static void ApplyUiRetirement(UiRetirementCapture? capture)
    {
        if (capture is null) return;
        if (capture.Collector is { } collector)
        {
            foreach (var item in capture.Invalidations)
            {
                collector.CompleteUiInvalidationRetirement(item);
            }

            collector.RecordUiRetirement(
                capture.Reason,
                capture.Epoch,
                capture.DroppedPendingAccepted);
        }

        foreach (var scope in capture.Scopes)
        {
            scope.Abort();
        }
    }

    private void FreshInitializeTileVisibilityLocked(
        TileSnapshotHandle<SkiaPreparedTile> handle,
        TileLoadCoordinator<SkiaPreparedTile> coordinator)
    {
        if (!_tileVisibilityDiagnosticsEnabled)
        {
            return;
        }

        CancelTileVisibilityPollLocked();
        var now = _timeProvider.GetUtcNow();
        var reducer = _tileVisibilityReducer ??= new TileVisibilityReducer();
        reducer.FreshInitialize(
            _submitCount,
            handle.Generation,
            _targetPlacements,
            now,
            _coverageCamera);
        var capture = coordinator.CaptureWorkDiagnostics(handle);
        if (capture is not null)
        {
            _ = reducer.ApplyCapture(capture, _timeProvider.GetUtcNow());
        }

        PublishTileVisibilityLocked(reducer.Snapshot, handle);
        StartTileVisibilityPollLocked(handle, coordinator);
    }

    private void ReconcileTileVisibilityLocked(
        TileSnapshotHandle<SkiaPreparedTile> handle,
        TileLoadCoordinator<SkiaPreparedTile> coordinator)
    {
        if (!_tileVisibilityDiagnosticsEnabled)
        {
            return;
        }

        CancelTileVisibilityPollLocked();
        var now = _timeProvider.GetUtcNow();
        var reducer = _tileVisibilityReducer ??= new TileVisibilityReducer();
        var capture = coordinator.CaptureWorkDiagnostics(handle);
        if (capture is null)
        {
            reducer.FreshInitialize(
                _submitCount,
                handle.Generation,
                _targetPlacements,
                now,
                _coverageCamera);
        }
        else
        {
            reducer.ReconcileSameContext(
                _submitCount,
                handle.Generation,
                _targetPlacements,
                capture,
                now,
                _coverageCamera);
        }

        PublishTileVisibilityLocked(reducer.Snapshot, handle);
        StartTileVisibilityPollLocked(handle, coordinator);
    }

    private void ApplyTileVisibilityCaptureLocked(
        TileSnapshotHandle<SkiaPreparedTile> handle,
        TileLoadCoordinator<SkiaPreparedTile> coordinator)
    {
        if (!_tileVisibilityDiagnosticsEnabled
            || !ReferenceEquals(_currentHandle, handle)
            || !ReferenceEquals(_coordinator, coordinator))
        {
            return;
        }

        var capture = coordinator.CaptureWorkDiagnostics(handle);
        if (capture is null)
        {
            return;
        }

        var reducer = _tileVisibilityReducer!;
        var snapshot = reducer.ApplyCapture(capture, _timeProvider.GetUtcNow());
        if (snapshot is not null)
        {
            PublishTileVisibilityLocked(snapshot, handle);
        }

        if (!reducer.HasPendingEntries())
        {
            CancelTileVisibilityPollLocked();
        }
    }

    private void ApplyTileVisibilityOutcomeLocked(
        ReadyMonitor monitor,
        TileId tile,
        TileLoadOutcome outcome)
    {
        if (!_tileVisibilityDiagnosticsEnabled
            || !IsCurrentReadyNotificationLocked(
                monitor.Epoch,
                monitor.Handle,
                monitor.Source,
                monitor.Style))
        {
            return;
        }

        var reducer = _tileVisibilityReducer!;
        var snapshot = reducer.ApplyOutcome(
            tile,
            outcome,
            _timeProvider.GetUtcNow());
        if (snapshot is not null)
        {
            PublishTileVisibilityLocked(snapshot, monitor.Handle);
        }

        if (!reducer.HasPendingEntries())
        {
            CancelTileVisibilityPollLocked();
        }
    }

    private void ApplyTileVisibilityFrameLocked(
        TileSnapshotHandle<SkiaPreparedTile> handle,
        IReadOnlyList<TileVisibilityFrameObservation> observations)
    {
        if (!_tileVisibilityDiagnosticsEnabled
            || !ReferenceEquals(_currentHandle, handle))
        {
            return;
        }

        var reducer = _tileVisibilityReducer!;
        var snapshot = reducer.ApplyFrame(
            observations,
            _timeProvider.GetUtcNow());
        if (snapshot is not null)
        {
            PublishTileVisibilityLocked(snapshot, handle);
        }

        if (!reducer.HasPendingEntries())
        {
            CancelTileVisibilityPollLocked();
        }
    }

    private void PublishTileVisibilityLocked(
        TileVisibilitySnapshot? snapshot,
        TileSnapshotHandle<SkiaPreparedTile>? handle)
    {
        if (ReferenceEquals(_tileVisibilitySnapshot, snapshot))
        {
            return;
        }

        _tileVisibilitySnapshot = snapshot;
        checked { _tileVisibilityRevision++; }
        var callback = _tileVisibilityNotification;
        if (callback is null)
        {
            return;
        }

        try
        {
            callback(new TileVisibilityNotification(
                _epoch,
                _tileVisibilityRevision,
                handle,
                snapshot));
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            Debug.WriteLine($"Tile visibility notification callback failed: {exception}");
        }
    }

    private void ClearTileVisibilityLocked()
    {
        _tileVisibilityReducer?.Clear();
        _tileVisibilityReducer = null;
        if (_tileVisibilitySnapshot is null)
        {
            return;
        }

        PublishTileVisibilityLocked(snapshot: null, handle: null);
    }

    private void StartTileVisibilityPollLocked(
        TileSnapshotHandle<SkiaPreparedTile> handle,
        TileLoadCoordinator<SkiaPreparedTile> coordinator)
    {
        if (!_tileVisibilityDiagnosticsEnabled
            || _tileVisibilityReducer is null
            || !_tileVisibilityReducer.HasPendingEntries())
        {
            return;
        }

        RemoveCompletedTileVisibilityPollsLocked();
        CancelTileVisibilityPollLocked();
        var cancellation = new CancellationTokenSource();
        var poll = new TileVisibilityPoll(
            _epoch,
            handle,
            coordinator,
            cancellation);
        var task = Task.Run(() => TileVisibilityPollAsync(poll));
        _tileVisibilityPollTasks.Add(task);
        _tileVisibilityPollCts = cancellation;
        _tileVisibilityPollTask = task;
        _ = task.ContinueWith(
            completed => CompleteTileVisibilityPoll(completed, cancellation),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void CancelTileVisibilityPollLocked()
    {
        try
        {
            _tileVisibilityPollCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Completion owns disposal; concurrent cancellation is harmless.
        }
    }

    private void CompleteTileVisibilityPoll(
        Task completed,
        CancellationTokenSource cancellation)
    {
        _ = completed.Exception;
        lock (_gate)
        {
            _tileVisibilityPollTasks.Remove(completed);
            if (ReferenceEquals(_tileVisibilityPollTask, completed))
            {
                _tileVisibilityPollTask = null;
                if (ReferenceEquals(_tileVisibilityPollCts, cancellation))
                {
                    _tileVisibilityPollCts = null;
                }
            }
        }

        cancellation.Dispose();
    }

    private void RemoveCompletedTileVisibilityPollsLocked()
    {
        _tileVisibilityPollTasks.RemoveAll(static task => task.IsCompleted);
        if (_tileVisibilityPollTask is { IsCompleted: true })
        {
            _tileVisibilityPollTask = null;
            _tileVisibilityPollCts = null;
        }
    }

    private async Task TileVisibilityPollAsync(TileVisibilityPoll poll)
    {
        try
        {
            using var timer = new PeriodicTimer(TileVisibilityPollInterval, _timeProvider);
            while (await timer.WaitForNextTickAsync(poll.Cancellation.Token).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    if (!_tileVisibilityDiagnosticsEnabled
                        || !ReferenceEquals(_currentHandle, poll.Handle)
                        || !ReferenceEquals(_coordinator, poll.Coordinator)
                        || _epoch != poll.Epoch)
                    {
                        return;
                    }

                    ApplyTileVisibilityCaptureLocked(poll.Handle, poll.Coordinator);
                    if (_tileVisibilityReducer is null
                        || !_tileVisibilityReducer.HasPendingEntries())
                    {
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (poll.Cancellation.IsCancellationRequested)
        {
            // Disable, supersede, detach, and dispose all cancel the poll.
        }
    }

    private void EnsureCoordinatorLocked()
    {
        SyncSessionLocked(TileVisibilityResetMode.ReconcileSameContext);
    }

    private void StopCoordinatorLocked()
    {
        CancelReadyMonitorLocked();
        CancelTileVisibilityPollLocked();
        ClearTileVisibilityLocked();
        _coverageCamera = null;
        _coordinator = null;
    }

    private void RetireRuntimeOwnerLocked()
    {
        _frameAdapter.ClearRuntime();
    }

    internal bool IsCurrentRuntimeGeneration(long generation)
    {
        lock (_gate)
        {
            return !_disposed
                && _sessionBridge?.RuntimeObject is not null
                && _runtimeGeneration == generation;
        }
    }

    private void StartReadyMonitorLocked(
        TileSnapshotHandle<SkiaPreparedTile> handle,
        IMvtTileSource source,
        CompiledStyle style,
        IReadOnlyList<TileId> tiles)
    {
        CancelReadyMonitorLocked();
        var cancellation = new CancellationTokenSource();
        var monitor = new ReadyMonitor(
            _epoch,
            handle,
            source,
            style,
            tiles,
            cancellation);
        var task = Task.Run(() => MonitorReadyAsync(monitor));
        _readyMonitorCts = cancellation;
        _readyMonitorTask = task;
        _ = task.ContinueWith(
            completed => CompleteReadyMonitor(completed, cancellation),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void CancelReadyMonitorLocked()
    {
        try
        {
            _readyMonitorCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Completion owns disposal; a concurrent cancellation is harmless.
        }
    }

    private void CompleteReadyMonitor(Task completed, CancellationTokenSource cancellation)
    {
        _ = completed.Exception;
        lock (_gate)
        {
            if (ReferenceEquals(_readyMonitorTask, completed))
            {
                _readyMonitorTask = null;
                if (ReferenceEquals(_readyMonitorCts, cancellation))
                {
                    _readyMonitorCts = null;
                }
            }
        }

        cancellation.Dispose();
    }

    private Task MonitorReadyAsync(ReadyMonitor monitor)
    {
        bool diagnosticsEnabled;
        lock (_gate)
        {
            diagnosticsEnabled = _tileVisibilityDiagnosticsEnabled;
        }

        if (!diagnosticsEnabled)
        {
            ObserveTileVisibilityMonitorPath(diagnosticsEnabled);
            return MonitorReadyWithoutDiagnosticsAsync(monitor);
        }

        ObserveTileVisibilityMonitorPath(diagnosticsEnabled);
        return MonitorReadyWithDiagnosticsAsync(monitor);
    }

    private void ObserveTileVisibilityMonitorPath(bool diagnosticsEnabled)
    {
        var observer = _tileVisibilityMonitorPathObserver;
        if (observer is null)
        {
            return;
        }

        try
        {
            observer(diagnosticsEnabled);
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            Debug.WriteLine($"Tile visibility monitor path observer failed: {exception}");
        }
    }

    private async Task MonitorReadyWithoutDiagnosticsAsync(ReadyMonitor monitor)
    {
        var pendingTasks = new List<Task<TileLoadOutcome>>(monitor.Tiles.Count);
        foreach (var tile in monitor.Tiles)
        {
            pendingTasks.Add(
                WaitForOutcomeAsync(monitor.Handle, tile, monitor.Cancellation.Token));
        }

        while (pendingTasks.Count > 0)
        {
            var completedTask = await Task.WhenAny(pendingTasks).ConfigureAwait(false);
            pendingTasks.Remove(completedTask);

            try
            {
                var outcome = await completedTask.ConfigureAwait(false);
                if (outcome.Kind == TileLoadOutcomeKind.Ready)
                {
                    NotifyReady(monitor);
                }
            }
            catch (OperationCanceledException) when (monitor.Cancellation.IsCancellationRequested)
            {
                // A superseded snapshot cancels its monitor. Drain the other
                // waiters so every task is observed before this monitor exits.
            }
            catch (Exception exception) when (!IsProcessFatal(exception))
            {
                Debug.WriteLine($"Ready notification monitor failed: {exception}");
            }
        }
    }

    private async Task MonitorReadyWithDiagnosticsAsync(ReadyMonitor monitor)
    {
        var pendingTasks = new List<Task<TileLoadOutcome>>(monitor.Tiles.Count);
        var pendingTiles = new List<TileId>(monitor.Tiles.Count);
        foreach (var tile in monitor.Tiles)
        {
            pendingTasks.Add(
                WaitForOutcomeAsync(monitor.Handle, tile, monitor.Cancellation.Token));
            pendingTiles.Add(tile);
        }

        while (pendingTasks.Count > 0)
        {
            var completedTask = await Task.WhenAny(pendingTasks).ConfigureAwait(false);
            var completedIndex = pendingTasks.IndexOf(completedTask);
            var completedTile = pendingTiles[completedIndex];
            pendingTasks.RemoveAt(completedIndex);
            pendingTiles.RemoveAt(completedIndex);

            try
            {
                var outcome = await completedTask.ConfigureAwait(false);
                lock (_gate)
                {
                    ApplyTileVisibilityOutcomeLocked(monitor, completedTile, outcome);
                }
                if (outcome.Kind == TileLoadOutcomeKind.Ready)
                {
                    NotifyReady(monitor);
                }
            }
            catch (OperationCanceledException) when (monitor.Cancellation.IsCancellationRequested)
            {
                // A superseded snapshot cancels its monitor. Drain the other
                // waiters so every task is observed before this monitor exits.
            }
            catch (Exception exception) when (!IsProcessFatal(exception))
            {
                Debug.WriteLine($"Ready notification monitor failed: {exception}");
            }
        }
    }

    private static async Task<TileLoadOutcome> WaitForOutcomeAsync(
        TileSnapshotHandle<SkiaPreparedTile> handle,
        TileId tile,
        CancellationToken cancellationToken) =>
        await handle.WaitForOutcomeAsync(tile, cancellationToken).ConfigureAwait(false);

    private void NotifyReady(ReadyMonitor monitor)
    {
        Action<ReadyNotification>? callback;
        UiInvalidationTraceId? invalidation = null;
        UiInvalidationTraceId? rejected = null;
        lock (_gate)
        {
            var diagnosticsEnabled = _labelPathCollector is not null;
            if (!IsCurrentReadyNotificationLocked(monitor.Epoch, monitor.Handle, monitor.Source, monitor.Style))
            {
                if (diagnosticsEnabled)
                {
                    rejected = new UiInvalidationTraceId(
                        _diagnosticControllerInstanceId,
                        monitor.Epoch,
                        checked(++_readyNotificationSequence),
                        monitor.Epoch,
                        monitor.Handle.Generation,
                        _sessionBridge?.Generation ?? 0,
                        _sessionBridge?.SubmissionRevision ?? 0);
                }
                callback = null;
            }
            else
            {
                callback = _readyNotification;
                if (diagnosticsEnabled)
                {
                    invalidation = new UiInvalidationTraceId(
                    _diagnosticControllerInstanceId,
                    monitor.Epoch,
                    checked(++_readyNotificationSequence),
                    monitor.Epoch,
                    monitor.Handle.Generation,
                    _sessionBridge?.Generation ?? 0,
                    _sessionBridge?.SubmissionRevision ?? 0);
                }
            }
        }

        if (rejected is { } rejectedIdentity)
        {
            _labelPathCollector?.RecordUiInvalidation(
                rejectedIdentity,
                LabelDiagnosticOutcome.Rejected,
                LabelDiagnosticReason.RejectedStaleEpoch,
                detail: "ready monitor stale");
            return;
        }

        if (callback is null)
        {
            return;
        }

        try
        {
            callback(new ReadyNotification(
                monitor.Epoch,
                monitor.Handle,
                monitor.Source,
                monitor.Style,
                invalidation));
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            Debug.WriteLine($"Ready notification callback failed: {exception}");
        }
    }

    internal bool IsCurrentReadyNotification(ReadyNotification notification)
    {
        lock (_gate)
        {
            return IsCurrentReadyNotificationLocked(
                notification.Epoch,
                notification.Handle,
                notification.Source,
                notification.Style);
        }
    }

    /// <summary>
    /// Atomically validates a ready notification and admits its canonical UI
    /// invalidation.  The returned token is consumed by request/commit; the
    /// rejection path never enters the pending queue.
    /// </summary>
    internal bool TryAcceptReadyNotification(
        ReadyNotification notification,
        out UiInvalidationAdmissionToken? admission)
    {
        LabelPathDiagnosticCollector? collector;
        UiInvalidationTraceId? rejected = null;
        LabelDiagnosticReason rejectionReason = LabelDiagnosticReason.RejectedStaleRevision;
        lock (_gate)
        {
            collector = _labelPathCollector;
            if (!IsCurrentReadyNotificationLocked(
                    notification.Epoch,
                    notification.Handle,
                    notification.Source,
                    notification.Style))
            {
                if (notification.Invalidation is { } identity)
                {
                    rejected = identity with { ApplyEpoch = _epoch };
                    rejectionReason = ResolveReadyRejectionReasonLocked(notification);
                }

                admission = null;
            }
            else if (notification.Invalidation is not { } acceptedIdentity
                || collector is null)
            {
                admission = null;
            }
            else
            {
                var appliedIdentity = acceptedIdentity with { ApplyEpoch = _epoch };
                if (_acceptedInvalidations.Any(item => item.Identity == appliedIdentity))
                {
                    admission = null;
                    rejected = appliedIdentity;
                    rejectionReason = LabelDiagnosticReason.RejectedStaleRevision;
                }
                else
                {
                    DropOldestAcceptedLocked(collector);
                    admission = collector.AdmitUiInvalidation(appliedIdentity);
                    if (admission is null)
                    {
                        rejected = appliedIdentity;
                        rejectionReason = LabelDiagnosticReason.RejectedStaleRevision;
                    }
                    else
                    {
                        _acceptedInvalidations.Enqueue((
                            appliedIdentity,
                            0,
                            admission));
                    }
                }
            }
        }

        if (rejected is { } rejectedIdentity)
        {
            collector?.RecordUiInvalidation(
                rejectedIdentity,
                LabelDiagnosticOutcome.Rejected,
                rejectionReason,
                detail: "ready notification rejected at apply");
            return false;
        }

        return true;
    }

    internal void RecordReadyNotificationResult(
        ReadyNotification notification,
        bool accepted)
    {
        if (notification.Invalidation is not { } identity)
        {
            return;
        }

        var reason = LabelDiagnosticReason.RejectedStaleRevision;
        if (!accepted)
        {
            lock (_gate)
            {
                reason = notification.Epoch != _epoch
                    ? LabelDiagnosticReason.RejectedStaleEpoch
                    : !_attached || !ReferenceEquals(_currentHandle, notification.Handle)
                        ? LabelDiagnosticReason.RejectedStaleHandle
                        : !ReferenceEquals(_source, notification.Source)
                            ? LabelDiagnosticReason.RejectedStaleSource
                            : !ReferenceEquals(_style, notification.Style)
                                ? LabelDiagnosticReason.RejectedStaleStyle
                                : LabelDiagnosticReason.RejectedStaleRevision;
            }
        }

        _labelPathCollector?.RecordUiInvalidation(
            identity,
            accepted ? LabelDiagnosticOutcome.Accepted : LabelDiagnosticOutcome.Rejected,
            accepted ? LabelDiagnosticReason.AcceptedNotification : reason,
            detail: accepted
                ? "ready notification accepted"
                : "ready notification rejected at apply");
    }

    private LabelDiagnosticReason ResolveReadyRejectionReasonLocked(ReadyNotification notification) =>
        notification.Epoch != _epoch
            ? LabelDiagnosticReason.RejectedStaleEpoch
            : !_attached || !ReferenceEquals(_currentHandle, notification.Handle)
                ? LabelDiagnosticReason.RejectedStaleHandle
                : !ReferenceEquals(_source, notification.Source)
                    ? LabelDiagnosticReason.RejectedStaleSource
                    : !ReferenceEquals(_style, notification.Style)
                        ? LabelDiagnosticReason.RejectedStaleStyle
                        : LabelDiagnosticReason.RejectedStaleRevision;

    internal bool IsCurrentTileVisibilityNotification(TileVisibilityNotification notification)
    {
        lock (_gate)
        {
            if (notification.Snapshot is null)
            {
                return notification.Epoch == _epoch
                    && notification.Handle is null;
            }

            return notification.Epoch == _epoch
                && !_disposed
                && ReferenceEquals(_currentHandle, notification.Handle);
        }
    }

    private bool IsCurrentReadyNotificationLocked(
        long epoch,
        TileSnapshotHandle<SkiaPreparedTile> handle,
        IMvtTileSource source,
        CompiledStyle style) =>
        !_disposed
        && _attached
        && _epoch == epoch
        && ReferenceEquals(_currentHandle, handle)
        && ReferenceEquals(_source, source)
        && ReferenceEquals(_style, style);

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or BadImageFormatException;

    private sealed class ReadyMonitor
    {
        internal ReadyMonitor(
            long epoch,
            TileSnapshotHandle<SkiaPreparedTile> handle,
            IMvtTileSource source,
            CompiledStyle style,
            IReadOnlyList<TileId> tiles,
            CancellationTokenSource cancellation)
        {
            Epoch = epoch;
            Handle = handle;
            Source = source;
            Style = style;
            Tiles = tiles;
            Cancellation = cancellation;
        }

        internal long Epoch { get; }
        internal TileSnapshotHandle<SkiaPreparedTile> Handle { get; }
        internal IMvtTileSource Source { get; }
        internal CompiledStyle Style { get; }
        internal IReadOnlyList<TileId> Tiles { get; }
        internal CancellationTokenSource Cancellation { get; }
    }

    private sealed class TileVisibilityPoll
    {
        internal TileVisibilityPoll(
            long epoch,
            TileSnapshotHandle<SkiaPreparedTile> handle,
            TileLoadCoordinator<SkiaPreparedTile> coordinator,
            CancellationTokenSource cancellation)
        {
            Epoch = epoch;
            Handle = handle;
            Coordinator = coordinator;
            Cancellation = cancellation;
        }

        internal long Epoch { get; }
        internal TileSnapshotHandle<SkiaPreparedTile> Handle { get; }
        internal TileLoadCoordinator<SkiaPreparedTile> Coordinator { get; }
        internal CancellationTokenSource Cancellation { get; }
    }

    private void RemoveCompletedShutdownsLocked()
    {
        _shutdownTasks.RemoveAll(static task => task.IsCompleted);
    }

    private void ThrowIfDisposedLocked()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(MapController));
        }
    }
}

/// <summary>Immutable operation plus the lease set adopted by that operation.</summary>
internal sealed class FrameDrawPlan
{
    private readonly MapFrame? _mapFrame;

    internal FrameDrawPlan(
        FrameDrawOperation operation,
        IEnumerable<PreparedTileLease<SkiaPreparedTile>> leases)
    {
        Operation = operation;
        Leases = leases.ToArray();
    }

    internal FrameDrawPlan(FrameDrawOperation operation, MapFrame mapFrame)
    {
        Operation = operation ?? throw new ArgumentNullException(nameof(operation));
        _mapFrame = mapFrame ?? throw new ArgumentNullException(nameof(mapFrame));
        Leases = Array.Empty<PreparedTileLease<SkiaPreparedTile>>();
    }

    internal FrameDrawOperation Operation { get; }
    internal IReadOnlyList<PreparedTileLease<SkiaPreparedTile>> Leases { get; }

    internal void DisposeLeases()
    {
        if (_mapFrame is not null)
        {
            Operation.Dispose();
            return;
        }

        foreach (var lease in Leases)
        {
            lease.Dispose();
        }
    }
}
