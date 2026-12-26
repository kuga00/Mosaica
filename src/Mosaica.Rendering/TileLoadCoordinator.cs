using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering;

/// <summary>
/// Coordinates fetch, decode, and backend preparation for one tile source.
/// All mutable indexes are linearized by one gate; user code is always invoked
/// after leaving that gate.
/// </summary>
internal sealed class TileLoadCoordinator<TPrepared> : IAsyncDisposable
    where TPrepared : IPreparedTile
{
    private readonly object _gate = new();
    private readonly ITilePreparer<TPrepared> _preparer;
    private readonly IMvtTileSource _source;
    private readonly string _sourceId;
    private readonly DecodeTileDelegate _decoder;
    private readonly SemaphoreSlim _fetchPermits;
    private readonly SemaphoreSlim _cpuPermits;
    private readonly SemaphoreSlim _workSignal = new(0);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Task[] _workers;
    private readonly Lazy<Task> _shutdown;
    private readonly Queue<TPrepared> _deferredRawCleanup = new();
    private Task? _deferredRawCleanupTask;
    private bool _deferredRawCleanupStarted;

    internal Action? BeforeSubmitDeferredCleanupStartForTesting { get; set; }

    private readonly Dictionary<CoordKey, SourceWork> _sourceWork = new();
    private readonly MapRetry? _retry;
    private readonly Action? _recovered;
    private sealed class TileRetry(MapRetry owner)
    {
        internal MapRetry.Demand Demand = new(owner);
        internal TileLoadOutcome? Failure;
    }
    private readonly Dictionary<CoordKey, TileRetry> _retries = new();

    // Called only before this replacement coordinator's first submission.
    internal void InheritRetries(TileLoadCoordinator<TPrepared> previous)
    {
        lock (previous._gate)
        {
            foreach (var (key, prior) in previous._retries)
                _retries[key] = new TileRetry(_retry!) { Demand = prior.Demand.Copy(_lifetimeCts.Token), Failure = prior.Failure };
        }
    }
    private readonly Dictionary<CoordKey, PreparedTileKey> _prepareWork = new();
    private readonly Dictionary<PreparedTileKey, ReadyEntry> _ready = new();
    private readonly Dictionary<CoordKey, PreparedTileKey> _readyCurrent = new();
    private readonly Dictionary<CoordKey, SnapshotTarget> _snapshotTarget = new();
    private readonly List<PreparedTileKey> _offscreenReady = []; // Earliest exit from the viewport first.
    private readonly int _maxOffscreenReadyTiles;

    private CoordinatorState _state = CoordinatorState.Running;
    private TileSnapshotHandle<TPrepared>? _currentHandle;
    private long _latestGeneration;
    private long _targetVersion;
    private long _contentRevision;
    private long _fetchStartCount;
    private long _decodeStartCount;
    private long _prepareStartCount;
    private long _inputDuplicateCollapseCount;
    private long _queuedJoinCount;
    private long _inFlightJoinCount;
    private long _decodedReuseCount;
    private long _readyCurrentReuseCount;
    private Exception? _faultCause;
    private int _shutdownCoreStarts;

    public TileLoadCoordinator(
        ITilePreparer<TPrepared> preparer,
        IMvtTileSource source,
        TileLoadCoordinatorOptions? options = null)
        : this(source, preparer, options)
    {
    }

    public TileLoadCoordinator(
        IMvtTileSource source,
        ITilePreparer<TPrepared> preparer,
        TileLoadCoordinatorOptions? options = null, MapRetry? retry = null, Action? recovered = null)
    {
        _retry = retry;
        _recovered = recovered;
        _preparer = preparer ?? throw new ArgumentNullException(nameof(preparer));
        _source = source ?? throw new ArgumentNullException(nameof(source));
        options ??= new TileLoadCoordinatorOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxOffscreenReadyTiles);
        _maxOffscreenReadyTiles = options.MaxOffscreenReadyTiles;

        _sourceId = source.Descriptor?.Id
            ?? throw new ArgumentException("The source descriptor must not be null.", nameof(source));
        if (string.IsNullOrWhiteSpace(_sourceId))
        {
            throw new ArgumentException("The source descriptor id must not be empty.", nameof(source));
        }

        _decoder = options.Decoder ?? (static payload => MvtDecoder.Decode(payload));
        _fetchPermits = new SemaphoreSlim(options.MaxConcurrentFetches, options.MaxConcurrentFetches);
        _cpuPermits = new SemaphoreSlim(
            options.MaxConcurrentDecodePrepares,
            options.MaxConcurrentDecodePrepares);
        _shutdown = new Lazy<Task>(ShutdownAsyncCore, LazyThreadSafetyMode.ExecutionAndPublication);

        _workers = new Task[options.WorkerCount];
        for (var i = 0; i < _workers.Length; i++)
        {
            _workers[i] = WorkerLoopAsync();
        }
    }

    /// <summary>Submits a new desired set using caller-supplied priorities.</summary>
    public TileSnapshotHandle<TPrepared> SubmitSnapshot(
        IEnumerable<TileSnapshotItem> items,
        CompiledStyle style)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(style);

        // Enumerate caller code before entering the gate.
        var materialized = items.ToArray();
        var priorities = new Dictionary<CoordKey, int>();
        long inputDuplicateCollapseCount = 0;
        foreach (var item in materialized)
        {
            var key = new CoordKey(_sourceId, item.Tile);
            if (!priorities.TryGetValue(key, out var current))
            {
                priorities[key] = item.Priority;
            }
            else
            {
                inputDuplicateCollapseCount = SaturatingIncrement(inputDuplicateCollapseCount);
                if (item.Priority < current)
                {
                    priorities[key] = item.Priority;
                }
            }
        }

        // These properties are injected user code and are intentionally read
        // before the linearization lock.
        var backendKind = _preparer.BackendKind;
        var styleRevision = style.Revision;
        var actions = new TerminalActions();
        TileSnapshotHandle<TPrepared> handle;
        bool registeredDeferredRaws;

        lock (_gate)
        {
            ThrowIfNotRunningLocked();

            var generation = checked(++_latestGeneration);
            var targetVersion = checked(++_targetVersion);

            _inputDuplicateCollapseCount = SaturatingAdd(
                _inputDuplicateCollapseCount,
                inputDuplicateCollapseCount);
            foreach (var key in priorities.Keys)
            {
                if (!_sourceWork.TryGetValue(key, out var existing))
                {
                    continue;
                }

                switch (existing.State)
                {
                    case WorkState.FetchQueued:
                    case WorkState.CpuQueued:
                        _queuedJoinCount = SaturatingIncrement(_queuedJoinCount);
                        break;
                    case WorkState.WaitingFetchPermit:
                    case WorkState.Fetching:
                    case WorkState.WaitingCpuPermit:
                    case WorkState.Decoding:
                    case WorkState.Preparing:
                        _inFlightJoinCount = SaturatingIncrement(_inFlightJoinCount);
                        break;
                }
            }

            if (_currentHandle is { } previous)
            {
                MarkHandleTerminalLocked(previous, TileLoadOutcome.Superseded, actions);
            }

            RetireReadyThatNoLongerMatchesLocked(actions, priorities, styleRevision, backendKind);
            _snapshotTarget.Clear();
            foreach (var (key, priority) in priorities)
            {
                _snapshotTarget[key] = new SnapshotTarget(
                    key.SourceId,
                    key.Tile,
                    style,
                    styleRevision,
                    backendKind,
                    priority,
                    targetVersion);
            }

            RemoveQueuedWorkThatIsNoLongerDesiredLocked();
            foreach (var old in _retries.Keys.Where(k => !priorities.ContainsKey(k)).ToArray())
            {
                _retries[old].Demand.CancelWait();
                _retries.Remove(old);
            }
            if (_currentHandle is null)
                foreach (var (key, inherited) in _retries)
                    inherited.Demand.Resume(_lifetimeCts.Token, () => ResumeFetch(key, inherited));

            var state = new HandleState<TPrepared>();
            foreach (var key in priorities.Keys)
            {
                state.Desired.Add(key.Tile);
                if (_retries.TryGetValue(key, out var waiting) && waiting.Failure is { } failure)
                    state.Outcomes[key.Tile] = failure;
            }

            handle = new TileSnapshotHandle<TPrepared>(this, generation, state);
            _currentHandle = handle;

            // Ready inheritance uses the resident index; it does not reconstruct
            // a content revision from sourceWork (sourceWork is deliberately gone
            // after publish).
            foreach (var key in priorities.Keys)
            {
                if (_readyCurrent.TryGetValue(key, out var preparedKey)
                    && _ready.TryGetValue(preparedKey, out var entry)
                    && !entry.Retired
                    && MatchesTarget(preparedKey, _snapshotTarget[key]))
                {
                    state.Outcomes[key.Tile] = TileLoadOutcome.Ready;
                    _readyCurrentReuseCount = SaturatingIncrement(_readyCurrentReuseCount);
                }
            }

            actions.Merge(ReconcileLocked());
            registeredDeferredRaws = actions.Raws.Count != 0;
            foreach (var raw in actions.Raws) _deferredRawCleanup.Enqueue(raw);
            actions.Raws.Clear();
        }

        if (registeredDeferredRaws)
        {
            BeforeSubmitDeferredCleanupStartForTesting?.Invoke();
            StartDeferredRawCleanup();
        }
        ExecuteActionsOutside(actions);
        return handle;
    }

    private void StartDeferredRawCleanup()
    {
        Task task;
        lock (_gate)
        {
            if (_state == CoordinatorState.Disposed || _deferredRawCleanupTask is not null) return;
            _deferredRawCleanupTask = task = new Task(DrainDeferredRawCleanup, TaskCreationOptions.DenyChildAttach);
        }

        task.Start(TaskScheduler.Default);
    }

    private void DrainDeferredRawCleanup()
    {
        lock (_gate)
        {
            // Shutdown owns the queue if it closed before this worker entered.
            if (_state == CoordinatorState.Disposed) return;
            _deferredRawCleanupStarted = true;
        }

        while (true)
        {
            TPrepared raw;
            lock (_gate)
            {
                if (_state == CoordinatorState.Disposed || !_deferredRawCleanup.TryDequeue(out raw!))
                {
                    _deferredRawCleanupStarted = false;
                    _deferredRawCleanupTask = null;
                    return;
                }
            }

            // A fatal failure faults this task without clearing it. Shutdown
            // observes it and takes ownership of the work still in the queue.
            DisposeOutside(raw);
        }
    }

    public TileSnapshotHandle<TPrepared> SubmitSnapshot(
        IEnumerable<TileLoadRequest> items,
        CompiledStyle style)
    {
        ArgumentNullException.ThrowIfNull(items);
        return SubmitSnapshot(items.Select(static item => item.ToSnapshotItem()), style);
    }

    public TileSnapshotHandle<TPrepared> SubmitSnapshot(
        IEnumerable<TilePlacement> placements,
        CompiledStyle style,
        int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(placements);
        return SubmitSnapshot(
            placements.Select(placement => new TileSnapshotItem(placement, priority)),
            style);
    }

    public ValueTask DisposeAsync() => new(_shutdown.Value);

    internal TileAcquireResult<TPrepared> TryAcquire(
        TileSnapshotHandle<TPrepared> handle,
        TileId tile) => TryAcquire(handle, tile, out _);

    internal TileAcquireResult<TPrepared> TryAcquire(
        TileSnapshotHandle<TPrepared> handle, TileId tile, out bool retryRemaining)
    {
        ArgumentNullException.ThrowIfNull(handle);
        retryRemaining = false;
        lock (_gate)
        {
            if (_state is CoordinatorState.Disposing or CoordinatorState.Disposed)
            {
                throw new ObjectDisposedException(nameof(TileLoadCoordinator<TPrepared>));
            }

            if (_state == CoordinatorState.Faulted)
            {
                return new TileAcquireResult<TPrepared>(
                    TileLoadOutcome.Faulted(_faultCause!),
                    lease: null);
            }

            if (handle.State.Superseded)
            {
                return new TileAcquireResult<TPrepared>(TileLoadOutcome.Superseded, lease: null);
            }

            if (!handle.State.Desired.Contains(tile))
            {
                return new TileAcquireResult<TPrepared>(TileLoadOutcome.NotRequested, lease: null);
            }

            if (handle.State.Outcomes.TryGetValue(tile, out var outcome))
            {
                if (outcome.Kind == TileLoadOutcomeKind.Ready
                    && TryFindReadyForTileLocked(handle, tile, out var preparedKey, out var entry))
                {
                    entry.LeaseCount++;
                    var lease = CreateLease(preparedKey, entry);
                    return new TileAcquireResult<TPrepared>(TileLoadOutcome.Ready, lease);
                }

                // Recovery can remove the reservation before the frame is evaluated.
                // Capture its status under the same lock as this tile's outcome.
                retryRemaining = outcome.Kind == TileLoadOutcomeKind.TransientFailure
                    && _retries.TryGetValue(new CoordKey(_sourceId, tile), out var retry)
                    && !retry.Demand.Exhausted;
                return new TileAcquireResult<TPrepared>(outcome, lease: null);
            }

            return new TileAcquireResult<TPrepared>(TileLoadOutcome.Pending, lease: null);
        }
    }

    internal ValueTask<TileLoadOutcome> WaitForOutcomeAsync(
        TileSnapshotHandle<TPrepared> handle,
        TileId tile,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var immediate = GetImmediateOutcomeLocked(handle, tile);
            if (immediate is not null)
            {
                return new ValueTask<TileLoadOutcome>(immediate);
            }

            if (!handle.State.Waiters.TryGetValue(tile, out var waiter))
            {
                waiter = new TaskCompletionSource<TileLoadOutcome>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                handle.State.Waiters[tile] = waiter;
            }

            return new ValueTask<TileLoadOutcome>(waiter.Task.WaitAsync(cancellationToken));
        }
    }

    internal int SourceWorkCount
    {
        get { lock (_gate) return _sourceWork.Count; }
    }

    internal int PrepareWorkCount
    {
        get { lock (_gate) return _prepareWork.Count; }
    }

    internal int ReadyCount
    {
        get { lock (_gate) return _ready.Count; }
    }

    internal int ReadyCurrentCount
    {
        get { lock (_gate) return _readyCurrent.Count; }
    }

    /// <summary>
    /// Copies the outcome and pending scheduler phase for every desired tile at
    /// one coordinator gate boundary. A handle from a superseded snapshot is
    /// rejected so a caller can never combine observations from two snapshots.
    /// </summary>
    internal TileWorkDiagnosticSnapshot? CaptureWorkDiagnostics(
        TileSnapshotHandle<TPrepared> handle)
    {
        ArgumentNullException.ThrowIfNull(handle);

        lock (_gate)
        {
            if (!ReferenceEquals(_currentHandle, handle)
                || handle.State.Superseded
                || _state is CoordinatorState.Disposing or CoordinatorState.Disposed)
            {
                return null;
            }

            var items = new Dictionary<TileId, TileWorkDiagnosticItem>(handle.State.Desired.Count);
            foreach (var tile in handle.State.Desired)
            {
                if (handle.State.Outcomes.TryGetValue(tile, out var outcome))
                {
                    PreparedTileKey? preparedKey = null;
                    if (outcome.Kind == TileLoadOutcomeKind.Ready
                        && _readyCurrent.TryGetValue(new CoordKey(_sourceId, tile), out var currentKey)
                        && _ready.TryGetValue(currentKey, out var currentEntry)
                        && !currentEntry.Retired)
                    {
                        preparedKey = currentKey;
                    }

                    items[tile] = new TileWorkDiagnosticItem(outcome, PendingPhase: null)
                    {
                        PreparedKey = preparedKey,
                    };
                    continue;
                }

                var key = new CoordKey(_sourceId, tile);
                if (_sourceWork.TryGetValue(key, out var work))
                {
                    items[tile] = new TileWorkDiagnosticItem(
                        Outcome: null,
                        PendingPhase: ToDiagnosticPhase(work.State));
                }
                else
                {
                    // No outcome and no work is the diagnostic distinction the
                    // UI needs in order to report PendingNoWork.
                    items[tile] = new TileWorkDiagnosticItem(null, PendingPhase: null);
                }
            }

            var immutableItems = new ReadOnlyDictionary<TileId, TileWorkDiagnosticItem>(items);
            var retiredProtectedCount = 0;
            foreach (var entry in _ready.Values)
            {
                if (entry.Retired && (entry.LeaseCount != 0 || entry.PinCount != 0))
                {
                    retiredProtectedCount++;
                }
            }

            return new TileWorkDiagnosticSnapshot(handle.Generation, immutableItems)
            {
                FetchStartCount = _fetchStartCount,
                DecodeStartCount = _decodeStartCount,
                PrepareStartCount = _prepareStartCount,
                InputDuplicateCollapseCount = _inputDuplicateCollapseCount,
                QueuedJoinCount = _queuedJoinCount,
                InFlightJoinCount = _inFlightJoinCount,
                DecodedReuseCount = _decodedReuseCount,
                ReadyCurrentReuseCount = _readyCurrentReuseCount,
                RetiredProtectedCount = retiredProtectedCount,
                SourceWorkCount = _sourceWork.Count,
                PrepareWorkCount = _prepareWork.Count,
                ReadyCount = _ready.Count,
                ReadyCurrentCount = _readyCurrent.Count,
                LatestGeneration = _latestGeneration,
                CoordinatorState = ToDiagnosticState(_state),
            };
        }
    }

    internal int ShutdownCoreStarts => Volatile.Read(ref _shutdownCoreStarts);

    private async Task WorkerLoopAsync()
    {
        try
        {
            while (true)
            {
                WorkItem? item;
                lock (_gate)
                {
                    if (_state is not CoordinatorState.Running)
                    {
                        return;
                    }

                    item = TakeQueuedLocked();
                }

                if (item is null)
                {
                    try
                    {
                        await _workSignal.WaitAsync(_lifetimeCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
                    {
                        return;
                    }

                    continue;
                }

                if (item.Value.Kind == WorkKind.Fetch)
                {
                    await ProcessFetchAsync(item.Value.Key).ConfigureAwait(false);
                }
                else
                {
                    await ProcessCpuAsync(item.Value.Key).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            var actions = new TerminalActions();
            lock (_gate)
            {
                actions.Merge(FaultLocked(exception));
            }

            ExecuteActionsOutside(actions);
        }
    }

    private async Task ProcessFetchAsync(CoordKey key)
    {
        var permitHeld = false;
        var actions = new TerminalActions();
        try
        {
            try
            {
                await _fetchPermits.WaitAsync(_lifetimeCts.Token).ConfigureAwait(false);
                permitHeld = true;
            }
            catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
            {
                lock (_gate) actions.Merge(FinishItemLocked(key, outcome: null));
                return;
            }

            TileRetry? reservation = null;
            lock (_gate)
            {
                if (!_snapshotTarget.ContainsKey(key)
                    || !_sourceWork.TryGetValue(key, out var work))
                {
                    actions.Merge(FinishItemLocked(key, outcome: null));
                    return;
                }

                work.State = WorkState.Fetching;
                if (_retry is not null && !_retries.TryGetValue(key, out reservation))
                    _retries[key] = reservation = new(_retry);
                _fetchStartCount = SaturatingIncrement(_fetchStartCount);
            }

            MvtFetchResult? result;
            using var attempt = _retry is null ? null : new MapRetry.Attempt();
            try
            {
                result = await AwaitFetchWithShutdownAsync(key.Tile, reservation?.Demand, attempt).ConfigureAwait(false);
            }
            catch (Exception exception) when (!IsProcessFatal(exception))
            {
                // Thrown failures must settle the same reservation as returned failures.
                // Preserve the legacy classification for sources without automatic retry.
                var failure = exception is OperationCanceledException
                    ? new FailureInfo("Tile fetch was cancelled.")
                    : new FailureInfo("Tile fetch failed.", exception);
                result = _lifetimeCts.IsCancellationRequested ? null
                    : attempt is null || exception is HttpRequestException or IOException or TimeoutException
                        or OperationCanceledException
                    ? MvtFetchResult.FromTransientFailure(key.Tile, failure)
                    : MvtFetchResult.FromPermanentFailure(key.Tile, failure);
            }

            if (result is null)
            {
                lock (_gate) actions.Merge(FinishItemLocked(key, outcome: null));
                return;
            }

            if (result.Tile != key.Tile)
            {
                lock (_gate)
                {
                    actions.Merge(FaultLocked(new InvalidOperationException(
                        "The tile source returned a result for a different tile.")));
                }

                return;
            }

            lock (_gate)
            {
                if (!_snapshotTarget.ContainsKey(key)
                    || !_sourceWork.TryGetValue(key, out var work))
                {
                    actions.Merge(FinishItemLocked(key, outcome: null));
                }
                else
                {
                    switch (result)
                    {
                        case MvtFetchResult.Data data:
                            work.AcceptedContentRevision = new TileContentRevision(
                                checked(++_contentRevision));
                            work.Payload = data.Payload;
                            work.Decoded = null;
                            work.LastPreparedKey = null;
                            work.State = WorkState.CpuQueued;
                            actions.SignalCount++;
                            actions.Merge(ReconcileLocked());
                            break;
                        case MvtFetchResult.NoData noData:
                            actions.Merge(FinishItemLocked(
                                key,
                                TileLoadOutcome.NoData(noData.Reason)));
                            break;
                        case MvtFetchResult.TransientFailure transient:
                            var failure = TileLoadOutcome.Transient(transient.Failure, transient.Metadata?.RetryAfter,
                                transient.Metadata?.HttpStatusCode);
                            if (attempt is not null)
                            {
                                if (!_retries.TryGetValue(key, out var waiting))
                                    _retries[key] = waiting = new TileRetry(_retry!);
                                if (attempt.Deferred is null) waiting.Failure = failure;
                                if (!waiting.Demand.Schedule(attempt, _lifetimeCts.Token, () => ResumeFetch(key, waiting)))
                                    actions.Recovered = true; // Last retry: re-evaluate an otherwise empty frame.
                                if (attempt.Deferred is not null)
                                {
                                    _sourceWork.Remove(key);
                                    break;
                                }
                            }
                            actions.Merge(FinishItemLocked(
                                key, failure));
                            break;
                        case MvtFetchResult.PermanentFailure permanent:
                            actions.Merge(FinishItemLocked(
                                key,
                                TileLoadOutcome.Permanent(permanent.Failure, permanent.Metadata?.HttpStatusCode)));
                            break;
                        default:
                            actions.Merge(FaultLocked(new InvalidOperationException(
                                "The tile source returned an unknown result type.")));
                            break;
                    }
                }
            }
        }
        finally
        {
            ExecuteActionsOutside(actions);
            if (permitHeld)
            {
                _fetchPermits.Release();
            }
        }
    }

    private async Task ProcessCpuAsync(CoordKey key)
    {
        var permitHeld = false;
        var actions = new TerminalActions();
        try
        {
            try
            {
                await _cpuPermits.WaitAsync(_lifetimeCts.Token).ConfigureAwait(false);
                permitHeld = true;
            }
            catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
            {
                lock (_gate) actions.Merge(FinishItemLocked(key, outcome: null));
                return;
            }

            DecodedVectorTile? decoded;
            ReadOnlyMemory<byte> payload;
            lock (_gate)
            {
                if (!_snapshotTarget.ContainsKey(key)
                    || !_sourceWork.TryGetValue(key, out var work))
                {
                    actions.Merge(FinishItemLocked(key, outcome: null));
                    return;
                }

                decoded = work.Decoded;
                payload = work.Payload ?? ReadOnlyMemory<byte>.Empty;
                if (decoded is null)
                {
                    work.State = WorkState.Decoding;
                    _decodeStartCount = SaturatingIncrement(_decodeStartCount);
                }
            }

            if (decoded is null)
            {
                try
                {
                    decoded = _decoder(payload.Span);
                }
                catch (Exception exception) when (!IsProcessFatal(exception))
                {
                    lock (_gate)
                    {
                        actions.Merge(FinishItemLocked(
                            key,
                            TileLoadOutcome.DecodeFailure(exception)));
                    }

                    return;
                }

                if (decoded is null)
                {
                    lock (_gate)
                    {
                        actions.Merge(FaultLocked(new InvalidOperationException(
                            "The decoder returned null.")));
                    }

                    return;
                }

                lock (_gate)
                {
                    if (!_snapshotTarget.ContainsKey(key)
                        || !_sourceWork.TryGetValue(key, out var work))
                    {
                        actions.Merge(FinishItemLocked(key, outcome: null));
                        return;
                    }

                    work.Decoded = decoded;
                    work.State = WorkState.Decoded;
                }
            }

            CompiledStyle capturedStyle;
            PreparedTileKey capturedKey;
            lock (_gate)
            {
                if (!_snapshotTarget.ContainsKey(key)
                    || !_sourceWork.TryGetValue(key, out var work))
                {
                    actions.Merge(FinishItemLocked(key, outcome: null));
                    return;
                }

                var expected = ExpectedKeyLocked(key);
                if (expected is null)
                {
                    actions.Merge(FinishItemLocked(key, outcome: null));
                    return;
                }

                if (_ready.TryGetValue(expected.Value, out var existing) && !existing.Retired)
                {
                    actions.Merge(FinishItemLocked(key, TileLoadOutcome.Ready));
                    return;
                }

                if (_prepareWork.TryGetValue(key, out var oldClaim)
                    && oldClaim != expected.Value)
                {
                    _prepareWork.Remove(key);
                    work.ActivePrepare = null;
                }

                var target = _snapshotTarget[key];
                capturedStyle = target.Style;
                capturedKey = expected.Value;
                _prepareWork[key] = capturedKey;
                work.ActivePrepare = capturedKey;
                work.State = WorkState.Preparing;
                _prepareStartCount = SaturatingIncrement(_prepareStartCount);
                work.LastPreparedKey = capturedKey;
            }

            TPrepared prepared;
            try
            {
                prepared = _preparer.PrepareTile(
                    key.SourceId,
                    key.Tile,
                    decoded,
                    capturedStyle,
                    capturedKey.ContentRevision);
            }
            catch (Exception exception) when (!IsProcessFatal(exception))
            {
                lock (_gate)
                {
                    if (_snapshotTarget.ContainsKey(key)
                        && ExpectedKeyLocked(key) is { } expected
                        && expected == capturedKey)
                    {
                        actions.Merge(FinishItemLocked(
                            key,
                            TileLoadOutcome.PrepareFailure(exception)));
                    }
                    else
                    {
                        ClearPrepareClaimLocked(key);
                        actions.Merge(ReconcileLocked());
                    }
                }

                return;
            }

            if (prepared is null)
            {
                lock (_gate)
                {
                    actions.Merge(FaultLocked(new InvalidOperationException(
                        "The preparer returned null.")));
                }

                return;
            }

            if (prepared.Key != capturedKey)
            {
                actions.Raws.Add(prepared);
                lock (_gate)
                {
                    actions.Merge(FaultLocked(new InvalidOperationException(
                        "The prepared tile key does not match the expected key.")));
                }

                return;
            }

            lock (_gate)
            {
                if (!_snapshotTarget.ContainsKey(key)
                    || ExpectedKeyLocked(key) is not { } expected
                    || expected != capturedKey)
                {
                    actions.Raws.Add(prepared);
                    ClearPrepareClaimLocked(key);
                    actions.Merge(ReconcileLocked());
                }
                else
                {
                    _ready[capturedKey] = new ReadyEntry(prepared);
                    _readyCurrent[key] = capturedKey;
                    if (_currentHandle is { } currentHandle)
                    {
                        currentHandle.State.Outcomes[key.Tile] = TileLoadOutcome.Ready;
                    }

                    actions.Merge(FinishItemLocked(key, TileLoadOutcome.Ready));
                }
            }
        }
        finally
        {
            ExecuteActionsOutside(actions);
            if (permitHeld)
            {
                _cpuPermits.Release();
            }
        }
    }

    private void ResumeFetch(CoordKey key, TileRetry waiting)
    {
        lock (_gate)
        {
            if (_state != CoordinatorState.Running || !_snapshotTarget.ContainsKey(key)
                || _retries.GetValueOrDefault(key) != waiting || _sourceWork.ContainsKey(key)) return;
            _sourceWork[key] = new SourceWork { State = WorkState.FetchQueued };
            _workSignal.Release();
        }
    }

    private async Task<MvtFetchResult?> AwaitFetchWithShutdownAsync(TileId tile, MapRetry.Demand? demand, MapRetry.Attempt? attempt)
    {
        var fetchTask = demand is null ? _source.FetchAsync(tile, _lifetimeCts.Token).AsTask()
            : demand.Fetch(attempt!, _lifetimeCts.Token, token => _source.FetchAsync(tile, token).AsTask());
        try
        {
            return await fetchTask.WaitAsync(_lifetimeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            // A source may ignore the token and fault after shutdown has detached
            // this worker. Observe that eventual fault without retaining a
            // per-fetch cancellation delay/registration until coordinator dispose.
            _ = fetchTask.ContinueWith(
                task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            return null;
        }
    }

    private TerminalActions ReconcileLocked()
    {
        var actions = new TerminalActions();
        if (_currentHandle is null || _state != CoordinatorState.Running)
        {
            return actions;
        }

        foreach (var (key, target) in _snapshotTarget)
        {
            if (_retries.ContainsKey(key) && !_sourceWork.ContainsKey(key)) continue;
            if (_currentHandle.State.Outcomes.TryGetValue(key.Tile, out var outcome)
                && outcome.Kind != TileLoadOutcomeKind.Pending)
            {
                continue;
            }

            if (_readyCurrent.TryGetValue(key, out var currentKey)
                && _ready.TryGetValue(currentKey, out var currentEntry)
                && !currentEntry.Retired
                && MatchesTarget(currentKey, target))
            {
                _currentHandle.State.Outcomes[key.Tile] = TileLoadOutcome.Ready;
                continue;
            }

            var expected = ExpectedKeyLocked(key);
            if (expected is not null
                && _ready.TryGetValue(expected.Value, out var ready)
                && !ready.Retired)
            {
                _currentHandle.State.Outcomes[key.Tile] = TileLoadOutcome.Ready;
                continue;
            }

            if (_sourceWork.TryGetValue(key, out var work))
            {
                if (work.ActivePrepare is not null
                    || work.State is WorkState.WaitingCpuPermit or WorkState.Decoding or WorkState.Preparing
                    or WorkState.WaitingFetchPermit or WorkState.Fetching)
                {
                    continue;
                }

                if (work.State is WorkState.FetchQueued or WorkState.CpuQueued)
                {
                    continue;
                }

                if (work.Payload is not null || work.Decoded is not null)
                {
                    if (work.State == WorkState.Decoded
                        && work.Decoded is not null
                        && work.LastPreparedKey is { } previousPrepared
                        && ExpectedKeyLocked(key) is { } expectedReuse
                        && previousPrepared != expectedReuse)
                    {
                        _decodedReuseCount = SaturatingIncrement(_decodedReuseCount);
                    }

                    work.State = WorkState.CpuQueued;
                    actions.SignalCount++;
                    continue;
                }
            }
            else
            {
                _sourceWork[key] = new SourceWork { State = WorkState.FetchQueued };
                actions.SignalCount++;
            }
        }

        return actions;
    }

    private WorkItem? TakeQueuedLocked()
    {
        CoordKey? selected = null;
        WorkKind kind = default;

        foreach (var (key, work) in _sourceWork)
        {
            if (!_snapshotTarget.ContainsKey(key))
            {
                continue;
            }

            var candidateKind = work.State switch
            {
                WorkState.FetchQueued => WorkKind.Fetch,
                WorkState.CpuQueued => WorkKind.Cpu,
                _ => (WorkKind?)null,
            };
            if (candidateKind is null)
            {
                continue;
            }

            if (selected is null || IsEarlier(key, selected.Value))
            {
                selected = key;
                kind = candidateKind.Value;
            }
        }

        if (selected is not { } chosen)
        {
            return null;
        }

        var selectedWork = _sourceWork[chosen];
        selectedWork.State = kind == WorkKind.Fetch
            ? WorkState.WaitingFetchPermit
            : WorkState.WaitingCpuPermit;
        return new WorkItem(chosen, kind);
    }

    private bool IsEarlier(CoordKey left, CoordKey right)
    {
        var leftPriority = _snapshotTarget[left].Priority;
        var rightPriority = _snapshotTarget[right].Priority;
        if (leftPriority != rightPriority)
        {
            return leftPriority < rightPriority;
        }

        var z = left.Tile.Z.CompareTo(right.Tile.Z);
        if (z != 0) return z < 0;
        var x = left.Tile.X.CompareTo(right.Tile.X);
        if (x != 0) return x < 0;
        return left.Tile.Y < right.Tile.Y;
    }

    private void RemoveQueuedWorkThatIsNoLongerDesiredLocked()
    {
        foreach (var (key, work) in _sourceWork.ToArray())
        {
            if (_snapshotTarget.ContainsKey(key))
            {
                continue;
            }

            if (work.State is WorkState.FetchQueued or WorkState.CpuQueued)
            {
                _sourceWork.Remove(key);
            }
        }
    }

    private void RetireReadyThatNoLongerMatchesLocked(TerminalActions actions,
        Dictionary<CoordKey, int> nextTargets, long styleRevision, RenderBackendKind backendKind)
    {
        var newOffscreen = new List<PreparedTileKey>();
        foreach (var (preparedKey, entry) in _ready.OrderBy(pair => pair.Key.Tile.Z)
                     .ThenBy(pair => pair.Key.Tile.X).ThenBy(pair => pair.Key.Tile.Y).ToArray())
        {
            if (entry.Retired)
            {
                continue;
            }

            var coord = ToCoordKey(preparedKey);
            var isCurrent = nextTargets.ContainsKey(coord);
            if (preparedKey.StyleRevision != styleRevision || preparedKey.BackendKind != backendKind
                || !isCurrent && _maxOffscreenReadyTiles == 0)
            {
                Retire(preparedKey, entry);
            }
            else if (!isCurrent) newOffscreen.Add(preparedKey);
        }
        var retained = newOffscreen.ToHashSet();
        _offscreenReady.RemoveAll(key => !retained.Contains(key));
        foreach (var key in newOffscreen)
            if (!_offscreenReady.Contains(key)) _offscreenReady.Add(key);
        while (_offscreenReady.Count > _maxOffscreenReadyTiles)
        {
            var key = _offscreenReady[0];
            _offscreenReady.RemoveAt(0);
            Retire(key, _ready[key]);
        }

        void Retire(PreparedTileKey key, ReadyEntry entry)
        {
            entry.Retired = true;
            if (_readyCurrent.TryGetValue(ToCoordKey(key), out var current) && current == key)
                _readyCurrent.Remove(ToCoordKey(key));
            if (TryTakeIfDisposableLocked(key, entry, out var raw)) actions.Raws.Add(raw);
        }
    }

    private PreparedTileKey? ExpectedKeyLocked(CoordKey key)
    {
        if (!_snapshotTarget.TryGetValue(key, out var target))
        {
            return null;
        }

        if (_readyCurrent.TryGetValue(key, out var currentKey)
            && _ready.TryGetValue(currentKey, out var entry)
            && !entry.Retired
            && MatchesTarget(currentKey, target))
        {
            return currentKey;
        }

        if (_sourceWork.TryGetValue(key, out var work)
            && work.AcceptedContentRevision is { } contentRevision)
        {
            return new PreparedTileKey(
                key.SourceId,
                key.Tile,
                contentRevision,
                target.StyleRevision,
                target.BackendKind);
        }

        return null;
    }

    private static bool MatchesTarget(PreparedTileKey preparedKey, SnapshotTarget target) =>
        preparedKey.SourceId == target.SourceId
        && preparedKey.Tile == target.Tile
        && preparedKey.StyleRevision == target.StyleRevision
        && preparedKey.BackendKind == target.BackendKind;

    private static CoordKey ToCoordKey(PreparedTileKey key) =>
        new(key.SourceId, key.Tile);

    private TerminalActions FinishItemLocked(CoordKey key, TileLoadOutcome? outcome)
    {
        var actions = new TerminalActions();
        if (_sourceWork.TryGetValue(key, out var work))
        {
            work.ActivePrepare = null;
            _prepareWork.Remove(key);
        }

        if (outcome is not null
            && _currentHandle is { } handle
            && _snapshotTarget.ContainsKey(key))
        {
            handle.State.Outcomes[key.Tile] = outcome;
            if (outcome.Kind != TileLoadOutcomeKind.TransientFailure && _retries.Remove(key, out var prior)
                && prior.Failure is not null)
                actions.Recovered = true;
            CompleteWaiterLocked(handle, key.Tile, outcome, actions);
        }

        if (outcome is not null || !_snapshotTarget.ContainsKey(key))
        {
            _sourceWork.Remove(key);
        }
        else if (_sourceWork.TryGetValue(key, out var remaining))
        {
            remaining.State = WorkState.Decoded;
        }

        actions.Merge(ReconcileLocked());
        return actions;
    }

    private void ClearPrepareClaimLocked(CoordKey key)
    {
        _prepareWork.Remove(key);
        if (_sourceWork.TryGetValue(key, out var work))
        {
            work.ActivePrepare = null;
            if (work.Decoded is not null || work.Payload is not null)
            {
                work.State = WorkState.Decoded;
            }
        }
    }

    private PreparedTileLease<TPrepared> CreateLease(
        PreparedTileKey key,
        ReadyEntry entry)
    {
        return new PreparedTileLease<TPrepared>(
            key,
            state => AcquireDrawPin(key, entry, state),
            state => ReleaseLease(key, entry, state));
    }

    private LeaseDrawPin<TPrepared> AcquireDrawPin(
        PreparedTileKey key,
        ReadyEntry entry,
        PreparedTileLease<TPrepared>.LeaseState state)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref state.Disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(PreparedTileLease<TPrepared>));
            }

            entry.PinCount++;
            return new LeaseDrawPin<TPrepared>(
                entry.Raw,
                () => ReleasePin(key, entry));
        }
    }

    private void ReleaseLease(
        PreparedTileKey key,
        ReadyEntry entry,
        PreparedTileLease<TPrepared>.LeaseState state)
    {
        TPrepared raw = default!;
        var hasRaw = false;
        lock (_gate)
        {
            if (entry.LeaseCount > 0)
            {
                entry.LeaseCount--;
            }

            hasRaw = TryTakeIfDisposableLocked(key, entry, out raw);
        }

        if (hasRaw) DisposeOutside(raw);
    }

    private void ReleasePin(PreparedTileKey key, ReadyEntry entry)
    {
        TPrepared raw = default!;
        var hasRaw = false;
        lock (_gate)
        {
            if (entry.PinCount > 0)
            {
                entry.PinCount--;
            }

            hasRaw = TryTakeIfDisposableLocked(key, entry, out raw);
        }

        if (hasRaw) DisposeOutside(raw);
    }

    private bool TryTakeIfDisposableLocked(
        PreparedTileKey key,
        ReadyEntry entry,
        out TPrepared raw)
    {
        raw = default!;
        if (!entry.Retired
            || entry.LeaseCount != 0
            || entry.PinCount != 0
            || entry.Disposing)
        {
            return false;
        }

        entry.Disposing = true;
        _ready.Remove(key);
        if (_readyCurrent.TryGetValue(ToCoordKey(key), out var current)
            && current == key)
        {
            _readyCurrent.Remove(ToCoordKey(key));
        }

        raw = entry.Raw;
        return true;
    }

    private TerminalActions FaultLocked(Exception cause)
    {
        var actions = new TerminalActions();
        if (_state != CoordinatorState.Running)
        {
            return actions;
        }

        _faultCause = cause;
        _state = CoordinatorState.Faulted;
        _snapshotTarget.Clear();
        _sourceWork.Clear();
        _prepareWork.Clear();

        foreach (var (key, entry) in _ready.ToArray())
        {
            if (entry.Retired)
            {
                continue;
            }

            entry.Retired = true;
            if (_readyCurrent.TryGetValue(ToCoordKey(key), out var current) && current == key)
            {
                _readyCurrent.Remove(ToCoordKey(key));
            }

            if (TryTakeIfDisposableLocked(key, entry, out var raw))
            {
                actions.Raws.Add(raw);
            }
        }

        _readyCurrent.Clear();
        _offscreenReady.Clear();
        if (_currentHandle is { } handle)
        {
            MarkHandleTerminalLocked(handle, TileLoadOutcome.Faulted(cause), actions);
        }

        actions.CancelLifetime = true;
        return actions;
    }

    private async Task ShutdownAsyncCore()
    {
        Interlocked.Increment(ref _shutdownCoreStarts);
        var initialActions = new TerminalActions();
        lock (_gate)
        {
            if (_state == CoordinatorState.Disposed)
            {
                return;
            }

            if (_state == CoordinatorState.Running)
            {
                _state = CoordinatorState.Disposing;
            }

            _snapshotTarget.Clear();
            _sourceWork.Clear();
            _prepareWork.Clear();

            if (_state != CoordinatorState.Faulted && _currentHandle is { } handle)
            {
                MarkHandleTerminalLocked(handle, TileLoadOutcome.Disposed, initialActions);
            }

            initialActions.CancelLifetime = true;
        }

        ExecuteActionsOutside(initialActions);

        try
        {
            await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            lock (_gate)
            {
                if (_state == CoordinatorState.Running)
                {
                    _state = CoordinatorState.Faulted;
                    _faultCause = exception;
                }
            }
        }
        finally
        {
            var finalActions = new TerminalActions();
            Task? deferredCleanup;
            lock (_gate)
            {
                while (_deferredRawCleanup.TryDequeue(out var deferredRaw)) finalActions.Raws.Add(deferredRaw);
                // A task not yet inside the gate cannot own any raws and will
                // do nothing when it eventually starts. Do not wait for it.
                deferredCleanup = _deferredRawCleanupStarted ? _deferredRawCleanupTask : null;

                foreach (var (key, entry) in _ready.ToArray())
                {
                    if (entry.Retired)
                    {
                        continue;
                    }

                    entry.Retired = true;
                    if (_readyCurrent.TryGetValue(ToCoordKey(key), out var current)
                        && current == key)
                    {
                        _readyCurrent.Remove(ToCoordKey(key));
                    }

                    if (TryTakeIfDisposableLocked(key, entry, out var raw))
                    {
                        finalActions.Raws.Add(raw);
                    }
                }

                _readyCurrent.Clear();
                _offscreenReady.Clear();
                _state = CoordinatorState.Disposed;
            }

            ExceptionDispatchInfo? deferredFailure = null;
            try
            {
                if (deferredCleanup is not null) await deferredCleanup.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                deferredFailure = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                try { ExecuteActionsOutside(finalActions); }
                finally { deferredFailure?.Throw(); }
            }
        }
    }

    private TileLoadOutcome? GetImmediateOutcomeLocked(
        TileSnapshotHandle<TPrepared> handle,
        TileId tile)
    {
        if (_state is CoordinatorState.Disposing or CoordinatorState.Disposed)
        {
            return TileLoadOutcome.Disposed;
        }

        if (_state == CoordinatorState.Faulted)
        {
            return TileLoadOutcome.Faulted(_faultCause!);
        }

        if (handle.State.Superseded)
        {
            return TileLoadOutcome.Superseded;
        }

        if (!handle.State.Desired.Contains(tile))
        {
            return TileLoadOutcome.NotRequested;
        }

        return handle.State.Outcomes.TryGetValue(tile, out var outcome)
            ? outcome
            : null;
    }

    private bool TryFindReadyForTileLocked(
        TileSnapshotHandle<TPrepared> handle,
        TileId tile,
        out PreparedTileKey key,
        out ReadyEntry entry)
    {
        key = default;
        entry = null!;
        if (!_readyCurrent.TryGetValue(new CoordKey(_sourceId, tile), out key))
        {
            return false;
        }

        if (!_ready.TryGetValue(key, out var found) || found.Retired)
        {
            return false;
        }

        entry = found;

        return true;
    }

    private void MarkHandleTerminalLocked(
        TileSnapshotHandle<TPrepared> handle,
        TileLoadOutcome outcome,
        TerminalActions actions)
    {
        if (outcome.Kind == TileLoadOutcomeKind.Superseded)
        {
            handle.State.Superseded = true;
        }

        handle.State.TerminalState = outcome;
        foreach (var tile in handle.State.Desired)
        {
            handle.State.Outcomes[tile] = outcome;
            CompleteWaiterLocked(handle, tile, outcome, actions);
        }
    }

    private static void CompleteWaiterLocked(
        TileSnapshotHandle<TPrepared> handle,
        TileId tile,
        TileLoadOutcome outcome,
        TerminalActions actions)
    {
        if (handle.State.Waiters.Remove(tile, out var waiter))
        {
            actions.Waiters.Add((waiter, outcome));
        }
    }

    private void ThrowIfNotRunningLocked()
    {
        if (_state == CoordinatorState.Faulted)
        {
            throw new InvalidOperationException("The tile load coordinator is faulted.", _faultCause);
        }

        if (_state is CoordinatorState.Disposing or CoordinatorState.Disposed)
        {
            throw new ObjectDisposedException(nameof(TileLoadCoordinator<TPrepared>));
        }
    }

    private void ExecuteActionsOutside(TerminalActions actions)
    {
        if (actions.Recovered) _recovered?.Invoke();
        foreach (var raw in actions.Raws)
        {
            DisposeOutside(raw);
        }

        foreach (var (waiter, outcome) in actions.Waiters)
        {
            waiter.TrySetResult(outcome);
        }

        // Signal and cancellation are deliberately outside the coordinator gate.
        // The caller supplies the semaphore/cancellation primitives; neither is a
        // renderer or source callback.
        for (var i = 0; i < actions.SignalCount; i++)
        {
            try { _workSignal.Release(); }
            catch (SemaphoreFullException) { break; }
        }

        if (actions.CancelLifetime)
        {
            _lifetimeCts.Cancel();
        }
    }

    private static void DisposeOutside(TPrepared? raw)
    {
        if (raw is null)
        {
            return;
        }

        try
        {
            raw.Dispose();
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            Debug.WriteLine($"Prepared tile disposal failed: {exception}");
        }
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or BadImageFormatException;

    private static TileWorkPhase ToDiagnosticPhase(WorkState state) => state switch
    {
        WorkState.FetchQueued => TileWorkPhase.FetchQueued,
        WorkState.WaitingFetchPermit => TileWorkPhase.WaitingFetchPermit,
        WorkState.Fetching => TileWorkPhase.Fetching,
        WorkState.CpuQueued => TileWorkPhase.CpuQueued,
        WorkState.WaitingCpuPermit => TileWorkPhase.WaitingCpuPermit,
        WorkState.Decoding => TileWorkPhase.Decoding,
        WorkState.Preparing => TileWorkPhase.Preparing,
        WorkState.Decoded => TileWorkPhase.Decoded,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown coordinator work state."),
    };

    private static TileWorkCoordinatorState ToDiagnosticState(CoordinatorState state) => state switch
    {
        CoordinatorState.Running => TileWorkCoordinatorState.Running,
        CoordinatorState.Faulted => TileWorkCoordinatorState.Faulted,
        CoordinatorState.Disposing => TileWorkCoordinatorState.Disposing,
        CoordinatorState.Disposed => TileWorkCoordinatorState.Disposed,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown coordinator lifecycle state."),
    };

    private static long SaturatingIncrement(long value) =>
        value == long.MaxValue ? value : value + 1;

    private static long SaturatingAdd(long value, long increment)
    {
        if (increment <= 0 || value == long.MaxValue)
        {
            return value;
        }

        return value > long.MaxValue - increment
            ? long.MaxValue
            : value + increment;
    }

    private readonly record struct CoordKey(string SourceId, TileId Tile);

    private readonly record struct SnapshotTarget(
        string SourceId,
        TileId Tile,
        CompiledStyle Style,
        long StyleRevision,
        RenderBackendKind BackendKind,
        int Priority,
        long TargetVersion);

    private sealed class SourceWork
    {
        internal WorkState State;
        internal TileContentRevision? AcceptedContentRevision;
        internal ReadOnlyMemory<byte>? Payload;
        internal DecodedVectorTile? Decoded;
        internal PreparedTileKey? ActivePrepare;
        internal PreparedTileKey? LastPreparedKey;
    }

    private sealed class ReadyEntry
    {
        internal ReadyEntry(TPrepared raw)
        {
            Raw = raw;
        }

        internal TPrepared Raw { get; }
        internal int LeaseCount;
        internal int PinCount;
        internal bool Retired;
        internal bool Disposing;
    }

    private sealed class TerminalActions
    {
        internal readonly List<TPrepared> Raws = new();
        internal readonly List<(TaskCompletionSource<TileLoadOutcome> Waiter, TileLoadOutcome Outcome)> Waiters = new();
        internal int SignalCount;
        internal bool CancelLifetime;
        internal bool Recovered;
        internal void Merge(TerminalActions other)
        {
            if (other is null) return;
            if (other.Raws.Count > 0) Raws.AddRange(other.Raws);
            if (other.Waiters.Count > 0) Waiters.AddRange(other.Waiters);
            SignalCount += other.SignalCount;
            CancelLifetime |= other.CancelLifetime;
            Recovered |= other.Recovered;
        }
    }

    private readonly record struct WorkItem(CoordKey Key, WorkKind Kind);

    private enum CoordinatorState { Running, Faulted, Disposing, Disposed }
    private enum WorkKind { Fetch, Cpu }
    private enum WorkState
    {
        FetchQueued,
        WaitingFetchPermit,
        Fetching,
        CpuQueued,
        WaitingCpuPermit,
        Decoding,
        Decoded,
        Preparing,
    }
}
