using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Wpf.RuntimeHarness;

internal enum WpfHarnessPhase
{
    Created,
    Shown,
    Loaded,
    ContentRendered,
    FrameAccepted,
    VisualVerified,
    InputVerified,
    CloseRequested,
    Closed,
    Disposed,
}

/// <summary>
/// Owns the runtime proof's monotonic phase and one independent watchdog.
/// The watchdog records the first failure and never retries a failed phase.
/// </summary>
internal sealed class WpfHarnessSupervisor
{
    internal const double OverzoomForTesting = 16;
    private readonly WpfHarnessRunPolicy _policy;
    private readonly object _gate = new();
    private readonly WpfHarnessWatchdogOwnerFactory _watchdogFactory;
    private WpfHarnessPhase _phase = WpfHarnessPhase.Created;
    private Exception? _firstFailure;
    private MainWindow? _window;
    private bool _contentRendered;
    private bool _verificationStarted;
    private readonly WpfHarnessDisposeBarrier _disposeBarrier = new();

    internal WpfHarnessSupervisor(string[] args)
    {
        _policy = WpfHarnessRunPolicy.FromArgs(args);
        _watchdogFactory = new WpfHarnessWatchdogOwnerFactory(_policy);
    }

    internal WpfHarnessPhase PhaseForTesting { get { lock (_gate) return _phase; } }
    internal Exception? FirstFailureForTesting { get { lock (_gate) return _firstFailure; } }
    internal WpfHarnessRunPolicy PolicyForTesting => _policy;
    internal int WatchdogOwnerCountForTesting => _watchdogFactory.CreatedOwnerCountForTesting;

    internal Task CreateWatchdogOwnerForTesting(CancellationToken cancellationToken) =>
        CreateWatchdogOwner(cancellationToken);

    internal int Run()
    {
        using var watchdogStop = new CancellationTokenSource();
        Task? watchdog = null;
        try
        {
            if (_policy.WatchdogEnabled)
                watchdog = CreateWatchdogOwner(watchdogStop.Token);
            var app = new App();
            app.DispatcherUnhandledException += OnDispatcherUnhandledException;
            _window = new MainWindow();
            _window.SourceInitialized += OnSourceInitialized;
            _window.Loaded += OnWindowLoaded;
            _window.ContentRendered += OnContentRendered;
            _window.Closed += OnWindowClosed;
            _window.LoadFailedForTesting += OnLoadFailed;
            _window.MapControl.PresentationCommittedForTesting += OnPresentationCommitted;
            app.Run(_window);
            _window.DisposeCompletion.GetAwaiter().GetResult();
            if (_window.DisposeFaultForTesting is { } disposeFault)
                RecordFailure(disposeFault);
            _disposeBarrier.MarkOwnerDisposed();
            if (_policy.AutoVerification)
            {
                if (!_disposeBarrier.TryPublishDisposed())
                    throw new InvalidOperationException("WPF owner disposal completed before Window.Closed.");
                Advance(WpfHarnessPhase.Disposed);
            }
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            RecordFailure(exception);
            Console.Error.WriteLine($"WPF harness failure: {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            watchdogStop.Cancel();
            if (watchdog is not null)
            {
                try { watchdog.GetAwaiter().GetResult(); } catch { }
            }
        }

        lock (_gate)
        {
            if (!_policy.AutoVerification)
                return _firstFailure is null ? 0 : 1;
            return _firstFailure is null && _phase == WpfHarnessPhase.Disposed ? 0 : 1;
        }
    }

    private Task CreateWatchdogOwner(CancellationToken cancellationToken) =>
        _watchdogFactory.Create(WatchdogAsync, cancellationToken);

    private async Task WatchdogAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        WpfHarnessPhase phase;
        lock (_gate)
        {
            if (_phase == WpfHarnessPhase.Disposed) return;
            phase = _phase;
            _firstFailure ??= new TimeoutException(
                $"WPF harness watchdog timed out at phase {phase}; expected Disposed.");
        }
        Console.Error.WriteLine($"WPF harness watchdog failure: phase={phase}; expected=Disposed.");
        Advance(WpfHarnessPhase.CloseRequested);
        RequestBestEffortShutdown();
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        lock (_gate)
        {
            if (_phase == WpfHarnessPhase.Disposed) return;
        }
        Console.Error.WriteLine("WPF harness watchdog could not observe bounded shutdown; exiting nonzero.");
        Environment.Exit(2);
    }

    private void OnSourceInitialized(object? sender, EventArgs args)
    {
        _ = sender;
        _ = args;
        if (_policy.AutoVerification) Advance(WpfHarnessPhase.Shown);
    }

    private void OnLoadFailed(Exception exception)
    {
        RecordFailure(exception);
        RequestBestEffortShutdown();
    }

    private void OnDispatcherUnhandledException(
        object? sender,
        System.Windows.Threading.DispatcherUnhandledExceptionEventArgs args)
    {
        _ = sender;
        RecordFailure(args.Exception);
        args.Handled = true;
        RequestBestEffortShutdown();
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs args)
    {
        _ = sender;
        _ = args;
        if (_window?.LoadFaultForTesting is { } loadFault)
        {
            RecordFailure(loadFault);
            RequestBestEffortShutdown();
            return;
        }
        if (_policy.AutoVerification) Advance(WpfHarnessPhase.Loaded);
    }

    private void OnContentRendered(object? sender, EventArgs args)
    {
        _ = sender;
        _ = args;
        if (_policy.AutoVerification && !Advance(WpfHarnessPhase.ContentRendered)) return;

        _contentRendered = true;
        TryVerifyPresentation();
    }

    private void OnPresentationCommitted(WpfAcceptedPresentation accepted)
    {
        _ = accepted;
        if (_contentRendered)
            TryVerifyPresentation();
    }

    private void TryVerifyPresentation()
    {
        if (_verificationStarted) return;
        var window = _window;
        if (window is null || window.MapControl.AcceptedForTesting is null) return;
        _verificationStarted = true;

        try
        {
            window.UpdateLayout();
            if (!_policy.AutoVerification)
            {
                // Plain interactive mode has no watchdog, automatic input, or
                // automatic close.  It still publishes a deterministic
                // same-executable readiness signal, but only after the actual
                // shown visual root has passed all five visual probes.
                VerifyVisual(window);
                window.MarkInteractiveReadyForTesting();
                return;
            }

            Advance(WpfHarnessPhase.FrameAccepted);
            VerifyVisual(window);
            Advance(WpfHarnessPhase.VisualVerified);

            var before = window.MapControl.InputSequenceForTesting;
            var snapshot = window.MapControl.ModelForTesting.Snapshot;
            var panStart = new Point(100, 100);
            var panEnd = new Point(112, 106);
            window.MapControl.Focus();
            if (!window.MapControl.ReduceMouseDownForTesting(panStart)
                || !window.MapControl.ReduceMouseMoveForTesting(panEnd, leftButtonPressed: true)
                || !window.MapControl.ReduceMouseUpForTesting())
                throw new InvalidOperationException("WPF programmatic pan input was rejected.");
            if (window.MapControl.ModelForTesting.Snapshot.Camera == snapshot.Camera)
                throw new InvalidOperationException("WPF pan input was not applied exactly.");

            // Drive the overzoom boundary through the same wheel bridge used by
            // the actual WPF handler.  Each +1 wheel notch is a quarter zoom;
            // starting at the current zoom and applying a bounded number of
            // notches reaches the required 16.0 without an adapter seam call.
            var wheelPoint = new Point(100, 100);
            for (var notch = 0; notch < 56; notch++)
            {
                if (!window.MapControl.ReduceMouseWheelForTesting(wheelPoint, 120))
                    throw new InvalidOperationException("WPF programmatic wheel input was rejected.");
            }
            var cameraAfterInput = window.MapControl.ModelForTesting.Snapshot.Camera;
            if (cameraAfterInput.Zoom != OverzoomForTesting)
                throw new InvalidOperationException("WPF wheel/overzoom input was not applied exactly.");

            var requestedViewport = new MapViewport(
                Math.Max(1, window.MapControl.ActualWidth - 1),
                Math.Max(1, window.MapControl.ActualHeight - 1),
                snapshot.Viewport.DeviceScale);
            if (!window.MapControl.ReduceSizeChangedForTesting(
                    requestedViewport.Width,
                    requestedViewport.Height,
                    requestedViewport.DeviceScale))
                throw new InvalidOperationException("WPF programmatic resize input was rejected.");
            if (window.MapControl.ModelForTesting.Snapshot.Viewport != requestedViewport)
                throw new InvalidOperationException("WPF resize input was not applied exactly.");
            if (window.MapControl.InputSequenceForTesting <= before)
                throw new InvalidOperationException("WPF input sequence did not advance.");
            Advance(WpfHarnessPhase.InputVerified);
            if (_policy.AutoClose)
            {
                Advance(WpfHarnessPhase.CloseRequested);
                window.Close();
            }
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            RecordFailure(exception);
            try { _window?.Close(); } catch { }
        }
    }

    private void OnWindowClosed(object? sender, EventArgs args)
    {
        _ = sender;
        _ = args;
        if (_policy.AutoVerification) Advance(WpfHarnessPhase.Closed);
        _disposeBarrier.MarkClosed();
    }

    private void RequestBestEffortShutdown()
    {
        var window = _window;
        if (window is null) return;
        try
        {
            var dispatcher = window.Dispatcher;
            if (dispatcher.HasShutdownStarted) return;
            dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                try { if (window.IsVisible) window.Close(); }
                catch (Exception exception) { RecordFailure(exception); }
            }));
        }
        catch (Exception exception) { RecordFailure(exception); }
    }

    private void VerifyVisual(MainWindow window)
    {
        if (_window is null || PresentationSource.FromVisual(window) is null)
            throw new InvalidOperationException("Window is not connected to a presentation source.");
        if (!window.StatusElement.IsVisible || window.StatusElement.ActualWidth <= 0 || window.StatusElement.ActualHeight <= 0)
            throw new InvalidOperationException("Architecture-proof status element is not visible.");
        if (PresentationSource.FromVisual(window.StatusElement) is null)
            throw new InvalidOperationException("Status element is not connected to the shown window.");
        var bounds = window.StatusElement.TransformToAncestor(window).TransformBounds(
            new Rect(0, 0, window.StatusElement.ActualWidth, window.StatusElement.ActualHeight));
        if (!bounds.IntersectsWith(new Rect(0, 0, window.ActualWidth, window.ActualHeight)))
            throw new InvalidOperationException("Status element is outside the window client bounds.");
        if (!string.Equals(window.Title, MainWindow.BaseTitle, StringComparison.Ordinal)
            || !window.StatusElement.Text.Contains("not a public sample", StringComparison.Ordinal))
            throw new InvalidOperationException("Architecture-proof disclaimer is missing.");
        var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(window);
        var pixels = new byte[checked(width * height * 4)];
        target.CopyPixels(pixels, width * 4, 0);
        if (!FindPixel(bounds.X, bounds.Y,
                Math.Max(1, (int)Math.Ceiling(bounds.Width)),
                Math.Max(1, (int)Math.Ceiling(bounds.Height)),
                static (red, green, blue, alpha) => alpha > 180 && red < 40 && green < 40 && blue < 40))
            throw new InvalidOperationException("Architecture-proof status background was not found in the actual visual.");
        var mapOrigin = window.MapControl.TransformToAncestor(window).Transform(new Point(0, 0));
        var mapWidth = Math.Max(1, (int)Math.Round(window.MapControl.ActualWidth));
        var mapHeight = Math.Max(1, (int)Math.Round(window.MapControl.ActualHeight));
        var centerX = (int)Math.Round(mapOrigin.X + mapWidth / 2d);
        var centerY = (int)Math.Round(mapOrigin.Y + mapHeight / 2d);
        if (!FindPixel(mapOrigin.X + 1, mapOrigin.Y + 1, 8, 8,
                static (red, green, blue, alpha) => alpha > 200 && red is >= 20 and <= 45
                    && green is >= 30 and <= 60 && blue is >= 45 and <= 75))
            throw new InvalidOperationException("Synthetic map background was not found in the actual visual.");
        if (!FindPixel(centerX - 4, centerY - 4, 9, 9,
                static (red, green, blue, alpha) => alpha > 180 && red > 170 && red > green + 60 && red > blue + 60))
            throw new InvalidOperationException("Synthetic Marker pixel was not found in the actual visual.");
        if (!FindPixel(centerX - 24, centerY + 4, 12, 14,
                static (red, green, blue, alpha) => alpha > 120 && blue > 150 && green > 100 && red < 140))
            throw new InvalidOperationException("Synthetic Polyline pixel was not found in the actual visual.");
        if (!FindPixel(centerX + 7, centerY + 2, 7, 5,
                static (red, green, blue, alpha) => alpha > 120
                    && red is >= 50 and <= 110
                    && green is >= 120 and <= 220
                    && blue is >= 70 and <= 140
                    && green > red + 55))
            throw new InvalidOperationException("Synthetic Polygon pixel was not found in the actual visual.");

        var attributionTargets = window.MapControl.AcceptedForTesting?.AttributionLayout.Targets
            ?? throw new InvalidOperationException("Accepted attribution layout was not captured.");
        if (attributionTargets.Count == 0)
            throw new InvalidOperationException("Synthetic attribution did not produce a visual hit target.");
        var targetBounds = attributionTargets[0].Bounds;
        if (!FindPixel(mapOrigin.X + targetBounds.X, mapOrigin.Y + targetBounds.Y,
                Math.Max(1, (int)Math.Ceiling(targetBounds.Width)),
                Math.Max(1, (int)Math.Ceiling(targetBounds.Height)),
                static (red, green, blue, alpha) => alpha > 180 && red > 150 && green > 150 && blue > 150))
            throw new InvalidOperationException("Synthetic attribution text was not found in the actual visual.");
        var attributionBackgroundLeft = mapOrigin.X + Math.Max(0, window.MapControl.ActualWidth - 220);
        var attributionBackgroundTop = mapOrigin.Y + Math.Max(0, window.MapControl.ActualHeight - 40);
        if (!FindPixel(attributionBackgroundLeft, attributionBackgroundTop, 220, 40,
                static (red, green, blue, alpha) => alpha > 220 && red is >= 10 and <= 25
                    && green is >= 15 and <= 35 && blue is >= 20 and <= 45))
            throw new InvalidOperationException("Attribution background was not found in the actual visual.");

        var nonBlank = 0;
        for (var index = 0; index < pixels.Length; index += 4)
            if (pixels[index] != 0 || pixels[index + 1] != 0 || pixels[index + 2] != 0 || pixels[index + 3] != 0) nonBlank++;
        if (nonBlank == 0) throw new InvalidOperationException("Actual visual root rendered a blank bitmap.");

        bool FindPixel(double left, double top, int probeWidth, int probeHeight,
            Func<byte, byte, byte, byte, bool> predicate)
        {
            var startX = Math.Clamp((int)Math.Floor(left), 0, width - 1);
            var startY = Math.Clamp((int)Math.Floor(top), 0, height - 1);
            var endX = Math.Clamp(startX + Math.Max(1, probeWidth), startX + 1, width);
            var endY = Math.Clamp(startY + Math.Max(1, probeHeight), startY + 1, height);
            for (var y = startY; y < endY; y++)
            for (var x = startX; x < endX; x++)
            {
                var offset = checked((y * width + x) * 4);
                if (predicate(pixels[offset + 2], pixels[offset + 1], pixels[offset], pixels[offset + 3])) return true;
            }
            return false;
        }

    }

    private bool Advance(WpfHarnessPhase next)
    {
        lock (_gate)
        {
            if (_firstFailure is not null) return false;
            if (!IsStrictPhaseTransitionForTesting(_phase, next))
            {
                _firstFailure ??= new InvalidOperationException(
                    $"Invalid WPF harness phase transition: {_phase} -> {next}.");
                return false;
            }
            _phase = next;
            return true;
        }
    }

    internal static bool IsStrictPhaseTransitionForTesting(
        WpfHarnessPhase current,
        WpfHarnessPhase next) =>
        (int)next == (int)current + 1;

    private void RecordFailure(Exception exception)
    {
        lock (_gate) _firstFailure ??= exception;
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException or StackOverflowException or AccessViolationException or BadImageFormatException;
}
