using System.Reflection;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task TouchMovesRetainedRasterWithMarker(bool pinch, bool baked) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(background: "#00ff00");
            var marker = new MapMarker("touch-marker", new LngLat(-10, 0), InertiaWheelBlue, 18);
            f.Model.AddOverlay(marker);
            await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1
                && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true });
            var initial = f.Control.CompositionPacketForTesting!;
            Assert.NotNull(initial.Overlay);
            using var original = DrawComposition(f);
            Assert.True(BluePixels(original).Count > 0);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;

            var a = TouchFinger(1);
            var b = TouchFinger(2);
            TouchPress(f, a, 110);
            if (pinch)
            {
                TouchPress(f, b, 210);
                TouchMove(f, b, 260);
            }
            else
                TouchMove(f, a, 150);
            f.Clock.Step(16);

            var display = ControlField("_touchDisplay").GetValue(f.Control)!;
            var rasterField = display.GetType().GetField("Raster", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var raster = Assert.IsType<PresentationPacket>(rasterField.GetValue(display));
            if (baked)
            {
                using var preview = PanPreviewImage.CreateForTesting(SKImage.FromBitmap(original), initial.Viewport);
                var images = PresentationImages.TryCreate(preview)!;
                var bakedRaster = raster with
                {
                    Images = new(images), Source = new(0, 0, 320, 320), Destination = new(0, 0, 320, 320),
                    Overlay = null, OverlayPlan = null
                };
                rasterField.SetValue(display, bakedRaster);
                raster.Images.Close();
                raster = bakedRaster;
            }

            var target = MapInputInteraction.SnapshotViewport(f.Model.Snapshot);
            var shown = f.RenderWithoutDrawing();
            Assert.True(shown.VisualOnly);
            Assert.Equal(target, shown.Viewport);
            var scale = pinch ? 1.5 : 1;
            var midpointX = pinch ? 185 : 200;
            var actualScaleX = shown.Destination.Width / shown.Source.Width;
            var actualScaleY = shown.Destination.Height / shown.Source.Height;
            AssertPlacement(
                new(midpointX + (raster.Destination.X - 160) * scale,
                    160 + (raster.Destination.Y - 160) * scale,
                    raster.Destination.Width * scale, raster.Destination.Height * scale),
                new(shown.Destination.X + (raster.Source.X - shown.Source.X) * actualScaleX,
                    shown.Destination.Y + (raster.Source.Y - shown.Source.Y) * actualScaleY,
                    raster.Source.Width * actualScaleX, raster.Source.Height * actualScaleY));
            using var oldImages = raster.Images.TryAcquire();
            using var shownImages = shown.Images.TryAcquire();
            Assert.Same(oldImages!.Value.Geometry, shownImages!.Value.Geometry);
            if (baked)
            {
                Assert.Null(shown.Overlay);
                Assert.Null(shown.OverlayPlan);
            }
            else Assert.Same(f.Model.Snapshot, shown.Overlay);

            using var rendered = DrawComposition(f);
            var pixels = BluePixels(rendered);
            Assert.True(pixels.Count > 0);
            var expected = new ScreenProjector(target).Project(new RenderInputPoint.World(WebMercator.Project(marker.Position)));
            Assert.InRange(pixels.X + 0.5, expected.X - 1, expected.X + 1);
            Assert.InRange(pixels.Y + 0.5, expected.Y - 1, expected.Y + 1);
        });
}
