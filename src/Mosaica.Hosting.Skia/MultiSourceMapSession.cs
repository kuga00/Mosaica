using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using System.Runtime.ExceptionServices;

namespace Mosaica.Hosting.Skia;

internal sealed class MultiSourceMapSession : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly SkiaTileRenderer _renderer;
    private readonly TileLoadCoordinatorOptions? _coordinatorOptions;
    private readonly GlyphAssetManagerOptions? _glyphOptions;
    private readonly SpriteAssetManagerOptions? _spriteOptions;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Task> _retirements = [];
    private SourceTileBranch[] _branches = [];
    private Task[] _branchMonitorTasks = [];
    private StyleRuntimeBinding? _runtimeBinding;
    private SymbolPreparationRuntime? _runtime;
    private SkiaSymbolTilePreparer? _preparer;
    private SkiaLabelFramePass? _labelPass;
    private CompiledStyle? _style;
    private MultiSourceBranchSnapshot[] _bindings = [];
    private ViewportSnapshot _viewport;
    private long _generation;
    private long _submissionRevision;
    private long _invalidationSequence;
    private long _lastIssuedSequence = -1;
    private bool _invalidationPending;
    private bool _invalidationDispatcherRunning;
    private long _pendingInvalidationGeneration;
    private bool _running;
    private bool _hasCurrentSubmission;
    private bool _disposed;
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

    internal MultiSourceMapSession(
        ViewportSnapshot viewport,
        SkiaTileRenderer? renderer = null,
        TileLoadCoordinatorOptions? coordinatorOptions = null,
        GlyphAssetManagerOptions? glyphOptions = null,
        SpriteAssetManagerOptions? spriteOptions = null)
    {
        _viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
        _renderer = renderer ?? new SkiaTileRenderer();
        _coordinatorOptions = coordinatorOptions;
        _glyphOptions = glyphOptions;
        _spriteOptions = spriteOptions;
    }

    internal event EventHandler<MultiSourceFrameInvalidatedEventArgs>? FrameInvalidated;

    internal long Generation { get { lock (_gate) return _generation; } }
    internal long SubmissionRevision { get { lock (_gate) return _submissionRevision; } }
    internal long InvalidationSequence { get { lock (_gate) return _invalidationSequence; } }
    internal bool IsInvalidationDispatcherRunningForTesting
    {
        get { lock (_gate) return _invalidationDispatcherRunning; }
    }
    internal int BranchCount { get { lock (_gate) return _branches.Length; } }
    internal SymbolPreparationRuntime? RuntimeForTesting { get { lock (_gate) return _runtime; } }
    internal SkiaSymbolTilePreparer? PreparerForTesting { get { lock (_gate) return _preparer; } }
    internal SkiaLabelFramePass? LabelPassForTesting { get { lock (_gate) return _labelPass; } }
    internal StyleRuntimeBinding? RuntimeBindingForTesting { get { lock (_gate) return _runtimeBinding; } }
    internal IReadOnlyList<SourceTileBranch> BranchesForTesting { get { lock (_gate) return _branches.ToArray(); } }
    internal Task BranchMonitoringCompletionForTesting { get { lock (_gate) return Task.WhenAll(_branchMonitorTasks); } }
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
    internal bool IsGateEnteredForTesting => Monitor.IsEntered(_gate);
    internal Action? BeforeStaleLeaseCleanupForTesting
    {
        get { lock (_gate) return _beforeStaleLeaseCleanupForTesting; }
        set { lock (_gate) _beforeStaleLeaseCleanupForTesting = value; }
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
        IReadOnlyList<MultiSourceBranchBinding> bindings)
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

        SourceTileBranch[] retired;
        SymbolPreparationRuntime? retiredRuntime;
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            var nextGeneration = checked(_generation + 1);
            var candidate = _running
                ? CreateSubmission(style, runtimeBinding, snapshot, _viewport, nextGeneration)
                : null;
            retired = _branches;
            retiredRuntime = _runtime;
            _branches = [];
            _branchMonitorTasks = [];
            _runtime = null;
            _preparer = null;
            _labelPass = null;
            _style = style;
            _runtimeBinding = runtimeBinding;
            _bindings = snapshot;
            _generation = nextGeneration;
            _lastIssuedSequence = -1;
            _hasCurrentSubmission = false;
            if (candidate is not null) CommitSubmissionLocked(candidate);
        }
        Retire(retired, retiredRuntime);
    }

    internal void SetViewport(ViewportSnapshot viewport)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        SourceTileBranch[] retired;
        SymbolPreparationRuntime? retiredRuntime;
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (_viewport == viewport) return;
            _viewport = viewport;
            retired = _branches;
            retiredRuntime = _runtime;
            _branches = [];
            _branchMonitorTasks = [];
            _runtime = null;
            _preparer = null;
            _labelPass = null;
            _generation = checked(_generation + 1);
            _lastIssuedSequence = -1;
            _hasCurrentSubmission = false;
            if (_running) CreateAndSubmitLocked();
        }
        Retire(retired, retiredRuntime);
    }

    internal void Start()
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (_running) return;
            _running = true;
            _generation = checked(_generation + 1);
            _hasCurrentSubmission = false;
            CreateAndSubmitLocked();
        }
    }

    internal void Stop()
    {
        SourceTileBranch[] retired;
        SymbolPreparationRuntime? runtime;
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (!_running) return;
            _running = false;
            retired = _branches;
            runtime = _runtime;
            _branches = [];
            _branchMonitorTasks = [];
            _runtime = null;
            _preparer = null;
            _labelPass = null;
            _hasCurrentSubmission = false;
            _generation = checked(_generation + 1);
        }
        Retire(retired, runtime);
    }

    internal MultiSourceMapFrame? TryAcquireFrame()
    {
        SourceTileBranch[] branches;
        CompiledStyle style;
        ViewportSnapshot viewport;
        long generation;
        long revision;
        long sequence;
        SymbolPreparationRuntime runtime;
        SkiaLabelFramePass labelPass;
        StyleRuntimeBinding runtimeBinding;
        MultiSourceBranchSnapshot[] bindingSnapshots;
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (!_running || !_hasCurrentSubmission || _style is null || _runtime is null) return null;
            branches = _branches;
            style = _style;
            viewport = _viewport;
            generation = _generation;
            revision = _submissionRevision;
            sequence = _invalidationSequence;
            runtime = _runtime;
            labelPass = _labelPass!;
            runtimeBinding = _runtimeBinding!;
            bindingSnapshots = _bindings;
            if (sequence <= _lastIssuedSequence) return null;
        }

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
        var frameConstructionStarted = false;
        try
        {
            foreach (var branch in branches)
            {
                var capture = branch.Capture();
                captures.Add((branch, capture));
                leases.AddRange(capture.Leases);
            }

            Volatile.Write(ref _lastCapturedLeaseCountForTesting, leases.Count);
            AfterBranchCaptureForTesting?.Invoke();

            var preparedSymbols = new List<PreparedSymbolTileData>();
            foreach (var lease in leases)
            {
                using var pin = lease.AcquireDrawPin();
                if (pin.Raw.PreparedSymbols is { } prepared) preparedSymbols.Add(prepared);
            }
            var assetReadiness = runtime.EnsureFrameAssetDemands(preparedSymbols, viewport.Metrics.DeviceScale);

            var complete = captures.All(static item => item.Capture.IsComplete)
                && assetReadiness.IsResolved;
            if (!complete && captures.All(static item => !item.Capture.HasDrawable))
            {
                rollback.ThrowIfFailed(rollback.Rollback(null, LabelPresentationTerminalReason.FrameBuildAborted));
                return null;
            }

            var items = new List<SourceLayerFrameItem<SkiaPreparedTile>>();
            var layerIndexes = style.Layers
                .Select((layer, index) => (layer, index))
                .ToDictionary(static item => item.layer, static item => item.index);
            foreach (var (branch, capture) in captures)
            {
                foreach (var ready in capture.Items)
                {
                    using var pin = ready.Lease.AcquireDrawPin();
                    foreach (var drawable in pin.Raw.TypedDrawables)
                    {
                        if (!string.Equals(drawable.Layer.SourceId, branch.Binding.Identity.SourceId, StringComparison.Ordinal)) continue;
                        items.Add(new SourceLayerFrameItem<SkiaPreparedTile>(
                            new CompositePreparedTileKey(branch.Binding.Identity, ready.Lease.Key),
                            layerIndexes[drawable.Layer],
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
                    pointOnly: true)))
                .OrderBy(static item => item.Placement.Tile.Z)
                .ThenBy(static item => item.Placement.Tile.Y)
                .ThenBy(static item => item.Placement.UnwrappedX)
                .ThenBy(static item => item.CompositeSource!.Value.SourceId, StringComparer.Ordinal)
                .ThenBy(static item => item.CompositeSource!.Value.BindingId)
                .ToArray();
            BeforeCompositePointPlanForTesting?.Invoke();
            rollback.LabelPlan = labelPass.PrepareCompositePointFrame(
                attempt,
                labelItems,
                viewport,
                presentationLease,
                hostingFrame,
                permit,
                CancellationToken.None);
            AfterCompositePointPlanForTesting?.Invoke(rollback.LabelPlan);

            BeforeFinalAdmissionForTesting?.Invoke();
            var stale = false;
            lock (_gate)
            {
                if (_disposed || !_running || generation != _generation || revision != _submissionRevision
                    || !ReferenceEquals(branches, _branches) || !ReferenceEquals(runtime, _runtime)
                    || !ReferenceEquals(labelPass, _labelPass)
                    || !ReferenceEquals(style, _style) || !ReferenceEquals(runtimeBinding, _runtimeBinding)
                    || !ReferenceEquals(bindingSnapshots, _bindings)
                    || branches.Any(branch => !bindingSnapshots.Contains(branch.Binding))
                    || sequence <= _lastIssuedSequence)
                {
                    stale = true;
                }
                else
                {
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
                    canonical,
                    leases,
                    rollback.LabelPlan!,
                    hostingFrame,
                    runtime.LabelPathCollector,
                    presentationLease,
                    attempt);
            rollback.TransferPlanAndLeases();

            if (rollback.PresentationCapability is not null)
            {
                frame.AdoptPresentationLifetime(rollback.PresentationCapability);
                rollback.TransferPresentation();
            }
            return frame;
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
            (failure ?? primary).Throw();
            throw;
        }
        finally
        {
            try { permit.Dispose(); }
            finally { Interlocked.Increment(ref attempt.PermitReleases); }
        }
    }

    private void CreateAndSubmitLocked()
    {
        if (_style is null || _runtimeBinding is null) return;
        var submission = CreateSubmission(_style, _runtimeBinding, _bindings, _viewport, _generation);
        CommitSubmissionLocked(submission);
    }

    private Submission CreateSubmission(
        CompiledStyle style,
        StyleRuntimeBinding runtimeBinding,
        MultiSourceBranchSnapshot[] bindings,
        ViewportSnapshot viewport,
        long generation)
    {
        SymbolPreparationRuntime? runtime = null;
        var branches = new List<SourceTileBranch>();
        try
        {
            runtime = new SymbolPreparationRuntime(
                runtimeBinding.Context,
                runtimeBinding.AssetResolver,
                GlyphBitmapLayout.Create(runtimeBinding.GlyphPaddingX, runtimeBinding.GlyphPaddingY),
                () => QueueInvalidation(generation),
                runtimeBinding.DiagnosticSink,
                _glyphOptions,
                spriteOptions: _spriteOptions);
            var preparer = new SkiaSymbolTilePreparer(_renderer, runtime);
            var labelPass = new SkiaLabelFramePass(runtime, _renderer);
            foreach (var binding in bindings.Where(binding => style.Layers.Any(layer =>
                         layer.IsVisibleAt(viewport.Camera.Zoom)
                         && string.Equals(layer.SourceId, binding.Identity.SourceId, StringComparison.Ordinal))))
            {
                var branch = new SourceTileBranch(binding, preparer, _coordinatorOptions);
                branches.Add(branch);
                branch.Submit(viewport, style);
            }
            return new Submission(runtime, preparer, labelPass, branches.ToArray());
        }
        catch
        {
            Retire(branches.ToArray(), runtime);
            throw;
        }
    }

    private void CommitSubmissionLocked(Submission submission)
    {
        _runtime = submission.Runtime;
        _preparer = submission.Preparer;
        _labelPass = submission.LabelPass;
        _branches = submission.Branches;
        _submissionRevision = checked(_submissionRevision + 1);
        _hasCurrentSubmission = true;
        _invalidationSequence = checked(_invalidationSequence + 1);
        _lastIssuedSequence = -1;
        _branchMonitorTasks = _branches.Select(branch => MonitorBranchAsync(branch, _generation)).ToArray();
        QueueInvalidation(_generation);
    }

    private sealed record Submission(
        SymbolPreparationRuntime Runtime,
        SkiaSymbolTilePreparer Preparer,
        SkiaLabelFramePass LabelPass,
        SourceTileBranch[] Branches);

    private async Task MonitorBranchAsync(SourceTileBranch branch, long generation)
    {
        try
        {
            while (await branch.WaitForProgressAsync(_lifetime.Token).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    if (_disposed || !_running || generation != _generation || !_branches.Contains(branch)) return;
                }
                QueueInvalidation(generation);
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

    private void Retire(SourceTileBranch[] branches, SymbolPreparationRuntime? runtime)
    {
        var task = Task.Run(async () =>
        {
            foreach (var branch in branches) await branch.DisposeAsync().ConfigureAwait(false);
            if (runtime is not null)
            {
                runtime.RequestExternalRetirement();
                await runtime.ExternalRetirementCompletion.ConfigureAwait(false);
            }
        });
        lock (_gate) _retirements.Add(task);
        _ = task.ContinueWith(
            completed => { lock (_gate) _retirements.Remove(completed); },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public ValueTask DisposeAsync()
    {
        SourceTileBranch[] branches;
        SymbolPreparationRuntime? runtime;
        Task[] prior;
        lock (_gate)
        {
            if (_disposed) return new ValueTask(_disposeCompletion.Task);
            _disposed = true;
            _running = false;
            branches = _branches;
            runtime = _runtime;
            prior = _retirements.ToArray();
            _branches = [];
            _branchMonitorTasks = [];
            _runtime = null;
            _preparer = null;
            _labelPass = null;
            _hasCurrentSubmission = false;
        }
        _lifetime.Cancel();
        _ = DisposeCoreAsync(branches, runtime, prior);
        return new ValueTask(_disposeCompletion.Task);
    }

    private async Task DisposeCoreAsync(
        SourceTileBranch[] branches,
        SymbolPreparationRuntime? runtime,
        Task[] prior)
    {
        try
        {
            foreach (var branch in branches) await branch.DisposeAsync().ConfigureAwait(false);
            if (runtime is not null)
            {
                runtime.RequestExternalRetirement();
                await runtime.ExternalRetirementCompletion.ConfigureAwait(false);
            }
            await Task.WhenAll(prior).ConfigureAwait(false);
            _disposeCompletion.TrySetResult();
        }
        catch (Exception exception) { _disposeCompletion.TrySetException(exception); }
        finally { _lifetime.Dispose(); }
    }

    private void ThrowIfDisposedLocked()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(MultiSourceMapSession));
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
