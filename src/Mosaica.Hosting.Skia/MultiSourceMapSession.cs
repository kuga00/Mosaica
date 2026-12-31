using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using System.Runtime.ExceptionServices;

using Mosaica.Control;

namespace Mosaica.Hosting.Skia;

internal sealed class MultiSourceMapSession : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly SkiaTileRenderer _renderer;
    private readonly TileLayerPresentationContext? _tileLayerContext;
    internal TileLayerPresentationContext? TileLayerContextForTesting => _tileLayerContext;
    private readonly GeometryRasterCache _geometryRasterCache;
    private readonly GeometryRasterBuilder _geometryRasterBuilder;
    private readonly object _geometryCacheGenerationGate = new();
    private long _geometryCacheGeneration;
    private bool _geometryCacheDisposed;
    private readonly TileLoadCoordinatorOptions? _coordinatorOptions;
    private readonly GlyphAssetManagerOptions? _glyphOptions;
    private readonly SpriteAssetManagerOptions? _spriteOptions;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Task> _retirements = [];
    private readonly Dictionary<Task, OwnedMapContent> _ownedBranchRetirements = [];
    private OwnedMapContent? _contentOwner;
    private OwnedMapContent.AsyncLease? _contentLease;
    private Exception? _firstRetirementFault;
    private Task? _lastRetirementCompletionForTesting;
    private Task? _lastRetirementTrackingCompletionForTesting;
    private SourceTileBranch[] _branches = [];
    private Task[] _branchMonitorTasks = [];
    private readonly Dictionary<Task, BranchMonitor> _liveBranchMonitors = [];
    private Exception? _firstBranchMonitorFault;
    internal Action<long>? BeforeBranchMonitorAdmissionForTesting { get; set; }
    internal Action<long>? AfterBranchProgressInvalidationQueuedForTesting { get; set; }
    private StyleRuntimeBinding? _runtimeBinding;
    private StyleAssetSnapshotResolver? _assetSnapshot;
    internal Action<StyleAssetSnapshotResolver>? StartAssetSnapshotCreatedForTesting { get; set; }
    private SymbolPreparationRuntime? _runtime;
    private SkiaSymbolTilePreparer? _preparer;
    private SkiaLabelFramePass? _labelPass;
    private CompiledStyle? _style;
    private MultiSourceBranchSnapshot[] _bindings = [];
    private GeometryRasterSourceBindingIdentity? _geometrySourceBindingIdentity;
    private ViewportSnapshot _viewport;
    private long _generation;
    private long _submissionRevision;
    private long _invalidationSequence;
    private long _lastIssuedSequence = -1;
    private (long Generation, long Revision, long Sequence)? _completedNetworkFrame;
    private bool _invalidationPending;
    private bool _invalidationDispatcherRunning;
    private long _pendingInvalidationGeneration;
    private bool _running;
    private bool _hasCurrentSubmission;
    private bool _disposed;
    private R0SubmissionCorrelation _currentR0Correlation;
    private Action? _beforeRetirementAdmissionForTesting;
    private Action? _afterRetirementAdmissionForTesting;
    private Action<long>? _afterGeometryCacheAdmissionBeforeSessionGenerationForTesting;
    private Func<Exception?>? _submissionFailureForTesting;
    private Action? _retirementCleanupStartedForTesting;
    private Action<string>? _retirementCleanupObserverForTesting;
    private Func<string, Exception?>? _retirementCleanupFailureForTesting;
    private Action? _afterBranchCaptureForTesting;
    private Action? _beforeFinalAdmissionForTesting;
    private Action? _beforeStaleLeaseCleanupForTesting;
    private Action? _beforeInvalidationDeliveryAdmissionForTesting;
    private Action? _afterInvalidationDeliveryAdmissionForTesting;
    private Action? _beforeCompositePointPlanForTesting;
    private Action<ResolvedLabelFramePlan<SkiaPreparedTile>>? _afterCompositePointPlanForTesting;
    private Action<string>? _preFrameCleanupObserverForTesting;
    private int _lastCapturedLeaseCountForTesting;
    private CompositePointFrameBuildAttempt? _lastFrameBuildAttemptForTesting;
    private Action<FrameBuildPermit>? _frameBuildPermitCaptureForTesting;
    private LinePhasePresentationToken? _currentLinePhaseToken;
    private readonly List<LinePhasePresentationToken> _retainedLinePhaseTokens = [];
    private ulong _nextLinePhaseTokenIdentity;
    private long _suppressedLinePhaseGeneration;
    private long _suppressedLinePhasePresentationRevision;
    private ulong _suppressedLinePhasePromotionInputDigest;
    private ulong _linePhaseReadmissionTicketCounter;
    private ulong _activeLinePhaseReadmissionTicket;
    private bool _linePhaseReadmissionScheduled;
    private Func<Action, bool>? _linePhaseReadmissionQueueForTesting;
    private Action? _beforeLinePhaseReadmissionForTesting;
    private Action? _linePhaseReadmissionWorkerForTesting;
    private Action? _linePhaseReadmissionInvalidationQueuedForTesting;
    private PointLabelCandidatePlannerTestHooks? _lineCandidateHooksForTesting;

    internal MultiSourceMapSession(
        ViewportSnapshot viewport,
        SkiaTileRenderer? renderer = null,
        TileLoadCoordinatorOptions? coordinatorOptions = null,
        GlyphAssetManagerOptions? glyphOptions = null,
        SpriteAssetManagerOptions? spriteOptions = null,
        GeometryRasterCache? geometryRasterCacheForTesting = null,
        Func<SkiaTileRenderer, GeometryRasterCache, GeometryRasterBuilder>? geometryRasterBuilderFactoryForTesting = null,
        bool enableRetainedTilePresentation = false,
        long retainedTilePixelBudget = 64L * 1024 * 1024,
        long retainedScenePixelBudget = 64L * 1024 * 1024)
    {
        _viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        _renderer = renderer ?? new SkiaTileRenderer();
        _geometryRasterCache = geometryRasterCacheForTesting ?? new GeometryRasterCache(0);
        _geometryRasterBuilder = geometryRasterBuilderFactoryForTesting?.Invoke(_renderer, _geometryRasterCache)
            ?? new GeometryRasterBuilder(_renderer, _geometryRasterCache);
        _coordinatorOptions = coordinatorOptions;
        _glyphOptions = glyphOptions;
        _spriteOptions = spriteOptions;
        if (enableRetainedTilePresentation)
            _tileLayerContext = new TileLayerPresentationContext(_renderer, SkiaSharp.SKColorType.Rgba8888,
                retainedTilePixelBudget, retainedScenePixelBudget);
    }

    internal event EventHandler<MultiSourceFrameInvalidatedEventArgs>? FrameInvalidated;

    internal long Generation { get { lock (_gate) return _generation; } }
    internal long SubmissionRevision { get { lock (_gate) return _submissionRevision; } }
    internal long InvalidationSequence { get { lock (_gate) return _invalidationSequence; } }
    internal (long Generation, long Submission, long Sequence)? GetFrameRequest()
    {
        lock (_gate)
            return !_disposed && _running && _hasCurrentSubmission
                ? (_generation, _submissionRevision, _invalidationSequence) : null;
    }

    internal bool RetryFrameRequest(long generation, long submission, long sequence)
    {
        lock (_gate)
        {
            if (_disposed || !_running || generation != _generation
                || submission != _submissionRevision || sequence != _invalidationSequence) return false;
            QueueInvalidation(generation);
            return true;
        }
    }
    internal ViewportSnapshot ViewportForTesting { get { lock (_gate) return _viewport; } }
    internal bool IsRunningForTesting { get { lock (_gate) return _running; } }
    internal bool IsInvalidationDispatcherRunningForTesting
    {
        get { lock (_gate) return _invalidationDispatcherRunning; }
    }
    internal int BranchCount { get { lock (_gate) return _branches.Length; } }
    internal GeometryRasterCache GeometryRasterCacheForTesting => _geometryRasterCache;
    internal SymbolPreparationRuntime? RuntimeForTesting { get { lock (_gate) return _runtime; } }
    internal Action<Func<bool>>? RuntimeInvalidationCreatedForTesting { get; set; }
    internal SkiaSymbolTilePreparer? PreparerForTesting { get { lock (_gate) return _preparer; } }
    internal SkiaLabelFramePass? LabelPassForTesting { get { lock (_gate) return _labelPass; } }
    internal StyleRuntimeBinding? RuntimeBindingForTesting { get { lock (_gate) return _runtimeBinding; } }
    internal IReadOnlyList<SourceTileBranch> BranchesForTesting { get { lock (_gate) return _branches.ToArray(); } }
    internal Task BranchMonitoringCompletionForTesting { get { lock (_gate) return Task.WhenAll(_branchMonitorTasks); } }
    internal int LiveBranchMonitorCountForTesting
    {
        get { lock (_gate) return _liveBranchMonitors.Count; }
    }
    internal Action<long>? AfterBranchMonitorTrackingForTesting { get; set; }
    internal Action? AfterBranchCaptureForTesting
    {
        get { lock (_gate) return _afterBranchCaptureForTesting; }
        set { lock (_gate) _afterBranchCaptureForTesting = value; }
    }
    internal Action? BeforeFinalAdmissionForTesting
    {
        get { lock (_gate) return _beforeFinalAdmissionForTesting; }
        set { lock (_gate) _beforeFinalAdmissionForTesting = value; }
    }
    internal int LastCapturedLeaseCountForTesting => Volatile.Read(ref _lastCapturedLeaseCountForTesting);
    internal CompositePointFrameBuildAttempt? LastFrameBuildAttemptForTesting =>
        Volatile.Read(ref _lastFrameBuildAttemptForTesting);
    internal Action<FrameBuildPermit>? FrameBuildPermitCaptureForTesting
    {
        get { lock (_gate) return _frameBuildPermitCaptureForTesting; }
        set { lock (_gate) _frameBuildPermitCaptureForTesting = value; }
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
        get { lock (_gate) return _suppressedLinePhasePresentationRevision; }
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
    internal Action? LinePhaseReadmissionWorkerForTesting
    {
        get { lock (_gate) return _linePhaseReadmissionWorkerForTesting; }
        set { lock (_gate) _linePhaseReadmissionWorkerForTesting = value; }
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
            if (_disposed || !_running || _runtime is null)
            {
                throw new InvalidOperationException("The session is not active.");
            }

            ReplaceLinePhaseTokenLocked(
                _runtime,
                _generation,
                presentationRevision,
                unchecked((ulong)presentationRevision));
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
    internal bool IsGateEnteredForTesting => Monitor.IsEntered(_gate);
    internal Action? BeforeStaleLeaseCleanupForTesting
    {
        get { lock (_gate) return _beforeStaleLeaseCleanupForTesting; }
        set { lock (_gate) _beforeStaleLeaseCleanupForTesting = value; }
    }
    internal Action? BeforeRetirementAdmissionForTesting
    {
        get { lock (_gate) return _beforeRetirementAdmissionForTesting; }
        set { lock (_gate) _beforeRetirementAdmissionForTesting = value; }
    }
    internal Action? AfterRetirementAdmissionForTesting
    {
        get { lock (_gate) return _afterRetirementAdmissionForTesting; }
        set { lock (_gate) _afterRetirementAdmissionForTesting = value; }
    }
    internal Action<long>? AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting
    {
        get { lock (_gate) return _afterGeometryCacheAdmissionBeforeSessionGenerationForTesting; }
        set { lock (_gate) _afterGeometryCacheAdmissionBeforeSessionGenerationForTesting = value; }
    }
    internal int RetirementTaskCountForTesting
    {
        get { lock (_gate) return _retirements.Count; }
    }
    internal Func<Exception?>? SubmissionFailureForTesting
    {
        get { lock (_gate) return _submissionFailureForTesting; }
        set { lock (_gate) _submissionFailureForTesting = value; }
    }
    internal Action? RetirementCleanupStartedForTesting
    {
        get { lock (_gate) return _retirementCleanupStartedForTesting; }
        set { lock (_gate) _retirementCleanupStartedForTesting = value; }
    }
    internal Action<string>? RetirementCleanupObserverForTesting
    {
        get { lock (_gate) return _retirementCleanupObserverForTesting; }
        set { lock (_gate) _retirementCleanupObserverForTesting = value; }
    }
    internal Func<string, Exception?>? RetirementCleanupFailureForTesting
    {
        get { lock (_gate) return _retirementCleanupFailureForTesting; }
        set { lock (_gate) _retirementCleanupFailureForTesting = value; }
    }
    internal Task? RetirementCompletionForTesting
    {
        get { lock (_gate) return _lastRetirementCompletionForTesting; }
    }
    internal Task? RetirementTrackingCompletionForTesting
    {
        get { lock (_gate) return _lastRetirementTrackingCompletionForTesting; }
    }
    internal Action? BeforeInvalidationDeliveryAdmissionForTesting
    {
        get { lock (_gate) return _beforeInvalidationDeliveryAdmissionForTesting; }
        set { lock (_gate) _beforeInvalidationDeliveryAdmissionForTesting = value; }
    }
    internal Action? AfterInvalidationDeliveryAdmissionForTesting
    {
        get { lock (_gate) return _afterInvalidationDeliveryAdmissionForTesting; }
        set { lock (_gate) _afterInvalidationDeliveryAdmissionForTesting = value; }
    }
    internal void QueueInvalidationForTesting(long generation) => QueueInvalidation(generation);
    internal Action<ResolvedLabelFramePlan<SkiaPreparedTile>>? AfterCompositePointPlanForTesting
    {
        get { lock (_gate) return _afterCompositePointPlanForTesting; }
        set { lock (_gate) _afterCompositePointPlanForTesting = value; }
    }
    internal Action? BeforeCompositePointPlanForTesting
    {
        get { lock (_gate) return _beforeCompositePointPlanForTesting; }
        set { lock (_gate) _beforeCompositePointPlanForTesting = value; }
    }
    internal Action<string>? PreFrameCleanupObserverForTesting
    {
        get { lock (_gate) return _preFrameCleanupObserverForTesting; }
        set { lock (_gate) _preFrameCleanupObserverForTesting = value; }
    }

    internal void SetContent(
        CompiledStyle style,
        StyleRuntimeBinding runtimeBinding,
        IReadOnlyList<MultiSourceBranchBinding> bindings) =>
        SetContentWithCorrelation(style, runtimeBinding, bindings, default);

    internal void SetContentWithCorrelation(
        CompiledStyle style,
        StyleRuntimeBinding runtimeBinding,
        IReadOnlyList<MultiSourceBranchBinding> bindings,
        R0SubmissionCorrelation correlation,
        OwnedMapContent? owner = null)
    {
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(runtimeBinding);
        ArgumentNullException.ThrowIfNull(bindings);
        if (!ReferenceEquals(runtimeBinding.Context.Style, style))
        {
            throw new ArgumentException("The runtime binding must reference the supplied style.", nameof(runtimeBinding));
        }

        var supplied = bindings.ToArray();
        var snapshot = new MultiSourceBranchSnapshot[supplied.Length];
        for (var index = 0; index < supplied.Length; index++)
        {
            var item = supplied[index];
            var source = item.Source ?? throw new ArgumentException("A branch source must not be null.", nameof(bindings));
            MvtTileSourceDescriptor descriptor;
            try
            {
                descriptor = source.Descriptor
                    ?? throw new ArgumentException("A branch source descriptor must not be null.", nameof(bindings));
            }
            catch (ArgumentException) { throw; }
            catch (Exception exception)
            {
                throw new ArgumentException("A branch source descriptor could not be read.", nameof(bindings), exception);
            }
            if (!string.Equals(item.Identity.SourceId, descriptor.Id, StringComparison.Ordinal))
            {
                throw new ArgumentException("The branch source id must match its source descriptor.", nameof(bindings));
            }
            snapshot[index] = new MultiSourceBranchSnapshot(
                item.Identity,
                source,
                new CapturedDescriptorTileSource(source, descriptor),
                descriptor);
        }
        if (snapshot.Select(static item => item.Identity).Distinct().Count() != snapshot.Length)
        {
            throw new ArgumentException("Composite source identities must be unique.", nameof(bindings));
        }
        var declaredSources = style.Sources.Select(static source => source.Id).ToHashSet(StringComparer.Ordinal);
        var suppliedSources = snapshot.Select(static item => item.Identity.SourceId).ToHashSet(StringComparer.Ordinal);
        if (snapshot.Length != declaredSources.Count || !suppliedSources.SetEquals(declaredSources))
        {
            throw new ArgumentException("Bindings must exactly cover every source declared by the style.", nameof(bindings));
        }

        RetirementWork? retirement = null;
        RetirementWork? rollback = null;
        ExceptionDispatchInfo? failure = null;
        Submission? candidate = null;
        R0SubmissionCapture? submittedEvent = null;
        var candidateCommitted = false;
        Action? geometryCacheCleanup = null;
        StyleAssetSnapshotResolver? candidateSnapshot = null;
        var snapshotCommitted = false;
        OwnedMapContent.AsyncLease? incomingLease = null;
        OwnedContentRetirement? ownerRetirement = null;
        lock (_gate)
        {
            try
            {
                ThrowIfDisposedLocked();
                if (!ReferenceEquals(owner, _contentOwner)) incomingLease = owner?.Acquire();
                var nextGeneration = checked(_generation + 1);
                candidateSnapshot = new StyleAssetSnapshotResolver(runtimeBinding.AssetResolver);
                candidate = _running
                    ? CreateSubmission(
                        style,
                        runtimeBinding,
                        candidateSnapshot,
                        snapshot,
                        _viewport,
                        nextGeneration,
                        correlation,
                        out rollback)
                    : null;
                var retired = _branches;
                var retiredRuntime = _runtime;
                ResetLinePhaseStateLocked();
                _branches = [];
                _branchMonitorTasks = [];
                _runtime = null;
                _preparer = null;
                _labelPass = null;
                _style = style;
                _runtimeBinding = runtimeBinding;
                // Content replacement linearizes here. Failures while constructing
                // the candidate above leave the existing snapshot untouched.
                var retiredSnapshot = _assetSnapshot;
                _assetSnapshot = candidateSnapshot;
                snapshotCommitted = true;
                retiredSnapshot?.Retire();
                if (_geometrySourceBindingIdentity is null || !SameGeometryBindings(_bindings, snapshot))
                {
                    _geometrySourceBindingIdentity = new GeometryRasterSourceBindingIdentity(
                        snapshot.Select(static item => item.Identity).ToArray());
                }
                _bindings = snapshot;
                geometryCacheCleanup = AdvanceGeometryRasterCacheForTransitionLocked(nextGeneration);
                _afterGeometryCacheAdmissionBeforeSessionGenerationForTesting?.Invoke(nextGeneration);
                _generation = nextGeneration;
                _lastIssuedSequence = -1;
                _hasCurrentSubmission = false;
                if (candidate is not null)
                {
                    CommitSubmissionLocked(candidate);
                    candidateCommitted = true;
                    if (correlation.TryCaptureSubmission(_generation, _submissionRevision, out var capture))
                        submittedEvent = capture;
                }
                retirement = RegisterRetirementLocked(retired, retiredRuntime);
                if (!ReferenceEquals(owner, _contentOwner))
                {
                    if (_contentLease is { } previousLease)
                        ownerRetirement = RegisterOwnerRetirementLocked(previousLease,
                            _ownedBranchRetirements.Where(pair => ReferenceEquals(pair.Value, _contentOwner))
                                .Select(pair => pair.Key).ToArray());
                    _contentOwner = owner;
                    _contentLease = incomingLease;
                    incomingLease = null;
                }
            }
            catch (Exception exception)
            {
                if (!snapshotCommitted) candidateSnapshot?.Retire();
                if (candidate is not null && !candidateCommitted)
                {
                    rollback ??= RegisterRetirementLocked(candidate.Branches, candidate.Runtime);
                }
                if (incomingLease is not null)
                    ownerRetirement = RegisterOwnerRetirementLocked(incomingLease,
                        rollback is null ? [] : [rollback.Completion]);
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        }
        try
        {
            rollback?.Start();
            retirement?.Start();
            ownerRetirement?.Start();
            geometryCacheCleanup?.Invoke();
            failure?.Throw();
        }
        finally
        {
            if (submittedEvent is { } captured)
                captured.TryWriteSessionSubmitted();
        }
    }

    internal void SetViewport(ViewportSnapshot viewport) => SetViewportWithCorrelation(viewport, default);

    // A new presentation request can need a fresh identity even when a pan
    // buffer has already submitted this viewport. Keep the normal no-op default.
    internal void SetViewportWithCorrelation(ViewportSnapshot viewport, R0SubmissionCorrelation correlation,
        bool renewPresentation = false)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        RetirementWork? retirement = null;
        RetirementWork? rollback = null;
        ExceptionDispatchInfo? failure = null;
        Submission? candidate = null;
        R0SubmissionCapture? submittedEvent = null;
        var candidateCommitted = false;
        Action? geometryCacheCleanup = null;
        lock (_gate)
        {
            try
            {
                ThrowIfDisposedLocked();
                if (_viewport == viewport && !renewPresentation) return;
                var nextGeneration = checked(_generation + 1);
                if (CanRetainCoverageLocked(viewport, out var resubmitBranch, out var restartMonitor))
                {
                    // Preflight all fallible arithmetic/injection before changing the current request.
                    var nextRevision = checked(_submissionRevision + 1);
                    var nextSequence = checked(_invalidationSequence + 1);
                    if (SubmissionFailureForTesting?.Invoke() is { } injectedFailure) throw injectedFailure;
                    geometryCacheCleanup = AdvanceGeometryRasterCacheForTransitionLocked(nextGeneration);
                    _afterGeometryCacheAdmissionBeforeSessionGenerationForTesting?.Invoke(nextGeneration);
                    resubmitBranch?.Submit(viewport, _style!);
                    ResetLinePhaseStateLocked();
                    _viewport = viewport;
                    _generation = nextGeneration;
                    _submissionRevision = nextRevision;
                    _invalidationSequence = nextSequence;
                    _lastIssuedSequence = -1;
                    _currentR0Correlation = correlation;
                    // A ready snapshot can still have a progress notification awaiting admission.
                    foreach (var (task, monitor) in _liveBranchMonitors)
                        if (!task.IsCompleted && _branches.Contains(monitor.Branch)
                            && ReferenceEquals(monitor.Branch.CurrentSubmission, monitor.Submission))
                            monitor.Generation = _generation;
                    if (restartMonitor)
                        _branchMonitorTasks = [StartBranchMonitorLocked(_branches[0],
                            _branches[0].CurrentSubmission, _generation)];
                    QueueInvalidation(_generation);
                    if (correlation.TryCaptureSubmission(_generation, _submissionRevision, out var retainedCapture))
                        submittedEvent = retainedCapture;
                }
                else
                {
                    candidate = _running && _style is not null && _runtimeBinding is not null
                        ? CreateSubmission(
                            _style,
                            _runtimeBinding,
                            _assetSnapshot!,
                            _bindings,
                            viewport,
                            nextGeneration,
                            correlation,
                            out rollback)
                        : null;
                    var retired = _branches;
                    var retiredRuntime = _runtime;
                    _viewport = viewport;
                    ResetLinePhaseStateLocked();
                    _branches = [];
                    _branchMonitorTasks = [];
                    _runtime = null;
                    _preparer = null;
                    _labelPass = null;
                    geometryCacheCleanup = AdvanceGeometryRasterCacheForTransitionLocked(nextGeneration);
                    _afterGeometryCacheAdmissionBeforeSessionGenerationForTesting?.Invoke(nextGeneration);
                    _generation = nextGeneration;
                    _lastIssuedSequence = -1;
                    _hasCurrentSubmission = false;
                    if (candidate is not null)
                    {
                        CommitSubmissionLocked(candidate);
                        candidateCommitted = true;
                        if (correlation.TryCaptureSubmission(_generation, _submissionRevision, out var capture))
                            submittedEvent = capture;
                    }
                    retirement = RegisterRetirementLocked(retired, retiredRuntime);
                }
            }
            catch (Exception exception)
            {
                if (candidate is not null && !candidateCommitted)
                {
                    rollback ??= RegisterRetirementLocked(candidate.Branches, candidate.Runtime);
                }
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        }
        try
        {
            rollback?.Start();
            retirement?.Start();
            geometryCacheCleanup?.Invoke();
            failure?.Throw();
        }
        finally
        {
            if (submittedEvent is { } captured)
                captured.TryWriteSessionSubmitted();
        }
    }

    internal void Start() => StartWithCorrelation(default);

    private bool CanRetainCoverageLocked(ViewportSnapshot viewport, out SourceTileBranch? resubmitBranch,
        out bool restartMonitor)
    {
        resubmitBranch = null;
        restartMonitor = false;
        var zoomChanged = viewport.Camera.Zoom != _viewport.Camera.Zoom;
        if (!_running || !_hasCurrentSubmission || _runtime is null || _runtimeBinding is null
            || _preparer is null || _labelPass is null || _style is null || _branches.Length == 0
            || (_style.Layers.Any(layer => layer.Type == StyleLayerType.Symbol)
                && (_tileLayerContext is null || _bindings.Length != 1 || _branches.Length != 1))
            || viewport.Metrics != _viewport.Metrics
            || (zoomChanged && (_bindings.Length != 1 || _branches.Length != 1))
            || viewport.Camera.BearingDegrees != _viewport.Camera.BearingDegrees
            || viewport.Camera.PaddingLogical != _viewport.Camera.PaddingLogical)
            return false;

        var activeBindings = _bindings.Where(binding => _style.Layers.Any(layer =>
            layer.IsVisibleAt(viewport.Camera.Zoom)
            && string.Equals(layer.SourceId, binding.Identity.SourceId, StringComparison.Ordinal))).ToArray();
        if (!activeBindings.SequenceEqual(_branches.Select(branch => branch.Binding))) return false;
        foreach (var branch in _branches)
        {
            var submission = branch.CurrentSubmission;
            var coverage = TileCoverage.ComputeNorthUp(viewport.Camera.CenterWorld, viewport.Camera.Zoom,
                viewport.Metrics, branch.Binding.Descriptor.Pyramid).ToArray();
            if (submission.Handle is not { } handle) return false;
            if (!coverage.SequenceEqual(submission.Targets))
            {
                if (_bindings.Length != 1 || _branches.Length != 1 || coverage.Length == 0)
                    return false;
                if (!zoomChanged
                    && !coverage.Select(item => item.Tile).Intersect(submission.Targets.Select(item => item.Tile)).Any())
                {
                    // Unlike an overlapping pan, never carry pending work or missing tiles across a jump.
                    if (_contentOwner?.Content.HasNetworkTileSource != true
                        || _coordinatorOptions?.MaxOffscreenReadyTiles is not > 0
                        || submission.Targets.Count == 0
                        || _completedNetworkFrame != (_generation, _submissionRevision, _invalidationSequence)
                        || !_runtime.CanReuseAfterJump)
                        return false;
                    foreach (var target in submission.Targets)
                    {
                        var ready = handle.TryAcquire(target.Tile);
                        using var lease = ready.Lease;
                        if (!ready.IsReady || lease is null) return false;
                    }
                    resubmitBranch = branch;
                    restartMonitor = true;
                    return true;
                }
                resubmitBranch = branch;
                restartMonitor = true;
            }
            foreach (var placement in submission.Targets)
            {
                var acquired = handle.TryAcquire(placement.Tile);
                try
                {
                    if (!acquired.IsReady || acquired.Lease is null)
                    {
                        // A missing old tile must not retire reusable work when no world
                        // copy of that data tile is needed by the new submission.
                        if (acquired.Outcome.Kind == TileLoadOutcomeKind.NoData
                            && acquired.Outcome.NoDataReason == NoDataReason.NotFound
                            && !coverage.Any(item => item.Tile == placement.Tile))
                            continue;
                        if (acquired.Outcome.Kind == TileLoadOutcomeKind.TransientFailure
                            && _assetSnapshot?.Retry is not null) continue;
                        if (acquired.Outcome.IsTerminal || _bindings.Length != 1 || _branches.Length != 1
                            || coverage.Length == 0) return false;
                        // Same snapshot, but completion must invalidate the new session generation.
                        restartMonitor = true;
                    }
                }
                finally { acquired.Lease?.Dispose(); }
            }
        }
        return true;
    }

    internal void StartWithCorrelation(R0SubmissionCorrelation correlation)
    {
        RetirementWork? rollback = null;
        ExceptionDispatchInfo? failure = null;
        Submission? candidate = null;
        R0SubmissionCapture? submittedEvent = null;
        var candidateCommitted = false;
        Action? geometryCacheCleanup = null;
        StyleAssetSnapshotResolver? candidateSnapshot = null;
        var snapshotCommitted = false;
        lock (_gate)
        {
            try
            {
                ThrowIfDisposedLocked();
                if (_running) return;
                var nextGeneration = checked(_generation + 1);
                if (_runtimeBinding is not null)
                {
                    candidateSnapshot = new StyleAssetSnapshotResolver(_runtimeBinding.AssetResolver);
                    StartAssetSnapshotCreatedForTesting?.Invoke(candidateSnapshot);
                }
                candidate = _style is not null && _runtimeBinding is not null
                    ? CreateSubmission(
                        _style,
                        _runtimeBinding,
                        candidateSnapshot!,
                        _bindings,
                        _viewport,
                        nextGeneration,
                        correlation,
                        out rollback)
                    : null;
                geometryCacheCleanup = AdvanceGeometryRasterCacheForTransitionLocked(nextGeneration);
                _afterGeometryCacheAdmissionBeforeSessionGenerationForTesting?.Invoke(nextGeneration);
                var retiredSnapshot = _assetSnapshot;
                _assetSnapshot = candidateSnapshot;
                snapshotCommitted = true;
                retiredSnapshot?.Retire();
                _running = true;
                _generation = nextGeneration;
                _hasCurrentSubmission = false;
                if (candidate is not null)
                {
                    CommitSubmissionLocked(candidate);
                    candidateCommitted = true;
                    if (correlation.TryCaptureSubmission(_generation, _submissionRevision, out var capture))
                        submittedEvent = capture;
                }
            }
            catch (Exception exception)
            {
                if (!snapshotCommitted) candidateSnapshot?.Retire();
                if (candidate is not null && !candidateCommitted)
                {
                    rollback ??= RegisterRetirementLocked(candidate.Branches, candidate.Runtime);
                }
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        }
        try
        {
            rollback?.Start();
            geometryCacheCleanup?.Invoke();
            failure?.Throw();
        }
        finally
        {
            if (submittedEvent is { } captured)
                captured.TryWriteSessionSubmitted();
        }
    }

    internal void Stop()
    {
        RetirementWork? retirement;
        Action? geometryCacheCleanup;
        ExceptionDispatchInfo? transitionFailure = null;
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (!_running) return;
            var nextGeneration = checked(_generation + 1);
            geometryCacheCleanup = AdvanceGeometryRasterCacheForTransitionLocked(nextGeneration);
            try { _afterGeometryCacheAdmissionBeforeSessionGenerationForTesting?.Invoke(nextGeneration); }
            catch (Exception exception) { transitionFailure = ExceptionDispatchInfo.Capture(exception); }
            _running = false;
            _assetSnapshot?.Retire();
            _assetSnapshot = null;
            var retired = _branches;
            var runtime = _runtime;
            ResetLinePhaseStateLocked();
            _branches = [];
            _branchMonitorTasks = [];
            _runtime = null;
            _preparer = null;
            _labelPass = null;
            _hasCurrentSubmission = false;
            _currentR0Correlation = default;
            _generation = nextGeneration;
            retirement = RegisterRetirementLocked(retired, runtime);
        }
        try { geometryCacheCleanup?.Invoke(); }
        catch (Exception exception) { transitionFailure ??= ExceptionDispatchInfo.Capture(exception); }
        try { retirement?.Start(); }
        catch (Exception exception) { transitionFailure ??= ExceptionDispatchInfo.Capture(exception); }
        transitionFailure?.Throw();
    }

    internal MultiSourceMapFrame? TryAcquireFrame() => AcquireFrame(null, null);

    internal MultiSourceMapFrame? TryAcquireFrameWithLoadObservation(Action<FrameLoadObservation>? observeLoad) =>
        AcquireFrame(null, observeLoad);

    internal MultiSourceMapFrame? TryAcquireRequestedFrame(long generation, long submission) =>
        AcquireFrame((generation, submission), null);

    internal MultiSourceMapFrame? TryAcquireRequestedFrameWithLoadObservation(long generation, long submission,
        Action<FrameLoadObservation>? observeLoad) => AcquireFrame((generation, submission), observeLoad);

    // Only the regular result consumes the request. The caller owns either frame it receives.
    internal MultiSourceMapFrame? TryAcquireRequestedFrameWithLateFallback(long generation, long submission,
        Action<FrameLoadObservation>? observeLoad, out MultiSourceMapFrame? lateFrame) =>
        AcquireFrame((generation, submission), observeLoad, allowLate: true, out lateFrame);

    private MultiSourceMapFrame? AcquireFrame((long Generation, long Submission)? expectedRequest,
        Action<FrameLoadObservation>? observeLoad) =>
        AcquireFrame(expectedRequest, observeLoad, allowLate: false, out _);

    private MultiSourceMapFrame? AcquireFrame((long Generation, long Submission)? expectedRequest,
        Action<FrameLoadObservation>? observeLoad, bool allowLate, out MultiSourceMapFrame? lateFrame)
    {
        lateFrame = null;
        SourceTileBranch[] branches;
        SourceTileBranch.SubmissionSnapshot[] branchSubmissions;
        CompiledStyle style;
        ViewportSnapshot viewport;
        long generation;
        long revision;
        long sequence;
        SymbolPreparationRuntime runtime;
        SkiaLabelFramePass labelPass;
        StyleRuntimeBinding runtimeBinding;
        MultiSourceBranchSnapshot[] bindingSnapshots;
        GeometryRasterSourceBindingIdentity geometrySourceBindingIdentity;
        R0SubmissionCorrelation correlation;
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (!_running || !_hasCurrentSubmission || _style is null || _runtime is null) return null;
            branches = _branches;
            branchSubmissions = branches.Select(branch => branch.CurrentSubmission).ToArray();
            style = _style;
            viewport = _viewport;
            generation = _generation;
            revision = _submissionRevision;
            if (expectedRequest is { } expected
                && (generation != expected.Generation || revision != expected.Submission)) return null;
            sequence = _invalidationSequence;
            runtime = _runtime;
            labelPass = _labelPass!;
            runtimeBinding = _runtimeBinding!;
            bindingSnapshots = _bindings;
            geometrySourceBindingIdentity = _geometrySourceBindingIdentity!;
            correlation = _currentR0Correlation;
            if (sequence <= _lastIssuedSequence) return null;
        }

        R0SubmissionCapture? frameCorrelation = correlation.TryCapture(generation, revision, out var submissionCapture)
            ? submissionCapture
            : null;

        if (!runtime.TryAcquireFrameBuildPermit(out var permit) || permit is null) return null;

        var captures = new List<(SourceTileBranch Branch, SourceTileBranch.BranchCapture Capture)>();
        var leases = new List<PreparedTileLease<SkiaPreparedTile>>();
        var rollback = new PreFrameRollback(leases, () => PreFrameCleanupObserverForTesting);
        var attempt = new CompositePointFrameBuildAttempt();
        Interlocked.Increment(ref attempt.PermitAcquires);
        Volatile.Write(ref _lastFrameBuildAttemptForTesting, attempt);
        try { FrameBuildPermitCaptureForTesting?.Invoke(permit); }
        catch { }
        MultiSourceMapFrame? frame = null;
        var failures = observeLoad is null ? null : new List<MapLoadFailure>();
        bool terminalWithoutDrawable = false;
        bool notificationSettled = false;
        var frameConstructionStarted = false;
        LineRepeatPhaseBuildContext? linePhaseContext = null;
        try
        {
            for (var branchIndex = 0; branchIndex < branches.Length; branchIndex++)
            {
                var branch = branches[branchIndex];
                var capture = branch.Capture(branchSubmissions[branchIndex]);
                captures.Add((branch, capture));
                leases.AddRange(capture.Leases);
            }

            Volatile.Write(ref _lastCapturedLeaseCountForTesting, leases.Count);
            AfterBranchCaptureForTesting?.Invoke();
            if (failures is not null)
            {
                var tilesSettled = true;
                var retryRemaining = false;
                foreach (var (branch, capture) in captures)
                {
                    MapLoadProblem? problem = null;
                    foreach (var outcome in capture.Outcomes)
                    {
                        retryRemaining |= outcome.RetryRemaining;
                        if (outcome.Outcome is TileLoadOutcomeKind.PermanentFailure or TileLoadOutcomeKind.TransientFailure
                            or TileLoadOutcomeKind.DecodeFailure or TileLoadOutcomeKind.PrepareFailure or TileLoadOutcomeKind.Faulted)
                        {
                            var tileProblem = outcome.HttpStatusCode is int status && status is < 200 or > 299
                                ? MapLoadProblemClassifier.ClassifyHttpStatus(status)
                                : MapLoadProblemClassifier.Classify(outcome.Exception);
                            problem = problem is null || problem == tileProblem ? tileProblem : MapLoadProblem.Unspecified;
                        }
                        else if (outcome.Outcome is not (TileLoadOutcomeKind.Ready or TileLoadOutcomeKind.NoData))
                            tilesSettled = false;
                    }
                    if (problem is { } branchProblem)
                        failures.Add(new(MapLoadFailureKind.Tile, branch.Binding.Identity.SourceId, branchProblem));
                }
                notificationSettled = tilesSettled;
                terminalWithoutDrawable = tilesSettled && failures.Count > 0
                    && captures.All(pair => !pair.Capture.HasDrawable)
                    && style.EvaluateBackgrounds(viewport.Camera.Zoom).Length == 0;
                if (terminalWithoutDrawable)
                {
                    // Never replace the previous presentation with an empty failure frame.
                    terminalWithoutDrawable = !retryRemaining;
                    throw new FrameAssetsUnavailableException();
                }
                runtime.ObserveFrameAssetFailures();
            }

            var tilesComplete = captures.All(static item => item.Capture.IsComplete);
            var complete = false;
            var assetsUnavailable = false;
            ulong linePromotionDigest = 0;
            LinePhasePresentationToken? linePhaseToken = null;

            FrameAssetDemandReadiness? patterns = null;
            var items = new List<SourceLayerFrameItem<SkiaPreparedTile>>();
            foreach (var (branch, capture) in captures)
            {
                foreach (var ready in capture.Items)
                {
                    using var pin = ready.Lease.AcquireDrawPin();
                    foreach (var drawable in pin.Raw.TypedDrawables)
                    {
                        if (!string.Equals(drawable.Layer.SourceId, branch.Binding.Identity.SourceId, StringComparison.Ordinal)) continue;
                        if (drawable.Layer.FillPattern is { } name)
                        {
                            if (!drawable.Layer.IsVisibleAt(viewport.Camera.Zoom) || runtime.SpriteManager is not { } atlas
                                || !drawable.HasPatternCandidates(viewport.Camera.Zoom))
                                continue;
                            var ratio = SpriteAssetManager.SelectPixelRatio(viewport.Metrics.DeviceScale);
                            if (patterns is null)
                            {
                                runtime.EnsureSpriteAtlasRequested(ratio);
                                patterns = runtime.GetSelectedFrameAssetReadiness([], ratio, false);
                            }
                            // Only include a ready layer in the geometry cache key. Arrival
                            // then changes both the canonical slices and retained groups.
                            if (!patterns.Value.SpritesResolved || !atlas.TryGetSprite(ratio, name, out var slice))
                                continue;
                            drawable.BindPattern(slice);
                        }
                        items.Add(new SourceLayerFrameItem<SkiaPreparedTile>(
                            new CompositePreparedTileKey(branch.Binding.Identity, ready.Lease.Key),
                            drawable.Layer.DocumentLayerIndex,
                            ready.Placement,
                            ready.Lease));
                    }
                }
            }

            var canonical = items
                .OrderBy(static item => item.DocumentLayerIndex)
                .ThenBy(static item => item.Placement.Tile.Z)
                .ThenBy(static item => item.Placement.Tile.Y)
                .ThenBy(static item => item.Placement.UnwrappedX)
                .ThenBy(static item => item.Key.Source.SourceId, StringComparer.Ordinal)
                .ToArray();

            var hostingFrame = HostingFrameId.Create(generation, revision, sequence, viewport);
            var presentationScope = runtime.LabelPathCollector?.BeginPresentation(hostingFrame);
            rollback.PresentationCapability = presentationScope is null
                ? null
                : new LabelPathPresentationTerminalCapability(
                    presentationScope,
                    runtime.LabelPathCollector);
            var presentationLease = presentationScope?.Lease;
            var labelItems = captures
                .SelectMany(static pair => pair.Capture.Items.Select(item => new LabelFrameItem<SkiaPreparedTile>(
                    item.Placement,
                    item.Lease,
                    MapPresentationOrigin.Target,
                    pair.Branch.Binding.Identity,
                    pointOnly: false,
                    pair.Branch.Binding.Descriptor.Pyramid.MaxZoom)))
                .OrderBy(static item => item.Placement.Tile.Z)
                .ThenBy(static item => item.Placement.Tile.Y)
                .ThenBy(static item => item.Placement.UnwrappedX)
                .ThenBy(static item => item.CompositeSource!.Value.SourceId, StringComparer.Ordinal)
                .ThenBy(static item => item.CompositeSource!.Value.BindingId)
                .ToArray();
            BeforeCompositePointPlanForTesting?.Invoke();
            using (linePhaseContext is null
                       ? null
                       : runtime.EnterLineRepeatPhaseBuildContext(linePhaseContext))
            {
                try
                {
                    rollback.LabelPlan = labelPass.PrepareCompositePointFrame(
                        attempt,
                        labelItems,
                        viewport,
                        presentationLease,
                        hostingFrame,
                        permit,
                        CancellationToken.None,
                        readiness =>
                        {
                            runtime.SpriteManager?.FinishVisiblePass();
                            if (failures is not null)
                            {
                                notificationSettled &= readiness.NotificationSettled && (patterns?.NotificationSettled ?? true);
                                if (readiness.GlyphFailed) failures.Add(new(MapLoadFailureKind.Glyph));
                                if (readiness.SpriteFailed || patterns?.SpriteFailed == true) failures.Add(new(MapLoadFailureKind.Sprite));
                            }
                            complete = tilesComplete && readiness.IsResolved
                                && (patterns?.SpritesResolved ?? true);
                            if (!complete && captures.All(static item => !item.Capture.HasDrawable)
                                && style.EvaluateBackgrounds(viewport.Camera.Zoom).Length == 0)
                            {
                                if (!allowLate || !tilesComplete) throw new FrameAssetsUnavailableException();
                                assetsUnavailable = true;
                                return null;
                            }
                            linePromotionDigest = ComputeLinePhasePromotionInputDigest(captures, runtime);
                            lock (_gate)
                            {
                                if (!_disposed && _running && generation == _generation
                                    && revision == _submissionRevision && sequence == _invalidationSequence
                                    && ReferenceEquals(runtime, _runtime) && ReferenceEquals(branches, _branches))
                                    linePhaseToken = EnsureLinePhaseTokenLocked(runtime, generation, sequence, linePromotionDigest);
                            }
                            if (!complete || linePhaseToken is null) return null;
                            if (!linePhaseToken.TryAcquireBuildAttempt(out var owner, out var attemptSequence) || owner is null)
                                throw new FrameAssetsUnavailableException();
                            linePhaseContext = new LineRepeatPhaseBuildContext(linePhaseToken, owner,
                                attemptSequence, runtime.LineLabelPrerequisiteRevision);
                            return runtime.EnterLineRepeatPhaseBuildContext(linePhaseContext);
                        });
                }
                finally
                {
                    linePhaseContext?.ReleaseUnconsumed();
                }
            }
            AfterCompositePointPlanForTesting?.Invoke(rollback.LabelPlan);

            BeforeFinalAdmissionForTesting?.Invoke();
            bool stale;
            bool late;
            lock (_gate)
            {
                var sameRequest = generation == _generation && revision == _submissionRevision;
                var sameInputs = !_disposed && _running
                    && ReferenceEquals(branches, _branches) && ReferenceEquals(runtime, _runtime)
                    && ReferenceEquals(labelPass, _labelPass)
                    && ReferenceEquals(style, _style) && ReferenceEquals(runtimeBinding, _runtimeBinding)
                    && ReferenceEquals(bindingSnapshots, _bindings)
                    && ReferenceEquals(geometrySourceBindingIdentity, _geometrySourceBindingIdentity)
                    && branches.All(branch => bindingSnapshots.Contains(branch.Binding));
                late = sameInputs && !sameRequest && allowLate && tilesComplete;
                stale = !late && (!sameInputs || !sameRequest || sequence <= _lastIssuedSequence);
                if (!stale && !late)
                {
                    if (assetsUnavailable) throw new FrameAssetsUnavailableException();
                    if (complete && linePhaseToken is not null && !rollback.LabelPlan!.LinePhaseAttempt.HasLineDescriptors)
                        CommitEmptyLinePhase(runtime, hostingFrame, linePromotionDigest);
                    _lastIssuedSequence = sequence;
                }
            }
            if (stale)
            {
                rollback.ThrowIfFailed(rollback.Rollback(
                    null,
                    LabelPresentationTerminalReason.FrameBuildAborted,
                    PreparedTileLeaseReleaseCategory.StaleCaptureCleanup,
                    BeforeStaleLeaseCleanupForTesting));
                return null;
            }

            frameConstructionStarted = true;
            frame = new MultiSourceMapFrame(
                    generation,
                    revision,
                    sequence,
                    complete,
                    viewport,
                    _renderer,
                    _geometryRasterCache,
                    _geometryRasterBuilder,
                    style,
                    geometrySourceBindingIdentity,
                    canonical,
                    leases,
                    rollback.LabelPlan!,
                    hostingFrame,
                    frameCorrelation,
                    runtime.LabelPathCollector,
                    presentationLease,
                    attempt,
                    bindingSnapshots.Length == 1 ? _tileLayerContext : null);
            rollback.TransferPlanAndLeases();

            if (rollback.PresentationCapability is not null)
            {
                frame.AdoptPresentationLifetime(rollback.PresentationCapability);
                rollback.TransferPresentation();
            }
            if (late)
            {
                lateFrame = frame;
                return null;
            }

            if (frameCorrelation is { } acquiredCapture)
                acquiredCapture.TryWriteFrameAcquired(sequence, hostingFrame);
            if (notificationSettled && failures is not null)
            {
                foreach (var skipped in style.UnsupportedSources)
                    failures.Add(new(MapLoadFailureKind.Source, skipped.UnsupportedSourceId, MapLoadProblem.UnsupportedSourceType));
                MapContentAssembler.AddUndefinedSourceFailures(failures, style);
                frame.LoadFailures = failures.ToArray();
            }
            if (complete)
            {
                lock (_gate)
                {
                    if (_contentOwner?.Content.HasNetworkTileSource == true && generation == _generation
                        && revision == _submissionRevision && sequence == _invalidationSequence)
                        _completedNetworkFrame = (generation, revision, sequence);
                }
            }
            return frame;
        }
        catch (FrameAssetsUnavailableException)
        {
            rollback.ThrowIfFailed(rollback.Rollback(null, LabelPresentationTerminalReason.FrameBuildAborted));
            if (terminalWithoutDrawable)
            {
                MapContentAssembler.AddUndefinedSourceFailures(failures!, style);
                ObserveCurrentFailure(failures!);
            }
            return null;
        }
        catch (Exception exception)
        {
            var primary = ExceptionDispatchInfo.Capture(exception);
            var failure = rollback.Rollback(primary, frame is null && frameConstructionStarted
                ? LabelPresentationTerminalReason.ConstructorFailure
                : LabelPresentationTerminalReason.FrameBuildAborted);
            if (frame is not null)
            {
                try { frame.Dispose(); }
                catch (Exception cleanupException) { failure ??= ExceptionDispatchInfo.Capture(cleanupException); }
            }
            if (observeLoad is not null && exception is not OperationCanceledException && !MapStyle.IsFatal(exception))
                ObserveCurrentFailure([new(MapLoadFailureKind.Rendering)]);
            (failure ?? primary).Throw();
            throw;
        }

        finally
        {
            try { linePhaseContext?.ReleaseUnconsumed(); }
            finally
            {
                try { permit.Dispose(); }
                finally { Interlocked.Increment(ref attempt.PermitReleases); }
            }
        }

        void ObserveCurrentFailure(IReadOnlyList<MapLoadFailure> reasons)
        {
            lock (_gate)
            {
                if (_disposed || !_running || !_hasCurrentSubmission || generation != _generation
                    || revision != _submissionRevision || sequence != _invalidationSequence
                    || !ReferenceEquals(branches, _branches) || !ReferenceEquals(runtime, _runtime)) return;
            }
            observeLoad?.Invoke(new(generation, revision, sequence, reasons.ToArray()));
        }
    }

    private sealed class FrameAssetsUnavailableException : Exception;

    private LinePhasePresentationToken? EnsureLinePhaseTokenLocked(
        SymbolPreparationRuntime runtime,
        long generation,
        long presentationRevision,
        ulong promotionInputDigest)
    {
        var current = _currentLinePhaseToken;
        if (current is not null
            && current.RuntimeGeneration == runtime.RuntimeGeneration
            && current.PromotionGeneration == presentationRevision
            && current.PromotionInputDigest == promotionInputDigest)
        {
            return current;
        }

        ReplaceLinePhaseTokenLocked(runtime, generation, presentationRevision, promotionInputDigest);
        return _currentLinePhaseToken;
    }

    private void ReplaceLinePhaseTokenLocked(
        SymbolPreparationRuntime runtime,
        long generation,
        long presentationRevision,
        ulong promotionInputDigest)
    {
        RetireCurrentLinePhaseTokenLocked();
        PruneDrainedLinePhaseTokensLocked();
        if (_nextLinePhaseTokenIdentity == ulong.MaxValue)
        {
            ClearSuppressedLinePhaseLocked();
            return;
        }

        if (_retainedLinePhaseTokens.Count >= 16)
        {
            _suppressedLinePhaseGeneration = generation;
            _suppressedLinePhasePresentationRevision = presentationRevision;
            _suppressedLinePhasePromotionInputDigest = promotionInputDigest;
            return;
        }

        _nextLinePhaseTokenIdentity++;
        _currentLinePhaseToken = new LinePhasePresentationToken(
            _nextLinePhaseTokenIdentity,
            runtime.RuntimeGeneration,
            presentationRevision,
            promotionInputDigest: promotionInputDigest);
        ClearSuppressedLinePhaseLocked();
    }

    private void RetireCurrentLinePhaseTokenLocked()
    {
        var token = _currentLinePhaseToken;
        _currentLinePhaseToken = null;
        if (token is null) return;
        token.RequestRetire();
        _retainedLinePhaseTokens.Add(token);
        _ = token.DrainCompletion.ContinueWith(
            static (_, state) => ((MultiSourceMapSession)state!).RequestLinePhaseReadmission(),
            this,
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
        PruneDrainedLinePhaseTokensLocked();
    }

    private void ResetLinePhaseStateLocked()
    {
        RetireCurrentLinePhaseTokenLocked();
        ClearSuppressedLinePhaseLocked();
        _linePhaseReadmissionScheduled = false;
        _activeLinePhaseReadmissionTicket = 0;
    }

    private void ClearSuppressedLinePhaseLocked()
    {
        _suppressedLinePhaseGeneration = 0;
        _suppressedLinePhasePresentationRevision = 0;
        _suppressedLinePhasePromotionInputDigest = 0;
    }

    private void PruneDrainedLinePhaseTokensLocked() =>
        _retainedLinePhaseTokens.RemoveAll(static token => token.DrainCompletion.IsCompleted);

    private bool TryAdmitLinePhaseTokenLocked(out long generation)
    {
        generation = 0;
        PruneDrainedLinePhaseTokensLocked();
        if (_disposed
            || !_running
            || _runtime is null
            || _suppressedLinePhaseGeneration != _generation
            || _suppressedLinePhasePresentationRevision == 0
            || _currentLinePhaseToken is not null
            || _retainedLinePhaseTokens.Count >= 16
            || _nextLinePhaseTokenIdentity == ulong.MaxValue)
        {
            return false;
        }

        _nextLinePhaseTokenIdentity++;
        _currentLinePhaseToken = new LinePhasePresentationToken(
            _nextLinePhaseTokenIdentity,
            _runtime.RuntimeGeneration,
            _suppressedLinePhasePresentationRevision,
            promotionInputDigest: _suppressedLinePhasePromotionInputDigest);
        generation = _generation;
        ClearSuppressedLinePhaseLocked();
        return true;
    }

    private void RequestLinePhaseReadmission()
    {
        Action? before;
        lock (_gate) before = _beforeLinePhaseReadmissionForTesting;
        try { before?.Invoke(); }
        catch (Exception exception) { System.Diagnostics.Debug.WriteLine(exception); }

        Action? worker = null;
        ulong ticket = 0;
        var admitted = false;
        long generation = 0;
        lock (_gate)
        {
            if (_disposed || !_running || _suppressedLinePhasePresentationRevision == 0) return;
            if (_linePhaseReadmissionTicketCounter == ulong.MaxValue)
            {
                admitted = TryAdmitLinePhaseTokenLocked(out generation);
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
            QueueLinePhaseReadmissionInvalidation(generation);
            return;
        }

        if (worker is null) return;
        var accepted = false;
        try { accepted = TryQueueLinePhaseReadmission(worker); }
        catch (Exception exception) { System.Diagnostics.Debug.WriteLine(exception); }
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
        long generation = 0;
        lock (_gate)
        {
            if (!_linePhaseReadmissionScheduled || _activeLinePhaseReadmissionTicket != ticket) return;
            _linePhaseReadmissionScheduled = false;
            _activeLinePhaseReadmissionTicket = 0;
            admitted = TryAdmitLinePhaseTokenLocked(out generation);
        }
        if (admitted) QueueLinePhaseReadmissionInvalidation(generation);
    }

    private void RunLinePhaseReadmission(ulong ticket)
    {
        Action? workerHook;
        lock (_gate) workerHook = _linePhaseReadmissionWorkerForTesting;
        try { workerHook?.Invoke(); }
        catch (Exception exception) { System.Diagnostics.Debug.WriteLine(exception); }

        var admitted = false;
        long generation = 0;
        lock (_gate)
        {
            if (_disposed
                || !_running
                || !_linePhaseReadmissionScheduled
                || _activeLinePhaseReadmissionTicket != ticket)
            {
                return;
            }

            _linePhaseReadmissionScheduled = false;
            _activeLinePhaseReadmissionTicket = 0;
            admitted = TryAdmitLinePhaseTokenLocked(out generation);
        }
        if (admitted) QueueLinePhaseReadmissionInvalidation(generation);
    }

    private void QueueLinePhaseReadmissionInvalidation(long generation)
    {
        Action? observer;
        lock (_gate) observer = _linePhaseReadmissionInvalidationQueuedForTesting;
        try
        {
            observer?.Invoke();
        }
        catch (Exception exception) { System.Diagnostics.Debug.WriteLine(exception); }
        QueueInvalidation(generation);
    }

    private static ulong ComputeLinePhasePromotionInputDigest(
        IReadOnlyList<(SourceTileBranch Branch, SourceTileBranch.BranchCapture Capture)> captures,
        SymbolPreparationRuntime runtime)
    {
        var hash = HashLinePhaseValue(runtime.LineLabelPrerequisiteRevision, 14695981039346656037UL);
        foreach (var (branch, capture) in captures
                     .OrderBy(static item => item.Branch.Binding.Identity.SourceId, StringComparer.Ordinal)
                     .ThenBy(static item => item.Branch.Binding.Identity.BindingId))
        {
            hash = HashLinePhaseGuid(branch.Binding.Identity.BindingId, hash);
            hash = HashLinePhaseOrdinal(branch.Binding.Identity.SourceId, hash);
            hash = HashLinePhaseValue(capture.IsComplete ? 1UL : 0UL, hash);
            hash = HashLinePhaseValue(capture.HasDrawable ? 1UL : 0UL, hash);
            foreach (var outcome in capture.Outcomes
                         .OrderBy(static item => item.Placement.Tile.Z)
                         .ThenBy(static item => item.Placement.Tile.X)
                         .ThenBy(static item => item.Placement.Tile.Y)
                         .ThenBy(static item => item.Placement.Wrap))
            {
                hash = HashLinePhaseValue(unchecked((ulong)outcome.Placement.Tile.Z), hash);
                hash = HashLinePhaseValue(unchecked((ulong)outcome.Placement.Tile.X), hash);
                hash = HashLinePhaseValue(unchecked((ulong)outcome.Placement.Tile.Y), hash);
                hash = HashLinePhaseValue(unchecked((ulong)outcome.Placement.Wrap), hash);
                hash = HashLinePhaseValue((ulong)outcome.Outcome, hash);
                hash = HashLinePhaseValue(
                    unchecked((ulong)(outcome.ContentRevision?.Value ?? long.MinValue)),
                    hash);
            }
        }
        return hash;
    }

    private static void CommitEmptyLinePhase(
        SymbolPreparationRuntime runtime,
        HostingFrameId hosted,
        ulong promotionInputDigest)
    {
        var inputDigest = HashLinePhaseValue(runtime.LineLabelPrerequisiteRevision, promotionInputDigest);
        var viewportDigest = HashLinePhaseOrdinal(
            hosted.CameraDigest,
            HashLinePhaseOrdinal(hosted.ViewportDigest, 14695981039346656037UL));
        var frameKey = new LineRepeatPhaseFrameKey(
            runtime.RuntimeGeneration,
            hosted.SubmissionRevision,
            hosted.PresentationRevision,
            viewportDigest,
            runtime.GetLineRepeatPhaseInputRevision(hosted, inputDigest),
            LineRepeatPhaseInputState.Committed,
            inputDigest);
        using var resolved = runtime.LineRepeatPhaseRegistry.Resolve(
            frameKey,
            Array.Empty<LineRepeatPhaseDescriptor>());
    }

    private static ulong HashLinePhaseGuid(Guid value, ulong hash)
    {
        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes);
        foreach (var item in bytes)
        {
            hash ^= item;
            hash *= 1099511628211UL;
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

    private Submission CreateSubmission(
        CompiledStyle style,
        StyleRuntimeBinding runtimeBinding,
        IStyleAssetResolver assetResolver,
        MultiSourceBranchSnapshot[] bindings,
        ViewportSnapshot viewport,
        long generation,
        R0SubmissionCorrelation correlation,
        out RetirementWork? rollback)
    {
        rollback = null;
        SymbolPreparationRuntime? runtime = null;
        var branches = new List<SourceTileBranch>();
        try
        {
            Func<bool> invalidate = () => QueueRuntimeInvalidation(runtime);
            runtime = new SymbolPreparationRuntime(
                runtimeBinding.Context,
                assetResolver,
                GlyphBitmapLayout.Create(runtimeBinding.GlyphPaddingX, runtimeBinding.GlyphPaddingY),
                () => invalidate(),
                runtimeBinding.DiagnosticSink,
                _glyphOptions,
                spriteOptions: _spriteOptions,
                localGlyphResolver: new SkiaLocalGlyphResolver());
            RuntimeInvalidationCreatedForTesting?.Invoke(invalidate);
            var continuing = ReferenceEquals(assetResolver, _assetSnapshot) && _assetSnapshot?.Retry is not null;
            if (continuing && _runtime is not null) runtime.InheritRetries(_runtime);
            var preparer = new SkiaSymbolTilePreparer(_renderer, runtime);
            var labelPass = new SkiaLabelFramePass(runtime, _renderer, _lineCandidateHooksForTesting);
            foreach (var binding in bindings.Where(binding => style.Layers.Any(layer =>
                         layer.IsVisibleAt(viewport.Camera.Zoom)
                         && string.Equals(layer.SourceId, binding.Identity.SourceId, StringComparison.Ordinal))))
            {
                var branch = new SourceTileBranch(binding, preparer, _coordinatorOptions,
                    (assetResolver as IRetrySource)?.Retry, () => invalidate());
                branches.Add(branch);
                if (continuing && _branches.FirstOrDefault(old => old.Binding == binding) is { } previous)
                    branch.Coordinator.InheritRetries(previous.Coordinator);
                branch.Submit(viewport, style);
            }
            if (SubmissionFailureForTesting?.Invoke() is { } injectedFailure)
            {
                throw injectedFailure;
            }
            return new Submission(runtime, preparer, labelPass, branches.ToArray(), correlation);
        }
        catch
        {
            rollback = RegisterRetirementLocked(branches.ToArray(), runtime);
            throw;
        }
    }

    private void CommitSubmissionLocked(Submission submission)
    {
        _runtime = submission.Runtime;
        _preparer = submission.Preparer;
        _labelPass = submission.LabelPass;
        _branches = submission.Branches;
        _currentR0Correlation = submission.Correlation;
        _submissionRevision = checked(_submissionRevision + 1);
        _hasCurrentSubmission = true;
        _invalidationSequence = checked(_invalidationSequence + 1);
        _lastIssuedSequence = -1;
        _branchMonitorTasks = _branches.Select(branch =>
            StartBranchMonitorLocked(branch, branch.CurrentSubmission, _generation)).ToArray();
        QueueInvalidation(_generation);
    }

    private sealed record Submission(
        SymbolPreparationRuntime Runtime,
        SkiaSymbolTilePreparer Preparer,
        SkiaLabelFramePass LabelPass,
        SourceTileBranch[] Branches,
        R0SubmissionCorrelation Correlation);

    private Task StartBranchMonitorLocked(SourceTileBranch branch,
        SourceTileBranch.SubmissionSnapshot submission, long generation)
    {
        ThrowIfDisposedLocked();
        foreach (var (existingTask, existing) in _liveBranchMonitors)
        {
            if (!existingTask.IsCompleted && ReferenceEquals(existing.Branch, branch)
                && ReferenceEquals(existing.Submission, submission))
            {
                existing.Generation = generation;
                return existingTask;
            }
        }
        var monitor = new BranchMonitor(branch, submission, generation);
        var task = MonitorBranchAsync(monitor);
        _liveBranchMonitors.Add(task, monitor);
        _ = task.ContinueWith(completed =>
        {
            long completedGeneration;
            lock (_gate)
            {
                completedGeneration = monitor.Generation;
                ObserveBranchMonitorCompletionLocked(completed);
            }
            AfterBranchMonitorTrackingForTesting?.Invoke(completedGeneration);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private sealed class BranchMonitor(SourceTileBranch branch,
        SourceTileBranch.SubmissionSnapshot submission, long generation)
    {
        internal SourceTileBranch Branch { get; } = branch;
        internal SourceTileBranch.SubmissionSnapshot Submission { get; } = submission;
        // Read and updated under the session gate; one task follows one immutable snapshot.
        internal long Generation { get; set; } = generation;
    }

    private void ObserveBranchMonitorCompletionLocked(Task task)
    {
        if (task.IsFaulted) _firstBranchMonitorFault ??= task.Exception!.InnerException ?? task.Exception;
        _liveBranchMonitors.Remove(task);
    }

    private async Task MonitorBranchAsync(BranchMonitor monitor)
    {
        var needsFinalInvalidation = true;
        try
        {
            while (await monitor.Branch.WaitForProgressAsync(monitor.Submission, _lifetime.Token).ConfigureAwait(false))
            {
                long generation;
                lock (_gate) generation = monitor.Generation;
                BeforeBranchMonitorAdmissionForTesting?.Invoke(generation);
                lock (_gate)
                {
                    generation = monitor.Generation;
                    if (_disposed || !_running || generation != _generation
                        || !_branches.Contains(monitor.Branch)
                        || !ReferenceEquals(monitor.Branch.CurrentSubmission, monitor.Submission)) return;
                    needsFinalInvalidation = false;
                    if (monitor.Submission.Handle is { } handle)
                    {
                        foreach (var tile in monitor.Submission.Targets.Select(static item => item.Tile).Distinct())
                        {
                            var acquired = handle.TryAcquire(tile);
                            using var category = PreparedTileLease<SkiaPreparedTile>.BeginReleaseCategoryForTesting(
                                PreparedTileLeaseReleaseCategory.BranchProgressProbe);
                            acquired.Lease?.Dispose();
                            if (acquired.Outcome.IsTerminal) continue;
                            needsFinalInvalidation = true;
                            break;
                        }
                    }
                    QueueInvalidation(generation);
                }
                AfterBranchProgressInvalidationQueuedForTesting?.Invoke(generation);
            }
            lock (_gate)
            {
                var generation = monitor.Generation;
                if (_disposed || !_running || generation != _generation
                    || !_branches.Contains(monitor.Branch)
                    || !ReferenceEquals(monitor.Branch.CurrentSubmission, monitor.Submission)) return;
                if (needsFinalInvalidation) QueueInvalidation(generation);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
    }

    private void QueueInvalidation(long generation)
    {
        var startDispatcher = false;
        lock (_gate)
        {
            if (_disposed || !_running || generation != _generation) return;
            _invalidationPending = true;
            _pendingInvalidationGeneration = generation;
            if (!_invalidationDispatcherRunning)
            {
                _invalidationDispatcherRunning = true;
                startDispatcher = true;
            }
        }
        if (startDispatcher) _ = Task.Run(DrainInvalidations);
    }

    private bool QueueRuntimeInvalidation(SymbolPreparationRuntime? runtime)
    {
        lock (_gate)
        {
            if (_disposed || !_running || runtime is null || !ReferenceEquals(runtime, _runtime)) return false;
            QueueInvalidation(_generation);
            return true;
        }
    }

    private void DrainInvalidations()
    {
        while (true)
        {
            EventHandler<MultiSourceFrameInvalidatedEventArgs>? handlers;
            MultiSourceFrameInvalidatedEventArgs args;
            lock (_gate)
            {
                if (!_invalidationPending)
                {
                    _invalidationDispatcherRunning = false;
                    return;
                }
                var generation = _pendingInvalidationGeneration;
                _invalidationPending = false;
                if (_disposed || !_running || generation != _generation) continue;
                _invalidationSequence = checked(_invalidationSequence + 1);
                handlers = FrameInvalidated;
                args = new MultiSourceFrameInvalidatedEventArgs(
                    _generation,
                    _submissionRevision,
                    _invalidationSequence);
            }
            if (handlers is null) continue;
            foreach (EventHandler<MultiSourceFrameInvalidatedEventArgs> handler in handlers.GetInvocationList())
            {
                BeforeInvalidationDeliveryAdmissionForTesting?.Invoke();
                var admitted = false;
                lock (_gate)
                {
                    admitted = !_disposed && _running && args.Generation == _generation
                        && args.SubmissionRevision == _submissionRevision;
                }
                if (!admitted) break;
                AfterInvalidationDeliveryAdmissionForTesting?.Invoke();
                try { handler(this, args); }
                catch (Exception exception) { System.Diagnostics.Debug.WriteLine(exception); }
            }
        }
    }

    private RetirementWork? RegisterRetirementLocked(
        SourceTileBranch[] branches,
        SymbolPreparationRuntime? runtime)
    {
        if (branches.Length == 0 && runtime is null) return null;

        try { _beforeRetirementAdmissionForTesting?.Invoke(); }
        catch (Exception exception) { System.Diagnostics.Debug.WriteLine(exception); }

        var retirement = new RetirementWork(
            branches,
            runtime,
            _retirementCleanupStartedForTesting,
            _retirementCleanupObserverForTesting,
            _retirementCleanupFailureForTesting);
        _retirements.Add(retirement.Completion);
        if (_contentOwner is { } owner) _ownedBranchRetirements.Add(retirement.Completion, owner);
        _lastRetirementCompletionForTesting = retirement.Completion;
        _lastRetirementTrackingCompletionForTesting = retirement.TrackingCompletion;
        _ = retirement.Completion.ContinueWith(
            completed =>
            {
                lock (_gate)
                {
                    if (completed.IsFaulted)
                    {
                        _firstRetirementFault ??= completed.Exception?.InnerException
                            ?? completed.Exception;
                    }
                    _retirements.Remove(completed);
                    _ownedBranchRetirements.Remove(completed);
                }
                retirement.MarkTrackingCompleted();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        try { _afterRetirementAdmissionForTesting?.Invoke(); }
        catch (Exception exception) { System.Diagnostics.Debug.WriteLine(exception); }
        return retirement;
    }

    private OwnedContentRetirement RegisterOwnerRetirementLocked(OwnedMapContent.AsyncLease lease, Task[] drains)
    {
        var retirement = new OwnedContentRetirement(lease, drains);
        _retirements.Add(retirement.Completion);
        _ = retirement.Completion.ContinueWith(completed =>
        {
            lock (_gate)
            {
                if (completed.IsFaulted) _firstRetirementFault ??= completed.Exception?.InnerException;
                _retirements.Remove(completed);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return retirement;
    }

    public ValueTask DisposeAsync()
    {
        _tileLayerContext?.ThrowIfPresentationReentry();
        SourceTileBranch[] branches;
        SymbolPreparationRuntime? runtime;
        Task[] prior;
        Task[] linePhaseDrains;
        Task[] monitors;
        OwnedMapContent.AsyncLease? contentLease;
        lock (_gate)
        {
            if (_disposed) return new ValueTask(_disposeCompletion.Task);
            _disposed = true;
            _assetSnapshot?.Retire();
            _assetSnapshot = null;
            _running = false;
            ResetLinePhaseStateLocked();
            linePhaseDrains = _retainedLinePhaseTokens
                .Select(static token => token.DrainCompletion)
                .ToArray();
            branches = _branches;
            runtime = _runtime;
            prior = _retirements.ToArray();
            monitors = _liveBranchMonitors.Keys.ToArray();
            contentLease = _contentLease;
            _contentLease = null;
            _contentOwner = null;
            _branches = [];
            _branchMonitorTasks = [];
            _runtime = null;
            _preparer = null;
            _labelPass = null;
            _hasCurrentSubmission = false;
            _currentR0Correlation = default;
        }
        _lifetime.Cancel();
        _ = DisposeCoreAsync(branches, runtime, prior, linePhaseDrains, monitors, contentLease);
        return new ValueTask(_disposeCompletion.Task);
    }

    private async Task DisposeCoreAsync(
        SourceTileBranch[] branches,
        SymbolPreparationRuntime? runtime,
        Task[] prior,
        Task[] linePhaseDrains,
        Task[] monitors, OwnedMapContent.AsyncLease? contentLease)
    {
        Exception? firstFault = null;
        Exception? monitorFault = null;
        try
        {
            try { _tileLayerContext?.Dispose(); }
            catch (Exception exception) { firstFault ??= exception; }
            foreach (var branch in branches)
            {
                try { await branch.DisposeAsync().ConfigureAwait(false); }
                catch (Exception exception) { firstFault ??= exception; }
            }
            // Cancellation/branch shutdown releases waiters. Do not retire the current runtime
            // or dispose the lifetime source until even replaced monitors have exited.
            try { await Task.WhenAll(monitors).ConfigureAwait(false); }
            catch (Exception exception) { monitorFault = exception; }
            lock (_gate)
            {
                foreach (var task in monitors) ObserveBranchMonitorCompletionLocked(task);
                monitorFault = _firstBranchMonitorFault ?? monitorFault;
            }
            if (runtime is not null)
            {
                try
                {
                    runtime.RequestExternalRetirement();
                    await runtime.ExternalRetirementCompletion.ConfigureAwait(false);
                }
                catch (Exception exception) { firstFault ??= exception; }
            }
            try { await Task.WhenAll(prior).ConfigureAwait(false); }
            catch (Exception exception) { firstFault ??= exception; }
            try { await Task.WhenAll(linePhaseDrains).ConfigureAwait(false); }
            catch (Exception exception) { firstFault ??= exception; }
            Exception? retirementFault;
            lock (_gate)
            {
                _retirements.RemoveAll(static task => task.IsCompleted);
                _retainedLinePhaseTokens.Clear();
                retirementFault = _firstRetirementFault;
            }
            firstFault ??= retirementFault;
        }
        catch (Exception exception) { firstFault ??= exception; }
        finally
        {
            if (contentLease is not null)
            {
                try { await contentLease.DisposeAsync().ConfigureAwait(false); }
                catch (Exception exception) { firstFault ??= exception; }
            }
            lock (_gate) _retirements.RemoveAll(static task => task.IsCompleted);
            try { DisposeGeometryRasterCache(); }
            catch (Exception exception) { firstFault ??= exception; }
            try { _lifetime.Dispose(); }
            catch (Exception exception) { firstFault ??= exception; }
            firstFault ??= monitorFault;
            if (firstFault is null) _disposeCompletion.TrySetResult();
            else _disposeCompletion.TrySetException(firstFault);
        }
    }

    private void ThrowIfDisposedLocked()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(MultiSourceMapSession));
    }

    private static bool SameGeometryBindings(
        IReadOnlyList<MultiSourceBranchSnapshot> current,
        IReadOnlyList<MultiSourceBranchSnapshot> next)
    {
        if (current.Count != next.Count) return false;
        for (var index = 0; index < current.Count; index++)
        {
            if (current[index].Identity != next[index].Identity
                || !ReferenceEquals(current[index].OriginalSource, next[index].OriginalSource)
                || current[index].Descriptor != next[index].Descriptor)
                return false;
        }
        return true;
    }

    private Action? AdvanceGeometryRasterCacheForTransitionLocked(long generation)
    {
        if (!Monitor.IsEntered(_gate))
            throw new InvalidOperationException("The session gate must be held while advancing the geometry cache generation.");
        lock (_geometryCacheGenerationGate)
        {
            if (_geometryCacheDisposed || generation <= _geometryCacheGeneration) return null;
            var cleanup = _geometryRasterCache.AdvanceGenerationDeferred(generation);
            _geometryCacheGeneration = generation;
            return cleanup;
        }
    }

    private void DisposeGeometryRasterCache()
    {
        lock (_geometryCacheGenerationGate)
        {
            if (_geometryCacheDisposed) return;
            _geometryCacheDisposed = true;
            _geometryRasterCache.Dispose();
        }
    }

    private sealed class OwnedContentRetirement(OwnedMapContent.AsyncLease lease, Task[] drains)
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Completion => _completion.Task;
        internal void Start() => _ = RunAsync();

        private async Task RunAsync()
        {
            try { await Task.WhenAll(drains).ConfigureAwait(false); }
            catch (Exception) { /* Branch retirement tracks its own failure. */ }
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                _completion.TrySetResult();
            }
            catch (Exception ex) { _completion.TrySetException(ex); }
        }
    }

    private sealed class RetirementWork(
        SourceTileBranch[] branches,
        SymbolPreparationRuntime? runtime,
        Action? cleanupStarted,
        Action<string>? cleanupObserver,
        Func<string, Exception?>? cleanupFailure)
    {
        private readonly SourceTileBranch[] _branches = branches;
        private readonly SymbolPreparationRuntime? _runtime = runtime;
        private readonly Action? _cleanupStarted = cleanupStarted;
        private readonly Action<string>? _cleanupObserver = cleanupObserver;
        private readonly Func<string, Exception?>? _cleanupFailure = cleanupFailure;
        private readonly TaskCompletionSource _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _trackingCompletion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;

        internal Task Completion => _completion.Task;
        internal Task TrackingCompletion => _trackingCompletion.Task;

        internal void MarkTrackingCompleted() => _trackingCompletion.TrySetResult();

        internal void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return;
            _ = RunAsync();
        }

        private async Task RunAsync()
        {
            Exception? cleanupFault = null;
            try
            {
                Observe("started");
                try
                {
                    _cleanupStarted?.Invoke();
                }
                catch (Exception exception)
                {
                    cleanupFault = exception;
                }

                foreach (var branch in _branches)
                {
                    Observe("branch-attempt");
                    try
                    {
                        if (TryGetInjectedFailure("branch-attempt") is { } injectedFailure)
                        {
                            throw injectedFailure;
                        }
                        await branch.DisposeAsync().ConfigureAwait(false);
                        Observe("branch-completed");
                    }
                    catch (Exception exception)
                    {
                        cleanupFault ??= exception;
                    }
                }

                if (_runtime is not null)
                {
                    Observe("runtime-attempt");
                    try
                    {
                        if (TryGetInjectedFailure("runtime-attempt") is { } injectedFailure)
                        {
                            throw injectedFailure;
                        }
                        _runtime.RequestExternalRetirement();
                        await _runtime.ExternalRetirementCompletion.ConfigureAwait(false);
                        Observe("runtime-completed");
                    }
                    catch (Exception exception)
                    {
                        cleanupFault ??= exception;
                    }
                }

                if (cleanupFault is null) _completion.TrySetResult();
                else _completion.TrySetException(cleanupFault);
                Observe("completed");
            }
            catch (Exception exception)
            {
                _completion.TrySetException(exception);
            }

            void Observe(string phase)
            {
                try { _cleanupObserver?.Invoke(phase); }
                catch (Exception exception) { System.Diagnostics.Debug.WriteLine(exception); }
            }

            Exception? TryGetInjectedFailure(string phase)
            {
                try { return _cleanupFailure?.Invoke(phase); }
                catch (Exception exception) { return exception; }
            }
        }
    }

    private sealed class PreFrameRollback(
        IReadOnlyList<PreparedTileLease<SkiaPreparedTile>> leases,
        Func<Action<string>?> observer)
    {
        private int _rolledBack;
        private bool _planAndLeasesTransferred;
        internal ResolvedLabelFramePlan<SkiaPreparedTile>? LabelPlan { get; set; }
        internal LabelPathPresentationTerminalCapability? PresentationCapability { get; set; }

        internal void TransferPlanAndLeases()
        {
            _planAndLeasesTransferred = true;
            LabelPlan = null;
        }

        internal void TransferPresentation() => PresentationCapability = null;

        internal ExceptionDispatchInfo? Rollback(
            ExceptionDispatchInfo? primary,
            LabelPresentationTerminalReason terminal,
            PreparedTileLeaseReleaseCategory category = PreparedTileLeaseReleaseCategory.CaptureFailureCleanup,
            Action? beforeLeases = null)
        {
            if (Interlocked.Exchange(ref _rolledBack, 1) != 0) return primary;
            var first = primary;
            void Continue(string stage, Action action)
            {
                try { observer()?.Invoke(stage); }
                catch (Exception exception) { first ??= ExceptionDispatchInfo.Capture(exception); }
                try { action(); }
                catch (Exception exception) { first ??= ExceptionDispatchInfo.Capture(exception); }
            }

            if (!_planAndLeasesTransferred && LabelPlan is { } plan)
            {
                Continue("DisposeLabelPlan", plan.Dispose);
                LabelPlan = null;
            }
            if (PresentationCapability is { } capability)
            {
                Continue("AbortPresentation", () => capability.Abort(terminal));
                PresentationCapability = null;
            }
            if (!_planAndLeasesTransferred)
            {
                Continue("BeforeTileLeases", () => beforeLeases?.Invoke());
                IDisposable? categoryScope = null;
                Continue("BeginTileLeaseCategory", () =>
                    categoryScope = PreparedTileLease<SkiaPreparedTile>.BeginReleaseCategoryForTesting(category));
                for (var index = leases.Count - 1; index >= 0; index--)
                {
                    var lease = leases[index];
                    Continue("DisposeTileLease", lease.Dispose);
                }
                if (categoryScope is not null) Continue("EndTileLeaseCategory", categoryScope.Dispose);
            }
            return first;
        }

        internal void ThrowIfFailed(ExceptionDispatchInfo? failure) => failure?.Throw();
    }
}

internal sealed class MultiSourceFrameInvalidatedEventArgs : EventArgs
{
    internal MultiSourceFrameInvalidatedEventArgs(
        long generation,
        long submissionRevision,
        long sequence)
    {
        Generation = generation;
        SubmissionRevision = submissionRevision;
        Sequence = sequence;
    }

    internal long Generation { get; }
    internal long SubmissionRevision { get; }
    internal long Sequence { get; }
}
