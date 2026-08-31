using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Mosaica.UI.Avalonia;

namespace Mosaica.Demo.Avalonia;

public sealed partial class MainWindow : Window
{
    private readonly SampleOptions? _options;
    private readonly string? _usageError;
    private readonly CancellationTokenSource _startupCancellation = new();
    private readonly ISampleCompositionBackend _compositionBackend;
    private readonly Action<Action> _dispatcherPost;
    private SampleCompositionCoordinator? _compositionCoordinator;
    private ISampleComposedResources? _resources;
    private Task? _startupTask;
    private Task? _closeTask;
    private int _closing;
    private int _closeStartCount;
    private int _allowClose;
    private int _statusPostPending;

    public MainWindow()
        : this(null, null)
    {
    }

    internal MainWindow(
        SampleOptions? options,
        string? usageError,
        ISampleCompositionBackend? compositionBackend = null,
        Action<Action>? dispatcherPost = null)
    {
        _options = options;
        _usageError = usageError;
        _compositionBackend = compositionBackend ?? new ProductionSampleCompositionBackend();
        _dispatcherPost = dispatcherPost
            ?? (action => Dispatcher.UIThread.Post(action, DispatcherPriority.Background));
        InitializeComponent();
        Attribution.Configure(new DesktopAttributionLinkLauncher(), message => Status.Text = message);

        Opened += OnOpened;
        Closing += OnClosing;
        Map.CameraChanged += OnCameraChanged;
        Map.PropertyChanged += OnMapPropertyChanged;
        Status.Text = options is null
            ? $"UsageError: {usageError ?? "required options are missing"}"
            : "Loading…";
    }

    internal MapControl MapForTesting => Map;
    internal string StatusTextForTesting => Status.Text ?? string.Empty;
    internal Task? StartupTaskForTesting => _startupTask;
    internal Task? CloseTaskForTesting => _closeTask;
    internal int CloseStartCountForTesting => Volatile.Read(ref _closeStartCount);
    internal SampleCompositionCoordinator? CompositionCoordinatorForTesting =>
        _compositionCoordinator;

    private void OnOpened(object? sender, EventArgs e)
    {
        if (_startupTask is not null || _options is null)
        {
            return;
        }

        _compositionCoordinator = new SampleCompositionCoordinator(
            new MapControlCommitTarget(Map, Attribution.SetAttribution),
            _compositionBackend);
        _startupTask = StartAsync(_options, _startupCancellation.Token);
    }

    private async Task StartAsync(SampleOptions options, CancellationToken cancellationToken)
    {
        var coordinator = _compositionCoordinator
            ?? throw new InvalidOperationException("The sample composition coordinator is missing.");
        try
        {
            await coordinator.StartAsync(
                options,
                cancellationToken,
                composed =>
                {
                    _resources = composed;
                    composed.DiagnosticSink.SetPost(() =>
                    {
                        _dispatcherPost(() =>
                        {
                            composed.DiagnosticSink.MarkPostDelivered();
                            if (Volatile.Read(ref _closing) == 0)
                            {
                                PostDiagnosticUpdate();
                            }
                        });
                    });
                })
                .ConfigureAwait(true);

            _resources = coordinator.Resources;
            if (coordinator.IsReady)
            {
                Status.Text = "Ready";
                PostStatusUpdate();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (Volatile.Read(ref _closing) == 0)
            {
                Status.Text = "ShuttingDown";
            }
        }
        catch (Exception exception)
        {
            _resources = null;

            if (Volatile.Read(ref _closing) == 0)
            {
                Status.Text = $"LoadFailed: {SafeMessage(exception)}";
            }
        }
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (Volatile.Read(ref _allowClose) != 0)
        {
            return;
        }

        e.Cancel = true;
        if (Interlocked.Exchange(ref _closing, 1) == 0)
        {
            Interlocked.Increment(ref _closeStartCount);
            // Retire the committed diagnostic sink at the same UI
            // linearization point as closing.  Already queued status posts
            // are stale, and worker callbacks after this point must not
            // mutate the summary while resources are draining.
            _resources?.DiagnosticSink.Retire();
            _compositionCoordinator?.RetireDiagnostics();
            Status.Text = "ShuttingDown";
            try
            {
                _startupCancellation.Cancel(throwOnFirstException: false);
            }
            catch
            {
            }
            _closeTask = FinishCloseAsync();
        }
    }

    private async Task FinishCloseAsync()
    {
        Exception? primary = null;
        try
        {
            if (_startupTask is not null)
            {
                try
                {
                    await _startupTask;
                }
                catch
                {
                }
            }

            var coordinator = Interlocked.Exchange(ref _compositionCoordinator, null);
            if (coordinator is not null)
            {
                await coordinator.DisposeAsync().ConfigureAwait(true);
                _resources = null;
            }
            else
            {
                // No composition reached the owner (for example, a usage
                // error). The control still has an explicit shutdown
                // boundary and must be closed exactly once.
                await Map.DisposeAsync().ConfigureAwait(true);
            }
        }
        catch (Exception exception)
        {
            primary ??= exception;
        }
        finally
        {
            _startupCancellation.Dispose();
            if (primary is not null)
            {
                Status.Text = $"Closed: {SafeMessage(primary)}";
            }

            Volatile.Write(ref _allowClose, 1);
            Dispatcher.UIThread.Post(Close);
        }
    }

    private void OnCameraChanged(object? sender, MapCameraChangedEventArgs e) => PostStatusUpdate();

    private void OnMapPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == MapControl.SourceStyleDiagnosticProperty
            || e.Property == MapControl.TileVisibilitySnapshotProperty)
        {
            PostStatusUpdate();
        }
    }

    private void PostDiagnosticUpdate() => PostStatusUpdate();

    private void PostStatusUpdate()
    {
        if (Volatile.Read(ref _closing) != 0
            || Interlocked.Exchange(ref _statusPostPending, 1) != 0)
        {
            return;
        }

        try
        {
            _dispatcherPost(() =>
            {
                try
                {
                    Volatile.Write(ref _statusPostPending, 0);
                    if (Volatile.Read(ref _closing) == 0)
                    {
                        var source = Map.Source?.Descriptor.Id ?? "none";
                        var tiles = Map.TileVisibilitySnapshot?.Entries.Count ?? 0;
                        Status.Text =
                            $"Ready  camera=({Map.Center.Longitude:F6}, {Map.Center.Latitude:F6}) z={Map.Zoom:F2} "
                            + $"source={source} tiles={tiles} "
                            + (_resources?.DiagnosticSink.FormatSummary() ?? string.Empty);
                    }
                }
                catch
                {
                    Volatile.Write(ref _statusPostPending, 0);
                }
            });
        }
        catch
        {
            Volatile.Write(ref _statusPostPending, 0);
        }
    }

    private static string SafeMessage(Exception exception)
    {
        var message = exception.Message;
        if (string.IsNullOrWhiteSpace(message))
        {
            return "operation failed";
        }

        message = message.Trim();
        return message.Length <= 240 ? message : message[..240];
    }
}
