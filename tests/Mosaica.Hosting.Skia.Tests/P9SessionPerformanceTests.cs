using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

/// <summary>
/// Focused P9-2 contract tests.  The session implementations already own the
/// synchronous equality seams; these tests make the observable no-op and
/// generation/fallback contracts explicit without adding production counters.
/// </summary>
public sealed class P9SessionPerformanceTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_2_MultiExactViewportDuplicateIsAStateAndSubmissionNoOp()
    {
        var context = MultiSourceContext();
        var binding = new StyleRuntimeBinding(context, new NoopResolver());
        var source = new CountingDataSource("a");
        await using var session = new MultiSourceMapSession(Viewport());
        session.SetContent(
            context.Style,
            binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), source)]);
        session.Start();
        using var initial = await AcquireMultiAsync(session, static frame => frame.IsComplete);
        await WaitUntilAsync(
            () => !session.IsInvalidationDispatcherRunningForTesting,
            "multi initial invalidation");

        var beforeViewport = session.ViewportForTesting;
        var beforeGeneration = session.Generation;
        var beforeRevision = session.SubmissionRevision;
        var beforeSequence = session.InvalidationSequence;
        var beforeRuntime = session.RuntimeForTesting;
        var beforeBranch = Assert.Single(session.BranchesForTesting);
        var invalidations = 0;
        session.FrameInvalidated += (_, _) => Interlocked.Increment(ref invalidations);

        var equivalent = new ViewportSnapshot(beforeViewport.Camera, beforeViewport.Metrics);
        session.SetViewport(equivalent);

        Assert.Same(beforeViewport, session.ViewportForTesting);
        Assert.Equal(beforeGeneration, session.Generation);
        Assert.Equal(beforeRevision, session.SubmissionRevision);
        Assert.Equal(beforeSequence, session.InvalidationSequence);
        Assert.Same(beforeRuntime, session.RuntimeForTesting);
        Assert.Same(beforeBranch, Assert.Single(session.BranchesForTesting));
        Assert.Equal(0, Volatile.Read(ref invalidations));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_2_MultiFractionalViewportPublishesNewGenerationWithCurrentViewport()
    {
        var context = MultiSourceContext();
        var binding = new StyleRuntimeBinding(context, new NoopResolver());
        var source = new CountingDataSource("a");
        await using var session = new MultiSourceMapSession(Viewport());
        session.SetContent(
            context.Style,
            binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), source)]);
        session.Start();
        using var initial = await AcquireMultiAsync(session, static frame => frame.IsComplete);

        var beforeViewport = session.ViewportForTesting;
        var beforeTarget = Assert.Single(session.BranchesForTesting)
            .Targets
            .Select(static placement => placement.Tile)
            .ToArray();
        var beforeGeneration = session.Generation;
        var beforeRevision = session.SubmissionRevision;
        var nextCamera = new CameraState(
            beforeViewport.Camera.CenterWorld,
            beforeViewport.Camera.Zoom + 0.25,
            beforeViewport.Camera.BearingDegrees,
            beforeViewport.Camera.PaddingLogical);
        var expectedTarget = TileCoverage.ComputeNorthUp(
            nextCamera.CenterWorld,
            nextCamera.Zoom,
            beforeViewport.Metrics,
            source.Descriptor.Pyramid)
            .Select(static placement => placement.Tile)
            .ToArray();
        Assert.Equal(beforeTarget, expectedTarget);

        session.SetViewport(new ViewportSnapshot(nextCamera, beforeViewport.Metrics));

        Assert.Equal(nextCamera, session.ViewportForTesting.Camera);
        Assert.Equal(beforeGeneration + 1, session.Generation);
        Assert.Equal(beforeRevision + 1, session.SubmissionRevision);
        await WaitForMultiReadyAsync(session);
        using var frame = await AcquireMultiAsync(session, static candidate => candidate.IsComplete);
        Assert.Equal(nextCamera, frame.Viewport.Camera);
        Assert.Equal(beforeTarget, Assert.Single(session.BranchesForTesting)
            .Targets
            .Select(static placement => placement.Tile)
            .ToArray());
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_2_MultiViewportChangeAllowsAVisibleNullDuringNewGeneration()
    {
        var context = MultiSourceContext();
        var binding = new StyleRuntimeBinding(context, new NoopResolver());
        var source = new PhasedDataSource("a");
        await using var session = new MultiSourceMapSession(Viewport());
        session.SetContent(
            context.Style,
            binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), source)]);
        session.Start();
        using var initial = await AcquireMultiAsync(session, static frame => frame.IsComplete);

        var previousGeneration = session.Generation;
        source.BlockNextGeneration();
        var current = session.ViewportForTesting;
        var changed = new ViewportSnapshot(
            new CameraState(
                current.Camera.CenterWorld,
                current.Camera.Zoom + 1,
                current.Camera.BearingDegrees,
                current.Camera.PaddingLogical),
            current.Metrics);
        try
        {
            session.SetViewport(changed);
            await source.BlockedStarted.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(session.Generation > previousGeneration);
            Assert.Null(session.TryAcquireFrame());
        }
        finally
        {
            source.ReleaseGeneration();
        }

        await WaitForMultiReadyAsync(session);
        using var replacement = await AcquireMultiAsync(session, static frame => frame.IsComplete);
        Assert.Equal(changed, replacement.Viewport);
        Assert.Equal(session.Generation, replacement.Generation);
    }

    private static CompiledStyle SingleSourceStyle() =>
        StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\"}]}");

    private static StyleDocumentContext MultiSourceContext() =>
        StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"a\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"a\",\"source-layer\":\"land\"}]}"u8,
            new StyleBaseLocation("p9"));

    private static ViewportSnapshot Viewport() =>
        HeadlessRenderTests.Viewport();

    private static async Task WaitForMultiReadyAsync(MultiSourceMapSession session)
    {
        foreach (var branch in session.BranchesForTesting)
        {
            foreach (var tile in branch.Targets.Select(static placement => placement.Tile).Distinct())
            {
                await branch.Handle!.WaitForOutcomeAsync(tile)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        await WaitUntilAsync(
            () => !session.IsInvalidationDispatcherRunningForTesting,
            "multi ready invalidation");
    }

    private static async Task<MultiSourceMapFrame> AcquireMultiAsync(
        MultiSourceMapSession session,
        Func<MultiSourceMapFrame, bool> predicate)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (session.TryAcquireFrame() is { } frame)
            {
                if (predicate(frame)) return frame;
                frame.Dispose();
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("A matching multi-source frame was not produced.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }

        throw new TimeoutException($"Timed out waiting for {description}.");
    }

    private sealed class CountingDataSource : IMvtTileSource
    {
        private readonly HeadlessRenderTests.DataSource _inner = new();

        internal CountingDataSource(string id)
        {
            Descriptor = new MvtTileSourceDescriptor(id, _inner.Descriptor.Pyramid);
        }

        internal int FetchCount => Volatile.Read(ref _fetchCount);
        private int _fetchCount;

        public MvtTileSourceDescriptor Descriptor { get; }

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _fetchCount);
            return await _inner.FetchAsync(tile, cancellationToken);
        }
    }

    private sealed class BlockingNoDataSource(string id) : IMvtTileSource
    {
        internal TaskCompletionSource<bool> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MvtTileSourceDescriptor Descriptor { get; } =
            new(id, new TilePyramidSpec(0, 4, wrapX: true));

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
            return MvtFetchResult.FromNoData(tile, NoDataReason.Empty);
        }
    }

    private sealed class PhasedDataSource(string id) : IMvtTileSource
    {
        private readonly HeadlessRenderTests.DataSource _inner = new();
        private readonly object _gate = new();
        private TaskCompletionSource<bool> _blockedStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _blockAll;

        public MvtTileSourceDescriptor Descriptor { get; } =
            new(id, new TilePyramidSpec(0, 4, wrapX: true));

        internal Task BlockedStarted
        {
            get { lock (_gate) return _blockedStarted.Task; }
        }

        internal void BlockNextGeneration()
        {
            lock (_gate)
            {
                _blockedStarted = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _release = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref _blockAll, 1);
            }
        }

        internal void ReleaseGeneration()
        {
            Volatile.Write(ref _blockAll, 0);
            lock (_gate) _release.TrySetResult(true);
        }

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _blockAll) != 0)
            {
                TaskCompletionSource<bool> started;
                TaskCompletionSource<bool> release;
                lock (_gate)
                {
                    started = _blockedStarted;
                    release = _release;
                }

                started.TrySetResult(true);
                await release.Task.WaitAsync(cancellationToken);
            }

            return await _inner.FetchAsync(tile, cancellationToken);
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
}
