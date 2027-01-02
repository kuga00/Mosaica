using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Theory]
    [InlineData("#f0e0c0", 240, 224, 192, 240, 224, 192)]
    [InlineData("#ff000080", 0, 0, 255, 128, 0, 127)]
    [InlineData(null, 0, 0, 255, 0, 0, 255)]
    public Task BackgroundFillDuringDrag(string? color, byte edgeR, byte edgeG, byte edgeB,
        byte mapR, byte mapG, byte mapB) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var control = new MapControl { DirectAdapterFramesForTesting = true };
            using var releaseFrame = new ManualResetEventSlim();
            var window = new Window { Width = 320, Height = 320, Content = control, Background = Brushes.Blue };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                await using var model = new MapModel(adapter, new MapCamera(default, 3), new MapViewport(320, 320, 1));
                model.SetContent(color is null
                    ? CreatePixelContent("no-background", "#00000000", "test").Content
                    : CreateBackgroundFillContent(color));
                await model.StartAsync();
                await WaitForBackgroundFillFrame(window, control, adapter);

                var mapPixel = new SKColor(mapR, mapG, mapB);
                Assert.Equal(mapPixel, BackgroundFillPixel(window, 160, 160));
                using (var ready = control.AdapterFrameLifetimeForTesting!.TryAcquirePresentationReference()!)
                    _ = ready.GetBufferedImage();
                // Keep the retained image in place until both pixels have been sampled.
                adapter.BeforeRequestedFrameForTesting = _ =>
                {
                    if (!releaseFrame.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                };
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 180));
                Assert.True(control.IsPanningForTesting);
                var preview = Assert.IsType<PanPreviewImage>(control.PanPreviewImageForTesting);
                var bounds = PanPreviewDrawOperation.ImageRect(preview,
                    control.PanPreviewOffsetForTesting!.Value, control.Bounds.Size);
                // Move the top of the retained image to y=100 regardless of its raster margin.
                window.MouseMove(new Point(160, 180 + 100 - bounds.Top));
                var shifted = PanPreviewDrawOperation.ImageRect(preview,
                    control.PanPreviewOffsetForTesting!.Value, control.Bounds.Size);
                Assert.InRange(shifted.Top, 99, 101);
                using var frame = window.CaptureRenderedFrame();
                Assert.Same(preview, control.PanPreviewImageForTesting);
                using var bitmap = Decode(frame);
                Assert.Equal(mapPixel, bitmap.GetPixel(160, 250));
                Assert.Equal(new SKColor(edgeR, edgeG, edgeB), bitmap.GetPixel(160, 20));
            }
            finally
            {
                releaseFrame.Set();
                window.Close();
            }
        });

    [Fact]
    public Task BackgroundFillFollowsAcceptedStyleAndClearsWithContent() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            // Suppress the composited map so each pixel samples the control's fill.
            await using var control = new MapControl { PresentationMessageSinkForTesting = _ => { } };
            var window = new Window { Width = 320, Height = 320, Content = control, Background = Brushes.Blue };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                await using var model = new MapModel(adapter, new MapCamera(default, 3), new MapViewport(320, 320, 1));
                model.SetContent(CreateBackgroundFillContent("#f0e0c0"));
                await model.StartAsync();
                await WaitForBackgroundFillFrame(window, control, adapter);
                var first = control.AdapterFrameLifetimeForTesting;
                Assert.Equal(new SKColor(240, 224, 192), BackgroundFillPixel(window, 160, 160));

                model.SetContent(CreateBackgroundFillContent("#008000"));
                await WaitForBackgroundFillFrame(window, control, adapter, first);
                Assert.Equal(new SKColor(0, 128, 0), BackgroundFillPixel(window, 160, 160));

                model.SetContent(null);
                await Eventually(() => control.AdapterFrameLifetimeForTesting is null);
                Assert.Equal(SKColors.Blue, BackgroundFillPixel(window, 160, 160));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task BackgroundFillInvalidatesOnceForChangedColorOnly() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var control = new MapControl { DirectAdapterFramesForTesting = true };
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                await using var model = new MapModel(adapter, new MapCamera(default, 3), new MapViewport(320, 320, 1));
                model.SetContent(CreateBackgroundFillContent("#f0e0c0"));
                await model.StartAsync();
                await WaitForBackgroundFillFrame(window, control, adapter);

                async Task AssertAdoptionInvalidations(string color, int expected)
                {
                    var previous = control.AdapterFrameLifetimeForTesting;
                    var adopted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                    control.CustomSinkForTesting = operation =>
                    {
                        operation.Dispose();
                        if (ReferenceEquals(previous, control.AdapterFrameLifetimeForTesting)) return;
                        var before = control.InvalidateRequestCount;
                        Dispatcher.UIThread.Post(() => adopted.TrySetResult(control.InvalidateRequestCount - before),
                            DispatcherPriority.Background);
                    };
                    try
                    {
                        model.SetContent(CreateBackgroundFillContent(color));
                        await WaitForBackgroundFillFrame(window, control, adapter, previous);
                        Assert.Equal(expected, await adopted.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                    }
                    finally { control.CustomSinkForTesting = null; }
                }

                await AssertAdoptionInvalidations("#f0e0c0", 0);
                await AssertAdoptionInvalidations("#008000", 1);
            }
            finally { window.Close(); }
        });

    private static Task WaitForBackgroundFillFrame(Window window, MapControl control,
        AvaloniaMapPresentationAdapter adapter, AcceptedFrameLifetime? previous = null) =>
        Eventually(() =>
        {
            using var frame = window.CaptureRenderedFrame();
            return control.AdapterFrameLifetimeForTesting is { } lifetime
                && !ReferenceEquals(previous, lifetime)
                && control.AdapterFrameIdentityForTesting is { IsComplete: true } identity
                && adapter.IsFrameCurrent(identity);
        });

    private static SKColor BackgroundFillPixel(Window window, int x, int y)
    {
        using var frame = window.CaptureRenderedFrame();
        using var bitmap = Decode(frame);
        return bitmap.GetPixel(x, y);
    }

    internal static MapContent CreateBackgroundFillContent(string color)
    {
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(
            $$"""
            {"version":8,"sources":{},"layers":[
              {"id":"bg","type":"background","paint":{"background-color":"{{color}}" }
              }
            ]}
            """), new StyleBaseLocation("base"));
        AttributionDeclarationInput[] declarations =
            [new(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("test"))];
        return new MapContent([], MapStyleBinding.Create(context.Style, declarations),
            new StyleRuntimeBinding(context, new Resolver()), [], AttributionPolicy.RequireResolved);
    }
}
