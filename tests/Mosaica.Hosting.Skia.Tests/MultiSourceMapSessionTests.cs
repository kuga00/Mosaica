using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.Rendering.Skia;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class MultiSourceMapSessionTests
{
    [Fact]
    public async Task D0b1_A1_GlobalPointCollisionUsesOneSharedPlanAndIgnoresBranchEnumerationOrder()
    {
        var forward = await CaptureGlobalPointSnapshotAsync(reverseBindings: false);
        var reverse = await CaptureGlobalPointSnapshotAsync(reverseBindings: true);
        var swappedBindingIds = await CaptureGlobalPointSnapshotAsync(
            reverseBindings: false,
            swapBindingIds: true);

        Assert.NotEmpty(forward.Winners);
        Assert.All(forward.Winners, static winner => Assert.Equal("b", winner.Source.SourceId));
        Assert.Equal(forward.NormalizedWinners, reverse.NormalizedWinners);
        Assert.Equal(forward.NormalizedWinners, swappedBindingIds.NormalizedWinners);
        Assert.Equal((1, 1), forward.AttemptCounts);
        Assert.Equal((1, 1), reverse.AttemptCounts);
        Assert.Equal((1, 1), swappedBindingIds.AttemptCounts);
        Assert.Equal((1, 1), forward.PermitCounts);
        Assert.Equal((1, 1), reverse.PermitCounts);
        Assert.Equal((1, 1), swappedBindingIds.PermitCounts);
    }

    [Fact]
    public async Task D0b1_A1_TextIconGroupRemainsAtomicAgainstAnotherSource()
    {
        const string json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sprite":"opaque-sprite","sources":{"a":{"type":"vector","tiles":["x"]},"b":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"b-label","type":"symbol","source":"b","source-layer":"land","layout":{"symbol-placement":"point","text-field":"B","text-font":["Test"],"text-size":24}},
              {"id":"a-group","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"point","text-field":"A","text-font":["Test"],"text-size":24,"icon-image":"marker"}}]}
            """;
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        Assert.Null(session.FrameBuildPermitCaptureForTesting);
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphAndSpriteResolver(), diagnosticSink: sink),
            [
                new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a")),
                new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new MixedGeometrySource("b")),
            ]);
        session.Start();
        using var frame = await AcquireAsync(session, static candidate =>
        {
            var roles = candidate.LabelPlanForTesting.Placements
                .SelectMany(static placement => placement.DiagnosticLabels)
                .Where(static trace => trace.CompositeIdentity?.Source.SourceId == "a")
                .Select(static trace => trace.Role)
                .ToHashSet();
            return candidate.IsComplete && roles.Contains(LabelRole.Text) && roles.Contains(LabelRole.Icon);
        });
        var traces = frame.LabelPlanForTesting.Placements
            .SelectMany(static placement => placement.DiagnosticLabels)
            .Where(static trace => trace.CompositeIdentity?.Source.SourceId == "a")
            .ToArray();
        var allTraces = frame.LabelPlanForTesting.Placements
            .SelectMany(static placement => placement.DiagnosticLabels)
            .Select(static trace => $"{trace.CompositeIdentity?.Source.SourceId}:{trace.Role}")
            .ToArray();
        Assert.True(traces.Any(static trace => trace.Role == LabelRole.Text), string.Join(",", allTraces));
        Assert.Contains(traces, static trace => trace.Role == LabelRole.Icon);
        Assert.DoesNotContain(
            frame.LabelPlanForTesting.Placements.SelectMany(static placement => placement.DiagnosticLabels),
            static trace => trace.CompositeIdentity?.Source.SourceId == "b");
        Assert.Equal((1, 1), frame.FrameBuildAttemptForTesting.Snapshot);
        Assert.Equal((1, 1), frame.FrameBuildAttemptForTesting.PermitSnapshot);
        Assert.Equal((1, 1), session.LabelPassForTesting!.GetAttemptCountsForTesting(frame.LabelPlanForTesting));
        Assert.Null(session.FrameBuildPermitCaptureForTesting);
        Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
        collector.Retire();
    }

    [Fact]
    public async Task D0b1_A2p_BindingIdentityChangesEqualityButNotSemanticWinner()
    {
        var context = GlobalPointContext(singleSource: true);
        var first = await CaptureSinglePointIdentityAsync(
            Guid.Parse("11111111-1111-1111-1111-111111111111"), context);
        var second = await CaptureSinglePointIdentityAsync(
            Guid.Parse("22222222-2222-2222-2222-222222222222"), context);

        Assert.NotEqual(first, second);
        Assert.Equal(first.Source.SourceId, second.Source.SourceId);
        Assert.Equal(first.Prepared.Tile, second.Prepared.Tile);

        Assert.Equal(first.Prepared.StyleLayerId, second.Prepared.StyleLayerId);
        Assert.Equal(first.Prepared.DocumentLayerIndex, second.Prepared.DocumentLayerIndex);
        Assert.Equal(first.Prepared.SourceLayer, second.Prepared.SourceLayer);
        Assert.Equal(first.Prepared.FeatureStableOrdinal, second.Prepared.FeatureStableOrdinal);
        Assert.Equal(first.Prepared.LabelInstanceOrdinal, second.Prepared.LabelInstanceOrdinal);
        Assert.Equal(first.Source.SourceId, first.Prepared.SourceId, StringComparer.Ordinal);
        Assert.Throws<ArgumentException>(() => new CompositeLabelIdentity(
            first.Source,
            first.Prepared with { SourceId = "A" }));
    }

    [Fact]
    public async Task D0b1_A3_A5x_PointPlanRendersAfterAllSlicesAndNeverMutatesLinePhase()
    {
        var (context, binding, registration, collector) = PointAndLineStyle();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(context.Style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();

        var runtime = session.RuntimeForTesting!;
        var registry = runtime.LineRepeatPhaseRegistry;
        var lineInputs = 0;
        var previousLineObserver = CompositeLabelIdentityContext.LineInputObserverForTesting;
        CompositeLabelIdentityContext.LineInputObserverForTesting = _ => Interlocked.Increment(ref lineInputs);
        MultiSourceMapFrame frame;
        try
        {
            frame = await AcquireAsync(session, static candidate =>
                candidate.LabelPlanForTesting.Placements.Count != 0);
        }
        finally
        {
            CompositeLabelIdentityContext.LineInputObserverForTesting = previousLineObserver;
        }
        using (frame)
        {
        var plan = frame.LabelPlanForTesting;
        Assert.All(plan.Placements, static placement =>
        {
            Assert.Null(placement.LineRepeatDisplayIdentity);
            Assert.All(placement.DiagnosticLabels, static label =>
                Assert.Equal("point", label.Prepared.StyleLayerId));
        });
        Assert.Equal(0, registry.ContentKeyCount);
        Assert.Equal(0, registry.ActiveFrameKeyCount);
        Assert.Equal(0, lineInputs);

        var stages = new List<string>();
        var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
        MultiSourceMapFrame.RenderStageObserverForTesting = stages.Add;
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            frame.Render(surface);
        }
        finally
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = previous;
        }
        Assert.Contains("DrawTileLayerSlice", stages);
        Assert.Equal("DrawLabels", stages[^1]);
        Assert.Equal(1, stages.Count(static stage => stage == "DrawLabels"));
        Assert.Equal(frame.Items.Count, stages.Count(static stage => stage == "DrawTileLayerSlice"));

        frame.Dispose();
        frame.Dispose();
        Assert.True(plan.IsDisposed);
        Assert.Equal(1, frame.DisposeCountForTesting);
        Assert.Equal(0, registry.ContentKeyCount);
        Assert.Equal(0, registry.ActiveFrameKeyCount);
        Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
        collector.Retire();
        }
    }

    [Fact]
    public async Task D0b1_A3_TwoSourceFrameDrawsLabelsAndD8D9DiagnosticsExactlyOnce()
    {
        var context = GlobalPointContext();
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        try
        {
            session.SetContent(
                context.Style,
                new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
                [
                    new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a")),
                    new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new MixedGeometrySource("b")),
                ]);
            session.Start();
            using var frame = await AcquireAsync(session, static candidate =>
                candidate.IsComplete && candidate.LabelPlanForTesting.Placements.Count != 0);
            var stages = new List<string>();
            var priorObserver = MultiSourceMapFrame.RenderStageObserverForTesting;
            MultiSourceMapFrame.RenderStageObserverForTesting = stages.Add;
            try
            {
                using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
                frame.Render(surface);
            }
            finally
            {
                MultiSourceMapFrame.RenderStageObserverForTesting = priorObserver;
            }

            Assert.Equal(frame.Items.Count, stages.Count(static stage => stage == "DrawTileLayerSlice"));
            Assert.Equal(1, stages.Count(static stage => stage == "DrawLabels"));
            Assert.Equal("DrawLabels", stages.Last());
            var bundle = collector.GetExport().PresentationFrameBundles
                .Where(item => item.HostingFrame == frame.HostingFrame).Last();
            var d8 = bundle.PresentationSnapshot.Events
                .Where(static item => item.Stage == LabelDiagnosticStage.D8Command)
                .Select(NormalizePointEvent).ToArray();
            var d9 = bundle.PresentationSnapshot.Events
                .Where(static item => item.Stage == LabelDiagnosticStage.D9Skia)
                .Select(NormalizePointEvent).ToArray();
            Assert.NotEmpty(d8);
            Assert.NotEmpty(d9);
            Assert.Equal(d8.Length, d8.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(d9.Length, d9.Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Fact]
    public async Task D0b1_A4_PartialPointPlanIsRebuiltGloballyWhenSecondSourceBecomesReady()
    {
        var context = GlobalPointContext();
        var resolver = new FoundGlyphResolver();
        var blocked = new BlockingMixedGeometrySource("b");
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver),
        [
            new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a")),
            new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), blocked),
        ]);
        session.Start();
        await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var partial = await AcquireAsync(session, static frame =>
            !frame.IsComplete && frame.LabelPlanForTesting.Placements.Count != 0);
        var partialPlan = partial.LabelPlanForTesting;
        Assert.All(PointWinnerIdentities(partial), static identity => Assert.Equal("a", identity.Source.SourceId));

        blocked.Release.TrySetResult(true);
        using var complete = await AcquireAsync(session, static frame =>
            frame.IsComplete && frame.LabelPlanForTesting.Placements.Count != 0);
        Assert.NotSame(partialPlan, complete.LabelPlanForTesting);
        Assert.All(PointWinnerIdentities(complete), static identity => Assert.Equal("b", identity.Source.SourceId));
        Assert.Equal(partial.SubmissionRevision, complete.SubmissionRevision);
        Assert.True(complete.InvalidationSequence > partial.InvalidationSequence);
    }

    [Fact]
    public async Task D0b1_A4_NewerCompleteAdmissionRejectsOlderBarrierStoppedPartial()
    {
        var context = GlobalPointContext();
        var blocked = new BlockingMixedGeometrySource("b");
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new FoundGlyphResolver()),
        [
            new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a")),
            new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), blocked),
        ]);
        session.Start();
        await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() =>
        {
            var branch = session.BranchesForTesting.Single(item => item.Binding.Identity.SourceId == "a");
            var capture = branch.Capture();
            try { return capture.HasDrawable; }
            finally
            {
                foreach (var lease in capture.Leases) lease.Dispose();
            }
        });

        using var olderEntered = new ManualResetEventSlim();
        using var releaseOlder = new ManualResetEventSlim();
        ResolvedLabelFramePlan<SkiaPreparedTile>? olderPlan = null;
        var barrierCalls = 0;
        session.AfterCompositePointPlanForTesting = plan =>
        {
            if (Interlocked.Increment(ref barrierCalls) != 1) return;
            olderPlan = plan;
            olderEntered.Set();
            Assert.True(releaseOlder.Wait(TimeSpan.FromSeconds(5)));
        };

        var olderAttempt = Task.Run(session.TryAcquireFrame);
        Assert.True(olderEntered.Wait(TimeSpan.FromSeconds(5)));
        blocked.Release.TrySetResult(true);
        using var newer = await AcquireAsync(session, static frame => frame.IsComplete);
        releaseOlder.Set();
        var rejected = await olderAttempt.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(rejected);
        Assert.NotNull(olderPlan);
        Assert.True(olderPlan!.IsDisposed);
        Assert.True(newer.InvalidationSequence > 0);
    }

    [Fact]
    public async Task D0b1_A5_OnePresentationBundleRecordsCrossSourceWinnerAndBlockerIdentity()
    {
        var context = GlobalPointContext();
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        try
        {
            session.SetContent(
                context.Style,
                new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
                [
                    new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a")),
                    new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new MixedGeometrySource("b")),
                ]);
            session.Start();
            var frame = await AcquireAsync(session, static candidate =>
                candidate.IsComplete && candidate.LabelPlanForTesting.Placements.Count != 0);
            var hostingFrame = frame.HostingFrame;
            using (frame)
            using (var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics))
            {
                frame.Render(surface);
            }

            var bundle = Assert.Single(collector.GetExport().PresentationFrameBundles,
                item => item.HostingFrame == hostingFrame);
            var labels = bundle.PresentationSnapshot.Events
                .SelectMany(static item => new[] { item.Label, item.BlockingLabel })
                .Where(static item => item?.CompositeIdentity is not null)
                .Select(static item => item!.Value.CompositeIdentity!.Value.Source.SourceId)
                .ToHashSet(StringComparer.Ordinal);
            Assert.Contains("a", labels);
            Assert.Contains("b", labels);
            Assert.Contains(bundle.PresentationSnapshot.Events, static item =>
                item.Reason == LabelDiagnosticReason.CollisionBlocked
                && item.Label?.CompositeIdentity is not null
                && item.BlockingLabel?.CompositeIdentity is not null);
            var collision = bundle.PresentationSnapshot.Events.First(static item =>
                item.Reason == LabelDiagnosticReason.CollisionBlocked
                && item.Label?.CompositeIdentity is not null
                && item.BlockingLabel?.CompositeIdentity is not null);
            Assert.NotEqual(
                collision.Label!.Value.CompositeIdentity!.Value.Source,
                collision.BlockingLabel!.Value.CompositeIdentity!.Value.Source);
            Assert.Equal(LabelPresentationTerminalReason.RenderCompleted,
                bundle.PresentationSnapshot.TerminalReason);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Fact]
    public async Task D0b1_A5_PartialAndCompleteFramesHaveDistinctExactlyTerminalBundles()
    {
        var context = GlobalPointContext();
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var blocked = new BlockingMixedGeometrySource("b");
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        try
        {
            session.SetContent(
                context.Style,
                new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
                [
                    new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a")),
                    new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), blocked),
                ]);
            session.Start();
            await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var partial = await AcquireAsync(session, static frame =>
                !frame.IsComplete && frame.LabelPlanForTesting.Placements.Count != 0);
            using (var surface = SkiaRenderSurface.CreateOwned(partial.Viewport.Metrics)) partial.Render(surface);

            blocked.Release.TrySetResult(true);
            using var complete = await AcquireAsync(session, static frame =>
                frame.IsComplete && frame.LabelPlanForTesting.Placements.Count != 0);
            using (var surface = SkiaRenderSurface.CreateOwned(complete.Viewport.Metrics)) complete.Render(surface);

            Assert.NotEqual(partial.HostingFrame, complete.HostingFrame);
            var bundles = collector.GetExport().PresentationFrameBundles
                .Where(item => item.HostingFrame == partial.HostingFrame || item.HostingFrame == complete.HostingFrame)
                .ToArray();
            Assert.Equal(2, bundles.Length);
            Assert.All(bundles, static bundle =>
                Assert.Equal(LabelPresentationTerminalReason.RenderCompleted, bundle.PresentationSnapshot.TerminalReason));
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Fact]
    public async Task D0b1_A5_ThrowingReenteringRuntimeSinkCannotChangeFrameResultOrCleanup()
    {
        var context = GlobalPointContext(singleSource: true);
        MultiSourceMapSession? session = null;
        var sink = new CallbackSink(() =>
        {
            var current = session;
            if (current is not null) current.QueueInvalidationForTesting(current.Generation);
        }, throwAfterCallback: true);
        await using (session = new MultiSourceMapSession(HeadlessRenderTests.Viewport()))
        {
            session.SetContent(
                context.Style,
                new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink),
                [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
            session.Start();
            using var frame = await AcquireAsync(session, static candidate => candidate.IsComplete);
            await sink.Reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var plan = frame.LabelPlanForTesting;
            Assert.Empty(plan.Placements);
            frame.Dispose();
            Assert.True(plan.IsDisposed);
            Assert.Equal(1, frame.DisposeCountForTesting);
        }
    }

    [Fact]
    public async Task D0b1_A8p_RebindAfterPointPlanBeforeFinalAdmissionDisposesOldPlan()
    {
        var context = GlobalPointContext(singleSource: true);
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var binding = new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink);
        var oldIdentity = new CompositeSourceIdentity(Guid.NewGuid(), "a");
        var newIdentity = new CompositeSourceIdentity(Guid.NewGuid(), "a");
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(context.Style, binding,
            [new(oldIdentity, new MixedGeometrySource("a"))]);
        session.Start();
        using (var ready = await AcquireAsync(session, static frame =>
                   frame.LabelPlanForTesting.Placements.Count != 0))
        {
        }

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        ResolvedLabelFramePlan<SkiaPreparedTile>? rejectedPlan = null;
        session.AfterCompositePointPlanForTesting = plan =>
        {
            rejectedPlan = plan;
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        };
        session.QueueInvalidationForTesting(session.Generation);
        await WaitUntilAsync(() => session.InvalidationSequence > 0);
        var acquisition = Task.Run(session.TryAcquireFrame);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        session.SetContent(context.Style, binding,
            [new(newIdentity, new MixedGeometrySource("a"))]);
        release.Set();
        Assert.Null(await acquisition.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotNull(rejectedPlan);
        Assert.True(rejectedPlan!.IsDisposed);

        session.AfterCompositePointPlanForTesting = null;
        using var rebound = await AcquireAsync(session, static frame =>
            frame.LabelPlanForTesting.Placements.Count != 0);
        Assert.All(PointWinnerIdentities(rebound), identity => Assert.Equal(newIdentity, identity.Source));
        using (var surface = SkiaRenderSurface.CreateOwned(rebound.Viewport.Metrics)) rebound.Render(surface);
        var currentBundle = Assert.Single(
            collector.GetExport().PresentationFrameBundles,
            item => item.HostingFrame == rebound.HostingFrame);
        Assert.All(
            currentBundle.PresentationSnapshot.Events
                .SelectMany(static item => new[] { item.Label, item.BlockingLabel })
                .Where(static item => item?.CompositeIdentity is not null),
            item => Assert.Equal(newIdentity, item!.Value.CompositeIdentity!.Value.Source));
        Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
        collector.Retire();
    }

    [Fact]
    public async Task D0b1_A9p_OneSourceMatchesSingleSourcePointPixelsAndNormalizedDiagnostics()
    {
        var context = GlobalPointContext(singleSource: true);
        var single = await CaptureSingleSourcePointParityAsync(context, multiSource: false);
        var multi = await CaptureSingleSourcePointParityAsync(context, multiSource: true);

        Assert.Equal(single.Pixels, multi.Pixels);
        Assert.Equal(single.Events, multi.Events);
        Assert.Equal(single.TerminalReason, multi.TerminalReason);
    }

    [Fact]
    public async Task D0b1_A9p_OneSourceMixedTextIconMatchesSingleSourceNormalizedSnapshot()
    {
        const string json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sprite":"opaque-sprite","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"a-group","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"point","text-field":"A","text-font":["Test"],"text-size":24,"icon-image":"marker"}}]}
            """;
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
        var single = await CaptureSingleSourcePointParityAsync(
            context, multiSource: false, new FoundGlyphAndSpriteResolver());
        var multi = await CaptureSingleSourcePointParityAsync(
            context, multiSource: true, new FoundGlyphAndSpriteResolver());

        Assert.Equal(single.Pixels, multi.Pixels);
        Assert.Equal(single.Events, multi.Events);
        Assert.Equal(single.TerminalReason, multi.TerminalReason);
        Assert.Contains(single.Events, static item => item.Contains("/Text/", StringComparison.Ordinal));
        Assert.Contains(single.Events, static item => item.Contains("/Icon/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task D0b1_A9p_OneSourcePartialMatchesSingleSourcePixelsOutcomeAndCleanup()
    {
        var single = await CaptureSingleSourcePartialParityAsync(multiSource: false);
        var multi = await CaptureSingleSourcePartialParityAsync(multiSource: true);

        Assert.Equal(single.Pixels, multi.Pixels);
        Assert.Equal(single.IsComplete, multi.IsComplete);
        Assert.Equal(single.LabelPlacementCount, multi.LabelPlacementCount);
        Assert.Equal(single.Events, multi.Events);
        Assert.Equal(single.TerminalReason, multi.TerminalReason);
        Assert.Equal(single.PinCount, multi.PinCount);
        Assert.Equal(single.ReleasedPinCount, multi.ReleasedPinCount);
        Assert.Equal(single.FrameDisposeCount, multi.FrameDisposeCount);
        Assert.Equal(single.PinCount, single.ReleasedPinCount);
        Assert.Equal(1, single.FrameDisposeCount);
        Assert.False(single.IsComplete);
    }

    [Fact]
    public async Task D0b1_A9p_OneSourceCompleteEmptyPlanMatchesSingleSourcePixelsAndCleanup()
    {
        const string json = """
            {"version":8,"sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"fill","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#336699"}}]}
            """;
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        uint[] singlePixels;
        try
        {
            string[] singleEvents;
            LabelPresentationTerminalReason singleTerminal;
            int singlePins;
            int singleReleasedPins;
            await using (var single = new MapSession(HeadlessRenderTests.Viewport()))
            {
                single.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink));
                single.SetSource(new MixedGeometrySource("a"));
                single.Start();
                var frame = await AcquireAsync(single);
                var singlePlan = (ResolvedLabelFramePlan<SkiaPreparedTile>?)
                    typeof(MapFrame).GetField("_labelPlan", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(frame);
                var hostingFrame = Assert.IsType<HostingFrameId>(frame.HostingFrame);
                using (frame)
                using (var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics))
                {
                    frame.Render(surface);
                    singlePixels = Pixels(surface);
                }
                Assert.Equal(1, frame.DisposeCountForTesting);
                singlePins = singlePlan?.PinCountForTesting ?? 0;
                singleReleasedPins = singlePlan?.ReleasedPinCountForTesting ?? 0;
                var bundle = collector.GetExport().PresentationFrameBundles
                    .Where(item => item.HostingFrame == hostingFrame).Last();
                singleEvents = NormalizePointEvents(bundle);
                singleTerminal = bundle.PresentationSnapshot.TerminalReason;
            }

            await using var multi = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
            multi.SetContent(
                context.Style,
                new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink),
                [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
            multi.Start();
            var multiFrame = await AcquireAsync(multi, static frame => frame.IsComplete);
            var plan = multiFrame.LabelPlanForTesting;
            Assert.Empty(plan.Placements);
            using (multiFrame)
            using (var surface = SkiaRenderSurface.CreateOwned(multiFrame.Viewport.Metrics))
            {
                multiFrame.Render(surface);
                Assert.Equal(singlePixels, Pixels(surface));
            }
            var multiBundle = collector.GetExport().PresentationFrameBundles
                .Where(item => item.HostingFrame == multiFrame.HostingFrame).Last();
            Assert.Equal(singleEvents, NormalizePointEvents(multiBundle));
            Assert.Equal(singleTerminal, multiBundle.PresentationSnapshot.TerminalReason);
            Assert.Equal(singlePins, plan.PinCountForTesting);
            Assert.Equal(singleReleasedPins, plan.ReleasedPinCountForTesting);
            Assert.Equal(plan.PinCountForTesting, plan.ReleasedPinCountForTesting);
            Assert.True(plan.IsDisposed);
            Assert.Equal(1, multiFrame.DisposeCountForTesting);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Fact]
    public async Task D0b1_A3_A8p_ConstructorFailureRollsBackPlanAndTileOwnership()
    {
        var context = GlobalPointContext(singleSource: true);
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        FrameBuildPermit? capturedPermit = null;
        session.FrameBuildPermitCaptureForTesting = value =>
        {
            capturedPermit = value;
            throw new InvalidOperationException("permit capture callback");
        };
        ResolvedLabelFramePlan<SkiaPreparedTile>? plan = null;
        var cleanupStages = new List<string>();
        var cleanupThrowCount = 0;
        session.PreFrameCleanupObserverForTesting = stage =>
        {
            cleanupStages.Add(stage);
            if (Interlocked.CompareExchange(ref cleanupThrowCount, 1, 0) == 0)
                throw new InvalidOperationException("cleanup callback");
        };
        session.AfterCompositePointPlanForTesting = value => plan = value;
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        var runtime = session.RuntimeForTesting!;
        var permitAcquiresBefore = runtime.FramePermitGateAcquireCount;
        var permitReleasesBefore = runtime.FramePermitGateReleaseCount;
        var actualTileReleases = 0;
        var priorCategorizedRelease = PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting;
        PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = (_, category) =>
        {
            if (category == PreparedTileLeaseReleaseCategory.CaptureFailureCleanup)
                Interlocked.Increment(ref actualTileReleases);
        };
        var previous = MultiSourceMapFrame.ConstructorObserverForTesting;
        MultiSourceMapFrame.ConstructorObserverForTesting = () =>
            throw new InvalidOperationException("constructor failure");
        try
        {
            var exception = Assert.Throws<InvalidOperationException>(() => session.TryAcquireFrame());
            Assert.Equal("constructor failure", exception.Message);
            Assert.Equal(session.LastCapturedLeaseCountForTesting,
                cleanupStages.Count(static stage => stage == "DisposeTileLease"));
            Assert.Equal(session.LastCapturedLeaseCountForTesting, actualTileReleases);
            Assert.Equal(1, cleanupStages.Count(static stage => stage == "AbortPresentation"));
            Assert.Equal(plan!.PinCountForTesting, plan.ReleasedPinCountForTesting);
            Assert.Equal((1, 1), session.LastFrameBuildAttemptForTesting!.PermitSnapshot);
            AssertFramePermitReleasedExactlyOnce(capturedPermit, runtime, permitAcquiresBefore, permitReleasesBefore);
            Assert.Single(
                collector.GetExport().PresentationControls,
                static control => control.Reason == LabelPresentationTerminalReason.ConstructorFailure);
        }
        finally
        {
            MultiSourceMapFrame.ConstructorObserverForTesting = previous;
            session.PreFrameCleanupObserverForTesting = null;
            session.FrameBuildPermitCaptureForTesting = null;
            Assert.Null(session.FrameBuildPermitCaptureForTesting);
            PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = priorCategorizedRelease;
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
        Assert.NotNull(plan);
        Assert.True(plan!.IsDisposed);
    }

    [Fact]
    public async Task D0b1_A3_A8p_AdoptFailureRollsBackPlanPresentationAndTileOwnership()
    {
        var context = GlobalPointContext(singleSource: true);
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        FrameBuildPermit? capturedPermit = null;
        session.FrameBuildPermitCaptureForTesting = value => capturedPermit = value;
        ResolvedLabelFramePlan<SkiaPreparedTile>? plan = null;
        var preFrameStages = new List<string>();
        session.PreFrameCleanupObserverForTesting = stage =>
        {
            preFrameStages.Add(stage);
            if (stage == "AbortPresentation") throw new InvalidOperationException("abort callback");
        };
        var priorFrameCleanup = MultiSourceMapFrame.CleanupStageObserverForTesting;
        var frameCleanupStages = new List<string>();
        MultiSourceMapFrame.CleanupStageObserverForTesting = stage =>
        {
            frameCleanupStages.Add(stage);
            if (stage == "DisposeLabelPlan") throw new InvalidOperationException("frame cleanup callback");
        };
        session.AfterCompositePointPlanForTesting = value => plan = value;
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        var runtime = session.RuntimeForTesting!;
        var permitAcquiresBefore = runtime.FramePermitGateAcquireCount;
        var permitReleasesBefore = runtime.FramePermitGateReleaseCount;
        var actualTileReleases = 0;
        var priorCategorizedRelease = PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting;
        PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = (_, category) =>
        {
            if (category == PreparedTileLeaseReleaseCategory.FrameOwnership)
                Interlocked.Increment(ref actualTileReleases);
        };
        var previous = MultiSourceMapFrame.AdoptPresentationObserverForTesting;
        MultiSourceMapFrame.AdoptPresentationObserverForTesting = () =>
            throw new InvalidOperationException("adopt failure");
        try
        {
            var exception = Assert.Throws<InvalidOperationException>(() => session.TryAcquireFrame());
            Assert.Equal("adopt failure", exception.Message);
            Assert.Single(
                collector.GetExport().PresentationControls,
                static control => control.Reason == LabelPresentationTerminalReason.FrameBuildAborted);
        }
        finally
        {
            MultiSourceMapFrame.AdoptPresentationObserverForTesting = previous;
            MultiSourceMapFrame.CleanupStageObserverForTesting = priorFrameCleanup;
            session.PreFrameCleanupObserverForTesting = null;
            session.FrameBuildPermitCaptureForTesting = null;
            Assert.Null(session.FrameBuildPermitCaptureForTesting);
            PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = priorCategorizedRelease;
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
        Assert.NotNull(plan);
        Assert.True(plan!.IsDisposed);
        Assert.Equal(1, preFrameStages.Count(static stage => stage == "AbortPresentation"));
        Assert.Equal(session.LastCapturedLeaseCountForTesting,
            frameCleanupStages.Count(static stage => stage == "DisposeTileLease"));
        Assert.Equal(session.LastCapturedLeaseCountForTesting, actualTileReleases);
        Assert.Equal(plan.PinCountForTesting, plan.ReleasedPinCountForTesting);
        Assert.Equal((1, 1), session.LastFrameBuildAttemptForTesting!.PermitSnapshot);
        AssertFramePermitReleasedExactlyOnce(capturedPermit, runtime, permitAcquiresBefore, permitReleasesBefore);
    }

    [Theory]
    [InlineData("BeforePlan")]
    [InlineData("AfterPlan")]
    [InlineData("BeforeFinal")]
    public async Task D0b1_A8p_CancellationAtPlanningBarriersRollsBackCapturedOwnership(string barrier)
    {
        var context = GlobalPointContext(singleSource: true);
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        FrameBuildPermit? capturedPermit = null;
        session.FrameBuildPermitCaptureForTesting = value => capturedPermit = value;
        ResolvedLabelFramePlan<SkiaPreparedTile>? plan = null;
        var cleanupStages = new List<string>();
        var cleanupThrowCount = 0;
        session.PreFrameCleanupObserverForTesting = stage =>
        {
            cleanupStages.Add(stage);
            if (Interlocked.CompareExchange(ref cleanupThrowCount, 1, 0) == 0)
                throw new InvalidOperationException("cleanup callback");
        };
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        var runtime = session.RuntimeForTesting!;
        var permitAcquiresBefore = runtime.FramePermitGateAcquireCount;
        var permitReleasesBefore = runtime.FramePermitGateReleaseCount;
        var actualTileReleases = 0;
        var priorCategorizedRelease = PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting;
        PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = (_, category) =>
        {
            if (category == PreparedTileLeaseReleaseCategory.CaptureFailureCleanup)
                Interlocked.Increment(ref actualTileReleases);
        };
        if (barrier == "BeforePlan")
        {
            session.BeforeCompositePointPlanForTesting = () => throw new OperationCanceledException(barrier);
        }
        else if (barrier == "AfterPlan")
        {
            session.AfterCompositePointPlanForTesting = value =>
            {
                plan = value;
                throw new OperationCanceledException(barrier);
            };
        }
        else
        {
            session.AfterCompositePointPlanForTesting = value => plan = value;
            session.BeforeFinalAdmissionForTesting = () => throw new OperationCanceledException(barrier);
        }

        try
        {
            var exception = Assert.Throws<OperationCanceledException>(() => session.TryAcquireFrame());
            Assert.Equal(barrier, exception.Message);
            if (plan is not null) Assert.True(plan.IsDisposed);
            if (plan is not null) Assert.Equal(plan.PinCountForTesting, plan.ReleasedPinCountForTesting);
            Assert.Equal(session.LastCapturedLeaseCountForTesting,
                cleanupStages.Count(static stage => stage == "DisposeTileLease"));
            Assert.Equal(session.LastCapturedLeaseCountForTesting, actualTileReleases);
            Assert.Equal(1, cleanupStages.Count(static stage => stage == "AbortPresentation"));
            Assert.Contains("DisposeTileLease", cleanupStages);
            Assert.Equal((1, 1), session.LastFrameBuildAttemptForTesting!.PermitSnapshot);
            AssertFramePermitReleasedExactlyOnce(capturedPermit, runtime, permitAcquiresBefore, permitReleasesBefore);
            Assert.Single(
                collector.GetExport().PresentationControls,
                static control => control.Reason == LabelPresentationTerminalReason.FrameBuildAborted);
        }
        finally
        {
            session.PreFrameCleanupObserverForTesting = null;
            session.FrameBuildPermitCaptureForTesting = null;
            Assert.Null(session.FrameBuildPermitCaptureForTesting);
            PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = priorCategorizedRelease;
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Fact]
    public async Task D0b1_A4_ReadinessMatrixCoversAllPendingAllTerminalAndTerminalReady()
    {
        var context = GlobalPointContext();
        var pendingA = new BlockingMixedGeometrySource("a");
        var pendingB = new BlockingMixedGeometrySource("b");
        await using (var pending = new MultiSourceMapSession(HeadlessRenderTests.Viewport()))
        {
            pending.SetContent(
                context.Style,
                new StyleRuntimeBinding(context, new FoundGlyphResolver()),
                [
                    new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), pendingA),
                    new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), pendingB),
                ]);
            pending.Start();
            await Task.WhenAll(pendingA.Started.Task, pendingB.Started.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(pending.TryAcquireFrame());
        }

        await using (var terminal = new MultiSourceMapSession(HeadlessRenderTests.Viewport()))
        {
            terminal.SetContent(
                context.Style,
                new StyleRuntimeBinding(context, new FoundGlyphResolver()),
                [
                    new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new FaultSource("a")),
                    new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new FaultSource("b")),
                ]);
            terminal.Start();
            using var empty = await AcquireAsync(terminal, static frame => frame.IsComplete);
            Assert.Empty(empty.Items);
            Assert.Empty(empty.LabelPlanForTesting.Placements);
        }

        await using var mixed = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        mixed.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [
                new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new FaultSource("a")),
                new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new MixedGeometrySource("b")),
            ]);
        mixed.Start();
        using var ready = await AcquireAsync(mixed, static frame =>
            frame.IsComplete && frame.LabelPlanForTesting.Placements.Count != 0);
        Assert.All(PointWinnerIdentities(ready), static identity => Assert.Equal("b", identity.Source.SourceId));
    }

    [Theory]
    [InlineData("BeginFrame")]
    [InlineData("DrawLabels")]
    public async Task D0b1_A3_A8p_RenderFailureStillAllowsExactOnceFrameCleanup(string stage)
    {
        var context = GlobalPointContext(singleSource: true);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        var frame = await AcquireAsync(session, static candidate =>
            candidate.IsComplete && candidate.LabelPlanForTesting.Placements.Count != 0);
        var plan = frame.LabelPlanForTesting;
        var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
        MultiSourceMapFrame.RenderStageObserverForTesting = current =>
        {
            if (current == stage) throw new InvalidOperationException(stage);
        };
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            Assert.Throws<InvalidOperationException>(() => frame.Render(surface));
        }
        finally
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = previous;
            frame.Dispose();
            frame.Dispose();
        }
        Assert.True(plan.IsDisposed);
        Assert.Equal(1, frame.DisposeCountForTesting);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task D0b1_A3_RenderCallbackDisposeReentryIsGateFreeAndDefersCleanup(bool crossThread)
    {
        var context = GlobalPointContext(singleSource: true);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        var frame = await AcquireAsync(session, static candidate =>
            candidate.IsComplete && candidate.LabelPlanForTesting.Placements.Count != 0);
        var plan = frame.LabelPlanForTesting;
        var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
        MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
        {
            if (stage != "BeginFrame") return;
            if (crossThread)
            {
                Assert.True(Task.Run(frame.Dispose).Wait(TimeSpan.FromSeconds(5)));
            }
            else
            {
                frame.Dispose();
            }
            Assert.False(plan.IsDisposed);
        };
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            frame.Render(surface);
        }
        finally
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = previous;
            frame.Dispose();
        }
        Assert.True(plan.IsDisposed);
        Assert.Equal(1, frame.DisposeCountForTesting);
    }

    [Fact]
    public async Task D0b1_A3_ParallelExternalDisposeWaitsUntilRenderStopsUsingOwnedResources()
    {
        var context = GlobalPointContext(singleSource: true);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        var frame = await AcquireAsync(session, static candidate =>
            candidate.IsComplete && candidate.LabelPlanForTesting.Placements.Count != 0);
        var plan = frame.LabelPlanForTesting;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
        MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
        {
            if (stage == "BeginFrame")
            {
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
            }
            if (stage == "DrawLabels") Assert.False(plan.IsDisposed);
        };
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            var render = Task.Run(() => frame.Render(surface));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Task dispose;
            using (ExecutionContext.SuppressFlow()) dispose = Task.Run(frame.Dispose);
            release.Set();
            await Task.WhenAll(render, dispose).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
            MultiSourceMapFrame.RenderStageObserverForTesting = previous;
            frame.Dispose();
        }
        Assert.True(plan.IsDisposed);
        Assert.Equal(1, frame.DisposeCountForTesting);
    }

    [Fact]
    public async Task D0b1_A3_ThrowingCleanupCallbackDoesNotSkipRemainingOwners()
    {
        var context = GlobalPointContext(singleSource: true);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        var frame = await AcquireAsync(session, static candidate =>
            candidate.IsComplete && candidate.LabelPlanForTesting.Placements.Count != 0);
        var plan = frame.LabelPlanForTesting;
        var stages = new List<string>();
        var previous = MultiSourceMapFrame.CleanupStageObserverForTesting;
        MultiSourceMapFrame.CleanupStageObserverForTesting = stage =>
        {
            stages.Add(stage);
            if (stage == "DisposeLabelPlan") throw new InvalidOperationException("cleanup observer");
        };
        try
        {
            var exception = Assert.Throws<InvalidOperationException>(frame.Dispose);
            Assert.Equal("cleanup observer", exception.Message);
        }
        finally
        {
            MultiSourceMapFrame.CleanupStageObserverForTesting = previous;
            frame.Dispose();
        }
        Assert.True(plan.IsDisposed);
        Assert.Contains("DisposeTileLease", stages);
        Assert.Contains("CompletePresentation", stages);
        Assert.Equal(1, frame.DisposeCountForTesting);
    }

    [Fact]
    public async Task D0b1_A3_DisposeBeforeRenderAndNoOpSurfaceKeepExactOwnership()
    {
        var context = GlobalPointContext(singleSource: true);
        await using (var disposedSession = new MultiSourceMapSession(HeadlessRenderTests.Viewport()))
        {
            disposedSession.SetContent(
                context.Style,
                new StyleRuntimeBinding(context, new FoundGlyphResolver()),
                [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
            disposedSession.Start();
            var disposedFrame = await AcquireAsync(disposedSession, static candidate => candidate.IsComplete);
            var disposedPlan = disposedFrame.LabelPlanForTesting;
            disposedFrame.Dispose();
            using var surface = SkiaRenderSurface.CreateOwned(disposedFrame.Viewport.Metrics);
            Assert.Throws<ObjectDisposedException>(() => disposedFrame.Render(surface));
            Assert.True(disposedPlan.IsDisposed);
            Assert.Equal(1, disposedFrame.DisposeCountForTesting);
        }

        var current = HeadlessRenderTests.Viewport();
        var zero = new ViewportSnapshot(
            current.Camera,
            new ViewportMetrics(new SizeD(0, 0), current.Metrics.DeviceScale));
        await using var noOpSession = new MultiSourceMapSession(zero);
        noOpSession.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        noOpSession.Start();
        var noOpFrame = await AcquireAsync(noOpSession, static candidate => candidate.IsComplete);
        var noOpPlan = noOpFrame.LabelPlanForTesting;
        var renderStages = new List<string>();
        var priorObserver = MultiSourceMapFrame.RenderStageObserverForTesting;
        MultiSourceMapFrame.RenderStageObserverForTesting = renderStages.Add;
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(zero.Metrics);
            noOpFrame.Render(surface);
            Assert.False(noOpPlan.IsDisposed);
        }
        finally
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = priorObserver;
            noOpFrame.Dispose();
        }
        Assert.DoesNotContain("DrawLabels", renderStages);
        Assert.True(noOpPlan.IsDisposed);
        Assert.Equal(1, noOpFrame.DisposeCountForTesting);
    }

    [Fact]
    public async Task D0a_LayersAreFlattenedInDocumentOrderAcrossSources()
    {
        var (style, binding) = Style();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
        [
            new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a")),
            new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new RenamedSource("b")),
        ]);
        session.Start();

        using var frame = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.Equal(
            [0, 1, 2, 3],
            frame.Items.Select(static item => item.DocumentLayerIndex).Distinct().ToArray());
        Assert.Equal(
            ["a", "b", "a", "b"],
            frame.Items.GroupBy(static item => item.DocumentLayerIndex)
                .Select(static group => group.First().Key.Source.SourceId)
                .ToArray());
    }

    [Fact]
    public async Task D0a_RenderDrawsOnlyEachLayerSliceInCrossSourceOrder()
    {
        var (style, binding) = Style();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
        [
            new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a")),
            new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new RenamedSource("b")),
        ]);
        session.Start();
        using var frame = await AcquireAsync(session, static frame => frame.IsComplete);
        using var surface = SkiaRenderSurface.CreateOwned(HeadlessRenderTests.Viewport().Metrics);
        var order = new List<string>();
        SkiaTileRenderer.LayerDrawObserverForTesting = order.Add;
        try { frame.Render(surface); }
        finally { SkiaTileRenderer.LayerDrawObserverForTesting = null; }

        var collapsed = order.Where((value, index) => index == 0 || value != order[index - 1]).ToArray();
        Assert.Equal(["a1", "b1", "a2", "b2"], collapsed);
    }

    [Fact]
    public async Task D0a_AllPendingEmitsNoEmptyFrameThenPartialPromotesToComplete()
    {
        var (style, binding) = Style();
        var blocked = new BlockingSource("b");
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        var invalidations = new System.Collections.Concurrent.ConcurrentQueue<long>();
        session.FrameInvalidated += (_, args) => invalidations.Enqueue(args.Sequence);
        session.SetContent(style, binding,
        [
            new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a")),
            new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), blocked),
        ]);
        session.Start();

        await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var partial = await AcquireAsync(session, static frame => !frame.IsComplete);
        Assert.NotEmpty(partial.Items);
        Assert.All(partial.Items, static item => Assert.Equal("a", item.Key.Source.SourceId));
        var partialSequence = partial.InvalidationSequence;
        partial.Dispose();

        blocked.Release.TrySetResult(true);
        using var complete = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.True(complete.InvalidationSequence > partialSequence);
        Assert.Contains(complete.Items, static item => item.Key.Source.SourceId == "b");
        var sequences = invalidations.ToArray();
        Assert.True(sequences.Length >= 2);
        Assert.Equal(sequences.Distinct().Order().ToArray(), sequences);
    }

    [Fact]
    public async Task D0a_AllPendingNeverEmitsAnEmptyPartial()
    {
        var (style, binding) = Style();
        var a = new BlockingSource("a");
        var b = new BlockingSource("b");
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
        [
            new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), a),
            new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), b),
        ]);
        session.Start();
        await Task.WhenAll(a.Started.Task, b.Started.Task).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(session.TryAcquireFrame());
        a.Release.TrySetResult(true);
        b.Release.TrySetResult(true);
    }

    [Fact]
    public async Task D0a_AllTerminalNoDrawableEmitsACompleteEmptyFrame()
    {
        var (style, binding) = Style();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
        [
            new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new NoDataSource("a")),
            new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new NoDataSource("b")),
        ]);
        session.Start();
        using var frame = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.Empty(frame.Items);
    }

    [Fact]
    public async Task D0a_BranchFailureIsTerminalAndFrameDisposalIsExactOnce()
    {
        var (style, binding) = Style();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
        [
            new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new FaultSource("a")),
            new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new NoDataSource("b")),
        ]);
        session.Start();
        var frame = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.Empty(frame.Items);
        frame.Dispose();
        frame.Dispose();
        Assert.Equal(1, frame.DisposeCountForTesting);
    }

    [Fact]
    public async Task D0a_SharedRuntimePreparerAndPassAreSingleGenerationObjects()
    {
        var (style, binding) = Style();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
        [
            new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a")),
            new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new RenamedSource("b")),
        ]);
        session.Start();

        Assert.Equal(2, session.BranchCount);
        Assert.NotNull(session.RuntimeForTesting);
        Assert.NotNull(session.PreparerForTesting);
        Assert.NotNull(session.LabelPassForTesting);
        Assert.Same(session.RuntimeForTesting, session.LabelPassForTesting!.Runtime);
        Assert.Same(binding, session.RuntimeBindingForTesting);
        Assert.All(session.BranchesForTesting, branch => Assert.Same(session.PreparerForTesting, branch.Preparer));
    }

    [Fact]
    public async Task D0a_RebindSameSourceIdRejectsOldBindingIdentity()
    {
        var (style, binding) = SingleStyle();
        var oldIdentity = new CompositeSourceIdentity(Guid.NewGuid(), "a");
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding, [new(oldIdentity, new RenamedSource("a"))]);
        session.Start();
        using var oldFrame = await AcquireAsync(session, static frame => frame.IsComplete);

        var nextIdentity = new CompositeSourceIdentity(Guid.NewGuid(), "a");
        session.SetContent(style, binding, [new(nextIdentity, new RenamedSource("a"))]);
        using var nextFrame = await AcquireAsync(session, static frame => frame.IsComplete);

        Assert.All(oldFrame.Items, item => Assert.Equal(oldIdentity, item.Key.Source));
        Assert.All(nextFrame.Items, item => Assert.Equal(nextIdentity, item.Key.Source));
        Assert.DoesNotContain(nextFrame.Items, item => item.Key.Source == oldIdentity);
    }

    [Fact]
    public async Task D0a_BindingsMustExactlyCoverStyleSourcesAndFailurePreservesCurrentContent()
    {
        var (style, binding) = Style();
        var a = new MultiSourceBranchBinding(
            new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"));
        var b = new MultiSourceBranchBinding(
            new CompositeSourceIdentity(Guid.NewGuid(), "b"), new RenamedSource("b"));
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding, [a, b]);
        session.Start();
        var generation = session.Generation;
        var runtime = session.RuntimeForTesting;

        Assert.Throws<ArgumentException>(() => session.SetContent(style, binding, [a]));
        Assert.Throws<ArgumentException>(() => session.SetContent(style, binding,
            [a, b, new(new CompositeSourceIdentity(Guid.NewGuid(), "c"), new RenamedSource("c"))]));
        Assert.Throws<ArgumentException>(() => session.SetContent(style, binding,
            [a, new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a")), b]));
        Assert.Throws<ArgumentException>(() => session.SetContent(style, binding,
            [a, new(new CompositeSourceIdentity(Guid.NewGuid(), "c"), new RenamedSource("c"))]));

        Assert.Equal(generation, session.Generation);
        Assert.Equal(2, session.BranchCount);
        Assert.Same(runtime, session.RuntimeForTesting);
        using var frame = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.Equal(["a", "b"], frame.Items.Select(static item => item.Key.Source.SourceId).Distinct().ToArray());
    }

    [Fact]
    public async Task D0a_ViewportChangeCreatesANewRuntimeAndOldGenerationCannotAdmit()
    {
        var (style, binding) = Style();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
        [
            new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a")),
            new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new RenamedSource("b")),
        ]);
        session.Start();
        using var first = await AcquireAsync(session, static frame => frame.IsComplete);
        var oldRuntime = Assert.IsType<SymbolPreparationRuntime>(session.RuntimeForTesting);
        var oldGeneration = session.Generation;
        var current = HeadlessRenderTests.Viewport();
        session.SetViewport(new ViewportSnapshot(
            new CameraState(current.Camera.CenterWorld, 2, current.Camera.BearingDegrees, current.Camera.PaddingLogical),
            current.Metrics));

        Assert.True(session.Generation > oldGeneration);
        Assert.NotSame(oldRuntime, session.RuntimeForTesting);
        using var next = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.Equal(session.Generation, next.Generation);
        Assert.NotEqual(first.Generation, next.Generation);
    }

    [Fact]
    public async Task D0a_AssetPendingKeepsDrawableFramePartialUntilCurrentRuntimeInvalidatesComplete()
    {
        const string json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"fill","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}},
              {"id":"label","type":"symbol","source":"a","source-layer":"land","layout":{"text-field":"A","text-font":["Test"]}}]}
            """;
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new BlockingResolver();
        var binding = new StyleRuntimeBinding(context, resolver);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(context.Style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();

        await WaitForAllBranchOutcomesAsync(session);
        using var partial = await AcquireAsync(session, static frame => !frame.IsComplete);
        Assert.NotEmpty(partial.Items);
        var partialSequence = partial.InvalidationSequence;
        await resolver.GlyphStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        resolver.ReleaseGlyph.TrySetResult(StyleAssetResult.FromNotFound());
        using var complete = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.True(complete.InvalidationSequence > partialSequence);
        Assert.Equal(partial.Generation, complete.Generation);
        Assert.Equal(partial.SubmissionRevision, complete.SubmissionRevision);
    }

    [Fact]
    public async Task D0a_StaleAdmissionReleasesEveryLeaseOutsideTheSessionGateAndAllowsReentry()
    {
        var (style, binding) = Style();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
        [
            new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a")),
            new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new RenamedSource("b")),
        ]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));

        var releases = 0;
        var otherReleases = 0;
        var cleanupEnteredGate = false;
        session.AfterBranchCaptureForTesting = () =>
        {
            session.AfterBranchCaptureForTesting = null;
            var current = HeadlessRenderTests.Viewport();
            session.SetViewport(new ViewportSnapshot(
                new CameraState(current.Camera.CenterWorld, 2, current.Camera.BearingDegrees, current.Camera.PaddingLogical),
                current.Metrics));
        };
        session.BeforeStaleLeaseCleanupForTesting = () =>
        {
            PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = (_, category) =>
            {
                if (category != PreparedTileLeaseReleaseCategory.StaleCaptureCleanup)
                {
                    Interlocked.Increment(ref otherReleases);
                    return;
                }
                cleanupEnteredGate |= session.IsGateEnteredForTesting;
                Interlocked.Increment(ref releases);
                session.Stop();
            };
        };
        try
        {
            var result = await Task.Run(session.TryAcquireFrame).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(result);
            Assert.True(session.LastCapturedLeaseCountForTesting > 0);
            Assert.Equal(session.LastCapturedLeaseCountForTesting, releases);
            Assert.Equal(0, otherReleases);
            Assert.False(cleanupEnteredGate);
        }
        finally
        {
            PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = null;
            session.AfterBranchCaptureForTesting = null;
            session.BeforeStaleLeaseCleanupForTesting = null;
        }

        session.Start();
        using var recovered = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.Equal(session.Generation, recovered.Generation);
    }

    [Fact]
    public async Task D0a_ViewportSwapCancelsPendingOldBranchAndOnlyCurrentGenerationInvalidates()
    {
        var (style, binding) = Style();
        var blocked = new BlockingSource("b");
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
        [
            new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a")),
            new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), blocked),
        ]);
        var afterSwap = 0;
        var delivered = new System.Collections.Concurrent.ConcurrentQueue<long>();
        session.FrameInvalidated += (_, args) =>
        {
            if (Volatile.Read(ref afterSwap) != 0) delivered.Enqueue(args.Generation);
        };
        session.Start();
        await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var oldGeneration = session.Generation;
        var viewport = HeadlessRenderTests.Viewport();
        session.SetViewport(new ViewportSnapshot(
            new CameraState(viewport.Camera.CenterWorld, 2, viewport.Camera.BearingDegrees, viewport.Camera.PaddingLogical),
            viewport.Metrics));
        Volatile.Write(ref afterSwap, 1);
        await blocked.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        blocked.Release.TrySetResult(true);
        using var frame = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.Equal(session.Generation, frame.Generation);
        Assert.Contains(session.Generation, delivered);
        Assert.All(delivered, generation => Assert.True(
            generation == oldGeneration || generation == session.Generation));
        Assert.InRange(delivered.Count(generation => generation == oldGeneration), 0, 1);
    }

    [Fact]
    public async Task D0a_OneBranchHasSingleSourceMapSessionPixelParity()
    {
        const string json = """
            {"version":8,"sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"a1","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#336699","fill-opacity":1}}]}
            """;
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
        var binding = new StyleRuntimeBinding(context, new NoopResolver());
        var source = new RenamedSource("a");

        await using var single = new MapSession(HeadlessRenderTests.Viewport());
        single.SetSource(source);
        single.SetRuntimeBinding(binding);
        single.Start();
        using var singleFrame = await AcquireAsync(single);

        await using var multi = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        multi.SetContent(context.Style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
        multi.Start();
        using var multiFrame = await AcquireAsync(multi, static frame => frame.IsComplete);

        using var singleSurface = SkiaRenderSurface.CreateOwned(HeadlessRenderTests.Viewport().Metrics);
        using var multiSurface = SkiaRenderSurface.CreateOwned(HeadlessRenderTests.Viewport().Metrics);
        singleFrame.Render(singleSurface);
        multiFrame.Render(multiSurface);
        Assert.Equal(Pixels(singleSurface), Pixels(multiSurface));
    }

    [Fact]
    public async Task D0a_BindingDescriptorPreflightIsAtomicAndNeverRereadsTheGetter()
    {
        var (style, binding) = SingleStyle();
        var valid = new CountingDescriptorSource("a");
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), valid)]);
        session.Start();
        using var initial = await AcquireAsync(session, static frame => frame.IsComplete);
        var generation = session.Generation;
        var revision = session.SubmissionRevision;
        var runtime = session.RuntimeForTesting;

        Assert.Throws<ArgumentException>(() => session.SetContent(style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new CountingDescriptorSource("b"))]));
        Assert.Throws<ArgumentException>(() => session.SetContent(style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), null!)]));
        Assert.Throws<ArgumentException>(() => session.SetContent(style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new ThrowingDescriptorSource())]));
        Assert.Throws<ArgumentException>(() => session.SetContent(style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new NullDescriptorSource())]));

        Assert.Equal(generation, session.Generation);
        Assert.Equal(revision, session.SubmissionRevision);
        Assert.Same(runtime, session.RuntimeForTesting);
        Assert.Equal(1, valid.DescriptorReads);
        using var current = await AcquireAfterInvalidationAsync(session);
        Assert.True(current.Generation > generation);
    }

    [Fact]
    public async Task D0a_ZeroVisibleBranchesProduceACompleteEmptyFrameAndCanBecomeVisibleAgain()
    {
        const string json = """
            {"version":8,"sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"a1","type":"fill","source":"a","source-layer":"land","minzoom":1,"paint":{"fill-color":"#ff0000"}}]}
            """;
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var binding = new StyleRuntimeBinding(context, new NoopResolver());
        var viewport = HeadlessRenderTests.Viewport();
        var hidden = new ViewportSnapshot(
            new CameraState(viewport.Camera.CenterWorld, 0, viewport.Camera.BearingDegrees, viewport.Camera.PaddingLogical),
            viewport.Metrics);
        await using var session = new MultiSourceMapSession(hidden);
        Assert.Throws<ArgumentException>(() => session.SetContent(context.Style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("b"))]));
        session.SetContent(context.Style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
        session.Start();

        using var empty = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.Empty(empty.Items);
        Assert.Equal(0, session.BranchCount);
        using var surface = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        empty.Render(surface);
        Assert.All(Pixels(surface), static pixel => Assert.Equal(0u, pixel));

        session.SetViewport(viewport);
        using var visible = await AcquireAsync(session, static frame => frame.IsComplete && frame.Items.Count != 0);
        Assert.True(visible.Generation > empty.Generation);
        Assert.NotEmpty(visible.Items);
    }

    [Fact]
    public async Task D0a_SourceLessStyleProducesACompleteEmptyFrameOnlyAfterSubmission()
    {
        const string json = """{"version":8,"sources":{},"layers":[]}""";
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.Start();
        Assert.Null(session.TryAcquireFrame());
        session.Stop();
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()), []);
        Assert.Null(session.TryAcquireFrame());
        session.Start();
        using var empty = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.Empty(empty.Items);
    }

    [Fact]
    public async Task D0a_FinalAdmissionRejectsSameSourceRebindAndReleasesOldLeases()
    {
        var (style, binding) = SingleStyle();
        var oldIdentity = new CompositeSourceIdentity(Guid.NewGuid(), "a");
        var newIdentity = new CompositeSourceIdentity(Guid.NewGuid(), "a");
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding, [new(oldIdentity, new RenamedSource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
        var releases = new System.Collections.Concurrent.ConcurrentDictionary<PreparedTileLeaseReleaseCategory, int>();
        PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = (_, category) =>
            releases.AddOrUpdate(category, 1, static (_, count) => count + 1);
        session.BeforeFinalAdmissionForTesting = () =>
        {
            session.BeforeFinalAdmissionForTesting = null;
            session.SetContent(style, binding, [new(newIdentity, new RenamedSource("a"))]);
        };
        try
        {
            Assert.Null(session.TryAcquireFrame());
            Assert.Equal(session.LastCapturedLeaseCountForTesting,
                releases.GetValueOrDefault(PreparedTileLeaseReleaseCategory.StaleCaptureCleanup));
            Assert.Equal(0, releases.GetValueOrDefault(PreparedTileLeaseReleaseCategory.FrameOwnership));
            var current = await AcquireAsync(session, static frame => frame.IsComplete);
            Assert.All(current.Items, item => Assert.Equal(newIdentity, item.Key.Source));
            var currentLeaseCount = current.LeaseCountForTesting;
            current.Dispose();
            Assert.Equal(currentLeaseCount,
                releases.GetValueOrDefault(PreparedTileLeaseReleaseCategory.FrameOwnership));
        }
        finally
        {
            session.BeforeFinalAdmissionForTesting = null;
            PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = null;
        }
    }

    [Fact]
    public async Task D0a_SuppressedGlyphDemandsKeepADrawableFramePartialUntilEveryDemandResolves()
    {
        const string json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"fill","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}},
              {"id":"label","type":"symbol","source":"a","source-layer":"land","layout":{"text-field":"AĀȀ","text-font":["Test"]}}]}
            """;
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new SequencedBlockingResolver();
        var binding = new StyleRuntimeBinding(context, resolver);
        await using var session = new MultiSourceMapSession(
            HeadlessRenderTests.Viewport(),
            glyphOptions: GlyphAssetManagerOptions.Create(
                maxPendingFlights: 1,
                maxReadyEntries: 3,
                maxFailureStates: 3,
                maxSuppressedKeys: 1));
        session.SetContent(context.Style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);

        using var first = await AcquireAsync(session, static frame => !frame.IsComplete && frame.Items.Count != 0);
        await resolver.WaitForCallCountAsync(1);
        Assert.Equal(1, resolver.CallCount);
        for (var index = 1; index <= 3; index++)
        {
            resolver.ReleaseNext(StyleAssetResult.FromNotFound());
            if (index == 1) await resolver.WaitForCallCountAsync(2);
            if (index == 2) await WaitForResolverCallAsync(session, resolver, 3);
        }
        using var complete = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.True(complete.InvalidationSequence > first.InvalidationSequence);
        Assert.Equal(3, resolver.CallCount);
    }

    [Fact]
    public async Task D0a_PendingSpriteDemandKeepsADrawableFramePartialUntilTerminal()
    {
        const string json = """
            {"version":8,"sprite":"opaque-sprite","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"fill","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}},
              {"id":"icon","type":"symbol","source":"a","source-layer":"land","layout":{"icon-image":"marker"}}]}
            """;
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new BlockingSpriteResolver();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);

        using var partial = await AcquireAsync(session, static frame => !frame.IsComplete && frame.Items.Count != 0);
        await resolver.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        resolver.Release.TrySetResult(StyleAssetResult.FromNotFound());
        using var complete = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.True(complete.InvalidationSequence > partial.InvalidationSequence);
    }

    [Fact]
    public async Task D0a_TransientGlyphFailureRemainsPartialUntilOwnerInvalidatesAndRetries()
    {
        const string json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"fill","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}},
              {"id":"label","type":"symbol","source":"a","source-layer":"land","layout":{"text-field":"A","text-font":["Test"]}}]}
            """;
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new TransientThenTerminalResolver(glyph: true);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        using var partial = await AcquireAsync(session, static frame => !frame.IsComplete && frame.Items.Count != 0);
        await resolver.FirstCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var stillPartial = await AcquireAsync(session, static frame => !frame.IsComplete && frame.Items.Count != 0);
        session.RuntimeForTesting!.InvalidateGlyphDemandForTesting(["Test"], 65);
        using var complete = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.Equal(2, resolver.GlyphCalls);
        Assert.Equal(partial.SubmissionRevision, complete.SubmissionRevision);
    }

    [Fact]
    public async Task D0a_TransientSpriteFailureRemainsPartialUntilOwnerInvalidatesAndRetries()
    {
        const string json = """
            {"version":8,"sprite":"opaque-sprite","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"fill","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}},
              {"id":"icon","type":"symbol","source":"a","source-layer":"land","layout":{"icon-image":"marker"}}]}
            """;
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new TransientThenTerminalResolver(glyph: false);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        using var partial = await AcquireAsync(session, static frame => !frame.IsComplete && frame.Items.Count != 0);
        await resolver.FirstCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var stillPartial = await AcquireAsync(session, static frame => !frame.IsComplete && frame.Items.Count != 0);
        session.RuntimeForTesting!.InvalidateSpriteDemandForTesting(
            SpriteAssetManager.SelectPixelRatio(HeadlessRenderTests.Viewport().Metrics.DeviceScale));
        using var complete = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.Equal(2, resolver.SpriteCalls);
        Assert.Equal(partial.SubmissionRevision, complete.SubmissionRevision);
    }

    [Fact]
    public async Task D0a_QueuedOldInvalidationIsDroppedBeforeExternalHandlerStarts()
    {
        var (style, binding) = SingleStyle();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = 0;
        session.BeforeInvalidationDeliveryAdmissionForTesting = () =>
        {
            if (Interlocked.Exchange(ref first, 1) != 0) return;
            Assert.False(session.IsGateEnteredForTesting);
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        };
        var delivered = new System.Collections.Concurrent.ConcurrentQueue<long>();
        session.FrameInvalidated += (_, args) => delivered.Enqueue(args.Generation);
        session.Start();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var oldGeneration = session.Generation;
        session.SetViewport(ViewportAtZoom(1));
        release.Set();
        using var frame = await AcquireAsync(session, static frame => frame.IsComplete);
        await WaitUntilAsync(() => delivered.Contains(session.Generation));
        Assert.DoesNotContain(oldGeneration, delivered);
        session.BeforeInvalidationDeliveryAdmissionForTesting = null;
    }

    [Fact]
    public async Task D0a_AdmittedHandlerRunsOutsideAllPrivateGatesAndCrossThreadReentryCompletes()
    {
        var (style, binding) = SingleStyle();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var once = 0;
        session.FrameInvalidated += (_, _) =>
        {
            if (Interlocked.Exchange(ref once, 1) != 0) return;
            Assert.False(session.IsGateEnteredForTesting);
            Assert.True(Task.Run(() => session.SetViewport(ViewportAtZoom(1))).Wait(TimeSpan.FromSeconds(5)));
            handled.TrySetResult();
            throw new InvalidOperationException("subscriber fault must be absorbed");
        };
        session.Start();
        await handled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var frame = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.Equal(session.Generation, frame.Generation);
    }

    [Theory]
    [InlineData("SetContent")]
    [InlineData("SetViewport")]
    [InlineData("Stop")]
    [InlineData("Dispose")]
    public async Task D0a_AdmittedOldHandlerDoesNotBlockConcurrentLifecycleAndUnadmittedOldWorkIsDropped(
        string operation)
    {
        var (style, binding) = SingleStyle();
        var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        using var admitted = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var afterAdmissionCount = 0;
        var firstDeliveries = new System.Collections.Concurrent.ConcurrentQueue<MultiSourceFrameInvalidatedEventArgs>();
        var secondDeliveries = new System.Collections.Concurrent.ConcurrentQueue<MultiSourceFrameInvalidatedEventArgs>();
        session.SetContent(style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
        session.AfterInvalidationDeliveryAdmissionForTesting = () =>
        {
            Assert.False(session.IsGateEnteredForTesting);
            if (Interlocked.Increment(ref afterAdmissionCount) != 1) return;
            admitted.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        };
        session.FrameInvalidated += (_, args) =>
        {
            Assert.False(session.IsGateEnteredForTesting);
            firstDeliveries.Enqueue(args);
        };
        session.FrameInvalidated += (_, args) =>
        {
            Assert.False(session.IsGateEnteredForTesting);
            secondDeliveries.Enqueue(args);
        };

        try
        {
            session.Start();
            Assert.True(admitted.Wait(TimeSpan.FromSeconds(5)));
            var oldGeneration = session.Generation;
            var oldRevision = session.SubmissionRevision;
            session.QueueInvalidationForTesting(oldGeneration);

            var lifecycle = Task.Run(async () =>
            {
                switch (operation)
                {
                    case "SetContent":
                        session.SetContent(style, binding,
                            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
                        break;
                    case "SetViewport": session.SetViewport(ViewportAtZoom(1)); break;
                    case "Stop": session.Stop(); break;
                    case "Dispose": await session.DisposeAsync(); break;
                    default: throw new InvalidOperationException(operation);
                }
            });
            await lifecycle.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(release.IsSet);

            var currentGeneration = session.Generation;
            var currentRevision = session.SubmissionRevision;
            release.Set();
            await WaitUntilAsync(() => firstDeliveries.Any(args =>
                args.Generation == oldGeneration && args.SubmissionRevision == oldRevision));

            if (operation is "SetContent" or "SetViewport")
            {
                await WaitUntilAsync(() => firstDeliveries.Any(args =>
                    args.Generation == currentGeneration && args.SubmissionRevision == currentRevision));
                await WaitUntilAsync(() => secondDeliveries.Any(args =>
                    args.Generation == currentGeneration && args.SubmissionRevision == currentRevision));
            }
            await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);

            Assert.Single(firstDeliveries, args =>
                args.Generation == oldGeneration && args.SubmissionRevision == oldRevision);
            Assert.DoesNotContain(secondDeliveries, args =>
                args.Generation == oldGeneration && args.SubmissionRevision == oldRevision);
            if (operation is "Stop" or "Dispose")
            {
                Assert.Single(firstDeliveries);
                Assert.Empty(secondDeliveries);
            }
            else
            {
                Assert.All(firstDeliveries.Where(args => args.Generation != oldGeneration), args =>
                {
                    Assert.Equal(currentGeneration, args.Generation);
                    Assert.Equal(currentRevision, args.SubmissionRevision);
                });
                Assert.All(secondDeliveries, args =>
                {
                    Assert.Equal(currentGeneration, args.Generation);
                    Assert.Equal(currentRevision, args.SubmissionRevision);
                });
            }
        }
        finally
        {
            release.Set();
            await session.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("SetContent", false)]
    [InlineData("SetViewport", false)]
    [InlineData("Stop", false)]
    [InlineData("Dispose", false)]
    [InlineData("SetContent", true)]
    [InlineData("SetViewport", true)]
    [InlineData("Stop", true)]
    [InlineData("Dispose", true)]
    public async Task D0a_InvalidationHandlerLifecycleReentryCompletes(
        string operation,
        bool crossThread)
    {
        var (style, binding) = SingleStyle();
        var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var once = 0;
        session.FrameInvalidated += (_, _) =>
        {
            if (Interlocked.Exchange(ref once, 1) != 0) return;
            void Reenter()
            {
                switch (operation)
                {
                    case "SetContent":
                        session.SetContent(style, binding,
                            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
                        break;
                    case "SetViewport": session.SetViewport(ViewportAtZoom(1)); break;
                    case "Stop": session.Stop(); break;
                    case "Dispose": session.DisposeAsync().AsTask().GetAwaiter().GetResult(); break;
                    default: throw new InvalidOperationException(operation);
                }
            }
            try
            {
                if (crossThread) Assert.True(Task.Run(Reenter).Wait(TimeSpan.FromSeconds(5)));
                else Reenter();
                handled.TrySetResult();
            }
            catch (Exception exception) { handled.TrySetException(exception); }
        };
        try
        {
            session.Start();
            await handled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    private static async Task<GlobalPointSnapshot> CaptureGlobalPointSnapshotAsync(
        bool reverseBindings,
        bool swapBindingIds = false)
    {
        var context = GlobalPointContext();
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        try
        {
            var aId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
            var bId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
            var a = new MultiSourceBranchBinding(
                new CompositeSourceIdentity(swapBindingIds ? bId : aId, "a"),
                new MixedGeometrySource("a"));
            var b = new MultiSourceBranchBinding(
                new CompositeSourceIdentity(swapBindingIds ? aId : bId, "b"),
                new MixedGeometrySource("b"));
            session.SetContent(
                context.Style,
                new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
                reverseBindings ? [b, a] : [a, b]);
            session.Start();
            await WaitForAllBranchOutcomesAsync(session);
            var pass = session.LabelPassForTesting!;
            using var frame = await AcquireAsync(session, static candidate =>
                candidate.IsComplete && candidate.LabelPlanForTesting.Placements.Count != 0);
            var winners = PointWinnerIdentities(frame);
            var attemptCounts = frame.FrameBuildAttemptForTesting.Snapshot;
            Assert.Equal(attemptCounts, pass.GetAttemptCountsForTesting(frame.LabelPlanForTesting));
            return new GlobalPointSnapshot(
                winners,
                winners.Select(static identity =>
                    $"{identity.Source.SourceId}/{identity.Prepared.StyleLayerId}/{identity.Prepared.FeatureStableOrdinal}/{identity.Prepared.LabelInstanceOrdinal}")
                    .Order(StringComparer.Ordinal)
                    .ToArray(),
                attemptCounts,
                frame.FrameBuildAttemptForTesting.PermitSnapshot);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    private static async Task<PointParitySnapshot> CaptureSingleSourcePointParityAsync(
        StyleDocumentContext context,
        bool multiSource,
        IStyleAssetResolver? resolver = null)
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            HostingFrameId? hostingFrame = null;
            uint[] pixels;
            if (multiSource)
            {
                await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
                session.SetContent(
                    context.Style,
                    new StyleRuntimeBinding(context, resolver ?? new FoundGlyphResolver(), diagnosticSink: sink),
                    [new(new CompositeSourceIdentity(
                        Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "a"),
                        new MixedGeometrySource("a"))]);
                session.Start();
                using var frame = await AcquireAsync(session, static candidate =>
                    candidate.IsComplete && candidate.LabelPlanForTesting.Placements.Count != 0);
                hostingFrame = frame.HostingFrame;
                using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
                frame.Render(surface);
                pixels = Pixels(surface);
            }
            else
            {
                await using var session = new MapSession(HeadlessRenderTests.Viewport());
                session.SetRuntimeBinding(new StyleRuntimeBinding(
                    context,
                    resolver ?? new FoundGlyphResolver(),
                    diagnosticSink: sink));
                session.SetSource(new MixedGeometrySource("a"));
                session.Start();
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                MapFrame? accepted = null;
                uint[]? acceptedPixels = null;
                while (DateTime.UtcNow < deadline)
                {
                    var candidate = session.TryAcquireFrame();
                    if (candidate is null)
                    {
                        await Task.Delay(10);
                        continue;
                    }
                    using (candidate)
                    using (var surface = SkiaRenderSurface.CreateOwned(candidate.Viewport.Metrics))
                    {
                        candidate.Render(surface);
                        var candidatePixels = Pixels(surface);
                        var candidateHostingFrame = Assert.IsType<HostingFrameId>(candidate.HostingFrame);
                        var hasPointCandidate = collector.GetExport().PresentationFrameBundles
                            .Where(item => item.HostingFrame == candidateHostingFrame)
                            .SelectMany(static item => item.PresentationSnapshot.Events)
                            .Any(static item => item.Stage == LabelDiagnosticStage.D6Candidate
                                && item.Reason == LabelDiagnosticReason.CandidateBuilt);
                        if (candidate.HasResolvedLabelPlanForTesting && hasPointCandidate)
                        {
                            accepted = candidate;
                            acceptedPixels = candidatePixels;
                            hostingFrame = candidateHostingFrame;
                            break;
                        }
                    }
                }
                Assert.NotNull(accepted);
                pixels = Assert.IsType<uint[]>(acceptedPixels);
            }

            var acceptedHostingFrame = Assert.IsType<HostingFrameId>(hostingFrame);
            var bundle = collector.GetExport().PresentationFrameBundles
                .Where(item => item.HostingFrame == acceptedHostingFrame)
                .Last();
            var events = bundle.PresentationSnapshot.Events
                .Where(static item => item.Stage is >= LabelDiagnosticStage.D6Candidate)
                .Select(NormalizePointEvent)
                .ToArray();
            return new PointParitySnapshot(pixels, events, bundle.PresentationSnapshot.TerminalReason);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    private static async Task<PartialParitySnapshot> CaptureSingleSourcePartialParityAsync(bool multiSource)
    {
        var context = GlobalPointContext(singleSource: true);
        var resolver = new BlockingResolver();
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            if (multiSource)
            {
                await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
                session.SetContent(
                    context.Style,
                    new StyleRuntimeBinding(context, resolver, diagnosticSink: sink),
                    [new(new CompositeSourceIdentity(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "a"), new MixedGeometrySource("a"))]);
                session.Start();
                using var frame = await AcquireAsync(session, static candidate => !candidate.IsComplete);
                await resolver.GlyphStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var plan = frame.LabelPlanForTesting;
                uint[] pixels;
                using (var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics))
                {
                    frame.Render(surface);
                    pixels = Pixels(surface);
                }
                var hostingFrame = frame.HostingFrame;
                frame.Dispose();
                resolver.ReleaseGlyph.TrySetResult(StyleAssetResult.FromNotFound());
                var bundle = collector.GetExport().PresentationFrameBundles
                    .Where(item => item.HostingFrame == hostingFrame)
                    .Last();
                return new PartialParitySnapshot(
                    pixels,
                    frame.IsComplete,
                    plan.Placements.Count,
                    NormalizePointEvents(bundle),
                    bundle.PresentationSnapshot.TerminalReason,
                    plan.PinCountForTesting,
                    plan.ReleasedPinCountForTesting,
                    frame.DisposeCountForTesting);
            }

            await using (var session = new MapSession(HeadlessRenderTests.Viewport()))
            {
                session.SetRuntimeBinding(new StyleRuntimeBinding(context, resolver, diagnosticSink: sink));
                session.SetSource(new MixedGeometrySource("a"));
                session.Start();
                using var frame = await AcquireAsync(session);
                await resolver.GlyphStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                uint[] pixels;
                using (var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics))
                {
                    frame.Render(surface);
                    pixels = Pixels(surface);
                }
                var hostingFrame = Assert.IsType<HostingFrameId>(frame.HostingFrame);
                var plan = Assert.IsType<ResolvedLabelFramePlan<SkiaPreparedTile>>(
                    typeof(MapFrame).GetField("_labelPlan", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(frame));
                frame.Dispose();
                resolver.ReleaseGlyph.TrySetResult(StyleAssetResult.FromNotFound());
                var bundle = collector.GetExport().PresentationFrameBundles
                    .Where(item => item.HostingFrame == hostingFrame)
                    .Last();
                return new PartialParitySnapshot(
                    pixels,
                    IsComplete: false,
                    plan.Placements.Count,
                    NormalizePointEvents(bundle),
                    bundle.PresentationSnapshot.TerminalReason,
                    plan.PinCountForTesting,
                    plan.ReleasedPinCountForTesting,
                    frame.DisposeCountForTesting);
            }
        }
        finally
        {
            resolver.ReleaseGlyph.TrySetResult(StyleAssetResult.FromNotFound());
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    private static string[] NormalizePointEvents(PresentationFrameBundle bundle) =>
        bundle.PresentationSnapshot.Events
            .Where(static item => item.Stage is >= LabelDiagnosticStage.D6Candidate)
            .Select(NormalizePointEvent)
            .ToArray();

    private static string NormalizePointEvent(LabelPathDiagnosticEvent item)
    {
        static string Label(LabelTraceId? trace) => trace is not { } value
            ? "-"
            : $"{value.Prepared.SourceId}/{value.Prepared.StyleLayerId}/{value.Prepared.FeatureStableOrdinal}/{value.Prepared.LabelInstanceOrdinal}/{value.Placement.Tile}/{value.Placement.Wrap}/{value.Role}";
        return $"{item.Stage}/{item.Outcome}/{item.Reason}/{Label(item.Label)}/{Label(item.BlockingLabel)}/{item.Count}";
    }

    private static async Task<CompositeLabelIdentity> CaptureSinglePointIdentityAsync(
        Guid bindingId,
        StyleDocumentContext context)
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        try
        {
            session.SetContent(
                context.Style,
                new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
                [new(new CompositeSourceIdentity(bindingId, "a"), new MixedGeometrySource("a"))]);
            session.Start();
            using var frame = await AcquireAsync(session, static candidate =>
                candidate.IsComplete && candidate.LabelPlanForTesting.Placements.Count != 0);
            return PointWinnerIdentities(frame)
                .OrderBy(static identity => identity.Prepared.Tile.Z)
                .ThenBy(static identity => identity.Prepared.Tile.Y)
                .ThenBy(static identity => identity.Prepared.Tile.X)
                .First();
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    private static CompositeLabelIdentity[] PointWinnerIdentities(MultiSourceMapFrame frame) =>
        frame.LabelPlanForTesting.Placements
            .SelectMany(static placement => placement.DiagnosticLabels)
            .Select(static trace => Assert.IsType<CompositeLabelIdentity>(trace.CompositeIdentity))
            .Distinct()
            .ToArray();

    private static StyleDocumentContext GlobalPointContext(bool singleSource = false)
    {
        var json = singleSource
            ? """
              {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
                {"id":"a-label","type":"symbol","source":"a","source-layer":"land","layout":{"text-field":"A","text-font":["Test"],"text-size":24}}]}
              """
            : """
              {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]},"b":{"type":"vector","tiles":["x"]}},"layers":[
                {"id":"a-label","type":"symbol","source":"a","source-layer":"land","layout":{"text-field":"A","text-font":["Test"],"text-size":24}},
                {"id":"b-label","type":"symbol","source":"b","source-layer":"land","layout":{"text-field":"B","text-font":["Test"],"text-size":24}}]}
              """;
        return StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
    }

    private static (StyleDocumentContext Context, StyleRuntimeBinding Binding,
        LabelPathDiagnosticRegistrationToken Registration, LabelPathDiagnosticCollector Collector) PointAndLineStyle()
    {
        const string json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"fill","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#336699"}},
              {"id":"point","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"point","text-field":"A","text-font":["Test"],"text-size":24}},
              {"id":"line","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"line","text-field":"B","text-font":["Test"],"text-size":24}}]}
            """;
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        return (context, new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink), registration, collector);
    }

    private sealed record GlobalPointSnapshot(
        CompositeLabelIdentity[] Winners,
        string[] NormalizedWinners,
        (int PlannerCalls, int CollisionResolverCalls) AttemptCounts,
        (int Acquires, int Releases) PermitCounts);

    private sealed record PointParitySnapshot(
        uint[] Pixels,
        string[] Events,
        LabelPresentationTerminalReason TerminalReason);

    private sealed record PartialParitySnapshot(
        uint[] Pixels,
        bool IsComplete,
        int LabelPlacementCount,
        string[] Events,
        LabelPresentationTerminalReason TerminalReason,
        int PinCount,
        int ReleasedPinCount,
        int FrameDisposeCount);

    private static async Task<MultiSourceMapFrame> AcquireAsync(
        MultiSourceMapSession session,
        Func<MultiSourceMapFrame, bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var frame = session.TryAcquireFrame();
            if (frame is not null)
            {
                if (predicate(frame)) return frame;
                frame.Dispose();
            }
            await Task.Delay(10);
        }
        throw new TimeoutException("A matching multi-source frame was not produced.");
    }

    private static async Task<MapFrame> AcquireAsync(MapSession session)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (session.TryAcquireFrame() is { } frame) return frame;
            await Task.Delay(10);
        }
        throw new TimeoutException("A single-source frame was not produced.");
    }

    private static async Task<MultiSourceMapFrame> AcquireAfterInvalidationAsync(MultiSourceMapSession session)
    {
        var generation = session.Generation;
        session.SetViewport(new ViewportSnapshot(
            new CameraState(HeadlessRenderTests.Viewport().Camera.CenterWorld, 1,
                HeadlessRenderTests.Viewport().Camera.BearingDegrees,
                HeadlessRenderTests.Viewport().Camera.PaddingLogical),
            HeadlessRenderTests.Viewport().Metrics));
        return await AcquireAsync(session, frame => frame.IsComplete && frame.Generation > generation);
    }

    private static async Task WaitForResolverCallAsync(
        MultiSourceMapSession session,
        SequencedBlockingResolver resolver,
        int expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            session.TryAcquireFrame()?.Dispose();
            if (resolver.CallCount >= expected) return;
            await Task.Delay(10);
        }
        throw new TimeoutException($"Expected {expected} resolver calls, observed {resolver.CallCount}.");
    }

    private static ViewportSnapshot ViewportAtZoom(double zoom)
    {
        var current = HeadlessRenderTests.Viewport();
        return new ViewportSnapshot(
            new CameraState(current.Camera.CenterWorld, zoom, current.Camera.BearingDegrees, current.Camera.PaddingLogical),
            current.Metrics);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException("The expected condition was not observed.");
    }

    private static uint[] Pixels(SkiaRenderSurface surface)
    {
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        var result = new uint[image.Width * image.Height];
        var offset = 0;
        for (var y = 0; y < image.Height; y++)
        for (var x = 0; x < image.Width; x++)
            result[offset++] = (uint)pixels!.GetPixelColor(x, y);
        return result;
    }

    private static (CompiledStyle Style, StyleRuntimeBinding Binding) Style()
    {
        const string json = """
            {"version":8,"sources":{"a":{"type":"vector","tiles":["x"]},"b":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"a1","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}},
              {"id":"b1","type":"fill","source":"b","source-layer":"land","paint":{"fill-color":"#00ff00"}},
              {"id":"a2","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#0000ff"}},
              {"id":"b2","type":"fill","source":"b","source-layer":"land","paint":{"fill-color":"#ffffff"}}]}
            """;
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
        return (context.Style, new StyleRuntimeBinding(context, new NoopResolver()));
    }

    private static (CompiledStyle Style, StyleRuntimeBinding Binding) SingleStyle()
    {
        const string json = """
            {"version":8,"sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"a1","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}}]}
            """;
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
        return (context.Style, new StyleRuntimeBinding(context, new NoopResolver()));
    }

    private static async Task WaitForAllBranchOutcomesAsync(MultiSourceMapSession session)
    {
        foreach (var branch in session.BranchesForTesting)
        {
            foreach (var tile in branch.Targets.Select(static item => item.Tile).Distinct())
            {
                await branch.Handle!.WaitForOutcomeAsync(tile).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private sealed class RenamedSource(string id) : IMvtTileSource
    {
        private readonly HeadlessRenderTests.DataSource _inner = new();
        public MvtTileSourceDescriptor Descriptor { get; } =
            new(id, new TilePyramidSpec(0, 4, wrapX: true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            _inner.FetchAsync(tile, cancellationToken);
    }

    private sealed class CountingDescriptorSource(string id) : IMvtTileSource
    {
        private readonly HeadlessRenderTests.DataSource _inner = new();
        private readonly MvtTileSourceDescriptor _descriptor = new(id, new TilePyramidSpec(0, 4, wrapX: true));
        internal int DescriptorReads { get; private set; }
        public MvtTileSourceDescriptor Descriptor { get { DescriptorReads++; return _descriptor; } }
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            _inner.FetchAsync(tile, cancellationToken);
    }

    private sealed class ThrowingDescriptorSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor => throw new InvalidOperationException("descriptor getter");
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
    }

    private sealed class NullDescriptorSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor => null!;
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
    }

    private sealed class BlockingSource(string id) : IMvtTileSource
    {
        private readonly RenamedSource _inner = new(id);
        public MvtTileSourceDescriptor Descriptor => _inner.Descriptor;
        internal TaskCompletionSource<bool> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> CancellationObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Started.TrySetResult(true);
            try { await Release.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException)
            {
                CancellationObserved.TrySetResult(true);
                throw;
            }
            return await _inner.FetchAsync(tile, cancellationToken);
        }
    }

    private sealed class NoDataSource(string id) : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new(id, new TilePyramidSpec(0, 4, wrapX: true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromNoData(tile, NoDataReason.Empty));
    }

    private sealed class FaultSource(string id) : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new(id, new TilePyramidSpec(0, 4, wrapX: true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromPermanentFailure(
                tile,
                new FailureInfo("synthetic branch failure")));
    }

    private sealed class MixedGeometrySource(string id) : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new(id, new TilePyramidSpec(0, 4, wrapX: true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, MvtTile(
                "land", 512,
                MvtFeature(3,
                [
                    MoveTo(1), ZigZag(1), ZigZag(1),
                    LineTo(3), ZigZag(510), ZigZag(0), ZigZag(0), ZigZag(510), ZigZag(-510), ZigZag(0),
                    ClosePath(),
                ]),
                MvtFeature(1, [MoveTo(1), ZigZag(256), ZigZag(256)]))));
    }

    private sealed class BlockingMixedGeometrySource(string id) : IMvtTileSource
    {
        private readonly MixedGeometrySource _inner = new(id);
        public MvtTileSourceDescriptor Descriptor => _inner.Descriptor;
        internal TaskCompletionSource<bool> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Started.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
            return await _inner.FetchAsync(tile, cancellationToken);
        }
    }

    private sealed class BlockingResolver : IStyleAssetResolver
    {
        internal TaskCompletionSource<bool> GlyphStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<StyleAssetResult> ReleaseGlyph { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request, CancellationToken cancellationToken)
        {
            GlyphStarted.TrySetResult(true);
            return await ReleaseGlyph.Task.WaitAsync(cancellationToken);
        }
        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class SequencedBlockingResolver : IStyleAssetResolver
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<TaskCompletionSource<StyleAssetResult>> _pending = new();
        private int _callCount;
        internal int CallCount => Volatile.Read(ref _callCount);
        public async ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request, CancellationToken cancellationToken)
        {
            var source = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.Enqueue(source);
            Interlocked.Increment(ref _callCount);
            return await source.Task.WaitAsync(cancellationToken);
        }
        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        internal async Task WaitForCallCountAsync(int expected)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (CallCount >= expected) return;
                await Task.Delay(10);
            }
            throw new TimeoutException($"Expected {expected} resolver calls, observed {CallCount}.");
        }
        internal void ReleaseNext(StyleAssetResult result)
        {
            Assert.True(_pending.TryDequeue(out var source));
            source.TrySetResult(result);
        }
    }

    private sealed class BlockingSpriteResolver : IStyleAssetResolver
    {
        internal TaskCompletionSource<bool> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<StyleAssetResult> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public async ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request, CancellationToken cancellationToken)
        {
            Started.TrySetResult(true);
            return await Release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class TransientThenTerminalResolver(bool glyph) : IStyleAssetResolver
    {
        private int _glyphCalls;
        private int _spriteCalls;
        internal int GlyphCalls => Volatile.Read(ref _glyphCalls);
        internal int SpriteCalls => Volatile.Read(ref _spriteCalls);
        internal TaskCompletionSource<bool> FirstCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _glyphCalls);
            StyleAssetResult result = glyph && call == 1
                ? StyleAssetResult.FromFailure(new FailureInfo("transient glyph"), StyleAssetRetryDisposition.Transient)
                : StyleAssetResult.FromNotFound();
            if (glyph && call == 1) FirstCompleted.TrySetResult(true);
            return ValueTask.FromResult<StyleAssetResult>(result);
        }
        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _spriteCalls);
            StyleAssetResult result = !glyph && call == 1
                ? StyleAssetResult.FromFailure(new FailureInfo("transient sprite"), StyleAssetRetryDisposition.Transient)
                : StyleAssetResult.FromNotFound();
            if (!glyph && call == 1) FirstCompleted.TrySetResult(true);
            return ValueTask.FromResult<StyleAssetResult>(result);
        }
    }

    private sealed class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class FoundGlyphResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(GlyphPbf(65, 66)));

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class FoundGlyphAndSpriteResolver : IStyleAssetResolver
    {
        private static readonly byte[] SpriteJson =
            System.Text.Encoding.UTF8.GetBytes(
                "{\"marker\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":2}}");
        private static readonly byte[] SpritePng = CreateSpritePng();

        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(GlyphPbf(65, 66)));

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(
                request.ArtifactKind == SpriteArtifactKind.Json ? SpriteJson : SpritePng));

        private static byte[] CreateSpritePng()
        {
            using var output = new MemoryStream();
            output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
            var ihdr = new byte[13];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), 1);
            ihdr[8] = 8;
            ihdr[9] = 6;
            WritePngChunk(output, "IHDR", ihdr);
            using var compressed = new MemoryStream();
            using (var zlib = new System.IO.Compression.ZLibStream(
                       compressed,
                       System.IO.Compression.CompressionLevel.Fastest,
                       leaveOpen: true))
            {
                zlib.Write([0, 255, 255, 255, 255]);
            }
            WritePngChunk(output, "IDAT", compressed.ToArray());
            WritePngChunk(output, "IEND", []);
            return output.ToArray();
        }

        private static void WritePngChunk(Stream output, string type, byte[] data)
        {
            var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
            Span<byte> value = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(value, (uint)data.Length);
            output.Write(value);
            output.Write(typeBytes);
            output.Write(data);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(value, PngCrc(typeBytes, data));
            output.Write(value);
        }

        private static uint PngCrc(byte[] type, byte[] data)
        {
            uint crc = 0xFFFFFFFF;
            foreach (var item in type) crc = UpdatePngCrc(crc, item);
            foreach (var item in data) crc = UpdatePngCrc(crc, item);
            return ~crc;
        }

        private static uint UpdatePngCrc(uint crc, byte value)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
            return crc;
        }
    }

    private sealed class Sink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event) { }
    }

    private sealed class CallbackSink(Action callback, bool throwAfterCallback) : IRuntimeDiagnosticSink
    {
        internal TaskCompletionSource Reported { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Report(RuntimeDiagnosticEvent @event)
        {
            callback();
            Reported.TrySetResult();
            if (throwAfterCallback) throw new InvalidOperationException("diagnostic sink failure");
        }
    }

    private static void AssertFramePermitReleasedExactlyOnce(
        FrameBuildPermit? capturedPermit,
        SymbolPreparationRuntime runtime,
        long acquiresBefore,
        long releasesBefore)
    {
        var acquireDelta = runtime.FramePermitGateAcquireCount - acquiresBefore;
        var releaseDelta = runtime.FramePermitGateReleaseCount - releasesBefore;
        var activeCount = runtime.ActiveFramePermitCount;
        if (activeCount != 0) capturedPermit?.Dispose();
        Assert.Equal(1, acquireDelta);
        Assert.Equal(1, releaseDelta);
        Assert.Equal(0, activeCount);
    }

    private static byte[] GlyphPbf(params uint[] ids)
    {
        var stack = new List<byte>();
        Tag(stack, 1, 2);
        Bytes(stack, System.Text.Encoding.UTF8.GetBytes("Test"));
        foreach (var id in ids)
        {
            var glyph = new List<byte>();
            Tag(glyph, 1, 0);
            Varint(glyph, id);
            Tag(glyph, 2, 2);
            Bytes(glyph, [255, 255, 255, 255]);
            Tag(glyph, 3, 0);
            Varint(glyph, 2);
            Tag(glyph, 4, 0);
            Varint(glyph, 2);
            Tag(glyph, 7, 0);
            Varint(glyph, 2);
            Tag(stack, 3, 2);
            Bytes(stack, glyph.ToArray());
        }
        var root = new List<byte>();
        Tag(root, 1, 2);
        Bytes(root, stack.ToArray());
        return root.ToArray();
    }

    private static byte[] MvtTile(string layerName, uint extent, params byte[][] features)
    {
        var layer = new List<byte>();
        Tag(layer, 1, 2);
        Bytes(layer, System.Text.Encoding.UTF8.GetBytes(layerName));
        foreach (var feature in features)
        {
            Tag(layer, 2, 2);
            Bytes(layer, feature);
        }
        Tag(layer, 5, 0);
        Varint(layer, extent);
        Tag(layer, 15, 0);
        Varint(layer, 2);
        var tile = new List<byte>();
        Tag(tile, 3, 2);
        Bytes(tile, layer.ToArray());
        return tile.ToArray();
    }

    private static byte[] MvtFeature(uint geometryType, uint[] geometry)
    {
        var feature = new List<byte>();
        Tag(feature, 3, 0);
        Varint(feature, geometryType);
        Tag(feature, 4, 2);
        var packed = new List<byte>();
        foreach (var value in geometry) Varint(packed, value);
        Bytes(feature, packed.ToArray());
        return feature.ToArray();
    }

    private static uint MoveTo(uint count) => (count << 3) | 1;
    private static uint LineTo(uint count) => (count << 3) | 2;
    private static uint ClosePath() => (1u << 3) | 7;
    private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));
    private static void Tag(List<byte> output, int field, int wireType) =>
        Varint(output, (uint)((field << 3) | wireType));
    private static void Bytes(List<byte> output, byte[] value)
    {
        Varint(output, (uint)value.Length);
        output.AddRange(value);
    }
    private static void Varint(List<byte> output, uint value)
    {
        while (value >= 0x80)
        {
            output.Add((byte)(value | 0x80));
            value >>= 7;
        }
        output.Add((byte)value);
    }
}

[CollectionDefinition("MultiSourceMapSessionSerial", DisableParallelization = true)]
public sealed class MultiSourceMapSessionSerialCollectionDefinition;
