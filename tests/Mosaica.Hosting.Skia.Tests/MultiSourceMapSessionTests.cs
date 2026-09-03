using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.Rendering.Skia;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class MultiSourceMapSessionTests
{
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
