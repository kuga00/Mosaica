namespace Mosaica.Demo.Avalonia;

/// <summary>Worker/composition seam used by the real sample and its lifecycle tests.</summary>
internal interface ISampleCompositionBackend
{
    Task<T> RunWorkerAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken);

    Task<ISampleComposedResources> ComposeAsync(
        SampleOptions options,
        CancellationToken cancellationToken);
}

/// <summary>The production backend delegates to the existing composition code.</summary>
internal sealed class ProductionSampleCompositionBackend : ISampleCompositionBackend
{
    public Task<T> RunWorkerAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken) =>
        SampleCompositionWorker.RunAsync(operation, cancellationToken);

    public async Task<ISampleComposedResources> ComposeAsync(
        SampleOptions options,
        CancellationToken cancellationToken) =>
        await SampleMapResources.ComposeAsync(options, cancellationToken)
            .ConfigureAwait(false);
}

/// <summary>
/// Owns the actual startup/close orchestration used by MainWindow.  The
/// coordinator is deliberately independent of Avalonia controls except for
/// the injected commit target, so tests can put barriers around the real
/// worker/compose/commit/close sequence without replacing the window path.
/// </summary>
internal sealed class SampleCompositionCoordinator : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly ISampleMapCommitTarget _target;
    private readonly ISampleCompositionBackend _backend;
    private Task? _startupTask;
    private Task? _disposeTask;
    private SampleCompositionOwner? _owner;
    private ISampleComposedResources? _resources;
    private SampleDiagnosticSink? _diagnosticSink;
    private Exception? _firstFault;
    private bool _closing;
    private int _generation;
    private bool _ready;
    private bool _targetDisposed;

    internal SampleCompositionCoordinator(
        ISampleMapCommitTarget target,
        ISampleCompositionBackend? backend = null)
    {
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _backend = backend ?? new ProductionSampleCompositionBackend();
    }

    internal int Generation
    {
        get
        {
            lock (_gate) return _generation;
        }
    }

    internal bool IsReady
    {
        get
        {
            lock (_gate) return _ready;
        }
    }

    internal ISampleComposedResources? Resources
    {
        get
        {
            lock (_gate) return _resources;
        }
    }

    internal SampleDiagnosticSink? DiagnosticSink
    {
        get
        {
            lock (_gate) return _diagnosticSink;
        }
    }

    internal Exception? FirstFault
    {
        get
        {
            lock (_gate) return _firstFault;
        }
    }

    internal Task? StartupTask
    {
        get
        {
            lock (_gate) return _startupTask;
        }
    }

    internal Task StartAsync(
        SampleOptions options,
        CancellationToken cancellationToken,
        Action<ISampleComposedResources> configureResources)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configureResources);

        lock (_gate)
        {
            if (_closing)
            {
                throw new InvalidOperationException("The sample composition is closing.");
            }

            if (_startupTask is { } existing)
            {
                return existing;
            }

            var generation = checked(++_generation);
            _startupTask = StartCoreAsync(
                options,
                cancellationToken,
                generation,
                configureResources);
            return _startupTask;
        }
    }

    internal void RetireDiagnostics()
    {
        SampleDiagnosticSink? sink;
        lock (_gate)
        {
            sink = _diagnosticSink;
        }

        sink?.Retire();
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is { } existing)
            {
                return new ValueTask(existing);
            }

            _closing = true;
            _generation = checked(_generation + 1);
            _disposeTask = DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private async Task StartCoreAsync(
        SampleOptions options,
        CancellationToken cancellationToken,
        int generation,
        Action<ISampleComposedResources> configureResources)
    {
        ISampleComposedResources? composed = null;
        SampleCompositionOwner? owner = null;
        try
        {
            composed = await _backend.RunWorkerAsync(
                    () => _backend.ComposeAsync(options, cancellationToken),
                    cancellationToken)
                .ConfigureAwait(true);

            if (IsStale(generation, cancellationToken))
            {
                await DisposeTargetIfNeededAsync().ConfigureAwait(true);
                await composed.DisposeAsync().ConfigureAwait(true);
                composed = null;
                return;
            }

            owner = new SampleCompositionOwner();
            owner.Attach(composed, _target);
            lock (_gate)
            {
                _owner = owner;
                _resources = composed;
                _diagnosticSink = composed.DiagnosticSink;
            }

            configureResources(composed);
            await owner.CommitAsync(() =>
            {
                composed.Commit(_target, options);
                return Task.CompletedTask;
            }).ConfigureAwait(true);

            if (IsStale(generation, cancellationToken))
            {
                await owner.DisposeAsync().ConfigureAwait(true);
                return;
            }

            lock (_gate)
            {
                _ready = true;
            }
        }
        catch (Exception exception)
        {
            lock (_gate)
            {
                _firstFault ??= exception;
            }

            if (owner is not null)
            {
                await owner.DisposeAsync().ConfigureAwait(true);
            }
            else if (composed is not null)
            {
                await composed.DisposeAsync().ConfigureAwait(true);
            }

            throw;
        }
    }

    private bool IsStale(int generation, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return _closing
                || generation != _generation
                || cancellationToken.IsCancellationRequested;
        }
    }

    private async Task DisposeCoreAsync()
    {
        Task? startup;
        lock (_gate)
        {
            startup = _startupTask;
        }

        try
        {
            if (startup is not null)
            {
                try
                {
                    await startup.ConfigureAwait(true);
                }
                catch (Exception exception)
                {
                    lock (_gate)
                    {
                        _firstFault ??= exception;
                    }
                }
            }

            SampleCompositionOwner? owner;
            lock (_gate)
            {
                owner = _owner;
            }

            if (owner is not null)
            {
                await owner.DisposeAsync().ConfigureAwait(true);
                if (!owner.CommitStarted)
                {
                    await DisposeTargetIfNeededAsync().ConfigureAwait(true);
                }
            }
            else
            {
                await DisposeTargetIfNeededAsync().ConfigureAwait(true);
            }
        }
        catch (Exception exception)
        {
            lock (_gate)
            {
                _firstFault ??= exception;
            }
        }
        finally
        {
            lock (_gate)
            {
                _ready = false;
                _owner = null;
                _resources = null;
                _diagnosticSink = null;
            }
        }
    }

    private async Task DisposeTargetIfNeededAsync()
    {
        lock (_gate)
        {
            if (_targetDisposed)
            {
                return;
            }

            _targetDisposed = true;
        }

        await _target.DisposeAsync().ConfigureAwait(true);
    }
}
