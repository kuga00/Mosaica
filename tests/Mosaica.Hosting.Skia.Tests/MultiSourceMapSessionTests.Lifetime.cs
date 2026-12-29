using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

public sealed partial class MultiSourceMapSessionTests
{
    private static void BindOneBranch(MultiSourceMapSession session, IMvtTileSource source,
        StyleDocumentContext? context = null, IStyleAssetResolver? resolver = null)
    {
        context ??= PixelParityContext();
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver ?? new NoopResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), source)]);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CurrentSession_StopRestartsWithCallerViewportAndDisposeIsTerminal()
    {
        var viewport = HeadlessRenderTests.Viewport();
        await using var session = new MultiSourceMapSession(viewport);
        BindOneBranch(session, new RenamedSource("a"));
        session.Start();
        using var first = await AcquireAsync(session, f => f.IsComplete);
        session.Stop();
        Assert.False(session.IsRunningForTesting);
        Assert.Null(session.TryAcquireFrame());
        Assert.Empty(session.BranchesForTesting);
        Assert.Null(session.GetFrameRequest());
        session.Start();
        using var next = await AcquireAsync(session, f => f.IsComplete);
        Assert.True(session.IsRunningForTesting);
        Assert.Same(viewport, session.ViewportForTesting);
        Assert.True(next.Generation > first.Generation);
        await session.DisposeAsync();
        await session.DisposeAsync();
        Assert.Equal(0, session.RetirementTaskCountForTesting);
        Assert.Equal(0, session.LiveBranchMonitorCountForTesting);
        Assert.Throws<ObjectDisposedException>(session.Start);
        Assert.Throws<ObjectDisposedException>(session.Stop);
        Assert.Throws<ObjectDisposedException>(() => session.SetViewport(viewport));
        Assert.Throws<ObjectDisposedException>(() => session.TryAcquireFrame());
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CurrentSession_ThrowingSubscriberDoesNotPreventGateFreeReentry()
    {
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        BindOneBranch(session, new RenamedSource("a"));
        var first = 0;
        var second = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameInvalidated += (_, _) =>
        {
            Interlocked.Increment(ref first);
            throw new InvalidOperationException("subscriber");
        };
        session.FrameInvalidated += (_, args) =>
        {
            var request = session.GetFrameRequest();
            second.TrySetResult(!session.IsGateEnteredForTesting && Volatile.Read(ref first) > 0
                && request?.Generation == args.Generation && request?.Submission == args.SubmissionRevision);
        };
        session.Start();
        Assert.True(await second.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CurrentSession_PendingPanBurstKeepsOneMonitorAndPublishesLastCamera()
    {
        var view = HeadlessRenderTests.Viewport();
        await using var session = new MultiSourceMapSession(view);
        var source = new BlockingSource("a");
        BindOneBranch(session, source);
        session.Start();
        try
        {
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var branch = Assert.Single(session.BranchesForTesting);
            var submission = branch.CurrentSubmission;
            var latest = view;
            for (var i = 1; i <= 1000; i++)
            {
                var center = view.Camera.CenterWorld;
                latest = new ViewportSnapshot(new CameraState(new WorldXY(center.X + i * 0.000001, center.Y),
                    view.Camera.Zoom, 0, Insets.Zero), view.Metrics);
                session.SetViewport(latest);
                Assert.Same(submission, Assert.Single(session.BranchesForTesting).CurrentSubmission);
                Assert.Equal(1, session.LiveBranchMonitorCountForTesting);
            }
            source.Release.SetResult(true);
            using var frame = await AcquireAsync(session, f => f.IsComplete);
            Assert.Equal(latest, frame.Viewport);
            Assert.Equal(session.Generation, frame.Generation);
            Assert.Equal(session.SubmissionRevision, frame.SubmissionRevision);
            await session.DisposeAsync();
            Assert.Equal(0, session.LiveBranchMonitorCountForTesting);
            Assert.Equal(0, session.RetirementTaskCountForTesting);
        }
        finally { source.Release.TrySetResult(true); }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CurrentSession_PanReusesSymbolsAndScaleChangePublishesNewMetricsOnce()
    {
        var view = HeadlessRenderTests.Viewport();
        await using var session = new MultiSourceMapSession(view, enableRetainedTilePresentation: true);
        BindOneBranch(session, new MixedGeometrySource("a"), GlobalPointContext(true), new FoundGlyphResolver());
        session.Start();
        using var first = await AcquireAsync(session, f => f.IsComplete && f.LabelPlanForTesting.Placements.Count > 0);
        var branch = Assert.Single(session.BranchesForTesting);
        var work = branch.Coordinator.CaptureWorkDiagnostics(branch.Handle!)!;
        var tile = branch.Targets.First().Tile;
        using var lease = branch.Handle!.TryAcquire(tile).Lease!;
        using var original = lease.AcquireDrawPin();
        Assert.NotNull(original.Raw.PreparedSymbols);
        var center = view.Camera.CenterWorld;
        var pan = new CameraState(new WorldXY(center.X + 1, center.Y), view.Camera.Zoom, 0, Insets.Zero);
        session.SetViewport(new ViewportSnapshot(pan, view.Metrics));
        using var moved = await AcquireAsync(session, f => f.IsComplete);
        Assert.Equal(pan, moved.Viewport.Camera);
        Assert.True(moved.SubmissionRevision > first.SubmissionRevision);
        Assert.Same(branch, Assert.Single(session.BranchesForTesting));
        using var movedLease = branch.Handle!.TryAcquire(tile).Lease!;
        using var retained = movedLease.AcquireDrawPin();
        Assert.Same(original.Raw, retained.Raw);
        Assert.Same(original.Raw.PreparedSymbols, retained.Raw.PreparedSymbols);
        var after = branch.Coordinator.CaptureWorkDiagnostics(branch.Handle!)!;
        Assert.Equal(work.FetchStartCount, after.FetchStartCount);
        Assert.Equal(work.DecodeStartCount, after.DecodeStartCount);
        Assert.Equal(work.PrepareStartCount, after.PrepareStartCount);

        // Metrics are a generation boundary even when the same tiles remain visible.
        var scaled = new ViewportSnapshot(pan, new ViewportMetrics(view.Metrics.LogicalSize, 2));
        var changed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameInvalidated += (_, args) =>
        {
            if (args.SubmissionRevision > moved.SubmissionRevision) changed.TrySetResult(args.SubmissionRevision);
        };
        session.SetViewport(scaled);
        Assert.Equal(session.SubmissionRevision, await changed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        using var current = await AcquireAsync(session, f => f.IsComplete);
        Assert.Equal(scaled, current.Viewport);
        Assert.NotEmpty(current.LabelPlanForTesting.Placements);
        var scaledBranch = Assert.Single(session.BranchesForTesting);
        Assert.NotSame(branch, scaledBranch);
        session.SetViewport(new ViewportSnapshot(pan, scaled.Metrics));
        Assert.Equal(current.SubmissionRevision, session.SubmissionRevision);
        Assert.Same(scaledBranch, Assert.Single(session.BranchesForTesting));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CurrentSession_AssetSignalsReplanWithoutResubmissionAndRetiredSignalIsRejected()
    {
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        var callbacks = new List<Func<bool>>();
        session.RuntimeInvalidationCreatedForTesting = callbacks.Add;
        var context = TextAndIconContext();
        BindOneBranch(session, new MixedGeometrySource("a"), context, new FoundGlyphAndSpriteResolver());
        session.Start();
        using var first = await AcquireAsync(session, f => f.IsComplete && f.LabelPlanForTesting.Placements.Count > 0);
        await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
        var signal = Assert.Single(callbacks);
        var branch = Assert.Single(session.BranchesForTesting);
        var handle = branch.Handle!;
        var work = branch.Coordinator.CaptureWorkDiagnostics(handle)!;
        var tile = branch.Targets.First().Tile;
        using var lease = handle.TryAcquire(tile).Lease!;
        using var pin = lease.AcquireDrawPin();
        Assert.NotNull(pin.Raw.PreparedSymbols);
        var notices = new System.Collections.Concurrent.ConcurrentQueue<long>();
        session.FrameInvalidated += (_, args) => notices.Enqueue(args.SubmissionRevision);
        // The glyph and sprite managers share the same runtime invalidation callback.
        for (int i = 1; i <= 2; i++)
        {
            Assert.True(signal());
            await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
            Assert.Equal(i, notices.Count);
            Assert.All(notices, revision => Assert.Equal(first.SubmissionRevision, revision));
            using var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            Assert.Equal(first.Generation, frame.Generation);
            Assert.Equal(first.SubmissionRevision, frame.SubmissionRevision);
            Assert.NotSame(first.LabelPlanForTesting, frame.LabelPlanForTesting);
            Assert.NotEmpty(frame.LabelPlanForTesting.Placements);
            using var nextLease = handle.TryAcquire(tile).Lease!;
            using var next = nextLease.AcquireDrawPin();
            Assert.Same(pin.Raw, next.Raw);
            Assert.Same(pin.Raw.PreparedSymbols, next.Raw.PreparedSymbols);
            Assert.Same(handle, Assert.Single(session.BranchesForTesting).Handle);
            var now = branch.Coordinator.CaptureWorkDiagnostics(handle)!;
            Assert.Equal(work.FetchStartCount, now.FetchStartCount);
            Assert.Equal(work.DecodeStartCount, now.DecodeStartCount);
            Assert.Equal(work.PrepareStartCount, now.PrepareStartCount);
        }
        BindOneBranch(session, new RenamedSource("a"));
        using var replacement = await AcquireAsync(session, f => f.IsComplete);
        await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
        Assert.True(replacement.Generation > first.Generation);
        var baseline = notices.Count;
        Assert.False(signal());
        Assert.True(callbacks.Last()());
        await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
        Assert.Equal(baseline + 1, notices.Count);
        Assert.Equal(replacement.SubmissionRevision, notices.Last());
    }

    // Records cancellation but holds the fetch open until the test releases it.
    private sealed class HeldFetch : IMvtTileSource
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Task<MvtFetchResult>> _fetches = new();

        public MvtTileSourceDescriptor Descriptor { get; } = new("a", new TilePyramidSpec(0, 4, wrapX: true));
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task FetchCompletion => Task.WhenAll(_fetches);

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            var fetch = CompleteFetchAsync(tile, cancellationToken);
            _fetches.Enqueue(fetch);
            Started.TrySetResult();
            return new(fetch);
        }

        private async Task<MvtFetchResult> CompleteFetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            await Release.Task;
            return MvtFetchResult.FromNoData(tile, NoDataReason.Empty);
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentSession_DisposeCompletesWithCurrentOrStoppedFetchStillHeld(bool stop)
    {
        var timeout = TimeSpan.FromSeconds(5);
        var source = new HeldFetch();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        BindOneBranch(session, source);
        session.Start();
        try
        {
            await source.Started.Task.WaitAsync(timeout);
            if (stop)
            {
                session.Stop();
                Assert.Null(session.TryAcquireFrame());
                Assert.Empty(session.BranchesForTesting);
            }
            var dispose = session.DisposeAsync().AsTask();
            await source.Cancelled.Task.WaitAsync(timeout);
            await dispose.WaitAsync(timeout);
            Assert.Equal(0, session.RetirementTaskCountForTesting);
            Assert.Equal(0, session.LiveBranchMonitorCountForTesting);

            source.Release.SetResult();
            await source.FetchCompletion.WaitAsync(timeout);
            Assert.Throws<ObjectDisposedException>(() => session.TryAcquireFrame());
            Assert.Empty(session.BranchesForTesting);
            Assert.Equal(0, session.RetirementTaskCountForTesting);
            Assert.Equal(0, session.LiveBranchMonitorCountForTesting);
        }
        finally { source.Release.TrySetResult(); }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentSession_RebindingRetiresOutsideGateAndCapturedPixelsSurviveDispose(bool runtimeOnly)
    {
        var source = new RenamedSource("a");
        var context = PixelParityContext();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        BindOneBranch(session, source, context);
        session.Start();
        using var old = await AcquireAsync(session, f => f.IsComplete);
        var expected = RenderMultiSourceFramePixels(old);
        Assert.Contains(0xFF336699u, expected);
        var tiles = old.Items.Select(item =>
        {
            using var pin = item.Lease.AcquireDrawPin();
            return pin.Raw;
        }).ToArray();
        Assert.NotEmpty(tiles);
        var before = session.RuntimeForTesting;
        var branch = Assert.Single(session.BranchesForTesting);
        var reentered = false;
        session.RetirementCleanupStartedForTesting = () =>
            reentered = !session.IsGateEnteredForTesting && session.GetFrameRequest()?.Generation > old.Generation;
        var nextSource = runtimeOnly ? source : new RenamedSource("a");
        var identity = runtimeOnly ? branch.Binding.Identity : new CompositeSourceIdentity(Guid.NewGuid(), "a");
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()),
            [new(identity, nextSource)]);
        await session.RetirementTrackingCompletionForTesting!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(reentered);
        Assert.Equal(0, session.RetirementTaskCountForTesting);
        Assert.NotSame(before, session.RuntimeForTesting);
        Assert.NotSame(branch, Assert.Single(session.BranchesForTesting));
        using var next = await AcquireAsync(session, f => f.IsComplete);
        Assert.Equal(expected, RenderMultiSourceFramePixels(next));
        Assert.Equal(expected, RenderMultiSourceFramePixels(old));
        await session.DisposeAsync();
        Assert.Equal(expected, RenderMultiSourceFramePixels(old));
        Assert.All(tiles, t => Assert.False(t.IsDisposed));
        old.Dispose();
        Assert.Equal(1, old.DisposeCountForTesting);
        Assert.All(tiles, t => Assert.True(t.IsDisposed));
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CurrentSession_HeldMonitorCannotPublishAfterReplacementOrShutdown(bool shutdown, bool fault)
    {
        var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        var source = new BlockingSource("a");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var cleanup = new List<string>();
        var error = new InvalidOperationException("retirement");
        var delivered = new System.Collections.Concurrent.ConcurrentQueue<long>();
        try
        {
            BindOneBranch(session, source);
            session.FrameInvalidated += (_, e) => delivered.Enqueue(e.Generation);
            session.Start();
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var original = session.Generation;
            var monitor = session.BranchMonitoringCompletionForTesting;
            session.BeforeBranchMonitorAdmissionForTesting = generation =>
            {
                if (generation != original) return;
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("monitor release");
            };
            source.Release.SetResult(true);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
            delivered.Clear();
            if (shutdown)
            {
                if (fault)
                {
                    session.RetirementCleanupStartedForTesting = () => throw error;
                    session.RetirementCleanupObserverForTesting = cleanup.Add;
                    session.Stop();
                    await session.RetirementTrackingCompletionForTesting!.WaitAsync(TimeSpan.FromSeconds(5));
                }
                var dispose = session.DisposeAsync().AsTask();
                Assert.False(dispose.IsCompleted);
                release.Set();
                if (fault)
                {
                    for (int i = 0; i < 2; i++)
                    {
                        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                            session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
                        Assert.Same(error, thrown);
                    }
                    Assert.Single(cleanup, x => x == "branch-completed");
                    Assert.Single(cleanup, x => x == "runtime-completed");
                }
                else await dispose.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Empty(session.BranchesForTesting);
                Assert.Equal(0, session.LiveBranchMonitorCountForTesting);
                Assert.Equal(0, session.RetirementTaskCountForTesting);
                Assert.Empty(delivered);
            }
            else
            {
                BindOneBranch(session, new RenamedSource("a"));
                await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                release.Set();
                await monitor.WaitAsync(TimeSpan.FromSeconds(5));
                await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
                Assert.NotEmpty(delivered);
                Assert.All(delivered, generation => Assert.Equal(session.Generation, generation));
            }
        }
        finally
        {
            release.Set();
            source.Release.TrySetResult(true);
            try { await session.DisposeAsync(); }
            catch (InvalidOperationException ex) when (ReferenceEquals(ex, error)) { }
        }
    }
}
