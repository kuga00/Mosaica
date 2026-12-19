using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

[Collection("P0cD3Serial")]
public sealed class S8cRepeatedLineAnchorTests
{
    private enum CallbackBoundary
    {
        ShapeTemplate = 1,
        CandidateCommit = 2,
        CapacityDiagnostic = 3,
    }

    [Fact]
    public async Task A1_TileAnchorsUseSpacingAndPreserveSourceOrdinals()
    {
        await using var runtime = CreateRuntime(spacing: 100);
        var geometry = HorizontalLine(4096);
        using var prepared = Prepare(runtime, geometry);
        var result = PrepareFrame(runtime, prepared, Viewport(0));

        Assert.True(result.Candidates.Count == 5);
        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, result.Candidates
            .Select(static candidate => candidate.Layout.RepeatOrdinal)
            .ToArray());
        var anchors = result.Candidates
            .OrderBy(static candidate => candidate.Layout.RepeatOrdinal)
            .Select(static candidate => candidate.Candidate.ScreenAnchor.X)
            .ToArray();
        Assert.True(anchors.Length == 5);
        for (var index = 0; index < anchors.Length; index++)
        {
            // Continued offset=1600/2=800 normalized units=50 screen px.
            Assert.Equal(new[] { 50d, 150d, 250d, 350d, 450d }[index], anchors[index], 6);
        }
        Assert.Equal(1, prepared.RequestCount);
        Assert.All(result.Candidates, static candidate => Assert.NotNull(candidate.Layout.SharedShapeTemplate));
        Assert.Single(result.Candidates.Select(static candidate => candidate.Layout.SharedShapeTemplate)
            .Distinct(ReferenceEqualityComparer.Instance));
    }

    [Fact]
    public void A1_Spacing250BoundaryAndReversedSourcePreserveTheAnchorSet()
    {
        var geometry = HorizontalLine(4096);
        var spacing250 = LineRepeatPlanner.Build(BuildPath(HorizontalLine(2000)), 250);
        var spacing250Instance = Assert.Single(spacing250.Instances);
        Assert.Equal(0, spacing250Instance.RepeatOrdinal);
        Assert.Equal(spacing250.Parts[0].TotalLengthLogical / 2.0, spacing250Instance.DistanceLogical, 6);

        var spacing250Exact = LineRepeatPlanner.Build(BuildPath(HorizontalLine(4000)), 250);
        Assert.Equal(new[] { 250d, 0d, 500d }, spacing250Exact.Instances
            .Select(static instance => instance.DistanceLogical)
            .ToArray());

        var path = BuildPath(geometry);
        var spacing128 = LineRepeatPlanner.Build(path, 128);
        Assert.Equal(new[] { 256d, 128d, 384d }, spacing128.Instances
            .Take(3)
            .Select(static instance => instance.DistanceLogical)
            .ToArray());

        var reversed = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(4000, 2048),
                new TileLocalPoint(0, 2048),
            },
        });
        var directionPath = BuildPath(HorizontalLine(4000));
        var directionPlan = LineRepeatPlanner.Build(directionPath, 128);
        var reversedPlan = LineRepeatPlanner.Build(BuildPath(reversed), 128);
        var forwardAnchors = directionPlan.Instances
            .Select(static instance => instance.ScreenAnchor.X)
            .OrderBy(static x => x)
            .ToArray();
        var reversedAnchors = reversedPlan.Instances
            .Select(static instance => instance.ScreenAnchor.X)
            .OrderBy(static x => x)
            .ToArray();
        Assert.Equal(forwardAnchors.Length, reversedAnchors.Length);
        for (var index = 0; index < forwardAnchors.Length; index++)
        {
            Assert.Equal(forwardAnchors[index], reversedAnchors[index], 6);
        }
    }

    [Fact]
    public async Task A1_InvalidSpacingProducesNoPlanNoDemandAndOneBoundedFailure()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            foreach (var (spacing, sequence) in new[]
            {
                (0d, 10L),
                (0.999d, 11L),
                (double.NaN, 12L),
                (double.PositiveInfinity, 13L),
                (double.NegativeInfinity, 14L),
            })
            {
                var ensureCalls = 0;
                await using var runtime = CreateRuntime(
                    spacing: 100,
                    sink: sink,
                    ensureHook: (_, _) =>
                    {
                        ensureCalls++;
                        return GlyphEnsureResult.Accepted;
                    });
                using var prepared = Prepare(runtime, HorizontalLine(4096));
                var planner = new PointLabelCandidatePlanner(
                    runtime,
                    new PointLabelCandidatePlannerTestHooks
                    {
                        LineRepeatSpacingOverride = spacing,
                    });
                var viewport = Viewport(0);
                var frame = HostingFrameId.Create(sequence, 1, 1, viewport);
                using var presentation = collector.BeginPresentation(frame);
                Assert.Empty(planner.PrepareFrame(
                    [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                    viewport,
                    frame).Candidates);
                presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
                Assert.Equal(1, collector.GetSnapshot()
                    .SelectMany(static snapshot => snapshot.Events)
                    .Count(@event => @event.HostingFrame == frame
                        && @event.Reason == LabelDiagnosticReason.EvaluationFailure));
                Assert.Equal(1, prepared.RequestCount);
                Assert.Equal(0, ensureCalls);
            }
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task A2_AllMultipartPartsUseSourceOrderThenTileDistance()
    {
        await using var runtime = CreateRuntime(spacing: 100);
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 3200),
                new TileLocalPoint(2048, 3200),
            },
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 800),
                new TileLocalPoint(4096, 800),
            },
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(1000, 1000),
                new TileLocalPoint(1000, 1000),
            },
        });
        using var prepared = Prepare(runtime, geometry);
        var result = PrepareFrame(runtime, prepared, Viewport(0));
        // Continued starts: x50,150,250 on the256px part, then
        // x50,150,250,350,450 on the512px part. The first part's x250
        // fits the glyph envelope now that collision padding is excluded from fit.
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6, 7 }, result.Candidates
            .Select(static candidate => candidate.Layout.RepeatOrdinal)
            .ToArray());
        var byOrdinal = result.Candidates.ToDictionary(static candidate => candidate.Layout.RepeatOrdinal);
        Assert.Equal(50, byOrdinal[0].Candidate.ScreenAnchor.X, 6);
        Assert.Equal(150, byOrdinal[1].Candidate.ScreenAnchor.X, 6);
        Assert.Equal(250, byOrdinal[2].Candidate.ScreenAnchor.X, 6);
        Assert.Equal(50, byOrdinal[3].Candidate.ScreenAnchor.X, 6);
        Assert.Equal(150, byOrdinal[4].Candidate.ScreenAnchor.X, 6);
        Assert.Equal(250, byOrdinal[5].Candidate.ScreenAnchor.X, 6);
        Assert.Equal(350, byOrdinal[6].Candidate.ScreenAnchor.X, 6);
        Assert.Equal(450, byOrdinal[7].Candidate.ScreenAnchor.X, 6);
        Assert.True(result.Candidates.Count(candidate => candidate.Candidate.ScreenAnchor.Y < 256) > 0);
        Assert.True(result.Candidates.Count(candidate => candidate.Candidate.ScreenAnchor.Y > 256) > 0);
    }

    [Fact]
    public async Task A3_PerLabelAndFrameCapsUseFitSuccessAndRoundRobin()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntime(spacing: 20, sink: sink, distinctText: true);
            var geometry = HorizontalLine(4096);
            using var prepared = PrepareTwoFeatures(runtime, geometry);
            var viewport = Viewport(0);
            var frame = HostingFrameId.Create(1, 1, 1, viewport);
            using var presentation = collector.BeginPresentation(frame);
            var result = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
            {
                LineRepeatOptions = new LineRepeatPlannerOptions(2, 512, 3),
            }).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                viewport,
                Lease(presentation));
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            Assert.Equal(3, result.Candidates.Count);
            Assert.All(result.Candidates, static candidate => Assert.InRange(candidate.Layout.RepeatOrdinal, 0, 1));
            Assert.True(result.Candidates.Select(static candidate => candidate.Layout.LabelIdentity.FeatureStableOrdinal).Distinct().Count() == 2);
            var capacity = collector.GetSnapshot().SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Reason == LabelDiagnosticReason.LineRepeatCapacityExcluded)
                .ToArray();
            Assert.True(capacity.Length == 2);
            Assert.All(capacity, static @event => Assert.Contains("priority=label", @event.Detail, StringComparison.Ordinal));
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task A3_CapacityDiagnosticsDistinguishLabelScanAndFrameBoundaries()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntime(spacing: 20, sink: sink, distinctText: true);
            using var prepared = PrepareTwoFeatures(runtime, HorizontalLine(4096));
            var viewport = Viewport(0);

            var labelFrame = HostingFrameId.Create(3, 1, 1, viewport);
            using (var presentation = collector.BeginPresentation(labelFrame))
            {
                var result = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
                {
                    LineRepeatOptions = new LineRepeatPlannerOptions(2, 512, 10),
                }).PrepareFrame(
                    [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                    viewport,
                    Lease(presentation));
                Assert.Equal(4, result.Candidates.Count);
                presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            }

            var scanFrame = HostingFrameId.Create(4, 1, 1, viewport);
            using (var presentation = collector.BeginPresentation(scanFrame))
            {
                var result = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
                {
                    LineRepeatOptions = new LineRepeatPlannerOptions(64, 2, 10),
                }).PrepareFrame(
                    [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                    viewport,
                    Lease(presentation));
                Assert.Equal(4, result.Candidates.Count);
                presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            }

            var frameFrame = HostingFrameId.Create(5, 1, 1, viewport);
            using (var presentation = collector.BeginPresentation(frameFrame))
            {
                var result = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
                {
                    LineRepeatOptions = new LineRepeatPlannerOptions(64, 512, 3),
                }).PrepareFrame(
                    [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                    viewport,
                    Lease(presentation));
                Assert.Equal(3, result.Candidates.Count);
                presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            }

            var capacity = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Reason == LabelDiagnosticReason.LineRepeatCapacityExcluded)
                .ToArray();
            Assert.Equal(6, capacity.Length);
            Assert.Equal(2, capacity.Count(@event => @event.HostingFrame == labelFrame
                && @event.Detail?.Contains("priority=label", StringComparison.Ordinal) == true));
            Assert.Equal(2, capacity.Count(@event => @event.HostingFrame == scanFrame
                && @event.Detail?.Contains("priority=scan", StringComparison.Ordinal) == true));
            Assert.Equal(2, capacity.Count(@event => @event.HostingFrame == frameFrame
                && @event.Detail?.Contains("priority=frame", StringComparison.Ordinal) == true));
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task A3_FrameCapUsesStableTileOrderRatherThanVisibleArrivalOrder()
    {
        await using var runtime = CreateRuntime(spacing: 100);
        using var lowerTile = PrepareAt(runtime, new TileId(1, 0, 0));
        using var higherTile = PrepareAt(runtime, new TileId(1, 1, 0));
        var viewport = Viewport(0);
        var result = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            LineRepeatOptions = new LineRepeatPlannerOptions(64, 512, 1),
        }).PrepareFrame(
            [
                new VisiblePreparedSymbolTile(higherTile, new TilePlacement(higherTile.Tile, 0)),
                new VisiblePreparedSymbolTile(lowerTile, new TilePlacement(lowerTile.Tile, 0)),
            ],
            viewport);
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(lowerTile.Tile, candidate.Layout.LabelIdentity.Tile);
    }

    [Fact]
    public async Task A3_FitFailuresDoNotConsumeFrameSlotsForLaterLabels()
    {
        await using var runtime = CreateRuntime(spacing: 5);
        using var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[]
                {
                    new DecodedFeature(null, HorizontalLine(20), new Dictionary<string, MvtValue>()),
                    new DecodedFeature(null, HorizontalLine(4096), new Dictionary<string, MvtValue>()),
                }),
            }),
            new TileContentRevision(1));
        var result = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            LineRepeatOptions = new LineRepeatPlannerOptions(64, 512, 1),
        }).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0));
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(1, candidate.Layout.LabelIdentity.FeatureStableOrdinal);
    }

    [Fact]
    public async Task A3_ExactLabelAndScanBoundariesReportOnlyTheExcludedSuffix()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntime(
                spacing: 20,
                extraLayout: "\"text-anchor\":\"left\",\"text-padding\":0",
                sink: sink);

            await RunCase(
                generation: 10,
                // z1: continued offset0; x20..620 (31), x20..660 (33).
                // Left-anchored width8 fits the640/672px paths exactly.
                geometry: MultipartLine((2560, 1200), (2688, 2800)),
                viewport: Viewport(1),
                spacing: 20,
                options: new LineRepeatPlannerOptions(1024, 512, 4096),
                expectedCandidates: 64,
                expectedPriority: null,
                expectContiguousOrdinals: true);

            await RunCase(
                generation: 11,
                // Noncontinued start512. At z1 spacing8 widens to10px;
                // offset104 %10=4. Anchors4..634 fit the648px path,
                // while644 passes anchor fit but fails the left-aligned8px
                // envelope: exactly64 successes and excluded raw ordinal64.
                geometry: new MvtLineGeometry([[new TileLocalPoint(512,2048), new TileLocalPoint(3104,2048)]]),
                viewport: Viewport(1),
                spacing: 8,
                options: new LineRepeatPlannerOptions(64, 512, 4096),
                expectedCandidates: 64,
                expectedPriority: null,
                expectContiguousOrdinals: false,
                forbiddenOrdinal: 64);

            await RunCase(
                generation: 12,
                geometry: HorizontalLine(2600),
                viewport: Viewport(2),
                spacing: 10,
                options: new LineRepeatPlannerOptions(64, 512, 4096),
                expectedCandidates: 64,
                expectedPriority: "label",
                expectContiguousOrdinals: true);

            await RunCase(
                generation: 13,
                // z4: noncontinued offset=(4+48)*1*16 %20=12;
                // 256 anchors12..5112 fit each5120px path, exactly512 scans.
                geometry: new MvtLineGeometry([
                    [new TileLocalPoint(100,1200), new TileLocalPoint(2660,1200)],
                    [new TileLocalPoint(100,2800), new TileLocalPoint(2660,2800)]]),
                viewport: Viewport(4),
                spacing: 20,
                options: new LineRepeatPlannerOptions(1024, 512, 4096),
                expectedCandidates: 512,
                expectedPriority: null,
                expectContiguousOrdinals: true);

            await RunCase(
                generation: 14,
                // Same512 accepted anchors, plus a third usable part: its
                // remaining raw work is excluded by the shared512 scan cap.
                geometry: new MvtLineGeometry([
                    [new TileLocalPoint(100,900), new TileLocalPoint(2660,900)],
                    [new TileLocalPoint(100,3000), new TileLocalPoint(2660,3000)],
                    [new TileLocalPoint(100,2048), new TileLocalPoint(300,2048)]]),
                viewport: Viewport(4),
                spacing: 20,
                options: new LineRepeatPlannerOptions(1024, 512, 4096),
                expectedCandidates: 512,
                expectedPriority: "scan",
                expectContiguousOrdinals: true);

            async Task RunCase(
                long generation,
                MvtLineGeometry geometry,
                ViewportSnapshot viewport,
                double spacing,
                LineRepeatPlannerOptions options,
                int expectedCandidates,
                string? expectedPriority,
                bool expectContiguousOrdinals,
                int? forbiddenOrdinal = null)
            {
                await using var caseRuntime = CreateRuntime(spacing,
                    extraLayout: "\"text-anchor\":\"left\",\"text-padding\":0", sink: sink);
                using var prepared = PrepareGeometry(caseRuntime, new TileId(0, 0, 0), geometry);
                var frame = HostingFrameId.Create(generation, 1, 1, viewport);
                using var presentation = collector.BeginPresentation(frame);
                var result = new PointLabelCandidatePlanner(caseRuntime, new PointLabelCandidatePlannerTestHooks
                {
                    LineRepeatOptions = options,
                    LineRepeatSpacingOverride = spacing,
                }).PrepareFrame(
                    [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                    viewport,
                    Lease(presentation));
                presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

                Assert.Equal(expectedCandidates, result.Candidates.Count);
                Assert.Equal(expectedCandidates, result.Candidates
                    .Select(static candidate => candidate.Layout.RepeatOrdinal)
                    .Distinct()
                    .Count());
                if (expectContiguousOrdinals)
                {
                    Assert.Equal(
                        Enumerable.Range(0, expectedCandidates),
                        result.Candidates.Select(static candidate => candidate.Layout.RepeatOrdinal));
                }

                if (forbiddenOrdinal is { } excluded)
                {
                    Assert.DoesNotContain(result.Candidates,
                        candidate => candidate.Layout.RepeatOrdinal == excluded);
                }

                var capacity = collector.GetSnapshot()
                    .SelectMany(static snapshot => snapshot.Events)
                    .Where(@event => @event.HostingFrame == frame
                        && @event.Reason == LabelDiagnosticReason.LineRepeatCapacityExcluded)
                    .ToArray();
                if (expectedPriority is null)
                {
                    Assert.Empty(capacity);
                }
                else
                {
                    var capacityEvent = Assert.Single(capacity);
                    Assert.Contains($"priority={expectedPriority}", capacityEvent.Detail, StringComparison.Ordinal);
                    Assert.Contains("scanned=", capacityEvent.Detail, StringComparison.Ordinal);
                }
            }
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task A3_RoundRobinTracksPartialLaterBatchesForFrameOverflow()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntime(spacing: 20, sink: sink, distinctText: true);
            using var prepared = PrepareTwoFeatures(runtime, HorizontalLine(4096));
            var viewport = Viewport(0);
            var frame = HostingFrameId.Create(15, 1, 1, viewport);
            using var presentation = collector.BeginPresentation(frame);
            var result = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
            {
                LineRepeatOptions = new LineRepeatPlannerOptions(2, 512, 3),
            }).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                viewport,
                Lease(presentation));
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            Assert.Equal(3, result.Candidates.Count);
            var byFeature = result.Candidates.GroupBy(static candidate => candidate.Layout.LabelIdentity.FeatureStableOrdinal)
                .ToDictionary(static group => group.Key, static group => group.Count());
            Assert.Equal(2, byFeature[0]);
            Assert.Equal(1, byFeature[1]);
            var frameEvents = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(@event => @event.HostingFrame == frame
                    && @event.Reason == LabelDiagnosticReason.LineRepeatCapacityExcluded)
                .ToArray();
            Assert.Equal(2, frameEvents.Length);
            Assert.All(frameEvents, static @event => Assert.Contains("priority=label", @event.Detail, StringComparison.Ordinal));
            Assert.Contains(frameEvents, static @event => @event.Detail?.Contains("frame=overflow", StringComparison.Ordinal) == true);
            Assert.Contains(frameEvents, static @event => @event.Detail?.Contains("frame=ok", StringComparison.Ordinal) == true);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            GC.KeepAlive(sink);
            collector.Retire();
        }
    }

    [Fact]
    public async Task A3_CapacityMarkerSurvivesMoreThan512LabelsWithoutDuplicateAndDisposedRaceIsNotCapacity()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntime(spacing: 20, sink: sink, distinctText: true);
            using var many = PrepareManyFeatures(runtime, 513, HorizontalLine(4096));
            var viewport = Viewport(0);
            var frame = HostingFrameId.Create(16, 1, 1, viewport);
            using var presentation = collector.BeginPresentation(frame);
            var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
            {
                LineRepeatOptions = new LineRepeatPlannerOptions(1, 512, 4096),
            });
            var visible = new[] { new VisiblePreparedSymbolTile(many, new TilePlacement(many.Tile, 0)) };
            planner.PrepareFrame(visible, viewport, Lease(presentation));
            planner.PrepareFrame(visible, viewport, Lease(presentation));
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            var capacity = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(@event => @event.HostingFrame == frame
                    && @event.Reason == LabelDiagnosticReason.LineRepeatCapacityExcluded)
                .ToArray();
            Assert.Equal(513, capacity.Length);
            Assert.Equal(1, capacity.Count(@event => @event.Label?.Prepared.Tile == many.Tile
                && @event.Label?.Prepared.FeatureStableOrdinal == 0));

            using var disposed = Prepare(runtime, HorizontalLine(4096));
            var disposedFrame = HostingFrameId.Create(17, 1, 1, viewport);
            using var disposedPresentation = collector.BeginPresentation(disposedFrame);
            var disposedPlanner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
            {
                LineRepeatOptions = new LineRepeatPlannerOptions(1, 512, 4096),
                BeforeLineRepeatCommit = disposed.Dispose,
            });
            var disposedResult = disposedPlanner.PrepareFrame(
                [new VisiblePreparedSymbolTile(disposed, new TilePlacement(disposed.Tile, 0))],
                viewport,
                Lease(disposedPresentation));
            disposedPresentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            Assert.Empty(disposedResult.Candidates);
            Assert.DoesNotContain(
                collector.GetSnapshot().SelectMany(static snapshot => snapshot.Events),
                @event => @event.HostingFrame == disposedFrame
                    && @event.Reason == LabelDiagnosticReason.LineRepeatCapacityExcluded);
            Assert.Equal(0, disposed.CapabilityLedgerCount);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_PerLiveLabelMarkersDeduplicateAThenBThenAAndConcurrentFrames()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntime(spacing: 20, sink: sink);
            using var prepared = Prepare(runtime, HorizontalLine(4096));
            var viewport = Viewport(0);
            var visible = new[]
            {
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
            };
            var options = new LineRepeatPlannerOptions(1, 512, 4096);
            var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
            {
                LineRepeatOptions = options,
            });

            var frameA = HostingFrameId.Create(18, 1, 1, viewport);
            var frameB = HostingFrameId.Create(19, 1, 1, viewport);
            using var presentationA = collector.BeginPresentation(frameA);
            using var presentationB = collector.BeginPresentation(frameB);
            planner.PrepareFrame(visible, viewport, Lease(presentationA));
            planner.PrepareFrame(visible, viewport, Lease(presentationB));
            planner.PrepareFrame(visible, viewport, Lease(presentationA));
            presentationA.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            presentationB.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            var capacity = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Reason == LabelDiagnosticReason.LineRepeatCapacityExcluded)
                .ToArray();
            Assert.Equal(2, capacity.Length);
            Assert.Equal(1, capacity.Count(@event => @event.HostingFrame == frameA));
            Assert.Equal(1, capacity.Count(@event => @event.HostingFrame == frameB));

            AssertMarkerLifecycle(
                planner,
                visible,
                LabelDiagnosticReason.LineRepeatCapacityExcluded,
                viewport,
                26);

            using var shortPrepared = Prepare(runtime, HorizontalLine(1));
            var shortVisible = new[]
            {
                new VisiblePreparedSymbolTile(shortPrepared, new TilePlacement(shortPrepared.Tile, 0)),
            };
            var failurePlanner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
            {
                LineRepeatOptions = options,
            });
            var failureA = HostingFrameId.Create(20, 1, 1, viewport);
            var failureB = HostingFrameId.Create(21, 1, 1, viewport);
            using var failurePresentationA = collector.BeginPresentation(failureA);
            using var failurePresentationB = collector.BeginPresentation(failureB);
            failurePlanner.PrepareFrame(shortVisible, viewport, Lease(failurePresentationA));
            failurePlanner.PrepareFrame(shortVisible, viewport, Lease(failurePresentationB));
            failurePlanner.PrepareFrame(shortVisible, viewport, Lease(failurePresentationA));
            failurePresentationA.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            failurePresentationB.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            var shortFailures = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Reason == LabelDiagnosticReason.LinePathTooShort)
                .ToArray();
            Assert.Equal(2, shortFailures.Length);
            Assert.Equal(1, shortFailures.Count(@event => @event.HostingFrame == failureA));
            Assert.Equal(1, shortFailures.Count(@event => @event.HostingFrame == failureB));

            AssertMarkerLifecycle(
                failurePlanner,
                shortVisible,
                LabelDiagnosticReason.LinePathTooShort,
                viewport,
                46);

            var evaluationPlanner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
            {
                LineRepeatOptions = options,
                LineRepeatSpacingOverride = 0,
            });
            var evaluationA = HostingFrameId.Create(22, 1, 1, viewport);
            var evaluationB = HostingFrameId.Create(23, 1, 1, viewport);
            using var evaluationPresentationA = collector.BeginPresentation(evaluationA);
            using var evaluationPresentationB = collector.BeginPresentation(evaluationB);
            evaluationPlanner.PrepareFrame(visible, viewport, Lease(evaluationPresentationA));
            evaluationPlanner.PrepareFrame(visible, viewport, Lease(evaluationPresentationB));
            evaluationPlanner.PrepareFrame(visible, viewport, Lease(evaluationPresentationA));
            evaluationPresentationA.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            evaluationPresentationB.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            var evaluations = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Reason == LabelDiagnosticReason.EvaluationFailure)
                .ToArray();
            Assert.Equal(2, evaluations.Length);
            Assert.Equal(1, evaluations.Count(@event => @event.HostingFrame == evaluationA));
            Assert.Equal(1, evaluations.Count(@event => @event.HostingFrame == evaluationB));

            AssertMarkerLifecycle(
                evaluationPlanner,
                visible,
                LabelDiagnosticReason.EvaluationFailure,
                viewport,
                66);

            var concurrentC = HostingFrameId.Create(24, 1, 1, viewport);
            var concurrentD = HostingFrameId.Create(25, 1, 1, viewport);
            using var concurrentPresentationC = collector.BeginPresentation(concurrentC);
            using var concurrentPresentationD = collector.BeginPresentation(concurrentD);
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var concurrentTasks = new[]
            {
                Task.Run(() => RunConcurrentFrame(planner, visible, viewport, Lease(concurrentPresentationC), start)),
                Task.Run(() => RunConcurrentFrame(planner, visible, viewport, Lease(concurrentPresentationD), start)),
                Task.Run(() => RunConcurrentFrame(planner, visible, viewport, Lease(concurrentPresentationC), start)),
            };
            start.SetResult(true);
            await Task.WhenAll(concurrentTasks).WaitAsync(TimeSpan.FromSeconds(5));
            concurrentPresentationC.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            concurrentPresentationD.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            var concurrentCapacity = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(@event => @event.Reason == LabelDiagnosticReason.LineRepeatCapacityExcluded
                    && (@event.HostingFrame == concurrentC || @event.HostingFrame == concurrentD))
                .ToArray();
            Assert.Equal(2, concurrentCapacity.Length);
            Assert.Equal(1, concurrentCapacity.Count(@event => @event.HostingFrame == concurrentC));
            Assert.Equal(1, concurrentCapacity.Count(@event => @event.HostingFrame == concurrentD));

            prepared.Dispose();
            shortPrepared.Dispose();
            Assert.Equal(0, prepared.CapabilityLedgerCount);
            Assert.Equal(0, shortPrepared.CapabilityLedgerCount);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }

        static async Task RunConcurrentFrame(
            PointLabelCandidatePlanner planner,
            IReadOnlyList<VisiblePreparedSymbolTile> visible,
            ViewportSnapshot viewport,
            LabelPathPresentationLease presentationLease,
            TaskCompletionSource<bool> start)
        {
            await start.Task.WaitAsync(TimeSpan.FromSeconds(5));
            planner.PrepareFrame(visible, viewport, presentationLease);
        }

        void AssertMarkerLifecycle(
            PointLabelCandidatePlanner markerPlanner,
            IReadOnlyList<VisiblePreparedSymbolTile> markerVisible,
            LabelDiagnosticReason reason,
            ViewportSnapshot markerViewport,
            long generationStart)
        {
            var markerFrames = Enumerable.Range(0, 17)
                .Select(index => HostingFrameId.Create(generationStart + index, 1, 1, markerViewport))
                .ToArray();
            var markerScopes = markerFrames
                .Select(collector.BeginPresentation)
                .ToArray();
            try
            {
                markerPlanner.PrepareFrame(markerVisible, markerViewport, Lease(markerScopes[0]));
                for (var index = 1; index < markerFrames.Length; index++)
                {
                    if (!markerScopes[index].IsNoOp)
                    {
                        markerPlanner.PrepareFrame(markerVisible, markerViewport, Lease(markerScopes[index]));
                    }
                }

                // Revisit the oldest live frame after more than sixteen
                // interleaved presentations.  A fixed FIFO marker would have
                // evicted it; the lease marker remains tied to this scope.
                markerPlanner.PrepareFrame(markerVisible, markerViewport, Lease(markerScopes[0]));

                // Retire only the oldest active scope before starting the new
                // lifecycle.  The collector retains a bounded number of
                // completed snapshots, so keeping the other seven active
                // leaves both lifecycle events observable without weakening
                // the seventeen-frame interleave coverage.
                markerScopes[0].Dispose();

                var firstLifecycle = collector.GetSnapshot()
                    .SelectMany(static snapshot => snapshot.Events)
                    .Count(@event => @event.HostingFrame == markerFrames[0] && @event.Reason == reason);
                Assert.Equal(1, firstLifecycle);

                // Completing the presentation retires the lease. Reusing the
                // same HostingFrameId in a new presentation is a new lifetime
                // and must be observable exactly once again.
                using var reusedScope = collector.BeginPresentation(markerFrames[0]);
                markerPlanner.PrepareFrame(markerVisible, markerViewport, Lease(reusedScope));
                reusedScope.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

                var reused = collector.GetSnapshot()
                    .SelectMany(static snapshot => snapshot.Events)
                    .Count(@event => @event.HostingFrame == markerFrames[0] && @event.Reason == reason);
                Assert.Equal(2, reused);
            }
            finally
            {
                foreach (var scope in markerScopes)
                {
                    scope.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
                }
            }

        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A11_ExactPresentationLeaseCannotRebindAfterSameFrameReplacement()
    {
        foreach (var reason in new[]
        {
            LabelDiagnosticReason.LineRepeatCapacityExcluded,
            LabelDiagnosticReason.LinePathTooShort,
            LabelDiagnosticReason.EvaluationFailure,
        })
        {
            await RunSameFrameReplacementCase(reason);
        }

        static async Task RunSameFrameReplacementCase(LabelDiagnosticReason reason)
        {
            var collector = new LabelPathDiagnosticCollector();
            var sink = new Sink();
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
            try
            {
                await using var runtime = CreateRuntime(spacing: 20, sink: sink);
                using var prepared = Prepare(
                    runtime,
                    reason == LabelDiagnosticReason.LinePathTooShort
                        ? HorizontalLine(1)
                        : HorizontalLine(4096));
                var viewport = Viewport(0);
                var frame = HostingFrameId.Create(90 + (int)reason, 1, 1, viewport);
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var callbackCalls = 0;
                Action barrier = () =>
                {
                    if (Interlocked.Increment(ref callbackCalls) != 1) return;
                    entered.TrySetResult(true);
                    release.Task.GetAwaiter().GetResult();
                };
                var hooks = new PointLabelCandidatePlannerTestHooks
                {
                    LineRepeatOptions = new LineRepeatPlannerOptions(1, 512, 4096),
                    LineRepeatSpacingOverride = reason == LabelDiagnosticReason.EvaluationFailure ? 0 : null,
                    BeforeLineRepeatCapacityDiagnostic = reason == LabelDiagnosticReason.LineRepeatCapacityExcluded
                        ? barrier
                        : null,
                    BeforeLineRepeatFailureDiagnostic = reason is LabelDiagnosticReason.LinePathTooShort
                        or LabelDiagnosticReason.EvaluationFailure
                        ? barrier
                        : null,
                };
                var planner = new PointLabelCandidatePlanner(runtime, hooks);
                var visible = new[]
                {
                    new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
                };
                var oldPresentation = collector.BeginPresentation(frame);
                var oldLease = Lease(oldPresentation);
                LabelPathPresentationScope? replacement = null;
                try
                {
                    var oldTask = Task.Run(() => planner.PrepareFrame(visible, viewport, oldLease));
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                    oldPresentation.Dispose();
                    replacement = collector.BeginPresentation(frame);
                    Assert.False(replacement.IsNoOp);
                    release.TrySetResult(true);
                    await oldTask.WaitAsync(TimeSpan.FromSeconds(5));

                    planner.PrepareFrame(visible, viewport, Lease(replacement));
                    replacement.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
                    replacement = null;

                    var events = collector.GetSnapshot()
                        .SelectMany(static snapshot => snapshot.Events)
                        .Where(@event => @event.HostingFrame == frame && @event.Reason == reason)
                        .ToArray();
                    Assert.Single(events);
                    Assert.Equal(2, callbackCalls);
                }
                finally
                {
                    release.TrySetResult(true);
                    oldPresentation.Dispose();
                    replacement?.Dispose();
                }
            }
            finally
            {
                Assert.True(LabelPathDiagnosticRegistry.Detach(token));
                collector.Retire();
            }
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_SameHostingFramePresentationsHaveIndependentExactLeases()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        var scopes = new List<LabelPathPresentationScope>();
        try
        {
            var viewport = Viewport(0);
            var frame = HostingFrameId.Create(120, 1, 1, viewport);
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var scopesGate = new object();
            var beginTasks = Enumerable.Range(0, 2)
                .Select(_ => Task.Run(() =>
                {
                    start.Task.GetAwaiter().GetResult();
                    var scope = collector.BeginPresentation(frame);
                    lock (scopesGate) scopes.Add(scope);
                }))
                .ToArray();
            start.SetResult(true);
            await Task.WhenAll(beginTasks).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, scopes.Count);
            Assert.All(scopes, static scope => Assert.False(scope.IsNoOp));
            var leaseA = Lease(scopes[0]);
            var leaseB = Lease(scopes[1]);
            Assert.NotSame(leaseA, leaseB);
            Assert.Equal(frame, leaseA.Identity);
            Assert.Equal(frame, leaseB.Identity);
            Assert.Equal(2, collector.ActiveScopeCount);
            Assert.Equal(0, collector.DroppedPresentationScopeCount);

            collector.RecordFrame(
                leaseA,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.CandidateBuilt,
                detail: "lease-A");
            collector.RecordFrame(
                leaseB,
                LabelDiagnosticOutcome.Rejected,
                LabelDiagnosticReason.CollisionBlocked,
                detail: "lease-B-before-A-terminal");
            scopes[0].CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            Assert.False(leaseA.IsActive);
            Assert.True(leaseB.IsActive);
            Assert.Equal(1, collector.ActiveScopeCount);

            collector.RecordFrame(
                leaseB,
                LabelDiagnosticOutcome.Completed,
                LabelDiagnosticReason.CompleteVariant,
                detail: "lease-B-after-A-terminal");
            scopes[1].CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            Assert.False(leaseB.IsActive);
            Assert.Equal(0, collector.ActiveScopeCount);

            var bundles = collector.GetExport().PresentationFrameBundles
                .Where(bundle => bundle.HostingFrame == frame)
                .ToArray();
            Assert.Equal(2, bundles.Length);
            var bundleA = Assert.Single(
                bundles,
                bundle => bundle.PresentationSnapshot.Events.Any(@event => @event.Detail == "lease-A"));
            Assert.DoesNotContain(
                bundleA.PresentationSnapshot.Events,
                @event => @event.Detail?.StartsWith("lease-B", StringComparison.Ordinal) == true);
            var bundleB = Assert.Single(
                bundles,
                bundle => bundle.PresentationSnapshot.Events.Any(@event => @event.Detail == "lease-B-before-A-terminal"));
            Assert.Contains(
                bundleB.PresentationSnapshot.Events,
                @event => @event.Detail == "lease-B-after-A-terminal");

            using var reused = collector.BeginPresentation(frame);
            Assert.False(reused.IsNoOp);
            Assert.NotSame(leaseA, Lease(reused));
            Assert.NotSame(leaseB, Lease(reused));
            reused.Dispose();
            Assert.Equal(0, collector.ActiveScopeCount);
        }
        finally
        {
            foreach (var scope in scopes)
            {
                scope.Dispose();
            }

            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_SameIdPlannerDiagnosticsDoNotCrossSiblingTerminalOrThrowingCallback()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntime(spacing: 20, sink: sink);
            using var prepared = Prepare(runtime, HorizontalLine(4096));
            var viewport = Viewport(0);
            var frame = HostingFrameId.Create(121, 1, 1, viewport);
            using var presentationA = collector.BeginPresentation(frame);
            using var presentationB = collector.BeginPresentation(frame);
            var leaseA = Lease(presentationA);
            var leaseB = Lease(presentationB);
            var visible = new[]
            {
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
            };
            var callbackEntered = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCallback = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var callbackCalls = 0;
            Action callback = () =>
            {
                var call = Interlocked.Increment(ref callbackCalls);
                if (call != 1)
                {
                    throw new InvalidOperationException("diagnostic callback failure");
                }

                callbackEntered.TrySetResult(true);
                releaseCallback.Task.GetAwaiter().GetResult();
                throw new InvalidOperationException("diagnostic callback failure");
            };
            var planner = new PointLabelCandidatePlanner(
                runtime,
                new PointLabelCandidatePlannerTestHooks
                {
                    LineRepeatOptions = new LineRepeatPlannerOptions(1, 512, 4096),
                    BeforeLineRepeatCapacityDiagnostic = callback,
                });
            var prepareTask = Task.Run(() => planner.PrepareFrame(visible, viewport, leaseA));

            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var resultB = planner.PrepareFrame(visible, viewport, leaseB);
            Assert.NotEmpty(resultB.Candidates);
            presentationA.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            Assert.False(leaseA.IsActive);
            Assert.True(leaseB.IsActive);

            releaseCallback.TrySetResult(true);
            var result = await prepareTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(result);
            Assert.Equal(2, callbackCalls);
            presentationB.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            Assert.Equal(0, collector.ActiveScopeCount);

            var bundles = collector.GetExport().PresentationFrameBundles
                .Where(bundle => bundle.HostingFrame == frame)
                .ToArray();
            Assert.Equal(2, bundles.Length);
            Assert.Contains(
                bundles,
                bundle => bundle.PresentationSnapshot.Events.All(@event =>
                    @event.Reason != LabelDiagnosticReason.LineRepeatCapacityExcluded));
            Assert.Contains(
                bundles,
                bundle => bundle.PresentationSnapshot.Events.Count(@event =>
                    @event.Reason == LabelDiagnosticReason.LineRepeatCapacityExcluded) == 1);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task A13_NoOpPresentationCarriesNullLeaseWithoutFrameIdentityFallback()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        var activeScopes = new List<LabelPathPresentationScope>();
        int activeScopeCountAfterDisposal;
        try
        {
            var viewport = Viewport(0);
            for (var index = 0; index < LabelPathDiagnosticCollector.MaxActivePresentationScopes; index++)
            {
                var active = collector.BeginPresentation(HostingFrameId.Create(130 + index, 1, 1, viewport));
                Assert.False(active.IsNoOp);
                Assert.NotNull(active.Lease);
                activeScopes.Add(active);
            }

            var noOpFrame = HostingFrameId.Create(199, 1, 1, viewport);
            using var noOp = collector.BeginPresentation(noOpFrame);
            Assert.True(noOp.IsNoOp);
            Assert.Null(noOp.Lease);
            Assert.Equal(LabelPathDiagnosticCollector.MaxActivePresentationScopes, collector.ActiveScopeCount);
            Assert.Equal(1, collector.DroppedPresentationScopeCount);

            await using var runtime = CreateRuntime(spacing: 20, sink: sink);
            using var prepared = Prepare(runtime, HorizontalLine(4096));
            var planner = new PointLabelCandidatePlanner(
                runtime,
                new PointLabelCandidatePlannerTestHooks
                {
                    LineRepeatOptions = new LineRepeatPlannerOptions(1, 512, 4096),
                });
            LabelPathPresentationLease? noOpLease = noOp.Lease;
            var result = planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                viewport,
                noOpLease);

            Assert.NotEmpty(result.Candidates);
            Assert.DoesNotContain(
                collector.GetSnapshot().SelectMany(static snapshot => snapshot.Events),
                @event => @event.HostingFrame == noOpFrame);
            Assert.Equal(LabelPathDiagnosticCollector.MaxActivePresentationScopes, collector.ActiveScopeCount);
        }
        finally
        {
            foreach (var active in activeScopes)
            {
                active.Dispose();
            }

            activeScopeCountAfterDisposal = collector.ActiveScopeCount;
            LabelPathDiagnosticRegistry.Detach(token);
            GC.KeepAlive(sink); // The registry keeps only a weak reference to this fixture.
            collector.Retire();
        }
        Assert.Equal(0, activeScopeCountAfterDisposal);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A11_RepeatCallbacksReenterAndThrowWithoutDeadlockOrLeakingOwners()
    {
        foreach (var callbackException in new Exception[]
        {
            new InvalidOperationException("repeat callback"),
            new OperationCanceledException("repeat callback cancellation"),
        })
        {
            await RunCallbackCase(callbackException, CallbackBoundary.ShapeTemplate);
            await RunCallbackCase(callbackException, CallbackBoundary.CandidateCommit);
            await RunCallbackCase(callbackException, CallbackBoundary.CapacityDiagnostic);
        }

        await RunPathObserverCase(new InvalidOperationException("path callback"));
        await RunPathObserverCase(new OperationCanceledException("path callback cancellation"));

        static async Task RunCallbackCase(Exception callbackException, CallbackBoundary boundary)
        {
            var collector = new LabelPathDiagnosticCollector();
            var sink = new Sink();
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
            try
            {
                await using var runtime = CreateRuntime(spacing: 20, sink: sink);
                using var prepared = Prepare(runtime, HorizontalLine(4096));
                var viewport = Viewport(0);
                var frame = HostingFrameId.Create(30 + (int)boundary, 1, 1, viewport);
                using var presentation = collector.BeginPresentation(frame);
                var presentationLease = Lease(presentation);
                var visible = new[]
                {
                    new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
                };
                PointLabelCandidatePlanner? planner = null;
                var callbackCount = 0;
                var reentryCount = 0;
                var entered = 0;
                Task? callbackReentryTask = null;
                var callbackReentryCompleted = 0;
                Action callback = () =>
                {
                    Interlocked.Increment(ref callbackCount);
                    if (Interlocked.Exchange(ref entered, 1) == 0)
                    {
                        Interlocked.Increment(ref reentryCount);
                        if (boundary == CallbackBoundary.CapacityDiagnostic)
                        {
                            callbackReentryTask = Task.Run(() => planner!.PrepareFrame(visible, viewport, presentationLease));
                            if (SpinWait.SpinUntil(
                                    () => callbackReentryTask.IsCompleted,
                                    TimeSpan.FromSeconds(2)))
                            {
                                Interlocked.Exchange(ref callbackReentryCompleted, 1);
                            }
                        }
                        else
                        {
                            planner!.PrepareFrame(visible, viewport);
                            Interlocked.Exchange(ref callbackReentryCompleted, 1);
                        }
                    }

                    throw callbackException;
                };
                var hooks = new PointLabelCandidatePlannerTestHooks
                {
                    LineRepeatOptions = new LineRepeatPlannerOptions(1, 512, 4096),
                    BeforeLineRepeatShapeTemplate = boundary == CallbackBoundary.ShapeTemplate ? callback : null,
                    BeforeLineRepeatCandidateCommit = boundary == CallbackBoundary.CandidateCommit ? callback : null,
                    BeforeLineRepeatCapacityDiagnostic = boundary == CallbackBoundary.CapacityDiagnostic ? callback : null,
                };
                planner = new PointLabelCandidatePlanner(runtime, hooks);
                var task = Task.Run(() => planner.PrepareFrame(visible, viewport, presentationLease));
                var result = await task.WaitAsync(TimeSpan.FromSeconds(5));
                if (callbackReentryTask is not null)
                {
                    await callbackReentryTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
                presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

                Assert.True(callbackCount >= 1);
                Assert.Equal(1, reentryCount);
                Assert.Equal(1, Volatile.Read(ref callbackReentryCompleted));
                Assert.NotEmpty(result.Candidates);
                var capacityEvents = collector.GetSnapshot()
                    .SelectMany(static snapshot => snapshot.Events)
                    .Where(@event => @event.HostingFrame == frame
                        && @event.Reason == LabelDiagnosticReason.LineRepeatCapacityExcluded)
                    .ToArray();
                Assert.Single(capacityEvents);
                prepared.Dispose();
                Assert.Equal(0, prepared.CapabilityLedgerCount);
            }
            finally
            {
                Assert.True(LabelPathDiagnosticRegistry.Detach(token));
                collector.Retire();
            }
        }

        static async Task RunPathObserverCase(Exception callbackException)
        {
            var previousObserver = LineLabelPathBuilder.BuildObserverForTesting;
            var callbackCount = 0;
            try
            {
                await using var runtime = CreateRuntime(spacing: 20);
                using var prepared = Prepare(runtime, HorizontalLine(4096));
                var viewport = Viewport(0);
                LineLabelPathBuilder.BuildObserverForTesting = () =>
                {
                    Interlocked.Increment(ref callbackCount);
                    runtime!.RequestExternalRetirement();
                    throw callbackException;
                };
                var visible = new[]
                {
                    new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
                };
                var planner = new PointLabelCandidatePlanner(runtime);
                var task = Task.Run(() => RecordPathFailure(planner, visible, viewport));
                await task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, callbackCount);
                Assert.Equal(0, prepared.CapabilityLedgerCount);
            }
            finally
            {
                LineLabelPathBuilder.BuildObserverForTesting = previousObserver;
            }

            static void RecordPathFailure(
                PointLabelCandidatePlanner planner,
                IReadOnlyList<VisiblePreparedSymbolTile> visible,
                ViewportSnapshot viewport)
            {
                try
                {
                    planner.PrepareFrame(visible, viewport);
                }
                catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException)
                {
                }
            }
        }

    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A11_RepeatDisposeRaceAtShapeCandidateAndDiagnosticBoundariesIsBounded()
    {
        foreach (var boundary in Enum.GetValues<CallbackBoundary>())
        {
            var collector = new LabelPathDiagnosticCollector();
            var sink = new Sink();
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
            try
            {
                await using var runtime = CreateRuntime(spacing: 20, sink: sink);
                using var prepared = Prepare(runtime, HorizontalLine(4096));
                var viewport = Viewport(0);
                var frame = HostingFrameId.Create(40 + (int)boundary, 1, 1, viewport);
                using var presentation = collector.BeginPresentation(frame);
                var visible = new[]
                {
                    new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
                };
                PointLabelCandidatePlanner? planner = null;
                var callbackCount = 0;
                Action callback = () =>
                {
                    Interlocked.Increment(ref callbackCount);
                    prepared.Dispose();
                };
                var hooks = new PointLabelCandidatePlannerTestHooks
                {
                    LineRepeatOptions = new LineRepeatPlannerOptions(1, 512, 4096),
                    BeforeLineRepeatShapeTemplate = boundary == CallbackBoundary.ShapeTemplate ? callback : null,
                    BeforeLineRepeatCandidateCommit = boundary == CallbackBoundary.CandidateCommit ? callback : null,
                    BeforeLineRepeatCapacityDiagnostic = boundary == CallbackBoundary.CapacityDiagnostic ? callback : null,
                };
                planner = new PointLabelCandidatePlanner(runtime, hooks);
                var result = await Task.Run(() => planner.PrepareFrame(visible, viewport, Lease(presentation)))
                    .WaitAsync(TimeSpan.FromSeconds(5));
                presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

                Assert.Equal(1, callbackCount);
                Assert.Empty(result.Candidates);
                Assert.DoesNotContain(
                    collector.GetSnapshot().SelectMany(static snapshot => snapshot.Events),
                    @event => @event.HostingFrame == frame
                        && @event.Reason == LabelDiagnosticReason.LineRepeatCapacityExcluded);
                Assert.Equal(0, prepared.CapabilityLedgerCount);
            }
            finally
            {
                Assert.True(LabelPathDiagnosticRegistry.Detach(token));
                collector.Retire();
            }
        }
    }

    [Fact]
    public async Task A4_A5_SharedShapeAndPerInstanceIdentityAreDistinct()
    {
        await using var runtime = CreateRuntime(spacing: 100);
        using var prepared = Prepare(runtime, HorizontalLine(4096));
        var result = PrepareFrame(runtime, prepared, Viewport(0));
        Assert.True(result.Candidates.Count >= 2);
        Assert.True(result.Candidates.Count == result.Candidates.Select(static candidate => candidate.Candidate.GroupId).Distinct(StringComparer.Ordinal).Count());
        Assert.True(result.Candidates.Count == result.Candidates.Select(static candidate => candidate.Candidate.StableGroupOrderKey).Distinct().Count());
        Assert.All(result.Candidates, static candidate =>
            Assert.Equal(candidate.Layout.RepeatOrdinal, candidate.Candidate.StableGroupOrderKey.LabelInstanceOrdinal));
        var primary = result.Candidates.Single(static candidate => candidate.Layout.RepeatOrdinal == 0);
        Assert.Equal(0, primary.Candidate.VariantId);
        Assert.DoesNotContain("repeat", primary.Candidate.GroupId, StringComparison.Ordinal);
        Assert.Single(result.Candidates.Select(static candidate => candidate.Layout.SharedShapeTemplate)
            .Distinct(ReferenceEqualityComparer.Instance));
        Assert.Equal(1, prepared.RequestCount);
    }

    [Fact]
    public async Task A4_RepeatedInstancesPerformOneGlyphLookupPerPreparedLabel()
    {
        var glyphLookups = 0;
        await using var runtime = CreateRuntime(
            spacing: 100,
            glyphHook: (_, codePoint) =>
            {
                glyphLookups++;
                return Glyph(codePoint);
            });
        using var prepared = Prepare(runtime, HorizontalLine(4096));
        var result = PrepareFrame(runtime, prepared, Viewport(0));
        Assert.True(result.Candidates.Count > 1);
        Assert.Equal(1, glyphLookups);
    }

    [Fact]
    public async Task A6_FirstAnchorFitFailureBackfillsLaterAnchorsAndAllFitFailureIsBounded()
    {
        // Width8 widens spacing5 to9.25px. Continued first anchor4.625
        // cannot fit left offset-4.8px, but next13.875 does fit the25px line.
        await using var runtime = CreateRuntime(spacing: 5, extraLayout: "\"text-anchor\":\"left\",\"text-offset\":[-0.2,0]");
        using var prepared = Prepare(runtime, HorizontalLine(200));
        var result = PrepareFrame(runtime, prepared, Viewport(0));
        Assert.NotEmpty(result.Candidates);
        Assert.DoesNotContain(result.Candidates, static candidate => candidate.Layout.RepeatOrdinal == 0);
        Assert.Contains(result.Candidates, static candidate => candidate.Layout.RepeatOrdinal > 0);

        await using var scanRuntime = CreateRuntime(
            spacing: 5,
            extraLayout: "\"text-anchor\":\"left\",\"text-offset\":[-0.2,0]");
        using var scanPrepared = Prepare(scanRuntime, HorizontalLine(200));
        var scanResult = new PointLabelCandidatePlanner(scanRuntime, new PointLabelCandidatePlannerTestHooks
        {
            LineRepeatOptions = new LineRepeatPlannerOptions(64, 1, 4096),
        }).PrepareFrame(
            [new VisiblePreparedSymbolTile(scanPrepared, new TilePlacement(scanPrepared.Tile, 0))],
            Viewport(0));
        Assert.Empty(scanResult.Candidates);

        await using var shortRuntime = CreateRuntime(spacing: 100, extraLayout: "\"text-anchor\":\"left\",\"text-offset\":[0.5,0]");
        using var shortPrepared = Prepare(shortRuntime, HorizontalLine(96));
        var shortResult = PrepareFrame(shortRuntime, shortPrepared, Viewport(0));
        Assert.Empty(shortResult.Candidates);
    }

    [Fact]
    public async Task A7_RepeatsShareTheNormalCollisionIndex()
    {
        await using var runtime = CreateRuntime(spacing: 100, distinctText: true);
        using var prepared = PrepareTwoFeatures(runtime, HorizontalLine(4096));
        var result = PrepareFrame(runtime, prepared, Viewport(0));
        Assert.True(result.Candidates.Count >= 4);
        var resolved = LabelCandidateResolver.Resolve(result.AllCandidates, new LabelCollisionIndex());
        Assert.True(resolved.Count < result.Candidates.Count);
        Assert.All(resolved, static placement => Assert.NotEqual(string.Empty, placement.Candidate.GroupId));
    }

    [Fact]
    public async Task A8_CandidateAndLayoutCarryDifferentAnchorsButSameGlyphShape()
    {
        await using var runtime = CreateRuntime(spacing: 100);
        using var prepared = Prepare(runtime, HorizontalLine(4096));
        var result = PrepareFrame(runtime, prepared, Viewport(0));
        var ordered = result.Candidates.OrderBy(static candidate => candidate.Layout.RepeatOrdinal).ToArray();
        Assert.True(ordered.Length >= 3);
        Assert.NotEqual(ordered[0].Candidate.ScreenAnchor, ordered[1].Candidate.ScreenAnchor);
        Assert.Equal(ordered[0].Layout.Text, ordered[1].Layout.Text);
        Assert.Same(ordered[0].Layout.SharedShapeTemplate, ordered[1].Layout.SharedShapeTemplate);
        Assert.NotEqual(ordered[0].Candidate.GroupId, ordered[1].Candidate.GroupId);
    }

    [Fact]
    public async Task A9_RepeatedSubsetMarkerCoexistsOnceAndExpiresOnDispose()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntime(spacing: 100, sink: sink);
            using var prepared = Prepare(runtime, HorizontalLine(4096));
            var viewport = Viewport(0);
            var frame = HostingFrameId.Create(2, 1, 1, viewport);
            var planner = new PointLabelCandidatePlanner(runtime);
            var visibleA = new[]
            {
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)),
            };
            var visibleWorldCopy = new[]
            {
                new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 1)),
            };
            using var presentationA = collector.BeginPresentation(frame);
            using var presentationB = collector.BeginPresentation(frame);
            var leaseA = Lease(presentationA);
            var leaseB = Lease(presentationB);
            Assert.NotEmpty(planner.PrepareFrame(
                visibleA, viewport, leaseA).Candidates);
            Assert.NotEmpty(planner.PrepareFrame(
                visibleWorldCopy, viewport, leaseA).Candidates);
            Assert.NotEmpty(planner.PrepareFrame(
                visibleA, viewport, leaseA).Candidates);
            Assert.NotEmpty(planner.PrepareFrame(
                visibleA, viewport, leaseB).Candidates);
            Assert.Equal(2, prepared.RepeatedSubsetPresentationMarkerCount);
            Assert.Equal(0, prepared.CapabilityLedgerCount);

            presentationA.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            Assert.False(leaseA.IsActive);
            Assert.True(leaseB.IsActive);
            Assert.Equal(1, prepared.RepeatedSubsetPresentationMarkerCount);
            presentationB.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            Assert.Equal(0, prepared.RepeatedSubsetPresentationMarkerCount);

            using var presentationC = collector.BeginPresentation(frame);
            var leaseC = Lease(presentationC);
            Assert.NotEmpty(planner.PrepareFrame(visibleA, viewport, leaseC).Candidates);
            Assert.Equal(1, prepared.RepeatedSubsetPresentationMarkerCount);
            Assert.NotEmpty(planner.PrepareFrame(
                visibleA,
                viewport,
                (LabelPathPresentationLease?)null).Candidates);
            Assert.Equal(1, prepared.RepeatedSubsetPresentationMarkerCount);
            presentationC.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            Assert.Equal(0, prepared.RepeatedSubsetPresentationMarkerCount);

            var bundles = collector.GetExport().PresentationFrameBundles
                .Where(bundle => bundle.HostingFrame == frame)
                .ToArray();
            Assert.Equal(3, bundles.Length);
            Assert.All(
                bundles,
                bundle => Assert.Single(
                    bundle.PresentationSnapshot.Events,
                    @event => @event.Reason == LabelDiagnosticReason.RepeatedPerPartSubset));
            Assert.DoesNotContain(
                bundles.SelectMany(static bundle => bundle.PresentationSnapshot.Events),
                static @event => @event.Reason == LabelDiagnosticReason.StraightOnePerFeatureSubset);
            prepared.Dispose();
            Assert.Equal(0, prepared.CapabilityLedgerCount);
            Assert.Equal(0, prepared.RepeatedSubsetPresentationMarkerCount);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [OptInEnvironmentFact("MOSAICA_STYLE_FIXTURE")]
    public async Task A10_FixtureLineSpacingProducesMultipleCandidatesWhenAvailable()
    {
        var fixture = Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE");
        Assert.True(File.Exists(fixture), $"Fixture does not exist: {fixture}");
        var context = StyleDocumentContext.Load(File.ReadAllBytes(fixture), new StyleBaseLocation("fixture"));
        await using var runtime = CreateRuntimeFromContext(context);
        var geometry = HorizontalLine(4096);
        using var prepared = runtime.PrepareTile(
            "openmaptiles",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("water_name", 2, 4096, new[]
                {
                    new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString("River Latin"),
                    }),
                    new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString("Water Latin"),
                        ["name:ja"] = MvtValue.FromString("川-日本語"),
                    }),
                }),
            }),
            new TileContentRevision(1));
        var result = PrepareFrame(runtime, prepared, Viewport(0));
        Assert.True(result.Candidates.Count >= 2);
        Assert.True(result.Candidates.Count == result.Candidates.Select(static candidate => candidate.Candidate.GroupId).Distinct(StringComparer.Ordinal).Count());
        Assert.All(
            result.Candidates.GroupBy(static candidate => candidate.Layout.LabelIdentity),
            static group => Assert.Contains(group, static candidate => candidate.Layout.RepeatOrdinal == 0));
    }

    [OptInEnvironmentFact("MOSAICA_STYLE_FIXTURE")]
    public async Task S8c2_A11_FixtureWaterLineKeepsDistinctAnchorsOnBothSidesOfTileSeam()
    {
        var fixture = Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE");
        Assert.True(File.Exists(fixture), $"Fixture does not exist: {fixture}");
        var context = StyleDocumentContext.Load(File.ReadAllBytes(fixture), new StyleBaseLocation("fixture"));
        await using var runtime = CreateRuntimeFromContext(context);
        var properties = new Dictionary<string, MvtValue>
        {
            ["name"] = MvtValue.FromString("River Latin"),
            ["name:ja"] = MvtValue.FromString("川-日本語"),
        };
        // The same world line in both tiles. Leave 128/192 px after clipping:
        // the 52 px label must also fit at the continued line's 125 px anchor.
        const int start = 3072, end = 5632, extent = 4096;
        using var left = runtime.PrepareTile(
            "openmaptiles",
            new TileId(1, 0, 0),
            new DecodedVectorTile([new DecodedLayer("water_name", 2, 4096, [new DecodedFeature(
                null,
                new MvtLineGeometry([[new TileLocalPoint(start, 2048), new TileLocalPoint(end, 2048)]]),
                properties)])]),
            new TileContentRevision(1));
        using var right = runtime.PrepareTile(
            "openmaptiles",
            new TileId(1, 1, 0),
            new DecodedVectorTile([new DecodedLayer("water_name", 2, 4096, [new DecodedFeature(
                null,
                new MvtLineGeometry([[new TileLocalPoint(start - extent, 2048), new TileLocalPoint(end - extent, 2048)]]),
                properties)])]),
            new TileContentRevision(1));
        var viewport = Viewport(1);
        var planner = new PointLabelCandidatePlanner(runtime);
        var hosting = HostingFrameId.Create(1, 1, 1, viewport);
        var leftVisible = new VisiblePreparedSymbolTile(left, new TilePlacement(left.Tile, 0));
        var rightVisible = new VisiblePreparedSymbolTile(right, new TilePlacement(right.Tile, 0));

        var leftOnly = planner.PrepareFrame([leftVisible], viewport, hosting);
        var rightOnly = planner.PrepareFrame([rightVisible], viewport, hosting);
        Assert.NotEmpty(leftOnly.Candidates);
        Assert.NotEmpty(rightOnly.Candidates);
        var forward = planner.PrepareFrame([leftVisible, rightVisible], viewport, hosting);
        var reverse = planner.PrepareFrame([rightVisible, leftVisible], viewport, hosting);
        var differentWrap = planner.PrepareFrame(
            [leftVisible, new VisiblePreparedSymbolTile(right, new TilePlacement(right.Tile, 1))],
            viewport,
            hosting);

        Assert.Equal(leftOnly.Candidates.Count + rightOnly.Candidates.Count, forward.Candidates.Count);
        Assert.Contains(forward.Candidates, c => c.Layout.Placement == leftVisible.Placement);
        Assert.Contains(forward.Candidates, c => c.Layout.Placement == rightVisible.Placement);
        Assert.Equal(
            forward.Candidates.Select(static c => (c.Candidate.GroupId, c.Layout.Placement, c.Candidate.ScreenAnchor)),
            reverse.Candidates.Select(static c => (c.Candidate.GroupId, c.Layout.Placement, c.Candidate.ScreenAnchor)));
        Assert.Contains(differentWrap.Candidates, static c => c.Layout.Placement.Wrap == 0);
        Assert.Contains(differentWrap.Candidates, static c => c.Layout.Placement.Wrap == 1);
        Assert.All(forward.Candidates, static candidate => Assert.NotNull(
            candidate.Candidate.LineRepeatDisplayIdentity));
    }

    [Fact]
    public async Task A11_PreparedDisposeRemovesEveryRepeatOwnerWithoutDeadlock()
    {
        await using var runtime = CreateRuntime(spacing: 100);
        using var prepared = Prepare(runtime, HorizontalLine(4096));
        Assert.NotEmpty(PrepareFrame(runtime, prepared, Viewport(0)).Candidates);
        prepared.Dispose();
        Assert.Equal(0, prepared.CapabilityLedgerCount);
    }

    [Fact]
    public void A12_OptionsRejectUnboundedOrNonPositiveLimits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LineRepeatPlannerOptions(0, 512, 4096));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LineRepeatPlannerOptions(64, 0, 4096));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LineRepeatPlannerOptions(64, 512, 0));
    }

    [Fact]
    public async Task S8c2_A1_ClippedAdjacentTilesKeepDistinctPositionsAndLosslessIdentity()
    {
        await using var runtime = CreateRuntime(spacing: 20);
        using var left = PrepareGeometry(
            runtime,
            new TileId(1, 0, 0),
            new MvtLineGeometry(new[]
            {
                (IReadOnlyList<TileLocalPoint>)new[]
                {
                    new TileLocalPoint(3800, 2048),
                    new TileLocalPoint(4300, 2048),
                },
            }));
        using var right = PrepareGeometry(
            runtime,
            new TileId(1, 1, 0),
            new MvtLineGeometry(new[]
            {
                (IReadOnlyList<TileLocalPoint>)new[]
                {
                    new TileLocalPoint(-296, 2048),
                    new TileLocalPoint(204, 2048),
                },
            }));
        var viewport = Viewport(1);
        var planner = new PointLabelCandidatePlanner(runtime);
        var hosting = HostingFrameId.Create(1, 1, 1, viewport);
        var leftVisible = new VisiblePreparedSymbolTile(left, new TilePlacement(left.Tile, 0));
        var rightVisible = new VisiblePreparedSymbolTile(right, new TilePlacement(right.Tile, 0));
        var leftOnly = planner.PrepareFrame([leftVisible], viewport, hosting);
        var rightOnly = planner.PrepareFrame([rightVisible], viewport, hosting);
        var combined = planner.PrepareFrame([rightVisible, leftVisible], viewport, hosting);

        Assert.NotEmpty(leftOnly.Candidates);
        Assert.NotEmpty(rightOnly.Candidates);
        // Clipped extent8192: left starts7600, offset832 %320=192,
        // giving7792 then8112; right starts0, offset160, then480 is past408.
        // Their world positions differ, so all surviving groups stay distinct.
        Assert.Equal(leftOnly.Candidates.Count + rightOnly.Candidates.Count, combined.Candidates.Count);
        Assert.All(combined.Candidates, candidate =>
        {
            Assert.NotNull(candidate.Candidate.LineRepeatDisplayIdentity);
            Assert.StartsWith("lr:f:", candidate.Candidate.GroupId, StringComparison.Ordinal);
            Assert.Equal(candidate.Candidate.GroupId, candidate.Layout.GroupId);
        });

        var differentWrap = planner.PrepareFrame(
            [
                leftVisible,
                new VisiblePreparedSymbolTile(right, new TilePlacement(right.Tile, 1)),
            ],
            viewport,
            hosting);
        Assert.True(differentWrap.Candidates.Count >= combined.Candidates.Count);
    }

    [Fact]
    public async Task S8c2_A7_DescriptorCapUsesFairRoundRobinBeforeVisibleFrameCap()
    {
        var registryOptions = new LineRepeatPhaseRegistryOptions(
            maxCrossTileRepeatDescriptorsPerFrame: 2);
        await using var runtime = CreateRuntime(
            spacing: 20,
            registryOptions: registryOptions, distinctText: true);
        using var prepared = PrepareTwoFeatures(runtime, HorizontalLine(4096));

        var frame = PrepareFrame(runtime, prepared, Viewport(0));

        Assert.Equal(2, frame.Candidates.Count);
        Assert.Equal(
            new[] { 0, 1 },
            frame.Candidates
                .Select(static candidate => candidate.Layout.LabelIdentity.FeatureStableOrdinal)
                .OrderBy(static ordinal => ordinal)
                .ToArray());
    }

    [Fact]
    public async Task S8c2_A6_OnePrerequisiteChangeRetriesAndCommitsSettledSnapshot()
    {
        await using var runtime = CreateRuntime(spacing: 20);
        using var prepared = Prepare(runtime, HorizontalLine(4096));
        var token = new LinePhasePresentationToken(1, runtime.RuntimeGeneration, 1);
        Assert.True(token.TryAcquireBuildAttempt(out var owner, out var attempt));
        var context = new LineRepeatPhaseBuildContext(
            token,
            Assert.IsType<LinePhaseBuildPermitOwner>(owner),
            attempt,
            runtime.LineLabelPrerequisiteRevision);
        using var scope = runtime.EnterLineRepeatPhaseBuildContext(context);
        var planner = new PointLabelCandidatePlanner(
            runtime,
            new PointLabelCandidatePlannerTestHooks
            {
                BeforeLineRepeatCommit = runtime.AdvanceLineLabelPrerequisiteRevisionForTesting,
            });

        var frame = planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0),
            HostingFrameId.Create(1, 1, 1, Viewport(0)));

        Assert.NotEmpty(frame.Candidates);
        Assert.All(frame.Candidates, candidate => Assert.Equal(
            LineRepeatDisplayIdentityKind.Registered,
            candidate.Candidate.LineRepeatDisplayIdentity?.Kind));
        Assert.Equal(1UL, runtime.LineRepeatPhaseRegistry.CommitEpoch);
        Assert.Equal(0, token.BuildPermitCount);
        context.ReleaseUnconsumed();
    }

    [Fact]
    public async Task S8c2_A6_TwoConsecutivePrerequisiteChangesEndAsProvisionalStale()
    {
        await using var runtime = CreateRuntime(spacing: 20);
        using var prepared = Prepare(runtime, HorizontalLine(4096));
        var token = new LinePhasePresentationToken(2, runtime.RuntimeGeneration, 1);
        Assert.True(token.TryAcquireBuildAttempt(out var owner, out var attempt));
        var context = new LineRepeatPhaseBuildContext(
            token,
            Assert.IsType<LinePhaseBuildPermitOwner>(owner),
            attempt,
            runtime.LineLabelPrerequisiteRevision);
        using var scope = runtime.EnterLineRepeatPhaseBuildContext(context);
        var planner = new PointLabelCandidatePlanner(
            runtime,
            new PointLabelCandidatePlannerTestHooks
            {
                BeforeLineRepeatResolveAttempt = _ =>
                    runtime.AdvanceLineLabelPrerequisiteRevisionForTesting(),
            });

        var frame = planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0),
            HostingFrameId.Create(1, 1, 1, Viewport(0)));

        Assert.NotEmpty(frame.Candidates);
        Assert.All(frame.Candidates, candidate => Assert.Equal(
            LineRepeatDisplayIdentityKind.ProvisionalStale,
            candidate.Candidate.LineRepeatDisplayIdentity?.Kind));
        Assert.Equal(0UL, runtime.LineRepeatPhaseRegistry.CommitEpoch);
        Assert.Equal(0, token.BuildPermitCount);
        Assert.Equal(0, token.CommitClaimCount);
        context.ReleaseUnconsumed();
    }

    [Fact]
    public async Task S8c2_A6_RetryRebuildsGlyphShapeDescriptorAndDigestForSecondAttempt()
    {
        var glyphVersion = 1;
        await using var runtime = CreateRuntime(
            spacing: 20,
            glyphHook: (_, codePoint) =>
            {
                var size = Volatile.Read(ref glyphVersion) == 1 ? 8 : 20;
                return new GlyphRecord(
                    (uint)codePoint,
                    new byte[] { (byte)size },
                    1,
                    1,
                    (uint)size,
                    12,
                    0,
                    10,
                    (uint)size);
            });
        using var prepared = Prepare(runtime, HorizontalLine(4096));
        var token = new LinePhasePresentationToken(3, runtime.RuntimeGeneration, 1);
        Assert.True(token.TryAcquireBuildAttempt(out var owner, out var attempt));
        var context = new LineRepeatPhaseBuildContext(
            token,
            Assert.IsType<LinePhaseBuildPermitOwner>(owner),
            attempt,
            runtime.LineLabelPrerequisiteRevision);
        using var scope = runtime.EnterLineRepeatPhaseBuildContext(context);
        var snapshots = new List<(int Attempt, ulong DescriptorDigest, ulong InputDigest)>();
        var planner = new PointLabelCandidatePlanner(
            runtime,
            new PointLabelCandidatePlannerTestHooks
            {
                BeforeLineRepeatCommit = () =>
                {
                    Volatile.Write(ref glyphVersion, 2);
                    runtime.AdvanceLineLabelPrerequisiteRevisionForTesting();
                },
                LineRepeatAttemptSnapshotBuilt = (number, descriptors, digest) =>
                {
                    var descriptor = Assert.Single(descriptors.Take(1));
                    snapshots.Add((number, descriptor.PrerequisiteSnapshotDigest, digest));
                },
            });

        var frame = planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0),
            HostingFrameId.Create(1, 1, 1, Viewport(0)));

        Assert.Equal(2, snapshots.Count);
        Assert.NotEqual(snapshots[0].DescriptorDigest, snapshots[1].DescriptorDigest);
        Assert.NotEqual(snapshots[0].InputDigest, snapshots[1].InputDigest);
        Assert.NotEmpty(frame.Candidates);
        Assert.All(frame.Candidates, candidate =>
        {
            Assert.Equal(
                LineRepeatDisplayIdentityKind.Registered,
                candidate.Candidate.LineRepeatDisplayIdentity?.Kind);
            Assert.True(candidate.Candidate.CollisionBounds.Right
                        - candidate.Candidate.CollisionBounds.Left >= 20);
        });
        Assert.Equal(0, token.BuildPermitCount);
        Assert.Equal(0, token.CommitClaimCount);
        context.ReleaseUnconsumed();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S8c2_A6_SecondAttemptMissingGlyphReleasesBuildOwnerAndDrains()
    {
        await AssertSecondAttemptRebuildFailureReleasesBuildOwnerAsync(
            SecondAttemptFailure.MissingGlyph);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S8c2_A6_SecondAttemptRebuildExceptionReleasesBuildOwnerAndDrains()
    {
        await AssertSecondAttemptRebuildFailureReleasesBuildOwnerAsync(
            SecondAttemptFailure.RebuildException);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S8c2_A6_SecondAttemptNullSnapshotReleasesBuildOwnerAndDrains()
    {
        await AssertSecondAttemptRebuildFailureReleasesBuildOwnerAsync(
            SecondAttemptFailure.NullSnapshot);
    }

    private static async Task AssertSecondAttemptRebuildFailureReleasesBuildOwnerAsync(
        SecondAttemptFailure failure)
    {
        var rebuilding = false;
        await using var runtime = CreateRuntime(
            spacing: 20,
            glyphHook: (_, codePoint) => rebuilding
                ? failure switch
                {
                    SecondAttemptFailure.MissingGlyph => null,
                    SecondAttemptFailure.RebuildException =>
                        throw new InvalidOperationException("second-attempt rebuild failure"),
                    _ => Glyph(codePoint),
                }
                : Glyph(codePoint));
        using var prepared = Prepare(runtime, HorizontalLine(4096));
        var token = new LinePhasePresentationToken(4, runtime.RuntimeGeneration, 1);
        Assert.True(token.TryAcquireBuildAttempt(out var owner, out var attempt));
        var context = new LineRepeatPhaseBuildContext(
            token,
            Assert.IsType<LinePhaseBuildPermitOwner>(owner),
            attempt,
            runtime.LineLabelPrerequisiteRevision);
        using var scope = runtime.EnterLineRepeatPhaseBuildContext(context);
        var planner = new PointLabelCandidatePlanner(
            runtime,
            new PointLabelCandidatePlannerTestHooks
            {
                BeforeLineRepeatCommit = () =>
                {
                    rebuilding = true;
                    runtime.AdvanceLineLabelPrerequisiteRevisionForTesting();
                },
                BeforeLineRepeatAttemptSnapshot = attemptNumber =>
                {
                    if (failure == SecondAttemptFailure.NullSnapshot && attemptNumber == 2)
                    {
                        prepared.Dispose();
                    }
                },
            });

        var frame = planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0),
            HostingFrameId.Create(1, 1, 1, Viewport(0)));

        Assert.Empty(frame.Candidates);
        Assert.Equal(0, token.BuildPermitCount);
        Assert.Equal(0, token.CommitClaimCount);
        Assert.Equal(0, runtime.LineRepeatPhaseRegistry.ActiveFrameKeyCount);
        Assert.Equal(0, runtime.LineRepeatPhaseRegistry.ContentKeyCount);
        Assert.Equal(0, runtime.LineRepeatPhaseRegistry.StableInstanceCount);
        Assert.Equal(0, runtime.ActiveFramePermitCount);
        context.ReleaseUnconsumed();

        token.RequestRetire();
        await token.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, token.BuildPermitCount);
        Assert.Equal(0, token.CommitClaimCount);
    }

    private enum SecondAttemptFailure
    {
        MissingGlyph,
        RebuildException,
        NullSnapshot,
    }

    private static PointLabelFrameResult PrepareFrame(
        SymbolPreparationRuntime runtime,
        PreparedSymbolTileData prepared,
        ViewportSnapshot viewport) =>
        new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            viewport);

    private static PreparedSymbolTileData Prepare(
        SymbolPreparationRuntime runtime,
        MvtLineGeometry geometry,
        IReadOnlyDictionary<string, MvtValue>? properties = null) =>
        runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[]
                {
                    new DecodedFeature(null, geometry, properties ?? new Dictionary<string, MvtValue>()),
                }),
            }),
            new TileContentRevision(1));

    private static PreparedSymbolTileData PrepareGeometry(
        SymbolPreparationRuntime runtime,
        TileId tile,
        MvtLineGeometry geometry) =>
        runtime.PrepareTile(
            "src",
            tile,
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[]
                {
                    new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>()),
                }),
            }),
            new TileContentRevision(1));

    private static PreparedSymbolTileData PrepareManyFeatures(
        SymbolPreparationRuntime runtime,
        int count,
        MvtLineGeometry geometry)
    {
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
        return runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, Enumerable.Range(0, count)
                    .Select(i => new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString(char.ConvertFromUtf32(0x100 + i)),
                    }))
                    .ToArray()),
            }),
            new TileContentRevision(1));
    }

    private static PreparedSymbolTileData PrepareTwoFeatures(
        SymbolPreparationRuntime runtime,
        MvtLineGeometry geometry) =>
        runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[]
                {
                        new DecodedFeature(null, geometry, new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") }),
                        new DecodedFeature(null, geometry, new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("B") }),
                }),
            }),
            new TileContentRevision(1));

    private static PreparedSymbolTileData PrepareAt(
        SymbolPreparationRuntime runtime,
        TileId tile) =>
        runtime.PrepareTile(
            "src",
            tile,
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[]
                {
                    new DecodedFeature(null, HorizontalLine(4096), new Dictionary<string, MvtValue>()),
                }),
            }),
            new TileContentRevision(1));

    private static LabelPathPresentationLease Lease(LabelPathPresentationScope scope) =>
        Assert.IsType<LabelPathPresentationLease>(scope.Lease);

    private static SymbolPreparationRuntime CreateRuntime(
        double spacing,
        string extraLayout = "",
        IRuntimeDiagnosticSink? sink = null,
        Func<IReadOnlyList<string>, int, GlyphRecord?>? glyphHook = null,
        Func<IReadOnlyList<string>, int, GlyphEnsureResult>? ensureHook = null,
        LineRepeatPhaseRegistryOptions? registryOptions = null,
        bool distinctText = false)
    {
        var layoutSpacing = spacing.ToString(CultureInfo.InvariantCulture);
        var json = "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":["
            + "{\"id\":\"line\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\","
            + "\"layout\":{\"symbol-placement\":\"line\",\"symbol-spacing\":" + layoutSpacing
            + ",\"text-field\":\"A\",\"text-font\":[\"A\"],\"text-size\":24,\"text-line-height\":1,\"text-max-width\":0,\"icon-image\":\"\""
            + (string.IsNullOrWhiteSpace(extraLayout) ? string.Empty : "," + extraLayout)
            + "}}]}";
        if (distinctText) json = json.Replace("\"text-field\":\"A\"", "\"text-field\":\"{name}\"", StringComparison.Ordinal);
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var testHooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = ensureHook ?? ((_, _) => GlyphEnsureResult.Accepted),
            TryGetGlyph = glyphHook ?? ((_, codePoint) => Glyph(codePoint)),
            LineRepeatPhaseRegistryOptions = registryOptions,
        };
        return new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            sink: sink,
            testHooks: testHooks);
    }

    private static SymbolPreparationRuntime CreateRuntimeFromContext(StyleDocumentContext context) =>
        new(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: new SymbolPreparationRuntimeTestHooks
            {
                EnsureRangeRequested = static (_, _) => GlyphEnsureResult.Accepted,
                TryGetGlyph = static (_, codePoint) => new GlyphRecord(
                    (uint)codePoint,
                    ReadOnlyMemory<byte>.Empty,
                    8,
                    12,
                    8,
                    12,
                    0,
                    10,
                    8),
            });

    private static MvtLineGeometry HorizontalLine(int length) => new(new[]
    {
        (IReadOnlyList<TileLocalPoint>)new[]
        {
            new TileLocalPoint(0, 2048),
            new TileLocalPoint(length, 2048),
        },
    });

    private static MvtLineGeometry MultipartLine(params (int Length, int Y)[] parts) =>
        new(parts.Select(static part =>
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, part.Y),
                new TileLocalPoint(part.Length, part.Y),
            }).ToArray());

    private static ViewportSnapshot Viewport(double zoom) => new(
        new CameraState(new WorldXY(0, 0), zoom, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(512, 512), 1));

    private static LineLabelScreenPath BuildPath(MvtLineGeometry geometry)
    {
        var viewport = Viewport(0);
        var projector = new ScreenProjector(viewport);
        return LineLabelPathBuilder.Build(
            geometry,
            new TileGeometryContext(new TilePlacement(new TileId(0, 0, 0), 0), 4096),
            projector);
    }

    private static GlyphRecord Glyph(int codePoint) => new(
        (uint)codePoint,
        ReadOnlyMemory<byte>.Empty,
        8,
        12,
        8,
        12,
        0,
        10,
        8);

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

    private sealed class Sink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event)
        {
        }
    }

    private sealed class ReferenceEqualityComparer : IEqualityComparer<object?>
    {
        internal static readonly ReferenceEqualityComparer Instance = new();
        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
        public int GetHashCode(object? obj) => obj is null ? 0 : RuntimeHelpers.GetHashCode(obj);
    }
}
