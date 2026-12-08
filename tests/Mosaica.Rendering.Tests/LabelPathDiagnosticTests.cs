using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Style;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Mosaica.Rendering.Tests;

public sealed class LabelPathDiagnosticTests
{
    [Fact]
    public void RenderingFriendAssembliesIncludeOnlyTheApprovedInternalConsumers()
    {
        var friends = typeof(LabelPathDiagnosticCollector).Assembly
            .GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(attribute => attribute.AssemblyName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[] { "Mosaica.Control", "Mosaica.Control.Tests", "Mosaica.Demo.Avalonia", "Mosaica.Demo.Avalonia.Tests", "Mosaica.Hosting.Skia", "Mosaica.Hosting.Skia.Tests", "Mosaica.Rendering.Skia", "Mosaica.Rendering.Skia.Tests", "Mosaica.Rendering.Tests", "Mosaica.Style.Http.Tests", "Mosaica.UI.Avalonia", "Mosaica.UI.Avalonia.RuntimeHarness", "Mosaica.UI.Avalonia.Tests", "Mosaica.UI.Wpf", "Mosaica.UI.Wpf.RuntimeHarness", "Mosaica.UI.Wpf.Tests" },
            friends);
    }

    [Fact]
    public void RegistryUsesReferenceIdentityAndRejectsStaleDetach()
    {
        LabelPathDiagnosticRegistry.ClearForTesting();
        var firstSink = new ThrowingIdentitySink();
        var secondSink = new ThrowingIdentitySink();
        var first = new LabelPathDiagnosticCollector();
        var second = new LabelPathDiagnosticCollector();

        Assert.True(LabelPathDiagnosticRegistry.TryAttach(firstSink, first, out var firstToken));
        Assert.False(LabelPathDiagnosticRegistry.TryAttach(firstSink, second, out _));
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(secondSink, second, out var secondToken));
        Assert.NotNull(secondToken);
        Assert.True(LabelPathDiagnosticRegistry.TryGet(firstSink, out var captured));
        Assert.Same(first, captured);
        Assert.True(LabelPathDiagnosticRegistry.Detach(firstToken));
        Assert.False(LabelPathDiagnosticRegistry.Detach(firstToken));
        Assert.False(LabelPathDiagnosticRegistry.TryGet(firstSink, out _));
        Assert.True(LabelPathDiagnosticRegistry.Detach(secondToken));
        first.Retire();
        second.Retire();
        LabelPathDiagnosticRegistry.ClearForTesting();
    }

    [Fact]
    public void CollectorCompletesScopeExactlyOnceAndRetainsBoundedSnapshot()
    {
        var collector = new LabelPathDiagnosticCollector();
        var preparation = new PreparationScopeId(
            "source",
            new TileId(0, 0, 0),
            new TileContentRevision(1),
            1);
        using (var scope = collector.BeginPreparation(preparation))
        {
            scope.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D1Style,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.None,
                preparation: preparation));
            scope.Complete();
            scope.Abort();
        }

        Assert.Equal(0, collector.ActiveScopeCount);
        Assert.Equal(1, collector.CompletedSnapshotCount);
        Assert.Equal(1, collector.RetainedPreparationScopeCount);
        Assert.Single(collector.GetSnapshot().Single().Events);
    }

    [Theory]
    [InlineData("layer")]
    [InlineData("feature")]
    [InlineData("prepared")]
    [InlineData("label")]
    [InlineData("blocking")]
    public void FocusedFilterMatchesEveryStyleLayerIdentitySlotAndKeepsIdentitylessEvents(
        string slot)
    {
        var filter = LabelPathDiagnosticFilter.Create(["target"]);
        var collector = new LabelPathDiagnosticCollector(filter);
        var frame = HostingFrameId.Create(1, 2, 3, Viewport(0, new WorldXY(0, 0)));
        var target = DiagnosticEventForSlot(slot, "target", frame);
        var outside = DiagnosticEventForSlot(slot, "outside", frame);
        var identityless = new LabelPathDiagnosticEvent(
            0,
            LabelDiagnosticStage.D5aAssetState,
            LabelDiagnosticOutcome.Accepted,
            LabelDiagnosticReason.Ready,
            hostingFrame: frame);

        using (var scope = collector.BeginPresentation(frame))
        {
            scope.Record(target);
            scope.Record(outside);
            scope.Record(identityless);
        }

        var events = Assert.Single(collector.GetSnapshot()).Events;
        Assert.Contains(events, @event => @event.Detail == $"{slot}:target");
        Assert.DoesNotContain(events, @event => @event.Detail == $"{slot}:outside");
        Assert.Contains(events, @event => @event.Reason == LabelDiagnosticReason.Ready);
        Assert.Equal(1, collector.FilteredEventCounts.Values.Sum());
        Assert.False(collector.GetSnapshot().Single().InconclusiveTruncated);
    }

    [Fact]
    public void FocusedFilterKeepsEitherMatchingLabelOrBlockerAndDropsOutsidePair()
    {
        var collector = new LabelPathDiagnosticCollector(
            LabelPathDiagnosticFilter.Create(["target"]));
        var frame = HostingFrameId.Create(1, 2, 3, Viewport(0, new WorldXY(0, 0)));
        var targetLabel = TraceLabel("target", 0);
        var outsideLabel = TraceLabel("outside", 1);
        var targetBlocker = TraceLabel("target", 2);
        var outsideBlocker = TraceLabel("outside", 3);

        using (var scope = collector.BeginPresentation(frame))
        {
            scope.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D7Collision,
                LabelDiagnosticOutcome.Rejected,
                LabelDiagnosticReason.CollisionBlocked,
                label: targetLabel,
                blockingLabel: outsideBlocker,
                hostingFrame: frame,
                detail: "target-label"));
            scope.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D7Collision,
                LabelDiagnosticOutcome.Rejected,
                LabelDiagnosticReason.CollisionBlocked,
                label: outsideLabel,
                blockingLabel: targetBlocker,
                hostingFrame: frame,
                detail: "target-blocker"));
            scope.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D7Collision,
                LabelDiagnosticOutcome.Rejected,
                LabelDiagnosticReason.CollisionBlocked,
                label: outsideLabel,
                blockingLabel: outsideBlocker,
                hostingFrame: frame,
                detail: "outside-pair"));
        }

        var events = Assert.Single(collector.GetSnapshot()).Events;
        Assert.Contains(events, @event => @event.Detail == "target-label");
        Assert.Contains(events, @event => @event.Detail == "target-blocker");
        Assert.DoesNotContain(events, @event => @event.Detail == "outside-pair");
    }

    [Fact]
    public void FocusedFilterDoesNotLetNonTargetPreparationScopesConsumeRetentionOrWriterSlots()
    {
        var collector = new LabelPathDiagnosticCollector(
            LabelPathDiagnosticFilter.Create(["target"]));
        var basePreparation = Preparation("source", 1);
        using (var scope = collector.BeginPreparation(basePreparation))
        {
            scope.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D1Style,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.Prepared,
                preparation: basePreparation,
                layer: new LayerTraceId(basePreparation, "target", 0, "roads")));
        }

        var retainedBefore = collector.RetainedPreparationScopeCount;
        var completedBefore = collector.CompletedSnapshotCount;
        var writerBefore = collector.PendingWriterSnapshotCount;
        for (var index = 0; index < LabelPathDiagnosticCollector.MaxRetainedPreparationScopes + 4; index++)
        {
            using var scope = collector.BeginPreparation(
                basePreparation with { StyleRevision = index + 2L });
            scope.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D1Style,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.Prepared,
                layer: new LayerTraceId(
                    basePreparation with { StyleRevision = index + 2L },
                    "outside",
                    0,
                    "roads")));
        }

        Assert.Equal(retainedBefore, collector.RetainedPreparationScopeCount);
        Assert.Equal(completedBefore, collector.CompletedSnapshotCount);
        Assert.Equal(writerBefore, collector.PendingWriterSnapshotCount);
        Assert.Equal(
            LabelPathDiagnosticCollector.MaxRetainedPreparationScopes + 4,
            collector.FilteredPreparationScopeCount);
        Assert.DoesNotContain(
            collector.GetSnapshot(),
            snapshot => snapshot.Events.Any(@event => @event.Layer?.StyleLayerId == "outside"));
    }

    [Fact]
    public void FocusedFilterAppliesBeforeCapacityAndKeepsTargetPreparationPrefix()
    {
        var collector = new LabelPathDiagnosticCollector(
            LabelPathDiagnosticFilter.Create(["target"]));
        var preparation = Preparation("source", 1);
        using (var scope = collector.BeginPreparation(preparation))
        {
            // Identity-free events are retained by an active layer filter and
            // therefore genuinely consume the bounded event budget. The
            // matching target event is submitted only after that budget is
            // full, so TargetBearing must be captured before rejection.
            for (var index = 0; index < LabelPathDiagnosticCollector.MaxEventsPerScope; index++)
            {
                scope.Record(new LabelPathDiagnosticEvent(
                    0,
                    LabelDiagnosticStage.D1Style,
                    LabelDiagnosticOutcome.Reached,
                    LabelDiagnosticReason.Prepared,
                    detail: $"identityless-{index}"));
            }

            scope.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D1Style,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.Prepared,
                layer: new LayerTraceId(preparation, "target", 9999, "roads"),
                detail: "target-after-outside"));
        }

        var snapshot = Assert.Single(collector.GetSnapshot());
        Assert.Equal(LabelPathDiagnosticCollector.MaxEventsPerScope, snapshot.Events.Count);
        Assert.DoesNotContain(snapshot.Events, @event => @event.Detail == "target-after-outside");
        Assert.Contains(snapshot.Events, @event => @event.Detail == "identityless-0");
        Assert.True(snapshot.InconclusiveTruncated);
        Assert.Equal(0, snapshot.DroppedIdentityCount);
        Assert.Equal(0, snapshot.DroppedStringBytes);
        Assert.Equal(0, collector.FilteredPreparationScopeCount);
        Assert.Equal(0, collector.FilteredEventCounts.GetValueOrDefault(LabelDiagnosticStage.D1Style));
        Assert.True(snapshot.TruncatedEventCount.GetValueOrDefault(LabelDiagnosticStage.D1Style) > 0);
    }

    [Fact]
    public void CollectorWithoutFilterRetainsOutsideIdentityForCompatibility()
    {
        var collector = new LabelPathDiagnosticCollector();
        var preparation = Preparation("source", 11);
        using (var scope = collector.BeginPreparation(preparation))
        {
            scope.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D1Style,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.Prepared,
                layer: new LayerTraceId(preparation, "outside", 0, "roads")));
        }

        var snapshot = Assert.Single(collector.GetSnapshot());
        var @event = Assert.Single(snapshot.Events);
        Assert.Equal("outside", @event.Layer?.StyleLayerId);
        Assert.Equal(0, collector.FilteredPreparationScopeCount);
        Assert.Empty(collector.FilteredEventCounts);
    }

    [Fact]
    public void EmptyLayerFilterSelectionCreatesNoFilter()
    {
        Assert.Null(LabelPathDiagnosticFilter.Create(Array.Empty<string>()));
        Assert.Null(LabelPathDiagnosticFilter.Create(null));
    }

    [Fact]
    public void UiRenderEventKeepsAttemptAndFrameEnvelopeSeparate()
    {
        var collector = new LabelPathDiagnosticCollector();
        var attempt = new UiRenderAttemptId(7, 3, 11, 13, 2);
        var frame = HostingFrameId.Create(
            generation: 4,
            submissionRevision: 5,
            presentationRevision: 6,
            new ViewportSnapshot(
                new CameraState(new WorldXY(1, 2), 3, 4, Insets.Zero),
                new ViewportMetrics(new SizeD(32, 16), 1)));

        collector.RecordUiRender(
            attempt,
            LabelDiagnosticOutcome.Accepted,
            LabelDiagnosticReason.Coalesced,
            frame,
            "submitted");

        var @event = Assert.Single(collector.GetSnapshot().Single().Events);
        Assert.Equal(LabelDiagnosticStage.D10Ui, @event.Stage);
        Assert.Equal(attempt, @event.RenderAttempt);
        Assert.Equal(new UiFrameEnvelopeId(attempt, frame), @event.FrameEnvelope);
    }

    [Fact]
    public void HostingFrameDigestIsDeterministicForSameViewport()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(5, 6), 7, 8, Insets.Zero),
            new ViewportMetrics(new SizeD(100, 80), 2));
        var first = HostingFrameId.Create(1, 2, 3, viewport);
        var second = HostingFrameId.Create(1, 2, 3, viewport);

        Assert.Equal(first, second);
        Assert.NotEqual(string.Empty, first.CameraDigest);
        Assert.NotEqual(string.Empty, first.ViewportDigest);
    }

    [Fact]
    public void A3_HostingFrameKeepsGenerationSubmissionAndPresentationRevisionsDistinct()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(5, 6), 7, 8, Insets.Zero),
            new ViewportMetrics(new SizeD(100, 80), 2));

        var frame = HostingFrameId.Create(17, 23, 29, viewport);

        Assert.Equal(17, frame.Generation);
        Assert.Equal(23, frame.SubmissionRevision);
        Assert.Equal(29, frame.PresentationRevision);
        Assert.NotEqual(frame.SubmissionRevision, frame.PresentationRevision);
    }

    [Fact]
    public void PresentationScopeOwnsItsEventsAndRetirementDropsWriterQueue()
    {
        var collector = new LabelPathDiagnosticCollector();
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 2, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(16, 16), 1));
        var frame = HostingFrameId.Create(1, 2, 3, viewport);
        using (var scope = collector.BeginPresentation(frame))
        {
            collector.RecordFrame(
                frame,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.CandidateBuilt,
                detail: "owned by presentation");
        }

        Assert.Equal(0, collector.ActiveScopeCount);
        var snapshot = Assert.Single(collector.GetSnapshot());
        Assert.Equal("owned by presentation", Assert.Single(snapshot.Events).Detail);
        Assert.True(collector.PendingWriterSnapshotCount > 0);

        collector.Retire();
        Assert.True(collector.PendingWriterSnapshotCount > 0);
        Assert.True(collector.IsRetired);
    }

    [Fact]
    public void WriterQueueCoalescesAtItsBoundAndRetainsDropCount()
    {
        var collector = new LabelPathDiagnosticCollector();
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 2, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(16, 16), 1));
        for (var index = 0; index < LabelPathDiagnosticCollector.MaxPendingWriterSnapshots + 1; index++)
        {
            var frame = HostingFrameId.Create(index + 1, index + 1, index + 1, viewport);
            using var scope = collector.BeginPresentation(frame);
            collector.RecordFrame(frame, LabelDiagnosticOutcome.Reached, LabelDiagnosticReason.CandidateBuilt);
        }

        Assert.Equal(LabelPathDiagnosticCollector.MaxPendingWriterSnapshots, collector.PendingWriterSnapshotCount);
        Assert.Equal(1, collector.DroppedFrameCount);
    }

    [Fact]
    public void M12_WriterQueueContractIsExactlyTwoAndDropsTheOldestOnce()
    {
        var collector = new LabelPathDiagnosticCollector();
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 2, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(16, 16), 1));
        for (var index = 0; index < 3; index++)
        {
            var frame = HostingFrameId.Create(index + 1, index + 1, index + 1, viewport);
            using var scope = collector.BeginPresentation(frame);
            collector.RecordFrame(
                frame,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.CommandBuilt,
                detail: $"queue-{index}");
        }

        Assert.Equal(2, collector.PendingWriterSnapshotCount);
        Assert.Equal(1, collector.DroppedFrameCount);
        Assert.True(collector.TryDequeueCompleted(out var first));
        Assert.True(collector.TryDequeueCompleted(out var second));
        Assert.DoesNotContain(first.Events, static item => item.Detail == "queue-0");
        Assert.Contains(second.Events, static item => item.Detail == "queue-2");
    }

    [Fact]
    public void ScopeIdentityBoundDropsTheFirstExcessEventAndMarksInconclusive()
    {
        var collector = new LabelPathDiagnosticCollector();
        var basePreparation = new PreparationScopeId(
            "source",
            new TileId(0, 0, 0),
            new TileContentRevision(1),
            1);
        using (var scope = collector.BeginPreparation(basePreparation))
        {
            for (var index = 0; index < LabelPathDiagnosticCollector.MaxDistinctIdentitiesPerScope + 1; index++)
            {
                var preparation = basePreparation with { StyleRevision = index + 1L };
                scope.Record(new LabelPathDiagnosticEvent(
                    0,
                    LabelDiagnosticStage.D1Style,
                    LabelDiagnosticOutcome.Reached,
                    LabelDiagnosticReason.None,
                    preparation: preparation));
            }
        }

        var snapshot = Assert.Single(collector.GetSnapshot());
        Assert.Equal(LabelPathDiagnosticCollector.MaxDistinctIdentitiesPerScope, snapshot.Events.Count);
        Assert.True(snapshot.InconclusiveTruncated);
        Assert.True(snapshot.DroppedIdentityCount > 0);
    }

    [Fact]
    public void AcceptedInvalidationKeepsSequenceOutsideRenderAttemptRange()
    {
        var collector = new LabelPathDiagnosticCollector();
        var invalidation = new UiInvalidationTraceId(4, 5, 6, 7, 8, 9, 10);
        collector.RecordUiInvalidation(
            invalidation,
            LabelDiagnosticOutcome.Accepted,
            LabelDiagnosticReason.AcceptedNotification,
            invalidateSequence: 12);

        var @event = Assert.Single(collector.GetSnapshot().Single().Events);
        Assert.Equal(invalidation, @event.Invalidation);
        Assert.Equal(12, @event.InvalidateSequence);
        Assert.Null(@event.RenderAttempt);
    }

    [Fact]
    public void ActivePresentationLimitDropsOnlyDiagnosticScopes()
    {
        var collector = new LabelPathDiagnosticCollector();
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(8, 8), 1));
        var scopes = new List<LabelPathPresentationScope>();
        for (var index = 0; index < 9; index++)
        {
            scopes.Add(collector.BeginPresentation(
                HostingFrameId.Create(index + 1, index + 1, index + 1, viewport)));
        }

        Assert.Equal(8, collector.ActiveScopeCount);
        Assert.Equal(1, collector.DroppedPresentationScopeCount);
        foreach (var scope in scopes) scope.Dispose();
        Assert.Equal(0, collector.ActiveScopeCount);
    }

    [Fact]
    public void A12ComparatorReportsEarliestStageAndMachineReadableIdentity()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 4, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(64, 64), 1));
        var baselineFrame = HostingFrameId.Create(1, 10, 20, viewport);
        var comparisonFrame = HostingFrameId.Create(1, 11, 21, viewport);
        var preparation = new PreparationScopeId(
            "source",
            new TileId(0, 0, 0),
            new TileContentRevision(1),
            1);
        var baseline = new LabelPathDiagnosticSnapshot(
            1,
            [
                new LabelPathDiagnosticEvent(
                    1,
                    LabelDiagnosticStage.D1Style,
                    LabelDiagnosticOutcome.Reached,
                    LabelDiagnosticReason.None,
                    preparation: preparation),
                new LabelPathDiagnosticEvent(
                    2,
                    LabelDiagnosticStage.D9Skia,
                    LabelDiagnosticOutcome.Reached,
                    LabelDiagnosticReason.Drawn,
                    hostingFrame: baselineFrame,
                    detail: "draw"),
            ],
            new Dictionary<LabelDiagnosticStage, long>(),
            0,
            0,
            aborted: false,
            inconclusive: false);
        var comparison = new LabelPathDiagnosticSnapshot(
            2,
            [
                new LabelPathDiagnosticEvent(
                    1,
                    LabelDiagnosticStage.D1Style,
                    LabelDiagnosticOutcome.Reached,
                    LabelDiagnosticReason.None,
                    preparation: preparation),
                new LabelPathDiagnosticEvent(
                    2,
                    LabelDiagnosticStage.D9Skia,
                    LabelDiagnosticOutcome.Terminal,
                    LabelDiagnosticReason.ClipOutside,
                    hostingFrame: comparisonFrame,
                    detail: "draw"),
            ],
            new Dictionary<LabelDiagnosticStage, long>(),
            0,
            0,
            aborted: false,
            inconclusive: false);

        var report = LabelPathDivergenceComparer.Compare(baseline, comparison);

        Assert.Equal(LabelDiagnosticStage.D9Skia, report.EarliestDivergentStage);
        Assert.Equal(LabelDiagnosticOutcome.Reached, report.BaselineOutcome);
        Assert.Equal(LabelDiagnosticOutcome.Terminal, report.ComparisonOutcome);
        Assert.Equal(LabelDiagnosticReason.ClipOutside, report.ExpectedTerminalReason);
        Assert.True(report.UpstreamStagesEqual);
        Assert.False(report.InconclusiveTruncated);
        Assert.Equal(comparisonFrame.CameraDigest, report.ComparisonCameraDigest);
        Assert.Equal(comparisonFrame, report.ComparisonHostingFrame);
    }

    [Fact]
    public void A12ComparatorMarksDroppedIdentityAsInconclusiveInsteadOfNoDifference()
    {
        var first = new LabelPathDiagnosticSnapshot(
            1,
            Array.Empty<LabelPathDiagnosticEvent>(),
            new Dictionary<LabelDiagnosticStage, long>(),
            droppedIdentities: 1,
            droppedStringBytes: 0,
            aborted: false,
            inconclusive: true);
        var second = new LabelPathDiagnosticSnapshot(
            2,
            Array.Empty<LabelPathDiagnosticEvent>(),
            new Dictionary<LabelDiagnosticStage, long>(),
            droppedIdentities: 0,
            droppedStringBytes: 0,
            aborted: false,
            inconclusive: false);

        var report = LabelPathDivergenceComparer.Compare(first, second);

        Assert.Null(report.EarliestDivergentStage);
        Assert.True(report.InconclusiveTruncated);
        Assert.True(report.UpstreamStagesEqual);
        Assert.Equal(1, report.BaselineDroppedIdentities);
    }

    [Fact]
    public void A12ComparatorTreatsDropCountersAsInconclusiveEvenWithoutScopeFlag()
    {
        var baseline = new LabelPathDiagnosticSnapshot(
            1,
            Array.Empty<LabelPathDiagnosticEvent>(),
            new Dictionary<LabelDiagnosticStage, long>(),
            droppedIdentities: 0,
            droppedStringBytes: 4,
            aborted: false,
            inconclusive: false);
        var comparison = new LabelPathDiagnosticSnapshot(
            2,
            Array.Empty<LabelPathDiagnosticEvent>(),
            new Dictionary<LabelDiagnosticStage, long>
            {
                [LabelDiagnosticStage.D9Skia] = 1,
            },
            droppedIdentities: 0,
            droppedStringBytes: 0,
            aborted: false,
            inconclusive: false);

        var report = LabelPathDivergenceComparer.Compare(baseline, comparison);

        Assert.True(report.InconclusiveTruncated);
        Assert.Equal(4, report.BaselineDroppedStringBytes);
    }

    [Fact]
    public void A1b_BundleComparatorSelectsChangedLocusAndPreservesSideReasons()
    {
        var viewport = Viewport(4, new WorldXY(0, 0));
        var baselineFrame = HostingFrameId.Create(1, 10, 20, viewport);
        var comparisonFrame = HostingFrameId.Create(2, 11, 21, viewport);
        var baselineEvents = new[]
        {
            CandidateEvent(baselineFrame, 3, LabelDiagnosticOutcome.Accepted, LabelDiagnosticReason.CandidateBuilt, LabelDiagnosticStage.D7Collision),
            CandidateEvent(baselineFrame, 2, LabelDiagnosticOutcome.Accepted, LabelDiagnosticReason.CandidateBuilt, LabelDiagnosticStage.D7Collision),
            CandidateEvent(baselineFrame, 1, LabelDiagnosticOutcome.Accepted, LabelDiagnosticReason.CandidateBuilt, LabelDiagnosticStage.D7Collision),
        };
        var comparisonEvents = new[]
        {
            CandidateEvent(comparisonFrame, 1, LabelDiagnosticOutcome.Accepted, LabelDiagnosticReason.CandidateBuilt, LabelDiagnosticStage.D7Collision),
            CandidateEvent(comparisonFrame, 3, LabelDiagnosticOutcome.Accepted, LabelDiagnosticReason.CandidateBuilt, LabelDiagnosticStage.D7Collision),
            CandidateEvent(comparisonFrame, 2, LabelDiagnosticOutcome.Rejected, LabelDiagnosticReason.CollisionBlocked, LabelDiagnosticStage.D7Collision),
        };

        var report = LabelPathDivergenceComparer.Compare(
            Bundle(baselineFrame, baselineEvents),
            Bundle(comparisonFrame, comparisonEvents));

        Assert.Equal(LabelDiagnosticStage.D7Collision, report.EarliestDivergentStage);
        Assert.Equal(2, report.LabelIdentity?.Prepared.LabelInstanceOrdinal);
        Assert.Equal(LabelDiagnosticOutcome.Accepted, report.BaselineOutcome);
        Assert.Equal(LabelDiagnosticOutcome.Rejected, report.ComparisonOutcome);
        Assert.Equal(LabelDiagnosticReason.CandidateBuilt, report.BaselineReason);
        Assert.Equal(LabelDiagnosticReason.CollisionBlocked, report.ComparisonReason);
        Assert.Equal(1, report.BaselineUnmatchedCount);
        Assert.Equal(1, report.ComparisonUnmatchedCount);
    }

    [Fact]
    public void A2b_BundleComparatorPreservesDuplicateMultiplicity()
    {
        var frame = HostingFrameId.Create(1, 1, 1, Viewport(2, new WorldXY(0, 0)));
        var duplicate = CandidateEvent(frame, 1, LabelDiagnosticOutcome.Accepted, LabelDiagnosticReason.CandidateBuilt);
        var baselineThreeComparisonTwo = LabelPathDivergenceComparer.Compare(
            Bundle(frame, [duplicate, duplicate, duplicate]),
            Bundle(frame with { SubmissionRevision = 2 }, [duplicate, duplicate]));

        Assert.Equal(LabelDiagnosticStage.D6Candidate, baselineThreeComparisonTwo.EarliestDivergentStage);
        Assert.Equal(1, baselineThreeComparisonTwo.BaselineUnmatchedCount);
        Assert.Equal(0, baselineThreeComparisonTwo.ComparisonUnmatchedCount);

        var comparisonThreeBaselineTwo = LabelPathDivergenceComparer.Compare(
            Bundle(frame, [duplicate, duplicate]),
            Bundle(frame with { SubmissionRevision = 2 }, [duplicate, duplicate, duplicate]));

        Assert.Equal(0, comparisonThreeBaselineTwo.BaselineUnmatchedCount);
        Assert.Equal(1, comparisonThreeBaselineTwo.ComparisonUnmatchedCount);

        var accepted = LayerEvent(frame, "same", LabelDiagnosticOutcome.Accepted);
        var rejected = LayerEvent(frame, "same", LabelDiagnosticOutcome.Rejected);
        var mixed = LabelPathDivergenceComparer.Compare(
            Bundle(frame, [accepted, accepted, accepted, rejected, rejected]),
            Bundle(frame with { SubmissionRevision = 2 }, [accepted, accepted, rejected, rejected, rejected]));

        Assert.Equal(LabelDiagnosticStage.D1Style, mixed.EarliestDivergentStage);
        Assert.Equal(1, mixed.BaselineUnmatchedCount);
        Assert.Equal(1, mixed.ComparisonUnmatchedCount);
        Assert.Equal(LabelDiagnosticOutcome.Accepted, mixed.BaselineOutcome);
        Assert.Equal(LabelDiagnosticOutcome.Rejected, mixed.ComparisonOutcome);
    }

    [Fact]
    public void A2b_BundleComparatorUsesOrdinalLocusOrderingAcrossCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var frame = HostingFrameId.Create(1, 1, 1, Viewport(2, new WorldXY(0, 0)));
            var baseline = Bundle(frame, [
                LayerEvent(frame, "z", LabelDiagnosticOutcome.Accepted),
                LayerEvent(frame, "ä", LabelDiagnosticOutcome.Accepted),
            ]);
            var comparison = Bundle(frame with { PresentationRevision = 2 }, [
                LayerEvent(frame, "z", LabelDiagnosticOutcome.Rejected),
                LayerEvent(frame, "ä", LabelDiagnosticOutcome.Rejected),
            ]);

            var report = LabelPathDivergenceComparer.Compare(baseline, comparison);

            Assert.Contains("/z/", report.ScopeIdentity, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void A3b_BundleComparatorUsesImplicitFrameContextAndIgnoresRevisionOnlyChanges()
    {
        var first = HostingFrameId.Create(1, 1, 1, Viewport(3, new WorldXY(0, 0)));
        var sameCamera = HostingFrameId.Create(2, 2, 2, Viewport(3, new WorldXY(0, 0)));
        var changedCamera = HostingFrameId.Create(3, 3, 3, Viewport(4, new WorldXY(0, 0)));

        var sameReport = LabelPathDivergenceComparer.Compare(
            Bundle(first, Array.Empty<LabelPathDiagnosticEvent>()),
            Bundle(sameCamera, Array.Empty<LabelPathDiagnosticEvent>()));
        Assert.Null(sameReport.EarliestDivergentStage);

        var sameSemanticEventReport = LabelPathDivergenceComparer.Compare(
            Bundle(first, [CandidateEvent(first, 1, LabelDiagnosticOutcome.Accepted, LabelDiagnosticReason.CandidateBuilt)]),
            Bundle(
                first with { PresentationRevision = 99 },
                [CandidateEvent(
                    first with { PresentationRevision = 99 },
                    1,
                    LabelDiagnosticOutcome.Accepted,
                    LabelDiagnosticReason.CandidateBuilt)]));
        Assert.Null(sameSemanticEventReport.EarliestDivergentStage);

        var changedReport = LabelPathDivergenceComparer.Compare(
            Bundle(first, Array.Empty<LabelPathDiagnosticEvent>()),
            Bundle(changedCamera, Array.Empty<LabelPathDiagnosticEvent>()));
        Assert.Equal(LabelDiagnosticStage.D5bFrameAsset, changedReport.EarliestDivergentStage);
        Assert.Equal("FrameContext", changedReport.ScopeIdentity);
        Assert.Equal(first, changedReport.BaselineHostingFrame);
        Assert.Equal(changedCamera, changedReport.ComparisonHostingFrame);
        Assert.Null(changedReport.ComparisonOutcome);
        Assert.Null(changedReport.ExpectedTerminalReason);
    }

    [Fact]
    public void P1SemanticSignatureIgnoresUiIdentityAndSubmissionFields()
    {
        var frame = HostingFrameId.Create(10, 20, 30, Viewport(4, new WorldXY(0, 0)));
        var firstInvalidation = new UiInvalidationTraceId(1, 2, 3, 4, 5, 6, 7);
        var secondInvalidation = new UiInvalidationTraceId(8, 9, 10, 11, 12, 13, 14);
        var firstAttempt = new UiRenderAttemptId(1, 2, 3, 4, 5, 6);
        var secondAttempt = new UiRenderAttemptId(7, 8, 9, 10, 11, 12);
        var first = new LabelPathDiagnosticEvent(
            1,
            LabelDiagnosticStage.D10Ui,
            LabelDiagnosticOutcome.ExecutionCompleted,
            LabelDiagnosticReason.Drawn,
            hostingFrame: frame,
            invalidation: firstInvalidation,
            renderAttempt: firstAttempt,
            frameEnvelope: new UiFrameEnvelopeId(firstAttempt, frame),
            invalidateSequence: 101,
            detail: "same semantic event");
        var second = new LabelPathDiagnosticEvent(
            1,
            LabelDiagnosticStage.D10Ui,
            LabelDiagnosticOutcome.ExecutionCompleted,
            LabelDiagnosticReason.Drawn,
            hostingFrame: frame,
            invalidation: secondInvalidation,
            renderAttempt: secondAttempt,
            frameEnvelope: new UiFrameEnvelopeId(secondAttempt, frame),
            invalidateSequence: 202,
            detail: "same semantic event");

        var report = LabelPathDivergenceComparer.Compare(
            Bundle(frame, [first]),
            Bundle(frame, [second]));

        Assert.Null(report.EarliestDivergentStage);
        Assert.Equal(0, report.BaselineUnmatchedCount);
        Assert.Equal(0, report.ComparisonUnmatchedCount);
    }

    [Fact]
    public void P1FrameContextUsesOneLocusAndReportsCameraOrViewportDigestOnly()
    {
        var baseFrame = HostingFrameId.Create(1, 1, 1, Viewport(4, new WorldXY(0, 0)));
        var cameraFrame = HostingFrameId.Create(2, 2, 2, Viewport(5, new WorldXY(0, 0)));
        var viewportFrame = HostingFrameId.Create(
            3,
            3,
            3,
            new ViewportSnapshot(
                new CameraState(new WorldXY(0, 0), 4, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(128, 64), 1)));

        var cameraReport = LabelPathDivergenceComparer.Compare(
            Bundle(baseFrame, Array.Empty<LabelPathDiagnosticEvent>()),
            Bundle(cameraFrame, Array.Empty<LabelPathDiagnosticEvent>()));
        Assert.Equal(LabelDiagnosticStage.D5bFrameAsset, cameraReport.EarliestDivergentStage);
        Assert.Equal("FrameContext", cameraReport.ScopeIdentity);
        Assert.Equal(1, cameraReport.BaselineUnmatchedCount);
        Assert.Equal(1, cameraReport.ComparisonUnmatchedCount);
        Assert.Equal(baseFrame, cameraReport.BaselineHostingFrame);
        Assert.Equal(cameraFrame, cameraReport.ComparisonHostingFrame);

        var viewportReport = LabelPathDivergenceComparer.Compare(
            Bundle(baseFrame, Array.Empty<LabelPathDiagnosticEvent>()),
            Bundle(viewportFrame, Array.Empty<LabelPathDiagnosticEvent>()));
        Assert.Equal(LabelDiagnosticStage.D5bFrameAsset, viewportReport.EarliestDivergentStage);
        Assert.Equal("FrameContext", viewportReport.SelectedLocus);
        Assert.Equal(viewportFrame.CameraDigest, viewportReport.ComparisonCameraDigest);
        Assert.Equal(viewportFrame, viewportReport.ComparisonHostingFrame);
    }

    [Theory]
    [InlineData("slash/pipe|backslash\\semicolon;equals=left", "slash|pipe/backslash\\semicolon;equals=left")]
    [InlineData("a|b", "a\\b")]
    [InlineData("a;b", "a=b")]
    public void P1IdentityOrderingIsCollisionFreeForOpaqueDelimiters(
        string firstLayer,
        string secondLayer)
    {
        var frame = HostingFrameId.Create(1, 1, 1, Viewport(2, new WorldXY(0, 0)));
        var baseline = Bundle(frame, [
            LayerEvent(frame, firstLayer, LabelDiagnosticOutcome.Accepted),
            LayerEvent(frame, secondLayer, LabelDiagnosticOutcome.Rejected),
        ]);
        var comparison = Bundle(frame with { PresentationRevision = 2 }, [
            LayerEvent(frame, firstLayer, LabelDiagnosticOutcome.Rejected),
            LayerEvent(frame, secondLayer, LabelDiagnosticOutcome.Accepted),
        ]);

        var report = LabelPathDivergenceComparer.Compare(baseline, comparison);

        Assert.Equal(LabelDiagnosticStage.D1Style, report.EarliestDivergentStage);
        Assert.Equal(1, report.BaselineUnmatchedCount);
        Assert.Equal(1, report.ComparisonUnmatchedCount);
        Assert.NotNull(report.ScopeIdentity);
    }

    [Fact]
    public void P1TypedIdentityKeyDoesNotCollideWhenCameraAndViewportContainDelimiters()
    {
        var first = new HostingFrameId(1, 2, 3, "camera/pipe|left", "viewport;equals=right");
        var second = new HostingFrameId(1, 2, 3, "camera", "pipe|left/viewport;equals=right");

        Assert.NotEqual(
            LabelPathDivergenceComparer.ComparisonIdentityKeyForTesting(first),
            LabelPathDivergenceComparer.ComparisonIdentityKeyForTesting(second));
    }

    [Fact]
    public void P1MachineReadableReportIdentityIsCollisionFreeForLayerFields()
    {
        var frame = HostingFrameId.Create(1, 1, 1, Viewport(2, new WorldXY(0, 0)));
        var preparation = new PreparationScopeId(
            "source",
            new TileId(0, 0, 0),
            new TileContentRevision(1),
            1);
        var left = LayerEvent(
            frame,
            new LayerTraceId(preparation, "a/2", 3, "c"),
            LabelDiagnosticOutcome.Accepted);
        var right = LayerEvent(
            frame with { PresentationRevision = 2 },
            new LayerTraceId(preparation, "a", 2, "3/c"),
            LabelDiagnosticOutcome.Rejected);

        var report = LabelPathDivergenceComparer.Compare(
            Bundle(frame, [left]),
            Bundle(frame with { PresentationRevision = 2 }, [right]));

        Assert.NotEqual(report.BaselineScopeIdentityKey, report.ComparisonScopeIdentityKey);
        Assert.Contains(
            "LayerTraceId",
            report.BaselineScopeIdentityKey ?? report.ComparisonScopeIdentityKey,
            StringComparison.Ordinal);
        var leftKey = LabelPathDivergenceComparer.ComparisonIdentityKeyForTesting(left.Layer);
        var rightKey = LabelPathDivergenceComparer.ComparisonIdentityKeyForTesting(right.Layer);
        var collidingCanonical = LabelPathDivergenceComparer.CanonicalIdentity(left.Layer);
        Assert.Equal(collidingCanonical, LabelPathDivergenceComparer.CanonicalIdentity(right.Layer));
        Assert.NotEqual(leftKey, rightKey);
        Assert.NotEqual(collidingCanonical, report.BaselineScopeIdentityKey ?? report.ComparisonScopeIdentityKey);

        var reverse = LabelPathDivergenceComparer.Compare(
            Bundle(frame, [right]),
            Bundle(frame with { PresentationRevision = 2 }, [left]));
        Assert.Equal(report.ComparisonScopeIdentityKey, reverse.BaselineScopeIdentityKey);
    }

    [Fact]
    public void A3b_BundleComparatorChoosesEarliestDivergentStage()
    {
        var baselineFrame = HostingFrameId.Create(1, 1, 1, Viewport(2, new WorldXY(0, 0)));
        var comparisonFrame = baselineFrame with { PresentationRevision = 2 };
        var labelEvent = CandidateEvent(
            baselineFrame,
            1,
            LabelDiagnosticOutcome.Accepted,
            LabelDiagnosticReason.CandidateBuilt);
        var changedLabelEvent = CandidateEvent(
            comparisonFrame,
            1,
            LabelDiagnosticOutcome.Rejected,
            LabelDiagnosticReason.CollisionBlocked,
            LabelDiagnosticStage.D6Candidate);
        var baselineDraw = new LabelPathDiagnosticEvent(
            10,
            LabelDiagnosticStage.D9Skia,
            LabelDiagnosticOutcome.Accepted,
            LabelDiagnosticReason.Drawn,
            hostingFrame: baselineFrame,
            detail: "baseline");
        var comparisonDraw = new LabelPathDiagnosticEvent(
            10,
            LabelDiagnosticStage.D9Skia,
            LabelDiagnosticOutcome.Terminal,
            LabelDiagnosticReason.DrawException,
            hostingFrame: comparisonFrame,
            detail: "comparison");

        var report = LabelPathDivergenceComparer.Compare(
            Bundle(baselineFrame, [labelEvent, baselineDraw]),
            Bundle(comparisonFrame, [changedLabelEvent, comparisonDraw]));

        Assert.Equal(LabelDiagnosticStage.D6Candidate, report.EarliestDivergentStage);
        Assert.True(report.UpstreamStagesEqual);
    }

    [Fact]
    public void A5b_BundleComparatorKeepsObservedNoDifferenceInconclusive()
    {
        var frame = HostingFrameId.Create(1, 1, 1, Viewport(2, new WorldXY(0, 0)));
        var baseline = Bundle(frame, Array.Empty<LabelPathDiagnosticEvent>(), inconclusive: true);
        var comparison = Bundle(frame with { SubmissionRevision = 2 }, Array.Empty<LabelPathDiagnosticEvent>());

        var report = LabelPathDivergenceComparer.Compare(baseline, comparison);

        Assert.Null(report.EarliestDivergentStage);
        Assert.True(report.InconclusiveTruncated);
    }

    [Fact]
    public void A4b_ComparatorCoversIdentityAdditionDeletionTerminalPriorityAndNoDifference()
    {
        var frame = HostingFrameId.Create(1, 1, 1, Viewport(2, new WorldXY(0, 0)));
        var added = CandidateEvent(
            frame,
            1,
            LabelDiagnosticOutcome.Accepted,
            LabelDiagnosticReason.CandidateBuilt);
        var deleted = CandidateEvent(
            frame,
            2,
            LabelDiagnosticOutcome.Accepted,
            LabelDiagnosticReason.CandidateBuilt);

        var addition = LabelPathDivergenceComparer.Compare(
            Bundle(frame, [deleted]),
            Bundle(frame, [deleted, added]));
        Assert.Equal(LabelDiagnosticStage.D6Candidate, addition.EarliestDivergentStage);
        Assert.Equal(0, addition.BaselineUnmatchedCount);
        Assert.Equal(1, addition.ComparisonUnmatchedCount);

        var deletion = LabelPathDivergenceComparer.Compare(
            Bundle(frame, [deleted, added]),
            Bundle(frame, [deleted]));
        Assert.Equal(1, deletion.BaselineUnmatchedCount);
        Assert.Equal(0, deletion.ComparisonUnmatchedCount);

        var terminal = LabelPathDivergenceComparer.Compare(
            Bundle(frame, [added]),
            Bundle(frame, [new LabelPathDiagnosticEvent(
                1,
                LabelDiagnosticStage.D6Candidate,
                LabelDiagnosticOutcome.Terminal,
                LabelDiagnosticReason.MissingGlyph,
                label: added.Label,
                hostingFrame: frame)]));
        Assert.Equal(LabelDiagnosticReason.MissingGlyph, terminal.ExpectedTerminalReason);

        var noDifference = LabelPathDivergenceComparer.Compare(
            Bundle(frame, [added]),
            Bundle(frame with { PresentationRevision = 2 }, [added]));
        Assert.Null(noDifference.EarliestDivergentStage);
        Assert.Equal(0, noDifference.BaselineUnmatchedCount);
        Assert.Equal(0, noDifference.ComparisonUnmatchedCount);
    }

    [Fact]
    public void A8_SameCameraRepeatsKeepIdentitySetAndCommandDigestEqual()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(2, 3), 5, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        var first = BuildSyntheticPresentationSnapshot(
            HostingFrameId.Create(1, 10, 20, viewport),
            labelOrdinal: 1,
            commandDigest: "command:stable");
        var second = BuildSyntheticPresentationSnapshot(
            HostingFrameId.Create(2, 11, 21, viewport),
            labelOrdinal: 1,
            commandDigest: "command:stable");

        var firstEvents = first.Events.Where(static item => item.Stage is
            LabelDiagnosticStage.D6Candidate or LabelDiagnosticStage.D8Command).ToArray();
        var secondEvents = second.Events.Where(static item => item.Stage is
            LabelDiagnosticStage.D6Candidate or LabelDiagnosticStage.D8Command).ToArray();
        Assert.Equal(
            firstEvents.Select(static item => item.Label).ToArray(),
            secondEvents.Select(static item => item.Label).ToArray());
        Assert.Equal(
            firstEvents.Select(static item => item.Detail).ToArray(),
            secondEvents.Select(static item => item.Detail).ToArray());
        var report = LabelPathDivergenceComparer.Compare(first, second);
        Assert.Null(report.EarliestDivergentStage);
        Assert.True(report.UpstreamStagesEqual);
    }

    [Fact]
    public void A9_AtoBtoADoesNotCarryBRevisionOrPlacementIntoA2()
    {
        var viewportA = new ViewportSnapshot(
            new CameraState(new WorldXY(2, 3), 5, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        var viewportB = new ViewportSnapshot(
            new CameraState(new WorldXY(8, 13), 7, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(512, 256), 2));
        var a1 = BuildSyntheticPresentationSnapshot(
            HostingFrameId.Create(1, 10, 20, viewportA),
            labelOrdinal: 1,
            commandDigest: "command:A");
        var b = BuildSyntheticPresentationSnapshot(
            HostingFrameId.Create(1, 11, 21, viewportB),
            labelOrdinal: 2,
            commandDigest: "command:B");
        var a2 = BuildSyntheticPresentationSnapshot(
            HostingFrameId.Create(1, 12, 22, viewportA),
            labelOrdinal: 1,
            commandDigest: "command:A");

        var report = LabelPathDivergenceComparer.Compare(a1, a2);
        Assert.Null(report.EarliestDivergentStage);
        Assert.Equal(
            a1.Events.Select(static item => item.Label).ToArray(),
            a2.Events.Select(static item => item.Label).ToArray());
        Assert.DoesNotContain(a2.Events, item => item.HostingFrame == b.Events[0].HostingFrame);
        Assert.NotEqual(a1.Events[0].HostingFrame, b.Events[0].HostingFrame);

        var contaminatedA2 = new LabelPathDiagnosticSnapshot(
            99,
            a2.Events.Concat(b.Events).ToArray(),
            new Dictionary<LabelDiagnosticStage, long>(),
            0,
            0,
            aborted: false,
            inconclusive: false);
        var contaminationReport = LabelPathDivergenceComparer.Compare(a1, contaminatedA2);
        Assert.Equal(LabelDiagnosticStage.D6Candidate, contaminationReport.EarliestDivergentStage);
        Assert.True(contaminationReport.UpstreamStagesEqual);
    }

    [Fact]
    public void A10_StableTargetAndTerminalS3S4ReasonsRemainStageSpecific()
    {
        var collector = new LabelPathDiagnosticCollector();
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 4, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(64, 64), 1));
        var frame = HostingFrameId.Create(1, 1, 1, viewport);
        using (var scope = collector.BeginPresentation(frame))
        {
            collector.RecordFrame(frame, LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.DeferredLinePlacement,
                detail: "stable fallback");
            collector.RecordFrame(frame, LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.ExpectedZoomExclusion,
                detail: "target converged");
            collector.RecordFrame(frame, LabelDiagnosticOutcome.Terminal,
                LabelDiagnosticReason.MissingIcon,
                detail: "icon missing terminal");
        }

        var events = collector.GetSnapshot().Single().Events;
        Assert.Contains(events, static item => item.Stage == LabelDiagnosticStage.D5bFrameAsset
            && item.Outcome == LabelDiagnosticOutcome.Reached
            && item.Reason == LabelDiagnosticReason.DeferredLinePlacement);
        Assert.Contains(events, static item => item.Stage == LabelDiagnosticStage.D5bFrameAsset
            && item.Outcome == LabelDiagnosticOutcome.Reached
            && item.Reason == LabelDiagnosticReason.ExpectedZoomExclusion);
        Assert.Contains(events, static item => item.Stage == LabelDiagnosticStage.D5bFrameAsset
            && item.Outcome == LabelDiagnosticOutcome.Terminal
            && item.Reason == LabelDiagnosticReason.MissingIcon);
        collector.Retire();
    }

    [Fact]
    public void A7_UiUnionCarriesInvalidationAttemptEnvelopeAndExecutionOutcomesOnly()
    {
        var collector = new LabelPathDiagnosticCollector();
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(1, 1), 3, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(32, 32), 1));
        var frame = HostingFrameId.Create(3, 4, 5, viewport);
        var invalidation = new UiInvalidationTraceId(1, 2, 3, 2, 4, 5, 4);
        var attempt = new UiRenderAttemptId(2, 7, 3, 3, 1);
        collector.RecordUiInvalidation(
            invalidation,
            LabelDiagnosticOutcome.Accepted,
            LabelDiagnosticReason.AcceptedNotification,
            invalidateSequence: 3);
        foreach (var (outcome, reason) in new[]
        {
            (LabelDiagnosticOutcome.NoFrame, LabelDiagnosticReason.FrameUnavailable),
            (LabelDiagnosticOutcome.Accepted, LabelDiagnosticReason.ExternalRender),
            (LabelDiagnosticOutcome.Accepted, LabelDiagnosticReason.Coalesced),
            (LabelDiagnosticOutcome.ExecutionStarted, LabelDiagnosticReason.Drawn),
            (LabelDiagnosticOutcome.ExecutionCompleted, LabelDiagnosticReason.Drawn),
            (LabelDiagnosticOutcome.ExecutionFailed, LabelDiagnosticReason.DrawException),
            (LabelDiagnosticOutcome.DisposedBeforeExecution, LabelDiagnosticReason.NoRenderBeforeRetire),
        })
        {
            collector.RecordUiRender(attempt, outcome, reason, frame, detail: "synthetic ui gate");
        }

        var events = collector.GetSnapshot()
            .SelectMany(static snapshot => snapshot.Events)
            .Where(static @event => @event.Stage == LabelDiagnosticStage.D10Ui)
            .ToArray();
        Assert.Contains(events, @event => @event.Invalidation == invalidation
            && @event.RenderAttempt is null
            && @event.Outcome == LabelDiagnosticOutcome.Accepted);
        Assert.Contains(events, @event => @event.RenderAttempt == attempt
            && @event.FrameEnvelope == new UiFrameEnvelopeId(attempt, frame)
            && @event.Outcome == LabelDiagnosticOutcome.NoFrame);
        Assert.Contains(events, @event => @event.RenderAttempt == attempt
            && @event.Outcome == LabelDiagnosticOutcome.ExecutionStarted);
        Assert.Contains(events, @event => @event.RenderAttempt == attempt
            && @event.Outcome == LabelDiagnosticOutcome.ExecutionCompleted);
        Assert.Contains(events, @event => @event.RenderAttempt == attempt
            && @event.Outcome == LabelDiagnosticOutcome.ExecutionFailed);
        Assert.Contains(events, @event => @event.RenderAttempt == attempt
            && @event.Outcome == LabelDiagnosticOutcome.DisposedBeforeExecution);
        Assert.DoesNotContain(events, static @event =>
            @event.Detail is not null && @event.Detail.Contains("compositor", StringComparison.OrdinalIgnoreCase));
        collector.Retire();
    }

    [Fact]
    public void A1a_OnePresentationTokenOwnsEveryFrameStageWithoutFallback()
    {
        var collector = new LabelPathDiagnosticCollector();
        var frame = HostingFrameId.Create(1, 2, 3, Viewport(0, new WorldXY(0, 0)));
        using (var token = collector.BeginPresentation(frame))
        {
            collector.RecordFrame(frame, LabelDiagnosticOutcome.Reached, LabelDiagnosticReason.Prepared);
            collector.RecordFrame(frame, LabelDiagnosticOutcome.Reached, LabelDiagnosticReason.CandidateBuilt);
            collector.RecordFrame(frame, LabelDiagnosticOutcome.Reached, LabelDiagnosticReason.CompleteVariant);
            collector.RecordFrame(frame, LabelDiagnosticOutcome.Reached, LabelDiagnosticReason.CommandBuilt);
            collector.RecordFrame(frame, LabelDiagnosticOutcome.Reached, LabelDiagnosticReason.Drawn);
            token.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
        }

        var snapshot = Assert.Single(collector.GetSnapshot());
        Assert.Equal(
            new[]
            {
                LabelDiagnosticStage.D5bFrameAsset,
                LabelDiagnosticStage.D6Candidate,
                LabelDiagnosticStage.D7Collision,
                LabelDiagnosticStage.D8Command,
                LabelDiagnosticStage.D9Skia,
            },
            snapshot.Events.Select(static item => item.Stage).ToArray());
        Assert.All(snapshot.Events, item => Assert.Equal(frame, item.HostingFrame));
        Assert.Equal(LabelPresentationTerminalReason.RenderCompleted, snapshot.TerminalReason);
    }

    [Fact]
    public void A2a_PresentationTerminalIsExclusiveAndRetainedAfterLateDispose()
    {
        var collector = new LabelPathDiagnosticCollector();
        var frame = HostingFrameId.Create(1, 2, 3, Viewport(0, new WorldXY(0, 0)));
        var token = collector.BeginPresentation(frame);
        token.CompletePresentation(LabelPresentationTerminalReason.NoLabelPlan);
        token.AbortPresentation(LabelPresentationTerminalReason.LabelDrawFailed);
        Assert.Equal(1, collector.CompletedSnapshotCount);
        Assert.Equal(LabelPresentationTerminalReason.NoLabelPlan,
            Assert.Single(collector.GetSnapshot()).TerminalReason);
    }

    [Fact]
    public void A2a_FrameUnavailableIsControlOnlyAndNeverAComparisonBundle()
    {
        var collector = new LabelPathDiagnosticCollector();
        var frame = HostingFrameId.Create(9, 9, 9, Viewport(0, new WorldXY(0, 0)));
        using var scope = collector.BeginPresentation(frame);
        scope.AbortPresentation(LabelPresentationTerminalReason.FrameUnavailable);

        Assert.Empty(collector.GetSnapshot());
        Assert.Contains(collector.PresentationControls, control =>
            control.Reason == LabelPresentationTerminalReason.FrameUnavailable
            && control.HostingFrame == frame);
    }

    [Fact]
    public void A3a_NinthPresentationAdmissionIsNoOpAndCannotEscapeTheCap()
    {
        var collector = new LabelPathDiagnosticCollector();
        var previousFactory = LabelPathDiagnosticEvent.EventFactoryObserverForTesting;
        var factories = 0;
        LabelPathDiagnosticEvent.EventFactoryObserverForTesting = () => factories++;
        var viewport = Viewport(0, new WorldXY(0, 0));
        try
        {
            const int expectedActivePresentationCap = 8;
            var active = Enumerable.Range(0, expectedActivePresentationCap)
                .Select(index => collector.BeginPresentation(HostingFrameId.Create(index, index, index, viewport)))
                .ToArray();
            var droppedFrame = HostingFrameId.Create(99, 99, 99, viewport);
            using var dropped = collector.BeginPresentation(droppedFrame);
            collector.RecordFrame(droppedFrame, LabelDiagnosticOutcome.Reached, LabelDiagnosticReason.Drawn);
            Assert.True(dropped.IsNoOp);
            Assert.Equal(1, collector.DroppedPresentationScopeCount);
            Assert.Equal(0, factories);
            Assert.Contains(collector.PresentationControls,
                control => control.Reason == LabelPresentationTerminalReason.DroppedPresentationScope
                    && control.HostingFrame == droppedFrame);
            Assert.DoesNotContain(collector.GetSnapshot().SelectMany(static item => item.Events),
                item => item.HostingFrame == droppedFrame);
            foreach (var scope in active) scope.Dispose();
        }
        finally
        {
            LabelPathDiagnosticEvent.EventFactoryObserverForTesting = previousFactory;
        }
    }

    [Fact]
    public void A4a_UiSnapshotsAreNotPresentationComparisonBundles()
    {
        var collector = new LabelPathDiagnosticCollector();
        var frame = HostingFrameId.Create(1, 2, 3, Viewport(0, new WorldXY(0, 0)));
        var attempt = new UiRenderAttemptId(1, 1, null, null, 0);
        using (collector.BeginPresentation(frame))
        {
            collector.RecordFrame(frame, LabelDiagnosticOutcome.Reached, LabelDiagnosticReason.CommandBuilt);
        }
        using (collector.BeginUi(attempt))
        {
            collector.RecordUiRender(attempt, LabelDiagnosticOutcome.ExecutionCompleted,
                LabelDiagnosticReason.Drawn, frame);
        }

        Assert.Single(collector.GetSnapshot(), snapshot =>
            snapshot.Events.Any(item => item.Stage == LabelDiagnosticStage.D8Command));
        Assert.Single(collector.GetSnapshot(), snapshot =>
            snapshot.Events.Any(item => item.Stage == LabelDiagnosticStage.D10Ui));
        Assert.Equal(1, collector.RetainedPresentationScopeCount);
    }

    [Fact]
    public void A5a_RetirementSealsAcceptedUiExactlyOnceAndClearsPending()
    {
        var collector = new LabelPathDiagnosticCollector();
        var identity = new UiInvalidationTraceId(1, 2, 3, 1, 4, 5, 6);
        var admission = collector.AdmitUiInvalidation(identity);
        Assert.NotNull(admission);
        Assert.True(collector.CommitUiInvalidation(admission!, 10));
        collector.RetireUiInvalidation(identity, 10, LabelDiagnosticReason.RejectedStaleEpoch);
        collector.RetireUiInvalidation(identity, 10, LabelDiagnosticReason.RejectedStaleEpoch);
        var events = collector.GetSnapshot().SelectMany(static item => item.Events).ToArray();
        Assert.Single(events);
        Assert.Equal(LabelDiagnosticOutcome.NoRenderBeforeRetire, events[0].Outcome);
    }

    [Fact]
    public void A5a_CollectorRetireSealsUntransferredPendingExactlyOnce()
    {
        var collector = new LabelPathDiagnosticCollector();
        var identity = new UiInvalidationTraceId(2, 3, 4, 5, 6, 7, 8);
        Assert.NotNull(collector.AdmitUiInvalidation(identity));

        collector.Retire();
        collector.Retire();

        var events = collector.GetSnapshot()
            .SelectMany(static snapshot => snapshot.Events)
            .Where(static @event => @event.Stage == LabelDiagnosticStage.D10Ui)
            .ToArray();
        Assert.Single(events);
        Assert.Equal(identity, events[0].Invalidation);
        Assert.Equal(LabelDiagnosticOutcome.NoRenderBeforeRetire, events[0].Outcome);
        Assert.Equal(LabelDiagnosticReason.NoRenderBeforeRetire, events[0].Reason);
    }

    [Fact]
    public void A6a_NotificationAndApplyEpochsRemainDistinctAndRetiredCommitFails()
    {
        var collector = new LabelPathDiagnosticCollector();
        var identity = new UiInvalidationTraceId(1, 22, 3, 7, 4, 5, 6);
        Assert.NotEqual(identity.ApplyEpoch, identity.NotificationEpoch);
        var admission = collector.AdmitUiInvalidation(identity);
        Assert.NotNull(admission);
        collector.RetireUiInvalidation(identity, null, LabelDiagnosticReason.RejectedStaleStyle);
        Assert.False(collector.CommitUiInvalidation(admission!, 11));
        var control = collector.GetExport().UiControlState;
        Assert.Equal(1, control.RetiredByStyleCount);
        Assert.Equal(0, control.RetiredPendingDropCount);
        Assert.Equal(identity.ApplyEpoch, control.LastRetiredEpoch);
    }

    [Fact]
    public void A7a_PendingBoundaryDropsOldestWithoutGrowingBeyondBound()
    {
        var collector = new LabelPathDiagnosticCollector();
        for (var index = 0; index < LabelPathDiagnosticCollector.MaxRetainedUiInvalidations + 1; index++)
        {
            collector.AdmitUiInvalidation(new UiInvalidationTraceId(1, 2, index + 1, 2, 3, 4, index));
        }

        Assert.Equal(1, collector.DroppedPendingUiCount);
        Assert.Equal(0, collector.RetainedUiInvalidationCount);
    }

    [Fact]
    public void A7a_CompletedUiHistoryHasIndependent256RecordBound()
    {
        var collector = new LabelPathDiagnosticCollector();
        for (var index = 0; index < LabelPathDiagnosticCollector.MaxCompletedUiLifecycleRecords + 1; index++)
        {
            var attempt = new UiRenderAttemptId(1, index + 1, null, null, 0);
            using var scope = collector.BeginUi(attempt);
            collector.RecordUiRender(
                attempt,
                LabelDiagnosticOutcome.ExecutionCompleted,
                LabelDiagnosticReason.Drawn);
        }

        Assert.Equal(LabelPathDiagnosticCollector.MaxCompletedUiLifecycleRecords,
            collector.RetainedUiInvalidationCount);
        Assert.Equal(1, collector.DroppedCompletedUiHistoryCount);
        Assert.True(collector.GetExport().InconclusiveTruncated);
    }

    [Fact]
    public void A8a_AdmissionTransitionsOnlyOnceFromAcceptedToRetired()
    {
        var collector = new LabelPathDiagnosticCollector();
        var identity = new UiInvalidationTraceId(1, 2, 3, 2, 3, 4, 5);
        var admission = collector.AdmitUiInvalidation(identity);
        Assert.NotNull(admission);
        Assert.True(collector.CommitUiInvalidation(admission!, 1));
        collector.RetireUiInvalidation(identity, 1, LabelDiagnosticReason.RejectedStaleSource);
        Assert.False(collector.CommitUiInvalidation(admission!, 2));
        Assert.Single(collector.GetSnapshot().SelectMany(static item => item.Events));
    }

    [Fact]
    public void A9a_NoOpUiScopeProducesNoEventsOrFactoryObjects()
    {
        var collector = new LabelPathDiagnosticCollector();
        var previous = LabelPathDiagnosticEvent.EventFactoryObserverForTesting;
        var factories = 0;
        LabelPathDiagnosticEvent.EventFactoryObserverForTesting = () => factories++;
        try
        {
            var scopes = Enumerable.Range(0, LabelPathDiagnosticCollector.MaxActiveUiOperations + 1)
                .Select(index => collector.BeginUi(new UiRenderAttemptId(1, index, null, null, 0)))
                .ToArray();
            var noOp = scopes[^1];
            collector.RecordUiRender(noOp.Identity, LabelDiagnosticOutcome.Accepted,
                LabelDiagnosticReason.ExternalRender);
            Assert.True(noOp.IsNoOp);
            Assert.Equal(0, factories);
            foreach (var scope in scopes) scope.Dispose();
            Assert.DoesNotContain(collector.GetSnapshot().SelectMany(static item => item.Events),
                item => item.RenderAttempt == noOp.Identity);
        }
        finally
        {
            LabelPathDiagnosticEvent.EventFactoryObserverForTesting = previous;
            collector.Retire();
        }
    }

    [Fact]
    public void P1CanonicalUiEntryHasOneIrreversibleLifecycleAndDoubleCommitIsFalse()
    {
        var collector = new LabelPathDiagnosticCollector();
        var identity = new UiInvalidationTraceId(7, 1, 1, 0, 2, 3, 4);
        var tokenNullable = collector.AdmitUiInvalidation(identity);
        Assert.NotNull(tokenNullable);
        var token = tokenNullable!;
        Assert.Equal(UiCanonicalEntryState.Accepted, token.State);
        Assert.True(collector.CommitUiInvalidation(token, 11));
        Assert.Equal(11, token.RequestSequence);
        Assert.False(collector.CommitUiInvalidation(token, 12));

        var attempt = new UiRenderAttemptId(1, 1, 11, 11, 1);
        using var ui = collector.BeginUi(attempt);
        collector.MovePendingUiToScope(ui, [(identity, 11)]);
        Assert.Equal(UiCanonicalEntryState.Transferred, token.State);
        Assert.False(collector.CommitUiInvalidation(token, 13));
        ui.Complete();
        Assert.Equal(UiCanonicalEntryState.Sealed, token.State);
        Assert.Single(collector.GetExport().CompletedUiLifecycleRecords);
    }

    [Fact]
    public void P1PendingRetirementAndDropAreBoundedControlMoves()
    {
        var collector = new LabelPathDiagnosticCollector();
        for (var index = 0; index < LabelPathDiagnosticCollector.MaxRetainedUiInvalidations + 9; index++)
        {
            collector.AdmitUiInvalidation(new UiInvalidationTraceId(1, 1, index + 1, 0, 1, 1, index));
        }

        Assert.Equal(LabelPathDiagnosticCollector.MaxRetainedUiInvalidations, collector.PendingUiEntryCount);
        Assert.Equal(9, collector.DroppedPendingUiCount);
        Assert.NotNull(collector.GetExport().UiControlState.LastDroppedPendingAccepted);
        Assert.Equal(0, collector.GetExport().UiControlState.DroppedCompletedUiHistoryCount);
        Assert.True(collector.GetExport().InconclusiveTruncated);
    }

    [Fact]
    public void P1RetirementDropMarkerDoesNotConsumeCompletedUiHistoryCapacity()
    {
        var collector = new LabelPathDiagnosticCollector();
        for (var index = 0; index < LabelPathDiagnosticCollector.MaxCompletedUiLifecycleRecords; index++)
        {
            using var scope = collector.BeginUi(new UiRenderAttemptId(1, index + 1, null, null, 0));
            collector.RecordUiRender(
                scope.Identity,
                LabelDiagnosticOutcome.ExecutionCompleted,
                LabelDiagnosticReason.Drawn);
        }

        Assert.NotNull(collector.AdmitUiInvalidation(
            new UiInvalidationTraceId(2, 1, 1, 1, 1, 1, 1)));
        collector.Retire();

        var export = collector.GetExport();
        Assert.Equal(0, export.UiControlState.DroppedCompletedUiHistoryCount);
        Assert.Single(export.RetiredUiLifecycleRecords);
        Assert.Contains(
            export.RetiredUiLifecycleRecords.Single().Events,
            static @event => @event.Outcome == LabelDiagnosticOutcome.NoRenderBeforeRetire);
        Assert.True(export.InconclusiveTruncated);
    }

    [Fact]
    public void P1NoOpUiRetentionRemainsBoundedAcrossArbitraryAdmissions()
    {
        var collector = new LabelPathDiagnosticCollector();
        var previous = LabelPathDiagnosticEvent.EventFactoryObserverForTesting;
        var factories = 0;
        LabelPathDiagnosticEvent.EventFactoryObserverForTesting = () => factories++;
        try
        {
            var held = Enumerable.Range(0, LabelPathDiagnosticCollector.MaxActiveUiOperations)
                .Select(index => collector.BeginUi(new UiRenderAttemptId(1, index + 1, null, null, 0)))
                .ToArray();
            for (var index = 0; index < 1_000; index++)
            {
                var scope = collector.BeginUi(new UiRenderAttemptId(1, index + 10_000, null, null, 0));
                Assert.True(scope.IsNoOp);
                collector.RecordUiRender(scope.Identity, LabelDiagnosticOutcome.ExecutionCompleted,
                    LabelDiagnosticReason.Drawn);
                scope.Dispose();
            }

            Assert.InRange(collector.NoOpUiRetentionCount, 0, LabelPathDiagnosticCollector.MaxActiveUiOperations);
            Assert.Equal(0, factories);
            Assert.True(collector.GetExport().InconclusiveTruncated);
            foreach (var scope in held) scope.Dispose();
        }
        finally
        {
            LabelPathDiagnosticEvent.EventFactoryObserverForTesting = previous;
        }
    }

    [Fact]
    public void P1CombinedUiTransitionsAssignEachAcceptedEntryToExactlyOneTerminalPath()
    {
        var collector = new LabelPathDiagnosticCollector();
        var retiredIdentity = new UiInvalidationTraceId(4, 1, 1, 0, 1, 1, 1);
        var retiredToken = collector.AdmitUiInvalidation(retiredIdentity);
        Assert.NotNull(retiredToken);

        Assert.True(collector.CaptureUiInvalidationRetirement(
            retiredIdentity,
            sequence: 3,
            LabelDiagnosticReason.RejectedStaleEpoch,
            out var retirement));
        Assert.Equal(UiCanonicalEntryState.Retired, retiredToken!.State);
        Assert.False(collector.CommitUiInvalidation(retiredToken, 3));
        collector.CompleteUiInvalidationRetirement(retirement);

        var transferredIdentity = new UiInvalidationTraceId(4, 1, 2, 0, 1, 1, 2);
        var transferredToken = collector.AdmitUiInvalidation(transferredIdentity);
        Assert.NotNull(transferredToken);
        using var ui = collector.BeginUi(new UiRenderAttemptId(1, 1, 3, 3, 1));
        var transfer = collector.CapturePendingUiToScope(
            ui,
            [(transferredIdentity, 4)]);
        Assert.Single(transfer);
        Assert.Equal(UiCanonicalEntryState.Transferred, transferredToken!.State);
        Assert.False(collector.CommitUiInvalidation(transferredToken, 4));
        Assert.False(collector.CaptureUiInvalidationRetirement(
            transferredIdentity,
            sequence: 4,
            LabelDiagnosticReason.RejectedStaleEpoch,
            out _));
        collector.CompletePendingUiToScope(ui, transfer);
        ui.Complete();

        var events = collector.GetSnapshot()
            .SelectMany(static snapshot => snapshot.Events)
            .Where(static @event => @event.Stage == LabelDiagnosticStage.D10Ui)
            .ToArray();
        Assert.Contains(events, static @event =>
            @event.Outcome == LabelDiagnosticOutcome.NoRenderBeforeRetire);
        Assert.Contains(events, static @event =>
            @event.Outcome == LabelDiagnosticOutcome.Accepted);
        Assert.Equal(2, events.Length);
    }

    [Fact]
    public void P1AttachUiEnvelopeUpdatesTheSamePresentationBundleAndRevision()
    {
        var collector = new LabelPathDiagnosticCollector();
        var frame = HostingFrameId.Create(1, 2, 3, Viewport(0, new WorldXY(0, 0)));
        var attempt = new UiRenderAttemptId(1, 1, null, null, 0, 1);
        using (var scope = collector.BeginPresentation(frame))
        {
            collector.RecordFrame(frame, LabelDiagnosticOutcome.Reached, LabelDiagnosticReason.CommandBuilt);
            scope.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
        }

        var secondFrame = HostingFrameId.Create(2, 3, 4, Viewport(0, new WorldXY(1, 1)));
        using (var scope = collector.BeginPresentation(secondFrame))
        {
            collector.RecordFrame(secondFrame, LabelDiagnosticOutcome.Reached, LabelDiagnosticReason.CommandBuilt);
            scope.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
        }

        var before = collector.ExportRevision;
        collector.AttachUiFrameEnvelope(new UiFrameEnvelopeId(attempt, secondFrame), 1);
        var export = collector.GetExport();
        Assert.Equal(2, export.PresentationFrameBundles.Count);
        var firstBundle = export.PresentationFrameBundles[0];
        var bundle = export.PresentationFrameBundles[1];
        Assert.Null(firstBundle.AttachedUiFrameEnvelope);
        Assert.Equal(new UiFrameEnvelopeId(attempt, secondFrame), bundle.AttachedUiFrameEnvelope);
        Assert.True(bundle.InconclusiveTruncated);
        Assert.True(export.ExportRevision > before);
    }

    [Fact]
    public void P1PresentationControlsAreTypedAndNeverComparatorBundles()
    {
        var collector = new LabelPathDiagnosticCollector();
        var frame = HostingFrameId.Create(1, 2, 3, Viewport(0, new WorldXY(0, 0)));
        using (var scope = collector.BeginPresentation(frame))
        {
            scope.AbortPresentation(LabelPresentationTerminalReason.FrameUnavailable);
        }

        var export = collector.GetExport();
        Assert.Empty(export.PresentationFrameBundles);
        Assert.Equal(1, export.PresentationControlState.FrameUnavailableCount);
        Assert.Equal(frame, export.PresentationControlState.LastFrameUnavailable);
    }

    [Fact]
    public void P1CollectorRetireTurnsActivePresentationIntoOneControlWithoutSealingBundle()
    {
        var collector = new LabelPathDiagnosticCollector();
        var frame = HostingFrameId.Create(10, 20, 30, Viewport(0, new WorldXY(0, 0)));
        var scope = collector.BeginPresentation(frame);
        collector.Retire();
        scope.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
        scope.Dispose();

        var export = collector.GetExport();
        Assert.Empty(export.PresentationFrameBundles);
        Assert.Equal(1, export.PresentationControlState.CollectorRetiredPresentationCount);
        Assert.Contains(collector.PresentationControls, control =>
            control.Reason == LabelPresentationTerminalReason.CollectorRetired
            && control.HostingFrame == frame);
    }

    [Fact]
    public void P1PresentationBundleJoinsPreparationAndAssetSnapshotsButNotUiControls()
    {
        var collector = new LabelPathDiagnosticCollector();
        var preparation = new PreparationScopeId(
            "source",
            new TileId(0, 0, 0),
            new TileContentRevision(1),
            2);
        using (var scope = collector.BeginPreparation(preparation))
        {
            scope.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D1Style,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.Prepared,
                preparation: preparation));
        }

        var asset = AssetRequestIdentity.Create(["Noto Sans"], "0-255");
        collector.RecordAssetState(
            asset,
            LabelDiagnosticReason.Ready,
            LabelDiagnosticOutcome.Accepted);

        var prepared = new PreparedLabelIdentity(
            preparation.SourceId,
            preparation.CanonicalTile,
            preparation.ContentRevision,
            preparation.StyleRevision,
            "labels",
            3,
            "roads",
            4,
            0);
        var label = new LabelTraceId(
            prepared,
            new TilePlacement(preparation.CanonicalTile, 0),
            MapPresentationOrigin.Target,
            LabelRole.Text);
        var frame = HostingFrameId.Create(
            1,
            2,
            3,
            new ViewportSnapshot(
                new CameraState(new WorldXY(0, 0), 1, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(32, 32), 1)));
        using (var scope = collector.BeginPresentation(frame))
        {
            collector.RecordFrame(
                frame,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.CandidateBuilt,
                label: label,
                assetRequest: "Noto Sans/0-255");
        }

        var export = collector.GetExport();
        var bundle = Assert.Single(export.PresentationFrameBundles);
        Assert.Single(bundle.RelatedPreparationSnapshots);
        Assert.Single(bundle.RelatedAssetSnapshots);
        var uiAttempt = new UiRenderAttemptId(1, 1, null, null, 0);
        using (var ui = collector.BeginUi(uiAttempt))
        {
            collector.RecordUiRender(
                uiAttempt,
                LabelDiagnosticOutcome.ExecutionCompleted,
                LabelDiagnosticReason.Drawn);
        }
        var afterUi = collector.GetExport();
        Assert.Single(afterUi.PresentationFrameBundles);
        Assert.Single(afterUi.CompletedUiLifecycleRecords);
        Assert.DoesNotContain(
            bundle.RelatedPreparationSnapshots.SelectMany(static snapshot => snapshot.Events),
            static @event => @event.Stage == LabelDiagnosticStage.D10Ui);
        Assert.Empty(collector.PresentationControls);
    }

    [Fact]
    public void P1PresentationTerminalCapabilityMovesExactlyOnce()
    {
        var collector = new LabelPathDiagnosticCollector();
        var frame = HostingFrameId.Create(
            1,
            2,
            3,
            new ViewportSnapshot(
                new CameraState(new WorldXY(0, 0), 1, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(32, 32), 1)));
        var scope = collector.BeginPresentation(frame);
        var capability = new LabelPathPresentationTerminalCapability(scope, collector);
        var adopted = capability.AdoptPresentationLifetime();
        Assert.NotNull(adopted);
        Assert.Null(capability.AdoptPresentationLifetime());
        adopted!.CompletePresentation(LabelPresentationTerminalReason.DisposedBeforeExecution);
        Assert.Equal(0, collector.ActiveScopeCount);
    }

    [Fact]
    public void P1EvictedPreparationJoinMakesPresentationInconclusive()
    {
        var collector = new LabelPathDiagnosticCollector();
        var first = new PreparationScopeId(
            "source",
            new TileId(0, 0, 0),
            new TileContentRevision(1),
            1);
        using (var scope = collector.BeginPreparation(first))
        {
            scope.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D1Style,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.Prepared,
                preparation: first));
        }

        for (var index = 0; index < LabelPathDiagnosticCollector.MaxRetainedPreparationScopes; index++)
        {
            var preparation = first with { StyleRevision = index + 2L };
            using var scope = collector.BeginPreparation(preparation);
            scope.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D1Style,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.Prepared,
                preparation: preparation));
        }

        var label = new LabelTraceId(
            new PreparedLabelIdentity(
                first.SourceId,
                first.CanonicalTile,
                first.ContentRevision,
                first.StyleRevision,
                "labels",
                0,
                "roads",
                0,
                0),
            new TilePlacement(first.CanonicalTile, 0),
            MapPresentationOrigin.Target,
            LabelRole.Text);
        var frame = HostingFrameId.Create(1, 1, 1, Viewport(0, new WorldXY(0, 0)));
        using (var scope = collector.BeginPresentation(frame))
        {
            collector.RecordFrame(
                frame,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.CandidateBuilt,
                label: label);
        }

        var bundle = Assert.Single(collector.GetExport().PresentationFrameBundles);
        Assert.Empty(bundle.RelatedPreparationSnapshots);
        Assert.True(bundle.InconclusiveTruncated);
    }

    private static LabelPathDiagnosticSnapshot BuildSyntheticPresentationSnapshot(
        HostingFrameId frame,
        int labelOrdinal,
        string commandDigest)
    {
        var prepared = new PreparedLabelIdentity(
            "source",
            new TileId(0, 0, 0),
            new TileContentRevision(1),
            1,
            "label",
            0,
            "roads",
            0,
            labelOrdinal);
        var label = new LabelTraceId(
            prepared,
            new TilePlacement(prepared.Tile, 0),
            MapPresentationOrigin.Target,
            LabelRole.Text);
        return new LabelPathDiagnosticSnapshot(
            frame.SubmissionRevision,
            [
                new LabelPathDiagnosticEvent(
                    1,
                    LabelDiagnosticStage.D6Candidate,
                    LabelDiagnosticOutcome.Accepted,
                    LabelDiagnosticReason.CandidateBuilt,
                    label: label,
                    hostingFrame: frame),
                new LabelPathDiagnosticEvent(
                    2,
                    LabelDiagnosticStage.D8Command,
                    LabelDiagnosticOutcome.Accepted,
                    LabelDiagnosticReason.CommandBuilt,
                    label: label,
                    hostingFrame: frame,
                    detail: commandDigest),
            ],
            new Dictionary<LabelDiagnosticStage, long>(),
            0,
            0,
            aborted: false,
            inconclusive: false);
    }

    private static LabelPathDiagnosticEvent CandidateEvent(
        HostingFrameId frame,
        int labelOrdinal,
        LabelDiagnosticOutcome outcome,
        LabelDiagnosticReason reason,
        LabelDiagnosticStage stage = LabelDiagnosticStage.D6Candidate)
    {
        var prepared = new PreparedLabelIdentity(
            "source",
            new TileId(0, 0, 0),
            new TileContentRevision(1),
            1,
            "label",
            0,
            "roads",
            0,
            labelOrdinal);
        return new LabelPathDiagnosticEvent(
            labelOrdinal,
            stage,
            outcome,
            reason,
            label: new LabelTraceId(
                prepared,
                new TilePlacement(prepared.Tile, 0),
                MapPresentationOrigin.Target,
                LabelRole.Text),
            hostingFrame: frame);
    }

    private static LabelPathDiagnosticEvent LayerEvent(
        HostingFrameId frame,
        string layerName,
        LabelDiagnosticOutcome outcome) =>
        LayerEvent(
            frame,
            new LayerTraceId(
                new PreparationScopeId(
                    "source",
                    new TileId(0, 0, 0),
                    new TileContentRevision(1),
                    1),
                layerName,
                0,
                "roads"),
            outcome);

    private static LabelPathDiagnosticEvent LayerEvent(
        HostingFrameId frame,
        LayerTraceId layer,
        LabelDiagnosticOutcome outcome) =>
        new(
            1,
            LabelDiagnosticStage.D1Style,
            outcome,
            LabelDiagnosticReason.Prepared,
            layer: layer,
            hostingFrame: frame);

    private static PresentationFrameBundle Bundle(
        HostingFrameId frame,
        IReadOnlyList<LabelPathDiagnosticEvent> events,
        bool inconclusive = false)
    {
        var snapshot = new LabelPathDiagnosticSnapshot(
            frame.PresentationRevision,
            events,
            new Dictionary<LabelDiagnosticStage, long>(),
            0,
            0,
            aborted: false,
            inconclusive: inconclusive);
        return new PresentationFrameBundle(
            frame.PresentationRevision,
            snapshot.Sequence,
            frame,
            snapshot,
            Array.Empty<LabelPathDiagnosticSnapshot>(),
            Array.Empty<LabelPathDiagnosticSnapshot>(),
            inconclusive);
    }

    private static PreparationScopeId Preparation(string sourceId, long styleRevision) =>
        new(
            sourceId,
            new TileId(0, 0, 0),
            new TileContentRevision(1),
            styleRevision);

    private static LabelPathDiagnosticEvent DiagnosticEventForSlot(
        string slot,
        string styleLayerId,
        HostingFrameId frame)
    {
        var preparation = Preparation("source", 1);
        var layer = new LayerTraceId(preparation, styleLayerId, 0, "roads");
        var feature = new FeatureTraceId(layer, 0);
        var prepared = new PreparedLabelId(feature, 0);
        var label = TraceLabel(styleLayerId, 0);
        return slot switch
        {
            "layer" => new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D1Style,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.Prepared,
                layer: layer,
                hostingFrame: frame,
                detail: $"{slot}:{styleLayerId}"),
            "feature" => new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D2SourceFeature,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.Prepared,
                feature: feature,
                hostingFrame: frame,
                detail: $"{slot}:{styleLayerId}"),
            "prepared" => new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D4Prepared,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.Prepared,
                prepared: prepared,
                hostingFrame: frame,
                detail: $"{slot}:{styleLayerId}"),
            "label" => new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D6Candidate,
                LabelDiagnosticOutcome.Accepted,
                LabelDiagnosticReason.CandidateBuilt,
                label: label,
                hostingFrame: frame,
                detail: $"{slot}:{styleLayerId}"),
            "blocking" => new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D7Collision,
                LabelDiagnosticOutcome.Rejected,
                LabelDiagnosticReason.CollisionBlocked,
                blockingLabel: label,
                hostingFrame: frame,
                detail: $"{slot}:{styleLayerId}"),
            _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, null),
        };
    }

    private static LabelTraceId TraceLabel(string styleLayerId, int labelOrdinal)
    {
        var preparation = Preparation("source", 1);
        var identity = new PreparedLabelIdentity(
            preparation.SourceId,
            preparation.CanonicalTile,
            preparation.ContentRevision,
            preparation.StyleRevision,
            styleLayerId,
            0,
            "roads",
            0,
            labelOrdinal);
        return new LabelTraceId(
            identity,
            new TilePlacement(preparation.CanonicalTile, 0),
            MapPresentationOrigin.Target,
            LabelRole.Text);
    }

    private static ViewportSnapshot Viewport(double zoom, WorldXY center) => new(
        new CameraState(center, zoom, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(64, 64), 1));

    [Fact]
    public async Task PreparationProductionPathDoesNotInventFeatureOrFrameIdentities()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            var context = StyleDocumentContext.Load(
                "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"{name}\",\"text-font\":[\"A\"]}}]}"u8,
                new StyleBaseLocation("base"));
            await using var runtime = new SymbolPreparationRuntime(
                context,
                new NotFoundResolver(),
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                sink: sink);
            using var prepared = runtime.PrepareTile(
                "src",
                new TileId(0, 0, 0),
                new DecodedVectorTile([
                    new DecodedLayer(
                        "roads",
                        2,
                        4096,
                        [new DecodedFeature(
                            null,
                            new MvtPointGeometry([new TileLocalPoint(1, 1)]),
                            new Dictionary<string, MvtValue>
                            {
                                ["name"] = MvtValue.FromString("A"),
                            })]),
                ]),
                new TileContentRevision(1));

            var events = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .ToArray();
            Assert.Contains(events, static @event =>
                @event.Stage == LabelDiagnosticStage.D1Style
                && @event.Layer is not null
                && @event.Feature is null
                && @event.HostingFrame is null);
            Assert.Contains(events, static @event =>
                @event.Stage == LabelDiagnosticStage.D3Evaluation
                && @event.Feature is not null);
            Assert.Contains(events, static @event =>
                @event.Stage == LabelDiagnosticStage.D4Prepared
                && @event.Prepared is not null
                && @event.HostingFrame is null);
            Assert.DoesNotContain(events, static @event =>
                @event.Stage <= LabelDiagnosticStage.D4Prepared
                && @event.Feature is null
                && @event.Prepared is not null);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task A1_DiagnosticsOffAndRegistryMissCreateNoEventsOrIdentities()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"{name}\",\"text-font\":[\"A\"]}}]}"u8,
            new StyleBaseLocation("base"));
        var tile = new DecodedVectorTile([
            new DecodedLayer(
                "roads",
                2,
                4096,
                [new DecodedFeature(
                    null,
                    new MvtPointGeometry([new TileLocalPoint(1, 1)]),
                    new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString("A"),
                    })]),
        ]);
        var factoryCalls = 0;
        PreparedLabelIdentity[] diagnosticsOffLabels;
        PreparedLabelIdentity[] registryMissLabels;
        var previousObserver = LabelPathDiagnosticEvent.EventFactoryObserverForTesting;
        LabelPathDiagnosticEvent.EventFactoryObserverForTesting = () => factoryCalls++;
        try
        {
            await using (var diagnosticsOff = new SymbolPreparationRuntime(
                context,
                new NotFoundResolver(),
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                sink: null))
            {
                using var prepared = diagnosticsOff.PrepareTile(
                    "src", new TileId(0, 0, 0), tile, new TileContentRevision(1));
                Assert.NotNull(prepared);
                diagnosticsOffLabels = prepared.Labels.Select(static label => label.Identity).ToArray();
            }

            var unregisteredSink = new Sink();
            Assert.False(LabelPathDiagnosticRegistry.TryGet(unregisteredSink, out _));
            await using (var registryMiss = new SymbolPreparationRuntime(
                context,
                new NotFoundResolver(),
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                sink: unregisteredSink))
            {
                using var prepared = registryMiss.PrepareTile(
                    "src", new TileId(0, 0, 0), tile, new TileContentRevision(1));
                Assert.NotNull(prepared);
                registryMissLabels = prepared.Labels.Select(static label => label.Identity).ToArray();
            }

            Assert.Equal(0, factoryCalls);
            Assert.Equal(diagnosticsOffLabels, registryMissLabels);
        }
        finally
        {
            LabelPathDiagnosticEvent.EventFactoryObserverForTesting = previousObserver;
        }
    }

    [Fact]
    public async Task PreparationSourceBranchRecordsFirstTerminalReasonWithoutFakeFeatures()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            var context = StyleDocumentContext.Load(
                "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]},\"other\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"mismatch\",\"type\":\"symbol\",\"source\":\"other\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"A\",\"text-font\":[\"A\"]}},{\"id\":\"absent\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"missing\",\"layout\":{\"text-field\":\"A\",\"text-font\":[\"A\"]}},{\"id\":\"zero\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"A\",\"text-font\":[\"A\"]}}]}"u8,
                new StyleBaseLocation("base"));
            await using var runtime = new SymbolPreparationRuntime(
                context,
                new NotFoundResolver(),
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                sink: sink);
            using var prepared = runtime.PrepareTile(
                "src",
                new TileId(0, 0, 0),
                new DecodedVectorTile([
                    new DecodedLayer("roads", 2, 4096, Array.Empty<DecodedFeature>()),
                    new DecodedLayer("other", 2, 4096, Array.Empty<DecodedFeature>()),
                ]),
                new TileContentRevision(1));

            var events = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Stage == LabelDiagnosticStage.D2SourceFeature)
                .ToArray();
            Assert.Contains(events, static @event => @event.Layer?.StyleLayerId == "mismatch"
                && @event.Reason == LabelDiagnosticReason.SourceMismatch
                && @event.DecodedLayer is null
                && @event.Feature is null);
            Assert.Contains(events, static @event => @event.Layer?.StyleLayerId == "absent"
                && @event.Reason == LabelDiagnosticReason.SourceLayerAbsent
                && @event.Feature is null);
            Assert.Contains(events, static @event => @event.Layer?.StyleLayerId == "zero"
                && @event.Reason == LabelDiagnosticReason.SourceLayerMatchedFeatureCountZero
                && @event.Feature is null);
        }
        finally
        {
            LabelPathDiagnosticRegistry.Detach(token);
            GC.KeepAlive(sink); // The registry keeps only a weak reference to this fixture.
            collector.Retire();
        }
    }

    [Fact]
    public async Task AssetAdmissionSuppressionIsObservedAsPendingNotTerminalFailure()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            var context = StyleDocumentContext.Load(
                "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"text-field\":\"A\",\"text-font\":[\"A\"]}}]}"u8,
                new StyleBaseLocation("base"));
            var hooks = new SymbolPreparationRuntimeTestHooks
            {
                EnsureRangeRequested = static (_, _) => GlyphEnsureResult.SuppressedRetryRequired,
            };
            await using var runtime = new SymbolPreparationRuntime(
                context,
                new NotFoundResolver(),
                GlyphBitmapLayout.Create(0, 0),
                static () => { },
                sink: sink,
                testHooks: hooks);
            using var prepared = runtime.PrepareTile(
                "src",
                new TileId(0, 0, 0),
                new DecodedVectorTile([
                    new DecodedLayer("roads", 2, 4096, [new DecodedFeature(
                        null,
                        new MvtPointGeometry([new TileLocalPoint(1, 1)]),
                        new Dictionary<string, MvtValue>())]),
                ]),
                new TileContentRevision(1));

            var events = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Stage == LabelDiagnosticStage.D5aAssetState)
                .ToArray();
            // PrepareTile only builds immutable data.  D5a is emitted by the
            // visible-frame admission path after a real Ensure call.
            Assert.Empty(events);
            Assert.DoesNotContain(events, static @event => @event.Reason == LabelDiagnosticReason.Failure);

            _ = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                new ViewportSnapshot(
                    new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
                    new ViewportMetrics(new SizeD(128, 128), 1)));

            events = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Stage == LabelDiagnosticStage.D5aAssetState)
                .ToArray();
            Assert.Contains(events, static @event => @event.Reason == LabelDiagnosticReason.Pending
                && @event.Outcome == LabelDiagnosticOutcome.Reached);
            Assert.DoesNotContain(events, static @event => @event.Reason == LabelDiagnosticReason.Failure);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    private sealed class ThrowingIdentitySink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event)
        {
        }

        public override bool Equals(object? obj) => throw new InvalidOperationException();
        public override int GetHashCode() => throw new InvalidOperationException();
    }

    private sealed class Sink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event)
        {
        }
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
}
