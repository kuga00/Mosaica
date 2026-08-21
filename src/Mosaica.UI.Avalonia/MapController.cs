using System.Diagnostics;
using System.Text.Encodings.Web;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.UI.Avalonia;

/// <summary>
/// UI-independent orchestration for the Avalonia map adapter.
/// </summary>
/// <remarks>
/// The controller owns coordinators and snapshot handles, but never owns the
/// caller supplied source or style. All methods are synchronous state
/// transitions; tile work continues on the coordinator workers.
/// </remarks>
internal sealed class MapController : IAsyncDisposable
{
    private readonly object _gate = new();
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
    private CameraState? _coverageCamera;
    private IMvtTileSource? _source;
    private CompiledStyle? _style;
    private StyleRuntimeBinding? _styleRuntimeBinding;
    private StyleRuntimeOwner? _runtimeOwner;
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
    private TileVisibilitySnapshot? _tileVisibilitySnapshot;
    private long _tileVisibilityRevision;
    private long _runtimeGeneration;
    private bool _tileVisibilityDiagnosticsEnabled;

    private enum TileVisibilityResetMode
    {
        FreshInitialize,
        ReconcileSameContext,
    }

    internal static readonly TimeSpan TileVisibilityPollInterval = TimeSpan.FromSeconds(1);

    internal static Func<StyleRuntimeBinding, Action, SymbolPreparationRuntime>? RuntimeFactoryForTesting
    {
        get => RuntimeFactoryObserver.Value;
        set => RuntimeFactoryObserver.Value = value;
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
        CompiledStyle Style);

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
        _coordinatorOptions = coordinatorOptions;
        _readyNotification = readyNotification;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tileVisibilityNotification = tileVisibilityNotification;
        _tileVisibilityMonitorPathObserver = tileVisibilityMonitorPathObserver;
        _runtimeInvalidate = runtimeInvalidate;
    }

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
        get { lock (_gate) return _runtimeOwner?.Runtime; }
    }

    internal AvaloniaLabelFramePass? LabelPassForTesting
    {
        get { lock (_gate) return _runtimeOwner?.Pass; }
    }

    internal SkiaTileRenderer RendererForTesting => _renderer;

    internal Task? RuntimeOwnerCompletion
    {
        get { lock (_gate) return _runtimeOwner?.Completion; }
    }

    internal int UncompletedShutdownTaskCount
    {
        get
        {
            lock (_gate)
            {
                RemoveCompletedShutdownsLocked();
                return _shutdownTasks.Count;
            }
        }
    }

    internal IReadOnlyList<Task> ShutdownTasksForTesting
    {
        get { lock (_gate) return _shutdownTasks.ToArray(); }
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
        get { lock (_gate) return _currentHandle; }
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
                RemoveCompletedShutdownsLocked();
                return _shutdownTasks.Count;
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
            EnsureCoordinatorLocked();
            SubmitCoverageFreshLocked();
        }
    }

    /// <summary>Detaches the controller and starts coordinator shutdown.</summary>
    public void Detach()
    {
        lock (_gate)
        {
            if (_disposed || !_attached)
            {
                return;
            }

            _attached = false;
            checked { _epoch++; }
            _currentHandle = null;
            StopCoordinatorLocked();
        }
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
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (ReferenceEquals(_source, source))
            {
                return;
            }

            checked { _epoch++; }
            _source = source;
            UpdateSourceStyleDiagnosticLocked();
            _currentHandle = null;
            StopCoordinatorLocked();

            if (_attached && _source is not null)
            {
                EnsureCoordinatorLocked();
                if (refresh)
                {
                    SubmitCoverageFreshLocked();
                }
                else
                {
                    _placements = Array.Empty<TilePlacement>();
                    _coverageCamera = null;
                }
            }
            else
            {
                _placements = Array.Empty<TilePlacement>();
                _coverageCamera = null;
            }
        }
    }

    /// <summary>Replaces the caller-owned compiled style.</summary>
    public void SetStyle(CompiledStyle? style)
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();

            if (_styleRuntimeBinding is not null
                && !ReferenceEquals(_styleRuntimeBinding.Context.Style, style))
            {
                StopCoordinatorLocked();
                RetireRuntimeOwnerLocked();
                _styleRuntimeBinding = null;
            }

            if (ReferenceEquals(_style, style))
            {
                return;
            }

            var oldStyle = _style;
            _style = style;
            UpdateSourceStyleDiagnosticLocked();

            if (!_attached || _source is null || (_coordinator is null && style is null))
            {
                return;
            }

            EnsureCoordinatorLocked();

            if (style is null)
            {
                // SubmitSnapshot intentionally does not accept a null style. A
                // non-null -> null transition retires the old desired set by
                // sending an empty snapshot with the old immutable style.
                if (oldStyle is not null && _currentHandle is not null)
                {
                    try
                    {
                        SubmitEmptyLocked(oldStyle);
                    }
                    catch (ObjectDisposedException)
                    {
                        checked { _epoch++; }
                        _currentHandle = null;
                        StopCoordinatorLocked();
                    }
                    catch (InvalidOperationException)
                    {
                        checked { _epoch++; }
                        _currentHandle = null;
                        StopCoordinatorLocked();
                    }
                }

                return;
            }

            SubmitCoverageFreshLocked();
        }
    }

    internal void SetStyleRuntimeBinding(StyleRuntimeBinding? binding)
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (ReferenceEquals(_styleRuntimeBinding, binding))
            {
                return;
            }

            StopCoordinatorLocked();
            RetireRuntimeOwnerLocked();
            _styleRuntimeBinding = binding;
            if (binding is not null)
            {
                _style = binding.Context.Style;
                var generation = checked(++_runtimeGeneration);
                _runtimeOwner = new StyleRuntimeOwner(
                    binding,
                    _renderer,
                    generation,
                    _runtimeInvalidate);
            }

            UpdateSourceStyleDiagnosticLocked();
            if (_attached && _source is not null && _style is not null)
            {
                EnsureCoordinatorLocked();
                SubmitCoverageFreshLocked();
            }
        }
    }

    /// <summary>Commits a camera transaction and refreshes coverage once.</summary>
    public void SetCamera(CameraState camera) => SetCamera(camera, refreshCoverage: true);

    /// <summary>
    /// Commits a camera transaction, optionally deferring coverage submission.
    /// The deferred form is used only by interactive input coalescing; the
    /// public programmatic path retains its immediate refresh behavior.
    /// </summary>
    internal void SetCamera(CameraState camera, bool refreshCoverage)
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            if (_viewport.Camera == camera)
            {
                return;
            }

            _viewport = new ViewportSnapshot(camera, _viewport.Metrics);
            if (refreshCoverage)
            {
                SubmitCoverageLocked();
            }
        }
    }

    /// <summary>
    /// Replaces viewport metrics while retaining the exact camera state. A
    /// logical-size change recomputes coverage; a device-scale-only change does
    /// not, because TileCoverage is explicitly logical-size based.
    /// </summary>
    public void SetViewportMetrics(ViewportMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            var oldMetrics = _viewport.Metrics;
            if (oldMetrics == metrics)
            {
                return;
            }

            _viewport = _viewport.WithMetrics(metrics);
            if (!oldMetrics.LogicalSize.Equals(metrics.LogicalSize))
            {
                SubmitCoverageLocked();
            }
        }
    }

    /// <summary>Submits the current logical viewport, if the map is active.</summary>
    public void Refresh()
    {
        lock (_gate)
        {
            ThrowIfDisposedLocked();
            SubmitCoverageLocked();
        }
    }

    /// <summary>
    /// Creates an immutable draw plan. The returned plan owns any acquired
    /// leases until ownership is transferred to its operation by the caller.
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
            var labelPass = _runtimeOwner?.Pass;
            return FrameDrawPlanBuilder.Build(
                _viewport,
                _placements,
                _currentHandle.TryAcquire,
                _renderer,
                backing,
                new PhysicalPoint(0, 0),
                hooks,
                labelPass);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] shutdowns;
        Task? readyMonitor;
        Task[] tileVisibilityPolls;
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                _attached = false;
                checked { _epoch++; }
                _currentHandle = null;
                StopCoordinatorLocked();
                RetireRuntimeOwnerLocked();
            }

            RemoveCompletedShutdownsLocked();
            shutdowns = _shutdownTasks.ToArray();
            readyMonitor = _readyMonitorTask;
            RemoveCompletedTileVisibilityPollsLocked();
            tileVisibilityPolls = _tileVisibilityPollTasks.ToArray();
        }

        if (readyMonitor is not null)
        {
            await readyMonitor.ConfigureAwait(false);
        }

        if (tileVisibilityPolls.Length > 0)
        {
            await Task.WhenAll(tileVisibilityPolls).ConfigureAwait(false);
        }

        if (shutdowns.Length > 0)
        {
            await Task.WhenAll(shutdowns).ConfigureAwait(false);
        }
    }

    private void SubmitCoverageFreshLocked() =>
        SubmitCoverageLocked(TileVisibilityResetMode.FreshInitialize);

    private void SubmitCoverageLocked() =>
        SubmitCoverageLocked(TileVisibilityResetMode.ReconcileSameContext);

    private void SubmitCoverageLocked(TileVisibilityResetMode resetMode)
    {
        if (!_attached || _source is null)
        {
            CancelReadyMonitorLocked();
            ClearTileVisibilityLocked();
            _placements = Array.Empty<TilePlacement>();
            _coverageCamera = null;
            _currentHandle = null;
            return;
        }

        EnsureCoordinatorLocked();
        if (_style is null)
        {
            CancelReadyMonitorLocked();
            ClearTileVisibilityLocked();
            _placements = Array.Empty<TilePlacement>();
            _coverageCamera = null;
            return;
        }

        var coverageCamera = _viewport.Camera;
        _placements = TileCoverage.ComputeNorthUp(
            coverageCamera.CenterWorld,
            coverageCamera.Zoom,
            _viewport.Metrics,
            _source.Descriptor.Pyramid);
        _coverageCamera = _placements.Count == 0 ? null : coverageCamera;

        var source = _source!;
        var style = _style!;
        var items = _placements.Select(static placement => new TileSnapshotItem(placement, 0));
        _currentHandle = _coordinator!.SubmitSnapshot(items, style);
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
            source,
            style,
            _placements.Select(static placement => placement.Tile).Distinct().ToArray());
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

    private void SubmitEmptyLocked(CompiledStyle style)
    {
        CancelReadyMonitorLocked();
        _placements = Array.Empty<TilePlacement>();
        _coverageCamera = null;
        _currentHandle = _coordinator!.SubmitSnapshot(Array.Empty<TileSnapshotItem>(), style);
        checked { _submitCount++; }
        FreshInitializeTileVisibilityLocked(_currentHandle, _coordinator);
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
            _placements,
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
                _placements,
                now,
                _coverageCamera);
        }
        else
        {
            reducer.ReconcileSameContext(
                _submitCount,
                handle.Generation,
                _placements,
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
        if (_coordinator is null && _source is not null)
        {
            var preparer = _runtimeOwner?.Preparer;
            _coordinator = preparer is null
                ? new TileLoadCoordinator<SkiaPreparedTile>(
                    _renderer,
                    _source,
                    _coordinatorOptions)
                : new TileLoadCoordinator<SkiaPreparedTile>(
                    preparer,
                    _source,
                    _coordinatorOptions);
        }
    }

    private void StopCoordinatorLocked()
    {
        CancelReadyMonitorLocked();
        CancelTileVisibilityPollLocked();
        ClearTileVisibilityLocked();
        _coverageCamera = null;
        var coordinator = _coordinator;
        _coordinator = null;
        if (coordinator is null)
        {
            return;
        }

        var shutdown = coordinator.DisposeAsync().AsTask();
        _shutdownTasks.Add(shutdown);
        _runtimeOwner?.TrackShutdown(shutdown);
        _ = shutdown.ContinueWith(
            static (task, state) =>
            {
                var owner = (MapController)state!;
                _ = task.Exception;
                lock (owner._gate)
                {
                    owner.RemoveCompletedShutdownsLocked();
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        RemoveCompletedShutdownsLocked();
    }

    private void RetireRuntimeOwnerLocked()
    {
        var owner = _runtimeOwner;
        _runtimeOwner = null;
        if (owner is null)
        {
            return;
        }

        owner.Retire();
        var completion = owner.Completion;
        _shutdownTasks.Add(completion);
        _ = completion.ContinueWith(
            static (task, state) =>
            {
                _ = task.Exception;
                var controller = (MapController)state!;
                lock (controller._gate)
                {
                    controller.RemoveCompletedShutdownsLocked();
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        RemoveCompletedShutdownsLocked();
    }

    internal bool IsCurrentRuntimeGeneration(long generation)
    {
        lock (_gate)
        {
            return !_disposed
                && _runtimeOwner is not null
                && _runtimeOwner.Generation == generation;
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
        lock (_gate)
        {
            if (!IsCurrentReadyNotificationLocked(monitor.Epoch, monitor.Handle, monitor.Source, monitor.Style))
            {
                return;
            }

            callback = _readyNotification;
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
                monitor.Style));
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

    private sealed class StyleRuntimeOwner
    {
        private readonly object _gate = new();
        private readonly HashSet<Task> _shutdowns = [];
        private readonly TaskCompletionSource _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private OwnerState _state = OwnerState.Active;

        internal StyleRuntimeOwner(
            StyleRuntimeBinding binding,
            SkiaTileRenderer renderer,
            long generation,
            Action<long>? invalidate)
        {
            ArgumentNullException.ThrowIfNull(binding);
            ArgumentNullException.ThrowIfNull(renderer);
            Generation = generation;
            var invalidateCallback = () => invalidate?.Invoke(generation);
            Runtime = RuntimeFactoryForTesting?.Invoke(binding, invalidateCallback)
                ?? new SymbolPreparationRuntime(
                    binding.Context,
                    binding.AssetResolver,
                    GlyphBitmapLayout.Create(binding.GlyphPaddingX, binding.GlyphPaddingY),
                    invalidateCallback,
                    binding.DiagnosticSink);
            Preparer = new SkiaSymbolTilePreparer(renderer, Runtime);
            Pass = LabelPassFactoryForTesting?.Invoke(Runtime)
                ?? AvaloniaLabelFramePass.Create(Runtime, renderer);
            _ = Runtime.ExternalRetirementCompletion.ContinueWith(
                static (_, state) => ((StyleRuntimeOwner)state!).TryComplete(),
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        internal long Generation { get; }
        internal SymbolPreparationRuntime Runtime { get; }
        internal SkiaSymbolTilePreparer Preparer { get; }
        internal AvaloniaLabelFramePass Pass { get; }
        internal Task Completion => _completion.Task;

        internal void TrackShutdown(Task shutdown)
        {
            ArgumentNullException.ThrowIfNull(shutdown);
            lock (_gate)
            {
                if (_state == OwnerState.Disposed)
                {
                    _ = shutdown.Exception;
                    return;
                }

                _shutdowns.Add(shutdown);
            }

            _ = shutdown.ContinueWith(
                static (task, state) =>
                {
                    _ = task.Exception;
                    var owner = (StyleRuntimeOwner)state!;
                    lock (owner._gate)
                    {
                        owner._shutdowns.Remove(task);
                    }

                    owner.TryComplete();
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        internal void Retire()
        {
            var request = false;
            lock (_gate)
            {
                if (_state == OwnerState.Active)
                {
                    _state = OwnerState.Retiring;
                    request = true;
                }
            }

            if (request)
            {
                Runtime.RequestExternalRetirement();
            }

            TryComplete();
        }

        private void TryComplete()
        {
            bool complete;
            lock (_gate)
            {
                complete = _state == OwnerState.Retiring
                    && _shutdowns.Count == 0
                    && Runtime.ExternalRetirementCompletion.IsCompleted;
                if (complete)
                {
                    _state = OwnerState.Disposed;
                }
            }

            if (complete)
            {
                _completion.TrySetResult();
            }
        }

        private enum OwnerState
        {
            Active,
            Retiring,
            Disposed,
        }
    }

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
    internal FrameDrawPlan(
        FrameDrawOperation operation,
        IEnumerable<PreparedTileLease<SkiaPreparedTile>> leases)
    {
        Operation = operation;
        Leases = leases.ToArray();
    }

    internal FrameDrawOperation Operation { get; }
    internal IReadOnlyList<PreparedTileLease<SkiaPreparedTile>> Leases { get; }

    internal void DisposeLeases()
    {
        foreach (var lease in Leases)
        {
            lease.Dispose();
        }
    }
}
