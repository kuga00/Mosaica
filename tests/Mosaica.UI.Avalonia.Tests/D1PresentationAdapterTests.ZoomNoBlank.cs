using System.Reflection;
using Avalonia;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.UI.Avalonia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task ZoomNoBlank_T1_DrawsPreviousMapWhileRelayoutBlocksDelivery() =>
        ObserveWheelDuringBlockedRender(deliverRelayout: false);

    [Trait("Category", "E2E")]
    [Fact]
    public Task ZoomNoBlank_T1_DeliveryContrastDrawsWhenRelayoutIsDeliveredFirst() =>
        ObserveWheelDuringBlockedRender(deliverRelayout: true);

    private static Task ObserveWheelDuringBlockedRender(bool deliverRelayout) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var messages = new List<PresentationMessage>();
                f.Control.PresentationMessageSinkForTesting = messages.Add;
                f.RequestWheel(1, new Point(91, 123));
                var input = Assert.Single(messages);
                await f.ApplyPending();
                var early = Assert.Single(messages.Skip(1));
                Assert.NotNull(early.Packet);
                Assert.NotEqual(f.InitialPacket.Position.Zoom, early.Packet.Position.Zoom);

                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var release = new ManualResetEventSlim();
                f.Adapter.SessionForTesting.BeforeCompositePointPlanForTesting = () =>
                {
                    entered.TrySetResult();
                    Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                };
                var observe = Task.Run(async () =>
                {
                    try
                    {
                        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        PresentationDrawn? drawn = null;
                        var handler = new PresentationHandler(post => drawn = post) { PostForTesting = post => post() };
                        Assert.True(handler.Apply(new PresentationMessage(f.InitialPacket.Stamp, f.InitialPacket)));
                        Assert.True(handler.Apply(input));
                        // The contrast changes only delivery at this observation point.
                        if (deliverRelayout) Assert.True(handler.Apply(early));
                        using var feature = new InjectedSkiaFeature(320, 320, 1);
                        Assert.True(handler.RenderWithFeature(feature),
                            $"No map while Render is blocked. Input empty={input.Packet is null}; relayout sent=true, applied={deliverRelayout}.");
                        using var image = feature.Snapshot();
                        Assert.Contains(image.Pixels, IsRed);
                        if (!deliverRelayout)
                        {
                            Assert.NotNull(input.Packet);
                            Assert.Equal(f.InitialPacket.Position, drawn!.Position);
                        }
                    }
                    finally { release.Set(); }
                });
                try { f.Render(); }
                finally { release.Set(); }
                await observe;
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ZoomNoBlank_T2T5i_NewEpochSharesRasterAndReportsItsActualPosition() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var messages = new List<PresentationMessage>();
                var posts = new List<Action>();
                f.Control.PresentationMessageSinkForTesting = messages.Add;
                var handler = f.Control.CompositionHandlerForTesting!;
                handler.PostForTesting = posts.Add;
                // Reproduce the initial frame's Post still queued on the UI.
                typeof(PresentationHandler).GetField("_postedRevision",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(handler, 0L);
                using var feature = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(handler.RenderWithFeature(feature));
                var oldPost = Assert.Single(posts);
                posts.Clear();

                f.RequestWheel(1, new Point(91, 123));
                var message = Assert.Single(messages);
                var retained = Assert.IsType<PresentationPacket>(message.Packet);
                Assert.True(retained.Stamp.Epoch > f.InitialPacket.Stamp.Epoch);
                Assert.True(retained.Stamp.Revision > f.InitialPacket.Stamp.Revision);
                Assert.Equal(f.InitialPacket with { Stamp = retained.Stamp }, retained);
                Assert.Same(f.InitialPacket.Images, retained.Images);
                Assert.True(handler.Apply(message));
                Assert.False(handler.Apply(new PresentationMessage(f.InitialPacket.Stamp, f.InitialPacket)));
                Assert.False(retained.Images.IsClosed);
                var revisionBeforeOldPost = f.Control.CompositionDrawnRevisionForTesting;
                oldPost();
                Assert.Equal(revisionBeforeOldPost, f.Control.CompositionDrawnRevisionForTesting);
                await f.ApplyPending(); // New model camera, but do not apply its composition message.
                Assert.NotEqual(retained.Position.Zoom, f.Adapter.SnapshotForTesting!.Camera.Zoom);
                Assert.True(handler.RenderWithFeature(feature));
                Assert.Single(posts)();
                Assert.Equal(retained.Stamp.Revision, f.Control.CompositionDrawnRevisionForTesting);
                Assert.Equal(retained.Position, f.Control.CompositionDrawnPositionForTesting);
                var drawnMapping = typeof(AvaloniaMapPresentationAdapter)
                    .GetField("_drawnMapping", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Adapter)!;
                Assert.Equal(retained.Viewport, drawnMapping.GetType().GetProperty("Target")!.GetValue(drawnMapping));
                Assert.Same(retained.Overlay, drawnMapping.GetType().GetProperty("Accepted")!.GetValue(drawnMapping));
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ZoomNoBlank_T3_OnlyLatestWheelReframesUsingModelCameraAndAnchor() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var messages = new List<PresentationMessage>();
                f.Control.PresentationMessageSinkForTesting = messages.Add;
                var firstAnchor = new Point(91, 123);
                var lastAnchor = new Point(205, 61);
                f.RequestWheel(1, firstAnchor);
                var earlier = f.ModelSnapshot;
                f.RequestWheel(1, lastAnchor);
                var retained = f.Control.CompositionPacketForTesting!;
                Assert.Equal(2, messages.Count);
                Assert.Equal(f.InitialPacket.Position, retained.Position);
                await f.ApplySavedSnapshot(earlier);
                Assert.Equal(2, messages.Count);
                Assert.Same(retained, f.Control.CompositionPacketForTesting);
                await f.ApplyPending();
                var moved = Assert.IsType<PresentationPacket>(Assert.Single(messages.Skip(2)).Packet);
                Assert.NotSame(retained, moved);

                Assert.Equal(15.25, moved.Position.Zoom, 7);
                SameWorld(WebMercator.Project(f.ModelSnapshot.Camera.Center), moved.Position.Center);
                Assert.Equal(f.Adapter.InputSequenceForTesting, f.ModelSnapshot.InputOriginSequence);
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ZoomNoBlank_T5ii_WheelUsesLatestModelCameraWhileDrawingIsDelayed() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                f.Control.PresentationMessageSinkForTesting = _ => { }; // Do not deliver any newer draws.
                var original = f.ModelSnapshot;
                var firstAnchor = new Point(91, 123);
                var lastAnchor = new Point(205, 61);
                f.RequestWheel(1, firstAnchor);
                var earlier = f.ModelSnapshot;
                f.RequestWheel(1, lastAnchor);
                var latest = f.ModelSnapshot;
                Assert.Equal(15, earlier.Camera.Zoom);
                Assert.Equal(15.25, latest.Camera.Zoom);
                SameWorld(At(original, firstAnchor), At(earlier, firstAnchor));
                SameWorld(At(earlier, lastAnchor), At(latest, lastAnchor));
            }
            finally { await f.Close(); }
        });

    private static WorldXY At(MapSnapshot s, Point point) => new ScreenProjector(new ViewportSnapshot(
        new CameraState(WebMercator.Project(s.Camera.Center), s.Camera.Zoom, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(s.Viewport.Width, s.Viewport.Height), s.Viewport.DeviceScale)))
        .Unproject(new ScreenPoint(point.X, point.Y));

    private static void SameWorld(WorldXY a, WorldXY b)
    {
        Assert.Equal(a.X, b.X, 6);
        Assert.Equal(a.Y, b.Y, 6);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ZoomNoBlank_T3_ReentrantWheelKeepsNewerQualificationAndSelection(bool throwOutside) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var messages = new List<PresentationMessage>();
                var fault = new InvalidOperationException("Outer wheel send failed after nested send");
                var beforeSequence = f.Adapter.InputSequenceForTesting;
                PresentationPacket? nested = null;
                ulong? nestedSequence = null;
                f.Control.PresentationMessageSinkForTesting = message =>
                {
                    messages.Add(message);
                    if (message.Packet is null) return;
                    if (messages.Count != 1) return;
                    f.RequestWheel(1, new Point(205, 61));
                    nested = f.Control.CompositionPacketForTesting;
                    nestedSequence = f.Adapter.InputSequenceForTesting;
                    if (throwOutside) throw fault;
                };
                f.RequestWheel(1, new Point(91, 123));
                Assert.Equal(2, messages.Count);
                Assert.All(messages, message => Assert.NotNull(message.Packet));
                Assert.Equal(beforeSequence + 1, nestedSequence);
                Assert.Same(messages[0].Packet, nested);
                Assert.Same(messages[1].Packet, f.Control.CompositionPacketForTesting);
                Assert.Equal(beforeSequence + 2, WheelEarlyInput(f.Control));
                Assert.NotEqual(nestedSequence, WheelEarlyInput(f.Control));
                if (throwOutside)
                {
                    Assert.Same(fault, f.Adapter.FaultForTesting);
                    var handler = new PresentationHandler(_ => { }) { PostForTesting = _ => { } };
                    Assert.True(handler.Apply(messages[1]));
                    Assert.False(handler.Apply(messages[0])); // The superseded handoff cannot win.
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    Assert.True(handler.RenderWithFeature(feature));
                    using var bitmap = feature.Snapshot();
                    Assert.Contains(bitmap.Pixels, IsRed);
                }
                else
                {
                    Assert.Null(f.Adapter.FaultForTesting);
                }
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ZoomNoBlank_WheelQueueKeepsDrawingAfterTheOuterTransferFails(bool deliveredBeforeThrow) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var initial = f.InitialPacket!;
                var scene = new PresentationHandler(_ => { }) { PostForTesting = _ => { } };
                Assert.True(scene.Apply(new PresentationMessage(initial.Stamp, initial)));
                using var feature = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(scene.RenderWithFeature(feature));
                var before = f.Adapter.InputSequenceForTesting;
                var fault = new InvalidOperationException("first transfer failed");
                var messages = new List<PresentationMessage>();
                f.Control.PresentationMessageSinkForTesting = message =>
                {
                    messages.Add(message);
                    if (messages.Count == 1)
                    {
                        if (deliveredBeforeThrow) Assert.True(scene.Apply(message));
                        f.RequestWheel(1, new Point(205, 61));
                        Assert.Equal(before + 1, f.Adapter.InputSequenceForTesting);
                        throw fault;
                    }
                    Assert.NotNull(message.Packet);
                    Assert.True(scene.Apply(message));
                    Assert.True(scene.RenderWithFeature(feature));
                };
                f.RequestWheel(1, new Point(91, 123));
                Assert.Equal(2, messages.Count);
                Assert.True(messages[1].Stamp.Epoch > messages[0].Stamp.Epoch);
                Assert.Same(fault, f.Adapter.FaultForTesting);
                Assert.Same(messages[1].Packet, f.Control.CompositionPacketForTesting);
                Assert.Equal(before + 2, WheelEarlyInput(f.Control));
                Assert.Equal(15.25, f.ModelSnapshot.Camera.Zoom);
                using var bitmap = feature.Snapshot();
                Assert.Contains(bitmap.Pixels, IsRed);
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("no-follow-up")]
    [InlineData("fraction-only")]
    [InlineData("cancelled")]
    [InlineData("incompatible")]
    public Task ZoomNoBlank_WheelQueueKeepsTheEmptyFallbackWhenNeeded(string situation) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var incompatible = situation == "incompatible";
                if (incompatible) f.ForceEmptyWheelPath();
                var before = f.Adapter.InputSequenceForTesting;
                var fault = new InvalidOperationException("first transfer failed");
                var messages = new List<PresentationMessage>();
                f.Control.PresentationMessageSinkForTesting = message =>
                {
                    messages.Add(message);
                    if (messages.Count != 1) return;
                    if (situation != "no-follow-up")
                        f.RequestWheel(situation == "fraction-only" ? 0.5 : 1, new Point(205, 61));
                    if (situation == "cancelled") f.Control.ResetWheelInput();
                    if (!incompatible) throw fault;
                };
                f.RequestWheel(1, new Point(91, 123));
                Assert.Equal(2, messages.Count);
                if (incompatible) Assert.Null(messages[0].Packet);
                else
                {
                    Assert.NotNull(messages[0].Packet);
                    Assert.Same(fault, f.Adapter.FaultForTesting);
                }
                Assert.Null(messages[1].Packet);
                Assert.Null(f.Control.CompositionPacketForTesting);
                var last = before + (incompatible ? 2UL : 1UL);
                Assert.Equal(last, f.Adapter.InputSequenceForTesting);
                Assert.Equal(last, WheelEarlyInput(f.Control));
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ZoomNoBlank_WheelFallbackAfterDeliveredAndFailedQueuedTransferUsesNewerStamp() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var initial = f.InitialPacket!;
                var handler = new PresentationHandler(_ => { }) { PostForTesting = _ => { } };
                Assert.True(handler.Apply(new PresentationMessage(initial.Stamp, initial)));
                using var feature = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(handler.RenderWithFeature(feature));
                var sequence = f.Adapter.InputSequenceForTesting;
                var messages = new List<PresentationMessage>();
                var outer = new InvalidOperationException("outer failed before delivery");
                var inner = new InvalidOperationException("queued handoff failed after delivery");
                var deliveredImage = false;
                var acceptedEmpty = false;
                f.Control.PresentationMessageSinkForTesting = message =>
                {
                    messages.Add(message);
                    switch (messages.Count)
                    {
                        case 1:
                            f.RequestWheel(1, new Point(205, 61));
                            throw outer;
                        case 2:
                            deliveredImage = handler.Apply(message);
                            throw inner;
                        default:
                            acceptedEmpty = handler.Apply(message);
                            break;
                    }
                };

                f.RequestWheel(1, new Point(91, 123));
                Assert.Equal(3, messages.Count);
                Assert.NotNull(messages[1].Packet);
                Assert.True(deliveredImage);
                Assert.Null(messages[2].Packet);
                Assert.True(acceptedEmpty, "The receiver must accept the empty selection after the failed handoff.");
                Assert.True(messages[2].Stamp.Epoch > messages[1].Stamp.Epoch);
                Assert.True(messages[2].Stamp.Revision > messages[1].Stamp.Revision);
                Assert.False(handler.Apply(messages[1]));
                Assert.False(handler.RenderWithFeature(feature));
                Assert.Null(f.Control.CompositionPacketForTesting);
                Assert.Equal(sequence + 2, WheelEarlyInput(f.Control));
                Assert.Same(outer, f.Adapter.FaultForTesting);
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ZoomNoBlank_T3_WheelReselectFailureInvalidatesOldEpochAndStillReframes() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var handler = f.Control.CompositionHandlerForTesting!;
                var posts = new List<Action>();
                handler.PostForTesting = posts.Add;
                var delivered = new List<PresentationMessage>();
                f.Control.PresentationMessageSinkForTesting = delivered.Add;
                f.RequestWheel(1, new Point(91, 123));
                var previous = Assert.Single(delivered);
                Assert.NotNull(previous.Packet);
                Assert.True(handler.Apply(previous));
                using var feature = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(handler.RenderWithFeature(feature));
                var oldPost = Assert.Single(posts);
                posts.Clear();
                delivered.Clear();
                var drawnRevision = f.Control.CompositionDrawnRevisionForTesting;
                Assert.True(drawnRevision < previous.Stamp.Revision); // Otherwise a duplicate Post would be rejected anyway.
                var fault = new InvalidOperationException("Wheel reselect transfer failed once");
                PresentationMessage? failed = null;
                f.Control.PresentationMessageSinkForTesting = message =>
                {
                    if (message.Packet is not null && failed is null)
                    {
                        failed = message;
                        throw fault;
                    }
                    delivered.Add(message);
                };

                f.RequestWheel(1, new Point(205, 61));
                Assert.NotNull(failed);
                Assert.Same(fault, f.Adapter.FaultForTesting);
                var invalidation = Assert.Single(delivered);
                Assert.Null(invalidation.Packet);
                Assert.True(invalidation.Stamp.Epoch > previous.Stamp.Epoch);
                Assert.True(invalidation.Stamp.Revision > previous.Stamp.Revision);
                Assert.True(handler.Apply(invalidation));
                oldPost();
                Assert.Equal(drawnRevision, f.Control.CompositionDrawnRevisionForTesting);
                Assert.Null(f.Control.CompositionDrawnPositionForTesting);
                Assert.Equal(f.Adapter.InputSequenceForTesting, WheelEarlyInput(f.Control));

                await f.ApplyPending();
                var early = Assert.Single(delivered.Skip(1));
                Assert.Equal(15.25, Assert.IsType<PresentationPacket>(early.Packet).Position.Zoom, 7);
                Assert.True(handler.Apply(early));
                using var updated = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(handler.RenderWithFeature(updated));
                using var image = updated.Snapshot();
                Assert.Contains(image.Pixels, IsRed);
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("scene")]
    [InlineData("content")]
    [InlineData("overlays")]
    [InlineData("size")]
    [InlineData("dpi")]
    [InlineData("pan")]
    [InlineData("preview")]
    [InlineData("transaction")]
    [InlineData("closed")]
    public Task ZoomNoBlank_T4_IncompatibleSelectionSendsEmpty(string mode) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var packet = f.InitialPacket;
                var messages = new List<PresentationMessage>();
                f.Control.PresentationMessageSinkForTesting = messages.Add;
                var sceneBox = mode == "scene" ? MakeSceneImageBox() : null;
                switch (mode)
                {
                    case "scene":
                        packet = packet with { Images = sceneBox! };
                        break;
                    case "content":
                    case "overlays":
                        var source = packet.Overlay!;
                        var other = MapSnapshot.Create(source.Revision, true, source.Camera, source.Viewport,
                            mode == "content" ? null : source.Content, source.VisibleSourceIds, source.Attribution,
                            mode == "overlays" ? [new MapMarker("different", default, new(255, 0, 0, 255))] : source.Overlays);
                        packet = packet with { Overlay = other };
                        break;
                    case "size":
                        packet = packet with { Position = packet.Position with { LogicalSize = new SizeD(319, 320) } };
                        break;
                    case "dpi":
                        packet = packet with { Position = packet.Position with { DeviceScale = 2 } };
                        break;
                    case "pan":
                        f.Control.SetPanFlagForTesting(true);
                        break;
                    case "preview":
                        using (var bitmap = new SKBitmap(320, 320))
                            f.Control.SeedPanPreviewForTesting(SKImage.FromBitmap(bitmap),
                                f.Control.AdapterFrameLifetimeForTesting!.Frame.Viewport, default);
                        break;
                    case "transaction":
                        var field = ControlField("_adapterPresentationTransaction");
                        var draw = ControlField("_adapterDrawOperation").GetValue(f.Control);
                        var owner = f.Control.AdapterFrameLifetimeForTesting!;
                        var identity = f.Control.AdapterFrameIdentityForTesting!.Value;
                        var accepted = f.Control.AdapterAcceptedSnapshotForTesting!;
                        field.SetValue(f.Control, Assert.Single(field.FieldType.GetConstructors(
                            BindingFlags.Instance | BindingFlags.NonPublic)).Invoke(
                            [draw, owner, null, identity, accepted, draw, owner, null, identity, accepted, accepted, null]));
                        break;
                    case "closed":
                        packet.Images.Close();
                        break;
                }
                ControlField("_compositionPacket").SetValue(f.Control, packet);
                try
                {
                    if (mode == "pan")
                        Assert.True(f.Adapter.RequestRelativeZoom(0.25, new ScreenPoint(91, 123)));
                    else
                        f.RequestWheel(1, new Point(91, 123));
                    Assert.Null(Assert.Single(messages).Packet);
                }
                finally
                {
                    f.Control.SetPanFlagForTesting(false);
                    ControlField("_adapterPresentationTransaction").SetValue(f.Control, null);
                    sceneBox?.Close();
                }
            }
            finally { await f.Close(); }
        });

    private static PresentationLifetime<PresentationImages> MakeSceneImageBox()
    {
        var assembly = Assembly.Load("Mosaica.Rendering.Skia");
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var budgetType = assembly.GetType("Mosaica.Rendering.Skia.TileSceneBudget", throwOnError: true)!;
        var budget = Activator.CreateInstance(budgetType, members, null, [1024L, 1], null);
        var reservation = budgetType.GetMethod("TryReserve", members)!.Invoke(budget, [1L]);
        var sceneType = assembly.GetType("Mosaica.Rendering.Skia.SkiaTileImageScene", throwOnError: true)!;
        var items = Array.CreateInstance(sceneType.GetNestedType("Item", BindingFlags.NonPublic)!, 0);
        using var scene = (IDisposable)Activator.CreateInstance(sceneType, members, null, [items, reservation], null)!;
        var images = (PresentationImages)typeof(PresentationImages).GetMethod("Create",
            BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [scene])!;
        return new(images);
    }
}
