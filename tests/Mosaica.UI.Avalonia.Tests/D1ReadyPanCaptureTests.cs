using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task PanCapture_PendingRenderGateDoesNotBlockFirstMoveOrGenerateFromInput() =>
        PanCaptureInputGate(false);

    [Trait("Category", "E2E")]
    [Fact]
    public Task PanCapture_ReadyRenderGateDoesNotBlockAndRetriesInSameDrag() =>
        PanCaptureInputGate(true);

    private static Task PanCaptureInputGate(bool readyWhileHeld) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 320, 1));
            using var release = new ManualResetEventSlim();
            using var exited = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? holder = null;
            SKImage? saved = null;
            AcceptedFrameLifetime? lifetime = null;
            AcceptedFrameReference? pin = null;
            window.Show();
            try
            {
                model.SetContent(CreatePixelContent("ready-pan-gate", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                // Keep the single-image path even when a partial frame arrives first:
                // one retained image plus two for generation, not four for a separated pair.
                var metrics = PanBufferViewport.Create(model.Snapshot).Metrics;
                Assert.True(RetainedImageBudget.TryCountPixels(metrics.LogicalSize.Width,
                    metrics.LogicalSize.Height, metrics.DeviceScale, out var pixels));
                ReadyPanField(control, "_separatedImageBudget").SetValue(control, new RetainedImageBudget(3 * pixels));
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true;
                });
                FreezeReadyPanPresentation(control, window);
                ReadyPanField(control, "_separatedImageBudget").SetValue(control, new RetainedImageBudget(1));
                lifetime = control.AdapterFrameLifetimeForTesting!;
                Assert.False(lifetime.IsSeparated);
                pin = lifetime.TryAcquirePresentationReference()!;
                saved = (SKImage?)ReadyPanField(lifetime, "_bufferedImage").GetValue(lifetime);
                Assert.NotNull(saved);
                if (!readyWhileHeld) ReadyPanField(lifetime, "_bufferedImage").SetValue(lifetime, null);
                Assert.Equal(readyWhileHeld, lifetime.HasReadyImages);
                var renderCount = 0;
                var uiThread = Environment.CurrentManagedThreadId;
                MultiSourceMapFrame.RenderStageObserverForTesting = _ =>
                {
                    if (Environment.CurrentManagedThreadId == uiThread) Interlocked.Increment(ref renderCount);
                };
                var gate = ReadyPanField(lifetime, "_renderGate").GetValue(lifetime)!;
                holder = Task.Run(() =>
                {
                    lock (gate)
                    {
                        entered.TrySetResult();
                        release.Wait(TimeSpan.FromSeconds(3)); // Also lets a regressed handler return and fail instead of hanging.
                    }
                    exited.Set();
                });
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var initial = model.Snapshot.Camera;
                window.MouseDown(new Point(160,160), MouseButton.Left);
                window.MouseMove(new Point(170,160));
                Assert.False(exited.IsSet); // Input returned before the render gate was released.
                Assert.Equal(0, renderCount);
                Assert.Null(control.PanPreviewImageForTesting);
                release.Set();
                await holder.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => model.Snapshot.Camera != initial); // No-preview camera request survived.
                if (readyWhileHeld)
                {
                    window.MouseMove(new Point(180,160));
                    Assert.NotNull(control.PanPreviewImageForTesting);
                    Assert.Equal(0, renderCount);
                }
                window.MouseUp(new Point(readyWhileHeld ? 180 : 170,160), MouseButton.Left);
            }
            finally
            {
                release.Set();
                if (holder is not null) await holder.WaitAsync(TimeSpan.FromSeconds(5));
                if (lifetime is not null)
                {
                    MultiSourceMapFrame.RenderStageObserverForTesting = null;
                    var current = (SKImage?)ReadyPanField(lifetime, "_bufferedImage").GetValue(lifetime);
                    if (current is not null && !ReferenceEquals(current, saved)) current.Dispose();
                    ReadyPanField(lifetime, "_bufferedImage").SetValue(lifetime, saved);
                    saved = null;
                }
                window.Close();
                ReadyPanField(control, "_adapterTransferInProgress").SetValue(control, false);
                await control.DisposeAsync();
                pin?.Dispose();
                saved?.Dispose();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task PanCapture_DeferredReadyImageRetriesInSameDragAndKeepsTotalMovement() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0,0),2), new MapViewport(320,320,1));
            window.Show();
            SKImage? saved = null;
            AcceptedFrameLifetime? lifetime = null;
            AcceptedFrameReference? pin = null;
            try
            {
                model.SetContent(CreatePixelContent("ready-pan-retry", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                await StartWithSettledInitialTiles(control, adapter, model);
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true;
                });
                FreezeReadyPanPresentation(control, window);
                ReadyPanField(control, "_separatedImageBudget").SetValue(control, new RetainedImageBudget(1));
                lifetime = control.AdapterFrameLifetimeForTesting!;
                Assert.False(lifetime.IsSeparated);
                pin = lifetime.TryAcquirePresentationReference()!;
                saved = (SKImage?)ReadyPanField(lifetime, "_bufferedImage").GetValue(lifetime);
                Assert.NotNull(saved);
                // Controlled world marker in the completed single raster. No
                // overlay is needed to disable the normal ready-display path.
                using (var surface = SKSurface.Create(new SKImageInfo(saved!.Width, saved.Height)))
                {
                    surface.Canvas.Clear(SKColors.Transparent);
                    using var paint = new SKPaint { Color = SKColors.Green };
                    surface.Canvas.DrawRect(saved.Width/2-5, saved.Height/2-5, 10, 10, paint);
                    saved.Dispose();
                    saved = surface.Snapshot();
                }
                ReadyPanField(lifetime, "_bufferedImage").SetValue(lifetime, null);
                var renderCount = 0;
                var uiThread = Environment.CurrentManagedThreadId;
                MultiSourceMapFrame.RenderStageObserverForTesting = _ =>
                {
                    if (Environment.CurrentManagedThreadId == uiThread) Interlocked.Increment(ref renderCount);
                };
                window.MouseDown(new Point(160,160), MouseButton.Left);
                window.MouseMove(new Point(170,160));
                Assert.Null(control.PanPreviewImageForTesting);
                Assert.Equal(0, renderCount);
                ReadyPanField(lifetime, "_bufferedImage").SetValue(lifetime, saved);
                saved = null;
                window.MouseMove(new Point(180,160)); // Same pointer capture, no second press.
                var preview = Assert.IsType<PanPreviewImage>(control.PanPreviewImageForTesting);
                Assert.Equal(0, renderCount);
                var sourceViewport = lifetime.Frame.Viewport;
                var originalProjector = new ScreenProjector(sourceViewport);
                var expectedCenter = originalProjector.Unproject(new ScreenPoint(
                    sourceViewport.Metrics.LogicalSize.Width/2-20, sourceViewport.Metrics.LogicalSize.Height/2));
                var actualCenter = WebMercator.Project(control.PanPreviewVisualCenterForTesting!.Value);
                Assert.InRange(actualCenter.X, expectedCenter.X-1e-7, expectedCenter.X+1e-7);
                var firstOffset = control.PanPreviewOffsetForTesting!.Value.X;
                Assert.InRange(control.PanPreviewOffsetForTesting!.Value.Y, -1e-7, 1e-7);
                window.MouseMove(new Point(190,160));
                Assert.Same(preview, control.PanPreviewImageForTesting);
                Assert.True(preview.HasImage);
                Assert.InRange(control.PanPreviewOffsetForTesting!.Value.X, firstOffset+10-1e-7, firstOffset+10+1e-7);
                using var operation = new PanPreviewDrawOperation(preview, control.PanPreviewOffsetForTesting!.Value,
                    new Size(320,320));
                using var feature = new InjectedSkiaFeature(320,320,1);
                var previousFeatureLookup = PanPreviewDrawOperation.FeatureLookupForTesting;
                try
                {
                    PanPreviewDrawOperation.FeatureLookupForTesting = _ => feature;
                    operation.Render(null!); // Real pixel path, independent of frozen compositor admission.
                }
                finally { PanPreviewDrawOperation.FeatureLookupForTesting = previousFeatureLookup; }
                using var pixels = feature.Snapshot();
                var moved = pixels.GetPixel(190,160);
                Assert.True(moved.Green > 100 && moved.Red < 40 && moved.Blue < 40 && moved.Alpha > 200);
                var original = pixels.GetPixel(160,160);
                Assert.False(original.Green > 100 && original.Red < 40 && original.Blue < 40 && original.Alpha > 200);
                window.MouseUp(new Point(190,160), MouseButton.Left);
            }
            finally
            {
                if (lifetime is not null)
                {
                    MultiSourceMapFrame.RenderStageObserverForTesting = null;
                    if (saved is not null)
                    {
                        var current = (SKImage?)ReadyPanField(lifetime, "_bufferedImage").GetValue(lifetime);
                        if (current is not null && !ReferenceEquals(current, saved)) current.Dispose();
                        ReadyPanField(lifetime, "_bufferedImage").SetValue(lifetime, saved); saved = null;
                    }
                }
                window.Close();
                ReadyPanField(control, "_adapterTransferInProgress").SetValue(control, false);
                await control.DisposeAsync();
                pin?.Dispose();
                saved?.Dispose();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task PanCapture_OverlayCameraApplicationDoesNotLatchTemporaryTargetMismatch() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0,0),2), new MapViewport(320,320,1));
            AcceptedFrameReference? pin = null;
            SKImage? saved = null;
            AcceptedFrameLifetime? first = null;
            window.Show();
            try
            {
                model.SetContent(CreatePixelContent("ready-pan-overlay", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                // This gate test manually removes/restores pixels and admits a
                // replacement during the same drag; keep its legacy direct seam.
                control.DirectAdapterFramesForTesting = true;
                model.AddOverlay(new MapMarker("marker", new LngLat(0,0), new MapOverlayColor(0,255,0,255)));
                await model.StartAsync();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return control.AdapterFrameIdentityForTesting?.IsComplete == true;
                });
                FreezeReadyPanPresentation(control, window);
                first = control.AdapterFrameLifetimeForTesting!;
                pin = first.TryAcquirePresentationReference()!;
                var initialCamera = model.Snapshot.Camera;
                saved = (SKImage?)ReadyPanField(first, "_bufferedImage").GetValue(first);
                Assert.NotNull(saved);
                ReadyPanField(first, "_bufferedImage").SetValue(first, null);
                window.MouseDown(new Point(160,160), MouseButton.Left);
                window.MouseMove(new Point(170,160)); // Not ready: request the camera instead.
                await Eventually(() => model.Snapshot.Camera != initialCamera
                    && control.Center == model.Snapshot.Camera.Center);
                Assert.NotEqual(control.AdapterAcceptedSnapshotForTesting!.Camera.Center, control.Center);
                ReadyPanField(first, "_bufferedImage").SetValue(first, saved);
                saved = null;
                Assert.True(first.HasReadyImages);
                window.MouseMove(new Point(180,160)); // Ready, but overlay makes ready-display ineligible and target mismatches.
                Assert.Null(control.PanPreviewImageForTesting);
                Assert.False((bool)ReadyPanField(control, "_panPreviewCaptureAttempted").GetValue(control)!);

                // Allow the actually requested camera to apply and adopt its
                // own candidate, rather than faking Center/accepted snapshot.
                ReadyPanField(control, "_adapterTransferInProgress").SetValue(control, false);
                control.RequestAdapterInvalidate();
                await Eventually(() =>
                {
                    using var capture = window.CaptureRenderedFrame();
                    return !ReferenceEquals(first, control.AdapterFrameLifetimeForTesting)
                        && control.AdapterAcceptedSnapshotForTesting?.Camera == model.Snapshot.Camera
                        && control.AdapterFrameIdentityForTesting?.IsComplete == true;
                });
                var replacement = control.AdapterFrameLifetimeForTesting!;
                using var replacementPin = replacement.TryAcquirePresentationReference()!;
                _ = replacementPin.GetBufferedImage(); // Fixture produces pixels outside input.
                ReadyPanField(control, "_adapterTransferInProgress").SetValue(control, true);
                var inputRenders = 0;
                var uiThread = Environment.CurrentManagedThreadId;
                MultiSourceMapFrame.RenderStageObserverForTesting = _ =>
                {
                    if (Environment.CurrentManagedThreadId == uiThread) Interlocked.Increment(ref inputRenders);
                };
                window.MouseMove(new Point(190,160)); // Still the same drag; source and target now agree.
                Assert.NotNull(control.PanPreviewImageForTesting);
                Assert.Equal(0, inputRenders);
                window.MouseUp(new Point(190,160), MouseButton.Left);
            }
            finally
            {
                MultiSourceMapFrame.RenderStageObserverForTesting = null;
                if (saved is not null && first is not null)
                {
                    ReadyPanField(first, "_bufferedImage").SetValue(first, saved);
                    saved = null;
                }
                window.Close();
                ReadyPanField(control, "_adapterTransferInProgress").SetValue(control, false);
                await control.DisposeAsync();
                pin?.Dispose();
                saved?.Dispose();
            }
        });

    private static async Task StartWithSettledInitialTiles(MapControl control, AvaloniaMapPresentationAdapter adapter, MapModel model)
    {
        // A retained partial image can turn the first completed image into a separated pair.
        adapter.AllowFrameCandidateAcquisitionForTesting = () => false;
        try
        {
            await model.StartAsync();
            var session = adapter.SessionForTesting;
            await Eventually(() => session.BranchesForTesting is [{ CurrentSubmission.Handle: not null }]
                && session.BranchMonitoringCompletionForTesting.IsCompleted
                && !session.IsInvalidationDispatcherRunningForTesting);
        }
        finally { adapter.AllowFrameCandidateAcquisitionForTesting = null; }
        control.InvalidateVisual();
    }

    private static FieldInfo ReadyPanField(object instance, string name) => instance.GetType()
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void FreezeReadyPanPresentation(MapControl control, Window window)
    {
        // Headless MouseMove pumps the compositor on the UI thread as well as
        // delivering input. Remove its old native draw list, then hold frame
        // admission so that the test isolates input against one pending owner.
        control.CustomSinkForTesting = operation => operation.Dispose();
        control.InvalidateVisual();
        using var capture = window.CaptureRenderedFrame();
        ReadyPanField(control, "_adapterTransferInProgress").SetValue(control, true);
    }
}
