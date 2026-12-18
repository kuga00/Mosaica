using Avalonia;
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
                for (var attempt = 0; attempt < 10 && control.Controller.Viewport.Metrics
                    != new ViewportMetrics(new SizeD(64, 48), 1); attempt++)
                {
                    global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    using (Capture(window)) { }
                }
                Assert.Equal(new ViewportMetrics(new SizeD(64, 48), 1), control.Controller.Viewport.Metrics);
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
                Assert.Equal(new ViewportMetrics(new SizeD(80, 60), 1.5), control.Controller.Viewport.Metrics);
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
                    if (observeUpdates) callbackUpdates.Add(control.Controller.Viewport.Metrics);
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
                        Assert.Equal(new ViewportMetrics(new SizeD(62, 46), 1.25), control.Controller.Viewport.Metrics);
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
                Assert.Equal(new ViewportMetrics(new SizeD(80, 60), 1.5), control.Controller.Viewport.Metrics);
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
    public Task L2_1_ProgrammaticPropertyChangeInvalidatesAndRenders() =>
        RunOnUiThread(async () =>
    {
        var control = new MapControl();
        var window = new Window { Width = 64, Height = 64, Content = control };

        try
        {
            window.Show();
            Layout(window, 64, 64);
            using (Capture(window))
            {
            }

            // L2-1 exercises the legacy presentation path. Unclaimed camera
            // properties are tentative until a presentation owner is chosen.
            control.SetCamera(control.Center, control.Zoom);
            Assert.Equal(MapPresentationMode.Legacy, control.PresentationModeForTesting);

            var beforeRender = control.RenderPassCountForTesting;
            var beforeInvalidation = control.InvalidateRequestCount;

            // L2-1 is deliberately programmatic only: no pointer or wheel
            // input is involved in this acceptance test.
            control.Center = new LngLat(12, 8);

            Assert.True(control.InvalidateRequestCount > beforeInvalidation);
            using (Capture(window))
            {
            }

            Assert.True(control.RenderPassCountForTesting > beforeRender);
        }
        finally
        {
            window.Close();
            await control.DisposeAsync();
        }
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

            Assert.True(control.Controller.IsAttached);
            Assert.Equal(64, control.Bounds.Width);
            Assert.Equal(48, control.Bounds.Height);

            using (Capture(window))
            {
            }

            window.Close();
            Assert.False(control.Controller.IsAttached);
        }
        finally
        {
            window.Close();
            await control.DisposeAsync();
        }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task L3_1_MapControlDrawsExpectedPixelThroughRealSkiaPath()
    {
        await RunOnUiThread(async () =>
        {
        var fetchGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new InMemoryTileSource(MapLineTile(), fetchGate.Task);
        var control = CreateMapControl(source);
        var window = new Window { Width = 64, Height = 64, Content = control };
        var observations = new List<(bool AfterBeginFrame, float ScaleX, float ScaleY, SKRectI Clip)>();
        var previousCanvasMatrixObserver = FrameDrawOperation.CanvasMatrixForTesting;

        try
        {
            window.Show();
            Layout(window, 64, 64);
            var beforeReadyInvalidations = control.InvalidateRequestCount;
            fetchGate.TrySetResult(true);
            await WaitForReadyAsync(control);
            await WaitForInvalidationAsync(control, beforeReadyInvalidations);

            FrameDrawOperation.CanvasMatrixForTesting = (matrix, clip, afterBeginFrame) =>
                observations.Add((afterBeginFrame, matrix.ScaleX, matrix.ScaleY, clip));
            control.InvalidateVisual();
            using var frame = Capture(window);
            using var bitmap = Decode(frame);

            var entries = observations
                .Where(static observation => !observation.AfterBeginFrame)
                .ToArray();
            var composedMatrices = observations
                .Where(static observation => observation.AfterBeginFrame)
                .ToArray();
            Assert.NotEmpty(entries);
            Assert.NotEmpty(composedMatrices);
            Assert.All(entries, static observation =>
            {
                Assert.Equal(1, observation.ScaleX, precision: 5);
                Assert.Equal(1, observation.ScaleY, precision: 5);
            });
            Assert.All(composedMatrices, static observation =>
            {
                Assert.Equal(1, observation.ScaleX, precision: 5);
                Assert.Equal(1, observation.ScaleY, precision: 5);
            });

            // The z=0 tile line is horizontal at tile y=256, so it crosses
            // the logical/device center of this 64x64 1x viewport.
            var center = bitmap.GetPixel(32, 32);
            Assert.True(
                center.Alpha > 0 && center.Red > center.Green + 50 && center.Red > center.Blue + 50,
                $"expected a red map pixel at (32,32), got {center}");
        }
        finally
        {
            FrameDrawOperation.CanvasMatrixForTesting = previousCanvasMatrixObserver;
            window.Close();
            await control.DisposeAsync();
        }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task L3_2_LiveTwoXBorrowedCanvasDoesNotDoubleScale()
    {
        await RunOnUiThread(async () =>
        {
        var fetchGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new InMemoryTileSource(MapLineTile(), fetchGate.Task);
        var control = CreateMapControl(source);
        var window = new Window { Width = 64, Height = 64, Content = control };
        var observations = new List<(bool AfterBeginFrame, float ScaleX, float ScaleY, SKRectI Clip)>();
        var previousCanvasMatrixObserver = FrameDrawOperation.CanvasMatrixForTesting;

        try
        {
            window.Show();
            window.SetRenderScaling(2);
            Layout(window, 64, 64);
            var beforeReadyInvalidations = control.InvalidateRequestCount;
            fetchGate.TrySetResult(true);
            await WaitForReadyAsync(control);
            await WaitForInvalidationAsync(control, beforeReadyInvalidations);

            FrameDrawOperation.CanvasMatrixForTesting = (matrix, clip, afterBeginFrame) =>
                observations.Add((afterBeginFrame, matrix.ScaleX, matrix.ScaleY, clip));
            control.InvalidateVisual();

            using var frame = Capture(window);
            using var bitmap = Decode(frame);

            Assert.Equal(2, window.RenderScaling);
            Assert.Equal(new PixelSize(128, 128), frame.PixelSize);

            var entries = observations
                .Where(static observation => !observation.AfterBeginFrame)
                .ToArray();
            var composedMatrices = observations
                .Where(static observation => observation.AfterBeginFrame)
                .ToArray();
            Assert.NotEmpty(entries);
            Assert.NotEmpty(composedMatrices);
            var entry = entries[^1];
            var composed = composedMatrices[^1];
            Assert.All(entries, static observation =>
            {
                Assert.Equal(2, observation.ScaleX, precision: 5);
                Assert.Equal(2, observation.ScaleY, precision: 5);
            });
            Assert.All(composedMatrices, static observation =>
            {
                Assert.Equal(2, observation.ScaleX, precision: 5);
                Assert.Equal(2, observation.ScaleY, precision: 5);
            });
            Assert.Equal(2, entry.ScaleX, precision: 5);
            Assert.Equal(2, entry.ScaleY, precision: 5);
            Assert.Equal(2, composed.ScaleX, precision: 5);
            Assert.Equal(2, composed.ScaleY, precision: 5);

            var expected = bitmap.GetPixel(64, 64);
            Assert.True(
                expected.Alpha > 0
                && expected.Red > expected.Green + 50
                && expected.Red > expected.Blue + 50,
                $"expected the known red map geometry at physical (64,64), got {expected}; "
                + $"raw RenderScaling={window.RenderScaling}, entryScale={entry.ScaleX}, "
                + $"composedScale={composed.ScaleX}");

            var fourXBoundary = bitmap.GetPixel(127, 127);
            Assert.False(
                fourXBoundary.Alpha > 0
                && fourXBoundary.Red > fourXBoundary.Green + 50
                && fourXBoundary.Red > fourXBoundary.Blue + 50,
                $"known geometry was painted at the 4x boundary pixel (127,127): {fourXBoundary}");
        }
        finally
        {
            FrameDrawOperation.CanvasMatrixForTesting = previousCanvasMatrixObserver;
            window.Close();
            await control.DisposeAsync();
        }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task L3_2_LiveTwoXOffsetDoesNotDoubleScale()
    {
        await RunOnUiThread(async () =>
        {
        var fetchGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new InMemoryTileSource(MapLineTile(), fetchGate.Task);
        var control = CreateMapControl(source);
        control.Width = 64;
        control.Height = 64;
        var host = new Canvas { Width = 100, Height = 100 };
        Canvas.SetLeft(control, 10);
        Canvas.SetTop(control, 12);
        host.Children.Add(control);
        var window = new Window { Width = 100, Height = 100, Content = host };
        var observations = new List<(bool AfterBeginFrame, SKMatrix Matrix, SKRectI Clip)>();
        var previousCanvasMatrixObserver = FrameDrawOperation.CanvasMatrixForTesting;

        try
        {
            window.Show();
            window.SetRenderScaling(2);
            Layout(window, 100, 100);
            var beforeReadyInvalidations = control.InvalidateRequestCount;
            fetchGate.TrySetResult(true);
            await WaitForReadyAsync(control);
            await WaitForInvalidationAsync(control, beforeReadyInvalidations);

            FrameDrawOperation.CanvasMatrixForTesting = (matrix, clip, afterBeginFrame) =>
                observations.Add((afterBeginFrame, matrix, clip));
            control.InvalidateVisual();

            using var frame = Capture(window);
            using var bitmap = Decode(frame);

            Assert.Equal(2, window.RenderScaling);
            Assert.Equal(new PixelSize(200, 200), frame.PixelSize);

            var entries = observations.Where(static observation => !observation.AfterBeginFrame).ToArray();
            var composedMatrices = observations.Where(static observation => observation.AfterBeginFrame).ToArray();
            Assert.NotEmpty(entries);
            Assert.NotEmpty(composedMatrices);

            Assert.All(entries, static observation =>
            {
                Assert.Equal(2, observation.Matrix.ScaleX, precision: 5);
                Assert.Equal(2, observation.Matrix.ScaleY, precision: 5);
                Assert.Equal(0, observation.Matrix.SkewX, precision: 5);
                Assert.Equal(0, observation.Matrix.SkewY, precision: 5);
                Assert.Equal(20, observation.Matrix.TransX, precision: 5);
                Assert.Equal(24, observation.Matrix.TransY, precision: 5);
                Assert.Equal(0, observation.Matrix.Persp0, precision: 5);
                Assert.Equal(0, observation.Matrix.Persp1, precision: 5);
                Assert.Equal(1, observation.Matrix.Persp2, precision: 5);
                Assert.Equal(19, observation.Clip.Left);
                Assert.Equal(23, observation.Clip.Top);
                Assert.Equal(149, observation.Clip.Right);
                Assert.Equal(153, observation.Clip.Bottom);
            });

            Assert.All(composedMatrices, static observation =>
            {
                Assert.Equal(2, observation.Matrix.ScaleX, precision: 5);
                Assert.Equal(2, observation.Matrix.ScaleY, precision: 5);
                Assert.Equal(20, observation.Matrix.TransX, precision: 5);
                Assert.Equal(24, observation.Matrix.TransY, precision: 5);
                Assert.Equal(20, observation.Clip.Left);
                Assert.Equal(24, observation.Clip.Top);
                Assert.Equal(148, observation.Clip.Right);
                Assert.Equal(152, observation.Clip.Bottom);
            });

            var entry = entries[^1];
            var composed = composedMatrices[^1];
            var expected = bitmap.GetPixel(84, 88);
            var fourXBoundary = bitmap.GetPixel(168, 176);
            Assert.True(
                expected.Alpha > 0
                && expected.Red > expected.Green + 50
                && expected.Red > expected.Blue + 50,
                $"expected the known red map geometry at physical (84,88), raw entry="
                + $"{FormatMatrixObservation(entry.Matrix, entry.Clip)}, "
                + $"composed={FormatMatrixObservation(composed.Matrix, composed.Clip)}, got {expected}");
            Assert.False(
                fourXBoundary.Alpha > 0
                && fourXBoundary.Red > fourXBoundary.Green + 50
                && fourXBoundary.Red > fourXBoundary.Blue + 50,
                $"known geometry was painted at the 4x offset boundary pixel (168,176): {fourXBoundary}");
        }
        finally
        {
            FrameDrawOperation.CanvasMatrixForTesting = previousCanvasMatrixObserver;
            window.Close();
            await control.DisposeAsync();
        }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task L3_3_BorrowedCanvasRemainsUsableForFollowingSiblingDraw()
    {
        await RunOnUiThread(async () =>
        {
        var source = new InMemoryTileSource(MapLineTile());
        var map = CreateMapControl(source);
        var marker = new MarkerControl();
        var root = new Panel
        {
            Children =
            {
                map,
                marker,
            },
        };
        var window = new Window { Width = 64, Height = 64, Content = root };

        try
        {
            window.Show();
            Layout(window, 64, 64);
            await WaitForReadyAsync(map);

            using var frame = Capture(window);
            using var bitmap = Decode(frame);

            // The marker is rendered by the sibling after MapControl. Seeing
            // both pixels proves the borrowed canvas remained usable after
            // FrameDrawOperation returned it to Avalonia.
            var markerPixel = bitmap.GetPixel(2, 2);
            Assert.True(
                markerPixel.Alpha > 0
                && markerPixel.Blue > markerPixel.Red + 50
                && markerPixel.Blue > markerPixel.Green + 50,
                $"expected a blue post-map marker at (2,2), got {markerPixel}");

            var mapPixel = bitmap.GetPixel(32, 32);
            Assert.True(
                mapPixel.Alpha > 0 && mapPixel.Red > mapPixel.Green + 50 && mapPixel.Red > mapPixel.Blue + 50,
                $"expected a red map pixel at (32,32), got {mapPixel}");
        }
        finally
        {
            window.Close();
            await map.DisposeAsync();
        }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task L3_4_NullStyleAndSourceRenderBackgroundOnly()
    {
        await RunOnUiThread(async () =>
        {
        var source = new InMemoryTileSource(MapLineTile());
        var control = CreateMapControl(source);
        var window = new Window { Width = 64, Height = 64, Content = control };

        try
        {
            window.Show();
            Layout(window, 64, 64);
            await WaitForReadyAsync(control);

            using (Capture(window))
            {
            }

            control.Style = null;
            control.Source = null;

            Assert.Null(control.Controller.TryCreateFramePlan());
            using var frame = Capture(window);
            using var bitmap = Decode(frame);
            var center = bitmap.GetPixel(32, 32);

            Assert.False(
                center.Alpha > 0 && center.Red > center.Green + 50 && center.Red > center.Blue + 50,
                $"null style/source unexpectedly left a red map pixel at (32,32): {center}");
        }
        finally
        {
            window.Close();
            await control.DisposeAsync();
        }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task L3_5_ZeroSizedMapControlIsAFrameNoOp()
    {
        await RunOnUiThread(async () =>
        {
        var control = new MapControl
        {
            Width = 0,
            Height = 0,
            Source = new InMemoryTileSource(MapLineTile()),
            Style = CreateLineStyle(),
        };
        var window = new Window { Width = 1, Height = 1, Content = control };

        try
        {
            window.Show();
            Layout(window, 1, 1);

            Assert.Equal(0, control.Bounds.Width);
            Assert.Equal(0, control.Bounds.Height);
            Assert.Equal(0, control.Viewport.Metrics.LogicalSize.Width);
            Assert.Equal(0, control.Viewport.Metrics.LogicalSize.Height);

            control.InvalidateVisual();
            using var frame = Capture(window);
            Assert.Equal(new PixelSize(1, 1), frame.PixelSize);
        }
        finally
        {
            window.Close();
            await control.DisposeAsync();
        }
        });
    }

    private static MapControl CreateMapControl(IMvtTileSource source) => new()
    {
        Source = source,
        Style = CreateLineStyle(),
    };

    private static CompiledStyle CreateLineStyle() => StyleCompiler.Compile(
        """
        {
          "version": 8,
          "sources": {
            "source": { "type": "vector", "tiles": ["https://example.com/{z}/{x}/{y}.pbf"] }
          },
          "layers": [
            {
              "id": "roads",
              "type": "line",
              "source": "source",
              "source-layer": "roads",
              "paint": { "line-color": "#ff0000", "line-width": 12 }
            }
          ]
        }
        """);

    private static byte[] MapLineTile() => MvtTile(
        "roads",
        512,
        MvtFeature(
            2,
            [MoveTo(1), ZigZag(0), ZigZag(256), LineTo(1), ZigZag(512), ZigZag(0)]));

    private static void Layout(Window window, double width, double height)
    {
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
    }

    private static async Task WaitForReadyAsync(MapControl control)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var handle = control.Controller.CurrentHandle;
            var placements = control.Placements;
            if (handle is not null && placements.Count > 0)
            {
                var outcome = await handle.WaitForOutcomeAsync(placements[0].Tile)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind);
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("MapControl did not submit a tile snapshot.");
    }

    private static async Task WaitForInvalidationAsync(MapControl control, int previousCount)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (control.InvalidateRequestCount > previousCount)
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.True(
            control.InvalidateRequestCount > previousCount,
            "a Ready tile must trigger a product MapControl invalidation");
    }

    private static Bitmap Capture(TopLevel topLevel)
    {
        var frame = HeadlessWindowExtensions.CaptureRenderedFrame(topLevel);
        Assert.NotNull(frame);
        return frame!;
    }

    private static SKBitmap Decode(Bitmap frame)
    {
        using var stream = new MemoryStream();
        frame.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        var bitmap = SKBitmap.Decode(stream);
        Assert.NotNull(bitmap);
        return bitmap!;
    }

    private static string FormatMatrixObservation(SKMatrix matrix, SKRectI clip) =>
        $"matrix=scale({matrix.ScaleX},{matrix.ScaleY}),"
        + $"skew({matrix.SkewX},{matrix.SkewY}),"
        + $"trans({matrix.TransX},{matrix.TransY}),"
        + $"persp({matrix.Persp0},{matrix.Persp1},{matrix.Persp2}),clip={clip}";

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

    private sealed class MarkerControl : global::Avalonia.Controls.Control
    {
        public override void Render(DrawingContext context)
        {
            base.Render(context);
            context.FillRectangle(Brushes.Blue, new Rect(1, 1, 3, 3));
        }
    }

    private sealed class InMemoryTileSource : IMvtTileSource
    {
        private readonly byte[] _payload;
        private readonly Task? _fetchGate;

        public InMemoryTileSource(byte[] payload, Task? fetchGate = null)
        {
            _payload = payload;
            _fetchGate = fetchGate;
            Descriptor = new MvtTileSourceDescriptor(
                "source",
                new TilePyramidSpec(0, 0, wrapX: false));
        }

        public MvtTileSourceDescriptor Descriptor { get; }

        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            if (_fetchGate is not null)
            {
                await _fetchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return MvtFetchResult.FromData(tile, _payload);
        }
    }

    private static byte[] MvtTile(string layerName, uint extent, params byte[][] features)
    {
        var layer = new List<byte>();
        Tag(layer, 1, 2);
        Bytes(layer, System.Text.Encoding.UTF8.GetBytes(layerName));
        foreach (var feature in features)
        {
            Tag(layer, 2, 2);
            Bytes(layer, feature);
        }

        Tag(layer, 5, 0);
        Varint(layer, extent);
        Tag(layer, 15, 0);
        Varint(layer, 2);

        var tile = new List<byte>();
        Tag(tile, 3, 2);
        Bytes(tile, layer.ToArray());
        return tile.ToArray();
    }

    private static byte[] MvtFeature(uint geometryType, uint[] geometry)
    {
        var feature = new List<byte>();
        Tag(feature, 3, 0);
        Varint(feature, geometryType);
        Tag(feature, 4, 2);
        var packed = new List<byte>();
        foreach (var value in geometry)
        {
            Varint(packed, value);
        }

        Bytes(feature, packed.ToArray());
        return feature.ToArray();
    }

    private static uint MoveTo(uint count) => (count << 3) | 1;
    private static uint LineTo(uint count) => (count << 3) | 2;
    private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

    private static void Tag(List<byte> output, int field, int wireType) =>
        Varint(output, (uint)((field << 3) | wireType));

    private static void Bytes(List<byte> output, byte[] value)
    {
        Varint(output, (uint)value.Length);
        output.AddRange(value);
    }

    private static void Varint(List<byte> output, uint value)
    {
        while (value >= 0x80)
        {
            output.Add((byte)(value | 0x80));
            value >>= 7;
        }

        output.Add((byte)value);
    }
}
