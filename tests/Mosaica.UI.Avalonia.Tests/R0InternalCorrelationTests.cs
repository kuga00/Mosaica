using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Avalonia.Controls;
using Avalonia.Skia;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Hosting.Skia.Tests;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class R0InternalCorrelationTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task InertiaReleasePreSubmitCompositionFailureResolvesReservedInput() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var events = new ConcurrentQueue<R0InternalEvent>();
            await using var f = await StartActiveR0HarnessAsync(events);
            Assert.True(f.Control.HasCompositionPresentationForTesting);
            var single = typeof(MapControl).GetField("_singlePendingInput", BindingFlags.Instance | BindingFlags.NonPublic)!;
            typeof(MapControl).GetField("_compositionPacket", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(f.Control, null);
            var old = f.Model.Snapshot;
            var before = f.Adapter.ReadConditionalCameraStart()!.Value;
            var origin = f.Adapter.InputSequenceForTesting + 1;
            var failure = new InvalidOperationException("injected empty composition send failure");
            var results = new List<HostingInputOriginResult>();
            var failures = 0;
            f.Adapter.BeforeInputOriginResultForTesting = results.Add;
            f.Control.PresentationMessageSinkForTesting = message =>
            {
                if (message.Packet is null && failures == 0)
                {
                    failures++;
                    throw failure;
                }
            };
            try
            {
                var camera = new MapCamera(new LngLat(0.1, 0.1), 4);
                Assert.Same(failure, Assert.Throws<InvalidOperationException>(() =>
                    f.Adapter.RequestConditionalPanRelease(new(before.Version, camera), () => true)));
                Assert.Equal(1, failures);
                Assert.Equal(origin, f.Adapter.InputSequenceForTesting);
                Assert.Equal(old, f.Model.Snapshot);
                Assert.Equal(new HostingInputOriginResult(origin, HostingInputOriginOutcome.Rejected, 0, default, default),
                    Assert.Single(results));
                Assert.False(f.Adapter.HasUnappliedPresentationInput);
                Assert.Equal(0, f.Adapter.PendingR0InputCountForTesting);
                await EventuallyAsync(() => single.GetValue(f.Control) is null);
            }
            finally
            {
                f.Adapter.BeforeInputOriginResultForTesting = null;
                f.Control.PresentationMessageSinkForTesting = null;
            }

            var next = new MapCamera(default, 7);
            Assert.True(f.Adapter.RequestCamera(next));
            Assert.Equal(origin + 1, f.Model.Snapshot.InputOriginSequence);
            await EventuallyAsync(() => f.Adapter.AcceptedRevision == f.Model.Snapshot.Revision);
            await f.Collector.DisposeAsync();
            await f.Collector.ReaderCompletion;
            Assert.Equal(next, Assert.Single(events, value => value.Kind == R0InternalEventKind.CameraCommitted)
                .RequestKey.Camera);
            Assert.Equal(1, f.Collector.Ledger.RequestCorrelationLossCount);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("result-first", 0)]
    [InlineData("apply-first", 0)]
    [InlineData("no-op", 0)]
    [InlineData("version-mismatch", 0)]
    [InlineData("cancelled", 0)]
    [InlineData("tracking-error", 1)]
    public Task InertiaReleaseR0UsesExactOriginsAndDistinguishesRejections(string scenario, int losses) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var events = new ConcurrentQueue<R0InternalEvent>();
            await using var f = await StartActiveR0HarnessAsync(events);
            var before = f.Adapter.ReadConditionalCameraStart()!.Value;
            var origin = f.Adapter.InputSequenceForTesting + 1;
            var camera = scenario == "no-op" ? before.Camera : new MapCamera(new LngLat(0.1, 0.1), 4);
            ulong? earlyRevision = null;
            if (scenario == "apply-first")
                f.Model.BeforeInputOriginNotificationForTesting = result =>
                {
                    if (result.InputSequence != origin || result.Outcome != MapInputOriginOutcome.Changed) return;
                    f.Adapter.ApplyAsync(f.Model.Snapshot, CancellationToken.None).GetAwaiter().GetResult();
                    earlyRevision = f.Adapter.AcceptedRevision;
                };
            if (scenario == "version-mismatch")
                f.Model.BeforeInputGateForTesting = _ => f.Model.SetCamera(new MapCamera(default, 6));
            var result = f.Adapter.RequestConditionalPanRelease(new(before.Version, camera), () =>
            {
                if (scenario == "tracking-error")
                    f.Adapter.DeliverInputOriginResultForTesting(new(origin, HostingInputOriginOutcome.Rejected, 0, default, default));
                return scenario is not ("cancelled" or "tracking-error");
            });
            f.Model.BeforeInputGateForTesting = null;
            f.Model.BeforeInputOriginNotificationForTesting = null;
            var changed = scenario is "apply-first" or "result-first";
            Assert.Equal(scenario switch
            {
                "no-op" => ConditionalCameraOutcome.NoOp,
                "version-mismatch" => ConditionalCameraOutcome.ConditionNotMet,
                "cancelled" or "tracking-error" => (ConditionalCameraOutcome?)null,
                _ => ConditionalCameraOutcome.Applied
            }, result?.Outcome);
            if (scenario == "apply-first") Assert.Equal(result?.Revision, earlyRevision);
            if (scenario == "apply-first") await WaitForQueuedApplyAsync(f.Model);
            if (!changed) Assert.NotEqual(origin, f.Model.Snapshot.InputOriginSequence);
            await EventuallyAsync(() => f.Adapter.AcceptedRevision == f.Model.Snapshot.Revision);
            var independent = new MapCamera(default, 7);
            Assert.True(f.Adapter.RequestCamera(independent));
            await EventuallyAsync(() => f.Adapter.AcceptedRevision == f.Model.Snapshot.Revision);
            await f.Collector.DisposeAsync();
            await f.Collector.ReaderCompletion;
            var commits = events.Where(value => value.Kind == R0InternalEventKind.CameraCommitted).ToArray();
            Assert.Equal(changed ? 2 : 1, commits.Length);
            if (changed) Assert.Equal(camera, commits[0].RequestKey.Camera);
            Assert.Equal(independent, commits[^1].RequestKey.Camera);
            Assert.Equal(losses, f.Collector.Ledger.RequestCorrelationLossCount);
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("result-first")]
    [InlineData("apply-first")]
    [InlineData("zero-step")]
    public Task WheelFallbackUsesActualOriginInEitherOrder(string order) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var events = new ConcurrentQueue<R0InternalEvent>();
            await using var f = await StartActiveR0HarnessAsync(events);
            var external = new MapCamera(new LngLat(3, 4), 12.09);
            var origin = f.Adapter.InputSequenceForTesting + 1;
            var anchor = new ScreenPoint(40, 50);
            f.Model.BeforeInputGateForTesting = _ => f.Model.SetCamera(external);
            ulong? earlyRevision = null;
            if (order == "apply-first")
            {
                f.Model.BeforeInputOriginNotificationForTesting = result =>
                {
                    if (result.InputSequence != origin || result.Outcome != MapInputOriginOutcome.Changed) return;
                    var snapshot = f.Model.Snapshot;
                    f.Adapter.ApplyAsync(snapshot, CancellationToken.None).GetAwaiter().GetResult();
                    earlyRevision = f.Adapter.AcceptedRevision;
                };
            }
            var zero = order == "zero-step";
            var result = f.Adapter.RequestWheelSteps(new(new(2, 0.1), new(zero ? 0 : 1, 0.5),
                f.Adapter.ReadWheelVersion(), anchor));
            f.Model.BeforeInputGateForTesting = null;
            f.Model.BeforeInputOriginNotificationForTesting = null;
            Assert.NotNull(result);
            Assert.False(result.Value.UsedAccumulated);
            Assert.Equal(!zero, result.Value.Changed);
            Assert.Equal(zero ? 12.09 : 12.25, f.Model.Snapshot.Camera.Zoom);
            if (order == "apply-first") Assert.Equal(result.Value.Revision, earlyRevision);
            if (order == "apply-first") await WaitForQueuedApplyAsync(f.Model);
            if (zero) Assert.NotEqual(origin, f.Model.Snapshot.InputOriginSequence);
            await EventuallyAsync(() => f.Adapter.AcceptedRevision == f.Model.Snapshot.Revision);
            var next = f.Adapter.RequestWheelSteps(new(new(1, 0), new(1, 0),
                f.Adapter.ReadWheelVersion(), anchor));
            Assert.True(next is { Changed: true, UsedAccumulated: true });
            await EventuallyAsync(() => f.Adapter.AcceptedRevision == f.Model.Snapshot.Revision);
            await f.Collector.DisposeAsync();
            await f.Collector.ReaderCompletion;
            var commits = events.Where(value => value.Kind == R0InternalEventKind.CameraCommitted).ToArray();
            Assert.Equal(zero ? 1 : 2, commits.Length);
            if (!zero) Assert.Equal(result.Value.Camera, commits[0].RequestKey.Camera);
            Assert.Equal(next!.Value.Camera, commits[^1].RequestKey.Camera);
            Assert.Equal(0, f.Collector.Ledger.RequestCorrelationLossCount);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task OrdinaryRelativeInputCanCommitAheadOfAnUnsettledWheel() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var events = new ConcurrentQueue<R0InternalEvent>();
            await using var f = await StartActiveR0HarnessAsync(events);
            var wheelOrigin = f.Adapter.InputSequenceForTesting + 1;
            var anchor = new ScreenPoint(40, 50);
            f.Model.BeforeInputGateForTesting = sequence =>
            {
                if (sequence == wheelOrigin) Assert.True(f.Adapter.RequestRelativeZoom(0.125, anchor));
            };
            var dropped = f.Adapter.RequestWheelSteps(new(new(2, 0), new(2, 0),
                f.Adapter.ReadWheelVersion(), anchor));
            f.Model.BeforeInputGateForTesting = null;
            Assert.Null(dropped);
            Assert.Equal(wheelOrigin + 1, f.Model.Snapshot.InputOriginSequence);
            Assert.Equal(3.625, f.Model.Snapshot.Camera.Zoom);
            await EventuallyAsync(() => f.Adapter.AcceptedRevision == f.Model.Snapshot.Revision);
            await f.Collector.DisposeAsync();
            await f.Collector.ReaderCompletion;
            var commit = Assert.Single(events, value => value.Kind == R0InternalEventKind.CameraCommitted);
            Assert.Equal(f.Model.Snapshot.Camera, commit.RequestKey.Camera);
        });

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Single_source_deferred_camera_is_keyless_until_matching_refresh_then_uses_its_key()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await using var collector = new R0CorrelationCollector(observed.Enqueue);
        await using var harness = CreateSingleSourceControllerHarness();
        var controller = harness.Controller;
        var cameraA = new MapCamera(new LngLat(0, 0), 2);
        var cameraB = new MapCamera(new LngLat(0.2, 0.1), 2);
        var keyA = CreateSingleSourceKey(51, cameraA);
        var keyB = CreateSingleSourceKey(52, cameraB);

        controller.SetCamera(ToCameraState(cameraA), refreshCoverage: true, collector, keyA);
        await EventuallyAsync(() => observed.Any(value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyA));
        Assert.Single(observed, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyA);
        using var frameA = await AcquireSingleSourceFrameAsync(controller);
        Assert.Equal(keyA, frameA.RequestCorrelationForTesting?.RequestKey);
        await EventuallyAsync(() => observed.Any(value =>
            value.Kind == R0InternalEventKind.FrameAcquired && value.HostingFrame == frameA.HostingFrame));
        var acquiredA = Assert.Single(observed, value =>
            value.Kind == R0InternalEventKind.FrameAcquired && value.HostingFrame == frameA.HostingFrame);
        Assert.Equal(keyA, acquiredA.RequestKey);
        Assert.Equal(0, collector.Ledger.RequestCorrelationLossCount);

        controller.SetCamera(ToCameraState(cameraB), refreshCoverage: false, collector, keyB);
        Assert.True(controller.HasPendingR0CameraRequestForTesting);
        using (var mixed = await AcquireSingleSourceFrameAsync(controller))
        {
            Assert.Null(mixed.RequestCorrelationForTesting);
            Assert.DoesNotContain(observed, value =>
                value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyB);
            Assert.DoesNotContain(observed, value =>
                value.Kind == R0InternalEventKind.FrameAcquired && value.RequestKey == keyB);
        }

        controller.Refresh();
        Assert.False(controller.HasPendingR0CameraRequestForTesting);
        await EventuallyAsync(() => observed.Any(value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyB));
        Assert.Single(observed, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyB);
        using var frameB = await AcquireSingleSourceFrameAsync(controller);
        Assert.Equal(keyB, frameB.RequestCorrelationForTesting?.RequestKey);
        await EventuallyAsync(() => observed.Any(value =>
            value.Kind == R0InternalEventKind.FrameAcquired && value.HostingFrame == frameB.HostingFrame));
        var acquiredB = Assert.Single(observed, value =>
            value.Kind == R0InternalEventKind.FrameAcquired && value.HostingFrame == frameB.HostingFrame);
        Assert.Equal(keyB, acquiredB.RequestKey);

        RenderFrame(frameA);
        Assert.NotNull(frameA.HostingFrame);
        var frameAIdentity = frameA.HostingFrame.Value;
        Assert.Equal(keyA, frameA.RequestCorrelationForTesting?.RequestKey);
        await EventuallyAsync(() => observed.Count(value =>
            value.HostingFrame == frameAIdentity
            && value.Kind is R0InternalEventKind.SkiaDrawStarted or R0InternalEventKind.SkiaDrawCompleted) == 2);
        var lateDrawEvents = observed.Where(value => value.HostingFrame == frameAIdentity
            && value.Kind is R0InternalEventKind.SkiaDrawStarted or R0InternalEventKind.SkiaDrawCompleted
                or R0InternalEventKind.DrawFault).ToArray();
        Assert.Equal(
            new[] { R0InternalEventKind.SkiaDrawStarted, R0InternalEventKind.SkiaDrawCompleted },
            lateDrawEvents.Select(static value => value.Kind).ToArray());
        Assert.All(lateDrawEvents, value =>
        {
            Assert.Equal(keyA, value.RequestKey);
            Assert.Equal(frameA.Generation, value.Generation);
            Assert.Equal(frameA.SubmissionRevision, value.SubmissionRevision);
            Assert.Equal(frameAIdentity.PresentationRevision, value.PresentationRevision);
            Assert.Equal(frameAIdentity, value.HostingFrame);
        });
        Assert.True(collector.Ledger.RequestCorrelationLossCount > 0,
            "The mixed pre-refresh capture must invalidate correlation without changing normal frame acquisition.");
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Single_source_draw_fault_records_captured_frame_and_does_not_emit_completed()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await using var collector = new R0CorrelationCollector(observed.Enqueue);
        await using var harness = CreateSingleSourceControllerHarness();
        var controller = harness.Controller;
        var camera = new MapCamera(new LngLat(0.24, 0.12), 2.5);
        var key = CreateSingleSourceKey(56, camera);

        controller.SetCamera(ToCameraState(camera), refreshCoverage: true, collector, key);
        await EventuallyAsync(() => observed.Any(value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == key));
        using var frame = await AcquireSingleSourceFrameAsync(controller);
        Assert.Equal(key, frame.RequestCorrelationForTesting?.RequestKey);

        var expected = new InvalidOperationException("Injected single-source draw failure.");
        MapFrame.RenderStageObserverForTesting = stage =>
        {
            if (stage == "BeginFrame") throw expected;
        };
        try
        {
            var actual = Assert.Throws<InvalidOperationException>(() => RenderFrame(frame));
            Assert.Same(expected, actual);
        }
        finally
        {
            MapFrame.RenderStageObserverForTesting = null;
        }

        await EventuallyAsync(() => observed.Any(value =>
            value.Kind == R0InternalEventKind.DrawFault && value.HostingFrame == frame.HostingFrame));
        Assert.NotNull(frame.HostingFrame);
        var frameIdentity = frame.HostingFrame.Value;
        var events = observed.Where(value => value.HostingFrame == frame.HostingFrame
            && value.Kind is R0InternalEventKind.SkiaDrawStarted or R0InternalEventKind.SkiaDrawCompleted
                or R0InternalEventKind.DrawFault).ToArray();
        Assert.Single(events, value => value.Kind == R0InternalEventKind.SkiaDrawStarted);
        var fault = Assert.Single(events, value => value.Kind == R0InternalEventKind.DrawFault);
        Assert.DoesNotContain(events, value => value.Kind == R0InternalEventKind.SkiaDrawCompleted);
        Assert.Equal(key, fault.RequestKey);
        Assert.Equal(frame.Generation, fault.Generation);
        Assert.Equal(frame.SubmissionRevision, fault.SubmissionRevision);
        Assert.Equal(frameIdentity.PresentationRevision, fault.PresentationRevision);
        Assert.Equal(frameIdentity, fault.HostingFrame);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Single_source_failed_deferred_submission_returns_keyless_frame_and_preserves_old_frame_key()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await using var collector = new R0CorrelationCollector(observed.Enqueue);
        await using var harness = CreateSingleSourceControllerHarness();
        var controller = harness.Controller;
        var cameraA = new MapCamera(new LngLat(0, 0), 2);
        var cameraB = new MapCamera(new LngLat(0.2, 0.1), 2);
        var keyA = CreateSingleSourceKey(61, cameraA);
        var keyB = CreateSingleSourceKey(62, cameraB);

        controller.SetCamera(ToCameraState(cameraA), refreshCoverage: true, collector, keyA);
        await EventuallyAsync(() => observed.Any(value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyA));
        Assert.Single(observed, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyA);
        using var frameA = await AcquireSingleSourceFrameAsync(controller);
        Assert.Equal(keyA, frameA.RequestCorrelationForTesting?.RequestKey);

        controller.SetCamera(ToCameraState(cameraB), refreshCoverage: false, collector, keyB);
        controller.SessionForTesting.SubmissionFailureForTesting = static () =>
            new InvalidOperationException("Injected single-source submission failure.");
        try
        {
            var failure = Assert.Throws<InvalidOperationException>(() => controller.Refresh());
            Assert.Equal("Injected single-source submission failure.", failure.Message);
        }
        finally
        {
            controller.SessionForTesting.SubmissionFailureForTesting = null;
        }

        Assert.False(controller.HasPendingR0CameraRequestForTesting);
        Assert.DoesNotContain(observed, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyB);
        using (var mixed = await AcquireSingleSourceFrameAsync(controller))
        {
            Assert.Null(mixed.RequestCorrelationForTesting);
            Assert.DoesNotContain(observed, value =>
                value.Kind == R0InternalEventKind.FrameAcquired && value.RequestKey == keyB);
        }

        RenderFrame(frameA);
        Assert.Equal(keyA, frameA.RequestCorrelationForTesting?.RequestKey);
        Assert.True(collector.Ledger.RequestCorrelationLossCount >= 2,
            "The failed B request and mismatched old submission must both invalidate the run.");
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Single_source_without_runtime_binding_correlates_success_and_rejects_mixed_capture()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await using var collector = new R0CorrelationCollector(observed.Enqueue);
        await using var harness = CreateSingleSourceControllerHarness(withRuntimeBinding: false);
        var controller = harness.Controller;
        var cameraA = new MapCamera(new LngLat(0.05, 0), 2);
        var cameraB = new MapCamera(new LngLat(0.15, 0), 2);
        var keyA = CreateSingleSourceKey(66, cameraA);
        var keyB = CreateSingleSourceKey(67, cameraB);

        controller.SetCamera(ToCameraState(cameraA), refreshCoverage: true, collector, keyA);
        await EventuallyAsync(() => observed.Any(value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyA));
        Assert.Single(observed, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyA);
        using var frameA = await AcquireSingleSourceFrameAsync(controller);
        Assert.NotNull(frameA.HostingFrame);
        Assert.Equal(keyA, frameA.RequestCorrelationForTesting?.RequestKey);
        await EventuallyAsync(() => observed.Any(value =>
            value.Kind == R0InternalEventKind.FrameAcquired && value.HostingFrame == frameA.HostingFrame));
        var acquiredA = Assert.Single(observed, value =>
            value.Kind == R0InternalEventKind.FrameAcquired && value.HostingFrame == frameA.HostingFrame);
        Assert.Equal(keyA, acquiredA.RequestKey);
        RenderFrame(frameA);
        Assert.Equal(keyA, frameA.RequestCorrelationForTesting?.RequestKey);
        Assert.Equal(0, collector.Ledger.RequestCorrelationLossCount);

        controller.SetCamera(ToCameraState(cameraB), refreshCoverage: false, collector, keyB);
        using (var mixed = await AcquireSingleSourceFrameAsync(controller))
        {
            Assert.Null(mixed.RequestCorrelationForTesting);
            Assert.NotNull(mixed.HostingFrame);
        }
        Assert.True(collector.Ledger.RequestCorrelationLossCount > 0);
        Assert.DoesNotContain(observed, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyB);

        controller.Refresh();
        await EventuallyAsync(() => observed.Any(value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyB));
        Assert.Single(observed, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyB);
        using var frameB = await AcquireSingleSourceFrameAsync(controller);
        Assert.NotNull(frameB.HostingFrame);
        Assert.Equal(keyB, frameB.RequestCorrelationForTesting?.RequestKey);
        await EventuallyAsync(() => observed.Any(value =>
            value.Kind == R0InternalEventKind.FrameAcquired && value.HostingFrame == frameB.HostingFrame));
        var acquiredB = Assert.Single(observed, value =>
            value.Kind == R0InternalEventKind.FrameAcquired && value.HostingFrame == frameB.HostingFrame);
        Assert.Equal(keyB, acquiredB.RequestKey);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Adapter_accepted_event_follows_owner_commit_and_late_operation_draw_keeps_its_frame_key()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        var presentations = new ConcurrentQueue<FrameDrawOperation>();
        var injectedMeasurementSinkFailure = 0;
        Action<R0InternalEvent> measurementSink = value =>
        {
            observed.Enqueue(value);
            if (value.Kind == R0InternalEventKind.SkiaDrawStarted
                && Interlocked.Exchange(ref injectedMeasurementSinkFailure, 1) == 0)
                throw new InvalidOperationException("Injected measurement sink failure.");
        };

        try
        {
            await Stage1AcceptanceTests.RunOnUiThread(async () =>
            {
            await using var harness = await StartActiveR0HarnessAsync(observed, measurementSink);
            var adapter = harness.Adapter;
            var control = harness.Control;
            var attributionBefore = control.CurrentAttribution;
            // This test covers the legacy late-render strategy, not worker
            // image generation. The small viewport also prevents pan cropping.
            control.DirectAdapterFramesForTesting = true;
            harness.Model.AddOverlay(new MapMarker("single-strategy", new LngLat(0, 0),
                new MapOverlayColor(0, 0, 0, 255), diameter: 4));
            control.CustomSinkForTesting = presentations.Enqueue;

            var cameraA = new MapCamera(new LngLat(18, 31), 4.25);
            Assert.True(adapter.RequestCamera(cameraA));
            await EventuallyAsync(() => observed.Any(value =>
                value.Kind == R0InternalEventKind.SessionSubmitted
                && value.RequestKey.Camera == cameraA));
            var keyA = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.CameraCommitted
                && value.RequestKey.Camera == cameraA).RequestKey;
            await EventuallyAsync(() => presentations.Any(operation =>
                operation.AcceptedFrameReferenceForTesting?.Frame.RequestCorrelationForTesting?.RequestKey == keyA)
                && observed.Any(value => value.Kind == R0InternalEventKind.AdapterAccepted
                    && value.RequestKey == keyA));
            var cameraAAcceptedFrame = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting)
                .Frame.HostingFrame;
            var acceptedA = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.AdapterAccepted
                && value.RequestKey == keyA
                && value.HostingFrame == cameraAAcceptedFrame);
            var submittedA = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.SessionSubmitted
                && value.RequestKey == keyA
                && value.Generation == acceptedA.HostingFrame?.Generation
                && value.SubmissionRevision == acceptedA.HostingFrame?.SubmissionRevision);
            var acquiredA = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.FrameAcquired
                && value.RequestKey == keyA
                && value.HostingFrame == acceptedA.HostingFrame);
            Assert.True(submittedA.StopwatchTicks <= acquiredA.StopwatchTicks);
            Assert.True(acquiredA.StopwatchTicks <= acceptedA.StopwatchTicks);
            var operationA = presentations.First(operation =>
                operation.HostingFrameForTesting == acceptedA.HostingFrame);
            Assert.Equal(acceptedA.HostingFrame,
                operationA.AcceptedFrameReferenceForTesting!.Frame.HostingFrame);
            Assert.Equal(keyA,
                operationA.AcceptedFrameReferenceForTesting.Frame.RequestCorrelationForTesting?.RequestKey);
            Assert.Same(control.AdapterFrameLifetimeForTesting, operationA.AcceptedFrameLifetimeForTesting);
            Assert.False(operationA.AcceptedFrameLifetimeForTesting!.IsSeparated);
            Assert.Equal(PanBufferViewport.Create(control.AdapterAcceptedSnapshotForTesting!).Metrics.LogicalSize,
                operationA.AcceptedFrameReferenceForTesting.Frame.Viewport.Metrics.LogicalSize);
            Assert.Equal(operationA.AcceptedFrameReferenceForTesting.Frame.Viewport.Metrics.LogicalSize.Width,
                operationA.Bounds.Width);
            Assert.Equal(operationA.AcceptedFrameReferenceForTesting.Frame.Viewport.Metrics.LogicalSize.Height,
                operationA.Bounds.Height);

            var cameraB = new MapCamera(new LngLat(21, 35), 4.75);
            Assert.True(adapter.RequestCamera(cameraB));
            await EventuallyAsync(() => observed.Any(value =>
                value.Kind == R0InternalEventKind.SessionSubmitted
                && value.RequestKey.Camera == cameraB));
            var keyB = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.CameraCommitted
                && value.RequestKey.Camera == cameraB).RequestKey;
            await EventuallyAsync(() => observed.Any(value => value.Kind == R0InternalEventKind.AdapterAccepted
                && value.RequestKey == keyB));
            var cameraBAcceptedFrame = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting)
                .Frame.HostingFrame;
            var acceptedB = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.AdapterAccepted
                && value.RequestKey == keyB
                && value.HostingFrame == cameraBAcceptedFrame);
            var submittedB = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.SessionSubmitted
                && value.RequestKey == keyB
                && value.Generation == acceptedB.HostingFrame?.Generation
                && value.SubmissionRevision == acceptedB.HostingFrame?.SubmissionRevision);
            var acquiredB = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.FrameAcquired
                && value.RequestKey == keyB
                && value.HostingFrame == acceptedB.HostingFrame);
            Assert.True(submittedB.StopwatchTicks <= acquiredB.StopwatchTicks);
            Assert.True(acquiredB.StopwatchTicks <= acceptedB.StopwatchTicks);
            var operationB = presentations.First(operation =>
                operation.HostingFrameForTesting == acceptedB.HostingFrame);
            Assert.Same(control.AdapterFrameLifetimeForTesting, operationB.AcceptedFrameLifetimeForTesting);
            Assert.False(operationB.AcceptedFrameLifetimeForTesting!.IsSeparated);
            var attributionAfter = Assert.IsType<AttributionSnapshot>(control.CurrentAttribution);
            Assert.Equal(attributionBefore!.ComplianceState, attributionAfter.ComplianceState);
            Assert.Equal(attributionBefore.CoveredResources, attributionAfter.CoveredResources);
            Assert.Equal(attributionBefore.Entries, attributionAfter.Entries);
            Assert.Equal(attributionBefore.Issues, attributionAfter.Issues);
            Assert.True(attributionAfter.Revision >= attributionBefore.Revision);

            using var feature = new CorrelationSkiaFeature(128, 96);
            // The compositor may deliver A's retained presentation operation after B commits.
            // Its immutable payload must remain associated with A.
            operationA.RenderForTesting(feature);
            await EventuallyAsync(() => observed.Any(value =>
                value.Kind == R0InternalEventKind.SkiaDrawCompleted
                && value.HostingFrame == acceptedA.HostingFrame));
            var lateDraw = observed.Where(value => value.HostingFrame == acceptedA.HostingFrame
                && value.Kind is R0InternalEventKind.SkiaDrawStarted
                    or R0InternalEventKind.SkiaDrawCompleted
                    or R0InternalEventKind.DrawFault).ToArray();
            Assert.Equal(
                new[] { R0InternalEventKind.SkiaDrawStarted, R0InternalEventKind.SkiaDrawCompleted },
                lateDraw.Select(static value => value.Kind).ToArray());
            Assert.All(lateDraw, value => Assert.Equal(keyA, value.RequestKey));
            Assert.True(acceptedA.StopwatchTicks < Assert.Single(lateDraw,
                value => value.Kind == R0InternalEventKind.SkiaDrawStarted).StopwatchTicks);

            var expected = new InvalidOperationException("Injected accepted-frame draw failure.");
            MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
            {
                if (stage == "BeginFrame") throw expected;
            };
            try
            {
                Assert.Same(expected, Assert.Throws<InvalidOperationException>(() =>
                    operationB.RenderForTesting(feature)));
            }
            finally
            {
                MultiSourceMapFrame.RenderStageObserverForTesting = null;
            }
            await EventuallyAsync(() => observed.Any(value =>
                value.Kind == R0InternalEventKind.DrawFault
                && value.HostingFrame == acceptedB.HostingFrame));
            var failedDraw = observed.Where(value => value.HostingFrame == acceptedB.HostingFrame
                && value.Kind is R0InternalEventKind.SkiaDrawStarted or R0InternalEventKind.SkiaDrawCompleted
                    or R0InternalEventKind.DrawFault).ToArray();
            Assert.Single(failedDraw, value => value.Kind == R0InternalEventKind.SkiaDrawStarted);
            var fault = Assert.Single(failedDraw, value => value.Kind == R0InternalEventKind.DrawFault);
            Assert.DoesNotContain(failedDraw, value => value.Kind == R0InternalEventKind.SkiaDrawCompleted);
            Assert.Equal(keyB, fault.RequestKey);
            Assert.Equal(1, harness.Collector.Ledger.SinkFailureCount);
            Assert.False(harness.Collector.Ledger.IsValid);
            });
        }
        finally
        {
            foreach (var operation in presentations.ToArray()) operation.Dispose();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pair_generation_and_legacy_late_operation_have_distinct_diagnostics(bool separated)
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        var queued = new List<FrameDrawOperation>();
        var source = new SingleSourceMvtSource("r0", CreateRenderableLineMvt());
        try
        {
            await Stage1AcceptanceTests.RunOnUiThread(async () =>
            {
                var previousTrace = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
                MapControl control;
                try
                {
                    Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", "1");
                    control = new MapControl();
                }
                finally { Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", previousTrace); }
                var window = new Window { Width = 128, Height = 96, Content = control };
                window.Show();
                var adapter = control.CreatePresentationAdapterForTesting();
                await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0), new MapViewport(128, 96, 1));
                try
                {
                    control.EnableR0Correlation(observed.Enqueue);
                    var collector = control.R0CorrelationCollectorForTesting!;
                    model.SetContent(CreateRenderableContent(source));
                    if (!separated) model.AddOverlay(new MapMarker("single", new LngLat(80, 0), new MapOverlayColor(0, 0, 0, 255), 4));
                    await model.StartAsync();
                    await EventuallyAsync(() => control.AdapterFrameIdentityForTesting?.IsComplete == true
                        && !control.SeparatedFramePendingForTesting);
                    var traceSink = typeof(MapControl).GetMethod("RecordFrameTrace",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Action<FrameTraceRecord>>(control);
                    control.TransferPresentationInjectionForTesting = submitted =>
                    {
                        var lifetime = submitted.AcceptedFrameLifetimeForTesting!;
                        if (lifetime.IsSeparated != separated) return;
                        // The worker generation/correlation is real. The old
                        // operation is now a low-level fixture with its own ref;
                        // it is not a production composition submission.
                        queued.Add(new FrameDrawOperation(lifetime.TryAcquirePresentationReference()!,
                            new SizeD(128, 96), submitted.FrameTraceContextForTesting, traceSink));
                    };
                    var cameraA = new MapCamera(new LngLat(0.1, 0.1), 0.25);
                    Assert.True(adapter.RequestCamera(cameraA));
                    await EventuallyAsync(() => control.AdapterAcceptedSnapshotForTesting?.Camera == cameraA
                        && control.AdapterFrameLifetimeForTesting?.IsSeparated == separated
                        && !control.SeparatedFramePendingForTesting);
                    var lifetimeA = control.AdapterFrameLifetimeForTesting!;
                    var a = queued.Last(item => ReferenceEquals(item.AcceptedFrameLifetimeForTesting, lifetimeA));
                    var traceA = Assert.IsType<FrameTraceContext>(a.FrameTraceContextForTesting);
                    var frameA = lifetimeA.Frame;
                    var cameraB = new MapCamera(new LngLat(0.2, 0.2), 0.5);
                    Assert.True(adapter.RequestCamera(cameraB));
                    await EventuallyAsync(() => control.AdapterAcceptedSnapshotForTesting?.Camera == cameraB
                        && control.AdapterFrameLifetimeForTesting?.IsSeparated == separated
                        && !control.SeparatedFramePendingForTesting);
                    var lifetimeB = control.AdapterFrameLifetimeForTesting!;
                    var b = queued.Last(item => ReferenceEquals(item.AcceptedFrameLifetimeForTesting, lifetimeB));
                    var traceB = Assert.IsType<FrameTraceContext>(b.FrameTraceContextForTesting);
                    var frameB = lifetimeB.Frame;
                    await EventuallyAsync(() => observed.Any(value => value.Kind == R0InternalEventKind.AdapterAccepted
                        && value.HostingFrame == frameB.HostingFrame));
                    // Both worker and transaction have completed. Drain the
                    // asynchronous observer before asserting absence of events.
                    await collector.DisposeAsync();
                    await collector.ReaderCompletion;
                    foreach (var frame in new[] { frameA, frameB })
                    {
                        var events = observed.Where(value => value.HostingFrame == frame.HostingFrame).ToArray();
                        var acquired = Assert.Single(events, e => e.Kind == R0InternalEventKind.FrameAcquired);
                        var started = Assert.Single(events, e => e.Kind == R0InternalEventKind.SkiaDrawStarted);
                        var completed = Assert.Single(events, e => e.Kind == R0InternalEventKind.SkiaDrawCompleted);
                        var accepted = Assert.Single(events, e => e.Kind == R0InternalEventKind.AdapterAccepted);
                        Assert.True(acquired.StopwatchTicks <= started.StopwatchTicks);
                        Assert.True(started.StopwatchTicks <= completed.StopwatchTicks);
                        Assert.True(completed.StopwatchTicks <= accepted.StopwatchTicks);
                        Assert.All(events, e => Assert.Equal(frame.RequestCorrelationForTesting!.Value.RequestKey, e.RequestKey));
                        Assert.DoesNotContain(events, e => e.Kind == R0InternalEventKind.DrawFault);
                    }
                    FrameTraceRecord[] PresentationTrace(FrameTraceContext context) =>
                        control.FrameTraceRecordsForTesting.Where(e => e.Context == context
                            && e.Stage is FrameTraceStage.RenderStart or FrameTraceStage.Draw
                                or FrameTraceStage.RenderEnd or FrameTraceStage.RenderException).ToArray();
                    Assert.Empty(PresentationTrace(traceA));
                    Assert.Empty(PresentationTrace(traceB));
                    // No worker-created operation ID may masquerade as a
                    // presentation of either accepted frame before real draw.
                    Assert.DoesNotContain(control.FrameTraceRecordsForTesting, record =>
                        record.Stage is FrameTraceStage.Draw or FrameTraceStage.RenderEnd
                        && new[] { traceA, traceB }.Any(frame =>
                            frame.Generation == record.Context.Generation
                            && frame.SubmissionRevision == record.Context.SubmissionRevision
                            && frame.InvalidationSequence == record.Context.InvalidationSequence));
                    var eventCount = observed.Count;
                    using var feature = new CorrelationSkiaFeature(128, 96);
                    var before = feature.SnapshotPixels();
                    a.RenderForTesting(feature);
                    Assert.NotEqual(before, feature.SnapshotPixels());
                    Assert.Same(frameA, a.AcceptedFrameReferenceForTesting!.Frame);
                    Assert.Equal(frameA.HostingFrame.Generation, traceA.Generation);
                    Assert.Equal(frameA.HostingFrame.SubmissionRevision, traceA.SubmissionRevision);
                    Assert.Equal(frameA.InvalidationSequence, traceA.InvalidationSequence);
                    Assert.Equal(cameraA, frameA.RequestCorrelationForTesting!.Value.RequestKey.Camera);
                    Assert.Equal(new[] { FrameTraceStage.RenderStart, FrameTraceStage.Draw, FrameTraceStage.RenderEnd },
                        PresentationTrace(traceA).Select(e => e.Stage).ToArray());
                    Assert.Equal(FrameTraceReason.Completed, PresentationTrace(traceA).Last().Reason);
                    var expected = new InvalidOperationException("Injected presentation lease failure");
                    using var failedFeature = new CorrelationSkiaFeature(128, 96) { LeaseFailure = expected };
                    Assert.Same(expected, Assert.Throws<InvalidOperationException>(() => b.RenderForTesting(failedFeature)));
                    Assert.Single(PresentationTrace(traceB), e => e.Stage == FrameTraceStage.RenderException);
                    Assert.Equal(FrameTraceReason.Failed, PresentationTrace(traceB).Last(e => e.Stage == FrameTraceStage.RenderEnd).Reason);
                    Assert.Equal(frameB.HostingFrame.Generation, traceB.Generation);
                    Assert.Equal(frameB.HostingFrame.SubmissionRevision, traceB.SubmissionRevision);
                    Assert.Equal(frameB.InvalidationSequence, traceB.InvalidationSequence);
                    Assert.Equal(cameraB, frameB.RequestCorrelationForTesting!.Value.RequestKey.Camera);
                    Assert.Same(lifetimeB, control.AdapterFrameLifetimeForTesting);
                    Assert.Equal(eventCount, observed.Count);
                    // A second hosting Render would attempt to write to the
                    // closed collector and invalidate this ledger.
                    Assert.True(collector.Ledger.IsValid);
                }
                finally
                {
                    foreach (var item in queued) item.Dispose();
                    control.TransferPresentationInjectionForTesting = null;
                    window.Close(); await control.DisposeAsync();
                }
            });
        }
        finally { await source.DisposeAsync(); }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Adapter_correlation_on_and_off_keep_pixels_frame_owner_and_attribution_equal()
    {
        var source = new SingleSourceMvtSource("r0", CreateRenderableLineMvt());
        var content = CreateRenderableContent(source);
        AdapterParitySnapshot? withoutCorrelation = null;
        AdapterParitySnapshot? withCorrelation = null;
        try
        {
            await Stage1AcceptanceTests.RunOnUiThread(async () =>
            {
                withoutCorrelation = await RunAdapterParityCaseAsync(content, enableCorrelation: false);
                withCorrelation = await RunAdapterParityCaseAsync(content, enableCorrelation: true);
            });
        }
        finally
        {
            await source.DisposeAsync();
        }

        var off = Assert.IsType<AdapterParitySnapshot>(withoutCorrelation);
        var on = Assert.IsType<AdapterParitySnapshot>(withCorrelation);
        Assert.True(off.Identity.ItemCount > 0, "The parity fixture must contain a drawable tile item.");
        Assert.All(off.InitialPixels, pixel => Assert.Equal(off.InitialPixels[0], pixel));
        Assert.Contains(off.Pixels, pixel => pixel != off.InitialPixels[0]);
        Assert.NotEqual(off.InitialPixels, off.Pixels);
        Assert.Equal(off.Pixels, on.Pixels);
        Assert.Equal(off.OwnerReferenceCount, on.OwnerReferenceCount);
        Assert.Equal(off.OwnerBaseDisposeCount, on.OwnerBaseDisposeCount);
        Assert.Equal(off.OwnerFrameDisposed, on.OwnerFrameDisposed);
        Assert.Equal(off.Identity.IsComplete, on.Identity.IsComplete);
        Assert.Equal(off.Identity.ItemCount, on.Identity.ItemCount);
        Assert.Equal(off.Identity.LabelPlacementCount, on.Identity.LabelPlacementCount);
        Assert.Equal(off.Identity.BindingIds, on.Identity.BindingIds);
        Assert.Equal(off.Attribution.ComplianceState, on.Attribution.ComplianceState);
        Assert.Equal(off.Attribution.CoveredResources, on.Attribution.CoveredResources);
        Assert.Equal(off.Attribution.Entries, on.Attribution.Entries);
        Assert.Equal(off.Attribution.Issues, on.Attribution.Issues);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Adapter_transfer_failure_emits_no_accepted_event_and_successful_retry_commits_once()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var harness = await StartActiveR0HarnessAsync(observed);
            var control = harness.Control;
            var adapter = harness.Adapter;
            var cameraA = new MapCamera(new LngLat(18, 31), 4.25);
            Assert.True(adapter.RequestCamera(cameraA));
            await EventuallyAsync(() => observed.Any(value =>
                value.Kind == R0InternalEventKind.AdapterAccepted
                && value.RequestKey.Camera == cameraA));
            var keyA = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.AdapterAccepted
                && value.RequestKey.Camera == cameraA).RequestKey;
            var oldOwner = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
            var oldSnapshot = Assert.IsType<MapSnapshot>(control.AdapterAcceptedSnapshotForTesting);
            var oldIdentity = Assert.IsType<AdapterFrameIdentity>(control.AdapterFrameIdentityForTesting);
            var oldAttribution = Assert.IsType<AttributionSnapshot>(control.CurrentAttribution);

            var cameraB = new MapCamera(new LngLat(21, 35), 4.75);
            var transferFailure = new InvalidOperationException("Injected B presentation transfer failure.");
            var failedCandidate = new TaskCompletionSource<R0RequestKey>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var failureObserved = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            control.TransferPresentationInjectionForTesting = operation =>
            {
                var requestKey = operation.AcceptedFrameReferenceForTesting?
                    .Frame.RequestCorrelationForTesting?.RequestKey;
                if (requestKey is { } candidate && candidate.Camera == cameraB)
                {
                    failedCandidate.TrySetResult(candidate);
                    throw transferFailure;
                }
            };
            control.TransferFailureObserverForTesting = exception =>
            {
                if (ReferenceEquals(exception, transferFailure))
                    failureObserved.TrySetResult();
            };

            Assert.True(adapter.RequestCamera(cameraB));
            var keyB = await failedCandidate.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await failureObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(cameraB, keyB.Camera);
            Assert.Same(oldOwner, control.AdapterDrawOperationForTesting);
            Assert.Same(oldSnapshot, control.AdapterAcceptedSnapshotForTesting);
            Assert.Equal(oldIdentity, control.AdapterFrameIdentityForTesting);
            Assert.Same(oldAttribution, control.CurrentAttribution);

            control.TransferPresentationInjectionForTesting = null;
            control.TransferFailureObserverForTesting = null;
            var resetCamera = new MapCamera(new LngLat(18.5, 31.5), 4.5);
            Assert.True(adapter.RequestCamera(resetCamera));
            await EventuallyAsync(() => observed.Any(value =>
                value.Kind == R0InternalEventKind.AdapterAccepted
                && value.RequestKey.Camera == resetCamera));
            var resetKey = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.AdapterAccepted
                && value.RequestKey.Camera == resetCamera).RequestKey;

            Assert.True(adapter.RequestCamera(cameraB));
            await EventuallyAsync(() => observed.Any(value =>
                value.Kind == R0InternalEventKind.CameraCommitted
                && value.RequestKey.Camera == cameraB
                && value.RequestKey != keyB));
            var retryKey = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.CameraCommitted
                && value.RequestKey.Camera == cameraB
                && value.RequestKey != keyB).RequestKey;
            await EventuallyAsync(() => observed.Any(value =>
                value.Kind == R0InternalEventKind.AdapterAccepted && value.RequestKey == retryKey));
            Assert.Equal(cameraB, control.AdapterAcceptedSnapshotForTesting?.Camera);
            Assert.NotSame(oldOwner, control.AdapterDrawOperationForTesting);
            var retryFrame = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting)
                .Frame.HostingFrame;
            await EventuallyAsync(() => observed.Any(value =>
                value.Kind == R0InternalEventKind.AdapterAccepted
                && value.RequestKey == retryKey
                && value.HostingFrame == retryFrame));

            await harness.Model.DisposeAsync();
            await control.DisposeAsync();
            await harness.Collector.ReaderCompletion.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.AdapterAccepted && value.RequestKey == keyA);
            Assert.DoesNotContain(observed, value =>
                value.Kind == R0InternalEventKind.AdapterAccepted && value.RequestKey == keyB);
            Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.AdapterAccepted && value.RequestKey == resetKey);
            Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.AdapterAccepted
                && value.RequestKey == retryKey
                && value.HostingFrame == retryFrame);
            Assert.Equal(0, harness.Collector.Ledger.DroppedEventCount);
        });
    }

    [Fact]
    public async Task Single_source_viewport_change_throw_still_records_retired_deferred_loss_once()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await using var collector = new R0CorrelationCollector(observed.Enqueue);
        await using var harness = CreateSingleSourceControllerHarness();
        var controller = harness.Controller;
        var camera = new MapCamera(new LngLat(0.12, 0), 2);
        var requestKey = CreateSingleSourceKey(68, camera);
        controller.SetCamera(ToCameraState(camera), refreshCoverage: false, collector, requestKey);
        Assert.True(controller.HasPendingR0CameraRequestForTesting);

        var expected = new InvalidOperationException("Injected viewport submission failure.");
        controller.SessionForTesting.SubmissionFailureForTesting = () => expected;
        InvalidOperationException actual;
        try
        {
            actual = Assert.Throws<InvalidOperationException>(() =>
                controller.SetViewportMetrics(new ViewportMetrics(new SizeD(129, 96), 1)));
        }
        finally
        {
            controller.SessionForTesting.SubmissionFailureForTesting = null;
        }

        Assert.Same(expected, actual);
        Assert.False(controller.HasPendingR0CameraRequestForTesting);
        Assert.Equal(1, collector.Ledger.RequestCorrelationLossCount);
        Assert.DoesNotContain(observed, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == requestKey);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Single_source_replacement_programmatic_change_and_noop_do_not_carry_deferred_keys()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await using var collector = new R0CorrelationCollector(observed.Enqueue);
        await using var harness = CreateSingleSourceControllerHarness();
        var controller = harness.Controller;
        var cameraA = new MapCamera(new LngLat(0, 0), 2);
        var cameraB = new MapCamera(new LngLat(0.1, 0), 2);
        var cameraC = new MapCamera(new LngLat(0.2, 0), 2);
        var cameraD = new MapCamera(new LngLat(0.3, 0), 2);
        var keyA = CreateSingleSourceKey(71, cameraA);
        var keyB = CreateSingleSourceKey(72, cameraB);
        var keyC = CreateSingleSourceKey(73, cameraC);
        var noOpKey = CreateSingleSourceKey(74, cameraD);

        controller.SetCamera(ToCameraState(cameraA), refreshCoverage: false, collector, keyA);
        controller.SetCamera(ToCameraState(cameraB), refreshCoverage: false, collector, keyB);
        Assert.True(controller.HasPendingR0CameraRequestForTesting);
        controller.Refresh();
        await EventuallyAsync(() => observed.Any(value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyB));
        Assert.DoesNotContain(observed, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyA);
        Assert.Single(observed, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyB);
        Assert.Equal(1, collector.Ledger.RequestCorrelationLossCount);

        controller.SetCamera(ToCameraState(cameraC), refreshCoverage: false, collector, keyC);
        controller.SetCamera(ToCameraState(cameraD));
        Assert.False(controller.HasPendingR0CameraRequestForTesting);
        controller.Refresh();
        Assert.DoesNotContain(observed, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyC);
        Assert.Equal(2, collector.Ledger.RequestCorrelationLossCount);

        var committedCount = observed.Count(value => value.Kind == R0InternalEventKind.CameraCommitted);
        var submissionCount = observed.Count(value => value.Kind == R0InternalEventKind.SessionSubmitted);
        controller.SetCamera(ToCameraState(cameraD), refreshCoverage: true, collector, noOpKey);
        Assert.Equal(committedCount, observed.Count(value => value.Kind == R0InternalEventKind.CameraCommitted));
        Assert.Equal(submissionCount, observed.Count(value => value.Kind == R0InternalEventKind.SessionSubmitted));
        Assert.Equal(3, collector.Ledger.RequestCorrelationLossCount);
    }

    [Fact]
    public async Task Single_source_viewport_content_stop_and_dispose_retire_deferred_pairs()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await using var collector = new R0CorrelationCollector(observed.Enqueue);
        await using var harness = CreateSingleSourceControllerHarness();
        var controller = harness.Controller;
        var camera = new MapCamera(new LngLat(0.1, 0), 2);
        controller.SetCamera(ToCameraState(camera), refreshCoverage: false, collector, CreateSingleSourceKey(81, camera));
        controller.SetViewportMetrics(new ViewportMetrics(new SizeD(129, 96), 1));
        Assert.False(controller.HasPendingR0CameraRequestForTesting);

        camera = new MapCamera(new LngLat(0.2, 0), 2);
        var noSubmissionKey = CreateSingleSourceKey(82, camera);
        controller.SetCamera(ToCameraState(camera), refreshCoverage: false, collector, noSubmissionKey);
        controller.SessionForTesting.Stop();
        controller.Refresh();
        Assert.False(controller.HasPendingR0CameraRequestForTesting);
        Assert.Equal(2, collector.Ledger.RequestCorrelationLossCount);
        Assert.DoesNotContain(observed, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == noSubmissionKey);
        controller.Detach();
        controller.Attach();

        camera = new MapCamera(new LngLat(0.22, 0), 2);
        controller.SetCamera(ToCameraState(camera), refreshCoverage: false, collector, CreateSingleSourceKey(83, camera));
        var replacementSource = new SingleSourceMvtSource("r0", CreateSingleSourceMvt());
        controller.SetSource(replacementSource);
        Assert.False(controller.HasPendingR0CameraRequestForTesting);

        camera = new MapCamera(new LngLat(0.25, 0), 2);
        controller.SetCamera(ToCameraState(camera), refreshCoverage: false, collector, CreateSingleSourceKey(84, camera));
        controller.SetStyle(CreateMinimalContent().Style.Style);
        Assert.False(controller.HasPendingR0CameraRequestForTesting);

        camera = new MapCamera(new LngLat(0.3, 0), 2);
        controller.SetCamera(ToCameraState(camera), refreshCoverage: false, collector, CreateSingleSourceKey(85, camera));
        controller.Detach();
        Assert.False(controller.HasPendingR0CameraRequestForTesting);

        camera = new MapCamera(new LngLat(0.35, 0), 2);
        var stoppedKey = CreateSingleSourceKey(86, camera);
        controller.SetCamera(ToCameraState(camera), refreshCoverage: false, collector, stoppedKey);
        Assert.False(controller.HasPendingR0CameraRequestForTesting);
        Assert.Equal(6, collector.Ledger.RequestCorrelationLossCount);
        Assert.DoesNotContain(observed, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == stoppedKey);
        controller.Attach();

        camera = new MapCamera(new LngLat(0.4, 0), 2);
        controller.SetCamera(ToCameraState(camera), refreshCoverage: false, collector, CreateSingleSourceKey(87, camera));
        Assert.True(controller.HasPendingR0CameraRequestForTesting);
        await controller.DisposeAsync();
        Assert.False(controller.HasPendingR0CameraRequestForTesting);
        Assert.Equal(7, collector.Ledger.RequestCorrelationLossCount);
        await harness.DisposeSourceAsync();
        await replacementSource.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void Map_control_correlation_is_off_by_default_and_does_not_consume_request_sequence()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var control = new MapControl();
            try
            {
                Assert.Null(control.R0CorrelationCollectorForTesting);
                Assert.False(control.IsR0CorrelationEnabled);
                Assert.Equal(0, control.R0RequestSequenceForTesting);

                control.SetCamera(new LngLat(12, 34), 5);

                Assert.Equal(new LngLat(12, 34), control.Center);
                Assert.Equal(5, control.Zoom);
                Assert.Null(control.R0CorrelationCollectorForTesting);
                Assert.Equal(0, control.R0RequestSequenceForTesting);
            }
            finally
            {
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Opt_in_legacy_camera_commit_uses_the_key_created_before_controller_commit()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            R0CorrelationCollector? collector = null;
            try
            {
                control.EnableR0Correlation(observed.Enqueue);
                collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);
                var requested = new LngLat(12, 34);
                control.SetCamera(requested, 5);

                await EventuallyAsync(() => observed.Any(value =>
                    value.Kind == R0InternalEventKind.CameraCommitted));

                var committed = Assert.Single(observed);
                Assert.Equal(R0InternalEventKind.CameraCommitted, committed.Kind);
                Assert.Equal(1, committed.RequestKey.Sequence);
                Assert.Equal(new MapCamera(requested, 5), committed.RequestKey.Camera);
                Assert.Equal(new MapViewport(0, 0, 1), committed.RequestKey.Viewport);
                Assert.Equal(requested, control.Center);
                Assert.Equal(5, control.Zoom);
            }
            finally
            {
                await control.DisposeAsync();
            }

            Assert.NotNull(collector);
            Assert.True(collector!.ReaderCompletion.IsCompleted);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Opt_in_camera_input_keeps_request_time_keys_through_coalescing_and_records_only_commits()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            R0CorrelationCollector? collector = null;
            try
            {
                control.EnableR0Correlation(observed.Enqueue);
                collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);
                var adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(1, 2), 3.5);
                var initialViewport = new MapViewport(128, 96, 1);
                await using var model = new MapModel(adapter, initialCamera, initialViewport);
                model.SetContent(CreateMinimalContent());
                await model.StartAsync();
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision && adapter.IsInputEnabled);

                while (observed.TryDequeue(out _)) { }
                Assert.True(adapter.RequestCamera(initialCamera));
                Assert.Equal(0, control.R0RequestSequenceForTesting);

                var cameras = new[]
                {
                    new MapCamera(new LngLat(10, 20), 4),
                    new MapCamera(new LngLat(11, 21), 5),
                    new MapCamera(new LngLat(12, 22), 6),
                };

                Assert.True(adapter.RequestCamera(cameras[0]));
                Assert.True(adapter.RequestCamera(cameras[1]));
                Assert.True(adapter.RequestCamera(cameras[2]));
                Assert.Equal(3, control.R0RequestSequenceForTesting);

                await EventuallyAsync(() => control.Center == cameras[2].Center
                    && control.Zoom == cameras[2].Zoom
                    && observed.Any(value => value.Kind == R0InternalEventKind.CameraCommitted
                        && value.RequestKey.Sequence == 3));

                var committed = observed
                    .Where(value => value.Kind == R0InternalEventKind.CameraCommitted)
                    .ToArray();
                Assert.NotEmpty(committed);
                Assert.Equal(committed.Length, committed.Select(value => value.RequestKey.Sequence).Distinct().Count());
                foreach (var value in committed)
                {
                    Assert.InRange(value.RequestKey.Sequence, 1, cameras.Length);
                    Assert.Equal(cameras[(int)value.RequestKey.Sequence - 1], value.RequestKey.Camera);
                    Assert.Equal(initialViewport, value.RequestKey.Viewport);
                    Assert.True(value.StopwatchTicks > 0);
                }

                Assert.Contains(committed, value => value.RequestKey.Sequence == 3);
                Assert.True(committed.Length < cameras.Length, "At least one superseded camera request should be coalesced.");
                Assert.Equal(0, collector.Ledger.RequestCorrelationLossCount);
                Assert.True(collector.Ledger.IsValid);

                Assert.True(adapter.RequestRelativeZoom(0.5, new ScreenPoint(64, 48)));
                var relativeZoomCamera = model.Snapshot.Camera;
                Assert.Equal(4, control.R0RequestSequenceForTesting);
                await EventuallyAsync(() => control.Center == relativeZoomCamera.Center
                    && control.Zoom == relativeZoomCamera.Zoom
                    && observed.Any(value => value.Kind == R0InternalEventKind.CameraCommitted
                        && value.RequestKey.Sequence == 4));
                var relativeZoomCommit = Assert.Single(observed, value =>
                    value.Kind == R0InternalEventKind.CameraCommitted && value.RequestKey.Sequence == 4);
                Assert.Equal(relativeZoomCamera, relativeZoomCommit.RequestKey.Camera);
                Assert.Equal(initialViewport, relativeZoomCommit.RequestKey.Viewport);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
            }

            Assert.NotNull(collector);
            Assert.True(collector!.ReaderCompletion.IsCompleted);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Viewport_duplicate_suppression_is_identical_with_correlation_on_and_off()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var withoutCorrelation = await RunViewportSnapshotSyncCaseAsync(enableCorrelation: false);
            var withCorrelation = await RunViewportSnapshotSyncCaseAsync(enableCorrelation: true);

            Assert.True(withoutCorrelation.Accepted);
            Assert.True(withCorrelation.Accepted);
            Assert.Equal(withoutCorrelation.RequestedViewport, withCorrelation.RequestedViewport);
            Assert.Equal(withoutCorrelation.InputSequence, withCorrelation.InputSequence);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Delayed_A_B_A_apply_uses_snapshot_revision_instead_of_reverse_value_match()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            MapModel? model = null;
            AvaloniaMapPresentationAdapter? adapter = null;
            using var applyEntered = new ManualResetEventSlim();
            using var releaseApply = new ManualResetEventSlim();
            R0CorrelationCollector? collector = null;
            try
            {
                adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(1, 2), 3.5);
                var initialViewport = new MapViewport(128, 96, 1);
                model = new MapModel(adapter, initialCamera, initialViewport);
                model.SetContent(CreateMinimalContent());
                await model.StartAsync();
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && adapter.IsInputEnabled);
                control.EnableR0Correlation(observed.Enqueue);
                collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);

                var cameraA = new MapCamera(new LngLat(10, 20), 4);
                var cameraB = new MapCamera(new LngLat(30, 40), 5);
                var firstApply = 0;
                adapter.BeforeApplyOnUiForTesting = snapshot =>
                {
                    if (snapshot.Camera != cameraA || Interlocked.CompareExchange(ref firstApply, 1, 0) != 0)
                        return;
                    applyEntered.Set();
                    if (!releaseApply.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("The delayed Apply barrier was not released.");
                };

                var requests = Task.Run(async () =>
                {
                    try
                    {
                        Assert.True(adapter.RequestCamera(cameraA));
                        Assert.True(applyEntered.Wait(TimeSpan.FromSeconds(10)), "The first A Apply did not reach its barrier.");
                        Assert.True(adapter.RequestCamera(cameraB));
                        Assert.True(adapter.RequestCamera(cameraA));
                    }
                    finally
                    {
                        releaseApply.Set();
                    }
                });

                await requests.WaitAsync(TimeSpan.FromSeconds(15));
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && control.Center == cameraA.Center && control.Zoom == cameraA.Zoom);
                await EventuallyAsync(() => observed.Any(value => value.Kind == R0InternalEventKind.CameraCommitted));

                var committed = observed
                    .Where(value => value.Kind == R0InternalEventKind.CameraCommitted)
                    .ToArray();
                // The delayed first A is the only camera change applied to
                // MapControl; the final A is the already-current value after
                // B was coalesced before its Apply, so it must not be reported
                // as a second camera commit.
                Assert.Equal(new long[] { 1 }, committed.Select(value => value.RequestKey.Sequence).ToArray());
                Assert.All(committed, value => Assert.Equal(cameraA, value.RequestKey.Camera));
                Assert.All(committed, value => Assert.Equal(initialViewport, value.RequestKey.Viewport));
                Assert.Equal(0, collector.Ledger.RequestCorrelationLossCount);
                Assert.True(collector.Ledger.IsValid);
            }
            finally
            {
                releaseApply.Set();
                if (adapter is not null)
                    adapter.BeforeApplyOnUiForTesting = null;
                if (model is not null)
                    await model.DisposeAsync();
                window.Close();
                await control.DisposeAsync();
            }

            Assert.NotNull(collector);
            Assert.True(collector!.ReaderCompletion.IsCompleted);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Apply_can_win_the_race_with_the_origin_result_without_double_commit()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            MapModel? model = null;
            AvaloniaMapPresentationAdapter? adapter = null;
            using var resultEntered = new ManualResetEventSlim();
            using var releaseResult = new ManualResetEventSlim();
            R0CorrelationCollector? collector = null;
            try
            {
                adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(-20, 10), 3);
                var viewport = new MapViewport(128, 96, 1);
                model = new MapModel(adapter, initialCamera, viewport);
                model.SetContent(CreateMinimalContent());
                await model.StartAsync();
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && adapter.IsInputEnabled);
                control.EnableR0Correlation(observed.Enqueue);
                collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);
                adapter.BeforeInputOriginResultForTesting = _ =>
                {
                    resultEntered.Set();
                    if (!releaseResult.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("The origin-result barrier was not released.");
                };

                var requestedCamera = new MapCamera(new LngLat(31, -12), 4.25);
                var input = Task.Run(() => Assert.True(adapter.RequestCamera(requestedCamera)));
                Assert.True(resultEntered.Wait(TimeSpan.FromSeconds(10)), "The input-origin result did not reach its barrier.");

                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && control.Center == requestedCamera.Center
                    && control.Zoom == requestedCamera.Zoom
                    && observed.Any(value => value.Kind == R0InternalEventKind.CameraCommitted));
                var appliedFirst = Assert.Single(observed,
                    value => value.Kind == R0InternalEventKind.CameraCommitted);
                Assert.Equal(1, appliedFirst.RequestKey.Sequence);
                Assert.Equal(requestedCamera, appliedFirst.RequestKey.Camera);

                releaseResult.Set();
                await input.WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Delay(20);
                Assert.Single(observed, value => value.Kind == R0InternalEventKind.CameraCommitted);
                Assert.Equal(0, collector.Ledger.RequestCorrelationLossCount);
                Assert.True(collector.Ledger.IsValid);
            }
            finally
            {
                releaseResult.Set();
                if (adapter is not null) adapter.BeforeInputOriginResultForTesting = null;
                if (model is not null) await model.DisposeAsync();
                window.Close();
                await control.DisposeAsync();
            }

            Assert.NotNull(collector);
            Assert.True(collector!.ReaderCompletion.IsCompleted);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Origin_callback_can_reenter_the_model_without_lock_inversion_or_rekeying()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            MapModel? model = null;
            AvaloniaMapPresentationAdapter? adapter = null;
            R0CorrelationCollector? collector = null;
            try
            {
                adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(1, 2), 3.5);
                var cameraA = new MapCamera(new LngLat(10, 20), 4);
                var cameraB = new MapCamera(new LngLat(30, 40), 5);
                model = new MapModel(adapter, initialCamera, new MapViewport(128, 96, 1));
                model.SetContent(CreateMinimalContent());
                await model.StartAsync();
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && adapter.IsInputEnabled);
                control.EnableR0Correlation(observed.Enqueue);
                collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);
                var reentered = 0;
                adapter.BeforeInputOriginResultForTesting = result =>
                {
                    if (result.InputSequence == 1 && Interlocked.CompareExchange(ref reentered, 1, 0) == 0)
                        Assert.True(adapter.RequestCamera(cameraB));
                };

                var input = Task.Run(() => Assert.True(adapter.RequestCamera(cameraA)));
                await input.WaitAsync(TimeSpan.FromSeconds(10));
                await EventuallyAsync(() => model.Snapshot.Camera == cameraB
                    && adapter.AcceptedRevision == model.Snapshot.Revision
                    && control.Center == cameraB.Center && control.Zoom == cameraB.Zoom);

                Assert.Equal(1, Volatile.Read(ref reentered));
                var commits = observed.Where(value => value.Kind == R0InternalEventKind.CameraCommitted).ToArray();
                Assert.InRange(commits.Length, 1, 2);
                Assert.Equal(commits.Length, commits.Select(value => value.RequestKey.Sequence).Distinct().Count());
                Assert.All(commits, value =>
                {
                    Assert.InRange(value.RequestKey.Sequence, 1, 2);
                    Assert.Equal(value.RequestKey.Sequence == 1 ? cameraA : cameraB, value.RequestKey.Camera);
                });
                Assert.Equal(0, collector.Ledger.RequestCorrelationLossCount);
                Assert.True(collector.Ledger.IsValid);
            }
            finally
            {
                if (adapter is not null) adapter.BeforeInputOriginResultForTesting = null;
                if (model is not null) await model.DisposeAsync();
                window.Close();
                await control.DisposeAsync();
            }

            Assert.NotNull(collector);
            Assert.True(collector!.ReaderCompletion.IsCompleted);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Already_submitted_matching_apply_is_not_misattributed_to_later_camera_request()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            MapModel? model = null;
            AvaloniaMapPresentationAdapter? adapter = null;
            using var applyEntered = new ManualResetEventSlim();
            using var releaseApply = new ManualResetEventSlim();
            R0CorrelationCollector? collector = null;
            try
            {
                adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(1, 2), 3.5);
                var initialViewport = new MapViewport(128, 96, 1);
                model = new MapModel(adapter, initialCamera, initialViewport);
                model.SetContent(CreateMinimalContent());
                await model.StartAsync();
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && adapter.IsInputEnabled);
                control.EnableR0Correlation(observed.Enqueue);
                collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);

                var programmaticCamera = new MapCamera(new LngLat(30, 40), 5);
                var expectedRevision = model.Snapshot.Revision + 1;
                adapter.BeforeApplyOnUiForTesting = snapshot =>
                {
                    if (snapshot.Revision != expectedRevision || snapshot.Camera != programmaticCamera)
                        return;
                    applyEntered.Set();
                    if (!releaseApply.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("The programmatic Apply barrier was not released.");
                };

                var requestDuringApply = Task.Run(() =>
                {
                    try
                    {
                        Assert.True(applyEntered.Wait(TimeSpan.FromSeconds(10)),
                            "The programmatic snapshot was not submitted to the adapter.");
                        Assert.True(adapter.RequestCamera(programmaticCamera));
                    }
                    finally
                    {
                        releaseApply.Set();
                    }
                });

                model.SetCamera(programmaticCamera);
                await requestDuringApply.WaitAsync(TimeSpan.FromSeconds(15));
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && control.Center == programmaticCamera.Center
                    && control.Zoom == programmaticCamera.Zoom);

                Assert.DoesNotContain(observed, value => value.Kind == R0InternalEventKind.CameraCommitted);
                Assert.Equal(1, control.R0RequestSequenceForTesting);
                Assert.Equal(1, collector.Ledger.RequestCorrelationLossCount);
                Assert.False(collector.Ledger.IsValid);
            }
            finally
            {
                releaseApply.Set();
                if (adapter is not null)
                    adapter.BeforeApplyOnUiForTesting = null;
                if (model is not null)
                    await model.DisposeAsync();
                window.Close();
                await control.DisposeAsync();
            }

            Assert.NotNull(collector);
            Assert.True(collector!.ReaderCompletion.IsCompleted);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Pendingless_programmatic_apply_synchronizes_camera_prediction_before_next_request()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            MapModel? model = null;
            R0CorrelationCollector? collector = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var cameraA = new MapCamera(new LngLat(1, 2), 3.5);
                var cameraB = new MapCamera(new LngLat(30, 40), 5);
                var viewport = new MapViewport(128, 96, 1);
                model = new MapModel(adapter, cameraA, viewport);
                model.SetContent(CreateMinimalContent());
                await model.StartAsync();
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && adapter.IsInputEnabled);
                control.EnableR0Correlation(observed.Enqueue);
                collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);

                model.SetCamera(cameraB);
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && control.Center == cameraB.Center && control.Zoom == cameraB.Zoom);

                Assert.True(adapter.RequestCamera(cameraA));
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && control.Center == cameraA.Center && control.Zoom == cameraA.Zoom
                    && observed.Any(value => value.Kind == R0InternalEventKind.CameraCommitted));

                var committed = Assert.Single(observed,
                    value => value.Kind == R0InternalEventKind.CameraCommitted);
                Assert.Equal(1, committed.RequestKey.Sequence);
                Assert.Equal(cameraA, committed.RequestKey.Camera);
                Assert.Equal(viewport, committed.RequestKey.Viewport);
                Assert.Equal(0, collector.Ledger.RequestCorrelationLossCount);
                Assert.True(collector.Ledger.IsValid);
            }
            finally
            {
                if (model is not null) await model.DisposeAsync();
                window.Close();
                await control.DisposeAsync();
            }

            Assert.NotNull(collector);
            Assert.True(collector!.ReaderCompletion.IsCompleted);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Input_origin_key_is_forwarded_to_each_committed_submission_for_its_exact_snapshot()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            MapModel? model = null;
            R0CorrelationCollector? collector = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(1, 2), 3.5);
                var viewport = new MapViewport(128, 96, 1);
                model = new MapModel(adapter, initialCamera, viewport);
                model.SetContent(CreateMinimalContent());
                await model.StartAsync();
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && adapter.IsInputEnabled
                    && control.AdapterAcceptedSnapshotForTesting?.Revision == model.Snapshot.Revision
                    && control.AdapterFrameIdentityForTesting?.IsComplete == true);

                control.EnableR0Correlation(observed.Enqueue);
                collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);
                // A no-op input advances the snapshot-origin sequence without
                // allocating an R0 camera key. The following camera key must
                // remain associated with origin sequence 2, not key sequence 1.
                Assert.True(adapter.RequestRelativeZoom(0, new ScreenPoint(64, 48)));
                await EventuallyAsync(() => adapter.PendingR0InputCountForTesting == 0);
                Assert.Equal(1UL, adapter.InputSequenceForTesting);
                Assert.Equal(0, control.R0RequestSequenceForTesting);

                var sessionRevisionBeforeInput = adapter.SessionSubmissionRevisionForTesting;
                var sessionGenerationBeforeInput = adapter.CurrentSessionGenerationForTesting;
                var targetCamera = new MapCamera(new LngLat(30, 40), 5);
                Assert.True(adapter.RequestCamera(targetCamera));

                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && control.Center == targetCamera.Center
                    && control.Zoom == targetCamera.Zoom
                    && observed.Any(value => value.Kind == R0InternalEventKind.CameraCommitted
                        && value.RequestKey.Sequence == 1)
                    && observed.Any(value => value.Kind == R0InternalEventKind.SessionSubmitted
                        && value.RequestKey.Sequence == 1));

                await EventuallyAsync(() =>
                {
                    if (observed.Any(value => value.Kind == R0InternalEventKind.FrameAcquired)) return true;
                    _ = adapter.TryAcquireAndDisposeFrameForTesting();
                    return observed.Any(value => value.Kind == R0InternalEventKind.FrameAcquired);
                });

                var key = Assert.Single(observed, value =>
                    value.Kind == R0InternalEventKind.CameraCommitted).RequestKey;
                Assert.Equal(1, key.Sequence);
                Assert.Equal(targetCamera, key.Camera);
                Assert.Equal(viewport, key.Viewport);
                var submission = Assert.Single(observed, value =>
                    value.Kind == R0InternalEventKind.SessionSubmitted);
                Assert.Equal(key, submission.RequestKey);
                Assert.Equal(sessionRevisionBeforeInput + 1, submission.SubmissionRevision);
                Assert.Equal(adapter.SessionSubmissionRevisionForTesting, submission.SubmissionRevision);
                Assert.Equal(sessionGenerationBeforeInput + 1, submission.Generation);
                Assert.Equal(adapter.CurrentSessionGenerationForTesting, submission.Generation);
                Assert.Equal(PanBufferViewport.Create(model.Snapshot), adapter.SessionViewportForTesting);
                var frameAcquired = Assert.Single(observed,
                    value => value.Kind == R0InternalEventKind.FrameAcquired);
                Assert.Equal(key, frameAcquired.RequestKey);
                Assert.Equal(submission.Generation, frameAcquired.Generation);
                Assert.Equal(submission.SubmissionRevision, frameAcquired.SubmissionRevision);
                Assert.NotNull(frameAcquired.HostingFrame);
                Assert.Equal(0, collector.Ledger.RequestCorrelationLossCount);
                Assert.True(collector.Ledger.IsValid);
            }
            finally
            {
                if (model is not null) await model.DisposeAsync();
                window.Close();
                await control.DisposeAsync();
            }

            Assert.NotNull(collector);
            Assert.True(collector!.ReaderCompletion.IsCompleted);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Retained_R0_key_is_scoped_to_exact_snapshot_and_cleared_by_replacement_stop_and_dispose()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var harness = await StartActiveR0HarnessAsync(observed);
            var adapter = harness.Adapter;
            var model = harness.Model;
            var viewport = model.Snapshot.Viewport;

            var cameraA = new MapCamera(new LngLat(12, 23), 4);
            Assert.True(adapter.RequestCamera(cameraA));
            await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                && observed.Any(value => value.Kind == R0InternalEventKind.SessionSubmitted
                    && value.RequestKey.Camera == cameraA));
            await EventuallyAsync(() => adapter.PendingR0InputCountForTesting == 0);
            var keyA = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.CameraCommitted && value.RequestKey.Camera == cameraA).RequestKey;
            var snapshotA = model.Snapshot;
            Assert.Equal(viewport, keyA.Viewport);
            Assert.Same(snapshotA, adapter.RetainedR0CorrelationForTesting.SnapshotIdentity);
            Assert.Equal(keyA, adapter.RetainedR0CorrelationForTesting.RequestKey);

            await adapter.ApplyAsync(snapshotA, CancellationToken.None);
            Assert.Same(snapshotA, adapter.RetainedR0CorrelationForTesting.SnapshotIdentity);
            Assert.Equal(keyA, adapter.RetainedR0CorrelationForTesting.RequestKey);

            var externalCamera = new MapCamera(new LngLat(25, 35), 5);
            model.SetCamera(externalCamera);
            await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                && controlCameraEquals(harness.Control, externalCamera));
            Assert.NotSame(snapshotA, adapter.SnapshotForTesting);
            Assert.Null(adapter.RetainedR0CorrelationForTesting.RequestKey);
            Assert.Equal(0, harness.Collector.Ledger.RequestCorrelationLossCount);

            var cameraB = new MapCamera(new LngLat(42, -12), 5.5);
            Assert.True(adapter.RequestCamera(cameraB));
            await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                && observed.Any(value => value.Kind == R0InternalEventKind.SessionSubmitted
                    && value.RequestKey.Camera == cameraB));
            await EventuallyAsync(() => adapter.PendingR0InputCountForTesting == 0);
            var snapshotB = model.Snapshot;
            var keyB = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.CameraCommitted && value.RequestKey.Camera == cameraB).RequestKey;
            Assert.Same(snapshotB, adapter.RetainedR0CorrelationForTesting.SnapshotIdentity);
            Assert.Equal(keyB, adapter.RetainedR0CorrelationForTesting.RequestKey);

            await adapter.ApplyAsync(snapshotA, CancellationToken.None);
            Assert.Same(snapshotB, adapter.RetainedR0CorrelationForTesting.SnapshotIdentity);
            Assert.Equal(keyB, adapter.RetainedR0CorrelationForTesting.RequestKey);
            Assert.Equal(0, harness.Collector.Ledger.RequestCorrelationLossCount);

            await adapter.StopAsync(CancellationToken.None);
            Assert.Null(adapter.RetainedR0CorrelationForTesting.RequestKey);
            Assert.Equal(0, harness.Collector.Ledger.RequestCorrelationLossCount);

            await adapter.ApplyAsync(snapshotB, CancellationToken.None);
            await EventuallyAsync(() => adapter.IsInputEnabled);
            Assert.Null(adapter.RetainedR0CorrelationForTesting.RequestKey);

            var cameraC = new MapCamera(new LngLat(-28, 18), 6);
            Assert.True(adapter.RequestCamera(cameraC));
            await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                && observed.Any(value => value.Kind == R0InternalEventKind.SessionSubmitted
                    && value.RequestKey.Camera == cameraC));
            var keyC = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.CameraCommitted && value.RequestKey.Camera == cameraC).RequestKey;
            Assert.Equal(keyC, adapter.RetainedR0CorrelationForTesting.RequestKey);

            await adapter.DisposeAsync();
            Assert.Null(adapter.RetainedR0CorrelationForTesting.RequestKey);
        });

        static bool controlCameraEquals(MapControl control, MapCamera camera) =>
            control.Center == camera.Center && control.Zoom == camera.Zoom;
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_or_mismatched_origin_after_apply_retires_retained_key_once(
        bool useChangedOutcome)
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var harness = await StartActiveR0HarnessAsync(observed);
            var requestedCamera = new MapCamera(new LngLat(30, -12), 4.5);
            Assert.True(harness.Adapter.RequestCamera(requestedCamera));
            await EventuallyAsync(() => harness.Adapter.AcceptedRevision == harness.Model.Snapshot.Revision
                && observed.Any(value => value.Kind == R0InternalEventKind.SessionSubmitted
                    && value.RequestKey.Camera == requestedCamera));
            var snapshot = harness.Model.Snapshot;
            var key = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.CameraCommitted
                && value.RequestKey.Camera == requestedCamera).RequestKey;
            Assert.Equal(key, harness.Adapter.RetainedR0CorrelationForTesting.RequestKey);
            var outcome = useChangedOutcome
                ? HostingInputOriginOutcome.Changed
                : HostingInputOriginOutcome.Rejected;
            var resultCamera = outcome == HostingInputOriginOutcome.Changed
                ? new MapCamera(new LngLat(-10, 60), 2)
                : requestedCamera;

            harness.Adapter.DeliverInputOriginResultForTesting(new HostingInputOriginResult(
                harness.Adapter.InputSequenceForTesting,
                outcome,
                snapshot.Revision,
                resultCamera,
                snapshot.Viewport));

            Assert.Null(harness.Adapter.RetainedR0CorrelationForTesting.RequestKey);
            Assert.Equal(1, harness.Collector.Ledger.RequestCorrelationLossCount);
            var submittedCount = observed.Count(value =>
                value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == key);
            await harness.Adapter.ApplyAsync(snapshot, CancellationToken.None);
            Assert.Null(harness.Adapter.RetainedR0CorrelationForTesting.RequestKey);
            Assert.Equal(submittedCount, observed.Count(value =>
                value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == key));
            Assert.Equal(1, harness.Collector.Ledger.RequestCorrelationLossCount);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Apply_first_then_origin_callback_failure_retires_key_without_false_rekey_on_reapply()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var harness = await StartActiveR0HarnessAsync(observed);
            using var resultEntered = new ManualResetEventSlim();
            using var releaseResult = new ManualResetEventSlim();
            harness.Adapter.BeforeInputOriginResultForTesting = _ =>
            {
                resultEntered.Set();
                if (!releaseResult.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("The origin-result barrier was not released.");
                throw new InvalidOperationException("Injected origin callback failure.");
            };

            try
            {
                var requestedCamera = new MapCamera(new LngLat(31, -12), 4.25);
                var input = Task.Run(() => Assert.True(harness.Adapter.RequestCamera(requestedCamera)));
                Assert.True(await Task.Run(() => resultEntered.Wait(TimeSpan.FromSeconds(5))));
                await EventuallyAsync(() => harness.Adapter.AcceptedRevision == harness.Model.Snapshot.Revision
                    && observed.Any(value => value.Kind == R0InternalEventKind.SessionSubmitted
                        && value.RequestKey.Camera == requestedCamera));

                var snapshot = harness.Model.Snapshot;
                var key = Assert.Single(observed, value =>
                    value.Kind == R0InternalEventKind.CameraCommitted
                    && value.RequestKey.Camera == requestedCamera).RequestKey;
                Assert.Same(snapshot, harness.Adapter.RetainedR0CorrelationForTesting.SnapshotIdentity);
                Assert.Equal(key, harness.Adapter.RetainedR0CorrelationForTesting.RequestKey);

                releaseResult.Set();
                await input.WaitAsync(TimeSpan.FromSeconds(10));
                await EventuallyAsync(() => harness.Collector.Ledger.RequestCorrelationLossCount == 1);
                Assert.Null(harness.Adapter.RetainedR0CorrelationForTesting.RequestKey);

                var submittedBefore = observed.Count(value =>
                    value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == key);
                await harness.Adapter.ApplyAsync(snapshot, CancellationToken.None);
                Assert.Null(harness.Adapter.RetainedR0CorrelationForTesting.RequestKey);
                Assert.Equal(submittedBefore, observed.Count(value =>
                    value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == key));
                Assert.Equal(1, harness.Collector.Ledger.RequestCorrelationLossCount);
            }
            finally
            {
                releaseResult.Set();
                harness.Adapter.BeforeInputOriginResultForTesting = null;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Failed_adapter_submission_retires_new_key_but_preserves_prior_session_capture()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var harness = await StartActiveR0HarnessAsync(observed);
            var adapter = harness.Adapter;
            var model = harness.Model;
            var cameraA = new MapCamera(new LngLat(15, 25), 4);
            Assert.True(adapter.RequestCamera(cameraA));
            await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                && observed.Any(value => value.Kind == R0InternalEventKind.SessionSubmitted
                    && value.RequestKey.Camera == cameraA));
            var keyA = Assert.Single(observed, value =>
                value.Kind == R0InternalEventKind.CameraCommitted && value.RequestKey.Camera == cameraA).RequestKey;

            var cameraB = new MapCamera(new LngLat(35, -15), 5);
            adapter.SessionForTesting.SubmissionFailureForTesting = static () =>
                new InvalidOperationException("Injected candidate submission failure.");
            try
            {
                Assert.True(adapter.RequestCamera(cameraB));
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && harness.Collector.Ledger.RequestCorrelationLossCount == 1);
                var keyB = Assert.Single(observed, value =>
                    value.Kind == R0InternalEventKind.CameraCommitted && value.RequestKey.Camera == cameraB).RequestKey;
                Assert.Null(adapter.RetainedR0CorrelationForTesting.RequestKey);
                Assert.DoesNotContain(observed, value =>
                    value.Kind == R0InternalEventKind.SessionSubmitted && value.RequestKey == keyB);
                Assert.Contains(observed, value => value.Kind == R0InternalEventKind.SessionSubmitted
                    && value.RequestKey == keyA);
                Assert.Equal(1, harness.Collector.Ledger.RequestCorrelationLossCount);
            }
            finally
            {
                adapter.SessionForTesting.SubmissionFailureForTesting = null;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Pendingless_viewport_apply_is_the_baseline_for_later_anchor_zoom()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 180, Height = 140, Content = control };
            window.Show();
            MapModel? model = null;
            R0CorrelationCollector? collector = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(-20, 10), 3);
                var initialViewport = new MapViewport(128, 96, 1);
                var updatedViewport = new MapViewport(180, 140, 1);
                control.EnableR0Correlation(observed.Enqueue);
                collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);

                model = new MapModel(adapter, initialCamera, initialViewport);
                model.SetContent(CreateMinimalContent());
                await model.StartAsync();
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && adapter.IsInputEnabled);
                Assert.True(adapter.IsInputEnabled);

                await EventuallyAsync(() => control.Bounds.Width == updatedViewport.Width
                    && control.Bounds.Height == updatedViewport.Height
                    && model.Snapshot.Viewport == updatedViewport
                    && adapter.AcceptedRevision == model.Snapshot.Revision);
                Assert.Null(adapter.FaultForTesting);
                Assert.Equal(updatedViewport, model.Snapshot.Viewport);

                var anchor = new ScreenPoint(23, 37);
                const double zoomDelta = 0.5;
                var expectedCamera = RelativeZoomForTest(initialCamera, updatedViewport, zoomDelta, anchor);
                Assert.True(adapter.RequestRelativeZoom(zoomDelta, anchor));
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && control.Center == expectedCamera.Center && control.Zoom == expectedCamera.Zoom);
                Assert.Equal(expectedCamera, model.Snapshot.Camera);
                Assert.Equal(expectedCamera.Center, control.Center);
                Assert.Equal(expectedCamera.Zoom, control.Zoom);

                var committed = Assert.Single(observed,
                    value => value.Kind == R0InternalEventKind.CameraCommitted);
                Assert.Equal(expectedCamera, committed.RequestKey.Camera);
                Assert.Equal(updatedViewport, committed.RequestKey.Viewport);
                Assert.Equal(0, collector.Ledger.RequestCorrelationLossCount);
                Assert.True(collector.Ledger.IsValid);
            }
            finally
            {
                if (model is not null) await model.DisposeAsync();
                window.Close();
                await control.DisposeAsync();
            }

            Assert.NotNull(collector);
            Assert.True(collector!.ReaderCompletion.IsCompleted);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Unapplied_programmatic_camera_before_relative_zoom_records_loss_without_false_commit()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            MapModel? model = null;
            R0CorrelationCollector? collector = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(-20, 10), 3);
                var initialViewport = new MapViewport(128, 96, 1);
                model = new MapModel(adapter, initialCamera, initialViewport);
                model.SetContent(CreateMinimalContent());
                await model.StartAsync();
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && adapter.IsInputEnabled);
                control.EnableR0Correlation(observed.Enqueue);
                collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);

                var externalCamera = new MapCamera(new LngLat(30, -10), 4);
                var anchor = new ScreenPoint(24, 31);
                const double zoomDelta = 0.5;
                var staleAdapterPrediction = RelativeZoomForTest(initialCamera, initialViewport, zoomDelta, anchor);

                model.SetCamera(externalCamera);
                Assert.True(adapter.RequestRelativeZoom(zoomDelta, anchor));
                var actualModelCamera = model.Snapshot.Camera;
                Assert.NotEqual(staleAdapterPrediction, actualModelCamera);

                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && control.Center == actualModelCamera.Center
                    && control.Zoom == actualModelCamera.Zoom);

                Assert.DoesNotContain(observed, value => value.Kind == R0InternalEventKind.CameraCommitted);
                Assert.Equal(1, collector.Ledger.RequestCorrelationLossCount);
                Assert.False(collector.Ledger.IsValid);
            }
            finally
            {
                if (model is not null) await model.DisposeAsync();
                window.Close();
                await control.DisposeAsync();
            }

            Assert.NotNull(collector);
            Assert.True(collector!.ReaderCompletion.IsCompleted);
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Input_sequence_exhaustion_records_one_opt_in_loss_and_preserves_off_behavior(bool correlationEnabled)
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            R0CorrelationCollector? collector = null;
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(1, 2), 3.5);
                var viewport = new MapViewport(128, 96, 1);
                await using var source = new MapModel(new SnapshotOnlyAdapter(), initialCamera, viewport);
                source.SetContent(CreateMinimalContent());
                await source.StartAsync();
                await adapter.ApplyAsync(source.Snapshot, CancellationToken.None);
                await EventuallyAsync(() => adapter.IsInputEnabled);

                if (correlationEnabled)
                {
                    control.EnableR0Correlation(observed.Enqueue);
                    collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);
                }

                adapter.SetInputSequenceForTesting(ulong.MaxValue - 1);
                Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(3, 4), 4)));
                Assert.Equal(ulong.MaxValue, adapter.InputSequenceForTesting);

                Assert.False(adapter.RequestCamera(new MapCamera(new LngLat(5, 6), 4)));
                Assert.False(adapter.RequestCamera(new MapCamera(new LngLat(7, 8), 4)));

                Assert.Equal(ulong.MaxValue, adapter.InputSequenceForTesting);
                Assert.IsType<OverflowException>(adapter.FaultForTesting);
                Assert.DoesNotContain(observed, value => value.Kind == R0InternalEventKind.CameraCommitted);
                if (correlationEnabled)
                {
                    Assert.Equal(1, collector!.Ledger.RequestCorrelationLossCount);
                    Assert.False(collector.Ledger.IsValid);
                }
                else
                {
                    Assert.Null(collector);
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
    public async Task Rejected_input_origin_retires_pending_key_and_invalidates_ledger_once()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(1, 2), 3.5);
                var viewport = new MapViewport(128, 96, 1);
                await using var source = new MapModel(new SnapshotOnlyAdapter(), initialCamera, viewport);
                source.SetContent(CreateMinimalContent());
                await source.StartAsync();
                await adapter.ApplyAsync(source.Snapshot, CancellationToken.None);
                await EventuallyAsync(() => adapter.IsInputEnabled);
                control.EnableR0Correlation(observed.Enqueue);
                var collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);

                var requested = new MapCamera(new LngLat(20, 30), 4.5);
                Assert.True(adapter.RequestCamera(requested));
                Assert.Equal(1, adapter.PendingR0InputCountForTesting);
                adapter.DeliverInputOriginResultForTesting(new HostingInputOriginResult(
                    1, HostingInputOriginOutcome.Rejected, source.Snapshot.Revision, requested, viewport));

                Assert.Equal(0, adapter.PendingR0InputCountForTesting);
                Assert.Equal(1, collector.Ledger.RequestCorrelationLossCount);
                Assert.False(collector.Ledger.IsValid);
                Assert.DoesNotContain(observed, value => value.Kind == R0InternalEventKind.CameraCommitted);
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
    public async Task Input_origin_callback_throw_uses_failure_hook_to_retire_pending_key()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            MapModel? model = null;
            AvaloniaMapPresentationAdapter? adapter = null;
            try
            {
                adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(1, 2), 3.5);
                var viewport = new MapViewport(128, 96, 1);
                model = new MapModel(adapter, initialCamera, viewport);
                model.SetContent(CreateMinimalContent());
                await model.StartAsync();
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && adapter.IsInputEnabled);
                control.EnableR0Correlation(observed.Enqueue);
                var collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);
                adapter.BeforeInputOriginResultForTesting = _ =>
                    throw new InvalidOperationException("Injected input-origin callback failure.");

                Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(20, 30), 4.5)));
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision);

                Assert.Equal(0, adapter.PendingR0InputCountForTesting);
                Assert.Equal(1, collector.Ledger.RequestCorrelationLossCount);
                Assert.False(collector.Ledger.IsValid);
                Assert.DoesNotContain(observed, value => value.Kind == R0InternalEventKind.CameraCommitted);
            }
            finally
            {
                if (adapter is not null)
                    adapter.BeforeInputOriginResultForTesting = null;
                if (model is not null)
                    await model.DisposeAsync();
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Pending_input_capacity_retires_oldest_keys_and_ignores_their_late_result()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(1, 2), 3.5);
                var viewport = new MapViewport(128, 96, 1);
                await using var source = new MapModel(new SnapshotOnlyAdapter(), initialCamera, viewport);
                source.SetContent(CreateMinimalContent());
                await source.StartAsync();
                await adapter.ApplyAsync(source.Snapshot, CancellationToken.None);
                await EventuallyAsync(() => adapter.IsInputEnabled);
                control.EnableR0Correlation(observed.Enqueue);
                var collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);

                var totalRequests = R0CorrelationCollector.DefaultCapacity + 2;
                for (var index = 1; index <= totalRequests; index++)
                {
                    var position = index / 10_000d;
                    Assert.True(adapter.RequestCamera(new MapCamera(new LngLat(position, position), 4)));
                }

                Assert.Equal((ulong)totalRequests, adapter.InputSequenceForTesting);
                Assert.Equal(R0CorrelationCollector.DefaultCapacity, adapter.PendingR0InputCountForTesting);
                Assert.Equal(2, collector.Ledger.RequestCorrelationLossCount);
                Assert.False(collector.Ledger.IsValid);
                Assert.DoesNotContain(observed, value => value.Kind == R0InternalEventKind.CameraCommitted);

                adapter.DeliverInputOriginResultForTesting(new HostingInputOriginResult(
                    1, HostingInputOriginOutcome.Changed, source.Snapshot.Revision, initialCamera, viewport));

                Assert.Equal(R0CorrelationCollector.DefaultCapacity, adapter.PendingR0InputCountForTesting);
                Assert.Equal(2, collector.Ledger.RequestCorrelationLossCount);
                Assert.DoesNotContain(observed, value => value.Kind == R0InternalEventKind.CameraCommitted);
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
    public async Task Stop_or_dispose_retires_pending_origin_before_late_result_and_stale_apply(bool dispose)
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            try
            {
                var adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(1, 2), 3.5);
                var viewport = new MapViewport(128, 96, 1);
                await using var source = new MapModel(new SnapshotOnlyAdapter(), initialCamera, viewport);
                source.SetContent(CreateMinimalContent());
                await source.StartAsync();
                var runningSnapshot = source.Snapshot;
                await adapter.ApplyAsync(runningSnapshot, CancellationToken.None);
                await EventuallyAsync(() => adapter.IsInputEnabled);
                control.EnableR0Correlation(observed.Enqueue);
                var collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);

                var requested = new MapCamera(new LngLat(20, 30), 4.5);
                Assert.True(adapter.RequestCamera(requested));
                Assert.Equal(1, adapter.PendingR0InputCountForTesting);

                source.SetCamera(new MapCamera(new LngLat(40, 50), 5));
                var latestRunningSnapshot = source.Snapshot;
                Assert.True(latestRunningSnapshot.Revision > runningSnapshot.Revision);
                await adapter.ApplyAsync(latestRunningSnapshot, CancellationToken.None);
                Assert.Equal(1, adapter.PendingR0InputCountForTesting);

                if (dispose)
                    await adapter.DisposeAsync();
                else
                    await adapter.StopAsync(CancellationToken.None);

                Assert.Equal(0, adapter.PendingR0InputCountForTesting);
                Assert.Equal(1, collector.Ledger.RequestCorrelationLossCount);
                Assert.False(collector.Ledger.IsValid);

                await source.StopAsync();
                var stoppedSnapshot = source.Snapshot;
                Assert.False(stoppedSnapshot.IsRunning);
                if (!dispose)
                    await adapter.ApplyAsync(stoppedSnapshot, CancellationToken.None);

                adapter.DeliverInputOriginResultForTesting(new HostingInputOriginResult(
                    1, HostingInputOriginOutcome.Changed, runningSnapshot.Revision + 1, requested, viewport));
                Assert.Equal(0, adapter.PendingR0InputCountForTesting);
                Assert.Equal(1, collector.Ledger.RequestCorrelationLossCount);
                Assert.DoesNotContain(observed, value => value.Kind == R0InternalEventKind.CameraCommitted);

                if (dispose)
                {
                    await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                        await adapter.ApplyAsync(runningSnapshot, CancellationToken.None));
                }
                else
                {
                    var stoppedRevision = adapter.AcceptedRevision;
                    await adapter.ApplyAsync(runningSnapshot, CancellationToken.None);
                    Assert.Equal(stoppedSnapshot.Revision, stoppedRevision);
                    Assert.Equal(stoppedRevision, adapter.AcceptedRevision);
                }

                Assert.False(adapter.IsInputEnabled);
                Assert.Equal(1, collector.Ledger.RequestCorrelationLossCount);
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
    public async Task Equal_input_after_programmatic_change_before_apply_runs_is_a_noop()
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var window = new Window { Width = 128, Height = 96, Content = control };
            window.Show();
            MapModel? model = null;
            AvaloniaMapPresentationAdapter? adapter = null;
            using var applyEntered = new ManualResetEventSlim();
            using var releaseApply = new ManualResetEventSlim();
            try
            {
                adapter = control.CreatePresentationAdapterForTesting();
                var initialCamera = new MapCamera(new LngLat(1, 2), 3.5);
                var viewport = new MapViewport(128, 96, 1);
                model = new MapModel(adapter, initialCamera, viewport);
                model.SetContent(CreateMinimalContent());
                await model.StartAsync();
                await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                    && adapter.IsInputEnabled);
                control.EnableR0Correlation(observed.Enqueue);
                var collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);

                var firstProgrammaticCamera = new MapCamera(new LngLat(11, 21), 4);
                var programmaticCamera = new MapCamera(new LngLat(30, 40), 5);
                var acceptedBeforeChange = adapter.AcceptedRevision;
                var applyCount = 0;
                adapter.BeforeApplyOnUiForTesting = snapshot =>
                {
                    Interlocked.Increment(ref applyCount);
                    if (snapshot.Camera != firstProgrammaticCamera)
                        return;
                    applyEntered.Set();
                    if (!releaseApply.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("The first programmatic Apply barrier was not released.");
                };

                var exercise = Task.Run(async () =>
                {
                    model.SetCamera(firstProgrammaticCamera);
                    Assert.True(applyEntered.Wait(TimeSpan.FromSeconds(10)),
                        "The first programmatic Apply did not reach its barrier.");

                    // Control's ApplyLoop is awaiting A here. B is queued in its
                    // single pending slot and cannot yet be submitted to adapter.ApplyAsync.
                    model.SetCamera(programmaticCamera);
                    Assert.Equal(programmaticCamera, model.Snapshot.Camera);
                    Assert.Equal(acceptedBeforeChange, adapter.AcceptedRevision);
                    Assert.Equal(1, Volatile.Read(ref applyCount));

                    Assert.True(adapter.RequestCamera(programmaticCamera));
                    Assert.Equal(1, control.R0RequestSequenceForTesting);
                    Assert.Equal(0, adapter.PendingR0InputCountForTesting);
                    Assert.DoesNotContain(observed, value => value.Kind == R0InternalEventKind.CameraCommitted);
                    Assert.Equal(1, collector.Ledger.RequestCorrelationLossCount);
                    Assert.False(collector.Ledger.IsValid);
                    Assert.Equal(1, Volatile.Read(ref applyCount));

                    releaseApply.Set();
                    await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision);
                    Assert.Equal(programmaticCamera, adapter.SnapshotForTesting!.Camera);
                    Assert.Equal(0, adapter.PendingR0InputCountForTesting);
                    Assert.DoesNotContain(observed, value => value.Kind == R0InternalEventKind.CameraCommitted);
                    Assert.Equal(1, collector.Ledger.RequestCorrelationLossCount);
                });

                try
                {
                    await exercise.WaitAsync(TimeSpan.FromSeconds(15));
                }
                finally
                {
                    releaseApply.Set();
                }
            }
            finally
            {
                releaseApply.Set();
                if (adapter is not null)
                    adapter.BeforeApplyOnUiForTesting = null;
                if (model is not null)
                    await model.DisposeAsync();
                window.Close();
                await control.DisposeAsync();
            }
        });
    }

    [Fact]
    public void Null_collector_off_path_does_not_allocate_or_enqueue()
    {
        var key = CreateRequestKey();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var accepted = false;
        for (var index = 0; index < 10_000; index++)
        {
            accepted |= R0InternalEvent.TryWriteIfEnabled(
                null,
                R0InternalEventKind.CameraCommitted,
                key);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.False(accepted);
        Assert.Equal(0, allocated);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Slow_sink_runs_on_reader_and_does_not_block_producer_writes()
    {
        using var sinkStarted = new ManualResetEventSlim();
        using var releaseSink = new ManualResetEventSlim();
        var received = new ConcurrentQueue<R0InternalEvent>();
        var sinkCalls = 0;
        await using var collector = new R0CorrelationCollector(value =>
        {
            received.Enqueue(value);
            if (Interlocked.Increment(ref sinkCalls) == 1)
            {
                sinkStarted.Set();
                releaseSink.Wait();
            }
        }, capacity: 2);

        var key = CreateRequestKey();
        var firstWrite = Task.Run(() => R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, key));
        Assert.True(await firstWrite.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.True(sinkStarted.Wait(TimeSpan.FromSeconds(1)));

        try
        {
            var secondWrite = Task.Run(() => R0InternalEvent.TryWriteIfEnabled(
                collector, R0InternalEventKind.CameraCommitted, key));
            Assert.True(await secondWrite.WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            releaseSink.Set();
        }

        await collector.DisposeAsync();

        Assert.Equal(2, received.Count);
        Assert.True(collector.Ledger.IsValid);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Full_queue_returns_false_and_records_first_drop()
    {
        using var sinkStarted = new ManualResetEventSlim();
        using var releaseSink = new ManualResetEventSlim();
        await using var collector = new R0CorrelationCollector(value =>
        {
            sinkStarted.Set();
            releaseSink.Wait();
        }, capacity: 1);

        var firstKey = CreateRequestKey(1);
        var secondKey = CreateRequestKey(2);
        var thirdKey = CreateRequestKey(3);
        Assert.True(R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, firstKey));
        Assert.True(sinkStarted.Wait(TimeSpan.FromSeconds(1)));

        try
        {
            Assert.True(R0InternalEvent.TryWriteIfEnabled(
                collector, R0InternalEventKind.CameraCommitted, secondKey));
            Assert.False(R0InternalEvent.TryWriteIfEnabled(
                collector, R0InternalEventKind.CameraCommitted, thirdKey));
            Assert.Equal(1, collector.Ledger.DroppedEventCount);
            Assert.Equal(R0CorrelationDropReason.QueueFull, collector.Ledger.FirstDropReason);
        }
        finally
        {
            releaseSink.Set();
        }

        await collector.DisposeAsync();
        var afterCloseKey = CreateRequestKey(4);
        Assert.False(R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, afterCloseKey));
        Assert.Equal(2, collector.Ledger.DroppedEventCount);
        Assert.Equal(R0CorrelationDropReason.QueueFull, collector.Ledger.FirstDropReason);
        Assert.False(collector.Ledger.IsValid);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Producer_failure_and_queue_drop_are_independent_ledger_entries()
    {
        using var sinkStarted = new ManualResetEventSlim();
        using var releaseSink = new ManualResetEventSlim();
        await using var collector = new R0CorrelationCollector(_ =>
        {
            sinkStarted.Set();
            releaseSink.Wait();
        }, capacity: 1);

        var key = CreateRequestKey();
        Assert.True(R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, key));
        Assert.True(sinkStarted.Wait(TimeSpan.FromSeconds(1)));
        Assert.True(R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, key));
        Assert.False(R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, key));

        var firstProducerFailure = new InvalidOperationException("first producer failure");
        var secondProducerFailure = new ArgumentException("second producer failure");
        collector.RecordProducerFailure(firstProducerFailure);
        collector.RecordProducerFailure(secondProducerFailure);
        var ledger = collector.Ledger;
        Assert.Equal(1, ledger.DroppedEventCount);
        Assert.Equal(R0CorrelationDropReason.QueueFull, ledger.FirstDropReason);
        Assert.Equal(2, ledger.ProducerFailureCount);
        Assert.Same(firstProducerFailure, ledger.FirstProducerException);
        Assert.Equal(0, ledger.SinkFailureCount);
        Assert.Null(ledger.FirstSinkException);
        Assert.Null(ledger.ReaderException);
        Assert.False(ledger.DrainTimedOut);
        Assert.Equal(0, ledger.RequestCorrelationLossCount);
        Assert.False(ledger.IsValid);

        releaseSink.Set();
        await collector.DisposeAsync();
        Assert.Same(firstProducerFailure, collector.Ledger.FirstProducerException);
        Assert.Equal(1, collector.Ledger.DroppedEventCount);
    }

    [Fact]
    public async Task Sink_exception_is_ledgered_and_reader_continues()
    {
        var calls = 0;
        await using var collector = new R0CorrelationCollector(_ =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("sink failed");
        }, capacity: 4);

        var key = CreateRequestKey();
        for (var index = 0; index < 3; index++)
        {
            Assert.True(R0InternalEvent.TryWriteIfEnabled(
                collector, R0InternalEventKind.CameraCommitted, key));
        }

        await collector.DisposeAsync();

        Assert.Equal(3, calls);
        Assert.Equal(3, collector.Ledger.SinkFailureCount);
        Assert.IsType<InvalidOperationException>(collector.Ledger.FirstSinkException);
        Assert.Null(collector.Ledger.ReaderException);
        Assert.False(collector.Ledger.IsValid);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Drain_timeout_discards_queued_events_after_the_inflight_sink_returns()
    {
        using var sinkStarted = new ManualResetEventSlim();
        using var releaseSink = new ManualResetEventSlim();
        var calls = 0;
        await using var collector = new R0CorrelationCollector(_ =>
        {
            Interlocked.Increment(ref calls);
            sinkStarted.Set();
            releaseSink.Wait();
        }, capacity: 3, drainTimeout: TimeSpan.FromMilliseconds(50));

        var firstKey = CreateRequestKey(1);
        Assert.True(R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, firstKey));
        Assert.True(sinkStarted.Wait(TimeSpan.FromSeconds(1)));
        var secondKey = CreateRequestKey(2);
        var thirdKey = CreateRequestKey(3);
        Assert.True(R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, secondKey));
        Assert.True(R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, thirdKey));

        try
        {
            var dispose = collector.DisposeAsync().AsTask();
            await dispose.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.True(collector.Ledger.DrainTimedOut);
            Assert.False(collector.Ledger.IsValid);
            Assert.Equal(1, calls);
        }
        finally
        {
            releaseSink.Set();
        }

        await collector.ReaderCompletion.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, calls);
        Assert.Equal(2, collector.Ledger.DroppedEventCount);
        Assert.Equal(R0CorrelationDropReason.DrainTimedOut, collector.Ledger.FirstDropReason);
    }

    [Theory]
    [InlineData((int)R0InternalEventKind.CameraCommitted, (int)R0EventKind.CameraCommitted, (int)R0ClockAcquisitionPoint.CameraCommitted, false, false, false)]
    [InlineData((int)R0InternalEventKind.SessionSubmitted, (int)R0EventKind.SessionSubmitted, (int)R0ClockAcquisitionPoint.SessionSubmitted, true, true, false)]
    [InlineData((int)R0InternalEventKind.FrameAcquired, (int)R0EventKind.FrameAcquired, (int)R0ClockAcquisitionPoint.FrameAcquired, true, true, false)]
    [InlineData((int)R0InternalEventKind.SkiaDrawStarted, (int)R0EventKind.SkiaDrawStarted, (int)R0ClockAcquisitionPoint.SkiaDrawStarted, true, true, true)]
    [InlineData((int)R0InternalEventKind.SkiaDrawCompleted, (int)R0EventKind.SkiaDrawCompleted, (int)R0ClockAcquisitionPoint.SkiaDrawCompleted, true, true, true)]
    [InlineData((int)R0InternalEventKind.AdapterAccepted, (int)R0EventKind.AdapterAccepted, (int)R0ClockAcquisitionPoint.AdapterAccepted, true, true, true)]
    public void Each_internal_event_kind_projects_to_valid_protocol_shape(
        int internalKindValue,
        int protocolKindValue,
        int acquisitionPointValue,
        bool hasGeneration,
        bool hasSubmissionRevision,
        bool hasPresentationRevision)
    {
        const string runId = "r0-b1-test";
        var internalKind = (R0InternalEventKind)internalKindValue;
        var protocolKind = (R0EventKind)protocolKindValue;
        var acquisitionPoint = (R0ClockAcquisitionPoint)acquisitionPointValue;
        var value = CreateInternalEvent(internalKind);

        var clockEvent = ToClockEvent(value, runId);
        clockEvent.Validate();
        var requestRecord = ToRequestRecord(value, runId);
        requestRecord.Validate();
        var batch = new R0CorrelationBatch(
            R0ProtocolSchema.CurrentVersion,
            runId,
            new[] { requestRecord },
            new[]
            {
                new R0AttemptRecord(
                    R0ProtocolSchema.CurrentVersion,
                    runId,
                    "attempt-1",
                    R0AttemptValidity.Invalid("B1 fixture has no external capture")),
            },
            new[] { clockEvent });
        batch.Validate();

        Assert.Equal("17", clockEvent.RequestId);
        Assert.Equal(protocolKind, clockEvent.Kind);
        Assert.Equal(acquisitionPoint, clockEvent.Clock.AcquisitionPoint);
        Assert.Equal(123_456, clockEvent.Clock.Timestamp);
        Assert.Equal(runId, clockEvent.Clock.Origin.RunId);
        Assert.Equal(hasGeneration, clockEvent.ObservedGeneration.HasValue);
        Assert.Equal(hasSubmissionRevision, clockEvent.ObservedSubmissionRevision.HasValue);
        Assert.Equal(hasPresentationRevision, clockEvent.ObservedPresentationRevision.HasValue);
        Assert.Equal(value.RequestKey.Sequence, requestRecord.Sequence);
        Assert.Equal("17", requestRecord.RequestId);
        Assert.Equal(CameraChecksum(value.RequestKey.Camera), requestRecord.ExpectedCameraChecksum);
        Assert.Equal(value.Generation, requestRecord.ExpectedGeneration);
        Assert.Equal(value.SubmissionRevision, requestRecord.ExpectedSubmissionRevision);
        Assert.Equal(value.PresentationRevision, requestRecord.ExpectedPresentationRevision);
        Assert.Equal(800, value.RequestKey.Viewport.Width);
        Assert.Equal(600, value.RequestKey.Viewport.Height);
        Assert.Equal(1, value.RequestKey.Viewport.DeviceScale);
        if (value.HostingFrame is { } hostingFrame)
        {
            Assert.Equal(hostingFrame.Generation, requestRecord.ExpectedGeneration);
            Assert.Equal(hostingFrame.SubmissionRevision, requestRecord.ExpectedSubmissionRevision);
            Assert.Equal(hostingFrame.PresentationRevision, requestRecord.ExpectedPresentationRevision);
        }
    }

    [Theory]
    [InlineData((int)R0InternalEventKind.DrawFault)]
    [InlineData((int)R0InternalEventKind.SkiaDrawAborted)]
    public void Draw_fault_is_not_fabricated_as_a_clock_event(int kind)
    {
        var value = CreateInternalEvent((R0InternalEventKind)kind);

        Assert.Throws<ArgumentOutOfRangeException>(() => ToClockEvent(value, "r0-b1-test"));
        Assert.Equal(5, value.HostingFrame?.PresentationRevision);
    }

    // The injected apply already advanced AcceptedRevision. Wait for the model's
    // real apply loop too, or the next input can supersede the pending origin.
    private static Task WaitForQueuedApplyAsync(MapModel model) =>
        ((Task)typeof(MapModel).GetField("_applyCompletion", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(model)!).WaitAsync(TimeSpan.FromSeconds(5));

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() >= deadline)
                Assert.Fail("Condition did not become true within five seconds.");
            await Task.Delay(10);
        }
    }

    private static async Task<AdapterParitySnapshot> RunAdapterParityCaseAsync(
        MapContent content,
        bool enableCorrelation)
    {
        var observed = new ConcurrentQueue<R0InternalEvent>();
        var control = new MapControl();
        var window = new Window { Width = 128, Height = 96, Content = control };
        window.Show();
        MapModel? model = null;
        try
        {
            var adapter = control.CreatePresentationAdapterForTesting();
            if (enableCorrelation) control.EnableR0Correlation(observed.Enqueue);
            model = new MapModel(
                adapter,
                new MapCamera(new LngLat(0, 0), 0),
                new MapViewport(128, 96, 1));
            model.SetContent(content);
            await model.StartAsync();
            await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                && adapter.IsInputEnabled
                && control.AdapterFrameLifetimeForTesting is not null);

            var requestedCamera = new MapCamera(new LngLat(0.1, 0.1), 0.25);
            Assert.True(adapter.RequestCamera(requestedCamera));
            await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                && control.AdapterAcceptedSnapshotForTesting?.Camera == requestedCamera
                && control.AdapterFrameIdentityForTesting?.IsComplete == true
                && control.AdapterFrameLifetimeForTesting?.IsSeparated == true
                && !control.SeparatedFramePendingForTesting);

            var frameOwner = Assert.IsType<AcceptedFrameLifetime>(control.AdapterFrameLifetimeForTesting);
            Assert.True(frameOwner.IsSeparated);
            var frame = frameOwner.Frame;
            if (enableCorrelation)
            {
                var key = Assert.Single(observed, value =>
                    value.Kind == R0InternalEventKind.CameraCommitted
                    && value.RequestKey.Camera == requestedCamera).RequestKey;
                await EventuallyAsync(() => observed.Any(value =>
                    value.Kind == R0InternalEventKind.AdapterAccepted
                    && value.RequestKey == key
                    && value.HostingFrame == frame.HostingFrame));
                var collector = control.R0CorrelationCollectorForTesting!;
                await collector.DisposeAsync();
                await collector.ReaderCompletion;
                Assert.Single(observed, e => e.HostingFrame == frame.HostingFrame
                    && e.Kind == R0InternalEventKind.SkiaDrawCompleted);
            }
            else
            {
                Assert.Empty(observed);
                Assert.Null(frame.RequestCorrelationForTesting);
                Assert.Null(control.R0CorrelationCollectorForTesting);
            }

            var identity = Assert.IsType<AdapterFrameIdentity>(control.AdapterFrameIdentityForTesting);
            var operation = Assert.IsType<FrameDrawOperation>(control.AdapterDrawOperationForTesting);
            Assert.Same(frameOwner, operation.AcceptedFrameLifetimeForTesting);
            Assert.Equal(frame.HostingFrame, operation.HostingFrameForTesting);
            var physical = frame.Viewport.Metrics.PhysicalSize;
            using var feature = new CorrelationSkiaFeature(
                Math.Max(1, checked((int)Math.Ceiling(physical.Width))),
                Math.Max(1, checked((int)Math.Ceiling(physical.Height))));
            var initialPixels = feature.SnapshotPixels();
            var eventCount = observed.Count;
            operation.RenderForTesting(feature);
            if (enableCorrelation)
            {
                Assert.Equal(eventCount, observed.Count);
                Assert.True(control.R0CorrelationCollectorForTesting!.Ledger.IsValid);
            }

            return new AdapterParitySnapshot(
                feature.SnapshotPixels(),
                initialPixels,
                identity,
                frame.HostingFrame,
                frameOwner.ReferenceCountForTesting,
                frameOwner.BaseDisposeCountForTesting,
                frameOwner.IsFrameDisposedForTesting,
                Assert.IsType<AttributionSnapshot>(control.CurrentAttribution));
        }
        finally
        {
            if (model is not null) await model.DisposeAsync();
            window.Close();
            await control.DisposeAsync();
        }
    }

    private static async Task<ActiveR0Harness> StartActiveR0HarnessAsync(
        ConcurrentQueue<R0InternalEvent> observed,
        Action<R0InternalEvent>? sink = null)
    {
        var control = new MapControl();
        var window = new Window { Width = 128, Height = 96, Content = control };
        window.Show();
        MapModel? model = null;
        try
        {
            var adapter = control.CreatePresentationAdapterForTesting();
            model = new MapModel(
                adapter,
                new MapCamera(new LngLat(1, 2), 3.5),
                new MapViewport(128, 96, 1));
            model.SetContent(CreateMinimalContent());
            await model.StartAsync();
            await EventuallyAsync(() => adapter.AcceptedRevision == model.Snapshot.Revision
                && adapter.IsInputEnabled);

            control.EnableR0Correlation(sink ?? (value => observed.Enqueue(value)));
            var collector = Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);
            return new ActiveR0Harness(window, control, adapter, model, collector);
        }
        catch
        {
            if (model is not null) await model.DisposeAsync();
            window.Close();
            await control.DisposeAsync();
            throw;
        }
    }

    private static SingleSourceHarness CreateSingleSourceControllerHarness(bool withRuntimeBinding = true)
    {
        var content = CreateMinimalContent();
        var source = new SingleSourceMvtSource("r0", CreateSingleSourceMvt());
        var initialCamera = new MapCamera(new LngLat(-1, -1), 1);
        var viewport = new ViewportSnapshot(
            ToCameraState(initialCamera),
            new ViewportMetrics(new SizeD(128, 96), 1));
        var controller = new MapController(
            viewport,
            renderer: null,
            new TileLoadCoordinatorOptions(2, 2, 1));
        controller.SetSource(source);
        controller.SetStyle(content.Style.Style);
        if (withRuntimeBinding)
            controller.SetStyleRuntimeBinding(content.RuntimeBinding);
        controller.Attach();
        return new SingleSourceHarness(controller, source);
    }

    private static async Task<MapFrame> AcquireSingleSourceFrameAsync(MapController controller)
    {
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
        while (true)
        {
            var frame = controller.TryAcquireFrameForTesting();
            if (frame is not null) return frame;
            if (Stopwatch.GetTimestamp() >= deadline)
                Assert.Fail("A ready single-source frame was not produced within five seconds.");
            await Task.Delay(10);
        }
    }

    private static void RenderFrame(MapFrame frame)
    {
        var size = frame.Viewport.Metrics.PhysicalSize;
        var width = Math.Max(1, checked((int)Math.Ceiling(size.Width)));
        var height = Math.Max(1, checked((int)Math.Ceiling(size.Height)));
        using var target = SKSurface.Create(new SKImageInfo(
            width,
            height,
            SKColorType.Rgba8888,
            SKAlphaType.Premul));
        Assert.NotNull(target);
        using var surface = SkiaRenderSurface.Borrow(
            target!.Canvas,
            new SizeD(width, height),
            new PhysicalPoint(0, 0));
        frame.Render(surface);
    }

    private static CameraState ToCameraState(MapCamera camera) =>
        new(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero);

    private static R0RequestKey CreateSingleSourceKey(long sequence, MapCamera camera) =>
        new(sequence, camera, new MapViewport(128, 96, 1));

    private static byte[] CreateSingleSourceMvt()
    {
        var geometry = new List<byte>();
        WriteMvtVarint(geometry, 9); // MoveTo(1)
        WriteMvtVarint(geometry, ZigZag(24));
        WriteMvtVarint(geometry, ZigZag(24));
        WriteMvtVarint(geometry, 10); // LineTo(1)
        WriteMvtVarint(geometry, ZigZag(160));
        WriteMvtVarint(geometry, ZigZag(0));

        var feature = new List<byte>();
        WriteMvtTag(feature, 3, 0);
        WriteMvtVarint(feature, 2); // line geometry
        WriteMvtTag(feature, 4, 2);
        WriteMvtBytes(feature, geometry.ToArray());

        var layer = new List<byte>();
        WriteMvtTag(layer, 1, 2);
        WriteMvtBytes(layer, Encoding.UTF8.GetBytes("roads"));
        WriteMvtTag(layer, 2, 2);
        WriteMvtBytes(layer, feature.ToArray());
        WriteMvtTag(layer, 5, 0);
        WriteMvtVarint(layer, 512);
        WriteMvtTag(layer, 15, 0);
        WriteMvtVarint(layer, 2);

        var tile = new List<byte>();
        WriteMvtTag(tile, 3, 2);
        WriteMvtBytes(tile, layer.ToArray());
        return tile.ToArray();
    }

    private static byte[] CreateRenderableLineMvt()
    {
        var geometry = new List<byte>();
        WriteMvtVarint(geometry, 9); // MoveTo(1)
        WriteMvtVarint(geometry, ZigZag(0));
        WriteMvtVarint(geometry, ZigZag(256));
        WriteMvtVarint(geometry, 10); // LineTo(1)
        WriteMvtVarint(geometry, ZigZag(512));
        WriteMvtVarint(geometry, ZigZag(0));

        var feature = new List<byte>();
        WriteMvtTag(feature, 3, 0);
        WriteMvtVarint(feature, 2); // line geometry
        WriteMvtTag(feature, 4, 2);
        WriteMvtBytes(feature, geometry.ToArray());

        var layer = new List<byte>();
        WriteMvtTag(layer, 1, 2);
        WriteMvtBytes(layer, Encoding.UTF8.GetBytes("roads"));
        WriteMvtTag(layer, 2, 2);
        WriteMvtBytes(layer, feature.ToArray());
        WriteMvtTag(layer, 5, 0);
        WriteMvtVarint(layer, 512);
        WriteMvtTag(layer, 15, 0);
        WriteMvtVarint(layer, 2);

        var tile = new List<byte>();
        WriteMvtTag(tile, 3, 2);
        WriteMvtBytes(tile, layer.ToArray());
        return tile.ToArray();
    }

    private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

    private static void WriteMvtTag(List<byte> output, int field, int wireType) =>
        WriteMvtVarint(output, checked((uint)((field << 3) | wireType)));

    private static void WriteMvtBytes(List<byte> output, byte[] value)
    {
        WriteMvtVarint(output, checked((uint)value.Length));
        output.AddRange(value);
    }

    private static void WriteMvtVarint(List<byte> output, uint value)
    {
        while (value >= 0x80)
        {
            output.Add((byte)(value | 0x80));
            value >>= 7;
        }
        output.Add((byte)value);
    }

    private sealed class SingleSourceMvtSource(string id, byte[] payload) : IMvtTileSource, IAsyncDisposable
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new(id, new TilePyramidSpec(0, 4, wrapX: true));

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, payload));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SingleSourceHarness : IAsyncDisposable
    {
        private readonly SingleSourceMvtSource _source;

        internal SingleSourceHarness(MapController controller, SingleSourceMvtSource source)
        {
            Controller = controller;
            _source = source;
        }

        internal MapController Controller { get; }

        internal ValueTask DisposeSourceAsync() => _source.DisposeAsync();

        public async ValueTask DisposeAsync()
        {
            await Controller.DisposeAsync();
            await _source.DisposeAsync();
        }
    }

    private sealed class ActiveR0Harness(
        Window window,
        MapControl control,
        AvaloniaMapPresentationAdapter adapter,
        MapModel model,
        R0CorrelationCollector collector) : IAsyncDisposable
    {
        internal MapControl Control { get; } = control;
        internal AvaloniaMapPresentationAdapter Adapter { get; } = adapter;
        internal MapModel Model { get; } = model;
        internal R0CorrelationCollector Collector { get; } = collector;

        public async ValueTask DisposeAsync()
        {
            try { await Model.DisposeAsync(); }
            finally
            {
                window.Close();
                await Control.DisposeAsync();
            }
        }
    }

    private sealed record AdapterParitySnapshot(
        uint[] Pixels,
        uint[] InitialPixels,
        AdapterFrameIdentity Identity,
        HostingFrameId HostingFrame,
        int OwnerReferenceCount,
        int OwnerBaseDisposeCount,
        bool OwnerFrameDisposed,
        AttributionSnapshot Attribution);

    private sealed class CorrelationSkiaFeature : ISkiaSharpApiLeaseFeature, IDisposable
    {
        private readonly SKSurface _surface;
        private int _disposed;
        internal Exception? LeaseFailure { get; init; }

        internal CorrelationSkiaFeature(int width, int height)
        {
            _surface = SKSurface.Create(new SKImageInfo(
                    width,
                    height,
                    SKColorType.Rgba8888,
                SKAlphaType.Premul))
                ?? throw new InvalidOperationException("Could not create the correlation test surface.");
            _surface.Canvas.Clear(new SKColor(171, 37, 211, 255));
        }

        public ISkiaSharpApiLease Lease()
        {
            if (LeaseFailure is { } failure) throw failure;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return new CorrelationSkiaLease(_surface);
        }

        internal uint[] SnapshotPixels()
        {
            using var image = _surface.Snapshot();
            using var pixels = image.PeekPixels();
            var result = new uint[image.Width * image.Height];
            var offset = 0;
            for (var y = 0; y < image.Height; y++)
            for (var x = 0; x < image.Width; x++)
                result[offset++] = (uint)pixels!.GetPixelColor(x, y);
            return result;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _surface.Dispose();
        }

        private sealed class CorrelationSkiaLease(SKSurface surface) : ISkiaSharpApiLease
        {
            public SKCanvas SkCanvas => surface.Canvas;
            public GRContext? GrContext => null;
            public SKSurface SkSurface => surface;
            public double CurrentOpacity => 1;
            public ISkiaSharpPlatformGraphicsApiLease? TryLeasePlatformGraphicsApi() => null;
            public void Dispose() { }
        }
    }

    private static async Task<(bool Accepted, MapViewport RequestedViewport, ulong InputSequence)>
        RunViewportSnapshotSyncCaseAsync(bool enableCorrelation)
    {
        var control = new MapControl();
        var window = new Window { Width = 100, Height = 80, Content = control };
        window.Show();
        try
        {
            var adapter = control.CreatePresentationAdapterForTesting();
            if (enableCorrelation)
                control.EnableR0Correlation(static _ => { });

            var content = CreateMinimalContent();
            var cameraA = new MapCamera(new LngLat(1, 2), 3.5);
            var viewportV1 = new MapViewport(100, 80, 1);
            var viewportV2 = new MapViewport(120, 90, 1.5);
            await using var snapshotSource = new MapModel(new SnapshotOnlyAdapter(), cameraA, viewportV1);
            snapshotSource.SetContent(content);
            await snapshotSource.StartAsync();
            await adapter.ApplyAsync(snapshotSource.Snapshot, CancellationToken.None);
            Assert.True(adapter.IsInputEnabled);

            var cameraB = new MapCamera(new LngLat(10, 20), 4);
            var viewportEvents = new List<MapViewportRequestedEventArgs>();
            adapter.ViewportRequested += (_, args) => viewportEvents.Add(args);
            Assert.True(adapter.RequestCamera(cameraB));

            snapshotSource.SetCamera(cameraB);
            snapshotSource.SetViewport(viewportV2);
            await adapter.ApplyAsync(snapshotSource.Snapshot, CancellationToken.None);

            var accepted = adapter.RequestViewport(viewportV1);
            return (
                accepted,
                viewportEvents.Count == 1 ? viewportEvents[0].Viewport : default,
                adapter.InputSequenceForTesting);
        }
        finally
        {
            window.Close();
            await control.DisposeAsync();
        }
    }

    private static MapCamera RelativeZoomForTest(
        MapCamera current,
        MapViewport viewport,
        double zoomDelta,
        ScreenPoint anchor)
    {
        var zoom = Math.Clamp(current.Zoom + zoomDelta, 0, TileId.MaxZoomLevel);
        var metrics = new ViewportMetrics(new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale);
        var center = WebMercator.Project(current.Center);
        var before = new ScreenProjector(new ViewportSnapshot(
            new CameraState(center, current.Zoom, 0, Insets.Zero), metrics));
        var after = new ScreenProjector(new ViewportSnapshot(
            new CameraState(center, zoom, 0, Insets.Zero), metrics));
        var oldAnchor = before.Unproject(anchor);
        var newAnchor = after.Unproject(anchor);
        var nextCenter = WebMercator.Unproject(new WorldXY(
            center.X + oldAnchor.X - newAnchor.X,
            center.Y + oldAnchor.Y - newAnchor.Y));
        return new MapCamera(nextCenter, zoom);
    }

    private static MapContent CreateMinimalContent()
    {
        const string json = "{\"version\":8,\"sources\":{\"r0\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"r0-line\",\"type\":\"line\",\"source\":\"r0\",\"source-layer\":\"roads\"}]}";
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var inputs = new[]
        {
            new AttributionDeclarationInput(
                AttributionInputKind.Caller,
                0,
                AttributionDeclaration.NotRequired("R0 camera-key test")),
        };
        var source = new NoDataSource("r0");
        var sourceBinding = MapSourceBinding.CreateCaller(
            source,
            context.Style,
            source.Descriptor.Id,
            "r0-camera-key-test",
            AttributionResourceOriginKind.Caller,
            inputs);
        return new MapContent(
            new[] { sourceBinding },
            MapStyleBinding.Create(context.Style, inputs),
            new StyleRuntimeBinding(context, new NotFoundResolver()),
            Array.Empty<MapAssetBinding>(),
            AttributionPolicy.RequireResolved);
    }

    private static MapContent CreateRenderableContent(SingleSourceMvtSource source)
    {
        const string json = "{\"version\":8,\"sources\":{\"r0\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"r0-line\",\"type\":\"line\",\"source\":\"r0\",\"source-layer\":\"roads\",\"paint\":{\"line-color\":\"#ff0000\",\"line-width\":8}}]}";
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var inputs = new[]
        {
            new AttributionDeclarationInput(
                AttributionInputKind.Caller,
                0,
                AttributionDeclaration.NotRequired("R0 draw boundary test")),
        };
        var sourceBinding = MapSourceBinding.CreateCaller(
            source,
            context.Style,
            source.Descriptor.Id,
            "r0-draw-boundary-test",
            AttributionResourceOriginKind.Caller,
            inputs);
        return new MapContent(
            [sourceBinding],
            MapStyleBinding.Create(context.Style, inputs),
            new StyleRuntimeBinding(context, new NotFoundResolver()),
            Array.Empty<MapAssetBinding>(),
            AttributionPolicy.RequireResolved);
    }

    private sealed class NotFoundResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class SnapshotOnlyAdapter : IMapPresentationAdapter
    {
        public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }

        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask StopAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoDataSource(string id) : IMvtTileSource, IAsyncDisposable
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 4, true));

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromNoData(tile, NoDataReason.NotFound));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static R0ClockEvent ToClockEvent(R0InternalEvent value, string runId)
    {
        var (kind, point, hasSubmission, hasPresentation) = value.Kind switch
        {
            R0InternalEventKind.CameraCommitted =>
                (R0EventKind.CameraCommitted, R0ClockAcquisitionPoint.CameraCommitted, false, false),
            R0InternalEventKind.SessionSubmitted =>
                (R0EventKind.SessionSubmitted, R0ClockAcquisitionPoint.SessionSubmitted, true, false),
            R0InternalEventKind.FrameAcquired =>
                (R0EventKind.FrameAcquired, R0ClockAcquisitionPoint.FrameAcquired, true, false),
            R0InternalEventKind.SkiaDrawStarted =>
                (R0EventKind.SkiaDrawStarted, R0ClockAcquisitionPoint.SkiaDrawStarted, true, true),
            R0InternalEventKind.SkiaDrawCompleted =>
                (R0EventKind.SkiaDrawCompleted, R0ClockAcquisitionPoint.SkiaDrawCompleted, true, true),
            R0InternalEventKind.AdapterAccepted =>
                (R0EventKind.AdapterAccepted, R0ClockAcquisitionPoint.AdapterAccepted, true, true),
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };
        var cameraChecksum = CameraChecksum(value.RequestKey.Camera);
        return new R0ClockEvent(
            R0ProtocolSchema.CurrentVersion,
            runId,
            value.RequestKey.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
            kind,
            R0ClockPoint.FromStopwatch(runId, point, value.StopwatchTicks, processId: "r0-b1-test"),
            cameraChecksum,
            hasSubmission ? value.Generation : null,
            hasSubmission ? value.SubmissionRevision : null,
            hasPresentation ? value.PresentationRevision : null);
    }

    private static R0RequestRecord ToRequestRecord(R0InternalEvent value, string runId) => new(
        R0ProtocolSchema.CurrentVersion,
        runId,
        value.RequestKey.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
        value.RequestKey.Sequence,
        R0InternalDisposition.Accepted(),
        R0VisibilityDisposition.Aborted("external capture is outside B1"),
        CameraChecksum(value.RequestKey.Camera),
        value.Generation,
        value.SubmissionRevision,
        value.PresentationRevision);

    private static R0InternalEvent CreateInternalEvent(R0InternalEventKind kind)
    {
        var key = CreateRequestKey(sequence: 17);
        return kind switch
        {
            R0InternalEventKind.CameraCommitted =>
                new R0InternalEvent(kind, 123_456, key),
            R0InternalEventKind.SessionSubmitted =>
                new R0InternalEvent(kind, 123_456, key, generation: 3, submissionRevision: 4),
            R0InternalEventKind.FrameAcquired
                or R0InternalEventKind.SkiaDrawStarted
                or R0InternalEventKind.SkiaDrawCompleted
                or R0InternalEventKind.AdapterAccepted
                or R0InternalEventKind.DrawFault
                or R0InternalEventKind.SkiaDrawAborted =>
                new R0InternalEvent(
                    kind,
                    123_456,
                    key,
                    generation: 3,
                    submissionRevision: 4,
                    presentationRevision: 5,
                    hostingFrame: new HostingFrameId(3, 4, 5, new string('a', 64), new string('b', 64))),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private static string CameraChecksum(MapCamera camera) => R0ProtocolJson.Digest(new R0CameraSpec(
        camera.Center.Longitude,
        camera.Center.Latitude,
        camera.Zoom,
        Bearing: 0,
        Pitch: 0));

    private static R0RequestKey CreateRequestKey(long sequence = 1) => new(
        sequence,
        new MapCamera(new LngLat(139.7, 35.6), 12),
        new MapViewport(800, 600, 1));
}
