using System.Text;
using System.Collections.Concurrent;
using System.Collections;
using System.Reflection;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Skia;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using Mosaica.UI.Avalonia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleasedProgress_ZoomCancellationNotifiesAfterCleanupBeforeForcedRender(bool compositeBeforeWheel)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var setup = CreateTwoSourcePixelContent();
            using var captureRelease = new ManualResetEventSlim();
            using var cleanupRelease = new ManualResetEventSlim();
            var captureEntered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var completionPosted = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
            MapModel? model = null;
            Task? worker = null;
            var oldObserver = MapControl.InvalidateVisualObserverForTesting;
            var transfer = typeof(MapControl).GetField("_adapterTransferInProgress", fields)!;
            var cleanupCount = 0;
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0.5), new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true && !control.SeparatedFramePendingForTesting;
                });
                transfer.SetValue(control, true);
                setup.Sources[0].HoldAllTiles();
                var placement = new TilePlacement(new TileId(3, 4, 4), 0);
                var worldPoint = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256), new TileGeometryContext(placement, 512));
                var center = WebMercator.Unproject(worldPoint);
                model.SetCamera(new MapCamera(center, 3));
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                await Eventually(() => setup.Sources[0].GatedFetches > 0);
                await Task.Delay(150); // Settle the unblocked source before acquiring the strict-current candidate.
                var viewport = adapter.SessionViewportForTesting;
                using var seed = SKSurface.Create(new SKImageInfo((int)viewport.Metrics.PhysicalSize.Width,
                    (int)viewport.Metrics.PhysicalSize.Height));
                seed.Canvas.Clear(SKColors.White);
                using var paint = new SKPaint { Color = SKColors.Blue, StrokeWidth = 16 };
                seed.Canvas.DrawLine(0, (float)viewport.Metrics.PhysicalSize.Height / 2,
                    (float)viewport.Metrics.PhysicalSize.Width, (float)viewport.Metrics.PhysicalSize.Height / 2, paint);
                var cx = (int)viewport.Metrics.PhysicalSize.Width / 2;
                var cy = (int)viewport.Metrics.PhysicalSize.Height / 2;
                var newRoadWorld = TileGrid.TileLocalToWorld(new TileLocalPoint(356, 256), new TileGeometryContext(placement, 512));
                if (compositeBeforeWheel)
                {
                    Assert.Equal(1, viewport.Metrics.DeviceScale);
                    Assert.Equal(3, viewport.Camera.Zoom);
                    Assert.Equal(model.Snapshot.Camera.Center, center);
                    var sourcePoint = new ScreenProjector(viewport).Project(new RenderInputPoint.World(newRoadWorld));
                    Assert.InRange(Math.Abs(sourcePoint.X - (cx + 100)), 0, 1e-6);
                    Assert.InRange(Math.Abs(sourcePoint.Y - cy), 0, 1e-6);
                    using var clear = new SKPaint { BlendMode = SKBlendMode.Clear };
                    seed.Canvas.DrawRect(cx + 80, cy - 20, 40, 40, clear);
                }
                control.SeedPanPreviewForTesting(seed.Snapshot(), viewport, center);
                if (compositeBeforeWheel)
                {
                    Assert.Equal(center, control.PanPreviewVisualCenterForTesting);
                    using var basisPixels = SKBitmap.FromImage(control.PanPreviewImageForTesting!.Image);
                    Assert.Equal((byte)0, basisPixels.GetPixel(cx + 100, cy).Alpha);
                    Assert.Equal(SKColors.Blue, basisPixels.GetPixel(cx, cy));
                }
                Assert.Null(typeof(MapControl).GetField("_panReleaseSnapshot", fields)!.GetValue(control));
                Assert.True((bool)typeof(MapControl).GetMethod("PanPreviewMatches", fields)!.Invoke(control, [viewport])!);
                Assert.True(PanPreviewImage.CanCompositeProgress(control.PanPreviewImageForTesting!.Viewport, viewport));
                control.BeforeProgressCaptureForTesting = lifetime =>
                {
                    captureEntered.TrySetResult(lifetime);
                    if (!captureRelease.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("capture gate");
                };
                control.BeforePanWorkerCleanupForTesting = () =>
                {
                    if (Interlocked.Increment(ref cleanupCount) != 1) return;
                    cleanupEntered.TrySetResult();
                    if (!cleanupRelease.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("cleanup gate");
                };
                control.PanDrainPostForTesting = action => completionPosted.TrySetResult(action);
                transfer.SetValue(control, false);
                control.InvalidateVisual();
                using (var frame = window.CaptureRenderedFrame()) { }
                var lifetime = await captureEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                worker = control.PanBufferGenerationTaskForTesting!;
                Assert.NotNull(worker);
                Assert.False(lifetime.Frame.IsComplete);
                var activeWork = typeof(MapControl).GetField("_panBufferWork", fields)!.GetValue(control)!;
                var activeCandidate = (AdapterFrameCandidate)activeWork.GetType().GetProperty("Candidate", fields)!.GetValue(activeWork)!;
                Assert.True(adapter.IsSeparatedFrameCurrent(activeCandidate.Identity));
                async Task CompleteAndObserveNotification(int expectedComposites)
                {
                    // No capture/source release/input/manual invalidation/Drain in this independent phase.
                    Assert.False(control.ProgressCandidatePendingForTesting);
                    Assert.Null(typeof(MapControl).GetField("_adapterPresentationTransaction", fields)!.GetValue(control));
                    cleanupRelease.Set();
                    await worker.WaitAsync(TimeSpan.FromSeconds(5));
                    var complete = await completionPosted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    transfer.SetValue(control, false);
                    var tagged = false;
                    var taggedRequests = 0;
                    MapControl.InvalidateVisualObserverForTesting = () => { if (tagged) taggedRequests++; };
                    var requests = control.InvalidateRequestCount;
                    try { tagged = true; complete(); }
                    finally { tagged = false; MapControl.InvalidateVisualObserverForTesting = oldObserver; }
                    Assert.Equal(1, taggedRequests);
                    Assert.Equal(requests + 1, control.InvalidateRequestCount);
                    Assert.False(control.PanBufferGenerationPendingForTesting);
                    Assert.Equal(expectedComposites, control.PanPreviewCompositedIncompleteForTesting);
                    control.BeforeProgressCaptureForTesting = null;
                    control.BeforePanWorkerCleanupForTesting = null;
                    control.PanDrainPostForTesting = null;
                }
                if (compositeBeforeWheel)
                {
                    captureRelease.Set();
                    await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.False(worker.IsCompleted);
                    Assert.Equal(1, control.PanPreviewCompositedIncompleteForTesting);
                    await CompleteAndObserveNotification(1);
                    using var internalPixels = SKBitmap.FromImage(control.PanPreviewImageForTesting!.Image);
                    using var displayedComposite = window.CaptureRenderedFrame();
                    using var compositePixels = Decode(displayedComposite);
                    var camera = model.Snapshot.Camera;
                    var visibleProjector = new ScreenProjector(new ViewportSnapshot(
                        new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
                        new ViewportMetrics(new SizeD(control.Bounds.Width, control.Bounds.Height), 1)));
                    var displayedNew = visibleProjector.Project(new RenderInputPoint.World(newRoadWorld));
                    var displayedOld = visibleProjector.Project(new RenderInputPoint.World(worldPoint));
                    var newX = (int)Math.Round(displayedNew.X);
                    var newY = (int)Math.Round(displayedNew.Y);
                    var oldX = (int)Math.Round(displayedOld.X);
                    var oldY = (int)Math.Round(displayedOld.Y);
                    Assert.InRange(newX, 0, compositePixels.Width - 1);
                    Assert.InRange(newY, 0, compositePixels.Height - 1);
                    Assert.InRange(oldX, 0, compositePixels.Width - 1);
                    Assert.InRange(oldY, 0, compositePixels.Height - 1);
                    try
                    {
                        Assert.True(IsRed(internalPixels.GetPixel(cx + 100, cy)));
                        Assert.Equal(SKColors.Blue, internalPixels.GetPixel(cx, cy));
                        Assert.True(IsRed(compositePixels.GetPixel(newX, newY)));
                        Assert.True(IsBlue(compositePixels.GetPixel(oldX, oldY)));
                    }
                    catch (Exception error)
                    {
                        var preview = control.PanPreviewImageForTesting!;
                        var display = adapter.TryGetPreviewDisplay(preview, control.AdapterAcceptedSnapshotForTesting,
                            control.Bounds.Size, control.PanPreviewVisualCenterForTesting);
                        throw new InvalidOperationException(
                            $"Composite fixture: internal new={internalPixels.GetPixel(cx+100,cy)}, old={internalPixels.GetPixel(cx,cy)}; "
                            + $"display new({newX},{newY})={compositePixels.GetPixel(newX,newY)}, old({oldX},{oldY})={compositePixels.GetPixel(oldX,oldY)}; "
                            + $"viewport={preview.Viewport}; camera={camera}; visual={control.PanPreviewVisualCenterForTesting}; "
                            + $"bounds={control.Bounds}; offset={control.PanPreviewOffsetForTesting}; destination={display?.Destination}; target={display?.Target}", error);
                    }
                }
                var previewBeforeWheel = control.PanPreviewImageForTesting;
                if (!compositeBeforeWheel)
                    transfer.SetValue(control, true); // Only the cancellation case needs acquisition isolated until its notification oracle.
                var revision = model.Snapshot.Revision;
                window.MouseWheel(new Point(230, 105), new Vector(0, -1));
                await Eventually(() => model.Snapshot.Revision > revision && control.Zoom < 3);
                revision = model.Snapshot.Revision;
                window.MouseWheel(new Point(230, 105), new Vector(0, 1));
                await Eventually(() => model.Snapshot.Revision > revision && control.Zoom == 3);
                Assert.False((bool)activeWork.GetType().GetProperty("IsValid", fields)!.GetValue(activeWork)!);
                if (!compositeBeforeWheel)
                {
                    captureRelease.Set();
                    await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.False(worker.IsCompleted);
                    Assert.True(control.PanBufferGenerationPendingForTesting);
                    Assert.Equal(0, control.PanPreviewCompositedIncompleteForTesting);
                    await CompleteAndObserveNotification(0);
                }

                // Only after the notification oracle succeeds may the test force a rendered capture.
                control.BeforeProgressCaptureForTesting = null;
                control.BeforePanWorkerCleanupForTesting = null;
                control.PanDrainPostForTesting = null;
                using (var frame = window.CaptureRenderedFrame())
                using (var pixels = Decode(frame))
                {
                    var camera = model.Snapshot.Camera;
                    var projection = new ScreenProjector(new ViewportSnapshot(
                        new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
                        new ViewportMetrics(new SizeD(320, 320), 1)));
                    var expected = projection.Project(new RenderInputPoint.World(worldPoint));
                    var x = (int)Math.Round(expected.X);
                    var y = (int)Math.Round(expected.Y);
                    Assert.InRange(x, 8, 311);
                    Assert.InRange(y, 8, 281);
                    try
                    {
                        Assert.True(IsBlue(pixels.GetPixel(x, y + 6)), $"world-line at ({x},{y}) actual={pixels.GetPixel(x,y+6)}");
                        Assert.Equal(SKColors.White, pixels.GetPixel(x, y + 30));
                    }
                    catch (Exception error)
                    {
                        var preview = control.PanPreviewImageForTesting;
                        var rows = Enumerable.Range(Math.Max(0, y - 32), Math.Min(pixels.Height - 1, y + 32) - Math.Max(0, y - 32) + 1);
                        var blueRows = string.Join(",", rows.Where(row => IsBlue(pixels.GetPixel(x, row))));
                        var redRows = string.Join(",", rows.Where(row => IsRed(pixels.GetPixel(x, row))));
                        var internalDetail = "no current preview pixels";
                        if (preview?.HasImage == true)
                        {
                            using var sourcePixels = SKBitmap.FromImage(preview.Image);
                            var sampleWorld = projection.Unproject(new ScreenPoint(x, y + 6));
                            var sourceProjection = new ScreenProjector(preview.Viewport);
                            var sourcePoint = sourceProjection.Project(new RenderInputPoint.World(sampleWorld));
                            var sourceLine = sourceProjection.Project(new RenderInputPoint.World(worldPoint));
                            var scale = preview.Viewport.Metrics.DeviceScale;
                            var sx = (int)Math.Round((sourcePoint.X - preview.RasterBounds.X) * scale);
                            var sy = (int)Math.Round((sourcePoint.Y - preview.RasterBounds.Y) * scale);
                            var lx = (int)Math.Round((sourceLine.X - preview.RasterBounds.X) * scale);
                            var ly = (int)Math.Round((sourceLine.Y - preview.RasterBounds.Y) * scale);
                            string Sample(int px, int py) => px >= 0 && py >= 0 && px < sourcePixels.Width && py < sourcePixels.Height
                                ? sourcePixels.GetPixel(px, py).ToString() : "outside";
                            internalDetail = $"mapped failure({sx},{sy})={Sample(sx,sy)}; world-line({lx},{ly})={Sample(lx,ly)}; "
                                + $"image={sourcePixels.Width}x{sourcePixels.Height}; raster={preview.RasterBounds}; viewport={preview.Viewport}";
                        }
                        // Read existing state only: TryGetPreviewDisplay can create an eligibility token, so do not call it here.
                        var mapping = typeof(AvaloniaMapPresentationAdapter).GetField("_previewDrawnMapping", fields)!.GetValue(adapter);
                        var destination = mapping?.GetType().GetProperty("Destination")?.GetValue(mapping);
                        var inputState = typeof(AvaloniaMapPresentationAdapter).GetField("_imageInputState", fields)!.GetValue(adapter);
                        throw new InvalidOperationException(
                            $"Zoom failure screen({x},{y+6})={pixels.GetPixel(x,y+6)}; blueRows[{y-32}..{y+32}]={blueRows}; redRows={redRows}; "
                            + $"internal: {internalDetail}; samePreview={ReferenceEquals(previewBeforeWheel,preview)}; eligible={preview?.IsDisplayEligible}; "
                            + $"accepted={control.AdapterFrameIdentityForTesting}; acceptedCamera={control.AdapterAcceptedSnapshotForTesting?.Camera}; "
                            + $"request={camera}; visual={control.PanPreviewVisualCenterForTesting}; offset={control.PanPreviewOffsetForTesting}; "
                            + $"mappingDestination={destination}; imageInputState={inputState}; bounds={control.Bounds}", error);
                    }
                }
                setup.Sources[0].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true } identity
                        && identity.SnapshotRevision == model.Snapshot.Revision && !control.PanPreviewActiveForTesting;
                });
            }
            finally
            {
                MapControl.InvalidateVisualObserverForTesting = oldObserver;
                captureRelease.Set(); cleanupRelease.Set();
                control.BeforeProgressCaptureForTesting = null;
                control.BeforePanWorkerCleanupForTesting = null;
                control.PanDrainPostForTesting = null;
                if (worker is not null) await worker.WaitAsync(TimeSpan.FromSeconds(10));
                if (completionPosted.Task.IsCompletedSuccessfully) completionPosted.Task.Result();
                setup.Sources[0].ReleaseHeldTile(); setup.Sources[1].ReleaseHeldTile();
                transfer.SetValue(control, false);
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReleasedProgress_RealRenderAddsNewRoadAndPreservesOldPixels()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var setup = CreateTwoSourcePixelContent();
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            MapModel? model = null;
            Task? worker = null;
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0.5), new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var rendered = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true && !control.SeparatedFramePendingForTesting;
                });
                var accepted = control.AdapterFrameIdentityForTesting;
                var snapshot = control.AdapterAcceptedSnapshotForTesting;
                var attribution = control.CurrentAttribution;
                var transfer = typeof(MapControl).GetField("_adapterTransferInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;
                transfer.SetValue(control, true);
                setup.Sources[0].HoldAllTiles();
                var placement = new TilePlacement(new TileId(3, 4, 4), 0);
                var center = WebMercator.Unproject(TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256),
                    new TileGeometryContext(placement, 512)));
                model.SetCamera(new MapCamera(center, 3));
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                await Eventually(() => setup.Sources[0].GatedFetches > 0);
                await Task.Delay(150); // Unblocked source finishes before the strict-sequence candidate is captured.
                var viewport = adapter.SessionViewportForTesting;
                var width = (int)viewport.Metrics.PhysicalSize.Width;
                var height = (int)viewport.Metrics.PhysicalSize.Height;
                var cx = width / 2;
                var cy = height / 2;
                using var seed = SKSurface.Create(new SKImageInfo(width, height));
                seed.Canvas.Clear(SKColors.Transparent);
                using var blue = new SKPaint { Color = SKColors.Blue };
                seed.Canvas.DrawRect(0, 0, cx, height, blue);
                seed.Canvas.DrawRect(cx + 80, cy + 80, 40, 40, blue);
                control.SeedPanPreviewForTesting(seed.Snapshot(), viewport, center);
                var old = control.PanPreviewImageForTesting!;
                control.BeforeProgressCaptureForTesting = lifetime =>
                {
                    entered.TrySetResult(lifetime);
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("progress render gate");
                };
                transfer.SetValue(control, false);
                control.InvalidateVisual();
                // Actual Render -> current incomplete progress branch, not the private queue seam.
                using (var rendered = window.CaptureRenderedFrame())
                using (var pixels = Decode(rendered)) Assert.True(IsBlue(pixels.GetPixel(60, 160)));
                var lifetime = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                worker = control.PanBufferGenerationTaskForTesting!;
                Assert.False(worker.IsCompleted);
                Assert.Same(old, control.PanPreviewImageForTesting);
                using (var oldPixels = SKBitmap.FromImage(old.Image))
                {
                    Assert.Equal((byte)0, oldPixels.GetPixel(cx + 100, cy).Alpha);
                    Assert.True(IsBlue(oldPixels.GetPixel(cx - 100, cy)));
                }
                release.Set();
                await worker.WaitAsync(TimeSpan.FromSeconds(10));
                await Eventually(() => !control.PanBufferGenerationPendingForTesting);
                Assert.Equal(1, control.PanPreviewCompositedIncompleteForTesting);
                using var result = SKBitmap.FromImage(control.PanPreviewImageForTesting!.Image);
                Assert.True(IsRed(result.GetPixel(cx + 100, cy)), $"new road={result.GetPixel(cx+100,cy)}");
                Assert.True(IsBlue(result.GetPixel(cx - 100, cy)));
                Assert.True(IsBlue(result.GetPixel(cx + 100, cy + 100)));
                Assert.Equal(accepted, control.AdapterFrameIdentityForTesting);
                Assert.Same(snapshot, control.AdapterAcceptedSnapshotForTesting);
                Assert.Same(attribution, control.CurrentAttribution);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
            }
            finally
            {
                release.Set();
                if (worker is not null) await worker.WaitAsync(TimeSpan.FromSeconds(10));
                control.BeforeProgressCaptureForTesting = null;
                setup.Sources[0].ReleaseHeldTile(); setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("success")]
    [InlineData("new-input")]
    [InlineData("capture-fault")]
    [InlineData("handoff-fault")]
    [InlineData("queued")]
    [InlineData("queued-handoff")]
    [InlineData("cleanup")]
    [InlineData("transaction")]
    [InlineData("transaction-rollback")]
    [InlineData("transfer-failure")]
    [InlineData("complete")]
    [InlineData("post-fault")]
    [InlineData("detach")]
    [InlineData("bounds")]
    [InlineData("dpi")]
    [InlineData("sequence")]
    [InlineData("replace")]
    [InlineData("capacity")]
    [InlineData("cleanup-fault")]
    [InlineData("epoch-only")]
    public async Task ReleasedProgress_WorkerKeepsOldPixelsWithoutBlockingUi(string scenario)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var setup = CreateTwoSourcePixelContent();
            using var release = new ManualResetEventSlim();
            using var cleanupRelease = new ManualResetEventSlim();
            var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var starts = 0;
            var entered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            MapModel? model = null;
            Task? worker = null;
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0.5), new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var rendered = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true && !control.SeparatedFramePendingForTesting;
                });
                var accepted = control.AdapterFrameIdentityForTesting;
                var acceptedSnapshot = control.AdapterAcceptedSnapshotForTesting;
                var attribution = control.CurrentAttribution;
                var transferField = typeof(MapControl).GetField("_adapterTransferInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;
                transferField.SetValue(control, true); // Close acquisition without collapsing layout/viewport.
                setup.Sources[0].HoldAllTiles();
                model.SetCamera(new MapCamera(new LngLat(10, 0), 1.5));
                AdapterFrameCandidate? candidate = null;
                await Eventually(() =>
                {
                    var next = adapter.TryAcquireFrameCandidate();
                    if (next is { Identity.IsComplete: false } && next.Identity.Richness > 0)
                    { candidate = next; return true; }
                    next?.Frame.Dispose(); return false;
                });
                var viewport = candidate!.Frame.Viewport;
                transferField.SetValue(control, false);
                using var surface = SKSurface.Create(new SKImageInfo((int)viewport.Metrics.PhysicalSize.Width,
                    (int)viewport.Metrics.PhysicalSize.Height));
                surface.Canvas.Clear(SKColors.Blue);
                control.SeedPanPreviewForTesting(surface.Snapshot(), viewport, model.Snapshot.Camera.Center);
                var previous = control.PanPreviewImageForTesting!;
                RetainedImageBudget? rejectedBudget = null;
                if (scenario == "capacity")
                {
                    rejectedBudget = new RetainedImageBudget(1);
                    typeof(PanPreviewImage).GetField("_imageBudget", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(previous, rejectedBudget);
                }
                control.BeforeProgressCaptureForTesting = lifetime =>
                {
                    Interlocked.Increment(ref starts);
                    entered.TrySetResult(lifetime);
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("test gate");
                    if (scenario == "capture-fault") throw new InvalidOperationException("test capture failure");
                };
                var handoffs = 0;
                if (scenario is "handoff-fault" or "queued-handoff")
                    control.PanHandoffForTesting = async action =>
                    {
                        if (Interlocked.Increment(ref handoffs) == 1) throw new InvalidOperationException("test handoff failure");
                        await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action);
                    };
                typeof(MapControl).GetMethod("QueueProgressCapture", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(control, [candidate]);
                worker = control.PanBufferGenerationTaskForTesting;
                var lifetime = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(worker!.IsCompleted); // UI is executing while the worker gate is still closed.
                Assert.Same(previous, control.PanPreviewImageForTesting);
                control.InvalidateVisual(); // SeedPanPreviewForTesting does not invalidate the native visual.
                using (var rendered = window.CaptureRenderedFrame())
                using (var pixels = Decode(rendered)) Assert.True(IsBlue(pixels.GetPixel(160, 160)),
                    $"pixel={pixels.GetPixel(160,160)} zoom={control.Zoom} center={control.Center} samePreview={ReferenceEquals(previous,control.PanPreviewImageForTesting)} separated={control.SeparatedFramePendingForTesting} transfer={transferField.GetValue(control)} bounds={control.Bounds} viewport={viewport}");
                Assert.Equal(accepted, control.AdapterFrameIdentityForTesting);
                Assert.Same(acceptedSnapshot, control.AdapterAcceptedSnapshotForTesting);
                Assert.Same(attribution, control.CurrentAttribution);
                var queued = scenario is "queued" or "queued-handoff" or "cleanup" or "transaction" or "transaction-rollback" or "transfer-failure" or "replace";
                var notifications = 0;
                if (queued)
                {
                    transferField.SetValue(control, true);
                    model.SetCamera(new MapCamera(new LngLat(60, 0), 1.5));
                    await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                    await Task.Delay(150); // Let the unblocked source settle before capturing the final sequence.
                    AdapterFrameCandidate? nextCandidate = null;
                    try { await Eventually(() =>
                    {
                        var next = adapter.TryAcquireFrameCandidate();
                        if (next is { Identity.IsComplete: false } && next.Identity.Richness > 0)
                        { nextCandidate = next; return true; }
                        next?.Frame.Dispose(); return false;
                    }); }
                    catch (OperationCanceledException error)
                    {
                        throw new InvalidOperationException($"No B fixture: pending={control.ProgressCandidatePendingForTesting}, request={model.Snapshot.Camera}, session={adapter.SessionViewportForTesting}, owner={control.AdapterFrameIdentityForTesting}, gates={setup.Sources[0].GatedFetches}", error);
                    }
                    typeof(MapControl).GetField("_panPreviewCenter", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(control, model.Snapshot.Camera.Center);
                    transferField.SetValue(control, false);
                    typeof(MapControl).GetMethod("QueueProgressCapture", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(control, [nextCandidate]);
                    Assert.True(control.ProgressCandidatePendingForTesting);
                    Assert.Equal(1, Volatile.Read(ref starts));
                    if (scenario == "replace")
                    {
                        transferField.SetValue(control, true);
                        model.SetCamera(new MapCamera(new LngLat(100, 0), 1.5));
                        await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                        await Task.Delay(150);
                        AdapterFrameCandidate? replacement = null;
                        await Eventually(() =>
                        {
                            var next = adapter.TryAcquireFrameCandidate();
                            if (next is { Identity.IsComplete: false } && next.Identity.Richness > 0)
                            { replacement = next; return true; }
                            next?.Frame.Dispose(); return false;
                        });
                        typeof(MapControl).GetField("_panPreviewCenter", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .SetValue(control, model.Snapshot.Camera.Center);
                        transferField.SetValue(control, false);
                        typeof(MapControl).GetMethod("QueueProgressCapture", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .Invoke(control, [replacement]);
                        Assert.Equal(1, nextCandidate!.Frame.DisposeCountForTesting);
                        Assert.Equal(0, replacement!.Frame.DisposeCountForTesting);
                        Assert.True(control.ProgressCandidatePendingForTesting);
                    }
                    adapter.SessionForTesting.FrameInvalidated += (_, _) => Interlocked.Increment(ref notifications);
                    if (scenario == "cleanup")
                    {
                        var cleanups = 0;
                        control.BeforePanWorkerCleanupForTesting = () =>
                        {
                            if (Interlocked.Increment(ref cleanups) != 1) return;
                            cleanupEntered.TrySetResult();
                            if (!cleanupRelease.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("cleanup gate");
                        };
                    }
                }
                if (scenario is "new-input" or "epoch-only")
                {
                    const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                    var priorEpoch = control.PanInteractionEpochForTesting;
                    var priorCamera = model.Snapshot.Camera;
                    var priorViewport = model.Snapshot.Viewport;
                    var priorSequence = adapter.SessionForTesting.InvalidationSequence;
                    var priorBase = typeof(MapControl).GetField("_panPreviewRetainedBase", fields)!.GetValue(control);
                    var priorVisual = typeof(MapControl).GetField("_panPreviewVisualCenter", fields)!.GetValue(control);
                    window.MouseDown(new Point(160, 160), MouseButton.Left);
                    window.MouseUp(new Point(160, 160), MouseButton.Left);
                    if (scenario == "epoch-only")
                    {
                        Assert.NotSame(priorEpoch, control.PanInteractionEpochForTesting);
                        Assert.Equal(priorCamera, model.Snapshot.Camera);
                        Assert.Equal(priorViewport, model.Snapshot.Viewport);
                        Assert.Equal(priorSequence, adapter.SessionForTesting.InvalidationSequence);
                        Assert.True(adapter.IsSeparatedFrameCurrent(candidate.Identity));
                        // Isolate the ABA guard: undo independent cancellation/display changes in this fixture only.
                        var work = typeof(MapControl).GetField("_panBufferWork", fields)!.GetValue(control)!;
                        work.GetType().GetField("_invalid", fields)!.SetValue(work, false);
                        typeof(MapControl).GetField("_panPreviewImage", fields)!.SetValue(control, previous);
                        typeof(MapControl).GetField("_panPreviewRetainedBase", fields)!.SetValue(control, priorBase);
                        typeof(MapControl).GetField("_panPreviewVisualCenter", fields)!.SetValue(control, priorVisual);
                        typeof(MapControl).GetField("_panReleaseSnapshot", fields)!.SetValue(control, null);
                        Assert.False(control.IsPanningForTesting);
                        Assert.True(previous.IsDisplayEligible);
                    }
                }
                if (scenario == "complete")
                {
                    setup.Sources[0].ReleaseHeldTile();
                    control.InvalidateVisual();
                    using var rendered = window.CaptureRenderedFrame();
                    // B2 serializes heavy generation through progress cleanup;
                    // the UI presents the old image instead of waiting here.
                    Assert.False(worker.IsCompleted);
                    Assert.Same(attribution, control.CurrentAttribution);
                }
                if (scenario == "detach") window.Close();
                if (scenario == "bounds")
                {
                    control.Width = 300;
                    control.Measure(new Size(320,320));
                    control.Arrange(new Rect(0,0,300,320));
                    Assert.NotEqual(new Size(320, 320), control.Bounds.Size);
                }
                if (scenario == "dpi")
                {
                    window.SetRenderScaling(1.5);
                    Assert.Equal(1.5, window.RenderScaling);
                }
                if (scenario == "sequence")
                {
                    transferField.SetValue(control, true); // Do not let the newly complete frame adopt before the stale handoff check.
                    var sequence = lifetime.Frame.InvalidationSequence;
                    setup.Sources[0].ReleaseHeldTile();
                    await Eventually(() => adapter.SessionForTesting.InvalidationSequence > sequence);
                    Assert.False(adapter.IsSeparatedFrameCurrent(candidate.Identity));
                }
                if (scenario == "post-fault") control.PanDrainPostForTesting = _ => throw new InvalidOperationException("test drain post failure");
                if (scenario == "cleanup-fault")
                {
                    // Reject handoff so the result and working basis still need cleanup after this throw.
                    control.PanHandoffForTesting = _ => Task.FromException(new InvalidOperationException("reject result"));
                    control.AfterPanOwnerCleanupForTesting = () => throw new InvalidOperationException("owner cleanup boundary");
                }
                object? transaction = null;
                if (scenario == "transfer-failure") transferField.SetValue(control, true);
                if (scenario is "transaction" or "transaction-rollback")
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    var type = typeof(MapControl).GetNestedType("AdapterPresentationTransaction", BindingFlags.NonPublic)!;
                    var operation = (FrameDrawOperation)typeof(MapControl).GetField("_adapterDrawOperation", flags)!.GetValue(control)!;
                    var acceptedLifetime = control.AdapterFrameLifetimeForTesting!;
                    var rollback = scenario == "transaction-rollback";
                    var candidateOperation = rollback ? new FrameDrawOperation(acceptedLifetime.TryAcquirePresentationReference()!) : operation;
                    transaction = type.GetConstructors(flags).Single().Invoke([
                        candidateOperation, acceptedLifetime, null, accepted!.Value, acceptedSnapshot!,
                        rollback ? operation : null, rollback ? acceptedLifetime : null, null,
                        rollback ? accepted : null, rollback ? acceptedSnapshot : null,
                        rollback ? acceptedSnapshot : null, null]);
                    typeof(MapControl).GetField("_adapterPresentationTransaction", flags)!.SetValue(control, transaction);
                }
                release.Set();
                if (scenario == "cleanup")
                {
                    await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.False(worker.IsCompleted);
                    Assert.Equal(1, Volatile.Read(ref starts));
                    Assert.True(control.ProgressCandidatePendingForTesting);
                    cleanupRelease.Set();
                }
                await worker.WaitAsync(TimeSpan.FromSeconds(10));
                if (scenario == "complete")
                {
                    await Eventually(() =>
                    {
                        using var rendered = window.CaptureRenderedFrame();
                        return control.AdapterFrameIdentityForTesting is { IsComplete: true } current
                            && current.SnapshotRevision == model.Snapshot.Revision && !control.SeparatedFramePendingForTesting;
                    });
                    attribution = control.CurrentAttribution;
                }
                if (scenario == "transfer-failure")
                {
                    global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Assert.True(control.ProgressCandidatePendingForTesting);
                    Assert.Equal(1, Volatile.Read(ref starts));
                    transferField.SetValue(control, false);
                    using var failedOperation = new FrameDrawOperation(control.AdapterFrameLifetimeForTesting!.TryAcquirePresentationReference()!);
                    var failure = Assert.Throws<TargetInvocationException>(() => typeof(MapControl)
                        .GetMethod("TransferAdapterPresentation", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(control, [failedOperation, (Action<FrameDrawOperation>)(_ => throw new InvalidOperationException("sink failure"))]));
                    Assert.IsType<InvalidOperationException>(failure.InnerException);
                    // No RequestAdapterInvalidate here: transfer finally must wake retained B.
                }
                if (transaction is not null)
                {
                    global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Assert.True(control.ProgressCandidatePendingForTesting);
                    Assert.Equal(1, Volatile.Read(ref starts));
                    var method = scenario == "transaction" ? "CommitAdapterPresentationTransaction" : "RollbackAdapterPresentationTransaction";
                    typeof(MapControl).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, [transaction]);
                    // No test-side invalidation: the real terminal must wake pending progress.
                }
                if (scenario is "post-fault" or "detach")
                    typeof(MapControl).GetMethod("DrainPanWork", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, null);
                await Eventually(() =>
                {
                    global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    return !control.PanBufferGenerationPendingForTesting && !control.ProgressCandidatePendingForTesting;
                });
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
                if (scenario == "cleanup-fault")
                {
                    Assert.Same(previous, control.PanPreviewImageForTesting);
                    typeof(MapControl).GetMethod("ClearPanPreview", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, [false, false]);
                    window.Close();
                    await Eventually(() => !previous.HasImage);
                    Assert.Equal(0, lifetime.ReferenceCountForTesting);
                }
                if (rejectedBudget is not null)
                {
                    Assert.Equal(0, rejectedBudget.Used);
                    Assert.Same(previous, control.PanPreviewImageForTesting);
                    // Compositor operations have their own references. Retire both UI and queued display owners.
                    typeof(MapControl).GetMethod("ClearPanPreview", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, [false, false]);
                    window.Close();
                    await Eventually(() => !previous.HasImage);
                }
                if (scenario is "success" or "post-fault" || queued)
                {
                    Assert.Equal(1, control.PanPreviewCompositedIncompleteForTesting);
                    Assert.NotSame(previous, control.PanPreviewImageForTesting);
                    using var result = SKBitmap.FromImage(control.PanPreviewImageForTesting!.Image);
                    Assert.All(result.Pixels, pixel => Assert.True(IsBlue(pixel)));
                }
                else Assert.Equal(0, control.PanPreviewCompositedIncompleteForTesting);
                if (queued)
                {
                    Assert.Equal(2, Volatile.Read(ref starts));
                    Assert.Equal(0, Volatile.Read(ref notifications));
                }
                if (scenario == "sequence") transferField.SetValue(control, false);
                Assert.Same(attribution, control.CurrentAttribution);
            }
            finally
            {
                release.Set();
                cleanupRelease.Set();
                if (worker is not null) await worker.WaitAsync(TimeSpan.FromSeconds(10));
                control.BeforeProgressCaptureForTesting = null;
                control.PanHandoffForTesting = null;
                control.PanDrainPostForTesting = null;
                control.BeforePanWorkerCleanupForTesting = null;
                control.AfterPanOwnerCleanupForTesting = null;
                setup.Sources[0].ReleaseHeldTile();
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task OverlayCaptureRejectsUnsupportedCameraInsteadOfSilentlyClamping()
    {
        await using var model = new MapModel(new SnapshotAdapter(), new MapCamera(new LngLat(0, 0), 3),
            new MapViewport(320, 320, 1));
        model.AddOverlay(new MapMarker("marker", new LngLat(0, 0), new MapOverlayColor(0, 255, 0, 255)));
        var metrics = new ViewportMetrics(new SizeD(1320, 1320), 1);
        using var surface = SkiaRenderSurface.CreateOwned(metrics);
        foreach (var camera in new[]
        {
            new CameraState(new WorldXY(0, 0), 3, 1, Insets.Zero),
            new CameraState(new WorldXY(0, 0), 3, 0, new Insets(1, 0, 0, 0)),
            new CameraState(new WorldXY(0, WebMercator.WorldExtentMeters + 1), 3, 0, Insets.Zero),
            new CameraState(new WorldXY(0, -WebMercator.WorldExtentMeters - 1), 3, 0, Insets.Zero)
        })
            Assert.ThrowsAny<ArgumentException>(() => SkiaOverlayRenderer.RenderAtViewport(surface,
                new ViewportSnapshot(camera, metrics), model.Snapshot));
        foreach (var latitude in new[] { -WebMercator.MaxLatitudeDegrees, WebMercator.MaxLatitudeDegrees })
            SkiaOverlayRenderer.RenderAtViewport(surface,
                new ViewportSnapshot(new CameraState(WebMercator.Project(new LngLat(0, latitude)), 3, 0, Insets.Zero), metrics),
                model.Snapshot);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1, false)]
    [InlineData(1.5, false)]
    [InlineData(1, true)]
    [InlineData(1.5, true)]
    public async Task PanCaptureProjectsOverlaysIntoBufferedAndRecenteredViewport(double dpi, bool recentered)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
        const double zoom = 3;
        var metersPerPixel = 2 * WebMercator.WorldExtentMeters / (512 * Math.Pow(2, zoom));
        LngLat Position(double x, double y) => WebMercator.Unproject(new WorldXY(x * metersPerPixel, y * metersPerPixel));
        await using var model = new MapModel(new SnapshotAdapter(), new MapCamera(new LngLat(0, 0), zoom),
            new MapViewport(320, 320, dpi));
        model.ReplaceOverlays([
            new MapMarker("marker", Position(0, 0), new MapOverlayColor(0, 255, 0, 255), diameter: 12),
            new MapPolyline("line", [Position(-70, -40), Position(-40, -40)], new MapOverlayColor(0, 0, 255, 255), 8),
            new MapPolygon("polygon", [Position(40, 40), Position(70, 40), Position(70, 70), Position(40, 70)],
                [], new MapOverlayColor(255, 255, 0, 255))
        ]);
        var snapshot = model.Snapshot;
        var viewport = new ViewportSnapshot(new CameraState(
            recentered ? new WorldXY(40 * metersPerPixel, 24 * metersPerPixel) : new WorldXY(0, 0),
            zoom, 0, Insets.Zero), new ViewportMetrics(new SizeD(1320, 1320), dpi));
        var setup = CreatePixelContent("capture-overlays", "#ff0000", "credit");
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(setup.Content.Style.Style, setup.Content.RuntimeBinding,
            setup.Content.Sources.Select(binding => new MultiSourceBranchBinding(
                new CompositeSourceIdentity(binding.ResourceKey.BindingId, binding.StyleSourceId), binding.Source)).ToArray());
        session.Start();
        MultiSourceMapFrame? frame = null;
        await Eventually(() =>
        {
            var candidate = session.TryAcquireFrame();
            if (candidate is not { IsComplete: true }) { candidate?.Dispose(); return false; }
            frame = candidate;
            return true;
        });
        var lifetime = new AcceptedFrameLifetime(frame!);
        using var owner = lifetime.AcquireOwnerReference();
        using var preview = PanPreviewImage.Capture(lifetime, snapshot);
        using var pixels = SKBitmap.FromImage(preview.Image);
        var expected = new ScreenProjector(viewport);
        using var target = new RenderTargetBitmap(new PixelSize((int)(320 * dpi), (int)(320 * dpi)),
            new Vector(96 * dpi, 96 * dpi));
        using (var operation = new PanPreviewDrawOperation(preview, default, new Size(320, 320)))
        using (var context = target.CreateDrawingContext()) context.Custom(operation);
        using var stream = new MemoryStream();
        target.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        using var cropped = SKBitmap.Decode(stream)!;
        foreach (var (position, color) in new[]
        {
            (Position(0, 0), SKColors.Lime),
            (Position(-55, -40), SKColors.Blue),
            (Position(55, 55), SKColors.Yellow)
        })
        {
            var point = expected.Project(new RenderInputPoint.World(WebMercator.Project(position)));
            Assert.Equal(color, pixels.GetPixel((int)Math.Floor(point.X * dpi), (int)Math.Floor(point.Y * dpi)));
            Assert.Equal(color, cropped.GetPixel((int)Math.Floor((point.X - 500) * dpi),
                (int)Math.Floor((point.Y - 500) * dpi)));
        }
        Assert.Same(snapshot, model.Snapshot);
        Assert.Equal(new MapCamera(new LngLat(0, 0), zoom), snapshot.Camera);
        Assert.Equal(new MapViewport(320, 320, dpi), snapshot.Viewport);
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1, 3)]
    [InlineData(1.75, 3)]
    [InlineData(2, 5.25)]
    public async Task DefaultRetainedWheelPanAndReverseAdoptRetainedScenes(double dpi, double initialZoom)
        => await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var setup = CreatePixelContent("fractional-wheel-pan", "#ff0000", "credit");
            var adapter = control.CreatePresentationAdapterForTesting();
            var origin = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256),
                new TileGeometryContext(new TilePlacement(new TileId(initialZoom < 4 ? 3 : 4, 4, 4), 0), 512));
            await using var model = new MapModel(adapter, new MapCamera(WebMercator.Unproject(origin), initialZoom),
                new MapViewport(320, 320, dpi));
            window.Show(); window.SetRenderScaling(dpi);
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                async Task Ready()
                {
                    await Eventually(() =>
                    {
                        using var capture = window.CaptureRenderedFrame();
                        return control.AdapterFrameIdentityForTesting?.IsComplete == true
                            && control.AdapterAcceptedSnapshotForTesting?.Camera == model.Snapshot.Camera
                            && control.AdapterFrameLifetimeForTesting?.Frame.Viewport.Camera.Zoom == model.Snapshot.Camera.Zoom
                            && !control.SeparatedFramePendingForTesting;
                    });
                    using var reference = control.AdapterFrameLifetimeForTesting!.TryAcquirePresentationReference();
                    Assert.NotNull(reference);
                    var frame = control.AdapterFrameLifetimeForTesting.Frame;
                    if (initialZoom > 5)
                        Assert.Equal(PanBufferViewport.Create(model.Snapshot).Metrics.LogicalSize,
                            frame.Viewport.Metrics.LogicalSize);
                    using var target = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
                    frame.Render(target);
                    using var image = target.OwnedSurface!.Snapshot();
                    using var pixels = SKBitmap.FromImage(image);
                    Assert.Contains(pixels.Pixels, IsRed);
                }
                await Ready();
                window.MouseWheel(new Point(160, 160), new Vector(0, 1));
                await Ready();
                Assert.Equal(initialZoom + .25, model.Snapshot.Camera.Zoom);
                var before = model.Snapshot.Camera.Center;
                foreach (var delta in new[] { 40, -40 })
                {
                    window.MouseDown(new Point(160, 160), MouseButton.Left);
                    window.MouseMove(new Point(160 + delta, 160));
                    window.MouseUp(new Point(160 + delta, 160), MouseButton.Left);
                    await Ready();
                }
                Assert.InRange(Math.Abs(model.Snapshot.Camera.Center.Longitude - before.Longitude), 0, 1e-9);
                Assert.InRange(Math.Abs(model.Snapshot.Camera.Center.Latitude - before.Latitude), 0, 1e-9);
                Assert.Equal(0L, adapter.SessionForTesting.TileLayerContextForTesting!.PathCountsForTesting.Fallback);
            }
            finally { window.Close(); await control.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(3)]
    [InlineData(3.137)]
    [InlineData(3.25)]
    public async Task RetainedDpiChangeKeepsDisplayedMapUntilReplacementAndReleasesOldLifetime(double zoom)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control=new MapControl();
            var window=new Window { Width=320,Height=320,Content=control };
            var setup=CreatePixelContent("dpi-handoff","#ff0000","credit");
            var adapter=control.CreatePresentationAdapterForTesting();
            var origin=TileGrid.TileLocalToWorld(new TileLocalPoint(256,256),
                new TileGeometryContext(new TilePlacement(new TileId(3,4,4),0),512));
            await using var model=new MapModel(adapter,new MapCamera(WebMercator.Unproject(origin),zoom),new MapViewport(320,320,1));
            var operations=new List<PresentationMessage>();
            window.Show();
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture=window.CaptureRenderedFrame(); using var pixels=Decode(capture);
                    return control.AdapterFrameIdentityForTesting?.IsComplete==true
                        && IsRed(pixels.GetPixel(160,160));
                });
                await adapter.SessionForTesting.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return !adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting
                        && !control.SeparatedFramePendingForTesting
                        && control.AdapterFrameIdentityForTesting is { IsComplete: true } identity
                        && identity.SessionGeneration == adapter.SessionForTesting.Generation
                        && identity.SubmissionRevision == adapter.SessionForTesting.SubmissionRevision
                        && identity.InvalidationSequence == adapter.SessionForTesting.InvalidationSequence;
                });
                var old=control.AdapterFrameLifetimeForTesting!;
                Assert.True(old.TryGetReadyImages(out var oldImage, out var oldLabels));
                Assert.NotNull(oldImage); // Borrowed: observe final native release, never Dispose it here.
                var gatedBefore=Volatile.Read(ref setup.Sources[0].GatedFetches);
                setup.Sources[0].HoldAllTiles();
                control.PresentationMessageSinkForTesting=operations.Add;
                window.SetRenderScaling(1.75);
                await Eventually(() =>
                {
                    using var capture=window.CaptureRenderedFrame();
                    return model.Snapshot.Viewport.DeviceScale==1.75
                        && Volatile.Read(ref setup.Sources[0].GatedFetches)>gatedBefore;
                });
                Assert.Equal(1.75,model.Snapshot.Viewport.DeviceScale);
                Assert.Same(old,control.AdapterFrameLifetimeForTesting);
                // Apply the queued epoch transition only after the new DPI request
                // is demonstrably blocked; the same image box must remain alive.
                using(var target=new RenderTargetBitmap(new PixelSize(560,560)))
                using(var drawing=target.CreateDrawingContext()) control.Render(drawing);
                Assert.NotEmpty(operations);
                var handler = control.CompositionHandlerForTesting!;
                foreach (var message in operations) handler.Apply(message);
                using(var feature=new InjectedSkiaFeature(320,320,1.75))
                {
                    using (var lease = feature.Lease()) Assert.True(handler.Render(lease.SkCanvas));
                    using var pixels=feature.Snapshot();
                    Assert.True(IsRed(pixels.GetPixel(280,280)),"Current Render did not retain the old map while the DPI request was blocked.");
                }
                Assert.Same(old,control.AdapterFrameLifetimeForTesting);
                Assert.False(old.IsRetiredForTesting);
                Assert.False(old.IsFrameDisposedForTesting);
                Assert.Equal(0,old.BaseDisposeCountForTesting);
                Assert.True(Volatile.Read(ref setup.Sources[0].GatedFetches)>gatedBefore);
                operations.Clear();
                control.PresentationMessageSinkForTesting=null;
                setup.Sources[0].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var capture=window.CaptureRenderedFrame();
                    return control.AdapterFrameLifetimeForTesting?.Frame.Viewport.Metrics.DeviceScale==1.75
                        && !control.SeparatedFramePendingForTesting;
                });
                Assert.NotSame(old,control.AdapterFrameLifetimeForTesting);
                Assert.Null(old.TryAcquirePresentationReference());
                using(var target=new RenderTargetBitmap(new PixelSize(560,560)))
                using(var drawing=target.CreateDrawingContext()) control.Render(drawing);
                using(var feature=new InjectedSkiaFeature(320,320,1.75))
                {
                    using (var lease = feature.Lease()) Assert.True(handler.Render(lease.SkCanvas));
                    using var pixels=feature.Snapshot();
                    Assert.True(IsRed(pixels.GetPixel(280,280)));
                }
                // Handler replacement closes the previous box; the owner alone
                // still cannot dispose a packet that is actively being drawn.
                await Eventually(() =>
                {
                    using var capture=window.CaptureRenderedFrame();
                    return old.IsFrameDisposedForTesting;
                });
                Assert.True(old.IsRetiredForTesting);
                Assert.Equal(1,old.BaseDisposeCountForTesting);
                Assert.Equal(IntPtr.Zero,oldImage!.Handle);
                if(oldLabels is not null) Assert.Equal(IntPtr.Zero,oldLabels.Handle);
            }
            finally
            {
                setup.Sources[0].ReleaseHeldTile(); control.PresentationMessageSinkForTesting=null;
                window.Close(); await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1)] [InlineData(1.25)] [InlineData(1.75)] [InlineData(2)]
    public async Task RetainedSceneOnDpiCanvasPreservesPhysicalPositionClipAndTransform(double dpi)
    {
        var tile=new TileId(3,4,4); var placement=new TilePlacement(tile,0);
        var center=TileGrid.TileLocalToWorld(new TileLocalPoint(256,256),new TileGeometryContext(placement,512));
        var view=new ViewportSnapshot(new CameraState(center,3,0,Insets.Zero),new ViewportMetrics(new SizeD(128,128),dpi));
        var document=StyleDocumentContext.Load(Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"r","type":"fill","source":"s","source-layer":"roads","paint":{"fill-color":"#ff0000"}}]}
            """),new StyleBaseLocation("base"));
        await using var session=new MultiSourceMapSession(view,enableRetainedTilePresentation:true);
        var source=new Source("s",MvtTile("roads",512,MvtFeature(3,
            [MoveTo(1),ZigZag(220),ZigZag(230),LineTo(3),ZigZag(50),0,0,ZigZag(50),ZigZag(-50),0,15])));
        session.SetContent(document.Style,new StyleRuntimeBinding(document,new Resolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(),"s"),source)]);
        session.Start();
        MultiSourceMapFrame? frame=null;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while(frame is null)
        {
            var current=session.TryAcquireFrame();
            if(current is { IsComplete:true }) frame=current;
            else { current?.Dispose(); await Task.Delay(10,timeout.Token); }
        }
        using var heldFrame=frame;
        using var buffer=SkiaRenderSurface.CreateOwned(view.Metrics);
        frame.Render(buffer);
        const BindingFlags internalFlags=BindingFlags.Instance|BindingFlags.NonPublic;
        var tileContext=session.TileLayerContextForTesting!;
        using var scene=Assert.IsAssignableFrom<IDisposable>(tileContext.GetType()
            .GetMethod("TryAcquireCompleteScene",internalFlags)!.Invoke(tileContext,[frame]));
        Assert.NotNull(scene);
        using var feature=new InjectedSkiaFeature(128,128,dpi);
        var sceneReference=scene.GetType().GetMethod("AcquireReference",internalFlags)!.Invoke(scene,null)!;
        using(var operation=(RetainedTileDrawOperation)typeof(RetainedTileDrawOperation).GetConstructors(
            BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).Single().Invoke(
                [sceneReference,new Size(128,128),new RetainedTileDisplayState(view),(Action<ViewportSnapshot>)(_=>{}),null,null,null,null]))
            operation.RenderForTesting(feature);
        using var pixels=feature.Snapshot();
        Assert.Equal(SKColors.Red,pixels.GetPixel((int)(50*dpi),(int)(64*dpi)));
        Assert.Equal(InjectedSkiaFeature.Sentinel,pixels.GetPixel((int)(110*dpi),(int)(110*dpi)));
        var croppedSceneReference=scene.GetType().GetMethod("AcquireReference",internalFlags)!.Invoke(scene,null)!;
        using var inertiaFeature=new InjectedSkiaFeature(128,128,dpi);
        using(var operation=(RetainedTileDrawOperation)typeof(RetainedTileDrawOperation).GetConstructors(
            BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).Single().Invoke(
                [croppedSceneReference,new Size(128,128),new RetainedTileDisplayState(view),(Action<ViewportSnapshot>)(_=>{}),
                    new PanPreviewDisplayEligibility(),(Action<SKCanvas,SizeD>)((canvas,_)=>canvas.DrawColor(SKColors.Lime)),
                    new PresentationRect(0,0,96,128),null]))
            operation.RenderForTesting(inertiaFeature);
        using var inertiaPixels=inertiaFeature.Snapshot();
        Assert.Equal(SKColors.Red,inertiaPixels.GetPixel((int)(50*dpi),(int)(64*dpi)));
        Assert.Equal(InjectedSkiaFeature.Sentinel,inertiaPixels.GetPixel((int)(90*dpi),(int)(110*dpi)));
        Assert.Equal(SKColors.Lime,inertiaPixels.GetPixel((int)(110*dpi),(int)(110*dpi)));
        using var nativeLease=feature.Lease();
        Assert.Equal((float)dpi,nativeLease.SkCanvas.TotalMatrix.ScaleX);
        Assert.Equal((float)dpi,nativeLease.SkCanvas.TotalMatrix.ScaleY);
        Assert.Equal(new SKRectI(0,0,(int)(128*dpi),(int)(128*dpi)),nativeLease.SkCanvas.DeviceClipBounds);

        // The same scene reference is also accepted by the single presentation
        // renderer. Do not copy a whole raster or replace the scene budget.
        var resource = (PresentationImages)typeof(PresentationImages).GetMethod("Create",
            BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [scene])!;
        var box = new PresentationLifetime<PresentationImages>(resource);
        var snapshot = await CreateRunningSnapshotAsync(CreateContent("scene-credit").Content,
            new MapCamera(WebMercator.Unproject(center), 3), new MapViewport(128, 128, dpi));
        var packet = new PresentationPacket(new(1, 1), box, new(0, 0, 128, 128), new(0, 0, 128, 128),
            view, null, snapshot.Attribution, new(center, 3, new SizeD(128, 128), dpi));
        using var packetFeature = new InjectedSkiaFeature(128, 128, dpi);
        using (var packetLease = box.TryAcquire()!)
        using (var targetCanvas = packetFeature.Lease())
        {
            box.Close(); // an already acquired scene lease remains usable
            Assert.Null(box.TryAcquire());
            PresentationRenderer.Render(packet, packetLease, targetCanvas.SkCanvas);
            Assert.Equal((float)dpi, targetCanvas.SkCanvas.TotalMatrix.ScaleX);
            Assert.Equal((float)dpi, targetCanvas.SkCanvas.TotalMatrix.ScaleY);
        }
        using var packetPixels = packetFeature.Snapshot();
        Assert.Equal(pixels.Pixels, packetPixels.Pixels);

        if (dpi == 1.75)
        {
            // At this boundary the uncut red geometry crosses into the gutter.
            // The actual composition draw must preserve scene pixels up to the
            // logical cut and paint only the remainder, at fractional DPI.
            var partlyCovered = new PresentationLifetime<PresentationImages>(
                (PresentationImages)typeof(PresentationImages).GetMethod("Create",
                    BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [scene])!);
            try
            {
                var inertiaPacket = packet with
                {
                    Images = partlyCovered,
                    InertiaSceneCoverage = new PresentationRect(0, 0, 64, 128),
                    InertiaBackground = (canvas, _) => canvas.DrawColor(SKColors.Lime),
                };
                var handler = new PresentationHandler(_ => { }) { PostForTesting = callback => callback() };
                Assert.True(handler.Apply(new PresentationMessage(inertiaPacket.Stamp, inertiaPacket)));
                using var composed = new InjectedSkiaFeature(128, 128, dpi);
                Assert.True(handler.RenderWithFeature(composed));
                using var composedPixels = composed.Snapshot();
                SKColor Pixel(int x, int y) => composedPixels.GetPixel((int)(x * dpi), (int)(y * dpi));
                Assert.Equal(SKColors.Red, Pixel(63, 64));
                Assert.Equal(SKColors.Lime, Pixel(65, 64)); // No red scene pixels past the clip.
                Assert.Equal(InjectedSkiaFeature.Sentinel, Pixel(63, 110)); // No background under the scene.
                Assert.Equal(SKColors.Lime, Pixel(65, 110));
            }
            finally { partlyCovered.Close(); }
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task BusyTileContextDoesNotReplaceOrBlockVisiblePanRaster() =>
        VerifyRetainedTilePreviewBoundary("busy");

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("symbol")]
    [InlineData("overlay")]
    [InlineData("throw")]
    [InlineData("release")]
    [InlineData("dispose")]
    public Task RetainedTilePreviewRejectsExcludedContentAndReclaimsInterruptedCapture(string boundary) =>
        VerifyRetainedTilePreviewBoundary(boundary);

    private static async Task VerifyRetainedTilePreviewBoundary(string boundary)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 768, Height = 320, Content = control };
            var setup = CreatePixelContent("tile-terminal", "#ff0000", "credit", includeEmptySymbol: boundary == "symbol");
            using var release = new ManualResetEventSlim();
            using var releaseGate = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gateReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gateHoldExpired = 0;
            Task? gateHolder = null;
            var injected = new InvalidOperationException("capture hook failure");
            Task? worker = null;
            MapModel? model = null;
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var origin = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256),
                    new TileGeometryContext(new TilePlacement(new TileId(3, 4, 4), 0), 512));
                model = new MapModel(adapter, new MapCamera(WebMercator.Unproject(origin), 3), new MapViewport(768, 320, 1));
                model.SetContent(setup.Content);
                if (boundary == "overlay") model.AddOverlay(new MapMarker("overlay", WebMercator.Unproject(origin),
                    new MapOverlayColor(0, 0, 255, 255), 5));
                await model.StartAsync();
                async Task Ready() => await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && control.AdapterAcceptedSnapshotForTesting?.Camera == model.Snapshot.Camera;
                });
                await Ready();
                window.MouseDown(new Point(384, 160), MouseButton.Left);
                window.MouseMove(new Point(-640, 160));
                window.MouseUp(new Point(-640, 160), MouseButton.Left);
                await Ready();
                var tileContext = adapter.SessionForTesting.TileLayerContextForTesting!;
                var contextGate = boundary == "busy" ? tileContext.GetType()
                    .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tileContext)! : null;
                control.BeforePanBufferCaptureForTesting = lifetime =>
                {
                    if (Math.Abs(lifetime.Frame.Viewport.Camera.CenterWorld.X - origin.X) > .001) return;
                    entered.TrySetResult(lifetime);
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                    if (boundary == "throw") throw injected;
                };
                var drawsBeforeReturn = control.RetainedTilePreviewDrawsForTesting;
                window.MouseDown(new Point(384, 160), MouseButton.Left);
                window.MouseMove(new Point(1408, 160));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return entered.Task.IsCompleted;
                });
                worker = control.PanBufferGenerationTaskForTesting;
                Assert.NotNull(worker);
                var held = await entered.Task;
                Assert.False(held.IsFrameDisposedForTesting);
                if (boundary == "busy")
                {
                    gateHolder = Task.Run(() =>
                    {
                        lock (contextGate!)
                        {
                            gateEntered.TrySetResult();
                            if (!releaseGate.Wait(TimeSpan.FromSeconds(5)))
                                Volatile.Write(ref gateHoldExpired, 1);
                        }
                        gateReleased.TrySetResult();
                    });
                    await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    // Preparation may have already selected a scene. Require a
                    // fresh scene acquisition for the now blocked candidate.
                    typeof(MapControl).GetMethod("RetireTilePreview", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(control, [false]);
                    drawsBeforeReturn = control.RetainedTilePreviewDrawsForTesting;
                    control.RequestAdapterInvalidate();
                    using var capture = window.CaptureRenderedFrame();
                    using var pixels = Decode(capture);
                    Assert.True(Volatile.Read(ref gateHoldExpired) == 0 && !gateReleased.Task.IsCompleted,
                        "The pan raster must be drawn before releasing the tile gate.");
                    Assert.Equal(drawsBeforeReturn, control.RetainedTilePreviewDrawsForTesting);
                    using (var visual = control.CompositionPacketForTesting!.Images.TryAcquire()!)
                        Assert.Null(visual.Value.Scene);
                    Assert.Contains(pixels.Pixels, IsRed);
                    releaseGate.Set();
                    await gateReleased.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    control.RequestAdapterInvalidate();
                }
                if (boundary is "symbol" or "overlay")
                {
                    Assert.Equal(0, control.RetainedTilePreviewDrawsForTesting);
                    Assert.Equal((0L, 0), control.RetainedTileSceneProtectionForTesting);
                }
                else
                {
                    await Eventually(() =>
                    {
                        using var capture = window.CaptureRenderedFrame();
                        return control.RetainedTilePreviewDrawsForTesting > drawsBeforeReturn;
                    });
                    Assert.False(worker.IsCompleted);
                    Assert.False(release.IsSet);
                    var presented = Assert.IsType<ViewportSnapshot>(control.RetainedTilePreviewViewportForTesting);
                    Assert.Equal(held.Frame.Viewport.Camera, presented.Camera);
                    Assert.Equal(new SizeD(768, 320), presented.Metrics.LogicalSize);
                    Assert.Equal(1, presented.Metrics.DeviceScale);
                    var protection = control.RetainedTileSceneProtectionForTesting;
                    Assert.NotNull(protection);
                    Assert.True(protection.Value.Bytes > 0);
                    Assert.True(protection.Value.Scenes > 0);
                    using var capture = window.CaptureRenderedFrame();
                    using var pixels = Decode(capture);
                    Assert.True(IsRed(pixels.GetPixel(384, 160)));
                }
                if (boundary == "release")
                {
                    var queued = new List<PresentationMessage>();
                    control.PresentationMessageSinkForTesting = queued.Add;
                    try
                    {
                        using (var target = new RenderTargetBitmap(new PixelSize(768, 320)))
                        using (var drawing = target.CreateDrawingContext()) control.Render(drawing);
                        var handler = control.CompositionHandlerForTesting!;
                        var packet = control.CompositionPacketForTesting!;
                        using (var lease = packet.Images.TryAcquire()!) Assert.NotNull(lease.Value.Scene);
                        window.MouseUp(new Point(1408, 160), MouseButton.Left);
                        Assert.NotEmpty(queued);
                        Assert.False(packet.Images.IsClosed);
                        using (var beforeApply = new InjectedSkiaFeature(768, 320, 1))
                        {
                            using (var lease = beforeApply.Lease()) Assert.True(handler.Render(lease.SkCanvas));
                            using var priorPixels = beforeApply.Snapshot();
                            Assert.True(IsRed(priorPixels.GetPixel(384, 160)));
                        }
                        foreach (var message in queued) handler.Apply(message);
                        Assert.True(packet.Images.IsClosed);
                        Assert.False(handler.Apply(new PresentationMessage(packet.Stamp, packet)));
                        using var feature = new InjectedSkiaFeature(768, 320, 1);
                        var replacement = queued.Last().Packet;
                        using (var lease = feature.Lease()) Assert.Equal(replacement is not null, handler.Render(lease.SkCanvas));
                        using var pixels = feature.Snapshot();
                        if (replacement is null) Assert.All(pixels.Pixels, pixel => Assert.True(IsSentinel(pixel)));
                        else
                        {
                            Assert.NotSame(packet.Images, replacement.Images);
                            using var reference = replacement.Images.TryAcquire()!;
                            Assert.Null(reference.Value.Scene); // no old scene redraw after release
                            using var expected = SKSurface.Create(new SKImageInfo(768, 320))!;
                            expected.Canvas.Clear(InjectedSkiaFeature.Sentinel);
                            expected.Canvas.DrawImage(reference.Value.Geometry, replacement.Source.ToSkia(), replacement.Destination.ToSkia());
                            if (replacement.ShowLabels && reference.Value.Labels is { } labels)
                                expected.Canvas.DrawImage(labels, replacement.Source.ToSkia(), replacement.Destination.ToSkia());
                            Assert.True(replacement.Overlay is null || replacement.Overlay.Overlays.Count == 0);
                            using var expectedImage = expected.Snapshot();
                            using var expectedPixels = SKBitmap.FromImage(expectedImage);
                            Assert.Equal(expectedPixels.Pixels, pixels.Pixels);
                        }
                    }
                    finally
                    {
                        control.PresentationMessageSinkForTesting = null;
                    }
                }
                if (boundary == "dispose") window.Close();
                release.Set();
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, held.BaseDisposeCountForTesting);
                Assert.True(held.IsFrameDisposedForTesting);
                if (boundary == "throw") Assert.Same(injected, adapter.FaultForTesting);
                if (boundary is not ("release" or "dispose")) window.MouseUp(new Point(1408, 160), MouseButton.Left);
                await Eventually(() =>
                {
                    using var capture = boundary == "dispose" ? null : window.CaptureRenderedFrame();
                    return control.RetainedTileSceneProtectionForTesting == (0L, 0);
                });
            }
            finally
            {
                releaseGate.Set();
                release.Set();
                if (gateHolder is not null) await gateHolder.WaitAsync(TimeSpan.FromSeconds(5));
                if (worker is not null) await worker.WaitAsync(TimeSpan.FromSeconds(5));
                control.BeforePanBufferCaptureForTesting = null;
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("multi")]
    [InlineData("zoom")]
    [InlineData("viewport")]
    [InlineData("content")]
    public async Task RetainedPanRenewalKeepsExcludedChangesOnContentRebuildPath(string change)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = change == "multi" ? CreateContent("a", "b") : CreateContent("a");
                await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 3),
                    new MapViewport(100, 80, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.AcceptedRevision == model.Snapshot.Revision);
                var current = model.Snapshot;
                var replacement = CreateContent("replacement");
                var snapshots = await CreateSnapshotSequenceAsync(current.Content!, current.Camera, current.Viewport,
                    next =>
                    {
                        if (change == "content") next.SetContent(replacement.Content);
                        else if (change == "viewport") next.SetViewport(new MapViewport(120, 80, 1));
                        else next.SetCamera(new MapCamera(new LngLat(0.1, 0), change == "zoom" ? 4 : 3));
                    });
                Assert.True(adapter.RequestPanBuffer(current.Camera.Center));
                var branches = adapter.SessionForTesting.BranchesForTesting.ToArray();
                var revision = adapter.SessionSubmissionRevisionForTesting;
                await adapter.ApplyAsync(snapshots[1], CancellationToken.None);
                Assert.Equal(revision + (change == "content" ? 1 : 2), adapter.SessionSubmissionRevisionForTesting);
                Assert.DoesNotContain(adapter.SessionForTesting.BranchesForTesting, branch => branches.Contains(branch));
                Assert.Same(snapshots[1].Content!.RuntimeBinding, adapter.SessionForTesting.RuntimeBindingForTesting);
                Assert.Equal(snapshots[1].Revision, adapter.AcceptedRevision);
            }
            finally { window.Close(); await control.DisposeAsync(); }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedTiles_PointerReleasePreservesOverlappingPreparedBranch(bool pauseReturnCapture)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 768, Height = 320, Content = control };
            var setup = CreatePixelContent("cached-reverse", "#ff0000", "credit",
                MvtTile("roads", 512, MvtFeature(2,
                    [MoveTo(1), ZigZag(128), ZigZag(256), LineTo(1), ZigZag(256), ZigZag(0)])));
            using var releaseCapture = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? captureWorker = null;
            PresentationPacket? queuedAcrossCompletion = null;
            CompositionCapture? sceneCapture = null;
            MapModel? model = null;
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var placement = new TilePlacement(new TileId(3, 4, 4), 0);
                var world = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256),
                    new TileGeometryContext(placement, 512));
                var cameraA = new MapCamera(WebMercator.Unproject(world), 3);
                model = new MapModel(adapter, cameraA, new MapViewport(768, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                var session = adapter.SessionForTesting;
                async Task Ready()
                {
                    await Eventually(() =>
                    {
                        using var frame = window.CaptureRenderedFrame();
                        using var pixels = Decode(frame);
                        return control.AdapterFrameIdentityForTesting?.IsComplete == true
                            && control.AdapterAcceptedSnapshotForTesting?.Camera == model.Snapshot.Camera
                            && !control.SeparatedFramePendingForTesting
                            && IsRed(pixels.GetPixel(384, 160));
                    });
                }
                await Ready();
                var branch = Assert.Single(adapter.SessionForTesting.BranchesForTesting);
                var firstLifetime = control.AdapterFrameLifetimeForTesting!;
                var initialIdentity = control.AdapterFrameIdentityForTesting!.Value;
                var common = new TilePlacement(new TileId(3, 5, 4), 0);
                SkiaPreparedTile Raw(MultiSourceMapFrame frame, TilePlacement tile)
                {
                    using var pin = frame.Items.First(i => i.Placement == tile).Lease.AcquireDrawPin();
                    return pin.Raw;
                }
                var rawA = Raw(firstLifetime.Frame, placement);
                Assert.Equal(new SizeD(768 + 2 * 500, 320 + 2 * 500), firstLifetime.Frame.Viewport.Metrics.LogicalSize);
                var initialTiles = branch.CurrentSubmission.Targets.Select(item => item.Tile).ToHashSet();
                Assert.Contains(placement.Tile, initialTiles);
                Assert.Contains(common.Tile, initialTiles);
                var commonRaw = Raw(firstLifetime.Frame, common);
                void Drag(double delta)
                {
                    window.MouseDown(new Point(384, 160), MouseButton.Left);
                    window.MouseMove(new Point(384 + delta, 160));
                    window.MouseUp(new Point(384 + delta, 160), MouseButton.Left);
                }
                Drag(-1024);
                await Ready();
                Assert.Same(branch, Assert.Single(session.BranchesForTesting));
                var movedTiles = branch.CurrentSubmission.Targets.Select(item => item.Tile).ToHashSet();
                Assert.Contains(common.Tile, initialTiles.Intersect(movedTiles));
                Assert.NotEmpty(movedTiles.Except(initialTiles));
                Assert.NotEmpty(initialTiles.Except(movedTiles));
                Assert.Same(commonRaw, Raw(control.AdapterFrameLifetimeForTesting!.Frame, common));
                Assert.False(adapter.IsFrameCurrent(initialIdentity));
                Assert.Equal(1, firstLifetime.BaseDisposeCountForTesting);
                var generationB = session.Generation;
                var revisionB = session.SubmissionRevision;
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                Assert.Equal(generationB, session.Generation);
                Assert.Equal(revisionB, session.SubmissionRevision);
                var generated = control.RetainedTileDiagnostics!.Value.GeneratedImages;
                setup.Sources[0].HoldAllTiles();
                if (pauseReturnCapture)
                {
                    var acceptedB = control.AdapterFrameLifetimeForTesting!;
                    control.BeforePanBufferCaptureForTesting = lifetime =>
                    {
                        if (Math.Abs(lifetime.Frame.Viewport.Camera.CenterWorld.X - world.X) > .001) return;
                        entered.TrySetResult(lifetime);
                        if (!releaseCapture.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("pan capture gate");
                    };
                    window.MouseDown(new Point(384, 160), MouseButton.Left);
                    window.MouseMove(new Point(1408, 160));
                    await Eventually(() =>
                    {
                        using var capture = window.CaptureRenderedFrame();
                        return entered.Task.IsCompleted;
                    });
                    var heldLifetime = await entered.Task;
                    captureWorker = control.PanBufferGenerationTaskForTesting;
                    Assert.NotNull(captureWorker);
                    Assert.False(captureWorker.IsCompleted);
                    sceneCapture = new CompositionCapture(control, 768, 320);
                    var sceneSink = control.PresentationMessageSinkForTesting;
                    try
                    {
                        var scenePacket = sceneCapture.Submit();
                        using (var reference = scenePacket.Images.TryAcquire()!) Assert.NotNull(reference.Value.Scene);
                        var priorDraws = control.RetainedTilePreviewDrawsForTesting;
                        SKBitmap originalPixels;
                        using (var feature = new InjectedSkiaFeature(768, 320, 1))
                        {
                            Assert.True(sceneCapture.Draw(feature));
                            using var pixels = feature.Snapshot();
                            Assert.True(IsRed(pixels.GetPixel(384, 160)));
                            originalPixels = pixels.Copy();
                        }
                        Assert.True(control.RetainedTilePreviewDrawsForTesting >= priorDraws);
                        Assert.Equal(scenePacket.Position, control.CompositionDrawnPositionForTesting);
                        // A later pointer event must not turn an already handed-off
                        // map into an empty compositor frame.
                        using (originalPixels)
                        foreach (var delta in new[] { 8, -8, 0 })
                        {
                            window.MouseMove(new Point(1408 + delta, 160));
                            sceneCapture.DeliverMessages();
                            using var movedFeature = new InjectedSkiaFeature(768, 320, 1);
                            Assert.True(sceneCapture.Draw(movedFeature));
                            using var moved = movedFeature.Snapshot();
                            Assert.True(IsRed(moved.GetPixel(384, 160)),
                                "Pointer input overtook the queued tile draw and left the map blank.");
                            var transitions = 0;
                            for (var y = 0; y < 320; y++)
                            for (var x = 16; x < 752; x++)
                            {
                                if (IsRed(originalPixels.GetPixel(x, y)) != IsRed(originalPixels.GetPixel(x - 1, y))) transitions++;
                                Assert.Equal(IsRed(originalPixels.GetPixel(x, y)), IsRed(moved.GetPixel(x + delta, y)));
                            }
                            Assert.True(transitions > 0, "The fixture needs a visible world-space edge, not a uniform fill.");
                            var presented = control.RetainedTilePreviewViewportForTesting!;
                            var span = 2 * WebMercator.WorldExtentMeters / (8 * 512);
                            Assert.InRange(Math.Abs(presented.Camera.CenterWorld.X - (world.X - delta * span)), 0, .001);
                        }
                    }
                    finally
                    {
                        control.PresentationMessageSinkForTesting = sceneSink;
                    }
                    window.MouseMove(new Point(1408, 160));
                    var handoffFault = new InvalidOperationException("tile scene sink failure");
                    control.PresentationMessageSinkForTesting = _ => throw handoffFault;
                    try
                    {
                        window.MouseMove(new Point(1409, 160));
                        using var target = new RenderTargetBitmap(new PixelSize(768, 320));
                        using var drawing = target.CreateDrawingContext();
                        control.Render(drawing);
                        Assert.Same(handoffFault, adapter.FaultForTesting);
                    }
                    finally { control.PresentationMessageSinkForTesting = sceneSink; }
                    Assert.False(heldLifetime.IsFrameDisposedForTesting);
                    var preview = Assert.IsType<PanPreviewImage>(control.PanPreviewImageForTesting);
                    Assert.Equal(acceptedB.Frame.Viewport.Camera.CenterWorld, preview.Viewport.Camera.CenterWorld);
                    var rect = PanPreviewDrawOperation.ImageRect(preview,
                        control.PanPreviewOffsetForTesting!.Value, window.ClientSize);
                    Assert.False(rect.Contains(new Point(384, 160)));
                    using (var capture = window.CaptureRenderedFrame())
                    using (var pixels = Decode(capture))
                        Assert.True(IsRed(pixels.GetPixel(384, 160)));
                    Assert.True(control.RetainedTilePreviewDrawsForTesting > 0);
                    Assert.InRange(Math.Abs(control.RetainedTilePreviewViewportForTesting!.Camera.CenterWorld.X - world.X), 0, .001);
                    Assert.False(captureWorker.IsCompleted);
                    Assert.Equal(generated, control.RetainedTileDiagnostics!.Value.GeneratedImages);
                    Assert.Equal(0, setup.Sources[0].GatedFetches);
                    // Return to the original pointer target after the injected
                    // failure; select its new revision before generation ends.
                    window.MouseMove(new Point(1408, 160));
                    queuedAcrossCompletion = sceneCapture.Submit();
                    Assert.NotNull(queuedAcrossCompletion);
                    releaseCapture.Set();
                    await captureWorker.WaitAsync(TimeSpan.FromSeconds(5));
                    // No replacement Render has happened since the worker handoff.
                    // Completing generation must not erase the map already queued.
                    using (var feature = new InjectedSkiaFeature(768, 320, 1))
                    {
                        Assert.True(sceneCapture.Draw(feature));
                        using var pixels = feature.Snapshot();
                        Assert.True(IsRed(pixels.GetPixel(384, 160)),
                            "Capture completion revoked the queued map before replacement presentation.");
                    }
                    void AssertQueuedMapVisible()
                    {
                        using var feature = new InjectedSkiaFeature(768, 320, 1);
                        Assert.True(sceneCapture.Draw(feature));
                        using var pixels = feature.Snapshot();
                        Assert.True(IsRed(pixels.GetPixel(384, 160)));
                    }
                    var replacements = new List<PresentationMessage>();
                    control.PresentationMessageSinkForTesting = replacements.Add;
                    try
                    {
                        using var target = new RenderTargetBitmap(new PixelSize(768, 320));
                        using var drawing = target.CreateDrawingContext();
                        control.Render(drawing);
                        Assert.NotEmpty(replacements);
                        // Enqueue is not native presentation. Old queued content
                        // remains available even if the replacement is discarded.
                        AssertQueuedMapVisible();
                        foreach (var message in replacements) message.Packet?.Images.Close();
                        AssertQueuedMapVisible();
                    }
                    finally { control.PresentationMessageSinkForTesting = sceneSink; }
                    var replacementFault = new InvalidOperationException("replacement preview rejected");
                    var rejected = false;
                    control.PresentationMessageSinkForTesting = _ => { rejected = true; throw replacementFault; };
                    try
                    {
                        var failure = Record.Exception(() =>
                        {
                            using var target = new RenderTargetBitmap(new PixelSize(768, 320));
                            using var drawing = target.CreateDrawingContext();
                            control.Render(drawing);
                        });
                        Assert.True(rejected);
                        Assert.True(ReferenceEquals(replacementFault, failure)
                            || ReferenceEquals(replacementFault, adapter.FaultForTesting));
                        AssertQueuedMapVisible();
                    }
                    finally { control.PresentationMessageSinkForTesting = sceneSink; }
                    foreach (var delta in new[] { 8, -8, 0 })
                    {
                        window.MouseMove(new Point(1408 + delta, 160));
                        sceneCapture.Submit();
                        AssertQueuedMapVisible();
                        var span = 2 * WebMercator.WorldExtentMeters / (8 * 512);
                        Assert.InRange(Math.Abs(control.CompositionDrawnPositionForTesting!.Value.Center.X
                            - (world.X - delta * span)), 0, .001);
                    }
                    await Eventually(() =>
                    {
                        using var capture = window.CaptureRenderedFrame();
                        using var pixels = Decode(capture);
                        return IsRed(pixels.GetPixel(384, 160));
                    });
                    window.MouseUp(new Point(1408, 160), MouseButton.Left);
                    sceneCapture.DeliverMessages();
                    Assert.False(sceneCapture.Deliver(queuedAcrossCompletion));
                    using (var feature = new InjectedSkiaFeature(768, 320, 1))
                    {
                        var current = control.CompositionPacketForTesting;
                        Assert.True(queuedAcrossCompletion.Images.IsClosed);
                        Assert.Equal(current is not null, sceneCapture.Draw(feature));
                        using var pixels = feature.Snapshot();
                        if (current is null) Assert.All(pixels.Pixels, pixel => Assert.True(IsSentinel(pixel)));
                        else
                        {
                            using var images = current.Images.TryAcquire()!;
                            Assert.Null(images.Value.Scene);
                            using var expected = SKSurface.Create(new SKImageInfo(768, 320))!;
                            expected.Canvas.Clear(InjectedSkiaFeature.Sentinel);
                            expected.Canvas.DrawImage(images.Value.Geometry, current.Source.ToSkia(), current.Destination.ToSkia());
                            if (current.ShowLabels && images.Value.Labels is { } labels)
                                expected.Canvas.DrawImage(labels, current.Source.ToSkia(), current.Destination.ToSkia());
                            Assert.True(current.Overlay is null || current.Overlay.Overlays.Count == 0);
                            using var expectedImage = expected.Snapshot();
                            using var expectedPixels = SKBitmap.FromImage(expectedImage);
                            Assert.Equal(expectedPixels.Pixels, pixels.Pixels);
                        }
                    }
                    queuedAcrossCompletion = null;
                    sceneCapture.Dispose();
                    sceneCapture = null;
                }
                else Drag(1024);
                await Ready();
                Assert.Same(branch, Assert.Single(session.BranchesForTesting));
                Assert.Same(rawA, Raw(control.AdapterFrameLifetimeForTesting!.Frame, placement));
                Assert.Equal(generated, control.RetainedTileDiagnostics!.Value.GeneratedImages);
                Assert.Equal(0, setup.Sources[0].GatedFetches);
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.RetainedTileSceneProtectionForTesting == (0L, 0);
                });
            }
            finally
            {
                releaseCapture.Set();
                if (captureWorker is not null) await captureWorker.WaitAsync(TimeSpan.FromSeconds(5));
                sceneCapture?.Dispose();
                control.BeforePanBufferCaptureForTesting = null;
                setup.Sources[0].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StartupZoom_CompareSingleAndWorkerPairPendingPixels(bool pair, bool resultFirst)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            var deferred = new A1DeferredAdapter(adapter);
            await using var model = new MapModel(deferred, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
            var setup = CreatePixelContent("startup-planes", "#ff0000", "credit", PixelLineTileAtY(220));
            CompositionCapture? submissions = null;
            var previousLabelsHook = PresentationRenderer.BeforeLabelsForTesting;
            using var release = new ManualResetEventSlim();
            var generations = 0;
            Task? worker = null;
            try
            {
                control.BeforeSeparatedGenerationForTesting = lifetime =>
                {
                    Interlocked.Increment(ref generations);
                    lifetime.BeforeSeparatedSnapshotsForTesting = (geometry, labels) =>
                        DrawTwoPlanePattern(geometry, labels, lifetime.Frame.Viewport.Metrics);
                };
                model.SetContent(setup.Content);
                await model.StartAsync();
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                await Eventually(() => adapter.SessionForTesting.BranchesForTesting.Count > 0
                    && adapter.SessionForTesting.BranchesForTesting.All(branch =>
                    {
                        var submission = branch.CurrentSubmission;
                        return submission.Handle is not null && submission.Targets.Count > 0 && submission.Targets.All(target =>
                        {
                            var acquired = submission.Handle.TryAcquire(target.Tile);
                            try { return acquired.Outcome.Kind == TileLoadOutcomeKind.Ready; }
                            finally { acquired.Lease?.Dispose(); }
                        });
                    }));
                window.Show();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && control.AdapterFrameLifetimeForTesting?.IsSeparated == false
                        && !control.SeparatedFramePendingForTesting;
                });
                if (pair)
                {
                    model.SetCamera(new MapCamera(new LngLat(0, 0), 1.1));
                    await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                    await Eventually(() =>
                    {
                        using var capture = window.CaptureRenderedFrame();
                        return control.AdapterFrameLifetimeForTesting?.IsSeparated == true
                            && control.AdapterAcceptedSnapshotForTesting?.Camera.Zoom == 1.1
                            && !control.SeparatedFramePendingForTesting;
                    });
                    Assert.True(Volatile.Read(ref generations) > 0);
                }
                var source = control.AdapterFrameLifetimeForTesting!;
                Assert.Equal(pair, source.IsSeparated);
                var identity = control.AdapterFrameIdentityForTesting;
                var accepted = control.AdapterAcceptedSnapshotForTesting!;
                var viewport = source.Frame.Viewport;
                using var pin = source.TryAcquirePresentationReference()!;
                if (!pair) _ = pin.GetBufferedImage();
                Assert.True(pin.TryGetReadyImages(out var geometry, out var labels));
                Assert.Equal(pair, labels is not null);
                setup.Sources[0].HoldAllTiles();
                control.BeforeSeparatedGenerationForTesting = _ =>
                {
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                };
                submissions = new CompositionCapture(control);
                PresentationPacket Submit()
                {
                    var submitted = submissions.Submit();
                    Assert.Same(source, control.AdapterFrameLifetimeForTesting);
                    Assert.Equal(identity, control.AdapterFrameIdentityForTesting);
                    Assert.Same(accepted, control.AdapterAcceptedSnapshotForTesting);
                    Assert.Equal(viewport, source.Frame.Viewport);
                    Assert.Equal(pair, source.IsSeparated);
                    Assert.True(pin.TryGetReadyImages(out var sameGeometry, out var sameLabels));
                    Assert.Same(geometry, sameGeometry);
                    Assert.Same(labels, sameLabels);
                    Assert.False(control.PanPreviewActiveForTesting);
                    return submitted;
                }
                void Check(PresentationPacket op, double scale, string stage, bool showLabels = true)
                {
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    Assert.True(submissions.Draw(feature));
                    using var pixels = feature.Snapshot();
                    using var expectedFeature = new InjectedSkiaFeature(320, 320, 1);
                    var size = viewport.Metrics.LogicalSize;
                    using (var lease = expectedFeature.Lease())
                    {
                        var rect = SKRect.Create((float)(160 - size.Width * scale / 2),
                            (float)(160 - size.Height * scale / 2), (float)(size.Width * scale), (float)(size.Height * scale));
                        lease.SkCanvas.DrawImage(geometry!, rect);
                        if (showLabels && labels is not null) lease.SkCanvas.DrawImage(labels, rect);
                    }
                    using var expected = expectedFeature.Snapshot();
                    Assert.True(expected.Pixels.SequenceEqual(pixels.Pixels),
                        $"stage={stage} pair={pair} sequence={adapter.InputSequenceForTesting} source={viewport.Camera.Zoom} "
                        + $"requested={model.Snapshot.Camera.Zoom} transform={op.Destination} scale={scale}");
                    if (pair && showLabels) AssertTwoPlanePattern(pixels, 160, 160, 1, scale);
                }
                var sourceZoom = accepted.Camera.Zoom;
                Assert.True(adapter.RequestCamera(new MapCamera(accepted.Camera.Center, sourceZoom + 0.5)));
                adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                Check(Submit(), Math.Sqrt(2), "first-aligned");
                Assert.True(adapter.RequestCamera(new MapCamera(accepted.Camera.Center, sourceZoom + 0.75)));
                var second = model.Snapshot;
                var result = deferred.Results.Last();
                Check(Submit(), Math.Sqrt(2), "second-pending");
                if (resultFirst) adapter.DeliverInputOriginResultForTesting(result);
                else await adapter.ApplyAsync(second, CancellationToken.None);
                Check(Submit(), Math.Sqrt(2), "one-side");
                if (resultFirst) await adapter.ApplyAsync(second, CancellationToken.None);
                else adapter.DeliverInputOriginResultForTesting(result);
                Check(Submit(), Math.Pow(2, 0.75), "second-aligned");
                if (pair)
                {
                    var pixelsBefore = control.SeparatedPixelsForTesting;
                    var referencesBefore = source.ReferenceCountForTesting;
                    Assert.True(adapter.RequestCamera(new MapCamera(accepted.Camera.Center, sourceZoom + 0.9)));
                    adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                    await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                    var failed = Submit();
                    var reachedLabels = false;
                    PresentationRenderer.BeforeLabelsForTesting = () =>
                    {
                        reachedLabels = true;
                        throw new InvalidOperationException("labels draw fault");
                    };
                    using (var feature = new InjectedSkiaFeature(320, 320, 1))
                    {
                        Assert.Throws<InvalidOperationException>(() => submissions.Draw(feature));
                        using var partial = feature.Snapshot();
                        Assert.Contains(partial.Pixels, IsRed);
                        Assert.DoesNotContain(partial.Pixels, p => p == SKColors.Blue);
                    }
                    Assert.True(reachedLabels);
                    PresentationRenderer.BeforeLabelsForTesting = previousLabelsHook;
                    Assert.True(adapter.RequestCamera(new MapCamera(accepted.Camera.Center, sourceZoom + 1.25)));
                    var outside = model.Snapshot;
                    var outsideResult = deferred.Results.Last();
                    Check(Submit(), Math.Pow(2, 0.75), "failed-labels-not-committed");
                    if (resultFirst) adapter.DeliverInputOriginResultForTesting(outsideResult);
                    else await adapter.ApplyAsync(outside, CancellationToken.None);
                    Check(Submit(), Math.Pow(2, 0.75), "outside-one-side-keeps-labels");
                    if (resultFirst) await adapter.ApplyAsync(outside, CancellationToken.None);
                    else adapter.DeliverInputOriginResultForTesting(outsideResult);
                    Check(Submit(), Math.Pow(2, 1.25), "outside-aligned-hides-labels", false);
                    var heldGeometryOnly = Submit();
                    Check(heldGeometryOnly, Math.Pow(2, 1.25), "outside-drawn", false);
                    Assert.True(adapter.RequestCamera(new MapCamera(accepted.Camera.Center, sourceZoom + 0.5)));
                    var inside = model.Snapshot;
                    var insideResult = deferred.Results.Last();
                    submissions.DeliverMessages();
                    Assert.False(submissions.Deliver(heldGeometryOnly)); // the stale packet is never re-adopted
                    // Input hold (stage 6 restore fix): heldGeometryOnly was drawn over the
                    // whole viewport just above ("outside-drawn"), so exactly that map
                    // stays, pixel for pixel, without hit evidence.
                    Assert.NotNull(control.CompositionHandlerForTesting!.HoldTarget);
                    Check(heldGeometryOnly, Math.Pow(2, 1.25), "inside-held-drawn-map", false);
                    Assert.Null(control.CompositionHandlerForTesting.HitEvidence);
                    Check(Submit(), Math.Pow(2, 1.25), "inside-pending-no-label-revival", false);
                    if (resultFirst) adapter.DeliverInputOriginResultForTesting(insideResult);
                    else await adapter.ApplyAsync(inside, CancellationToken.None);
                    Check(Submit(), Math.Pow(2, 1.25), "inside-one-side-no-label-revival", false);
                    if (resultFirst) await adapter.ApplyAsync(inside, CancellationToken.None);
                    else adapter.DeliverInputOriginResultForTesting(insideResult);
                    Check(Submit(), Math.Sqrt(2), "inside-aligned-restores-labels");
                    Assert.Equal(pixelsBefore, control.SeparatedPixelsForTesting);
                    Assert.Equal(referencesBefore, source.ReferenceCountForTesting);
                }
                worker = control.SeparatedFrameTaskForTesting;
            }
            finally
            {
                release.Set();
                submissions?.Dispose();
                PresentationRenderer.BeforeLabelsForTesting = previousLabelsHook;
                setup.Sources[0].ReleaseHeldTile();
                if (worker is not null) await worker.WaitAsync(TimeSpan.FromSeconds(5));
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PanRelease_PreservesPointerTranslationAtEveryInputBoundary(bool resultFirst, bool zoomFirst)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            var deferred = new A1DeferredAdapter(adapter);
            var tile = new TilePlacement(new TileId(3, 4, 4), 0);
            var world = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256), new TileGeometryContext(tile, 512));
            await using var model = new MapModel(deferred, new MapCamera(WebMercator.Unproject(world), 3), new MapViewport(320, 320, 1));
            var setup = CreatePixelContent("release-boundaries", "#ff0000", "credit", PixelLineTileAtY(220));
            CompositionCapture? submissions = null;
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                await Eventually(() => adapter.SessionForTesting.BranchesForTesting.All(branch =>
                {
                    var submission = branch.CurrentSubmission;
                    return submission.Handle is not null && submission.Targets.Count > 0 && submission.Targets.All(target =>
                    {
                        var acquired = submission.Handle.TryAcquire(target.Tile);
                        try { return acquired.Outcome.Kind == TileLoadOutcomeKind.Ready; }
                        finally { acquired.Lease?.Dispose(); }
                    });
                }) && adapter.SessionForTesting.BranchesForTesting.Count > 0);
                window.Show();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true;
                });
                setup.Sources[0].HoldAllTiles();
                if (zoomFirst)
                {
                    Assert.True(adapter.RequestCamera(new MapCamera(model.Snapshot.Camera.Center, 3.25)));
                    adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                    await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                }
                var beforeCamera = model.Snapshot.Camera;
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 180));
                var preview = Assert.IsType<PanPreviewImage>(control.PanPreviewImageForTesting);
                var pixelViewport = preview.Viewport;
                var owner = control.AdapterFrameLifetimeForTesting;
                var accepted = control.AdapterAcceptedSnapshotForTesting;
                var visual = control.PanPreviewVisualCenterForTesting;
                Assert.False(control.PanBufferGenerationPendingForTesting);
                submissions = new CompositionCapture(control);
                double RowWithEligibility(SKBitmap pixels, PresentationPacket packet, string boundary)
                {
                    var rows = RedRowsAtX(pixels, 160);
                    if (rows.Length != 0) return rows.Average();
                    Assert.Fail($"boundary={boundary} no red pixels; resultFirst={resultFirst} zoomFirst={zoomFirst}; "
                        + $"packet={packet.Stamp} position={packet.Position} destination={packet.Destination}; "
                        + $"applied={adapter.SnapshotForTesting?.Revision}/{adapter.SnapshotForTesting?.Camera} accepted={control.AdapterFrameIdentityForTesting} requested={model.Snapshot.Revision}/{model.Snapshot.Camera}");
                    return double.NaN;
                }
                SKBitmap DrawBoundary(string boundary)
                {
                    var packet = submissions.Submit();
                    Assert.Same(preview, control.PanPreviewImageForTesting);
                    Assert.Equal(pixelViewport, preview.Viewport);
                    Assert.Equal(visual, control.PanPreviewVisualCenterForTesting);
                    Assert.Same(owner, control.AdapterFrameLifetimeForTesting);
                    Assert.Same(accepted, control.AdapterAcceptedSnapshotForTesting);
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    Assert.True(submissions.Draw(feature));
                    var pixels = feature.Snapshot();
                    var expectedRow = 160 - 36 * Math.Pow(2, beforeCamera.Zoom - 3) + 20;
                    var row = RowWithEligibility(pixels, packet, boundary);
                    Assert.True(Math.Abs(row - expectedRow) <= 2,
                        $"boundary={boundary} row={row} expected={expectedRow}; "
                        + $"request={model.Snapshot.Revision}/{model.Snapshot.Camera} applied={adapter.SnapshotForTesting?.Revision}; "
                        + $"previewCamera={pixelViewport.Camera} visual={visual}");
                    return pixels;
                }
                using var dragged = DrawBoundary("dragging");
                window.MouseUp(new Point(160, 180), MouseButton.Left);
                var releaseSnapshot = model.Snapshot;
                var releaseResult = deferred.Results.Last();
                AssertCameraNear(CenterAfterPointerMove(beforeCamera, new Point(160, 160), new Point(160, 180)),
                    beforeCamera.Zoom, releaseSnapshot.Camera);
                using var pending = DrawBoundary("up-pending");
                if (resultFirst) adapter.DeliverInputOriginResultForTesting(releaseResult);
                else await adapter.ApplyAsync(releaseSnapshot, CancellationToken.None);
                using var half = DrawBoundary(resultFirst ? "result-only" : "apply-only");
                if (resultFirst) await adapter.ApplyAsync(releaseSnapshot, CancellationToken.None);
                else adapter.DeliverInputOriginResultForTesting(releaseResult);
                using var aligned = DrawBoundary("aligned");
                var releasedRow = RowWithEligibility(aligned, control.CompositionPacketForTesting!, "aligned-result");
                Assert.True(adapter.RequestCamera(new MapCamera(releaseSnapshot.Camera.Center, beforeCamera.Zoom + 0.25)));
                adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                // Independent zoom about visible centre; the preceding 20px pan
                // must scale once, not disappear or be added a second time.
                var expectedZoomRow = 160 + (releasedRow - 160) * Math.Pow(2, 0.25);
                var zoomRow = double.NaN;
                // The last drawn frame stays in place while the worker acquires the zoomed frame.
                await Eventually(() =>
                {
                    var zoomOperation = submissions.Submit();
                    using var zoomFeature = new InjectedSkiaFeature(320, 320, 1);
                    Assert.True(submissions.Draw(zoomFeature));
                    using var zoomPixels = zoomFeature.Snapshot();
                    zoomRow = RowWithEligibility(zoomPixels, zoomOperation, "following-zoom");
                    if (Math.Abs(zoomRow - expectedZoomRow) <= 2) return true;
                    Assert.InRange(zoomRow, releasedRow - 2, releasedRow + 2);
                    return false;
                });
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                var downPacket = submissions.Submit();
                using var downFeature = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(submissions.Draw(downFeature));
                using var downPixels = downFeature.Snapshot();
                Assert.InRange(RowWithEligibility(downPixels, downPacket, "following-press") - zoomRow, -2, 2);
            }
            finally
            {
                submissions?.Dispose();
                setup.Sources[0].ReleaseHeldTile();
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, "draw")]
    [InlineData(true, "draw")]
    [InlineData(false, "undrawn")]
    [InlineData(false, "missing")]
    [InlineData(false, "fault")]
    [InlineData(false, "race")]
    [InlineData(false, "reverse")]
    [InlineData(false, "wrapper")]
    [InlineData(false, "move")]
    [InlineData(false, "press")]
    public async Task PreviewZoom_NextInputPendingKeepsDrawnPixelMapping(bool resultFirst, string mode)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var oldTrace = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
            Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", resultFirst ? "1" : null);
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            var deferred = new A1DeferredAdapter(adapter);
            await using var model = new MapModel(deferred, new MapCamera(new LngLat(0, 0), 0.5),
                new MapViewport(320, 320, 1));
            var setup = CreatePixelContent("preview-pending", "#ff0000", "credit", PixelLineTileAtY(220));
            CompositionCapture? capture = null;
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                await Eventually(() => adapter.SessionForTesting.BranchesForTesting.Count > 0
                    && adapter.SessionForTesting.BranchesForTesting.All(branch =>
                    {
                        var submission = branch.CurrentSubmission;
                        if (submission.Handle is null || submission.Targets.Count == 0) return false;
                        return submission.Targets.All(target =>
                        {
                            var acquired = submission.Handle.TryAcquire(target.Tile);
                            try { return acquired.Outcome.Kind == TileLoadOutcomeKind.Ready; }
                            finally { acquired.Lease?.Dispose(); }
                        });
                    }));
                window.Show();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && control.AdapterFrameLifetimeForTesting?.IsSeparated == false
                        && !control.SeparatedFramePendingForTesting;
                });
                var owner = control.AdapterFrameLifetimeForTesting!;
                var identity = control.AdapterFrameIdentityForTesting;
                var accepted = control.AdapterAcceptedSnapshotForTesting!;
                setup.Sources[0].HoldAllTiles();
                // Real captured pixels; this fixture does not simulate a drag.
                var preview = PanPreviewImage.Capture(owner, accepted);
                var viewport = preview.Viewport;
                var bounds = preview.RasterBounds;
                var image = preview.Image;
                var visualCenter = WebMercator.Unproject(viewport.Camera.CenterWorld);
                void SetField(string name, object? value) => typeof(MapControl).GetField(name,
                    BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, value);
                object? Field(string name) => typeof(MapControl).GetField(name,
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control);
                SetField("_panPreviewImage", preview); // control owns and disposes the capture.
                SetField("_panPreviewVisualCenter", visualCenter);
                capture = new CompositionCapture(control);
                void CheckSource()
                {
                    Assert.Same(owner, control.AdapterFrameLifetimeForTesting);
                    Assert.Equal(identity, control.AdapterFrameIdentityForTesting);
                    Assert.Same(accepted, control.AdapterAcceptedSnapshotForTesting);
                    Assert.Same(preview, control.PanPreviewImageForTesting);
                    Assert.Same(image, preview.Image);
                    Assert.Equal(viewport, preview.Viewport);
                    Assert.Equal(bounds, preview.RasterBounds);
                    Assert.Equal(visualCenter, control.PanPreviewVisualCenterForTesting);
                    Assert.Null(control.PanPreviewCandidateIdentityForTesting);
                    Assert.False((bool)Field("_panPreviewHeldForBuffer")!);
                    Assert.False((bool)Field("_panPreviewMovementDisabled")!);
                    Assert.False(control.IsPanningForTesting);
                    Assert.Equal(0, (int)Field("_suppressRetainedFrameForPanPreview")!);
                    Assert.True(preview.IsDisplayEligible);
                    Assert.Empty(accepted.Overlays);
                    Assert.Equal(MapPresentationMode.AdapterLive, control.PresentationModeForTesting);
                    Assert.False(control.SeparatedFramePendingForTesting);
                }
                PresentationPacket Submit()
                {
                    CheckSource();
                    var submitted = capture.Submit();
                    Assert.NotNull(submitted);
                    CheckSource();
                    return submitted;
                }
                SKBitmap Draw(PresentationPacket packet)
                {
                    capture.Deliver(packet);
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    using (var clear = feature.Lease()) clear.SkCanvas.Clear(SKColors.Transparent);
                    Assert.True(capture.Draw(feature));
                    return feature.Snapshot();
                }
                void CheckPixels(PresentationPacket operation, double scale)
                {
                    using var actual = Draw(operation);
                    using var surface = SKSurface.Create(new SKImageInfo(320, 320))!;
                    surface.Canvas.Clear(SKColors.Transparent);
                    // Independent central crop of the entire owned preview raster.
                    // Visual centre is unchanged, so its offset is exactly zero.
                    var size = viewport.Metrics.LogicalSize;
                    surface.Canvas.DrawImage(image, SKRect.Create(
                        (float)(160 - size.Width * scale / 2 + bounds.X * scale),
                        (float)(160 - size.Height * scale / 2 + bounds.Y * scale),
                        (float)(bounds.Width * scale), (float)(bounds.Height * scale)));
                    using var expectedImage = surface.Snapshot();
                    using var expected = SKBitmap.FromImage(expectedImage);
                    Assert.Equal(expected.Pixels, actual.Pixels);
                    var row = 160 + (220 - 256) * Math.Sqrt(2) * scale;
                    Assert.InRange(RedRowCenterAtX(actual, 80), row - 2, row + 2);
                    Assert.InRange(RedRowCenterAtX(actual, 240), row - 2, row + 2);
                }
                Assert.True(adapter.RequestCamera(new MapCamera(accepted.Camera.Center, 1.25)));
                adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                var first = Submit();
                var holds = mode is not ("undrawn" or "missing" or "fault" or "race");
                if (mode == "reverse")
                {
                    var duplicate = Submit();
                    Assert.Equal(first.Stamp, duplicate.Stamp);
                    CheckPixels(duplicate, Math.Pow(2, 0.75));
                    var postsBefore = capture.PostedCount;
                    CheckPixels(first, Math.Pow(2, 0.75));
                    Assert.Equal(postsBefore, capture.PostedCount);
                    var saved = typeof(AvaloniaMapPresentationAdapter).GetField("_previewDrawnMapping",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(adapter)!;
                    Assert.Equal(first.Stamp.Revision, saved.GetType().GetProperty("Ordinal")!.GetValue(saved));
                }
                else if (holds) CheckPixels(first, Math.Pow(2, 0.75));
                if (mode is "missing" or "fault" or "race")
                {
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    var injected = false;
                    feature.BeforeCanvas = () =>
                    {
                        if (mode == "fault")
                        {
                            injected = true;
                            throw new InvalidOperationException("preview draw failure");
                        }
                        if (mode != "race" || injected) return;
                        injected = true;
                        Assert.True(adapter.RequestCamera(new MapCamera(accepted.Camera.Center, 1.5)));
                    };
                    if (mode == "fault") Assert.Throws<InvalidOperationException>(() => capture.Draw(feature));
                    else Assert.Equal(mode != "missing", capture.Draw(mode == "missing" ? null : feature));
                    if (mode is "fault" or "race") Assert.True(injected);
                }
                if (mode != "race") Assert.True(adapter.RequestCamera(new MapCamera(accepted.Camera.Center, 1.5)));
                var second = model.Snapshot;
                var result = deferred.Results.Last();
                capture.DeliverMessages();
                Assert.False(capture.Deliver(first));
                var pending = Submit();
                CheckPixels(pending, holds ? Math.Pow(2, 0.75) : 1);
                if (resultFirst) adapter.DeliverInputOriginResultForTesting(result);
                else await adapter.ApplyAsync(second, CancellationToken.None);
                CheckPixels(Submit(), holds ? Math.Pow(2, 0.75) : 1);
                if (resultFirst) await adapter.ApplyAsync(second, CancellationToken.None);
                else adapter.DeliverInputOriginResultForTesting(result);
                var aligned = Submit();
                CheckPixels(aligned, 2);
                Assert.False(capture.Deliver(pending));
                CheckPixels(aligned, 2);
                {
                    var late = Submit(); // No successful draw of this op yet.
                    Assert.True(adapter.RequestCamera(new MapCamera(accepted.Camera.Center, 1.75)));
                    var held = Submit();
                    CheckPixels(held, 2);
                    if (mode == "wrapper")
                    {
                        var original = preview;
                        var used = control.SeparatedPixelsForTesting;
                        var replacement = original.RetainPixels(new PanPreviewDisplayEligibility());
                        typeof(MapControl).GetMethod("SetPanPreviewImage", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .Invoke(control, [replacement]);
                        original.Dispose();
                        preview = replacement;
                        Assert.Equal(used, control.SeparatedPixelsForTesting);
                        Assert.False(capture.Deliver(held));
                        Assert.False(capture.Deliver(late));
                        Assert.Null(typeof(AvaloniaMapPresentationAdapter).GetField("_previewDrawnMapping",
                            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(adapter));
                        adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                        await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                        CheckPixels(Submit(), Math.Pow(2, 1.25));
                        Assert.True(adapter.RequestCamera(new MapCamera(accepted.Camera.Center, 2)));
                        CheckPixels(Submit(), Math.Pow(2, 1.25));
                    }
                    else
                    {
                        if (mode == "move") typeof(MapControl).GetMethod("MovePanPreviewVisualCenter",
                            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, [new Point(160, 160), new Point(170, 160)]);
                        else if (mode == "press") window.MouseDown(new Point(160, 160), MouseButton.Left);
                        else adapter.SetAttached(false);
                        if (mode is "move" or "press") capture.Submit();
                        else capture.DeliverMessages();
                        Assert.False(capture.Deliver(held));
                        Assert.False(capture.Deliver(late));
                    }
                }
            }
            finally
            {
                capture?.Dispose();
                setup.Sources[0].ReleaseHeldTile();
                window.Close();
                await control.DisposeAsync();
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", oldTrace);
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, "draw")]
    [InlineData(true, "draw")]
    [InlineData(false, "undrawn")]
    [InlineData(false, "fault")]
    [InlineData(false, "missing")]
    [InlineData(false, "race")]
    [InlineData(false, "reverse")]
    [InlineData(false, "viewport")]
    [InlineData(false, "overlay")]
    [InlineData(false, "content")]
    [InlineData(false, "source")]
    public async Task ReadyZoom_NextInputPendingKeepsLastDrawnMapping(bool resultFirst, string drawMode)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            // Prepare source tiles before compositor adoption: this test requires
            // the initial single raster, not a later separated refresh.
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            var deferred = new A1DeferredAdapter(adapter);
            await using var model = new MapModel(deferred, new MapCamera(new LngLat(0, 0), 0.5),
                new MapViewport(320, 320, 1));
            var setup = CreatePixelContent("pending-fallback", "#ff0000", "credit", PixelLineTileAtY(220));
            CompositionCapture? capture = null;
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();
                var initial = model.Snapshot;
                await adapter.ApplyAsync(initial, CancellationToken.None);
                await Eventually(() => adapter.SessionForTesting.BranchesForTesting.Count > 0
                    && adapter.SessionForTesting.BranchesForTesting.All(branch =>
                    {
                        var submission = branch.CurrentSubmission;
                        if (submission.Handle is null || submission.Targets.Count == 0) return false;
                        return submission.Targets.All(target =>
                        {
                            var acquired = submission.Handle.TryAcquire(target.Tile);
                            try { return acquired.Outcome.Kind == TileLoadOutcomeKind.Ready; }
                            finally { acquired.Lease?.Dispose(); }
                        });
                    }));
                window.Show();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && !control.SeparatedFramePendingForTesting
                        && control.AdapterFrameLifetimeForTesting?.IsSeparated == false
                        && control.AdapterFrameLifetimeForTesting?.TryGetReadyImages(out _, out _) == true;
                });
                var source = control.AdapterFrameLifetimeForTesting!;
                var identity = control.AdapterFrameIdentityForTesting;
                var accepted = control.AdapterAcceptedSnapshotForTesting!;
                using var pin = source.TryAcquirePresentationReference()!;
                var image = pin.GetBufferedImage();
                Assert.False(source.IsSeparated); // This case isolates the initial single raster.
                setup.Sources[0].HoldAllTiles();
                capture = new CompositionCapture(control);

                void CheckSource()
                {
                    Assert.Same(source, control.AdapterFrameLifetimeForTesting);
                    Assert.Equal(identity, control.AdapterFrameIdentityForTesting);
                    Assert.Same(accepted, control.AdapterAcceptedSnapshotForTesting);
                    Assert.Same(image, pin.GetBufferedImage());
                    Assert.False(control.PanPreviewActiveForTesting);
                    Assert.Equal(0, (int)typeof(MapControl).GetField("_suppressRetainedFrameForPanPreview",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!);
                    Assert.Equal(MapPresentationMode.AdapterLive, control.PresentationModeForTesting);
                    Assert.False(control.SeparatedFramePendingForTesting);
                }
                PresentationPacket Submit()
                {
                    CheckSource();
                    var submitted = capture.Submit();
                    Assert.NotNull(submitted);
                    CheckSource();
                    return submitted;
                }
                SKBitmap Draw(PresentationPacket packet)
                {
                    capture.Deliver(packet);
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    Assert.True(capture.Draw(feature));
                    return feature.Snapshot();
                }
                void CheckPixels(PresentationPacket operation, double scale)
                {
                    using var actual = Draw(operation);
                    using var expectedFeature = new InjectedSkiaFeature(320, 320, 1);
                    var size = source.Frame.Viewport.Metrics.LogicalSize;
                    using (var lease = expectedFeature.Lease()) lease.SkCanvas.DrawImage(image, SKRect.Create(
                        (float)(160 - size.Width * scale / 2), (float)(160 - size.Height * scale / 2),
                        (float)(size.Width * scale), (float)(size.Height * scale)));
                    using var expected = expectedFeature.Snapshot();
                    Assert.Equal(expected.Pixels, actual.Pixels);
                    // The red line is deliberately away from the centre.
                    var row = 160 + (220 - 256) * Math.Pow(2, 0.5) * scale;
                    Assert.InRange(RedRowCenterAtX(actual, 80), row - 2, row + 2);
                    Assert.InRange(RedRowCenterAtX(actual, 240), row - 2, row + 2);
                }

                Assert.True(adapter.RequestCamera(new MapCamera(initial.Camera.Center, 1.25)));
                adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                var first = Submit();
                Assert.Equal(1.25, first.Position.Zoom);
                PresentationPacket? older = null;
                if (drawMode == "reverse") { older = first; first = Submit(); }
                var shouldHold = drawMode is not ("undrawn" or "fault" or "missing" or "race");
                var countsBeforeDraw = source.ReferenceCountForTesting;
                var pixelsBeforeDraw = control.SeparatedPixelsForTesting;
                if (shouldHold) CheckPixels(first, Math.Pow(2, 0.75));
                if (drawMode == "reverse")
                {
                    Assert.Equal(older!.Stamp, first.Stamp);
                    var postsBefore = capture.PostedCount;
                    using var olderPixels = Draw(older!);
                    Assert.Equal(postsBefore, capture.PostedCount); // identical packet is deduplicated
                    var mapping = typeof(AvaloniaMapPresentationAdapter).GetField("_drawnMapping",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(adapter)!;
                    Assert.Equal(first.Stamp.Revision, mapping.GetType().GetProperty("Ordinal")!.GetValue(mapping));
                }
                if (drawMode == "fault")
                {
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    feature.BeforeCanvas = () => throw new InvalidOperationException("draw fault");
                    Assert.Throws<InvalidOperationException>(() => capture.Draw(feature));
                }
                if (drawMode == "missing")
                {
                    Assert.False(capture.Draw(null));
                }
                if (drawMode == "race")
                {
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    var injected = false;
                    feature.BeforeCanvas = () =>
                    {
                        if (injected) return;
                        injected = true;
                        Assert.True(adapter.RequestCamera(new MapCamera(initial.Camera.Center, 1.5)));
                    };
                    Assert.True(capture.Draw(feature));
                }
                Assert.Equal(countsBeforeDraw, source.ReferenceCountForTesting);
                Assert.Equal(pixelsBeforeDraw, control.SeparatedPixelsForTesting);

                if (drawMode != "race") Assert.True(adapter.RequestCamera(new MapCamera(initial.Camera.Center, 1.5)));
                var secondSnapshot = model.Snapshot;
                var secondResult = deferred.Results.Last();
                capture.DeliverMessages();
                Assert.False(capture.Deliver(first)); // a stale message cannot restore the old epoch
                var pending = Submit();
                CheckPixels(pending, shouldHold ? Math.Pow(2, 0.75) : 1);
                if (resultFirst) adapter.DeliverInputOriginResultForTesting(secondResult);
                else await adapter.ApplyAsync(secondSnapshot, CancellationToken.None);
                var half = Submit();
                CheckPixels(half, shouldHold ? Math.Pow(2, 0.75) : 1);
                if (resultFirst) await adapter.ApplyAsync(secondSnapshot, CancellationToken.None);
                else adapter.DeliverInputOriginResultForTesting(secondResult);
                var aligned = Submit();
                CheckPixels(aligned, 2);
                Assert.False(capture.Deliver(pending));
                CheckPixels(aligned, 2);
                // Successful later drawing can establish a new mapping even if
                // the first op was never drawn, failed, or lost a race.
                {
                    Assert.True(adapter.RequestCamera(new MapCamera(initial.Camera.Center, 1.75)));
                    var terminalHeld = Submit();
                    CheckPixels(terminalHeld, 2);
                    if (drawMode == "source") control.RetireAdapterFrame();
                    else if (drawMode == "viewport")
                        Assert.True(adapter.RequestViewport(new MapViewport(321, 320, 1)));
                    else if (drawMode == "overlay")
                    {
                        model.ReplaceOverlays([new MapMarker("clear-held", initial.Camera.Center, new MapOverlayColor(255, 0, 0, 255), 10)]);
                        await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                    }
                    else if (drawMode == "content")
                    {
                        model.SetContent(CreatePixelContent("replacement", "#0000ff", "other", PixelLineTileAtY(220)).Content);
                        await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                    }
                    else adapter.SetAttached(false);
                    capture.DeliverMessages();
                    Assert.False(capture.Deliver(terminalHeld));
                    Assert.Null(typeof(AvaloniaMapPresentationAdapter).GetField("_drawnMapping",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(adapter));
                }
            }
            finally
            {
                capture?.Dispose();
                setup.Sources[0].ReleaseHeldTile();
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisplayedPanCapture_RejectsCompletedUnpublishedImageOnNewInputOrFault(bool fault)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 321, Height = 317, Content = control };
            window.Show();
            var setup = CreatePixelContent("unpublished-preview", "#ff0000", "credit", PixelLineTileAtY(0));
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(321, 317, 1));
            PanPreviewImage? old = null;
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true && !control.SeparatedFramePendingForTesting;
                });
                model.SetCamera(new MapCamera(new LngLat(0.01, 0), 1));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterAcceptedSnapshotForTesting?.Camera.Center == new LngLat(0.01, 0)
                        && control.AdapterFrameLifetimeForTesting?.IsSeparated == true
                        && !control.SeparatedFramePendingForTesting;
                });
                var owner = control.AdapterFrameLifetimeForTesting!;
                var identity = control.AdapterFrameIdentityForTesting;
                var accepted = control.AdapterAcceptedSnapshotForTesting!;
                var attribution = control.CurrentAttribution;
                setup.Sources[0].HoldAllTiles();
                Assert.True(adapter.RequestCamera(new MapCamera(accepted.Camera.Center, 1.25)));
                await Eventually(() => adapter.SnapshotForTesting?.Camera == model.Snapshot.Camera);
                // Install existing display pixels without pumping candidate adoption.
                // The tested capture and publication below are the real control path.
                old = PanPreviewImage.Capture(owner, accepted);
                typeof(MapControl).GetField("_panPreviewImage", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, old);
                var used = control.SeparatedPixelsForTesting;
                var cameraBefore = model.Snapshot.Camera;
                var latestCamera = new MapCamera(accepted.Camera.Center, 1.5);
                var injected = new InvalidOperationException("completed preview boundary");
                SKImage? unpublished = null;
                var calls = 0;
                control.AfterDisplayedPanCaptureForTesting = completed =>
                {
                    control.AfterDisplayedPanCaptureForTesting = null;
                    calls++;
                    unpublished = completed.Image;
                    Assert.Equal(1.25, completed.Viewport.Camera.Zoom);
                    Assert.True(control.SeparatedPixelsForTesting > used);
                    if (fault) throw injected;
                    Assert.True(adapter.RequestCamera(latestCamera));
                };
                typeof(MapControl).GetMethod("TryCapturePanPreview", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, null);
                Assert.Equal(1, calls);
                Assert.NotNull(unpublished);
                Assert.Equal(IntPtr.Zero, unpublished.Handle);
                Assert.Same(old, control.PanPreviewImageForTesting);
                Assert.True(old.HasImage);
                Assert.Same(owner, control.AdapterFrameLifetimeForTesting);
                Assert.Equal(identity, control.AdapterFrameIdentityForTesting);
                Assert.Same(accepted, control.AdapterAcceptedSnapshotForTesting);
                Assert.Same(attribution, control.CurrentAttribution);
                Assert.Equal(used, control.SeparatedPixelsForTesting);
                Assert.Equal(fault ? cameraBefore : latestCamera, model.Snapshot.Camera);
                if (fault) Assert.Same(injected, adapter.FaultForTesting);
            }
            finally
            {
                control.AfterDisplayedPanCaptureForTesting = null;
                setup.Sources[0].ReleaseHeldTile(); window.Close(); await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadyZoom_InitialSingleKeepsScaledPixelsAcrossBoundary(bool zoomIn)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var setup = CreatePixelContent("single-wheel-boundary", "#ff0000", "credit", PixelLineTileAtY(0));
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 4), new MapViewport(320, 320, 1));
            using var release = new ManualResetEventSlim();
            control.BeforeSeparatedGenerationForTesting = _ =>
            {
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            };
            CompositionCapture? submissions = null;
            Task? worker = null;
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                await Eventually(() =>
                {
                    var branches = adapter.SessionForTesting.BranchesForTesting;
                    if (branches.Count == 0) return false;
                    foreach (var branch in branches)
                    {
                        var submission = branch.CurrentSubmission;
                        if (submission.Handle is null || submission.Targets.Count == 0) return false;
                        foreach (var placement in submission.Targets)
                        {
                            var acquired = submission.Handle.TryAcquire(placement.Tile);
                            try { if (acquired.Outcome.Kind != TileLoadOutcomeKind.Ready) return false; }
                            finally { acquired.Lease?.Dispose(); }
                        }
                    }
                    return true;
                });
                window.Show();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && control.AdapterFrameLifetimeForTesting?.IsSeparated == false
                        && control.AdapterFrameLifetimeForTesting.TryGetReadyImages(out _, out _);
                });
                var source = control.AdapterFrameLifetimeForTesting!;
                var identity = control.AdapterFrameIdentityForTesting;
                using var pin = source.TryAcquirePresentationReference()!;
                var readyImage = pin.GetBufferedImage();
                var budgetBeforeInput = control.SeparatedPixelsForTesting;
                using var baselineOperation = new FrameDrawOperation(source.TryAcquirePresentationReference()!, new SizeD(320, 320));
                using var baselineFeature = new InjectedSkiaFeature(320, 320, 1);
                baselineOperation.RenderForTesting(baselineFeature);
                using var baseline = baselineFeature.Snapshot();
                Assert.Contains(baseline.Pixels, IsRed);
                Assert.Contains(baseline.Pixels, p => !IsRed(p));
                adapter.AllowFrameCandidateAcquisitionForTesting = static () => false;
                submissions = new CompositionCapture(control);
                PresentationPacket? previousSelected = null;
                foreach (var wheel in zoomIn ? new[] { 3, 1, 1, 1, -1, -1 } : new[] { -3, -1, -1, -1, 1, 1 })
                {
                    var revision = model.Snapshot.Revision;
                    PresentationPacket? operation = null;
                    window.MouseWheel(new Point(160, 160), new Vector(0, wheel));
                    await Eventually(() =>
                    {
                        operation = submissions.Submit();
                        return model.Snapshot.Revision > revision && operation.Position.Zoom == model.Snapshot.Camera.Zoom
                            && adapter.SnapshotForTesting?.Camera == model.Snapshot.Camera;
                    });
                    Assert.Same(source, control.AdapterFrameLifetimeForTesting);
                    Assert.Equal(identity, control.AdapterFrameIdentityForTesting);
                    Assert.False(source.IsSeparated);
                    Assert.True(source.TryGetReadyImages(out _, out _));
                    Assert.Same(readyImage, pin.GetBufferedImage());
                    Assert.Equal(budgetBeforeInput, control.SeparatedPixelsForTesting);
                    Assert.NotNull(operation);
                    var scale = Math.Pow(2, model.Snapshot.Camera.Zoom - source.Frame.Viewport.Camera.Zoom);
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    Assert.True(submissions.Draw(feature));
                    using var bitmap = feature.Snapshot();
                    var sourceSize = source.Frame.Viewport.Metrics.LogicalSize;
                    Assert.Equal(sourceSize.Width * scale,
                        operation.Destination.Width, 7);
                    // Independent centred-camera mapping. Use the whole owned
                    // raster, including ceil pixels, just as a single image must.
                    using var expectedFeature = new InjectedSkiaFeature(320, 320, 1);
                    using (var lease = expectedFeature.Lease())
                        lease.SkCanvas.DrawImage(pin.GetBufferedImage(), SKRect.Create(
                            (float)(160 - sourceSize.Width * scale / 2),
                            (float)(160 - sourceSize.Height * scale / 2),
                            (float)(sourceSize.Width * scale), (float)(sourceSize.Height * scale)));
                    using var expected = expectedFeature.Snapshot();
                    Assert.Equal(expected.Pixels, bitmap.Pixels);
                    Assert.False(baseline.Pixels.SequenceEqual(bitmap.Pixels));
                    if (previousSelected is not null)
                    {
                        using var staleFeature = new InjectedSkiaFeature(320, 320, 1);
                        Assert.False(submissions.Deliver(previousSelected));
                        Assert.True(submissions.Draw(staleFeature));
                        using var stale = staleFeature.Snapshot();
                        Assert.Equal(bitmap.Pixels, stale.Pixels); // still only the current pair
                    }
                    previousSelected = operation;
                }
                Assert.Equal(zoomIn ? 5 : 3, model.Snapshot.Camera.Zoom);
                worker = control.SeparatedFrameTaskForTesting;
            }
            finally
            {
                release.Set();
                submissions?.Dispose();
                adapter.AllowFrameCandidateAcquisitionForTesting = null;
                if (worker is not null) await worker.WaitAsync(TimeSpan.FromSeconds(5));
                window.Close(); await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadyZoom_WheelAcrossScaleBoundaryKeepsActualSubmittedTransform(bool zoomIn)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var setup = CreatePixelContent("wheel-scale-boundary", "#ff0000", "credit", PixelLineTileAtY(0));
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 4), new MapViewport(320, 320, 1));
            CompositionCapture? submissions = null;
            var generations = 0;
            control.BeforeSeparatedGenerationForTesting = lifetime =>
            {
                lifetime.BeforeSeparatedSnapshotsForTesting = (geometry, labels) =>
                {
                    Interlocked.Increment(ref generations);
                    DrawTwoPlanePattern(geometry, labels, lifetime.Frame.Viewport.Metrics);
                };
            };
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true && !control.SeparatedFramePendingForTesting;
                });
                model.SetCamera(new MapCamera(new LngLat(0, 0), 4.25));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameLifetimeForTesting?.IsSeparated == true
                        && control.AdapterAcceptedSnapshotForTesting?.Camera.Zoom == 4.25
                        && !control.SeparatedFramePendingForTesting;
                });
                var original = control.AdapterFrameLifetimeForTesting!;
                var originalIdentity = control.AdapterFrameIdentityForTesting;
                var sourceZoom = original.Frame.Viewport.Camera.Zoom;
                var sourceWidth = original.Frame.Viewport.Metrics.LogicalSize.Width;
                var generatedBeforeInput = Volatile.Read(ref generations);
                var pixelsBeforeInput = control.SeparatedPixelsForTesting;
                adapter.AllowFrameCandidateAcquisitionForTesting = static () => false;
                submissions = new CompositionCapture(control);
                PresentationPacket? previousSubmitted = null;
                foreach (var wheel in zoomIn ? new[] { 4, 1, 1, -1, -1 } : new[] { -3, -1, -1, -1, 1, 1 })
                {
                    var revision = model.Snapshot.Revision;
                    PresentationPacket? operation = null;
                    window.MouseWheel(new Point(160, 160), new Vector(0, wheel));
                    await Eventually(() =>
                    {
                        operation = submissions.Submit();
                        return model.Snapshot.Revision > revision && operation.Position.Zoom == model.Snapshot.Camera.Zoom
                            && adapter.SnapshotForTesting?.Camera == model.Snapshot.Camera;
                    });
                    Assert.NotNull(operation);
                    Assert.Same(original, control.AdapterFrameLifetimeForTesting);
                    Assert.Equal(originalIdentity, control.AdapterFrameIdentityForTesting);
                    var expectedScale = Math.Pow(2, model.Snapshot.Camera.Zoom - sourceZoom);
                    Assert.Equal(sourceWidth * expectedScale, operation.Destination.Width, 7);
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    Assert.True(submissions.Draw(feature));
                    using var bitmap = feature.Snapshot();
                    Assert.Equal(SKColors.Red, bitmap.GetPixel((int)(160 - 7 * expectedScale),
                        (int)(160 - 5 * expectedScale)));
                    if (expectedScale >= 0.5 && expectedScale <= 2)
                        AssertTwoPlanePattern(bitmap, 160, 160, 1, expectedScale);
                    else
                    {
                        Assert.Equal(InjectedSkiaFeature.Sentinel,
                            bitmap.GetPixel((int)(160 + 9 * expectedScale), 160));
                        Assert.All(bitmap.Pixels, p => Assert.True(p == SKColors.Red || p == SKColors.Lime
                            || p == InjectedSkiaFeature.Sentinel));
                    }
                    Assert.Equal(generatedBeforeInput, Volatile.Read(ref generations));
                    Assert.Equal(pixelsBeforeInput, control.SeparatedPixelsForTesting);
                    if (previousSubmitted is not null)
                    {
                        using var stale = new InjectedSkiaFeature(320, 320, 1);
                        Assert.False(submissions.Deliver(previousSubmitted));
                        Assert.True(submissions.Draw(stale));
                        using var staleBitmap = stale.Snapshot();
                        Assert.Equal(bitmap.Pixels, staleBitmap.Pixels);
                    }
                    previousSubmitted = operation;
                }
            }
            finally
            {
                submissions?.Dispose();
                adapter.AllowFrameCandidateAcquisitionForTesting = null;
                window.Close(); await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task SeparatedImages_AdoptedReplacementResetsLargeZoomLabelPolicy()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 321, Height = 317, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1),
                new MapViewport(321, 317, 1));
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var block = false;
            control.BeforeSeparatedGenerationForTesting = lifetime =>
            {
                lifetime.BeforeSeparatedSnapshotsForTesting = (geometry, labels) =>
                    DrawTwoPlanePattern(geometry, labels, lifetime.Frame.Viewport.Metrics);
                if (!Volatile.Read(ref block)) return;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            };
            FrameDrawOperation? old = null;
            try
            {
                model.SetContent(CreatePixelContent("adopted-large-zoom", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true && !control.SeparatedFramePendingForTesting;
                });
                model.SetCamera(new MapCamera(new LngLat(0, 0), 1.1));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameLifetimeForTesting?.IsSeparated == true
                        && control.AdapterAcceptedSnapshotForTesting?.Camera.Zoom == 1.1
                        && !control.SeparatedFramePendingForTesting;
                });
                var first = control.AdapterFrameLifetimeForTesting!;
                var firstSnapshot = control.AdapterAcceptedSnapshotForTesting!;
                using var firstPin = first.TryAcquirePresentationReference()!;
                // Generation admission deliberately retains its 2x limit.
                // Adopt an intermediate pair, while an old submitted source
                // remains pinned, before requesting the final replacement.
                model.SetCamera(new MapCamera(new LngLat(0, 0), 2.1));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterAcceptedSnapshotForTesting?.Camera.Zoom == 2.1
                        && control.AdapterFrameLifetimeForTesting?.IsSeparated == true
                        && !control.SeparatedFramePendingForTesting;
                });
                var intermediate = control.AdapterFrameLifetimeForTesting;
                Volatile.Write(ref block, true);
                Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(0, 0), 3.1)));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return entered.IsSet;
                });
                Assert.Same(intermediate, control.AdapterFrameLifetimeForTesting);
                FrameDrawOperation Create(AcceptedFrameLifetime source, MapSnapshot snapshot)
                {
                    var reference = ReferenceEquals(source, first) ? firstPin : source.TryAcquirePresentationReference()!;
                    var operation = adapter.TryCreateRetainedImagePresentation(reference, snapshot, control.Bounds.Size, null, null);
                    if (operation is null) reference.Dispose();
                    return Assert.IsType<FrameDrawOperation>(operation);
                }
                old = Create(first, firstSnapshot);
                using (var feature = new InjectedSkiaFeature(321, 317, 1))
                {
                    old.RenderForTesting(feature);
                    using var bitmap = feature.Snapshot();
                    Assert.Contains(bitmap.Pixels, IsRed);
                    Assert.DoesNotContain(bitmap.Pixels, p => p == SKColors.Blue);
                }
                release.Set();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterAcceptedSnapshotForTesting?.Camera.Zoom == 3.1
                        && control.AdapterFrameLifetimeForTesting?.IsSeparated == true
                        && !control.SeparatedFramePendingForTesting;
                });
                var replacement = control.AdapterFrameLifetimeForTesting!;
                Assert.NotSame(first, replacement);
                using var reset = Create(replacement, control.AdapterAcceptedSnapshotForTesting!);
                using (var feature = new InjectedSkiaFeature(321, 317, 1))
                {
                    reset.RenderForTesting(feature);
                    using var bitmap = feature.Snapshot();
                    AssertTwoPlanePattern(bitmap, 160.5, 158.5, 1, 1);
                }
                using (var stale = new InjectedSkiaFeature(321, 317, 1))
                {
                    old.RenderForTesting(stale);
                    using var bitmap = stale.Snapshot();
                    Assert.All(bitmap.Pixels, p => Assert.Equal(InjectedSkiaFeature.Sentinel, p));
                }
            }
            finally { release.Set(); old?.Dispose(); window.Close(); await control.DisposeAsync(); }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.75)]
    public async Task SeparatedImages_ReadyZoomOmitsOnlyLabelsAboveTwoAndResetsWithNewSource(double dpi)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var deferred = new A1DeferredAdapter(adapter);
            adapter.SetAttached(true);
            await using var model = new MapModel(deferred, new MapCamera(new LngLat(0, 0), 1),
                new MapViewport(321, 317, dpi));
            var lifetimes = new List<AcceptedFrameLifetime>();
            var generations = 0;
            try
            {
                model.SetContent(CreatePixelContent("ready-large-zoom", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                await model.StartAsync();
                var initial = model.Snapshot;
                await adapter.ApplyAsync(initial, CancellationToken.None);
                var budget = new RetainedImageBudget();
                async Task<AcceptedFrameLifetime> AcquirePair()
                {
                    AdapterFrameCandidate? candidate = null;
                    await Eventually(() =>
                    {
                        var next = adapter.TryAcquireFrameCandidate();
                        if (next is null) return false;
                        if (!next.Identity.IsComplete) { next.Frame.Dispose(); return false; }
                        candidate = next; return true;
                    });
                    var metrics = candidate!.Frame.Viewport.Metrics;
                    Assert.True(RetainedImageBudget.TryCountPixels(metrics.LogicalSize.Width,
                        metrics.LogicalSize.Height, dpi, out var pixels));
                    var lifetime = new AcceptedFrameLifetime(candidate.Frame, budget, budget.TryReserve(4 * pixels)!);
                    lifetime.AcquireOwnerReference();
                    lifetimes.Add(lifetime);
                    lifetime.BeforeSeparatedSnapshotsForTesting = (geometry, labels) =>
                    {
                        Interlocked.Increment(ref generations);
                        DrawTwoPlanePattern(geometry, labels, metrics);
                    };
                    await Task.Run(lifetime.GenerateSeparatedImages);
                    return lifetime;
                }
                async Task ChangeZoom(double zoom)
                {
                    Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(0, 0), zoom)));
                    adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                    await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                }
                FrameDrawOperation? Create(AcceptedFrameLifetime source, MapSnapshot snapshot)
                {
                    var reference = source.TryAcquirePresentationReference()!;
                    var operation = adapter.TryCreateRetainedImagePresentation(reference, snapshot,
                        new Size(321, 317), null, null);
                    if (operation is null) reference.Dispose();
                    return operation;
                }
                void Check(FrameDrawOperation operation, AcceptedFrameLifetime source, double scale, bool labels)
                {
                    using var feature = new InjectedSkiaFeature(321, 317, dpi);
                    operation.RenderForTesting(feature);
                    using var bitmap = feature.Snapshot();
                    if (labels)
                    {
                        AssertTwoPlanePattern(bitmap, 321 / 2.0, 317 / 2.0, dpi, scale);
                        Assert.True(source.TryGetReadyImages(out _, out var rawLabels));
                        using var nativeReference = SKSurface.Create(new SKImageInfo(bitmap.Width, bitmap.Height))!;
                        nativeReference.Canvas.Scale((float)dpi);
                        var sourceSize = source.Frame.Viewport.Metrics.LogicalSize;
                        nativeReference.Canvas.DrawImage(rawLabels!, SKRect.Create(
                            (float)((321 - scale * sourceSize.Width) / 2),
                            (float)((317 - scale * sourceSize.Height) / 2),
                            (float)(scale * sourceSize.Width), (float)(scale * sourceSize.Height)));
                        using var nativeImage = nativeReference.Snapshot();
                        using var nativePixels = SKBitmap.FromImage(nativeImage);
                        var nativeBlue = nativePixels.Pixels.Select((p, i) => (p, i)).Where(p => p.p == SKColors.Blue).Select(p => p.i).ToArray();
                        var presentedBlue = bitmap.Pixels.Select((p, i) => (p, i)).Where(p => p.p == SKColors.Blue).Select(p => p.i).ToArray();
                        Assert.NotEmpty(nativeBlue);
                        Assert.Equal(nativeBlue, presentedBlue);
                    }
                    else
                    {
                        // Fixed world offsets about the unchanged camera centre;
                        // at 4x these detect a clamped or untransformed geometry plane.
                        Assert.Equal(SKColors.Red, bitmap.GetPixel((int)((321 / 2.0 - 7 * scale) * dpi),
                            (int)((317 / 2.0 - 5 * scale) * dpi)));
                        Assert.Equal(InjectedSkiaFeature.Sentinel, bitmap.GetPixel((int)((321 / 2.0 + 9 * scale) * dpi),
                            (int)(317 / 2.0 * dpi)));
                        Assert.All(bitmap.Pixels, p => Assert.True(p == SKColors.Red || p == SKColors.Lime
                            || p == InjectedSkiaFeature.Sentinel));
                    }
                }
                var first = await AcquirePair();
                var used = budget.Used;
                FrameDrawOperation? previous = null;
                try
                {
                    foreach (var delta in new[] { 0.999, 1.0, 1.001, 2.0, 1.0 })
                    {
                        await ChangeZoom(1 + delta);
                        if (previous is not null)
                        {
                            using var stale = new InjectedSkiaFeature(321, 317, dpi);
                            previous.RenderForTesting(stale);
                            using var bitmap = stale.Snapshot();
                            Assert.All(bitmap.Pixels, p => Assert.Equal(InjectedSkiaFeature.Sentinel, p));
                            previous.Dispose();
                        }
                        previous = Create(first, initial);
                        Assert.NotNull(previous);
                        Check(previous, first, Math.Pow(2, delta), delta <= 1);
                        using (var reference = first.TryAcquirePresentationReference()!)
                        {
                            var display = adapter.TryGetReadyImageDisplay(reference, initial, new Size(321, 317));
                            Assert.NotNull(display);
                            using var captured = PanPreviewImage.CaptureDisplayed(display, null);
                            using var capturedPixels = RenderPreviewForRasterTest(captured, dpi, traced: true);
                            if (delta <= 1)
                                Assert.Contains(capturedPixels.Pixels, p => p == SKColors.Blue);
                            else
                            {
                                Assert.DoesNotContain(capturedPixels.Pixels, p => p == SKColors.Blue);
                                Assert.Contains(capturedPixels.Pixels, p => p == SKColors.Red);
                            }
                        }
                        Assert.Equal(1, generations);
                        Assert.Equal(used, budget.Used);
                    }
                    await ChangeZoom(3);
                    previous!.Dispose();
                    previous = Create(first, initial);
                    Assert.NotNull(previous);
                    Check(previous, first, 4, labels: false);
                    var replacementSnapshot = model.Snapshot;
                    var replacement = await AcquirePair();
                    // Applying the acquired replacement's source at the next input
                    // uses its own zoom, not the previous pair's base zoom.
                    await ChangeZoom(3.001);
                    using (var stale = new InjectedSkiaFeature(321, 317, dpi))
                    {
                        previous.RenderForTesting(stale);
                        using var bitmap = stale.Snapshot();
                        Assert.All(bitmap.Pixels, p => Assert.Equal(InjectedSkiaFeature.Sentinel, p));
                    }
                    using var reset = Create(replacement, replacementSnapshot);
                    Assert.NotNull(reset);
                    Check(reset, replacement, Math.Pow(2, 0.001), labels: true);
                    Assert.Equal(2, generations);
                    var singleSnapshot = model.Snapshot;
                    AcceptedFrameLifetime? single = null;
                    await Eventually(() => (single = adapter.TryCreateFrameLifetimeForTesting()) is not null);
                    using var singleOwner = single!.AcquireOwnerReference();
                    Assert.False(single.IsSeparated);
                    using (var reference = single.TryAcquirePresentationReference()!) _ = reference.GetBufferedImage();
                    await ChangeZoom(5.001);
                    using var singleExtended = Create(single, singleSnapshot);
                    Assert.NotNull(singleExtended);
                    Assert.NotNull(singleExtended.ImageTransformForTesting);
                }
                finally { previous?.Dispose(); }
            }
            finally
            {
                foreach (var lifetime in lifetimes) lifetime.ReleaseOwnerReference();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanCapture_SingleFractionalExtentPreservesFullImageSampling()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1),
                new MapViewport(80.25, 80.25, 1.75));
            try
            {
                model.SetContent(CreatePixelContent("single-capture", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                await model.StartAsync();
                AcceptedFrameLifetime? lifetime = null;
                await Eventually(() =>
                {
                    var candidate = adapter.TryCreateFrameLifetimeForTesting();
                    if (candidate is null) return false;
                    if (candidate.Frame.IsComplete) { lifetime = candidate; return true; }
                    candidate.AcquireOwnerReference().Dispose();
                    return false;
                });
                using var owner = lifetime!.AcquireOwnerReference();
                Assert.False(lifetime.IsSeparated);
                var metrics = lifetime.Frame.Viewport.Metrics;
                var size = metrics.PhysicalSize;
                var width = (int)Math.Ceiling(size.Width);
                var height = (int)Math.Ceiling(size.Height);
                Assert.NotEqual((double)width, size.Width);
                Assert.NotEqual((double)height, size.Height);
                using var input = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
                for (var y = 0; y < height; y++)
                    for (var x = 0; x < width; x++)
                        input.SetPixel(x, y, new SKColor((byte)(x % 2 == 0 ? 240 : 20),
                            (byte)(y % 2 == 0 ? 230 : 30), 80));
                // Supply a controlled ready raster, not a replacement Capture implementation.
                // Its ownership transfers to the ordinary single lifetime and retires with it.
                var cache = typeof(AcceptedFrameLifetime).GetField("_bufferedImage",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                cache.SetValue(lifetime, SKImage.FromBitmap(input));
                using var reference = lifetime.TryAcquirePresentationReference()!;
                var image = reference.GetBufferedImage();
                using var expectedSurface = SKSurface.Create(new SKImageInfo(width, height,
                    SKColorType.Rgba8888, SKAlphaType.Premul))!;
                using var rawSurface = SKSurface.Create(new SKImageInfo(width, height,
                    SKColorType.Rgba8888, SKAlphaType.Premul))!;
                var destination = SKRect.Create((float)metrics.LogicalSize.Width, (float)metrics.LogicalSize.Height);
                expectedSurface.Canvas.Scale((float)metrics.DeviceScale);
                rawSurface.Canvas.Scale((float)metrics.DeviceScale);
                // HEAD's Capture used the whole owned image, including its ceil extent.
                expectedSurface.Canvas.DrawImage(image, destination);
                rawSurface.Canvas.DrawImage(image, SKRect.Create((float)size.Width, (float)size.Height), destination);
                using var expectedImage = expectedSurface.Snapshot();
                using var rawImage = rawSurface.Snapshot();
                using var expected = SKBitmap.FromImage(expectedImage);
                using var raw = SKBitmap.FromImage(rawImage);
                Assert.False(expected.Pixels.SequenceEqual(raw.Pixels));
                using var preview = PanPreviewImage.Capture(lifetime, null);
                using var actual = SKBitmap.FromImage(preview.Image);
                Assert.Equal(expected.Pixels, actual.Pixels);
                using var readyPreview = PanPreviewImage.TryCaptureReady(reference, null);
                Assert.NotNull(readyPreview);
                using var readyPixels = SKBitmap.FromImage(readyPreview.Image);
                Assert.Equal(expected.Pixels, readyPixels.Pixels);
                Assert.False(lifetime.IsSeparated);
            }
            finally { await control.DisposeAsync(); }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task SeparatedImages_PanCapacityRefusalKeepsAcceptedTupleAndBothPlanes()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 321, Height = 317, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreatePixelContent("pair-pan-capacity", "#ff0000", "credit", PixelLineTileAtY(0));
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(321, 317, 1));
            RetainedImageBudget.Reservation? occupied = null;
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true && !control.SeparatedFramePendingForTesting;
                });
                var generations = 0;
                control.BeforeSeparatedGenerationForTesting = lifetime =>
                {
                    lifetime.BeforeSeparatedSnapshotsForTesting = (geometry, labels) =>
                    {
                        Interlocked.Increment(ref generations);
                        DrawTwoPlanePattern(geometry, labels, lifetime.Frame.Viewport.Metrics);
                    };
                };
                var target = new MapCamera(new LngLat(0.01, 0), 1);
                model.SetCamera(target);
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterAcceptedSnapshotForTesting?.Camera == target
                        && control.AdapterFrameLifetimeForTesting?.IsSeparated == true
                        && !control.SeparatedFramePendingForTesting;
                });
                var owner = control.AdapterFrameLifetimeForTesting!;
                var identity = control.AdapterFrameIdentityForTesting;
                var snapshot = control.AdapterAcceptedSnapshotForTesting;
                var attribution = control.CurrentAttribution;
                var budget = Assert.IsType<RetainedImageBudget>(typeof(MapControl)
                    .GetField("_separatedImageBudget", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control));
                var originalPixels = budget.Used;
                using (var capture = window.CaptureRenderedFrame())
                using (var bitmap = Decode(capture)) AssertTwoPlanePattern(bitmap, 321 / 2.0, 317 / 2.0, 1, 1);
                occupied = budget.TryReserve(budget.Limit - budget.Used);
                Assert.NotNull(occupied);
                var beforeGenerations = generations;
                // Exercise the production control capture boundary directly:
                // headless MouseMove pumps a subsequent camera admission too,
                // which is not the capture-refusal transaction under test.
                typeof(MapControl).GetMethod("TryCapturePanPreview", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(control, null);
                Assert.Null(control.PanPreviewImageForTesting);
                Assert.IsType<InvalidOperationException>(adapter.FaultForTesting);
                Assert.Same(owner, control.AdapterFrameLifetimeForTesting);
                Assert.Equal(identity, control.AdapterFrameIdentityForTesting);
                Assert.Same(snapshot, control.AdapterAcceptedSnapshotForTesting);
                Assert.Same(attribution, control.CurrentAttribution);
                Assert.Equal(budget.Limit, budget.Used);
                using (var capture = window.CaptureRenderedFrame())
                using (var bitmap = Decode(capture)) AssertTwoPlanePattern(bitmap, 321 / 2.0, 317 / 2.0, 1, 1);
                Assert.Equal(beforeGenerations, generations);
                occupied.Dispose(); occupied = null;
                Assert.Equal(originalPixels, budget.Used);
            }
            finally { occupied?.Dispose(); window.Close(); await control.DisposeAsync(); }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(-1.0, 1.0)]
    [InlineData(1.0, 1.75)]
    public async Task SeparatedImages_BothPlanesSurviveCropReadyTransformAndPan(double zoomDelta, double dpi)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            // Multiple sources exercise the remaining direct-render entry.
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var deferred = new A1DeferredAdapter(adapter);
            adapter.SetAttached(true);
            await using var model = new MapModel(deferred, new MapCamera(new LngLat(0, 0), 1), new MapViewport(321, 317, dpi));
            AcceptedFrameLifetime? lifetime = null;
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Task? generation = null;
            try
            {
                // Keep data coverage bounded across both camera zooms. This test checks
                // plane capture/composition, not changes to the source-tile margin budget.
                model.SetContent(CreateTwoSourcePixelContent(tile: PixelLineTileAtY(0),
                    pyramid: new TilePyramidSpec(0, 0, true)).Content);
                await model.StartAsync();
                var initial = model.Snapshot;
                await adapter.ApplyAsync(initial, CancellationToken.None);
                AdapterFrameCandidate? candidate = null;
                await Eventually(() =>
                {
                    var next = adapter.TryAcquireFrameCandidate();
                    if (next is null) return false;
                    if (!next.Identity.IsComplete) { next.Frame.Dispose(); return false; }
                    candidate = next; return true;
                });
                var frame = candidate!.Frame;
                var metrics = frame.Viewport.Metrics;
                Assert.True(metrics.LogicalSize.Width > initial.Viewport.Width);
                Assert.True(RetainedImageBudget.TryCountPixels(metrics.LogicalSize.Width,
                    metrics.LogicalSize.Height, dpi, out var pixels));
                var budget = new RetainedImageBudget(8 * pixels);
                lifetime = new AcceptedFrameLifetime(frame, budget, budget.TryReserve(4 * pixels)!);
                using var owner = lifetime.AcquireOwnerReference();
                var generationCount = 0;
                lifetime.BeforeSeparatedSnapshotsForTesting = (geometry, labels) =>
                {
                    Interlocked.Increment(ref generationCount);
                    DrawTwoPlanePattern(geometry, labels, metrics);
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                };
                Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(0, 0), 1 + zoomDelta)));
                var result = deferred.Results.Last();
                adapter.DeliverInputOriginResultForTesting(result);
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                FrameDrawOperation? Create()
                {
                    var reference = lifetime.TryAcquirePresentationReference()!;
                    var operation = adapter.TryCreateRetainedImagePresentation(reference, initial,
                        new Size(321, 317), null, null);
                    if (operation is null) reference.Dispose();
                    return operation;
                }
                generation = Task.Run(lifetime.GenerateSeparatedImages);
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                Assert.Null(Create()); // renderGate is held by real generation.
                Assert.False(generation.IsCompleted); // lookup did not wait for it.
                release.Set();
                await generation.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(2 * pixels, budget.Used);
                using (var normal = new FrameDrawOperation(lifetime.TryAcquirePresentationReference()!, new SizeD(321, 317)))
                using (var feature = new InjectedSkiaFeature(321, 317, dpi))
                {
                    normal.RenderForTesting(feature);
                    using var bitmap = feature.Snapshot();
                    AssertTwoPlanePattern(bitmap, 321 / 2.0, 317 / 2.0, dpi, 1);
                    AssertBlueCoverage(bitmap, metrics, 321, 317, 1, wholeImage: false);
                    Assert.DoesNotContain(bitmap.Pixels, p => p.Green > 240 && p.Red < 10 && p.Blue < 10);
                }
                using var transformed = Create();
                Assert.NotNull(transformed);
                Assert.Equal(1, generationCount);
                Assert.Equal(2 * pixels, budget.Used);
                using (var feature = new InjectedSkiaFeature(321, 317, dpi))
                {
                    transformed.RenderForTesting(feature);
                    using var bitmap = feature.Snapshot();
                    // The camera center is unchanged: fixed offsets from the
                    // source center scale by exactly 1/2 or 2 about visible center.
                    AssertTwoPlanePattern(bitmap, 321 / 2.0, 317 / 2.0, dpi, Math.Pow(2, zoomDelta));
                    AssertBlueCoverage(bitmap, metrics, 321, 317, Math.Pow(2, zoomDelta), wholeImage: true);
                }
                using (var preview = PanPreviewImage.Capture(lifetime, initial))
                using (var bitmap = SKBitmap.FromImage(preview.Image))
                {
                    AssertTwoPlanePattern(bitmap, metrics.LogicalSize.Width / 2,
                        metrics.LogicalSize.Height / 2, dpi, 1);
                    AssertBlueCoverage(bitmap, metrics, metrics.LogicalSize.Width,
                        metrics.LogicalSize.Height, 1, wholeImage: false);
                    Assert.Equal(3 * pixels, budget.Used);
                }
                using (var reference = lifetime.TryAcquirePresentationReference()!)
                {
                    var display = adapter.TryGetReadyImageDisplay(reference, initial, new Size(321, 317));
                    Assert.NotNull(display);
                    var beforeCapture = budget.Used;
                    using (var occupied = budget.TryReserve(budget.Limit - beforeCapture)!)
                    {
                        Assert.NotNull(occupied);
                        Assert.Throws<InvalidOperationException>(() => PanPreviewImage.CaptureDisplayed(display, null));
                        Assert.Equal(budget.Limit, budget.Used);
                        Assert.True(display.Eligibility.IsEligible);
                    }
                    Assert.Equal(beforeCapture, budget.Used);
                    using var normalized = PanPreviewImage.CaptureDisplayed(display, null);
                    Assert.Equal(display.Target.Camera, normalized.Viewport.Camera);
                    Assert.Equal(metrics, normalized.Viewport.Metrics);
                    var marginX = (metrics.LogicalSize.Width - 321) / 2;
                    var marginY = (metrics.LogicalSize.Height - 317) / 2;
                    // Integer logical margins can align exactly with physical pixels.
                    Assert.Equal(marginX - Math.Floor(marginX * dpi) / dpi, normalized.RasterBounds.X, 10);
                    Assert.Equal(marginY - Math.Floor(marginY * dpi) / dpi, normalized.RasterBounds.Y, 10);
                    var imageRect = PanPreviewDrawOperation.ImageRect(normalized, default, new Size(321, 317));
                    Assert.Equal(-Math.Floor(marginX * dpi) / dpi, imageRect.X, 10);
                    Assert.Equal(-Math.Floor(marginY * dpi) / dpi, imageRect.Y, 10);
                    Assert.Equal(Math.Ceiling(metrics.LogicalSize.Width * dpi) / dpi, imageRect.Width);
                    Assert.Equal(Math.Ceiling(metrics.LogicalSize.Height * dpi) / dpi, imageRect.Height);
                    using var retained = normalized.RetainPixels(new PanPreviewDisplayEligibility());
                    Assert.Equal(normalized.RasterBounds, retained.RasterBounds);
                    foreach (var traced in new[] { false, true })
                    {
                        using var retainedPixels = RenderPreviewForRasterTest(retained, dpi, traced);
                        AssertTwoPlanePattern(retainedPixels, 160.5, 158.5, dpi, Math.Pow(2, zoomDelta));
                        AssertBlueCoverage(retainedPixels, metrics, 321, 317, Math.Pow(2, zoomDelta), wholeImage: true);
                    }
                    Assert.False(PanPreviewImage.CanCompositeProgress(frame.Viewport, normalized.Viewport));
                    AcceptedFrameLifetime? progressLifetime = null;
                    await Eventually(() =>
                    {
                        var next = adapter.TryCreateFrameLifetimeForTesting();
                        if (next is null) return false;
                        if (!next.Frame.IsComplete) { next.AcquireOwnerReference().Dispose(); return false; }
                        progressLifetime = next; return true;
                    });
                    using var progressOwner = progressLifetime!.AcquireOwnerReference();
                    Assert.True(PanPreviewImage.CanCompositeProgress(progressLifetime.Frame.Viewport, normalized.Viewport));
                    // A transparent candidate isolates whether compositing loses
                    // the previous raster's mapping, without inventing a viewport.
                    using var blankSurface = SKSurface.Create(new SKImageInfo(normalized.Image.Width, normalized.Image.Height))!;
                    blankSurface.Canvas.Clear(SKColors.Transparent);
                    typeof(AcceptedFrameLifetime).GetField("_bufferedImage", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(progressLifetime, blankSurface.Snapshot());
                    using var composited = PanPreviewImage.CaptureProgress(progressLifetime, retained,
                        normalized.Viewport, default, default);
                    Assert.Equal(normalized.RasterBounds, composited.RasterBounds);
                    Assert.Equal(beforeCapture + 2 * pixels, budget.Used); // normalized + composed rasters
                    foreach (var traced in new[] { false, true })
                    {
                        using var compositedPixels = RenderPreviewForRasterTest(composited, dpi, traced);
                        AssertTwoPlanePattern(compositedPixels, 160.5, 158.5, dpi, Math.Pow(2, zoomDelta));
                        AssertBlueCoverage(compositedPixels, metrics, 321, 317, Math.Pow(2, zoomDelta), wholeImage: true);
                    }
                    using var feature = new InjectedSkiaFeature(321, 317, dpi);
                    using (var lease = feature.Lease())
                    {
                        // Existing pan preview central crop, independently
                        // expressed from its pixel viewport and visible bounds.
                        lease.SkCanvas.DrawImage(normalized.Image, SKRect.Create(
                            (float)((321 - metrics.LogicalSize.Width) / 2 + normalized.RasterBounds.X),
                            (float)((317 - metrics.LogicalSize.Height) / 2 + normalized.RasterBounds.Y),
                            (float)normalized.RasterBounds.Width, (float)normalized.RasterBounds.Height));
                    }
                    using var bitmap = feature.Snapshot();
                    AssertTwoPlanePattern(bitmap, 321 / 2.0, 317 / 2.0, dpi, Math.Pow(2, zoomDelta));
                    AssertBlueCoverage(bitmap, metrics, 321, 317, Math.Pow(2, zoomDelta), wholeImage: true);
                    // A real progress composition must keep its budget affiliation
                    // when it is normalized again for the next gesture.
                    Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(0, 0), 1 + zoomDelta + 0.25)));
                    adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                    await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                    var progressDisplay = adapter.TryGetPreviewDisplay(composited, initial, new Size(321, 317), null);
                    Assert.NotNull(progressDisplay);
                    var beforeNormalize = budget.Used;
                    var oldImage = composited.Image;
                    using (var occupied = budget.TryReserve(budget.Limit - beforeNormalize - 2 * pixels + 1)!)
                    {
                        Assert.NotNull(occupied);
                        Assert.Throws<InvalidOperationException>(() => composited.CaptureTransformed(progressDisplay, null));
                        Assert.Same(oldImage, composited.Image);
                        Assert.True(composited.IsDisplayEligible);
                        Assert.Equal(budget.Limit - 2 * pixels + 1, budget.Used);
                    }
                    Assert.Equal(beforeNormalize, budget.Used);
                    using (var transformedProgress = composited.CaptureTransformed(progressDisplay, null))
                    {
                        Assert.Equal(beforeNormalize + pixels, budget.Used);
                        Assert.Equal(progressDisplay.Target.Camera, transformedProgress.Viewport.Camera);
                        Assert.Equal(marginX - Math.Floor(marginX * dpi) / dpi,
                            transformedProgress.RasterBounds.X, 10);
                    }
                    Assert.Equal(beforeNormalize, budget.Used);
                    var beforeRevokedCapture = budget.Used;
                    display.Eligibility.Invalidate();
                    Assert.Throws<InvalidOperationException>(() => PanPreviewImage.CaptureDisplayed(display, null));
                    Assert.Equal(beforeRevokedCapture, budget.Used);
                    using var preserved = RenderPreviewForRasterTest(normalized, dpi, traced: false);
                    AssertBlueCoverage(preserved, metrics, 321, 317, Math.Pow(2, zoomDelta), wholeImage: true);
                }
                // Real input invalidates the eligibility of the queued factory
                // operation. Neither plane may leave pixels on a fresh target.
                Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(0.01, 0), 1 + zoomDelta)));
                using (var feature = new InjectedSkiaFeature(321, 317, dpi))
                {
                    transformed.RenderForTesting(feature);
                    using var bitmap = feature.Snapshot();
                    Assert.All(bitmap.Pixels, p => Assert.Equal(InjectedSkiaFeature.Sentinel, p));
                }
                Assert.Equal(1, generationCount);
                Assert.Equal(2 * pixels, budget.Used);
            }
            finally
            {
                release.Set();
                if (generation is not null) await generation.WaitAsync(TimeSpan.FromSeconds(5));
                lifetime?.ReleaseOwnerReference();
                await control.DisposeAsync();
            }
        });
    }

    private static void AssertPreviewAtCamera(MapControl control, MapCamera target, SKBitmap actual)
    {
        var preview = Assert.IsType<PanPreviewImage>(control.PanPreviewImageForTesting);
        var size = preview.Viewport.Metrics.LogicalSize;
        var dpi = preview.Viewport.Metrics.DeviceScale;
        var source = preview.Viewport;
        // Project the explicitly expected display centre into the captured pixel viewport, then
        // position that point at the visible centre. No production transform helper.
        var anchor = new ScreenProjector(source).Project(new RenderInputPoint.World(WebMercator.Project(target.Center)));
        var scale = Math.Pow(2, target.Zoom - source.Camera.Zoom);
        var raster = preview.RasterBounds;
        using var expectedSurface = SKSurface.Create(new SKImageInfo(actual.Width, actual.Height))!;
        expectedSurface.Canvas.Clear(SKColors.White);
        expectedSurface.Canvas.Scale((float)dpi);
        expectedSurface.Canvas.DrawImage(preview.Image, SKRect.Create(
            (float)(control.Bounds.Width / 2 - anchor.X * scale + raster.X * scale),
            (float)(control.Bounds.Height / 2 - anchor.Y * scale + raster.Y * scale),
            (float)(raster.Width * scale), (float)(raster.Height * scale)));
        using var expectedImage = expectedSurface.Snapshot();
        using var expected = SKBitmap.FromImage(expectedImage);
        // Attribution occupies the bottom-right corner of the actual window.
        // Compare the map-only top 3/4 of the visible area, every pixel, tolerance 0.
        for (var y = 0; y < actual.Height * 3 / 4; y++)
        for (var x = 0; x < actual.Width; x++)
            Assert.Equal(expected.GetPixel(x, y), actual.GetPixel(x, y));
    }

    private static SKBitmap RenderPreviewForRasterTest(PanPreviewImage preview, double dpi, bool traced)
    {
        using var target = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(321 * dpi),
            (int)Math.Ceiling(317 * dpi)), new Vector(96 * dpi, 96 * dpi));
        var trace = new FrameTraceContext(1, 1, FrameTraceKind.Preview, 1, 0, 0, 0, 1, true);
        using (var operation = new PanPreviewDrawOperation(preview, default, new Size(321, 317),
            traced ? trace : null, traced ? _ => { } : null))
        using (var context = target.CreateDrawingContext()) context.Custom(operation);
        using var stream = new MemoryStream();
        target.Save(stream, PngBitmapEncoderOptions.Default); stream.Position = 0;
        return SKBitmap.Decode(stream)!;
    }

    private static void DrawTwoPlanePattern(SkiaRenderSurface geometry, SkiaRenderSurface labels, ViewportMetrics metrics)
    {
        geometry.Canvas.Clear(SKColors.Transparent);
        labels.Canvas.Clear(SKColors.Transparent);
        var cx = (float)(metrics.LogicalSize.Width / 2);
        var cy = (float)(metrics.LogicalSize.Height / 2);
        var scale = (float)metrics.DeviceScale;
        using var paint = new SKPaint { IsAntialias = false, Color = SKColors.Red };
        geometry.Canvas.DrawRect(SKRect.Create((cx - 12) * scale, (cy - 10) * scale, 15 * scale, 14 * scale), paint);
        paint.Color = SKColors.Lime;
        geometry.Canvas.DrawRect(SKRect.Create(0, 0, 4 * scale, 4 * scale), paint);
        paint.Color = SKColors.Blue;
        labels.Canvas.DrawRect(SKRect.Create((cx + 5) * scale, (cy - 6) * scale, 9 * scale, 12 * scale), paint);
        paint.Color = new SKColor(0, 0, 255, 128);
        labels.Canvas.DrawRect(SKRect.Create((cx - 2) * scale, (cy - 2) * scale, 4 * scale, 4 * scale), paint);
    }

    private static void AssertTwoPlanePattern(SKBitmap bitmap, double cx, double cy, double dpi, double scale)
    {
        SKColor At(double dx, double dy) => bitmap.GetPixel((int)Math.Floor((cx + dx * scale) * dpi),
            (int)Math.Floor((cy + dy * scale) * dpi));
        Assert.Equal(SKColors.Red, At(-7, -5));
        Assert.Equal(SKColors.Blue, At(9, 0));
        var overlap = At(0, 0);
        Assert.InRange((int)overlap.Red, 126, 128);
        Assert.Equal((byte)0, overlap.Green);
        Assert.InRange((int)overlap.Blue, 127, 129);
        Assert.Equal((byte)255, overlap.Alpha);
    }

    private static void AssertBlueCoverage(SKBitmap bitmap, ViewportMetrics source,
        double visibleWidth, double visibleHeight, double zoomScale, bool wholeImage)
    {
        // Independent nearest-neighbour raster oracle: the non-AA source
        // rectangle covers source pixel centres, then destination pixel centres
        // sample that interval. No production transform/crop helper is used.
        var dpi = source.DeviceScale;
        var width = source.LogicalSize.Width;
        var height = source.LogicalSize.Height;
        static int RasterEdge(double edge) => (int)Math.Floor(edge + 0.5);
        var sourceLeft = RasterEdge((width / 2 + 5) * dpi);
        var sourceRight = RasterEdge((width / 2 + 14) * dpi);
        var sourceTop = RasterEdge((height / 2 - 6) * dpi);
        var sourceBottom = RasterEdge((height / 2 + 6) * dpi);
        var xRatio = wholeImage ? zoomScale * width * dpi / Math.Ceiling(width * dpi) : 1;
        var yRatio = wholeImage ? zoomScale * height * dpi / Math.Ceiling(height * dpi) : 1;
        var xOrigin = (visibleWidth - (wholeImage ? zoomScale : 1) * width) * dpi / 2;
        var yOrigin = (visibleHeight - (wholeImage ? zoomScale : 1) * height) * dpi / 2;
        static int OutputEdge(double origin, int edge, double ratio) => (int)Math.Ceiling(origin + edge * ratio - 0.5);
        var expected = (Left: OutputEdge(xOrigin, sourceLeft, xRatio), Right: OutputEdge(xOrigin, sourceRight, xRatio) - 1,
            Top: OutputEdge(yOrigin, sourceTop, yRatio), Bottom: OutputEdge(yOrigin, sourceBottom, yRatio) - 1);
        var blue = new List<(int X, int Y)>();
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
            if (bitmap.GetPixel(x, y) == SKColors.Blue) blue.Add((x, y));
        Assert.NotEmpty(blue);
        Assert.Equal(expected, (blue.Min(p => p.X), blue.Max(p => p.X), blue.Min(p => p.Y), blue.Max(p => p.Y)));
        Assert.Equal((expected.Right - expected.Left + 1) * (expected.Bottom - expected.Top + 1), blue.Count);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("generation")]
    [InlineData("ready")]
    [InlineData("capacity")]
    [InlineData("capacity-queued")]
    [InlineData("reject")]
    [InlineData("abort")]
    public async Task SeparatedImages_DispatcherTerminationReclaimsUnacceptedResources(string boundary)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreatePixelContent("separated-dispatcher", "#ff0000", "credit", PixelLineTileAtY(0));
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var dispatcher = new PairTestDispatcher { Reject = boundary == "reject" };
            var capacity = boundary is "capacity" or "capacity-queued";
            AcceptedFrameLifetime? generated = null;
            RetainedImageBudget.Reservation? occupied = null;
            AdapterFrameCandidate? Waiting() => (AdapterFrameCandidate?)typeof(MapControl)
                .GetField("_pairCapacityCandidate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control);
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && !control.SeparatedFramePendingForTesting;
                });
                if (boundary == "ready")
                {
                    // Completion of tiles is earlier than the monitor's final
                    // notification. Wait for producers first, then their drain.
                    await adapter.SessionForTesting.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                    await Eventually(() => !adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting);
                    await Eventually(() =>
                    {
                        using var capture = window.CaptureRenderedFrame();
                        return control.AdapterFrameIdentityForTesting?.IsComplete == true
                            && !control.SeparatedFramePendingForTesting;
                    });
                }
                var original = control.AdapterFrameLifetimeForTesting;
                var originalPixels = control.SeparatedPixelsForTesting;
                control.SeparatedDispatcher = dispatcher;
                if (capacity)
                {
                    var budget = Assert.IsType<RetainedImageBudget>(typeof(MapControl)
                        .GetField("_separatedImageBudget", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control));
                    occupied = budget.TryReserve(budget.Limit - budget.Used);
                    Assert.NotNull(occupied);
                }
                var target = new MapCamera(new LngLat(0.01, 0), 1);
                var viewport = PanBufferViewport.Create(target, model.Snapshot.Viewport, setup.Content);
                var attempts = 0;
                control.BeforeSeparatedGenerationForTesting = lifetime =>
                {
                    if (lifetime.Frame.Viewport.Camera != viewport.Camera) return;
                    Interlocked.Increment(ref attempts);
                    generated = lifetime;
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                };
                if (boundary == "ready")
                {
                    // Hold candidate admission, not the UI thread, while the
                    // target submission's own producers and drain finish.
                    var transferGate = typeof(MapControl).GetField("_adapterTransferInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    transferGate.SetValue(control, true);
                    try
                    {
                        model.SetCamera(target);
                        await Eventually(() => adapter.GetAcquisitionRequest() is { } request
                            && request.Snapshot.Camera == target);
                        var settled = adapter.GetAcquisitionRequest()!.Value;
                        await adapter.SessionForTesting.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                        await Eventually(() => !adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting);
                        Assert.Equal(settled.Generation, adapter.SessionForTesting.Generation);
                        Assert.Equal(settled.Submission, adapter.SessionForTesting.SubmissionRevision);
                    }
                    finally { transferGate.SetValue(control, false); }
                    control.InvalidateVisual();
                }
                else model.SetCamera(target);
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return capacity ? Waiting() is not null : entered.IsSet;
                });
                var waiting = Waiting();
                var task = control.SeparatedFrameTaskForTesting;
                if (boundary == "generation")
                {
                    dispatcher.Stop();
                    Assert.False(generated!.IsFrameDisposedForTesting);
                    Assert.True(control.SeparatedFramePendingForTesting);
                    Assert.True(control.SeparatedPixelsForTesting > originalPixels);
                }
                release.Set();
                if (boundary is "ready" or "abort")
                {
                    await Eventually(() => dispatcher.Pending is not null);
                    if (boundary == "ready")
                    {
                        Assert.Equal(generated!.Frame.InvalidationSequence, adapter.SessionForTesting.InvalidationSequence);
                        dispatcher.Complete();
                        // Do not yield to a compositor pass between Ready
                        // publication and shutdown: this is an unadopted job.
                        Assert.True(SpinWait.SpinUntil(() => task!.IsCompleted, TimeSpan.FromSeconds(5)));
                        await task!;
                        Assert.True(control.SeparatedFramePendingForTesting,
                            $"ready publication lost: disposed={generated!.IsFrameDisposedForTesting} fault={adapter.FaultForTesting} sequence={adapter.SessionForTesting.InvalidationSequence} accepted={control.AdapterFrameIdentityForTesting} task={task!.Status}");
                        Assert.False(generated!.IsFrameDisposedForTesting);
                    }
                    else dispatcher.Abort();
                }
                if (boundary == "capacity-queued")
                {
                    Assert.False(dispatcher.HasShutdownStarted);
                    Assert.Equal(0, dispatcher.QueuedPostCount);
                    occupied!.Dispose(); occupied = null;
                    Assert.Equal(1, dispatcher.QueuedPostCount);
                    Assert.Same(waiting, Waiting());
                    Assert.Equal(0, attempts);
                }
                dispatcher.Stop();
                if (task is not null) await task.WaitAsync(TimeSpan.FromSeconds(5));
                // No CaptureRenderedFrame, Close, detach or Dispose is allowed
                // to supply the cleanup being tested below.
                Assert.Null(Waiting());
                Assert.False(control.SeparatedFramePendingForTesting);
                Assert.Equal(0, dispatcher.SubscriberCount);
                Assert.Same(original, control.AdapterFrameLifetimeForTesting);
                if (waiting is not null) Assert.Equal(1, waiting.Frame.DisposeCountForTesting);
                if (generated is not null) Assert.Equal(1, generated.BaseDisposeCountForTesting);
                var wakes = control.InvalidateRequestCount;
                var posts = dispatcher.PostCount;
                occupied?.Dispose(); occupied = null;
                dispatcher.DeliverLate();
                dispatcher.Stop();
                Assert.Equal(originalPixels, control.SeparatedPixelsForTesting);
                Assert.False(control.SeparatedFramePendingForTesting);
                Assert.Null(Waiting());
                Assert.Equal(wakes, control.InvalidateRequestCount);
                Assert.Equal(posts, dispatcher.PostCount);
                Assert.Equal(capacity ? 0 : 1, attempts);
                if (waiting is not null) Assert.Equal(1, waiting.Frame.DisposeCountForTesting);
                if (generated is not null) Assert.Equal(1, generated.BaseDisposeCountForTesting);
                Assert.Equal(0, dispatcher.SubscriberCount);
                Assert.Equal(0, dispatcher.QueuedPostCount);
            }
            finally
            {
                release.Set(); dispatcher.Abort(); occupied?.Dispose();
                window.Close(); await control.DisposeAsync();
            }
        });
    }

    private sealed class PairTestDispatcher : ISeparatedFrameDispatcher
    {
        private EventHandler? _shutdown;
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<Action> _posts = new();
        internal int QueuedPostCount => _posts.Count;
        internal Action? Pending;
        internal bool Reject;
        internal int PostCount;
        internal int SubscriberCount => _shutdown?.GetInvocationList().Length ?? 0;
        public bool HasShutdownStarted { get; private set; }
        public event EventHandler ShutdownStarted
        {
            add => _shutdown += value;
            remove => _shutdown -= value;
        }
        public Task InvokeAsync(Action action)
        {
            if (Reject) throw new InvalidOperationException("Injected dispatcher rejection");
            if (HasShutdownStarted) return Task.FromCanceled(new CancellationToken(true));
            Volatile.Write(ref Pending, action);
            return _completion.Task;
        }
        public void Post(Action action)
        {
            _posts.Enqueue(action);
            Interlocked.Increment(ref PostCount);
        }
        internal void Complete() { Pending!(); _completion.TrySetResult(); }
        internal void Abort() => _completion.TrySetCanceled();
        internal void Stop() { HasShutdownStarted = true; _shutdown?.Invoke(this, EventArgs.Empty); }
        internal void DeliverLate()
        {
            Pending?.Invoke();
            while (_posts.TryDequeue(out var action)) action();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("generation")]
    [InlineData("handoff")]
    public async Task SeparatedImages_SameRequestInvalidationRejectsObsoletePair(string boundary)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreatePixelContent("separated-currentness", "#ff0000", "credit", PixelLineTileAtY(0));
            var observed = new ConcurrentQueue<R0InternalEvent>();
            control.EnableR0Correlation(observed.Enqueue);
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Func<bool>? invalidateRuntime = null;
            adapter.SessionForTesting.RuntimeInvalidationCreatedForTesting = callback => invalidateRuntime = callback;
            AcceptedFrameLifetime? obsolete = null;
            MultiSourceMapFrame? obsoleteFrame = null;
            var attempts = 0;
            var transferred = new List<MultiSourceMapFrame>();
            var invalidated = false;
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && !control.SeparatedFramePendingForTesting;
                });
                if (boundary == "handoff")
                    await SettleSeparatedInitialFrame(window, control, adapter);
                var original = control.AdapterFrameLifetimeForTesting;
                var target = new MapCamera(new LngLat(0.01, 0), 1);
                var viewport = PanBufferViewport.Create(target, model.Snapshot.Viewport, setup.Content);
                control.BeforeSeparatedGenerationForTesting = lifetime =>
                {
                    if (lifetime.Frame.Viewport.Camera != viewport.Camera) return;
                    if (Interlocked.Increment(ref attempts) != 1) return;
                    obsolete = lifetime;
                    obsoleteFrame = lifetime.Frame;
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                };
                control.CustomSinkForTesting = operation =>
                {
                    transferred.Add(operation.AcceptedFrameReferenceForTesting!.Frame);
                    operation.Dispose();
                };
                control.TransferPresentationInjectionForTesting = operation =>
                {
                    if (boundary != "handoff" || invalidated
                        || !ReferenceEquals(operation.AcceptedFrameLifetimeForTesting, obsolete)) return;
                    Assert.NotNull(invalidateRuntime);
                    Assert.Equal(obsoleteFrame!.InvalidationSequence, adapter.SessionForTesting.InvalidationSequence);
                    Assert.True(invalidateRuntime());
                    invalidated = true;
                    Assert.True(SpinWait.SpinUntil(
                        () => adapter.SessionForTesting.InvalidationSequence > obsoleteFrame!.InvalidationSequence,
                        TimeSpan.FromSeconds(5)));
                };
                if (boundary == "handoff")
                    await RequestSettledSeparatedTarget(control, adapter, target, () => Assert.True(adapter.RequestCamera(target)));
                else Assert.True(adapter.RequestCamera(target));
                var revision = model.Snapshot.Revision;
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return entered.IsSet;
                });
                Assert.NotNull(obsolete);
                Assert.Same(original, control.AdapterFrameLifetimeForTesting);
                var task = control.SeparatedFrameTaskForTesting!;
                if (boundary == "generation")
                {
                    Assert.NotNull(invalidateRuntime);
                    Assert.True(invalidateRuntime());
                    invalidated = true;
                    await Eventually(() => adapter.SessionForTesting.InvalidationSequence > obsoleteFrame!.InvalidationSequence);
                }
                release.Set();
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterAcceptedSnapshotForTesting?.Camera == target
                        && control.AdapterFrameIdentityForTesting?.InvalidationSequence > obsoleteFrame!.InvalidationSequence
                        && control.AdapterFrameLifetimeForTesting?.IsSeparated == true
                        && !control.SeparatedFramePendingForTesting;
                });
                Assert.True(invalidated);
                Assert.Equal(revision, model.Snapshot.Revision);
                Assert.Equal(target, model.Snapshot.Camera);
                Assert.DoesNotContain(obsoleteFrame, transferred);
                Assert.Equal(1, obsolete.BaseDisposeCountForTesting);
                Assert.Equal(2, attempts);
                Assert.Null(adapter.FaultForTesting);
                var accepted = control.AdapterFrameLifetimeForTesting;
                // Re-presenting the same accepted identity is not a new generation.
                for (var i = 0; i < 3; i++)
                {
                    control.InvalidateVisual();
                    using var capture = window.CaptureRenderedFrame();
                }
                Assert.Same(accepted, control.AdapterFrameLifetimeForTesting);
                Assert.Equal(2, attempts);
                var collector = control.R0CorrelationCollectorForTesting!;
                await collector.DisposeAsync();
                await collector.ReaderCompletion;
                Assert.Single(observed, e => e.HostingFrame == obsoleteFrame!.HostingFrame
                    && e.Kind == R0InternalEventKind.FrameAcquired);
                Assert.DoesNotContain(observed, e => e.HostingFrame == obsoleteFrame!.HostingFrame
                    && e.Kind == R0InternalEventKind.AdapterAccepted);
                Assert.DoesNotContain(observed, e => e.HostingFrame == obsoleteFrame!.HostingFrame
                    && e.Kind == R0InternalEventKind.DrawFault);
                Assert.True(collector.Ledger.IsValid);
            }
            finally
            {
                release.Set();
                control.CustomSinkForTesting = null;
                control.TransferPresentationInjectionForTesting = null;
                window.Close(); await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("release")]
    [InlineData("invalidation")]
    [InlineData("request")]
    [InlineData("stop")]
    [InlineData("detach")]
    [InlineData("dispose")]
    public async Task SeparatedImages_CapacityReleaseResumesSameRequestWithoutLosingCandidate(string change)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreatePixelContent("separated-capacity", "#ff0000", "credit", PixelLineTileAtY(0));
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
            RetainedImageBudget.Reservation? occupied = null;
            Func<bool>? invalidateRuntime = null;
            adapter.SessionForTesting.RuntimeInvalidationCreatedForTesting = callback => invalidateRuntime = callback;
            AdapterFrameCandidate? Waiting() => (AdapterFrameCandidate?)typeof(MapControl)
                .GetField("_pairCapacityCandidate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control);
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && !control.SeparatedFramePendingForTesting;
                });
                var original = control.AdapterFrameLifetimeForTesting;
                var budget = Assert.IsType<RetainedImageBudget>(typeof(MapControl)
                    .GetField("_separatedImageBudget", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control));
                // Reserve metadata only: no huge native image is allocated.
                occupied = budget.TryReserve(budget.Limit - budget.Used);
                Assert.NotNull(occupied);
                var target = new MapCamera(new LngLat(0.01, 0), 1);
                var targetViewport = PanBufferViewport.Create(target, model.Snapshot.Viewport, setup.Content);
                var attempts = 0;
                var attemptFrames = new ConcurrentQueue<string>();
                control.BeforeSeparatedGenerationForTesting = lifetime =>
                {
                    Interlocked.Increment(ref attempts);
                    attemptFrames.Enqueue($"frame={lifetime.Frame.InvalidationSequence} current={adapter.SessionForTesting.InvalidationSequence} camera={lifetime.Frame.Viewport.Camera}");
                };
                var acquisitions = 0;
                adapter.AfterFrameAcquiredForTesting = () => acquisitions++;
                model.SetCamera(target);
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return adapter.SessionViewportForTesting.Camera == targetViewport.Camera && acquisitions > 0;
                });
                using (var capture = window.CaptureRenderedFrame())
                using (var bitmap = Decode(capture)) Assert.Contains(bitmap.Pixels, IsRed);
                Assert.Same(original, control.AdapterFrameLifetimeForTesting);
                Assert.Equal(0, attempts);
                Assert.False(control.SeparatedFramePendingForTesting);
                Assert.Equal(budget.Limit, budget.Used);
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return Waiting() is { Identity.IsComplete: true };
                });
                var firstWaiting = Waiting()!;
                var revision = model.Snapshot.Revision;
                if (change == "invalidation" || change == "request")
                {
                    var before = acquisitions;
                    if (change == "invalidation")
                    {
                        Assert.NotNull(invalidateRuntime);
                        Assert.True(invalidateRuntime());
                    }
                    else
                    {
                        target = new MapCamera(new LngLat(0.02, 0), 1);
                        model.SetCamera(target);
                        revision = model.Snapshot.Revision;
                    }
                    await Eventually(() =>
                    {
                        using var capture = window.CaptureRenderedFrame();
                        return acquisitions > before;
                    });
                    Assert.Equal(1, firstWaiting.Frame.DisposeCountForTesting);
                    Assert.NotNull(Waiting());
                    Assert.NotSame(firstWaiting, Waiting());
                    if (change == "invalidation")
                        Assert.True(Waiting()!.Identity.InvalidationSequence > firstWaiting.Identity.InvalidationSequence);
                }
                var latestWaiting = Waiting();
                if (change == "stop") await model.StopAsync();
                if (change == "detach") window.Content = null;
                if (change == "dispose") await control.DisposeAsync();
                if (change is "stop" or "detach" or "dispose")
                {
                    Assert.Null(Waiting());
                    Assert.Equal(1, latestWaiting!.Frame.DisposeCountForTesting);
                    occupied.Dispose(); occupied = null;
                    await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
                    Assert.Equal(0, attempts);
                    Assert.False(control.SeparatedFramePendingForTesting);
                    Assert.Null(Waiting());
                    return;
                }
                occupied.Dispose(); occupied = null;
                // No extra request, synthetic invalidation or candidate probe.
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterAcceptedSnapshotForTesting?.Camera == target
                        && control.AdapterFrameLifetimeForTesting?.IsSeparated == true
                        && !control.SeparatedFramePendingForTesting;
                });
                Assert.Equal(revision, model.Snapshot.Revision);
                Assert.True(attempts == 1, $"attempts={attempts}; {string.Join("; ", attemptFrames)}; waiting={latestWaiting?.Identity}; adopted={control.AdapterFrameIdentityForTesting}");
                Assert.NotNull(latestWaiting);
                Assert.Same(latestWaiting.Frame, control.AdapterFrameLifetimeForTesting!.Frame);
                Assert.Equal(latestWaiting.Identity.InvalidationSequence,
                    control.AdapterFrameIdentityForTesting!.Value.InvalidationSequence);
                Assert.Null(Waiting());
            }
            finally { occupied?.Dispose(); window.Close(); await control.DisposeAsync(); }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("stop")]
    [InlineData("detach")]
    [InlineData("dispose")]
    [InlineData("generation-fault")]
    [InlineData("label-fault")]
    [InlineData("handoff-fault")]
    [InlineData("surface-fault")]
    [InlineData("snapshot-fault")]
    public async Task SeparatedImages_TerminalOrFaultReclaimsJobWithoutResurrection(string outcome)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreatePixelContent("separated-terminal", "#ff0000", "credit", PixelLineTileAtY(0));
            var observed = new ConcurrentQueue<R0InternalEvent>();
            control.EnableR0Correlation(observed.Enqueue);
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            AcceptedFrameLifetime? captured = null;
            MultiSourceMapFrame? capturedFrame = null;
            var allocatedSurfaces = new List<SKSurface>();
            SKImage? partialImage = null;
            var expected = new InvalidOperationException("Injected separated " + outcome);
            var attempts = 0;
            Func<bool>? invalidateRuntime = null;
            adapter.SessionForTesting.RuntimeInvalidationCreatedForTesting = callback => invalidateRuntime = callback;
            var previousStageObserver = MultiSourceMapFrame.RenderStageObserverForTesting;
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && !control.SeparatedFramePendingForTesting;
                });
                if (outcome == "handoff-fault")
                    await SettleSeparatedInitialFrame(window, control, adapter);
                var original = control.AdapterFrameLifetimeForTesting;
                var originalPixels = control.SeparatedPixelsForTesting;
                var target = new MapCamera(new LngLat(0.01, 0), 1);
                var viewport = PanBufferViewport.Create(target, model.Snapshot.Viewport, setup.Content);
                control.BeforeSeparatedGenerationForTesting = lifetime =>
                {
                    if (lifetime.Frame.Viewport.Camera != viewport.Camera) return;
                    Interlocked.Increment(ref attempts);
                    captured = lifetime;
                    capturedFrame = lifetime.Frame;
                    if (outcome is "surface-fault" or "snapshot-fault")
                    {
                        lifetime.BeforeSeparatedSnapshotsForTesting = (geometry, labels) =>
                        {
                            allocatedSurfaces.Add(geometry.OwnedSurface!);
                            allocatedSurfaces.Add(labels.OwnedSurface!);
                            if (outcome == "surface-fault") throw expected;
                        };
                        lifetime.AfterGeometrySnapshotForTesting = image =>
                        {
                            partialImage = image;
                            throw expected;
                        };
                    }
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                    if (outcome == "generation-fault") throw expected;
                    if (outcome == "label-fault")
                        MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
                        {
                            if (stage == "BeginLabelFrame") throw expected;
                        };
                };
                if (outcome == "handoff-fault")
                    control.TransferPresentationInjectionForTesting = operation =>
                    {
                        if (operation.AcceptedFrameReferenceForTesting?.Frame.Viewport.Camera == viewport.Camera)
                        {
                            Assert.Same(captured, operation.AcceptedFrameLifetimeForTesting);
                            Assert.Equal(capturedFrame!.InvalidationSequence, adapter.SessionForTesting.InvalidationSequence);
                            throw expected;
                        }
                    };
                if (outcome == "handoff-fault")
                    await RequestSettledSeparatedTarget(control, adapter, target, () => Assert.True(adapter.RequestCamera(target)));
                else Assert.True(adapter.RequestCamera(target));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return entered.IsSet;
                });
                Assert.NotNull(captured);
                Assert.Equal(viewport, captured.Frame.Viewport);
                var task = control.SeparatedFrameTaskForTesting;
                Assert.NotNull(task);
                if (outcome == "stop") await model.StopAsync();
                if (outcome == "detach") window.Content = null;
                if (outcome == "dispose") await control.DisposeAsync();
                release.Set();
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return !control.SeparatedFramePendingForTesting;
                });
                Assert.True(captured.IsFrameDisposedForTesting);
                Assert.Equal(1, captured.BaseDisposeCountForTesting);
                Assert.Equal(1, attempts);
                if (outcome is "surface-fault" or "snapshot-fault")
                {
                    Assert.Equal(2, allocatedSurfaces.Count);
                    Assert.All(allocatedSurfaces, surface => Assert.Equal(IntPtr.Zero, surface.Handle));
                    Assert.False(captured.TryGetReadyImages(out _, out _));
                    if (outcome == "snapshot-fault")
                    {
                        Assert.NotNull(partialImage);
                        Assert.Equal(IntPtr.Zero, partialImage.Handle);
                    }
                }
                if (outcome.EndsWith("fault", StringComparison.Ordinal))
                {
                    MultiSourceMapFrame.RenderStageObserverForTesting = previousStageObserver;
                    Assert.Same(expected, adapter.FaultForTesting);
                    Assert.Same(original, control.AdapterFrameLifetimeForTesting);
                    Assert.Equal(originalPixels, control.SeparatedPixelsForTesting);
                    Assert.NotNull(invalidateRuntime);
                    var acquisitions = 0;
                    adapter.AfterFrameAcquiredForTesting = () => acquisitions++;
                    var revision = model.Snapshot.Revision;
                    for (var i = 0; i < 4; i++)
                    {
                        var before = acquisitions;
                        Assert.True(invalidateRuntime());
                        await Eventually(() =>
                        {
                            using var rendered = window.CaptureRenderedFrame();
                            return acquisitions > before;
                        });
                        using var capture = window.CaptureRenderedFrame();
                        using var bitmap = Decode(capture);
                        Assert.Contains(bitmap.Pixels, IsRed);
                    }
                    Assert.Equal(1, attempts);
                    Assert.Equal(revision, model.Snapshot.Revision);
                    adapter.AfterFrameAcquiredForTesting = null;
                    control.BeforeSeparatedGenerationForTesting = null;
                    control.TransferPresentationInjectionForTesting = null;
                    var nextTarget = new MapCamera(new LngLat(0.02, 0), 1);
                    Assert.True(adapter.RequestCamera(nextTarget));
                    await Eventually(() =>
                    {
                        using var capture = window.CaptureRenderedFrame();
                        return control.AdapterAcceptedSnapshotForTesting?.Camera == nextTarget
                            && control.AdapterFrameLifetimeForTesting?.IsSeparated == true
                            && !control.SeparatedFramePendingForTesting;
                    });
                    var collector = control.R0CorrelationCollectorForTesting!;
                    // Stop producers before the control closes its correlation queue.
                    window.Close();
                    await control.DisposeAsync();
                    await collector.ReaderCompletion;
                    var events = observed.Where(e => e.HostingFrame == capturedFrame!.HostingFrame).ToArray();
                    Assert.DoesNotContain(events, e => e.Kind == R0InternalEventKind.AdapterAccepted);
                    if (outcome == "label-fault")
                    {
                        Assert.Single(events, e => e.Kind == R0InternalEventKind.SkiaDrawStarted);
                        Assert.Single(events, e => e.Kind == R0InternalEventKind.DrawFault);
                        Assert.DoesNotContain(events, e => e.Kind == R0InternalEventKind.SkiaDrawCompleted);
                    }
                    else if (outcome is "handoff-fault" or "surface-fault" or "snapshot-fault")
                    {
                        Assert.Single(events, e => e.Kind == R0InternalEventKind.SkiaDrawStarted);
                        Assert.Single(events, e => e.Kind == R0InternalEventKind.SkiaDrawCompleted);
                        Assert.DoesNotContain(events, e => e.Kind == R0InternalEventKind.DrawFault);
                    }
                    else
                    {
                        // The injected worker fault occurs before RenderCore;
                        // it must not invent a hosting draw or terminal.
                        Assert.DoesNotContain(events, e => e.Kind is R0InternalEventKind.SkiaDrawStarted
                            or R0InternalEventKind.SkiaDrawCompleted or R0InternalEventKind.DrawFault);
                    }
                    var ledger = collector.Ledger;
                    Assert.True(ledger.IsValid, ledger.ToString());
                }
                else if (outcome == "detach")
                {
                    // Detach preserves the accepted owner for reattachment;
                    // only the unaccepted job must be retired.
                    Assert.Same(original, control.AdapterFrameLifetimeForTesting);
                    Assert.Equal(originalPixels, control.SeparatedPixelsForTesting);
                }
                else
                {
                    Assert.Null(control.AdapterFrameLifetimeForTesting);
                    Assert.Equal(0, control.SeparatedPixelsForTesting);
                }
            }
            finally
            {
                release.Set();
                MultiSourceMapFrame.RenderStageObserverForTesting = previousStageObserver;
                window.Close(); await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("before")]
    [InlineData("core")]
    [InlineData("snapshot")]
    [InlineData("partial-snapshot")]
    [InlineData("core-owner-fault")]
    [InlineData("snapshot-label-surface-fault")]
    [InlineData("snapshot-geometry-surface-fault")]
    [InlineData("partial-snapshot-image-fault")]
    public async Task SeparatedImages_ChangedRequestDuringGenerationRetiresOldJobAndWakesLatest(string boundary)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreatePixelContent("separated-superseded", "#ff0000", "credit", PixelLineTileAtY(0));
            var observed = new ConcurrentQueue<R0InternalEvent>();
            control.EnableR0Correlation(observed.Enqueue);
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            AcceptedFrameLifetime? obsolete = null;
            var acceptedCameras = new List<CameraState>();
            var priorStage = MultiSourceMapFrame.RenderStageObserverForTesting;
            var priorCleanup = MultiSourceMapFrame.CleanupStageObserverForTesting;
            var ownerFault = new InvalidOperationException("obsolete owner cleanup");
            var cleanupStages = new ConcurrentQueue<string>();
            var cleanupFault = new InvalidOperationException("obsolete snapshot cleanup");
            MultiSourceMapFrame? obsoleteFrame = null;
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && !control.SeparatedFramePendingForTesting;
                });
                var original = control.AdapterFrameLifetimeForTesting;
                var oldTarget = new MapCamera(new LngLat(0.01, 0), 1);
                var latestTarget = new MapCamera(new LngLat(0.02, 0), 1);
                var oldViewport = PanBufferViewport.Create(oldTarget, model.Snapshot.Viewport, setup.Content);
                var latestViewport = PanBufferViewport.Create(latestTarget, model.Snapshot.Viewport, setup.Content);
                control.BeforeSeparatedGenerationForTesting = lifetime =>
                {
                    if (lifetime.Frame.Viewport.Camera != oldViewport.Camera) return;
                    obsolete = lifetime;
                    obsoleteFrame = lifetime.Frame;
                    void Pause()
                    {
                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                    }
                    if (boundary == "before") Pause();
                    if (boundary.StartsWith("core", StringComparison.Ordinal))
                        MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
                        {
                            if (stage == "BeginFrame") Pause();
                        };
                    if (boundary == "core-owner-fault")
                        MultiSourceMapFrame.CleanupStageObserverForTesting = stage =>
                        {
                            if (stage == "DisposeLabelPlan") throw ownerFault;
                        };
                    if (boundary.StartsWith("snapshot", StringComparison.Ordinal))
                        lifetime.BeforeSeparatedSnapshotsForTesting = (_, _) => Pause();
                    if (boundary.StartsWith("partial-snapshot", StringComparison.Ordinal))
                        lifetime.AfterGeometrySnapshotForTesting = _ => Pause();
                    if (boundary is "snapshot-label-surface-fault" or "snapshot-geometry-surface-fault" or "partial-snapshot-image-fault")
                        lifetime.AfterSeparatedCleanupForTesting = stage =>
                        {
                            cleanupStages.Enqueue(stage);
                            if (boundary == "snapshot-label-surface-fault" && stage == "label-surface"
                                || boundary == "snapshot-geometry-surface-fault" && stage == "geometry-surface"
                                || boundary == "partial-snapshot-image-fault" && stage == "geometry-image")
                                throw cleanupFault;
                        };
                };
                Assert.True(adapter.RequestCamera(oldTarget));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return entered.IsSet;
                });
                Assert.NotNull(obsolete);
                Assert.Equal(oldViewport.Camera, obsolete.Frame.Viewport.Camera);
                var oldTask = control.SeparatedFrameTaskForTesting;
                Assert.NotNull(oldTask);
                control.TransferPresentationInjectionForTesting = operation =>
                {
                    if (operation.AcceptedFrameLifetimeForTesting!.IsSeparated)
                        acceptedCameras.Add(operation.AcceptedFrameReferenceForTesting!.Frame.Viewport.Camera);
                };
                Assert.True(adapter.RequestCamera(latestTarget));
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return adapter.SessionViewportForTesting.Camera == latestViewport.Camera
                        && control.Center == latestTarget.Center;
                });
                await adapter.SessionForTesting.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => !adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting);
                // Do not probe by acquiring a frame: acquisition consumes the
                // session's latest sequence and would steal the UI's candidate.
                using (var capture = window.CaptureRenderedFrame()) { }
                Assert.Same(oldTask, control.SeparatedFrameTaskForTesting);
                Assert.Same(original, control.AdapterFrameLifetimeForTesting);
                using (var retained = window.CaptureRenderedFrame())
                using (var pixels = Decode(retained)) Assert.Contains(pixels.Pixels, IsRed);
                var beforeCompletion = control.InvalidateRequestCount;
                release.Set();
                await oldTask.WaitAsync(TimeSpan.FromSeconds(5));
                MultiSourceMapFrame.RenderStageObserverForTesting = priorStage;
                MultiSourceMapFrame.CleanupStageObserverForTesting = priorCleanup;
                if (boundary == "core-owner-fault") Assert.Same(ownerFault, adapter.FaultForTesting);
                if (!cleanupStages.IsEmpty)
                {
                    Assert.Same(cleanupFault, adapter.FaultForTesting);
                    Assert.Contains("label-surface", cleanupStages);
                    Assert.Contains("geometry-surface", cleanupStages);
                    if (boundary == "partial-snapshot-image-fault") Assert.Contains("geometry-image", cleanupStages);
                    Assert.False(obsolete.TryGetReadyImages(out _, out _));
                }
                Assert.True(obsolete.IsFrameDisposedForTesting);
                Assert.Equal(1, obsolete.BaseDisposeCountForTesting);
                // Completion may already have woken the latest job. The obsolete
                // job must be gone, not necessarily the shared slot left empty.
                if (control.SeparatedWorkForTesting is { } pending)
                {
                    Assert.NotNull(pending.Task);
                    Assert.NotSame(oldTask, pending.Task);
                    Assert.Equal(latestTarget, pending.Camera);
                }
                // Completion must wake the UI on its own. Calling Invalidate
                // or forcing a new request here would conceal lost progress.
                await Eventually(() => control.InvalidateRequestCount > beforeCompletion);
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterAcceptedSnapshotForTesting?.Camera == latestTarget
                        && control.AdapterFrameLifetimeForTesting?.IsSeparated == true
                        && !control.SeparatedFramePendingForTesting;
                });
                Assert.DoesNotContain(oldViewport.Camera, acceptedCameras);
                var collector = control.R0CorrelationCollectorForTesting!;
                await collector.DisposeAsync();
                await collector.ReaderCompletion;
                var events = observed.Where(e => e.HostingFrame == obsoleteFrame!.HostingFrame).ToArray();
                Assert.DoesNotContain(events, e => e.Kind == R0InternalEventKind.AdapterAccepted);
                Assert.DoesNotContain(events, e => e.Kind == R0InternalEventKind.DrawFault);
                if (boundary == "before") Assert.DoesNotContain(events, e => e.Kind == R0InternalEventKind.SkiaDrawStarted);
                else
                {
                    Assert.Single(events, e => e.Kind == R0InternalEventKind.SkiaDrawStarted);
                    var terminal = Assert.Single(events, e => e.Kind is R0InternalEventKind.SkiaDrawCompleted
                        or R0InternalEventKind.SkiaDrawAborted or R0InternalEventKind.DrawFault);
                    Assert.Equal(boundary.StartsWith("core", StringComparison.Ordinal) ? R0InternalEventKind.SkiaDrawAborted
                        : R0InternalEventKind.SkiaDrawCompleted, terminal.Kind);
                    if (terminal.RenderTiming is { } timing) Assert.False(timing.Fault);
                }
                Assert.True(collector.Ledger.IsValid);
            }
            finally
            {
                release.Set();
                MultiSourceMapFrame.RenderStageObserverForTesting = priorStage;
                MultiSourceMapFrame.CleanupStageObserverForTesting = priorCleanup;
                window.Close(); await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public void SeparatedImages_BudgetRejectsOverflowAndReturnsOnlyOnce()
    {
        Assert.False(RetainedImageBudget.TryCountPixels(double.MaxValue, 2, 2, out _));
        Assert.False(RetainedImageBudget.TryCountPixels(1, 1, double.NaN, out _));
        Assert.True(RetainedImageBudget.TryCountPixels(1.1, 2.1, 1.75, out var pixels));
        Assert.Equal(8, pixels);
        var budget = new RetainedImageBudget(100);
        var releases = 0;
        budget.Released += () => releases++;
        using var first = budget.TryReserve(80)!;
        Assert.Null(budget.TryReserve(21));
        first.ReduceTo(40);
        Assert.Equal(40, budget.Used);
        using var second = budget.TryReserve(60)!;
        Assert.Equal(100, budget.Used);
        first.Dispose(); first.Dispose();
        Assert.Equal(60, budget.Used);
        second.Dispose(); second.Dispose();
        Assert.Equal(0, budget.Used);
        Assert.Equal(3, releases);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.75)]
    public async Task SeparatedImages_NeverObsoleteProbeMatchesOriginalGeometryAndLabels(double dpi)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var observed = new ConcurrentQueue<R0InternalEvent>();
            control.EnableR0Correlation(observed.Enqueue);
            var setup = CreateLabelContent(includeGeometry: true);
            adapter.SetAttached(true);
            Func<bool>? invalidateRuntime = null;
            adapter.SessionForTesting.RuntimeInvalidationCreatedForTesting = callback => invalidateRuntime = callback;
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0), new MapViewport(320, 320, dpi));
            AcceptedFrameLifetime? lifetime = null;
            AcceptedFrameReference? owner = null;
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                adapter.SetAttached(true);
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                var target = new MapCamera(new LngLat(0.01, 0), 0);
                Assert.True(adapter.RequestCamera(target));
                // RequestCamera accepts the input before the model/adapter have
                // applied it. An already complete frame can still be for the old camera.
                await Eventually(() => model.Snapshot.Camera == target
                    && ReferenceEquals(adapter.SnapshotForTesting, model.Snapshot));
                var targetSnapshot = model.Snapshot;
                var targetCamera = PanBufferViewport.Create(targetSnapshot).Camera;
                var frame = await AcquireFrame(targetSnapshot);

                async Task<MultiSourceMapFrame> AcquireFrame(MapSnapshot expected)
                {
                    var camera = PanBufferViewport.Create(expected).Camera;
                    MultiSourceMapFrame? result = null;
                    await Eventually(() =>
                    {
                        var candidate = adapter.TryAcquireFrameCandidate();
                        if (candidate is null) return false;
                        if (!candidate.Identity.IsComplete || candidate.Identity.SnapshotRevision != expected.Revision
                            || candidate.Frame.Viewport.Camera != camera)
                        {
                            candidate.Frame.Dispose();
                            return false;
                        }
                        result = candidate.Frame;
                        return true;
                    });
                    return result!;
                }
                var metrics = frame.Viewport.Metrics;
                var budget = new RetainedImageBudget();
                Assert.True(RetainedImageBudget.TryCountPixels(metrics.LogicalSize.Width,
                    metrics.LogicalSize.Height, dpi, out var pixels));
                lifetime = new AcceptedFrameLifetime(frame, budget, budget.TryReserve(4 * pixels)!);
                owner = lifetime.AcquireOwnerReference();
                Assert.Equal(targetCamera, frame.Viewport.Camera);
                Assert.NotEmpty(frame.LabelPlanForTesting.Placements);
                var request = Assert.IsType<R0SubmissionCapture>(frame.RequestCorrelationForTesting).RequestKey;
                Assert.Equal(target, request.Camera);
                Assert.Equal(targetSnapshot.Viewport, request.Viewport);
                Assert.NotNull(invalidateRuntime);
                Assert.True(invalidateRuntime());
                var comparisonFrame = await AcquireFrame(targetSnapshot);
                using var expectedLifetime = new ParityLifetimeOwner(comparisonFrame, pixels);
                Assert.Equal(frame.Viewport, comparisonFrame.Viewport);
                Assert.Equal(frame.LabelPlanForTesting.Placements.Count, comparisonFrame.LabelPlanForTesting.Placements.Count);
                Assert.Equal(request, Assert.IsType<R0SubmissionCapture>(comparisonFrame.RequestCorrelationForTesting).RequestKey);
                await Task.Run(expectedLifetime.Lifetime.GenerateSeparatedImages);
                Assert.True(expectedLifetime.Lifetime.TryGetReadyImages(out var expectedGeometry, out var expectedLabels));
                var collector = control.R0CorrelationCollectorForTesting!;
                await Task.Run(() => lifetime.GenerateSeparatedImages(() => false));
                Assert.True(lifetime.TryGetReadyImages(out var geometry, out var labels));
                using var a = SKBitmap.FromImage(expectedGeometry!);
                using var b = SKBitmap.FromImage(geometry!);
                using var c = SKBitmap.FromImage(expectedLabels!);
                using var d = SKBitmap.FromImage(labels!);
                Assert.Equal(a.Pixels, b.Pixels); Assert.Equal(c.Pixels, d.Pixels);
                Assert.Contains(b.Pixels, p => p.Alpha is > 0 and < 255);
                Assert.Contains(d.Pixels, p => p.Alpha > 0);
                Assert.Equal(2 * pixels, budget.Used);
                Assert.Equal(2 * pixels, expectedLifetime.Budget.Used);
                await collector.DisposeAsync(); await collector.ReaderCompletion;
                var draws = observed.Where(e => e.HostingFrame == frame.HostingFrame || e.HostingFrame == comparisonFrame.HostingFrame).ToArray();
                Assert.Single(draws, e => e.HostingFrame == frame.HostingFrame && e.Kind == R0InternalEventKind.SkiaDrawCompleted);
                Assert.Single(draws, e => e.HostingFrame == comparisonFrame.HostingFrame && e.Kind == R0InternalEventKind.SkiaDrawCompleted);
                Assert.DoesNotContain(draws, e => e.Kind is R0InternalEventKind.DrawFault or R0InternalEventKind.SkiaDrawAborted);
                Assert.True(collector.Ledger.IsValid);
                owner.Dispose(); owner = null;
                Assert.Equal(0, budget.Used);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
                Assert.Equal(IntPtr.Zero, geometry!.Handle); Assert.Equal(IntPtr.Zero, labels!.Handle);
                expectedLifetime.Dispose();
                Assert.Equal(0, expectedLifetime.Budget.Used);
                Assert.Equal(1, expectedLifetime.Lifetime.BaseDisposeCountForTesting);
                Assert.Equal(IntPtr.Zero, expectedGeometry!.Handle); Assert.Equal(IntPtr.Zero, expectedLabels!.Handle);
            }
            finally { owner?.Dispose(); await control.DisposeAsync(); }
        });
    }

    private sealed class ParityLifetimeOwner : IDisposable
    {
        internal AcceptedFrameLifetime Lifetime { get; }
        internal RetainedImageBudget Budget { get; } = new();
        private readonly AcceptedFrameReference _owner;
        internal ParityLifetimeOwner(MultiSourceMapFrame frame, long pixels)
        {
            Lifetime = new AcceptedFrameLifetime(frame, Budget, Budget.TryReserve(4 * pixels)!);
            _owner = Lifetime.AcquireOwnerReference();
        }
        public void Dispose() => _owner.Dispose();
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(80, 1)]
    [InlineData(81, 1.75)]
    public async Task SeparatedImages_LifetimeHoldsBothPixelsThroughPanAndQueuedRetirement(int side, double dpi)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreatePixelContent("separated-lifetime", "#ff0000", "credit", PixelLineTileAtY(0));
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(side, side, dpi));
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                MultiSourceMapFrame? frame = null;
                await Eventually(() =>
                {
                    var candidate = adapter.TryAcquireFrameCandidate();
                    if (candidate is null) return false;
                    if (!candidate.Identity.IsComplete) { candidate.Frame.Dispose(); return false; }
                    frame = candidate.Frame; return true;
                });
                var metrics = frame!.Viewport.Metrics;
                Assert.True(RetainedImageBudget.TryCountPixels(metrics.LogicalSize.Width,
                    metrics.LogicalSize.Height, metrics.DeviceScale, out var count));
                var budget = new RetainedImageBudget(8 * count);
                var lifetime = new AcceptedFrameLifetime(frame, budget, budget.TryReserve(4 * count)!);
                using var owner = lifetime.AcquireOwnerReference();
                using var queued = lifetime.TryAcquirePresentationReference()!;
                Assert.False(queued.TryGetReadyImages(out _, out _));
                await Task.Run(lifetime.GenerateSeparatedImages);
                Assert.Equal(2 * count, budget.Used);
                Assert.True(queued.TryGetReadyImages(out var geometry, out var labels));
                Assert.NotNull(geometry); Assert.NotNull(labels);
                Assert.Throws<InvalidOperationException>(() => queued.GetBufferedImage());
                using var output = SKSurface.Create(new SKImageInfo(geometry!.Width, geometry.Height))!;
                queued.DrawBuffered(output.Canvas, SKRect.Create(geometry.Width, geometry.Height),
                    SKRect.Create(geometry.Width, geometry.Height));
                using var combined = output.Snapshot();
                using var bitmap = SKBitmap.FromImage(combined);
                Assert.Contains(bitmap.Pixels, IsRed);
                var preview = PanPreviewImage.Capture(lifetime, model.Snapshot);
                Assert.Equal(3 * count, budget.Used);
                owner.Dispose();
                Assert.False(lifetime.IsFrameDisposedForTesting);
                queued.Dispose();
                Assert.Equal(count, budget.Used);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
                preview.Dispose(); preview.Dispose();
                Assert.Equal(0, budget.Used);
            }
            finally { await control.DisposeAsync(); }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task SeparatedImages_LaterCompleteFrameIsGeneratedBeforeAdoption()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreatePixelContent("separated-connect", "#ff0000", "credit", PixelLineTileAtY(0));
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            bool? firstHandoffWasSeparated = null;
            control.TransferPresentationInjectionForTesting = operation =>
                firstHandoffWasSeparated ??= operation.AcceptedFrameLifetimeForTesting!.IsSeparated;
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && !control.SeparatedFramePendingForTesting;
                });
                var original = control.AdapterFrameLifetimeForTesting!;
                // Initial adoption is single. A later asset-complete frame at
                // the SAME camera may already have legitimately adopted a pair.
                Assert.Equal(false, firstHandoffWasSeparated);
                var target = new MapCamera(new LngLat(0.01, 0), 1);
                var expectedViewport = PanBufferViewport.Create(target, model.Snapshot.Viewport, setup.Content);
                AcceptedFrameLifetime? capturedTarget = null;
                control.BeforeSeparatedGenerationForTesting = lifetime =>
                {
                    // Same-camera follow-up jobs can arrive after the initial
                    // idle observation. They must not satisfy this barrier.
                    if (lifetime.Frame.Viewport.Camera != expectedViewport.Camera
                        || lifetime.Frame.Viewport.Metrics != expectedViewport.Metrics) return;
                    capturedTarget = lifetime;
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                };
                model.SetCamera(target);
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return entered.IsSet;
                });
                Assert.NotNull(capturedTarget);
                Assert.Equal(expectedViewport.Camera, capturedTarget.Frame.Viewport.Camera);
                Assert.Equal(expectedViewport.Metrics, capturedTarget.Frame.Viewport.Metrics);
                Assert.False(capturedTarget.TryGetReadyImages(out _, out _));
                Assert.Same(original, control.AdapterFrameLifetimeForTesting);
                using (var capture = window.CaptureRenderedFrame())
                using (var bitmap = Decode(capture)) Assert.Contains(bitmap.Pixels, IsRed);
                release.Set();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameLifetimeForTesting?.IsSeparated == true
                        && control.AdapterAcceptedSnapshotForTesting?.Camera == target
                        && !control.SeparatedFramePendingForTesting;
                });
                Assert.False(control.SeparatedFramePendingForTesting);
                var pair = control.AdapterFrameLifetimeForTesting!;
                Assert.True(pair.TryGetReadyImages(out _, out _));
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(180, 160));
                Assert.True(control.PanPreviewActiveForTesting);
                using (var capture = window.CaptureRenderedFrame())
                using (var bitmap = Decode(capture)) Assert.Contains(bitmap.Pixels, IsRed);
                window.MouseUp(new Point(180, 160), MouseButton.Left);
            }
            finally { release.Set(); window.Close(); await control.DisposeAsync(); }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A1_CandidateSinkRollbackRetainsOldPixelsButOnlyReissuesAtLatestTarget()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var setup = CreatePixelContent("a1-rollback", "#ff0000", "credit", PixelLineTileAtY(0));
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
            PresentationPacket? oldQueued = null;
            AcceptedFrameLifetime? oldLifetime = null;
            AcceptedFrameLifetime? failedLifetime = null;
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                await Eventually(() =>
                {
                    using var pixels = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                var oldIdentity = control.AdapterFrameIdentityForTesting;
                oldLifetime = control.AdapterFrameLifetimeForTesting!;
                var oldAttribution = control.CurrentAttribution;
                var accepted = control.AdapterAcceptedSnapshotForTesting;
                setup.Sources[0].HoldAllTiles();
                var handler = control.CompositionHandlerForTesting!;
                control.PresentationMessageSinkForTesting = message =>
                {
                    handler.Apply(message);
                    if (message.Packet?.Position.Zoom == 2 && oldQueued is null) oldQueued = message.Packet;
                };
                window.MouseWheel(new Point(160, 160), new Vector(0, 4));
                await Eventually(() =>
                {
                    using var pixels = window.CaptureRenderedFrame();
                    return oldQueued is not null;
                });
                var latestCamera = model.Snapshot.Camera;
                var fault = new InvalidOperationException("A1 candidate transaction sink failure");
                var failed = false;
                control.PresentationMessageSinkForTesting = message =>
                {
                    if (control.AdapterFrameIdentityForTesting != oldIdentity)
                    {
                        failedLifetime = control.AdapterFrameLifetimeForTesting;
                        failed = true;
                        throw fault;
                    }
                    handler.Apply(message);
                };
                setup.Sources[0].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var pixels = window.CaptureRenderedFrame();
                    return failed;
                });
                Assert.Same(oldLifetime, control.AdapterFrameLifetimeForTesting);
                Assert.Equal(oldIdentity, control.AdapterFrameIdentityForTesting);
                Assert.Same(accepted, control.AdapterAcceptedSnapshotForTesting);
                Assert.Same(oldAttribution, control.CurrentAttribution);
                Assert.Equal(latestCamera, adapter.SnapshotForTesting!.Camera);
                Assert.NotNull(failedLifetime);
                Assert.Equal(1, failedLifetime.BaseDisposeCountForTesting);
                // Rollback keeps the old accepted tuple, but reissues its pixels
                // for the latest target under a new revision. The queued old
                // message must not restore its superseded mapping.
                using (var targetBitmap = new RenderTargetBitmap(new PixelSize(320, 320)))
                using (var context = targetBitmap.CreateDrawingContext()) control.Render(context);
                var fresh = control.CompositionPacketForTesting;
                Assert.NotNull(fresh);
                var target = new ViewportSnapshot(
                    new CameraState(WebMercator.Project(latestCamera.Center), latestCamera.Zoom, 0, Insets.Zero),
                    new ViewportMetrics(new SizeD(320, 320), 1));
                Assert.True(RetainedImageTransform.TryCreate(oldLifetime.Frame.Viewport, target, out var expected));
                Assert.Equal(expected.Destination.Width, fresh.Destination.Width);
                Assert.Equal(expected.Destination.Height, fresh.Destination.Height);
                Assert.Equal(expected.Destination.X, fresh.Destination.X);
                Assert.Equal(expected.Destination.Y, fresh.Destination.Y);
                Assert.False(handler.Apply(new PresentationMessage(oldQueued!.Stamp, oldQueued)));
                using (var feature = new InjectedSkiaFeature(320, 320, 1))
                {
                    using (var lease = feature.Lease()) Assert.True(handler.Render(lease.SkCanvas));
                    using var pixels = feature.Snapshot();
                    Assert.True(ContainsColor(pixels, IsRed));
                }
                await model.StopAsync();
                await Eventually(() => oldLifetime.IsFrameDisposedForTesting);
                Assert.Equal(1, oldLifetime.BaseDisposeCountForTesting);
                Assert.Equal(1, failedLifetime.BaseDisposeCountForTesting);
            }
            finally
            {
                control.PresentationMessageSinkForTesting = null;
                setup.Sources[0].ReleaseHeldTile();
                window.Close(); await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A1_PublicWheelUsesAcceptedReadyImageWhileNewTilesArePending()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var setup = CreatePixelContent("a1-wheel", "#ff0000", "credit", PixelLineTileAtY(0));
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
            PresentationPacket? captured = null;
            var messages = new List<PresentationMessage>();
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                await Eventually(() =>
                {
                    using var pixels = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                var accepted = control.AdapterFrameIdentityForTesting;
                setup.Sources[0].HoldAllTiles();
                var handler = control.CompositionHandlerForTesting!;
                control.PresentationMessageSinkForTesting = message =>
                {
                    messages.Add(message);
                    if (message.Packet?.Position.Zoom == 2 && captured is null) captured = message.Packet;
                };
                window.MouseWheel(new Point(160, 160), new Vector(0, 4));
                await Eventually(() =>
                {
                    using var pixels = window.CaptureRenderedFrame();
                    return captured is not null;
                });
                Assert.Equal(accepted, control.AdapterFrameIdentityForTesting);
                Assert.Equal(2, model.Snapshot.Camera.Zoom);
                foreach (var message in messages) handler.Apply(message);
                messages.Clear();
                using var feature = new InjectedSkiaFeature(320, 320, 1);
                using (var lease = feature.Lease()) Assert.True(handler.Render(lease.SkCanvas));
                using var result = feature.Snapshot();
                Assert.True(ContainsColor(result, IsRed));
                var drawnBeforeNoOp = result.Pixels;

                // Force the next new transform through the public wheel input,
                // then issue a real NoOp synchronously inside its send boundary.
                PresentationPacket? handoff = null;
                control.PresentationMessageSinkForTesting = message =>
                {
                    if (handoff is null && message.Packet is { } packet)
                    {
                        handoff = packet;
                        adapter.RequestCamera(model.Snapshot.Camera); // Real NoOp result.
                    }
                    messages.Add(message);
                };
                window.MouseWheel(new Point(160, 160), new Vector(0, 1));
                await Eventually(() =>
                {
                    using var pixels = window.CaptureRenderedFrame();
                    return handoff is not null;
                });
                var cutoff = messages.FindIndex(message => ReferenceEquals(message.Packet, handoff));
                Assert.True(cutoff >= 0);
                foreach (var message in messages.Take(cutoff + 1)) handler.Apply(message);
                Assert.False(handler.Apply(new PresentationMessage(handoff!.Stamp, handoff)));
                using (var skippedFeature = new InjectedSkiaFeature(320, 320, 1))
                {
                    // The skipped transform is never drawn. Input hold (stage 6
                    // restore fix): the zoom-2 map drawn above stays, pixel for
                    // pixel (not the skipped transform), without hit evidence.
                    Assert.NotNull(handler.HoldTarget);
                    using (var lease = skippedFeature.Lease()) Assert.True(handler.Render(lease.SkCanvas));
                    using var skipped = skippedFeature.Snapshot();
                    Assert.Equal(drawnBeforeNoOp, skipped.Pixels);
                    Assert.Null(handler.HitEvidence);
                }

                PresentationPacket? fallback = messages.Skip(cutoff + 1).LastOrDefault(message => message.Packet is not null)?.Packet;
                foreach (var message in messages.Skip(cutoff + 1)) handler.Apply(message);
                messages.Clear();
                if (fallback is null && control.CompositionPacketForTesting is { } current && current.Stamp != handoff.Stamp)
                    fallback = current;
                control.PresentationMessageSinkForTesting = message =>
                {
                    if (message.Packet is not null) fallback = message.Packet;
                    handler.Apply(message);
                };
                control.RequestAdapterInvalidate();
                await Eventually(() =>
                {
                    using var pixels = window.CaptureRenderedFrame();
                    return fallback is not null;
                });
                using (var fallbackFeature = new InjectedSkiaFeature(320, 320, 1))
                {
                    Assert.Equal(1, fallback!.Position.Zoom); // NoOp suppresses the unconfirmed zoom mapping
                    using (var lease = fallbackFeature.Lease()) Assert.True(handler.Render(lease.SkCanvas));
                    using var pixels = fallbackFeature.Snapshot();
                    Assert.True(ContainsColor(pixels, IsRed));
                }
            }
            finally
            {
                control.PresentationMessageSinkForTesting = null;
                setup.Sources[0].ReleaseHeldTile();
                window.Close(); await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A1_InputAcknowledgementAndApplyOrderGateRealPixels(bool r0, bool resultFirst)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            if (r0) control.EnableR0Correlation(_ => { });
            var adapter = control.CreatePresentationAdapterForTesting();
            var deferred = new A1DeferredAdapter(adapter);
            adapter.SetAttached(true);
            await using var model = new MapModel(deferred, new MapCamera(new LngLat(0, 0), 1), new MapViewport(80, 80, 1));
            AcceptedFrameLifetime? lifetime = null;
            try
            {
                model.SetContent(CreatePixelContent("a1-order", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                await model.StartAsync();
                var initial = model.Snapshot;
                await adapter.ApplyAsync(initial, CancellationToken.None);
                await Eventually(() =>
                {
                    var candidate = adapter.TryCreateFrameLifetimeForTesting();
                    if (candidate is null) return false;
                    if (candidate.Frame.IsComplete && candidate.Frame.Items.Count > 0)
                    { lifetime = candidate; return true; }
                    candidate.AcquireOwnerReference().Dispose();
                    return false;
                });
                using var owner = lifetime!.AcquireOwnerReference();
                using var reference = lifetime.TryAcquirePresentationReference()!;
                using var previewSurface = SKSurface.Create(new SKImageInfo(2, 2))!;
                previewSurface.Canvas.Clear(SKColors.Red);
                using var preview = PanPreviewImage.CreateForTesting(previewSurface.Snapshot(), lifetime.Frame.Viewport);
                ReadyPreviewDisplay? PreviewDisplay() => adapter.TryGetPreviewDisplay(preview, initial, new Size(80, 80), null);
                var traceRecords = new List<FrameTraceRecord>();
                FrameDrawOperation? Create(bool tracing = false)
                {
                    var acquired = lifetime.TryAcquirePresentationReference()!;
                    var operation = adapter.TryCreateRetainedImagePresentation(
                        acquired, initial, new Size(80, 80),
                        tracing ? new FrameTraceContext(1, 1, FrameTraceKind.Accepted, initial.Revision,
                            0, 0, 0, acquired.Frame.Items.Count, true) : null,
                        tracing ? traceRecords.Add : null);
                    if (operation is null) acquired.Dispose();
                    return operation;
                }
                Assert.Null(Create());
                Assert.Null(PreviewDisplay());

                adapter.RequestCamera(new MapCamera(new LngLat(0, 0), 1.25));
                var first = model.Snapshot;
                var result1 = deferred.Results.Last();
                Assert.Null(Create());
                Assert.Null(PreviewDisplay());
                if (resultFirst) adapter.DeliverInputOriginResultForTesting(result1);
                else await adapter.ApplyAsync(first, CancellationToken.None);
                Assert.Null(Create());
                Assert.Null(PreviewDisplay());
                if (resultFirst) await adapter.ApplyAsync(first, CancellationToken.None);
                else adapter.DeliverInputOriginResultForTesting(result1);
                Assert.NotNull(PreviewDisplay());
                Assert.Null(Create()); // No ready image: ordinary rendering remains available.
                using (var fallbackReference = lifetime.TryAcquirePresentationReference()!)
                using (var fallbackOperation = new FrameDrawOperation(fallbackReference, new SizeD(80, 80)))
                using (var fallbackFeature = new InjectedSkiaFeature(80, 80, 1))
                {
                    fallbackOperation.RenderForTesting(fallbackFeature);
                    using var pixels = fallbackFeature.Snapshot();
                    Assert.True(ContainsColor(pixels, IsRed));
                }
                _ = reference.GetBufferedImage();

                // Even when ready pixels exist, do not wait on the render lock.
                using (var entered = new ManualResetEventSlim())
                using (var release = new ManualResetEventSlim())
                {
                    var previousObserver = MultiSourceMapFrame.RenderStageObserverForTesting;
                    MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
                    {
                        if (stage != "BeginFrame") return;
                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                    };
                    var producer = Task.Run(() =>
                    {
                        using var surface = SkiaRenderSurface.CreateOwned(reference.Frame.Viewport.Metrics);
                        lifetime.Render(surface);
                    });
                    try
                    {
                        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                        Assert.Null(Create());
                        Assert.False(producer.IsCompleted);
                    }
                    finally
                    {
                        release.Set();
                        await producer.WaitAsync(TimeSpan.FromSeconds(5));
                        MultiSourceMapFrame.RenderStageObserverForTesting = previousObserver;
                    }
                }
                using var queued = Create(tracing: true);
                Assert.NotNull(queued);
                Assert.Equal(Math.Pow(2, 0.25) * reference.Frame.Viewport.Metrics.LogicalSize.Width,
                    queued.ImageTransformForTesting!.Value.Destination.Width, 8);
                using (var feature = new InjectedSkiaFeature(80, 80, 1))
                {
                    queued.RenderForTesting(feature);
                    using var pixels = feature.Snapshot();
                    Assert.True(ContainsColor(pixels, IsRed));
                    using var untraced = Create(); Assert.NotNull(untraced);
                    using var offFeature = new InjectedSkiaFeature(80, 80, 1);
                    untraced.RenderForTesting(offFeature);
                    using var offPixels = offFeature.Snapshot();
                    Assert.Equal(pixels.Pixels, offPixels.Pixels);
                }
                Assert.Single(traceRecords, item => item.Stage == FrameTraceStage.Draw && item.Reason == FrameTraceReason.Drawn);
                Assert.DoesNotContain(traceRecords, item => item.Stage == FrameTraceStage.Skip);

                // Draw owns the token first: revocation on another thread must
                // finish after that draw, not cut through its pixels.
                using (var racing = Create())
                using (var feature = new InjectedSkiaFeature(80, 80, 1))
                using (var entered = new ManualResetEventSlim())
                using (var release = new ManualResetEventSlim())
                using (var revokeEntered = new ManualResetEventSlim())
                {
                    Assert.NotNull(racing);
                    feature.BeforeCanvas = () =>
                    {
                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                    };
                    var draw = Task.Run(() => racing.RenderForTesting(feature));
                    Task? revoke = null;
                    try
                    {
                        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                        revoke = Task.Run(() => { revokeEntered.Set(); adapter.RevokeRetainedImageDisplay(); });
                        Assert.True(revokeEntered.Wait(TimeSpan.FromSeconds(5)));
                        Assert.False(revoke.Wait(TimeSpan.FromMilliseconds(100)));
                    }
                    finally { release.Set(); }
                    await draw.WaitAsync(TimeSpan.FromSeconds(5));
                    if (revoke is not null) await revoke.WaitAsync(TimeSpan.FromSeconds(5));
                    using var pixels = feature.Snapshot();
                    Assert.True(ContainsColor(pixels, IsRed));
                }

                // New input revokes already queued work before its next draw.
                var previewTarget = Assert.IsType<ReadyPreviewDisplay>(PreviewDisplay());
                var previewTrace = new FrameTraceContext(1, 1, FrameTraceKind.Preview, initial.Revision, 0, 0, 0, 1, true);
                using var queuedPreview = new PanPreviewDrawOperation(preview, default, new Size(80, 80), display: previewTarget);
                using var queuedTracedPreview = new PanPreviewDrawOperation(preview, default, new Size(80, 80),
                    previewTrace, _ => { }, previewTarget);
                SKBitmap DrawPreview(PanPreviewDrawOperation operation)
                {
                    using var target = new RenderTargetBitmap(new PixelSize(80, 80));
                    using (var context = target.CreateDrawingContext()) context.Custom(operation);
                    using var stream = new MemoryStream();
                    target.Save(stream, PngBitmapEncoderOptions.Default); stream.Position = 0;
                    return SKBitmap.Decode(stream)!;
                }
                using (var pixels = DrawPreview(queuedPreview)) Assert.Contains(pixels.Pixels, IsRed);
                using (var pixels = DrawPreview(queuedTracedPreview)) Assert.Contains(pixels.Pixels, IsRed);
                adapter.RequestCamera(new MapCamera(new LngLat(0, 0), 1.5));
                Assert.Null(PreviewDisplay());
                using (var pixels = DrawPreview(queuedPreview)) Assert.All(pixels.Pixels, p => Assert.Equal(0, p.Alpha));
                using (var pixels = DrawPreview(queuedTracedPreview)) Assert.All(pixels.Pixels, p => Assert.Equal(0, p.Alpha));
                var second = model.Snapshot;
                var result2 = deferred.Results.Last();
                using (var feature = new InjectedSkiaFeature(80, 80, 1))
                {
                    queued.RenderForTesting(feature);
                    using var pixels = feature.Snapshot();
                    Assert.All(pixels.Pixels, color => Assert.True(IsSentinel(color)));
                }
                Assert.Single(traceRecords, item => item.Stage == FrameTraceStage.Draw);
                Assert.Single(traceRecords, item => item.Stage == FrameTraceStage.Skip && item.Reason == FrameTraceReason.Stale);
                await adapter.ApplyAsync(first, CancellationToken.None);
                adapter.DeliverInputOriginResultForTesting(result2);
                Assert.Null(Create());
                await adapter.ApplyAsync(second, CancellationToken.None);
                using var latest = Create(); Assert.NotNull(latest);
                adapter.DeliverInputOriginCallbackFailureForTesting(result1.InputSequence);
                using var afterOldFailure = Create(); Assert.NotNull(afterOldFailure);

                // NoOp has no target tuple: suppress, ignore late Changed, then recover on input3.
                adapter.RequestCamera(second.Camera);
                var noop = deferred.Results.Last();
                Assert.Equal(HostingInputOriginOutcome.NoOp, noop.Outcome);
                adapter.DeliverInputOriginResultForTesting(noop);
                adapter.DeliverInputOriginResultForTesting(result2);
                Assert.Null(Create());
                adapter.RequestCamera(new MapCamera(new LngLat(0, 0), 1.75));
                var third = model.Snapshot;
                adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                await adapter.ApplyAsync(third, CancellationToken.None);
                using var recovered = Create(); Assert.NotNull(recovered);

                foreach (var terminal in new[] { "conflict", "superseded", "failure", "apply-failure" })
                {
                    var currentResult = deferred.Results.Last();
                    using var beforeFailure = Create(); Assert.NotNull(beforeFailure);
                    if (terminal == "conflict")
                        adapter.DeliverInputOriginResultForTesting(currentResult with { Revision = currentResult.Revision + 1 });
                    else if (terminal == "superseded")
                        adapter.DeliverInputOriginResultForTesting(currentResult with { Outcome = HostingInputOriginOutcome.Superseded });
                    else if (terminal == "apply-failure")
                    {
                        var failedSnapshot = model.Snapshot;
                        var fault = new InvalidOperationException("A1 current Apply failure");
                        adapter.BeforeApplyOnUiForTesting = snapshot =>
                        {
                            Assert.Same(failedSnapshot, snapshot);
                            throw fault;
                        };
                        try
                        {
                            var observed = await Assert.ThrowsAsync<InvalidOperationException>(
                                () => adapter.ApplyAsync(failedSnapshot, CancellationToken.None).AsTask());
                            Assert.Same(fault, observed);
                        }
                        finally { adapter.BeforeApplyOnUiForTesting = null; }
                    }
                    else adapter.DeliverInputOriginCallbackFailureForTesting(currentResult.InputSequence);
                    adapter.DeliverInputOriginResultForTesting(currentResult);
                    Assert.Null(Create());
                    using (var failedFeature = new InjectedSkiaFeature(80, 80, 1))
                    {
                        beforeFailure.RenderForTesting(failedFeature);
                        using var pixels = failedFeature.Snapshot();
                        Assert.All(pixels.Pixels, color => Assert.True(IsSentinel(color)));
                    }
                    adapter.RequestCamera(new MapCamera(new LngLat(0, 0), model.Snapshot.Camera.Zoom == 1.75 ? 1.5 : 1.75));
                    adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                    await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                    using var next = Create(); Assert.NotNull(next);
                }

                // An external update has no input origin and must not borrow the old result.
                model.SetCamera(new MapCamera(new LngLat(0.01, 0), 1.75));
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                Assert.Null(Create());

                // Terminal rejection wins over a delayed Changed for that same input.
                adapter.RequestCamera(new MapCamera(new LngLat(0, 0), 1.5));
                var rejectedTarget = model.Snapshot;
                var delayed = deferred.Results.Last();
                adapter.DeliverInputOriginResultForTesting(new HostingInputOriginResult(
                    delayed.InputSequence, HostingInputOriginOutcome.Rejected, 0, default, default));
                adapter.DeliverInputOriginResultForTesting(delayed);
                await adapter.ApplyAsync(rejectedTarget, CancellationToken.None);
                Assert.Null(Create());

                adapter.RequestCamera(new MapCamera(new LngLat(0, 0), 1.25));
                var finalTarget = model.Snapshot;
                var finalResult = deferred.Results.Last();
                adapter.DeliverInputOriginResultForTesting(finalResult);
                var duringApply = false;
                void CheckDuringApply(object? sender, AvaloniaPropertyChangedEventArgs args)
                {
                    if (args.Property != MapControl.ZoomProperty) return;
                    duringApply = true;
                    Assert.Null(Create());
                }
                control.PropertyChanged += CheckDuringApply;
                await adapter.ApplyAsync(finalTarget, CancellationToken.None);
                control.PropertyChanged -= CheckDuringApply;
                Assert.True(duringApply);
                using var beforeDetach = Create(); Assert.NotNull(beforeDetach);
                adapter.SetAttached(false);
                adapter.DeliverInputOriginResultForTesting(finalResult);
                using (var feature = new InjectedSkiaFeature(80, 80, 1))
                {
                    beforeDetach.RenderForTesting(feature);
                    using var pixels = feature.Snapshot();
                    Assert.All(pixels.Pixels, color => Assert.True(IsSentinel(color)));
                }
                adapter.SetAttached(true);
                Assert.Null(Create());

                adapter.RequestCamera(new MapCamera(new LngLat(0, 0), 1.5));
                adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                var interrupted = model.Snapshot;
                var reentered = false;
                void InputDuringApply(object? sender, AvaloniaPropertyChangedEventArgs args)
                {
                    if (args.Property != MapControl.ZoomProperty || reentered) return;
                    reentered = true;
                    adapter.RequestCamera(new MapCamera(new LngLat(0, 0), 1.75));
                    adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                    Assert.Null(Create());
                }
                control.PropertyChanged += InputDuringApply;
                try { await adapter.ApplyAsync(interrupted, CancellationToken.None); }
                finally { control.PropertyChanged -= InputDuringApply; }
                Assert.True(reentered);
                Assert.Null(Create()); // The old Apply tail must not publish its target.
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                using var beforeStop = Create(); Assert.NotNull(beforeStop);

                adapter.RequestCamera(new MapCamera(new LngLat(0, 0), 1.25));
                adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                var stoppedInApply = false;
                void StopDuringApply(object? sender, AvaloniaPropertyChangedEventArgs args)
                {
                    if (args.Property != MapControl.ZoomProperty || stoppedInApply) return;
                    stoppedInApply = true;
                    adapter.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
                }
                control.PropertyChanged += StopDuringApply;
                try { await adapter.ApplyAsync(model.Snapshot, CancellationToken.None); }
                finally { control.PropertyChanged -= StopDuringApply; }
                Assert.True(stoppedInApply);
                adapter.DeliverInputOriginResultForTesting(deferred.Results.Last());
                Assert.Null(Create());
                using (var feature = new InjectedSkiaFeature(80, 80, 1))
                {
                    beforeStop.RenderForTesting(feature);
                    using var pixels = feature.Snapshot();
                    Assert.All(pixels.Pixels, color => Assert.True(IsSentinel(color)));
                }
                if (!r0)
                {
                    Assert.Null(control.R0CorrelationCollectorForTesting);
                    Assert.Equal(0, adapter.PendingR0InputCountForTesting);
                }
                // Every connected operation owns a distinct presentation ref.
                // Retiring the source owner cannot dispose pixels until the
                // final queued operation gives its ref back.
                owner.Dispose(); reference.Dispose();
                queued.Dispose(); latest.Dispose(); afterOldFailure.Dispose();
                recovered.Dispose(); beforeDetach.Dispose();
                Assert.False(lifetime.IsFrameDisposedForTesting);
                Assert.Equal(1, lifetime.ReferenceCountForTesting);
                beforeStop.Dispose(); beforeStop.Dispose();
                Assert.True(lifetime.IsFrameDisposedForTesting);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
            }
            finally { await control.DisposeAsync(); }
        });
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(-0.5, 1.75)]
    [InlineData(0, 1.75)]
    [InlineData(0.25, 1)]
    [InlineData(1, 1.75)]
    public void A1_RetainedTransformPreservesWorldAnchorsWithBufferPaddingAndDpi(double zoomDelta, double dpi)
    {
        var source = new ViewportSnapshot(
            new CameraState(new WorldXY(1000, 2000), 12, 0, new Insets(40, 20, 10, 0)),
            new ViewportMetrics(new SizeD(240, 180), dpi));
        var target = new ViewportSnapshot(
            new CameraState(new WorldXY(1100, 1900), 12 + zoomDelta, 0, new Insets(10, 0, 0, 20)),
            new ViewportMetrics(new SizeD(120, 90), dpi));
        Assert.True(RetainedImageTransform.TryCreate(source, target, out var transform));
        var scale = Math.Pow(2, zoomDelta);
        Assert.Equal(240 * scale, transform.Destination.Width, 9);
        Assert.Equal(180 * scale, transform.Destination.Height, 9);
        foreach (var world in new[] { new WorldXY(1000, 2000), new WorldXY(500, 2300), new WorldXY(1800, 1400) })
        {
            var captured = new ScreenProjector(source).Project(new RenderInputPoint.World(world));
            var expected = new ScreenProjector(target).Project(new RenderInputPoint.World(world));
            Assert.Equal(expected.X, transform.Destination.X + captured.X * scale, 8);
            Assert.Equal(expected.Y, transform.Destination.Y + captured.Y * scale, 8);
        }
        Assert.True(transform.Intersects(new Size(120, 90)));
    }

    [Fact]
    public void A1_RetainedTransformUsesNearestWorldCopyAndRejectsUnsupportedTransforms()
    {
        var metrics = new ViewportMetrics(new SizeD(120, 90), 1);
        var source = new ViewportSnapshot(new CameraState(WebMercator.Project(new LngLat(179.9, 0)), 2, 0, Insets.Zero), metrics);
        var target = new ViewportSnapshot(new CameraState(WebMercator.Project(new LngLat(-179.9, 0)), 2, 0, Insets.Zero), metrics);
        Assert.True(RetainedImageTransform.TryCreate(source, target, out var wrapped));
        Assert.InRange(wrapped.Destination.X, -2, 0);
        Assert.Equal(0, wrapped.Destination.Y, 9);
        Assert.True(wrapped.Intersects(new Size(120, 90)));
        Assert.False(RetainedImageTransform.TryCreate(source,
            new ViewportSnapshot(new CameraState(target.Camera.CenterWorld, 3.01, 0, Insets.Zero), metrics), out _));
        Assert.False(RetainedImageTransform.TryCreate(source,
            new ViewportSnapshot(new CameraState(target.Camera.CenterWorld, 0.99, 0, Insets.Zero), metrics), out _));
        Assert.False(RetainedImageTransform.TryCreate(source,
            new ViewportSnapshot(new CameraState(target.Camera.CenterWorld, 2, 15, Insets.Zero), metrics), out _));
        Assert.False(RetainedImageTransform.TryCreate(source, target.WithMetrics(
            new ViewportMetrics(new SizeD(120, 90), 1.75)), out _));
        foreach (var zoom in new[] { 0.99, 3.01 })
            Assert.True(RetainedImageTransform.TryCreate(source,
                new ViewportSnapshot(new CameraState(target.Camera.CenterWorld, zoom, 0, Insets.Zero), metrics),
                out _, allowExtendedZoom: true));
        Assert.False(RetainedImageTransform.TryCreate(source,
            new ViewportSnapshot(new CameraState(target.Camera.CenterWorld, 2, 15, Insets.Zero), metrics),
            out _, allowExtendedZoom: true));
        Assert.False(RetainedImageTransform.TryCreate(source, target.WithMetrics(
            new ViewportMetrics(new SizeD(120, 90), 1.75)), out _, allowExtendedZoom: true));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanBuffer_BackgroundGenerationRetainsVisibleOldImageWhenReverseDragLeavesResultOffscreen()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var prior = MultiSourceMapFrame.RenderStageObserverForTesting;
            Task? worker = null;
            var uiThread = Environment.CurrentManagedThreadId;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 320, 1));
                model.SetContent(CreatePixelContent("background-reverse", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(170, 160));
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                var oldImage = control.PanPreviewImageForTesting!;
                var accepted = control.AdapterFrameIdentityForTesting;
                var camera = model.Snapshot.Camera;
                MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
                {
                    if (stage != "BeginFrame" || Environment.CurrentManagedThreadId == uiThread) return;
                    entered.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                };
                var margin = (oldImage.Viewport.Metrics.LogicalSize.Width - 320) / 2;
                var refreshDistance = margin / 2 + 10;
                window.MouseMove(new Point(160 + refreshDistance, 160));
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return entered.Task.IsCompleted;
                });
                worker = control.PanBufferGenerationTaskForTesting;
                var lifetime = control.PanBufferLifetimeForTesting!;
                var candidateViewport = lifetime.Frame.Viewport;
                Assert.NotEqual(oldImage.Viewport.Camera.CenterWorld, candidateViewport.Camera.CenterWorld);
                // Reverse past the candidate, but not past the last visible
                // edge of A. The world is > 2048px here, so no world-wrap turn.
                window.MouseMove(new Point(160 - (320 + margin - refreshDistance / 2), 160));
                var visual = control.PanPreviewVisualCenterForTesting!.Value;
                var desired = WebMercator.Project(visual);
                Rect ExpectedRect(ViewportSnapshot source)
                {
                    var pixelsPerMeter = WebMercator.BaseTileSizeLogicalPx * Math.Pow(2, source.Camera.Zoom)
                        / (2 * WebMercator.WorldExtentMeters);
                    var width = source.Metrics.LogicalSize.Width;
                    var height = source.Metrics.LogicalSize.Height;
                    return new Rect((source.Camera.CenterWorld.X - desired.X) * pixelsPerMeter - (width - 320) / 2,
                        -(height - 320) / 2, width, height);
                }
                var oldRect = ExpectedRect(oldImage.Viewport);
                var resultRect = ExpectedRect(candidateViewport);
                Assert.True(oldRect.Right > 0 && oldRect.Left < 320);
                Assert.True(resultRect.Right <= 0, $"old={oldRect}; result={resultRect}");
                Assert.True(control.PanPreviewIntersectsForTesting);
                var x = (int)(oldRect.Right / 2);
                int redRow;
                using (var frame = window.CaptureRenderedFrame())
                using (var pixels = Decode(frame)) redRow = RedRowCenterAtX(pixels, x);
                Assert.False(worker!.IsCompleted);
                release.TrySetResult();
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Same(oldImage, control.PanPreviewImageForTesting);
                Assert.Equal(visual, control.PanPreviewVisualCenterForTesting);
                Assert.True(oldImage.HasImage);
                using (var frame = window.CaptureRenderedFrame())
                using (var pixels = Decode(frame)) Assert.True(IsRed(pixels.GetPixel(x, redRow)));
                Assert.Equal(accepted, control.AdapterFrameIdentityForTesting);
                Assert.Equal(camera, model.Snapshot.Camera);
                Assert.Equal(0, lifetime.ReferenceCountForTesting);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
            }
            finally
            {
                worker ??= control.PanBufferGenerationTaskForTesting;
                release.TrySetResult();
                try { if (worker is not null) await worker.WaitAsync(TimeSpan.FromSeconds(5)); }
                finally
                {
                    MultiSourceMapFrame.RenderStageObserverForTesting = prior;
                    window.Close();
                    if (model is not null) await model.DisposeAsync();
                    await control.DisposeAsync();
                }
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("release")]
    [InlineData("new-generation")]
    [InlineData("detach")]
    [InlineData("dispose")]
    [InlineData("failure")]
    public async Task PanBuffer_BackgroundGenerationRejectsInvalidatedResultsAndKeepsOwnership(string action)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            // A multi-source frame uses direct rendering without holding the retained cache gate.
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var prior = MultiSourceMapFrame.RenderStageObserverForTesting;
            Task? worker = null;
            using var finalRelease = new ManualResetEventSlim();
            var finalEntered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finalFrames = new ConcurrentQueue<(long Generation, long Submission, long Sequence)>();
            Task? finalWorker = null;
            var priorSingle = control.BeforeSingleGenerationForTesting;
            var priorSeparated = control.BeforeSeparatedGenerationForTesting;
            var uiThread = Environment.CurrentManagedThreadId;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0), new MapViewport(320, 320, 1));
                model.SetContent(CreateTwoSourcePixelContent().Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 170));
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                var oldImage = control.PanPreviewImageForTesting!;
                MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
                {
                    if (stage != "BeginFrame" || Environment.CurrentManagedThreadId == uiThread) return;
                    entered.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                    if (action == "failure") throw new InvalidOperationException("injected pan buffer render failure");
                };
                // Cross the buffer refresh threshold horizontally, keeping the
                // horizontal red line visible for the failure-path pixel check.
                var refreshDistance = (oldImage.Viewport.Metrics.LogicalSize.Width - 320) / 4 + 10;
                var refreshPoint = new Point(160 + refreshDistance, 170);
                window.MouseMove(refreshPoint);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return entered.Task.IsCompleted;
                });
                worker = control.PanBufferGenerationTaskForTesting;
                Assert.NotNull(worker);
                var lifetime = control.PanBufferLifetimeForTesting!;
                var oldGeneration = adapter.PanBufferGenerationForTesting;
                Assert.NotNull(oldGeneration);
                long? newerGeneration = null;
                switch (action)
                {
                    case "release":
                        window.MouseUp(refreshPoint, MouseButton.Left);
                        // The old pan worker still owns the sole raster slot.
                        // Settle the final request before installing a hook: no
                        // callback ever guesses that the first job is the final one.
                        await Eventually(() => adapter.GetAcquisitionRequest() is { } request
                            && request.Generation != oldGeneration
                            && request.Snapshot.Camera == model.Snapshot.Camera);
                        var finalRequest = adapter.GetAcquisitionRequest()!.Value;
                        void HoldFinal(AcceptedFrameLifetime value)
                        {
                            var frame = value.Frame;
                            if (frame.Generation != finalRequest.Generation
                                || frame.SubmissionRevision != finalRequest.Submission
                                || frame.Viewport.Camera.CenterWorld != WebMercator.Project(finalRequest.Snapshot.Camera.Center)
                                || frame.Viewport.Camera.Zoom != finalRequest.Snapshot.Camera.Zoom) return;
                            Assert.NotEqual(uiThread, Environment.CurrentManagedThreadId);
                            // All matching candidates are held, not just the first.
                            finalFrames.Enqueue((frame.Generation, frame.SubmissionRevision, frame.InvalidationSequence));
                            finalEntered.TrySetResult(value);
                            if (!finalRelease.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("final raster not released");
                        }
                        control.BeforeSingleGenerationForTesting = HoldFinal;
                        control.BeforeSeparatedGenerationForTesting = HoldFinal;
                        break;
                    case "new-generation":
                        model.SetCamera(new MapCamera(new LngLat(0, 0), 1));
                        await Eventually(() => adapter.SnapshotForTesting?.Camera.Zoom == 1);
                        Assert.True(adapter.RequestPanBuffer(new LngLat(1, 0)));
                        newerGeneration = adapter.PanBufferGenerationForTesting;
                        Assert.NotNull(newerGeneration);
                        Assert.NotEqual(oldGeneration, newerGeneration);
                        break;
                    case "detach": window.Content = null; break;
                    case "dispose": await control.DisposeAsync(); break;
                }
                Assert.False(worker!.IsCompleted);
                // Even an invalidated worker retains the sole slot until its
                // completion, rather than letting more camera jobs queue up.
                Assert.Same(worker, control.PanBufferGenerationTaskForTesting);
                var previewBeforeCompletion = control.PanPreviewImageForTesting;
                var acceptedBeforeCompletion = control.AdapterFrameIdentityForTesting;
                var cameraBeforeCompletion = model.Snapshot.Camera;
                release.TrySetResult();
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => !control.PanBufferGenerationPendingForTesting);
                if (action == "release")
                {
                    await Eventually(() =>
                    {
                        using var heldFrame = window.CaptureRenderedFrame();
                        return finalEntered.Task.IsCompleted;
                    });
                    finalWorker = control.SeparatedFrameTaskForTesting;
                    Assert.NotNull(finalWorker);
                    Assert.False(finalWorker.IsCompleted);
                    // A real UI render completes while raster generation is held.
                    using var heldFrame = window.CaptureRenderedFrame();
                    Assert.False(finalRelease.IsSet);
                }
                Assert.Same(previewBeforeCompletion, control.PanPreviewImageForTesting);
                Assert.Equal(acceptedBeforeCompletion, control.AdapterFrameIdentityForTesting);
                Assert.Equal(cameraBeforeCompletion, model.Snapshot.Camera);
                Assert.Equal(0, lifetime.ReferenceCountForTesting);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
                if (action == "release")
                {
                    finalRelease.Set();
                    await finalWorker!.WaitAsync(TimeSpan.FromSeconds(5));
                    await Eventually(() =>
                    {
                        using var finalFrame = window.CaptureRenderedFrame();
                        return control.PanPreviewImageForTesting is null
                            && control.AdapterFrameIdentityForTesting is { IsComplete: true } identity
                            && finalFrames.Contains((identity.SessionGeneration, identity.SubmissionRevision, identity.InvalidationSequence));
                    });
                    Assert.Equal(cameraBeforeCompletion, control.AdapterAcceptedSnapshotForTesting!.Camera);
                    Assert.Null(adapter.FaultForTesting);
                }
                if (newerGeneration is not null)
                    Assert.Equal(newerGeneration, adapter.PanBufferGenerationForTesting);
                if (action == "failure")
                {
                    Assert.Same(oldImage, control.PanPreviewImageForTesting);
                    Assert.True(oldImage.HasImage);
                    Assert.NotNull(adapter.FaultForTesting);
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    Assert.InRange(RedRowCenterAtX(pixels, 160), 169, 171);
                }
            }
            finally
            {
                release.TrySetResult();
                finalRelease.Set();
                try
                {
                    if (worker is not null) await worker.WaitAsync(TimeSpan.FromSeconds(5));
                    finalWorker ??= action == "release" ? control.SeparatedFrameTaskForTesting : null;
                    if (finalWorker is not null) await finalWorker.WaitAsync(TimeSpan.FromSeconds(5));
                }
                finally
                {
                    control.BeforeSingleGenerationForTesting = priorSingle;
                    control.BeforeSeparatedGenerationForTesting = priorSeparated;
                    MultiSourceMapFrame.RenderStageObserverForTesting = prior;
                    window.Close();
                    if (model is not null) await model.DisposeAsync();
                    await control.DisposeAsync();
                }
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanBuffer_BackgroundGenerationKeepsGrabbedGeometryUnderPointerAcrossHandoff()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var prior = MultiSourceMapFrame.RenderStageObserverForTesting;
            Task? worker = null;
            var uiThread = Environment.CurrentManagedThreadId;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0), new MapViewport(320, 320, 1));
                model.SetContent(CreatePixelContent("background-pan", "#ff0000", "credit").Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                await SettleSeparatedInitialFrame(window, control, adapter);
                var identity = control.AdapterFrameIdentityForTesting;
                Assert.Equal(identity!.Value.InvalidationSequence, adapter.SessionForTesting.InvalidationSequence);
                var snapshot = control.AdapterAcceptedSnapshotForTesting;
                var camera = model.Snapshot.Camera;
                var attribution = control.CurrentAttribution;
                int originalRow;
                int originalTop;
                using (var frame = window.CaptureRenderedFrame())
                using (var pixels = Decode(frame))
                {
                    originalRow = RedRowCenterAtX(pixels, 160);
                    originalTop = Enumerable.Range(0, pixels.Height).First(y => IsRed(pixels.GetPixel(160, y)));
                }

                // The first small move captures the existing accepted raster
                // without requesting a recentered buffer yet.
                Assert.Equal(identity!.Value.InvalidationSequence, adapter.SessionForTesting.InvalidationSequence);
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 170));
                using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
                var oldImage = control.PanPreviewImageForTesting;
                var oldViewport = control.PanPreviewViewportForTesting;
                MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
                {
                    if (stage != "BeginFrame" || Environment.CurrentManagedThreadId == uiThread) return;
                    entered.TrySetResult(Environment.CurrentManagedThreadId);
                    release.Task.GetAwaiter().GetResult();
                };
                var refreshDistance = (oldViewport!.Metrics.LogicalSize.Width - 320) / 4 + 10;
                window.MouseMove(new Point(160 + refreshDistance, 210));
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return entered.Task.IsCompleted;
                });
                Assert.NotEqual(uiThread, await entered.Task);
                worker = control.PanBufferGenerationTaskForTesting;
                Assert.NotNull(worker);
                var lifetime = control.PanBufferLifetimeForTesting!;
                foreach (var y in new[] { 260, 280 })
                {
                    window.MouseMove(new Point(160 + refreshDistance, y));
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    Assert.InRange(RedRowCenterAtX(pixels, 160) - originalRow, y - 161, y - 159);
                    // Check both sides of the independently translated line
                    // boundary, not only that some red remains visible.
                    Assert.False(IsRed(pixels.GetPixel(160, originalTop + y - 161)));
                    Assert.True(IsRed(pixels.GetPixel(160, originalTop + y - 160)));
                    Assert.Same(oldImage, control.PanPreviewImageForTesting);
                    Assert.False(worker!.IsCompleted);
                    Assert.False(release.Task.IsCompleted);
                    Assert.False(lifetime.IsFrameDisposedForTesting);
                }
                release.TrySetResult();
                await worker!.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => !control.PanBufferGenerationPendingForTesting);
                Assert.NotSame(oldImage, control.PanPreviewImageForTesting);
                Assert.NotEqual(oldViewport, control.PanPreviewViewportForTesting);
                using (var frame = window.CaptureRenderedFrame())
                using (var pixels = Decode(frame))
                    Assert.InRange(RedRowCenterAtX(pixels, 160) - originalRow, 119, 121);
                Assert.Equal(camera, model.Snapshot.Camera);
                Assert.Equal(identity, control.AdapterFrameIdentityForTesting);
                Assert.Same(snapshot, control.AdapterAcceptedSnapshotForTesting);
                Assert.Same(attribution, control.CurrentAttribution);
                Assert.Equal(0, lifetime.ReferenceCountForTesting);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
            }
            finally
            {
                release.TrySetResult();
                try { if (worker is not null) await worker.WaitAsync(TimeSpan.FromSeconds(5)); }
                finally
                {
                    MultiSourceMapFrame.RenderStageObserverForTesting = prior;
                    window.Close();
                    if (model is not null) await model.DisposeAsync();
                    await control.DisposeAsync();
                }
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task BufferedGeneration_WhileBlockedOnWorker_RetainedPreviewStillDraws()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            FrameDrawOperation? presentation = null;
            AcceptedFrameReference? workerReference = null;
            PanPreviewImage? oldImage = null;
            Task<bool>? generation = null;
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var previousObserver = MultiSourceMapFrame.RenderStageObserverForTesting;
            try
            {
                var sink = new CapturingCustomSink();
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0), new MapViewport(64, 64, 1));
                model.SetContent(CreatePixelContent("blocked-worker-raster", "#ff0000", "worker-credit").Content);
                control.DirectAdapterFramesForTesting = true;
                control.CustomSinkForTesting = sink.Accept;
                await model.StartAsync();
                await Eventually(() => sink.AcceptCount > 0 && control.AdapterFrameLifetimeForTesting is not null);
                control.CustomSinkForTesting = null;
                presentation = sink.TakeSingle();
                Assert.False(presentation.ExecutionStartedForTesting);
                var lifetime = Assert.IsType<AcceptedFrameLifetime>(presentation.AcceptedFrameLifetimeForTesting);
                workerReference = lifetime.TryAcquirePresentationReference();
                Assert.NotNull(workerReference);
                var viewport = workerReference.Frame.Viewport;
                // The worker reference keeps drawing data alive after the UI owner retires.
                await model.StopAsync();
                presentation.Dispose();
                await Eventually(() => lifetime.IsRetiredForTesting && lifetime.ReferenceCountForTesting == 1);
                Assert.Equal(1, lifetime.ReferenceCountForTesting);
                Assert.False(lifetime.IsFrameDisposedForTesting);
                using (var raster = SKSurface.Create(new SKImageInfo(64, 64)))
                {
                    raster.Canvas.Clear(SKColors.Blue);
                    // The retained test raster is 64px, independently of the worker's buffered viewport.
                    oldImage = PanPreviewImage.CreateForTesting(raster.Snapshot(), viewport.WithMetrics(
                        new ViewportMetrics(new SizeD(64, 64), 1)));
                }
                var preview = new RetainedPreviewWhileBuildingControl(oldImage);
                window.Content = preview;
                using (var first = window.CaptureRenderedFrame())
                using (var pixels = Decode(first))
                    Assert.Equal(SKColors.Blue, pixels.GetPixel(32, 32));

                var uiThread = Environment.CurrentManagedThreadId;
                MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
                {
                    if (stage != "BeginFrame") return;
                    entered.TrySetResult(Environment.CurrentManagedThreadId);
                    release.Task.GetAwaiter().GetResult();
                };
                var heldReference = workerReference;
                generation = Task.Run(() =>
                {
                    using (heldReference)
                    {
                        using var pixels = SKBitmap.FromImage(heldReference.GetBufferedImage());
                        return ContainsColor(pixels, IsRed);
                    }
                });
                Assert.NotEqual(uiThread, await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.False(generation.IsCompleted);
                // Draw the actual PanPreviewDrawOperation three times on the UI thread without releasing the barrier.
                foreach (var offset in new[] { 0, 8, 16 })
                {
                    preview.SetOffset(new Point(offset, 0));
                    using var rendered = window.CaptureRenderedFrame();
                    using var pixels = Decode(rendered);
                    Assert.Equal(SKColors.Blue, pixels.GetPixel(32, 32));
                    if (offset > 0) Assert.NotEqual(SKColors.Blue, pixels.GetPixel(offset - 1, 32));
                    Assert.Equal(SKColors.Blue, pixels.GetPixel(offset, 32));
                    Assert.False(generation.IsCompleted);
                    Assert.False(release.Task.IsCompleted);
                    Assert.False(lifetime.IsFrameDisposedForTesting);
                }
                release.TrySetResult();
                Assert.True(await generation.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(0, lifetime.ReferenceCountForTesting);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
                Assert.True(lifetime.IsFrameDisposedForTesting);
                Assert.True(oldImage.HasImage);
                // This test does not adopt the completed image or integrate it into the regular MapControl.
            }
            finally
            {
                release.TrySetResult();
                try { if (generation is not null) await generation.WaitAsync(TimeSpan.FromSeconds(5)); }
                finally
                {
                    MultiSourceMapFrame.RenderStageObserverForTesting = previousObserver;
                    workerReference?.Dispose();
                    presentation?.Dispose();
                    control.CustomSinkForTesting = null;
                    window.Close();
                    if (model is not null) await model.DisposeAsync();
                    await control.DisposeAsync();
                    oldImage?.Dispose();
                }
            }
        });
    }

    private sealed class RetainedPreviewWhileBuildingControl(PanPreviewImage image) : global::Avalonia.Controls.Control
    {
        private Point _offset;
        internal void SetOffset(Point offset) { _offset = offset; InvalidateVisual(); }
        public override void Render(DrawingContext context)
        {
            base.Render(context);
            context.Custom(new PanPreviewDrawOperation(image, _offset, new Size(64, 64)));
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task PanRelease_HoldsVisiblePreviewUntilReplacementOrNewInput(bool temporaryCandidate, bool zoomAfterRelease)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateContent("release-gap");
            setup.Sources[0].HoldAllTiles();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var camera = new MapCamera(new LngLat(0, 0), 3);
                model = new MapModel(adapter, camera, new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && control.Zoom == 3);
                using var surface = SKSurface.Create(new SKImageInfo(640, 640));
                surface.Canvas.Clear(SKColors.Red);
                var viewport = new ViewportSnapshot(
                    new CameraState(WebMercator.Project(camera.Center), 3, 0, Insets.Zero),
                    new ViewportMetrics(new SizeD(640, 640), 1));
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                control.SeedPanPreviewForTesting(surface.Snapshot(), viewport, camera.Center, camera.Center);
                window.MouseMove(new Point(180, 160));

                // Isolate release of a held raster or a current temporary
                // candidate. No font/collision pipeline is needed for this gap.
                const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                var field = typeof(MapControl).GetField("_panPreviewImage", fields)!;
                var original = (PanPreviewImage)field.GetValue(control)!;
                var eligibility = new PanPreviewDisplayEligibility();
                var held = original.RetainPixels(eligibility);
                field.SetValue(control, held);
                original.Dispose();
                typeof(MapControl).GetField("_panPreviewDisplayEligibility", fields)!.SetValue(control, eligibility);
                typeof(MapControl).GetField("_panPreviewHeldForBuffer", fields)!.SetValue(control, true);
                if (temporaryCandidate)
                {
                    var identity = adapter.GetFrameTraceRequestIdentity() with
                    {
                        BindingIds = setup.Content.Sources.Select(source => source.ResourceKey.BindingId).ToArray(),
                        ItemCount = 1
                    };
                    SeedTemporaryIdentity(control, adapter, identity);
                    typeof(MapControl).GetField("_panPreviewHeldForBuffer", fields)!.SetValue(control, false);
                }
                typeof(MapControl).GetField("_suppressRetainedFrameForPanPreview", fields)!.SetValue(control, 1);
                using (var frame = window.CaptureRenderedFrame())
                using (var pixels = Decode(frame))
                    Assert.True(IsRed(pixels.GetPixel(160, 160)));

                var beforeRelease = model.Snapshot.Revision;
                var priorSnapshot = adapter.SnapshotForPanRelease!;
                window.MouseUp(new Point(180, 160), MouseButton.Left);
                await Eventually(() => model.Snapshot.Revision > beforeRelease);
                Assert.True(control.PanPreviewActiveForTesting,
                    $"content={ReferenceEquals(priorSnapshot.Content, model.Snapshot.Content)}; overlays={ReferenceEquals(priorSnapshot.Overlays, model.Snapshot.Overlays)}; attribution={ReferenceEquals(priorSnapshot.Attribution, model.Snapshot.Attribution)}; viewport={priorSnapshot.Viewport == model.Snapshot.Viewport}");
                Assert.False(held.IsDisplayEligible);
                Assert.Null(control.PanPreviewCandidateIdentityForTesting);
                using (var frame = window.CaptureRenderedFrame())
                using (var pixels = Decode(frame))
                    Assert.True(IsRed(pixels.GetPixel(160, 160)));
                Assert.Null(control.AdapterFrameIdentityForTesting);
                if (zoomAfterRelease)
                {
                    adapter.RequestRelativeZoom(-1, new ScreenPoint(160, 160));
                    Assert.False(control.PanPreviewActiveForTesting);
                }
                else
                {
                    setup.Sources[0].ReleaseHeldTile();
                    await Eventually(() =>
                    {
                        using var frame = window.CaptureRenderedFrame();
                        return !control.PanPreviewActiveForTesting
                            && control.AdapterFrameIdentityForTesting?.IsComplete == true;
                    });
                    Assert.Equal(model.Snapshot.Camera, control.AdapterAcceptedSnapshotForTesting!.Camera);
                }
            }
            finally
            {
                setup.Sources[0].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    private static void SeedTemporaryIdentity(MapControl control, AvaloniaMapPresentationAdapter adapter,
        AdapterFrameIdentity identity)
    {
        ControlField("_temporaryPreviewBounds").SetValue(control, control.Bounds.Size);
        ControlField("_temporaryPreviewScale").SetValue(control, TopLevel.GetTopLevel(control)!.RenderScaling);
        ControlField("_panPreviewCandidateIdentity").SetValue(control,
            identity with { InvalidationSequence = adapter.SessionForTesting.InvalidationSequence });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanBufferRequest_HoldsVisiblePixelsWithoutAdoptingOldCandidate()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateContent("preview-gap");
            setup.Sources[0].HoldAllTiles();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var camera = new MapCamera(new LngLat(0, 0), 3);
                model = new MapModel(adapter, camera, new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && control.Zoom == 3);
                using var surface = SKSurface.Create(new SKImageInfo(640, 640));
                Assert.NotNull(surface);
                surface!.Canvas.Clear(SKColors.Transparent);
                using var paint = new SKPaint { Color = SKColors.Red };
                surface.Canvas.DrawRect(SKRect.Create(240, 0, 10, 640), paint);
                var viewport = new ViewportSnapshot(
                    new CameraState(WebMercator.Project(camera.Center), 3, 0, Insets.Zero),
                    new ViewportMetrics(new SizeD(640, 640), 1));
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                control.SeedPanPreviewForTesting(surface.Snapshot(), viewport, camera.Center, camera.Center);
                window.MouseMove(new Point(180, 160));
                using (var rendered = window.CaptureRenderedFrame())
                using (var pixels = Decode(rendered))
                    Assert.True(IsRed(pixels.GetPixel(105, 160)));

                // Reproduce only the request/retirement transition observed in
                // the input log. No labels, collision, tile IO or new image.
                var previewField = typeof(MapControl).GetField("_panPreviewImage",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                var seeded = (PanPreviewImage)previewField.GetValue(control)!;
                var oldEligibility = new PanPreviewDisplayEligibility();
                var oldPreview = seeded.RetainPixels(oldEligibility);
                previewField.SetValue(control, oldPreview);
                seeded.Dispose();
                typeof(MapControl).GetField("_panPreviewDisplayEligibility",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, oldEligibility);
                using var queuedOldDraw = new PanPreviewDrawOperation(oldPreview, new Point(20, 0), new Size(320, 320));
                var acceptedIdentity = control.AdapterFrameIdentityForTesting;
                var acceptedSnapshot = control.AdapterAcceptedSnapshotForTesting;
                var attribution = control.CurrentAttribution;
                var requestedCamera = model.Snapshot.Camera;
                var identity = adapter.GetFrameTraceRequestIdentity() with
                {
                    BindingIds = setup.Content.Sources.Select(source => source.ResourceKey.BindingId).ToArray(),
                    ItemCount = 1
                };
                Assert.True(adapter.IsFrameCurrentForPreview(identity, viewport.Camera));
                SeedTemporaryIdentity(control, adapter, identity);
                var generation = adapter.SessionGenerationForTesting;
                window.MouseMove(new Point(260, 160));
                Assert.True(adapter.SessionGenerationForTesting > generation);
                Assert.True(control.PanPreviewActiveForTesting);
                Assert.Null(control.PanPreviewCandidateIdentityForTesting);
                Assert.False(oldPreview.IsDisplayEligible);
                Assert.False(oldPreview.TryDrawIfEligible(() => throw new InvalidOperationException("Old queued draw ran.")));
                Assert.Same(oldPreview.Image, control.PanPreviewImageForTesting!.Image);
                queuedOldDraw.Dispose();
                Assert.True(control.PanPreviewImageForTesting.HasImage);
                Assert.Equal(1, (int)typeof(MapControl).GetField("_suppressRetainedFrameForPanPreview",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!);
                using (var rendered = window.CaptureRenderedFrame())
                using (var pixels = Decode(rendered))
                {
                    var redXs = Enumerable.Range(0, pixels.Width).Where(x => IsRed(pixels.GetPixel(x, 160))).ToArray();
                    Assert.True(IsRed(pixels.GetPixel(185, 160)),
                        $"redXs={string.Join(',', redXs)}, offset={control.PanPreviewOffsetForTesting}, active={control.PanPreviewActiveForTesting}, eligible={control.PanPreviewImageForTesting?.IsDisplayEligible}");
                    Assert.False(IsRed(pixels.GetPixel(105, 160)));
                }
                window.MouseMove(new Point(280, 160));
                using (var rendered = window.CaptureRenderedFrame())
                using (var pixels = Decode(rendered))
                    Assert.True(IsRed(pixels.GetPixel(205, 160)));
                Assert.Equal(acceptedIdentity, control.AdapterFrameIdentityForTesting);
                Assert.Same(acceptedSnapshot, control.AdapterAcceptedSnapshotForTesting);
                Assert.Same(attribution, control.CurrentAttribution);
                Assert.Equal(requestedCamera, model.Snapshot.Camera);
                // Ordinary zoom requests must still revoke the held raster.
                adapter.RequestRelativeZoom(-1, new ScreenPoint(160, 160));
                Assert.False(control.PanPreviewActiveForTesting);
                window.MouseUp(new Point(280, 160), MouseButton.Left);
            }
            finally
            {
                setup.Sources[0].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PanBufferRequest_PreservesAccumulatedDragCenter(bool temporaryPreview)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateContent("drag-center");
            // No tile contents, labels or collision work are needed: isolate
            // the state transition observed in the real application's input log.
            setup.Sources[0].HoldAllTiles();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var camera = new MapCamera(new LngLat(0, 0), 3);
                model = new MapModel(adapter, camera, new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && control.Zoom == 3);

                using var surface = SKSurface.Create(new SKImageInfo(640, 640));
                Assert.NotNull(surface);
                surface!.Canvas.Clear(SKColors.White);
                var viewport = new ViewportSnapshot(
                    new CameraState(WebMercator.Project(camera.Center), 3, 0, Insets.Zero),
                    new ViewportMetrics(new SizeD(640, 640), 1));
                var generation = adapter.SessionGenerationForTesting;
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                // Seed after MouseDown's headless render pump. Do not render
                // a synthetic candidate: only exercise the following input path.
                control.SeedPanPreviewForTesting(surface.Snapshot(), viewport, camera.Center, camera.Center);
                window.MouseMove(new Point(180, 160));
                var firstCenter = CenterAfterPointerMove(camera, new Point(160, 160), new Point(180, 160));
                Assert.NotNull(control.PanPreviewCenterForTesting);
                AssertCameraNear(firstCenter, 3, new MapCamera(control.PanPreviewCenterForTesting!.Value, 3));
                Assert.Equal(generation, adapter.SessionGenerationForTesting);

                if (temporaryPreview)
                {
                    // Mark the already-moving preview immediately before the
                    // request-triggering event, matching the real log's state.
                    typeof(MapControl).GetField("_panPreviewCandidateIdentity",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(control, adapter.GetFrameTraceRequestIdentity());
                }

                // Cross the real pan-buffer request threshold (80 logical pixels).
                window.MouseMove(new Point(260, 160));
                Assert.True(adapter.SessionGenerationForTesting > generation,
                    "The real additional-buffer request must have been submitted.");
                var expected = CenterAfterPointerMove(camera, new Point(160, 160), new Point(260, 160));
                MapCamera ReadInputCamera()
                {
                    var input = (ViewportSnapshot)typeof(MapControl).GetMethod("GetInputViewport",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, null)!;
                    return new MapCamera(WebMercator.Unproject(input.Camera.CenterWorld), input.Camera.Zoom);
                }
                // Observe the actual basis of the next input calculation, not
                // whether an obsolete image and its display state stay alive.
                AssertCameraNear(expected, 3, ReadInputCamera());
                if (temporaryPreview) Assert.False(control.PanPreviewActiveForTesting);

                window.MouseMove(new Point(280, 160));
                var finalCenter = CenterAfterPointerMove(camera, new Point(160, 160), new Point(280, 160));
                AssertCameraNear(finalCenter, 3, ReadInputCamera());
                window.MouseUp(new Point(280, 160), MouseButton.Left);
                await Eventually(() => Math.Abs(model.Snapshot.Camera.Center.Longitude - finalCenter.Longitude) < 1e-6);
                AssertCameraNear(finalCenter, 3, model.Snapshot.Camera);
            }
            finally
            {
                setup.Sources[0].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public void A1_D1_1KeepsPublicSurfaceAndAddsOnlyControlProjectReference()
    {
        var references = typeof(MapControl).Assembly.GetReferencedAssemblies();
        Assert.Single(references, item => item.Name == "Mosaica.Control");
        Assert.DoesNotContain(typeof(MapModel).Assembly.GetReferencedAssemblies(), item =>
            item.Name is "Avalonia" or "Avalonia.Base" or "SkiaSharp");
        Assert.Equal(
            typeof(IMapPresentationAdapter),
            typeof(MapControl).GetMethod(nameof(MapControl.CreatePresentationAdapter),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.ReturnType);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void A2_ModeExclusivityVacantRecreateAndCanonicalBoundsAreExact()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var control = new MapControl();
            Assert.Equal(MapPresentationMode.Unclaimed, control.PresentationModeForTesting);
            control.Center = new LngLat(10, 20);
            Assert.Equal(MapPresentationMode.Unclaimed, control.PresentationModeForTesting);

            var first = control.CreatePresentationAdapterForTesting();
            Assert.Equal(MapPresentationMode.AdapterLive, control.PresentationModeForTesting);
            Assert.Throws<InvalidOperationException>(() => control.CreatePresentationAdapterForTesting());
            Assert.Throws<InvalidOperationException>(() => control.Source = new Source("s"));

            first.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Assert.Equal(MapPresentationMode.AdapterVacant, control.PresentationModeForTesting);
            var tentative = new LngLat(11, 21);
            control.Center = tentative;
            var second = control.CreatePresentationAdapterForTesting();
            Assert.Equal(MapPresentationMode.AdapterLive, control.PresentationModeForTesting);
            second.DisposeAsync().AsTask().GetAwaiter().GetResult();
            control.DisposeAsync().AsTask().GetAwaiter().GetResult();

            // C1: non-default bounds no longer block adapter mode; the adapter
            // records the effective range for the model it will be bound to.
            var bounded = new MapControl { MinimumZoom = 1 };
            var boundedAdapter = bounded.CreatePresentationAdapterForTesting();
            Assert.Equal(MapZoomRange.Normalize(1, TileId.MaxZoomLevel),
                ((IMapZoomRangeInputAdapter)boundedAdapter).ZoomRangeInput.Requested);
            boundedAdapter.DisposeAsync().AsTask().GetAwaiter().GetResult();
            bounded.DisposeAsync().AsTask().GetAwaiter().GetResult();

            var legacy = new MapControl { Source = new Source("s") };
            Assert.Equal(MapPresentationMode.Legacy, legacy.PresentationModeForTesting);
            Assert.Throws<InvalidOperationException>(() => legacy.CreatePresentationAdapterForTesting());
            legacy.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_A4_ApplyMapsAtomicSnapshotToOneMultiSourceSessionAndCorrectsEqualRevision()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("a", "b");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(1, 2), 3.5),
                    new MapViewport(128, 96, 1.25));
                var older = model.Snapshot;
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision && adapter.IsInputEnabled);

                Assert.Equal(model.Snapshot.Revision, adapter.AcceptedRevision);
                Assert.Equal(2, adapter.BranchCount);
                Assert.Same(adapter.SessionForTesting, adapter.SessionForTesting);
                Assert.Equal(model.Snapshot.Camera.Center, control.Center);
                Assert.Equal(model.Snapshot.Camera.Zoom, control.Zoom);
                Assert.Equal(PanBufferViewport.Create(model.Snapshot).Metrics.LogicalSize,
                    adapter.SessionViewportForTesting.Metrics.LogicalSize);
                Assert.Equal(model.Snapshot.Viewport.DeviceScale, adapter.SessionViewportForTesting.Metrics.DeviceScale);
                Assert.True(adapter.IsInputEnabled);

                await adapter.ApplyAsync(older, CancellationToken.None);
                Assert.Equal(model.Snapshot.Revision, adapter.AcceptedRevision);

                var revision = model.Snapshot.Revision;
                control.Center = new LngLat(5, 6);
                await Eventually(() => control.Center == model.Snapshot.Camera.Center);
                Assert.Equal(revision, adapter.AcceptedRevision);

                model.SetContent(null);
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                Assert.True(adapter.IsStoppedForTesting);
                Assert.False(adapter.IsInputEnabled);
                Assert.Equal(0, setup.Sources.Sum(static source => source.DisposeCalls));
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_CameraZoomAndViewportOnlyUpdatesUseOneCorrelatedSubmission()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var observed = new ConcurrentQueue<R0InternalEvent>();
            var cameraRequestCount = 0;
            var viewportRequestCount = 0;
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 80, Content = control };
            window.Show();
            try
            {
                control.EnableR0Correlation(observed.Enqueue);
                var adapter = control.CreatePresentationAdapterForTesting();
                adapter.CameraRequested += (_, _) => Interlocked.Increment(ref cameraRequestCount);
                adapter.ViewportRequested += (_, _) => Interlocked.Increment(ref viewportRequestCount);
                var setup = CreateContentWithZoomVisibility();
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 4),
                    new MapViewport(100, 80, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision && adapter.IsInputEnabled);
                await Eventually(() => control.AdapterFrameIdentityForTesting?.SnapshotRevision == model.Snapshot.Revision
                    && control.AdapterFrameIdentityForTesting?.IsComplete == true
                    && adapter.SessionViewportForTesting == PanBufferViewport.Create(model.Snapshot));
                Assert.Equal(new[] { "low" }, model.Snapshot.VisibleSourceIds);
                Assert.Equal(PanBufferViewport.Create(model.Snapshot), adapter.SessionViewportForTesting);

                async Task<R0RequestKey?> AssertOneSubmissionAsync(Action input, bool cameraInput)
                {
                    var priorSequence = control.R0RequestSequenceForTesting;
                    var priorSubmissionRevision = adapter.SessionSubmissionRevisionForTesting;
                    var priorCameraRequestCount = Volatile.Read(ref cameraRequestCount);
                    var priorViewportRequestCount = Volatile.Read(ref viewportRequestCount);
                    input();
                    await Eventually(() =>
                        adapter.AcceptedRevision == model.Snapshot.Revision
                        && adapter.SessionSubmissionRevisionForTesting > priorSubmissionRevision);
                    await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });

                    var submissions = observed.Where(value =>
                        value.Kind == R0InternalEventKind.SessionSubmitted
                        && value.RequestKey.Sequence > priorSequence).ToArray();
                    Assert.True(
                        adapter.SessionSubmissionRevisionForTesting == priorSubmissionRevision + 1,
                        $"submission delta={adapter.SessionSubmissionRevisionForTesting - priorSubmissionRevision}; "
                        + $"camera requests={Volatile.Read(ref cameraRequestCount) - priorCameraRequestCount}; "
                        + $"viewport requests={Volatile.Read(ref viewportRequestCount) - priorViewportRequestCount}; "
                        + $"correlated submissions={submissions.Length}; "
                        + $"snapshot revision={model.Snapshot.Revision}; accepted={adapter.AcceptedRevision}");
                    Assert.Equal(PanBufferViewport.Create(model.Snapshot), adapter.SessionViewportForTesting);
                    if (cameraInput)
                    {
                        Assert.Equal(priorCameraRequestCount + 1, Volatile.Read(ref cameraRequestCount));
                        Assert.Equal(priorViewportRequestCount, Volatile.Read(ref viewportRequestCount));
                        var submission = Assert.Single(submissions);
                        Assert.Equal(priorSequence + 1, submission.RequestKey.Sequence);
                        Assert.Equal(model.Snapshot.Camera, submission.RequestKey.Camera);
                        Assert.Equal(model.Snapshot.Viewport, submission.RequestKey.Viewport);
                        return submission.RequestKey;
                    }

                    Assert.Equal(priorCameraRequestCount, Volatile.Read(ref cameraRequestCount));
                    Assert.Equal(priorViewportRequestCount + 1, Volatile.Read(ref viewportRequestCount));
                    Assert.Empty(submissions);
                    return null;
                }

                _ = await AssertOneSubmissionAsync(() => Assert.True(
                    adapter.RequestCamera(new MapCamera(new LngLat(0.2, 0.1), model.Snapshot.Camera.Zoom))), cameraInput: true);
                var beforeZoom = model.Snapshot;
                var zoomRequest = (await AssertOneSubmissionAsync(() => Assert.True(
                    adapter.RequestCamera(new MapCamera(model.Snapshot.Camera.Center, 6))), cameraInput: true))!.Value;
                var afterZoom = model.Snapshot;
                Assert.Equal(new[] { "low" }, beforeZoom.VisibleSourceIds);
                Assert.Equal(new[] { "high" }, afterZoom.VisibleSourceIds);
                Assert.NotSame(beforeZoom.Attribution, afterZoom.Attribution);
                Assert.Equal(afterZoom.Camera, zoomRequest.Camera);
                await Eventually(() => ReferenceEquals(afterZoom, control.AdapterAcceptedSnapshotForTesting)
                    && ReferenceEquals(afterZoom.Attribution, control.CurrentAttribution)
                    && control.AdapterFrameIdentityForTesting?.SnapshotRevision == afterZoom.Revision);
                Assert.Equal("high-credit", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);

                control.InvalidateVisual();
                await Eventually(() =>
                {
                    using var captured = window.CaptureRenderedFrame();
                    return control.CompositionPacketForTesting?.Overlay?.Revision == afterZoom.Revision
                        && control.CompositionDrawnRevisionForTesting == control.CompositionPacketForTesting.Stamp.Revision;
                });
                using (var reference = control.AdapterFrameLifetimeForTesting!.TryAcquirePresentationReference()!)
                {
                    var frame = reference.Frame;
                    Assert.NotEmpty(frame.Items);
                    Assert.All(frame.Items, item => Assert.Equal("high", item.Key.Source.SourceId));
                    Assert.Equal(adapter.SessionGenerationForTesting, frame.Generation);
                    Assert.Equal(adapter.SessionSubmissionRevisionForTesting, frame.SubmissionRevision);
                    Assert.Equal(WebMercator.Project(afterZoom.Camera.Center), frame.Viewport.Camera.CenterWorld);
                    Assert.Equal(afterZoom.Camera.Zoom, frame.Viewport.Camera.Zoom);
                    Assert.Equal(zoomRequest, frame.RequestCorrelationForTesting!.Value.RequestKey);
                    Assert.Equal(adapter.SessionViewportForTesting, frame.Viewport);
                }

                _ = await AssertOneSubmissionAsync(
                    () =>
                    {
                        window.Width = 120;
                        window.Height = 90;
                    }, cameraInput: false);
                Assert.Equal(new MapViewport(120, 90, 1), model.Snapshot.Viewport);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R0_FailedViewportAndContentApplyRequireSetContentOnSameRevisionRetry(bool retainedPan)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("a");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 3),
                    new MapViewport(100, 80, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.AcceptedRevision == model.Snapshot.Revision);

                var current = model.Snapshot;
                var replacement = CreateContent("replacement");
                var snapshots = await CreateSnapshotSequenceAsync(
                    current.Content!,
                    current.Camera,
                    current.Viewport,
                    snapshotModel => snapshotModel.SetCamera(
                        new MapCamera(new LngLat(0.1, 0), current.Camera.Zoom)),
                    snapshotModel => snapshotModel.SetContent(replacement.Content));
                var moved = snapshots[1];
                var replaced = snapshots[2];
                if (retainedPan)
                {
                    Assert.True(adapter.RequestPanBuffer(new LngLat(0.05, 0)));
                    Assert.NotNull(adapter.PanBufferGenerationForTesting);
                }
                var beforeViewportFailure = adapter.SessionSubmissionRevisionForTesting;
                var viewportFailure = new InvalidOperationException("injected viewport submission failure");
                adapter.SessionForTesting.SubmissionFailureForTesting = () => viewportFailure;
                var actualViewportFailure = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => adapter.ApplyAsync(moved, CancellationToken.None).AsTask());
                Assert.Same(viewportFailure, actualViewportFailure);
                Assert.Equal(beforeViewportFailure, adapter.SessionSubmissionRevisionForTesting);
                adapter.SessionForTesting.SubmissionFailureForTesting = null;

                await adapter.ApplyAsync(moved, CancellationToken.None);
                Assert.Equal(beforeViewportFailure + 2, adapter.SessionSubmissionRevisionForTesting);
                Assert.Equal(moved.Revision, adapter.AcceptedRevision);
                Assert.Same(moved.Content!.RuntimeBinding, adapter.SessionForTesting.RuntimeBindingForTesting);

                var beforeContentFailure = adapter.SessionSubmissionRevisionForTesting;
                var contentFailure = new InvalidOperationException("injected content submission failure");
                adapter.SessionForTesting.SubmissionFailureForTesting = () => contentFailure;
                var actualContentFailure = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => adapter.ApplyAsync(replaced, CancellationToken.None).AsTask());
                Assert.Same(contentFailure, actualContentFailure);
                Assert.Equal(beforeContentFailure, adapter.SessionSubmissionRevisionForTesting);
                adapter.SessionForTesting.SubmissionFailureForTesting = null;

                await adapter.ApplyAsync(replaced, CancellationToken.None);
                Assert.Equal(beforeContentFailure + 1, adapter.SessionSubmissionRevisionForTesting);
                Assert.Equal(replaced.Revision, adapter.AcceptedRevision);
                Assert.Same(replacement.Content.RuntimeBinding, adapter.SessionForTesting.RuntimeBindingForTesting);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_FailedViewportApplyAllowsNewerCameraCorrectionWithoutSameRevisionRetry()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("failure-newer-correction");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 3),
                    new MapViewport(100, 80, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.AcceptedRevision == model.Snapshot.Revision);

                var current = model.Snapshot;
                var snapshots = await CreateSnapshotSequenceAsync(
                    current.Content!,
                    current.Camera,
                    current.Viewport,
                    snapshotModel => snapshotModel.SetCamera(
                        new MapCamera(new LngLat(0.1, 0), current.Camera.Zoom)),
                    snapshotModel => snapshotModel.SetCamera(
                        new MapCamera(new LngLat(0.2, 0), current.Camera.Zoom)),
                    snapshotModel => snapshotModel.SetCamera(
                        new MapCamera(new LngLat(0.3, 0), current.Camera.Zoom)));
                var failed = snapshots[1];
                var correction = snapshots[2];
                var subsequent = snapshots[3];
                var initialSubmissionRevision = adapter.SessionSubmissionRevisionForTesting;
                var submissionFailure = new InvalidOperationException("injected viewport failure before newer correction");
                adapter.SessionForTesting.SubmissionFailureForTesting = () => submissionFailure;
                var actualFailure = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => adapter.ApplyAsync(failed, CancellationToken.None).AsTask());
                Assert.Same(submissionFailure, actualFailure);
                Assert.Equal(initialSubmissionRevision, adapter.SessionSubmissionRevisionForTesting);

                adapter.SessionForTesting.SubmissionFailureForTesting = null;
                await adapter.ApplyAsync(correction, CancellationToken.None);
                Assert.Equal(correction.Revision, adapter.AcceptedRevision);
                Assert.Equal(initialSubmissionRevision + 2, adapter.SessionSubmissionRevisionForTesting);
                Assert.Same(setup.Content.RuntimeBinding, adapter.SessionForTesting.RuntimeBindingForTesting);

                var beforeSubsequentApply = adapter.SessionSubmissionRevisionForTesting;
                await adapter.ApplyAsync(subsequent, CancellationToken.None);
                Assert.Equal(subsequent.Revision, adapter.AcceptedRevision);
                Assert.Equal(beforeSubsequentApply + 1, adapter.SessionSubmissionRevisionForTesting);
                Assert.Same(setup.Content.RuntimeBinding, adapter.SessionForTesting.RuntimeBindingForTesting);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R0_ReentrantNewerContentAfterDesiredCameraUpdateCannotRestoreStaleSessionEvidence(bool retainedPan)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var initialContent = CreateContent("post-desired-initial");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 3),
                    new MapViewport(100, 80, 1));
                model.SetContent(initialContent.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.AcceptedRevision == model.Snapshot.Revision);

                var current = model.Snapshot;
                var newerContent = CreateContent("post-desired-newer");
                var snapshots = await CreateSnapshotSequenceAsync(
                    current.Content!,
                    current.Camera,
                    current.Viewport,
                    snapshotModel => snapshotModel.SetCamera(
                        new MapCamera(new LngLat(0.1, 0), current.Camera.Zoom)),
                    snapshotModel => snapshotModel.SetContent(newerContent.Content),
                    snapshotModel => snapshotModel.SetCamera(
                        new MapCamera(new LngLat(0.2, 0), current.Camera.Zoom)));
                var older = snapshots[1];
                var newer = snapshots[2];
                var nextCamera = snapshots[3];
                if (retainedPan)
                {
                    Assert.True(adapter.RequestPanBuffer(new LngLat(0.05, 0)));
                    Assert.NotNull(adapter.PanBufferGenerationForTesting);
                }
                var reentered = 0;
                control.PropertyChanged += (_, args) =>
                {
                    if (args.Property == MapControl.CenterProperty
                        && adapter.SnapshotForTesting?.Revision == older.Revision
                        && Interlocked.Exchange(ref reentered, 1) == 0)
                    {
                        adapter.ApplyAsync(newer, CancellationToken.None)
                            .AsTask().GetAwaiter().GetResult();
                    }
                };

                await adapter.ApplyAsync(older, CancellationToken.None);

                Assert.Equal(1, reentered);
                Assert.Equal(newer.Revision, adapter.AcceptedRevision);
                Assert.Same(newer, adapter.SnapshotForTesting);
                Assert.Same(newerContent.Content.RuntimeBinding, adapter.SessionForTesting.RuntimeBindingForTesting);
                Assert.Equal(newer.Camera.Center, control.Center);
                Assert.Equal(newer.Camera.Zoom, control.Zoom);

                var beforeNextApply = adapter.SessionSubmissionRevisionForTesting;
                await adapter.ApplyAsync(nextCamera, CancellationToken.None);
                Assert.Equal(nextCamera.Revision, adapter.AcceptedRevision);
                Assert.Equal(beforeNextApply + 1, adapter.SessionSubmissionRevisionForTesting);
                Assert.Same(newerContent.Content.RuntimeBinding, adapter.SessionForTesting.RuntimeBindingForTesting);
                Assert.Equal(nextCamera.Camera.Center, control.Center);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_ReentrantNewerContentApplyWinsOverOlderApply()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var initial = CreateContent("initial");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 3),
                    new MapViewport(100, 80, 1));
                model.SetContent(initial.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.AcceptedRevision == model.Snapshot.Revision);

                var basis = model.Snapshot;
                var newerContent = CreateContent("newer");
                var snapshots = await CreateSnapshotSequenceAsync(
                    basis.Content!,
                    basis.Camera,
                    basis.Viewport,
                    snapshotModel => snapshotModel.SetCamera(
                        new MapCamera(new LngLat(0.1, 0), basis.Camera.Zoom)),
                    snapshotModel => snapshotModel.SetCamera(
                        new MapCamera(new LngLat(0.2, 0), basis.Camera.Zoom)),
                    snapshotModel => snapshotModel.SetContent(newerContent.Content));
                var older = snapshots[1];
                var newer = snapshots[3];
                var reentered = 0;
                adapter.BeforeApplyOnUiForTesting = requested =>
                {
                    if (requested.Revision == older.Revision && Interlocked.Exchange(ref reentered, 1) == 0)
                        adapter.ApplyAsync(newer, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                };

                await adapter.ApplyAsync(older, CancellationToken.None);

                Assert.Equal(1, reentered);
                Assert.Equal(newer.Revision, adapter.AcceptedRevision);
                Assert.Same(newer, adapter.SnapshotForTesting);
                Assert.Same(newerContent.Content.RuntimeBinding, adapter.SessionForTesting.RuntimeBindingForTesting);
                Assert.Equal(newer.Camera.Center, control.Center);
                Assert.Equal(newer.Camera.Zoom, control.Zoom);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_ReentrantStaleApplyCannotSupersedeNewerApply()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var initial = CreateContent("initial");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 3),
                    new MapViewport(100, 80, 1));
                model.SetContent(initial.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.AcceptedRevision == model.Snapshot.Revision);

                var basis = model.Snapshot;
                var newerContent = CreateContent("newer");
                var snapshots = await CreateSnapshotSequenceAsync(
                    basis.Content!,
                    basis.Camera,
                    basis.Viewport,
                    snapshotModel => snapshotModel.SetCamera(
                        new MapCamera(new LngLat(0.1, 0), basis.Camera.Zoom)),
                    snapshotModel => snapshotModel.SetCamera(
                        new MapCamera(new LngLat(0.2, 0), basis.Camera.Zoom)),
                    snapshotModel => snapshotModel.SetContent(newerContent.Content));
                var stale = snapshots[1];
                var newer = snapshots[3];
                var reentered = 0;
                adapter.BeforeApplyOnUiForTesting = requested =>
                {
                    if (requested.Revision == newer.Revision && Interlocked.Exchange(ref reentered, 1) == 0)
                        adapter.ApplyAsync(stale, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                };

                await adapter.ApplyAsync(newer, CancellationToken.None);

                Assert.Equal(1, reentered);
                Assert.Equal(newer.Revision, adapter.AcceptedRevision);
                Assert.Same(newer, adapter.SnapshotForTesting);
                Assert.Same(newerContent.Content.RuntimeBinding, adapter.SessionForTesting.RuntimeBindingForTesting);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_ReentrantStopInvalidatesInFlightOlderApply()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("s");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 3),
                    new MapViewport(100, 80, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.AcceptedRevision == model.Snapshot.Revision);

                var basis = model.Snapshot;
                var snapshots = await CreateSnapshotSequenceAsync(
                    basis.Content!,
                    basis.Camera,
                    basis.Viewport,
                    snapshotModel => snapshotModel.SetCamera(
                        new MapCamera(new LngLat(0.1, 0), basis.Camera.Zoom)));
                var older = snapshots[1];
                var stopped = 0;
                adapter.BeforeApplyOnUiForTesting = requested =>
                {
                    if (requested.Revision == older.Revision && Interlocked.Exchange(ref stopped, 1) == 0)
                        adapter.StopAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
                };

                await adapter.ApplyAsync(older, CancellationToken.None);

                Assert.Equal(1, stopped);
                Assert.True(adapter.IsStoppedForTesting);
                Assert.False(adapter.IsSessionRunningForTesting);
                Assert.Equal(basis.Revision, adapter.AcceptedRevision);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public void A3_TransferFailureCallbacksAreInstanceLocal()
    {
        var type = typeof(MapControl);
        var injection = type.GetProperty(
            nameof(MapControl.TransferPresentationInjectionForTesting),
            BindingFlags.Instance | BindingFlags.NonPublic);
        var observer = type.GetProperty(
            nameof(MapControl.TransferFailureObserverForTesting),
            BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.NotNull(injection);
        Assert.NotNull(observer);
        Assert.NotNull(injection!.GetMethod);
        Assert.NotNull(observer!.GetMethod);
        Assert.False(injection.GetMethod!.IsStatic);
        Assert.False(observer.GetMethod!.IsStatic);
        Assert.Null(type.GetProperty(
            nameof(MapControl.TransferPresentationInjectionForTesting),
            BindingFlags.Static | BindingFlags.NonPublic));
        Assert.Null(type.GetProperty(
            nameof(MapControl.TransferFailureObserverForTesting),
            BindingFlags.Static | BindingFlags.NonPublic));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_AdapterOwnedSessionMatchesDirectMultiSourcePointAndLineNormalization()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var collector = new LabelPathDiagnosticCollector();
            var sink = new DiagnosticSink();
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
            var setup = CreateLabelContent(sink);
            Assert.Equal(["a-point", "b-line", "b-point", "a-line"],
                setup.Content.Style.Style.Layers.Select(static layer => layer.Id).ToArray());
            Assert.Equal(["a", "b", "b", "a"],
                setup.Content.Style.Style.Layers.Select(static layer => layer.SourceId).ToArray());
            await using var model = new MapModel(
                adapter,
                new MapCamera(new LngLat(0, 0), 1),
                new MapViewport(128, 128, 1));
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.BranchCount == 2
                    && adapter.AcceptedRevision == model.Snapshot.Revision
                    && control.Center == model.Snapshot.Camera.Center
                    && control.Zoom == model.Snapshot.Camera.Zoom);

                var ownedSession = adapter.SessionForTesting;
                var viewport = ownedSession.ViewportForTesting;
                Assert.Equal(new CameraState(WebMercator.Project(model.Snapshot.Camera.Center),
                    model.Snapshot.Camera.Zoom, 0, Insets.Zero), viewport.Camera);
                Assert.Equal(new ViewportMetrics(new SizeD(1128, 1128), 1), viewport.Metrics);
                await using var directSession = new MultiSourceMapSession(viewport);
                directSession.SetContent(setup.Content.Style.Style, setup.Content.RuntimeBinding,
                    setup.Content.Sources.Select(source => new MultiSourceBranchBinding(
                        new CompositeSourceIdentity(source.ResourceKey.BindingId, source.StyleSourceId), source.Source)).ToArray());
                directSession.Start();
                var owned = await CaptureNormalizedFrameAsync(ownedSession);
                var direct = await CaptureNormalizedFrameAsync(directSession);
                Assert.True(owned.IsComplete);
                Assert.True(owned.LineDescriptorCount > 0 && direct.LineDescriptorCount > 0,
                    $"owned: {owned.DiagnosticSnapshot}\ndirect: {direct.DiagnosticSnapshot}");
                Assert.Equal("Committed", owned.LineOutcome);
                Assert.Equal("Committed", direct.LineOutcome);
                Assert.Equal(direct.IsComplete, owned.IsComplete);
                Assert.Equal(direct.Items, owned.Items);
                Assert.Empty(owned.Items);
                Assert.Equal(direct.PointWinners, owned.PointWinners);
                Assert.True(owned.PointWinners.Count > 0, "Expected a non-empty global collision winner set.");
                Assert.Contains(owned.PointWinners, static identity => identity.StartsWith("b:b-point:", StringComparison.Ordinal));
                Assert.DoesNotContain(owned.PointWinners, static identity => identity.StartsWith("a:a-point:", StringComparison.Ordinal));
                Assert.Contains(owned.PointWinners, static identity => identity.StartsWith("a:a-line:", StringComparison.Ordinal));
            }
            finally
            {
                Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
                collector.Retire();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_AdapterAndDirectSessionsRenderPointAndLineTextInExpectedRegions()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var collector = new LabelPathDiagnosticCollector();
            var sink = new DiagnosticSink();
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
            try
            {
            // Public 256px viewport has fixed 500px margins: the session renders 1256px.
            // At z0 the world is 512 logical pixels. In the centered buffer,
            // MVT extent512 has origin(372,372). Noncontinued line starts192,
            // shaped width2: offset=(2/2+48)=49px; anchor241, buffer x613.
            // Point remains(628,692), line anchor is(613,564).
            // Top-left anchor, size 24, line-height 1, glyph left/top 0 and 2x2 bitmap:
            // baseline Y=12-17=-5, so ink is [628,630)x[687,689) and [628,630)x[559,561).
            // The support boxes below allow one pixel for sampling/rounding on each side.
            var content = CreatePointLinePixelContent(sink);
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0),
                new MapViewport(256, 256, 1));
            try
            {
                model.SetContent(content);
                await model.StartAsync();
                await Eventually(() => adapter.BranchCount == 1
                    && adapter.AcceptedRevision == model.Snapshot.Revision
                    && control.Center == model.Snapshot.Camera.Center
                    && control.Zoom == model.Snapshot.Camera.Zoom);
                var ownedSession = adapter.SessionForTesting;
                var viewport = ownedSession.ViewportForTesting;
                Assert.Equal(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero), viewport.Camera);
                Assert.Equal(new MapViewport(256, 256, 1), model.Snapshot.Viewport);
                Assert.Equal(new ViewportMetrics(new SizeD(1256, 1256), 1), viewport.Metrics);
                await using var directSession = new MultiSourceMapSession(viewport);
                directSession.SetContent(content.Style.Style, content.RuntimeBinding,
                    content.Sources.Select(binding => new MultiSourceBranchBinding(
                        new CompositeSourceIdentity(binding.ResourceKey.BindingId, binding.StyleSourceId), binding.Source)).ToArray());
                directSession.Start();
                SKColor[]? ownedPixels = null;
                SKColor[]? directPixels = null;
                var owned = await CaptureNormalizedFrameAsync(ownedSession, frame => ownedPixels = RenderPixels(frame));
                var direct = await CaptureNormalizedFrameAsync(directSession, frame => directPixels = RenderPixels(frame));
                Assert.True(owned.LineDescriptorCount > 0 && direct.LineDescriptorCount > 0);
                Assert.Equal(new[] { "a:line-b:0", "a:point-a:0" }, owned.PointWinners);
                Assert.Equal(owned.PointWinners, direct.PointWinners);
                Assert.NotNull(ownedPixels);
                Assert.NotNull(directPixels);
                Assert.Equal(ownedPixels, directPixels);
                AssertSupport(ownedPixels, red: true, new SKRectI(627, 686, 631, 690));
                AssertSupport(ownedPixels, red: false, new SKRectI(612, 558, 616, 562));
            }
            finally { await control.DisposeAsync(); }
            }
            finally
            {
                try { Assert.True(LabelPathDiagnosticRegistry.Detach(registration)); }
                finally { collector.Retire(); }
            }

            static SKColor[] RenderPixels(MultiSourceMapFrame frame)
            {
                var placements = frame.LabelPlanForTesting.Placements;
                Assert.Equal(new[] { 65, 66 }, placements.SelectMany(p => p.Glyphs)
                    .Select(g => g.CodePoint).Order().ToArray());
                using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
                surface.Canvas.Clear(SKColors.White);
                frame.Render(surface);
                surface.Canvas.Flush();
                using var image = surface.OwnedSurface!.Snapshot();
                using var pixels = image.PeekPixels();
                Assert.NotNull(pixels);
                Assert.Equal(1256, image.Width);
                Assert.Equal(1256, image.Height);
                return Enumerable.Range(0, 1256 * 1256)
                    .Select(i => pixels.GetPixelColor(i % 1256, i / 1256)).ToArray();
            }

            static void AssertSupport(SKColor[] pixels, bool red, SKRectI expected)
            {
                var supported = 0;
                for (var i = 0; i < pixels.Length; i++)
                {
                    var pixel = pixels[i];
                    // SDF/AA may blend with white: pure-channel dominance, not a pure-color threshold.
                    var isSupport = red
                        ? pixel.Red > pixel.Green && pixel.Green == pixel.Blue
                        : pixel.Blue > pixel.Green && pixel.Green == pixel.Red;
                    if (isSupport)
                    {
                        Assert.True(expected.Contains(i % 1256, i / 1256),
                            $"Unexpected {(red ? "red" : "blue")} ink at ({i % 1256},{i / 1256}).");
                        supported++;
                    }
                    if (!expected.Contains(i % 1256, i / 1256)
                        && !(red ? new SKRectI(612, 558, 616, 562) : new SKRectI(627, 686, 631, 690)).Contains(i % 1256, i / 1256))
                        Assert.Equal(SKColors.White, pixel);
                }
                Assert.True(supported > 0, $"Expected {(red ? "point A" : "line B")} ink in {expected}.");
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A4_NormalPresentationCropsPointAndLineLabelsToExpectedWindowPositions(bool diagnosticsEnabled)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var collector = diagnosticsEnabled ? new LabelPathDiagnosticCollector() : null;
            var sink = diagnosticsEnabled ? new DiagnosticSink() : null;
            LabelPathDiagnosticRegistrationToken? registration = null;
            if (collector is not null)
                Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink!, collector, out registration));
            try
            {
                var clock = new InertiaClock();
                var control = new MapControl(animationFrameScheduler: null, coordinatorOptions: null, timeProvider: clock)
                    { Width = 256, Height = 256 };
                var window = new Window { Width = 256, Height = 256, Content = control, Background = Brushes.White };
                try
                {
                    window.Show();
                    var adapter = control.CreatePresentationAdapterForTesting();
                    await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0),
                        new MapViewport(256, 256, 1));
                    model.SetContent(CreatePointLinePixelContent(sink));
                    await model.StartAsync();
                    var presented = await CaptureStablePresentationAsync(model.Snapshot.Revision);
                    // Buffer1256 -> visible256 crops 500px on each side.
                    AssertWindowInk(presented, true, new SKRectI(127, 186, 131, 190));
                    // Noncontinued192 + (width2/2+48)=241; centered window
                    // world origin is-128, so anchor113 (not midpoint128).
                    AssertWindowInk(presented, false, new SKRectI(112, 58, 116, 62));

                    // z0 world512: 11.25/360*512 = 16px east; fixed features move 16px left.
                    var movedCamera = new MapCamera(new LngLat(11.25, 0), 0);
                    var movedRevision = model.SetCamera(movedCamera);
                    var moved = await CaptureStablePresentationAsync(movedRevision);
                    Assert.Equal(movedCamera.Center, control.Center);
                    Assert.Equal(movedCamera.Zoom, control.Zoom);
                    AssertWindowInk(moved, true, new SKRectI(111, 186, 115, 190));
                    AssertWindowInk(moved, false, new SKRectI(96, 58, 100, 62));

                    // Same data zoom 0; world512 * 1.125 = 576. Center is 18px east.
                    // PointX110; lineX=110-15*1.125=93.125. PointY200,
                    // lineY56; baseline adds -5 logical px.
                    // These support boxes check position, not exact glyph bitmap dimensions.
                    var zoomedCamera = new MapCamera(movedCamera.Center, Math.Log2(1.125));
                    var zoomedRevision = model.SetCamera(zoomedCamera);
                    var zoomed = await CaptureStablePresentationAsync(zoomedRevision);
                    Assert.Equal(zoomedCamera.Center, control.Center);
                    Assert.Equal(zoomedCamera.Zoom, control.Zoom);
                    var zoomedViewport = adapter.SessionForTesting.ViewportForTesting;
                    Assert.Equal(new CameraState(WebMercator.Project(zoomedCamera.Center),
                        zoomedCamera.Zoom, 0, Insets.Zero), zoomedViewport.Camera);
                    AssertWindowInk(zoomed, true, new SKRectI(109, 194, 113, 198));
                    AssertWindowInk(zoomed, false, new SKRectI(92, 50, 97, 54));

                    // After zoom: 10/360*576 = another 16px east, so fixed labels move left16.
                    var afterZoomCamera = new MapCamera(new LngLat(21.25, 0), zoomedCamera.Zoom);
                    var afterZoomRevision = model.SetCamera(afterZoomCamera);
                    var afterZoom = await CaptureStablePresentationAsync(afterZoomRevision);
                    Assert.Equal(afterZoomCamera.Center, control.Center);
                    Assert.Equal(afterZoomCamera.Zoom, control.Zoom);
                    Assert.Equal(new CameraState(WebMercator.Project(afterZoomCamera.Center),
                        afterZoomCamera.Zoom, 0, Insets.Zero), adapter.SessionForTesting.ViewportForTesting.Camera);
                    AssertWindowInk(afterZoom, true, new SKRectI(93, 194, 97, 198));
                    AssertWindowInk(afterZoom, false, new SKRectI(76, 50, 81, 54));

                    var beforeDragRevision = model.Snapshot.Revision;
                    var beforeDragSequence = adapter.InputSequenceForTesting;
                    var pointerDown = false;
                    try
                    {
                        window.MouseDown(new Point(128, 128), MouseButton.Left);
                        pointerDown = true;
                        window.MouseMove(new Point(144, 128));
                        // One immediate capture. Headless capture pumps rendering; no pixel polling.
                        using (var draggingCapture = window.CaptureRenderedFrame())
                        using (var draggingBitmap = Decode(draggingCapture))
                        {
                            Assert.Equal(256, draggingBitmap.Width);
                            Assert.Equal(256, draggingBitmap.Height);
                            Assert.Equal(1, window.RenderScaling);
                            Assert.True(control.PanPreviewActiveForTesting);
                            Assert.Null(adapter.FaultForTesting);
                            Assert.Equal(beforeDragRevision, model.Snapshot.Revision);
                            Assert.Equal(beforeDragSequence, adapter.InputSequenceForTesting);
                            var draggingPixels = Enumerable.Range(0, 256 * 256)
                                .Select(i => draggingBitmap.GetPixel(i % 256, i / 256)).ToArray();
                            AssertWindowInk(draggingPixels, true, new SKRectI(109, 194, 113, 198));
                            AssertWindowInk(draggingPixels, false, new SKRectI(92, 50, 97, 54));
                        }
                        window.MouseUp(new Point(144, 128), MouseButton.Left);
                        pointerDown = false;
                        await Eventually(() => model.Snapshot.Revision > beforeDragRevision
                            && adapter.InputSequenceForTesting > beforeDragSequence);
                        var releasedSnapshot = model.Snapshot;
                        // world576: right16 pointer movement moves the camera west10 degrees.
                        Assert.InRange(Math.Abs(releasedSnapshot.Camera.Center.Longitude - 11.25), 0, 1e-9);
                        Assert.InRange(Math.Abs(releasedSnapshot.Camera.Center.Latitude), 0, 1e-9);
                        Assert.Equal(afterZoomCamera.Zoom, releasedSnapshot.Camera.Zoom);
                        var released = await CaptureStablePresentationAsync(releasedSnapshot.Revision);
                        AssertWindowInk(released, true, new SKRectI(109, 194, 113, 198));
                        AssertWindowInk(released, false, new SKRectI(92, 50, 97, 54));
                    }
                    finally
                    {
                        if (pointerDown)
                        {
                            try { window.MouseUp(new Point(144, 128), MouseButton.Left); }
                            catch { /* Preserve the primary failure; outer cleanup still disposes the control. */ }
                        }
                    }

                    await adapter.SessionForTesting.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                    await Eventually(() => !adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting);
                    await CaptureStablePresentationAsync(model.Snapshot.Revision);
                    var bufferRevision = model.Snapshot.Revision;
                    var bufferSequence = adapter.InputSequenceForTesting;
                    var bufferCamera = model.Snapshot.Camera;
                    var acceptedBeforeBuffer = control.AdapterFrameIdentityForTesting;
                    var attributionBeforeBuffer = control.CurrentAttribution;
                    pointerDown = false;
                    try
                    {
                        window.MouseDown(new Point(128, 128), MouseButton.Left);
                        pointerDown = true;
                        window.MouseMove(new Point(144, 128));
                        var oldPreview = control.PanPreviewImageForTesting;
                        Assert.NotNull(oldPreview); // Borrowed identity only; never read pixels/dispose it.
                        var beforeBufferGeneration = adapter.SessionForTesting.Generation;
                        window.MouseMove(new Point(176, 128));
                        // This test checks crop/handoff positions, not the refresh threshold.
                        // Request the buffer explicitly: 48px no longer crosses a 500px margin's threshold.
                        Assert.True(adapter.RequestPanBuffer(new LngLat(-18.75, 0)));
                        var requestGeneration = adapter.SessionForTesting.Generation;
                        var requestViewport = adapter.SessionForTesting.ViewportForTesting;
                        Assert.True(requestGeneration > beforeBufferGeneration);
                        var requestedCenter = WebMercator.Unproject(requestViewport.Camera.CenterWorld);
                        Assert.InRange(Math.Abs(requestedCenter.Longitude + 18.75), 0, 1e-9);
                        Assert.InRange(Math.Abs(requestedCenter.Latitude), 0, 1e-9);
                        Assert.Equal(bufferCamera.Zoom, requestViewport.Camera.Zoom);
                        Assert.Equal(new ViewportMetrics(new SizeD(1256, 1256), 1), requestViewport.Metrics);
                        // The immediate capture may already contain the new image: it is not proof of pre-swap pixels.
                        var immediateWasStableReplacement = InspectBufferCapture(immediate: true);
                        if (!immediateWasStableReplacement)
                            await Eventually(() => InspectBufferCapture(immediate: false));
                        Assert.Equal(bufferRevision, model.Snapshot.Revision);
                        Assert.Equal(bufferSequence, adapter.InputSequenceForTesting);
                        Assert.Equal(bufferCamera, model.Snapshot.Camera);
                        Assert.Equal(acceptedBeforeBuffer, control.AdapterFrameIdentityForTesting);
                        Assert.Same(attributionBeforeBuffer, control.CurrentAttribution);

                        // Reverse within the replenished source, then return, without a new buffer request.
                        window.MouseMove(new Point(160, 128));
                        AssertFirstReversalCapture(141, 145);
                        window.MouseMove(new Point(176, 128));
                        AssertFirstReversalCapture(157, 161);

                        clock.Advance(170);
                        window.MouseUp(new Point(176, 128), MouseButton.Left);
                        pointerDown = false;
                        await Eventually(() => model.Snapshot.Revision > bufferRevision
                            && adapter.InputSequenceForTesting > bufferSequence);
                        var bufferReleased = model.Snapshot;
                        Assert.InRange(Math.Abs(bufferReleased.Camera.Center.Longitude + 18.75), 0, 1e-9);
                        Assert.InRange(Math.Abs(bufferReleased.Camera.Center.Latitude), 0, 1e-9);
                        Assert.Equal(bufferCamera.Zoom, bufferReleased.Camera.Zoom);
                        var bufferReleasedPixels = await CaptureStablePresentationAsync(bufferReleased.Revision);
                        AssertWindowInk(bufferReleasedPixels, true, new SKRectI(157, 194, 161, 198));
                        AssertWindowInk(bufferReleasedPixels, false, new SKRectI(140, 50, 145, 54));

                        void AssertFirstReversalCapture(int left, int right)
                        {
                            // Capture pumps rendering; never poll for a better image or require object identity.
                            using var capture = window.CaptureRenderedFrame();
                            using var bitmap = Decode(capture);
                            Assert.Equal(256, bitmap.Width);
                            Assert.Equal(256, bitmap.Height);
                            var pixels = Enumerable.Range(0, 256 * 256)
                                .Select(i => bitmap.GetPixel(i % 256, i / 256)).ToArray();
                            Assert.True(control.PanPreviewActiveForTesting);
                            Assert.Null(adapter.FaultForTesting);
                            Assert.Equal(requestGeneration, adapter.SessionForTesting.Generation);
                            Assert.Equal(requestViewport, adapter.SessionForTesting.ViewportForTesting);
                            Assert.Equal(bufferRevision, model.Snapshot.Revision);
                            Assert.Equal(bufferSequence, adapter.InputSequenceForTesting);
                            Assert.Equal(bufferCamera, model.Snapshot.Camera);
                            Assert.Equal(acceptedBeforeBuffer, control.AdapterFrameIdentityForTesting);
                            Assert.Same(attributionBeforeBuffer, control.CurrentAttribution);
                            AssertWindowInk(pixels, true, new SKRectI(left, 194, right, 198));
                            // Blue anchor remains15*1.125=16.875px left of
                            // the red point through preview, handoff and reversal.
                            AssertWindowInk(pixels, false, new SKRectI(left - 17, 50, right - 16, 54));
                        }

                        bool InspectBufferCapture(bool immediate)
                        {
                            var beforeImage = control.PanPreviewImageForTesting;
                            var beforeViewport = control.PanPreviewViewportForTesting;
                            Assert.Equal(requestGeneration, adapter.SessionForTesting.Generation);
                            Assert.Equal(requestViewport, adapter.SessionForTesting.ViewportForTesting);
                            var readyBeforeCapture = beforeImage is not null
                                && !ReferenceEquals(oldPreview, beforeImage)
                                && beforeViewport == requestViewport
                                && !control.PanBufferGenerationPendingForTesting
                                && AcquisitionSettled(control, adapter);
                            control.InvalidateVisual();
                            using var capture = window.CaptureRenderedFrame();
                            var afterImage = control.PanPreviewImageForTesting;
                            var afterViewport = control.PanPreviewViewportForTesting;
                            using var bitmap = Decode(capture);
                            Assert.Equal(256, bitmap.Width);
                            Assert.Equal(256, bitmap.Height);
                            var pixels = Enumerable.Range(0, 256 * 256)
                                .Select(i => bitmap.GetPixel(i % 256, i / 256)).ToArray();
                            var copiedImage = control.PanPreviewImageForTesting;
                            var copiedViewport = control.PanPreviewViewportForTesting;
                            Assert.Null(adapter.FaultForTesting);
                            Assert.Equal(requestGeneration, adapter.SessionForTesting.Generation);
                            Assert.Equal(requestViewport, adapter.SessionForTesting.ViewportForTesting);
                            Assert.NotNull(afterImage);
                            var replaced = !ReferenceEquals(oldPreview, afterImage);
                            if (replaced)
                                Assert.Equal(requestViewport, afterViewport);
                            var unchanged = ReferenceEquals(beforeImage, afterImage)
                                && ReferenceEquals(afterImage, copiedImage)
                                && beforeViewport == afterViewport && afterViewport == copiedViewport;
                            if (immediate)
                            {
                                Console.WriteLine($"Immediate buffer capture: source={(unchanged ? (replaced ? "replacement" : "old") : "changed during capture")}; readyBeforeCapture={readyBeforeCapture}");
                            }
                            // The immediate image proves pixels even if capture pumps an exchange.
                            // Later, fix the first ready source BEFORE capture; never retry it after an exchange.
                            if (readyBeforeCapture && !immediate)
                            {
                                Assert.Same(beforeImage, afterImage);
                                Assert.Same(afterImage, copiedImage);
                                Assert.Equal(beforeViewport, afterViewport);
                                Assert.Equal(afterViewport, copiedViewport);
                                Assert.False(control.PanBufferGenerationPendingForTesting);
                            }
                            var ready = readyBeforeCapture && (!immediate || unchanged
                                && !control.PanBufferGenerationPendingForTesting);
                            if (immediate || ready)
                            {
                                AssertWindowInk(pixels, true, new SKRectI(157, 194, 161, 198));
                                AssertWindowInk(pixels, false, new SKRectI(140, 50, 145, 54));
                            }
                            return ready;
                        }
                    }
                    finally
                    {
                        if (pointerDown)
                        {
                            try { window.MouseUp(new Point(176, 128), MouseButton.Left); }
                            catch { /* Preserve the primary failure; outer cleanup disposes the control. */ }
                        }
                    }

                    async Task<SKColor[]> CaptureStablePresentationAsync(ulong expectedRevision)
                    {
                    SKColor[]? presented = null;
                    await Eventually(() =>
                    {
                        // The current composition packet must have a confirmed
                        // successful draw; a prior generation's history is not enough.
                        var before = control.AdapterFrameIdentityForTesting;
                        control.InvalidateVisual();
                        using var capture = window.CaptureRenderedFrame();
                        var identity = control.AdapterFrameIdentityForTesting;
                        Assert.Null(adapter.FaultForTesting);
                        if (identity is not { IsComplete: true } current
                            || before != identity
                            || current.SnapshotRevision != expectedRevision
                            || adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting
                            || control.SeparatedFramePendingForTesting
                            || current.InvalidationSequence != adapter.SessionForTesting.InvalidationSequence
                            || control.CompositionPacketForTesting is not { } packet
                            || packet.Overlay?.Revision != current.SnapshotRevision
                            || control.CompositionDrawnRevisionForTesting != packet.Stamp.Revision)
                            return false;
                        using var bitmap = Decode(capture);
                        Assert.Equal(256, bitmap.Width);
                        Assert.Equal(256, bitmap.Height);
                        presented = Enumerable.Range(0, 256 * 256)
                            .Select(i => bitmap.GetPixel(i % 256, i / 256)).ToArray();
                        Assert.Equal(identity, control.AdapterFrameIdentityForTesting);
                        return true;
                    });
                    Assert.Equal(new Size(256, 256), control.Bounds.Size);
                    Assert.Equal(1, window.RenderScaling);
                    Assert.Equal(new MapViewport(256, 256, 1), model.Snapshot.Viewport);
                    Assert.Equal(new ViewportMetrics(new SizeD(1256, 1256), 1), adapter.SessionForTesting.ViewportForTesting.Metrics);
                    Assert.Null(adapter.FaultForTesting);
                    Assert.NotNull(presented);
                    return presented;
                    }
                }
                finally
                {
                    window.Close();
                    await control.DisposeAsync();
                }
            }
            finally
            {
                if (collector is not null)
                {
                    try { Assert.True(LabelPathDiagnosticRegistry.Detach(registration)); }
                    finally { collector.Retire(); }
                }
            }

            static void AssertWindowInk(SKColor[] pixels, bool red, SKRectI expected)
            {
                var count = 0;
                for (var i = 0; i < pixels.Length; i++)
                {
                    var pixel = pixels[i];
                    // White/black attribution and neutral background cannot satisfy these predicates.
                    var ink = red ? pixel.Red > pixel.Green && pixel.Green == pixel.Blue
                        : pixel.Blue > pixel.Green && pixel.Green == pixel.Red;
                    if (!ink) continue;
                    Assert.True(expected.Contains(i % 256, i / 256),
                        $"Unexpected {(red ? "point" : "line")} ink at ({i % 256},{i / 256}).");
                    count++;
                }
                Assert.True(count > 0, $"Expected {(red ? "point A" : "line B")} ink in {expected}.");
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_A7_DeterministicAdmissionRejectsEveryStaleIdentityAndOwnsEveryFrameExactlyOnce()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var model = default(MapModel);
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                adapter.SetAttached(true);
                var contentA = CreateContent("a");
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(80, 80, 1));
                model.SetContent(contentA.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                var revisionA = model.Snapshot.Revision;
                var bindingsA = contentA.Content.Sources.Select(static source => source.ResourceKey.BindingId).ToArray();

                var old = EmptyAdapterOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 1, 0, 1), old));
                Assert.Equal(0, old.DisposeCountForTesting);

                var contentB = CreateContent("b");
                model.SetContent(contentB.Content);
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && adapter.SessionGenerationForTesting > 0);
                var revisionB = model.Snapshot.Revision;
                Assert.Same(old, control.AdapterDrawOperationForTesting);

                var emptyPartial = EmptyAdapterOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 0, 0, 2), emptyPartial));
                Assert.Equal(1, emptyPartial.DisposeCountForTesting);

                var firstPartial = EmptyAdapterOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 1, 0, 3), firstPartial));
                Assert.Equal(1, old.DisposeCountForTesting);

                var richerPartial = EmptyAdapterOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 2, 1, 4), richerPartial));
                Assert.Equal(1, firstPartial.DisposeCountForTesting);

                var complete = EmptyAdapterOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 2, 1, 5), complete));
                Assert.Equal(1, richerPartial.DisposeCountForTesting);

                var regression = EmptyAdapterOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(false, 9, 9, 6), regression));
                Assert.Equal(1, regression.DisposeCountForTesting);
                Assert.Same(complete, control.AdapterDrawOperationForTesting);

                var oldRevision = EmptyAdapterOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 7, snapshotRevision: revisionA), oldRevision));
                Assert.Equal(1, oldRevision.DisposeCountForTesting);
                Assert.Equal(revisionB, control.AdapterFrameIdentityForTesting!.Value.SnapshotRevision);

                var oldBinding = EmptyAdapterOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 8, bindingIds: bindingsA), oldBinding));
                Assert.Equal(1, oldBinding.DisposeCountForTesting);

                adapter.SetAttached(false);
                var detachedQueued = EmptyAdapterOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 9), detachedQueued));
                Assert.Equal(1, detachedQueued.DisposeCountForTesting);
                Assert.Same(complete, control.AdapterDrawOperationForTesting);

                adapter.SetAttached(true);
                var reattachedLatest = EmptyAdapterOperation();
                Assert.True(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 10), reattachedLatest));
                Assert.Equal(1, complete.DisposeCountForTesting);

                model.SetContent(null);
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                Assert.Null(control.AdapterDrawOperationForTesting);
                Assert.Equal(1, reattachedLatest.DisposeCountForTesting);

                var postNullQueued = EmptyAdapterOperation();
                Assert.False(control.AdmitAdapterFrameForTesting(
                    adapter.CreateFrameIdentityForTesting(true, 9, 9, 11,
                        snapshotRevision: revisionB, bindingIds: contentB.Content.Sources.Select(static source => source.ResourceKey.BindingId).ToArray()),
                    postNullQueued));
                Assert.Equal(1, postNullQueued.DisposeCountForTesting);
            }
            finally
            {
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_EarlyNewGenerationInvalidationSurvivesApplyWhileOldGenerationIsRejected()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            var originalHook = adapter.SessionForTesting.AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting;
            MapModel? model = null;
            const long newSentinel = 4_000_000_001;
            const long oldSentinel = 4_000_000_002;
            var delivered = new List<Mosaica.Control.MapFrameInvalidatedEventArgs>();
            EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs> handler = (_, args) =>
            {
                if (args.Sequence is (ulong)newSentinel or (ulong)oldSentinel) delivered.Add(args);
            };
            try
            {
                var setup = CreateContent("early-notification");
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(80, 80, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterAcceptedSnapshotForTesting is not null && adapter.IsInputEnabled;
                });
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
                var oldGeneration = adapter.SessionGenerationForTesting;
                var expectedRevision = model.Snapshot.Revision + 1;
                var calls = 0;
                adapter.FrameInvalidated += handler;
                adapter.SessionForTesting.AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting = newGeneration =>
                {
                    calls++;
                    Assert.Equal(expectedRevision, adapter.AcceptedRevision);
                    Assert.Equal(oldGeneration, adapter.SessionGenerationForTesting);
                    Assert.Equal(oldGeneration, adapter.CurrentSessionGenerationForTesting);
                    Assert.Equal(oldGeneration + 1, newGeneration);
                    // Model a notification arriving before Apply synchronizes the adapter generation.
                    // Do not pump UI here: final admission must happen after this Apply returns.
                    adapter.DeliverInvalidationForTesting(newGeneration, 0, newSentinel);
                    adapter.DeliverInvalidationForTesting(oldGeneration, 0, oldSentinel);
                };
                Assert.Equal(expectedRevision, model.SetCamera(new MapCamera(new LngLat(0.000001, 0), 2)));
                await Eventually(() => adapter.AcceptedRevision == expectedRevision
                    && adapter.SessionGenerationForTesting == oldGeneration + 1);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { },
                    global::Avalonia.Threading.DispatcherPriority.Background);
                Assert.Equal(1, calls);
                Assert.DoesNotContain(delivered, args => args.Sequence == (ulong)oldSentinel);
                var accepted = Assert.Single(delivered, args => args.Sequence == (ulong)newSentinel);
                Assert.Equal(expectedRevision, accepted.Revision);
            }
            finally
            {
                adapter.SessionForTesting.AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting = originalHook;
                adapter.FrameInvalidated -= handler;
                try { if (model is not null) await model.DisposeAsync(); }
                finally { window.Close(); await control.DisposeAsync(); }
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_QueuedInvalidationRejectsChangedRevisionWithinSameRunningGeneration()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            MapModel? model = null;
            const long sentinel = 4_000_000_003;
            var delivered = 0;
            EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs> handler = (_, args) =>
            {
                if (args.Sequence == (ulong)sentinel) delivered++;
            };
            try
            {
                var setup = CreateContent("queued-revision");
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(80, 80, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterAcceptedSnapshotForTesting is not null && adapter.IsInputEnabled;
                });
                var generation = adapter.SessionGenerationForTesting;
                var submission = adapter.SessionSubmissionRevisionForTesting;
                var revision = model.Snapshot.Revision;
                Assert.Equal(revision, adapter.AcceptedRevision);
                Assert.False(adapter.IsStoppedForTesting);
                adapter.FrameInvalidated += handler;

                // No dispatcher yield between capturing R in the notification
                // entry and applying R+1. Overlay-only Apply completes inline on UI.
                adapter.DeliverInvalidationForTesting(generation, submission, sentinel);
                var next = model.ReplaceOverlays([new MapMarker("revision-marker", new LngLat(0, 0),
                    new MapOverlayColor(230, 70, 70, 255), diameter: 18)]);
                var apply = adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                Assert.True(apply.IsCompletedSuccessfully);
                await apply;
                Assert.Equal(revision + 1, next);
                Assert.Equal(next, adapter.AcceptedRevision);
                Assert.Equal(generation, adapter.SessionGenerationForTesting);
                Assert.Equal(generation, adapter.CurrentSessionGenerationForTesting);
                Assert.Equal(submission, adapter.SessionSubmissionRevisionForTesting);
                Assert.False(adapter.IsStoppedForTesting);
                Assert.True(adapter.IsInputEnabled);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { },
                    global::Avalonia.Threading.DispatcherPriority.Background);
                Assert.Equal(0, delivered);
            }
            finally
            {
                adapter.FrameInvalidated -= handler;
                try { if (model is not null) await model.DisposeAsync(); }
                finally { window.Close(); await control.DisposeAsync(); }
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_StaleAndPostStopInvalidationsAreRejectedBeforeUiDelivery()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("s");
                await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(64, 64, 1));
                model.SetContent(setup.Content);
                var initialInvalidation = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs> initialHandler = (_, _) =>
                    initialInvalidation.TrySetResult(true);
                adapter.FrameInvalidated += initialHandler;
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                // Drain the session's initial invalidation before installing
                // the listener for this fixture's injected sequence.  The
                // adapter posts session notifications to the UI dispatcher;
                // observing the first notification and then one UI turn makes
                // the boundary deterministic without sleeps/retries.
                await initialInvalidation.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
                adapter.FrameInvalidated -= initialHandler;
                Assert.Contains(
                    typeof(FrameDrawOperation).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic),
                    constructor => constructor.GetParameters().Length == 1
                        && constructor.GetParameters()[0].ParameterType.FullName == "Mosaica.Hosting.Skia.MultiSourceMapFrame");
                var delivered = new List<Mosaica.Control.MapFrameInvalidatedEventArgs>();
                adapter.FrameInvalidated += (_, args) => delivered.Add(args);
                var generation = adapter.SessionGenerationForTesting;

                adapter.DeliverInvalidationForTesting(generation - 1, 0, 1);
                adapter.DeliverInvalidationForTesting(generation, 0, 2);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.Single(delivered);
                Assert.Equal(model.Snapshot.Revision, delivered[0].Revision);
                Assert.Equal(2UL, delivered[0].Sequence);

                await model.StopAsync();
                adapter.DeliverInvalidationForTesting(generation, 0, 3);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.Single(delivered);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_ReverseInputUsesOneSequenceSuppressesApplyAndExhaustionNeverWraps()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("s");
                await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(100, 80, 1));
                var cameraEvents = new List<MapCameraRequestedEventArgs>();
                var viewportEvents = new List<MapViewportRequestedEventArgs>();
                var afterThrow = 0;
                adapter.CameraRequested += (_, args) => cameraEvents.Add(args);
                adapter.CameraRequested += (_, _) => throw new InvalidOperationException("isolated");
                adapter.CameraRequested += (_, _) => afterThrow++;
                adapter.ViewportRequested += (_, args) => viewportEvents.Add(args);
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision && adapter.IsInputEnabled);
                cameraEvents.Clear();
                viewportEvents.Clear();
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                Assert.Empty(cameraEvents);
                Assert.Empty(viewportEvents);
                var sequenceBeforeInput = adapter.InputSequenceForTesting;

                control.Center = new LngLat(1, 0);
                adapter.RequestViewport(new MapViewport(101, 81, 1));
                await Eventually(() => model.Snapshot.CenterLongitudeForTesting() == 1 && model.Snapshot.Viewport.Width == 101);
                Assert.Equal(sequenceBeforeInput + 1, cameraEvents.Single().InputSequence);
                Assert.Equal(sequenceBeforeInput + 2, viewportEvents.Single().InputSequence);
                Assert.Equal(1, afterThrow);
                Assert.IsType<InvalidOperationException>(adapter.FaultForTesting);

                adapter.SetInputSequenceForTesting(ulong.MaxValue - 1);
                Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(2, 0), 2)));
                Assert.False(adapter.RequestCamera(new MapCamera(new LngLat(3, 0), 2)));
                Assert.Equal(ulong.MaxValue, adapter.InputSequenceForTesting);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_A8_DetachDoesNotStopModelAndControlFirstDisposeIsIdempotent()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreateContent("s");
            var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(80, 80, 1));
            model.SetContent(setup.Content);
            await model.StartAsync();
            await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    adapter.ApplyAsync(model.Snapshot, cancellation.Token).AsTask());
            }
            window.Content = null;
            Assert.True(model.Snapshot.IsRunning);
            Assert.False(adapter.IsInputEnabled);
            Assert.True(adapter.IsSessionRunningForTesting);

            await control.DisposeAsync();
            await control.DisposeAsync();
            await model.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await model.DisposeAsync();
            Assert.Equal(MapPresentationMode.Disposed, control.PresentationModeForTesting);
            Assert.Equal(0, setup.Sources.Sum(static source => source.DisposeCalls));
            window.Close();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_A7_ContentReplacementAndDetachRetainOnlyTheLatestAdmissibleFrame()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var first = CreateContent("a");
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(80, 80, 1));
                model.SetContent(first.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.BranchCount == 1);
                control.InvalidateVisual();
                await Eventually(() => control.AdapterDrawOperationForTesting is not null);
                var oldGeneration = adapter.SessionGenerationForTesting;

                var replacement = CreateContent("b");
                model.SetContent(replacement.Content);
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision && adapter.BranchCount == 1);
                Assert.True(adapter.SessionGenerationForTesting > oldGeneration);
                await Eventually(() => control.AdapterDrawOperationForTesting is not null);
                var replacementRetained = control.AdapterDrawOperationForTesting;

                window.Content = null;
                Assert.True(model.Snapshot.IsRunning);
                Assert.True(adapter.IsSessionRunningForTesting);
                Assert.Same(replacementRetained, control.AdapterDrawOperationForTesting);
                var delivered = 0;
                adapter.FrameInvalidated += (_, _) => delivered++;
                adapter.DeliverInvalidationForTesting(oldGeneration, 0, 100);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.Equal(0, delivered);

                window.Content = control;
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.True(adapter.IsInputEnabled);
                Assert.NotNull(control.AdapterDrawOperationForTesting);

                model.SetContent(null);
                await Eventually(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                Assert.Equal(0, adapter.BranchCount);
                Assert.Null(control.AdapterDrawOperationForTesting);

                await adapter.DisposeAsync();
                Assert.Null(control.AdapterDrawOperationForTesting);
                Assert.Equal(MapPresentationMode.AdapterVacant, control.PresentationModeForTesting);
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_StopThenStartRebuildsTheSameContentWithANewSessionGeneration()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("a", "b");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(80, 80, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.BranchCount == 2);
                var firstGeneration = adapter.SessionGenerationForTesting;

                await model.StopAsync();
                Assert.Equal(0, adapter.BranchCount);
                Assert.False(adapter.IsInputEnabled);
                var stoppedGeneration = adapter.CurrentSessionGenerationForTesting;

                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.BranchCount == 2);
                Assert.True(adapter.SessionGenerationForTesting > firstGeneration);
                Assert.Equal(stoppedGeneration + 2, adapter.SessionGenerationForTesting);

                const ulong injectedSequence = 4_294_967_000;
                var deliveredInjectedEvent = 0;
                adapter.FrameInvalidated += (_, args) =>
                {
                    if (args.Revision == model.Snapshot.Revision && args.Sequence == injectedSequence)
                        deliveredInjectedEvent++;
                };
                adapter.DeliverInvalidationForTesting(firstGeneration, 0, (long)injectedSequence);
                await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.Equal(0, deliveredInjectedEvent);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_EqualRevisionRunningCorrectionRebuildsRetiredContent()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("a", "b");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(80, 80, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.BranchCount == 2);
                var firstGeneration = adapter.SessionGenerationForTesting;

                await model.StopAsync();
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                Assert.False(model.Snapshot.IsRunning);
                Assert.Equal(0, adapter.BranchCount);
                var stoppedGeneration = adapter.CurrentSessionGenerationForTesting;

                var revision = model.Snapshot.Revision;
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && adapter.BranchCount == 2);
                Assert.Equal(revision, adapter.AcceptedRevision);
                Assert.True(adapter.SessionGenerationForTesting > firstGeneration);
                Assert.Equal(stoppedGeneration + 2, adapter.SessionGenerationForTesting);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_AcceptedFrameLifetimeSeparatesOwnerAndPresentationRefs()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreateContent("lifetime");
            await using var model = new MapModel(
                adapter,
                new MapCamera(new LngLat(0, 0), 1),
                new MapViewport(80, 80, 1));
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();

                AcceptedFrameLifetime? lifetime = null;
                await Eventually(() => (lifetime = adapter.TryCreateFrameLifetimeForTesting()) is not null);
                Assert.NotNull(lifetime);
                using var owner = lifetime!.AcquireOwnerReference();
                using var firstPresentation = lifetime.TryAcquirePresentationReference();
                using var secondPresentation = lifetime.TryAcquirePresentationReference();
                Assert.NotNull(firstPresentation);
                Assert.NotNull(secondPresentation);
                var acceptedFrame = lifetime.Frame;
                using var firstOperation = new FrameDrawOperation(firstPresentation!);
                Assert.Equal(3, lifetime.ReferenceCountForTesting);

                owner.Dispose();
                owner.Dispose();
                Assert.True(lifetime.IsRetiredForTesting);
                Assert.Equal(2, lifetime.ReferenceCountForTesting);
                Assert.False(lifetime.IsFrameDisposedForTesting);
                Assert.Equal(0, lifetime.BaseDisposeCountForTesting);

                // The compositor may hold this operation without having
                // started Render.  Retiring the owner must not invalidate the
                // presentation's frame reference.
                Assert.Same(acceptedFrame, firstOperation.AcceptedFrameReferenceForTesting!.Frame);
                firstOperation.Dispose();
                firstOperation.Dispose();
                Assert.Equal(1, lifetime.ReferenceCountForTesting);
                Assert.False(lifetime.IsFrameDisposedForTesting);

                secondPresentation!.Dispose();
                secondPresentation.Dispose();
                Assert.Equal(0, lifetime.ReferenceCountForTesting);
                Assert.True(lifetime.IsFrameDisposedForTesting);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
            }
            finally
            {
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A1_ReadyImageLookupDoesNotGenerateOrWaitAndUsesExistingReferenceLifetime()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreateContent("ready-only");
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(80, 80, 1));
            var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
            try
            {
                model.SetContent(setup.Content); await model.StartAsync();
                AcceptedFrameLifetime? lifetime = null;
                await Eventually(() => (lifetime = adapter.TryCreateFrameLifetimeForTesting()) is not null);
                using var owner = lifetime!.AcquireOwnerReference();
                using var reference = lifetime.TryAcquirePresentationReference(); Assert.NotNull(reference);
                var renderCalls = 0;
                MultiSourceMapFrame.RenderStageObserverForTesting = _ => renderCalls++;
                Assert.False(reference.TryGetAlreadyBufferedImage(out var absent)); Assert.Null(absent);
                Assert.Equal(0, renderCalls);
                using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
                MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
                {
                    if (stage != "BeginFrame") return;
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Test did not release generation barrier.");
                };
                var producer = Task.Run(() => reference.GetBufferedImage());
                try
                {
                    Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                    // Completion while the producer barrier is still held demonstrates nonblocking lookup.
                    var lookup = Task.Run(() => reference.TryGetAlreadyBufferedImage(out _));
                    Assert.False(await lookup.WaitAsync(TimeSpan.FromSeconds(2)));
                    Assert.False(producer.IsCompleted);
                }
                finally { release.Set(); }
                var ready = await producer.WaitAsync(TimeSpan.FromSeconds(5));
                MultiSourceMapFrame.RenderStageObserverForTesting = _ => throw new InvalidOperationException("Ready lookup must not render.");
                Assert.True(reference.TryGetAlreadyBufferedImage(out var same)); Assert.Same(ready, same);
                owner.Dispose();
                Assert.True(reference.TryGetAlreadyBufferedImage(out var retained)); Assert.Same(ready, retained);
                Assert.False(lifetime.IsFrameDisposedForTesting);
                reference.Dispose(); reference.Dispose();
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
                Assert.Throws<ObjectDisposedException>(() => reference.TryGetAlreadyBufferedImage(out _));
            }
            finally
            {
                MultiSourceMapFrame.RenderStageObserverForTesting = previous;
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_TransferFailureReleasesProvisionalPresentationAndOwnerRefs()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreateContent("transfer");
            await using var model = new MapModel(
                adapter,
                new MapCamera(new LngLat(0, 0), 1),
                new MapViewport(80, 80, 1));
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();
                AcceptedFrameLifetime? lifetime = null;
                await Eventually(() => (lifetime = adapter.TryCreateFrameLifetimeForTesting()) is not null);
                Assert.NotNull(lifetime);
                using var owner = lifetime!.AcquireOwnerReference();
                var presentationReference = lifetime.TryAcquirePresentationReference();
                Assert.NotNull(presentationReference);
                var operation = new FrameDrawOperation(presentationReference!);

                Assert.Throws<InvalidOperationException>(() => FrameDrawOwnership.Transfer(
                    operation,
                    static _ => throw new InvalidOperationException("transfer failed"),
                    operation.Dispose));
                Assert.Equal(1, operation.DisposeCountForTesting);
                Assert.Equal(1, lifetime.ReferenceCountForTesting);

                owner.Dispose();
                Assert.Equal(0, lifetime.ReferenceCountForTesting);
                Assert.True(lifetime.IsFrameDisposedForTesting);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
            }
            finally
            {
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public void A6_FrameDrawOwnershipAlwaysInvokesCustomSinkOnSuccess()
    {
        var operation = EmptyAdapterOperation();
        var sink = new CapturingCustomSink();
        try
        {
            FrameDrawOwnership.Transfer(operation, sink.Accept, operation.Dispose);

            Assert.Equal(1, sink.AcceptCount);
            Assert.Equal(1, sink.CapturedCount);
            Assert.Equal(0, operation.DisposeCountForTesting);
        }
        finally
        {
            operation.Dispose();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_RenderStageCallbackFaultIsBoundedAfterAcceptedSwap()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("render-stage-fault");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(80, 80, 1));
                var previous = MapControl.AttributionRenderStageObserverForTesting;
                MapControl.AttributionRenderStageObserverForTesting = static _ =>
                    throw new OperationCanceledException("render-stage fault");
                try
                {
                    model.SetContent(setup.Content);
                    await model.StartAsync();
                    await Eventually(() => adapter.IsInputEnabled);
                    await Eventually(() =>
                    {
                        using var frame = window.CaptureRenderedFrame();
                        return adapter.FaultForTesting is not null;
                    });
                    Assert.IsType<OperationCanceledException>(adapter.FaultForTesting);
                    Assert.NotNull(control.AdapterFrameLifetimeForTesting);
                }
                finally
                {
                    MapControl.AttributionRenderStageObserverForTesting = previous;
                }
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_ProductionNextFrameRendersPixelAndRetiresUnstartedOldOwner()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            var previousOperationObserver = FrameDrawOperation.RenderOperationObserverForTesting;
            var renderedOperations = new List<FrameDrawOperation>();
            FrameDrawOperation.RenderOperationObserverForTesting = operation => renderedOperations.Add(operation);
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var first = CreatePixelContent("old-pixel", "#ff0000", "old-credit", tile: PixelLineTileAtY(4));
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(64, 64, 1));
                model.SetContent(first.Content);
                await model.StartAsync();

                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameLifetimeForTesting is not null
                        && control.HasCompositionPresentationForTesting
                        && control.CompositionDrawnRevisionForTesting == control.CompositionPacketForTesting?.Stamp.Revision;
                });

                using (var firstFrame = window.CaptureRenderedFrame())
                using (var firstBitmap = Decode(firstFrame))
                {
                    Assert.True(ContainsColor(firstBitmap, static pixel => pixel == SKColors.Red),
                        "expected the first accepted frame to paint at least one red pixel");
                }

                var oldOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                var oldLifetime = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);
                Assert.False(oldOwner.ExecutionStartedForTesting);
                Assert.Equal(0, oldOwner.DisposeCountForTesting);
                Assert.DoesNotContain(renderedOperations, operation => ReferenceEquals(operation, oldOwner));

                var replacement = CreatePixelContent("new-pixel", "#0000ff", "new-credit", tile: PixelLineTileAtY(4));
                var replacementRevision = model.SetContent(replacement.Content);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == replacementRevision;
                });

                Assert.Equal(1, oldOwner.DisposeCountForTesting);
                Assert.False(oldOwner.ExecutionStartedForTesting);
                await Eventually(() => oldLifetime.IsFrameDisposedForTesting);
                var newOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                Assert.NotSame(oldOwner, newOwner);
                Assert.False(newOwner.ExecutionStartedForTesting);

                using (var replacementFrame = window.CaptureRenderedFrame())
                using (var replacementBitmap = Decode(replacementFrame))
                {
                    Assert.True(ContainsColor(replacementBitmap, static pixel => pixel == SKColors.Blue),
                        "expected the replacement accepted frame to paint at least one blue pixel");
                }
            }
            finally
            {
                FrameDrawOperation.RenderOperationObserverForTesting = previousOperationObserver;
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_ProductionRetireDisposesCapturedUnstartedOwnerExactlyOnce()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var first = CreatePixelContent("retire-old", "#ff0000", "old-credit");
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(64, 64, 1));
                model.SetContent(first.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterDrawOperationForTesting is FrameDrawOperation;
                });

                var oldOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                var oldLifetime = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);
                Assert.False(oldOwner.ExecutionStartedForTesting);
                Assert.Equal(0, oldOwner.DisposeCountForTesting);
                var oldReference = Assert.IsType<AcceptedFrameReference>(oldOwner.AcceptedFrameReferenceForTesting);

                var replacement = CreatePixelContent("retire-new", "#0000ff", "new-credit");
                var replacementRevision = model.SetContent(replacement.Content);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == replacementRevision;
                });

                Assert.Equal(1, oldOwner.DisposeCountForTesting);
                Assert.False(oldOwner.ExecutionStartedForTesting);
                await Eventually(() => oldLifetime.IsFrameDisposedForTesting);
                Assert.Throws<ObjectDisposedException>(() => _ = oldReference.Frame);
                Assert.Equal(1, oldOwner.DisposeCountForTesting);
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_LegacyOperationCaptureRendersSameInstanceAfterRetire()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            // Low-level legacy operation lifetime, not the composition selection.
            var control = new MapControl { DirectAdapterFramesForTesting = true };
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            FrameDrawOperation? presentation = null;
            var sink = new CapturingCustomSink();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 0),
                    new MapViewport(64, 64, 1));
                model.SetContent(CreatePixelContent("captured-presentation", "#ff0000", "capture-credit").Content);
                control.CustomSinkForTesting = sink.Accept;
                await model.StartAsync();
                await Eventually(() =>
                    sink.AcceptCount > 0 && control.AdapterFrameLifetimeForTesting is not null);
                control.CustomSinkForTesting = null;
                var acceptedIdentity = control.AdapterFrameIdentityForTesting;
                presentation = sink.TakeSingle();
                Assert.Equal(1, sink.CapturedCount);
                var lifetime = Assert.IsType<AcceptedFrameLifetime>(presentation.AcceptedFrameLifetimeForTesting);
                var presentationReference = Assert.IsType<AcceptedFrameReference>(
                    presentation.AcceptedFrameReferenceForTesting);
                Assert.False(presentation.ExecutionStartedForTesting);
                Assert.Equal(2, lifetime.ReferenceCountForTesting);
                Assert.Equal(0, lifetime.BaseDisposeCountForTesting);
                Assert.False(lifetime.IsFrameDisposedForTesting);
                Assert.Same(lifetime.Frame, presentationReference.Frame);
                Assert.Equal(acceptedIdentity, control.AdapterFrameIdentityForTesting);

                await model.StopAsync();
                await Eventually(() => lifetime.ReferenceCountForTesting == 1);
                Assert.False(presentation.ExecutionStartedForTesting);
                Assert.Equal(1, lifetime.ReferenceCountForTesting);
                Assert.Equal(0, lifetime.BaseDisposeCountForTesting);
                Assert.False(lifetime.IsFrameDisposedForTesting);

                using var feature = new InjectedSkiaFeature(64, 64, 1);
                using (var before = feature.Snapshot())
                {
                    Assert.True(ContainsColor(before, IsSentinel));
                    Assert.False(ContainsColor(before, IsRed));
                }
                presentation.RenderForTesting(feature);
                using (var after = feature.SnapshotAfterLeasesReleased())
                    Assert.True(ContainsColor(after, IsRed));
                Assert.True(feature.LeaseCount > 0);
                Assert.Equal(feature.LeaseCount, feature.LeaseDisposeCount);

                Assert.True(presentation.ExecutionStartedForTesting);
                Assert.Equal(0, presentation.DisposeCountForTesting);
                Assert.Equal(1, lifetime.ReferenceCountForTesting);
                Assert.Equal(0, lifetime.BaseDisposeCountForTesting);
                Assert.False(lifetime.IsFrameDisposedForTesting);

                presentation.Dispose();
                Assert.Equal(1, presentation.DisposeCountForTesting);
                Assert.Equal(0, lifetime.ReferenceCountForTesting);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
                Assert.True(lifetime.IsFrameDisposedForTesting);
                feature.Dispose();
                Assert.Equal(1, feature.SurfaceDisposeCountForTesting);
            }
            finally
            {
                control.CustomSinkForTesting = null;
                presentation?.Dispose();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_LegacyOperationRenderDisposeRaceReleasesPresentationAfterRender()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl { DirectAdapterFramesForTesting = true };
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            FrameDrawOperation? presentation = null;
            Task? renderTask = null;
            Task? disposeTask = null;
            var sink = new CapturingCustomSink();
            var renderEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRender = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 0),
                    new MapViewport(64, 64, 1));
                model.SetContent(CreatePixelContent(
                    "captured-presentation-race",
                    "#ff0000",
                    "race-credit").Content);
                control.CustomSinkForTesting = sink.Accept;
                await model.StartAsync();
                await Eventually(() =>
                    sink.AcceptCount > 0 && control.AdapterFrameLifetimeForTesting is not null);
                control.CustomSinkForTesting = null;

                presentation = sink.TakeSingle();
                var lifetime = Assert.IsType<AcceptedFrameLifetime>(presentation.AcceptedFrameLifetimeForTesting);
                Assert.Equal(2, lifetime.ReferenceCountForTesting);
                Assert.False(presentation.ExecutionStartedForTesting);

                // Retire the accepted owner while the compositor still holds
                // the exact operation captured through the production sink.
                await model.StopAsync();
                await Eventually(() => lifetime.ReferenceCountForTesting == 1);
                Assert.Equal(0, lifetime.BaseDisposeCountForTesting);
                Assert.False(lifetime.IsFrameDisposedForTesting);

                presentation.BeforeRenderForTesting = () =>
                {
                    renderEntered.TrySetResult(true);
                    releaseRender.Task.GetAwaiter().GetResult();
                };
                presentation.BeforeDisposeLockForTesting = () => disposeEntered.TrySetResult(true);

                using var feature = new InjectedSkiaFeature(64, 64, 1);
                using (var before = feature.Snapshot())
                {
                    Assert.True(ContainsColor(before, IsSentinel));
                    Assert.False(ContainsColor(before, IsRed));
                }

                renderTask = Task.Run(() => presentation.RenderForTesting(feature));
                await renderEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(renderTask.IsCompleted);

                disposeTask = Task.Run(presentation.Dispose);
                await disposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(50);
                Assert.False(disposeTask.IsCompleted);
                Assert.Equal(1, lifetime.ReferenceCountForTesting);
                Assert.Equal(0, lifetime.BaseDisposeCountForTesting);

                releaseRender.TrySetResult(true);
                await Task.WhenAll(renderTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(5));

                using (var after = feature.SnapshotAfterLeasesReleased())
                    Assert.True(ContainsColor(after, IsRed));
                Assert.True(presentation.ExecutionStartedForTesting);
                Assert.Equal(1, presentation.DisposeCountForTesting);
                Assert.Equal(0, lifetime.ReferenceCountForTesting);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
                Assert.True(lifetime.IsFrameDisposedForTesting);

                // The compositor may issue a duplicate Dispose after the
                // race; it must not release the presentation ref twice.
                presentation.Dispose();
                Assert.Equal(1, presentation.DisposeCountForTesting);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
                Assert.Equal(1, feature.LeaseCount);
                Assert.Equal(feature.LeaseCount, feature.LeaseDisposeCount);
            }
            finally
            {
                releaseRender.TrySetResult(true);
                if (renderTask is not null)
                {
                    try { await renderTask.WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch { }
                }
                if (disposeTask is not null)
                {
                    try { await disposeTask.WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch { }
                }
                if (presentation is not null)
                {
                    presentation.BeforeRenderForTesting = null;
                    presentation.BeforeDisposeLockForTesting = null;
                    presentation.Dispose();
                }
                control.CustomSinkForTesting = null;
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_AttributionSnapshotHandlersContinueAfterThrowingHandler()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 0),
                    new MapViewport(64, 64, 1));
                var ordered = new List<string>();
                control.AttributionSnapshotChanged += (_, _) => ordered.Add("first");
                control.AttributionSnapshotChanged += (_, _) =>
                    throw new InvalidOperationException("isolated attribution callback");
                control.AttributionSnapshotChanged += (_, _) => ordered.Add("last");

                control.SetCurrentAttributionForTesting(model.Snapshot.Attribution, deferNotification: false);

                Assert.Equal(new[] { "first", "last" }, ordered);
                Assert.IsType<InvalidOperationException>(control.AttributionFaultForTesting);
            }
            finally
            {
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_LegacyOperationNextFrameAdoptsNewHolderWhileOldReferenceRendersAfterRetire()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl { DirectAdapterFramesForTesting = true };
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            FrameDrawOperation? oldPresentation = null;
            var sink = new CapturingCustomSink();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 0),
                    new MapViewport(64, 64, 1));
                model.SetContent(CreatePixelContent("next-old-presentation", "#ff0000", "old-credit").Content);
                control.CustomSinkForTesting = sink.Accept;
                await model.StartAsync();
                await Eventually(() =>
                    sink.AcceptCount > 0 && control.AdapterFrameLifetimeForTesting is not null);
                control.CustomSinkForTesting = null;
                var oldIdentity = control.AdapterFrameIdentityForTesting;
                oldPresentation = sink.TakeSingle();
                Assert.Equal(1, sink.CapturedCount);
                var oldLifetime = Assert.IsType<AcceptedFrameLifetime>(
                    oldPresentation.AcceptedFrameLifetimeForTesting);
                Assert.False(oldPresentation.ExecutionStartedForTesting);
                Assert.Equal(2, oldLifetime.ReferenceCountForTesting);
                Assert.Equal(0, oldLifetime.BaseDisposeCountForTesting);
                Assert.False(oldLifetime.IsFrameDisposedForTesting);
                Assert.Equal(oldIdentity, control.AdapterFrameIdentityForTesting);

                var replacement = CreatePixelContent(
                    "next-new-presentation",
                    "#0000ff",
                    "new-credit");
                var replacementRevision = model.SetContent(replacement.Content);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == replacementRevision;
                });

                var newOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                var newLifetime = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);
                Assert.NotSame(oldLifetime, newLifetime);
                Assert.NotSame(oldPresentation, newOwner);
                Assert.Equal(replacementRevision, control.AdapterFrameIdentityForTesting!.Value.SnapshotRevision);
                Assert.False(newOwner.ExecutionStartedForTesting);
                using (var replacementFrame = window.CaptureRenderedFrame())
                using (var replacementBitmap = Decode(replacementFrame))
                    Assert.True(ContainsColor(replacementBitmap, IsBlue));

                // The replacement commit must release only the old owner.
                // The captured presentation reference keeps the old frame
                // alive independently of the new accepted holder.
                await Eventually(() => oldLifetime.ReferenceCountForTesting == 1);
                Assert.Equal(1, oldLifetime.ReferenceCountForTesting);
                Assert.Equal(0, oldLifetime.BaseDisposeCountForTesting);
                Assert.False(oldLifetime.IsFrameDisposedForTesting);
                Assert.False(oldPresentation.ExecutionStartedForTesting);

                // Stop only after the replacement has been accepted.  This
                // prevents a new candidate from racing the explicit replay
                // while preserving the already-observed replacement swap.
                await model.StopAsync();
                Assert.Equal(1, oldLifetime.ReferenceCountForTesting);
                Assert.Equal(0, oldLifetime.BaseDisposeCountForTesting);
                Assert.False(oldLifetime.IsFrameDisposedForTesting);
                Assert.False(oldPresentation.ExecutionStartedForTesting);

                using var feature = new InjectedSkiaFeature(64, 64, 1);
                using (var before = feature.Snapshot())
                {
                    Assert.True(ContainsColor(before, IsSentinel));
                    Assert.False(ContainsColor(before, IsRed));
                }
                oldPresentation.RenderForTesting(feature);
                using (var after = feature.SnapshotAfterLeasesReleased())
                    Assert.True(ContainsColor(after, IsRed));
                Assert.True(feature.LeaseCount > 0);
                Assert.Equal(feature.LeaseCount, feature.LeaseDisposeCount);

                Assert.True(oldPresentation.ExecutionStartedForTesting);
                Assert.Equal(0, oldPresentation.DisposeCountForTesting);
                Assert.Equal(1, oldLifetime.ReferenceCountForTesting);
                Assert.Equal(0, oldLifetime.BaseDisposeCountForTesting);
                Assert.False(oldLifetime.IsFrameDisposedForTesting);

                oldPresentation.Dispose();
                Assert.Equal(1, oldPresentation.DisposeCountForTesting);
                Assert.Equal(0, oldLifetime.ReferenceCountForTesting);
                Assert.Equal(1, oldLifetime.BaseDisposeCountForTesting);
                Assert.True(oldLifetime.IsFrameDisposedForTesting);
                feature.Dispose();
                Assert.Equal(1, feature.SurfaceDisposeCountForTesting);
            }
            finally
            {
                control.CustomSinkForTesting = null;
                oldPresentation?.Dispose();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_LegacyOperationDisposeAfterRetireIsIdempotent()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl { DirectAdapterFramesForTesting = true };
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            FrameDrawOperation? presentation = null;
            var sink = new CapturingCustomSink();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 0),
                    new MapViewport(64, 64, 1));
                model.SetContent(CreatePixelContent("dispose-old-presentation", "#ff0000", "old-credit").Content);
                control.CustomSinkForTesting = sink.Accept;
                await model.StartAsync();
                await Eventually(() =>
                    sink.AcceptCount > 0 && control.AdapterFrameLifetimeForTesting is not null);
                control.CustomSinkForTesting = null;
                presentation = sink.TakeSingle();
                Assert.Equal(1, sink.CapturedCount);
                var lifetime = Assert.IsType<AcceptedFrameLifetime>(presentation.AcceptedFrameLifetimeForTesting);
                Assert.False(presentation.ExecutionStartedForTesting);
                Assert.Equal(2, lifetime.ReferenceCountForTesting);
                Assert.Equal(0, lifetime.BaseDisposeCountForTesting);

                var replacement = CreatePixelContent("dispose-new-presentation", "#0000ff", "new-credit");
                var replacementRevision = model.SetContent(replacement.Content);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == replacementRevision;
                });
                Assert.Equal(1, lifetime.ReferenceCountForTesting);
                Assert.Equal(0, lifetime.BaseDisposeCountForTesting);
                Assert.False(lifetime.IsFrameDisposedForTesting);
                Assert.False(presentation.ExecutionStartedForTesting);

                // Retire the now-replaced owner, but deliberately never call
                // Render on the captured production presentation operation.
                await model.StopAsync();
                Assert.False(presentation.ExecutionStartedForTesting);
                Assert.Equal(1, lifetime.ReferenceCountForTesting);
                Assert.Equal(0, lifetime.BaseDisposeCountForTesting);
                Assert.False(lifetime.IsFrameDisposedForTesting);

                presentation.Dispose();
                presentation.Dispose();
                Assert.False(presentation.ExecutionStartedForTesting);
                Assert.Equal(1, presentation.DisposeCountForTesting);
                Assert.Equal(0, lifetime.ReferenceCountForTesting);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
                Assert.True(lifetime.IsFrameDisposedForTesting);
            }
            finally
            {
                control.CustomSinkForTesting = null;
                presentation?.Dispose();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A1_U3_ThreeAcceptedReplacementsRetireEachOwnerAndBoundLifetime()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            var presentations = new List<PresentationPacket>();
            var presentationLifetimes = new List<AcceptedFrameLifetime>();

            void CaptureOnePerAcceptedLifetime(PresentationMessage message)
            {
                control.CompositionHandlerForTesting?.Apply(message);
                var lifetime = control.AdapterFrameLifetimeForTesting;
                if (message.Packet is null || lifetime is null
                    || presentationLifetimes.Any(existing => ReferenceEquals(existing, lifetime)))
                {
                    return;
                }

                presentationLifetimes.Add(lifetime);
                presentations.Add(message.Packet);
            }

            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 0),
                    new MapViewport(64, 64, 1));
                control.PresentationMessageSinkForTesting = CaptureOnePerAcceptedLifetime;

                var snapshots = new[]
                {
                    CreatePixelContent("u3-a", "#ff0000", "u3-a-credit"),
                    CreatePixelContent("u3-b", "#0000ff", "u3-b-credit"),
                    CreatePixelContent("u3-c", "#00ff00", "u3-c-credit"),
                    CreatePixelContent("u3-d", "#00ffff", "u3-d-credit"),
                };
                model.SetContent(snapshots[0].Content);
                await model.StartAsync();
                await Eventually(() => presentations.Count >= 1
                    && control.AdapterDrawOperationForTesting is FrameDrawOperation
                    && control.AdapterFrameLifetimeForTesting is not null);

                Assert.Single(presentations);
                var currentLifetime = Assert.IsType<AcceptedFrameLifetime>(
                    control.AdapterFrameLifetimeForTesting);
                Assert.Same(currentLifetime, presentationLifetimes[0]);
                Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                Assert.Equal(2, currentLifetime.ReferenceCountForTesting);

                for (var index = 1; index < snapshots.Length; index++)
                {
                    var previousLifetime = currentLifetime;
                    Assert.False(presentations[index - 1].Images.IsClosed);
                    Assert.Equal(2, previousLifetime.ReferenceCountForTesting);
                    Assert.False(previousLifetime.IsFrameDisposedForTesting);

                    var revision = model.SetContent(snapshots[index].Content);
                    var expectedPresentationCount = index + 1;
                    await Eventually(() => presentations.Count >= expectedPresentationCount
                        && control.AdapterFrameIdentityForTesting?.SnapshotRevision == revision
                        && control.AdapterDrawOperationForTesting is FrameDrawOperation
                        && control.AdapterFrameLifetimeForTesting is not null);

                    Assert.Equal(0, previousLifetime.ReferenceCountForTesting);
                    Assert.True(previousLifetime.IsRetiredForTesting);
                    Assert.True(previousLifetime.IsFrameDisposedForTesting);
                    Assert.Equal(1, previousLifetime.BaseDisposeCountForTesting);
                    Assert.True(presentations[index - 1].Images.IsClosed);
                    Assert.InRange(control.CompositionRegistryCountForTesting, 1, 2);

                    currentLifetime = Assert.IsType<AcceptedFrameLifetime>(
                        control.AdapterFrameLifetimeForTesting);
                    Assert.Same(currentLifetime, presentationLifetimes[index]);
                    Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                    Assert.Equal(2, currentLifetime.ReferenceCountForTesting);
                }

                var lastPresentation = presentations[^1];
                Assert.False(lastPresentation.Images.IsClosed);
                Assert.Equal(2, currentLifetime.ReferenceCountForTesting);

                await model.StopAsync();
                await Eventually(() => control.AdapterDrawOperationForTesting is null
                    && control.AdapterFrameLifetimeForTesting is null);
                Assert.Equal(0, currentLifetime.ReferenceCountForTesting);
                Assert.True(lastPresentation.Images.IsClosed);
                Assert.True(currentLifetime.IsFrameDisposedForTesting);
                Assert.Equal(1, currentLifetime.BaseDisposeCountForTesting);

                await control.DisposeAsync();
                await control.DisposeAsync();
                Assert.Equal(1, currentLifetime.BaseDisposeCountForTesting);
            }
            finally
            {
                control.PresentationMessageSinkForTesting = null;
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_ProductionTransferFailureRetainsOldOwnerAndCleansItOnNextAdmission()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            MapControl? secondControl = null;
            Window? secondWindow = null;
            MapModel? secondModel = null;
            var previousStageObserver = MapControl.AttributionRenderStageObserverForTesting;
            var transferFailure = new InvalidOperationException("production transfer failure");
            var observerFailure = new InvalidOperationException("transfer observer failure");
            var firstFailure = new TaskCompletionSource<TransferFailureObservation>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var laterFailure = new TaskCompletionSource<TransferFailureObservation>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = new Queue<TransferAttempt>();
            var observations = new List<TransferFailureObservation>();
            var observationGate = new object();
            long attemptSequence = 0;
            long baselineSequence = 0;
            var baselineEstablished = 0;
            var retryReleased = 0;
            var observerThrowRemaining = 1;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var first = CreatePixelContent("transfer-old", "#ff0000", "old-credit", tile: PixelLineTileAtY(4));
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(64, 64, 1));
                model.SetContent(first.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterDrawOperationForTesting is FrameDrawOperation;
                });

                var oldOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                var oldLifetime = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);
                var oldIdentity = control.AdapterFrameIdentityForTesting;
                var oldAttribution = control.CurrentAttribution;
                using (var oldFrame = window.CaptureRenderedFrame())
                using (var oldBitmap = Decode(oldFrame))
                {
                    Assert.True(ContainsColor(oldBitmap, static pixel => pixel == SKColors.Red),
                        "the accepted old frame must be observable before arming transfer failure");
                }

                control.TransferPresentationInjectionForTesting = operation =>
                {
                    var sequence = Interlocked.Increment(ref attemptSequence);
                    AcceptedFrameLifetime? lifetime = null;
                    try { lifetime = operation.AcceptedFrameLifetimeForTesting; }
                    catch { /* the observer will report a missing correlation */ }
                    lock (observationGate)
                    {
                        attempts.Enqueue(new TransferAttempt(sequence, operation, lifetime));
                    }

                    // Keep every candidate transfer blocked until the test
                    // explicitly clears this instance-local callback.  If a
                    // mutation forgets to clear it, the distinct exception
                    // makes the failed retry visible instead of accepting it.
                    if (Volatile.Read(ref retryReleased) != 0)
                        throw new InvalidOperationException("transfer injection was not cleared before retry");
                    throw transferFailure;
                };

                control.TransferFailureObserverForTesting = exception =>
                {
                    TransferAttempt? attempt = null;
                    lock (observationGate)
                    {
                        if (attempts.Count > 0) attempt = attempts.Dequeue();
                    }

                    var candidate = attempt?.Operation;
                    var candidateLifetime = attempt?.Lifetime;
                    var acceptedOwner = control.AdapterDrawOperationForTesting as FrameDrawOperation;
                    var acceptedLifetime = control.AdapterFrameLifetimeForTesting;
                    var observation = new TransferFailureObservation(
                        attempt?.Sequence ?? -1,
                        exception,
                        adapter.FaultForTesting,
                        candidate,
                        candidateLifetime,
                        candidate?.DisposeCountForTesting ?? -1,
                        candidateLifetime?.ReferenceCountForTesting ?? -1,
                        candidateLifetime?.BaseDisposeCountForTesting ?? -1,
                        candidateLifetime?.IsFrameDisposedForTesting ?? false,
                        control.AdapterFrameIdentityForTesting,
                        acceptedOwner,
                        acceptedLifetime,
                        acceptedOwner?.DisposeCountForTesting ?? -1,
                        acceptedLifetime?.ReferenceCountForTesting ?? -1,
                        acceptedLifetime?.BaseDisposeCountForTesting ?? -1,
                        acceptedLifetime?.IsFrameDisposedForTesting ?? true,
                        control.CurrentAttribution);
                    lock (observationGate) observations.Add(observation);
                    firstFailure.TrySetResult(observation);
                    if (Volatile.Read(ref baselineEstablished) != 0
                        && observation.Sequence > Volatile.Read(ref baselineSequence))
                    {
                        laterFailure.TrySetResult(observation);
                    }

                    // This intentionally throws once.  The adapter must absorb
                    // this non-fatal diagnostic failure without replacing the
                    // already-recorded transfer sentinel or escaping Render.
                    if (Interlocked.Exchange(ref observerThrowRemaining, 0) == 1)
                        throw observerFailure;
                };

                var failed = CreatePixelContent("transfer-failed", "#00ff00", "failed-credit", tile: PixelLineTileAtY(4));
                _ = model.SetContent(failed.Content);
                var firstObservation = await firstFailure.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(firstObservation.Sequence > 0);
                Assert.Same(transferFailure, firstObservation.Exception);
                Assert.Same(transferFailure, firstObservation.RecordedFault);

                Volatile.Write(ref baselineSequence, Volatile.Read(ref attemptSequence));
                Volatile.Write(ref baselineEstablished, 1);
                // Submit a distinct current-content snapshot to create an
                // explicit later session invalidation.  Reusing the same
                // content would be treated as an overlay-only update and
                // would not advance the session sequence.  The revision is
                // intentionally not used as a timing oracle; the observer
                // sequence is.
                var failedAgain = CreatePixelContent("transfer-failed-again", "#00ff00", "failed-credit-later", tile: PixelLineTileAtY(4));
                model.SetContent(failedAgain.Content);
                await Eventually(() =>
                {
                    if (laterFailure.Task.IsCompleted) return true;
                    using var explicitRetry = window.CaptureRenderedFrame();
                    return laterFailure.Task.IsCompleted;
                });
                var laterObservation = await laterFailure.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(laterObservation.Sequence > baselineSequence);

                TransferFailureObservation[] snapshots;
                lock (observationGate) snapshots = observations.ToArray();
                Assert.True(snapshots.Length >= 2);
                Assert.All(snapshots, observation =>
                {
                    Assert.Same(transferFailure, observation.Exception);
                    Assert.Same(transferFailure, observation.RecordedFault);
                    Assert.NotNull(observation.CandidateOperation);
                    Assert.NotNull(observation.CandidateLifetime);
                    Assert.Equal(1, observation.CandidateDisposeCount);
                    Assert.Equal(0, observation.CandidateReferenceCount);
                    Assert.Equal(1, observation.CandidateBaseDisposeCount);
                    Assert.True(observation.CandidateFrameDisposed);
                    Assert.Equal(oldIdentity, observation.AcceptedIdentity);
                    Assert.Same(oldOwner, observation.AcceptedOwner);
                    Assert.Same(oldLifetime, observation.AcceptedLifetime);
                    Assert.Equal(0, observation.AcceptedOwnerDisposeCount);
                    Assert.True(observation.AcceptedLifetimeReferenceCount > 0);
                    Assert.Equal(0, observation.AcceptedLifetimeBaseDisposeCount);
                    Assert.False(observation.AcceptedLifetimeDisposed);
                    Assert.Same(oldAttribution, observation.AcceptedAttribution);
                });

                Assert.Same(transferFailure, adapter.FaultForTesting);
                Assert.Equal(oldIdentity, control.AdapterFrameIdentityForTesting);
                Assert.Equal(0, oldOwner.DisposeCountForTesting);
                Assert.False(oldLifetime.IsFrameDisposedForTesting);

                using (var blockedFrame = window.CaptureRenderedFrame())
                using (var blockedBitmap = Decode(blockedFrame))
                {
                    Assert.True(ContainsColor(blockedBitmap, static pixel => pixel == SKColors.Red),
                        "the old accepted pixel must remain while retry is blocked");
                }

                secondControl = new MapControl();
                secondWindow = new Window { Width = 64, Height = 64, Content = secondControl };
                secondWindow.Show();
                var secondAdapter = secondControl.CreatePresentationAdapterForTesting();
                var second = CreatePixelContent("transfer-isolated", "#00ffff", "isolated-credit", tile: PixelLineTileAtY(4));
                secondModel = new MapModel(
                    secondAdapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(64, 64, 1));
                secondModel.SetContent(second.Content);
                await secondModel.StartAsync();
                await Eventually(() =>
                {
                    using var frame = secondWindow.CaptureRenderedFrame();
                    return secondControl.AdapterFrameIdentityForTesting is not null;
                });
                var secondLifetime = Assert.IsType<AcceptedFrameLifetime>(secondControl.AdapterFrameLifetimeForTesting);
                using (var secondFrame = secondWindow.CaptureRenderedFrame())
                using (var secondBitmap = Decode(secondFrame))
                {
                    Assert.True(ContainsColor(secondBitmap, static pixel => pixel == SKColors.Cyan),
                        "the second control must admit and render its own frame while the target is blocked");
                }
                lock (observationGate)
                {
                    Assert.DoesNotContain(observations,
                        observation => ReferenceEquals(observation.CandidateLifetime, secondLifetime));
                }

                Volatile.Write(ref retryReleased, 1);
                control.TransferPresentationInjectionForTesting = null;
                var recovered = CreatePixelContent("transfer-recovered", "#00ff00", "recovered-credit", tile: PixelLineTileAtY(4));
                var recoveredRevision = model.SetContent(recovered.Content);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == recoveredRevision;
                });

                Assert.Equal(1, oldOwner.DisposeCountForTesting);
                await Eventually(() => oldLifetime.IsFrameDisposedForTesting);
                Assert.Equal(recoveredRevision, control.AdapterFrameIdentityForTesting!.Value.SnapshotRevision);
                using (var recoveredFrame = window.CaptureRenderedFrame())
                using (var recoveredBitmap = Decode(recoveredFrame))
                {
                    Assert.True(ContainsColor(recoveredBitmap, static pixel => pixel == SKColors.Lime),
                        "the recovered frame must render its green line");
                }

                lock (observationGate)
                {
                    Assert.True(observations.Count >= 2);
                }

                var transferObservationCount = observations.Count;
                var nonTransferFault = new InvalidOperationException("non-transfer stage fault");
                MapControl.AttributionRenderStageObserverForTesting = stage =>
                {
                    if (stage == "map-labels") throw nonTransferFault;
                };
                var stageOnly = CreatePixelContent("transfer-stage-only", "#0000ff", "stage-credit", tile: PixelLineTileAtY(4));
                var stageOnlyRevision = model.SetContent(stageOnly.Content);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == stageOnlyRevision;
                });
                lock (observationGate)
                {
                    Assert.Equal(transferObservationCount, observations.Count);
                }
                Assert.Same(transferFailure, adapter.FaultForTesting);
            }
            finally
            {
                MapControl.AttributionRenderStageObserverForTesting = previousStageObserver;
                control.TransferPresentationInjectionForTesting = null;
                control.TransferFailureObserverForTesting = null;
                if (secondControl is not null)
                {
                    secondControl.TransferPresentationInjectionForTesting = null;
                    secondControl.TransferFailureObserverForTesting = null;
                }
                secondWindow?.Close();
                if (secondModel is not null) await secondModel.DisposeAsync();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
                if (secondControl is not null) await secondControl.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_LegacyRenderObserverKeepsTheFirstFaultAcrossMapAndAttributionStages()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            // Legacy single UI-pass observer contract. Composition and the UI
            // attribution host have no guaranteed cross-thread callback order.
            var control = new MapControl { DirectAdapterFramesForTesting = true };
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            var previousStageObserver = MapControl.AttributionRenderStageObserverForTesting;
            var stages = new List<string>();
            var first = new OperationCanceledException("first render callback");
            var second = new InvalidOperationException("second render callback");
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreatePixelContent("render-callbacks-old", "#ff0000", "render-credit-old");
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(64, 64, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameLifetimeForTesting is not null;
                });

                MapControl.AttributionRenderStageObserverForTesting = stage =>
                {
                    stages.Add(stage);
                    if (stage == "map-labels") throw first;
                    if (stage == "attribution") throw second;
                };
                var replacement = CreatePixelContent("render-callbacks-new", "#0000ff", "render-credit-new");
                var replacementRevision = model.SetContent(replacement.Content);
                await Eventually(() => adapter.AcceptedRevision == replacementRevision);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return stages.Contains("map-labels") && stages.Contains("attribution")
                        && ReferenceEquals(model.Snapshot.Attribution, control.CurrentAttribution);
                });

                Assert.Same(first, adapter.FaultForTesting);
                Assert.NotSame(second, adapter.FaultForTesting);
                Assert.Contains("map-labels", stages);
                Assert.Contains("attribution", stages);
                Assert.NotNull(control.AdapterFrameLifetimeForTesting);
                Assert.Same(model.Snapshot.Attribution, control.CurrentAttribution);
            }
            finally
            {
                MapControl.AttributionRenderStageObserverForTesting = previousStageObserver;
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_P9_2_SinkReentryKeepsAcceptedTupleAndDefersNextCandidate()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            var bObserved = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var bHandoffObserved = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var previousStageObserver = MapControl.AttributionRenderStageObserverForTesting;
            var enteredB = 0;
            var bSinkInvocationCount = 0;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(64, 64, 1));

                var initial = CreatePixelContent("reentry-a", "#ff0000", "credit-a");
                model.SetContent(initial.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is not null;
                });
                var acceptedALifetime = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);

                var replacement = CreatePixelContent("reentry-b", "#0000ff", "credit-b");
                ulong? replacementRevision = null;
                MapControl.AttributionRenderStageObserverForTesting = stage =>
                {
                    if (stage == "map-labels"
                        && replacementRevision is { } expected
                        && control.AdapterFrameIdentityForTesting?.SnapshotRevision == expected
                        && control.CurrentAttribution?.Entries.SingleOrDefault()?.DisplayText == "credit-b")
                    {
                        bHandoffObserved.TrySetResult(true);
                    }
                };
                replacementRevision = model.SetContent(replacement.Content);
                var deferred = CreatePixelContent("reentry-c", "#00ff00", "credit-c");

                control.PresentationMessageSinkForTesting = message =>
                {
                    if (message.Packet is null) return;
                    var transferredLifetime = control.AdapterFrameLifetimeForTesting;
                    if (adapter.SnapshotForTesting?.Revision != replacementRevision
                        || control.AdapterFrameIdentityForTesting?.SnapshotRevision != replacementRevision
                        || ReferenceEquals(transferredLifetime, acceptedALifetime))
                    {
                        return;
                    }
                    if (Interlocked.Increment(ref bSinkInvocationCount) != 1
                        || Interlocked.CompareExchange(ref enteredB, 1, 0) != 0)
                    {
                        bHandoffObserved.TrySetException(
                            new Xunit.Sdk.XunitException("accepted B was transferred more than once while its sink was active"));
                        return;
                    }

                    try
                    {
                        Assert.Equal(replacementRevision, control.AdapterFrameIdentityForTesting?.SnapshotRevision);
                        Assert.Same(replacement.Content, control.AdapterAcceptedSnapshotForTesting?.Content);
                        Assert.Same(replacement.Content, adapter.SnapshotForTesting?.Content);
                        Assert.Equal("credit-b", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);
                        Assert.Same(transferredLifetime, control.AdapterFrameLifetimeForTesting);

                        // Apply C synchronously while B is already linearized.  A
                        // nested render request must not admit C or recurse into
                        // the custom sink; the pending flag schedules C after B.
                        var deferredRevision = model.SetContent(deferred.Content);
                        Assert.Equal(deferredRevision, model.Snapshot.Revision);
                        adapter.ApplyAsync(model.Snapshot, CancellationToken.None)
                            .AsTask().GetAwaiter().GetResult();
                        using var nested = window.CaptureRenderedFrame();
                        using var nestedTarget = new RenderTargetBitmap(
                            new PixelSize(64, 64),
                            new Vector(96, 96));
                        using (var nestedContext = nestedTarget.CreateDrawingContext())
                        {
                            control.Render(nestedContext);
                        }
                        Assert.Equal(replacementRevision, control.AdapterFrameIdentityForTesting?.SnapshotRevision);
                        Assert.Same(replacement.Content, control.AdapterAcceptedSnapshotForTesting?.Content);
                        bObserved.TrySetResult(true);
                        bHandoffObserved.TrySetResult(true);
                    }
                    catch (Exception exception)
                    {
                        bObserved.TrySetException(exception);
                    }
                };

                await bObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await bHandoffObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == model.Snapshot.Revision
                        && control.CurrentAttribution?.Entries.SingleOrDefault()?.DisplayText == "credit-c";
                });

                Assert.Equal(model.Snapshot.Revision, control.AdapterFrameIdentityForTesting?.SnapshotRevision);
                Assert.Same(deferred.Content, control.AdapterAcceptedSnapshotForTesting?.Content);
                Assert.Equal("credit-c", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);
            }
            finally
            {
                MapControl.AttributionRenderStageObserverForTesting = previousStageObserver;
                control.PresentationMessageSinkForTesting = null;
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A2_U3_DetachActiveTransactionRetiresCandidateAndKeepsPreviousOwner()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            FrameDrawOperation? candidateOwner = null;
            PresentationPacket? candidatePresentation = null;
            AcceptedFrameLifetime? candidateLifetime = null;
            AcceptedFrameLifetime? previousLifetime = null;
            var detached = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = 0;

            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 0),
                    new MapViewport(64, 64, 1));
                var initial = CreatePixelContent("u3-detach-a", "#ff0000", "u3-detach-a-credit");
                var initialRevision = model.SetContent(initial.Content);
                await model.StartAsync();
                await Eventually(() => control.AdapterFrameIdentityForTesting?.SnapshotRevision == initialRevision);
                var previousOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                previousLifetime = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);

                var replacement = CreatePixelContent("u3-detach-b", "#0000ff", "u3-detach-b-credit");
                var replacementRevision = model.SetContent(replacement.Content);
                control.PresentationMessageSinkForTesting = message =>
                {
                    if (message.Packet is null || adapter.SnapshotForTesting?.Revision != replacementRevision
                        || control.AdapterFrameIdentityForTesting?.SnapshotRevision != replacementRevision
                        || ReferenceEquals(control.AdapterFrameLifetimeForTesting, previousLifetime)
                        || Interlocked.CompareExchange(ref entered, 1, 0) != 0)
                    {
                        return;
                    }

                    try
                    {
                        candidatePresentation = message.Packet;
                        candidateOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                        candidateLifetime = Assert.IsType<AcceptedFrameLifetime>(
                            control.AdapterFrameLifetimeForTesting);
                        adapter.SetAttached(false);
                        detached.TrySetResult(true);
                    }
                    catch (Exception exception)
                    {
                        detached.TrySetException(exception);
                    }
                };

                await detached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(adapter.IsAttachedForTesting);
                Assert.Same(previousOwner, control.AdapterDrawOperationForTesting);
                Assert.Same(previousLifetime, control.AdapterFrameLifetimeForTesting);
                Assert.Null(control.AdapterOverlayOperationForTesting);
                Assert.Equal(0, previousOwner.DisposeCountForTesting);
                Assert.Equal(1, candidateOwner!.DisposeCountForTesting);
                // Permanent End closes queued, not-yet-leased packets too.
                // Retained A's owner survives the transaction rollback, while
                // B has no render lease and is released exactly once.
                Assert.Null(control.CompositionHandlerForTesting);
                Assert.True(candidatePresentation!.Images.IsClosed);
                Assert.Null(candidatePresentation.Images.TryAcquire());
                Assert.NotNull(candidateLifetime);
                Assert.Equal(0, candidateLifetime.ReferenceCountForTesting);
                Assert.True(candidateLifetime.IsFrameDisposedForTesting);
                Assert.Equal(1, candidateLifetime.BaseDisposeCountForTesting);
            }
            finally
            {
                control.PresentationMessageSinkForTesting = null;
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A4_P9_2_SinkTerminalContentNullWinsRegardlessOfOuterOutcome(bool throwAfterTerminal)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            var terminalObserved = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var postTerminalStateObserved = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var bEntered = 0;
            FrameDrawOperation? initialOwner = null;
            AcceptedFrameLifetime? initialLifetime = null;
            FrameDrawOperation? candidateOwner = null;
            var previousOverlayObserver = OverlayDrawOperation.RenderStageObserverForTesting;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(64, 64, 1));
                var initial = CreatePixelContent("terminal-a", "#ff0000", "credit-a");
                model.SetContent(initial.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is not null;
                });
                initialOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                initialLifetime = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);

                var replacement = CreatePixelContent("terminal-b", "#0000ff", "credit-b");
                var replacementRevision = model.SetContent(replacement.Content);
                model.ReplaceOverlays([
                    new MapMarker(
                        "terminal-b-overlay",
                        new LngLat(1, 1),
                        new MapOverlayColor(40, 40, 220, 255),
                        diameter: 8),
                ]);
                replacementRevision = model.Snapshot.Revision;
                OverlayDrawOperation.RenderStageObserverForTesting = _ =>
                    terminalObserved.TrySetException(
                        new Xunit.Sdk.XunitException("terminal content rendered a stale adapter overlay"));
                control.PresentationMessageSinkForTesting = message =>
                {
                    if (adapter.SnapshotForTesting?.Revision != replacementRevision
                        || Interlocked.CompareExchange(ref bEntered, 1, 0) != 0)
                    {
                        return;
                    }

                    try
                    {
                        candidateOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                        var terminalRevision = model.SetContent(null);
                        adapter.ApplyAsync(model.Snapshot, CancellationToken.None)
                            .AsTask().GetAwaiter().GetResult();
                        Assert.Equal(terminalRevision, model.Snapshot.Revision);
                        Assert.Null(control.AdapterDrawOperationForTesting);
                        Assert.Null(control.AdapterOverlayOperationForTesting);
                        Assert.Empty(control.CurrentAttribution?.Entries ?? Array.Empty<AttributionEntry>());
                        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            try
                            {
                                Assert.Null(control.AdapterDrawOperationForTesting);
                                Assert.Null(control.AdapterOverlayOperationForTesting);
                                Assert.Null(control.AdapterAcceptedSnapshotForTesting);
                                Assert.Null(control.AdapterFrameIdentityForTesting);
                                Assert.Empty(control.CurrentAttribution?.Entries ?? Array.Empty<AttributionEntry>());
                                postTerminalStateObserved.TrySetResult(true);
                            }
                            catch (Exception exception)
                            {
                                postTerminalStateObserved.TrySetException(exception);
                            }
                        });
                        if (throwAfterTerminal)
                        {
                            terminalObserved.TrySetResult(true);
                            throw new InvalidOperationException("outer terminal transfer fault");
                        }
                        terminalObserved.TrySetResult(true);
                    }
                    catch (Exception exception) when (!throwAfterTerminal
                        || !string.Equals(exception.Message, "outer terminal transfer fault", StringComparison.Ordinal))
                    {
                        terminalObserved.TrySetException(exception);
                    }
                };

                await terminalObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Null(control.AdapterDrawOperationForTesting);
                Assert.Null(control.AdapterOverlayOperationForTesting);
                Assert.Null(control.AdapterAcceptedSnapshotForTesting);
                Assert.Null(control.AdapterFrameIdentityForTesting);
                Assert.Equal(1, initialOwner!.DisposeCountForTesting);
                Assert.True(initialLifetime!.IsRetiredForTesting);
                Assert.Equal(1, candidateOwner!.DisposeCountForTesting);
                await postTerminalStateObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => control.AdapterDrawOperationForTesting is null
                    && control.AdapterOverlayOperationForTesting is null
                    && control.CurrentAttribution is { Entries.Count: 0 });
                Assert.Null(control.AdapterAcceptedSnapshotForTesting);
                Assert.Null(control.AdapterFrameIdentityForTesting);
            }
            finally
            {
                OverlayDrawOperation.RenderStageObserverForTesting = previousOverlayObserver;
                control.PresentationMessageSinkForTesting = null;
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_P9_2_TransferHookDesiredUpdateRejectsStaleCandidateAndRetriesLatest()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            var observed = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var hookEntered = 0;
            var replacement = CreatePixelContent("hook-b", "#0000ff", "credit-b");
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(64, 64, 1));
                var initial = CreatePixelContent("hook-a", "#ff0000", "credit-a");
                model.SetContent(initial.Content);
                model.AddOverlay(new MapMarker(
                    "hook-a-overlay",
                    new LngLat(0, 0),
                    new MapOverlayColor(220, 40, 40, 255),
                    diameter: 8));
                await model.StartAsync();
                var initialRevision = model.Snapshot.Revision;
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == initialRevision
                        && control.AdapterOverlayOperationForTesting is not null;
                });
                replacement.Sources[0].HoldAllTiles();
                var replacementRevision = checked(model.Snapshot.Revision + 2);
                var deferred = CreatePixelContent("hook-c", "#00ff00", "credit-c");
                adapter.SetAttached(false);
                var contentRevision = model.SetContent(replacement.Content);
                Assert.Equal(replacementRevision - 1, contentRevision);
                var finalReplacementRevision = model.ReplaceOverlays([
                    new MapMarker(
                        "hook-b-overlay",
                        new LngLat(1, 1),
                        new MapOverlayColor(40, 40, 220, 255),
                        diameter: 8),
                ]);
                Assert.Equal(replacementRevision, finalReplacementRevision);
                await Eventually(() => adapter.SnapshotForTesting?.Revision == replacementRevision);
                await Eventually(() => replacement.Sources[0].GatedFetches > 0);
                control.TransferPresentationInjectionForTesting = operation =>
                {
                    if (adapter.SnapshotForTesting?.Revision != replacementRevision
                        || Interlocked.CompareExchange(ref hookEntered, 1, 0) != 0)
                    {
                        return;
                    }

                    try
                    {
                        var deferredRevision = model.SetContent(deferred.Content);
                        model.ReplaceOverlays([
                            new MapMarker(
                                "hook-c-overlay",
                                new LngLat(2, 2),
                                new MapOverlayColor(40, 220, 40, 255),
                                diameter: 8),
                        ]);
                        deferredRevision = model.Snapshot.Revision;
                        adapter.ApplyAsync(model.Snapshot, CancellationToken.None)
                            .AsTask().GetAwaiter().GetResult();
                        Assert.Equal(initialRevision, control.AdapterFrameIdentityForTesting?.SnapshotRevision);
                        Assert.Equal("credit-a", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);
                        control.TransferPresentationInjectionForTesting = null;
                        observed.TrySetResult(true);
                        Assert.Equal(deferredRevision, model.Snapshot.Revision);
                    }
                    catch (Exception exception)
                    {
                        observed.TrySetException(exception);
                    }
                };
                adapter.SetAttached(true);
                // Prove that an early compositor pass cannot transfer while
                // the replacement tile is held. Releasing it then exercises
                // the normal source-progress invalidation and later pass.
                using (var earlyTarget = new RenderTargetBitmap(
                           new PixelSize(64, 64),
                           new Vector(96, 96)))
                {
                    using var earlyContext = earlyTarget.CreateDrawingContext();
                    control.Render(earlyContext);
                }
                Assert.Equal(0, Volatile.Read(ref hookEntered));
                replacement.Sources[0].ReleaseHeldTile();
                await Eventually(() =>
                {
                    if (observed.Task.IsCompleted) return true;
                    using var renderTarget = new RenderTargetBitmap(
                        new PixelSize(64, 64),
                        new Vector(96, 96));
                    using var renderContext = renderTarget.CreateDrawingContext();
                    control.Render(renderContext);
                    return observed.Task.IsCompleted;
                });
                await observed.Task;
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == model.Snapshot.Revision
                        && control.CurrentAttribution?.Entries.SingleOrDefault()?.DisplayText == "credit-c";
                });
                Assert.Equal(model.Snapshot.Revision, control.AdapterFrameIdentityForTesting?.SnapshotRevision);
                Assert.Same(deferred.Content, control.AdapterAcceptedSnapshotForTesting?.Content);
                Assert.Equal("credit-c", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);
            }
            finally
            {
                replacement.Sources[0].ReleaseHeldTile();
                control.TransferPresentationInjectionForTesting = null;
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_P9_2_SinkFailureRollsBackEveryAcceptedColumnAndAttributionQueue()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            var failed = new TaskCompletionSource<PresentationPacket>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var enteredB = 0;
            var transferFailure = new InvalidOperationException("atomic sink failure");
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(64, 64, 1));
                var initial = CreatePixelContent("rollback-a", "#ff0000", "credit-a");
                var initialRevision = model.SetContent(initial.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == initialRevision;
                });
                var oldOperation = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                var oldLifetime = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);
                var oldAttribution = control.CurrentAttribution;
                var oldQueue = control.AttributionNotificationCountForTesting;
                var oldDepth = control.AttributionCommitDepthForTesting;
                FrameDrawOperation? candidateOwner = null;

                var replacement = CreatePixelContent("rollback-b", "#0000ff", "credit-b");
                var replacementRevision = model.SetContent(replacement.Content);
                control.PresentationMessageSinkForTesting = message =>
                {
                    if (message.Packet is null || adapter.SnapshotForTesting?.Revision != replacementRevision
                        || control.AdapterFrameIdentityForTesting?.SnapshotRevision != replacementRevision
                        || Interlocked.CompareExchange(ref enteredB, 1, 0) != 0)
                    {
                        return;
                    }

                    Assert.Equal(replacementRevision, control.AdapterFrameIdentityForTesting?.SnapshotRevision);
                    Assert.Same(replacement.Content, control.AdapterAcceptedSnapshotForTesting?.Content);
                    candidateOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
                    Assert.NotSame(oldOperation, candidateOwner);
                    failed.TrySetResult(message.Packet);
                    throw transferFailure;
                };

                var candidateOperation = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => control.AdapterFrameIdentityForTesting?.SnapshotRevision == initialRevision);
                Assert.Same(oldOperation, control.AdapterDrawOperationForTesting);
                Assert.Same(oldLifetime, control.AdapterFrameLifetimeForTesting);
                Assert.Same(oldAttribution, control.CurrentAttribution);
                // Rollback restores the visible accepted tuple only; desired
                // adapter state remains on the failed B snapshot.
                Assert.Same(replacement.Content, adapter.SnapshotForTesting?.Content);
                Assert.Equal(oldQueue, control.AttributionNotificationCountForTesting);
                Assert.Equal(oldDepth, control.AttributionCommitDepthForTesting);
                Assert.True(candidateOperation.Images.IsClosed);
                Assert.Null(candidateOperation.Images.TryAcquire());
                Assert.Equal(1, candidateOwner!.DisposeCountForTesting);

                control.PresentationMessageSinkForTesting = null;
                var recovered = CreatePixelContent("rollback-c", "#00ff00", "credit-c");
                var recoveredRevision = model.SetContent(recovered.Content);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.SnapshotRevision == recoveredRevision
                        && control.CurrentAttribution?.Entries.SingleOrDefault()?.DisplayText == "credit-c";
                });
                Assert.Same(recovered.Content, control.AdapterAcceptedSnapshotForTesting?.Content);
            }
            finally
            {
                control.PresentationMessageSinkForTesting = null;
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_ViewportFeedbackEmitsOnlyForAChangedAcceptedOrTentativeValue()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 80, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("s");
                await using var model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(100, 80, 1));
                var events = new List<MapViewportRequestedEventArgs>();
                adapter.ViewportRequested += (_, args) => events.Add(args);
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                events.Clear();
                var initialSequence = adapter.InputSequenceForTesting;

                control.Arrange(new Rect(0, 0, 100, 80));
                control.Arrange(new Rect(0, 0, 100, 80));
                Assert.Empty(events);
                Assert.Equal(initialSequence, adapter.InputSequenceForTesting);

                control.Arrange(new Rect(0, 0, 120, 90));
                Assert.Single(events);
                Assert.Equal(new MapViewport(120, 90, 1), events[0].Viewport);
                var changedSequence = adapter.InputSequenceForTesting;
                control.Arrange(new Rect(0, 0, 120, 90));
                Assert.Single(events);
                Assert.Equal(changedSequence, adapter.InputSequenceForTesting);

                Assert.True(adapter.RequestViewport(new MapViewport(120, 90, 1.5)));
                Assert.Equal(2, events.Count);
                Assert.False(adapter.RequestViewport(new MapViewport(120, 90, 1.5)));
                Assert.Equal(2, events.Count);

                adapter.SetAttached(false);
                Assert.False(adapter.RequestViewport(new MapViewport(130, 95, 1.5)));
                Assert.Equal(2, events.Count);
                adapter.SetAttached(true);
                control.UpdatePresentationViewportForTesting(new SizeD(120, 90), 1.5);
                Assert.Equal(2, events.Count);
                var reattachSequence = adapter.InputSequenceForTesting;
                control.UpdatePresentationViewportForTesting(new SizeD(130, 95), 1.5);
                Assert.Equal(3, events.Count);
                Assert.Equal(reattachSequence + 1, adapter.InputSequenceForTesting);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(0.5, 0.25)]
    [InlineData(-2.0, -0.5)]
    public async Task A5_AdapterWheelKeepsMagnitudeAndOffCenterAnchor(double delta, double expected)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 240, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 240, 1));
            try
            {
                model.SetContent(CreateContent("s").Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                var before = model.Snapshot;
                var sequence = adapter.InputSequenceForTesting;
                var anchor = new Point(111, 73);
                window.MouseWheel(anchor, new Vector(0, delta));
                if (delta == 0.5)
                {
                    Assert.Equal(sequence, adapter.InputSequenceForTesting);
                    Assert.Same(before, model.Snapshot);
                    window.MouseWheel(anchor, new Vector(0, delta));
                }
                Assert.Equal(sequence + 1, adapter.InputSequenceForTesting);
                var after = model.Snapshot;
                Assert.Equal(before.Camera.Zoom + expected, after.Camera.Zoom);
                var pointer = new ScreenPoint(anchor.X, anchor.Y);
                var a = new ScreenProjector(MapInputInteraction.SnapshotViewport(before)).Unproject(pointer);
                var b = new ScreenProjector(MapInputInteraction.SnapshotViewport(after)).Unproject(pointer);
                Assert.InRange(Math.Abs(a.X - b.X), 0, 1e-7);
                Assert.InRange(Math.Abs(a.Y - b.Y), 0, 1e-7);
            }
            finally { window.Close(); await control.DisposeAsync(); }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task LiveWheelFractionDoesNotSubmitAndNormalReleaseKeepsOnlyPostPressRemainder() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 240, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2),
                new MapViewport(320, 240, 1));
            try
            {
                model.SetContent(CreateContent("s").Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                var point = new Point(111, 73);
                var sequence = adapter.InputSequenceForTesting;
                var before = model.Snapshot;
                var image = control.CompositionPacketForTesting;
                var qualification = WheelEarlyInput(control);

                Assert.True(control.ApplyWheelForTesting(0.99, point));
                Assert.Equal(sequence, adapter.InputSequenceForTesting);
                Assert.Same(before, model.Snapshot);
                Assert.Same(image, control.CompositionPacketForTesting);
                Assert.Equal(qualification, WheelEarlyInput(control));

                window.MouseDown(point, MouseButton.Left);
                Assert.True(control.ApplyWheelForTesting(0.6, point));
                Assert.Equal(sequence, adapter.InputSequenceForTesting);
                window.MouseUp(point, MouseButton.Left);
                var afterReleaseSequence = adapter.InputSequenceForTesting;
                Assert.Equal(before.Camera, model.Snapshot.Camera);
                Assert.True(control.ApplyWheelForTesting(0.5, point));
                Assert.Equal(afterReleaseSequence + 1, adapter.InputSequenceForTesting);
                Assert.Equal(2.25, model.Snapshot.Camera.Zoom);
            }
            finally { window.Close(); await control.DisposeAsync(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_SamePositionDragStillSubmitsAndReleaseEndsAfterTheLastRequest()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 240, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 240, 1));
            try
            {
                model.SetContent(CreateContent("s").Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                var events = new List<(bool Panning, object Epoch)>();
                adapter.CameraRequested += (_, _) => events.Add((control.IsPanningForTesting, control.PanInteractionEpochForTesting));
                var point = new Point(111, 73);
                var oldEpoch = control.PanInteractionEpochForTesting;
                window.MouseDown(point, MouseButton.Left);
                var epoch = control.PanInteractionEpochForTesting;
                Assert.NotSame(oldEpoch, epoch);
                Assert.True(control.IsPanningForTesting);
                ControlField("_panPreviewMovementDisabled").SetValue(control, true);
                window.MouseMove(point);
                Assert.Equal((true, epoch), Assert.Single(events));
                events.Clear();
                window.MouseUp(point, MouseButton.Left);
                Assert.Equal((true, epoch), Assert.Single(events));
                Assert.False(control.IsPanningForTesting);
                Assert.Same(epoch, control.PanInteractionEpochForTesting);
            }
            finally { window.Close(); await control.DisposeAsync(); }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_ActualPointerWheelAndLifecycleSuppressionUseOneAdapterSequence()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 100, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("s");
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(100, 100, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                var cameraEvents = new List<MapCameraRequestedEventArgs>();
                adapter.CameraRequested += (_, args) => cameraEvents.Add(args);
                var before = adapter.InputSequenceForTesting;

                window.MouseWheel(new Point(50, 50), new Vector(0, 1));
                var wheelSequence = adapter.InputSequenceForTesting;
                Assert.Equal(before + 1, wheelSequence);
                Assert.Equal(1.25, model.Snapshot.Camera.Zoom);
                window.MouseDown(new Point(50, 50), MouseButton.Left);
                window.MouseMove(new Point(55, 60));
                window.MouseUp(new Point(55, 60), MouseButton.Left);
                Assert.NotEmpty(cameraEvents);
                var sequences = new[] { wheelSequence }
                    .Concat(cameraEvents.Select(static item => item.InputSequence)).ToArray();
                Assert.Equal(before + (ulong)sequences.Length, adapter.InputSequenceForTesting);
                Assert.Equal(sequences.Order().ToArray(), sequences);

                await model.StopAsync();
                var stoppedSequence = adapter.InputSequenceForTesting;
                window.MouseWheel(new Point(50, 50), new Vector(0, 1));
                control.Center = new LngLat(2, 2);
                Assert.Equal(stoppedSequence, adapter.InputSequenceForTesting);

                adapter.SetAttached(false);
                control.Center = new LngLat(3, 3);
                Assert.Equal(stoppedSequence, adapter.InputSequenceForTesting);
                await adapter.DisposeAsync();
                control.Center = new LngLat(4, 4);
                Assert.Equal(stoppedSequence, adapter.InputSequenceForTesting);
                Assert.Equal(MapPresentationMode.AdapterVacant, control.PresentationModeForTesting);
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanPreview_MovesAcceptedPixelsBeforeSubmittingFinalCamera()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var clock = new InertiaClock();
            var control = new MapControl(animationFrameScheduler: null, coordinatorOptions: null, timeProvider: clock);
            // Keep colored edges of attribution text from being counted as part of the red line.
            control.AttributionDisplayMode = AttributionDisplayMode.HostProvided;
            var window = new Window { Width = 64, Height = 64, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreatePixelContent("pan-preview", "#ff0000", "pan-credit");
                model = new MapModel(
                    adapter,
                    new MapCamera(new LngLat(0, 0), 0),
                    new MapViewport(64, 64, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    return control.AdapterFrameLifetimeForTesting is not null
                        && ContainsColor(pixels, IsRed);
                });

                using var beforeFrame = window.CaptureRenderedFrame();
                using var before = Decode(beforeFrame);
                var initialRow = RedRowCenterAtX(before, 32);
                var initialSequence = adapter.InputSequenceForTesting;

                window.MouseDown(new Point(32, 32), MouseButton.Left);
                window.MouseMove(new Point(32, 40));
                Assert.True(control.PanPreviewActiveForTesting);
                using var firstFrame = window.CaptureRenderedFrame();
                using var first = Decode(firstFrame);
                Assert.InRange(RedRowCenterAtX(first, 32) - initialRow, 7, 9);
                Assert.Equal(initialSequence, adapter.InputSequenceForTesting);

                window.MouseMove(new Point(32, 48));
                using var secondFrame = window.CaptureRenderedFrame();
                using var second = Decode(secondFrame);
                Assert.InRange(RedRowCenterAtX(second, 32) - initialRow, 15, 17);
                Assert.Equal(initialSequence, adapter.InputSequenceForTesting);

                clock.Advance(170);
                window.MouseUp(new Point(32, 48), MouseButton.Left);
                Assert.Equal(initialSequence + 1, adapter.InputSequenceForTesting);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.PanPreviewActiveForTesting
                        && adapter.AcceptedRevision == model.Snapshot.Revision;
                });
                using var finalFrame = window.CaptureRenderedFrame();
                using var final = Decode(finalFrame);
                Assert.InRange(RedRowCenterAtX(final, 32) - initialRow, 15, 17);
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameTrace_OptInKeepsFrameAdoptionAndDrawPipelineCorrelated()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var originalVariable = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
            var originalOutput = Console.Out;
            using var disabledOutput = new StringWriter();
            using var enabledOutput = new StringWriter();
            try
            {
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", null);
                Console.SetOut(disabledOutput);
                var disabled = await CaptureTraceAdoptionAsync(new MapControl(), "trace-off");
                Assert.DoesNotContain("FRAME_TRACE", disabledOutput.ToString(), StringComparison.Ordinal);

                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", "1");
                Console.SetOut(enabledOutput);
                var enabledControl = new MapControl();
                const string recorderFailureText = "https://private.invalid C:\\private\\trace.json 138.5,35.2";
                var requestIdentity = new AdapterFrameIdentity(
                    902, 903, 904, 905, false, 906, 907, Array.Empty<Guid>());
                enabledControl.FrameTraceRecordFailureForTesting = () =>
                    throw new InvalidOperationException(recorderFailureText);
                enabledControl.RecordFrameTraceForTesting(1);
                enabledControl.FrameTraceRecordFailureForTesting = null;
                var enabled = await CaptureTraceAdoptionAsync(
                    enabledControl, "trace-on", exercisePreview: true,
                    traceRequestIdentityOverride: requestIdentity);

                Assert.Equal(
                    (disabled.Identity.SnapshotRevision, disabled.Identity.SessionGeneration,
                        disabled.Identity.SubmissionRevision, disabled.Identity.IsComplete,
                        disabled.Identity.ItemCount, disabled.Identity.LabelPlacementCount),
                    (enabled.Identity.SnapshotRevision, enabled.Identity.SessionGeneration,
                        enabled.Identity.SubmissionRevision, enabled.Identity.IsComplete,
                        enabled.Identity.ItemCount, enabled.Identity.LabelPlacementCount));
                Assert.Equal(disabled.RequestedCamera, enabled.RequestedCamera);
                Assert.Equal(
                    (disabled.AcceptedIdentity.SnapshotRevision, disabled.AcceptedIdentity.SessionGeneration,
                        disabled.AcceptedIdentity.SubmissionRevision, disabled.AcceptedIdentity.IsComplete,
                        disabled.AcceptedIdentity.ItemCount, disabled.AcceptedIdentity.LabelPlacementCount),
                    (enabled.AcceptedIdentity.SnapshotRevision, enabled.AcceptedIdentity.SessionGeneration,
                        enabled.AcceptedIdentity.SubmissionRevision, enabled.AcceptedIdentity.IsComplete,
                        enabled.AcceptedIdentity.ItemCount, enabled.AcceptedIdentity.LabelPlacementCount));
                Assert.Equal(disabled.AttributionEntries, enabled.AttributionEntries);
                Assert.True(disabled.HasRedPixel);
                Assert.True(enabled.HasRedPixel);
                var output = enabledOutput.ToString();
                Assert.Contains("FRAME_TRACE_BEGIN", output, StringComparison.Ordinal);
                Assert.Contains("CandidateAcquired", output, StringComparison.Ordinal);
                Assert.Contains("st=Current", output, StringComparison.Ordinal);
                Assert.Contains("st=Admission", output, StringComparison.Ordinal);
                Assert.Contains("TransferSuccess", output, StringComparison.Ordinal);
                Assert.Contains("RenderStart", output, StringComparison.Ordinal);
                Assert.Contains("st=Draw", output, StringComparison.Ordinal);
                Assert.Contains("st=Image", output, StringComparison.Ordinal);
                Assert.Contains("img=1", output, StringComparison.Ordinal);
                Assert.Contains("hit=1", output, StringComparison.Ordinal);
                Assert.Contains("k=Accepted", output, StringComparison.Ordinal);
                Assert.Contains("k=Preview", output, StringComparison.Ordinal);
                Assert.Contains("drop=1", output, StringComparison.Ordinal);
                Assert.DoesNotContain(recorderFailureText, output, StringComparison.Ordinal);

                var traceEvents = ParseFrameTraceEvents(output);
                var requestCandidate = traceEvents
                    .GroupBy(static item => (item["s"], item["o"]))
                    .First(group => group.Any(item => item["st"] == "Request"
                            && item["rev"] == requestIdentity.SnapshotRevision.ToString())
                        && group.Any(item => item["st"] == "Candidate"
                            && item["r"] == "CandidateAcquired"));
                var requestEvent = Assert.Single(requestCandidate, item => item["st"] == "Request");
                var candidateEvent = Assert.Single(requestCandidate, item => item["st"] == "Candidate");
                Assert.Equal(requestEvent["o"], candidateEvent["o"]);
                Assert.Equal(requestEvent["k"], candidateEvent["k"]);
                Assert.Equal(nameof(FrameTraceKind.Accepted), candidateEvent["k"]);
                Assert.NotEqual(requestEvent["rev"], candidateEvent["rev"]);
                Assert.Equal(requestIdentity.SnapshotRevision.ToString(), requestEvent["rev"]);
                Assert.Equal(requestIdentity.SessionGeneration.ToString(), requestEvent["gen"]);
                Assert.Equal(requestIdentity.SubmissionRevision.ToString(), requestEvent["sub"]);
                Assert.Equal(requestIdentity.InvalidationSequence.ToString(), requestEvent["inv"]);
                Assert.Equal(requestIdentity.ItemCount.ToString(), requestEvent["n"]);
                Assert.Equal("0", requestEvent["c"]);
                Assert.Equal(enabled.Identity.SnapshotRevision.ToString(), candidateEvent["rev"]);
                Assert.Equal(enabled.Identity.SessionGeneration.ToString(), candidateEvent["gen"]);
                Assert.Equal(enabled.Identity.SubmissionRevision.ToString(), candidateEvent["sub"]);
                Assert.Equal(enabled.Identity.InvalidationSequence.ToString(), candidateEvent["inv"]);
                Assert.Equal(enabled.Identity.ItemCount.ToString(), candidateEvent["n"]);
                Assert.Equal(enabled.Identity.IsComplete ? "1" : "0", candidateEvent["c"]);

                AssertFrameTraceOperationLifecycle(
                    traceEvents, FrameTraceKind.Accepted, enabled.Identity.SnapshotRevision);
                AssertFrameTraceOperationLifecycle(
                    traceEvents, FrameTraceKind.Preview, enabled.Identity.SnapshotRevision);
            }
            finally
            {
                Console.SetOut(originalOutput);
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", originalVariable);
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameTrace_RetainedPreviewDecisionIdentifiesAbsentCandidateWithoutChangingState()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var originalVariable = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
            var originalOutput = Console.Out;
            using var disabledOutput = new StringWriter();
            using var enabledOutput = new StringWriter();
            try
            {
                async Task<(bool HasBluePixel, LngLat Center, double Zoom,
                    AdapterFrameIdentity? AcceptedIdentity, string[] Credits)> CaptureAsync(
                    bool enabled, StringWriter output)
                {
                    Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", enabled ? "1" : null);
                    Console.SetOut(output);
                    var control = new MapControl { DirectAdapterFramesForTesting = true }; // legacy operation trace fixture
                    var window = new Window { Width = 320, Height = 320, Content = control };
                    window.Show();
                    try
                    {
                        control.CreatePresentationAdapterForTesting();
                        SeedSyntheticOffscreenBluePreview(control, new LngLat(0, 0));
                        using var frame = window.CaptureRenderedFrame();
                        using var pixels = Decode(frame);
                        return (ContainsColor(pixels, IsBlue), control.Center, control.Zoom,
                            control.AdapterFrameIdentityForTesting,
                            control.CurrentAttribution?.Entries.Select(static entry => entry.DisplayText).ToArray()
                                ?? Array.Empty<string>());
                    }
                    finally
                    {
                        window.Close();
                        await control.DisposeAsync();
                    }
                }

                var disabled = await CaptureAsync(false, disabledOutput);
                var enabled = await CaptureAsync(true, enabledOutput);
                Assert.True(disabled.HasBluePixel);
                Assert.Equal(disabled.HasBluePixel, enabled.HasBluePixel);
                Assert.Equal(disabled.Center, enabled.Center);
                Assert.Equal(disabled.Zoom, enabled.Zoom);
                Assert.Equal(disabled.AcceptedIdentity, enabled.AcceptedIdentity);
                Assert.Equal(disabled.Credits, enabled.Credits);
                Assert.DoesNotContain("FRAME_TRACE", disabledOutput.ToString(), StringComparison.Ordinal);

                var events = ParseFrameTraceEvents(enabledOutput.ToString());
                Assert.Contains(events, static item => item["st"] == "Candidate"
                    && item["r"] == nameof(FrameTraceReason.CandidateAbsent));
                var decisions = events.Where(static item => item["st"] == "Dec").ToArray();
                Assert.NotEmpty(decisions);
                Assert.All(decisions, static item =>
                {
                    Assert.Equal("keep", item["sel"]);
                    Assert.Equal("absent", item["r"]);
                    Assert.Equal("0", item["rq"]);
                    Assert.Equal("?", item["cz"]);
                    Assert.Equal("2", item["pv"]);
                    Assert.Contains("cu?", item["f"], StringComparison.Ordinal);
                });
                Assert.All(enabledOutput.ToString().Replace("\r\n", "\n", StringComparison.Ordinal)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries),
                    static line => Assert.True(line.Length <= 256, $"trace line length {line.Length}"));
            }
            finally
            {
                Console.SetOut(originalOutput);
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", originalVariable);
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("different-zoom-retained")]
    [InlineData("offscreen-current-candidate")]
    [InlineData("offscreen-requested-center")]
    public Task R0_FrameTraceTogglePreservesRetainedPreviewOutcome(string scenario) =>
        CheckR0_FrameTraceTogglePreservesRetainedPreviewOutcome(scenario);

    // This case previously captured an older preview packet on slow runners.
    [Trait("Category", "E2E")]
    [Trait("Category", "SlowRunnerSuspect")]
    [Theory]
    [InlineData("same-zoom-composite")]
    public Task R0_FrameTraceTogglePreservesRetainedPreviewOutcome_SlowRunner(string scenario) =>
        CheckR0_FrameTraceTogglePreservesRetainedPreviewOutcome(scenario);

    private static async Task CheckR0_FrameTraceTogglePreservesRetainedPreviewOutcome(string scenario)
    {
        using var disabledOutput = new StringWriter();
        using var enabledOutput = new StringWriter();
        var disabled = await CapturePreviewTraceParityOutcomeAsync(
            scenario, traceEnabled: false, disabledOutput);
        var enabled = await CapturePreviewTraceParityOutcomeAsync(
            scenario, traceEnabled: true, enabledOutput);

        Assert.Equal(disabled.DisplayPixels, enabled.DisplayPixels);
        Assert.Equal(disabled.RequestCamera, enabled.RequestCamera);
        Assert.Equal(disabled.RequestViewport, enabled.RequestViewport);
        Assert.Equal(disabled.RequestRevision, enabled.RequestRevision);
        Assert.Equal(disabled.RequestIsRunning, enabled.RequestIsRunning);
        Assert.Equal(disabled.AcceptedRevision, enabled.AcceptedRevision);
        Assert.Equal(disabled.AcceptedCamera, enabled.AcceptedCamera);
        Assert.Equal(disabled.AcceptedViewport, enabled.AcceptedViewport);
        Assert.Equal(disabled.AcceptedIsRunning, enabled.AcceptedIsRunning);
        Assert.Equal(disabled.AcceptedVisibleSourceIds, enabled.AcceptedVisibleSourceIds);
        Assert.Equal(disabled.IdentitySnapshotRevision, enabled.IdentitySnapshotRevision);
        Assert.Equal(disabled.IdentityIsComplete, enabled.IdentityIsComplete);
        Assert.Equal(disabled.IdentityItemCount, enabled.IdentityItemCount);
        Assert.Equal(disabled.IdentityLabelPlacementCount, enabled.IdentityLabelPlacementCount);
        Assert.Equal(disabled.IdentityBindingCount, enabled.IdentityBindingCount);
        Assert.Equal(disabled.CurrentCredits, enabled.CurrentCredits);
        Assert.Equal(disabled.AcceptedCredits, enabled.AcceptedCredits);
        Assert.Equal(disabled.PreviewZoom, enabled.PreviewZoom);
        Assert.Equal(disabled.PreviewCenter, enabled.PreviewCenter);
        Assert.Equal(disabled.PreviewVisualCenter, enabled.PreviewVisualCenter);
        Assert.NotNull(enabled.AcceptedRevision);
        Assert.NotNull(enabled.IdentitySnapshotRevision);
        Assert.Equal(scenario is "same-zoom-composite" or "different-zoom-retained" ? 3.5 : 0.5,
            enabled.AcceptedCamera!.Value.Zoom);
        Assert.NotEmpty(enabled.CurrentCredits);
        Assert.NotEmpty(enabled.AcceptedCredits);
        Assert.DoesNotContain("FRAME_TRACE", disabled.TraceOutput, StringComparison.Ordinal);

        var events = ParseFrameTraceEvents(enabled.TraceOutput);
        Assert.NotEmpty(events);
        switch (scenario)
        {
            case "same-zoom-composite":
                Assert.Contains(events, static item => item["st"] == "Dec"
                    && item["sel"] == "comp" && item["r"] == "composite");
                Assert.Equal(2, enabled.RequestCamera.Zoom);
                Assert.Equal(2, enabled.PreviewZoom);
                Assert.True(enabled.DisplayHasRed);
                Assert.True(enabled.DisplayHasBlue);
                break;
            case "different-zoom-retained":
                Assert.Contains(events, static item => item["st"] == "Dec"
                    && item["sel"] == "keep" && item["r"] == "prevzoom");
                Assert.Equal(2.25, enabled.RequestCamera.Zoom);
                Assert.Equal(3.5, enabled.AcceptedCamera!.Value.Zoom);
                Assert.True(enabled.DisplayHasRed);
                Assert.True(enabled.DisplayHasBlue);
                break;
            case "offscreen-current-candidate":
            case "offscreen-requested-center":
                Assert.Contains(events, static item => item["st"] == "Dec"
                    && item["sel"] == "fallback" && item["r"] == "offscreen");
                Assert.Equal(0, enabled.RequestCamera.Zoom);
                Assert.True(enabled.DisplayHasRed);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }
        if (scenario is "same-zoom-composite" or "different-zoom-retained")
        {
            var selection = scenario == "same-zoom-composite" ? "comp" : "keep";
            var reason = scenario == "same-zoom-composite" ? "composite" : "prevzoom";
            var zoom = scenario == "same-zoom-composite" ? "2" : "2.25";
            var operation = events.GroupBy(item => (item["s"], item["o"]))
                .First(group => group.Any(item => item["st"] == "Request" && item["rev"] == enabled.RequestRevision.ToString())
                    && group.Any(item => item["st"] == "Candidate" && item["r"] == "CandidateAcquired"
                        && item["rev"] == enabled.RequestRevision.ToString() && item["c"] == "0" && int.Parse(item["n"]) > 0)
                    && group.Any(item => item["st"] == "Dec" && item["sel"] == selection && item["r"] == reason));
            var candidate = Assert.Single(operation, item => item["st"] == "Candidate");
            var decision = Assert.Single(operation, item => item["st"] == "Dec");
            Assert.Equal(candidate["rev"], decision["rev"]);
            Assert.Equal(zoom, decision["rq"]);
            Assert.Equal(zoom, decision["cz"]);
            Assert.Equal("2", decision["pv"]);
            Assert.Contains("cm1", decision["f"], StringComparison.Ordinal);
            Assert.Contains("qz1", decision["f"], StringComparison.Ordinal);
            Assert.Contains("mt1", decision["f"], StringComparison.Ordinal);
            Assert.Contains(scenario == "same-zoom-composite" ? "pz1" : "pz0", decision["f"], StringComparison.Ordinal);
            Assert.Contains("cu1", decision["f"], StringComparison.Ordinal);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CompositeMessage_KeepsOldPairUntilAppliedThenDrawsNewPair()
    {
        using var output = new StringWriter();
        var held = new List<PresentationMessage>();
        await CapturePreviewTraceParityOutcomeAsync("same-zoom-composite", false, output,
            beforePanAction: (control, _) =>
            {
                var visual = (global::Avalonia.Rendering.Composition.CompositionCustomVisual)typeof(MapControl)
                    .GetField("_compositionMapVisual", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
                control.PresentationMessageSinkForTesting = message =>
                {
                    if (control.PanPreviewCompositedIncompleteForTesting > 0) held.Add(message);
                    else visual.SendHandlerMessage(message);
                };
            },
            beforeCapture: async (control, window) =>
            {
                using var beforeFrame = window.CaptureRenderedFrame();
                using var before = Decode(beforeFrame);
                Assert.NotEmpty(held);
                var selected = (PresentationPacket)typeof(PresentationHandler)
                    .GetField("_selected", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(control.CompositionHandlerForTesting)!;
                var next = control.CompositionPacketForTesting!;
                Assert.True(selected.Stamp.Revision < next.Stamp.Revision);
                Assert.Equal(selected.Stamp.Revision, control.CompositionDrawnRevisionForTesting);
                Assert.True(ContainsColor(before, IsRed));
                Assert.True(ContainsColor(before, IsBlue));
                using var expectedOld = SKSurface.Create(new SKImageInfo(320, 320))!;
                expectedOld.Canvas.Clear(SKColors.White);
                using (var borrowed = selected.Images.TryAcquire()!)
                    PresentationRenderer.Render(selected, borrowed, expectedOld.Canvas);
                using var oldImage = expectedOld.Snapshot();
                using var oldPixels = SKBitmap.FromImage(oldImage);
                Assert.Equal(SKColors.White, before.GetPixel(0, 192));
                Assert.Equal(oldPixels.GetPixel(0, 192), before.GetPixel(0, 192));
                var visual = (global::Avalonia.Rendering.Composition.CompositionCustomVisual)typeof(MapControl)
                    .GetField("_compositionMapVisual", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
                foreach (var message in held) visual.SendHandlerMessage(message);
                held.Clear();
                control.PresentationMessageSinkForTesting = null;
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.CompositionDrawnRevisionForTesting == next.Stamp.Revision;
                });
                using var afterFrame = window.CaptureRenderedFrame();
                using var after = Decode(afterFrame);
                Assert.Equal(SKColors.Blue, after.GetPixel(0, 192));
                Assert.True(ContainsColor(after, IsRed));
                var beforeColors = before.Pixels;
                var afterColors = after.Pixels;
                var differences = Enumerable.Range(0, beforeColors.Length)
                    .Where(index => beforeColors[index] != afterColors[index]).ToArray();
                Assert.Equal(5120, differences.Length);
                Assert.Equal(61440, differences[0]);
                Assert.All(differences, index =>
                {
                    Assert.Equal(SKColors.White, beforeColors[index]);
                    Assert.Equal(SKColors.Blue, afterColors[index]);
                    Assert.InRange(index / 320, 192, 207);
                });
            });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameTrace_MissingSkiaSkipRetainsAcceptedAndPreviewKinds()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var originalVariable = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
            var originalOutput = Console.Out;
            using var output = new StringWriter();
            try
            {
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", "1");
                Console.SetOut(output);
                FrameDrawOperation.FeatureLookupForTesting = static _ => null;
                PanPreviewDrawOperation.FeatureLookupForTesting = static _ => null;

                var capture = await CaptureTraceAdoptionAsync(
                    new MapControl(), "trace-no-skia", exercisePreview: true,
                    verifyPreviewPixel: false);
                var events = ParseFrameTraceEvents(output.ToString());
                AssertFrameTraceOperationLifecycle(
                    events, FrameTraceKind.Accepted, capture.Identity.SnapshotRevision,
                    expectedSkip: "MissingSkia");
                AssertFrameTraceOperationLifecycle(
                    events, FrameTraceKind.Preview, capture.Identity.SnapshotRevision,
                    expectedSkip: "MissingSkia");
            }
            finally
            {
                FrameDrawOperation.FeatureLookupForTesting = null;
                PanPreviewDrawOperation.FeatureLookupForTesting = null;
                Console.SetOut(originalOutput);
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", originalVariable);
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameTrace_DisposedSkipRetainsAcceptedAndPreviewKinds()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var originalVariable = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
            var originalOutput = Console.Out;
            using var output = new StringWriter();
            try
            {
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", "1");
                Console.SetOut(output);
                var capture = await CaptureTraceAdoptionAsync(
                    new MapControl(), "trace-disposed", exercisePreview: true,
                    verifyPreviewPixel: false,
                    afterOperationsCaptured: (accepted, preview) =>
                    {
                        Assert.NotNull(accepted);
                        Assert.NotNull(preview);
                        accepted!.Dispose();
                        accepted.Render(null!);
                        preview!.Dispose();
                        preview.Render(null!);
                    });

                var events = ParseFrameTraceEvents(output.ToString());
                AssertFrameTraceOperationLifecycle(
                    events, FrameTraceKind.Accepted, capture.Identity.SnapshotRevision,
                    expectedSkip: "OperationDisposed");
                AssertFrameTraceOperationLifecycle(
                    events, FrameTraceKind.Preview, capture.Identity.SnapshotRevision,
                    expectedSkip: "OperationDisposed");
            }
            finally
            {
                Console.SetOut(originalOutput);
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", originalVariable);
            }
        });
    }


    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameTrace_RingOverwritesOldestAndKeepsEveryOutputLineBounded()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var originalVariable = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
            var originalOutput = Console.Out;
            using var output = new StringWriter();
            try
            {
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", "1");
                Console.SetOut(output);
                var control = new MapControl();
                control.RecordFrameTraceForTesting(300);
                await control.DisposeAsync();

                var trace = output.ToString();
                Assert.Contains("FRAME_TRACE_BEGIN", trace, StringComparison.Ordinal);
                Assert.Contains("n=256 over=44 drop=0", trace, StringComparison.Ordinal);
                var lines = trace.Replace("\r\n", "\n", StringComparison.Ordinal)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.NotEmpty(lines);
                Assert.All(lines, line => Assert.True(line.Length <= 256, $"trace line length {line.Length}"));
            }
            finally
            {
                Console.SetOut(originalOutput);
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", originalVariable);
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameTrace_TransferExceptionsAreClassifiedAndStdoutFailureDoesNotEscapeDispose()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var originalVariable = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
            var originalOutput = Console.Out;
            using var output = new StringWriter();
            MapControl? control = null;
            Window? window = null;
            MapModel? model = null;
            const string secret = "https://not-for-log.invalid C:\\private\\tile.json 138.5,35.2";
            var injected = 0;
            var transferFailures = 0;
            try
            {
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", "1");
                Console.SetOut(output);
                control = new MapControl();
                window = new Window { Width = 64, Height = 64, Content = control };
                control.TransferPresentationInjectionForTesting = _ =>
                {
                    if (Interlocked.Exchange(ref injected, 1) == 0)
                        throw new InvalidOperationException(secret);
                };
                control.TransferFailureObserverForTesting = _ => Interlocked.Increment(ref transferFailures);
                window.Show();
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter,
                    new MapCamera(new LngLat(0, 0), 0), new MapViewport(64, 64, 1));
                model.SetContent(CreatePixelContent("trace-fault", "#ff0000", "trace-credit").Content);
                await model.StartAsync();
                await Eventually(() => Volatile.Read(ref transferFailures) > 0);

                control.TransferPresentationInjectionForTesting = null;
                window.Close();
                await model.DisposeAsync();
                await control.DisposeAsync();
                var trace = output.ToString();
                Assert.Contains("TransferFailure", trace, StringComparison.Ordinal);
                Assert.Contains("err=InvalidOperation", trace, StringComparison.Ordinal);
                Assert.DoesNotContain(secret, trace, StringComparison.Ordinal);
                Assert.DoesNotContain("not-for-log.invalid", trace, StringComparison.Ordinal);
                Assert.DoesNotContain("tile.json", trace, StringComparison.Ordinal);
                Assert.DoesNotContain("138.5,35.2", trace, StringComparison.Ordinal);

                var outputFailureControl = new MapControl();
                outputFailureControl.RecordFrameTraceForTesting(1);
                Console.SetOut(new ThrowingTextWriter());
                await outputFailureControl.DisposeAsync();
                Assert.Equal(MapPresentationMode.Disposed, outputFailureControl.PresentationModeForTesting);
            }
            finally
            {
                window?.Close();
                if (model is not null) await model.DisposeAsync();
                if (control is not null) await control.DisposeAsync();
                Console.SetOut(originalOutput);
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", originalVariable);
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanBuffer_RevealsPreparedOffscreenGeometryWithoutAVisibleCameraRequest()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreatePixelContent("buffered-pan", "#ff0000", "credit",
                    PixelLineTileAtY(76));
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameLifetimeForTesting is not null;
                });
                Assert.Equal(1320, adapter.SessionViewportForTesting.Metrics.LogicalSize.Width);
                Assert.Equal(320, model.Snapshot.Viewport.Width);
                using (var initialFrame = window.CaptureRenderedFrame())
                using (var initial = Decode(initialFrame))
                    Assert.DoesNotContain(Enumerable.Range(0, initial.Height),
                        y => IsRed(initial.GetPixel(160, y)));

                var sequence = adapter.InputSequenceForTesting;
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 220));
                using var movedFrame = window.CaptureRenderedFrame();
                using var moved = Decode(movedFrame);
                Assert.InRange(RedRowCenterAtX(moved, 160), 34, 46);
                Assert.Equal(sequence, adapter.InputSequenceForTesting);
                window.MouseUp(new Point(160, 220), MouseButton.Left);
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("release")]
    [InlineData("complete")]
    [InlineData("queued")]
    [InlineData("detach")]
    [InlineData("shutdown")]
    public Task PanPreviewCandidate_WorkerDoesNotBlockFormalFrame(string phase) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var setup = CreateTwoSourcePixelContent();
            control.Center = new LngLat(0, 0);
            control.Zoom = 0.5;
            var model = control.Map; // Only an owned model produces real click evidence.
            var adapter = control.StyleEntryAdapterForTesting!;
            using var resume = new ManualResetEventSlim();
            var ui = Environment.CurrentManagedThreadId;
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var captures = 0;
            var acquired = 0;
            PanPreviewDrawOperation? queued = null;
            var handoff = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
            var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var acquireThread = 0;
            var renderThread = 0;
            var observer = MultiSourceMapFrame.RenderStageObserverForTesting;
            try
            {
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                var accepted = control.AdapterFrameIdentityForTesting;
                setup.Sources[0].HoldAllTiles();
                var target = new LngLat(-180, 0);
                SeedSyntheticOffscreenBluePreview(control, target);
                var dispatcher = new PairTestDispatcher();
                if (phase == "shutdown") control.SeparatedDispatcher = dispatcher;
                using var capacity = phase is "release" or "shutdown" ? control.ReserveResumedCapacityForTesting(0) : null;
                adapter.AfterFrameAcquiredForTesting = () =>
                {
                    Interlocked.CompareExchange(ref acquireThread, Environment.CurrentManagedThreadId, 0);
                    Interlocked.Increment(ref acquired);
                };
                if (phase == "complete")
                    control.PanHandoffForTesting = action =>
                    {
                        handoff.TrySetResult(action);
                        return returned.Task;
                    };
                var synchronous = 0;
                adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => synchronous++;
                control.BeforeTemporaryCaptureForTesting = _ =>
                {
                    Interlocked.Increment(ref captures);
                    entered.TrySetResult(Environment.CurrentManagedThreadId);
                    if (!resume.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
                };
                MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
                {
                    if (stage == "BeginFrame") Interlocked.CompareExchange(ref renderThread, Environment.CurrentManagedThreadId, 0);
                };
                model.SetCamera(new MapCamera(target, 0));
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.TemporaryPreviewPendingForTesting;
                });
                if (phase == "shutdown")
                {
                    var waiting = control.WaitingTemporaryFrameForTesting!;
                    var budget = ControlField("_separatedImageBudget").GetValue(control)!;
                    bool Subscribed() => ((Delegate?)typeof(RetainedImageBudget)
                        .GetField("Released", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(budget))
                        ?.GetInvocationList().Any(d => d.Method.Name == "TemporaryCapacityReleased") == true;
                    Assert.NotNull(waiting);
                    Assert.True(Subscribed());
                    Assert.Equal(0, waiting.DisposeCountForTesting);
                    dispatcher.Stop();
                    Assert.False(control.TemporaryPreviewPendingForTesting);
                    Assert.False(Subscribed());
                    Assert.Equal(0, dispatcher.SubscriberCount);
                    Assert.Equal(1, waiting.DisposeCountForTesting);
                    capacity!.Dispose();
                    Assert.Equal(1, waiting.DisposeCountForTesting);
                    Assert.Equal(0, captures);
                    return;
                }
                if (phase == "release")
                {
                    Assert.NotNull(capacity);
                    Assert.False(entered.Task.IsCompleted);
                    capacity.Dispose();
                }
                await Eventually(() => entered.Task.IsCompleted);
                Assert.NotEqual(ui, await entered.Task);
                Assert.Equal(0, synchronous);
                Assert.NotEqual(0, Volatile.Read(ref acquireThread));
                Assert.NotEqual(ui, Volatile.Read(ref acquireThread));
                for (var i = 0; i < 3; i++)
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    Assert.False(ContainsColor(pixels, IsBlue));
                    Assert.False(ContainsColor(pixels, IsRed));
                    Assert.Null(control.PanPreviewCandidateIdentityForTesting);
                    Assert.Equal(accepted, control.AdapterFrameIdentityForTesting);
                }
                Assert.Equal(1, captures);
                if (phase == "detach")
                {
                    window.Content = null;
                    resume.Set();
                    return;
                }
                PanPreviewImage? old = null;
                resume.Set();
                if (phase == "complete")
                {
                    await Eventually(() => handoff.Task.IsCompleted);
                    Assert.Equal(await entered.Task, renderThread);
                    control.PanHandoffForTesting = null;
                }
                else
                {
                    await Eventually(() =>
                    {
                        using var frame = window.CaptureRenderedFrame();
                        return control.PanPreviewCandidateIdentityForTesting is not null;
                    });
                    Assert.Equal(await entered.Task, renderThread);
                    old = control.PanPreviewImageForTesting;
                    Assert.True(old!.IsDisplayEligible);
                    var acquiredAtPublish = Volatile.Read(ref acquired);
                    Assert.True(acquiredAtPublish > 0);
                    for (var i = 0; i < 4; i++) { using var frame = window.CaptureRenderedFrame(); }
                    Assert.Equal(acquiredAtPublish, Volatile.Read(ref acquired));
                    Assert.Equal(1, captures);
                    if (phase == "queued")
                    {
                        control.DirectAdapterFramesForTesting = true;
                        control.PanPreviewCustomSinkForTesting = op =>
                        {
                            if (queued is null) queued = op;
                            else op.Dispose();
                        };
                        using var targetBitmap = new global::Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(320, 320));
                        using (var context = targetBitmap.CreateDrawingContext()) control.Render(context);
                        control.DirectAdapterFramesForTesting = false;
                        control.PanPreviewCustomSinkForTesting = null;
                        Assert.NotNull(queued);
                    }
                }
                setup.Sources[0].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true } id && id != accepted;
                });
                var final = control.AdapterFrameIdentityForTesting;
                var owner = control.AdapterFrameLifetimeForTesting;
                if (phase is "complete" or "queued")
                {
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    var handler = control.CompositionHandlerForTesting!;
                    Assert.True(handler.RenderWithFeature(feature));
                    using var before = feature.Snapshot();
                    var hit = handler.HitEvidence;
                    Assert.NotNull(hit);
                    if (queued is not null)
                    {
                        Assert.True(old!.HasImage); // Only the queued operation still holds it.
                        Assert.False(old.IsDisplayEligible);
                        PanPreviewDrawOperation.FeatureLookupForTesting = _ => feature;
                        queued.Render(null!);
                        queued.Dispose();
                        queued = null;
                        Assert.False(old!.HasImage);
                    }
                    else
                    {
                        (await handoff.Task)();
                        returned.TrySetResult();
                    }
                    using var after = feature.Snapshot();
                    Assert.Equal(before.Pixels, after.Pixels);
                    Assert.Same(hit, handler.HitEvidence);
                    Assert.Same(owner, control.AdapterFrameLifetimeForTesting);
                    Assert.False(owner!.IsFrameDisposedForTesting);
                }
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.TemporaryPreviewPendingForTesting;
                });
                Assert.Null(control.PanPreviewCandidateIdentityForTesting);
                if (old is not null) Assert.False(old.IsDisplayEligible);
                Assert.Equal(final, control.AdapterFrameIdentityForTesting);
            }
            finally
            {
                resume.Set();
                returned.TrySetResult();
                queued?.Dispose();
                PanPreviewDrawOperation.FeatureLookupForTesting = null;
                MultiSourceMapFrame.RenderStageObserverForTesting = observer;
                setup.Sources[0].ReleaseHeldTile();
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                await control.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PanBuffer_UsesCurrentIncompleteCandidateWhenAcceptedPreviewIsOffscreen(bool invalidateDuringCapture)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var originalTraceVariable = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
            Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", null);
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                Func<bool>? invalidateRuntime = null;
                adapter.SessionForTesting.RuntimeInvalidationCreatedForTesting = callback => invalidateRuntime = callback;
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true }
                        && control.AdapterFrameLifetimeForTesting is not null
                        && ContainsColor(pixels, IsRed);
                });

                var acceptedIdentity = control.AdapterFrameIdentityForTesting;
                var acceptedSnapshot = control.AdapterAcceptedSnapshotForTesting;
                var attribution = control.CurrentAttribution;
                var sequenceBeforePan = adapter.InputSequenceForTesting;
                var candidateCaptureCalls = 0;
                var captures = new List<AdapterFrameIdentity>();
                var outcomes = new List<CandidatePreviewCaptureResult>();
                long injectedAfterSequence = -1;
                control.CandidatePreviewCaptureResultForTesting = outcomes.Add;
                control.AfterCandidatePreviewCaptureForTesting = identity =>
                {
                    candidateCaptureCalls++;
                    captures.Add(identity);
                    if (invalidateDuringCapture && candidateCaptureCalls == 1)
                    {
                        injectedAfterSequence = adapter.SessionForTesting.InvalidationSequence;
                        Assert.NotNull(invalidateRuntime);
                        Assert.True(invalidateRuntime!());
                        Assert.True(SpinWait.SpinUntil(() => adapter.SessionForTesting.InvalidationSequence
                            > injectedAfterSequence, TimeSpan.FromSeconds(5)));
                    }
                };
                setup.Sources[0].HoldAllTiles();

                // The old blue preview is deliberately positioned wholly
                // outside the visual viewport; the current pan-buffer frame
                // below is independently captured from the live red candidate.
                var syntheticCenter = new LngLat(-180, 0);
                SeedSyntheticOffscreenBluePreview(control, syntheticCenter);
                Assert.False(control.PanPreviewIntersectsForTesting,
                    $"bounds={control.Bounds}, offset={control.PanPreviewOffsetForTesting}, "
                    + $"visual={control.PanPreviewVisualCenterForTesting}");
                Assert.Equal(sequenceBeforePan, adapter.InputSequenceForTesting);
                var beforeCandidateRequest = model.Snapshot.Revision;
                model.SetCamera(new MapCamera(syntheticCenter, 0));
                await Eventually(() => model.Snapshot.Revision > beforeCandidateRequest
                    && setup.Sources[0].GatedFetches > 0);
                var requestedCamera = model.Snapshot.Camera;
                var expectedRequestIdentity = adapter.CreateFrameIdentityForTesting(false, 0, 0, 0);

                SKBitmap? candidatePixels = null;
                try
                {
                    await Eventually(() =>
                    {
                        using var frame = window.CaptureRenderedFrame();
                        using var pixels = Decode(frame);
                        if (invalidateDuringCapture && candidateCaptureCalls < 2) return false;
                        if (control.PanPreviewCandidateIdentityForTesting is not
                                { IsComplete: false, ItemCount: > 0 })
                            return false;
                        if (!ContainsColor(pixels, IsRed)) return false;
                        candidatePixels = pixels.Copy();
                        return true;
                    });

                    Assert.NotNull(candidatePixels);
                    Assert.True(ContainsColor(candidatePixels!, IsRed));
                    Assert.False(ContainsColor(candidatePixels!, IsBlue));
                    var diagnostics = $"capture count={candidateCaptureCalls}; captures={string.Join("; ", captures)}; "
                        + $"outcomes={string.Join("; ", outcomes)}";
                    Assert.NotEmpty(captures);
                    Assert.Equal(candidateCaptureCalls, captures.Count);
                    Assert.All(captures, identity =>
                    {
                        Assert.Equal(expectedRequestIdentity.SnapshotRevision, identity.SnapshotRevision);
                        Assert.Equal(expectedRequestIdentity.SessionGeneration, identity.SessionGeneration);
                        Assert.Equal(expectedRequestIdentity.SubmissionRevision, identity.SubmissionRevision);
                        Assert.Equal(expectedRequestIdentity.BindingIds.ToArray(), identity.BindingIds.ToArray());
                        Assert.Equal(captures[0].SnapshotRevision, identity.SnapshotRevision);
                        Assert.Equal(captures[0].SessionGeneration, identity.SessionGeneration);
                        Assert.Equal(captures[0].SubmissionRevision, identity.SubmissionRevision);
                        Assert.Equal(captures[0].BindingIds.ToArray(), identity.BindingIds.ToArray());
                        Assert.False(identity.IsComplete);
                        Assert.True(identity.ItemCount > 0, diagnostics);
                    });
                    for (var i = 1; i < captures.Count; i++)
                        Assert.True(captures[i].InvalidationSequence > captures[i - 1].InvalidationSequence,
                            $"Capture sequences must strictly increase. {diagnostics}");
                    if (invalidateDuringCapture)
                    {
                        Assert.True(captures[1].InvalidationSequence > injectedAfterSequence, diagnostics);
                    }
                    Assert.Equal(captures.Count, outcomes.Count);
                    Assert.Equal(captures, outcomes.Select(outcome => outcome.Identity));
                    Assert.Equal(captures.Count, captures.Select(identity => (identity.SnapshotRevision,
                        identity.SessionGeneration, identity.SubmissionRevision, identity.InvalidationSequence)).Distinct().Count());
                    if (invalidateDuringCapture)
                    {
                        Assert.False(outcomes[0].Current, diagnostics);
                        Assert.False(outcomes[0].Published, diagnostics);
                    }
                    Assert.All(outcomes.Skip(invalidateDuringCapture ? 1 : 0), outcome =>
                    {
                        Assert.True(outcome.Current, diagnostics);
                        Assert.True(outcome.Intersects, diagnostics);
                        Assert.True(outcome.Published, diagnostics);
                    });
                    Assert.Equal(acceptedIdentity, control.AdapterFrameIdentityForTesting);
                    Assert.Same(acceptedSnapshot, control.AdapterAcceptedSnapshotForTesting);
                    Assert.Same(attribution, control.CurrentAttribution);
                    Assert.Equal(sequenceBeforePan, adapter.InputSequenceForTesting);
                    Assert.Equal(requestedCamera, model.Snapshot.Camera);
                    Assert.Equal(WebMercator.Project(requestedCamera.Center),
                        control.PanPreviewViewportForTesting!.Camera.CenterWorld);
                    Assert.Equal(requestedCamera.Zoom,
                        control.PanPreviewViewportForTesting.Camera.Zoom);
                    Assert.True(control.PanPreviewIntersectsForTesting);
                }
                finally
                {
                    candidatePixels?.Dispose();
                    setup.Sources[0].ReleaseHeldTile();
                }
            }
            finally
            {
                setup.Sources[0].ReleaseHeldTile();
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", originalTraceVariable);
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameTrace_OffscreenFallbackDecisionMatchesCurrentCandidateDisplay()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var originalTraceVariable = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
            var originalOutput = Console.Out;
            using var traceOutput = new StringWriter();
            Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", "1");
            Console.SetOut(traceOutput);
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent();
            SKBitmap? candidatePixels = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true }
                        && ContainsColor(pixels, IsRed);
                });

                var acceptedIdentity = control.AdapterFrameIdentityForTesting;
                var acceptedSnapshot = control.AdapterAcceptedSnapshotForTesting;
                var attribution = control.CurrentAttribution;
                setup.Sources[0].HoldAllTiles();
                var offscreenCenter = new LngLat(-180, 0);
                SeedSyntheticOffscreenBluePreview(control, offscreenCenter);
                Assert.False(control.PanPreviewIntersectsForTesting);

                var previousRevision = model.Snapshot.Revision;
                model.SetCamera(new MapCamera(offscreenCenter, 0));
                await Eventually(() => model.Snapshot.Revision > previousRevision
                    && setup.Sources[0].GatedFetches > 0);
                var requestedCamera = model.Snapshot.Camera;
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    if (control.PanPreviewCandidateIdentityForTesting is not
                            { IsComplete: false, ItemCount: > 0 }
                        || !ContainsColor(pixels, IsRed))
                        return false;
                    candidatePixels = pixels.Copy();
                    return true;
                });

                Assert.NotNull(candidatePixels);
                Assert.True(ContainsColor(candidatePixels!, IsRed));
                Assert.False(ContainsColor(candidatePixels!, IsBlue));
                Assert.Equal(acceptedIdentity, control.AdapterFrameIdentityForTesting);
                Assert.Same(acceptedSnapshot, control.AdapterAcceptedSnapshotForTesting);
                Assert.Same(attribution, control.CurrentAttribution);
                Assert.Equal(requestedCamera, model.Snapshot.Camera);
            }
            finally
            {
                candidatePixels?.Dispose();
                setup.Sources[0].ReleaseHeldTile();
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
                Console.SetOut(originalOutput);
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", originalTraceVariable);
            }

            var events = ParseFrameTraceEvents(traceOutput.ToString());
            var decision = events.First(static item => item["st"] == "Dec"
                && item["sel"] == "fallback" && item["r"] == "offscreen");
            Assert.Equal("0", decision["rq"]);
            Assert.Equal("0", decision["cz"]);
            Assert.Equal("2", decision["pv"]);
            Assert.Contains("pi0", decision["f"], StringComparison.Ordinal);
            Assert.Contains("hs0", decision["f"], StringComparison.Ordinal);
            Assert.All(traceOutput.ToString().Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries),
                static line => Assert.True(line.Length <= 256, $"trace line length {line.Length}"));
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanBuffer_FallbackPreservesRequestedCenterWhenVisualCenterDiffersAcrossZooms()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });

                setup.Sources[0].HoldAllTiles();
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                var requestedCenter = new LngLat(-179.5, 0);
                var visualCenter = new LngLat(-180, 0);
                SeedSyntheticOffscreenBluePreview(control, visualCenter, requestedCenter);
                Assert.Equal(2, control.PanPreviewViewportForTesting!.Camera.Zoom);
                Assert.False(control.PanPreviewIntersectsForTesting);

                var before = model.Snapshot.Revision;
                model.SetCamera(new MapCamera(requestedCenter, 0));
                await Eventually(() => model.Snapshot.Revision > before
                    && setup.Sources[0].GatedFetches > 0
                    && control.PanPreviewCandidateIdentityForTesting is { IsComplete: false });

                Assert.Equal(0, control.PanPreviewViewportForTesting.Camera.Zoom);
                Assert.NotEqual(requestedCenter, visualCenter);
                Assert.Equal(requestedCenter, control.PanPreviewCenterForTesting);
                Assert.Equal(visualCenter, control.PanPreviewVisualCenterForTesting);

                window.MouseUp(new Point(160, 160), MouseButton.Left);
                await Eventually(() => Math.Abs(model.Snapshot.Camera.Center.Longitude
                    - requestedCenter.Longitude) < 1e-6);
                AssertCameraNear(requestedCenter, 0, model.Snapshot.Camera);
            }
            finally
            {
                setup.Sources[0].ReleaseHeldTile();
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("stop")]
    [InlineData("resize")]
    [InlineData("detach")]
    [InlineData("dispose")]
    [InlineData("request")]
    [InlineData("model-stop")]
    public async Task PanPreviewCandidate_QueuedDrawLosesEligibilityAtLifecycleBoundary(string boundary)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent();
            PresentationPacket? queued = null;
            PanPreviewImage? queuedImage = null;
            var messages = new List<PresentationMessage>();
            var captureQueuedOperation = true;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });

                setup.Sources[0].HoldAllTiles();
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                var target = new LngLat(-180, 0);
                SeedSyntheticOffscreenBluePreview(control, target);
                control.PresentationMessageSinkForTesting = message =>
                {
                    messages.Add(message);
                    if (!captureQueuedOperation || message.Packet is null) return;
                    queued = message.Packet;
                    queuedImage = control.PanPreviewImageForTesting;
                };

                var before = model.Snapshot.Revision;
                model.SetCamera(new MapCamera(target, 0));
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return model.Snapshot.Revision > before
                        && setup.Sources[0].GatedFetches > 0
                        && queued is not null
                        && control.PanPreviewCandidateIdentityForTesting is { IsComplete: false };
                });
                Assert.NotNull(queued);
                Assert.NotNull(queuedImage);
                Assert.True(queuedImage!.IsDisplayEligible);
                captureQueuedOperation = false;
                var handler = control.CompositionHandlerForTesting!;
                foreach (var message in messages) handler.Apply(message);
                messages.Clear();
                SKColor[] DrawSelected()
                {
                    using var feature = new InjectedSkiaFeature(320, 320, 1);
                    using (var lease = feature.Lease()) handler.Render(lease.SkCanvas);
                    using var pixels = feature.Snapshot();
                    return pixels.Pixels;
                }
                var beforeBoundaryPixels = DrawSelected();
                Assert.Contains(beforeBoundaryPixels, pixel => !IsSentinel(pixel));
                var capturedPixels = queuedImage.Image;

                switch (boundary)
                {
                    case "stop":
                        window.MouseUp(new Point(160, 160), MouseButton.Left);
                        break;
                    case "resize":
                        window.Width = 360;
                        await Eventually(() =>
                        {
                            using var frame = window.CaptureRenderedFrame();
                            return control.Bounds.Width >= 360;
                        });
                        break;
                    case "detach":
                        window.Content = null;
                        break;
                    case "dispose":
                        await control.DisposeAsync();
                        break;
                    case "request":
                        var revision = model.Snapshot.Revision;
                        model.SetCamera(new MapCamera(new LngLat(-179.5, 0), 0));
                        await Eventually(() => model.Snapshot.Revision > revision);
                        break;
                    case "model-stop":
                        await model.StopAsync();
                        Assert.False(model.Snapshot.IsRunning);
                        Assert.True(adapter.IsStoppedForTesting);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(boundary));
                }

                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !queuedImage!.IsDisplayEligible
                        && !ReferenceEquals(control.PanPreviewImageForTesting, queuedImage);
                });
                if (boundary is "detach" or "dispose")
                {
                    Assert.True(queued!.Images.IsClosed);
                    Assert.All(DrawSelected(), pixel => Assert.True(IsSentinel(pixel)));
                }
                else
                {
                    // Ordinary invalidation is not an early Close: before
                    // OnMessage, exactly the previously selected pixels remain.
                    Assert.False(queued!.Images.IsClosed);
                    Assert.True(queuedImage.HasImage);
                    Assert.Equal(beforeBoundaryPixels, DrawSelected());
                }
                foreach (var message in messages) handler.Apply(message);
                Assert.False(handler.Apply(new PresentationMessage(queued!.Stamp, queued)));
                Assert.True(queued.Images.IsClosed);
                if (boundary == "stop")
                {
                    // MouseUp revokes the candidate, but transfers its pixels to a release preview.
                    var held = Assert.IsType<PanPreviewImage>(control.PanPreviewImageForTesting);
                    Assert.NotSame(queuedImage, held);
                    Assert.True(held.IsDisplayEligible);
                    Assert.Same(capturedPixels, held.Image);
                    Assert.Same(capturedPixels, held.Image);
                    Assert.NotEqual(IntPtr.Zero, capturedPixels.Handle);
                    // Release the actual control owner; do not add a test-only image reference.
                    window.Content = null;
                    await Eventually(() => control.PanPreviewImageForTesting is null);
                    Assert.False(held.HasImage);
                }
                Assert.Throws<ObjectDisposedException>(() => _ = queuedImage.Image);
                Assert.Equal(IntPtr.Zero, capturedPixels.Handle);
            }
            finally
            {
                control.PresentationMessageSinkForTesting = null;
                setup.Sources[0].ReleaseHeldTile();
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanPreviewCandidate_ExpiredFallbackDoesNotRestoreAcceptedPixels()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent();
            var staleHandoffs = 0;
            PanPreviewImage? expiredCandidatePreview = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true }
                        && ContainsColor(pixels, IsBlue)
                        && ContainsColor(pixels, IsRed);
                });
                var acceptedOwner = control.AdapterFrameLifetimeForTesting;
                Assert.NotNull(acceptedOwner);

                setup.Sources[0].HoldAllTiles();
                control.BeforeCandidatePreviewHandoffForTesting = () =>
                {
                    staleHandoffs++;
                    expiredCandidatePreview ??= control.PanPreviewImageForTesting;
                    adapter.RetireAcceptedContentForTesting();
                };
                var target = new LngLat(-180, 0);
                SeedSyntheticOffscreenBluePreview(control, target);
                var before = model.Snapshot.Revision;
                model.SetCamera(new MapCamera(target, 0));

                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return model.Snapshot.Revision > before
                        && setup.Sources[0].GatedFetches > 0
                        && staleHandoffs > 0
                        && control.PanPreviewImageForTesting is null;
                });
                Assert.Same(acceptedOwner, control.AdapterFrameLifetimeForTesting);

                for (var attempt = 0; attempt < 3; attempt++)
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    Assert.False(ContainsColor(pixels, IsBlue));
                    Assert.False(ContainsColor(pixels, IsRed));
                }

                Assert.NotNull(expiredCandidatePreview);
                Assert.False(expiredCandidatePreview!.HasImage,
                    "The temporary candidate raster must be released when its handoff becomes stale.");
                Assert.Throws<ObjectDisposedException>(() => _ = expiredCandidatePreview.Image);

                // Reapply the still-current request after the stale handoff hook has been removed.
                // Keep the source held until the fresh session has been submitted so the test
                // observes recovery from the incomplete state rather than an earlier candidate.
                control.BeforeCandidatePreviewHandoffForTesting = null;
                var currentRequest = model.Snapshot;
                await adapter.ApplyAsync(currentRequest, CancellationToken.None);
                setup.Sources[0].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true } identity
                        && identity.SnapshotRevision == currentRequest.Revision
                        && ReferenceEquals(currentRequest, control.AdapterAcceptedSnapshotForTesting)
                        && !ReferenceEquals(acceptedOwner, control.AdapterFrameLifetimeForTesting);
                });

                Assert.Equal(currentRequest.Camera, control.AdapterAcceptedSnapshotForTesting!.Camera);
                using (var restoredFrame = window.CaptureRenderedFrame())
                using (var restoredPixels = Decode(restoredFrame))
                {
                    Assert.True(ContainsColor(restoredPixels, IsBlue),
                        "The current accepted frame should restore the blue feature at the requested camera.");
                    Assert.True(ContainsColor(restoredPixels, IsRed),
                        "The current accepted frame should restore the red feature at the requested camera.");
                }

                var unissuedCandidate = adapter.TryAcquireFrameCandidate();
                if (unissuedCandidate is not null)
                    ((IDisposable)unissuedCandidate.Frame).Dispose();
                Assert.Null(unissuedCandidate);
                using var retainedFrame = window.CaptureRenderedFrame();
                using var retainedPixels = Decode(retainedFrame);
                Assert.True(ContainsColor(retainedPixels, IsBlue));
                Assert.True(ContainsColor(retainedPixels, IsRed));
            }
            finally
            {
                control.BeforeCandidatePreviewHandoffForTesting = null;
                setup.Sources[0].ReleaseHeldTile();
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanPreviewCandidate_RechecksCaptureAndHandoffAndSurvivesSinkThrow()
    {
        foreach (var boundary in new[] { 0, 1, 2 })
        {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent();
            var adapter = control.CreatePresentationAdapterForTesting();
            var boundaryCalls = 0;
            var sinkThrowObserved = false;
            var captureOutcomes = new List<CandidatePreviewCaptureResult>();
            control.CandidatePreviewCaptureResultForTesting = captureOutcomes.Add;
            var acceptedIdentity = (AdapterFrameIdentity?)null;
            MapSnapshot? acceptedSnapshot = null;
            var attribution = (AttributionSnapshot?)null;
            try
            {
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    return control.AdapterFrameIdentityForTesting is { IsComplete: true }
                        && ContainsColor(pixels, IsRed);
                });

                acceptedIdentity = control.AdapterFrameIdentityForTesting;
                acceptedSnapshot = control.AdapterAcceptedSnapshotForTesting;
                attribution = control.CurrentAttribution;
                setup.Sources[0].HoldAllTiles();
                var target = new LngLat(-180, 0);
                SeedSyntheticOffscreenBluePreview(control, target);
                Assert.False(control.PanPreviewIntersectsForTesting);

                if (boundary == 0)
                {
                    control.AfterCandidatePreviewCaptureForTesting = _ =>
                    {
                        boundaryCalls++;
                        adapter.RetireAcceptedContentForTesting();
                    };
                }
                else if (boundary == 1)
                {
                    control.BeforeCandidatePreviewHandoffForTesting = () =>
                    {
                        boundaryCalls++;
                        adapter.RetireAcceptedContentForTesting();
                    };
                }
                else
                {
                    control.BeforeCandidatePreviewHandoffForTesting = () =>
                    {
                        boundaryCalls++;
                        control.PresentationMessageSinkForTesting = _ =>
                        {
                            sinkThrowObserved = true;
                            throw new InvalidOperationException("candidate preview sink failure");
                        };
                    };
                }

                var before = model.Snapshot.Revision;
                model.SetCamera(new MapCamera(target, 0));
                await Eventually(() => model.Snapshot.Revision > before
                    && setup.Sources[0].GatedFetches > 0);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return boundaryCalls > 0 && (boundary != 2 || sinkThrowObserved);
                });

                Assert.Equal(acceptedIdentity, control.AdapterFrameIdentityForTesting);
                Assert.Same(acceptedSnapshot, control.AdapterAcceptedSnapshotForTesting);
                Assert.Same(attribution, control.CurrentAttribution);
                if (boundary == 0)
                {
                    Assert.NotEmpty(captureOutcomes);
                    Assert.All(captureOutcomes, outcome =>
                    {
                        Assert.False(outcome.Current);
                        Assert.Null(outcome.Intersects); // Short-circuited after stale check.
                        Assert.False(outcome.Published);
                    });
                }
                if (boundary == 2)
                {
                    Assert.NotNull(control.PanPreviewCandidateIdentityForTesting);
                    Assert.False(control.PanPreviewCandidateIdentityForTesting!.Value.IsComplete);
                    Assert.True(control.PanPreviewIntersectsForTesting);
                    Assert.True(control.PanPreviewImageForTesting!.HasImage);
                }
                else
                {
                    Assert.Null(control.PanPreviewCandidateIdentityForTesting);
                    Assert.Null(control.PanPreviewViewportForTesting);
                }
            }
            finally
            {
                control.AfterCandidatePreviewCaptureForTesting = null;
                control.BeforeCandidatePreviewHandoffForTesting = null;
                control.PresentationMessageSinkForTesting = null;
                setup.Sources[0].ReleaseHeldTile();
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanBuffer_RecenterRefreshesPreviewWithoutPublishingIntermediateCamera()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var clock = new InertiaClock();
            var control = new MapControl(animationFrameScheduler: null, coordinatorOptions: null, timeProvider: clock);
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreatePixelContent("buffer-recenter", "#ff0000", "credit");
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameLifetimeForTesting is not null
                        && control.PanPreviewViewportForTesting is null;
                });
                var originalCenter = adapter.SessionViewportForTesting.Camera.CenterWorld;
                var sequence = adapter.InputSequenceForTesting;
                // Cross half the actual margin on each move so both background recenterings run.
                var recenterDistance = (adapter.SessionViewportForTesting.Metrics.LogicalSize.Width - 320) / 4 + 10;

                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160 + recenterDistance, 160));
                Assert.True(control.PanPreviewActiveForTesting);
                Assert.Equal(sequence, adapter.InputSequenceForTesting);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.PanPreviewViewportForTesting is { } preview
                        && preview.Camera.CenterWorld != originalCenter;
                });
                var firstBufferedCenter = control.PanPreviewViewportForTesting!.Camera.CenterWorld;
                Assert.Equal(sequence, adapter.InputSequenceForTesting);

                window.MouseMove(new Point(160 + 2 * recenterDistance, 160));
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.PanPreviewViewportForTesting is { } preview
                        && preview.Camera.CenterWorld != firstBufferedCenter
                        && preview.Camera.CenterWorld == adapter.SessionViewportForTesting.Camera.CenterWorld;
                });
                Assert.Equal(sequence, adapter.InputSequenceForTesting);
                clock.Advance(170);
                window.MouseUp(new Point(160 + 2 * recenterDistance, 160), MouseButton.Left);
                Assert.Equal(sequence + 1, adapter.InputSequenceForTesting);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.PanPreviewActiveForTesting
                        && control.AdapterFrameIdentityForTesting?.SnapshotRevision == model.Snapshot.Revision;
                });
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public void PanProgress_FillsTransparentPixelsWithoutDarkeningTranslucentPixels()
    {
        var info = new SKImageInfo(2, 1, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var previousSurface = SKSurface.Create(info)!;
        using var red = new SKPaint { Color = new SKColor(200, 40, 40, 128) };
        previousSurface.Canvas.DrawRect(SKRect.Create(0, 0, 1, 1), red);
        using var previous = previousSurface.Snapshot();

        using var candidateSurface = SKSurface.Create(info)!;
        using var blue = new SKPaint { Color = new SKColor(40, 40, 200, 128) };
        candidateSurface.Canvas.DrawRect(SKRect.Create(0, 0, 2, 1), blue);
        using var candidate = candidateSurface.Snapshot();

        using var mergedSurface = SKSurface.Create(info)!;
        PanPreviewImage.CompositeProgress(mergedSurface.Canvas, previous, candidate,
            SKRect.Create(0, 0, 2, 1), SKRect.Create(0, 0, 2, 1));
        using var merged = mergedSurface.Snapshot();
        using var previousPixels = SKBitmap.FromImage(previous);
        using var candidatePixels = SKBitmap.FromImage(candidate);
        using var mergedPixels = SKBitmap.FromImage(merged);
        Assert.Equal(previousPixels.GetPixel(0, 0), mergedPixels.GetPixel(0, 0));
        Assert.Equal(candidatePixels.GetPixel(1, 0), mergedPixels.GetPixel(1, 0));
    }

    [Fact]
    public void PanProgress_OpaquePreviousGeometryMasksNewLabelPixels()
    {
        // Diagnostic: use colored marks instead of fonts/collision/assets to
        // isolate whether the whole-raster merge can update a label at all.
        var info = new SKImageInfo(3, 1, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var previousSurface = SKSurface.Create(info)!;
        previousSurface.Canvas.Clear(SKColors.White);
        using var oldLabel = new SKPaint { Color = SKColors.Red };
        previousSurface.Canvas.DrawRect(SKRect.Create(0, 0, 1, 1), oldLabel);
        using var previous = previousSurface.Snapshot();
        using var candidateSurface = SKSurface.Create(info)!;
        candidateSurface.Canvas.Clear(SKColors.White);
        using var newLabel = new SKPaint { Color = SKColors.Blue };
        candidateSurface.Canvas.DrawRect(SKRect.Create(1, 0, 1, 1), newLabel);
        using var candidate = candidateSurface.Snapshot();
        using var mergedSurface = SKSurface.Create(info)!;
        PanPreviewImage.CompositeProgress(mergedSurface.Canvas, previous, candidate,
            SKRect.Create(0, 0, 3, 1), SKRect.Create(0, 0, 3, 1));
        using var merged = mergedSurface.Snapshot();
        using var mergedPixels = SKBitmap.FromImage(merged);
        using var candidatePixels = SKBitmap.FromImage(candidate);
        Assert.Equal(SKColors.Red, mergedPixels.GetPixel(0, 0));
        Assert.Equal(SKColors.White, mergedPixels.GetPixel(1, 0));
        Assert.Equal(SKColors.White, candidatePixels.GetPixel(0, 0));
        Assert.Equal(SKColors.Blue, candidatePixels.GetPixel(1, 0));
        // Exchanging for the complete candidate therefore changes BOTH marks.
        // This proves a merge property, not the source of real label changes.
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanRelease_KeepsTranslatedPreviewWhileRefreshedTilesAreIncomplete()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var acceptedEvents = new ConcurrentQueue<R0InternalEvent>();
            control.EnableR0Correlation(value =>
            {
                if (value.Kind == R0InternalEventKind.AdapterAccepted) acceptedEvents.Enqueue(value);
            });
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            Setup? setup = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                setup = CreateTwoSourcePixelContent();
                var placement = new TilePlacement(new TileId(3, 4, 4), 0);
                var center = TileGrid.TileLocalToWorld(new TileLocalPoint(256, 256),
                    new TileGeometryContext(placement, 512));
                model = new MapModel(adapter, new MapCamera(WebMercator.Unproject(center), 3),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && control.AdapterFrameLifetimeForTesting is not null
                        && Enumerable.Range(0, pixels.Height)
                            .Any(y => IsRed(pixels.GetPixel(160, y)));
                });
                using var beforeFrame = window.CaptureRenderedFrame();
                using var before = Decode(beforeFrame);
                var initialRow = RedRowCenterAtX(before, 160);
                Assert.InRange(initialRow, 150, 170);
                var initialView = adapter.SessionViewportForTesting;
                Assert.Equal(new SizeD(320 + 2 * 500, 320 + 2 * 500), initialView.Metrics.LogicalSize);
                TileId[] Coverage(ViewportSnapshot view) => TileCoverage.ComputeNorthUp(
                    view.Camera.CenterWorld, view.Camera.Zoom, view.Metrics,
                    setup.Sources[1].Descriptor.Pyramid).Select(p => p.Tile).Distinct().ToArray();
                var initialTiles = Coverage(initialView);
                Assert.Equal((from y in new[] { 3, 4, 5 } from x in new[] { 3, 4, 5 } select new TileId(3, x, y)).ToHashSet(), initialTiles.ToHashSet());
                var initialIdentity = control.AdapterFrameIdentityForTesting!.Value;
                var initialAccepted = control.AdapterAcceptedSnapshotForTesting!;
                var initialInput = adapter.InputSequenceForTesting;
                var initialStatus = control.ImageGenerationStatus;

                setup.Sources[1].HoldOneTile();
                var previewStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 288));
                const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                Assert.Equal(false, typeof(MapControl).GetField("_panPreviewHeldForBuffer", fields)!.GetValue(control));
                Assert.Null(control.PanPreviewCandidateIdentityForTesting);
                var ordinaryPreview = Assert.IsType<PanPreviewImage>(
                    typeof(MapControl).GetField("_panPreviewImage", fields)!.GetValue(control));
                Assert.True(ordinaryPreview.IsDisplayEligible);
                Assert.Equal(initialInput, adapter.InputSequenceForTesting);
                Assert.Equal(initialIdentity, control.AdapterFrameIdentityForTesting);
                Assert.Same(initialAccepted, control.AdapterAcceptedSnapshotForTesting);
                Assert.Equal(initialStatus, control.ImageGenerationStatus);
                window.MouseUp(new Point(160, 288), MouseButton.Left);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return setup.Sources[1].GatedFetches > 0;
                });
                var pendingView = adapter.SessionViewportForTesting;
                Assert.Equal(new SizeD(320 + 2 * 500, 320 + 2 * 500), pendingView.Metrics.LogicalSize);
                var pendingTiles = Coverage(pendingView);
                Assert.Equal(new[] { new TileId(3, 3, 2), new TileId(3, 4, 2), new TileId(3, 5, 2) }, pendingTiles.Except(initialTiles).OrderBy(tile => tile.X).ToArray());
                Assert.Empty(initialTiles.Except(pendingTiles));

                Assert.Null(typeof(MapControl).GetField("_panReleaseSnapshot", fields)!.GetValue(control));
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.PanPreviewCompositedIncompleteForTesting > 0;
                });
                var retainedPreview = Assert.IsType<PanPreviewImage>(
                    typeof(MapControl).GetField("_panPreviewImage", fields)!.GetValue(control));
                Assert.True(retainedPreview.IsDisplayEligible);
                using var duringFrame = window.CaptureRenderedFrame();
                using var during = Decode(duringFrame);
                Assert.True(control.PanPreviewActiveForTesting);

                Assert.InRange(RedRowCenterAtX(during, 160) - initialRow, 127, 129);
                Assert.Equal(initialInput + 1, adapter.InputSequenceForTesting);
                Assert.Equal(initialIdentity, control.AdapterFrameIdentityForTesting);
                Assert.Same(initialAccepted, control.AdapterAcceptedSnapshotForTesting);
                Assert.Equal(initialStatus, control.ImageGenerationStatus);
                Assert.True(model.Snapshot.Revision > initialAccepted.Revision);

                var previewEnded = System.Diagnostics.Stopwatch.GetTimestamp();
                setup.Sources[1].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.PanPreviewActiveForTesting
                        && control.AdapterFrameIdentityForTesting is { IsComplete: true } identity
                        && adapter.IsFrameCurrent(identity);
                });
                Assert.Equal(model.Snapshot.Camera, control.AdapterAcceptedSnapshotForTesting!.Camera);
                Assert.Equal(model.Snapshot.Revision, control.AdapterAcceptedSnapshotForTesting.Revision);
                Assert.True(control.AdapterFrameIdentityForTesting!.Value.SnapshotRevision > initialIdentity.SnapshotRevision);
                using var finalFrame = window.CaptureRenderedFrame();
                using var final = Decode(finalFrame);
                Assert.InRange(RedRowCenterAtX(final, 160) - initialRow, 127, 129);

                // Check the event written by the formal commit, not the
                // retained preview's draw, placement, or capacity diagnostic.
                var finalFrameId = control.AdapterFrameLifetimeForTesting!.Frame.HostingFrame;
                var collector = control.R0CorrelationCollectorForTesting!;
                await collector.DisposeAsync();
                await collector.ReaderCompletion;
                Assert.DoesNotContain(acceptedEvents,
                    value => value.StopwatchTicks >= previewStarted && value.StopwatchTicks < previewEnded);
                Assert.Single(acceptedEvents, value => value.StopwatchTicks >= previewEnded
                    && value.HostingFrame == finalFrameId);
                Assert.True(collector.Ledger.IsValid);
            }
            finally
            {
                setup?.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanPreview_AddsTilesThatFinishWhileThePointerIsStillDown()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent();
            setup.Sources[1].HoldOneTile();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting is { IsComplete: false, ItemCount: > 0 }
                        && control.AdapterFrameLifetimeForTesting is not null;
                });
                Assert.True(setup.Sources[1].GatedFetches > 0);
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 180));
                Assert.True(control.PanPreviewActiveForTesting);
                var sequence = adapter.InputSequenceForTesting;

                setup.Sources[1].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    return control.PanPreviewActiveForTesting
                        && Enumerable.Range(0, pixels.Height)
                            .Any(y => IsRed(pixels.GetPixel(160, y)));
                });
                using var refreshedFrame = window.CaptureRenderedFrame();
                using var refreshed = Decode(refreshedFrame);
                Assert.InRange(RedRowCenterAtX(refreshed, 160), 175, 185);
                Assert.Equal(sequence, adapter.InputSequenceForTesting);
                window.MouseUp(new Point(160, 180), MouseButton.Left);
            }
            finally
            {
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanRelease_AtFractionalMapCameraEventuallyAdmitsFinalFrame()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 1024, Height = 720, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreatePixelContent("fractional-pan", "#ff0000", "credit");
                model = new MapModel(adapter,
                    new MapCamera(new LngLat(135.593256889419, 34.8376352201565), 14),
                    new MapViewport(1024, 720, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true;
                });

                window.MouseDown(new Point(300, 300), MouseButton.Left);
                window.MouseMove(new Point(540, 300));
                Assert.True(control.PanPreviewActiveForTesting);
                window.MouseUp(new Point(540, 300), MouseButton.Left);
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.PanPreviewActiveForTesting
                        && control.AdapterFrameIdentityForTesting?.SnapshotRevision == model.Snapshot.Revision;
                });
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ZoomAfterPendingPan_KeepsMovedPreviewUntilLatestFrameCompletes(bool holdZoomMessages)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent(tile: PixelLineTileAtY(432));
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var tilePixels = 512 * Math.Sqrt(2);
                var tileWorld = 2 * WebMercator.WorldExtentMeters / 4;
                // The 1320px buffer starts 10px below a tile boundary. A 20px
                // pan must add an uncached row, while the red feature stays visible.
                var initialWorldY = WebMercator.WorldExtentMeters - (1 + 670 / tilePixels) * tileWorld;
                var initialCenter = WebMercator.Unproject(new WorldXY(0, initialWorldY));
                model = new MapModel(adapter, new MapCamera(initialCenter, 2.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && Enumerable.Range(0, pixels.Height)
                            .Any(y => IsRed(pixels.GetPixel(160, y)));
                });
                var initialIdentity = control.AdapterFrameIdentityForTesting!.Value;
                var initialCamera = control.AdapterAcceptedSnapshotForTesting!.Camera;
                using var initialRendered = window.CaptureRenderedFrame();
                using var initialPixels = Decode(initialRendered);

                Assert.Equal(2, adapter.SessionForTesting.BranchesForTesting.Count);
                foreach (var branch in adapter.SessionForTesting.BranchesForTesting)
                {
                    var submission = branch.CurrentSubmission;
                    Assert.Equal(new[] { new TileId(2, 1, 1), new TileId(2, 2, 1), new TileId(2, 1, 2), new TileId(2, 2, 2) },
                        submission.Targets.Select(p => p.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));
                    Assert.NotNull(submission.Handle);
                    var work = branch.Coordinator.CaptureWorkDiagnostics(submission.Handle);
                    Assert.NotNull(work);
                    Assert.All(work.Items.Values, item => Assert.Equal(TileLoadOutcomeKind.Ready, item.Outcome?.Kind));
                }
                var initialRevision = model.Snapshot.Revision;
                setup.Sources[1].HoldAllTiles();
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 180));
                window.MouseUp(new Point(160, 180), MouseButton.Left);
                var expectedY = initialWorldY + 20 / tilePixels * tileWorld;
                await Eventually(() => model.Snapshot.Revision > initialRevision
                    && adapter.SnapshotForTesting?.Revision == model.Snapshot.Revision
                    && Math.Abs(adapter.SessionForTesting.ViewportForTesting.Camera.CenterWorld.X) < 1e-6
                    && Math.Abs(adapter.SessionForTesting.ViewportForTesting.Camera.CenterWorld.Y - expectedY) < 1e-6
                    && adapter.SessionForTesting.ViewportForTesting.Camera.Zoom == 2.5
                    && adapter.SessionForTesting.ViewportForTesting.Metrics == new ViewportMetrics(new SizeD(1320, 1320), 1));
                await Eventually(() => setup.Sources[1].GatedFetches > 0);
                foreach (var branch in adapter.SessionForTesting.BranchesForTesting)
                {
                    var submission = branch.CurrentSubmission;
                    Assert.Equal(new[] { new TileId(2, 1, 0), new TileId(2, 2, 0), new TileId(2, 1, 1), new TileId(2, 2, 1),
                        new TileId(2, 1, 2), new TileId(2, 2, 2) },
                        submission.Targets.Select(p => p.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));
                }
                var redBranch = Assert.Single(adapter.SessionForTesting.BranchesForTesting,
                    branch => branch.Binding.Identity.SourceId == "red");
                var redSubmission = redBranch.CurrentSubmission;
                Assert.NotNull(redSubmission.Handle);
                foreach (var tile in new[] { new TileId(2, 1, 0), new TileId(2, 2, 0) })
                {
                    var acquired = redSubmission.Handle.TryAcquire(tile);
                    try
                    {
                        Assert.Equal(TileLoadOutcomeKind.Pending, acquired.Outcome.Kind);
                        Assert.Null(acquired.Lease);
                    }
                    finally { acquired.Lease?.Dispose(); }
                }
                Assert.True(control.PanPreviewActiveForTesting);
                var panRevision = model.Snapshot.Revision;
                using var panned = window.CaptureRenderedFrame();
                using var pannedPixels = Decode(panned);
                Assert.InRange(RedRowCenterAtX(pannedPixels, 160)
                    - RedRowCenterAtX(initialPixels, 160), 19, 21);

                var anchor = new Point(230, 105);
                var heldZoomMessages = new List<PresentationMessage>();
                if (holdZoomMessages) control.PresentationMessageSinkForTesting = heldZoomMessages.Add;
                window.MouseWheel(anchor, new Vector(0, -1));
                await Eventually(() => model.Snapshot.Revision > panRevision);
                var zoomOutRevision = model.Snapshot.Revision;
                var zoomOutCamera = model.Snapshot.Camera;
                var zoomOutViewport = model.Snapshot.Viewport;
                if (holdZoomMessages)
                {
                    using var beforeDelivery = window.CaptureRenderedFrame();
                    Assert.NotEmpty(heldZoomMessages);
                    Assert.NotEqual(WebMercator.Project(zoomOutCamera.Center), control.CompositionDrawnPositionForTesting?.Center);
                }
                await WaitForZoomDraw(zoomOutCamera, zoomOutViewport);
                using var zoomedOut = window.CaptureRenderedFrame();
                using var zoomedOutPixels = Decode(zoomedOut);
                Assert.True(control.PanPreviewActiveForTesting);
                AssertPreviewAtCamera(control, model.Snapshot.Camera, zoomedOutPixels);

                window.MouseWheel(anchor, new Vector(0, 1));
                await Eventually(() => model.Snapshot.Revision > zoomOutRevision);
                await WaitForZoomDraw(model.Snapshot.Camera, model.Snapshot.Viewport);
                using var displayed = window.CaptureRenderedFrame();
                using var displayedPixels = Decode(displayed);

                Assert.True(control.PanPreviewActiveForTesting);
                Assert.Equal(initialIdentity, control.AdapterFrameIdentityForTesting);
                Assert.Equal(initialCamera, control.AdapterAcceptedSnapshotForTesting!.Camera);
                Assert.True(model.Snapshot.Revision > initialIdentity.SnapshotRevision);
                Assert.Equal(initialCamera.Zoom, model.Snapshot.Camera.Zoom);
                Assert.NotEqual(initialCamera, model.Snapshot.Camera);
                Assert.Equal(pannedPixels.Pixels, displayedPixels.Pixels);

                var transferFailures = 0;
                control.TransferPresentationInjectionForTesting = _ =>
                    throw new InvalidOperationException("held preview transfer failure");
                control.TransferFailureObserverForTesting = _ => transferFailures++;
                setup.Sources[1].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return transferFailures > 0;
                });
                using var failedTransfer = window.CaptureRenderedFrame();
                using var failedPixels = Decode(failedTransfer);
                Assert.True(control.PanPreviewActiveForTesting);
                Assert.Equal(pannedPixels.Pixels, failedPixels.Pixels);

                control.TransferPresentationInjectionForTesting = null;
                var desired = model.Snapshot.Camera;
                model.SetCamera(new MapCamera(
                    new LngLat(desired.Center.Longitude + 0.01, desired.Center.Latitude),
                    desired.Zoom));
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.PanPreviewActiveForTesting
                        && control.AdapterFrameIdentityForTesting?.SnapshotRevision == model.Snapshot.Revision;
                });
                using var completed = window.CaptureRenderedFrame();
                using var completedPixels = Decode(completed);
                Assert.NotEqual(initialPixels.Pixels, completedPixels.Pixels);

                async Task WaitForZoomDraw(MapCamera camera, MapViewport viewport)
                {
                    if (heldZoomMessages.Count > 0)
                    {
                        control.PresentationMessageSinkForTesting = null;
                        var visual = (global::Avalonia.Rendering.Composition.CompositionCustomVisual)typeof(MapControl)
                            .GetField("_compositionMapVisual", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
                        foreach (var message in heldZoomMessages) visual.SendHandlerMessage(message);
                        heldZoomMessages.Clear();
                    }
                    await Eventually(() =>
                    {
                        using var frame = window.CaptureRenderedFrame();
                        var packet = control.CompositionPacketForTesting;
                        if (packet is null || packet.Position.Zoom != camera.Zoom
                            || packet.Position.LogicalSize != new SizeD(viewport.Width, viewport.Height)
                            || packet.Position.DeviceScale != viewport.DeviceScale
                            || Math.Abs(packet.Position.Center.X - WebMercator.Project(camera.Center).X) > 1e-6
                            || Math.Abs(packet.Position.Center.Y - WebMercator.Project(camera.Center).Y) > 1e-6) return false;
                        return control.CompositionDrawnRevisionForTesting == packet.Stamp.Revision
                            && control.CompositionDrawnPositionForTesting == packet.Position;
                    });
                }

            }
            finally
            {
                control.PresentationMessageSinkForTesting = null;
                control.TransferPresentationInjectionForTesting = null;
                control.TransferFailureObserverForTesting = null;
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ZoomOutAfterPendingPan_SwitchesFromMovedPreviewToDifferentZoomPixels()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreatePixelContent("preview-zoom", "#ff0000", "preview-credit", PixelLineTileAtY(432));
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var tilePixels = 512 * Math.Sqrt(2);
                var tileWorld = 2 * WebMercator.WorldExtentMeters / 4;
                var initialWorldY = WebMercator.WorldExtentMeters - (1 + 670 / tilePixels) * tileWorld;
                var initialCenter = WebMercator.Unproject(new WorldXY(0, initialWorldY));
                model = new MapModel(adapter, new MapCamera(initialCenter, 2.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                model.AddOverlay(new MapMarker(
                    "preview-marker", new LngLat(5, initialCenter.Latitude),
                    new MapOverlayColor(0, 220, 0, 255), diameter: 10));
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && Enumerable.Range(0, pixels.Height)
                            .Any(y => IsRed(pixels.GetPixel(160, y)));
                });

                var initialBranch = Assert.Single(adapter.SessionForTesting.BranchesForTesting);
                var initialSubmission = initialBranch.CurrentSubmission;
                Assert.Equal(new[] { new TileId(2, 1, 1), new TileId(2, 2, 1), new TileId(2, 1, 2), new TileId(2, 2, 2) },
                    initialSubmission.Targets.Select(p => p.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));
                Assert.NotNull(initialSubmission.Handle);
                var initialWork = initialBranch.Coordinator.CaptureWorkDiagnostics(initialSubmission.Handle);
                Assert.NotNull(initialWork);
                Assert.All(initialWork.Items.Values, item => Assert.Equal(TileLoadOutcomeKind.Ready, item.Outcome?.Kind));
                var initialRevision = model.Snapshot.Revision;
                setup.Sources[0].HoldAllTiles();
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 180));
                window.MouseUp(new Point(160, 180), MouseButton.Left);
                var expectedY = initialWorldY + 20 / tilePixels * tileWorld;
                await Eventually(() => model.Snapshot.Revision > initialRevision
                    && adapter.SnapshotForTesting?.Revision == model.Snapshot.Revision
                    && Math.Abs(adapter.SessionForTesting.ViewportForTesting.Camera.CenterWorld.X) < 1e-6
                    && Math.Abs(adapter.SessionForTesting.ViewportForTesting.Camera.CenterWorld.Y - expectedY) < 1e-6
                    && adapter.SessionForTesting.ViewportForTesting.Camera.Zoom == 2.5
                    && adapter.SessionForTesting.ViewportForTesting.Metrics == new ViewportMetrics(new SizeD(1320, 1320), 1));
                await Eventually(() => setup.Sources[0].GatedFetches > 0);
                var pendingBranch = Assert.Single(adapter.SessionForTesting.BranchesForTesting);
                var pendingSubmission = pendingBranch.CurrentSubmission;
                Assert.Equal(new[] { new TileId(2, 1, 0), new TileId(2, 2, 0), new TileId(2, 1, 1), new TileId(2, 2, 1),
                    new TileId(2, 1, 2), new TileId(2, 2, 2) },
                    pendingSubmission.Targets.Select(p => p.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));
                Assert.NotNull(pendingSubmission.Handle);
                foreach (var tile in new[] { new TileId(2, 1, 0), new TileId(2, 2, 0) })
                {
                    var acquired = pendingSubmission.Handle.TryAcquire(tile);
                    try
                    {
                        Assert.Equal(TileLoadOutcomeKind.Pending, acquired.Outcome.Kind);
                        Assert.Null(acquired.Lease);
                    }
                    finally { acquired.Lease?.Dispose(); }
                }
                using var movedFrame = window.CaptureRenderedFrame();
                using var moved = Decode(movedFrame);
                var movedRow = RedRowCenterAtX(moved, 160);
                Assert.True(control.PanPreviewActiveForTesting);
                Assert.True(ContainsColor(moved, IsGreen));
                Assert.Equal("preview-credit", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);

                var before = model.Snapshot.Revision;
                window.MouseWheel(new Point(230, 40), new Vector(0, -10));
                await Eventually(() => model.Snapshot.Revision > before);
                Assert.Equal(0, model.Snapshot.Camera.Zoom);
                using var waitingFrame = window.CaptureRenderedFrame();
                using var waiting = Decode(waitingFrame);
                Assert.True(control.PanPreviewActiveForTesting);
                Assert.Equal(moved.Pixels, waiting.Pixels);
                Assert.True(ContainsColor(waiting, IsGreen));
                Assert.Equal("preview-credit", Assert.Single(control.CurrentAttribution!.Entries).DisplayText);
                var attributionCorner = waiting.GetPixel(318, 318);
                Assert.True(attributionCorner.Red < 100 && attributionCorner.Green < 100
                    && attributionCorner.Blue < 100);
                var clampedCamera = model.Snapshot.Camera;
                control.ApplyWheelForTesting(-1, new Point(230, 40));
                Assert.Equal(clampedCamera, model.Snapshot.Camera);
                Assert.False(control.ApplyWheelForTesting(double.NaN, new Point(230, 40)));
                using var rejectedFrame = window.CaptureRenderedFrame();
                using var rejected = Decode(rejectedFrame);
                Assert.Equal(waiting.Pixels, rejected.Pixels);

                setup.Sources[0].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.PanPreviewActiveForTesting
                        && control.AdapterFrameIdentityForTesting?.SnapshotRevision == model.Snapshot.Revision;
                });
                using var completedFrame = window.CaptureRenderedFrame();
                using var completed = Decode(completedFrame);
                Assert.Equal(0, control.AdapterAcceptedSnapshotForTesting!.Camera.Zoom);
                Assert.True(Math.Abs(RedRowCenterAtX(completed, 160) - movedRow) >= 4);
            }
            finally
            {
                setup.Sources[0].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ZoomReturnAfterLargePendingPan_KeepsIncompletePixelsInVisualPreviewCoordinates()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var originalTraceVariable = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
            var originalOutput = Console.Out;
            using var traceOutput = new StringWriter();
            Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", "1");
            Console.SetOut(traceOutput);
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent(tile: PixelLineTileAtY(433));
            ulong returnRevision = 0;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var tilePixels = 512 * Math.Sqrt(2);
                var tileWorld = 2 * WebMercator.WorldExtentMeters / 8;
                var initialWorldY = WebMercator.WorldExtentMeters - (1 + 670 / tilePixels) * tileWorld;
                var initialCenter = WebMercator.Unproject(new WorldXY(0, initialWorldY));
                model = new MapModel(adapter, new MapCamera(initialCenter, 3.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && RedRowsAtX(pixels, 160).Length > 0;
                });
                using var initialFrame = window.CaptureRenderedFrame();
                using var initial = Decode(initialFrame);
                var initialRedRows = RedRowsAtX(initial, 160);
                Assert.InRange(RedRowCenterAtX(initial, 160), 101, 103);
                Assert.Equal(2, adapter.SessionForTesting.BranchesForTesting.Count);
                foreach (var branch in adapter.SessionForTesting.BranchesForTesting)
                {
                    var submission = branch.CurrentSubmission;
                    Assert.Equal(new[] { new TileId(3, 3, 1), new TileId(3, 4, 1), new TileId(3, 3, 2), new TileId(3, 4, 2) },
                        submission.Targets.Select(p => p.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));
                    Assert.NotNull(submission.Handle);
                    var work = branch.Coordinator.CaptureWorkDiagnostics(submission.Handle);
                    Assert.NotNull(work);
                    Assert.All(work.Items.Values, item => Assert.Equal(TileLoadOutcomeKind.Ready, item.Outcome?.Kind));
                }

                bool RequestApplied(double zoom)
                {
                    var expectedCenter = WebMercator.Project(model.Snapshot.Camera.Center);
                    var viewport = adapter.SessionForTesting.ViewportForTesting;
                    return adapter.SnapshotForTesting?.Revision == model.Snapshot.Revision
                        && viewport.Camera.Zoom == zoom
                        && Math.Abs(viewport.Camera.CenterWorld.X - expectedCenter.X) < 1e-6
                        && Math.Abs(viewport.Camera.CenterWorld.Y - expectedCenter.Y) < 1e-6;
                }

                bool BlueReady()
                {
                    var branch = Assert.Single(adapter.SessionForTesting.BranchesForTesting,
                        branch => branch.Binding.Identity.SourceId == "blue");
                    var submission = branch.CurrentSubmission;
                    if (submission.Targets.Count == 0 || submission.Handle is null) return false;
                    var work = branch.Coordinator.CaptureWorkDiagnostics(submission.Handle);
                    return work is not null && submission.Targets.All(target =>
                        work.Items.TryGetValue(target.Tile, out var item)
                        && item.Outcome?.Kind == TileLoadOutcomeKind.Ready);
                }

                void AssertRedPending(int zoom, bool onlyNewRow)
                {
                    var branch = Assert.Single(adapter.SessionForTesting.BranchesForTesting,
                        branch => branch.Binding.Identity.SourceId == "red");
                    var submission = branch.CurrentSubmission;
                    Assert.NotEmpty(submission.Targets);
                    Assert.All(submission.Targets, target => Assert.Equal(zoom, target.Tile.Z));
                    Assert.NotNull(submission.Handle);
                    var pendingTiles = submission.Targets.Select(target => target.Tile)
                        .Where(tile => !onlyNewRow || tile.Y == 0).ToArray();
                    Assert.NotEmpty(pendingTiles);
                    foreach (var tile in pendingTiles)
                    {
                        var acquired = submission.Handle.TryAcquire(tile);
                        try
                        {
                            Assert.Equal(TileLoadOutcomeKind.Pending, acquired.Outcome.Kind);
                            Assert.Null(acquired.Lease);
                        }
                        finally { acquired.Lease?.Dispose(); }
                    }
                }

                setup.Sources[1].HoldAllTiles();
                var beforeZoomOut = model.Snapshot.Revision;
                window.MouseWheel(new Point(160, 160), new Vector(0, -6));
                await Eventually(() => model.Snapshot.Revision > beforeZoomOut && control.Zoom == 2
                    && RequestApplied(2) && BlueReady());
                Assert.True(setup.Sources[1].GatedFetches > 0);
                AssertRedPending(2, onlyNewRow: false);

                using var displayedBeforePanFrame = window.CaptureRenderedFrame();
                using var displayedBeforePan = Decode(displayedBeforePanFrame);
                var displayedBeforePanRows = RedRowsAtX(displayedBeforePan, 160);
                Assert.NotEmpty(displayedBeforePanRows);
                var beforePan = model.Snapshot.Revision;
                var expectedPanCenter = CenterAfterPointerMove(model.Snapshot.Camera,
                    new Point(160, 160), new Point(160, 260));
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 260));
                Assert.True(control.PanPreviewActiveForTesting);
                window.MouseUp(new Point(160, 260), MouseButton.Left);
                await Eventually(() => model.Snapshot.Revision > beforePan && RequestApplied(2) && BlueReady());
                AssertCameraNear(expectedPanCenter, 2, model.Snapshot.Camera);
                AssertRedPending(2, onlyNewRow: false);
                using var movedFrame = window.CaptureRenderedFrame();
                using var moved = Decode(movedFrame);
                var movedRedRows = RedRowsAtX(moved, 160);
                Assert.NotEmpty(movedRedRows);
                Assert.InRange(
                    ((movedRedRows[0] + movedRedRows[^1]) / 2) - ((displayedBeforePanRows[0] + displayedBeforePanRows[^1]) / 2),
                    99, 101);

                var compositesBeforeReturn = control.PanPreviewCompositedIncompleteForTesting;
                var skippedBeforeReturn = control.PanPreviewSkippedIncompleteForTesting;
                var beforeZoomReturn = model.Snapshot.Revision;
                window.MouseWheel(new Point(160, 160), new Vector(0, 6));
                await Eventually(() => model.Snapshot.Revision > beforeZoomReturn && control.Zoom == 3.5
                    && RequestApplied(3.5) && BlueReady());
                returnRevision = model.Snapshot.Revision;
                foreach (var branch in adapter.SessionForTesting.BranchesForTesting)
                    Assert.Equal(new[] { new TileId(3, 3, 0), new TileId(3, 4, 0), new TileId(3, 3, 1), new TileId(3, 4, 1),
                        new TileId(3, 3, 2), new TileId(3, 4, 2) },
                        branch.CurrentSubmission.Targets.Select(p => p.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));
                AssertRedPending(3, onlyNewRow: true);
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.PanPreviewSkippedIncompleteForTesting > skippedBeforeReturn;
                });
                Assert.Equal(compositesBeforeReturn, control.PanPreviewCompositedIncompleteForTesting);

                using var incompleteFrame = window.CaptureRenderedFrame();
                using var incomplete = Decode(incompleteFrame);
                var incompleteRedRows = RedRowsAtX(incomplete, 160);
                AssertPreviewAtCamera(control, model.Snapshot.Camera, incomplete);
                Assert.Equal(3.5, model.Snapshot.Camera.Zoom);

                setup.Sources[1].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.PanPreviewActiveForTesting
                        && control.AdapterFrameIdentityForTesting is { IsComplete: true } identity
                        && identity.SnapshotRevision == model.Snapshot.Revision;
                });
                Assert.Equal(3.5, control.AdapterAcceptedSnapshotForTesting!.Camera.Zoom);
            }
            finally
            {
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
                Console.SetOut(originalOutput);
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", originalTraceVariable);
            }

            var traceEvents = ParseFrameTraceEvents(traceOutput.ToString());
            var operation = traceEvents.GroupBy(item => (item["s"], item["o"]))
                .First(group => group.Any(item => item["st"] == "Request" && item["rev"] == returnRevision.ToString())
                    && group.Any(item => item["st"] == "Candidate" && item["r"] == "CandidateAcquired"
                        && item["rev"] == returnRevision.ToString() && item["c"] == "0" && int.Parse(item["n"]) > 0)
                    && group.Any(item => item["st"] == "Dec" && item["sel"] == "keep" && item["r"] == "prevzoom"));
            var candidate = Assert.Single(operation, item => item["st"] == "Candidate");
            var compositeDecision = Assert.Single(operation, item => item["st"] == "Dec");
            Assert.Equal(candidate["rev"], compositeDecision["rev"]);
            Assert.Equal("3.5", compositeDecision["rq"]);
            Assert.Equal("3.5", compositeDecision["cz"]);
            Assert.Equal("2", compositeDecision["pv"]);
            Assert.Contains("cm1", compositeDecision["f"], StringComparison.Ordinal);
            Assert.Contains("qz1", compositeDecision["f"], StringComparison.Ordinal);
            Assert.Contains("mt1", compositeDecision["f"], StringComparison.Ordinal);
            Assert.Contains("pz0", compositeDecision["f"], StringComparison.Ordinal);
            Assert.Contains("cu1", compositeDecision["f"], StringComparison.Ordinal);
            Assert.All(traceOutput.ToString().Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries),
                static line => Assert.True(line.Length <= 256, $"trace line length {line.Length}"));
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PanDuringPendingZoom_DoesNotCompositeDifferentZoomProgress()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var originalTraceVariable = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
            var originalOutput = Console.Out;
            using var traceOutput = new StringWriter();
            Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", "1");
            Console.SetOut(traceOutput);
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent(tile: PixelLineTileAtY(433));
            ulong panRevision = 0;
            ulong nextZoomRevision = 0;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var tilePixels = 512 * Math.Sqrt(2);
                var tileWorld = 2 * WebMercator.WorldExtentMeters / 8;
                var initialWorldY = WebMercator.WorldExtentMeters - (1 + 670 / tilePixels) * tileWorld;
                var initialCenter = WebMercator.Unproject(new WorldXY(0, initialWorldY));
                model = new MapModel(adapter, new MapCamera(initialCenter, 3.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && Enumerable.Range(0, pixels.Height).Any(y => IsRed(pixels.GetPixel(160, y)));
                });

                Assert.Equal(2, adapter.SessionForTesting.BranchesForTesting.Count);
                foreach (var branch in adapter.SessionForTesting.BranchesForTesting)
                {
                    var submission = branch.CurrentSubmission;
                    Assert.Equal(new[] { new TileId(3, 3, 1), new TileId(3, 4, 1), new TileId(3, 3, 2), new TileId(3, 4, 2) },
                        submission.Targets.Select(p => p.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));
                    Assert.NotNull(submission.Handle);
                    var work = branch.Coordinator.CaptureWorkDiagnostics(submission.Handle);
                    Assert.NotNull(work);
                    Assert.All(work.Items.Values, item => Assert.Equal(TileLoadOutcomeKind.Ready, item.Outcome?.Kind));
                }

                bool RequestApplied(double zoom)
                {
                    var expectedCenter = WebMercator.Project(model.Snapshot.Camera.Center);
                    var viewport = adapter.SessionForTesting.ViewportForTesting;
                    return adapter.SnapshotForTesting?.Revision == model.Snapshot.Revision
                        && viewport.Camera.Zoom == zoom
                        && Math.Abs(viewport.Camera.CenterWorld.X - expectedCenter.X) < 1e-6
                        && Math.Abs(viewport.Camera.CenterWorld.Y - expectedCenter.Y) < 1e-6;
                }

                bool BlueReady()
                {
                    var blue = Assert.Single(adapter.SessionForTesting.BranchesForTesting,
                        branch => branch.Binding.Identity.SourceId == "blue");
                    var submission = blue.CurrentSubmission;
                    if (submission.Targets.Count == 0 || submission.Handle is null) return false;
                    var work = blue.Coordinator.CaptureWorkDiagnostics(submission.Handle);
                    return work is not null && submission.Targets.All(target =>
                        work.Items.TryGetValue(target.Tile, out var item)
                        && item.Outcome?.Kind == TileLoadOutcomeKind.Ready);
                }

                void AssertRedPending()
                {
                    var red = Assert.Single(adapter.SessionForTesting.BranchesForTesting,
                        branch => branch.Binding.Identity.SourceId == "red");
                    var submission = red.CurrentSubmission;
                    Assert.NotEmpty(submission.Targets);
                    Assert.NotNull(submission.Handle);
                    foreach (var target in submission.Targets)
                    {
                        Assert.Equal(2, target.Tile.Z);
                        var acquired = submission.Handle.TryAcquire(target.Tile);
                        try
                        {
                            Assert.Equal(TileLoadOutcomeKind.Pending, acquired.Outcome.Kind);
                            Assert.Null(acquired.Lease);
                        }
                        finally { acquired.Lease?.Dispose(); }
                    }
                    var blue = Assert.Single(adapter.SessionForTesting.BranchesForTesting,
                        branch => branch.Binding.Identity.SourceId == "blue");
                    Assert.NotEmpty(blue.CurrentSubmission.Targets);
                    Assert.All(blue.CurrentSubmission.Targets, target => Assert.Equal(2, target.Tile.Z));
                    Assert.True(BlueReady());
                }

                setup.Sources[1].HoldAllTiles();
                var beforeZoom = model.Snapshot.Revision;
                window.MouseWheel(new Point(230, 105), new Vector(0, -6));
                await Eventually(() => model.Snapshot.Revision > beforeZoom && control.Zoom == 2
                    && RequestApplied(2) && setup.Sources[1].GatedFetches > 0 && BlueReady());
                AssertRedPending();
                Assert.Equal(3.5, control.AdapterAcceptedSnapshotForTesting!.Camera.Zoom);

                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 180));
                Assert.True(control.PanPreviewActiveForTesting);
                Assert.Equal(2, control.PanPreviewViewportForTesting!.Camera.Zoom);
                using var draggedFrame = window.CaptureRenderedFrame();
                using var dragged = Decode(draggedFrame);
                window.MouseUp(new Point(160, 180), MouseButton.Left);

                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return RequestApplied(2) && BlueReady() && setup.Sources[1].GatedFetches > 0
                        && (control.PanPreviewCompositedIncompleteForTesting > 0
                            || control.PanPreviewSkippedIncompleteForTesting > 0);
                });
                panRevision = model.Snapshot.Revision;
                AssertRedPending();
                Assert.True(control.PanPreviewCompositedIncompleteForTesting > 0);
                var compositesBeforeNextInput = control.PanPreviewCompositedIncompleteForTesting;
                using var waitingFrame = window.CaptureRenderedFrame();
                using var waiting = Decode(waitingFrame);
                Assert.Equal(RedRowsAtX(dragged, 160), RedRowsAtX(waiting, 160));

                var skippedBeforeNextZoom = control.PanPreviewSkippedIncompleteForTesting;
                var beforeNextZoom = model.Snapshot.Revision;
                window.MouseWheel(new Point(160, 160), new Vector(0, 1));
                await Eventually(() => model.Snapshot.Revision > beforeNextZoom && control.Zoom == 2.25
                    && RequestApplied(2.25) && BlueReady());
                nextZoomRevision = model.Snapshot.Revision;
                AssertRedPending();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.PanPreviewSkippedIncompleteForTesting > skippedBeforeNextZoom;
                });
                Assert.Equal(compositesBeforeNextInput, control.PanPreviewCompositedIncompleteForTesting);
                using var waitingAgainFrame = window.CaptureRenderedFrame();
                using var waitingAgain = Decode(waitingAgainFrame);
                AssertPreviewAtCamera(control, model.Snapshot.Camera, waitingAgain);

                setup.Sources[1].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.PanPreviewActiveForTesting
                        && control.AdapterFrameIdentityForTesting?.SnapshotRevision == model.Snapshot.Revision;
                });
                Assert.Equal(2.25, control.AdapterAcceptedSnapshotForTesting!.Camera.Zoom);
            }
            finally
            {
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
                Console.SetOut(originalOutput);
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", originalTraceVariable);
            }

            var traceEvents = ParseFrameTraceEvents(traceOutput.ToString());
            foreach (var (revision, zoom) in new[] { (panRevision, "2"), (nextZoomRevision, "2.25") })
            {
                var operation = traceEvents.GroupBy(item => (item["s"], item["o"]))
                    .First(group => group.Any(item => item["st"] == "Request" && item["rev"] == revision.ToString())
                        && group.Any(item => item["st"] == "Candidate" && item["r"] == "CandidateAcquired"
                            && item["rev"] == revision.ToString() && item["c"] == "0" && int.Parse(item["n"]) > 0)
                        && group.Any(item => item["st"] == "Dec" && item["sel"] == (zoom == "2" ? "comp" : "keep")
                            && item["r"] == (zoom == "2" ? "composite" : "prevzoom") && item["rq"] == zoom));
                var candidate = Assert.Single(operation, item => item["st"] == "Candidate");
                var retainedDecision = Assert.Single(operation, item => item["st"] == "Dec");
                Assert.Equal(candidate["rev"], retainedDecision["rev"]);
                Assert.Equal(zoom, retainedDecision["rq"]);
                Assert.Equal(zoom, retainedDecision["cz"]);
                Assert.Equal("2", retainedDecision["pv"]);
                Assert.Contains("cm1", retainedDecision["f"], StringComparison.Ordinal);
                Assert.Contains("qz1", retainedDecision["f"], StringComparison.Ordinal);
                Assert.Contains("mt1", retainedDecision["f"], StringComparison.Ordinal);
                Assert.Contains(zoom == "2" ? "pz1" : "pz0", retainedDecision["f"], StringComparison.Ordinal);
                Assert.Contains("cu1", retainedDecision["f"], StringComparison.Ordinal);
            }
            Assert.All(traceOutput.ToString().Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries),
                static line => Assert.True(line.Length <= 256, $"trace line length {line.Length}"));
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PanDuringPendingZoom_UsesPointerDistanceWithoutChangingRequestedCamera(bool failPress, bool sameZoom)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent(tile: PixelLineTileAtY(433));
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var tilePixels = 512 * Math.Sqrt(2);
                var tileWorld = 2 * WebMercator.WorldExtentMeters / 8;
                var initialWorldY = WebMercator.WorldExtentMeters - (1 + 670 / tilePixels) * tileWorld;
                var initialCenter = WebMercator.Unproject(new WorldXY(0, initialWorldY));
                model = new MapModel(adapter, new MapCamera(initialCenter, 3.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    using var pixels = Decode(frame);
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && Enumerable.Range(0, pixels.Height).Any(y => IsRed(pixels.GetPixel(160, y)));
                });

                Assert.Equal(2, adapter.SessionForTesting.BranchesForTesting.Count);
                foreach (var branch in adapter.SessionForTesting.BranchesForTesting)
                {
                    var submission = branch.CurrentSubmission;
                    Assert.Equal(new[] { new TileId(3, 3, 1), new TileId(3, 4, 1), new TileId(3, 3, 2), new TileId(3, 4, 2) },
                        submission.Targets.Select(p => p.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));
                    Assert.NotNull(submission.Handle);
                    var work = branch.Coordinator.CaptureWorkDiagnostics(submission.Handle);
                    Assert.NotNull(work);
                    Assert.All(work.Items.Values, item => Assert.Equal(TileLoadOutcomeKind.Ready, item.Outcome?.Kind));
                }
                using var initialFrame = window.CaptureRenderedFrame();
                using var initialPixels = Decode(initialFrame);
                Assert.InRange(RedRowCenterAtX(initialPixels, 160), 101, 103);

                bool RequestApplied(double zoom)
                {
                    var expectedCenter = WebMercator.Project(model.Snapshot.Camera.Center);
                    var viewport = adapter.SessionForTesting.ViewportForTesting;
                    return adapter.SnapshotForTesting?.Revision == model.Snapshot.Revision
                        && viewport.Camera.Zoom == zoom
                        && Math.Abs(viewport.Camera.CenterWorld.X - expectedCenter.X) < 1e-6
                        && Math.Abs(viewport.Camera.CenterWorld.Y - expectedCenter.Y) < 1e-6;
                }

                bool BlueReady()
                {
                    var blue = Assert.Single(adapter.SessionForTesting.BranchesForTesting,
                        branch => branch.Binding.Identity.SourceId == "blue");
                    var submission = blue.CurrentSubmission;
                    if (submission.Targets.Count == 0 || submission.Handle is null) return false;
                    var work = blue.Coordinator.CaptureWorkDiagnostics(submission.Handle);
                    return work is not null && submission.Targets.All(target =>
                        work.Items.TryGetValue(target.Tile, out var item)
                        && item.Outcome?.Kind == TileLoadOutcomeKind.Ready);
                }

                void AssertPendingSources()
                {
                    var red = Assert.Single(adapter.SessionForTesting.BranchesForTesting,
                        branch => branch.Binding.Identity.SourceId == "red");
                    var submission = red.CurrentSubmission;
                    Assert.NotEmpty(submission.Targets);
                    Assert.NotNull(submission.Handle);
                    foreach (var target in submission.Targets)
                    {
                        Assert.Equal(2, target.Tile.Z);
                        var acquired = submission.Handle.TryAcquire(target.Tile);
                        try
                        {
                            Assert.Equal(TileLoadOutcomeKind.Pending, acquired.Outcome.Kind);
                            Assert.Null(acquired.Lease);
                        }
                        finally { acquired.Lease?.Dispose(); }
                    }
                    var blue = Assert.Single(adapter.SessionForTesting.BranchesForTesting,
                        branch => branch.Binding.Identity.SourceId == "blue");
                    Assert.NotEmpty(blue.CurrentSubmission.Targets);
                    Assert.All(blue.CurrentSubmission.Targets, target => Assert.Equal(2, target.Tile.Z));
                    Assert.True(BlueReady());
                }

                using var originalFrameForSwitch = window.CaptureRenderedFrame();
                using var originalPixelsForSwitch = Decode(originalFrameForSwitch);
                var originalRowForSwitch = RedRowCenterAtX(originalPixelsForSwitch, 160);
                setup.Sources[1].HoldAllTiles();
                var beforeZoom = model.Snapshot.Revision;
                window.MouseWheel(new Point(160, 160), new Vector(0, -6));
                await Eventually(() => model.Snapshot.Revision > beforeZoom && control.Zoom == 2
                    && RequestApplied(2) && setup.Sources[1].GatedFetches > 0 && BlueReady());
                AssertPendingSources();
                using var beforeDragFrame = window.CaptureRenderedFrame();
                using var beforeDrag = Decode(beforeDragFrame);
                var initialRow = RedRowCenterAtX(beforeDrag, 160);
                var inputCamera = model.Snapshot.Camera;
                var expectedFirstCenter = CenterAfterPointerMove(inputCamera,
                    new Point(160, 160), new Point(160, 260));

                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 260));
                using var draggedFrame = window.CaptureRenderedFrame();
                using var dragged = Decode(draggedFrame);
                Assert.True(control.PanPreviewActiveForTesting);
                Assert.Equal(2, control.PanPreviewViewportForTesting!.Camera.Zoom);
                var draggedRowForSwitch = RedRowCenterAtX(dragged, 160);
                Assert.True(Math.Abs(draggedRowForSwitch - initialRow - 100) <= 1,
                    $"originalRow={originalRowForSwitch}, beforeDragRow={initialRow}, draggedRow={draggedRowForSwitch}; " +
                    $"deltaFromDisplayed={draggedRowForSwitch - initialRow}, deltaFromOriginal={draggedRowForSwitch - originalRowForSwitch}; " +
                    $"requestZoom={control.Zoom}, previewZoom={control.PanPreviewViewportForTesting!.Camera.Zoom}");

                var beforeRelease = model.Snapshot.Revision;
                window.MouseUp(new Point(160, 260), MouseButton.Left);
                await Eventually(() => model.Snapshot.Revision > beforeRelease && RequestApplied(2) && BlueReady());
                AssertPendingSources();
                AssertCameraNear(expectedFirstCenter, 2, model.Snapshot.Camera);
                using var releasedFrame = window.CaptureRenderedFrame();
                using var released = Decode(releasedFrame);
                Assert.InRange(RedRowCenterAtX(released, 160) - initialRow, 99, 101);

                var beforeSecondWheel = model.Snapshot.Revision;
                var ownerBeforeSecondWheel = control.AdapterFrameLifetimeForTesting;
                var previewBeforeSecondWheel = control.PanPreviewImageForTesting;
                var acceptedBeforeSecondWheel = control.AdapterAcceptedSnapshotForTesting;
                var secondZoom = sameZoom ? 2 : 2.25;
                if (sameZoom)
                    Assert.True(adapter.RequestCamera(new MapCamera(CenterAfterPointerMove(model.Snapshot.Camera,
                        new Point(160, 160), new Point(180, 185)), secondZoom)));
                else window.MouseWheel(new Point(230, 105), new Vector(0, 1));
                await Eventually(() => model.Snapshot.Revision > beforeSecondWheel && control.Zoom == secondZoom
                    && RequestApplied(secondZoom) && BlueReady());
                AssertPendingSources();
                using var wheelOnlyFrame = window.CaptureRenderedFrame();
                using var wheelOnly = Decode(wheelOnlyFrame);
                Assert.Equal(secondZoom, model.Snapshot.Camera.Zoom);
                Assert.Equal(2, control.PanPreviewViewportForTesting!.Camera.Zoom);
                Assert.Same(ownerBeforeSecondWheel, control.AdapterFrameLifetimeForTesting);
                Assert.Same(previewBeforeSecondWheel, control.PanPreviewImageForTesting);
                Assert.Same(acceptedBeforeSecondWheel, control.AdapterAcceptedSnapshotForTesting);
                Assert.False(released.Pixels.SequenceEqual(wheelOnly.Pixels));
                var expectedZoomedRow = sameZoom ? RedRowCenterAtX(released, 160) + 25
                    : 105 + (RedRowCenterAtX(released, 160) - 105) * Math.Pow(2, 0.25);
                Assert.InRange(RedRowCenterAtX(wheelOnly, 160), expectedZoomedRow - 1, expectedZoomedRow + 1);
                var secondInputCamera = model.Snapshot.Camera;
                var expectedSecondCenter = CenterAfterPointerMove(secondInputCamera,
                    new Point(160, 160), new Point(160, 180));

                if (failPress)
                {
                    var oldPreview = control.PanPreviewImageForTesting;
                    var oldOwner = control.AdapterFrameLifetimeForTesting;
                    var used = control.SeparatedPixelsForTesting;
                    // Snapshot identities and pixel-derived sizes BEFORE input.
                    // Never derive the lower bound from mutable reservation.Pixels
                    // after the operation which might have returned it too soon.
                    var required = new Dictionary<RetainedImageBudget.Reservation, long>();
                    var ownerReservation = oldOwner!.ImageReservation;
                    var previewReservation = oldPreview!.ImageReservation;
                    var retainedBase = (PanPreviewImage?)typeof(MapControl).GetField("_panPreviewRetainedBase",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control);
                    var baseReservation = retainedBase?.ImageReservation;
                    void Remember(RetainedImageBudget.Reservation? reservation, long pixels)
                    {
                        if (reservation is null) return;
                        Assert.Equal(pixels, reservation.Pixels);
                        if (required.TryGetValue(reservation, out var prior)) Assert.Equal(prior, pixels);
                        else required.Add(reservation, pixels);
                    }
                    var metrics = oldOwner.Frame.Viewport.Metrics;
                    var imagePixels = checked((long)Math.Ceiling(metrics.PhysicalSize.Width) * (long)Math.Ceiling(metrics.PhysicalSize.Height));
                    Remember(ownerReservation, imagePixels * (oldOwner.IsSeparated ? 2 : 1));
                    Remember(previewReservation, checked((long)oldPreview.Image.Width * oldPreview.Image.Height));
                    if (retainedBase is not null) Remember(baseReservation, checked((long)retainedBase.Image.Width * retainedBase.Image.Height));
                    var requiredPixels = required.Values.Sum();
                    void AssertHeldReservations(long upperBound)
                    {
                        Assert.Same(ownerReservation, oldOwner.ImageReservation);
                        Assert.Same(previewReservation, oldPreview.ImageReservation);
                        if (retainedBase is not null) Assert.Same(baseReservation, retainedBase.ImageReservation);
                        foreach (var pair in required) Assert.Equal(pair.Value, pair.Key.Pixels);
                        Assert.InRange(control.SeparatedPixelsForTesting, requiredPixels, upperBound);
                    }
                    SKImage? rejectedImage = null;
                    var fault = new InvalidOperationException("press normalization failed");
                    control.AfterDisplayedPanCaptureForTesting = completed =>
                    {
                        control.AfterDisplayedPanCaptureForTesting = null;
                        rejectedImage = completed.Image;
                        throw fault;
                    };
                    // Failure without any movement must not commit the old
                    // visual centre on release or capture loss.
                    // These are independent ordinary presses. Their proximity
                    // in the test must not turn them into a double-click.
                    using var singlePressPointer = new global::Avalonia.Input.Pointer(508, PointerType.Mouse, true);
                    foreach (var lost in new[] { false, true })
                    {
                        var revisionBeforePress = model.Snapshot.Revision;
                        var epochBeforePress = control.PanInteractionEpochForTesting;
                        (object Epoch, bool Panning)? atPreparation = null;
                        control.AfterDisplayedPanCaptureForTesting = _ =>
                        {
                            atPreparation = (control.PanInteractionEpochForTesting, control.IsPanningForTesting);
                            throw fault;
                        };
                        S5Press(control, singlePressPointer, new Point(160, 160), 1);
                        Assert.True(atPreparation.HasValue);
                        Assert.NotSame(epochBeforePress, atPreparation.Value.Epoch);
                        Assert.False(atPreparation.Value.Panning);
                        Assert.Same(atPreparation.Value.Epoch, control.PanInteractionEpochForTesting);
                        Assert.True(control.IsPanningForTesting);
                        Assert.Same(oldPreview, control.PanPreviewImageForTesting);
                        if (lost)
                        {
                            singlePressPointer.Capture(null);
                        }
                        else S5Release(control, singlePressPointer, new Point(160, 160));
                        Assert.False(control.IsPanningForTesting);
                        Assert.Same(atPreparation.Value.Epoch, control.PanInteractionEpochForTesting);
                        Assert.Equal(revisionBeforePress, model.Snapshot.Revision);
                        Assert.Equal(secondInputCamera, model.Snapshot.Camera);
                        Assert.Same(oldPreview, control.PanPreviewImageForTesting);
                        Assert.Same(oldOwner, control.AdapterFrameLifetimeForTesting);
                        // Input pumps compositor retirement too; only
                        // temporary old reservations may disappear here.
                        AssertHeldReservations(used);
                        Assert.False((bool)typeof(MapControl).GetField("_panPreviewMovementDisabled",
                            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!);
                    }
                    used = control.SeparatedPixelsForTesting;
                    control.AfterDisplayedPanCaptureForTesting = completed =>
                    {
                        control.AfterDisplayedPanCaptureForTesting = null;
                        rejectedImage = completed.Image;
                        throw fault;
                    };
                    S5Press(control, singlePressPointer, new Point(160, 160), 1);
                    Assert.NotNull(rejectedImage);
                    Assert.Equal(IntPtr.Zero, rejectedImage.Handle);
                    Assert.Same(oldPreview, control.PanPreviewImageForTesting);
                    Assert.Same(oldOwner, control.AdapterFrameLifetimeForTesting);
                    AssertHeldReservations(used);
                    Assert.Equal(secondInputCamera, model.Snapshot.Camera);
                    var visualBefore = control.PanPreviewVisualCenterForTesting;
                    S5Move(control, singlePressPointer, new Point(160, 180));
                    AssertCameraNear(expectedSecondCenter, secondZoom, model.Snapshot.Camera);
                    Assert.Equal(visualBefore, control.PanPreviewVisualCenterForTesting);
                    Assert.Same(oldPreview, control.PanPreviewImageForTesting);
                    S5Release(control, singlePressPointer, new Point(160, 180));
                    AssertCameraNear(expectedSecondCenter, secondZoom, model.Snapshot.Camera);
                    Assert.Same(oldPreview, control.PanPreviewImageForTesting);
                    AssertHeldReservations(used);
                    return;
                }
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                using (var downFrame = window.CaptureRenderedFrame())
                using (var downPixels = Decode(downFrame))
                    Assert.InRange(RedRowCenterAtX(downPixels, 160), expectedZoomedRow - 1, expectedZoomedRow + 1);
                window.MouseMove(new Point(160, 180));
                using var secondDragFrame = window.CaptureRenderedFrame();
                using var secondDrag = Decode(secondDragFrame);
                Assert.InRange(RedRowCenterAtX(secondDrag, 160)
                    - RedRowCenterAtX(wheelOnly, 160), 19, 21);
                var beforeSecondRelease = model.Snapshot.Revision;
                window.MouseUp(new Point(160, 180), MouseButton.Left);
                await Eventually(() => model.Snapshot.Revision > beforeSecondRelease && RequestApplied(secondZoom) && BlueReady());
                AssertPendingSources();
                AssertCameraNear(expectedSecondCenter, secondZoom, model.Snapshot.Camera);

                setup.Sources[1].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.PanPreviewActiveForTesting
                        && control.AdapterFrameIdentityForTesting?.SnapshotRevision == model.Snapshot.Revision;
                });
                AssertCameraNear(expectedSecondCenter, secondZoom,
                    control.AdapterAcceptedSnapshotForTesting!.Camera);
            }
            finally
            {
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    private static LngLat CenterAfterPointerMove(MapCamera camera, Point previous, Point current)
    {
        var viewport = new ViewportSnapshot(
            new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(320, 320), 1));
        var projector = new ScreenProjector(viewport);
        var from = projector.Unproject(new ScreenPoint(previous.X, previous.Y));
        var to = projector.Unproject(new ScreenPoint(current.X, current.Y));
        var center = viewport.Camera.CenterWorld;
        return WebMercator.Unproject(new WorldXY(center.X + from.X - to.X,
            center.Y + from.Y - to.Y));
    }

    private static void AssertCameraNear(LngLat expectedCenter, double expectedZoom, MapCamera actual)
    {
        Assert.Equal(expectedZoom, actual.Zoom);
        Assert.InRange(Math.Abs(expectedCenter.Longitude - actual.Center.Longitude), 0, 1e-6);
        Assert.InRange(Math.Abs(expectedCenter.Latitude - actual.Center.Latitude), 0, 1e-6);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("stop")]
    [InlineData("resize")]
    [InlineData("detach")]
    [InlineData("dispose")]
    public async Task PendingZoomPreview_TerminalChangeRetiresOwnerButKeepsQueuedDrawAlive(string terminal)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreatePixelContent("preview-lifetime", "#ff0000", "credit", PixelLineTileAtY(432));
            PanPreviewDrawOperation? queued = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                // The buffered north edge starts 10px south of row 1; dragging down 20px requests row 0.
                var tilePixels = 512 * Math.Sqrt(2);
                var tileWorld = 2 * WebMercator.WorldExtentMeters / 4;
                var initialWorldY = WebMercator.WorldExtentMeters - (1 + 670 / tilePixels) * tileWorld;
                var initialCenter = WebMercator.Unproject(new WorldXY(0, initialWorldY));
                model = new MapModel(adapter, new MapCamera(initialCenter, 2.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true;
                });

                var initialBranch = Assert.Single(adapter.SessionForTesting.BranchesForTesting);
                var initialSubmission = initialBranch.CurrentSubmission;
                Assert.Equal(new[] { new TileId(2, 1, 1), new TileId(2, 2, 1), new TileId(2, 1, 2), new TileId(2, 2, 2) },
                    initialSubmission.Targets.Select(p => p.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));
                Assert.NotNull(initialSubmission.Handle);
                var initialWork = initialBranch.Coordinator.CaptureWorkDiagnostics(initialSubmission.Handle);
                Assert.NotNull(initialWork);
                Assert.All(initialWork.Items.Values, item => Assert.Equal(TileLoadOutcomeKind.Ready, item.Outcome?.Kind));
                var initialRevision = model.Snapshot.Revision;
                setup.Sources[0].HoldAllTiles();
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 180));
                window.MouseUp(new Point(160, 180), MouseButton.Left);
                var expectedY = initialWorldY + 20 / tilePixels * tileWorld;
                await Eventually(() => model.Snapshot.Revision > initialRevision
                    && adapter.SnapshotForTesting?.Revision == model.Snapshot.Revision
                    && Math.Abs(adapter.SessionForTesting.ViewportForTesting.Camera.CenterWorld.X) < 1e-6
                    && Math.Abs(adapter.SessionForTesting.ViewportForTesting.Camera.CenterWorld.Y - expectedY) < 1e-6
                    && adapter.SessionForTesting.ViewportForTesting.Camera.Zoom == 2.5
                    && adapter.SessionForTesting.ViewportForTesting.Metrics == new ViewportMetrics(new SizeD(1320, 1320), 1));
                await Eventually(() => setup.Sources[0].GatedFetches > 0);
                var pendingBranch = Assert.Single(adapter.SessionForTesting.BranchesForTesting);
                var pendingSubmission = pendingBranch.CurrentSubmission;
                Assert.Equal(new[] { new TileId(2, 1, 0), new TileId(2, 2, 0), new TileId(2, 1, 1), new TileId(2, 2, 1),
                    new TileId(2, 1, 2), new TileId(2, 2, 2) },
                    pendingSubmission.Targets.Select(p => p.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));
                Assert.NotNull(pendingSubmission.Handle);
                foreach (var tile in new[] { new TileId(2, 1, 0), new TileId(2, 2, 0) })
                {
                    var acquired = pendingSubmission.Handle.TryAcquire(tile);
                    try
                    {
                        Assert.Equal(TileLoadOutcomeKind.Pending, acquired.Outcome.Kind);
                        Assert.Null(acquired.Lease);
                    }
                    finally { acquired.Lease?.Dispose(); }
                }
                Assert.True(control.ApplyWheelForTesting(-1, new Point(230, 40)));
                using (var frame = window.CaptureRenderedFrame()) { }
                var preview = Assert.IsType<PanPreviewImage>(control.PanPreviewImageForTesting);
                queued = new PanPreviewDrawOperation(preview, new Point(0, 20), new Size(320, 320));

                switch (terminal)
                {
                    case "stop":
                        await model.StopAsync();
                        break;
                    case "resize":
                        window.Width = 360;
                        await Eventually(() =>
                        {
                            using var frame = window.CaptureRenderedFrame();
                            return !control.PanPreviewActiveForTesting;
                        });
                        break;
                    case "detach":
                        window.Content = null;
                        break;
                    case "dispose":
                        await control.DisposeAsync();
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(terminal));
                }
                Assert.Null(control.PanPreviewImageForTesting);
                Assert.NotNull(preview.Image);
                queued.Dispose();
                queued = null;
                window.Close();
                await Eventually(() =>
                {
                    try { _ = preview.Image; return false; }
                    catch (ObjectDisposedException) { return true; }
                });

            }
            finally
            {
                queued?.Dispose();
                setup.Sources[0].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PendingZoomPreview_StaleCandidateCannotReplaceMovedPixels()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            MapModel? model = null;
            var setup = CreateTwoSourcePixelContent(tile: PixelLineTileAtY(432));
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var tilePixels = 512 * Math.Sqrt(2);
                var tileWorld = 2 * WebMercator.WorldExtentMeters / 4;
                var initialWorldY = WebMercator.WorldExtentMeters - (1 + 670 / tilePixels) * tileWorld;
                var initialCenter = WebMercator.Unproject(new WorldXY(0, initialWorldY));
                model = new MapModel(adapter, new MapCamera(initialCenter, 2.5),
                    new MapViewport(320, 320, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true;
                });

                Assert.Equal(2, adapter.SessionForTesting.BranchesForTesting.Count);
                foreach (var branch in adapter.SessionForTesting.BranchesForTesting)
                {
                    var submission = branch.CurrentSubmission;
                    Assert.Equal(new[] { new TileId(2, 1, 1), new TileId(2, 2, 1), new TileId(2, 1, 2), new TileId(2, 2, 2) },
                        submission.Targets.Select(p => p.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));
                    Assert.NotNull(submission.Handle);
                    var work = branch.Coordinator.CaptureWorkDiagnostics(submission.Handle);
                    Assert.NotNull(work);
                    Assert.All(work.Items.Values, item => Assert.Equal(TileLoadOutcomeKind.Ready, item.Outcome?.Kind));
                }
                var initialRevision = model.Snapshot.Revision;
                setup.Sources[1].HoldAllTiles();
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 180));
                window.MouseUp(new Point(160, 180), MouseButton.Left);
                var expectedY = initialWorldY + 20 / tilePixels * tileWorld;
                await Eventually(() => model.Snapshot.Revision > initialRevision
                    && adapter.SnapshotForTesting?.Revision == model.Snapshot.Revision
                    && Math.Abs(adapter.SessionForTesting.ViewportForTesting.Camera.CenterWorld.X) < 1e-6
                    && Math.Abs(adapter.SessionForTesting.ViewportForTesting.Camera.CenterWorld.Y - expectedY) < 1e-6
                    && adapter.SessionForTesting.ViewportForTesting.Camera.Zoom == 2.5
                    && adapter.SessionForTesting.ViewportForTesting.Metrics == new ViewportMetrics(new SizeD(1320, 1320), 1));
                await Eventually(() => setup.Sources[1].GatedFetches > 0);
                foreach (var branch in adapter.SessionForTesting.BranchesForTesting)
                {
                    Assert.Equal(new[] { new TileId(2, 1, 0), new TileId(2, 2, 0), new TileId(2, 1, 1), new TileId(2, 2, 1),
                        new TileId(2, 1, 2), new TileId(2, 2, 2) },
                        branch.CurrentSubmission.Targets.Select(p => p.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));
                }
                var redBranch = Assert.Single(adapter.SessionForTesting.BranchesForTesting,
                    branch => branch.Binding.Identity.SourceId == "red");
                var redSubmission = redBranch.CurrentSubmission;
                Assert.NotNull(redSubmission.Handle);
                foreach (var tile in new[] { new TileId(2, 1, 0), new TileId(2, 2, 0) })
                {
                    var acquired = redSubmission.Handle.TryAcquire(tile);
                    try
                    {
                        Assert.Equal(TileLoadOutcomeKind.Pending, acquired.Outcome.Kind);
                        Assert.Null(acquired.Lease);
                    }
                    finally { acquired.Lease?.Dispose(); }
                }
                Assert.True(control.ApplyWheelForTesting(-2, new Point(230, 40)));
                using var movedFrame = window.CaptureRenderedFrame();
                using var moved = Decode(movedFrame);
                Assert.True(control.PanPreviewActiveForTesting);

                var hookCalls = 0;
                var gatedBeforeStaleRequest = -1;
                PanPreviewImage? heldBeforeStaleRequest = null;
                LngLat? visualBeforeStaleRequest = null;
                control.TransferPresentationInjectionForTesting = _ =>
                {
                    if (hookCalls++ != 0) return;
                    gatedBeforeStaleRequest = Volatile.Read(ref setup.Sources[1].GatedFetches);
                    setup.Sources[1].HoldAllTiles();
                    heldBeforeStaleRequest = control.PanPreviewImageForTesting;
                    visualBeforeStaleRequest = control.PanPreviewVisualCenterForTesting;
                    model.SetCamera(new MapCamera(model.Snapshot.Camera.Center, 3));
                    adapter.ApplyAsync(model.Snapshot, CancellationToken.None)
                        .AsTask().GetAwaiter().GetResult();
                    control.TransferPresentationInjectionForTesting = null;
                };
                setup.Sources[1].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return hookCalls > 0 && setup.Sources[1].GatedFetches > gatedBeforeStaleRequest
                        && adapter.SnapshotForTesting?.Revision == model.Snapshot.Revision
                        && adapter.SessionForTesting.ViewportForTesting.Camera.Zoom == 3;
                });
                var latestRedBranch = Assert.Single(adapter.SessionForTesting.BranchesForTesting,
                    branch => branch.Binding.Identity.SourceId == "red");
                var latestRedSubmission = latestRedBranch.CurrentSubmission;
                Assert.NotEmpty(latestRedSubmission.Targets);
                Assert.NotNull(latestRedSubmission.Handle);
                foreach (var target in latestRedSubmission.Targets)
                {
                    Assert.Equal(3, target.Tile.Z);
                    var acquired = latestRedSubmission.Handle.TryAcquire(target.Tile);
                    try
                    {
                        Assert.Equal(TileLoadOutcomeKind.Pending, acquired.Outcome.Kind);
                        Assert.Null(acquired.Lease);
                    }
                    finally { acquired.Lease?.Dispose(); }
                }
                using var staleFrame = window.CaptureRenderedFrame();
                using var stale = Decode(staleFrame);
                Assert.True(control.PanPreviewActiveForTesting);
                Assert.NotNull(heldBeforeStaleRequest);
                Assert.NotNull(visualBeforeStaleRequest);
                Assert.Same(heldBeforeStaleRequest, control.PanPreviewImageForTesting);
                Assert.Equal(visualBeforeStaleRequest, control.PanPreviewVisualCenterForTesting);
                Assert.Equal(3, model.Snapshot.Camera.Zoom);
                // A programmatic request has no wheel input origin. Until it
                // completes, keep the pre-request pixels at their captured zoom/visual centre.
                AssertPreviewAtCamera(control, new MapCamera(visualBeforeStaleRequest.Value,
                    heldBeforeStaleRequest.Viewport.Camera.Zoom), stale);

                setup.Sources[1].ReleaseHeldTile();
                await Eventually(() =>
                {
                    using var frame = window.CaptureRenderedFrame();
                    return !control.PanPreviewActiveForTesting
                        && control.AdapterFrameIdentityForTesting?.SnapshotRevision == model.Snapshot.Revision;
                });
            }
            finally
            {
                control.TransferPresentationInjectionForTesting = null;
                setup.Sources[1].ReleaseHeldTile();
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RapidAdapterWheelOutIn_RestoresRequestedCameraBeforeApply()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 100, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("s");
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 3),
                    new MapViewport(100, 100, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && control.Zoom == 3);
                var initial = model.Snapshot.Camera;
                var sequence = adapter.InputSequenceForTesting;
                var pointer = new Point(72, 37);

                Assert.True(control.ApplyWheelForTesting(-1, pointer));
                Assert.True(control.ApplyWheelForTesting(1, pointer));

                Assert.Equal(sequence + 2, adapter.InputSequenceForTesting);
                Assert.Equal(initial.Zoom, model.Snapshot.Camera.Zoom);
                Assert.InRange(Math.Abs(initial.Center.Longitude - model.Snapshot.Camera.Center.Longitude), 0, 1e-10);
                Assert.InRange(Math.Abs(initial.Center.Latitude - model.Snapshot.Camera.Center.Latitude), 0, 1e-10);
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RapidAdapterWheel_KeepsLatestRequestAcrossOldApplyAndExternalCamera()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 100, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("s");
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 3),
                    new MapViewport(100, 100, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && control.Zoom == 3);
                var first = model.Snapshot.Camera;
                var pointer = new Point(63, 42);
                var sequence = adapter.InputSequenceForTesting;

                Assert.True(control.ApplyWheelForTesting(1, pointer));
                control.ApplyAdapterCamera(first); // An older queued apply must not reset the input basis.
                Assert.True(control.ApplyWheelForTesting(1, pointer));
                Assert.True(control.ApplyWheelForTesting(1, pointer));
                Assert.Equal(first.Zoom + 0.75, model.Snapshot.Camera.Zoom);
                Assert.Equal(sequence + 3, adapter.InputSequenceForTesting);

                control.Center = new LngLat(10, 5);
                var external = model.Snapshot.Camera;
                Assert.Equal(10, external.Center.Longitude);
                Assert.Equal(5, external.Center.Latitude);
                Assert.True(control.ApplyWheelForTesting(1, pointer));
                Assert.Equal(external.Zoom + 0.25, model.Snapshot.Camera.Zoom);

                await model.StopAsync();
                var stopped = model.Snapshot.Camera;
                Assert.False(control.ApplyWheelForTesting(1, pointer));
                Assert.Equal(stopped, model.Snapshot.Camera);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                Assert.True(control.ApplyWheelForTesting(1, pointer));
                Assert.Equal(stopped.Zoom + 0.25, model.Snapshot.Camera.Zoom);
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RapidAdapterWheel_DirectModelCameraUpdateSupersedesPendingWheel()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 100, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("s");
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 3),
                    new MapViewport(100, 100, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled && control.Zoom == 3);
                Assert.True(control.ApplyWheelForTesting(1, new Point(50, 50)));

                var external = new MapCamera(new LngLat(20, 10), 4);
                model.SetCamera(external);
                control.ApplyAdapterCamera(external); // The latest desired camera may bypass a coalesced wheel apply.
                Assert.True(control.ApplyWheelForTesting(1, new Point(50, 50)));
                Assert.Equal(4.25, model.Snapshot.Camera.Zoom);
                Assert.Equal(20, model.Snapshot.Camera.Center.Longitude, 9);
                Assert.Equal(10, model.Snapshot.Camera.Center.Latitude, 9);
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RapidAdapterWheel_DetachRejectsInputAndZoomClampKeepsSequence()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 100, Height = 100, Content = control };
            window.Show();
            MapModel? model = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var setup = CreateContent("s");
                model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0),
                    new MapViewport(100, 100, 1));
                model.SetContent(setup.Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                var pointer = new Point(61, 39);
                var sequence = adapter.InputSequenceForTesting;
                var revision = model.Snapshot.Revision;
                Assert.True(control.ApplyWheelForTesting(-1, pointer));
                Assert.Equal(sequence + 1, adapter.InputSequenceForTesting);
                Assert.Equal(revision, model.Snapshot.Revision);

                Assert.True(control.ApplyWheelForTesting(1, pointer));
                var beforeDetach = model.Snapshot.Camera;
                adapter.SetAttached(false);
                Assert.False(control.ApplyWheelForTesting(1, pointer));
                Assert.Equal(beforeDetach, model.Snapshot.Camera);
                Assert.Equal(sequence + 2, adapter.InputSequenceForTesting);

                adapter.SetAttached(true);
                control.ApplyAdapterCamera(beforeDetach);
                Assert.True(control.ApplyWheelForTesting(1, pointer));
                Assert.Equal(beforeDetach.Zoom + 0.25, model.Snapshot.Camera.Zoom);
            }
            finally
            {
                window.Close();
                if (model is not null) await model.DisposeAsync();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public void PanBufferViewport_BoundsPixelBudgetAndPreservesPublicViewport()
    {
        var setup = CreatePixelContent("buffer-budget", "#ff0000", "credit");
        var camera = new MapCamera(new LngLat(0, 0), 0);
        var ordinary = new MapViewport(320, 320, 1);
        var buffered = PanBufferViewport.Create(camera, ordinary, setup.Content);
        Assert.Equal(1320, buffered.Metrics.LogicalSize.Width);
        Assert.Equal(1320, buffered.Metrics.LogicalSize.Height);
        Assert.Equal(320, ordinary.Width);
        Assert.Equal(320, ordinary.Height);

        var limited = PanBufferViewport.Create(camera,
            new MapViewport(3000, 3000, 1), setup.Content);
        Assert.Equal(4000, limited.Metrics.LogicalSize.Width);
        Assert.Equal(4000, limited.Metrics.LogicalSize.Height);
        Assert.True(limited.Metrics.PhysicalSize.Width * limited.Metrics.PhysicalSize.Height
            <= 24_000_000);

        var tooLarge = PanBufferViewport.Create(camera,
            new MapViewport(4000, 4000, 2), setup.Content);
        Assert.Equal(4000, tooLarge.Metrics.LogicalSize.Width);
        Assert.Equal(4000, tooLarge.Metrics.LogicalSize.Height);
    }

    [Fact]
    public void FixedMarginsAreIndependentOfZoomAndWindowSize()
    {
        var setup = CreatePixelContent("outer-ring", "#ff0000", "credit");
        var camera = new MapCamera(new LngLat(0, 0), 3);
        var input = new MapViewport(1200, 900, 1);
        var buffered = PanBufferViewport.Create(camera, input, setup.Content);
        Assert.Equal(new SizeD(2200, 1900), buffered.Metrics.LogicalSize);
        Assert.Equal(WebMercator.Project(camera.Center), buffered.Camera.CenterWorld);
        Assert.Equal(1200, input.Width);
        Assert.Equal(900, input.Height);
        Assert.Equal(new SizeD(1320, 1320), PanBufferViewport.Create(new MapCamera(camera.Center,12),
            new MapViewport(320, 320, 1), setup.Content).Metrics.LogicalSize);
        Assert.Equal(1.75, PanBufferViewport.Create(camera,
            new MapViewport(1200, 900, 1.75), setup.Content).Metrics.DeviceScale);
        var fractional = PanBufferViewport.Create(new MapCamera(camera.Center, 3.25), input, setup.Content);
        Assert.Equal(new SizeD(2200,1900),fractional.Metrics.LogicalSize);
        var overzoom = new MapCamera(camera.Center, 12);
        Assert.Equal(new SizeD(2200,1900), PanBufferViewport.Create(overzoom, input, setup.Content).Metrics.LogicalSize);
        Assert.Equal(new SizeD(4898, 4898), PanBufferViewport.Create(camera,
            new MapViewport(4000, 4000, 1), setup.Content).Metrics.LogicalSize);
        foreach(var zoom in new[]{15.25,17.0,20.0})
        foreach(var dpi in new[]{1.0,1.5,2.0})
        {
            var ordinary=PanBufferViewport.Create(new MapCamera(camera.Center,zoom),new MapViewport(1200,900,dpi),setup.Content);
            Assert.Equal(new SizeD(2200,1900),ordinary.Metrics.LogicalSize);
        }
        Assert.Equal(new SizeD(1100,1100),PanBufferViewport.Create(new MapCamera(camera.Center,12),new MapViewport(100,100,1),setup.Content).Metrics.LogicalSize);
        // Crossing tile boundaries must not shrink a fixed margin through a relative tile budget.
        var reduced=PanBufferViewport.Create(camera,new MapViewport(320,320,1),setup.Content);
        Assert.Equal(new SizeD(1320,1320),reduced.Metrics.LogicalSize);
        var spec=setup.Content.Sources[0].Source.Descriptor.Pyramid;
        var baseline=TileCoverage.ComputeNorthUp(reduced.Camera.CenterWorld,3,new ViewportMetrics(new SizeD(320,320),1),spec).Count;
        Assert.True(TileCoverage.ComputeNorthUp(reduced.Camera.CenterWorld,3,reduced.Metrics,spec).Count>baseline*3);
        foreach (var longitude in new[] {139.75, 139.62008550713435})
            Assert.Equal(new SizeD(2200,1900), PanBufferViewport.Create(
                new MapCamera(new LngLat(longitude,35.68),12.25),input,setup.Content).Metrics.LogicalSize);
    }

    [Theory]
    [InlineData(3200, 4200)]
    [InlineData(3500, 4500)]
    [InlineData(4000, 4898)]
    [InlineData(4500, 4898)]
    public void FixedMarginsChooseLargestWholePixelMarginWithinImageBudget(double visibleSide, double expectedSide)
    {
        var setup = CreatePixelContent("margin-fallback", "#ff0000", "credit");
        var camera = new MapCamera(new LngLat(0, 0), 12); // data max4 => ring must be rejected without allocation.
        var input = new MapViewport(visibleSide, visibleSide, 1);
        var result = PanBufferViewport.Create(camera, input, setup.Content);
        Assert.Equal(new SizeD(expectedSide, expectedSide), result.Metrics.LogicalSize);
        Assert.Equal(camera.Zoom, result.Camera.Zoom);
        Assert.Equal(WebMercator.Project(camera.Center), result.Camera.CenterWorld);
        Assert.Equal(visibleSide, input.Width);
        Assert.Equal(visibleSide, input.Height);
        var margin=(expectedSide-visibleSide)/2;
        if(margin<500)Assert.True(Math.Pow(expectedSide+2,2)>24_000_000);
    }

    [Fact]
    public void FixedMarginsFit150And200PercentAndRespectExactPixelLimit()
    {
        var setup = CreatePixelContent("dpi-margin", "#ff0000", "credit");
        var camera = new MapCamera(new LngLat(0, 0), 3.999);
        var expected = new SizeD(2200,1900);
        var at150 = PanBufferViewport.Create(camera, new MapViewport(1200, 900, 1.5), setup.Content);
        Assert.Equal(expected, at150.Metrics.LogicalSize);
        Assert.True(Math.Ceiling(expected.Width * 1.5) * Math.Ceiling(expected.Height * 1.5) <= 24_000_000);
        var at200 = PanBufferViewport.Create(camera, new MapViewport(1200, 900, 2), setup.Content);
        Assert.Equal(expected, at200.Metrics.LogicalSize);
        Assert.Equal(2, at200.Metrics.DeviceScale);
        Assert.Equal(at150.Camera, at200.Camera);
        var exact = PanBufferViewport.Create(new MapCamera(camera.Center, 3), new MapViewport(5000, 3000, 1), setup.Content);
        Assert.Equal(new SizeD(6000, 4000), exact.Metrics.LogicalSize);
        var justOver = PanBufferViewport.Create(new MapCamera(camera.Center, 3), new MapViewport(5000.001, 3000, 1), setup.Content);
        Assert.Equal(new SizeD(5998.001,3998), justOver.Metrics.LogicalSize);
        Assert.True(Math.Ceiling(justOver.Metrics.PhysicalSize.Width) * Math.Ceiling(justOver.Metrics.PhysicalSize.Height) <= 24_000_000);
    }

    [Fact]
    public void FixedMarginsKeepEmptyAndOversizedVisibleInputsAndValidateDefaultDpi()
    {
        var setup=CreatePixelContent("empty-budget","#ff0000","credit");
        var camera=new MapCamera(new LngLat(0,0),12);
        var input=new MapViewport(1200,900,1.5);
        Assert.Equal(new SizeD(1200,900),PanBufferViewport.Create(camera,input,null).Metrics.LogicalSize);
        Assert.Throws<ArgumentException>(()=>CreateContent()); // Public content validator forbids empty bindings.
        Assert.Equal(new SizeD(0,900),PanBufferViewport.Create(camera,new MapViewport(0,900,1),setup.Content).Metrics.LogicalSize);
        Assert.Throws<ArgumentOutOfRangeException>(()=>PanBufferViewport.Create(camera,default,setup.Content));
        var multi=CreateContent("margin-a","margin-b");
        Assert.Equal(new SizeD(2200,1900),PanBufferViewport.Create(camera,input,multi.Content).Metrics.LogicalSize);
        var dense=CreatePixelContent("dense-coverage","#ff0000","credit",pyramid:new TilePyramidSpec(14,14,true));
        var low=new MapCamera(camera.Center,0);
        var visible=new MapViewport(320,320,1);
        Assert.Throws<ArgumentException>(()=>TileCoverage.ComputeNorthUp(WebMercator.Project(low.Center),0,
            new ViewportMetrics(new SizeD(320,320),1),dense.Content.Sources[0].Source.Descriptor.Pyramid));
        Assert.Equal(new SizeD(320,320),PanBufferViewport.Create(low,visible,dense.Content).Metrics.LogicalSize);
    }

    [Fact]
    public void RetainedImageBudgetAdmitsOldPairAndNewGenerationAtSharedImageLimit()
    {
        var budget = new RetainedImageBudget();
        Assert.Equal(24_000_000, RetainedImageBudget.MaxImagePixels);
        Assert.Equal(144_000_000, budget.Limit);
        var released = 0;
        budget.Released += () => released++;
        using var oldPair = budget.TryReserve(48_000_000);
        using var generation = budget.TryReserve(96_000_000);
        Assert.NotNull(oldPair); Assert.NotNull(generation);
        Assert.Equal(144_000_000, budget.Used);
        Assert.Null(budget.TryReserve(1));
        oldPair!.Dispose();
        Assert.Equal(1, released);
        using var next = budget.TryReserve(48_000_000);
        Assert.NotNull(next);
        next!.Dispose(); generation!.Dispose();
        Assert.Equal(0, budget.Used);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_AllCenterZoomIngressPathsAreReverseOnlyAndBoundsRollback()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            var setup = CreateContent("s");
            var snapshot = await CreateRunningSnapshotAsync(
                setup.Content,
                new MapCamera(new LngLat(10, 20), 3),
                new MapViewport(80, 80, 1));
            await adapter.ApplyAsync(snapshot, CancellationToken.None);
            await Eventually(() => adapter.IsInputEnabled);
            var acceptedViewport = adapter.SessionViewportForTesting;
            var events = new List<MapCameraRequestedEventArgs>();
            adapter.CameraRequested += (_, args) => events.Add(args);

            control.Center = new LngLat(11, 20);
            control.Zoom = 3.25;
            control.SetValue(MapControl.CenterProperty, new LngLat(12, 20));
            control.SetValue(MapControl.ZoomProperty, 3.5);

            var source = new CameraBindingSource
            {
                Center = control.Center,
                Zoom = control.Zoom,
            };
            using var centerBinding = control.Bind(
                MapControl.CenterProperty,
                new Binding(nameof(CameraBindingSource.Center)) { Source = source, Mode = BindingMode.OneWay });
            using var zoomBinding = control.Bind(
                MapControl.ZoomProperty,
                new Binding(nameof(CameraBindingSource.Zoom)) { Source = source, Mode = BindingMode.OneWay });
            source.Center = new LngLat(13, 20);
            source.Zoom = 3.75;

            var centerAnimation = control.SetValue(
                MapControl.CenterProperty, new LngLat(14, 20), BindingPriority.Animation);
            var zoomAnimation = control.SetValue(MapControl.ZoomProperty, 4.0, BindingPriority.Animation);

            Assert.Equal(8, events.Count);
            Assert.Equal(Enumerable.Range(1, 8).Select(index => (ulong)index),
                events.Select(static item => item.InputSequence));
            Assert.Equal(acceptedViewport, adapter.SessionViewportForTesting);

            centerAnimation!.Dispose();
            zoomAnimation!.Dispose();
            var beforeApply = adapter.InputSequenceForTesting;
            await adapter.ApplyAsync(snapshot, CancellationToken.None);
            Assert.Equal(beforeApply, adapter.InputSequenceForTesting);
            Assert.Equal(snapshot.Camera.Center, control.Center);
            Assert.Equal(snapshot.Camera.Zoom, control.Zoom);

            // C1: bounds are accepted in adapter mode. They reach the adapter's
            // range input, and an in-range camera sends no camera input.
            var beforeBounds = events.Count;
            control.MinimumZoom = 1;
            control.SetValue(MapControl.MaximumZoomProperty, 20d);
            Assert.Equal(1, control.MinimumZoom);
            Assert.Equal(20, control.MaximumZoom);
            Assert.Equal(MapZoomRange.Normalize(1, 20), ((IMapZoomRangeInputAdapter)adapter).ZoomRangeInput.Requested);
            Assert.Equal(beforeBounds, events.Count);
            await control.DisposeAsync();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_UnclaimedAndVacantCameraAreTentativeUntilFirstAuthoritativeApply()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var unclaimed = new MapControl();
            var originalSessionViewport = unclaimed.Viewport;
            unclaimed.Center = new LngLat(30, 10);
            unclaimed.Zoom = 5;
            Assert.Equal(MapPresentationMode.Unclaimed, unclaimed.PresentationModeForTesting);
            Assert.Equal(originalSessionViewport, unclaimed.Viewport);
            var firstAdapter = unclaimed.CreatePresentationAdapterForTesting();
            Assert.Equal(0UL, firstAdapter.InputSequenceForTesting);
            await firstAdapter.DisposeAsync();

            unclaimed.Center = new LngLat(40, 15);
            unclaimed.SetValue(MapControl.ZoomProperty, 6d);
            Assert.Equal(MapPresentationMode.AdapterVacant, unclaimed.PresentationModeForTesting);
            // C1: a vacant control accepts bounds; the next adapter starts with them.
            unclaimed.MinimumZoom = 1;
            unclaimed.SetValue(MapControl.MaximumZoomProperty, 20d);
            Assert.Equal(1, unclaimed.MinimumZoom);
            Assert.Equal(20, unclaimed.MaximumZoom);
            Assert.Equal(6, unclaimed.Zoom);

            var secondAdapter = unclaimed.CreatePresentationAdapterForTesting();
            Assert.Equal(MapZoomRange.Normalize(1, 20),
                ((IMapZoomRangeInputAdapter)secondAdapter).ZoomRangeInput.Requested);
            secondAdapter.SetAttached(true);
            var reverseEvents = 0;
            secondAdapter.CameraRequested += (_, _) => reverseEvents++;
            Assert.Equal(0UL, secondAdapter.InputSequenceForTesting);
            var snapshot = await CreateRunningSnapshotAsync(
                CreateContent("s").Content,
                new MapCamera(new LngLat(-5, 7), 2),
                new MapViewport(80, 80, 1));
            await secondAdapter.ApplyAsync(snapshot, CancellationToken.None);
            await Eventually(() => secondAdapter.IsInputEnabled);
            Assert.Equal(new LngLat(-5, 7), unclaimed.Center);
            Assert.Equal(2, unclaimed.Zoom);
            Assert.Equal(0, reverseEvents);
            Assert.Equal(0UL, secondAdapter.InputSequenceForTesting);
            await unclaimed.DisposeAsync();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_AttachedUnclaimedCameraRemainsTentativeUntilAuthoritativeApply()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 80, Height = 80, Content = control };
            window.Show();
            try
            {
                Assert.Null(control.Source);
                Assert.Null(control.Style);
                Assert.Null(control.StyleRuntimeBinding);
                Assert.Equal(MapPresentationMode.Unclaimed, control.PresentationModeForTesting);

                var controllerViewport = control.Viewport;
                var submitCount = control.SubmitCount;
                var invalidateCount = control.InvalidateRequestCount;
                var refreshPending = control.IsAnimationFramePendingForTesting;
                control.Center = new LngLat(30, 10);
                control.Zoom = 5;

                Assert.Equal(MapPresentationMode.Unclaimed, control.PresentationModeForTesting);
                Assert.Equal(controllerViewport, control.Viewport);
                Assert.Equal(submitCount, control.SubmitCount);
                Assert.Equal(invalidateCount, control.InvalidateRequestCount);
                Assert.Equal(refreshPending, control.IsAnimationFramePendingForTesting);

                var adapter = control.CreatePresentationAdapterForTesting();
                var reverseEvents = 0;
                adapter.CameraRequested += (_, _) => reverseEvents++;
                Assert.Equal(0UL, adapter.InputSequenceForTesting);

                var authoritative = new MapCamera(new LngLat(-5, 7), 2);
                var snapshot = await CreateRunningSnapshotAsync(
                    CreateContent("s").Content,
                    authoritative,
                    new MapViewport(80, 80, 1));
                await adapter.ApplyAsync(snapshot, CancellationToken.None);
                await Eventually(() => adapter.IsInputEnabled);

                Assert.Equal(authoritative.Center, control.Center);
                Assert.Equal(authoritative.Zoom, control.Zoom);
                Assert.Equal(0, reverseEvents);
                Assert.Equal(0UL, adapter.InputSequenceForTesting);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void A5_TentativeCameraSynchronizesWhenLegacyIsClaimed()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var control = new MapControl();
            try
            {
                var center = new LngLat(30, 10);
                control.Center = center;
                control.Zoom = 5;
                Assert.Equal(MapPresentationMode.Unclaimed, control.PresentationModeForTesting);

                control.Source = new Source("legacy");

                Assert.Equal(MapPresentationMode.Legacy, control.PresentationModeForTesting);
                Assert.Equal(WebMercator.Project(center), control.Viewport.Camera.CenterWorld);
                Assert.Equal(5, control.Viewport.Camera.Zoom);
            }
            finally
            {
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_InputHandlerReentryUsesTheSameSequenceAndThrowDoesNotStopLaterHandlers()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.SetAttached(true);
            var snapshot = await CreateRunningSnapshotAsync(
                CreateContent("s").Content,
                new MapCamera(new LngLat(0, 0), 2),
                new MapViewport(80, 80, 1));
            await adapter.ApplyAsync(snapshot, CancellationToken.None);
            var cameraSequences = new List<ulong>();
            var viewportSequences = new List<ulong>();
            var reentered = false;
            var afterThrow = 0;
            adapter.CameraRequested += (_, args) =>
            {
                cameraSequences.Add(args.InputSequence);
                if (!reentered)
                {
                    reentered = true;
                    Assert.True(adapter.RequestViewport(new MapViewport(81, 82, 1.25)));
                }
            };
            adapter.CameraRequested += (_, _) => throw new InvalidOperationException("isolated handler");
            adapter.CameraRequested += (_, _) => afterThrow++;
            adapter.ViewportRequested += (_, args) => viewportSequences.Add(args.InputSequence);

            Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(1, 1), 2)));
            Assert.Equal([1UL], cameraSequences);
            Assert.Equal([2UL], viewportSequences);
            Assert.Equal(2UL, adapter.InputSequenceForTesting);
            Assert.Equal(1, afterThrow);
            Assert.IsType<InvalidOperationException>(adapter.FaultForTesting);
            await control.DisposeAsync();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_AllDisposeWaitersShareCleanupAndCallbackReentryDoesNotDeadlock()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var barrierEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reentrantCompleted = false;
            adapter.BeforeSessionDisposeForTesting = async () =>
            {
                await adapter.DisposeAsync();
                reentrantCompleted = true;
                barrierEntered.TrySetResult();
                await releaseBarrier.Task;
            };

            var first = adapter.DisposeAsync().AsTask();
            await barrierEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = adapter.DisposeAsync().AsTask();
            var third = Task.Run(async () => await adapter.DisposeAsync());
            Assert.True(reentrantCompleted);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.False(third.IsCompleted);

            releaseBarrier.TrySetResult();
            await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(MapPresentationMode.AdapterVacant, control.PresentationModeForTesting);
            await adapter.DisposeAsync();
            await control.DisposeAsync();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_ControlAndModelDisposeWaitForTheSameAdapterCleanup()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var model = new MapModel(
                adapter,
                new MapCamera(new LngLat(0, 0), 1),
                new MapViewport(80, 80, 1));
            var barrierEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            adapter.BeforeSessionDisposeForTesting = () =>
            {
                barrierEntered.TrySetResult();
                return releaseBarrier.Task;
            };

            var controlDispose = control.DisposeAsync().AsTask();
            await barrierEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var modelDispose = model.DisposeAsync().AsTask();
            Assert.False(controlDispose.IsCompleted);
            Assert.False(modelDispose.IsCompleted);

            releaseBarrier.TrySetResult();
            await Task.WhenAll(controlDispose, modelDispose).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(MapPresentationMode.Disposed, control.PresentationModeForTesting);
            await control.DisposeAsync();
            await model.DisposeAsync();
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_StaleFrameIsDisposedExactlyOnceOutsideTheAdapterGateWithReentry()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                adapter.SetAttached(true);
                var snapshot = await CreateRunningSnapshotAsync(
                    CreateContent("s").Content,
                    new MapCamera(new LngLat(0, 0), 1),
                    new MapViewport(80, 80, 1));
                await adapter.ApplyAsync(snapshot, CancellationToken.None);
                await Eventually(() => adapter.IsInputEnabled);

                var disposeObserverCalls = 0;
                adapter.AfterFrameAcquiredForTesting = () =>
                {
                    adapter.StopAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
                };
                adapter.RejectedFrameDisposeObserverForTesting = () =>
                {
                    disposeObserverCalls++;
                    Assert.False(adapter.IsGateEnteredForTesting);
                    Assert.False(adapter.RequestCamera(new MapCamera(new LngLat(1, 1), 1)));
                    Assert.True(Task.Run(() => adapter.RequestViewport(new MapViewport(81, 81, 1)))
                        .Wait(TimeSpan.FromSeconds(5)));
                };

                await Eventually(() =>
                {
                    adapter.TryAcquireAndDisposeFrameForTesting();
                    return disposeObserverCalls == 1;
                });

                Assert.Equal(1, adapter.LastRejectedFrameDisposeCountForTesting);
                Assert.Equal(1, disposeObserverCalls);
                Assert.Equal(0, adapter.BranchCount);
            }
            finally
            {
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A8_ContentRetiredAfterFrameAcquisitionIsDisposedExactlyOnceOutsideTheAdapterGate()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                adapter.SetAttached(true);
                var camera = new MapCamera(new LngLat(0, 0), 1);
                var snapshot = await CreateRunningSnapshotAsync(
                    CreateContent("s").Content,
                    camera,
                    new MapViewport(80, 80, 1));
                await adapter.ApplyAsync(snapshot, CancellationToken.None);
                await Eventually(() => adapter.IsInputEnabled);

                var disposeObserverCalls = 0;
                adapter.AfterFrameAcquiredForTesting = adapter.RetireAcceptedContentForTesting;
                adapter.RejectedFrameDisposeObserverForTesting = () =>
                {
                    disposeObserverCalls++;
                    Assert.False(adapter.IsGateEnteredForTesting);
                    Assert.Equal(camera.Center, control.Center);
                    Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(1, 1), 1)));
                    Assert.True(Task.Run(() => adapter.RequestViewport(new MapViewport(81, 81, 1)))
                        .Wait(TimeSpan.FromSeconds(5)));
                };

                await Eventually(() =>
                {
                    adapter.TryAcquireAndDisposeFrameForTesting();
                    return disposeObserverCalls == 1;
                });

                Assert.Equal(1, adapter.LastRejectedFrameDisposeCountForTesting);
                Assert.Equal(1, disposeObserverCalls);
            }
            finally
            {
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void P2_LegacyPropertiesRejectNullAndNonNullSettersAfterAdapterClaim()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var control = new MapControl();
            var adapter = control.CreatePresentationAdapterForTesting();
            var setup = CreateContent("s");

            Assert.Throws<InvalidOperationException>(() => control.Source = setup.Sources[0]);
            Assert.Throws<InvalidOperationException>(() => control.Style = setup.Content.Style.Style);
            Assert.Throws<InvalidOperationException>(() => control.StyleRuntimeBinding = setup.Content.RuntimeBinding);
            Assert.Throws<InvalidOperationException>(() => control.SetValue(MapControl.SourceProperty, null));
            Assert.Throws<InvalidOperationException>(() => control.SetValue(MapControl.StyleProperty, null));
            Assert.Throws<InvalidOperationException>(() => control.SetValue(MapControl.StyleRuntimeBindingProperty, null));
            Assert.Null(control.Source);
            Assert.Null(control.Style);
            Assert.Null(control.StyleRuntimeBinding);
            Assert.Equal(MapPresentationMode.AdapterLive, control.PresentationModeForTesting);

            adapter.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Assert.Throws<InvalidOperationException>(() => control.Source = null);
            Assert.Throws<InvalidOperationException>(() => control.Style = null);
            Assert.Throws<InvalidOperationException>(() => control.StyleRuntimeBinding = null);
            Assert.Equal(MapPresentationMode.AdapterVacant, control.PresentationModeForTesting);
            control.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
    }

    private static MapContent CreatePointLinePixelContent(IRuntimeDiagnosticSink? sink)
    {
        const string json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"point-a","type":"symbol","source":"a","source-layer":"points","layout":{"symbol-placement":"point","text-field":"A","text-font":["Test"],"text-size":24,"text-line-height":1,"text-anchor":"top-left"},"paint":{"text-color":"#ff0000"}},
              {"id":"line-b","type":"symbol","source":"a","source-layer":"roads","layout":{"symbol-placement":"line","symbol-spacing":512,"text-field":"B","text-font":["Test"],"text-size":24,"text-line-height":1,"text-anchor":"top-left"},"paint":{"text-color":"#0000ff"}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var diagnostic = Assert.Single(context.Style.Diagnostics);
        Assert.Equal(DiagnosticDisposition.DefaultProperty, diagnostic.Disposition);
        Assert.Equal("layers[1].layout", diagnostic.JsonPath);
        Assert.Equal("Vertical line text is drawn horizontally.", diagnostic.Message);
        var runtime = new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink);
        var payload = MvtTile("points", 512,
                MvtFeature(1, [MoveTo(1), ZigZag(256), ZigZag(320)]))
            .Concat(MvtTile("roads", 512,
                MvtFeature(2, [MoveTo(1), ZigZag(192), ZigZag(192),
                    LineTo(1), ZigZag(128), ZigZag(0)]))).ToArray();
        // These two-label position tests cover one world, not repeated world copies
        // which can now fit inside the larger offscreen buffer.
        var source = new Source("a", payload, new TilePyramidSpec(0, 4, false));
        var binding = MapSourceBinding.CreateCaller(source, context.Style, "a", "pixel-a",
            AttributionResourceOriginKind.Caller, Inputs());
        return new MapContent([binding], MapStyleBinding.Create(context.Style, Inputs()), runtime,
            [MapAssetBinding.CreateCaller(AttributionResourceKind.Glyphs,
                "opaque/{fontstack}/{range}.pbf", "opaque/{fontstack}/{range}.pbf",
                AttributionResourceOriginKind.Caller, Inputs())], AttributionPolicy.RequireResolved);
    }

    private static Setup CreateLabelContent(IRuntimeDiagnosticSink? diagnosticSink = null, bool includeGeometry = false)
    {
        var json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]},"b":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"a-point","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"point","text-field":"A","text-font":["Test"],"text-size":24}},
              {"id":"b-line","type":"symbol","source":"b","source-layer":"land","layout":{"symbol-placement":"line","symbol-spacing":250,"text-field":"B","text-font":["Test"],"text-size":24}},
              {"id":"b-point","type":"symbol","source":"b","source-layer":"land","layout":{"symbol-placement":"point","text-field":"B","text-font":["Test"],"text-size":24}},
              {"id":"a-line","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"line","symbol-spacing":250,"text-field":"A","text-font":["Test"],"text-size":24}}]}
            """;
        if (includeGeometry)
            json = json.Replace("\"layers\":[", "\"layers\":[{\"id\":\"parity-line\",\"type\":\"line\",\"source\":\"a\",\"source-layer\":\"land\",\"paint\":{\"line-color\":\"#ff0000\",\"line-opacity\":0.5,\"line-width\":4}},", StringComparison.Ordinal);
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var runtime = new StyleRuntimeBinding(context, new FoundGlyphResolver(includeGeometry), diagnosticSink: diagnosticSink);
        var payload = includeGeometry
            ? MvtTile("land", 512,
                MvtFeature(2, [MoveTo(1), ZigZag(10), ZigZag(256), LineTo(1), ZigZag(492), ZigZag(0)]),
                MvtFeature(1, [MoveTo(1), ZigZag(256), ZigZag(256)]))
            : MixedMvtTile();
        var sources = new[] { new Source("a", payload), new Source("b", payload) };
        var bindings = sources.Select(source => MapSourceBinding.CreateCaller(
            source,
            context.Style,
            source.Descriptor.Id,
            "content-" + source.Descriptor.Id,
            AttributionResourceOriginKind.Caller,
            Inputs())).ToArray();
        return new Setup(new MapContent(
            bindings,
            MapStyleBinding.Create(context.Style, Inputs()),
            runtime,
            [MapAssetBinding.CreateCaller(
                AttributionResourceKind.Glyphs,
                "opaque/{fontstack}/{range}.pbf",
                "opaque/{fontstack}/{range}.pbf",
                AttributionResourceOriginKind.Caller,
                Inputs())],
            AttributionPolicy.RequireResolved), sources);
    }

    private static void SeedSyntheticOffscreenBluePreview(
        MapControl control,
        LngLat visualCenter,
        LngLat? requestedCenter = null)
    {
        using var surface = SKSurface.Create(new SKImageInfo(320, 320,
            SKColorType.Rgba8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        surface!.Canvas.Clear(SKColors.Blue);
        var image = surface.Snapshot();
        var viewport = new ViewportSnapshot(
            new CameraState(WebMercator.Project(new LngLat(0, 0)), 2, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(320, 320), 1));
        control.SeedPanPreviewForTesting(image, viewport, visualCenter, requestedCenter);
    }

    private static async Task<PreviewTraceParityOutcome> CapturePreviewTraceParityOutcomeAsync(
        string scenario,
        bool traceEnabled,
        StringWriter output,
        Action<MapControl, Window>? beforePanAction = null,
        Func<MapControl, Window, Task>? beforeCapture = null)
    {
        var originalTraceVariable = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
        var originalOutput = Console.Out;
        try
        {
            Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", traceEnabled ? "1" : null);
            Console.SetOut(output);
            PreviewTraceParityOutcome? outcome = null;
            await Stage1AcceptanceTests.RunOnUiThread(async () =>
            {
                var control = new MapControl();
                var window = new Window { Width = 320, Height = 320, Content = control };
                window.Show();
                Setup? setup = null;
                MapModel? model = null;
                var pointerDown = false;
                try
                {
                    var adapter = control.CreatePresentationAdapterForTesting();
                    var pendingZoomScenario = scenario is "same-zoom-composite" or "different-zoom-retained";
                    setup = CreateTwoSourcePixelContent(includeCredits: true,
                        tile: pendingZoomScenario ? PixelLineTileAtY(433) : null);
                    var initialCamera = new MapCamera(new LngLat(0, 0), 0.5);
                    if (pendingZoomScenario)
                    {
                        var tilePixels = 512 * Math.Sqrt(2);
                        var tileWorld = 2 * WebMercator.WorldExtentMeters / 8;
                        var worldY = WebMercator.WorldExtentMeters - (1 + 670 / tilePixels) * tileWorld;
                        initialCamera = new MapCamera(WebMercator.Unproject(new WorldXY(0, worldY)), 3.5);
                    }
                    model = new MapModel(
                        adapter,
                        initialCamera,
                        new MapViewport(320, 320, 1));
                    model.SetContent(setup.Content);
                    await model.StartAsync();
                    await Eventually(() =>
                    {
                        using var frame = window.CaptureRenderedFrame();
                        using var pixels = Decode(frame);
                        return control.AdapterFrameIdentityForTesting is { IsComplete: true }
                            && control.AdapterFrameLifetimeForTesting is not null
                            && ContainsColor(pixels, IsRed);
                    });

                    if (pendingZoomScenario)
                    {
                        Assert.Equal(2, adapter.SessionForTesting.BranchesForTesting.Count);
                        foreach (var branch in adapter.SessionForTesting.BranchesForTesting)
                        {
                            var submission = branch.CurrentSubmission;
                            Assert.Equal(new[] { new TileId(3, 3, 1), new TileId(3, 4, 1), new TileId(3, 3, 2), new TileId(3, 4, 2) },
                                submission.Targets.Select(p => p.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));
                            Assert.NotNull(submission.Handle);
                            var work = branch.Coordinator.CaptureWorkDiagnostics(submission.Handle);
                            Assert.NotNull(work);
                            Assert.All(work.Items.Values, item => Assert.Equal(TileLoadOutcomeKind.Ready, item.Outcome?.Kind));
                        }
                        using var initialFrame = window.CaptureRenderedFrame();
                        using var initialPixels = Decode(initialFrame);
                        Assert.InRange(RedRowCenterAtX(initialPixels, 160), 101, 103);
                    }

                    bool RequestApplied(double zoom)
                    {
                        var center = WebMercator.Project(model.Snapshot.Camera.Center);
                        var viewport = adapter.SessionForTesting.ViewportForTesting;
                        return adapter.SnapshotForTesting?.Revision == model.Snapshot.Revision
                            && viewport.Camera.Zoom == zoom
                            && Math.Abs(viewport.Camera.CenterWorld.X - center.X) < 1e-6
                            && Math.Abs(viewport.Camera.CenterWorld.Y - center.Y) < 1e-6;
                    }

                    bool BlueReady()
                    {
                        var branch = Assert.Single(adapter.SessionForTesting.BranchesForTesting,
                            branch => branch.Binding.Identity.SourceId == "blue");
                        var submission = branch.CurrentSubmission;
                        if (submission.Targets.Count == 0 || submission.Handle is null) return false;
                        var work = branch.Coordinator.CaptureWorkDiagnostics(submission.Handle);
                        return work is not null && submission.Targets.All(target =>
                            work.Items.TryGetValue(target.Tile, out var item)
                            && item.Outcome?.Kind == TileLoadOutcomeKind.Ready);
                    }

                    void AssertRedPending(int zoom, bool onlyNewRow = false)
                    {
                        var branch = Assert.Single(adapter.SessionForTesting.BranchesForTesting,
                            branch => branch.Binding.Identity.SourceId == "red");
                        var submission = branch.CurrentSubmission;
                        Assert.NotEmpty(submission.Targets);
                        Assert.All(submission.Targets, target => Assert.Equal(zoom, target.Tile.Z));
                        Assert.NotNull(submission.Handle);
                        var pendingTiles = submission.Targets.Select(target => target.Tile)
                            .Where(tile => !onlyNewRow || tile.Y == 0).ToArray();
                        Assert.NotEmpty(pendingTiles);
                        foreach (var tile in pendingTiles)
                        {
                            var acquired = submission.Handle.TryAcquire(tile);
                            try
                            {
                                Assert.Equal(TileLoadOutcomeKind.Pending, acquired.Outcome.Kind);
                                Assert.Null(acquired.Lease);
                            }
                            finally { acquired.Lease?.Dispose(); }
                        }
                    }

                    bool ShowsCurrentPreview(PresentationPacket packet)
                    {
                        using var images = packet.Images.TryAcquire();
                        return images is not null
                            && control.PanPreviewImageForTesting is { } preview
                            && ReferenceEquals(images.Value.SourcePreview, preview);
                    }

                    switch (scenario)
                    {
                        case "same-zoom-composite":
                        {
                            setup.Sources[1].HoldAllTiles();
                            var beforeZoomOut = model.Snapshot.Revision;
                            window.MouseWheel(new Point(160, 160), new Vector(0, -6));
                            await Eventually(() => model.Snapshot.Revision > beforeZoomOut
                                && model.Snapshot.Camera.Zoom == 2 && RequestApplied(2) && BlueReady()
                                && setup.Sources[1].GatedFetches > 0);
                            AssertRedPending(2);

                            var beforePan = model.Snapshot.Revision;
                            beforePanAction?.Invoke(control, window);
                            window.MouseDown(new Point(160, 160), MouseButton.Left);
                            pointerDown = true;
                            window.MouseMove(new Point(160, 260));
                            window.MouseUp(new Point(160, 260), MouseButton.Left);
                            pointerDown = false;
                            await Eventually(() => model.Snapshot.Revision > beforePan
                                && control.PanPreviewActiveForTesting && RequestApplied(2) && BlueReady());
                            AssertRedPending(2);

                            await Eventually(() =>
                            {
                                using var frame = window.CaptureRenderedFrame();
                                return control.PanPreviewCompositedIncompleteForTesting > 0
                                    && control.CompositionPacketForTesting is { } packet && ShowsCurrentPreview(packet)
                                    && (beforeCapture is not null
                                        || control.CompositionDrawnRevisionForTesting == packet.Stamp.Revision);
                            });
                            AssertRedPending(2);
                            Assert.Equal(2, control.PanPreviewViewportForTesting!.Camera.Zoom);
                            break;
                        }
                        case "different-zoom-retained":
                        {
                            setup.Sources[1].HoldAllTiles();
                            var beforeZoomOut = model.Snapshot.Revision;
                            window.MouseWheel(new Point(230, 105), new Vector(0, -6));
                            await Eventually(() => model.Snapshot.Revision > beforeZoomOut
                                && model.Snapshot.Camera.Zoom == 2 && RequestApplied(2) && BlueReady()
                                && setup.Sources[1].GatedFetches > 0);
                            AssertRedPending(2);

                            var beforePan = model.Snapshot.Revision;
                            window.MouseDown(new Point(160, 160), MouseButton.Left);
                            pointerDown = true;
                            window.MouseMove(new Point(160, 180));
                            Assert.True(control.PanPreviewActiveForTesting);
                            Assert.Equal(2, control.PanPreviewViewportForTesting!.Camera.Zoom);
                            window.MouseUp(new Point(160, 180), MouseButton.Left);
                            pointerDown = false;

                            await Eventually(() => model.Snapshot.Revision > beforePan && RequestApplied(2) && BlueReady()
                                && setup.Sources[1].GatedFetches > 0
                                && (control.PanPreviewSkippedIncompleteForTesting > 0
                                    || control.PanPreviewCompositedIncompleteForTesting > 0));
                            Assert.True(control.PanPreviewCompositedIncompleteForTesting > 0);
                            var compositesBeforeNextZoom = control.PanPreviewCompositedIncompleteForTesting;
                            AssertRedPending(2);
                            var skippedBeforeNextZoom = control.PanPreviewSkippedIncompleteForTesting;
                            var beforeNextZoom = model.Snapshot.Revision;
                            window.MouseWheel(new Point(160, 160), new Vector(0, 1));
                            await Eventually(() => model.Snapshot.Revision > beforeNextZoom
                                && model.Snapshot.Camera.Zoom == 2.25 && RequestApplied(2.25) && BlueReady()
                                && control.PanPreviewSkippedIncompleteForTesting > skippedBeforeNextZoom);
                            AssertRedPending(2);
                            Assert.Equal(compositesBeforeNextZoom, control.PanPreviewCompositedIncompleteForTesting);
                            await Eventually(() =>
                            {
                                using var frame = window.CaptureRenderedFrame();
                                return control.CompositionPacketForTesting is { } packet && ShowsCurrentPreview(packet)
                                    && control.CompositionDrawnRevisionForTesting == packet.Stamp.Revision;
                            });
                            break;
                        }
                        case "offscreen-current-candidate":
                        {
                            setup.Sources[0].HoldAllTiles();
                            var offscreenCenter = new LngLat(-180, 0);
                            SeedSyntheticOffscreenBluePreview(control, offscreenCenter);
                            Assert.False(control.PanPreviewIntersectsForTesting);
                            var before = model.Snapshot.Revision;
                            model.SetCamera(new MapCamera(offscreenCenter, 0));
                            await Eventually(() => model.Snapshot.Revision > before
                                && setup.Sources[0].GatedFetches > 0
                                && control.PanPreviewCandidateIdentityForTesting is
                                    { IsComplete: false, ItemCount: > 0 });
                            await Eventually(() =>
                            {
                                using var frame = window.CaptureRenderedFrame();
                                using var pixels = Decode(frame);
                                return ContainsColor(pixels, IsRed);
                            });
                            break;
                        }
                        case "offscreen-requested-center":
                        {
                            setup.Sources[0].HoldAllTiles();
                            window.MouseDown(new Point(160, 160), MouseButton.Left);
                            pointerDown = true;
                            var requestedCenter = new LngLat(-179.5, 0);
                            var visualCenter = new LngLat(-180, 0);
                            SeedSyntheticOffscreenBluePreview(control, visualCenter, requestedCenter);
                            Assert.Equal(2, control.PanPreviewViewportForTesting!.Camera.Zoom);
                            Assert.False(control.PanPreviewIntersectsForTesting);
                            var before = model.Snapshot.Revision;
                            model.SetCamera(new MapCamera(requestedCenter, 0));
                            await Eventually(() => model.Snapshot.Revision > before
                                && setup.Sources[0].GatedFetches > 0
                                && control.PanPreviewCandidateIdentityForTesting is
                                    { IsComplete: false, ItemCount: > 0 });
                            Assert.Equal(0, control.PanPreviewViewportForTesting!.Camera.Zoom);
                            Assert.Equal(requestedCenter, control.PanPreviewCenterForTesting);
                            Assert.Equal(visualCenter, control.PanPreviewVisualCenterForTesting);
                            await Eventually(() =>
                            {
                                using var frame = window.CaptureRenderedFrame();
                                using var pixels = Decode(frame);
                                return ContainsColor(pixels, IsRed);
                            });
                            break;
                        }
                        default:
                            throw new ArgumentOutOfRangeException(nameof(scenario));
                    }

                    if (beforeCapture is not null) await beforeCapture(control, window);
                    using var rendered = window.CaptureRenderedFrame();
                    using var displayed = Decode(rendered);
                    var requested = model.Snapshot;
                    var accepted = control.AdapterAcceptedSnapshotForTesting;
                    var identity = control.AdapterFrameIdentityForTesting;
                    outcome = new PreviewTraceParityOutcome(
                        displayed.Pixels.ToArray(),
                        ContainsColor(displayed, IsRed),
                        ContainsColor(displayed, IsBlue),
                        requested.Camera,
                        requested.Viewport,
                        requested.Revision,
                        requested.IsRunning,
                        accepted?.Revision,
                        accepted?.Camera,
                        accepted?.Viewport,
                        accepted?.IsRunning,
                        accepted?.VisibleSourceIds.ToArray() ?? Array.Empty<string>(),
                        identity?.SnapshotRevision,
                        identity?.IsComplete,
                        identity?.ItemCount,
                        identity?.LabelPlacementCount,
                        identity?.BindingIds.Count,
                        control.CurrentAttribution?.Entries
                            .Select(static entry => entry.DisplayText).ToArray() ?? Array.Empty<string>(),
                        accepted?.Attribution.Entries
                            .Select(static entry => entry.DisplayText).ToArray() ?? Array.Empty<string>(),
                        control.PanPreviewViewportForTesting?.Camera.Zoom,
                        control.PanPreviewCenterForTesting,
                        control.PanPreviewVisualCenterForTesting,
                        string.Empty);
                }
                finally
                {
                    control.PresentationMessageSinkForTesting = null;
                    if (pointerDown) window.MouseUp(new Point(160, 160), MouseButton.Left);
                    setup?.Sources[0].ReleaseHeldTile();
                    setup?.Sources[1].ReleaseHeldTile();
                    window.Close();
                    if (model is not null) await model.DisposeAsync();
                    await control.DisposeAsync();
                }
            });

            return outcome! with { TraceOutput = output.ToString() };
        }
        finally
        {
            Console.SetOut(originalOutput);
            Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", originalTraceVariable);
        }
    }

    private static Setup CreatePixelContent(string id, string color, string credit, byte[]? tile = null,
        bool includeEmptySymbol = false, TilePyramidSpec? pyramid = null, string? background = null)
    {
        var json = $$"""
            {
              "version":8,
              "sources": {
                "{{id}}": {"type":"vector","tiles":["x"]}
              },
              "layers": [
                {
                  "id":"roads",
                  "type":"line",
                  "source":"{{id}}",
                  "source-layer":"roads",
                  "paint":{"line-color":"{{color}}","line-width":12}
                }
              ]
            }
            """;
        if (includeEmptySymbol)
            json = json.Replace("\"layers\": [", "\"layers\": [{\"id\":\"empty-symbol\",\"type\":\"symbol\",\"source\":\""
                + id + "\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"\"}},", StringComparison.Ordinal);
        if (background is not null)
            json = json.Replace("\"layers\": [", "\"layers\": [{\"id\":\"background\",\"type\":\"background\",\"paint\":{\"background-color\":\""
                + background + "\"}},", StringComparison.Ordinal);
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
        var source = new Source(id, tile ?? PixelLineTile(), pyramid);
        var declaration = new AttributionDeclarationInput(
            AttributionInputKind.Caller,
            0,
            AttributionDeclaration.Declared([
                new AttributionEntry(id, credit, Array.Empty<AttributionLink>())]));
        var sourceBinding = MapSourceBinding.CreateCaller(
            source,
            context.Style,
            id,
            "pixel-" + id,
            AttributionResourceOriginKind.Caller,
            [declaration]);
        var content = new MapContent(
            [sourceBinding],
            MapStyleBinding.Create(context.Style, Inputs()),
            new StyleRuntimeBinding(context, new Resolver()),
            Array.Empty<MapAssetBinding>(),
            AttributionPolicy.RequireResolved);
        return new Setup(content, [source]);
    }

    private static async Task<(AdapterFrameIdentity Identity, bool HasRedPixel, MapCamera RequestedCamera,
        AdapterFrameIdentity AcceptedIdentity, string[] AttributionEntries)> CaptureTraceAdoptionAsync(
        MapControl control,
        string id,
        bool exercisePreview = false,
        AdapterFrameIdentity? traceRequestIdentityOverride = null,
        bool verifyPreviewPixel = true,
        Action<FrameDrawOperation?, PanPreviewDrawOperation?>? afterOperationsCaptured = null)
    {
        // FrameTrace describes legacy operations here. Production composition
        // trace wiring is deliberately deferred until after the S2 review.
        control.DirectAdapterFramesForTesting = true;
        var window = new Window { Width = 64, Height = 64, Content = control };
        MapModel? model = null;
        FrameDrawOperation? acceptedOperation = null;
        PanPreviewDrawOperation? previewOperation = null;
        if (afterOperationsCaptured is not null)
        {
            control.CustomSinkForTesting = operation => acceptedOperation = operation;
            control.PanPreviewCustomSinkForTesting = operation => previewOperation = operation;
        }
        window.Show();
        try
        {
            var adapter = control.CreatePresentationAdapterForTesting();
            adapter.FrameTraceRequestIdentityOverrideForTesting = traceRequestIdentityOverride;
            model = new MapModel(
                adapter,
                new MapCamera(new LngLat(0, 0), 0),
                new MapViewport(64, 64, 1));
            model.SetContent(CreatePixelContent(id, "#ff0000", "trace-credit").Content);
            await model.StartAsync();
            await Eventually(() =>
            {
                using var frame = window.CaptureRenderedFrame();
                return control.AdapterFrameIdentityForTesting is not null;
            });
            var identity = control.AdapterFrameIdentityForTesting!.Value;
            using var rendered = window.CaptureRenderedFrame();
            using var pixels = Decode(rendered);
            var hasRedPixel = ContainsColor(pixels, IsRed);
            if (exercisePreview)
            {
                // Missing-Skia/disposed-operation fixtures intentionally never
                // execute the compositor draw. Input now borrows ready pixels
                // only, so prepare the source explicitly outside input.
                if (control.AdapterFrameLifetimeForTesting is { IsSeparated: false, HasReadyImages: false } source)
                {
                    using var readySource = source.TryAcquirePresentationReference()!;
                    _ = readySource.GetBufferedImage();
                }
                window.MouseDown(new Point(32, 32), MouseButton.Left);
                window.MouseMove(new Point(32, 40));
                Assert.True(control.PanPreviewActiveForTesting);
                using var preview = window.CaptureRenderedFrame();
                if (verifyPreviewPixel)
                {
                    using var previewPixels = Decode(preview);
                    Assert.True(ContainsColor(previewPixels, IsRed));
                }
            }
            afterOperationsCaptured?.Invoke(acceptedOperation, previewOperation);
            var acceptedIdentity = control.AdapterFrameIdentityForTesting
                ?? throw new InvalidOperationException("The test control lost its accepted frame identity.");
            var attributionEntries = control.CurrentAttribution?.Entries
                .Select(static entry => entry.DisplayText).ToArray() ?? Array.Empty<string>();
            return (identity, hasRedPixel, model.Snapshot.Camera, acceptedIdentity, attributionEntries);
        }
        finally
        {
            window.Close();
            if (model is not null) await model.DisposeAsync();
            await control.DisposeAsync();
        }
    }

    private static Dictionary<string, string>[] ParseFrameTraceEvents(string output) =>
        output.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(static line => line.StartsWith("FRAME_TRACE s=", StringComparison.Ordinal))
            .Select(static line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Skip(1)
                .Select(static field => field.Split('=', 2))
                .ToDictionary(static pair => pair[0], static pair => pair[1], StringComparer.Ordinal))
            .ToArray();

    private static void AssertFrameTraceOperationLifecycle(
        IReadOnlyList<Dictionary<string, string>> events,
        FrameTraceKind kind,
        ulong revision,
        string? expectedSkip = null)
    {
        var matchingOperation = events
            .Where(item => item["k"] == kind.ToString())
            .GroupBy(static item => (item["s"], item["o"]))
            .Select(static group => group.ToArray())
            .FirstOrDefault(group => group.Any(item => item["st"] == "Transfer"
                    && item["r"] == "TransferSuccess"
                    && item["rev"] == revision.ToString())
                && group.Any(item => item["st"] == "RenderStart"
                    && item["rev"] == revision.ToString()));
        Assert.NotNull(matchingOperation);

        var operationEvents = matchingOperation!;
        var operationId = operationEvents[0]["o"];
        var sessionId = operationEvents[0]["s"];
        Assert.All(events.Where(item => item["s"] == sessionId && item["o"] == operationId), item =>
            Assert.Equal(kind.ToString(), item["k"]));
        var transferSuccess = Array.FindIndex(operationEvents, item => item["st"] == "Transfer"
            && item["r"] == "TransferSuccess"
            && item["rev"] == revision.ToString());
        var renderStart = Array.FindIndex(operationEvents, transferSuccess + 1, item =>
            item["st"] == "RenderStart" && item["rev"] == revision.ToString());
        Assert.True(transferSuccess >= 0);
        Assert.True(renderStart > transferSuccess);

        var renderAction = Array.FindIndex(operationEvents, renderStart + 1, item =>
            item["st"] == "Draw" || item["st"] == "Skip"
                && (expectedSkip is null || item["r"] == expectedSkip));
        Assert.True(renderAction > renderStart);
        if (expectedSkip is not null)
        {
            Assert.Equal("Skip", operationEvents[renderAction]["st"]);
            Assert.Equal(expectedSkip, operationEvents[renderAction]["r"]);
        }

        var renderEnd = Array.FindIndex(operationEvents, renderAction + 1, item =>
            item["st"] == "RenderEnd");
        Assert.True(renderEnd > renderAction);
    }

    private static Setup CreateTwoSourcePixelContent(bool includeCredits = false, byte[]? tile = null,
        TilePyramidSpec? pyramid = null, bool whiteCandidate = false)
    {
        const string json = """
            {"version":8,"sources":{"blue":{"type":"vector","tiles":["x"]},"red":{"type":"vector","tiles":["x"]}},
             "layers":[
               {"id":"blue-line","type":"line","source":"blue","source-layer":"roads","paint":{"line-color":"#0000ff","line-width":16}},
               {"id":"red-line","type":"line","source":"red","source-layer":"roads","paint":{"line-color":"#ff0000","line-width":8}}]}
            """;
        var styled = whiteCandidate ? json.Replace("#0000ff", "#ffffff", StringComparison.Ordinal)
            .Replace("\"layers\":[", "\"layers\":[{\"id\":\"ground\",\"type\":\"background\",\"paint\":{\"background-color\":[\"step\",[\"zoom\"],\"#ffffff\",2,\"#00ff00\"]}},",
                StringComparison.Ordinal) : json;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(styled), new StyleBaseLocation("base"));
        var sources = new[] { new Source("blue", tile ?? PixelLineTile(), pyramid), new Source("red", tile ?? PixelLineTile(), pyramid) };
        var bindings = sources.Select(source =>
        {
            IReadOnlyList<AttributionDeclarationInput> attribution = includeCredits
                ? [new AttributionDeclarationInput(
                    AttributionInputKind.Caller,
                    0,
                    AttributionDeclaration.Declared([
                        new AttributionEntry(
                            source.Descriptor.Id,
                            source.Descriptor.Id + "-credit",
                            Array.Empty<AttributionLink>())]))]
                : Inputs();
            return MapSourceBinding.CreateCaller(
                source, context.Style, source.Descriptor.Id, "pixel-" + source.Descriptor.Id,
                AttributionResourceOriginKind.Caller, attribution);
        }).ToArray();
        return new Setup(new MapContent(
            bindings,
            MapStyleBinding.Create(context.Style, Inputs()),
            new StyleRuntimeBinding(context, new Resolver()),
            Array.Empty<MapAssetBinding>(),
            AttributionPolicy.RequireResolved), sources);
    }

    private static SKBitmap Decode(Bitmap? frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        using var stream = new MemoryStream();
        frame.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        var bitmap = SKBitmap.Decode(stream);
        Assert.NotNull(bitmap);
        return bitmap!;
    }

    private static bool IsRed(SKColor color) =>
        color.Alpha > 0 && color.Red > color.Green + 50 && color.Red > color.Blue + 50;

    private static int RedRowCenterAtX(SKBitmap bitmap, int x)
    {
        var rows = Enumerable.Range(0, bitmap.Height)
            .Where(y => IsRed(bitmap.GetPixel(x, y)))
            .ToArray();
        Assert.NotEmpty(rows);
        return (rows[0] + rows[^1]) / 2;
    }

    private static int[] RedRowsAtX(SKBitmap bitmap, int x) => Enumerable.Range(0, bitmap.Height)
        .Where(y => IsRed(bitmap.GetPixel(x, y)))
        .ToArray();

    private static int CountContiguousRuns(IReadOnlyList<int> sortedRows)
    {
        if (sortedRows.Count == 0) return 0;
        var count = 1;
        for (var index = 1; index < sortedRows.Count; index++)
        {
            if (sortedRows[index] != sortedRows[index - 1] + 1) count++;
        }
        return count;
    }

    private static bool IsBlue(SKColor color) =>
        color.Alpha > 0 && color.Blue > color.Red + 50 && color.Blue > color.Green + 50;

    private static bool IsGreen(SKColor color) =>
        color.Alpha > 0 && color.Green > color.Red + 50 && color.Green > color.Blue + 50;

    private static bool IsSentinel(SKColor color) =>
        color.Alpha == 255
        && color.Red == InjectedSkiaFeature.Sentinel.Red
        && color.Green == InjectedSkiaFeature.Sentinel.Green
        && color.Blue == InjectedSkiaFeature.Sentinel.Blue;

    private static bool ContainsColor(SKBitmap bitmap, Func<SKColor, bool> predicate)
    {
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                if (predicate(bitmap.GetPixel(x, y))) return true;
            }
        }

        return false;
    }

    private static async Task<NormalizedFrame> CaptureNormalizedFrameAsync(
        object session, Action<MultiSourceMapFrame>? inspectAcceptedFrame = null)
    {
        var type = session.GetType();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var monitoring = (Task)type.GetProperty("BranchMonitoringCompletionForTesting", flags)!.GetValue(session)!;
        await monitoring.WaitAsync(TimeSpan.FromSeconds(5));
        var acquire = type.GetMethod("TryAcquireFrame", flags)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acquireCount = 0;
        string? firstAttempt = null;
        string? lastAttempt = null;
        TimeoutException AcquisitionTimeout() => new(
            $"No complete committed frame within 5 seconds; acquireCount={acquireCount}; " +
            $"first={firstAttempt ?? "no frame"}; last={lastAttempt ?? "no frame"}");
        async Task WaitForNextFrameAsync()
        {
            try { await Task.Delay(10, timeout.Token); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                throw AcquisitionTimeout();
            }
        }
        while (true)
        {
            if (timeout.IsCancellationRequested) throw AcquisitionTimeout();
            acquireCount++;
            var frame = acquire.Invoke(session, null);
            if (frame is null)
            {
                await WaitForNextFrameAsync();
                continue;
            }
            try
            {
                var frameType = frame.GetType();
                var isComplete = (bool)frameType.GetProperty("IsComplete", flags)!.GetValue(frame)!;
                var items = ((IEnumerable)frameType.GetProperty("Items", flags)!.GetValue(frame)!)
                    .Cast<object>()
                    .Select(item =>
                    {
                        var itemType = item.GetType();
                        var layer = itemType.GetProperty("DocumentLayerIndex", flags)!.GetValue(item);
                        var key = itemType.GetProperty("Key", flags)!.GetValue(item)!;
                        var source = key.GetType().GetProperty("Source", flags)!.GetValue(key)!;
                        var sourceId = source.GetType().GetProperty("SourceId", flags)!.GetValue(source);
                        return $"{layer}:{sourceId}";
                    })
                    .ToArray();
                var plan = frameType.GetProperty("LabelPlanForTesting", flags)!.GetValue(frame)!;
                var placements = (IEnumerable)plan.GetType().GetProperty("Placements", flags)!.GetValue(plan)!;
                var winners = placements.Cast<object>()
                    .SelectMany(placement => ((IEnumerable)placement.GetType()
                        .GetProperty("DiagnosticLabels", flags)!.GetValue(placement)!).Cast<object>())
                    .Select(trace => trace.GetType().GetProperty("CompositeIdentity", flags)!.GetValue(trace))
                    .Where(static identity => identity is not null)
                    .Select(identity =>
                    {
                        var source = identity!.GetType().GetProperty("Source", flags)!.GetValue(identity)!;
                        var prepared = identity.GetType().GetProperty("Prepared", flags)!.GetValue(identity)!;
                        return $"{source.GetType().GetProperty("SourceId", flags)!.GetValue(source)}:" +
                               $"{prepared.GetType().GetProperty("StyleLayerId", flags)!.GetValue(prepared)}:" +
                               $"{prepared.GetType().GetProperty("FeatureStableOrdinal", flags)!.GetValue(prepared)}";
                    })
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToArray();
                object? ReadProperty(object owner, string name) =>
                    (owner.GetType().GetProperty(name, flags)
                        ?? throw new MissingMemberException(owner.GetType().FullName, name)).GetValue(owner);

                var attempt = ReadProperty(plan, "LinePhaseAttempt")
                    ?? throw new InvalidOperationException("Frame plan has no LinePhaseAttempt value.");
                var descriptorCount = (int)(ReadProperty(attempt, "DescriptorCount")
                    ?? throw new InvalidOperationException("LinePhaseAttempt has no descriptor count."));
                var lineOutcome = ReadProperty(attempt, "Outcome")?.ToString()
                    ?? throw new InvalidOperationException("LinePhaseAttempt has no outcome.");
                var lineDisplayIds = placements.Cast<object>()
                    .Select(placement => ReadProperty(placement, "LineRepeatDisplayIdentity"))
                    .Where(static identity => identity is not null)
                    .Select(static identity => identity!.ToString())
                    .ToArray();
                var frameIdentity = $"generation={ReadProperty(frame, "Generation")}, " +
                    $"submission={ReadProperty(frame, "SubmissionRevision")}, " +
                    $"invalidation={ReadProperty(frame, "InvalidationSequence")}";
                // These session getters are sequential reference observations, not an atomic snapshot.
                var sessionGeneration = ReadProperty(session, "Generation");
                var sessionSubmission = ReadProperty(session, "SubmissionRevision");
                var sessionInvalidation = ReadProperty(session, "InvalidationSequence");
                var lineToken = ReadProperty(session, "CurrentLinePhaseTokenForTesting");
                var lineTokenIdentity = lineToken is null
                    ? null
                    : Convert.ToString(ReadProperty(lineToken, "Identity"), System.Globalization.CultureInfo.InvariantCulture);
                var diagnosticSnapshot = $"complete={isComplete}; frame({frameIdentity}); " +
                        $"lineAttempt(count={descriptorCount}, outcome={lineOutcome}); " +
                        $"linePlacements={lineDisplayIds.Length}[{string.Join(";", lineDisplayIds)}]; " +
                        $"diagnosticWinners=[{string.Join(";", winners)}]; " +
                        $"sessionSequentialReference(generation={sessionGeneration}, " +
                        $"submission={sessionSubmission}, invalidation={sessionInvalidation}, " +
                        $"currentToken={lineTokenIdentity ?? "null"})";
                firstAttempt ??= diagnosticSnapshot;
                lastAttempt = diagnosticSnapshot;
                if (isComplete && lineOutcome == "Committed")
                {
                    inspectAcceptedFrame?.Invoke((MultiSourceMapFrame)frame);
                    return new NormalizedFrame(isComplete, items, winners, descriptorCount,
                        lineOutcome, diagnosticSnapshot);
                }
            }
            finally
            {
                ((IDisposable)frame).Dispose();
            }
            await WaitForNextFrameAsync();
        }
    }

    private static byte[] MixedMvtTile() => MvtTile(
        "land", 512,
        MvtFeature(2, [MoveTo(1), ZigZag(10), ZigZag(64), LineTo(1), ZigZag(492), ZigZag(0)]),
        MvtFeature(1, [MoveTo(1), ZigZag(256), ZigZag(400)]));

    private static byte[] PixelLineTile() => MvtTile(
        "roads",
        512,
        MvtFeature(
            2,
            [MoveTo(1), ZigZag(0), ZigZag(256), LineTo(1), ZigZag(512), ZigZag(0)]));

    private static byte[] PixelLineTileAtY(int y) => MvtTile(
        "roads", 512,
        MvtFeature(2,
            [MoveTo(1), ZigZag(0), ZigZag(y), LineTo(1), ZigZag(512), ZigZag(0)]));

    private static byte[] MvtTile(string layerName, uint extent, params byte[][] features)
    {
        var layer = new List<byte>();
        Tag(layer, 1, 2); Bytes(layer, Encoding.UTF8.GetBytes(layerName));
        foreach (var feature in features) { Tag(layer, 2, 2); Bytes(layer, feature); }
        Tag(layer, 5, 0); Varint(layer, extent);
        Tag(layer, 15, 0); Varint(layer, 2);
        var tile = new List<byte>(); Tag(tile, 3, 2); Bytes(tile, layer.ToArray());
        return tile.ToArray();
    }

    private static byte[] MvtFeature(uint geometryType, uint[] geometry)
    {
        var feature = new List<byte>();
        Tag(feature, 3, 0); Varint(feature, geometryType);
        Tag(feature, 4, 2);
        var packed = new List<byte>(); foreach (var value in geometry) Varint(packed, value);
        Bytes(feature, packed.ToArray());
        return feature.ToArray();
    }

    private static byte[] GlyphPbf(params uint[] ids) => GlyphPbfSized(2, ids);

    private static byte[] GlyphPbfSized(int side, params uint[] ids)
    {
        var stack = new List<byte>();
        Tag(stack, 1, 2); Bytes(stack, Encoding.UTF8.GetBytes("Test"));
        foreach (var id in ids)
        {
            var glyph = new List<byte>();
            Tag(glyph, 1, 0); Varint(glyph, id);
            Tag(glyph, 2, 2); Bytes(glyph, Enumerable.Repeat((byte)255, side * side).ToArray());
            Tag(glyph, 3, 0); Varint(glyph, (ulong)side);
            Tag(glyph, 4, 0); Varint(glyph, (ulong)side);
            Tag(glyph, 7, 0); Varint(glyph, (ulong)side);
            Tag(stack, 3, 2); Bytes(stack, glyph.ToArray());
        }
        var root = new List<byte>(); Tag(root, 1, 2); Bytes(root, stack.ToArray());
        return root.ToArray();
    }

    private static uint MoveTo(uint count) => (count << 3) | 1;
    private static uint LineTo(uint count) => (count << 3) | 2;
    private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));
    private static void Tag(List<byte> output, int field, int wireType) =>
        Varint(output, (ulong)((field << 3) | wireType));
    private static void Bytes(List<byte> output, byte[] value)
    {
        Varint(output, (ulong)value.Length); output.AddRange(value);
    }
    private static void Varint(List<byte> output, ulong value)
    {
        while (value >= 0x80) { output.Add((byte)(value | 0x80)); value >>= 7; }
        output.Add((byte)value);
    }

    private static Setup CreateContent(params string[] ids)
    {
        var sourceJson = string.Join(',', ids.Select(id => $"\"{id}\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}"));
        var layerJson = string.Join(',', ids.Select((id, index) =>
            $"{{\"id\":\"l{index}\",\"type\":\"line\",\"source\":\"{id}\",\"source-layer\":\"r\"}}"));
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes($"{{\"version\":8,\"sources\":{{{sourceJson}}},\"layers\":[{layerJson}]}}"),
            new StyleBaseLocation("base"));
        var runtime = new StyleRuntimeBinding(context, new Resolver());
        var sources = ids.Select(id => new Source(id)).ToArray();
        var bindings = sources.Select(source => MapSourceBinding.CreateCaller(
            source,
            context.Style,
            source.Descriptor.Id,
            "content-" + source.Descriptor.Id,
            AttributionResourceOriginKind.Caller,
            Inputs())).ToArray();
        var content = new MapContent(
            bindings,
            MapStyleBinding.Create(context.Style, Inputs()),
            runtime,
            Array.Empty<MapAssetBinding>(),
            AttributionPolicy.RequireResolved);
        return new Setup(content, sources);
    }

    private static Setup CreateContentWithZoomVisibility()
    {
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes("""
                {"version":8,"sources":{"low":{"type":"vector","tiles":["x"]},"high":{"type":"vector","tiles":["x"]}},"layers":[{"id":"low-layer","type":"line","source":"low","source-layer":"roads","minzoom":0,"maxzoom":5,"paint":{"line-color":"#ff0000","line-width":12}},{"id":"high-layer","type":"line","source":"high","source-layer":"roads","minzoom":5,"paint":{"line-color":"#0000ff","line-width":12}}]}
                """),
            new StyleBaseLocation("base"));
        var runtime = new StyleRuntimeBinding(context, new Resolver());
        var sources = new[] { new Source("low", PixelLineTile()), new Source("high", PixelLineTile()) };
        var bindings = sources.Select(source =>
        {
            var credit = source.Descriptor.Id == "low" ? "low-credit" : "high-credit";
            var attribution = new AttributionDeclarationInput(
                AttributionInputKind.Caller,
                0,
                AttributionDeclaration.Declared([
                    new AttributionEntry(source.Descriptor.Id, credit, Array.Empty<AttributionLink>())]));
            return MapSourceBinding.CreateCaller(
                source,
                context.Style,
                source.Descriptor.Id,
                "zoom-content-" + source.Descriptor.Id,
                AttributionResourceOriginKind.Caller,
                [attribution]);
        }).ToArray();
        var content = new MapContent(
            bindings,
            MapStyleBinding.Create(context.Style, Inputs()),
            runtime,
            Array.Empty<MapAssetBinding>(),
            AttributionPolicy.RequireResolved);
        return new Setup(content, sources);
    }

    private static async Task<MapSnapshot[]> CreateSnapshotSequenceAsync(
        MapContent initialContent,
        MapCamera initialCamera,
        MapViewport initialViewport,
        params Action<MapModel>[] mutations)
    {
        await using var model = new MapModel(new SnapshotAdapter(), initialCamera, initialViewport);
        model.SetContent(initialContent);
        await model.StartAsync();

        var snapshots = new List<MapSnapshot>(mutations.Length + 1) { model.Snapshot };
        foreach (var mutation in mutations)
        {
            mutation(model);
            snapshots.Add(model.Snapshot);
        }
        return snapshots.ToArray();
    }

    private static IReadOnlyList<AttributionDeclarationInput> Inputs() =>
        [new(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("test"))];

    private static async Task<MapSnapshot> CreateRunningSnapshotAsync(
        MapContent content,
        MapCamera camera,
        MapViewport viewport)
    {
        await using var adapter = new SnapshotAdapter();
        await using var model = new MapModel(adapter, camera, viewport);
        model.SetContent(content);
        await model.StartAsync();
        return model.Snapshot;
    }

    private static FrameDrawOperation EmptyAdapterOperation() => new(
        new ViewportSnapshot(
            new CameraState(new WorldXY(0.5, 0.5), 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(80, 80), 1)),
        Array.Empty<FrameDrawItem>(),
        Array.Empty<PreparedTileLease<SkiaPreparedTile>>());

    private static async Task SettleSeparatedInitialFrame(Window window, MapControl control,
        AvaloniaMapPresentationAdapter adapter)
    {
        await adapter.SessionForTesting.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
        await Eventually(() => !adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting);
        await Eventually(() =>
        {
            using var capture = window.CaptureRenderedFrame();
            return control.AdapterFrameIdentityForTesting?.IsComplete == true
                && !control.SeparatedFramePendingForTesting;
        });
    }

    private static async Task RequestSettledSeparatedTarget(MapControl control,
        AvaloniaMapPresentationAdapter adapter, MapCamera target, Action requestCamera)
    {
        // Fixture preparation only. This flag also suppresses retained drawing
        // and defers invalidation; restore it before the test's injection boundary.
        var transferGate = typeof(MapControl).GetField("_adapterTransferInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;
        transferGate.SetValue(control, true);
        try
        {
            requestCamera();
            await Eventually(() => adapter.GetAcquisitionRequest() is { } request && request.Snapshot.Camera == target);
            var settled = adapter.GetAcquisitionRequest()!.Value;
            await adapter.SessionForTesting.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
            await Eventually(() => !adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting);
            Assert.Equal(settled.Generation, adapter.SessionForTesting.Generation);
            Assert.Equal(settled.Submission, adapter.SessionForTesting.SubmissionRevision);
        }
        finally { transferGate.SetValue(control, false); }
        control.InvalidateVisual();
    }

    private static async Task Eventually(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed record PreviewTraceParityOutcome(
        SKColor[] DisplayPixels,
        bool DisplayHasRed,
        bool DisplayHasBlue,
        MapCamera RequestCamera,
        MapViewport RequestViewport,
        ulong RequestRevision,
        bool RequestIsRunning,
        ulong? AcceptedRevision,
        MapCamera? AcceptedCamera,
        MapViewport? AcceptedViewport,
        bool? AcceptedIsRunning,
        string[] AcceptedVisibleSourceIds,
        ulong? IdentitySnapshotRevision,
        bool? IdentityIsComplete,
        int? IdentityItemCount,
        int? IdentityLabelPlacementCount,
        int? IdentityBindingCount,
        string[] CurrentCredits,
        string[] AcceptedCredits,
        double? PreviewZoom,
        LngLat? PreviewCenter,
        LngLat? PreviewVisualCenter,
        string TraceOutput);

    private sealed record Setup(MapContent Content, Source[] Sources);
    private sealed record TransferAttempt(
        long Sequence,
        FrameDrawOperation Operation,
        AcceptedFrameLifetime? Lifetime);

    private sealed record TransferFailureObservation(
        long Sequence,
        Exception Exception,
        Exception? RecordedFault,
        FrameDrawOperation? CandidateOperation,
        AcceptedFrameLifetime? CandidateLifetime,
        int CandidateDisposeCount,
        int CandidateReferenceCount,
        int CandidateBaseDisposeCount,
        bool CandidateFrameDisposed,
        AdapterFrameIdentity? AcceptedIdentity,
        FrameDrawOperation? AcceptedOwner,
        AcceptedFrameLifetime? AcceptedLifetime,
        int AcceptedOwnerDisposeCount,
        int AcceptedLifetimeReferenceCount,
        int AcceptedLifetimeBaseDisposeCount,
        bool AcceptedLifetimeDisposed,
        AttributionSnapshot? AcceptedAttribution);

    private sealed record NormalizedFrame(
        bool IsComplete,
        IReadOnlyList<string> Items,
        IReadOnlyList<string> PointWinners,
        int LineDescriptorCount,
        string LineOutcome,
        string DiagnosticSnapshot);

    private sealed class CapturingCustomSink
    {
        private readonly List<FrameDrawOperation> _operations = [];
        private int _acceptCount;

        internal int AcceptCount => Volatile.Read(ref _acceptCount);
        internal int CapturedCount => _operations.Count;

        internal void Accept(FrameDrawOperation operation)
        {
            ArgumentNullException.ThrowIfNull(operation);
            if (Interlocked.Increment(ref _acceptCount) == 1)
            {
                _operations.Add(operation);
            }
            else
            {
                // The sink owns every operation after a successful transfer;
                // retain only the first deterministic capture and release
                // duplicate compositor submissions immediately.
                operation.Dispose();
            }
        }

        internal FrameDrawOperation TakeSingle()
        {
            Assert.Single(_operations);
            return _operations[0];
        }
    }

    private sealed class ThrowingTextWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value) =>
            throw new InvalidOperationException("simulated stdout failure");
    }

    /// <summary>
    /// Owns a fresh raster surface while exposing only a non-owning Skia
    /// lease to the operation.  The sentinel makes stale surface residue
    /// distinguishable from the captured frame's pixel signature.
    /// </summary>
    private sealed class InjectedSkiaFeature : ISkiaSharpApiLeaseFeature, IDisposable
    {
        internal static readonly SKColor Sentinel = new(171, 37, 211, 255);

        private readonly SKSurface _surface;
        private int _disposed;

        internal InjectedSkiaFeature(int logicalWidth, int logicalHeight, double deviceScale)
        {
            var physicalWidth = checked((int)Math.Ceiling(logicalWidth * deviceScale));
            var physicalHeight = checked((int)Math.Ceiling(logicalHeight * deviceScale));
            _surface = SKSurface.Create(new SKImageInfo(physicalWidth, physicalHeight))
                ?? throw new InvalidOperationException("Unable to create a fresh raster surface.");
            _surface.Canvas.Clear(Sentinel);
            _surface.Canvas.Scale((float)deviceScale);
        }

        internal int ActiveLeases { get; private set; }
        internal Action? BeforeCanvas { get; set; }
        internal int LeaseCount { get; private set; }
        internal int LeaseDisposeCount { get; private set; }
        internal int SurfaceDisposeCountForTesting { get; private set; }

        public ISkiaSharpApiLease Lease()
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            LeaseCount++;
            ActiveLeases++;
            return new InjectedSkiaLease(this);
        }

        internal SKBitmap Snapshot()
        {
            Assert.Equal(0, ActiveLeases);
            using var image = _surface.Snapshot();
            return SKBitmap.FromImage(image);
        }

        internal SKBitmap SnapshotAfterLeasesReleased() => Snapshot();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Assert.Equal(0, ActiveLeases);
            _surface.Dispose();
            SurfaceDisposeCountForTesting++;
        }

        private void ReleaseLease()
        {
            ActiveLeases--;
            LeaseDisposeCount++;
        }

        private sealed class InjectedSkiaLease : ISkiaSharpApiLease
        {
            private InjectedSkiaFeature? _owner;

            internal InjectedSkiaLease(InjectedSkiaFeature owner) => _owner = owner;

            public SKCanvas SkCanvas
            {
                get { _owner!.BeforeCanvas?.Invoke(); return _owner._surface.Canvas; }
            }
            public GRContext? GrContext => null;
            public SKSurface SkSurface => _owner!._surface;
            public double CurrentOpacity => 1;
            public ISkiaSharpPlatformGraphicsApiLease? TryLeasePlatformGraphicsApi() => null;

            public void Dispose()
            {
                var owner = Interlocked.Exchange(ref _owner, null);
                owner?.ReleaseLease();
            }
        }
    }

    private sealed class DiagnosticSink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event) { }
    }

    private sealed class CameraBindingSource : INotifyPropertyChanged
    {
        private LngLat _center;
        private double _zoom;

        public LngLat Center
        {
            get => _center;
            set { _center = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Center))); }
        }

        public double Zoom
        {
            get => _zoom;
            set { _zoom = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Zoom))); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class SnapshotAdapter : IMapPresentationAdapter
    {
        public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Uses real MapModel input handling and origin creation, but lets each test
    // choose result/Apply order without timing races or fabricated snapshots.
    private sealed class A1DeferredAdapter(AvaloniaMapPresentationAdapter target)
        : HostingInputOriginParticipant, IMapPresentationAdapter
    {
        internal List<HostingInputOriginResult> Results { get; } = new();
        protected override bool IsInputOriginTrackingEnabled => true;
        protected override void OnHostingInputOriginResult(HostingInputOriginResult result) => Results.Add(result);
        protected override void OnHostingInputOriginCallbackFailure(ulong sequence) => throw new InvalidOperationException();
        public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested
        { add => target.CameraRequested += value; remove => target.CameraRequested -= value; }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested
        { add => target.ViewportRequested += value; remove => target.ViewportRequested -= value; }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => target.StopAsync(cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Source(string id, byte[]? payload = null, TilePyramidSpec? pyramid = null) : IMvtTileSource, IAsyncDisposable
    {
        private readonly object _fetchGateLock = new();
        private TaskCompletionSource<bool>? _fetchGate;
        private TileId? _heldTile;
        private bool _holdAllTiles;
        internal int DisposeCalls;
        internal int GatedFetches;
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, pyramid ?? new TilePyramidSpec(0, 4, true));
        internal void HoldOneTile()
        {
            lock (_fetchGateLock)
            {
                _fetchGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _heldTile = null;
                _holdAllTiles = false;
            }
        }

        internal void HoldAllTiles()
        {
            HoldOneTile();
            lock (_fetchGateLock) _holdAllTiles = true;
        }

        internal void ReleaseHeldTile()
        {
            lock (_fetchGateLock) _fetchGate?.TrySetResult(true);
        }

        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Task? wait = null;
            lock (_fetchGateLock)
            {
                if (_fetchGate is { } gate)
                {
                    _heldTile ??= tile;
                    if (_holdAllTiles || _heldTile.Value.Equals(tile))
                    {
                        Interlocked.Increment(ref GatedFetches);
                        wait = gate.Task;
                    }
                }
            }
            if (wait is not null) await wait.WaitAsync(cancellationToken);
            return payload is null
                ? MvtFetchResult.FromNoData(tile, NoDataReason.NotFound)
                : MvtFetchResult.FromData(tile, payload);
        }
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCalls);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class FoundGlyphResolver(bool drawableGlyph = false) : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(
                drawableGlyph ? GlyphPbfSized(16, 65, 66) : GlyphPbf(65, 66)));

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}

internal static class D1SnapshotTestExtensions
{
    internal static double CenterLongitudeForTesting(this MapSnapshot snapshot) => snapshot.Camera.Center.Longitude;
}
