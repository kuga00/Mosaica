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
    // The original C reproduction used commit 544481e.
    // Keep its real drag/release, but now assert one selected pair on either side.
    [Trait("Category", "E2E")]
    [Fact]
    public Task F1Composition_ReleasedPreviewRemainsUntilReplacementMessageApplies() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var setup = CreateTwoSourcePixelContent(tile: PixelLineTileAtY(432));
            MapModel? model = null;
            var candidates = new List<PresentationMessage>();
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
                using (var capture = window.CaptureRenderedFrame()) { }
                var handler = control.CompositionHandlerForTesting!;
                var old = control.CompositionPacketForTesting!;
                Assert.NotNull(old);
                void CheckOnePair(PresentationPacket packet)
                {
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    using (var lease = feature.Lease()) Assert.True(handler.Render(lease.SkCanvas));
                    using var actual = feature.Snapshot();
                    Assert.True(ContainsColor(actual, IsRed));
                    using var expected = SKSurface.Create(new SKImageInfo(320, 320))!;
                    expected.Canvas.Clear(InjectedSkiaFeature.Sentinel);
                    using var imageLease = packet.Images.TryAcquire()!;
                    Assert.NotNull(imageLease);
                    Assert.Null(imageLease.Value.Scene);
                    expected.Canvas.DrawImage(imageLease.Value.Geometry, packet.Source.ToSkia(), packet.Destination.ToSkia());
                    if (packet.ShowLabels && imageLease.Value.Labels is { } labels)
                        expected.Canvas.DrawImage(labels, packet.Source.ToSkia(), packet.Destination.ToSkia());
                    Assert.True(packet.Overlay is null || packet.Overlay.Overlays.Count == 0);
                    using var expectedImage = expected.Snapshot();
                    using var expectedPixels = SKBitmap.FromImage(expectedImage);
                    Assert.Equal(expectedPixels.Pixels, actual.Pixels);
                }
                CheckOnePair(old);
                var oldIdentity = control.AdapterFrameIdentityForTesting;
                control.PresentationMessageSinkForTesting = candidates.Add;
                setup.Sources[1].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true } identity
                        && identity != oldIdentity && candidates.Any(message => message.Packet is not null);
                });
                CheckOnePair(old); // new candidate admitted, but message not applied
                foreach (var message in candidates) handler.Apply(message);
                var latest = candidates.Last(message => message.Packet is not null).Packet!;
                CheckOnePair(latest);
                Assert.False(handler.Apply(new PresentationMessage(old.Stamp, old)));
                CheckOnePair(latest); // a delayed old input cannot restore the old pair
            }
            finally
            {
                control.PresentationMessageSinkForTesting = null;
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
}
