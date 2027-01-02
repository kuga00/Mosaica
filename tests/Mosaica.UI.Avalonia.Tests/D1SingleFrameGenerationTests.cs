using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task B2_PendingInputBeforeWorkOrHandoffPreservesCandidate(bool atHandoff, bool changed) => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var control = new MapControl();
        var window = new Window { Width = 320, Height = 320, Content = control };
        var adapter = control.CreatePresentationAdapterForTesting();
        adapter.SetAttached(true);
        var deferred = new A1DeferredAdapter(adapter);
        await using var model = new MapModel(deferred, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
        Func<bool>? invalidate = null;
        adapter.SessionForTesting.RuntimeInvalidationCreatedForTesting = callback => invalidate = callback;
        AcceptedFrameLifetime? generated = null;
        var starts = 0;
        var adopted = 0;
        var inputSent = false;
        Task? generation = null;
        window.Show();
        try
        {
            model.SetContent(CreatePixelContent("single-pending-boundaries", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
            model.AddOverlay(new MapMarker("single", new LngLat(80, 0), new MapOverlayColor(0, 255, 0, 255)));
            await model.StartAsync();
            await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.AdapterFrameIdentityForTesting?.IsComplete == true && !control.SeparatedFramePendingForTesting; });
            var previous = control.AdapterFrameLifetimeForTesting;
            var camera = model.Snapshot.Camera;
            void Input()
            {
                inputSent = true;
                Assert.True(adapter.RequestCamera(changed ? new MapCamera(new LngLat(0.1, 0), camera.Zoom) : camera));
            }
            control.BeforeSingleGenerationForTesting = lifetime =>
            {
                generated ??= lifetime;
                Interlocked.Increment(ref starts);
            };
            control.PresentationMessageSinkForTesting = message =>
            {
                if (message.Packet is not null && ReferenceEquals(control.AdapterFrameLifetimeForTesting, generated)) adopted++;
            };
            if (atHandoff) control.TransferPresentationInjectionForTesting = operation =>
            {
                if (!ReferenceEquals(operation.AcceptedFrameLifetimeForTesting, generated)) return;
                control.TransferPresentationInjectionForTesting = null;
                Input();
            };
            else Input(); // There is no Single at input acceptance.
            Assert.True(invalidate!());
            try { await Eventually(() =>
            {
                using var image = window.CaptureRenderedFrame();
                generation ??= control.SeparatedFrameTaskForTesting;
                return inputSent && generated?.HasReadyImages == true && generation?.IsCompleted == true;
            }); }
            catch (OperationCanceledException error)
            {
                throw new InvalidOperationException($"input={inputSent} starts={starts} ready={generated?.HasReadyImages} disposed={generated?.IsFrameDisposedForTesting} task={generation?.Status} pending={typeof(MapControl).GetField("_singlePendingInput", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)} ownerOld={ReferenceEquals(previous, control.AdapterFrameLifetimeForTesting)} fault={adapter.FaultForTesting}", error);
            }
            for (var i = 0; i < 3; i++) { control.InvalidateVisual(); using var image = window.CaptureRenderedFrame(); }
            Assert.Same(previous, control.AdapterFrameLifetimeForTesting);
            Assert.Equal(0, adopted);
            Assert.Equal(1, starts);
            var reservation = generated!.ImageReservation;
            var pixels = reservation!.Pixels;
            Assert.True(pixels > 0);
            var result = deferred.Results.Last();
            Assert.Equal(changed ? HostingInputOriginOutcome.Changed : HostingInputOriginOutcome.NoOp, result.Outcome);
            adapter.DeliverInputOriginResultForTesting(result);
            // The result is posted to UI. Before its resolution, still no adoption.
            Assert.Same(previous, control.AdapterFrameLifetimeForTesting);
            if (changed)
            {
                await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
                await Eventually(() => { using var image = window.CaptureRenderedFrame(); return generated.IsFrameDisposedForTesting; });
                Assert.NotSame(generated, control.AdapterFrameLifetimeForTesting);
                Assert.Equal(0, adopted);
            }
            else
            {
                await Eventually(() => { using var image = window.CaptureRenderedFrame(); return ReferenceEquals(generated, control.AdapterFrameLifetimeForTesting); });
                Assert.Same(reservation, generated.ImageReservation);
                Assert.Equal(pixels, reservation.Pixels);
                Assert.Equal(1, starts);
                Assert.Equal(1, adopted);
            }
        }
        finally
        {
            control.TransferPresentationInjectionForTesting = null;
            control.PresentationMessageSinkForTesting = null;
            await model.DisposeAsync(); await control.DisposeAsync();
            window.Close();
        }
    });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("reapply")]
    [InlineData("noop")]
    public Task B2_UnchangedRequestKeepsSingleOwnerAndReservation(string notification) => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var control = new MapControl();
        var window = new Window { Width = 320, Height = 320, Content = control };
        var adapter = control.CreatePresentationAdapterForTesting();
        await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
        Func<bool>? invalidate = null;
        adapter.SessionForTesting.RuntimeInvalidationCreatedForTesting = callback => invalidate = callback;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? task = null;
        var starts = 0;
        window.Show();
        try
        {
            model.SetContent(CreatePixelContent("single-unchanged", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
            model.AddOverlay(new MapMarker("single", new LngLat(80, 0), new MapOverlayColor(0, 255, 0, 255)));
            await model.StartAsync();
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.AdapterFrameIdentityForTesting?.IsComplete == true; });
            control.BeforeSingleGenerationForTesting = lifetime =>
            {
                Interlocked.Increment(ref starts);
                if (entered.TrySetResult(lifetime) && !release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            };
            Assert.True(invalidate!());
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return entered.Task.IsCompleted; });
            var lifetime = await entered.Task;
            task = control.SeparatedFrameTaskForTesting;
            var reservation = lifetime.ImageReservation;
            var used = control.SeparatedPixelsForTesting;
            var snapshot = model.Snapshot;
            if (notification == "reapply") await adapter.ApplyAsync(snapshot, CancellationToken.None);
            else
            {
                var result = new TaskCompletionSource<HostingInputOriginResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                adapter.BeforeInputOriginResultForTesting = value => result.TrySetResult(value);
                Assert.True(adapter.RequestCamera(snapshot.Camera));
                Assert.Equal(HostingInputOriginOutcome.NoOp, (await result.Task.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
            }
            using (var image = window.CaptureRenderedFrame()) { }
            Assert.Same(snapshot, model.Snapshot);
            Assert.Same(task, control.SeparatedFrameTaskForTesting);
            Assert.False(lifetime.IsFrameDisposedForTesting);
            Assert.Same(reservation, lifetime.ImageReservation);
            Assert.Equal(used, control.SeparatedPixelsForTesting);
            Assert.Equal(1, starts);
            release.Set();
            await task!.WaitAsync(TimeSpan.FromSeconds(5));
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return ReferenceEquals(lifetime, control.AdapterFrameLifetimeForTesting); });
            Assert.Equal(1, starts);
            Assert.True(lifetime.HasReadyImages);
        }
        finally
        {
            release.Set();
            if (task is not null) await task.WaitAsync(TimeSpan.FromSeconds(5));
            adapter.BeforeInputOriginResultForTesting = null;
            await model.DisposeAsync(); await control.DisposeAsync();
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.SeparatedPixelsForTesting == 0; });
            window.Close();
        }
    });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("reapply")]
    [InlineData("noop")]
    [InlineData("overlay")]
    public Task B2_TemporaryCapacityKeepsConsumedCandidateAndResumesAfterRelease(string notification) => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var control = new MapControl();
        var window = new Window { Width = 320, Height = 320, Content = control };
        var adapter = control.CreatePresentationAdapterForTesting();
        await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
        var budget = (RetainedImageBudget)typeof(MapControl).GetField("_separatedImageBudget", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
        RetainedImageBudget.Reservation? temporary = null;
        var starts = 0;
        window.Show();
        try
        {
            model.SetContent(CreatePixelContent("single-capacity-resume", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
            await model.StartAsync();
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.AdapterFrameIdentityForTesting?.IsComplete == true; });
            var old = control.AdapterFrameLifetimeForTesting;
            temporary = budget.TryReserve(budget.Limit - budget.Used);
            Assert.NotNull(temporary);
            control.BeforeSingleGenerationForTesting = _ => Interlocked.Increment(ref starts);
            model.AddOverlay(new MapMarker("single", new LngLat(80, 0), new MapOverlayColor(0, 255, 0, 255)));
            model.SetCamera(new MapCamera(new LngLat(0.1, 0), 1));
            var waitingField = typeof(MapControl).GetField("_pairCapacityCandidate", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return waitingField.GetValue(control) is not null; });
            var waiting = waitingField.GetValue(control);
            Assert.Same(old, control.AdapterFrameLifetimeForTesting);
            Assert.Equal(0, starts);
            Assert.NotEqual(ImageGenerationState.CapacityRejected, control.ImageGenerationStatus);
            for (var i = 0; i < 3; i++) { control.InvalidateVisual(); using var image = window.CaptureRenderedFrame(); }
            Assert.Same(waiting, waitingField.GetValue(control));
            if (notification == "reapply") await adapter.ApplyAsync(model.Snapshot, CancellationToken.None);
            else if (notification == "overlay")
            {
                model.UpdateOverlay(new MapMarker("single", new LngLat(70, 0), new MapOverlayColor(0, 255, 0, 255)));
                await Eventually(() => ReferenceEquals(adapter.SnapshotForTesting, model.Snapshot));
            }
            else
            {
                var result = new TaskCompletionSource<HostingInputOriginResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                adapter.BeforeInputOriginResultForTesting = value => result.TrySetResult(value);
                Assert.True(adapter.RequestCamera(model.Snapshot.Camera));
                Assert.Equal(HostingInputOriginOutcome.NoOp, (await result.Task.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
                adapter.BeforeInputOriginResultForTesting = null;
            }
            using (var image = window.CaptureRenderedFrame()) { }
            Assert.Same(waiting, waitingField.GetValue(control));
            Assert.Equal(0, starts);
            temporary.Dispose(); temporary = null;
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.AdapterAcceptedSnapshotForTesting?.Camera.Center == new LngLat(0.1, 0) && !control.SeparatedFramePendingForTesting; });
            Assert.Equal(1, starts);
        }
        finally
        {
            temporary?.Dispose(); await model.DisposeAsync(); await control.DisposeAsync();
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return budget.Used == 0; });
            window.Close();
        }
    });

    [Trait("Category", "E2E")]
    [Fact]
    public Task B2_ReadySingleReleasesExecutionSlotAndPanWorkerCanStart() => Stage1AcceptanceTests.RunOnUiThread(async () =>
    {
        var control = new MapControl();
        var window = new Window { Width = 320, Height = 320, Content = control };
        var adapter = control.CreatePresentationAdapterForTesting();
        await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
        Func<bool>? invalidate = null;
        adapter.SessionForTesting.RuntimeInvalidationCreatedForTesting = callback => invalidate = callback;
        using var release = new ManualResetEventSlim();
        using var panRelease = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
        var panEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? singleTask = null;
        Task? panTask = null;
        window.Show();
        try
        {
            model.SetContent(CreatePixelContent("single-ready-pan", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
            model.AddOverlay(new MapMarker("single", new LngLat(80, 0), new MapOverlayColor(0, 255, 0, 255)));
            await model.StartAsync();
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.AdapterFrameIdentityForTesting?.IsComplete == true; });
            var original = control.AdapterFrameLifetimeForTesting;
            control.BeforeSingleGenerationForTesting = lifetime =>
            { if (entered.TrySetResult(lifetime) && !release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException(); };
            Assert.NotNull(invalidate);
            Assert.True(invalidate!());
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return entered.Task.IsCompleted; });
            var ready = await entered.Task;
            singleTask = control.SeparatedFrameTaskForTesting;
            typeof(MapControl).GetMethod("PreserveReadyImageForSinglePan", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, null);
            control.SetPanFlagForTesting(true);
            release.Set();
            await singleTask!.WaitAsync(TimeSpan.FromSeconds(5));
            using (var image = window.CaptureRenderedFrame()) { }
            Assert.True(ready.HasReadyImages);
            Assert.False(ready.IsFrameDisposedForTesting);
            Assert.NotNull(ready.ImageReservation);
            Assert.Same(original, control.AdapterFrameLifetimeForTesting);
            Assert.False(control.SeparatedFramePendingForTesting);
            control.BeforePanBufferCaptureForTesting = _ =>
            { panEntered.TrySetResult(); if (!panRelease.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException(); };
            Assert.True(adapter.RequestPanBuffer(new LngLat(0.1, 0)));
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return panEntered.Task.IsCompleted; });
            panTask = control.PanBufferGenerationTaskForTesting;
            Assert.NotNull(panTask);
            Assert.False(panTask!.IsCompleted);
        }
        finally
        {
            release.Set(); panRelease.Set();
            if (singleTask is not null) await singleTask.WaitAsync(TimeSpan.FromSeconds(5));
            if (panTask is not null) await panTask.WaitAsync(TimeSpan.FromSeconds(5));
            await model.DisposeAsync(); await control.DisposeAsync();
            await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.SeparatedPixelsForTesting == 0; });
            window.Close();
        }
    });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1, 64, 64)]
    [InlineData(1.5, 64.2, 63.7)]
    public async Task B2_SingleWorkerMatchesSynchronousRasterExactly(double dpi, double width, double height)
    {
        var setup = CreatePixelContent("single-pixel-parity", "#ff000080", "credit", PixelLineTileAtY(257));
        var viewport = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(width, height), dpi));
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(setup.Content.Style.Style, setup.Content.RuntimeBinding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "single-pixel-parity"), setup.Sources[0])]);
        session.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var branch in session.BranchesForTesting)
            foreach (var target in branch.CurrentSubmission.Targets)
                Assert.Equal(TileLoadOutcomeKind.Ready, (await branch.CurrentSubmission.Handle!.WaitForOutcomeAsync(target.Tile, timeout.Token)).Kind);
        var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        using var expectedSurface = Mosaica.Rendering.Skia.SkiaRenderSurface.CreateOwned(viewport.Metrics);
        frame.Render(expectedSurface);
        expectedSurface.Canvas.Flush();
        using var expectedImage = expectedSurface.OwnedSurface!.Snapshot();
        using var expected = SKBitmap.FromImage(expectedImage);
        var budget = new RetainedImageBudget();
        Assert.True(RetainedImageBudget.TryCountPixels(width, height, dpi, out var pixels));
        var lifetime = new AcceptedFrameLifetime(frame, budget, budget.TryReserve(2 * pixels)!, separated: false);
        var owner = lifetime.AcquireOwnerReference();
        try
        {
            Assert.Throws<InvalidOperationException>(() => owner.GetBufferedImage());
            var stages = new System.Collections.Concurrent.ConcurrentQueue<string>();
            await Task.Run(() =>
            {
                var previousObserver = MultiSourceMapFrame.RenderStageObserverForTesting;
                var workerThread = Environment.CurrentManagedThreadId;
                MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
                {
                    if (Environment.CurrentManagedThreadId == workerThread) stages.Enqueue(stage);
                };
                try { lifetime.GenerateSingleImage(() => false); }
                finally { MultiSourceMapFrame.RenderStageObserverForTesting = previousObserver; }
            });
            Assert.DoesNotContain("BeginLabelFrame", stages); // Single must not substitute RenderSeparated.
            Assert.False(lifetime.IsSeparated);
            Assert.Equal(pixels, budget.Used);
            using var actual = SKBitmap.FromImage(owner.GetBufferedImage());
            Assert.Equal(expected.Width, actual.Width);
            Assert.Equal(expected.Height, actual.Height);
            Assert.Equal(expected.Pixels, actual.Pixels);
            Assert.Contains(actual.Pixels, pixel => pixel.Alpha != 0);
            Assert.Throws<InvalidOperationException>(() => lifetime.GenerateSingleImage(() => false));
            await Stage1AcceptanceTests.RunOnUiThread(async () =>
            {
                const int visibleWidth = 40, visibleHeight = 36;
                var visible = new SizeD(visibleWidth, visibleHeight);
                await using var overlayModel = new MapModel(new SnapshotAdapter(),
                    new MapCamera(new LngLat(0, 0), 0), new MapViewport(visibleWidth, visibleHeight, dpi));
                overlayModel.AddOverlay(new MapMarker("semi-transparent", new LngLat(0, 0),
                    new MapOverlayColor(0, 255, 0, 128), 7));
                using var target = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(visibleWidth * dpi),
                    (int)Math.Ceiling(visibleHeight * dpi)), new Vector(96 * dpi, 96 * dpi));
                using var operation = new FrameDrawOperation(lifetime.TryAcquirePresentationReference()!, visible);
                using var overlay = new OverlayDrawOperation(overlayModel.Snapshot);
                using (var context = target.CreateDrawingContext())
                {
                    context.Custom(operation); // Actual worker crop/DrawImage path.
                    context.Custom(overlay);   // Actual independent overlay presentation.
                }
                using var encoded = new MemoryStream();
                target.Save(encoded, PngBitmapEncoderOptions.Default); encoded.Position = 0;
                using var presented = SKBitmap.Decode(encoded)!;
                // Independent synchronous raster: use the original Frame.Render
                // output, an explicit physical source crop, then overlay renderer.
                using var referenceSurface = SKSurface.Create(new SKImageInfo(presented.Width, presented.Height));
                var canvas = referenceSurface.Canvas;
                canvas.Clear(SKColors.Transparent);
                canvas.Scale((float)dpi);
                canvas.ClipRect(SKRect.Create(visibleWidth, visibleHeight));
                canvas.DrawImage(expectedImage,
                    SKRect.Create((float)((width - visibleWidth) * dpi / 2), (float)((height - visibleHeight) * dpi / 2),
                        (float)(visibleWidth * dpi), (float)(visibleHeight * dpi)), SKRect.Create(visibleWidth, visibleHeight));
                using (var borrowed = Mosaica.Rendering.Skia.SkiaRenderSurface.Borrow(canvas,
                    new SizeD(presented.Width, presented.Height), new PhysicalPoint(0, 0), canvasHasDeviceScale: true))
                    SkiaOverlayRenderer.Render(borrowed, new ViewportSnapshot(viewport.Camera,
                        new ViewportMetrics(visible, dpi)), overlayModel.Snapshot);
                canvas.Flush();
                using var referenceImage = referenceSurface.Snapshot();
                using var referencePixels = SKBitmap.FromImage(referenceImage);
                Assert.Equal(referencePixels.Pixels, presented.Pixels);
                Assert.Contains(presented.Pixels, pixel => pixel.Green > pixel.Red && pixel.Alpha > 0 && pixel.Alpha < 255);
            });
        }
        finally { owner.Dispose(); }
        Assert.Equal(0, budget.Used);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("stop")]
    [InlineData("dispose")]
    [InlineData("dpi")]
    [InlineData("resize")]
    [InlineData("shutdown")]
    [InlineData("dispatch-failure")]
    [InlineData("snapshot")]
    [InlineData("content")]
    [InlineData("interaction")]
    public Task B2_SingleWorkerInvalidationKeepsOwnerUntilGenerationEnds(string boundary) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var adapter = control.CreatePresentationAdapterForTesting();
            var dispatcher = boundary is "shutdown" or "dispatch-failure"
                ? new PairTestDispatcher { Reject = boundary == "dispatch-failure" } : null;
            if (dispatcher is not null) control.SeparatedDispatcher = dispatcher;
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
            Func<bool>? invalidate = null;
            adapter.SessionForTesting.RuntimeInvalidationCreatedForTesting = callback => invalidate = callback;
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? worker = null;
            var dragPressed = false;
            void BlockSingle(AcceptedFrameLifetime lifetime)
            {
                if (entered.TrySetResult(lifetime) && !release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            if (boundary is not ("dpi" or "resize")) control.BeforeSingleGenerationForTesting = BlockSingle;
            window.Show();
            try
            {
                model.SetContent(CreatePixelContent("single-lifecycle", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                if (boundary is "dpi" or "resize")
                    model.AddOverlay(new MapMarker("single-lifecycle-overlay", new LngLat(80, 0), new MapOverlayColor(0, 255, 0, 255)));
                await model.StartAsync();
                if (boundary is "dpi" or "resize")
                {
                    await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.AdapterFrameIdentityForTesting?.IsComplete == true; });
                    control.BeforeSingleGenerationForTesting = BlockSingle;
                    Assert.True(invalidate!());
                }
                await Eventually(() => { using var image = window.CaptureRenderedFrame(); return entered.Task.IsCompleted; });
                var lifetime = await entered.Task;
                worker = control.SeparatedFrameTaskForTesting;
                var references = lifetime.ReferenceCountForTesting;
                for (var i = 0; i < 3; i++) { control.InvalidateVisual(); using var image = window.CaptureRenderedFrame(); }
                Assert.Same(worker, control.SeparatedFrameTaskForTesting);
                Assert.Equal(references, lifetime.ReferenceCountForTesting);
                if (boundary is "dpi" or "resize")
                {
                    // Isolate the final adoption guard from the independent
                    // invalidation raised by a real viewport input below.
                    var pending = typeof(MapControl).GetField("_separatedFrameWork", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
                    var current = typeof(MapControl).GetMethod("IsSeparatedWorkCurrent", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    Assert.True((bool)current.Invoke(control, [pending])!);
                    var field = pending.GetType().GetField(boundary == "dpi" ? "<Scale>k__BackingField" : "<Bounds>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var original = field.GetValue(pending);
                    field.SetValue(pending, boundary == "dpi" ? (object)9d : new Size(17, 19));
                    Assert.False((bool)current.Invoke(control, [pending])!);
                    field.SetValue(pending, original);
                    var candidateField = pending.GetType().GetField("<Candidate>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var candidate = (AdapterFrameCandidate)candidateField.GetValue(pending)!;
                    candidateField.SetValue(pending, candidate with
                    {
                        Identity = candidate.Identity with { InvalidationSequence = candidate.Identity.InvalidationSequence + 1 }
                    });
                    Assert.False((bool)current.Invoke(control, [pending])!);
                    candidateField.SetValue(pending, candidate);
                }
                if (boundary == "stop") await model.StopAsync();
                else if (boundary == "dispose") await control.DisposeAsync();
                else if (boundary == "dpi") window.SetRenderScaling(1.5);
                else if (boundary == "resize") { window.Width = 300; window.UpdateLayout(); }
                else if (boundary == "shutdown") dispatcher!.Stop();
                else if (boundary == "snapshot") model.SetCamera(new MapCamera(new LngLat(0.1, 0), 1));
                else if (boundary == "content") model.SetContent(CreatePixelContent("single-replacement", "#0000ff", "new-credit", PixelLineTileAtY(0)).Content);
                else if (boundary == "interaction")
                {
                    dragPressed = true;
                    window.MouseDown(new Point(160, 160), MouseButton.Left);
                    window.MouseMove(new Point(180, 160));
                }
                using (var image = window.CaptureRenderedFrame()) { }
                Assert.False(lifetime.IsFrameDisposedForTesting);
                release.Set();
                await worker!.WaitAsync(TimeSpan.FromSeconds(5));
                if (dragPressed)
                {
                    dragPressed = false;
                    window.MouseUp(new Point(180, 160), MouseButton.Left);
                }
                await Eventually(() => { using var image = window.CaptureRenderedFrame(); return lifetime.IsFrameDisposedForTesting; });
                Assert.NotSame(lifetime, control.AdapterFrameLifetimeForTesting);
                Assert.Equal(1, lifetime.BaseDisposeCountForTesting);
            }
            finally
            {
                release.Set();
                if (worker is not null) await worker.WaitAsync(TimeSpan.FromSeconds(5));
                if (dragPressed) window.MouseUp(new Point(180, 160), MouseButton.Left);
                await model.DisposeAsync();
                await control.DisposeAsync();
                await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.SeparatedPixelsForTesting == 0; });
                window.Close();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task B2_SingleWorkerDoesNotBlockCompositorOrPointerAndStaleResultIsRetired() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<AcceptedFrameLifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? worker = null;
            AcceptedFrameLifetime? blocked = null;
            window.Show();
            try
            {
                model.SetContent(CreatePixelContent("single-worker-follow", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                model.AddOverlay(new MapMarker("force-single", new LngLat(80, 0), new MapOverlayColor(0, 255, 0, 255)));
                await model.StartAsync();
                await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.AdapterFrameIdentityForTesting?.IsComplete == true; });
                var old = control.AdapterFrameIdentityForTesting;
                control.BeforeSingleGenerationForTesting = lifetime =>
                {
                    if (!entered.TrySetResult(lifetime)) return;
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                };
                model.SetCamera(new MapCamera(new LngLat(0.01, 0), 1));
                await Eventually(() => { using var image = window.CaptureRenderedFrame(); return entered.Task.IsCompleted; });
                blocked = await entered.Task;
                worker = control.SeparatedFrameTaskForTesting;
                Assert.False(blocked.IsSeparated);
                Assert.False(blocked.HasReadyImages);
                window.MouseDown(new Point(160, 160), MouseButton.Left);
                window.MouseMove(new Point(160, 200));
                await Eventually(() => model.Snapshot.Camera.Center != new LngLat(0, 0));
                using var capture = window.CaptureRenderedFrame();
                Assert.NotNull(capture);
                Assert.Equal(old, control.AdapterFrameIdentityForTesting);
                Assert.False(worker!.IsCompleted);
                // This is a real compositor capture, not just a camera-state assertion.
                using var bytes = new MemoryStream();
                capture!.Save(bytes, global::Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                bytes.Position = 0;
                using var pixels = SKBitmap.Decode(bytes);
                var redRows = Enumerable.Range(0, pixels.Height).Where(y =>
                { var color = pixels.GetPixel(160, y); return color.Red > 200 && color.Green < 100 && color.Blue < 100; }).ToArray();
                Assert.Contains(200, redRows);
                window.MouseUp(new Point(160, 200), MouseButton.Left);
                release.Set();
                await worker.WaitAsync(TimeSpan.FromSeconds(5));
                await Eventually(() => { using var image = window.CaptureRenderedFrame(); return blocked.IsFrameDisposedForTesting; });
                Assert.NotSame(blocked, control.AdapterFrameLifetimeForTesting);
            }
            finally
            {
                release.Set();
                if (worker is not null) await worker.WaitAsync(TimeSpan.FromSeconds(5));
                await model.DisposeAsync();
                await control.DisposeAsync();
                await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.SeparatedPixelsForTesting == 0; });
                window.Close();
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task B2_CapacityRejectedPreservesOldImageAndNotifies(bool oldImage) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 1), new MapViewport(320, 320, 1));
            window.Show();
            try
            {
                model.SetContent(CreatePixelContent("single-capacity", "#ff0000", "credit", PixelLineTileAtY(0)).Content);
                var budgetField = typeof(MapControl).GetField("_separatedImageBudget", BindingFlags.Instance | BindingFlags.NonPublic)!;
                if (!oldImage) budgetField.SetValue(control, new RetainedImageBudget(1));
                await model.StartAsync();
                AcceptedFrameLifetime? old = null;
                if (oldImage)
                {
                    await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.AdapterFrameIdentityForTesting?.IsComplete == true; });
                    old = control.AdapterFrameLifetimeForTesting;
                    var budget = (RetainedImageBudget)budgetField.GetValue(control)!;
                    // Preserve the accepted reservation on the same ledger.
                    var pixels = old!.ImageReservation!.Pixels;
                    typeof(RetainedImageBudget).GetField("<Limit>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(budget, 3 * pixels - 1);
                    model.AddOverlay(new MapMarker("force-single", new LngLat(80, 0), new MapOverlayColor(0, 255, 0, 255)));
                    model.SetCamera(new MapCamera(new LngLat(0, 0), 1.1));
                }
                var notified = 0;
                control.ImageGenerationStateChanged += (_, _) => notified++;
                await Eventually(() => { using var image = window.CaptureRenderedFrame(); return control.ImageGenerationStatus == ImageGenerationState.CapacityRejected; });
                Assert.Equal(oldImage, control.ImageGenerationHasOldImage);
                Assert.Contains(oldImage ? "showing previous image" : "no previous image", control.ImageGenerationSummary);
                Assert.Same(old, control.AdapterFrameLifetimeForTesting);
                Assert.True(notified > 0);
                Assert.False(control.SeparatedFramePendingForTesting);
            }
            finally { await model.DisposeAsync(); await control.DisposeAsync(); window.Close(); }
        });
}
