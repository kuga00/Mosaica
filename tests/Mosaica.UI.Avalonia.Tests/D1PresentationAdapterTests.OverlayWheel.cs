using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("ready")]
    [InlineData("apply")]
    [InlineData("occupied")]
    public Task ExternalOverlayWheelDrawsTheFinalInputWithoutSynchronousAcquisition(string timing) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(default, 2), new MapViewport(320, 320, 1));
            using var releasePrior = new ManualResetEventSlim();
            using var releaseFinal = new ManualResetEventSlim();
            var priorWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finalWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var applyWake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var previousInvalidateObserver = MapControl.InvalidateVisualObserverForTesting;
            var uiThread = Environment.CurrentManagedThreadId;
            var synchronous = 0;
            var insideApply = false;
            var exercisedApply = false;
            var observeApplyWake = false;
            var sawAppliedInvalidate = false;
            var acquired = 0;
            ulong finalInput = 0;
            var lastDrawField = typeof(PresentationHandler).GetField("_lastHitDraw",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            try
            {
                model.AddOverlay(new MapMarker("external", default, new MapOverlayColor(244, 222, 30, 255), diameter: 18));
                model.SetContent(CreatePixelContent("external-wheel", "#ff0000", "external wheel credit").Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    Capture();
                    return control.CompositionPacketForTesting is { } packet
                        && control.AdapterFrameIdentityForTesting is { IsComplete: true }
                        && LastDraw() == packet.Stamp;
                });
                var before = control.CompositionPacketForTesting!;
                Assert.Null(control.StyleEntryModelForTesting);
                AssertNoHitEvidence(before);
                finalInput = adapter.InputSequenceForTesting + (timing == "occupied" ? 2u : 1u);
                adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () =>
                {
                    if (insideApply || (adapter.SnapshotForTesting?.InputOriginSequence == finalInput
                        && control.CompositionPacketForTesting?.CompleteFrameInput != finalInput))
                        synchronous++;
                };
                control.WheelCandidateBuiltForTesting = _ =>
                {
                    Assert.NotEqual(uiThread, Environment.CurrentManagedThreadId);
                    var first = Interlocked.Increment(ref acquired) == 1;
                    if (first && timing == "occupied")
                    {
                        priorWorker.TrySetResult();
                        if (!releasePrior.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("prior wheel worker");
                    }
                    else
                    {
                        finalWorker.TrySetResult();
                        if (!releaseFinal.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("final wheel worker");
                    }
                };
                if (timing == "apply")
                {
                    MapControl.InvalidateVisualObserverForTesting = () =>
                    {
                        previousInvalidateObserver?.Invoke();
                        if (observeApplyWake && adapter.GetAcquisitionRequest()?.Snapshot.InputOriginSequence == finalInput)
                            sawAppliedInvalidate = true;
                    };
                    adapter.BeforeApplyOnUiForTesting = snapshot =>
                    {
                        if (snapshot.InputOriginSequence != finalInput) return;
                        exercisedApply = insideApply = true;
                        try
                        {
                            Assert.Null(adapter.GetAcquisitionRequest());
                            using var image = new RenderTargetBitmap(new PixelSize(320, 320));
                            using (var context = image.CreateDrawingContext()) control.Render(context);
                            Assert.Same(before.Images, control.CompositionPacketForTesting!.Images);
                            observeApplyWake = true;
                            // Inspect synchronous Apply completion before normal-priority
                            // frame notifications or any test-driven render tick.
                            Dispatcher.UIThread.Post(() =>
                            {
                                observeApplyWake = false;
                                applyWake.TrySetResult(sawAppliedInvalidate);
                            }, DispatcherPriority.Send);
                        }
                        finally { insideApply = false; }
                    };
                }
                if (timing == "occupied")
                {
                    Assert.True(control.ApplyWheelForTesting(1, new Point(160, 160)));
                    await Eventually(() =>
                    {
                        Capture();
                        return priorWorker.Task.IsCompleted;
                    });
                }
                Assert.True(control.ApplyWheelForTesting(1, new Point(160, 160)));
                Assert.Equal(finalInput, model.Snapshot.InputOriginSequence);
                var finalCamera = model.Snapshot.Camera;
                var retained = control.CompositionPacketForTesting!;
                Assert.Same(before.Images, retained.Images);
                Assert.Equal(before.Position, retained.Position);
                AssertNoHitEvidence(retained);
                if (timing == "occupied")
                {
                    Capture();
                    Assert.False(finalWorker.Task.IsCompleted);
                    Assert.Equal(1, Volatile.Read(ref acquired));
                    Assert.Equal(retained.Stamp, LastDraw());
                    await Eventually(() => !adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                    var beforeReleaseWake = control.InvalidateRequestCount;
                    releasePrior.Set();
                    // Require an invalidate request from slot release before
                    // allowing the test to tick the headless renderer.
                    using var releaseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    while (control.InvalidateRequestCount == beforeReleaseWake && !releaseTimeout.IsCancellationRequested)
                        await Task.Delay(10);
                    Assert.True(control.InvalidateRequestCount > beforeReleaseWake,
                        "Releasing the prior worker must request a redraw before a headless tick.");
                }
                if (timing == "apply")
                    Assert.True(await applyWake.Task.WaitAsync(TimeSpan.FromSeconds(5)),
                        "Completing Apply must request a redraw before a headless tick.");
                await Eventually(() =>
                {
                    Capture(); // drain the normal headless rendering; no manual invalidate
                    Assert.Equal(0, synchronous); // (a)
                    return finalWorker.Task.IsCompleted;
                });
                Assert.Equal(timing == "apply", exercisedApply);
                Assert.Equal(retained.Stamp, LastDraw()); // (b)
                Assert.Same(before.Images, control.CompositionPacketForTesting!.Images);
                releaseFinal.Set();
                var completed = false;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!timeout.IsCancellationRequested)
                {
                    Capture();
                    Assert.Equal(0, synchronous);
                    if (control.CompositionPacketForTesting is { } p
                        && p.CompleteFrameInput == finalInput && LastDraw() == p.Stamp)
                    {
                        completed = true;
                        break;
                    }
                    await Task.Delay(10);
                }
                Assert.True(completed, "(c) The final wheel input never drew its complete frame.");
                var final = control.CompositionPacketForTesting!;
                Assert.NotEqual(retained.Stamp, final.Stamp);
                Assert.Equal(finalCamera, final.Overlay!.Camera);
                Assert.True(control.AdapterFrameIdentityForTesting!.Value.IsComplete);
                AssertNoHitEvidence(final); // (d)
            }
            finally
            {
                observeApplyWake = false;
                MapControl.InvalidateVisualObserverForTesting = previousInvalidateObserver;
                releasePrior.Set();
                releaseFinal.Set();
                adapter.BeforeApplyOnUiForTesting = null;
                adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = null;
                control.WheelCandidateBuiltForTesting = null;
                window.Close();
                await control.DisposeAsync();
            }

            void Capture() { using var frame = window.CaptureRenderedFrame(); }
            PresentationStamp? LastDraw() => (PresentationStamp?)lastDrawField.GetValue(control.CompositionHandlerForTesting);
            void AssertNoHitEvidence(PresentationPacket packet)
            {
                Assert.False(packet.HitTicket?.Supports(packet) == true);
                Assert.Null(control.CompositionHandlerForTesting!.HitEvidence);
            }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public Task ExternalOverlayWheelRecoversFromPreIssueFailure(int failedAttempts) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 320, Height = 320, Content = control };
            window.Show();
            var adapter = control.CreatePresentationAdapterForTesting();
            await using var model = new MapModel(adapter, new MapCamera(default, 2), new MapViewport(320, 320, 1));
            var session = adapter.SessionForTesting;
            var uiThread = Environment.CurrentManagedThreadId;
            using var releaseFirst = new ManualResetEventSlim();
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            var synchronous = 0;
            try
            {
                model.AddOverlay(new MapMarker("fault", default, new MapOverlayColor(244, 222, 30, 255), diameter: 18));
                model.SetContent(CreatePixelContent("external-fault", "#ff0000", "external wheel credit").Content);
                await model.StartAsync();
                await Eventually(() =>
                {
                    Capture();
                    return control.CompositionPacketForTesting is { Overlay.Overlays.Count: 1 }
                        && control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                var before = control.CompositionPacketForTesting!;
                var finalInput = adapter.InputSequenceForTesting + 1;
                adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () =>
                {
                    if (adapter.SnapshotForTesting?.InputOriginSequence == finalInput
                        && control.CompositionPacketForTesting?.CompleteFrameInput != finalInput)
                        synchronous++;
                };
                session.AfterBranchCaptureForTesting = () =>
                {
                    if (Environment.CurrentManagedThreadId == uiThread) return;
                    var attempt = Interlocked.Increment(ref attempts);
                    if (attempt == 1)
                    {
                        first.TrySetResult();
                        if (!releaseFirst.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("first wheel worker");
                    }
                    if (attempt <= failedAttempts) throw new InvalidOperationException("pre-issue wheel frame fault");
                };
                Assert.True(control.ApplyWheelForTesting(1, new Point(160, 160)));
                var finalCamera = model.Snapshot.Camera;
                await Eventually(() => { Capture(); return first.Task.IsCompleted; });
                Assert.Same(before.Images, control.CompositionPacketForTesting!.Images);
                // Drain the notifications already caused by this input. The
                // injected failure has no candidate to hand back and does not
                // notify FrameInvalidated.
                await Eventually(() => !session.IsInvalidationDispatcherRunningForTesting);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                var beforeFailureWake = control.InvalidateRequestCount;
                var ordinary = 0;
                control.OrdinaryCandidateBuiltForTesting = _ => Interlocked.Increment(ref ordinary);
                releaseFirst.Set();
                await Eventually(() => control.InvalidateRequestCount > beforeFailureWake);

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (control.CompositionPacketForTesting?.CompleteFrameInput != finalInput && !timeout.IsCancellationRequested)
                {
                    Capture();
                    await Task.Delay(10);
                }
                Assert.Equal(finalInput, control.CompositionPacketForTesting?.CompleteFrameInput);
                Assert.Equal(finalCamera, control.CompositionPacketForTesting!.Overlay!.Camera);
                // One wheel retry, then the ordinary worker replaces the old synchronous fallback.
                Assert.Equal(failedAttempts + 1, Volatile.Read(ref attempts));
                Assert.Equal(failedAttempts == 2 ? 1 : 0, Volatile.Read(ref ordinary));
                Assert.Equal(0, synchronous);
            }
            finally
            {
                releaseFirst.Set();
                session.AfterBranchCaptureForTesting = null;
                adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = null;
                window.Close();
                await control.DisposeAsync();
            }

            void Capture() { using var frame = window.CaptureRenderedFrame(); }
        });
}
