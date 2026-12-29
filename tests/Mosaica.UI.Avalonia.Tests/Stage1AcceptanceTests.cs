using Avalonia;
using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.UI.Avalonia;
using SkiaSharp;

[assembly: AvaloniaTestApplication(typeof(Mosaica.UI.Avalonia.Tests.Stage1AcceptanceTests.TestApplication))]
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]

namespace Mosaica.UI.Avalonia.Tests;

/// <summary>
/// Stage1 acceptance tests that exercise the product control through Avalonia's
/// real Skia custom-drawing path.  The tests deliberately use an in-memory
/// source, but do not replace the MapControl, FrameDrawOperation, borrowed
/// Skia surface, or tile renderer.
/// </summary>
[Collection("AvaloniaHeadless")]
public sealed class Stage1AcceptanceTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(63, 47, 1)]
    [InlineData(64, 48, 1.75)]
    [InlineData(63, 47, 1.75)]
    public Task RenderReconcilesChangedViewportWithoutInvalidatingDuringComposition(double width, double height, double dpi) =>
        RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 48, Content = control };
            try
            {
                window.Show(); Layout(window, 64, 48);
                using (Capture(window)) { }
                // Mimic a stale controller viewport when the compositor enters Render.
                // Real Bounds/TopLevel scale remain the authoritative 64x48 / 100%.
                control.UpdatePresentationViewportForTesting(new SizeD(width, height), dpi);
                using (Capture(window)) { }
                for (var attempt = 0; attempt < 10 && control.SynchronizedViewportMetricsForTesting
                    != new ViewportMetrics(new SizeD(64, 48), 1); attempt++)
                {
                    global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    using (Capture(window)) { }
                }
                Assert.Equal(new ViewportMetrics(new SizeD(64, 48), 1), control.SynchronizedViewportMetricsForTesting);
                var requests = control.InvalidateRequestCount;
                control.InvalidateVisual();
                using (Capture(window)) { }
                Assert.Equal(requests, control.InvalidateRequestCount);
            }
            finally { window.Close(); await control.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task QueuedViewportSyncDoesNotUpdateAfterDetachOrDisposal(bool dispose) =>
        RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 48, Content = control };
            try
            {
                window.Show(); Layout(window, 64, 48);
                using (Capture(window)) { }
                control.UpdatePresentationViewportForTesting(new SizeD(63, 47), 1.75);
                using (var target = new RenderTargetBitmap(new PixelSize(64, 48)))
                using (var context = target.CreateDrawingContext()) control.Render(context);
                window.Content = null;
                if (dispose) await control.DisposeAsync();
                var requests = control.InvalidateRequestCount;
                global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.Equal(requests, control.InvalidateRequestCount);
            }
            finally { window.Close(); await control.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task QueuedViewportSyncUsesLatestLayoutAndScaleAndSurvivesReattach() =>
        RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 48, Content = control };
            try
            {
                window.Show(); Layout(window, 64, 48);
                using (Capture(window)) { }
                control.UpdatePresentationViewportForTesting(new SizeD(63, 47), 1.75);
                using (var target = new RenderTargetBitmap(new PixelSize(64, 48)))
                using (var context = target.CreateDrawingContext()) control.Render(context);
                window.Content = null;
                window.Content = control;
                window.SetRenderScaling(1.5);
                window.Width = 80; window.Height = 60;
                Layout(window, 80, 60);
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    using (Capture(window)) { }
                }
                Assert.Equal(new ViewportMetrics(new SizeD(80, 60), 1.5), control.SynchronizedViewportMetricsForTesting);
                var requests = control.InvalidateRequestCount;
                control.InvalidateVisual(); using (Capture(window)) { }
                Assert.Equal(requests, control.InvalidateRequestCount);
            }
            finally { window.Close(); await control.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ActiveQueuedViewportSyncReadsLatestBoundsAndScale()
        => RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 48, Content = control };
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var ticketField = typeof(MapControl).GetField("_viewportSyncTicket", flags)!;
            var pendingField = typeof(MapControl).GetField("_viewportSyncPending", flags)!;
            var previousObserver = MapControl.InvalidateVisualObserverForTesting;
            var callbackUpdates = new List<ViewportMetrics>();
            var observeUpdates = false;
            try
            {
                window.Show(); Layout(window, 64, 48); using (Capture(window)) { }
                MapControl.InvalidateVisualObserverForTesting = () =>
                {
                    if (observeUpdates) callbackUpdates.Add(control.SynchronizedViewportMetricsForTesting!);
                };
                control.UpdatePresentationViewportForTesting(new SizeD(63, 47), 1.75);
                using (var target = new RenderTargetBitmap(new PixelSize(64, 48)))
                using (var drawing = target.CreateDrawingContext()) control.Render(drawing);
                var ticket = ticketField.GetValue(control);
                Assert.Equal(true, pendingField.GetValue(control));
                var observedScaleEvent = false;
                void OnScaleChanged(object? sender, EventArgs args)
                {
                    observedScaleEvent = true;
                    window.Width = 80; window.Height = 60; Layout(window, 80, 60);
                    // Run after queued layout (Render priority), but before the existing
                    // Background callback. Keep the ticket and force that callback to work.
                    global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        control.UpdatePresentationViewportForTesting(new SizeD(62, 46), 1.25);
                        Assert.Equal(ticket, ticketField.GetValue(control));
                        Assert.Equal(true, pendingField.GetValue(control));
                        Assert.Equal(new ViewportMetrics(new SizeD(62, 46), 1.25), control.SynchronizedViewportMetricsForTesting);
                        observeUpdates = true;
                    }, global::Avalonia.Threading.DispatcherPriority.Input);
                }
                window.ScalingChanged += OnScaleChanged;
                // The Headless SetRenderScaling helper pumps queued jobs *before* setting
                // the scale. Invoke the existing TopLevel scale notification directly so
                // this test can keep its already queued callback pending until the change.
                try { typeof(TopLevel).GetMethod("HandleScalingChanged", flags)!.Invoke(window, [1.5]); }
                finally { window.ScalingChanged -= OnScaleChanged; }
                Assert.True(observedScaleEvent);
                global::Avalonia.Threading.Dispatcher.UIThread.RunJobs(global::Avalonia.Threading.DispatcherPriority.Background);
                Assert.NotEmpty(callbackUpdates);
                Assert.Equal(new ViewportMetrics(new SizeD(80, 60), 1.5), callbackUpdates[0]);
                Assert.Equal(new ViewportMetrics(new SizeD(80, 60), 1.5), control.SynchronizedViewportMetricsForTesting);
                Assert.Equal(false, pendingField.GetValue(control));
            }
            finally { MapControl.InvalidateVisualObserverForTesting = previousObserver; window.Close(); await control.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ActiveQueuedViewportSyncDoesNotTouchDisposedAttachedConsumer()
        => RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 48, Content = control };
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var metricsField = typeof(MapControl).GetField("_synchronizedViewportMetrics", flags)!;
            var ticketField = typeof(MapControl).GetField("_viewportSyncTicket", flags)!;
            var pendingField = typeof(MapControl).GetField("_viewportSyncPending", flags)!;
            try
            {
                window.Show(); Layout(window, 64, 48); using (Capture(window)) { }
                control.UpdatePresentationViewportForTesting(new SizeD(63, 47), 1.75);
                using (var target = new RenderTargetBitmap(new PixelSize(64, 48)))
                using (var drawing = target.CreateDrawingContext()) control.Render(drawing);
                var ticket = ticketField.GetValue(control);
                Assert.Equal(true, pendingField.GetValue(control));
                await control.DisposeAsync();
                Assert.Same(control, window.Content);
                Assert.Same(window, TopLevel.GetTopLevel(control));
                Assert.Equal(ticket, ticketField.GetValue(control));
                var metrics = metricsField.GetValue(control);
                var requests = control.InvalidateRequestCount;
                global::Avalonia.Threading.Dispatcher.UIThread.RunJobs(global::Avalonia.Threading.DispatcherPriority.Background);
                Assert.Equal(metrics, metricsField.GetValue(control));
                Assert.Equal(requests, control.InvalidateRequestCount);
                Assert.Equal(false, pendingField.GetValue(control));
            }
            finally { window.Close(); await control.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public async Task L2_2_AttachLayoutAndDetachAreObservedOnProductControl()
    {
        await RunOnUiThread(async () =>
        {
        var control = new MapControl();
        var window = new Window { Width = 64, Height = 48, Content = control };

        try
        {
            window.Show();
            Layout(window, 64, 48);

            Assert.True(control.IsAttachedToVisualTree());
            Assert.Equal(new ViewportMetrics(new SizeD(64, 48), 1), control.SynchronizedViewportMetricsForTesting);
            Assert.Equal(64, control.Bounds.Width);
            Assert.Equal(48, control.Bounds.Height);

            using (Capture(window))
            {
            }

            window.Close();
            Assert.False(control.IsAttachedToVisualTree());
        }
        finally
        {
            window.Close();
            await control.DisposeAsync();
        }
        });
    }

    private static void Layout(Window window, double width, double height)
    {
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
    }

    private static Bitmap Capture(TopLevel topLevel)
    {
        var frame = HeadlessWindowExtensions.CaptureRenderedFrame(topLevel);
        Assert.NotNull(frame);
        return frame!;
    }

    internal static async Task RunOnUiThread(Func<Task> callback)
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(
            typeof(TestApplication).Assembly);
        Func<Task<bool>> operation = async () =>
        {
            await callback();
            return true;
        };
        await session.Dispatch<bool>(operation, CancellationToken.None);
    }

    internal static void RunOnHeadlessUi(Action callback)
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(
            typeof(TestApplication).Assembly);
        session.Dispatch(callback, CancellationToken.None).GetAwaiter().GetResult();
    }

    internal sealed class TestApplication : Application
    {
        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<TestApplication>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions
                {
                    UseHeadlessDrawing = false,
                });
    }
}
