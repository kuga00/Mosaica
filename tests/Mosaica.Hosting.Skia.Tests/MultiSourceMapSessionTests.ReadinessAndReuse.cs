using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

public sealed partial class MultiSourceMapSessionTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task CurrentSession_HeldNorthwestTileDefersCompletionAndCommitsCanonicalLabels()
    {
        // This viewport intersects four z3 tiles. The northwest tile is the one
        // withheld in the canonical three-to-four readiness fixture.
        var held = new TileId(3, 6, 2);
        TileId[] targets = [held, new(3, 6, 3), new(3, 7, 2), new(3, 7, 3)];
        var context = GlobalMixedLabelContext();

        for (var run = 0; run < 10; run++)
        {
            var source = new ControlledPointLineGeometrySource("a");
            var collector = new LabelPathDiagnosticCollector();
            var sink = new Sink();
            Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
            await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
            try
            {
                session.SetContent(context.Style, new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
                    [new(new CompositeSourceIdentity(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "a"), source)]);
                session.Start();
                await source.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var branch = Assert.Single(session.BranchesForTesting);
                Assert.Equal(targets, branch.Targets.Select(p => p.Tile).Distinct().OrderBy(t => t.X).ThenBy(t => t.Y));
                var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(branch.Handle);
                source.ReleaseExcept(held);
                foreach (var tile in targets.Where(tile => tile != held))
                    Assert.Equal(TileLoadOutcomeKind.Ready,
                        (await handle.WaitForOutcomeAsync(tile).AsTask().WaitAsync(TimeSpan.FromSeconds(10))).Kind);

                using (var partial = await AcquireAsync(session, f => f.LabelPlanForTesting.Placements.Count > 0))
                {
                    Assert.False(partial.IsComplete);
                    Assert.DoesNotContain(partial.Items, item => item.Placement.Tile == held);
                    Assert.Equal(1, source.UnfinishedReleaseCount);
                }

                source.Release(held);
                Assert.Equal(TileLoadOutcomeKind.Ready,
                    (await handle.WaitForOutcomeAsync(held).AsTask().WaitAsync(TimeSpan.FromSeconds(10))).Kind);
                using var frame = await AcquireCommittedMultiFrameAsync(session);
                var plan = frame.LabelPlanForTesting;
                Assert.True(frame.IsComplete);
                Assert.Equal(targets, frame.Items.Select(item => item.Placement.Tile).Distinct().OrderBy(t => t.X).ThenBy(t => t.Y));
                Assert.Equal(4, plan.Placements.Count(p => p.LineRepeatDisplayIdentity is null));
                Assert.Equal(new LinePhaseAttemptResult(8, LinePhaseAttemptOutcome.Committed), plan.LinePhaseAttempt);
                Assert.Equal(CanonicalLateEvents, NormalizeLinePlacementsForProbe(plan));

                var key = HostingFrameId.Create(frame.Generation, frame.SubmissionRevision,
                    frame.InvalidationSequence, frame.Viewport);
                Assert.Equal(key, frame.HostingFrame);
                _ = RenderMultiSourceFramePixels(frame);
                var bundle = Assert.Single(collector.GetExport().PresentationFrameBundles, bundle => bundle.HostingFrame == key);
                Assert.Equal(LabelPresentationTerminalReason.RenderCompleted, bundle.PresentationSnapshot.TerminalReason);
                var commands = bundle.PresentationSnapshot.Events
                    .Where(e => e.Stage == LabelDiagnosticStage.D8Command && e.Label is not null)
                    .Select(e => e.Label!.Value);
                Assert.Equal(plan.Placements.SelectMany(p => p.DiagnosticLabels), commands);
            }
            finally
            {
                source.ReleaseAll();
                Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
                collector.Retire();
            }
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentSession_RedrawKeepsPreparedWork(bool moveCamera)
    {
        var view = HeadlessRenderTests.Viewport();
        var source = new ReuseCountingSource(new MixedGeometrySource("a"));
        int decodes = 0;
        var options = new TileLoadCoordinatorOptions
        {
            Decoder = payload =>
            {
                Interlocked.Increment(ref decodes);
                return MvtDecoder.Decode(payload);
            },
        };
        await using var session = new MultiSourceMapSession(view, coordinatorOptions: options,
            enableRetainedTilePresentation: true);
        BindOneBranch(session, source, GlobalMixedLabelContext(), new FoundGlyphResolver());
        session.Start();
        using var first = await AcquireAsync(session, f => f.IsComplete && f.LabelPlanForTesting.Placements.Count > 0);
        var pixels = RenderMultiSourceFramePixels(first);
        Assert.Contains(0xFF336699u, pixels);

        var branch = Assert.Single(session.BranchesForTesting);
        var targets = branch.Targets.ToArray();
        var fetches = source.FetchCount;
        var decoded = Volatile.Read(ref decodes);
        var work = branch.Coordinator.CaptureWorkDiagnostics(branch.Handle!)!;
        var prepared = PreparedTiles(first);
        var symbols = CaptureReadinessPlacements(first.LabelPlanForTesting);
        Assert.True(fetches > 0);
        Assert.True(decoded > 0);
        Assert.True(work.PrepareStartCount > 0);

        var nextView = view;
        if (moveCamera)
        {
            var center = view.Camera.CenterWorld;
            var moved = new CameraState(new WorldXY(center.X + 1, center.Y), view.Camera.Zoom,
                view.Camera.BearingDegrees, view.Camera.PaddingLogical);
            nextView = new ViewportSnapshot(moved, view.Metrics);
            session.SetViewport(nextView);
        }
        else
        {
            var request = session.GetFrameRequest()!.Value;
            Assert.True(session.RetryFrameRequest(request.Generation, request.Submission, request.Sequence));
        }

        using var next = await AcquireAsync(session, f => f.IsComplete);
        var nextPixels = RenderMultiSourceFramePixels(next);

        Assert.Equal(fetches, source.FetchCount);
        Assert.Equal(decoded, Volatile.Read(ref decodes));
        var current = Assert.Single(session.BranchesForTesting);
        Assert.Same(branch, current);
        Assert.Equal(targets, current.Targets);
        var nextWork = current.Coordinator.CaptureWorkDiagnostics(current.Handle!)!;
        Assert.Equal(work.FetchStartCount, nextWork.FetchStartCount);
        Assert.Equal(work.DecodeStartCount, nextWork.DecodeStartCount);
        Assert.Equal(work.PrepareStartCount, nextWork.PrepareStartCount);
        Assert.Equal(nextView, next.Viewport);
        Assert.NotEqual(first.HostingFrame, next.HostingFrame);
        Assert.Contains(0xFF336699u, nextPixels);
        Assert.Equal(first.Items.Select(item => item.Key), next.Items.Select(item => item.Key));
        var nextPrepared = PreparedTiles(next);
        for (var index = 0; index < prepared.Length; index++)
            Assert.Same(prepared[index], nextPrepared[index]);

        var nextSymbols = CaptureReadinessPlacements(next.LabelPlanForTesting);
        Assert.Equal(symbols.Select(p => p.DiagnosticLabels), nextSymbols.Select(p => p.DiagnosticLabels));
        if (moveCamera)
        {
            Assert.True(next.SubmissionRevision > first.SubmissionRevision);
        }
        else
        {
            Assert.Equal(first.SubmissionRevision, next.SubmissionRevision);
            Assert.Equal(symbols, nextSymbols);
            Assert.Equal(pixels, nextPixels);
        }
    }

    private static SkiaPreparedTile[] PreparedTiles(MultiSourceMapFrame frame) =>
        frame.Items.Select(item =>
        {
            using var pin = item.Lease.AcquireDrawPin();
            return pin.Raw;
        }).ToArray();

    private sealed class ReuseCountingSource(IMvtTileSource inner) : IMvtTileSource
    {
        private int _fetches;

        public MvtTileSourceDescriptor Descriptor => inner.Descriptor;
        internal int FetchCount => Volatile.Read(ref _fetches);

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _fetches);
            return inner.FetchAsync(tile, cancellationToken);
        }
    }
}
