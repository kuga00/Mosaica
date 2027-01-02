using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Mosaica.Control;
using Mosaica.Core;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Collection("AvaloniaHeadless")]
    public sealed class ReleasePresentationTests
    {
        [Trait("Category", "E2E")]
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public Task PartialPreviewReleaseKeepsOneImageAtLatestPosition(bool renderLastMove, bool overlay) => Run(overlay, fixture =>
        {
            var control = fixture.Control;
            var beforeTemporaryCapture = control.BeforeTemporaryCaptureForTesting;
            var beforeProgressCapture = control.BeforeProgressCaptureForTesting;
            var beforePanBufferCapture = control.BeforePanBufferCaptureForTesting;
            var releaseCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void HoldCapture(AcceptedFrameLifetime _) => releaseCapture.Task.Wait(TimeSpan.FromSeconds(10));

            // Keep the partial preview visible until the release assertions are complete.
            control.BeforeTemporaryCaptureForTesting = HoldCapture;
            control.BeforeProgressCaptureForTesting = HoldCapture;
            control.BeforePanBufferCaptureForTesting = HoldCapture;
            try
            {
                fixture.Window.MouseDown(new Point(160, 160), MouseButton.Left);
                fixture.Window.MouseMove(new Point(190, 160));
                fixture.Render(); fixture.ApplyAll();
                var first = fixture.Control.CompositionPacketForTesting!;
                fixture.Window.MouseMove(new Point(690, 160));
                fixture.Render(); fixture.ApplyAll();
                Assert.True(fixture.Draw());
                fixture.Window.MouseMove(new Point(720, 160));
                if (renderLastMove) { fixture.Render(); fixture.ApplyAll(); }
                var latest = fixture.Control.CompositionPacketForTesting!;
                using var lease = latest.Images.TryAcquire();
                Assert.NotNull(lease);
                var boundary = fixture.Messages.Count;
                fixture.ReleaseAfterPause(new Point(720, 160));
                var message = fixture.Messages[boundary];
                Assert.NotNull(message.Packet);
                var released = message.Packet!;
                Assert.DoesNotContain(fixture.Messages.Skip(boundary), m => m.Packet is null);
                Assert.True(released.Stamp.Epoch > latest.Stamp.Epoch);
                Assert.True(released.Stamp.Revision > latest.Stamp.Revision);
                Assert.Same(latest.Images, released.Images);
                Assert.False(released.Images.IsClosed);
                var scale = latest.Destination.Width / latest.Source.Width;
                // Independent input displacement, not the release packet's transform.
                var resolution = 2 * WebMercator.WorldExtentMeters / (512 * Math.Pow(2, first.Position.Zoom));
                var expectedCenter = first.Position.Center with { X = first.Position.Center.X - (720 - 190) * resolution };
                var x = latest.Destination.X - latest.Source.X * scale + (latest.Position.Center.X - expectedCenter.X) / resolution;
                var y = latest.Destination.Y - latest.Source.Y * scale + (expectedCenter.Y - latest.Position.Center.Y) / resolution;
                var rect = new SKRect((float)x, (float)y,
                    (float)(x + lease.Value.Geometry.Width * scale), (float)(y + lease.Value.Geometry.Height * scale));
                Assert.True(rect.Left > 0 && rect.Left < 320); // partial, not full coverage
                Assert.InRange(Math.Abs(released.Destination.X - x), 0, 1e-6);
                Assert.InRange(Math.Abs(released.Position.Center.X - WebMercator.Project(fixture.Model.Snapshot.Camera.Center).X), 0, 1e-6);
                using var expected = SKSurface.Create(new SKImageInfo(320, 320))!;
                expected.Canvas.Clear(InjectedSkiaFeature.Sentinel);
                expected.Canvas.DrawImage(lease.Value.Geometry,
                    new SKRect(0, 0, lease.Value.Geometry.Width, lease.Value.Geometry.Height), rect);
                if (overlay)
                {
                    Assert.Same(fixture.Model.Snapshot.Overlays, released.Overlay?.Overlays);
                    var viewport = new ViewportSnapshot(
                        new CameraState(expectedCenter, first.Position.Zoom, 0, Insets.Zero), released.Viewport.Metrics);
                    var snapshot = fixture.Model.Snapshot;
                    Mosaica.Hosting.Skia.SkiaOverlayRenderer.RenderCompositionOverlay(expected.Canvas,
                        PresentationPacket.PrepareOverlay(snapshot, viewport)!, snapshot.Overlays, null, null);
                }
                else Assert.Null(released.Overlay);
                using var image = expected.Snapshot();
                using var pixels = SKBitmap.FromImage(image);
                Assert.Contains(pixels.Pixels, p => p == InjectedSkiaFeature.Sentinel);
                Assert.Contains(pixels.Pixels, p => p != InjectedSkiaFeature.Sentinel);
                if (overlay) Assert.Contains(pixels.Pixels, p => p.Green > p.Red && p.Green > p.Blue);
                Assert.True(fixture.Handler.Apply(message));
                fixture.Messages.Clear();
                for (var n = 0; n < 3; n++)
                {
                    Assert.True(fixture.Draw());
                    using var actual = fixture.LastPixels();
                    Assert.Equal(pixels.Pixels, actual.Pixels);
                }
                return Task.CompletedTask;
            }
            finally
            {
                releaseCapture.TrySetResult();
                control.BeforeTemporaryCaptureForTesting = beforeTemporaryCapture;
                control.BeforeProgressCaptureForTesting = beforeProgressCapture;
                control.BeforePanBufferCaptureForTesting = beforePanBufferCapture;
            }
        }, zoom: 3);

        [Trait("Category", "E2E")]
        [Theory]
        [InlineData(321, false)]
        [InlineData(320, false)]
        [InlineData(319.75, true)]
        public Task ReleaseUsesPositiveAreaPreviewIntersection(double left, bool accepted) => Run(false, fixture =>
        {
            Assert.True(fixture.Draw()); // the selected map has drawn over the whole viewport
            using var drawnBefore = fixture.LastPixels();
            var packet = fixture.Control.CompositionPacketForTesting!;
            using var lease = packet.Images.TryAcquire()!;
            var placed = packet with
            {
                Source = new(0, 0, lease.Value.Geometry.Width, lease.Value.Geometry.Height),
                Destination = new(left, 0, lease.Value.Geometry.Width, lease.Value.Geometry.Height)
            };
            typeof(MapControl).GetField("_compositionPacket", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fixture.Control, placed);
            fixture.Messages.Clear();
            Assert.True(fixture.Adapter.RequestReleaseCamera(fixture.Model.Snapshot.Camera));
            Assert.Equal(accepted, fixture.Messages[0].Packet is not null);
            Assert.True(fixture.Handler.Apply(fixture.Messages[0]));
            // A rejected placement is never adopted. Since the input hold
            // (stage 6 restore fix), only the map that actually drew before the
            // input may remain visible, and only as pixels without evidence.
            Assert.True(fixture.Draw());
            if (!accepted)
            {
                // The held map is the drawn placement, pixel for pixel, not the rejected one.
                Assert.NotNull(fixture.Messages[0].Hold);
                Assert.Equal(packet.Destination, fixture.Handler.StandInForTesting!.Destination);
                using var held = fixture.LastPixels();
                Assert.Equal(drawnBefore.Pixels, held.Pixels);
                Assert.Null(fixture.Handler.HitEvidence);
            }
            return Task.CompletedTask;
        });

        [Trait("Category", "E2E")]
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public Task ReleaseUsesLatestTransformInStrictlyNewEpoch(bool renderLastMove, bool overlay) => Run(overlay, fixture =>
        {
            fixture.Window.MouseDown(new Point(160, 160), MouseButton.Left);
            fixture.Window.MouseMove(new Point(170, 160));
            fixture.Render(); fixture.ApplyAll();
            var first = fixture.Control.CompositionPacketForTesting!;
            Assert.True(fixture.Draw(deliverPosts: false));
            var oldPosts = fixture.Posts.ToArray(); fixture.Posts.Clear();
            fixture.Window.MouseMove(new Point(180, 160));
            fixture.Render(); // queue another revision in the same epoch
            var moved = fixture.Control.CompositionPacketForTesting!;
            Assert.Equal(first.Stamp.Epoch, moved.Stamp.Epoch);
            Assert.True(moved.Stamp.Revision > first.Stamp.Revision);
            fixture.Window.MouseMove(new Point(190, 160));
            if (renderLastMove) fixture.Render();
            var latest = fixture.Control.CompositionPacketForTesting!;
            var boundary = fixture.Messages.Count;
            fixture.ReleaseAfterPause(new Point(190, 160));
            var release = fixture.Messages[boundary].Packet!;
            Assert.NotNull(release);
            Assert.DoesNotContain(fixture.Messages.Skip(boundary), message => message.Packet is null);
            Assert.True(release.Stamp.Epoch > latest.Stamp.Epoch);
            Assert.True(release.Stamp.Revision > latest.Stamp.Revision);
            Assert.Same(latest.Images, release.Images);
            Assert.False(release.Images.IsClosed);
            Assert.NotEqual(first.Position.Center, release.Position.Center);
            Assert.InRange(Math.Abs(release.Position.Center.X - WebMercator.Project(fixture.Model.Snapshot.Camera.Center).X), 0, 1e-6);
            var resolution = 2 * WebMercator.WorldExtentMeters / (512 * Math.Pow(2, release.Position.Zoom));
            var ratio = first.Destination.Width / first.Source.Width;
            var deltaX = first.Position.Center.X - WebMercator.Project(fixture.Model.Snapshot.Camera.Center).X;
            var width = 2 * WebMercator.WorldExtentMeters;
            while (deltaX > width / 2) deltaX -= width;
            while (deltaX < -width / 2) deltaX += width;
            var expectedX = first.Destination.X - first.Source.X * ratio
                + deltaX / resolution;
            Assert.InRange(Math.Abs(release.Destination.X - expectedX), 0, 1e-6);
            Assert.True(fixture.Handler.Apply(fixture.Messages[boundary]));
            fixture.Messages.RemoveRange(0, boundary + 1);
            Assert.True(fixture.Draw());
            Assert.False(release.Images.IsClosed);
            using var pixels = fixture.LastPixels();
            using var expected = SKSurface.Create(new SKImageInfo(320, 320))!;
            expected.Canvas.Clear(InjectedSkiaFeature.Sentinel);
            using (var lease = release.Images.TryAcquire()!) PresentationRenderer.Render(release, lease, expected.Canvas);
            using var expectedImage = expected.Snapshot();
            using var expectedPixels = SKBitmap.FromImage(expectedImage);
            Assert.Equal(expectedPixels.Pixels, pixels.Pixels);
            if (fixture.Control.CompositionPacketForTesting!.Stamp.Epoch != release.Stamp.Epoch)
            {
                fixture.ApplyAll();
                Assert.True(fixture.Draw());
            }
            Assert.Equal(release.Position, fixture.Control.CompositionDrawnPositionForTesting);
            fixture.AssertCurrentMapping(release.Position);
            var confirmed = fixture.Control.CompositionDrawnPositionForTesting;
            var revision = fixture.Control.CompositionDrawnRevisionForTesting;
            foreach (var post in oldPosts) post();
            Assert.Equal(confirmed, fixture.Control.CompositionDrawnPositionForTesting);
            Assert.Equal(revision, fixture.Control.CompositionDrawnRevisionForTesting);
            fixture.AssertCurrentMapping(release.Position);
            Assert.False(fixture.Handler.Apply(new PresentationMessage(first.Stamp, first)));
            return Task.CompletedTask;
        });

        [Trait("Category", "E2E")]
        [Fact]
        public Task NewUiEpochRejectsReleasePostUntilCurrentMessagesAreDrawn() => Run(false, async fixture =>
        {
            var initial = fixture.Control.CompositionDrawnPositionForTesting;
            fixture.Window.MouseDown(new Point(160, 160), MouseButton.Left);
            fixture.Window.MouseMove(new Point(170, 160)); fixture.Render(); fixture.ApplyAll();
            Assert.True(fixture.Draw(deliverPosts: false));
            var oldPosts = fixture.Posts.ToArray(); fixture.Posts.Clear();
            fixture.Window.MouseMove(new Point(180, 160)); fixture.Render();
            fixture.Window.MouseMove(new Point(190, 160));
            var boundary = fixture.Messages.Count;
            fixture.ReleaseAfterPause(new Point(190, 160));
            var releaseMessage = fixture.Messages[boundary];
            var release = releaseMessage.Packet!;
            await Eventually(() =>
            {
                fixture.Render();
                return fixture.Control.CompositionPacketForTesting is { } current && current.Stamp.Epoch > release.Stamp.Epoch;
            });
            Assert.True(fixture.Handler.Apply(releaseMessage));
            fixture.Messages.RemoveRange(0, boundary + 1);
            Assert.True(fixture.Draw());
            Assert.Equal(initial, fixture.Control.CompositionDrawnPositionForTesting);
            // The old fixture's unconditional immediate equality is demonstrably
            // false here; no assertion is weakened to pretend the stale Post won.
            Assert.NotEqual(release.Position, fixture.Control.CompositionDrawnPositionForTesting);
            fixture.ApplyAll();
            Assert.True(fixture.Draw());
            Assert.Equal(release.Position, fixture.Control.CompositionDrawnPositionForTesting);
            fixture.AssertCurrentMapping(release.Position);
            var revision = fixture.Control.CompositionDrawnRevisionForTesting;
            foreach (var post in oldPosts) post();
            Assert.Equal(revision, fixture.Control.CompositionDrawnRevisionForTesting);
            Assert.Equal(release.Position, fixture.Control.CompositionDrawnPositionForTesting);
            fixture.AssertCurrentMapping(release.Position);
        });

        [Trait("Category", "E2E")]
        [Theory]
        [InlineData(-1, false)]
        [InlineData(1, false)]
        [InlineData(2, false)]
        [InlineData(-1, true)]
        [InlineData(1, true)]
        public Task EquivalentWorldCopyReleaseHasSmallContinuousTranslation(int turns, bool overlay) => Run(overlay, fixture =>
        {
            fixture.Window.MouseDown(new Point(160, 160), MouseButton.Left);
            fixture.Window.MouseMove(new Point(180, 160));
            fixture.Render(); fixture.ApplyAll();
            Assert.True(fixture.Draw());
            var before = fixture.Control.CompositionPacketForTesting!;
            var resolution = 2 * WebMercator.WorldExtentMeters / (512 * Math.Pow(2, before.Position.Zoom));
            var world = new WorldXY(before.Position.Center.X + turns * 2 * WebMercator.WorldExtentMeters + 3 * resolution,
                before.Position.Center.Y);
            var boundary = fixture.Messages.Count;
            Assert.True(fixture.Adapter.RequestReleaseCamera(new(WebMercator.Unproject(world), before.Position.Zoom)));
            var message = fixture.Messages[boundary];
            Assert.NotNull(message.Packet);
            var after = message.Packet!;
            Assert.Same(before.Images, after.Images);
            Assert.True(after.Stamp.Epoch > before.Stamp.Epoch);
            Assert.True(after.Stamp.Revision > before.Stamp.Revision);
            // Whole-raster origin is independently reconstructed. The equivalent
            // world copy contributes zero pixels; the extra world delta is 3px.
            var originX = before.Destination.X - before.Source.X * before.Destination.Width / before.Source.Width;
            Assert.InRange(Math.Abs(after.Destination.X - (originX - 3)), 0, 1e-6);
            Assert.InRange(Math.Abs(after.Viewport.Camera.CenterWorld.X - (before.Position.Center.X + 3 * resolution)), 0, 1e-6);
            Assert.Equal(after.Viewport.Camera.CenterWorld, after.Position.Center);
            Assert.True(fixture.Handler.Apply(message));
            fixture.Messages.Clear();
            Assert.True(fixture.Draw());
            Assert.Equal(after.Position, fixture.Control.CompositionDrawnPositionForTesting);
            if (overlay)
            {
                using var pixels = fixture.LastPixels();
                // The marker was moved 20px by the drag, then 3px left by this
                // equivalent camera. A world-width jump must not hide its green.
                var marker = pixels.GetPixel(177, 160);
                Assert.True(marker.Green > 0, "Marker must stay in the same local world copy as the map.");
            }
            return Task.CompletedTask;
        });

        [Trait("Category", "E2E")]
        [Theory]
        [InlineData("size")]
        [InlineData("dpi")]
        [InlineData("content")]
        [InlineData("closed")]
        [InlineData("zoom")]
        public Task IncompatibleReleaseKeepsInputInvalidation(string condition) => Run(false, fixture =>
        {
            fixture.Window.MouseDown(new Point(160, 160), MouseButton.Left);
            fixture.Window.MouseMove(new Point(180, 160));
            fixture.Render(); fixture.ApplyAll();
            Assert.True(fixture.Draw());
            using var drawnBefore = fixture.LastPixels();
            var drawnRevision = fixture.Control.CompositionDrawnRevisionForTesting;
            var packet = fixture.Control.CompositionPacketForTesting!;
            var incompatible = condition switch
            {
                "size" => packet with { Position = packet.Position with { LogicalSize = new(1, 1) } },
                "dpi" => packet with { Position = packet.Position with { DeviceScale = 2 } },
                "content" => packet with { Overlay = null, InputSnapshot = MapSnapshot.Create(999, true,
                    fixture.Model.Snapshot.Camera, fixture.Model.Snapshot.Viewport,
                    CreatePixelContent("other", "#0000ff", "other-credit").Content, [],
                    fixture.Model.Snapshot.Attribution, fixture.Model.Snapshot.Overlays) },
                "zoom" => packet with { Position = packet.Position with { Zoom = packet.Position.Zoom + 1 } },
                _ => packet
            };
            // Headless MouseUp pumps queued renders before dispatching the event.
            // Inject at the event boundary so a render cannot replace our stimulus.
            var boundary = -1;
            void Inject(object? sender, PointerReleasedEventArgs args)
            {
                typeof(MapControl).GetField("_compositionPacket", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fixture.Control, incompatible);
                if (condition == "closed") packet.Images.Close();
                boundary = fixture.Messages.Count;
            }
            fixture.Window.AddHandler(InputElement.PointerReleasedEvent, Inject, global::Avalonia.Interactivity.RoutingStrategies.Tunnel);
            fixture.Window.MouseUp(new Point(180, 160), MouseButton.Left);
            fixture.Window.RemoveHandler(InputElement.PointerReleasedEvent, Inject);
            Assert.True(boundary >= 0);
            // The incompatible release is still not re-adopted: an input empty selection.
            Assert.Null(fixture.Messages[boundary].Packet);
            Assert.True(fixture.Handler.Apply(fixture.Messages[boundary]));
            fixture.Messages.Clear();
            if (condition == "closed")
            {
                // A closed resource is never borrowed again.
                Assert.False(fixture.Draw());
                return Task.CompletedTask;
            }
            // Input hold: only the map that actually drew before release stays,
            // pixel for pixel, with no hit evidence and no new drawn position.
            Assert.True(fixture.Draw());
            using var held = fixture.LastPixels();
            Assert.Equal(drawnBefore.Pixels, held.Pixels);
            Assert.Null(fixture.Handler.HitEvidence);
            Assert.Equal(drawnRevision, fixture.Control.CompositionDrawnRevisionForTesting);
            return Task.CompletedTask;
        });

        [Trait("Category", "E2E")]
        [Fact]
        public Task SharedBoxSurvivesReleaseEpochAndClosesWhenReplacementSelected() => Run(false, fixture =>
        {
            fixture.Window.MouseDown(new Point(160, 160), MouseButton.Left);
            fixture.Window.MouseMove(new Point(180, 160));
            fixture.Render(); fixture.ApplyAll();
            var old = fixture.Control.CompositionPacketForTesting!;
            using var borrowed = old.Images.TryAcquire()!;
            var image = borrowed.Value.Geometry;
            var referenceField = typeof(PresentationImages).GetField("_reference", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var counted = new CountedReference((IDisposable)referenceField.GetValue(borrowed.Value)!);
            referenceField.SetValue(borrowed.Value, counted);
            fixture.Window.MouseUp(new Point(180, 160), MouseButton.Left);
            var released = fixture.Control.CompositionPacketForTesting!;
            Assert.Same(old.Images, released.Images);
            Assert.False(old.Images.IsClosed);
            fixture.ApplyAll();
            Assert.True(fixture.Draw());
            // A distinct ready image takes over. UI records and stale packets
            // remain alive, but must not keep the old box selected/open.
            using var surface = SKSurface.Create(new SKImageInfo(320, 320))!;
            surface.Canvas.Clear(SKColors.Blue);
            var preview = PanPreviewImage.CreateForTesting(surface.Snapshot(), released.Viewport);
            var images = PresentationImages.TryCreate(preview)!; preview.Dispose();
            var replacement = released with { Stamp = new(released.Stamp.Epoch + 1, released.Stamp.Revision + 1), Images = new(images) };
            Assert.True(fixture.Handler.Apply(new PresentationMessage(replacement.Stamp, replacement)));
            Assert.True(old.Images.IsClosed);
            Assert.Null(old.Images.TryAcquire());
            Assert.NotEqual(IntPtr.Zero, image.Handle); // admitted lease still owns the pixels
            Assert.Equal(0, counted.Count);
            Assert.False(fixture.Handler.Apply(new PresentationMessage(old.Stamp, old)));
            Assert.True(fixture.Draw());
            borrowed.Dispose();
            Assert.Equal(1, counted.Count);
            old.Images.Close(); old.Images.Close();
            Assert.Equal(1, counted.Count);
            replacement.Images.Close();
            return Task.CompletedTask;
        });

        [Trait("Category", "E2E")]
        [Theory]
        [InlineData("camera")]
        [InlineData("wheel")]
        [InlineData("capture-lost")]
        public Task NonReleaseInputsStillInvalidate(string input) => Run(false, fixture =>
        {
            fixture.Window.MouseDown(new Point(160, 160), MouseButton.Left);
            fixture.Window.MouseMove(new Point(180, 160));
            fixture.Render(); fixture.ApplyAll();
            Assert.True(fixture.Draw()); // drawn over the whole viewport before the input
            using var drawnBefore = fixture.LastPixels();
            fixture.Messages.Clear();
            if (input == "camera") Assert.True(fixture.Adapter.RequestCamera(new(new(1, 0), 1)));
            else if (input == "wheel") fixture.Window.MouseWheel(new Point(160, 160), new Vector(0, 1));
            if (input == "capture-lost")
            {
                var pointer = typeof(MapControl).GetField("_activePointer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture.Control) as IPointer;
                pointer!.Capture(null);
            }
            if (input != "capture-lost")
            {
                var drawnRevision = fixture.Control.CompositionDrawnRevisionForTesting;
                Assert.Null(fixture.Messages[0].Packet);
                Assert.True(fixture.Handler.Apply(fixture.Messages[0]));
                // The old selection is not restored. Input hold: exactly the map
                // drawn before the input stays, as pixels without evidence.
                Assert.NotNull(fixture.Messages[0].Hold);
                Assert.True(fixture.Draw());
                using var held = fixture.LastPixels();
                Assert.Equal(drawnBefore.Pixels, held.Pixels);
                Assert.Null(fixture.Handler.HitEvidence);
                Assert.Equal(drawnRevision, fixture.Control.CompositionDrawnRevisionForTesting);
            }
            else Assert.DoesNotContain(fixture.Messages, message => message.Packet is not null);
            return Task.CompletedTask;
        });

        private static Task Run(bool overlay, Func<Fixture, Task> test, double zoom = 1) => Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var clock = new InertiaClock();
            var control = new MapControl(animationFrameScheduler: null, timeProvider: clock);
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(default, zoom), new MapViewport(320, 320, 1));
            Fixture? fixture = null;
            try
            {
                model.SetContent(CreatePixelContent("release", "rgba(255,0,0,0.5)", "credit", PixelLineTileAtY(0)).Content);
                if (overlay) model.AddOverlay(new MapMarker("marker", default, new(0, 255, 0, 128), 26));
                if (overlay && zoom == 3)
                    model.AddOverlay(new MapMarker("marker-in-partial-area", new(-40, 0), new(0, 255, 0, 128), 26));
                await StartWithSettledInitialTiles(control, adapter, model);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true }
                        && control.AdapterFrameLifetimeForTesting is { IsSeparated: false }
                        && control.CompositionPacketForTesting is { } packet
                        && control.CompositionDrawnRevisionForTesting == packet.Stamp.Revision;
                });
                fixture = new(control, window, adapter, model, clock);
                await test(fixture);
            }
            finally
            {
                fixture?.Dispose();
                window.Close(); await control.DisposeAsync();
            }
        });

        private sealed class Fixture : IDisposable
        {
            internal MapControl Control { get; }
            internal Window Window { get; }
            internal AvaloniaMapPresentationAdapter Adapter { get; }
            internal MapModel Model { get; }
            internal PresentationHandler Handler => Control.CompositionHandlerForTesting!;
            internal List<PresentationMessage> Messages { get; } = [];
            internal List<Action> Posts { get; } = [];
            private SKBitmap? _last;
            private readonly InertiaClock _clock;
            internal Fixture(MapControl control, Window window, AvaloniaMapPresentationAdapter adapter, MapModel model,
                InertiaClock clock)
            {
                Control = control; Window = window; Adapter = adapter; Model = model;
                _clock = clock;
                Control.PresentationMessageSinkForTesting = Messages.Add;
                Handler.PostForTesting = Posts.Add;
            }
            internal void ReleaseAfterPause(Point point)
            {
                _clock.Advance(170);
                Window.MouseUp(point, MouseButton.Left);
            }
            internal void Render()
            {
                using var target = new RenderTargetBitmap(new PixelSize(320, 320));
                using var drawing = target.CreateDrawingContext(); Control.Render(drawing);
            }
            internal void ApplyAll() { foreach (var message in Messages) Handler.Apply(message); Messages.Clear(); }
            internal bool Draw(bool deliverPosts = true)
            {
                using var feature = new InjectedSkiaFeature(320, 320, 1);
                var result = Handler.RenderWithFeature(feature);
                _last?.Dispose(); _last = feature.Snapshot();
                if (deliverPosts) { foreach (var post in Posts) post(); Posts.Clear(); }
                return result;
            }
            internal SKBitmap LastPixels() => _last!.Copy();
            internal void AssertCurrentMapping(PresentationPosition position)
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                var mapping = typeof(AvaloniaMapPresentationAdapter).GetField("_drawnMapping", flags)!.GetValue(Adapter);
                var preview = typeof(AvaloniaMapPresentationAdapter).GetField("_previewDrawnMapping", flags)!.GetValue(Adapter);
                if (Control.CompositionPacketForTesting!.IsFormalFrame)
                {
                    Assert.NotNull(mapping);
                    var target = (ViewportSnapshot)mapping.GetType().GetProperty("Target", flags)!.GetValue(mapping)!;
                    Assert.Equal(position.Center, target.Camera.CenterWorld);
                }
                else
                {
                    Assert.NotNull(preview);
                    var context = preview.GetType().GetProperty("Context", flags)!.GetValue(preview)!;
                    var visual = (LngLat?)context.GetType().GetProperty("VisualCenter", flags)!.GetValue(context);
                    Assert.NotNull(visual);
                    Assert.InRange(Math.Abs(WebMercator.Project(visual.Value).X - position.Center.X), 0, 1e-6);
                }
            }
            public void Dispose()
            {
                Control.PresentationMessageSinkForTesting = null;
                Handler.PostForTesting = null;
                _last?.Dispose();
            }
        }

        private sealed class CountedReference(IDisposable reference) : IDisposable
        {
            internal int Count;
            public void Dispose() { Count++; reference.Dispose(); }
        }
    }
}
