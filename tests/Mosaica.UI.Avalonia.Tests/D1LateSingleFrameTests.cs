using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("replace")]
    [InlineData("reclaim")]
    [InlineData("covered")]
    [InlineData("content")]
    [InlineData("resize")]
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
                var projector = new ScreenProjector(viewport);
                var point = projector.Project(new RenderInputPoint.World(WebMercator.Project(new LngLat(15, 0))));
                var red = pixels.GetPixel(40, (int)Math.Round(point.Y));
                Assert.True(red.Red > 200 && red.Green < 100 && red.Blue < 100, red.ToString());
                var green = pixels.GetPixel((int)point.X, (int)point.Y);
                Assert.True(green.Green > 200 && green.Red < 100, green.ToString());
                var nativeSize = pixels.GetPixel((int)point.X, (int)point.Y + 10);
                Assert.True(nativeSize.Green < 200 || nativeSize.Red > 100, nativeSize.ToString());
                Assert.Null(handler.HitEvidence);
                Assert.Empty(posts);
                Assert.NotEqual(MapLoadState.Loaded, control.LoadState);

                if (outcome == "reclaim")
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
