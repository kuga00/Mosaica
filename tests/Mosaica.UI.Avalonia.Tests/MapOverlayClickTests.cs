using System.Net;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed partial class MapOverlayClickTests
{
    private const string Background = """{"version":8,"sources":{},"layers":[{"id":"bg","type":"background","paint":{"background-color":"#123456"}}]}""";
    private const string WithTiles = """{"version":8,"sources":{"v":{"type":"vector","tiles":["https://fixture.test/tiles/{z}/{x}/{y}"]}},"layers":[{"id":"bg","type":"background","paint":{"background-color":"#123456"}},{"id":"v","type":"fill","source":"v","source-layer":"v","paint":{"fill-color":"#000000"}}]}""";
    private static readonly Uri UriA = new("https://fixture.test/style-a.json");
    private static readonly Uri UriB = new("https://fixture.test/style-b.json");
    private static readonly MapOverlayColor Fill = new(244, 222, 30, 255);
    private static readonly Point Center = new(200, 150);

    [Trait("Category", "E2E")]
    [Fact]
    public Task TouchPreviewWithSeparateMarkerPublishesDrawnHitEvidence() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 2 };
            var window = WindowFor(map);
            var model = map.Map;
            var messages = new List<PresentationMessage>();
            try
            {
                model.AddOverlay(Pin("pin"));
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => Ids(model).SequenceEqual(["pin"]));
                var handler = map.CompositionHandlerForTesting!;
                Assert.NotNull(handler.HitEvidence);
                map.StyleEntryAdapterForTesting!.AllowFrameCandidateAcquisitionForTesting = static () => false;
                map.PresentationMessageSinkForTesting = messages.Add;
                var finger = new Pointer(101, PointerType.Touch, true);
                var moved = new Point(240, 150);
                Press(map, window, finger, Center);
                Move(map, window, finger, moved);
                await Pump(window, () => messages.Any(m => m.Packet is { VisualOnly: true, Overlay.Overlays.Count: 1 }));
                foreach (var message in messages) handler.Apply(message);
                using var surface = SKSurface.Create(new SKImageInfo(400, 300));
                Assert.True(handler.Render(surface.Canvas));
                Assert.NotNull(handler.HitEvidence);
                Assert.Equal(new[] { "pin" }, Ids(model, moved.X, moved.Y));
                Assert.Empty(Ids(model));
                Release(map, window, finger, moved);
            }
            finally { map.PresentationMessageSinkForTesting = null; window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("overlay")]
    [InlineData("content")]
    [InlineData("dpi")]
    public Task PendingWheelOverlayCannotPublishAcrossIncompatibleChange(string change) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 14.75 };
            var window = WindowFor(map);
            var model = map.Map;
            var messages = new List<PresentationMessage>();
            var changed = false;
            try
            {
                model.AddOverlay(Pin("old"));
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.CompositionHandlerForTesting?.WheelOverlayBasis is not null
                    && map.AdapterFrameLifetimeForTesting?.HasReadyImages == true);
                map.PresentationMessageSinkForTesting = messages.Add;
                map.BeforeWheelEarlyImageSendForTesting = () =>
                {
                    if (changed) return;
                    changed = true;
                    switch (change)
                    {
                        case "overlay": model.ReplaceOverlays([Pin("new")]); break;
                        case "content": model.SetContent(null); break;
                        case "dpi": window.SetRenderScaling(1.75); break;
                    }
                };
                Assert.True(map.ApplyWheelForTesting(1, new Point(170, 120)));
                await Pump(window, () => changed);
                Assert.DoesNotContain(messages, m => m.Packet?.WheelOverlay is not null);
            }
            finally { map.PresentationMessageSinkForTesting = null; window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WheelKeepsPreviewAndAcquisitionAcrossRapidMarkerUpdates(bool updateDuringPreparation) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 2 };
            var window = WindowFor(map);
            var model = map.Map;
            var acquired = new TaskCompletionSource<MultiSourceMapFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            try
            {
                model.AddOverlay(Pin("old"));
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.CompositionHandlerForTesting?.WheelOverlayBasis is not null);
                var adapter = map.StyleEntryAdapterForTesting!;
                var initial = map.AdapterFrameLifetimeForTesting;
                if (updateDuringPreparation)
                    map.BeforeWheelEarlyImageSendForTesting = () =>
                    {
                        map.BeforeWheelEarlyImageSendForTesting = null;
                        model.ReplaceOverlays([Pin("during-prepare")]);
                    };
                void HoldCandidate(MultiSourceMapFrame frame)
                {
                    if (frame.IsComplete && frame.Viewport.Camera.Zoom > 2 && acquired.TrySetResult(frame)
                        && !release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                }
                map.WheelCandidateBuiltForTesting = HoldCandidate;
                map.OrdinaryCandidateBuiltForTesting = candidate => HoldCandidate(candidate.Frame);
                Assert.True(map.ApplyWheelForTesting(1, new Point(170, 120)));
                await Pump(window, () => map.CompositionPacketForTesting is { WheelOverlay: not null } && acquired.Task.IsCompleted);
                for (var step = 0; step < 4; step++)
                {
                    model.ReplaceOverlays([Pin($"live-{step}")]);
                    await Pump(window, () => ReferenceEquals(adapter.SnapshotForTesting, model.Snapshot));
                    using var capture = window.CaptureRenderedFrame();
                    Assert.NotNull(map.CompositionPacketForTesting?.WheelOverlay);
                    Assert.Same(model.Snapshot.Overlays, map.CompositionPacketForTesting!.Overlay!.Overlays);
                    Assert.Same(initial, map.AdapterFrameLifetimeForTesting);
                }
                release.Set();
                await Pump(window, () => ReferenceEquals(map.AdapterFrameLifetimeForTesting?.Frame, acquired.Task.Result)
                    && ReferenceEquals(map.CompositionPacketForTesting?.Overlay, model.Snapshot));
            }
            finally { release.Set(); window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(4, false, true)]
    [InlineData(4, true, true)]
    [InlineData(1, false, false, true)]
    [InlineData(4, true, true, true)]
    public Task ContinuousMarkerUpdatesNeverReturnWheelPreviewToAnEarlierZoom(int wheels, bool beforeApply,
        bool clears = false, bool startsEmpty = false) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 2 };
            var window = WindowFor(map);
            var model = map.Map;
            using var release = new ManualResetEventSlim();
            try
            {
                if (!startsEmpty) model.AddOverlay(Pin("old"));
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.CompositionHandlerForTesting?.HitEvidence is not null
                    && map.AdapterFrameLifetimeForTesting?.HasReadyImages == true);
                var initial = map.AdapterFrameLifetimeForTesting;
                void HoldCandidate(MultiSourceMapFrame frame)
                {
                    if (frame.Viewport.Camera.Zoom > 2 && !release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
                }
                map.WheelCandidateBuiltForTesting = HoldCandidate;
                map.OrdinaryCandidateBuiltForTesting = candidate => HoldCandidate(candidate.Frame);
                var step = 0;
                var displayed = 2d;
                var history = new List<string>();
                async Task UpdateAndDraw()
                {
                    model.ReplaceOverlays(clears && step % 2 == 0 ? [] : [Pin($"live-{step}")]);
                    step++;
                    // Vary whether the next update arrives before or after this one is applied.
                    if (step % 3 != 0) await Task.Delay(step % 2 == 0 ? 1 : 16);
                    using var capture = window.CaptureRenderedFrame();
                    var packet = map.CompositionPacketForTesting;
                    history.Add($"{step}:{packet?.Viewport.Camera.Zoom}:{packet?.WheelOverlay?.Input}");
                    Assert.NotNull(packet);
                    Assert.True(packet.Viewport.Camera.Zoom >= displayed, string.Join(" ", history));
                    displayed = packet.Viewport.Camera.Zoom;
                    if (packet.WheelOverlay is { } placement)
                    {
                        // The pin at (0, 0) starts at the centre and has to stay on its place on the scaled map.
                        var expected = new ScreenProjector(packet.Viewport).Project(
                            new RenderInputPoint.World(WebMercator.Project(default)));
                        Assert.Equal(expected.X, 200 * placement.ScaleX + placement.X, 2);
                        Assert.Equal(expected.Y, 150 * placement.ScaleY + placement.Y, 2);
                    }
                }
                for (var wheel = 0; wheel < wheels; wheel++)
                {
                    for (var i = 0; i < 3 && !(startsEmpty && wheel == 0); i++) await UpdateAndDraw();
                    Assert.True(map.ApplyWheelForTesting(1, new Point(170, 120)));
                    // Replaces the queued wheel snapshot before the adapter can apply it.
                    if (beforeApply) model.ReplaceOverlays([Pin($"queued-{wheel}")]);
                }
                for (var i = 0; i < 15; i++) await UpdateAndDraw();
                Assert.True(displayed == model.Camera.Zoom, $"{displayed} != {model.Camera.Zoom}: {string.Join(" ", history)}");
                Assert.Same(initial, map.AdapterFrameLifetimeForTesting);
                release.Set();
                await Pump(window, () => map.AdapterFrameLifetimeForTesting is { } shown && !ReferenceEquals(shown, initial)
                    && map.CompositionPacketForTesting is { IsFormalFrame: true } packet
                    && packet.Viewport.Camera.Zoom == model.Camera.Zoom
                    && ReferenceEquals(packet.Overlay?.Overlays, model.Snapshot.Overlays));
            }
            finally { release.Set(); window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WheelPreviewPreservesQueuedClickBeforeAndAfterDraw(bool drawPreview) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl();
            var window = WindowFor(map);
            var model = map.Map;
            var clicks = new List<MapClickedEventArgs>();
            model.Clicked += (_, args) => clicks.Add(args);
            try
            {
                model.AddOverlay(Pin("pin"));
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => Ids(model).SequenceEqual(["pin"]));
                var handler = map.CompositionHandlerForTesting!;
                var normal = handler.WheelOverlayBasis!;
                var preview = normal with
                {
                    Stamp = normal.Stamp with { Revision = normal.Stamp.Revision + 1 },
                    HitTicket = null,
                    IsWheelPreview = true,
                    WheelOverlay = new(1, 0.95f, 0.97f, 4, 5),
                };
                var epoch = handler.HitEpoch;
                // The next normal packet is sent with the original hit epoch.
                var ticket = new DisplayedHitTicket(epoch, true);
                var next = normal with
                {
                    Stamp = normal.Stamp with { Revision = normal.Stamp.Revision + 2 },
                    HitTicket = ticket,
                };
                ticket.Bind(next);
                var pointer = new Pointer(103, PointerType.Mouse, true);
                Press(map, window, pointer, Center);
                Release(map, window, pointer, Center);
                Assert.Empty(clicks);
                var pressed = handler.HitEvidence!;
                Assert.True(handler.Apply(new PresentationMessage(preview.Stamp, preview)));
                using var surface = SKSurface.Create(new SKImageInfo(400, 300));
                if (drawPreview) Assert.True(handler.Render(surface.Canvas));
                Dispatcher.UIThread.RunJobs();
                var click = Assert.Single(clicks);
                Assert.Equal(pressed.Location(Center.X, Center.Y), click.Location);
                Assert.Same(pressed.Drawn.Single().Item.Source, Assert.Single(click.Overlays));
                if (!drawPreview) return;
                Assert.Equal(epoch, handler.HitEpoch);
                Assert.True(handler.Apply(new PresentationMessage(next.Stamp, next)));
                Assert.True(handler.Render(surface.Canvas));
                Assert.Equal(new[] { "pin" }, Ids(model));
                Press(map, window, pointer, Center);
                Release(map, window, pointer, Center);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, clicks.Count);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ActualZeroOverlayWheelPreviewPreservesQueuedClickAndReportsLocation(bool drawPreview) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 14.75 };
            var window = WindowFor(map);
            var model = map.Map;
            var clicks = new List<MapClickedEventArgs>();
            model.Clicked += (_, args) => clicks.Add(args);
            var messages = new List<PresentationMessage>();
            var point = new Point(105, 94);
            try
            {
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.CompositionHandlerForTesting?.HitEvidence is not null
                    && map.AdapterFrameLifetimeForTesting?.HasReadyImages == true);
                var handler = map.CompositionHandlerForTesting!;
                var old = Assert.IsType<DisplayedMapHitEvidence>(handler.HitEvidence);
                var oldPacket = map.CompositionPacketForTesting!;
                var adapter = map.StyleEntryAdapterForTesting!;
                adapter.AllowFrameCandidateAcquisitionForTesting = static () => false;
                map.PresentationMessageSinkForTesting = messages.Add;
                Assert.True(map.ApplyWheelForTesting(1, Center));
                // The early send and the retained resend can race to place the same raster.
                await Pump(window, () => messages.Any(IsScaledPlacement));
                var preview = messages.First(IsScaledPlacement);
                bool IsScaledPlacement(PresentationMessage message) => message.Packet is { } candidate
                    && ReferenceEquals(candidate.Images, oldPacket.Images) && candidate.Destination != oldPacket.Destination;
                Assert.Empty(preview.Packet!.Overlay!.Overlays);
                Assert.Null(preview.Packet.WheelOverlay);
                Assert.Same(old, handler.HitEvidence);

                var pointer = new Pointer(104, PointerType.Mouse, true);
                Press(map, window, pointer, point);
                Release(map, window, pointer, point);
                Assert.Empty(clicks);
                foreach (var message in messages.TakeWhile(m => !ReferenceEquals(m.Packet, preview.Packet)))
                    handler.Apply(message);
                Assert.True(handler.Apply(preview));
                Assert.False(handler.Apply(new PresentationMessage(oldPacket.Stamp, oldPacket)));
                using var surface = SKSurface.Create(new SKImageInfo(400, 300))!;
                if (drawPreview) Assert.True(handler.Render(surface.Canvas));
                Dispatcher.UIThread.RunJobs();
                var queued = Assert.Single(clicks);
                Assert.Empty(queued.Overlays);
                Assert.Equal(old.Location(point.X, point.Y), queued.Location);
                if (!drawPreview) return;

                var packet = preview.Packet;
                var displayed = Assert.IsType<DisplayedMapHitEvidence>(handler.HitEvidence);
                Assert.Equal(packet.Stamp, displayed.Stamp);
                var src = packet.Source.ToSkia();
                var dst = packet.Destination.ToSkia();
                var imageX = src.Left + (point.X - dst.Left) * src.Width / dst.Width;
                var imageY = src.Top + (point.Y - dst.Top) * src.Height / dst.Height;
                var expected = old.Location(
                    (imageX - oldPacket.Source.X) * oldPacket.Destination.Width / oldPacket.Source.Width,
                    (imageY - oldPacket.Source.Y) * oldPacket.Destination.Height / oldPacket.Source.Height);
                Press(map, window, pointer, point);
                Release(map, window, pointer, point);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, clicks.Count);
                Assert.Empty(clicks[1].Overlays);
                Assert.Equal(expected.Longitude, clicks[1].Location.Longitude, 12);
                Assert.Equal(expected.Latitude, clicks[1].Location.Latitude, 12);

                adapter.AllowFrameCandidateAcquisitionForTesting = null;
                map.RequestAdapterInvalidate();
                var previewIndex = messages.IndexOf(preview);
                int formalIndex = -1;
                await Pump(window, () => (formalIndex = messages.FindIndex(previewIndex + 1, m =>
                    m.Packet is { IsWheelPreview: false, RasterLocation: null, HitTicket: { } ticket } packet
                    && packet.Position.Zoom == model.Snapshot.Camera.Zoom
                    && ticket.Epoch == handler.HitEpoch && ticket.Supports(packet))) >= 0);
                // Draw that packet before delivering any later messages, as the
                // compositor is allowed to draw between message deliveries.
                for (int i = previewIndex + 1; i < formalIndex; i++) handler.Apply(messages[i]);
                var formal = messages[formalIndex];
                Assert.True(handler.Apply(formal));
                Assert.True(handler.Render(surface.Canvas));
                var current = Assert.IsType<DisplayedMapHitEvidence>(handler.HitEvidence);
                Assert.Equal(formal.Stamp, current.Stamp);
                var location = current.Location(point.X, point.Y);
                Assert.NotEqual(old.Location(point.X, point.Y), location);
                Press(map, window, pointer, point);
                Release(map, window, pointer, point);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(3, clicks.Count);
                var next = clicks[2];
                Assert.Empty(next.Overlays);
                Assert.Equal(location, next.Location);
            }
            finally { map.PresentationMessageSinkForTesting = null; window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WheelAndDoubleClickHitTheActuallyDrawnScaledMarker(bool doubleClick) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 4 };
            var window = WindowFor(map);
            var model = map.Map;
            var messages = new List<PresentationMessage>();
            var clicks = new List<MapClickedEventArgs>();
            model.Clicked += (_, args) => clicks.Add(args);
            var marker = new MapMarker("pin", default, Fill, 16);
            var anchor = new Point(82, 71);
            try
            {
                model.AddOverlay(marker);
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => Ids(model).SequenceEqual(["pin"])
                    && map.AdapterFrameLifetimeForTesting?.HasReadyImages == true);
                var handler = map.CompositionHandlerForTesting!;
                var old = handler.HitEvidence!;
                var basis = map.CompositionPacketForTesting!;
                map.StyleEntryAdapterForTesting!.AllowFrameCandidateAcquisitionForTesting = static () => false;
                map.PresentationMessageSinkForTesting = messages.Add;
                if (doubleClick)
                {
                    var mouse = new Pointer(107, PointerType.Mouse, true);
                    Press(map, window, mouse, anchor, clickCount: 2);
                    Release(map, window, mouse, anchor);
                }
                else Assert.True(map.ApplyWheelForTesting(1, anchor));
                await Pump(window, () => messages.Any(m => m.Packet?.WheelOverlay is not null));
                var preview = messages.First(m => m.Packet?.WheelOverlay is not null);
                var packet = preview.Packet!;
                var scale = packet.WheelOverlay!.Value;
                var moved = new Point(Center.X * scale.ScaleX + scale.X, Center.Y * scale.ScaleY + scale.Y);
                Assert.InRange(moved.X, 0, 399);
                Assert.InRange(moved.Y, 0, 299);
                foreach (var message in messages.Take(messages.IndexOf(preview) + 1)) handler.Apply(message);
                Assert.Same(old, handler.HitEvidence);
                Assert.Same(marker, Assert.Single(model.HitTest(Center.X, Center.Y)));
                Assert.Empty(model.HitTest(moved.X, moved.Y));

                using var surface = SKSurface.Create(new SKImageInfo(400, 300))!;
                Assert.True(handler.Render(surface.Canvas));
                var pixel = surface.PeekPixels().GetPixelColor((int)moved.X, (int)moved.Y);
                Assert.Equal(new SKColor(244, 222, 30), pixel);
                Assert.Same(marker, Assert.Single(model.HitTest(moved.X, moved.Y)));
                Assert.Empty(model.HitTest(Center.X, Center.Y));
                var edge = moved.X + 8 * scale.ScaleX;
                Assert.Same(marker, Assert.Single(model.HitTest(edge + 3.5, moved.Y, 4)));
                Assert.Empty(model.HitTest(edge + 4.5, moved.Y, 4));

                var mousePoint = new Point(edge + 3.5, moved.Y);
                var pointer = new Pointer(108, PointerType.Mouse, true);
                Press(map, window, pointer, mousePoint);
                Release(map, window, pointer, mousePoint);
                Dispatcher.UIThread.RunJobs();
                Assert.Same(marker, Assert.Single(Assert.Single(clicks).Overlays));
                var src = packet.Source.ToSkia();
                var dst = packet.Destination.ToSkia();
                var imageX = src.Left + (mousePoint.X - dst.Left) * src.Width / dst.Width;
                var imageY = src.Top + (mousePoint.Y - dst.Top) * src.Height / dst.Height;
                var expected = old.Location(
                    (imageX - basis.Source.X) * basis.Destination.Width / basis.Source.Width,
                    (imageY - basis.Source.Y) * basis.Destination.Height / basis.Source.Height);
                Assert.Equal(expected.Longitude, clicks[0].Location.Longitude, 10);
                Assert.Equal(expected.Latitude, clicks[0].Location.Latitude, 10);

                var touchPoint = new Point(edge + 11.5, moved.Y);
                var finger = new Pointer(109, PointerType.Touch, true);
                Press(map, window, finger, touchPoint);
                Release(map, window, finger, touchPoint);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, clicks.Count);
                Assert.Same(marker, Assert.Single(clicks[1].Overlays));
                var outside = new Point(moved.X, moved.Y + 8 * scale.ScaleY + 12.5);
                Press(map, window, finger, outside);
                Release(map, window, finger, outside);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(3, clicks.Count);
                Assert.Empty(clicks[2].Overlays);
            }
            finally { map.PresentationMessageSinkForTesting = null; window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task LateWheelPreviewCannotReplaceNewerDrawnHitEvidence() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl();
            var window = WindowFor(map);
            var originalHook = PresentationRenderer.AfterMapForTesting;
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Task<bool>? draw = null;
            try
            {
                map.Map.AddOverlay(Pin("pin"));
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => Ids(map.Map).SequenceEqual(["pin"]));
                var handler = map.CompositionHandlerForTesting!;
                var basis = handler.WheelOverlayBasis!;
                map.PresentationMessageSinkForTesting = _ => { };
                var ticket = new DisplayedHitTicket(handler.HitEpoch, true);
                var scaled = basis with
                {
                    Stamp = basis.Stamp with { Revision = basis.Stamp.Revision + 1 },
                    HitTicket = ticket,
                    IsWheelPreview = true,
                    WheelOverlay = new(1, 1.5f, 1.5f, -60, -45),
                };
                ticket.Bind(scaled);
                Assert.True(handler.Apply(new PresentationMessage(scaled.Stamp, scaled)));
                var drawThread = 0;
                PresentationRenderer.AfterMapForTesting = () =>
                {
                    if (Environment.CurrentManagedThreadId != Volatile.Read(ref drawThread)) return;
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                };
                draw = Task.Run(() =>
                {
                    Volatile.Write(ref drawThread, Environment.CurrentManagedThreadId);
                    using var surface = SKSurface.Create(new SKImageInfo(400, 300));
                    return handler.Render(surface.Canvas);
                });
                await Pump(window, () => entered.IsSet);

                var nextTicket = new DisplayedHitTicket(handler.HitEpoch, true);
                var normal = basis with
                {
                    Stamp = scaled.Stamp with { Revision = scaled.Stamp.Revision + 1 },
                    HitTicket = nextTicket,
                };
                nextTicket.Bind(normal);
                Assert.True(handler.Apply(new PresentationMessage(normal.Stamp, normal)));
                using var current = SKSurface.Create(new SKImageInfo(400, 300));
                Assert.True(handler.Render(current.Canvas));
                Assert.Equal(normal.Stamp, handler.HitEvidence?.Stamp);
                release.Set();
                Assert.True(await draw);
                Assert.Equal(normal.Stamp, handler.HitEvidence?.Stamp);
            }
            finally
            {
                release.Set();
                if (draw is not null) await draw;
                PresentationRenderer.AfterMapForTesting = originalHook;
                map.PresentationMessageSinkForTesting = null;
                window.Close();
                await map.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ResizeOrStyleChangeDropsQueuedClick(bool changeStyle) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl();
            var window = WindowFor(map);
            await using var replacement = changeStyle
                ? await MapStyle.Parse(Background.Replace("#123456", "#abcdef")).BuildContentAsync(default)
                : null;
            var clicks = new List<MapClickedEventArgs>();
            map.Map.Clicked += (_, args) => clicks.Add(args);
            try
            {
                map.Map.AddOverlay(Pin("pin"));
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => Ids(map.Map).SequenceEqual(["pin"]));
                var pointer = new Pointer(110, PointerType.Mouse, true);
                Press(map, window, pointer, Center);
                Release(map, window, pointer, Center);
                Assert.Empty(clicks);
                if (replacement is not null) map.Map.SetContent(replacement.Content);
                else map.Arrange(new Rect(0, 0, 380, 300));
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(clicks);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LateWheelResultDrawsHeldMapThroughTheExpectedCompositionPath(bool overlays) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 14.75 };
            var window = new Window { Width = 400, Height = 300, Content = map };
            var model = map.Map;
            var messages = new List<PresentationMessage>();
            try
            {
                if (overlays)
                    model.AddOverlay(new MapMarker("pin", default, Fill,
                        new MapMarkerIcon(Png(8, 8, SKColors.Green), 14, 14), null));
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.CompositionHandlerForTesting?.HitEvidence is not null
                    && map.AdapterFrameLifetimeForTesting?.HasReadyImages == true);
                var basis = map.CompositionPacketForTesting!;
                var handler = map.CompositionHandlerForTesting!;
                var adapter = map.StyleEntryAdapterForTesting!;
                Assert.Equal(14.75, basis.Position.Zoom);
                if (overlays) Assert.Same(basis.Images, handler.WheelOverlayBasis?.Images);
                var imageInfo = new SKImageInfo(400, 300);
                var initialCenter = new Point(200, 150);
                var anchor = new Point(170, 120);
                var ground = new SKColor(0x12, 0x34, 0x56);
                using (var initialSurface = SKSurface.Create(imageInfo)!)
                {
                    initialSurface.Canvas.Clear(SKColors.Magenta);
                    Assert.True(handler.Render(initialSurface.Canvas));
                    using var initial = initialSurface.Snapshot();
                    using var pixels = SKBitmap.FromImage(initial);
                    Assert.Equal(overlays ? SKColors.Green : ground, pixels.GetPixel((int)initialCenter.X, (int)initialCenter.Y));
                }
                map.PresentationMessageSinkForTesting = messages.Add;
                adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
                var input = adapter.InputSequenceForTesting + 1;
                var forcedApply = false;
                var earlySends = 0;
                map.BeforeWheelEarlyImageSendForTesting = () => earlySends++;
                model.BeforeInputOriginNotificationForTesting = result =>
                {
                    if (result.InputSequence != input || result.Outcome != MapInputOriginOutcome.Changed) return;
                    var applied = model.Snapshot;
                    Assert.Equal(input, applied.InputOriginSequence);
                    Assert.Equal(15, applied.Camera.Zoom);
                    adapter.ApplyAsync(applied, CancellationToken.None).GetAwaiter().GetResult();
                    Assert.Same(applied, adapter.SnapshotForTesting);
                    Assert.DoesNotContain(messages, m => m.Packet?.Position.Zoom == 15);
                    forcedApply = true;
                };
                Assert.True(map.ApplyWheelForTesting(1, anchor));
                Assert.True(forcedApply);
                model.BeforeInputOriginNotificationForTesting = null;
                using (var target = new RenderTargetBitmap(new PixelSize(400, 300)))
                using (var drawing = target.CreateDrawingContext())
                    map.Render(drawing);
                var preview = Assert.IsType<PresentationPacket>(map.CompositionPacketForTesting);
                Assert.Equal(15, preview.Position.Zoom);
                Assert.Equal(overlays, preview.WheelOverlay is not null);
                Assert.Equal(overlays ? 1 : 0, earlySends);
                Assert.Same(basis.Images, preview.Images);
                if (overlays)
                {
                    Assert.Equal(input, preview.WheelOverlay?.Input);
                    Assert.Same(basis.OverlayPlan, preview.OverlayPlan);
                }
                // Zoom about the input anchor, independently of the preview's
                // placement. Compare its actual mapping and sample these same
                // independently calculated coordinates on a fresh surface.
                var magnification = Math.Pow(2, 15 - 14.75);
                var expectedX = anchor.X + (initialCenter.X - anchor.X) * magnification;
                var expectedY = anchor.Y + (initialCenter.Y - anchor.Y) * magnification;
                var priorX = basis.Source.X + basis.Source.Width * initialCenter.X / imageInfo.Width;
                var priorY = basis.Source.Y + basis.Source.Height * initialCenter.Y / imageInfo.Height;
                var actualX = preview.Destination.X + (priorX - preview.Source.X) * preview.Destination.Width / preview.Source.Width;
                var actualY = preview.Destination.Y + (priorY - preview.Source.Y) * preview.Destination.Height / preview.Source.Height;
                Assert.Equal(expectedX, actualX, precision: 5);
                Assert.Equal(expectedY, actualY, precision: 5);
                foreach (var message in messages) handler.Apply(message);
                using var currentSurface = SKSurface.Create(imageInfo)!;
                currentSurface.Canvas.Clear(SKColors.Cyan);
                Assert.True(handler.Render(currentSurface.Canvas));
                using var image = currentSurface.Snapshot();
                using var updated = SKBitmap.FromImage(image);
                Assert.Equal(overlays ? SKColors.Green : ground, updated.GetPixel((int)expectedX, (int)expectedY));
                Assert.Equal(ground, updated.GetPixel((int)expectedX, (int)expectedY - 24));
            }
            finally
            {
                model.BeforeInputOriginNotificationForTesting = null;
                map.PresentationMessageSinkForTesting = null;
                window.Close();
                await map.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1, false, true)]
    [InlineData(-1, false, true)]
    [InlineData(1, true, true)]
    [InlineData(1, true, false)]
    public Task WheelOverlayPreviewKeepsRasterAndReusesDrawnPlan(int direction, bool fractionalDpi, bool overlays) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 14.75, UseLayoutRounding = !fractionalDpi };
            var window = new Window
            {
                Width = fractionalDpi ? 401.25 : 401, Height = fractionalDpi ? 300.5 : 300,
                UseLayoutRounding = !fractionalDpi, Content = map,
            };
            var model = map.Map;
            var messages = new List<PresentationMessage>();
            try
            {
                var icon = new MapMarkerIcon(Png(8, 8, SKColors.Green), 14, 14);
                var label = new MapMarkerText("A", new(255, 20, 20, 255), 14);
                if (overlays) model.AddOverlay(new MapMarker("pin", default, Fill, icon, label, diameter: 18));
                window.Show();
                if (fractionalDpi) window.SetRenderScaling(1.75);
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.CompositionHandlerForTesting?.HitEvidence is not null
                    && map.AdapterFrameLifetimeForTesting?.HasReadyImages == true);
                var handler = map.CompositionHandlerForTesting!;
                var basis = map.CompositionPacketForTesting!;
                var dpi = (float)basis.Position.DeviceScale;
                Assert.Equal(fractionalDpi ? 1.75f : 1, dpi);
                var width = basis.Position.LogicalSize.Width;
                var height = basis.Position.LogicalSize.Height;
                var info = new SKImageInfo((int)Math.Ceiling(width * dpi), (int)Math.Ceiling(height * dpi));
                var adapter = map.StyleEntryAdapterForTesting!;
                map.PresentationMessageSinkForTesting = messages.Add;
                adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
                var earlySends = 0;
                map.BeforeWheelEarlyImageSendForTesting = () => earlySends++;
                PresentationPacket? previous = null;
                for (int i = 0; i < 2; i++)
                {
                    Assert.True(map.ApplyWheelForTesting(direction, new Point(170, 120)));
                    var prior = previous;
                    try
                    {
                        await Pump(window, () => map.CompositionPacketForTesting is { } next
                            && (!overlays || next.IsWheelPreview)
                            && next.Position.Zoom != (prior ?? basis).Position.Zoom);
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException(
                            $"step={i} basisZoom={basis.Position.Zoom} liveZoom={map.Zoom} model={model.Snapshot.Camera.Zoom} adapter={adapter.SnapshotForTesting?.Camera.Zoom} seq={adapter.InputSequenceForTesting} early={earlySends} messages={string.Join(';', messages.Select(m => (m.Stamp,m.Packet?.Position.Zoom,m.Packet?.WheelOverlay)))} state={map.CompositionPacketForTesting?.WheelOverlay}", ex);
                    }
                    var preview = map.CompositionPacketForTesting!;
                    Assert.Same(basis.Images, preview.Images);
                    if (overlays)
                    {
                        Assert.Same(basis.OverlayPlan, preview.OverlayPlan);
                        var placement = Assert.IsType<WheelOverlayTransform>(preview.WheelOverlay);
                        if (fractionalDpi) Assert.NotEqual(placement.ScaleX, placement.ScaleY);
                    }
                    else
                    {
                        Assert.Null(preview.WheelOverlay);
                        Assert.Null(handler.WheelOverlayBasis);
                    }
                    Assert.NotEqual(previous?.Destination ?? basis.Destination, preview.Destination);
                    Assert.DoesNotContain(messages, message => message.Packet is null);
                    foreach (var message in messages) handler.Apply(message);
                    messages.Clear();
                    using var surface = SKSurface.Create(info);
                    surface.Canvas.Scale(dpi);
                    Assert.True(handler.Render(surface.Canvas));
                    using var image = surface.Snapshot();
                    using var pixels = SKBitmap.FromImage(image);
                    var x = preview.Destination.X + (basis.Source.X + basis.Source.Width / 2 - preview.Source.X)
                        * preview.Destination.Width / preview.Source.Width;
                    var y = preview.Destination.Y + (basis.Source.Y + basis.Source.Height / 2 - preview.Source.Y)
                        * preview.Destination.Height / preview.Source.Height;
                    Assert.Equal(overlays ? SKColors.Green : new SKColor(0x12, 0x34, 0x56),
                        pixels.GetPixel((int)(x * dpi), (int)(y * dpi)));
                    Assert.Equal(new SKColor(0x12, 0x34, 0x56), pixels.GetPixel((int)(x * dpi), (int)((y - 24) * dpi)));
                    if (overlays) Assert.Contains(Enumerable.Range((int)((x + 8) * dpi), (int)(48 * dpi))
                        .SelectMany(px => Enumerable.Range((int)((y - 16) * dpi), (int)(32 * dpi))
                            .Select(py => pixels.GetPixel(px, py))),
                        color => color.Red > 160 && color.Green < 85 && color.Blue < 85);
                    Assert.Equal(overlays ? new[] { "pin" } : Array.Empty<string>(), Ids(model, x, y));
                    previous = preview;
                }
                if (overlays && fractionalDpi)
                {
                    var input = adapter.InputSequenceForTesting;
                    model.SetCamera(new MapCamera(new LngLat(1, 1), model.Snapshot.Camera.Zoom));
                    Assert.Null(model.Snapshot.InputOriginSequence);
                    await Pump(window, () => ReferenceEquals(adapter.SnapshotForTesting, model.Snapshot)
                        && map.CompositionPacketForTesting is { WheelOverlay: null });
                    Assert.Equal(input, adapter.InputSequenceForTesting);
                    messages.Clear();
                }
                adapter.AllowFrameCandidateAcquisitionForTesting = null;
                map.RequestAdapterInvalidate();
                await Pump(window, () => messages.Any(m => m.Packet?.HitTicket?.Supports(m.Packet) == true));
                foreach (var message in messages) handler.Apply(message);
                using var full = SKSurface.Create(info);
                full.Canvas.Scale(dpi);
                Assert.True(handler.Render(full.Canvas));
                if (overlays) Assert.NotNull(handler.HitEvidence);
                else Assert.Null(handler.WheelOverlayBasis);
                Assert.Null(map.CompositionPacketForTesting!.WheelOverlay);
            }
            finally { map.PresentationMessageSinkForTesting = null; window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NewPacketDoesNotPublishHitsUntilFullCompositionRedraw(bool fractionalDeviceEdges) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var map = new MapControl { Zoom = 2 };
        var window = new Window { Width = 1280, Height = 800, Content = map };
        var model = map.Map;
        var center = new Point(640, 400);
        var inDirty = new Point(1150, 786);
        var messages = new List<PresentationMessage>();
        var clicks = new List<MapClickedEventArgs>();
        model.Clicked += (_, e) => clicks.Add(e);
        try
        {
            var icon = new MapMarkerIcon(Png(8, 8, SKColors.Green), 14, 14);
            model.AddOverlay(new MapMarker("old", default, Fill, icon, null));
            window.Show();
            if (fractionalDeviceEdges) window.SetRenderScaling(1.75);
            map.SetMapStyle(MapStyle.Parse(Background));
            await Pump(window, () => Ids(model, center.X, center.Y).SequenceEqual(["old"]));
            var handler = map.CompositionHandlerForTesting!;
            var old = Assert.IsType<DisplayedMapHitEvidence>(handler.HitEvidence);
            Assert.True(handler.WheelOverlayBasis?.MarkerImages?.ContainsKey(icon));
            map.PresentationMessageSinkForTesting = messages.Add;
            model.ReplaceOverlays([Pin("new"), new MapMarker("dirty", old.Location(inDirty.X, inDirty.Y), Fill)]);
            await Pump(window, () => messages.Any(m => m.Packet?.HitTicket?.Supports(m.Packet) == true
                && m.Packet.Overlay?.Overlays.Any(o => o.Id == "dirty") == true));
            foreach (var message in messages) handler.Apply(message);
            // In the second case the transformed right edge is 2240.1875,
            // and Skia's hard clip actually paints only through pixel 2239.
            // Strip one additional device column in the dirty draw.
            var scale = fractionalDeviceEdges ? 1.75f : 1f;
            Assert.Equal((double)scale, old.Viewport.Metrics.DeviceScale);
            var width = (int)(1280 * scale);
            var height = (int)(800 * scale);
            using var partial = SKSurface.Create(new SKImageInfo(width, height));
            partial.Canvas.ClipRect(fractionalDeviceEdges
                ? SKRect.Create(0, 0, width - 1, height) : SKRect.Create(1025, 775, 255, 25));
            Transform(partial.Canvas);
            Assert.True(handler.Render(partial.Canvas));
            Assert.Null(handler.RawWheelOverlayBasisForTesting);
            Assert.Null(handler.HitEvidence);
            Assert.Empty(Ids(model, inDirty.X, inDirty.Y));
            Assert.Empty(Ids(model, center.X, center.Y));
            var mouse = new Pointer(102, PointerType.Mouse, true);
            Press(map, window, mouse, inDirty);
            Release(map, window, mouse, inDirty);
            Press(map, window, mouse, center);
            Release(map, window, mouse, center);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(clicks);

            using var full = SKSurface.Create(new SKImageInfo(width, height));
            Transform(full.Canvas);
            Assert.True(handler.Render(full.Canvas));
            Assert.NotEqual(old.Stamp, handler.HitEvidence?.Stamp);
            Assert.Equal(new[] { "dirty" }, Ids(model, inDirty.X, inDirty.Y));
            Assert.Equal(new[] { "new" }, Ids(model, center.X, center.Y));

            void Transform(SKCanvas canvas)
            {
                if (!fractionalDeviceEdges) return;
                canvas.Translate(0.1875f, 0.1875f);
                canvas.Scale(scale);
            }
        }
        finally { map.PresentationMessageSinkForTesting = null; window.Close(); await map.DisposeAsync(); }
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task PartialCompositionRedrawPaintsInsideClipAndKeepsFullMapClickEvidence() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl { Zoom = 2 };
            var window = new Window { Width = 1280, Height = 800, Content = map };
            var model = map.Map;
            var stateChanges = new List<MapLoadState>();
            map.Map.LoadStateChanged += (_, e) => stateChanges.Add(e.State);
            var clicks = new List<MapClickedEventArgs>();
            model.Clicked += (_, e) => clicks.Add(e);
            try
            {
                var viewport = new ViewportSnapshot(new CameraState(WebMercator.Project(default), 2, 0, Insets.Zero),
                    new ViewportMetrics(new SizeD(1280, 800), 1));
                var projector = new ScreenProjector(viewport);
                var dirtyMarker = WebMercator.Unproject(projector.Unproject(new(1150, 786)));
                model.ReplaceOverlays([Pin("center"), new MapMarker("dirty", dirtyMarker, Fill, diameter: 14)]);
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                var center = new Point(640, 400);
                await Pump(window, () => map.Map.LoadState == MapLoadState.Loaded
                    && Ids(model, center.X, center.Y).SequenceEqual(["center"]));
                var handler = map.CompositionHandlerForTesting!;
                using var full = SKSurface.Create(new SKImageInfo(1280, 800));
                Assert.True(handler.Render(full.Canvas));
                var evidence = handler.HitEvidence!;
                Assert.Equal(SKRect.Create(0, 0, 1280, 800), evidence.Clip);

                using var partial = SKSurface.Create(new SKImageInfo(1280, 800));
                partial.Canvas.Clear(SKColors.Magenta);
                partial.Canvas.ClipRect(SKRect.Create(1025, 775, 255, 25));
                Assert.True(handler.Render(partial.Canvas));
                Assert.Same(evidence, handler.HitEvidence);
                using var image = partial.Snapshot();
                using var pixels = SKBitmap.FromImage(image);
                Assert.Equal(new SKColor(Fill.Red, Fill.Green, Fill.Blue, Fill.Alpha), pixels.GetPixel(1150, 786));
                Assert.Equal(SKColors.Magenta, pixels.GetPixel(640, 400));
                Assert.Equal(new[] { "center" }, Ids(model, center.X, center.Y));
                MouseClick(window, center, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("center", Assert.Single(Assert.Single(clicks).Overlays).Id);
                Assert.Equal(MapLoadState.Loaded, map.Map.LoadState);
                Assert.DoesNotContain(MapLoadState.Failed, stateChanges);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task OwnedMapModelOverlaysSurviveFirstStyleReplacementAndUriClear() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var map = new MapControl();
        var window = WindowFor(map);
        var model = map.Map;
        using var http = new HttpClient(new HttpFixture(Background));
        var pin = Pin("pin");
        try
        {
            Assert.Same(model, map.Map);
            Assert.False(model.Snapshot.IsRunning);
            Assert.Equal(0, model.Snapshot.Viewport.Width);
            model.AddOverlay(Pin("old"));
            model.ReplaceOverlays([pin]);
            Assert.Empty(model.HitTest(0, 0));
            map.StyleLoadOptions = new() { HttpClient = http };
            window.Show();
            map.StyleUri = UriA;
            await Pump(window, () => map.Map.LoadState == MapLoadState.Loaded && Ids(model).SequenceEqual(["pin"]));
            Assert.Same(pin, Assert.Single(model.HitTest(Center.X, Center.Y)));
            map.StyleUri = UriB;
            await Pump(window, () => map.LoadState == MapLoadState.Loaded && Ids(model).SequenceEqual(["pin"]));
            map.StyleUri = null;
            Assert.Null(map.Map.LoadState);
            Assert.Same(model, map.Map);
            Assert.Same(pin, Assert.Single(model.HitTest(Center.X, Center.Y)));
        }
        finally { window.Close(); await map.DisposeAsync(); }
    });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FirstStyleWaitsForPositiveViewportBeforeStarting(bool clearWhileParked) => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var map = new MapControl { Width = 400 };
        var window = WindowFor(map);
        var model = map.Map;
        model.AddOverlay(Pin("prestart"));
        var transport = new HttpFixture(WithTiles);
        using var http = new HttpClient(transport);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        map.BeforeStyleEntryPublicationForTesting = async _ => { entered.TrySetResult(); await release.Task; };
        try
        {
            map.StyleLoadOptions = new() { HttpClient = http };
            window.Show();
            map.StyleUri = UriA;
            await Pump(window, () => entered.Task.IsCompleted);
            map.Width = 0;
            await Pump(window, () => map.Bounds.Width == 0);
            release.SetResult();
            await Pump(window, () => map.StyleEntryWaitingForViewportForTesting && map.StyleEntryPendingWorkForTesting == 0);
            Assert.False(model.Snapshot.IsRunning);
            Assert.Null(model.Snapshot.Content);
            Assert.Null(map.AdapterAcceptedSnapshotForTesting);
            Assert.Equal(0, transport.TileRequests);
            Assert.Equal(MapLoadState.Loading, map.Map.LoadState);
            if (clearWhileParked)
            {
                map.StyleUri = null;
                Assert.False(map.StyleEntryWaitingForViewportForTesting);
            }
            map.Width = 400;
            if (clearWhileParked)
            {
                await Pump(window, () => map.Bounds.Width == 400 && map.StyleEntryPendingWorkForTesting == 0);
                Assert.Null(map.Map.LoadState);
                Assert.False(model.Snapshot.IsRunning);
                Assert.Equal(0, transport.TileRequests);
                Assert.Equal("prestart", Assert.Single(model.Snapshot.Overlays).Id);
                return;
            }
            await Pump(window, () => map.Map.LoadState == MapLoadState.Loaded && Ids(model).SequenceEqual(["prestart"]));
            Assert.True(model.Snapshot.IsRunning);
            Assert.Equal(400, model.Snapshot.Viewport.Width);
            Assert.Same(model, map.Map);
            Assert.Equal(1, transport.StyleRequests);
        }
        finally { release.TrySetResult(); window.Close(); await map.DisposeAsync(); }
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task HitTestMatchesActuallyDrawnOrderAndFixedExpectedIds() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var map = new MapControl { Zoom = 2 };
        var window = WindowFor(map);
        var model = map.Map;
        var messages = new List<PresentationMessage>();
        try
        {
            var projector = new ScreenProjector(new ViewportSnapshot(
                new CameraState(WebMercator.Project(default), 2, 0, Insets.Zero), new(new(400, 300), 1)));
            LngLat At(double x, double y) => WebMercator.Unproject(projector.Unproject(new(x, y)));
            model.ReplaceOverlays([
                new MapPolygon("area", [new(-4, -4), new(4,-4), new(4,4), new(-4,4)], [], Fill),
                new MapPolygon("holed", [new(-4, 4), new(4,4), new(4,12), new(-4,12)],
                    [[new(-1,7), new(1,7), new(1,9), new(-1,9)]], Fill),
                new MapPolyline("road", [new(-4,0), new(4,0)], Fill, 4, lineCap: MapOverlayLineCap.Butt),
                Pin("pin-a"), Pin("pin-b"), new MapMarker("hidden", default, Fill, isVisible:false),
                new MapMarker("outside", new(100,0), Fill),
                new MapMarker("edge", At(397, 100), Fill, diameter: 4),
                new MapMarker("beyond-edge", At(404, 100), Fill, diameter: 2)]);
            window.Show();
            map.PresentationMessageSinkForTesting = messages.Add;
            map.SetMapStyle(MapStyle.Parse(Background));
            await Pump(window, () => messages.Any(m => m.Packet?.HitTicket?.Supports(m.Packet) == true));
            var handler = map.CompositionHandlerForTesting!;
            foreach (var message in messages) handler.Apply(message);
            var drawn = new List<string>();
            var oldHooks = SkiaOverlayRenderer.HooksForTesting;
            try
            {
                SkiaOverlayRenderer.HooksForTesting = new() { ItemDrawn = drawn.Add };
                using var surface = SKSurface.Create(new SKImageInfo(400,300));
                Assert.True(handler.Render(surface.Canvas));
            }
            finally { SkiaOverlayRenderer.HooksForTesting = oldHooks; }
            Assert.Equal(new[] { "area", "holed", "road", "pin-a", "pin-b", "outside", "edge", "beyond-edge" }, drawn);
            Assert.Equal(new[] { "pin-b", "pin-a", "road", "area" }, Ids(model));
            Assert.Equal(new[] { "area" }, Ids(model, 200, 163));
            Assert.Equal(new[] { "pin-b", "pin-a", "area" }, Ids(model, 200, 160, 1));
            Assert.Empty(Ids(model, 2, 2));
            Assert.Empty(Ids(model, 410, 150, 512));
            var evidence = handler.HitEvidence!;
            var hole = (ProjectedPolygon)evidence.Drawn.Single(d => d.Item.Source.Id == "holed").Item;
            var holeY = hole.Holes[0].Average(p => p.Y);
            Assert.DoesNotContain("holed", Ids(model, 200, holeY));
            Assert.Contains("holed", Ids(model, hole.Holes[0].Max(p => p.X) + 1, holeY));
            var road = (ProjectedLine)evidence.Drawn.Single(d => d.Item.Source.Id == "road").Item;
            var end = road.Points.Max(p => p.X);
            Assert.Contains("road", Ids(model, end - 1, 150));
            Assert.DoesNotContain("road", Ids(model, end + 1, 150));
            Assert.Equal(new[] { "edge" }, Ids(model, 399, 100, 8));
            Assert.Empty(Ids(model, 401, 100, 8));
        }
        finally { map.PresentationMessageSinkForTesting = null; window.Close(); await map.DisposeAsync(); }
    });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task HitTestKeepsOldDrawUntilCurrentCameraOrOverlayDraw(bool changeCamera) => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var map = new MapControl { Zoom = 2 };
        var window = WindowFor(map);
        var model = map.Map;
        var messages = new List<PresentationMessage>();
        try
        {
            model.AddOverlay(Pin("old"));
            window.Show();
            map.SetMapStyle(MapStyle.Parse(Background));
            await Pump(window, () => Ids(model).SequenceEqual(["old"]));
            var handler = map.CompositionHandlerForTesting!;
            var old = Assert.IsType<DisplayedMapHitEvidence>(handler.HitEvidence);
            map.PresentationMessageSinkForTesting = messages.Add;
            if (changeCamera) map.Center = new(15, 0);
            else model.ReplaceOverlays([Pin("new")]);
            await Pump(window, () => messages.Any(m => m.Packet?.HitTicket?.Supports(m.Packet) == true));
            Assert.Equal(old.Stamp, handler.HitEvidence?.Stamp);
            Assert.Equal(new[] { "old" }, Ids(model));
            foreach (var message in messages) handler.Apply(message);
            using var surface = SKSurface.Create(new SKImageInfo(400,300));
            Assert.True(handler.Render(surface.Canvas));
            Assert.NotSame(old, handler.HitEvidence);
            Assert.Equal(changeCamera ? [] : new[] { "new" }, Ids(model));
        }
        finally { map.PresentationMessageSinkForTesting = null; window.Close(); await map.DisposeAsync(); }
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task LateDrawCannotRestoreClickEvidenceAfterInvalidation() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var map = new MapControl();
        var window = WindowFor(map);
        var model = map.Map;
        var messages = new List<PresentationMessage>();
        var oldHook = PresentationRenderer.AfterMapForTesting;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task<bool>? draw = null;
        try
        {
            model.AddOverlay(Pin("old"));
            window.Show();
            map.PresentationMessageSinkForTesting = messages.Add;
            map.SetMapStyle(MapStyle.Parse(Background));
            await Pump(window, () => messages.Any(m => m.Packet?.HitTicket?.Supports(m.Packet) == true));
            var handler = map.CompositionHandlerForTesting!;
            foreach (var message in messages) handler.Apply(message);
            messages.Clear();
            int drawThread = 0;
            PresentationRenderer.AfterMapForTesting = () =>
            {
                if (Environment.CurrentManagedThreadId != Volatile.Read(ref drawThread)) return;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            };
            draw = Task.Run(() =>
            {
                Volatile.Write(ref drawThread, Environment.CurrentManagedThreadId);
                using var surface = SKSurface.Create(new SKImageInfo(400,300));
                return handler.Render(surface.Canvas);
            });
            await Pump(window, () => entered.IsSet);
            var epoch = handler.HitEpoch;
            var original = map.Bounds.Size;
            map.Arrange(new Rect(new Size(original.Width - 20, original.Height - 20)));
            Assert.True(handler.HitEpoch > epoch);
            map.Arrange(new Rect(original));
            // Keep newer messages in the sink until the old draw has finished.
            release.Set();
            Assert.True(await draw);
            Assert.Null(handler.HitEvidence);
            Assert.Empty(Ids(model));
            var clicks = 0;
            model.Clicked += (_, _) => clicks++;
            window.MouseDown(Center, MouseButton.Left);
            window.MouseUp(Center, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, clicks);
            PresentationRenderer.AfterMapForTesting = oldHook;
            model.ReplaceOverlays([Pin("current")]);
            await Pump(window, () => messages.Any(m => m.Packet?.Overlay?.Overlays.Any(o => o.Id == "current") == true));
            foreach (var message in messages) handler.Apply(message);
            using var current = SKSurface.Create(new SKImageInfo(400, 300));
            Assert.True(handler.Render(current.Canvas));
            Assert.Equal(new[] { "current" }, Ids(model));
        }
        finally
        {
            release.Set();
            if (draw is not null) await draw;
            PresentationRenderer.AfterMapForTesting = oldHook;
            map.PresentationMessageSinkForTesting = null;
            window.Close();
            await map.DisposeAsync();
        }
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ClickFollowsExistingMouseAndTouchConsumption() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var map = new MapControl();
        var window = WindowFor(map);
        var model = map.Map;
        using var http = new HttpClient(new HttpFixture(Background));
        var credit = new Uri("https://fixture.test/credits");
        var launched = new List<Uri>();
        map.AttributionLauncherForTesting = uri => { launched.Add(uri); return Task.FromResult(true); };
        map.StyleLoadOptions = new()
        {
            HttpClient = http,
            CustomAttribution = new() { Text = "Credits", Link = credit },
        };
        var clicks = new List<MapClickedEventArgs>();
        model.Clicked += (_, _) => throw new InvalidOperationException("subscriber");
        model.Clicked += (_, click) => clicks.Add(click);
        try
        {
            model.AddOverlay(Pin("pin"));
            window.Show();
            map.StyleUri = new("https://fixture.test/style.json");
            await Pump(window, () => map.AttributionHitTargetsForTesting.Count == 1
                && Ids(model).SequenceEqual(["pin"]));
            Assert.Equal(new[] { "pin" }, Ids(model));
            var target = Assert.Single(map.AttributionHitTargetsForTesting).Bounds.Center;
            var atLink = new Pointer(89, PointerType.Mouse, true);
            Press(map, window, atLink, target);
            Release(map, window, atLink, target);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(credit, Assert.Single(launched));
            Assert.Empty(clicks);
            MouseClick(window, Center, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(clicks);
            var mouse = new Pointer(90, PointerType.Mouse, true);
            Press(map, window, mouse, Center);
            Release(map, window, mouse, Center);
            await Pump(window, () => clicks.Count == 1);
            Assert.Equal("pin", Assert.Single(clicks[0].Overlays).Id);
            Assert.InRange(Math.Abs(clicks[0].Location.Latitude), 0, 1e-8);
            var point = new Point(215, 150); // 6 DIP outside the pin, only the touch default hits.
            var pointer = new Pointer(91, PointerType.Touch, true);
            Press(map, window, pointer, point);
            Release(map, window, pointer, point);
            // Ordinary ClickCount=1 from the same point, not only the existing double-click suppression.
            var synthesized = new Pointer(92, PointerType.Mouse, true);
            Press(map, window, synthesized, point);
            Release(map, window, synthesized, point);
            await Pump(window, () => clicks.Count >= 2);
            Assert.Equal(2, clicks.Count);
            Assert.Equal("pin", Assert.Single(clicks[1].Overlays).Id);
            // A mouse press clears the touch pair; send two uninterrupted taps.
            var firstTouch = new Pointer(93, PointerType.Touch, true);
            Press(map, window, firstTouch, point);
            Release(map, window, firstTouch, point);
            var secondTouch = new Pointer(94, PointerType.Touch, true);
            Press(map, window, secondTouch, point);
            Release(map, window, secondTouch, point);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, clicks.Count);
        }
        finally { window.Close(); await map.DisposeAsync(); }
    });

    private static MapMarker Pin(string id) => new(id, default, Fill, diameter:18);

    [Trait("Category", "E2E")]
    [Fact]
    public Task PressThatStopsInertiaDoesNotClick() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var clock = new ClickClock();
        var map = new MapControl(clock, clock);
        var window = WindowFor(map);
        var model = map.Map;
        var clicks = 0;
        model.Clicked += (_, _) => clicks++;
        try
        {
            model.AddOverlay(Pin("pin"));
            window.Show();
            map.SetMapStyle(MapStyle.Parse(Background));
            await Pump(window, () => Ids(model).SequenceEqual(["pin"]));
            window.MouseDown(Center, MouseButton.Left);
            clock.Advance();
            window.MouseMove(new(226, 150));
            clock.Advance();
            window.MouseMove(new(252, 150));
            window.MouseUp(new(252, 150), MouseButton.Left);
            Assert.True(map.IsPanningForTesting);
            MouseClick(window, Center, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(map.IsPanningForTesting);
            Assert.Equal(0, clicks);
        }
        finally { window.Close(); await map.DisposeAsync(); }
    });

    private sealed class ClickClock : TimeProvider, IAnimationFrameScheduler
    {
        private long _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void RequestFrame(Action<TimeSpan> callback) { }
        internal void Advance() => _now += TimeSpan.FromMilliseconds(20).Ticks;
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("drag", 0)]
    [InlineData("pinch", 0)]
    [InlineData("capture", 0)]
    [InlineData("second", 0)]
    [InlineData("non-primary", 0)]
    [InlineData("pen", 1)]
    [InlineData("empty", 1)]
    public Task ClickUsesOnlyCompletedPrimaryInput(string scenario, int expected) => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var map = new MapControl { Zoom = 2 };
        var window = WindowFor(map);
        var model = map.Map;
        var notices = new List<MapClickedEventArgs>();
        model.Clicked += (_, e) => notices.Add(e);
        try
        {
            model.AddOverlay(Pin("pin"));
            window.Show();
            map.SetMapStyle(MapStyle.Parse(Background));
            await Pump(window, () => Ids(model).SequenceEqual(["pin"]));
            var pointer = new Pointer(90, scenario switch
            {
                "pinch" => PointerType.Touch, "pen" => PointerType.Pen, _ => PointerType.Mouse,
            }, scenario != "non-primary");
            var point = scenario == "empty" ? new Point(40, 50) : Center;
            Press(map, window, pointer, point, scenario == "second" ? 2 : 1);
            switch (scenario)
            {
                case "capture":
                    pointer.Capture(null);
                    break;
                case "drag":
                    point = new Point(260, 150);
                    Move(map, window, pointer, point);
                    break;
                case "pinch":
                    var other = new Pointer(91, PointerType.Touch, false);
                    Press(map, window, other, new(260, 150));
                    Move(map, window, other, new(285, 150));
                    Release(map, window, other, new(285, 150));
                    break;
            }
            Release(map, window, pointer, point);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(expected, notices.Count);
            if (scenario == "empty") Assert.Empty(notices[0].Overlays);
            if (scenario == "pen") Assert.Equal("pin", Assert.Single(notices[0].Overlays).Id);
        }
        finally { window.Close(); await map.DisposeAsync(); }
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task OverlayOnlyMutationsKeepBaseFetchAndPrepareCounts() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var map = new MapControl();
        var window = WindowFor(map);
        var model = map.Map;
        byte[] tile = [26, 19, 120, 2, 10, 1, 118, 18, 9, 24, 1, 34, 5, 9, 128, 32, 128, 32, 40, 128, 32];
        var transport = new HttpFixture(WithTiles, tile);
        using var http = new HttpClient(transport);
        try
        {
            window.Show();
            map.SetMapStyle(MapStyle.Parse(WithTiles, options: new() { HttpClient = http }));
            await Pump(window, () => map.Map.LoadState == MapLoadState.Loaded);
            var adapter = map.StyleEntryAdapterForTesting!;
            var branch = Assert.Single(adapter.SessionForTesting.BranchesForTesting);
            var handle = branch.Handle!;
            var baseline = branch.Coordinator.CaptureWorkDiagnostics(handle)!;
            Assert.True(baseline.FetchStartCount > 0 && baseline.PrepareStartCount > 0);
            var fetched = transport.TileRequests;
            var baseImages = map.CompositionPacketForTesting!.Images;
            var initialCamera = model.Snapshot.Camera;
            var initialViewport = model.Snapshot.Viewport;
            model.AddOverlay(Pin("pin"));
            await Pump(window, () => Ids(model).SequenceEqual(["pin"]));
            await Change(() => model.UpdateOverlay(new MapMarker("pin", new(25,0), Fill)), ["pin"], []);
            await Change(() => model.UpdateOverlay(new MapMarker("pin", default, new(30,244,41,255))), ["pin"], ["pin"]);
            await Change(() => model.RemoveOverlay("pin"), [], []);
            var final = branch.Coordinator.CaptureWorkDiagnostics(handle)!;
            Assert.Same(branch, Assert.Single(adapter.SessionForTesting.BranchesForTesting));
            Assert.Same(handle, branch.Handle);
            Assert.Same(baseImages, map.CompositionPacketForTesting!.Images);
            Assert.Equal(initialCamera, model.Snapshot.Camera);
            Assert.Equal(initialViewport, model.Snapshot.Viewport);
            Assert.Equal(fetched, transport.TileRequests);
            Assert.Equal(baseline.FetchStartCount, final.FetchStartCount);
            Assert.Equal(baseline.PrepareStartCount, final.PrepareStartCount);

            async Task Change(Action action, string[] drawn, string[] hits)
            {
                var previous = map.CompositionHandlerForTesting!.HitEvidence!.Stamp;
                action();
                await Pump(window, () => map.CompositionHandlerForTesting!.HitEvidence is { } e
                    && e.Stamp != previous && e.Drawn.Select(x => x.Item.Source.Id).SequenceEqual(drawn));
                Assert.Equal(hits, Ids(model));
            }
        }
        finally { window.Close(); await map.DisposeAsync(); }
    });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MarkerTextAndPngDrawSeparatePixelsAndShareHitRegions(bool latinOnly) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl();
            var window = WindowFor(map);
            var model = map.Map;
            var previousFonts = SkiaMarkerAdornments.FontCandidatesForTesting.Value;
            var previousDecode = SkiaMarkerAdornments.DecodeStartedForTesting.Value;
            var calls = 0;
            try
            {
                var family = OperatingSystem.IsWindows() ? "Segoe UI"
                    : OperatingSystem.IsMacOS() ? "Helvetica" : "DejaVu Sans";
                if (latinOnly) SkiaMarkerAdornments.FontCandidatesForTesting.Value = [family];
                SkiaMarkerAdornments.DecodeStartedForTesting.Value = () => calls++;
                var png = Png(20, 20, SKColors.Green);
                var icon = new MapMarkerIcon(png, 32, 32);
                Array.Fill(png, (byte)0); // cannot corrupt the icon's own encoded input
                var label = new MapMarkerText(latinOnly ? "Test 7" : "東京都", new(255, 20, 20, 255), 20);
                var marker = new MapMarker("adorned", default, Fill, icon, label, diameter: 5);
                if (!latinOnly)
                {
                    using var a = SkiaMarkerAdornments.Open("Noto Sans JP");
                    using var b = SkiaMarkerAdornments.Open("Noto Sans CJK JP");
                    using var c = SkiaMarkerAdornments.Open("Yu Gothic");
                    using var d = OperatingSystem.IsMacOS() ? SkiaMarkerAdornments.Open("Hiragino Sans") : null;
                    if (a is null && b is null && c is null && d is null)
                    {
                        model.AddOverlay(Pin("previous"));
                        Assert.Throws<ArgumentException>(() => model.ReplaceOverlays([marker]));
                        Assert.Equal("previous", Assert.Single(model.Snapshot.Overlays).Id);
                        return;
                    }
                }
                model.AddOverlay(marker);
                var prepared = Assert.IsType<string>(SkiaMarkerAdornments.PreparedFamilyForTesting(label));
                if (latinOnly) Assert.Equal(family, prepared);
                using (var face = SkiaMarkerAdornments.Open(prepared))
                    Assert.All(label.Value.Select(c => face!.GetGlyph(c)), g => Assert.NotEqual(0, g));
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => Ids(model).SequenceEqual(["adorned"]));
                var packet = map.CompositionPacketForTesting!;
                using var surface = SKSurface.Create(new SKImageInfo(400, 300));
                using var lease = packet.Images.TryAcquire()!;
                PresentationRenderer.Render(packet, lease, surface.Canvas);
                using var rendered = surface.Snapshot();
                using var pixels = SKBitmap.FromImage(rendered);
                Assert.Equal(SKColors.Green, pixels.GetPixel(188, 150)); // outside the tiny circle
                Assert.Contains(Enumerable.Range(220, 65).SelectMany(x => Enumerable.Range(130, 40).Select(y => pixels.GetPixel(x,y))),
                    color => color.Red > 170 && color.Green < 90);
                Assert.Equal(new[] { "adorned" }, Ids(model, 188, 150));
                var drawn = Assert.Single(map.CompositionHandlerForTesting!.HitEvidence!.Drawn);
                Assert.Equal(new[] { "adorned" }, Ids(model, drawn.Text!.Value.MidX, drawn.Text.Value.MidY));
                Assert.Empty(Ids(model, 184, 130));
                var broken = new MapMarker("adorned", default, Fill, new MapMarkerIcon([1,2,3],12,12), null);
                Assert.Throws<ArgumentException>(() => model.UpdateOverlay(broken));
                Assert.Same(marker, Assert.Single(model.Snapshot.Overlays));
                model.UpdateOverlay(new MapMarker("adorned", default, Fill, icon, label));
                await Pump(window, () => map.CompositionHandlerForTesting?.HitEvidence?.Drawn[0].Item.Source != marker);
                Assert.Equal(1, calls);
            }
            finally
            {
                SkiaMarkerAdornments.FontCandidatesForTesting.Value = previousFonts;
                SkiaMarkerAdornments.DecodeStartedForTesting.Value = previousDecode;
                window.Close();
                await map.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task MarkerPixelBudgetIsCheckedBeforeAnyNewDecode() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var map = new MapControl();
        try
        {
            var model = map.Map;
            var png = Png(512, 512, SKColors.Green);
            var icons = Enumerable.Range(0, 33).Select(_ => new MapMarkerIcon(png, 20, 20)).ToArray();
            MapMarker Marker(int i, MapMarkerIcon icon) => new("m" + i, default, Fill, icon, null);
            var decoded = 0;
            var previous = SkiaMarkerAdornments.DecodeStartedForTesting.Value;
            SkiaMarkerAdornments.DecodeStartedForTesting.Value = () => decoded++;
            try
            {
                var over = Enumerable.Range(0, 33).Select(i => Marker(i, icons[i])).ToArray();
                model.AddOverlay(Pin("old"));
                Assert.Contains("budget", Assert.Throws<ArgumentException>(() => model.ReplaceOverlays(over)).Message);
                Assert.Equal(0, decoded);
                Assert.Equal("old", Assert.Single(model.Snapshot.Overlays).Id);
                var boundary = over.Take(32).Append(Marker(32, icons[31])).ToArray();
                model.ReplaceOverlays(boundary);
                Assert.Equal(32, decoded);
                Assert.Contains("budget", Assert.Throws<ArgumentException>(() => model.ReplaceOverlays(over)).Message);
                Assert.Equal(32, decoded);
                Assert.Same(boundary[^1], model.Snapshot.Overlays[^1]);
            }
            finally { SkiaMarkerAdornments.DecodeStartedForTesting.Value = previous; }
        }
        finally { await map.DisposeAsync(); }
    });

    [Fact]
    public void ProductionFontCandidatesKeepThePlatformFallback()
    {
        string[] common = ["Noto Sans JP", "Noto Sans CJK JP", "Yu Gothic"];
        string[] expected = OperatingSystem.IsWindows() ? [.. common, "Segoe UI"]
            : OperatingSystem.IsLinux() ? [.. common, "DejaVu Sans"]
            : OperatingSystem.IsMacOS() ? [.. common, "Hiragino Sans", "Helvetica"] : common;
        Assert.Equal(expected, SkiaMarkerAdornments.DefaultFontCandidates);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task RemovedMarkerPixelsBelongOnlyToTheOutgoingPacket() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var map = new MapControl();
        var window = WindowFor(map);
        var model = map.Map;
        var icon = new MapMarkerIcon(Png(20, 20, SKColors.Green), 32, 32);
        try
        {
            model.AddOverlay(new MapMarker("old", default, Fill, icon, null, diameter: 5));
            window.Show();
            map.SetMapStyle(MapStyle.Parse(Background));
            await Pump(window, () => Ids(model).SequenceEqual(["old"]));
            var old = map.CompositionPacketForTesting!;
            Assert.Same(map.RegisteredMarkerImagesForTesting![icon], old.MarkerImages![icon]);
            using var lease = old.Images.TryAcquire()!;
            model.ReplaceOverlays([Pin("new")]);
            Assert.Empty(map.RegisteredMarkerImagesForTesting!);
            await Pump(window, () => Ids(model).SequenceEqual(["new"]));
            Assert.NotSame(old, map.CompositionPacketForTesting);
            Assert.Null(map.CompositionPacketForTesting!.MarkerImages);
            using var surface = SKSurface.Create(new SKImageInfo(400, 300));
            PresentationRenderer.Render(old, lease, surface.Canvas);
            using var rendered = surface.Snapshot();
            using var pixels = SKBitmap.FromImage(rendered);
            Assert.Equal(SKColors.Green, pixels.GetPixel(188, 150));
            Assert.Equal(32, icon.Width);
        }
        finally { window.Close(); await map.DisposeAsync(); }
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task DirectPassKeepsOldPngUntilAcceptedFrameIsReplaced() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var map = new MapControl();
        var window = WindowFor(map);
        var model = map.Map;
        var icon = new MapMarkerIcon(Png(20, 20, SKColors.Green), 32, 32);
        try
        {
            model.AddOverlay(new MapMarker("old", default, Fill, icon, null, diameter: 5));
            window.Show();
            map.SetMapStyle(MapStyle.Parse(Background));
            await Pump(window, () => map.AdapterAcceptedSnapshotForTesting?.Overlays.SingleOrDefault()?.Id == "old"
                && map.AdapterFrameIdentityForTesting is { IsComplete: true });
            var adapter = map.StyleEntryAdapterForTesting!;
            var old = Assert.IsType<OverlayDrawOperation>(map.AdapterOverlayOperationForTesting);
            var prepared = map.RegisteredMarkerImagesForTesting![icon];
            Assert.Equal(0, old.DisposeCountForTesting);
            Assert.NotNull(old.MarkerImages);
            Assert.Same(prepared, old.MarkerImages![icon]);
            adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
            model.SetCamera(new(new LngLat(20, 0), 2));
            model.ReplaceOverlays([Pin("new")]);
            await Pump(window, () => adapter.SnapshotForTesting?.Overlays.SingleOrDefault()?.Id == "new");
            Assert.Empty(map.RegisteredMarkerImagesForTesting!);
            Assert.Same(old, map.AdapterOverlayOperationForTesting);
            Assert.Same(prepared, old.MarkerImages![icon]);
            AssertOldPng(old);

            adapter.SetAttached(false);
            Assert.Equal(1, old.DisposeCountForTesting);
            Assert.Null(old.MarkerImages);
            adapter.SetAttached(true);
            var restored = map.AdapterOverlayOperationForTesting!;
            Assert.NotSame(old, restored);
            Assert.Same(prepared, restored.MarkerImages![icon]);
            AssertOldPng(restored);

            adapter.AllowFrameCandidateAcquisitionForTesting = null;
            map.RequestAdapterInvalidate();
            await Pump(window, () => map.AdapterAcceptedSnapshotForTesting?.Overlays.SingleOrDefault()?.Id == "new");
            Assert.Null(restored.MarkerImages);
            Assert.Null(map.AdapterOverlayOperationForTesting!.MarkerImages);
        }
        finally { window.Close(); await map.DisposeAsync(); }

        // Run the direct pass without transferring it to the headless capture
        // sink, which disposes submitted custom operations after a capture.
        static void AssertOldPng(OverlayDrawOperation operation)
        {
            using var surface = SKSurface.Create(new SKImageInfo(400, 300));
            operation.RenderRetainedPassForTesting(surface.Canvas);
            using var image = surface.Snapshot();
            using var pixels = SKBitmap.FromImage(image);
            Assert.Equal(SKColors.Green, pixels.GetPixel(188, 150));
        }
    });

    private static byte[] Png(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
    private static Window WindowFor(MapControl map) => new() { Width = 400, Height = 300, Content = map };
    private static string[] Ids(MapModel model, double x = 200, double y = 150, double tolerance = 0) =>
        model.HitTest(x, y, tolerance).Select(o => o.Id).ToArray();
    private static void MouseClick(Window window, Point point, MouseButton button)
    { window.MouseDown(point, button); window.MouseUp(point, button); }
    private static void Press(MapControl map, Window window, IPointer pointer, Point point, int clickCount = 1) =>
        map.RaiseEvent(new PointerPressedEventArgs(map, pointer, window, point, 1,
            new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, clickCount));
    private static void Move(MapControl map, Window window, IPointer pointer, Point point) =>
        map.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, map, pointer, window, point, 2,
            new(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
    private static void Release(MapControl map, Window window, IPointer pointer, Point point) =>
        map.RaiseEvent(new PointerReleasedEventArgs(map, pointer, window, point, 2,
            new(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
    private static async Task Pump(Window window, Func<bool> complete)
    {
        for (int i = 0; !complete() && i < 500; i++)
        { using var image = window.CaptureRenderedFrame(); await Task.Delay(10); }
        var map = (MapControl)window.Content!;
        Assert.True(complete(), $"Timed out; state={map.LoadState}, bounds={map.Bounds}, packet={map.CompositionPacketForTesting?.Destination}, hit={map.CompositionHandlerForTesting?.HitEvidence?.Stamp}");
    }

    private sealed class HttpFixture(string json, byte[]? tile = null) : HttpMessageHandler
    {
        internal int StyleRequests, TileRequests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/tiles/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref TileRequests);
                return Task.FromResult(tile is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tile) });
            }
            Interlocked.Increment(ref StyleRequests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
