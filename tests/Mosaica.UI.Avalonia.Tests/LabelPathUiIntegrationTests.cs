using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class LabelPathUiIntegrationTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public void A6a_ReadyAdmissionKeepsProductionInvalidateEvenWhenCommitIsNotObserved()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var collector = new LabelPathDiagnosticCollector();
            var sink = new Sink();
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
            var control = new MapControl();
            var invalidations = 0;
            var previousObserver = MapControl.InvalidateVisualObserverForTesting;
            MapControl.InvalidateVisualObserverForTesting = () => invalidations++;
            try
            {
                var source = new Source(returnData: true);
                control.Source = source;
                control.StyleRuntimeBinding = new StyleRuntimeBinding(
                    Context(),
                    new NoopResolver(),
                    diagnosticSink: sink);
                control.Controller.Attach();
                control.Controller.WaitForReadyMonitorQuiescenceForTesting()
                    .GetAwaiter()
                    .GetResult();
                Assert.NotNull(control.Controller.CurrentHandle);
                var handle = control.Controller.CurrentHandle!;
                invalidations = 0;
                var before = control.InvalidateRequestCount;
                var identity = new UiInvalidationTraceId(
                    1,
                    control.Controller.Epoch,
                    1,
                    control.Controller.Epoch,
                    handle.Generation,
                    control.Controller.SessionGenerationForTesting,
                    1);
                control.ApplyReadyNotificationForTesting(
                    new MapController.ReadyNotification(
                        control.Controller.Epoch,
                        handle,
                        source,
                        control.Controller.Style!,
                        identity));
                Assert.Equal(before + 1, control.InvalidateRequestCount);
                Assert.True(invalidations >= 1);

                var attempt = Assert.IsType<UiRenderAttemptId>(control.Controller.BeginUiRenderAttempt());
                Assert.Equal(before + 1, attempt.FirstInvalidateSequence);
                Assert.Equal(before + 1, attempt.LastInvalidateSequence);
                Assert.Equal(1, attempt.InvalidateCount);
            }
            finally
            {
                MapControl.InvalidateVisualObserverForTesting = previousObserver;
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
                Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
                collector.Retire();
            }
        });
    }

    [Fact]
    public async Task ProductionRenderAttemptOwnsUiScopeAndNoFrameCompletesIt()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        var controller = new MapController();
        try
        {
            controller.SetStyleRuntimeBinding(
                new StyleRuntimeBinding(Context(), new NoopResolver(), diagnosticSink: sink));

            var attempt = controller.BeginUiRenderAttempt();
            Assert.NotNull(attempt);
            Assert.Equal(1, collector.ActiveUiOperationCount);

            Assert.Null(controller.TryCreateMapFramePlan(attempt));
            Assert.Equal(0, collector.ActiveUiOperationCount);
            var events = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Stage == LabelDiagnosticStage.D10Ui)
                .ToArray();
            Assert.Contains(events, static @event =>
                @event.Outcome == LabelDiagnosticOutcome.NoFrame
                && @event.Reason == LabelDiagnosticReason.FrameUnavailable);
        }
        finally
        {
            await controller.DisposeAsync();
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void CanonicalRetirementCanWinAfterAdmissionBeforeSequenceCommit()
    {
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var collector = new LabelPathDiagnosticCollector();
            var sink = new Sink();
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
            var control = new MapControl();
            var invalidations = 0;
            var previousInvalidate = MapControl.InvalidateVisualObserverForTesting;
            var previousBoundary = MapControl.ReadyAdmissionBeforeCommitObserverForTesting;
            MapControl.InvalidateVisualObserverForTesting = () => invalidations++;
            try
            {
                var source = new Source(returnData: true);
                control.Source = source;
                control.StyleRuntimeBinding = new StyleRuntimeBinding(
                    Context(),
                    new NoopResolver(),
                    diagnosticSink: sink);
                control.Controller.Attach();
                control.Controller.WaitForReadyMonitorQuiescenceForTesting().GetAwaiter().GetResult();
                var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(control.Controller.CurrentHandle);
                var epoch = control.Controller.Epoch;
                var identity = new UiInvalidationTraceId(
                    2,
                    epoch,
                    1,
                    epoch,
                    handle.Generation,
                    control.Controller.SessionGenerationForTesting,
                    1);
                var notification = new MapController.ReadyNotification(
                    epoch,
                    handle,
                    source,
                    control.Controller.Style!,
                    identity);
                var before = control.InvalidateRequestCount;
                MapControl.ReadyAdmissionBeforeCommitObserverForTesting = control.Controller.Detach;

                control.ApplyReadyNotificationForTesting(notification);

                Assert.Equal(before + 1, control.InvalidateRequestCount);
                Assert.True(invalidations >= 1);
                var retired = collector.GetSnapshot()
                    .SelectMany(static snapshot => snapshot.Events)
                    .Single(item => item.Invalidation == identity
                        && item.Outcome == LabelDiagnosticOutcome.NoRenderBeforeRetire);
                Assert.Null(retired.InvalidateSequence);
                var next = Assert.IsType<UiRenderAttemptId>(control.Controller.BeginUiRenderAttempt());
                Assert.Null(next.FirstInvalidateSequence);
                Assert.Equal(0, next.InvalidateCount);

                // The now-stale notification is rejected before sequence allocation.
                var afterRetirement = control.InvalidateRequestCount;
                control.ApplyReadyNotificationForTesting(notification);
                Assert.Equal(afterRetirement, control.InvalidateRequestCount);
            }
            finally
            {
                MapControl.ReadyAdmissionBeforeCommitObserverForTesting = previousBoundary;
                MapControl.InvalidateVisualObserverForTesting = previousInvalidate;
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
                Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
                collector.Retire();
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CanonicalCommitFirstCapturesSequenceOnceAndLeavesUncommittedOutOfRender()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        var controller = new MapController(
            new ViewportSnapshot(
                new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(64, 64), 1)),
            renderer: null,
            coordinatorOptions: new TileLoadCoordinatorOptions
            {
                Decoder = static _ => new DecodedVectorTile([]),
            });
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var previousObserver = MapController.UiCommitBeforeCollectorObserverForTesting;
        MapController.UiCommitBeforeCollectorObserverForTesting = () =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        };
        try
        {
            controller.SetStyleRuntimeBinding(
                new StyleRuntimeBinding(Context(), new NoopResolver(), diagnosticSink: sink));
            var source = new Source(returnData: true);
            controller.SetSource(source);
            controller.Attach();
            await controller.WaitForReadyMonitorQuiescenceForTesting();
            var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(controller.CurrentHandle);
            var identity = new UiInvalidationTraceId(
                17,
                controller.Epoch,
                1,
                controller.Epoch,
                handle.Generation,
                controller.SessionGenerationForTesting,
                1);
            var notification = new MapController.ReadyNotification(
                controller.Epoch,
                handle,
                source,
                controller.Style!,
                identity);

            Assert.True(controller.TryAcceptReadyNotification(notification, out var admission));
            var committedToken = Assert.IsType<UiInvalidationAdmissionToken>(admission);
            var commitTask = Task.Run(() => controller.RecordUiInvalidationRequest(
                committedToken.Identity,
                requestSequence: 41,
                committedToken));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

            // Begin may run during the accepted-but-uncommitted interval, but
            // it must leave that token pending rather than transferring a
            // sequence of zero into a render attempt.
            var pendingAttempt = Assert.IsType<UiRenderAttemptId>(
                controller.BeginUiRenderAttempt());
            Assert.Null(pendingAttempt.FirstInvalidateSequence);
            Assert.Null(pendingAttempt.LastInvalidateSequence);
            Assert.Equal(0, pendingAttempt.InvalidateCount);
            controller.TryCreateMapFramePlan(pendingAttempt)?.Operation.Dispose();

            release.Set();
            Assert.True(await commitTask.WaitAsync(TimeSpan.FromSeconds(5)));

            var committedAttempt = Assert.IsType<UiRenderAttemptId>(
                controller.BeginUiRenderAttempt());
            Assert.Equal(41, committedAttempt.FirstInvalidateSequence);
            Assert.Equal(41, committedAttempt.LastInvalidateSequence);
            Assert.Equal(1, committedAttempt.InvalidateCount);
            controller.TryCreateMapFramePlan(committedAttempt)?.Operation.Dispose();

            var accepted = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Single(@event => @event.Invalidation == identity
                    && @event.Outcome == LabelDiagnosticOutcome.Accepted);
            Assert.Equal(41, accepted.InvalidateSequence);
        }
        finally
        {
            release.Set();
            MapController.UiCommitBeforeCollectorObserverForTesting = previousObserver;
            await controller.DisposeAsync();
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CanonicalDuplicateCommitIsFalseAndPreservesWinnerSequence()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        var controller = new MapController(
            new ViewportSnapshot(
                new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(64, 64), 1)),
            renderer: null,
            coordinatorOptions: new TileLoadCoordinatorOptions
            {
                Decoder = static _ => new DecodedVectorTile([]),
            });
        using var bothPhaseOne = new ManualResetEventSlim(false);
        var phaseOneCount = 0;
        var previousObserver = MapController.UiCommitBeforeCollectorObserverForTesting;
        MapController.UiCommitBeforeCollectorObserverForTesting = () =>
        {
            if (Interlocked.Increment(ref phaseOneCount) == 2)
            {
                bothPhaseOne.Set();
            }

            Assert.True(bothPhaseOne.Wait(TimeSpan.FromSeconds(5)));
        };
        try
        {
            controller.SetStyleRuntimeBinding(
                new StyleRuntimeBinding(Context(), new NoopResolver(), diagnosticSink: sink));
            var source = new Source(returnData: true);
            controller.SetSource(source);
            controller.Attach();
            await controller.WaitForReadyMonitorQuiescenceForTesting();
            var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(controller.CurrentHandle);
            var identity = new UiInvalidationTraceId(
                19,
                controller.Epoch,
                1,
                controller.Epoch,
                handle.Generation,
                controller.SessionGenerationForTesting,
                1);
            var notification = new MapController.ReadyNotification(
                controller.Epoch,
                handle,
                source,
                controller.Style!,
                identity);

            Assert.True(controller.TryAcceptReadyNotification(notification, out var admission));
            var committedToken = Assert.IsType<UiInvalidationAdmissionToken>(admission);
            var first = Task.Run(() => controller.RecordUiInvalidationRequest(
                committedToken.Identity,
                requestSequence: 61,
                committedToken));
            var second = Task.Run(() => controller.RecordUiInvalidationRequest(
                committedToken.Identity,
                requestSequence: 62,
                committedToken));
            Assert.True(bothPhaseOne.Wait(TimeSpan.FromSeconds(5)));

            var results = await Task.WhenAll(
                first.WaitAsync(TimeSpan.FromSeconds(5)),
                second.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, results.Count(static result => result));
            Assert.Equal(1, results.Count(static result => !result));
            var winnerSequence = results[0] ? 61 : 62;

            var attempt = Assert.IsType<UiRenderAttemptId>(controller.BeginUiRenderAttempt());
            Assert.Equal(winnerSequence, attempt.FirstInvalidateSequence);
            Assert.Equal(winnerSequence, attempt.LastInvalidateSequence);
            Assert.Equal(1, attempt.InvalidateCount);
            controller.TryCreateMapFramePlan(attempt)?.Operation.Dispose();

            var accepted = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Single(@event => @event.Invalidation == identity
                    && @event.Outcome == LabelDiagnosticOutcome.Accepted);
            Assert.Equal(winnerSequence, accepted.InvalidateSequence);
        }
        finally
        {
            MapController.UiCommitBeforeCollectorObserverForTesting = previousObserver;
            await controller.DisposeAsync();
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CanonicalRetirementAfterSequenceAllocationWinsCommitAndKeepsNullSequence()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        var controller = new MapController(
            new ViewportSnapshot(
                new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(64, 64), 1)),
            renderer: null,
            coordinatorOptions: new TileLoadCoordinatorOptions
            {
                Decoder = static _ => new DecodedVectorTile([]),
            });
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var previousObserver = MapController.UiCommitBeforeCollectorObserverForTesting;
        MapController.UiCommitBeforeCollectorObserverForTesting = () =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        };
        try
        {
            controller.SetStyleRuntimeBinding(
                new StyleRuntimeBinding(Context(), new NoopResolver(), diagnosticSink: sink));
            var source = new Source(returnData: true);
            controller.SetSource(source);
            controller.Attach();
            await controller.WaitForReadyMonitorQuiescenceForTesting();
            var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(controller.CurrentHandle);
            var identity = new UiInvalidationTraceId(
                18,
                controller.Epoch,
                1,
                controller.Epoch,
                handle.Generation,
                controller.SessionGenerationForTesting,
                1);
            var notification = new MapController.ReadyNotification(
                controller.Epoch,
                handle,
                source,
                controller.Style!,
                identity);

            Assert.True(controller.TryAcceptReadyNotification(notification, out var admission));
            var committedToken = Assert.IsType<UiInvalidationAdmissionToken>(admission);
            var commitTask = Task.Run(() => controller.RecordUiInvalidationRequest(
                committedToken.Identity,
                requestSequence: 55,
                committedToken));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

            var retireTask = Task.Run(controller.Detach);
            await retireTask.WaitAsync(TimeSpan.FromSeconds(5));
            release.Set();
            Assert.False(await commitTask.WaitAsync(TimeSpan.FromSeconds(5)));

            var retired = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Single(@event => @event.Invalidation == identity
                    && @event.Outcome == LabelDiagnosticOutcome.NoRenderBeforeRetire);
            Assert.Null(retired.InvalidateSequence);
            var next = Assert.IsType<UiRenderAttemptId>(controller.BeginUiRenderAttempt());
            Assert.Null(next.FirstInvalidateSequence);
            Assert.Equal(0, next.InvalidateCount);
        }
        finally
        {
            release.Set();
            MapController.UiCommitBeforeCollectorObserverForTesting = previousObserver;
            await controller.DisposeAsync();
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task UiScopeCapDropsOnlyDiagnosticScopesAndDisposeAbortsTheRest()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        var controller = new MapController();
        try
        {
            controller.SetStyleRuntimeBinding(
                new StyleRuntimeBinding(Context(), new NoopResolver(), diagnosticSink: sink));

            for (var index = 0; index < LabelPathDiagnosticCollector.MaxActiveUiOperations + 1; index++)
            {
                Assert.NotNull(controller.BeginUiRenderAttempt());
            }

            Assert.Equal(LabelPathDiagnosticCollector.MaxActiveUiOperations, collector.ActiveUiOperationCount);
            Assert.Equal(1, collector.DroppedUiOperationCount);
            Assert.Equal(LabelPathDiagnosticCollector.MaxActiveUiOperations, controller.ActiveUiScopeCountForTesting);
        }
        finally
        {
            await controller.DisposeAsync();
            Assert.Equal(0, collector.ActiveUiOperationCount);
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            GC.KeepAlive(sink);
            collector.Retire();
        }
    }

    [Fact]
    public async Task RetirementMovesDropAccumulatorToControlStateAndResetsNextAttempt()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        var controller = new MapController();
        try
        {
            controller.SetStyleRuntimeBinding(
                new StyleRuntimeBinding(Context(), new NoopResolver(), diagnosticSink: sink));
            controller.Attach();
            var epoch = controller.Epoch;
            for (var index = 0; index < LabelPathDiagnosticCollector.MaxRetainedUiInvalidations + 1; index++)
            {
                controller.RecordUiInvalidationRequest(
                    new UiInvalidationTraceId(1, epoch, index + 1, epoch, 0, 0, index),
                    index + 1);
            }

            controller.Detach();
            var control = collector.GetExport().UiControlState;
            Assert.Equal(1, control.DroppedPendingAcceptedCount);
            Assert.Equal(1, control.RetiredPendingDropCount);
            Assert.Equal(1, control.LastRetiredPendingDropCount);

            var next = controller.BeginUiRenderAttempt();
            Assert.NotNull(next);
            Assert.Equal(0, next.Value.DroppedPendingAcceptedSincePreviousRender);
            Assert.Null(controller.TryCreateMapFramePlan(next));
        }
        finally
        {
            await controller.DisposeAsync();
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_A7_ProductionControllerKeepsInvalidationsFramesAndExecutionCausalityDistinct()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        var options = new TileLoadCoordinatorOptions(
            maxConcurrentFetches: 1,
            maxConcurrentDecodePrepares: 1,
            workerCount: 1)
        {
            Decoder = static _ => new DecodedVectorTile([]),
        };
        var controller = new MapController(
            new ViewportSnapshot(
                new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(64, 64), 1)),
            renderer: null,
            coordinatorOptions: options);
        try
        {
            controller.SetStyleRuntimeBinding(
                new StyleRuntimeBinding(Context(), new NoopResolver(), diagnosticSink: sink));
            controller.SetSource(new Source(returnData: true));
            controller.Attach();
            await controller.WaitForReadyMonitorQuiescenceForTesting();
            Assert.NotNull(controller.CurrentHandle);

            var first = new UiInvalidationTraceId(1, controller.Epoch, 1, controller.Epoch,
                controller.CurrentHandle!.Generation, controller.SessionGenerationForTesting, 1);
            var second = first with { ReadyNotificationSequence = 2 };
            controller.RecordUiInvalidationRequest(first, requestSequence: 10);
            controller.RecordUiInvalidationRequest(first, requestSequence: 12);
            controller.RecordUiInvalidationRequest(second, requestSequence: 11);
            var coalescedAttempt = controller.BeginUiRenderAttempt();
            Assert.NotNull(coalescedAttempt);
            var coalescedPlan = controller.TryCreateMapFramePlan(coalescedAttempt);
            Assert.NotNull(coalescedPlan);

            var externalAttempt = controller.BeginUiRenderAttempt();
            Assert.NotNull(externalAttempt);
            var externalPlan = controller.TryCreateMapFramePlan(externalAttempt);
            Assert.NotNull(externalPlan);

            var failedAttempt = controller.BeginUiRenderAttempt();
            Assert.NotNull(failedAttempt);
            var failedPlan = controller.TryCreateMapFramePlan(failedAttempt);
            Assert.NotNull(failedPlan);
            Assert.Throws<ArgumentNullException>(() => failedPlan!.Operation.Render(null!));

            coalescedPlan!.Operation.Dispose();
            externalPlan!.Operation.Dispose();
            failedPlan!.Operation.Dispose();
            Assert.Equal(0, collector.ActiveScopeCount);

            var events = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Stage == LabelDiagnosticStage.D10Ui)
                .ToArray();
            Assert.Contains(events, @event => @event.Invalidation == first
                && @event.Outcome == LabelDiagnosticOutcome.Accepted);
            Assert.Contains(events, @event => @event.Invalidation == second
                && @event.Outcome == LabelDiagnosticOutcome.Accepted);
            Assert.Equal(10, events.Single(@event => @event.Invalidation == first
                && @event.Outcome == LabelDiagnosticOutcome.Accepted).InvalidateSequence);
            Assert.Equal(2, events.Count(static @event =>
                @event.Invalidation is not null
                && @event.Outcome == LabelDiagnosticOutcome.Accepted));
            var coalesced = Assert.Single(events, @event => @event.RenderAttempt == coalescedAttempt
                && @event.Outcome == LabelDiagnosticOutcome.Accepted);
            Assert.Equal(LabelDiagnosticOutcome.Accepted, coalesced.Outcome);
            Assert.Equal(LabelDiagnosticReason.Coalesced, coalesced.Reason);
            Assert.NotNull(coalesced.FrameEnvelope);
            Assert.Equal(coalescedAttempt, coalesced.FrameEnvelope!.Value.RenderAttempt);
            Assert.NotEqual(
                coalesced.FrameEnvelope.Value.HostingFrame.SubmissionRevision,
                coalesced.FrameEnvelope.Value.HostingFrame.PresentationRevision);
            var external = Assert.Single(events, @event => @event.RenderAttempt == externalAttempt
                && @event.Outcome == LabelDiagnosticOutcome.Accepted);
            Assert.Equal(LabelDiagnosticReason.ExternalRender, external.Reason);
            Assert.NotNull(external.FrameEnvelope);
            Assert.Contains(events, @event => @event.RenderAttempt == failedAttempt
                && @event.Outcome == LabelDiagnosticOutcome.ExecutionStarted);
            Assert.Contains(events, @event => @event.RenderAttempt == failedAttempt
                && @event.Outcome == LabelDiagnosticOutcome.ExecutionFailed
                && @event.Reason == LabelDiagnosticReason.DrawException);

            var disposed = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Single(@event => @event.RenderAttempt == coalescedAttempt
                    && @event.Outcome == LabelDiagnosticOutcome.DisposedBeforeExecution);
            Assert.Equal(LabelDiagnosticReason.NoRenderBeforeRetire, disposed.Reason);
            Assert.DoesNotContain(events, static @event =>
                @event.Outcome == LabelDiagnosticOutcome.ExecutionCompleted);
        }
        finally
        {
            await controller.DisposeAsync();
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6a_ControllerApplyCapturesCurrentApplyEpochAndPreservesNotificationEpoch()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        var controller = new MapController(
            new ViewportSnapshot(
                new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(64, 64), 1)),
            renderer: null,
            coordinatorOptions: new TileLoadCoordinatorOptions
            {
                Decoder = static _ => new DecodedVectorTile([]),
            });
        try
        {
            controller.SetStyleRuntimeBinding(
                new StyleRuntimeBinding(Context(), new NoopResolver(), diagnosticSink: sink));
            var source = new Source(returnData: true);
            controller.SetSource(source);
            controller.Attach();
            await controller.WaitForReadyMonitorQuiescenceForTesting();
            var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(controller.CurrentHandle);
            var notificationEpoch = controller.Epoch;
            var notification = new MapController.ReadyNotification(
                notificationEpoch,
                handle,
                source,
                controller.Style!,
                new UiInvalidationTraceId(
                    8,
                    notificationEpoch - 1,
                    1,
                    notificationEpoch - 2,
                    handle.Generation,
                    controller.SessionGenerationForTesting,
                    1));

            Assert.True(controller.TryAcceptReadyNotification(notification, out var admission));
            Assert.NotNull(admission);
            Assert.True(controller.RecordUiInvalidationRequest(admission!.Identity, 1, admission));
            Assert.Equal(controller.Epoch, admission!.Identity.ApplyEpoch);
            Assert.Equal(notificationEpoch - 2, admission.Identity.NotificationEpoch);
            Assert.NotEqual(admission.Identity.ApplyEpoch, admission.Identity.NotificationEpoch);

            controller.Detach();
            var retiredEpoch = controller.Epoch;
            Assert.True(retiredEpoch > notificationEpoch);

            var staleIdentity = notification.Invalidation!.Value with
            {
                ApplyEpoch = notificationEpoch - 1,
            };
            var stale = new MapController.ReadyNotification(
                notificationEpoch,
                handle,
                source,
                notification.Style,
                staleIdentity);
            Assert.False(controller.TryAcceptReadyNotification(stale, out var staleAdmission));
            Assert.Null(staleAdmission);

            var rejected = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Single(@event => @event.Outcome == LabelDiagnosticOutcome.Rejected
                    && @event.Invalidation is { NotificationEpoch: var epoch }
                    && epoch == notificationEpoch - 2);
            Assert.Equal(retiredEpoch, rejected.Invalidation!.Value.ApplyEpoch);
            Assert.NotEqual(rejected.Invalidation.Value.ApplyEpoch, rejected.Invalidation.Value.NotificationEpoch);
            Assert.Null(rejected.InvalidateSequence);
        }
        finally
        {
            await controller.DisposeAsync();
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_StaleNotificationIsRejectedAndAcceptedAfterDetachHasNoRender()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        var options = new TileLoadCoordinatorOptions(
            maxConcurrentFetches: 1,
            maxConcurrentDecodePrepares: 1,
            workerCount: 1)
        {
            Decoder = static _ => new DecodedVectorTile([]),
        };
        var controller = new MapController(
            new ViewportSnapshot(
                new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(64, 64), 1)),
            renderer: null,
            coordinatorOptions: options);
        try
        {
            controller.SetStyleRuntimeBinding(
                new StyleRuntimeBinding(Context(), new NoopResolver(), diagnosticSink: sink));
            var source = new Source(returnData: true);
            controller.SetSource(source);
            controller.Attach();
            await controller.WaitForReadyMonitorQuiescenceForTesting();
            var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(controller.CurrentHandle);
            var invalidation = new UiInvalidationTraceId(
                3,
                controller.Epoch,
                1,
                controller.Epoch,
                handle.Generation,
                controller.SessionGenerationForTesting,
                1);
            var notification = new MapController.ReadyNotification(
                controller.Epoch,
                handle,
                source,
                controller.Style!,
                invalidation);
            controller.Detach();
            controller.RecordReadyNotificationResult(notification, accepted: false);
            controller.RecordUiInvalidationRequest(invalidation, requestSequence: 99);
            await controller.DisposeAsync();

            var events = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Stage == LabelDiagnosticStage.D10Ui)
                .ToArray();
            Assert.Contains(events, @event => @event.Invalidation == invalidation
                && @event.Outcome == LabelDiagnosticOutcome.Rejected
                && @event.Reason == LabelDiagnosticReason.RejectedStaleEpoch);
            Assert.True(
                events.Any(@event => @event.Invalidation == invalidation
                    && @event.Outcome == LabelDiagnosticOutcome.NoRenderBeforeRetire
                    && @event.Reason == LabelDiagnosticReason.NoRenderBeforeRetire),
                string.Join(" | ", events.Select(static @event => $"{@event.Outcome}/{@event.Reason}/{@event.Invalidation}")));
            Assert.DoesNotContain(events, static @event => @event.RenderAttempt is not null);
        }
        finally
        {
            await controller.DisposeAsync();
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task BindingExchangeRetiresOldUiAndDoesNotCrossWireToNewCollector()
    {
        var oldCollector = new LabelPathDiagnosticCollector();
        var oldSink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(oldSink, oldCollector, out var oldToken));
        var newCollector = new LabelPathDiagnosticCollector();
        var newSink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(newSink, newCollector, out var newToken));
        var controller = new MapController();
        try
        {
            var context = Context();
            controller.SetStyleRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: oldSink));
            var identity = new UiInvalidationTraceId(1, controller.Epoch, 1, controller.Epoch, 2, 3, 4);
            controller.RecordUiInvalidationRequest(identity, 10);

            controller.SetStyleRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: newSink));

            var oldEvents = oldCollector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Invalidation is not null)
                .ToArray();
            Assert.Contains(oldEvents, @event => @event.Invalidation == identity
                && @event.Outcome == LabelDiagnosticOutcome.NoRenderBeforeRetire);
            Assert.DoesNotContain(
                newCollector.GetSnapshot().SelectMany(static snapshot => snapshot.Events),
                @event => @event.Invalidation == identity);
        }
        finally
        {
            await controller.DisposeAsync();
            Assert.True(LabelPathDiagnosticRegistry.Detach(oldToken));
            Assert.True(LabelPathDiagnosticRegistry.Detach(newToken));
            oldCollector.Retire();
            newCollector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task A7_HeadlessMapControlRecordsStartedAndCompletedExecution() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var collector = new LabelPathDiagnosticCollector();
            var sink = new Sink();
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver(), diagnosticSink: sink),
                Source = new Source(returnData: true),
            };
            var window = new Window { Width = 64, Height = 64, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(64, 64));
                window.Arrange(new Rect(0, 0, 64, 64));
                await control.Controller.WaitForReadyMonitorQuiescenceForTesting();
                control.InvalidateVisual();
                using (var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window))
                {
                    Assert.NotNull(frame);
                }

                var firstEvents = collector.GetSnapshot()
                    .SelectMany(static snapshot => snapshot.Events)
                    .Where(static @event => @event.Stage == LabelDiagnosticStage.D10Ui)
                    .ToArray();
                Assert.Contains(firstEvents, static @event =>
                    @event.Outcome == LabelDiagnosticOutcome.ExecutionStarted);
                Assert.Contains(firstEvents, static @event =>
                    @event.Outcome == LabelDiagnosticOutcome.ExecutionCompleted);

            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
                Assert.True(LabelPathDiagnosticRegistry.Detach(token));
                collector.Retire();
            }
        });

    private static StyleDocumentContext Context() => StyleDocumentContext.Load(
        "{\"version\":8,\"sources\":{},\"layers\":[]}"u8,
        new StyleBaseLocation("base"));

    private sealed class Sink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event)
        {
        }
    }

    private sealed class NoopResolver : IStyleAssetResolver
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

    private sealed class Source : IMvtTileSource, IAsyncDisposable
    {
        private readonly bool _returnData;

        internal Source(bool returnData)
        {
            _returnData = returnData;
            Descriptor = new MvtTileSourceDescriptor(
                "source",
                new TilePyramidSpec(0, 4, wrapX: true));
        }

        public MvtTileSourceDescriptor Descriptor { get; }

        public ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken) => new(_returnData
                ? MvtFetchResult.FromData(tile, [1])
                : MvtFetchResult.FromNoData(tile, NoDataReason.Empty));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
