using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.UI.Avalonia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    // Baseline C witness. This describes the pre-S2 path, not the desired replacement behavior.
    [Fact]
    public Task F1Baseline_QueuedReleasedPreviewIsRevokedBeforeReplacementExecutes() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var setup = CreateTwoSourcePixelContent(tile: PixelLineTileAtY(432));
            MapModel? model = null;
            var previews = new List<PanPreviewDrawOperation>();
            var candidates = new List<FrameDrawOperation>();
            var lookup = PanPreviewDrawOperation.FeatureLookupForTesting;
            try
            {
                window.Show();
                var adapter = control.CreatePresentationAdapterForTesting();
                var tilePixels = 512 * Math.Sqrt(2);
                var tileWorld = 2 * WebMercator.WorldExtentMeters / 4;
                var initialY = WebMercator.WorldExtentMeters - (1 + 670 / tilePixels) * tileWorld;
                model = new MapModel(adapter,
                    new MapCamera(WebMercator.Unproject(new WorldXY(0, initialY)), 2.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && ContainsColor(pixels, IsRed);
                });
                setup.Sources[1].HoldAllTiles();
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 180));
                window.MouseUp(new Point(160, 180), MouseButton.Left);
                await Eventually(() => setup.Sources[1].GatedFetches > 0);
                // An actual released-preview render creates mapping/source tokens.
                control.PanPreviewCustomSinkForTesting = previews.Add;
                using (var target = new RenderTargetBitmap(new PixelSize(320, 320)))
                using (var drawing = target.CreateDrawingContext()) control.Render(drawing);
                Assert.NotEmpty(previews);
                var queued = previews.Last();
                using (var feature = new InjectedSkiaFeature(320, 320, 1))
                {
                    PanPreviewDrawOperation.FeatureLookupForTesting = _ => feature;
                    queued.Render(null!);
                    using var pixels = feature.Snapshot();
                    Assert.True(ContainsColor(pixels, IsRed));
                }
                PanPreviewDrawOperation.FeatureLookupForTesting = lookup;
                // Submit another operation and leave this one genuinely unexecuted.
                using (var target = new RenderTargetBitmap(new PixelSize(320, 320)))
                using (var drawing = target.CreateDrawingContext()) control.Render(drawing);
                queued = previews.Last();
                Assert.NotNull(typeof(PanPreviewDrawOperation).GetField("_mapping",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(queued));
                var oldIdentity = control.AdapterFrameIdentityForTesting;
                control.CustomSinkForTesting = candidates.Add;
                setup.Sources[1].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true } identity
                        && identity != oldIdentity && candidates.Count > 0;
                });
                using (var feature = new InjectedSkiaFeature(320, 320, 1))
                {
                    PanPreviewDrawOperation.FeatureLookupForTesting = _ => feature;
                    queued.Render(null!);
                    using var pixels = feature.Snapshot();
                    Assert.All(pixels.Pixels, color => Assert.True(IsSentinel(color)));
                }
                using (var feature = new InjectedSkiaFeature(320, 320, 1))
                {
                    candidates.Last().RenderForTesting(feature);
                    using var pixels = feature.Snapshot();
                    Assert.True(ContainsColor(pixels, IsRed));
                }
            }
            finally
            {
                PanPreviewDrawOperation.FeatureLookupForTesting = lookup;
                control.PanPreviewCustomSinkForTesting = null;
                control.CustomSinkForTesting = null;
                foreach (var operation in previews) operation.Dispose();
                foreach (var operation in candidates) operation.Dispose();
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
}
