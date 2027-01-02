using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class MapOverlayClickTests
{
    // Blocks new frames once the first one is shown, so only the picture on
    // screen can follow the app's camera.
    internal sealed class AppCameraStage : IAsyncDisposable
    {
        private readonly List<string> _history = [];
        private bool _blocked = true;
        internal MapControl Map { get; } = new() { Zoom = 4 };
        internal Window Window { get; }
        internal MapModel Model => Map.Map;
        internal AcceptedFrameLifetime Initial { get; private set; } = null!;
        internal MapMarker Marker { get; } = new("pin", new LngLat(2, 0), Fill, 16);

        internal AppCameraStage() => Window = WindowFor(Map);

        internal async Task Start(bool marker = true, MapContent? content = null)
        {
            if (marker) Model.AddOverlay(Marker);
            Window.Show();
            Map.SetMapStyle(MapStyle.Parse(Background));
            await Pump(Window, () => Map.CompositionHandlerForTesting?.HitEvidence is not null
                && Map.AdapterFrameLifetimeForTesting?.HasReadyImages == true
                && Map.AdapterFrameIdentityForTesting is { IsComplete: true }
                && (!marker || Map.CompositionHandlerForTesting.WheelOverlayBasis is not null));
            if (content is not null)
            {
                Model.SetContent(content);
                await Pump(Window, () => ReferenceEquals(Map.AdapterAcceptedSnapshotForTesting?.Content, content)
                    && Map.AdapterFrameLifetimeForTesting?.HasReadyImages == true
                    && Map.AdapterFrameIdentityForTesting is { IsComplete: true }
                    && Map.CompositionHandlerForTesting?.HitEvidence?.Stamp == Map.CompositionPacketForTesting?.Stamp);
            }
            Initial = Map.AdapterFrameLifetimeForTesting!;
            Map.StyleEntryAdapterForTesting!.AllowFrameCandidateAcquisitionForTesting = () => !_blocked;
        }

        internal bool Shows(MapCamera camera) =>
            Map.CompositionDrawnPositionForTesting is { } drawn && Math.Abs(drawn.Zoom - camera.Zoom) < 1e-9
            && Math.Abs(drawn.Center.X - WebMercator.Project(camera.Center).X) < 1
            && Math.Abs(drawn.Center.Y - WebMercator.Project(camera.Center).Y) < 1;

        // Draws until the old picture is at the camera; no frame on the way may be empty.
        internal async Task ExpectPreview(MapCamera camera)
        {
            for (var i = 0; i < 100 && !Shows(camera); i++) { Draw(); await Task.Delay(5); }
            Assert.True(Shows(camera), $"{Map.CompositionDrawnPositionForTesting} != {camera}: {string.Join(" ", _history)}");
            for (var i = 0; i < 5; i++) { Draw(); Assert.True(Shows(camera), string.Join(" ", _history)); await Task.Delay(5); }
            Assert.Same(Initial, Map.AdapterFrameLifetimeForTesting);
        }

        // An ordinary render of the control, without waiting for the headless timer.
        internal void RenderControl()
        {
            using var image = new RenderTargetBitmap(new PixelSize(400, 300));
            using var context = image.CreateDrawingContext();
            Map.Render(context);
        }

        internal void Draw()
        {
            using (Window.CaptureRenderedFrame()) { }
            _history.Add($"{Map.CompositionDrawnPositionForTesting?.Zoom}");
            Assert.NotNull(Map.CompositionPacketForTesting);
            Assert.NotNull(Map.CompositionHandlerForTesting!.HitEvidence);
        }

        internal async Task ExpectFinal()
        {
            _blocked = false;
            Map.RequestAdapterInvalidate();
            await Pump(Window, () => Map.AdapterFrameLifetimeForTesting is { } shown && !ReferenceEquals(shown, Initial)
                && Map.CompositionPacketForTesting is { IsFormalFrame: true } packet
                && packet.Viewport.Camera.Zoom == Model.Camera.Zoom && Shows(Model.Camera)
                && ReferenceEquals(Map.AdapterAcceptedSnapshotForTesting?.Overlays, Model.Snapshot.Overlays));
        }

        public async ValueTask DisposeAsync() { Window.Close(); await Map.DisposeAsync(); }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(5d, 0d, true)]
    [InlineData(5d, 0d, false)]
    [InlineData(3d, 0d, true)]
    [InlineData(3d, 0d, false)]
    [InlineData(4d, 3d, true)]
    [InlineData(4d, 3d, false)]
    [InlineData(5d, 3d, true)]
    [InlineData(5d, 3d, false)]
    public Task AppCameraMovesTheShownPictureBeforeTheNewFrame(double zoom, double longitude, bool marker) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var stage = new AppCameraStage();
            await stage.Start(marker);
            var target = new MapCamera(new LngLat(longitude, 0), zoom);
            stage.Map.Center = target.Center;
            stage.Map.Zoom = target.Zoom;
            // Two property changes are two inputs; nothing between them may be drawn.
            var seen = new List<PresentationPosition?>();
            var before = stage.Map.CompositionDrawnPositionForTesting;
            for (var i = 0; i < 100 && !stage.Shows(target); i++)
            {
                stage.Draw();
                seen.Add(stage.Map.CompositionDrawnPositionForTesting);
                await Task.Delay(5);
            }
            await stage.ExpectPreview(target);
            Assert.All(seen, position => Assert.True(position == before || position == stage.Map.CompositionDrawnPositionForTesting));
            await stage.ExpectFinal();
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public Task RepeatedAppCamerasAndMarkersKeepMovingForward(bool marker, bool markers) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var stage = new AppCameraStage();
            await stage.Start(marker);
            var shown = 4d;
            for (var step = 1; step <= 10; step++)
            {
                stage.Map.Zoom = 4 + step * 0.1;
                stage.Map.Center = new LngLat(step * 0.1, 0);
                if (markers) stage.Model.ReplaceOverlays([new MapMarker($"live-{step}", new LngLat(2, 0), Fill, 16)]);
                if (step % 3 != 0) await Task.Delay(step % 2 == 0 ? 1 : 16);
                stage.Draw();
                var zoom = stage.Map.CompositionDrawnPositionForTesting!.Value.Zoom;
                Assert.True(zoom >= shown, $"{zoom} < {shown}");
                shown = zoom;
            }
            await stage.ExpectPreview(stage.Model.Camera);
            Assert.Same(stage.Model.Snapshot.Overlays, stage.Map.CompositionPacketForTesting!.Overlay!.Overlays);
            await stage.ExpectFinal();
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AppZoomSwitchesWithAWheelPreview(bool wheelFirst) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var stage = new AppCameraStage();
            await stage.Start();
            if (!wheelFirst)
            {
                stage.Map.Zoom = 5;
                await stage.ExpectPreview(new MapCamera(default, 5));
            }
            Assert.True(stage.Map.ApplyWheelForTesting(1, new Point(170, 120)));
            await stage.ExpectPreview(stage.Model.Camera);
            if (wheelFirst)
            {
                stage.Map.Zoom = 5;
                await stage.ExpectPreview(stage.Model.Camera);
                Assert.Equal(5, stage.Model.Camera.Zoom);
            }
            await stage.ExpectFinal();
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task AppZoomPreviewAnswersClicksWhereThePictureIs() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        await using var stage = new AppCameraStage();
        await stage.Start();
        var clicks = new List<MapClickedEventArgs>();
        stage.Model.Clicked += (_, args) => clicks.Add(args);
        var at4 = new Point(200 + 2 / 360d * 512 * 16, 150);
        var at5 = new Point(200 + 2 / 360d * 512 * 32, 150);
        var mouse = new Pointer(311, PointerType.Mouse, true);

        // A click that ended just before the app's change is still reported.
        Press(stage.Map, stage.Window, mouse, at4);
        Release(stage.Map, stage.Window, mouse, at4);
        stage.Map.Zoom = 5;
        // The old picture is still on the screen and keeps answering.
        Assert.Same(stage.Marker, Assert.Single(stage.Model.HitTest(at4.X, at4.Y)));
        Dispatcher.UIThread.RunJobs();
        Assert.Same(stage.Marker, Assert.Single(Assert.Single(clicks).Overlays));

        await stage.ExpectPreview(new MapCamera(default, 5));
        Assert.Same(stage.Marker, Assert.Single(stage.Model.HitTest(at5.X, at5.Y)));
        Assert.Empty(stage.Model.HitTest(at4.X, at4.Y));
        // Until the new frame, the marker is scaled with the picture, as for a wheel.
        Assert.Same(stage.Marker, Assert.Single(stage.Model.HitTest(at5.X + 15, at5.Y, 0)));
        Assert.Empty(stage.Model.HitTest(at5.X + 17, at5.Y, 0));
        Press(stage.Map, stage.Window, mouse, at5);
        Release(stage.Map, stage.Window, mouse, at5);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, clicks.Count);
        Assert.Same(stage.Marker, Assert.Single(clicks[1].Overlays));
        Assert.Equal(2, clicks[1].Location.Longitude, 6);
        await stage.ExpectFinal();
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task AppCameraOutsideThePictureKeepsItUntilTheNewFrame() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        await using var stage = new AppCameraStage();
        await stage.Start();
        var before = stage.Map.CompositionDrawnPositionForTesting;
        stage.Map.Center = new LngLat(120, 0);
        for (var i = 0; i < 20; i++)
        {
            using (stage.Window.CaptureRenderedFrame()) { }
            Assert.True(stage.Map.CompositionDrawnPositionForTesting == before || stage.Map.CompositionHoldDisplayedForTesting);
            await Task.Delay(5);
        }
        await stage.ExpectFinal();
    });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("content")]
    [InlineData("size")]
    public Task AppZoomPreviewEndsWhenTheMapItselfChanges(string change) => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        await using var stage = new AppCameraStage();
        await stage.Start();
        stage.Map.Zoom = 5;
        await stage.ExpectPreview(new MapCamera(default, 5));
        var old = stage.Map.CompositionPacketForTesting!.Images;
        if (change == "size") stage.Window.Width = 420;
        else
        {
            var content = stage.Model.Snapshot.Content;
            stage.Map.SetMapStyle(MapStyle.Parse(Background.Replace("#123456", "#654321")));
            await Pump(stage.Window, () => !ReferenceEquals(stage.Model.Snapshot.Content, content)
                && ReferenceEquals(stage.Map.StyleEntryAdapterForTesting!.SnapshotForTesting, stage.Model.Snapshot));
            stage.Map.Zoom = 6;
            for (var i = 0; i < 20; i++)
            {
                using (stage.Window.CaptureRenderedFrame()) { }
                Assert.False(stage.Map.CompositionPacketForTesting is { } packet && ReferenceEquals(packet.Images, old)
                    && packet.Viewport.Camera.Zoom == 6);
                await Task.Delay(5);
            }
        }
        await stage.ExpectFinal();
        Assert.NotSame(old, stage.Map.CompositionPacketForTesting!.Images);
    });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task OlderApplyBetweenTwoAppCamerasKeepsThePicture(bool marker, bool moved) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var stage = new AppCameraStage();
            await stage.Start(marker);
            var shown = new MapCamera(default, 4);
            if (moved)
            {
                shown = new MapCamera(new LngLat(1, 0), 4.5);
                stage.Map.Center = shown.Center;
                stage.Map.Zoom = shown.Zoom;
                await stage.ExpectPreview(shown);
            }
            var target = new MapCamera(new LngLat(3, 0), 5);
            var adapter = stage.Map.StyleEntryAdapterForTesting!;
            var applied = new List<MapCamera>();
            adapter.BeforeApplyOnUiForTesting = snapshot =>
            {
                if (applied.Count == 0)
                {
                    // The second change arrives just before the first one is applied.
                    applied.Add(snapshot.Camera);
                    stage.Map.Zoom = target.Zoom;
                }
                else if (applied.Count == 1)
                {
                    applied.Add(snapshot.Camera);
                    Assert.Equal(target.Center, adapter.SnapshotForTesting!.Camera.Center);
                    Assert.Equal(shown.Zoom, adapter.SnapshotForTesting.Camera.Zoom);
                    stage.RenderControl();
                    Assert.Equal(shown.Zoom, stage.Map.CompositionPacketForTesting!.Viewport.Camera.Zoom, 9);
                }
            };
            stage.Map.Center = target.Center;
            await stage.ExpectPreview(target);
            Assert.Equal([new MapCamera(target.Center, shown.Zoom), target], applied);
            adapter.BeforeApplyOnUiForTesting = null;
            await stage.ExpectFinal();
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task AppCameraOutsideAPartlyCoveringPictureDoesNotBlankIt() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        await using var stage = new AppCameraStage();
        await stage.Start();
        stage.Map.Zoom = 2;
        await stage.ExpectPreview(new MapCamera(default, 2));
        stage.Map.Center = new LngLat(120, 0);
        for (var i = 0; i < 20; i++)
        {
            using var frame = stage.Window.CaptureRenderedFrame()!;
            using var stream = new MemoryStream();
            frame.Save(stream, PngBitmapEncoderOptions.Default);
            using var pixels = SkiaSharp.SKBitmap.Decode(stream.ToArray());
            Assert.Equal(new SkiaSharp.SKColor(0x12, 0x34, 0x56), pixels.GetPixel(200, 200));
            await Task.Delay(5);
        }
        await stage.ExpectFinal();
    });
}

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RenderBeforeAnAppMoveAppliesKeepsClicks(bool marker) => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        await using var stage = new MapOverlayClickTests.AppCameraStage();
        await stage.Start(marker, CreatePixelContent("app-move", "#ff0000", "credit", background: "#123456").Content);
        // Only a picture with a margin is placed differently by an ordinary render.
        Assert.True(stage.Initial.Frame.Viewport.Metrics.LogicalSize.Width > 400);
        var clicks = new List<MapClickedEventArgs>();
        stage.Model.Clicked += (_, args) => clicks.Add(args);
        var target = new MapCamera(new LngLat(3, 0), 4);
        var adapter = stage.Map.StyleEntryAdapterForTesting!;
        var rendered = false;
        adapter.BeforeApplyOnUiForTesting = snapshot =>
        {
            if (rendered || snapshot.Camera != target) return;
            rendered = true;
            stage.RenderControl();
        };
        stage.Map.Center = target.Center;
        await stage.ExpectPreview(target);
        Assert.True(rendered);
        stage.Window.MouseDown(new Point(200, 150), MouseButton.Left);
        stage.Window.MouseUp(new Point(200, 150), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, Assert.Single(clicks).Location.Longitude, 6);
        adapter.BeforeApplyOnUiForTesting = null;
        await stage.ExpectFinal();
    });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AppZoomAfterAFarMoveShowsTheArrivingPicture(bool marker) => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        await using var stage = new MapOverlayClickTests.AppCameraStage();
        await stage.Start(marker, CreatePixelContent("app-far", "#ff0000", "credit", background: "#123456").Content);
        var handler = stage.Map.CompositionHandlerForTesting!;
        // Start from an app preview still backed by the original accepted raster.
        var nearby = new MapCamera(new LngLat(1, 0), 4);
        stage.Map.Center = nearby.Center;
        Assert.NotNull(stage.Map.CompositionPacketForTesting);
        await stage.ExpectPreview(nearby);

        var target = new MapCamera(new LngLat(120, 0), 4);
        using (var capture = new CompositionCapture(stage.Map, 400, 300))
        {
            try
            {
                stage.Map.Center = target.Center;
                await ApplyHoldAndWaitForCamera(target);

                // Stands in for a picture of the far place that arrived too late to become the accepted frame.
                var metrics = new ViewportMetrics(new SizeD(400, 300), 1);
                var place = new ViewportSnapshot(new CameraState(WebMercator.Project(target.Center), 4, 0, Insets.Zero),
                    stage.Initial.Frame.Viewport.Metrics);
                var images = PresentationImages.TryCreate(stage.Initial)!;
                var snapshot = stage.Model.Snapshot;
                var packet = new PresentationPacket(default, new(images), new(0, 0, images.Geometry.Width, images.Geometry.Height),
                    default, place, snapshot, snapshot.Attribution,
                    new(place.Camera.CenterWorld, 4, metrics.LogicalSize, 1)) { VisualOnly = true };
                Assert.False(handler.SetLateSingle(new(packet, (long.MaxValue, 0)), new ViewportSnapshot(place.Camera, metrics)));
                ExpectLateDraw(4, "The far picture is not shown.");

                capture.DeliverMessages();
                stage.Map.Zoom = 5;
                await ApplyHoldAndWaitForCamera(new MapCamera(target.Center, 5));
                ExpectLateDraw(5, "The far picture is not shown after the zoom.");
            }
            finally
            {
                handler.BeforeLateSingleDrawForTesting = null;
                handler.SetLateSingle(null);
                capture.DeliverMessages();
            }

            async Task ApplyHoldAndWaitForCamera(MapCamera camera)
            {
                // Apply the input's hold before the UI can resubmit the old raster.
                capture.DeliverMessages();
                var hold = handler.HoldTarget;
                Assert.NotNull(hold);
                Assert.Equal(WebMercator.Project(camera.Center), hold.Center);
                Assert.Equal(camera.Zoom, hold.Zoom);

                for (var i = 0; i < 100 && stage.Map.CompositionHoldConfirmedForTesting?.Camera != camera; i++)
                    await Task.Delay(5);
                Assert.Equal(camera, stage.Map.CompositionHoldConfirmedForTesting?.Camera);
                Assert.Same(hold, handler.HoldTarget);
            }

            void ExpectLateDraw(double zoom, string message)
            {
                var late = false;
                handler.BeforeLateSingleDrawForTesting = () => late = true;
                using var surface = new InjectedSkiaFeature(400, 300, 1);
                Assert.True(capture.Draw(surface) && late, message);
                handler.BeforeLateSingleDrawForTesting = null;
                var drawn = (ViewportSnapshot)typeof(PresentationHandler).GetField("_lateSingleTarget",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(handler)!;
                Assert.Equal(zoom, drawn.Camera.Zoom);
            }
        }
        await stage.ExpectFinal();
    });
}
