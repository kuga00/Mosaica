using System.Windows.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Text;
using System.Runtime.ExceptionServices;
using System.Reflection;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using Mosaica.UI.Wpf;
using SkiaSharp;

namespace Mosaica.UI.Wpf.Tests;

public sealed class WpfMapPresentationTests
{
    [Fact]
    public void WheelStepsReachTheRealModelAndKeepThePointUnderTheCursor()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            WpfMapControl? control = null;
            try
            {
                control = new WpfMapControl();
                control.SetContentForTesting(CreateContent());
                var model = control.ModelForTesting;
                model.SetViewport(new MapViewport(320, 200, 1));
                model.SetCamera(new MapCamera(new LngLat(3, 4), 12.09));
                control.AdapterForTesting.SetInputReadyForTesting();
                AwaitOnDispatcher(control.StartForTesting());
                var before = model.Snapshot;
                var sequence = control.InputSequenceForTesting;
                var point = new Point(74, 61);
                var anchor = new ScreenPoint(point.X, point.Y);

                Assert.True(control.ReduceMouseWheelForTesting(point, 40));
                Assert.True(control.ReduceMouseWheelForTesting(point, 40));
                Assert.Equal(sequence, control.InputSequenceForTesting);
                Assert.Same(before, model.Snapshot);
                Assert.True(control.ReduceMouseWheelForTesting(point, 40));
                Assert.Equal(sequence + 1, control.InputSequenceForTesting);
                var after = model.Snapshot;
                Assert.Equal(12.25, after.Camera.Zoom);
                ApplyUntilAcceptedRevision(control, after, after.Revision, 320, 200);
                var oldWorld = Projector(before).Unproject(anchor);
                var newWorld = Projector(after).Unproject(anchor);
                Assert.InRange(Math.Abs(oldWorld.X - newWorld.X), 0, 1e-10);
                Assert.InRange(Math.Abs(oldWorld.Y - newWorld.Y), 0, 1e-10);
                Assert.Null(control.FaultForTesting);

                var adapter = control.AdapterForTesting;
                WpfInputEventBridge? bridge = null;
                var observedCaptureLoss = 0;
                var ownsCapture = false;
                bridge = new WpfInputEventBridge(
                    () => true, () => ownsCapture = true,
                    () =>
                    {
                        if (!ownsCapture) return;
                        ownsCapture = false;
                        observedCaptureLoss++;
                        bridge!.OnCaptureLost();
                    },
                    _ => false, () => model.Snapshot, adapter.RequestCamera, adapter.RequestViewport,
                    exception => ExceptionDispatchInfo.Capture(exception).Throw(),
                    adapter.ReadWheelVersion, adapter.RequestWheelSteps);

                sequence = control.InputSequenceForTesting;
                Assert.True(bridge.OnMouseWheel(point, 60));
                Assert.True(bridge.OnMouseDown(point));
                Assert.True(bridge.OnMouseWheel(point, 72));
                Assert.Equal(sequence, control.InputSequenceForTesting);
                Assert.True(bridge.OnMouseUp());
                Assert.Equal(1, observedCaptureLoss);
                Assert.True(bridge.OnMouseWheel(point, 60));
                Assert.Equal(sequence + 1, control.InputSequenceForTesting);
                Assert.Equal(12.5, model.Snapshot.Camera.Zoom);

                Assert.True(bridge.OnMouseDown(point));
                Assert.True(bridge.OnMouseWheel(point, 72));
                ownsCapture = false;
                bridge.OnCaptureLost();
                Assert.False(bridge.IsDraggingForTesting);
                Assert.True(bridge.OnMouseWheel(point, 60));
                Assert.Equal(sequence + 1, control.InputSequenceForTesting);
                bridge.Dispose();
            }
            catch (Exception exception) { failure = exception; }
            finally
            {
                try { if (control is not null) AwaitOnDispatcher(control.DisposeAsync()); }
                catch (Exception exception) { failure ??= exception; }
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "STA wheel test did not complete.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();

        static ScreenProjector Projector(MapSnapshot snapshot) => new(new ViewportSnapshot(
            new CameraState(WebMercator.Project(snapshot.Camera.Center), snapshot.Camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(snapshot.Viewport.Width, snapshot.Viewport.Height),
                snapshot.Viewport.DeviceScale)));
    }

    [Fact]
    public void A3_RenderIdentityUsesReferenceContentAndOrderedBindingIds()
    {
        var content = CreateContent();
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var first = new WpfMapRenderIdentity(content, [firstId, secondId],
            new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 200, 1), 1, 1);
        var same = new WpfMapRenderIdentity(content, [firstId, secondId],
            new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 200, 1), 1, 1);
        var reordered = new WpfMapRenderIdentity(content, [secondId, firstId],
            new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 200, 1), 1, 1);
        var changedGeneration = new WpfMapRenderIdentity(content, [firstId, secondId],
            new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 200, 1), 2, 1);
        var changedSubmission = new WpfMapRenderIdentity(content, [firstId, secondId],
            new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 200, 1), 1, 2);
        var changedBinding = new WpfMapRenderIdentity(content, [firstId, Guid.NewGuid()],
            new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 200, 1), 1, 1);
        var changedBindingCount = new WpfMapRenderIdentity(content, [firstId],
            new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 200, 1), 1, 1);
        var changedViewport = new WpfMapRenderIdentity(content, [firstId, secondId],
            new MapCamera(new LngLat(0, 0), 2), new MapViewport(321, 200, 1), 1, 1);
        Assert.True(first.Equals(same));
        Assert.Equal(first.GetHashCode(), same.GetHashCode());
        Assert.False(first.Equals(reordered));
        Assert.False(first.Equals(changedGeneration));
        Assert.False(first.Equals(changedSubmission));
        Assert.False(first.Equals(changedBinding));
        Assert.False(first.Equals(changedBindingCount));
        Assert.False(first.Equals(changedViewport));
    }

    [Fact]
    public void A3_FrameProgressionRejectsStaleAndIncompleteRegressions()
    {
        Assert.True(WpfMapPresentationAdapter.IsFrameProgressionAdmissibleForTesting(
            4, 7, 12, false, 4, 7, sameMapIdentity: true, previousInvalidationSequence: 11,
            previousComplete: false));
        Assert.True(WpfMapPresentationAdapter.IsFrameProgressionAdmissibleForTesting(
            4, 7, 12, true, 4, 7, sameMapIdentity: true, previousInvalidationSequence: 11,
            previousComplete: false));
        Assert.False(WpfMapPresentationAdapter.IsFrameProgressionAdmissibleForTesting(
            4, 7, 11, true, 4, 7, sameMapIdentity: true, previousInvalidationSequence: 11,
            previousComplete: false));
        Assert.False(WpfMapPresentationAdapter.IsFrameProgressionAdmissibleForTesting(
            4, 7, 10, false, 4, 7, sameMapIdentity: true, previousInvalidationSequence: 11,
            previousComplete: true));
        Assert.False(WpfMapPresentationAdapter.IsFrameProgressionAdmissibleForTesting(
            3, 7, 12, true, 4, 7, sameMapIdentity: true, previousInvalidationSequence: 11,
            previousComplete: false));
        Assert.False(WpfMapPresentationAdapter.IsFrameProgressionAdmissibleForTesting(
            4, 6, 12, true, 4, 7, sameMapIdentity: true, previousInvalidationSequence: 11,
            previousComplete: false));
        // A new map identity is compared by its own generation/submission;
        // sequence ordering from the old identity must not reject it.
        Assert.True(WpfMapPresentationAdapter.IsFrameProgressionAdmissibleForTesting(
            5, 8, 1, false, 5, 8, sameMapIdentity: false, previousInvalidationSequence: 99,
            previousComplete: true));
    }

    [Fact]
    public void A3_SubmissionCaptureBarriersRejectPreAndPostUpdateCandidates()
    {
        var contentA = CreateContent();
        var contentB = CreateContent();
        var bindingA = Guid.NewGuid();
        var bindingB = Guid.NewGuid();
        var camera = new MapCamera(new LngLat(0, 0), 2);
        var viewport = new MapViewport(320, 200, 1);
        var stateA = new WpfConfiguredSessionState(
            contentA, generation: 1, submissionRevision: 11,
            visibleSourceIds: ["s"], bindingIds: [bindingA], camera, viewport);
        var captureA = new WpfConfiguredSubmissionCapture(stateA);
        var stateB = new WpfConfiguredSessionState(
            contentB, generation: 2, submissionRevision: 12,
            visibleSourceIds: ["s"], bindingIds: [bindingB], camera, viewport);

        Assert.True(WpfMapPresentationAdapter.IsSubmissionCaptureCurrentForTesting(captureA, stateA));
        // A was captured before the configured state moved to B: the
        // candidate remains self-contained but is rejected at final admission.
        Assert.False(WpfMapPresentationAdapter.IsSubmissionCaptureCurrentForTesting(captureA, stateB));
        // B arrived before an A capture existed: candidate construction must
        // reject the missing capture rather than rebuilding columns from B.
        Assert.False(WpfMapPresentationAdapter.IsSubmissionCaptureCurrentForTesting(null, stateB));

        var visible = new[] { "s" };
        var bindings = new[] { bindingA };
        var copied = new WpfConfiguredSessionState(
            contentA, generation: 1, submissionRevision: 11,
            visible, bindings, camera, viewport);
        visible[0] = "mutated";
        bindings[0] = bindingB;
        Assert.Equal("s", copied.VisibleSourceIds[0]);
        Assert.Equal(bindingA, copied.BindingIds[0]);
        Assert.Equal("s", captureA.VisibleSourceIds[0]);
        Assert.Equal(bindingA, captureA.BindingIds[0]);
    }

    [Fact]
    public void A3_FinalAdmissionComparesEveryCandidateColumn()
    {
        var content = CreateContent();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var state = new WpfConfiguredSessionState(
            content, generation: 3, submissionRevision: 9,
            visibleSourceIds: ["first", "second"],
            bindingIds: [first, second],
            new MapCamera(new LngLat(0, 0), 2),
            new MapViewport(320, 200, 1));
        var capture = new WpfConfiguredSubmissionCapture(state);

        Assert.True(WpfMapPresentationAdapter.AreCandidateColumnsCurrentForTesting(
            ["first", "second"], [first, second], capture, state));
        Assert.False(WpfMapPresentationAdapter.AreCandidateColumnsCurrentForTesting(
            ["first"], [first, second], capture, state));
        Assert.False(WpfMapPresentationAdapter.AreCandidateColumnsCurrentForTesting(
            ["second", "first"], [first, second], capture, state));
        Assert.False(WpfMapPresentationAdapter.AreCandidateColumnsCurrentForTesting(
            ["first", "changed"], [first, second], capture, state));
        Assert.False(WpfMapPresentationAdapter.AreCandidateColumnsCurrentForTesting(
            ["first", "second"], [second, first], capture, state));
    }

    [Fact]
    public void A3_RealAdmissionRejectsInjectedCountOrderAndValueMismatches()
    {
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            WpfMapControl? control = null;
            try
            {
                control = new WpfMapControl();
                var content = CreateTwoSourceContent();
                control.SetContentForTesting(content);
                var model = control.ModelForTesting;
                model.SetViewport(new MapViewport(320, 200, 1));
                ApplyUntilAccepted(control, CreateRunningSnapshot(
                    1,
                    content,
                    new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(320, 200, 1),
                    ["s", "t"]));
                var adapter = control.AdapterForTesting;
                var oldAccepted = adapter.AcceptedForTesting;
                Assert.NotNull(oldAccepted);
                var configured = adapter.ConfiguredSessionStateForTesting;
                Assert.NotNull(configured);
                var visible = configured!.VisibleSourceIds.ToArray();
                var bindings = configured.BindingIds.ToArray();
                var commits = 0;
                control.PresentationCommittedForTesting += _ => commits++;

                var mutations = new Action<WpfFrameCandidate>[]
                {
                    candidate => candidate.OverrideColumnsForTesting(["s"], bindings),
                    candidate => candidate.OverrideColumnsForTesting(["t", "s"], [bindings[1], bindings[0]]),
                    candidate => candidate.OverrideColumnsForTesting(["s", "changed"], bindings),
                    candidate => candidate.OverrideColumnsForTesting(visible, [bindings[0], Guid.NewGuid()]),
                };
                var revision = 2UL;
                foreach (var mutation in mutations)
                {
                    WpfMapPresentationAdapter.CandidateMutationForTesting = mutation;
                    try
                    {
                        adapter.ApplyAsync(CreateRunningSnapshot(
                            revision++,
                            content,
                            new MapCamera(new LngLat((double)revision, 0), 2),
                            new MapViewport(320, 200, 1),
                            ["s", "t"]),
                            CancellationToken.None).GetAwaiter().GetResult();
                    }
                    finally
                    {
                        WpfMapPresentationAdapter.CandidateMutationForTesting = null;
                    }
                    Assert.Same(oldAccepted, adapter.AcceptedForTesting);
                    Assert.Equal(0, commits);
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                WpfMapPresentationAdapter.CandidateMutationForTesting = null;
                try { control?.AdapterForTesting.DisposeAsync().GetAwaiter().GetResult(); }
                catch (Exception exception) { failure ??= exception; }
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = "Mosaica WPF real candidate column admission test",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(15)), "STA WPF candidate admission test did not complete.");
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public async Task A3_ConfiguredStateAndCaptureRemainSingleCurrentAcrossABCMultipleSubmissions()
    {
        var adapter = new WpfMapPresentationAdapter(Dispatcher.CurrentDispatcher);
        adapter.SetInputReadyForTesting();
        try
        {
            var contentA = CreateContent();
            var contentB = CreateContent();
            var contentC = CreateContent();
            var snapshots = new[]
            {
                CreateRunningSnapshot(1, contentA, new MapCamera(new LngLat(0, 0), 2), new MapViewport(320, 200, 1)),
                CreateRunningSnapshot(2, contentB, new MapCamera(new LngLat(1, 1), 3), new MapViewport(321, 201, 1.25)),
                CreateRunningSnapshot(3, contentC, new MapCamera(new LngLat(2, 2), 4), new MapViewport(322, 202, 2)),
            };

            foreach (var snapshot in snapshots)
            {
                await adapter.ApplyAsync(snapshot, CancellationToken.None);
                Assert.InRange(adapter.SubmissionCaptureCountForTesting, 0, 1);
                var configured = adapter.ConfiguredSessionStateForTesting;
                Assert.NotNull(configured);
                Assert.Same(snapshot.Content, configured!.Content);
                Assert.Equal(snapshot.Camera, configured.Camera);
                Assert.Equal(snapshot.Viewport, configured.Viewport);
                Assert.Equal(snapshot.VisibleSourceIds, configured.VisibleSourceIds);
            }

            for (var index = 0; index < 32; index++)
            {
                var snapshot = CreateRunningSnapshot(
                    (ulong)(10 + index),
                    contentC,
                    new MapCamera(new LngLat(index / 10d, -index / 10d), 5 + index % 3),
                    new MapViewport(330 + index, 210 + index, 1 + index % 2));
                await adapter.ApplyAsync(snapshot, CancellationToken.None);
                Assert.InRange(adapter.SubmissionCaptureCountForTesting, 0, 1);
                Assert.NotNull(adapter.ConfiguredSessionStateForTesting);
                Assert.Same(contentC, adapter.ConfiguredSessionStateForTesting!.Content);
            }

            Assert.Equal(3, adapter.SetContentCountForTesting);
            Assert.Equal(1, adapter.StartCountForTesting);
            Assert.InRange(adapter.SubmissionCaptureCountForTesting, 0, 1);
            Assert.Equal(contentC, adapter.ConfiguredSessionStateForTesting!.Content);
            Assert.Equal(new MapViewport(361, 241, 2), adapter.ConfiguredSessionStateForTesting.Viewport);
        }
        finally
        {
            await adapter.DisposeAsync();
        }
    }

    [Fact]
    public async Task A7_DisposeIsIdempotentAndCompletesOnDispatcher()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var adapter = new WpfMapPresentationAdapter(dispatcher);
        var first = adapter.DisposeAsync().AsTask();
        var second = adapter.DisposeAsync().AsTask();
        await Task.WhenAll(first, second);
        Assert.True(adapter.DisposeCompletionForTesting.IsCompleted);
        Assert.Equal(1, adapter.DisposeExecutionCountForTesting);
        Assert.False(adapter.RequestViewport(new MapViewport(10, 10, 1)));
    }

    [Fact]
    public void A7_CameraCallbackMayReenterDisposeWithoutDeadlock()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var adapter = new WpfMapPresentationAdapter(dispatcher);
        adapter.SetInputReadyForTesting();
        var callbackCount = 0;
        var callbackRanOutsideGate = true;
        adapter.CameraRequested += (_, _) =>
        {
            callbackCount++;
            callbackRanOutsideGate &= !adapter.IsGateEnteredForTesting;
            adapter.DisposeAsync().GetAwaiter().GetResult();
        };
        Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(1, 1), 2)));
        Assert.Equal(1, callbackCount);
        Assert.True(callbackRanOutsideGate);
        Assert.True(adapter.DisposeCompletionForTesting.IsCompleted);
        Assert.Equal(1, adapter.DisposeExecutionCountForTesting);
    }

    [Fact]
    public async Task A6_UnresolvedSnapshotDoesNotReachTheWpfAdapter()
    {
        var adapter = new WpfMapPresentationAdapter(Dispatcher.CurrentDispatcher);
        try
        {
            var unresolved = CreateUnresolvedSnapshot();
            Assert.Null(unresolved.Content);
            await adapter.ApplyAsync(unresolved, CancellationToken.None);
            Assert.Null(adapter.AcceptedForTesting);
            Assert.True(adapter.IsStoppedForTesting);
        }
        finally
        {
            await adapter.DisposeAsync();
        }
    }

    [Fact]
    public void A6_DefensiveUnresolvedSnapshotPreservesAcceptedTupleAndStopsAdapter()
    {
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            WpfMapControl? control = null;
            try
            {
                control = new WpfMapControl();
                control.SetContentForTesting(CreateContent());
                var model = control.ModelForTesting;
                model.SetViewport(new MapViewport(320, 200, 1));
                ApplyUntilAccepted(control, AsRunning(model.Snapshot));
                var accepted = control.AdapterForTesting.AcceptedForTesting;
                Assert.NotNull(accepted);
                var acceptedBitmap = accepted!.Bitmap;

                control.AdapterForTesting.StopAsync(CancellationToken.None)
                    .GetAwaiter().GetResult();
                control.AdapterForTesting.ApplyAsync(CreateUnresolvedSnapshot(3), CancellationToken.None)
                    .GetAwaiter().GetResult();

                Assert.Same(accepted, control.AdapterForTesting.AcceptedForTesting);
                Assert.Same(acceptedBitmap, control.AdapterForTesting.AcceptedForTesting!.Bitmap);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                try { control?.AdapterForTesting.DisposeAsync().GetAwaiter().GetResult(); }
                catch (Exception exception) { failure ??= exception; }
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = "Mosaica WPF unresolved snapshot test",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(10)), "STA WPF test did not complete.");
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void A6_MapModelRejectsUnresolvedContentBeforeAdapterAndPreservesAcceptedTuple()
    {
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            WpfMapControl? control = null;
            try
            {
                control = new WpfMapControl();
                control.SetContentForTesting(CreateContent());
                var model = control.ModelForTesting;
                model.SetViewport(new MapViewport(320, 200, 1));
                ApplyUntilAccepted(control, AsRunning(model.Snapshot));

                var adapter = control.AdapterForTesting;
                var accepted = adapter.AcceptedForTesting;
                Assert.NotNull(accepted);
                var acceptedBase = accepted.BaseMap;
                var acceptedPresentation = accepted.Presentation;
                var acceptedLayout = accepted.AttributionLayout;
                var acceptedIdentity = accepted.Identity;
                var acceptedRevision = accepted.Revision;
                var setContentCount = adapter.SetContentCountForTesting;
                var startCount = adapter.StartCountForTesting;
                var frameAcquireCount = adapter.FrameAcquireCountForTesting;
                var captureCount = adapter.SubmissionCaptureCountForTesting;
                var beforeSnapshot = model.Snapshot;

                var exception = Assert.Throws<InvalidOperationException>(() =>
                    model.SetContent(CreateUnresolvedContent()));
                Assert.Contains("Attribution policy rejected", exception.Message, StringComparison.Ordinal);

                Assert.Same(accepted, adapter.AcceptedForTesting);
                Assert.Same(acceptedBase, adapter.AcceptedForTesting!.BaseMap);
                Assert.Same(acceptedPresentation, adapter.AcceptedForTesting.Presentation);
                Assert.Same(acceptedLayout, adapter.AcceptedForTesting.AttributionLayout);
                Assert.Same(acceptedIdentity, adapter.AcceptedForTesting.Identity);
                Assert.Equal(acceptedRevision, adapter.AcceptedForTesting.Revision);
                Assert.Equal(setContentCount, adapter.SetContentCountForTesting);
                Assert.Equal(startCount, adapter.StartCountForTesting);
                Assert.Equal(frameAcquireCount, adapter.FrameAcquireCountForTesting);
                Assert.Equal(captureCount, adapter.SubmissionCaptureCountForTesting);
                Assert.Same(beforeSnapshot, model.Snapshot);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                try { control?.AdapterForTesting.DisposeAsync().GetAwaiter().GetResult(); }
                catch (Exception exception) { failure ??= exception; }
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = "Mosaica WPF unresolved MapModel boundary test",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(15)), "STA WPF MapModel boundary test did not complete.");
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void A6_AttributionLayoutFailurePreservesAcceptedTuple()
    {
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            WpfMapControl? control = null;
            try
            {
                control = new WpfMapControl();
                control.SetContentForTesting(CreateContent());
                var model = control.ModelForTesting;
                model.SetViewport(new MapViewport(320, 200, 1));
                ApplyUntilAccepted(control, AsRunning(model.Snapshot));
                var adapter = control.AdapterForTesting;
                var oldAccepted = adapter.AcceptedForTesting;
                Assert.NotNull(oldAccepted);
                var oldBase = oldAccepted.BaseMap;
                var oldPresentation = oldAccepted.Presentation;
                var oldLayout = oldAccepted.AttributionLayout;
                var oldIdentity = oldAccepted.Identity;
                var commits = 0;
                control.PresentationCommittedForTesting += _ => commits++;
                var next = CreateRunningSnapshot(
                    oldAccepted.Revision + 1,
                    model.Snapshot.Content!,
                    new MapCamera(new LngLat(2, 2), 3),
                    new MapViewport(321, 201, 1));

                adapter.AttributionLayoutFactoryForTesting = (_, _) =>
                    throw new InvalidOperationException("layout failure");
                try
                {
                    adapter.ApplyAsync(next, CancellationToken.None).GetAwaiter().GetResult();
                }
                finally
                {
                    adapter.AttributionLayoutFactoryForTesting = null;
                }

                Assert.Same(oldAccepted, adapter.AcceptedForTesting);
                Assert.Same(oldBase, adapter.AcceptedForTesting!.BaseMap);
                Assert.Same(oldPresentation, adapter.AcceptedForTesting.Presentation);
                Assert.Same(oldLayout, adapter.AcceptedForTesting.AttributionLayout);
                Assert.Same(oldIdentity, adapter.AcceptedForTesting.Identity);
                Assert.Equal(oldAccepted.Revision, adapter.AcceptedForTesting.Revision);
                Assert.Equal(0, commits);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                try { control?.AdapterForTesting.DisposeAsync().GetAwaiter().GetResult(); }
                catch (Exception exception) { failure ??= exception; }
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = "Mosaica WPF attribution layout failure test",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(15)), "STA WPF layout failure test did not complete.");
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void A6_P9_2_PendingContentRetainsAcceptedAtomicTupleUntilReplacement()
    {
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var blocking = new BlockingSource("b");
        var thread = new Thread(() =>
        {
            WpfMapControl? control = null;
            try
            {
                control = new WpfMapControl();
                control.SetContentForTesting(CreateContent("a", "credit-a"));
                var model = control.ModelForTesting;
                model.SetViewport(new MapViewport(320, 200, 1));
                model.AddOverlay(new MapMarker(
                    "a-overlay",
                    new LngLat(0, 0),
                    new MapOverlayColor(220, 40, 40, 255),
                    diameter: 8));
                ApplyUntilAccepted(control, AsRunning(model.Snapshot));

                var old = Assert.IsType<WpfAcceptedPresentation>(control.AdapterForTesting.AcceptedForTesting);
                var oldBase = old.BaseMap;
                var oldPresentation = old.Presentation;
                var oldIdentity = old.Identity;
                var oldSnapshot = old.Snapshot;
                var oldAttribution = old.Attribution;
                var oldLayout = old.AttributionLayout;
                Assert.Equal("a-overlay", Assert.Single(oldSnapshot.Overlays).Id);
                Assert.Equal("credit-a", Assert.Single(oldAttribution.Entries).DisplayText);

                model.SetContent(CreateContent("b", "credit-b", blocking));
                model.ReplaceOverlays([
                    new MapMarker(
                        "b-overlay",
                        new LngLat(1, 1),
                        new MapOverlayColor(40, 40, 220, 255),
                        diameter: 8),
                ]);
                var pending = model.Snapshot;
                control.AdapterForTesting.ApplyAsync(AsRunning(pending), CancellationToken.None)
                    .GetAwaiter().GetResult();
                Assert.True(blocking.Started.Task.Wait(TimeSpan.FromSeconds(5)));

                // B is configured and fetching, but no B candidate exists.
                // The accepted A base, presentation, content identity,
                // attribution and overlay must remain one atomic tuple.
                var retained = Assert.IsType<WpfAcceptedPresentation>(control.AdapterForTesting.AcceptedForTesting);
                Assert.Same(old, retained);
                Assert.Same(oldBase, retained.BaseMap);
                Assert.Same(oldPresentation, retained.Presentation);
                Assert.Same(oldIdentity, retained.Identity);
                Assert.Same(oldSnapshot, retained.Snapshot);
                Assert.Same(oldAttribution, retained.Attribution);
                Assert.Same(oldLayout, retained.AttributionLayout);
                Assert.Equal("a-overlay", Assert.Single(retained.Snapshot.Overlays).Id);
                Assert.Equal("credit-a", Assert.Single(retained.Attribution.Entries).DisplayText);
                Assert.DoesNotContain(retained.Snapshot.Overlays, static overlay => overlay.Id == "b-overlay");

                blocking.Release();
                ApplyUntilAcceptedRevision(control, AsRunning(model.Snapshot), pending.Revision, 320, 200);

                var replacement = Assert.IsType<WpfAcceptedPresentation>(control.AdapterForTesting.AcceptedForTesting);
                Assert.NotSame(old, replacement);
                Assert.NotSame(oldBase, replacement.BaseMap);
                Assert.NotSame(oldPresentation, replacement.Presentation);
                Assert.NotSame(oldIdentity, replacement.Identity);
                Assert.NotSame(oldSnapshot, replacement.Snapshot);
                Assert.NotSame(oldAttribution, replacement.Attribution);
                Assert.NotSame(oldLayout, replacement.AttributionLayout);
                Assert.Equal(pending.Revision, replacement.Revision);
                Assert.Equal("b-overlay", Assert.Single(replacement.Snapshot.Overlays).Id);
                Assert.Equal("credit-b", Assert.Single(replacement.Attribution.Entries).DisplayText);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                blocking.Release();
                try { control?.AdapterForTesting.DisposeAsync().GetAwaiter().GetResult(); }
                catch (Exception exception) { failure ??= exception; }
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = "Mosaica WPF pending atomic tuple test",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(15)), "STA WPF pending tuple test did not complete.");
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void A4_SharedFactoryBoundsAcceptedPairAndCandidateFailure()
    {
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var backend = new PairRecordingBackend();
        var thread = new Thread(() =>
        {
            WpfMapControl? control = null;
            try
            {
                control = new WpfMapControl(() => new WpfSkiaBackBuffer(backend));
                var content = CreateContent();
                control.SetContentForTesting(content);
                var model = control.ModelForTesting;
                model.SetViewport(new MapViewport(320, 200, 1));
                ApplyUntilAccepted(control, AsRunning(model.Snapshot));

                var first = Assert.IsType<WpfAcceptedPresentation>(control.AdapterForTesting.AcceptedForTesting);
                Assert.Equal(2, backend.OwnedCount);
                Assert.Equal(0, backend.RetiredCount);
                Assert.Equal(2, backend.PeakOwnedCount);

                var cameraRevision = model.SetCamera(new MapCamera(new LngLat(2, 2), 3));
                var cameraChanged = model.Snapshot;
                Assert.Equal(cameraRevision, cameraChanged.Revision);
                ApplyUntilAcceptedRevision(control, AsRunning(cameraChanged), cameraChanged.Revision, 320, 200);
                var second = Assert.IsType<WpfAcceptedPresentation>(control.AdapterForTesting.AcceptedForTesting);
                Assert.NotSame(first, second);
                Assert.Equal(2, backend.OwnedCount);
                Assert.Equal(2, backend.RetiredCount);
                Assert.InRange(backend.PeakOwnedCount, 2, 4);

                model.AddOverlay(new MapMarker(
                    "pair-overlay",
                    new LngLat(0, 0),
                    new MapOverlayColor(220, 40, 40, 255),
                    diameter: 8));
                var overlaySnapshot = model.Snapshot;
                control.AdapterForTesting.ApplyAsync(AsRunning(overlaySnapshot), CancellationToken.None)
                    .GetAwaiter().GetResult();
                var overlay = Assert.IsType<WpfAcceptedPresentation>(control.AdapterForTesting.AcceptedForTesting);
                Assert.NotSame(second, overlay);
                Assert.Equal(second.Identity, overlay.Identity);
                Assert.Equal(2, backend.OwnedCount);
                Assert.Equal(4, backend.RetiredCount);

                var oldAccepted = overlay;
                control.AdapterForTesting.AttributionLayoutFactoryForTesting = (_, _) =>
                    throw new InvalidOperationException("pair candidate failure");
                try
                {
                    model.AddOverlay(new MapMarker(
                        "pair-failure-overlay",
                        new LngLat(1, 1),
                        new MapOverlayColor(40, 40, 220, 255),
                        diameter: 8));
                    control.AdapterForTesting.ApplyAsync(
                            AsRunning(model.Snapshot),
                            CancellationToken.None)
                        .GetAwaiter().GetResult();
                }
                finally
                {
                    control.AdapterForTesting.AttributionLayoutFactoryForTesting = null;
                }

                Assert.Same(oldAccepted, control.AdapterForTesting.AcceptedForTesting);
                Assert.Equal(2, backend.OwnedCount);
                Assert.Equal(6, backend.RetiredCount);

                control.AdapterForTesting.StopAsync(CancellationToken.None)
                    .GetAwaiter().GetResult();
                Assert.Same(oldAccepted, control.AdapterForTesting.AcceptedForTesting);
                Assert.Equal(2, backend.OwnedCount);

                control.AdapterForTesting.DisposeAsync().GetAwaiter().GetResult();
                Assert.Null(control.AdapterForTesting.AcceptedForTesting);
                Assert.Equal(0, backend.OwnedCount);
                Assert.Equal(8, backend.RetiredCount);
                Assert.Equal(0, backend.DuplicateRetireCount);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                try { control?.AdapterForTesting.DisposeAsync().GetAwaiter().GetResult(); }
                catch (Exception exception) { failure ??= exception; }
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = "Mosaica WPF accepted pair bounds test",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(20)), "STA WPF pair test did not complete.");
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void A4_ControlDisposeClearsAcceptedPairAndRetiresBothResources()
    {
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var backend = new PairRecordingBackend();
        var thread = new Thread(() =>
        {
            WpfMapControl? control = null;
            try
            {
                control = new WpfMapControl(() => new WpfSkiaBackBuffer(backend));
                control.SetContentForTesting(CreateContent());
                var model = control.ModelForTesting;
                model.SetViewport(new MapViewport(320, 200, 1));
                ApplyUntilAccepted(control, AsRunning(model.Snapshot));
                Assert.NotNull(control.AcceptedForTesting);
                Assert.NotNull(control.AdapterForTesting.AcceptedForTesting);
                Assert.Equal(2, backend.OwnedCount);

                AwaitOnDispatcher(control.DisposeAsync());

                Assert.Null(control.AcceptedForTesting);
                Assert.Null(control.AdapterForTesting.AcceptedForTesting);
                Assert.Equal(0, backend.OwnedCount);
                Assert.Equal(2, backend.RetiredCount);
                Assert.Equal(0, backend.DuplicateRetireCount);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                try { if (control is not null) AwaitOnDispatcher(control.DisposeAsync()); }
                catch (Exception exception) { failure ??= exception; }
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = "Mosaica WPF control disposal pair test",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(20)), "STA WPF control disposal test did not complete.");
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void A4_OverlayOnlySnapshotReusesMapIdentityWithoutFrameAcquire()
    {
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                var control = new WpfMapControl();
                try
                {
                    var content = CreateContent();
                    var callbackSawAtomicAcceptedTuple = true;
                    control.PresentationCommittedForTesting += accepted =>
                    {
                        callbackSawAtomicAcceptedTuple &=
                            ReferenceEquals(accepted, control.AdapterForTesting.AcceptedForTesting);
                    };
                    control.SetContentForTesting(content);
                    var model = control.ModelForTesting;
                    model.SetViewport(new MapViewport(320, 200, 1));
                    ApplyUntilAccepted(control, AsRunning(model.Snapshot));
                    Assert.True(callbackSawAtomicAcceptedTuple);
                    var first = control.AdapterForTesting.AcceptedForTesting;
                    Assert.NotNull(first);
                    Assert.Equal(1, control.AdapterForTesting.SetContentCountForTesting);
                    Assert.Equal(1, control.AdapterForTesting.StartCountForTesting);
                    Assert.Equal(1, control.AdapterForTesting.SubmissionCaptureCountForTesting);
                    var firstIdentity = first!.Identity;
                    var firstAcquireCount = control.AdapterForTesting.FrameAcquireCountForTesting;
                    var firstBasePixels = CopyPixels(first.BaseMap.Bitmap);
                    var firstPresentationPixels = CopyPixels(first.Presentation.Bitmap);

                    model.AddOverlay(new MapMarker(
                        "overlay-only",
                        new LngLat(0, 0),
                        new MapOverlayColor(220, 40, 40, 255),
                        diameter: 8));
                    var overlaySnapshot = model.Snapshot;
                    control.AdapterForTesting.ApplyAsync(AsRunning(overlaySnapshot), CancellationToken.None)
                        .GetAwaiter().GetResult();
                    Assert.True(callbackSawAtomicAcceptedTuple);

                    var second = control.AdapterForTesting.AcceptedForTesting;
                    Assert.NotNull(second);
                    Assert.Equal(firstIdentity, second!.Identity);
                    Assert.Equal(overlaySnapshot.Revision, second.Revision);
                    Assert.Equal(firstAcquireCount, control.AdapterForTesting.FrameAcquireCountForTesting);
                    Assert.Equal(1, control.AdapterForTesting.SetContentCountForTesting);
                    Assert.Equal(1, control.AdapterForTesting.StartCountForTesting);
                    Assert.True(firstBasePixels.SequenceEqual(CopyPixels(second.BaseMap.Bitmap)));
                    Assert.False(firstPresentationPixels.SequenceEqual(CopyPixels(second.Presentation.Bitmap)));
                    var overlay = Assert.Single(second.Snapshot.Overlays);
                    Assert.Equal("overlay-only", overlay.Id);
                    Assert.Same(overlay, second.Snapshot.HitTest(new ScreenPoint(160, 100)));
                    Assert.Same(second.Snapshot.Attribution, second.Attribution);

                    control.AdapterForTesting.StopAsync(CancellationToken.None)
                        .GetAwaiter().GetResult();
                    Assert.Equal(1, control.AdapterForTesting.StopCountForTesting);
                    Assert.Equal(0, control.AdapterForTesting.SubmissionCaptureCountForTesting);
                    ApplyUntilAccepted(control, AsRunning(model.Snapshot));
                    Assert.Equal(1, control.AdapterForTesting.SetContentCountForTesting);
                    Assert.Equal(2, control.AdapterForTesting.StartCountForTesting);
                    Assert.Equal(1, control.AdapterForTesting.SubmissionCaptureCountForTesting);
                }
                finally
                {
                    // MapModel.DisposeAsync dispatches adapter disposal from its
                    // worker; this STA fixture intentionally has no Dispatcher
                    // pump, so dispose the adapter directly on its owning STA.
                    control.AdapterForTesting.DisposeAsync().GetAwaiter().GetResult();
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = "Mosaica WPF overlay test",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(10)), "STA WPF test did not complete.");
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    [Fact]
    public void A5_DpiOnlyTransitionsRecreatePhysicalBufferOnceAndKeepAcceptedUntilSwap()
    {
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            WpfMapControl? control = null;
            try
            {
                control = new WpfMapControl();
                var content = CreateContent();
                var adapter = control.AdapterForTesting;
                adapter.SetInputReadyForTesting();

                var viewportRequests = new List<MapViewport>();
                var commitCount = 0;
                adapter.ViewportRequested += (_, args) => viewportRequests.Add(args.Viewport);
                control.PresentationCommittedForTesting += _ => commitCount++;

                var initial = CreateRunningSnapshot(
                    1,
                    content,
                    new MapCamera(new LngLat(0, 0), 2),
                    new MapViewport(320, 200, 1));
                ApplyUntilAcceptedRevision(control, initial, initial.Revision, 320, 200);
                var accepted = adapter.AcceptedForTesting;
                Assert.NotNull(accepted);
                Assert.Equal(320, accepted!.Bitmap!.PixelWidth);
                Assert.Equal(200, accepted.Bitmap.PixelHeight);
                Assert.Equal(1, commitCount);

                var transitions = new[]
                {
                    (OldScale: 1d, NewScale: 1.25d, Width: 400, Height: 250),
                    (OldScale: 1.25d, NewScale: 2d, Width: 640, Height: 400),
                };
                foreach (var transition in transitions)
                {
                    var oldAccepted = adapter.AcceptedForTesting;
                    var requestsBefore = viewportRequests.Count;
                    var commitsBefore = commitCount;
                    Assert.NotNull(oldAccepted);

                    Assert.True(control.ReduceDpiChangedForTesting(
                        transition.OldScale,
                        transition.NewScale,
                        logicalWidth: 320,
                        logicalHeight: 200));
                    Assert.Equal(requestsBefore + 1, viewportRequests.Count);
                    var changed = CreateRunningSnapshot(
                        (ulong)(accepted!.Revision + 1),
                        content,
                        accepted.Identity.Camera,
                        viewportRequests[^1]);
                    Assert.Equal(new MapViewport(320, 200, transition.NewScale), changed.Viewport);
                    // A DPI-only request cannot relabel the accepted tuple.
                    // The old physical buffer remains visible until the new
                    // frame has completed through the adapter.
                    Assert.Same(oldAccepted, adapter.AcceptedForTesting);

                    ApplyUntilAcceptedRevision(
                        control,
                        AsRunning(changed),
                        changed.Revision,
                        transition.Width,
                        transition.Height);
                    var next = adapter.AcceptedForTesting;
                    Assert.NotNull(next);
                    Assert.NotSame(oldAccepted, next);
                    Assert.Equal(transition.Width, next!.Bitmap!.PixelWidth);
                    Assert.Equal(transition.Height, next.Bitmap.PixelHeight);
                    Assert.Equal(commitsBefore + 1, commitCount);

                    Assert.False(control.ReduceDpiChangedForTesting(
                        transition.NewScale,
                        transition.NewScale,
                        logicalWidth: 320,
                        logicalHeight: 200));
                    Assert.Equal(requestsBefore + 1, viewportRequests.Count);
                    accepted = next;
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                try { control?.AdapterForTesting.DisposeAsync().GetAwaiter().GetResult(); }
                catch (Exception exception) { failure ??= exception; }
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = "Mosaica WPF DPI-only test",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(15)), "STA WPF DPI test did not complete.");
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static MapContent CreateContent(
        string id = "s",
        string? attributionText = null,
        IMvtTileSource? sourceOverride = null)
    {
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes($"{{\"version\":8,\"sources\":{{\"{id}\":{{\"type\":\"vector\",\"tiles\":[\"memory://{id}\"]}}}},\"layers\":[{{\"id\":\"test-fill\",\"type\":\"fill\",\"source\":\"{id}\",\"source-layer\":\"{id}\"}}]}}"),
            new StyleBaseLocation("wpf-test"));
        var input = new AttributionDeclarationInput(
            AttributionInputKind.Caller,
            0,
            attributionText is null
                ? AttributionDeclaration.NotRequired("wpf test")
                : AttributionDeclaration.Declared([
                    new AttributionEntry("provider-" + id, attributionText, Array.Empty<AttributionLink>()),
                ]));
        var source = MapSourceBinding.CreateCaller(
            sourceOverride ?? new Source(id), context.Style, id, "wpf-test", AttributionResourceOriginKind.Generated, [input]);
        return new MapContent(
            [source], MapStyleBinding.Create(context.Style, [input]),
             new StyleRuntimeBinding(context, new Resolver()), Array.Empty<MapAssetBinding>(), AttributionPolicy.RequireResolved);
    }

    private static MapContent CreateTwoSourceContent()
    {
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes("{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"memory://s\"]},\"t\":{\"type\":\"vector\",\"tiles\":[\"memory://t\"]}},\"layers\":[{\"id\":\"test-fill-s\",\"type\":\"fill\",\"source\":\"s\",\"source-layer\":\"s\"},{\"id\":\"test-fill-t\",\"type\":\"fill\",\"source\":\"t\",\"source-layer\":\"t\"}]}"),
            new StyleBaseLocation("wpf-two-source-test"));
        var sourceInput = new AttributionDeclarationInput(
            AttributionInputKind.Caller,
            0,
            AttributionDeclaration.NotRequired("wpf two source test"));
        var secondSourceInput = new AttributionDeclarationInput(
            AttributionInputKind.Caller,
            1,
            AttributionDeclaration.NotRequired("wpf two source test"));
        var styleInput = new AttributionDeclarationInput(
            AttributionInputKind.Caller,
            2,
            AttributionDeclaration.NotRequired("wpf two source test"));
        var first = MapSourceBinding.CreateCaller(
            new Source("s"), context.Style, "s", "wpf-two-source-test", AttributionResourceOriginKind.Generated, [sourceInput]);
        var second = MapSourceBinding.CreateCaller(
            new Source("t"), context.Style, "t", "wpf-two-source-test", AttributionResourceOriginKind.Generated, [secondSourceInput]);
        return new MapContent(
            [first, second], MapStyleBinding.Create(context.Style, [styleInput]),
            new StyleRuntimeBinding(context, new Resolver()), Array.Empty<MapAssetBinding>(), AttributionPolicy.RequireResolved);
    }

    private static MapContent CreateUnresolvedContent()
    {
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes("{\"version\":8,\"sources\":{\"s\":{\"type\":\"vector\",\"tiles\":[\"memory://s\"]}},\"layers\":[{\"id\":\"test-fill\",\"type\":\"fill\",\"source\":\"s\",\"source-layer\":\"s\"}]}"),
            new StyleBaseLocation("wpf-unresolved-test"));
        var input = new AttributionDeclarationInput(
            AttributionInputKind.Caller,
            0,
            AttributionDeclaration.Unknown("unresolved attribution"));
        var source = MapSourceBinding.CreateCaller(
            new Source(), context.Style, "s", "wpf-unresolved-test", AttributionResourceOriginKind.Generated, [input]);
        return new MapContent(
            [source], MapStyleBinding.Create(context.Style, [input]),
            new StyleRuntimeBinding(context, new Resolver()), Array.Empty<MapAssetBinding>(), AttributionPolicy.RequireResolved);
    }

    private static byte[] CopyPixels(System.Windows.Media.Imaging.WriteableBitmap? bitmap)
    {
        Assert.NotNull(bitmap);
        var pixels = new byte[bitmap!.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    private static void ApplyUntilAccepted(WpfMapControl control, MapSnapshot snapshot)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            control.AdapterForTesting.ApplyAsync(snapshot, CancellationToken.None)
                .GetAwaiter().GetResult();
            if (control.AdapterForTesting.AcceptedForTesting is not null) return;
            Thread.Sleep(10);
        }
        Assert.NotNull(control.AdapterForTesting.AcceptedForTesting);
    }

    private static void AwaitOnDispatcher(ValueTask operation)
    {
        var task = operation.AsTask();
        if (!task.IsCompleted)
        {
            var frame = new DispatcherFrame();
            _ = task.ContinueWith(
                _ => frame.Continue = false,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
        }
        task.GetAwaiter().GetResult();
    }

    private static void ApplyUntilAcceptedRevision(
        WpfMapControl control,
        MapSnapshot snapshot,
        ulong revision,
        int expectedWidth,
        int expectedHeight)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            control.AdapterForTesting.ApplyAsync(snapshot, CancellationToken.None)
                .GetAwaiter().GetResult();
            var accepted = control.AdapterForTesting.AcceptedForTesting;
            if (accepted?.Revision == revision
                && accepted.Bitmap?.PixelWidth == expectedWidth
                && accepted.Bitmap.PixelHeight == expectedHeight)
                return;
            Thread.Sleep(10);
        }
        var final = control.AdapterForTesting.AcceptedForTesting;
        Assert.NotNull(final);
        Assert.Equal(revision, final!.Revision);
        Assert.Equal(expectedWidth, final.Bitmap!.PixelWidth);
        Assert.Equal(expectedHeight, final.Bitmap.PixelHeight);
    }

    private sealed class PairRecordingBackend : IWpfBitmapBackend
    {
        private readonly HashSet<WpfBitmapResource> _owned = [];

        internal int OwnedCount => _owned.Count;
        internal int PeakOwnedCount { get; private set; }
        internal int RetiredCount { get; private set; }
        internal int DuplicateRetireCount { get; private set; }

        public WpfBitmapResource Create(WpfPhysicalSize size, double dpiScaleX, double dpiScaleY)
        {
            var resource = new WpfBitmapResource(
                new WriteableBitmap(
                    size.Width,
                    size.Height,
                    96 * dpiScaleX,
                    96 * dpiScaleY,
                    System.Windows.Media.PixelFormats.Pbgra32,
                    null),
                size.Width,
                size.Height,
                size.Width * 4);
            _owned.Add(resource);
            PeakOwnedCount = Math.Max(PeakOwnedCount, _owned.Count);
            return resource;
        }

        public void Retire(WpfBitmapResource resource)
        {
            if (_owned.Remove(resource)) RetiredCount++;
            else DuplicateRetireCount++;
        }

        public void Lock(WpfBitmapResource resource) => resource.Bitmap.Lock();
        public IntPtr BackBuffer(WpfBitmapResource resource) => resource.Bitmap.BackBuffer;
        public int BackBufferStride(WpfBitmapResource resource) => resource.Bitmap.BackBufferStride;
        public void Flush(SKCanvas canvas) => canvas.Flush();
        public void AddDirtyRect(WpfBitmapResource resource, Int32Rect rect) => resource.Bitmap.AddDirtyRect(rect);
        public void Unlock(WpfBitmapResource resource) => resource.Bitmap.Unlock();

        public void Copy(WpfBitmapResource source, WpfBitmapResource destination)
        {
            var bytes = checked(source.Width * source.Height * 4);
            var pixels = new byte[bytes];
            source.Bitmap.CopyPixels(pixels, source.Width * 4, 0);
            destination.Bitmap.WritePixels(
                new Int32Rect(0, 0, destination.Width, destination.Height),
                pixels,
                destination.Width * 4,
                0);
        }
    }

    private sealed class Source : IMvtTileSource
    {
        private readonly byte[] _payload;

        internal Source(string id = "s")
        {
            Descriptor = new MvtTileSourceDescriptor(id, new TilePyramidSpec(0, 4, true));
            _payload = BuildTile(id);
        }

        public MvtTileSourceDescriptor Descriptor { get; }
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, _payload));

        private static byte[] BuildTile(string id)
        {
            var geometry = new List<byte>();
            WriteVarint(geometry, 9); WriteVarint(geometry, 200); WriteVarint(geometry, 200);
            WriteVarint(geometry, 19); WriteVarint(geometry, 7792); WriteVarint(geometry, 0);
            WriteVarint(geometry, 0); WriteVarint(geometry, 7792); WriteVarint(geometry, 7791);
            WriteVarint(geometry, 0); WriteVarint(geometry, 15);
            var feature = new List<byte>();
            WriteVarint(feature, 8, 1); WriteVarint(feature, 24, 3); WriteBytes(feature, 34, geometry);
            var layer = new List<byte>();
            WriteVarint(layer, 8, 2); WriteString(layer, 18, id); WriteBytes(layer, 26, feature);
            WriteVarint(layer, 120, 4096);
            var tile = new List<byte>(); WriteBytes(tile, 26, layer); return tile.ToArray();
        }

        private static void WriteString(List<byte> output, uint tag, string value) =>
            WriteBytes(output, tag, Encoding.UTF8.GetBytes(value));
        private static void WriteBytes(List<byte> output, uint tag, IReadOnlyCollection<byte> value)
        {
            WriteVarint(output, tag, (ulong)value.Count); output.AddRange(value);
        }
        private static void WriteVarint(List<byte> output, uint tag, ulong value)
        {
            WriteVarint(output, tag); WriteVarint(output, value);
        }
        private static void WriteVarint(List<byte> output, ulong value)
        {
            while (value >= 0x80) { output.Add((byte)(value | 0x80)); value >>= 7; }
            output.Add((byte)value);
        }
    }

    private sealed class BlockingSource(string id) : IMvtTileSource
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MvtTileSourceDescriptor Descriptor { get; } =
            new(id, new TilePyramidSpec(0, 4, true));

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return MvtFetchResult.FromNoData(tile, NoDataReason.NotFound);
        }

        internal void Release() => _release.TrySetResult();
    }

    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private static MapSnapshot CreateUnresolvedSnapshot(ulong revision = 0)
    {
        var resolution = (AttributionResolution)typeof(AttributionResolution)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single()
            .Invoke([
                AttributionComplianceState.Resolved,
                Array.Empty<AttributionEntry>(),
                Array.Empty<AttributionIssue>(),
                Array.Empty<AttributionResourceKey>()]);
        var attribution = (AttributionSnapshot)typeof(AttributionSnapshot)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single()
            .Invoke([0UL, resolution]);
        return (MapSnapshot)SnapshotFactory()
            .Invoke(null, [
                revision,
                false,
                new MapCamera(new LngLat(0, 0), 0),
                new MapViewport(320, 200, 1),
                null,
                Array.Empty<string>(),
                attribution,
                Array.Empty<MapOverlay>(), null])!;
    }

    private static MapSnapshot AsRunning(MapSnapshot snapshot) =>
        (MapSnapshot)SnapshotFactory()
            .Invoke(null, [
                snapshot.Revision,
                true,
                snapshot.Camera,
                snapshot.Viewport,
                snapshot.Content,
                snapshot.VisibleSourceIds,
                snapshot.Attribution,
                snapshot.Overlays,
                typeof(MapSnapshot).GetProperty("InputOriginSequence", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(snapshot)])!;

    private static MapSnapshot CreateRunningSnapshot(
        ulong revision,
        MapContent content,
        MapCamera camera,
        MapViewport viewport,
        IReadOnlyList<string>? visibleSourceIds = null)
    {
        var resolution = (AttributionResolution)typeof(AttributionResolution)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single()
            .Invoke([
                AttributionComplianceState.Resolved,
                Array.Empty<AttributionEntry>(),
                Array.Empty<AttributionIssue>(),
                Array.Empty<AttributionResourceKey>()]);
        var attribution = (AttributionSnapshot)typeof(AttributionSnapshot)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single()
            .Invoke([revision, resolution]);
        return (MapSnapshot)SnapshotFactory()
            .Invoke(null, [
                revision,
                true,
                camera,
                viewport,
                content,
                 visibleSourceIds ?? new[] { "s" },
                attribution,
                Array.Empty<MapOverlay>(), null])!;
    }

    private static MethodInfo SnapshotFactory() => typeof(MapSnapshot)
        .GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
        .Single(method => method.Name == "Create" && method.GetParameters().Length == 9);

}
