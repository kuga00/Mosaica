using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.UI.Avalonia;

namespace Mosaica.Demo.Avalonia;

/// <summary>Small internal seam that makes the UI commit ownership explicit.</summary>
internal interface ISampleMapCommitTarget : IAsyncDisposable
{
    void SetAttribution(SampleAttributionSnapshot attribution);
    void SetCenter(LngLat center);
    void SetZoom(double zoom);
    void SetSource(IMvtTileSource? source);
    void SetRuntimeBinding(StyleRuntimeBinding? binding);
    void SetTileVisibilityDiagnosticsEnabled(bool enabled);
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
    void Commit(ISampleMapCommitTarget target, SampleOptions options);
}

/// <summary>Production adapter for the caller-owned Avalonia control.</summary>
internal sealed class MapControlCommitTarget : ISampleMapCommitTarget
{
    private readonly MapControl _mapControl;
    private readonly Action<SampleAttributionSnapshot> _setAttribution;

    internal MapControlCommitTarget(
        MapControl mapControl,
        Action<SampleAttributionSnapshot> setAttribution)
    {
        _mapControl = mapControl ?? throw new ArgumentNullException(nameof(mapControl));
        _setAttribution = setAttribution ?? throw new ArgumentNullException(nameof(setAttribution));
    }

    public void SetAttribution(SampleAttributionSnapshot attribution) => _setAttribution(attribution);

    public void SetCenter(LngLat center) => _mapControl.Center = center;

    public void SetZoom(double zoom) => _mapControl.Zoom = zoom;

    public void SetSource(IMvtTileSource? source) => _mapControl.Source = source;

    public void SetRuntimeBinding(StyleRuntimeBinding? binding) =>
        _mapControl.StyleRuntimeBinding = binding;

    public void SetTileVisibilityDiagnosticsEnabled(bool enabled) =>
        _mapControl.IsTileVisibilityDiagnosticsEnabled = enabled;

    public ValueTask DisposeAsync() => _mapControl.DisposeAsync();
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
