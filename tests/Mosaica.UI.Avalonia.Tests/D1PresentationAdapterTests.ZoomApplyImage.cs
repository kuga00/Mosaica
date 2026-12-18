using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.UI.Avalonia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ZoomOutToZeroDrawsRetainedImageAndItsOverlayBeforeFinalFrame(bool doubleClick) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            const int width = 1280, height = 784;
            var f = new ZoomEarlyImageFixture(width, height, 0.25);
            try
            {
                await f.Start();
                using var capture = new CompositionCapture(f.Control, width, height);
                var before = f.Control.AdapterAcceptedSnapshotForTesting;
                var lifetime = f.Control.AdapterFrameLifetimeForTesting!;
                Assert.Equal(new SizeD(2280, 1784), lifetime.Frame.Viewport.Metrics.LogicalSize);
                f.Adapter.AllowFrameCandidateAcquisitionForTesting = static () => false;
                using var pointer = new global::Avalonia.Input.Pointer(509, PointerType.Mouse, true);
                var at = new Point(590, 410);
                await f.ApplyInput(() =>
                {
                    if (doubleClick) S5Click(f.Control, pointer, at, 2, shift: true);
                    else f.RequestWheel(-1, at);
                });
                Assert.Equal(0, f.ModelSnapshot.Camera.Zoom);
                var retained = capture.Submit();
                Assert.Same(before, f.Control.AdapterAcceptedSnapshotForTesting);
                Assert.Same(lifetime, f.Control.AdapterFrameLifetimeForTesting);
                Assert.Equal(0, retained.Position.Zoom);
                Assert.Equal(0, retained.Viewport.Camera.Zoom);
                Assert.NotNull(retained.Overlay);
                var plan = Assert.IsType<ProjectedOverlayPlan>(retained.OverlayPlan);
                var projectedCamera = (MapCamera)typeof(ProjectedOverlayPlan)
                    .GetField("_camera", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(plan)!;
                Assert.Equal(0, projectedCamera.Zoom);
                using var surface = new InjectedSkiaFeature(width, height, 1);
                Assert.True(capture.Draw(surface));
                using (var pixels = surface.Snapshot()) Assert.Contains(pixels.Pixels, IsRed);
                f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
                await Eventually(() =>
                {
                    capture.Submit();
                    return f.Control.AdapterAcceptedSnapshotForTesting?.Camera == f.ModelSnapshot.Camera
                        && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                Assert.NotSame(lifetime, f.Control.AdapterFrameLifetimeForTesting);
                Assert.True(capture.Draw(surface));
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1d)]
    [InlineData(-1d)]
    public Task ZoomApplyImage_T2T3T6_AlignedOutsideRenderDeduplicatesAndThenReplaces(double wheel) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var owner = f.Control.AdapterFrameLifetimeForTesting!;
                using var capture = new CompositionCapture(f.Control);
                PresentationPacket? prior = null;
                for (var i = 0; i < 2; ++i)
                {
                    await f.ApplyWheel(wheel, new Point(91, 123));
                    var packet = Assert.IsType<PresentationPacket>(f.Control.CompositionPacketForTesting);
                    capture.DeliverMessages();
                    using var pinned = owner.TryAcquirePresentationReference()!;
                    var display = Assert.IsType<ReadyImageDisplay>(f.Adapter.TryGetReadyImageDisplay(
                        pinned, f.Control.AdapterAcceptedSnapshotForTesting, new Size(320, 320)));
                    Assert.Equal(display.Target.Camera.Zoom, packet.Position.Zoom, 7);
                    Assert.Equal(display.Snapshot.Camera, f.Adapter.SnapshotForTesting!.Camera);
                    var rect = display.Transform.Destination;
                    Assert.Equal(new PresentationRect(rect.X, rect.Y, rect.Width, rect.Height), packet.Destination);
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    Assert.True(capture.Draw(feature));
                    using var bitmap = feature.Snapshot();
                    Assert.Contains(bitmap.Pixels, IsRed);
                    if (prior is not null) Assert.False(capture.Deliver(prior));
                    f.Adapter.AllowFrameCandidateAcquisitionForTesting = static () => false;
                    var forward = f.Control.PresentationMessageSinkForTesting!;
                    var duplicateSends = 0;
                    f.Control.PresentationMessageSinkForTesting = message =>
                    {
                        duplicateSends++;
                        forward(message);
                    };
                    try { Assert.Same(packet, capture.Submit()); }
                    finally { f.Control.PresentationMessageSinkForTesting = forward; }
                    Assert.Equal(0, duplicateSends);
                    f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
                    prior = packet;
                }
                await Eventually(() =>
                {
                    capture.Submit();
                    return f.Control.AdapterAcceptedSnapshotForTesting?.Camera == f.Adapter.SnapshotForTesting?.Camera;
                });
                Assert.NotSame(owner, f.Control.AdapterFrameLifetimeForTesting);
                Assert.True(f.Control.CompositionPacketForTesting!.Stamp.Revision > prior!.Stamp.Revision);
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("camera")]
    [InlineData("viewport")]
    [InlineData("direct")]
    [InlineData("unready")]
    [InlineData("other-empty")]
    [InlineData("new-camera")]
    [InlineData("held")]
    [InlineData("wrong-sequence")]
    [InlineData("inside-render")]
    [InlineData("content")]
    [InlineData("new-viewport")]
    [InlineData("pan-preview")]
    public Task ZoomApplyImage_T4_DoesNotSendIneligibleImage(string mode) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start(withoutReadyImage: mode == "unready");
                using var capture = new CompositionCapture(f.Control);
                if (mode == "held")
                {
                    await f.ApplyWheel(1);
                    capture.DeliverMessages();
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    Assert.True(capture.Draw(feature));
                }
                var sends = new List<PresentationMessage>();
                f.Control.PresentationMessageSinkForTesting = sends.Add;
                if (mode == "camera") await f.ApplyCamera(15);
                else if (mode == "viewport")
                    await f.ApplyInput(() => Assert.True(f.Adapter.RequestViewport(new MapViewport(310, 320, 1))));
                else
                {
                    if (mode == "direct") f.Control.DirectAdapterFramesForTesting = true;
                    if (mode == "pan-preview")
                    {
                        using var bitmap = new SKBitmap(320, 320);
                        f.Control.SeedPanPreviewForTesting(SKImage.FromBitmap(bitmap),
                            f.Control.AdapterFrameLifetimeForTesting!.Frame.Viewport, new LngLat(0, 0));
                    }
                    if (mode != "inside-render")
                    {
                        f.ForceEmptyWheelPath();
                        f.RequestWheel(1, new Point(160, 160));
                    }
                    if (mode == "other-empty") f.Control.InvalidateCompositionSelection(PresentationInvalidation.Input);
                    if (mode == "wrong-sequence")
                    {
                        ControlField("_wheelEarlyInput")
                            .SetValue(f.Control, (ulong?)(f.Adapter.InputSequenceForTesting - 1));
                    }
                    if (mode == "new-camera") await f.ApplyCamera(15.25);
                    else if (mode == "content") await f.ApplyDifferentContent();
                    else if (mode == "new-viewport")
                        await f.ApplyInput(() => Assert.True(f.Adapter.RequestViewport(new MapViewport(310, 320, 1))));
                    else if (mode == "inside-render")
                    {
                        // This case exercises the path without an input hold (a
                        // reentrant wheel inside Render before worker dispatch):
                        // with no selection, the camera input can expect no held map.
                        f.ForceEmptyWheelPath();
                        await f.ApplyCamera(14.5);
                        f.ForceEmptyWheelPath();
                        var handler = f.Control.CompositionHandlerForTesting!;
                        Assert.Null(handler.HoldTarget);
                        Assert.False(handler.HasStandIn);
                        Assert.False(f.Control.CompositionHoldDisplayedForTesting);
                        var entered = false;
                        f.Adapter.AllowFrameCandidateAcquisitionForTesting = () =>
                        {
                            entered = true;
                            f.ApplyWheel(1).GetAwaiter().GetResult();
                            Assert.DoesNotContain(sends, m => m.Packet is not null);
                            return true;
                        };
                        f.Render();
                        f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
                        Assert.True(entered);
                        return;
                    }
                    else await f.ApplyPending(deliverResult: mode != "held");
                }
                if (mode == "held")
                {
                    using var pin = f.Control.AdapterFrameLifetimeForTesting!.TryAcquirePresentationReference()!;
                    var accepted = f.Control.AdapterAcceptedSnapshotForTesting;
                    Assert.Null(f.Adapter.TryGetReadyImageDisplay(pin, accepted, new Size(320, 320)));
                    Assert.True(f.Adapter.TryGetCompositionImagePlacement(pin, accepted, new Size(320, 320), out var held));
                    Assert.NotNull(held);
                }
                Assert.Contains(sends, m => m.Packet is null);
                Assert.DoesNotContain(sends, m => m.Packet is not null);
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ZoomApplyImage_T4_ActiveTransactionOutsideRenderBlocksEarlySend() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var sends = new List<PresentationMessage>();
                f.Control.PresentationMessageSinkForTesting = sends.Add;
                f.ForceEmptyWheelPath();
                f.RequestWheel(1, new Point(91, 123));
                Assert.Single(sends, m => m.Packet is null);
                Assert.Equal(f.Adapter.InputSequenceForTesting, WheelEarlyInput(f.Control));
                Assert.Equal(0, ControlField("_presentationRenderDepth").GetValue(f.Control));
                var owner = Assert.IsType<AcceptedFrameLifetime>(f.Control.AdapterFrameLifetimeForTesting);
                Assert.True(owner.HasReadyImages);
                var transactionField = ControlField("_adapterPresentationTransaction");
                Assert.Null(transactionField.GetValue(f.Control));
                var draw = ControlField("_adapterDrawOperation").GetValue(f.Control);
                var identity = f.Control.AdapterFrameIdentityForTesting!.Value;
                var accepted = f.Control.AdapterAcceptedSnapshotForTesting!;
                var transaction = Assert.Single(transactionField.FieldType.GetConstructors(
                    BindingFlags.Instance | BindingFlags.NonPublic)).Invoke(
                    [draw, owner, null, identity, accepted, draw, owner, null, identity, accepted, accepted, null]);
                transactionField.SetValue(f.Control, transaction);
                try { await f.ApplyPending(); }
                finally { transactionField.SetValue(f.Control, null); }
                Assert.Equal(15, f.Adapter.SnapshotForTesting!.Camera.Zoom);
                Assert.Same(owner, f.Control.AdapterFrameLifetimeForTesting);
                Assert.DoesNotContain(sends, m => m.Packet is not null);
                using var pin = owner.TryAcquirePresentationReference()!;
                Assert.NotNull(f.Adapter.TryGetReadyImageDisplay(pin, accepted, new Size(320, 320)));
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ZoomApplyImage_T4_PointerPanDoesNotQualifyOrSendEarlyImage() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var owner = Assert.IsType<AcceptedFrameLifetime>(f.Control.AdapterFrameLifetimeForTesting);
                Assert.True(owner.HasReadyImages);
                var sends = new List<PresentationMessage>();
                f.Control.PresentationMessageSinkForTesting = sends.Add;
                f.MovePointerPanWithoutPreview();
                Assert.Contains(sends, m => m.Packet is null);
                var panQualification = WheelEarlyInput(f.Control);
                f.ReleasePointerPan();
                await f.ApplyPending();
                Assert.NotEqual(new LngLat(0, 0), f.Adapter.SnapshotForTesting!.Camera.Center);
                Assert.Same(owner, f.Control.AdapterFrameLifetimeForTesting);
                Assert.DoesNotContain(sends, m => m.Packet is not null);
                Assert.Null(panQualification);
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ZoomApplyImage_T4_StopOrDetachBeforeApplyRetiresWheelQualification(bool stop) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var owner = Assert.IsType<AcceptedFrameLifetime>(f.Control.AdapterFrameLifetimeForTesting);
                using var pin = owner.TryAcquirePresentationReference();
                Assert.NotNull(pin);
                var sends = new List<PresentationMessage>();
                f.Control.PresentationMessageSinkForTesting = sends.Add;
                f.ForceEmptyWheelPath();
                f.RequestWheel(1, new Point(91, 123));
                Assert.Single(sends, m => m.Packet is null);
                Assert.Equal(f.Adapter.InputSequenceForTesting, WheelEarlyInput(f.Control));

                if (stop) await f.Adapter.StopAsync(CancellationToken.None);
                else f.Adapter.SetAttached(false);

                // Observe qualification immediately: Stop also retires the owner;
                // detach also ends the composition session. Either masks a leaked
                // qualification if the test only counts subsequent packets.
                var qualificationAfterLifecycleChange = WheelEarlyInput(f.Control);
                await f.ApplyPending();
                Assert.Null(f.Control.CompositionPacketForTesting);
                Assert.DoesNotContain(sends, m => m.Packet is not null);
                Assert.Null(qualificationAfterLifecycleChange);
            }
            finally { await f.Close(); }
        });

    private static FieldInfo ControlField(string name) =>
        typeof(MapControl).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static ulong? WheelEarlyInput(MapControl control) =>
        (ulong?)ControlField("_wheelEarlyInput").GetValue(control);

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("throw")]
    [InlineData("next-wheel")]
    [InlineData("stop")]
    [InlineData("detach")]
    [InlineData("new-apply")]
    public Task ZoomApplyImage_T5_SendFailureOrReentryDoesNotRollBackNewState(string mode) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                f.ForceEmptyWheelPath();
                var sent = 0;
                var fault = new InvalidOperationException("early send test fault");
                f.Control.PresentationMessageSinkForTesting = m =>
                {
                    if (m.Packet is null || ++sent != 1) return;
                    if (mode == "throw") throw fault;
                    if (mode == "next-wheel")
                    {
                        f.ForceEmptyWheelPath();
                        f.RequestWheel(1, new Point(91, 123));
                    }
                    if (mode == "stop") f.Adapter.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
                    if (mode == "detach") f.Adapter.SetAttached(false);
                    if (mode == "new-apply") f.ApplyCameraWithoutOrigin(15.5).GetAwaiter().GetResult();
                };
                await f.ApplyWheel(1);
                Assert.Equal(1, sent);
                if (mode == "next-wheel")
                {
                    Assert.Null(f.Control.CompositionPacketForTesting);
                    await f.ApplyPending();
                    Assert.Equal(2, sent);
                    Assert.Equal(15.25, f.Control.CompositionPacketForTesting!.Position.Zoom, 7);
                }
                if (mode == "throw")
                {
                    Assert.Same(fault, f.Adapter.FaultForTesting);
                    Assert.Equal(15, f.Adapter.SnapshotForTesting!.Camera.Zoom);
                    Assert.Null(f.Control.CompositionPacketForTesting);
                    await Eventually(() =>
                    {
                        f.Render();
                        return f.Control.AdapterAcceptedSnapshotForTesting?.Camera.Zoom == 15;
                    });
                }
                if (mode is "stop" or "detach") Assert.Null(f.Control.CompositionPacketForTesting);
                if (mode == "new-apply") Assert.Equal(15.5, f.Adapter.SnapshotForTesting!.Camera.Zoom);
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ZoomApplyImage_T5_ReadyLookupRaceSkipsSendWithoutFailingApply() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                f.ForceEmptyWheelPath();
                var owner = f.Control.AdapterFrameLifetimeForTesting!;
                var gate = typeof(AcceptedFrameLifetime).GetField("_renderGate",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
                using var start = new ManualResetEventSlim();
                using var locked = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var race = Task.Run(() =>
                {
                    if (!start.Wait(TimeSpan.FromSeconds(5))) return;
                    lock (gate)
                    {
                        locked.Set();
                        Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                    }
                });
                f.Control.BeforeWheelEarlyImageSendForTesting = () =>
                {
                    start.Set();
                    Assert.True(locked.Wait(TimeSpan.FromSeconds(5)));
                };
                try
                {
                    await f.ApplyWheel(1);
                    Assert.True(locked.IsSet);
                    Assert.Null(f.Control.CompositionPacketForTesting);
                    Assert.Null(f.Adapter.FaultForTesting);
                    Assert.Equal(15, f.Adapter.SnapshotForTesting!.Camera.Zoom);
                }
                finally
                {
                    release.Set();
                    start.Set();
                    f.Control.BeforeWheelEarlyImageSendForTesting = null;
                    await race;
                }
                await Eventually(() =>
                {
                    f.Render();
                    return f.Control.AdapterAcceptedSnapshotForTesting?.Camera.Zoom == 15;
                });
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task ZoomApplyImage_T1_DrawsWhileRenderIsBlocked() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var fixture = new ZoomEarlyImageFixture();
        try
        {
            await fixture.Start();
            fixture.ForceEmptyWheelPath();
            var delivered = new ConcurrentQueue<PresentationMessage>();
            var deferred = new ConcurrentQueue<PresentationMessage>();
            using var arrived = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var rendering = false;
            fixture.Control.PresentationMessageSinkForTesting = m => (rendering ? deferred : delivered).Enqueue(m);
            fixture.Adapter.SessionForTesting.BeforeCompositePointPlanForTesting = () =>
            {
                arrived.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            };
            try
            {
                await fixture.ApplyWheel(1);
                var observer = Task.Run(() =>
                {
                    try
                    {
                        Assert.True(arrived.Wait(TimeSpan.FromSeconds(5)), "Candidate plan was not reached");
                        var handler = new PresentationHandler(_ => { }) { PostForTesting = _ => { } };
                        var copy = delivered.ToArray();
                        Assert.Contains(copy, m => m.Packet is null);
                        foreach (var message in copy) handler.Apply(message);
                        using var feature = new InjectedSkiaFeature(320, 320, 1);
                        Assert.True(handler.RenderWithFeature(feature),
                            $"No map while Render is blocked: delivered={copy.Count(m => m.Packet is not null)}, deferred={deferred.Count(m => m.Packet is not null)}");
                        using var image = feature.Snapshot();
                        Assert.Contains(image.Pixels, IsRed);
                    }
                    finally { release.Set(); }
                });
                rendering = true;
                try { fixture.Render(); }
                finally
                {
                    rendering = false;
                    while (deferred.TryDequeue(out var message)) delivered.Enqueue(message);
                }
                await observer;
            }
            finally
            {
                release.Set();
                fixture.Control.PresentationMessageSinkForTesting = null;
                fixture.Adapter.SessionForTesting.BeforeCompositePointPlanForTesting = null;
            }
        }
        finally { await fixture.Close(); }
    });

    [Theory]
    [InlineData("bearing")]
    [InlineData("below")]
    [InlineData("above")]
    [InlineData("arithmetic")]
    public void RetainedTransformRejectsIncompatibleBoundsAndOnlyExtendsZoomWhenAsked(string condition)
    {
        var metrics = new ViewportMetrics(new SizeD(320, 320), 1);
        ViewportSnapshot At(double zoom, double bearing = 0, ViewportMetrics? size = null) =>
            new(new CameraState(default, zoom, bearing, Insets.Zero), size ?? metrics);
        var source = At(12);
        Assert.True(RetainedImageTransform.TryCreate(source, At(13), out _));
        Assert.True(RetainedImageTransform.TryCreate(source, At(11), out _));
        if (condition == "bearing")
        {
            Assert.False(RetainedImageTransform.TryCreate(source, At(12, bearing: 10), out _));
            return;
        }
        if (condition is "below" or "above")
        {
            var zoom = condition == "below" ? 10d : 14d;
            Assert.False(RetainedImageTransform.TryCreate(source, At(zoom), out _));
            Assert.True(RetainedImageTransform.TryCreate(source, At(zoom), out _, allowExtendedZoom: true));
            return;
        }
        Assert.False(RetainedImageTransform.TryCreate(source, At(1200), out _, allowExtendedZoom: true));
        Assert.False(RetainedImageTransform.TryCreate(source, At(-1200), out _, allowExtendedZoom: true));
        Assert.False(RetainedImageTransform.TryCreate(
            At(12, size: new ViewportMetrics(new SizeD(0, 320), 1)), source, out _));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task ReadyImagePlacementRejectsOffscreenRaster() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                var owner = f.Control.AdapterFrameLifetimeForTesting!;
                var accepted = f.Control.AdapterAcceptedSnapshotForTesting!;
                using var image = owner.TryAcquirePresentationReference()!;
                var messages = new List<PresentationMessage>();
                f.Control.PresentationMessageSinkForTesting = messages.Add;
                f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
                await f.ApplyCamera(15);
                Assert.NotNull(f.Adapter.TryGetReadyImageDisplay(image, accepted, new Size(320, 320)));
                messages.Clear();
                var camera = new MapCamera(new LngLat(1, 0), 15);
                await f.ApplyInput(() => Assert.True(f.Adapter.RequestCamera(camera)));
                var target = new ViewportSnapshot(new CameraState(WebMercator.Project(camera.Center), 15, 0, Insets.Zero),
                    new ViewportMetrics(new SizeD(320, 320), 1));
                Assert.Equal(camera, f.Adapter.SnapshotForTesting?.Camera);
                Assert.True(RetainedImageTransform.TryCreate(owner.Frame.Viewport, target, out var placement, allowExtendedZoom: true));
                Assert.True(placement.Destination.Right < 0);
                Assert.Null(f.Adapter.TryGetReadyImageDisplay(image, accepted, new Size(320, 320)));
                f.Render();
                Assert.DoesNotContain(messages, message => message.Packet?.Destination ==
                    new PresentationRect(placement.Destination.X, placement.Destination.Y,
                        placement.Destination.Width, placement.Destination.Height));
            }
            finally { await f.Close(); }
        });

    private sealed class ZoomEarlyImageFixture
    {
        private readonly Window _window;
        private readonly MapModel _model;
        private readonly ZoomEarlyImageDeferredAdapter _deferred;
        private readonly PixelSize _size;
        private readonly double _initialZoom;
        internal MapControl Control { get; } = new();
        internal AvaloniaMapPresentationAdapter Adapter { get; }
        internal MapSnapshot ModelSnapshot => _model.Snapshot;
        internal PresentationPacket InitialPacket { get; private set; } = null!;
        internal ZoomEarlyImageFixture(int width = 320, int height = 320, double zoom = 14.75)
        {
            _size = new PixelSize(width, height);
            _initialZoom = zoom;
            _window = new Window { Width = width, Height = height, Content = Control };
            _window.Show();
            Adapter = Control.CreatePresentationAdapterForTesting();
            _deferred = new ZoomEarlyImageDeferredAdapter(Adapter);
            _model = new MapModel(_deferred, new MapCamera(new LngLat(0, 0), zoom), new MapViewport(width, height, 1));
        }

        internal async Task Start(bool withoutReadyImage = false)
        {
            Control.DirectAdapterFramesForTesting = withoutReadyImage;
            if (withoutReadyImage) Control.CustomSinkForTesting = operation => operation.Dispose();
            var sourceZoom = (int)Math.Floor(_initialZoom);
            _model.SetContent(CreatePixelContent("zoom-early-image", "#ff0000", "credit", PixelLineTileAtY(0),
                pyramid: new TilePyramidSpec(sourceZoom, sourceZoom, true)).Content);
            await _model.StartAsync();
            await Adapter.ApplyAsync(_model.Snapshot, CancellationToken.None);
            await Eventually(() =>
            {
                using var frame = _window.CaptureRenderedFrame();
                return Control.AdapterFrameIdentityForTesting is { IsComplete: true, ItemCount: > 0 }
                    && Control.AdapterFrameLifetimeForTesting?.HasReadyImages == !withoutReadyImage
                    && !Control.SeparatedFramePendingForTesting;
            });
            if (withoutReadyImage)
            {
                Control.CustomSinkForTesting = null;
                Control.DirectAdapterFramesForTesting = false;
                return;
            }
            using var composition = new CompositionCapture(Control, _size.Width, _size.Height);
            InitialPacket = Assert.IsType<PresentationPacket>(composition.Submit());
            using var feature = new InjectedSkiaFeature(_size.Width, _size.Height, 1);
            Assert.True(composition.Draw(feature));
            using var bitmap = feature.Snapshot();
            Assert.Contains(bitmap.Pixels, IsRed);
        }

        internal void RequestWheel(double wheel, Point anchor) =>
            Assert.True(Control.ApplyWheelForTesting(wheel, anchor));

        // Keep exercising the S1b fallback when no compatible packet is available.
        internal void ForceEmptyWheelPath() => ControlField("_compositionPacket").SetValue(Control, null);

        internal Task ApplyWheel(double wheel, Point? anchor = null) =>
            ApplyInput(() => RequestWheel(wheel, anchor ?? new Point(160, 160)));

        internal Task ApplyCamera(double zoom) => ApplyInput(
            () => Assert.True(Adapter.RequestCamera(new MapCamera(_model.Snapshot.Camera.Center, zoom))));

        internal Task ApplyVisibleMetrics(double width, double scale)
        {
            Control.Width = width;
            _window.UpdateLayout();
            if (_window.RenderScaling != scale) _window.SetRenderScaling(scale);
            Assert.Equal(width, Control.Bounds.Width);
            Assert.Equal(scale, _window.RenderScaling);
            // Synchronize now as well as through the headless layout callback;
            // the adapter deduplicates the equivalent viewport input.
            Control.UpdatePresentationViewportForTesting(new SizeD(Control.Bounds.Width, Control.Bounds.Height), scale);
            return ApplyPending();
        }

        internal void MovePointerPanWithoutPreview()
        {
            _window.MouseDown(new Point(160, 160), MouseButton.Left);
            Assert.True(Control.IsPanningForTesting);
            // Force the existing no-preview route so the drag submits camera
            // input immediately, rather than waiting for a pan buffer or release.
            ControlField("_panPreviewMovementDisabled").SetValue(Control, true);
            _window.MouseMove(new Point(190, 160));
            Assert.NotEmpty(_deferred.Results);
        }

        internal void ReleasePointerPan() => _window.MouseUp(new Point(190, 160), MouseButton.Left);

        internal async Task ApplyCameraWithoutOrigin(double zoom)
        {
            _model.SetCamera(new MapCamera(_model.Snapshot.Camera.Center, zoom));
            await Adapter.ApplyAsync(_model.Snapshot, CancellationToken.None);
        }

        internal async Task ApplyDifferentContent()
        {
            _model.SetContent(CreatePixelContent("zoom-early-different-content", "#00ff00", "credit",
                PixelLineTileAtY(0), pyramid: new TilePyramidSpec(14, 14, true)).Content);
            await Adapter.ApplyAsync(_model.Snapshot, CancellationToken.None);
        }

        internal async Task ApplyInput(Action input)
        {
            input();
            await ApplyPending();
        }

        internal async Task ApplyPending(bool deliverResult = true)
        {
            if (deliverResult) DeliverLatestInputResult();
            await Adapter.ApplyAsync(_model.Snapshot, CancellationToken.None);
        }

        internal void DeliverLatestInputResult() =>
            Adapter.DeliverInputOriginResultForTesting(_deferred.Results.Last());

        internal async Task ApplySavedSnapshot(MapSnapshot snapshot)
        {
            Adapter.DeliverInputOriginResultForTesting(_deferred.Results.Last(result =>
                result.InputSequence == snapshot.InputOriginSequence && result.Revision == snapshot.Revision
                && result.Camera == snapshot.Camera && result.Viewport == snapshot.Viewport));
            await Adapter.ApplyAsync(snapshot, CancellationToken.None);
        }

        internal void Render()
        {
            using var bitmap = new RenderTargetBitmap(new PixelSize(320, 320));
            using var context = bitmap.CreateDrawingContext();
            Control.Render(context);
        }

        internal async Task Close()
        {
            Control.PresentationMessageSinkForTesting = null;
            Adapter.SessionForTesting.BeforeCompositePointPlanForTesting = null;
            _window.Close();
            await Control.DisposeAsync();
            await _model.DisposeAsync();
        }

    }

    private sealed class ZoomEarlyImageDeferredAdapter(AvaloniaMapPresentationAdapter target)
        : HostingInputOriginParticipant, IMapPresentationAdapter, IMapRelativeZoomInputAdapter, IMapWheelStepInputAdapter
    {
        MapWheelStepInput IMapWheelStepInputAdapter.WheelStepInput =>
            ((IMapWheelStepInputAdapter)target).WheelStepInput;
        internal List<HostingInputOriginResult> Results { get; } = [];
        protected override bool IsInputOriginTrackingEnabled => true;
        protected override void OnHostingInputOriginResult(HostingInputOriginResult result) => Results.Add(result);
        protected override void OnHostingInputOriginCallbackFailure(ulong sequence) => throw new InvalidOperationException();
        public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested
        { add => target.CameraRequested += value; remove => target.CameraRequested -= value; }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested
        { add => target.ViewportRequested += value; remove => target.ViewportRequested -= value; }
        public event EventHandler<MapRelativeZoomRequestedEventArgs>? RelativeZoomRequested
        { add => target.RelativeZoomRequested += value; remove => target.RelativeZoomRequested -= value; }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => target.StopAsync(cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
