using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LateAssemblyYieldsRasterToFinalDragOrTouch(bool touch) =>
        VerifyLateAssemblyYieldsRaster(touch);

    [Trait("Category", "E2E")]
    [Fact]
    public Task LateAssemblyYieldsRasterToInertiaPanBuffer() =>
        VerifyLateAssemblyYieldsRaster(touch: false, inertia: true);

    private static Task VerifyLateAssemblyYieldsRaster(bool touch, bool inertia = false) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var control = f.Control;
            var session = f.Adapter.SessionForTesting;
            var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var drawing = new TaskCompletionSource<Func<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayed = new PairTestDispatcher();
            var dispatcher = control.SeparatedDispatcher;
            using var releaseCapture = new ManualResetEventSlim();
            using var exitRender = new ManualResetEventSlim();
            Task? lateTask = null;
            MultiSourceMapFrame? offered = null;
            AcceptedFrameLifetime? late = null;
            var allowAcquisition = false;
            f.Adapter.AllowFrameCandidateAcquisitionForTesting = () => allowAcquisition;
            control.LateFrameOfferedForTesting = frame => offered = frame;
            control.BeforeSingleGenerationForTesting = lifetime =>
            {
                if (ReferenceEquals(lifetime.Frame, offered)) late = lifetime;
            };
            control.BeforeLateAssemblyRenderForTesting = obsolete =>
            {
                drawing.TrySetResult(obsolete);
                if (!SpinWait.SpinUntil(() => obsolete() || exitRender.IsSet, TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Late raster did not yield.");
            };
            bool Render()
            {
                control.InvalidateVisual();
                return f.Render();
            }

            try
            {
                var zoom = f.Model.Snapshot.Camera.Zoom;
                f.Model.SetCamera(new MapCamera(new LngLat(0, 5), zoom));
                await Eventually(() => ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot));
                session.BeforeFinalAdmissionForTesting = () =>
                {
                    if (captured.TrySetResult() && !releaseCapture.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException();
                };
                allowAcquisition = true;
                await Eventually(() => Render() && captured.Task.IsCompleted);
                allowAcquisition = false;
                f.Model.SetCamera(new MapCamera(new LngLat(0, 10), zoom));
                await Eventually(() => ReferenceEquals(f.Adapter.SnapshotForTesting, f.Model.Snapshot));
                session.BeforeFinalAdmissionForTesting = null;
                if (inertia) control.SeparatedDispatcher = delayed;
                releaseCapture.Set();
                if (inertia)
                {
                    await Eventually(() => Volatile.Read(ref delayed.Pending) is not null);
                    control.SeparatedDispatcher = dispatcher;
                    allowAcquisition = true;
                    await Eventually(() => Render() && control.AdapterFrameIdentityForTesting is { IsComplete: true }
                        && ReferenceEquals(control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot));
                    delayed.Complete();
                }
                var obsolete = await drawing.Task.WaitAsync(TimeSpan.FromSeconds(5));
                lateTask = control.SeparatedFrameTaskForTesting!;
                var reservation = late!.ImageReservation!;
                Assert.False(obsolete());

                if (touch)
                {
                    using var a = TouchFinger(1);
                    using var b = TouchFinger(2);
                    TouchPress(f, a, 80);
                    TouchPress(f, b, 160);
                    TouchMove(f, b, 200);
                    f.Clock.Step(16);
                    var desired = f.Model.Snapshot;
                    Assert.NotEqual(zoom, desired.Camera.Zoom);
                    await Eventually(() => { Render(); return obsolete(); });
                    allowAcquisition = true;
                    await Eventually(() => Render() && ReferenceEquals(control.AdapterAcceptedSnapshotForTesting, desired));
                    TouchRelease(f, b, 200);
                    TouchRelease(f, a, 80);
                }
                else if (inertia)
                {
                    var bufferStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    control.BeforePanBufferCaptureForTesting = _ =>
                        bufferStarted.TrySetResult(late.IsFrameDisposedForTesting && reservation.Pixels == 0);
                    var before = f.Model.Snapshot;
                    f.ReleaseFast(43);
                    Assert.True(obsolete());
                    f.Clock.Step(100);
                    var preview = control.PanPreviewImageForTesting;
                    await Eventually(() => Render() && bufferStarted.Task.IsCompleted
                        && !ReferenceEquals(preview, control.PanPreviewImageForTesting)
                        && f.Adapter.PanBufferGenerationForTesting is null);
                    Assert.True(await bufferStarted.Task);
                    f.Clock.Step(3000);
                    Assert.False(control.IsPanningForTesting);
                    Assert.NotEqual(before.Camera, f.Model.Snapshot.Camera);
                }
                else
                {
                    f.Adapter.AfterFrameAcquiredForTesting = () => acquired.TrySetResult();
                    f.MoveTwice(8);
                    allowAcquisition = true;
                    await Eventually(() => Render() && acquired.Task.IsCompleted);
                    Assert.True(control.IsPanningForTesting);
                    Assert.False(obsolete());
                    Assert.False(lateTask.IsCompleted);
                    f.Clock.Advance(100);
                    f.Window.MouseUp(new Point(176, 160), MouseButton.Left);
                    Assert.False(control.IsPanningForTesting);
                }

                await Eventually(() => Render() && obsolete() && lateTask.IsCompleted
                    && ReferenceEquals(control.AdapterAcceptedSnapshotForTesting, f.Model.Snapshot)
                    && control.AdapterFrameIdentityForTesting is { IsComplete: true });
                Assert.False(exitRender.IsSet);
                Assert.False(late.HasReadyImages);
                Assert.Equal(1, offered!.DisposeCountForTesting);
                Assert.Equal(0, reservation.Pixels);
            }
            finally
            {
                session.BeforeFinalAdmissionForTesting = null;
                f.Adapter.AfterFrameAcquiredForTesting = null;
                control.BeforePanBufferCaptureForTesting = null;
                delayed.Abort();
                releaseCapture.Set();
                exitRender.Set();
                if (lateTask is not null) await lateTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LateAssemblyWithPendingSpriteUsesCurrentPositionOrYieldsToBusyRaster(bool busy) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(default, 1), new MapViewport(320, 320, 1));
            var resolver = new HeldSprite();
            var context = StyleDocumentContext.Load("""
                {"version":8,"sprite":"opaque-sprite","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
                {"id":"line","type":"line","source":"a","source-layer":"land","paint":{"line-color":"#ff0000","line-width":6}},
                {"id":"icon","type":"symbol","source":"a","source-layer":"land","layout":{"icon-image":"marker"}}]}
                """u8.ToArray(), new StyleBaseLocation("base"));
            var source = new Source("a", MvtTile("land", 512,
                MvtFeature(2, [MoveTo(1), ZigZag(10), ZigZag(256), LineTo(1), ZigZag(492), ZigZag(0)]),
                MvtFeature(1, [MoveTo(1), ZigZag(256), ZigZag(256)])), new TilePyramidSpec(0, 0, false));
            model.SetContent(new MapContent(
                [MapSourceBinding.CreateCaller(source, context.Style, "a", "late-assembly",
                    AttributionResourceOriginKind.Caller, Inputs())],
                MapStyleBinding.Create(context.Style, Inputs()), new StyleRuntimeBinding(context, resolver),
                [MapAssetBinding.CreateCaller(AttributionResourceKind.Sprite, "opaque-sprite", "opaque-sprite",
                    AttributionResourceOriginKind.Caller, Inputs())], AttributionPolicy.RequireResolved));
            var session = adapter.SessionForTesting;
            var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var releaseCapture = new ManualResetEventSlim();
            using var releaseRaster = new ManualResetEventSlim();
            var lateRaster = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            var officialRaster = new TaskCompletionSource<MultiSourceMapFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dispatcher = control.SeparatedDispatcher;
            var delayed = new PairTestDispatcher();
            var allowAcquisition = false;
            MultiSourceMapFrame? offered = null;
            control.LateFrameOfferedForTesting = frame => offered = frame;
            adapter.AllowFrameCandidateAcquisitionForTesting = () => allowAcquisition;
            window.Show();
            try
            {
                await model.StartAsync();
                await Eventually(() => ReferenceEquals(adapter.SnapshotForTesting, model.Snapshot));
                await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                var runtime = session.RuntimeForTesting;
                session.BeforeFinalAdmissionForTesting = () =>
                {
                    if (captured.TrySetResult() && !releaseCapture.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException();
                };
                control.BeforeSingleGenerationForTesting = lifetime =>
                {
                    if (ReferenceEquals(lifetime.Frame, offered))
                    {
                        lateRaster.TrySetResult(lifetime);
                        if (!releaseRaster.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                    }
                    else if (busy && officialRaster.TrySetResult(lifetime.Frame) && !releaseRaster.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException();
                };
                allowAcquisition = true;
                await Eventually(() =>
                {
                    control.InvalidateVisual();
                    using var image = window.CaptureRenderedFrame();
                    return captured.Task.IsCompleted;
                });
                allowAcquisition = false;
                var handler = control.CompositionHandlerForTesting!;
                var posts = new List<Action>();
                handler.PostForTesting = posts.Add;
                var camera = new MapCamera(new LngLat(0, 15), 1);
                model.SetCamera(camera);
                await Eventually(() => ReferenceEquals(adapter.SnapshotForTesting, model.Snapshot));
                Assert.Same(runtime, session.RuntimeForTesting);
                session.BeforeFinalAdmissionForTesting = null;
                if (busy) control.SeparatedDispatcher = delayed;
                releaseCapture.Set();

                if (busy)
                {
                    await Eventually(() => Volatile.Read(ref delayed.Pending) is not null);
                    control.SeparatedDispatcher = dispatcher;
                    // Occupy the raster slot with the current request while its sprite is still pending.
                    allowAcquisition = true;
                    await Eventually(() =>
                    {
                        control.InvalidateVisual();
                        using var image = window.CaptureRenderedFrame();
                        return officialRaster.Task.IsCompleted;
                    });
                    var current = await officialRaster.Task;
                    Assert.Equal(session.Generation, current.Generation);
                    Assert.Equal(session.SubmissionRevision, current.SubmissionRevision);
                    Assert.False(current.IsComplete);
                    delayed.Complete();
                    Assert.Equal(1, Assert.IsType<MultiSourceMapFrame>(offered).DisposeCountForTesting);
                    Assert.False(lateRaster.Task.IsCompleted);
                    releaseRaster.Set();
                    resolver.Ready.TrySetResult(true);
                }
                else
                {
                    var late = await lateRaster.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Same(offered, late.Frame);
                    Assert.False(late.Frame.IsComplete);
                    Assert.Empty(late.Frame.LabelPlanForTesting.Placements);
                    var raster = control.SeparatedFrameTaskForTesting!;
                    releaseRaster.Set();
                    await raster.WaitAsync(TimeSpan.FromSeconds(5));

                    using var pixels = new SKBitmap(320, 320);
                    using var canvas = new SKCanvas(pixels);
                    Assert.True(handler.Render(canvas));
                    var target = new ViewportSnapshot(new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
                        new ViewportMetrics(new SizeD(320, 320), 1));
                    var line = new ScreenProjector(target).Project(new RenderInputPoint.World(WebMercator.Project(default)));
                    Assert.Equal(SKColors.Red, pixels.GetPixel(80, (int)Math.Round(line.Y)));
                    Assert.NotEqual(SKColors.Red, pixels.GetPixel(80, 160));
                    Assert.Null(control.AdapterFrameIdentityForTesting);
                    Assert.Null(handler.HitEvidence);
                    Assert.Empty(posts);
                    Assert.NotEqual(MapLoadState.Loaded, control.LoadState);

                    allowAcquisition = true;
                    resolver.Ready.TrySetResult(true);
                }

                await Eventually(() =>
                {
                    using var image = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true, LabelPlacementCount: > 0 }
                        && control.AdapterAcceptedSnapshotForTesting?.Camera == camera;
                });
                Assert.Equal(1, offered!.DisposeCountForTesting);
            }
            finally
            {
                session.BeforeFinalAdmissionForTesting = null;
                releaseCapture.Set();
                releaseRaster.Set();
                resolver.Ready.TrySetResult(true);
                delayed.Abort();
                await model.DisposeAsync();
                await control.DisposeAsync();
                window.Close();
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("replace")]
    [InlineData("reclaim")]
    [InlineData("covered")]
    [InlineData("content")]
    [InlineData("resize")]
    [InlineData("incomplete")]
    [InlineData("overlay-move")]
    [InlineData("overlay-remove")]
    public Task LateSingleFrameUsesCurrentPositionAndRetires(string outcome) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(default, 1), new MapViewport(320, 320, 1));
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? worker = null;
            window.Show();
            try
            {
                var packets = new List<PresentationMessage>();
                control.PresentationMessageSinkForTesting = packets.Add;
                var marker = new MapMarker("late-marker", new LngLat(15, 0), new MapOverlayColor(0, 255, 0, 255));
                model.SetContent(CreatePixelContent("late-single", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                model.AddOverlay(marker);
                control.BeforeSingleGenerationForTesting = lifetime =>
                {
                    if (lifetime.Frame.IsComplete && entered.TrySetResult(lifetime)
                        && !release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                };
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return entered.Task.IsCompleted;
                });
                var old = await entered.Task;
                worker = control.SeparatedFrameTaskForTesting;
                var previouslyAccepted = control.AdapterFrameLifetimeForTesting;
                var handler = control.CompositionHandlerForTesting!;
                var posts = new List<Action>();
                handler.PostForTesting = posts.Add;
                var camera = new MapCamera(new LngLat(0, 5), 2);
                model.SetCamera(camera);
                if (outcome == "content")
                    model.SetContent(CreatePixelContent("late-replacement", "#0000ff", "credit", PixelLineTileAtY(0)).Content);
                if (outcome == "resize")
                {
                    window.Width = 300;
                    window.UpdateLayout();
                }
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                if (outcome == "overlay-move")
                    model.UpdateOverlay(new MapMarker(marker.Id, new LngLat(-15, 0), marker.FillColor));
                if (outcome == "overlay-remove") model.RemoveOverlay(marker.Id);
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                release.Set();
                await worker!.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Same(previouslyAccepted, control.AdapterFrameLifetimeForTesting);

                using var pixels = new SKBitmap(320, 320);
                using var canvas = new SKCanvas(pixels);
                if (outcome is "content" or "resize")
                {
                    Assert.True(old.IsFrameDisposedForTesting);
                    Assert.False(handler.Render(canvas));
                    return;
                }

                if (outcome == "covered")
                {
                    Assert.False(old.IsFrameDisposedForTesting);
                    var view = old.Frame.Viewport;
                    var size = new SizeD(320, 320);
                    using var surface = SKSurface.Create(new SKImageInfo(320, 320));
                    surface.Canvas.Clear(SKColors.Blue);
                    using var preview = PanPreviewImage.CreateForTesting(surface.Snapshot(), view);
                    var cover = PresentationPacket.TryCreate(preview, new(100, 100),
                        new(0, 0, 320, 320), new(0, 0, 320, 320), view, model.Snapshot.Attribution,
                        new(view.Camera.CenterWorld, view.Camera.Zoom, size, 1))!;
                    try
                    {
                        handler.Apply(new PresentationMessage(cover.Stamp, cover));
                        Assert.True(handler.Render(canvas));
                        Assert.Single(posts);
                        Assert.Equal(SKColors.Blue, pixels.GetPixel(40, 40));
                    }
                    finally { cover.Images.Close(); }
                    return;
                }

                Assert.True(handler.Render(canvas));
                var viewport = new ViewportSnapshot(new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
                    new ViewportMetrics(new SizeD(320, 320), 1));
                static bool IsGreen(SKColor color) => color.Green > 200 && color.Red < 100;
                var projector = new ScreenProjector(viewport);
                var point = projector.Project(new RenderInputPoint.World(WebMercator.Project(new LngLat(15, 0))));
                var red = pixels.GetPixel(40, (int)Math.Round(point.Y));
                Assert.True(red.Red > 200 && red.Green < 100 && red.Blue < 100, red.ToString());
                if (outcome is "overlay-move" or "overlay-remove")
                {
                    Assert.False(IsGreen(pixels.GetPixel((int)point.X, (int)point.Y)));
                    if (outcome == "overlay-move")
                    {
                        var moved = projector.Project(new RenderInputPoint.World(WebMercator.Project(new LngLat(-15, 0))));
                        Assert.True(IsGreen(pixels.GetPixel((int)moved.X, (int)moved.Y)));
                    }
                    else Assert.DoesNotContain(pixels.Pixels, IsGreen);
                    return;
                }
                var green = pixels.GetPixel((int)point.X, (int)point.Y);
                Assert.True(green.Green > 200 && green.Red < 100, green.ToString());
                var nativeSize = pixels.GetPixel((int)point.X, (int)point.Y + 10);
                Assert.True(nativeSize.Green < 200 || nativeSize.Red > 100, nativeSize.ToString());
                Assert.Null(handler.HitEvidence);
                Assert.Empty(posts);
                Assert.NotEqual(MapLoadState.Loaded, control.LoadState);

                if (outcome == "incomplete")
                {
                    Assert.Null(control.AdapterFrameLifetimeForTesting);
                    Assert.Null(control.CompositionPacketForTesting);
                    Assert.True(handler.HasLateSingle);
                    var frame = old.Frame;
                    Assert.False(CanPresentOlderIncomplete(control, adapter, frame));
                    Assert.True(handler.SetLateSingle(null));
                    Assert.True(CanPresentOlderIncomplete(control, adapter, frame));
                }
                else if (outcome == "reclaim")
                {
                    var budget = (RetainedImageBudget)typeof(MapControl)
                        .GetField("_separatedImageBudget", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
                    budget.ReclaimOptionalTouchDraw!();
                    Assert.True(old.IsFrameDisposedForTesting);
                    Assert.False(handler.Render(canvas));
                }
                else
                {
                    await Eventually(() =>
                    {
                        using var capture = window.CaptureRenderedFrame();
                        return control.AdapterFrameIdentityForTesting?.IsComplete == true
                            && control.AdapterAcceptedSnapshotForTesting?.Camera == camera;
                    });
                    Assert.True(old.IsFrameDisposedForTesting);
                    foreach (var packet in packets) handler.Apply(packet);
                    Assert.True(handler.Render(canvas));
                    Assert.NotEmpty(posts);
                }
            }
            finally
            {
                release.Set();
                if (worker is not null) await worker.WaitAsync(TimeSpan.FromSeconds(5));
                control.PresentationMessageSinkForTesting = null;
                await model.DisposeAsync();
                await control.DisposeAsync();
                window.Close();
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TouchFinalSingleReclaimsLateImageAtCapacity(bool drawingLease) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var f = await InertiaFixture.Create();
            var handler = f.Control.CompositionHandlerForTesting!;
            var selected = f.Control.CompositionPacketForTesting!;
            var budget = ControlBudget(f.Control);
            using var selectedLease = selected.Images.TryAcquire()!;
            var geometry = selectedLease.Value.Geometry;
            var workerPixels = 2L * geometry.Width * geometry.Height;
            var limit = budget.Used + workerPixels;

            // A distinct budgeted image stands in for the completed late
            // raster. Closing it is enough to fit the final touch worker.
            using var surface = SKSurface.Create(new SKImageInfo(geometry.Width, geometry.Height));
            var preview = PanPreviewImage.CreateForTesting(surface.Snapshot(), selected.Viewport);
            Assert.True(preview.TryAccountSharedPixels(budget));
            var optional = selected with { Images = new(PresentationImages.TryCreate(preview)!),
                VisualOnly = true, Overlay = f.Model.Snapshot };
            preview.Dispose();
            handler.SetLateSingle(new(optional, (1, 1)), selected.Viewport);
            using var drawing = drawingLease ? optional.Images.TryAcquire()! : null;
            try
            {
                SetTestBudgetLimit(budget, limit);
                Assert.True(budget.Limit - budget.Used < workerPixels);
                var a = TouchFinger(1);
                var b = TouchFinger(2);
                var initial = f.Model.Snapshot;
                TouchPress(f, a, 80);
                TouchPress(f, b, 160);
                TouchMove(f, b, 200);
                TouchRelease(f, b, 200);
                TouchRelease(f, a, 80);
                f.Clock.Step(16);
                var final = f.Model.Snapshot;
                Assert.NotEqual(initial.Camera, final.Camera);

                if (drawing is not null)
                {
                    await Eventually(() => { f.Render(); return optional.Images.IsClosed; });
                    Assert.True(preview.HasImage);
                    Assert.NotNull(ControlField("_pairCapacityCandidate").GetValue(f.Control));
                    var invalidations = (int)ControlField("_invalidateRequestCount").GetValue(f.Control)!;
                    drawing.Dispose();
                    await Eventually(() => (int)ControlField("_invalidateRequestCount").GetValue(f.Control)! > invalidations);
                }
                await Eventually(() => f.Render() && ReferenceEquals(f.Control.AdapterAcceptedSnapshotForTesting, final));
                Assert.True(f.Control.AdapterFrameIdentityForTesting?.IsComplete);
                Assert.False(f.Control.CompositionPacketForTesting!.VisualOnly);
                Assert.True(optional.Images.IsClosed);
                Assert.False(preview.HasImage);
            }
            finally { handler.SetLateSingle(null); }
        });
}
