using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("paused")]
    [InlineData("inertia")]
    [InlineData("natural-end")]
    public Task MarkerDragContinuationMovesMapAndOneMarkerTogether(string release) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var content = CreatePixelContent("marker-continuation", "#ff0000", "credit",
                PixelLineTileAtY(64), background: "#00ff00").Content;
            await using var f = await InertiaFixture.Create(content: content);
            f.Model.AddOverlay(ContinuationMarker(-8));
            await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1
                && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true });
            using var initial = DrawComposition(f);
            var marker = BluePixels(initial);
            Assert.True(marker.Count > 0);
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;

            f.MoveTwice(8);
            Assert.True(f.Render());
            if (release == "paused")
            {
                f.Clock.Advance(100);
                f.Window.MouseUp(new Point(176, 160), MouseButton.Left);
                Assert.False(f.Control.IsPanningForTesting);
            }
            else
            {
                f.ReleaseAfterMoves(8);
                f.Clock.Step(40);
                Assert.True(f.Render());
                if (release == "natural-end")
                {
                    f.Clock.Step(5_000);
                    Assert.False(f.Control.IsPanningForTesting);
                }
            }

            if (release != "inertia")
                await Eventually(() => f.Render() && f.Adapter.SnapshotForTesting?.Camera == f.Model.Snapshot.Camera
                    && f.Control.Center == f.Model.Snapshot.Camera.Center);
            var before = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
            using var beforePixels = DrawComposition(f);
            var beforeMarker = BluePixels(beforePixels);
            Assert.InRange(beforeMarker.Count, marker.Count * 0.98, marker.Count * 1.02);

            f.Window.MouseDown(new Point(110, 160), MouseButton.Left);
            f.Clock.Advance(20);
            f.Window.MouseMove(new Point(134, 172));
            Assert.True(f.Render());
            var after = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
            var worldPoint = new RenderInputPoint.World(WebMercator.Project(default));
            var beforeMap = new ScreenProjector(before.Viewport).Project(worldPoint);
            var afterMap = new ScreenProjector(after.Viewport).Project(worldPoint);
            Assert.Equal(beforeMap.X + 24, afterMap.X, 5);
            Assert.Equal(beforeMap.Y + 12, afterMap.Y, 5);
            using var afterPixels = DrawComposition(f);
            Assert.Equal(RedRowCenterAtX(beforePixels, 140) + 12, RedRowCenterAtX(afterPixels, 164));
            var afterMarker = BluePixels(afterPixels);
            Assert.InRange(afterMarker.Count, marker.Count * 0.98, marker.Count * 1.02);
            Assert.Equal(beforeMarker.X + 24, afterMarker.X, 1);
            Assert.Equal(beforeMarker.Y + 12, afterMarker.Y, 1);
            var location = Assert.IsType<MapMarker>(Assert.Single(f.Model.Snapshot.Overlays));
            var projected = new ScreenProjector(after.Viewport).Project(
                new RenderInputPoint.World(WebMercator.Project(location.Position)));
            Assert.InRange(afterMarker.X + 0.5, projected.X - 1, projected.X + 1);
            Assert.InRange(afterMarker.Y + 0.5, projected.Y - 1, projected.Y + 1);
            f.Window.MouseUp(new Point(134, 172), MouseButton.Left);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("add")]
    [InlineData("move")]
    [InlineData("remove")]
    public Task MarkerDragContinuationKeepsRasterWhenMarkersChange(string change) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create(background: "#00ff00");
            if (change != "add")
            {
                f.Model.AddOverlay(ContinuationMarker(-8));
                await Eventually(() => f.Render() && f.Control.AdapterAcceptedSnapshotForTesting?.Overlays.Count == 1);
            }
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            f.MoveTwice(8);
            Assert.True(f.Render());
            var preview = Assert.IsType<PanPreviewImage>(f.Control.PanPreviewImageForTesting);
            using (var first = DrawComposition(f)) Assert.Equal(change != "add", BluePixels(first).Count > 0);

            switch (change)
            {
                case "add": f.Model.AddOverlay(ContinuationMarker(8)); break;
                case "move": f.Model.UpdateOverlay(ContinuationMarker(8)); break;
                case "remove": f.Model.RemoveOverlay("drag-marker"); break;
            }
            await Eventually(() => ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot));

            Assert.Same(preview, f.Control.PanPreviewImageForTesting);
            Assert.True(f.Render());
            using var updated = DrawComposition(f);
            var marker = BluePixels(updated);
            if (change == "remove") Assert.Equal(0, marker.Count);
            else
            {
                Assert.True(marker.Count > 0);
                var target = f.Control.CompositionPacketForTesting!.Viewport;
                var projected = new ScreenProjector(target).Project(
                    new RenderInputPoint.World(WebMercator.Project(new LngLat(8, 0))));
                Assert.InRange(marker.X + 0.5, projected.X - 1, projected.X + 1);
                Assert.InRange(marker.Y + 0.5, projected.Y - 1, projected.Y + 1);
            }
            f.Window.MouseUp(new Point(176, 160), MouseButton.Left);
        });

    private static MapMarker ContinuationMarker(double longitude) =>
        new("drag-marker", new LngLat(longitude, 0), InertiaWheelBlue, 18);
}
