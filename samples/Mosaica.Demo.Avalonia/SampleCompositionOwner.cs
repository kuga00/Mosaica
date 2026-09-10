using Mosaica.Control;
using Mosaica.UI.Avalonia;
using Avalonia.Controls;

namespace Mosaica.Demo.Avalonia;

/// <summary>Small internal seam that makes the UI commit ownership explicit.</summary>
internal interface ISampleMapCommitTarget : IAsyncDisposable
{
    Task CommitAsync(SampleCanonicalCommit commit);
}

/// <summary>
/// The resource bundle handed from the worker to the UI commit boundary.
/// Keeping this seam internal lets the sample's startup coordinator exercise
/// the real MainWindow path with deterministic resource fakes in tests.
/// </summary>
internal interface ISampleComposedResources : IAsyncDisposable
{
    SampleDiagnosticSink DiagnosticSink { get; }
    SampleAttributionSnapshot Attribution { get; }
    Task CommitAsync(ISampleMapCommitTarget target, SampleOptions options);
}

internal sealed record SampleCanonicalCommit(
    MapContent Content,
    MapCamera Camera,
    IReadOnlyList<MapOverlay> Overlays);

internal enum MapControlCommitStage
{
    AfterSetContent,
    AfterReplaceOverlays,
    StartWaiting,
    StartSucceededBeforePublication,
}

/// <summary>Production adapter for the caller-owned Avalonia control.</summary>
internal sealed class MapControlCommitTarget : ISampleMapCommitTarget
{
    private static readonly AsyncLocal<Func<MapControlCommitStage, Task>?> CommitHook = new();
    private readonly object _gate = new();
    private readonly MapControl _mapControl;
    private MapModel? _model;
    private MapModel? _pendingModel;
    private Task? _disposeTask;
    private bool _disposing;
    private int _adapterCreationCount;

    internal MapControlCommitTarget(MapControl mapControl)
    {
        _mapControl = mapControl ?? throw new ArgumentNullException(nameof(mapControl));
    }

    public MapSnapshot? Snapshot => Volatile.Read(ref _model)?.Snapshot;
    internal bool HasSnapshotForTesting => Volatile.Read(ref _model) is not null;
    internal bool SnapshotIsRunningForTesting => Volatile.Read(ref _model)?.Snapshot.IsRunning ?? false;
    internal ulong? SnapshotRevisionForTesting => Volatile.Read(ref _model)?.Snapshot.Revision;
    internal double? SnapshotViewportWidthForTesting => Volatile.Read(ref _model)?.Snapshot.Viewport.Width;
    internal double? SnapshotViewportHeightForTesting => Volatile.Read(ref _model)?.Snapshot.Viewport.Height;
    internal double? SnapshotDeviceScaleForTesting => Volatile.Read(ref _model)?.Snapshot.Viewport.DeviceScale;
    internal int OverlayCountForTesting => Volatile.Read(ref _model)?.Snapshot.Overlays.Count ?? 0;
    internal IReadOnlyList<string> OverlayKindsForTesting =>
        Volatile.Read(ref _model)?.Snapshot.Overlays.Select(static overlay => overlay switch
        {
            MapMarker => nameof(MapMarker),
            MapPolyline => nameof(MapPolyline),
            MapPolygon => nameof(MapPolygon),
            _ => nameof(MapOverlay),
        }).ToArray()
        ?? Array.Empty<string>();
    internal IReadOnlyList<string> OverlayOrderForTesting =>
        Volatile.Read(ref _model)?.Snapshot.Overlays.Select(static overlay => $"{overlay.Id}:{overlay.ZIndex}").ToArray()
        ?? Array.Empty<string>();
    internal string? HitTestIdForTesting(double x, double y, double tolerance) =>
        Volatile.Read(ref _model)?.Snapshot.HitTest(new Mosaica.Rendering.ScreenPoint(x, y), tolerance)?.Id;
    internal void SetCameraForTesting(Mosaica.Core.LngLat center, double zoom)
    {
        var model = Volatile.Read(ref _model)
            ?? throw new InvalidOperationException("The map model is not published.");
        model.SetCamera(new MapCamera(center, zoom));
    }
    internal void SetPolygonFrontForTesting(bool polygonFront)
    {
        var model = Volatile.Read(ref _model)
            ?? throw new InvalidOperationException("The map model is not published.");
        var overlays = model.Snapshot.Overlays;
        var polygon = overlays.OfType<MapPolygon>().Single();
        var replacement = new MapPolygon(
            polygon.Id,
            polygon.Exterior,
            polygon.Holes,
            polygon.FillColor,
            polygon.FillOpacity,
            polygon.OutlineColor,
            polygon.OutlineWidth,
            polygon.OutlineOpacity,
            polygon.OutlineJoin,
            polygon.IsVisible,
            polygonFront ? 40 : 10);
        var others = overlays.Where(static overlay => overlay is not MapPolygon).ToArray();
        model.ReplaceOverlays(polygonFront
            ? [.. others, replacement]
            : [replacement, .. others]);
    }
    internal bool OverlaySnapshotRejectsMutationForTesting()
    {
        var overlays = Volatile.Read(ref _model)?.Snapshot.Overlays;
        if (overlays is null || overlays.Count == 0) return false;
        try
        {
            ((IList<MapOverlay>)overlays)[0] = overlays[0];
            return false;
        }
        catch (NotSupportedException)
        {
            return true;
        }
    }
    public event EventHandler<MapSnapshotChangedEventArgs>? SnapshotChanged;
    internal int AdapterCreationCountForTesting => Volatile.Read(ref _adapterCreationCount);
    internal static Func<MapControlCommitStage, Task>? CommitHookForTesting
    {
        get => CommitHook.Value;
        set => CommitHook.Value = value;
    }

    public async Task CommitAsync(SampleCanonicalCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        lock (_gate)
        {
            if (_disposing) throw new ObjectDisposedException(nameof(MapControlCommitTarget));
            if (_model is not null || _pendingModel is not null)
                throw new InvalidOperationException("The map content is already committed.");
        }
        var width = _mapControl.Bounds.Width;
        var height = _mapControl.Bounds.Height;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
            throw new InvalidOperationException("MapControl must have a positive arranged viewport before commit.");
        var scale = TopLevel.GetTopLevel(_mapControl)?.RenderScaling ?? 1d;
        var adapter = _mapControl.CreatePresentationAdapter();
        Interlocked.Increment(ref _adapterCreationCount);
        var model = new MapModel(adapter, commit.Camera, new MapViewport(width, height, scale));
        model.SnapshotChanged += OnSnapshotChanged;
        var rejected = false;
        lock (_gate)
        {
            if (_disposing)
            {
                rejected = true;
            }
            else
            {
                _pendingModel = model;
            }
        }
        if (rejected)
        {
            model.SnapshotChanged -= OnSnapshotChanged;
            await model.DisposeAsync().ConfigureAwait(true);
            throw new ObjectDisposedException(nameof(MapControlCommitTarget));
        }
        try
        {
            try
            {
                model.SetContent(commit.Content);
            }
            catch (InvalidOperationException exception)
            {
                var requirements = commit.Content.Sources
                    .Select(static binding => new AttributionRequirement(binding.ResourceKey, true))
                    .Concat([new AttributionRequirement(commit.Content.Style.ResourceKey, true)])
                    .Concat(commit.Content.Assets.Select(static binding => new AttributionRequirement(binding.ResourceKey, true)))
                    .ToArray();
                var contributions = commit.Content.Sources.SelectMany(static binding => binding.Inputs)
                    .Concat(commit.Content.Style.Inputs)
                    .Concat(commit.Content.Assets.SelectMany(static binding => binding.Inputs))
                    .ToArray();
                var resolution = AttributionAggregator.Resolve(requirements, contributions, commit.Content.AttributionPolicy);
                var details = string.Join("; ", resolution.Issues.Select(static issue =>
                    $"{issue.Kind}:{issue.Key.Kind}:{issue.Key.ResourceId}:{issue.Message}"));
                throw new InvalidOperationException(details.Length == 0 ? exception.Message : details, exception);
            }
            await InvokeCommitHookAsync(MapControlCommitStage.AfterSetContent).ConfigureAwait(true);
            model.ReplaceOverlays(commit.Overlays);
            await InvokeCommitHookAsync(MapControlCommitStage.AfterReplaceOverlays).ConfigureAwait(true);
            var start = model.StartAsync();
            await InvokeCommitHookAsync(MapControlCommitStage.StartWaiting).ConfigureAwait(true);
            await start.ConfigureAwait(true);
            await InvokeCommitHookAsync(MapControlCommitStage.StartSucceededBeforePublication).ConfigureAwait(true);
            lock (_gate)
            {
                if (_disposing) throw new ObjectDisposedException(nameof(MapControlCommitTarget));
                _model = model;
                _pendingModel = null;
            }
        }
        catch
        {
            var disposeHere = false;
            lock (_gate)
            {
                if (ReferenceEquals(_pendingModel, model))
                {
                    _pendingModel = null;
                    disposeHere = true;
                }
            }
            if (disposeHere)
            {
                model.SnapshotChanged -= OnSnapshotChanged;
                await model.DisposeAsync().ConfigureAwait(true);
            }
            throw;
        }
    }

    private void OnSnapshotChanged(object? sender, MapSnapshotChangedEventArgs e) => SnapshotChanged?.Invoke(this, e);

    private static Task InvokeCommitHookAsync(MapControlCommitStage stage) =>
        CommitHook.Value?.Invoke(stage) ?? Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is { } existing) return new ValueTask(existing);
            _disposing = true;
            var model = _model ?? _pendingModel;
            _model = null;
            _pendingModel = null;
            _disposeTask = DisposeCoreAsync(model);
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync(MapModel? model)
    {
        if (model is not null)
        {
            model.SnapshotChanged -= OnSnapshotChanged;
            await model.DisposeAsync().ConfigureAwait(true);
        }
        await _mapControl.DisposeAsync().ConfigureAwait(true);
    }
}

/// <summary>
/// Owns a composition transaction.  Once the first UI setter is attempted,
/// control shutdown is always completed before the composed resources are
/// released, including the partial-commit and throwing-setter paths.
/// </summary>
internal sealed class SampleCompositionOwner : IAsyncDisposable
{
    private readonly object _gate = new();
    private IAsyncDisposable? _resources;
    private ISampleMapCommitTarget? _target;
    private Task? _disposeTask;
    private Exception? _firstFault;
    private bool _commitStarted;

    internal bool CommitStarted
    {
        get
        {
            lock (_gate) return _commitStarted;
        }
    }

    internal Exception? FirstCleanupFault
    {
        get
        {
            lock (_gate) return _firstFault;
        }
    }

    internal void Attach(IAsyncDisposable resources, ISampleMapCommitTarget target)
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(target);

        lock (_gate)
        {
            if (_disposeTask is not null || _resources is not null || _target is not null)
            {
                throw new InvalidOperationException("The composition owner is already attached or disposed.");
            }

            _resources = resources;
            _target = target;
        }
    }

    internal async Task CommitAsync(Func<Task> commitAction)
    {
        ArgumentNullException.ThrowIfNull(commitAction);
        lock (_gate)
        {
            if (_disposeTask is not null || _resources is null || _target is null)
            {
                throw new InvalidOperationException("The composition owner is not active.");
            }

            _commitStarted = true;
        }

        try
        {
            await commitAction().ConfigureAwait(false);
        }
        catch
        {
            // Preserve the commit exception.  Cleanup is deliberately
            // best-effort and must not prevent the original failure from
            // reaching the startup state machine.
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is { } existing)
            {
                return new ValueTask(existing);
            }

            var target = _target;
            var resources = _resources;
            var commitStarted = _commitStarted;
            _target = null;
            _resources = null;
            _disposeTask = DisposeCoreAsync(target, resources, commitStarted);
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync(
        ISampleMapCommitTarget? target,
        IAsyncDisposable? resources,
        bool commitStarted)
    {
        Exception? first = null;
        if (commitStarted && target is not null)
        {
            try
            {
                await target.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                first = exception;
            }
        }

        if (resources is not null)
        {
            try
            {
                await resources.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                first ??= exception;
            }
        }

        lock (_gate)
        {
            _firstFault ??= first;
        }
    }

}
