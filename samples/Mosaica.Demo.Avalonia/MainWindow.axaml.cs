using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.UI.Avalonia;

namespace Mosaica.Demo.Avalonia;

public sealed partial class MainWindow : Window
{
    private readonly SampleOptions? _options;
    private readonly string? _usageError;
    private readonly CancellationTokenSource _startupCancellation = new();
    private readonly ISampleCompositionBackend _compositionBackend;
    private readonly Action<Action> _dispatcherPost;
    private readonly Action? _hitTestObserver;
    private readonly Func<string, long, SampleRawCapture>? _rawCaptureFactory;
    private SampleCompositionCoordinator? _compositionCoordinator;
    private MapControlCommitTarget? _commitTarget;
    private SampleMapClickRouter? _clickRouter;
    private string _lastHitId = "none";
    private ISampleComposedResources? _resources;
    private Task? _startupTask;
    private Task? _closeTask;
    private SampleRawCapture? _rawCapture;
    private SampleRawCaptureHandle? _rawCaptureHandle;
    private Task<SampleRawCaptureResult>? _rawCaptureFinalization;
    private string? _rawCaptureFailureReason;
    private int _closing;
    private int _closeStartCount;
    private int _allowClose;
    private int _statusPostPending;
    private DispatcherTimer? _tileStatusTimer;
    private string? _lastTileSummary;

    public MainWindow()
        : this(null, null)
    {
    }

    internal MainWindow(
        SampleOptions? options,
        string? usageError,
        ISampleCompositionBackend? compositionBackend = null,
        Action<Action>? dispatcherPost = null,
        Action? hitTestObserver = null,
        Func<string, long, SampleRawCapture>? rawCaptureFactory = null)
    {
        _options = options;
        _usageError = usageError;
        _compositionBackend = compositionBackend ?? new ProductionSampleCompositionBackend();
        _dispatcherPost = dispatcherPost
            ?? (action => Dispatcher.UIThread.Post(action, DispatcherPriority.Background));
        _hitTestObserver = hitTestObserver;
        _rawCaptureFactory = rawCaptureFactory;
        InitializeComponent();
        Map.RetainedTileExperiment = options?.RetainedTiles == true;
        Map.RetainedTileOuterRing = options?.RetainedTileOuterRing == true;
        if (options?.RetainedTiles == true)
        {
            // Comparison mode only: pick up worker completion after the last snapshot notification.
            _tileStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _tileStatusTimer.Tick += (_, _) =>
            {
                var summary = Map.RetainedTileSummary;
                if (_lastTileSummary == summary) return;
                _lastTileSummary = summary;
                PostStatusUpdate();
            };
            Opened += (_, _) => _tileStatusTimer.Start();
            Closed += (_, _) => { _tileStatusTimer.Stop(); _tileStatusTimer = null; };
        }
        Opened += OnOpened;
        Closing += OnClosing;
        Status.Text = options is null
            ? $"UsageError: {usageError ?? "required options are missing"}"
            : "Loading…";
    }

    internal MapControl MapForTesting => Map;

    internal void AddFixedLabelComparison(string imagePath, Mosaica.Core.LngLat anchor, int labelCount = 1, bool differentText = false,
        bool manualReplacement = false, string? fontDirectory = null)
    {
        if (manualReplacement && !differentText) throw new ArgumentException("手動差し替えは9種類の文字比較でのみ使用できます。", nameof(manualReplacement));
        if (differentText && labelCount != 9) throw new ArgumentException("異なる文字列の比較は9か所だけです。", nameof(labelCount));
        if (fontDirectory is not null && !manualReplacement) throw new ArgumentException("フォント生成は手動差し替え比較でのみ使用できます。", nameof(fontDirectory));
        var paths = differentText
            ? Enumerable.Range(0, 9).Select(i => Path.Combine(Path.GetDirectoryName(imagePath)!, $"text-{i}.png")).ToArray()
            : new[] { imagePath };
        var rasterizer = fontDirectory is null ? null : new FixedGlyphTextRasterizer(fontDirectory);
        var keys = differentText
            ? new[] { "千", "代", "田", "区", "千代", "代田", "田区", "千代田", "千代田区" }
            : null;
        if (rasterizer is not null) keys![0] = "初期PNG:千";
        var label = new FixedLabelOnMapControl(Map, anchor, paths, labelCount, keys);
        // Create image 0 through the same path too, so a round trip does not mix in the quality difference of the PNG.
        try
        {
            if (rasterizer is not null) label.ReplaceTextImage(0, "千", () => rasterizer.CreateBitmap("千"));
        }
        catch { label.Dispose(); throw; }
        ((Grid)Content!).Children.Add(label);
        Title = differentText
            ? "Mosaica — 文字なし地図＋異なる固定文字画像9種類（仮配置・地名ではない）"
            : $"Mosaica — 文字なし地図＋固定文字画像{labelCount}か所（仮配置）";
        Closed += (_, _) => label.Dispose();
        if (manualReplacement)
        {
            var panel = rasterizer is null
                ? new FixedTextReplacementPanel(label, File.ReadAllBytes(paths[0]), File.ReadAllBytes(paths[8]))
                : new FixedTextReplacementPanel(label, rasterizer.CreateBitmap, "フォント(PBF)から生成");
            ((Grid)Content!).Children.Add(panel);
            if (rasterizer is not null) Title += " / 0番をPBFから生成";
        }
    }

    internal string StatusTextForTesting => Status.Text ?? string.Empty;
    internal Task? StartupTaskForTesting => _startupTask;
    internal Task? CloseTaskForTesting => _closeTask;
    internal Task<SampleRawCaptureResult>? RawCaptureFinalizationForTesting => _rawCaptureFinalization;
    internal int CloseStartCountForTesting => Volatile.Read(ref _closeStartCount);
    internal MapSnapshot? SnapshotForTesting => _commitTarget?.Snapshot;
    internal double? SnapshotZoomForTesting => _commitTarget?.Snapshot?.Camera.Zoom;
    internal ulong? SnapshotRevisionForTesting => _commitTarget?.Snapshot?.Revision;
    internal Mosaica.Core.LngLat? SnapshotCenterForTesting => _commitTarget?.Snapshot?.Camera.Center;
    internal double? SnapshotViewportWidthForTesting => _commitTarget?.SnapshotViewportWidthForTesting;
    internal double? SnapshotViewportHeightForTesting => _commitTarget?.SnapshotViewportHeightForTesting;
    internal double? SnapshotViewportDeviceScaleForTesting => _commitTarget?.Snapshot?.Viewport.DeviceScale;
    internal double? SnapshotDeviceScaleForTesting => _commitTarget?.SnapshotDeviceScaleForTesting;
    internal string LastHitIdForTesting => _lastHitId;
    internal IReadOnlyList<string> OverlayKindsForTesting =>
        _commitTarget?.OverlayKindsForTesting ?? Array.Empty<string>();
    internal IReadOnlyList<string> OverlayOrderForTesting =>
        _commitTarget?.OverlayOrderForTesting ?? Array.Empty<string>();
    internal string? HitTestIdForTesting(double x, double y, double tolerance = 0) =>
        _commitTarget?.HitTestIdForTesting(x, y, tolerance);
    internal bool OverlaySnapshotRejectsMutationForTesting =>
        _commitTarget?.OverlaySnapshotRejectsMutationForTesting() ?? false;
    internal void SetSnapshotCameraForTesting(Mosaica.Core.LngLat center, double zoom) =>
        (_commitTarget ?? throw new InvalidOperationException("The commit target is unavailable."))
            .SetCameraForTesting(center, zoom);
    internal void SetPolygonFrontForTesting(bool polygonFront) =>
        (_commitTarget ?? throw new InvalidOperationException("The commit target is unavailable."))
            .SetPolygonFrontForTesting(polygonFront);
    internal SampleCompositionCoordinator? CompositionCoordinatorForTesting =>
        _compositionCoordinator;

    private void OnOpened(object? sender, EventArgs e)
    {
        if (_startupTask is not null || _options is null)
        {
            return;
        }

        if (_options.RawCapturePath is { } outputPath)
        {
            try
            {
                var runStartTick = Stopwatch.GetTimestamp();
                _rawCapture = _rawCaptureFactory is { } factory
                    ? factory(outputPath, runStartTick)
                    : new SampleRawCapture(outputPath, runStartTick);
                _rawCaptureHandle = Map.EnableSampleRawCapture(_rawCapture.Record);
                _rawCapture.SetCollectionStartTick(Stopwatch.GetTimestamp());
            }
            catch (Exception exception)
            {
                _rawCaptureFailureReason = "startup-failure";
                Status.Text = $"RawCaptureFailed: {SafeMessage(exception)}";
                _startupTask = Task.CompletedTask;
                return;
            }
        }

        _commitTarget = new MapControlCommitTarget(Map);
        _commitTarget.SnapshotChanged += OnSnapshotChanged;
        _clickRouter = new SampleMapClickRouter(Map, () => _commitTarget?.Snapshot, id =>
        {
            _lastHitId = id;
            PostStatusUpdate();
        }, _hitTestObserver);
        _compositionCoordinator = new SampleCompositionCoordinator(_commitTarget, _compositionBackend);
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
            if (_rawCapture is not null && !coordinator.IsReady)
                _rawCaptureFailureReason ??= "startup-cancelled";

            if (Volatile.Read(ref _closing) == 0)
            {
                Status.Text = "ShuttingDown";
            }
        }
        catch (Exception exception)
        {
            _resources = null;
            if (_rawCapture is not null) _rawCaptureFailureReason = "startup-failure";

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
            _tileStatusTimer?.Stop();
            Interlocked.Increment(ref _closeStartCount);
            if (_rawCapture is { } rawCapture)
            {
                rawCapture.MarkStopped(Stopwatch.GetTimestamp());
            }
            // Retire routed-input state at the same close linearization
            // point so a late release cannot become a map selection while
            // startup/resource cleanup is still joining.
            Interlocked.Exchange(ref _clickRouter, null)?.Dispose();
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
            Interlocked.Exchange(ref _clickRouter, null)?.Dispose();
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
            try
            {
                await FinalizeRawCaptureAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                primary ??= exception;
            }

            _startupCancellation.Dispose();
            if (primary is not null)
            {
                Status.Text = $"Closed: {SafeMessage(primary)}";
            }

            Volatile.Write(ref _allowClose, 1);
            Dispatcher.UIThread.Post(Close);
        }
    }

    private async Task FinalizeRawCaptureAsync()
    {
        if (_rawCapture is not { } rawCapture) return;

        var finalization = rawCapture.FinalizeAsync(_rawCaptureHandle, _rawCaptureFailureReason);
        _rawCaptureFinalization = finalization;
        var completed = await Task.WhenAny(finalization, Task.Delay(TimeSpan.FromSeconds(1)))
            .ConfigureAwait(true);
        if (!ReferenceEquals(completed, finalization))
        {
            if (finalization.IsCompleted)
            {
                var completedResult = await finalization.ConfigureAwait(true);
                if (!completedResult.IsValid)
                    Status.Text = $"RawCaptureInvalid: {completedResult.InvalidReason ?? "collector-invalid"}";
                return;
            }

            if (rawCapture.TryExpireFinalizationWait())
            {
                Status.Text = "RawCaptureInvalid: finalization-timeout";
            }
            else if (finalization.IsCompleted)
            {
                var completedResult = await finalization.ConfigureAwait(true);
                if (!completedResult.IsValid)
                    Status.Text = $"RawCaptureInvalid: {completedResult.InvalidReason ?? "collector-invalid"}";
            }
            else
            {
                Status.Text = "RawCapturePending: publish";
            }

            return;
        }

        var result = await finalization.ConfigureAwait(true);
        if (!result.IsValid)
            Status.Text = $"RawCaptureInvalid: {result.InvalidReason ?? "collector-invalid"}";
    }

    private void OnSnapshotChanged(object? sender, MapSnapshotChangedEventArgs e) => PostStatusUpdate();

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
                        var snapshot = _commitTarget?.Snapshot;
                        if (snapshot is null)
                        {
                            Status.Text = "Loading…";
                            return;
                        }
                        var source = snapshot.VisibleSourceIds.Count == 0
                            ? "none"
                            : string.Join(",", snapshot.VisibleSourceIds);
                        Status.Text =
                            $"Ready revision={snapshot.Revision} camera=({snapshot.Camera.Center.Longitude:F6}, {snapshot.Camera.Center.Latitude:F6}) z={snapshot.Camera.Zoom:F2} "
                            + $"source={source} attribution={snapshot.Attribution.ComplianceState} hit={_lastHitId} "
                            + (_resources?.DiagnosticSink.FormatSummary() ?? string.Empty)
                            + " " + Map.RetainedTileSummary;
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
