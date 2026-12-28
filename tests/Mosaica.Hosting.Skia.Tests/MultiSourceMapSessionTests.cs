using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Control;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.Rendering.Skia;
using SkiaSharp;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed partial class MultiSourceMapSessionTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task RequestedAcquisitionDoesNotConsumeAReplacementSubmission()
    {
        var viewport = HeadlessRenderTests.Viewport();
        var context = GlobalLineContext(singleSource: true);
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new LineGeometrySource("a"))]);
        session.Start();
        using var initial = await AcquireAsync(session, static frame => frame.IsComplete);
        var old = session.GetFrameRequest()!.Value;
        var moved = new ViewportSnapshot(new CameraState(new WorldXY(1, 0), viewport.Camera.Zoom,
            0, Insets.Zero), viewport.Metrics);
        session.SetViewport(moved);
        var runtime = session.RuntimeForTesting!;
        var permits = runtime.FramePermitGateAcquireCount;
        Assert.Null(session.TryAcquireRequestedFrame(old.Generation, old.Submission));
        Assert.Equal(permits, runtime.FramePermitGateAcquireCount);
        Assert.False(session.RetryFrameRequest(old.Generation, old.Submission, old.Sequence));
        using var current = await AcquireAsync(session, frame => frame.IsComplete && frame.Viewport == moved);
        Assert.NotEqual(initial.Generation, current.Generation);
        Assert.Equal(moved, current.Viewport);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldOnlyNotFoundRetainsRuntimeWithOverlappingReadyNewCoverage(bool oldOnlyNotFound)
    {
        var start = new ViewportSnapshot(new CameraState(new WorldXY(0, WebMercator.WorldExtentMeters / 8),
            3, 0, Insets.Zero), new ViewportMetrics(new SizeD(512, 128), 1));
        var moved = new ViewportSnapshot(new CameraState(
            new WorldXY(2 * WebMercator.WorldExtentMeters / 8, start.Camera.CenterWorld.Y),
            3, 0, Insets.Zero), start.Metrics);
        var source = new OneOldTileNotFoundSource();
        TileId[] Coverage(ViewportSnapshot v) => TileCoverage.ComputeNorthUp(v.Camera.CenterWorld,
            v.Camera.Zoom, v.Metrics, source.Descriptor.Pyramid).Select(p => p.Tile).Distinct().ToArray();
        var oldTargets = Coverage(start); var newTargets = Coverage(moved);
        var oldOnly = Assert.Single(oldTargets.Except(newTargets));
        Assert.NotEmpty(oldTargets.Intersect(newTargets));
        Assert.DoesNotContain(oldOnly, newTargets);
        source.Missing = oldOnlyNotFound ? oldOnly : null;
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{"a":{"type":"vector","tiles":["x"]}},
            "layers":[{"id":"land","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}}]}
            """), new StyleBaseLocation("base"));
        await using var session = new MultiSourceMapSession(start, enableRetainedTilePresentation: true);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), source)]);
        session.Start();
        var oldBranch = Assert.Single(session.BranchesForTesting);
        async Task AssertTargets(SourceTileBranch branch, TileId[] targets, TileId? missing)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (true)
            {
                var outcomes = new List<(TileId Tile, TileLoadOutcome Outcome)>();
                foreach (var tile in targets)
                {
                    var acquired = branch.CurrentSubmission.Handle!.TryAcquire(tile);
                    try { outcomes.Add((tile, acquired.Outcome)); }
                    finally { acquired.Lease?.Dispose(); }
                }
                if (outcomes.All(x => x.Outcome.IsTerminal))
                {
                    Assert.All(outcomes, x =>
                    {
                        Assert.Equal(missing == x.Tile ? TileLoadOutcomeKind.NoData : TileLoadOutcomeKind.Ready, x.Outcome.Kind);
                        if (missing == x.Tile) Assert.Equal(NoDataReason.NotFound, x.Outcome.NoDataReason);
                    });
                    return;
                }
                if (DateTime.UtcNow > deadline) throw new TimeoutException("terminal target fixture");
                await Task.Delay(10);
            }
        }
        await AssertTargets(oldBranch, oldTargets, source.Missing);
        using var oldFrame = await AcquireAsync(session, f => f.IsComplete && f.Viewport == start);
        var originalPixels = RenderBufferedFrame(oldFrame, explicitSrgb: false);
        var oldRuntime = session.RuntimeForTesting;
        var oldCoordinator = oldBranch.Coordinator;
        var beforeWork = oldCoordinator.CaptureWorkDiagnostics(oldBranch.CurrentSubmission.Handle!)!;
        var beforeFetches = source.Fetches.ToArray();
        Assert.Equal(oldTargets.OrderBy(t => t.X).ThenBy(t => t.Y), beforeFetches.Distinct().OrderBy(t => t.X).ThenBy(t => t.Y));
        source.Blocked = Assert.Single(newTargets.Except(oldTargets));
        session.SetViewport(moved);
        var newBranch = Assert.Single(session.BranchesForTesting);
        Assert.Same(oldRuntime, session.RuntimeForTesting);
        Assert.Same(oldBranch, newBranch);
        Assert.Same(oldCoordinator, newBranch.Coordinator);
        Assert.Equal(newTargets.OrderBy(t => t.X).ThenBy(t => t.Y),
            newBranch.CurrentSubmission.Targets.Select(p => p.Tile).Distinct().OrderBy(t => t.X).ThenBy(t => t.Y));
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (var pending = await AcquireAsync(session, f => f.Viewport == moved))
            Assert.False(pending.IsComplete);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expectedGeneration = session.Generation;
        var expectedRevision = session.SubmissionRevision;
        bool IsCurrentNotification(MultiSourceFrameInvalidatedEventArgs args) =>
            args.Generation == expectedGeneration && args.SubmissionRevision == expectedRevision;
        Assert.False(IsCurrentNotification(new(expectedGeneration - 1, expectedRevision, 0)));
        Assert.False(IsCurrentNotification(new(expectedGeneration, expectedRevision - 1, 0)));
        Assert.True(IsCurrentNotification(new(expectedGeneration, expectedRevision, 0)));
        session.FrameInvalidated += (_, args) =>
        {
            if (!IsCurrentNotification(args)) return;
            var outcome = newBranch.CurrentSubmission.Handle!.TryAcquire(source.Blocked.Value);
            try { if (outcome.IsReady) notified.TrySetResult(); }
            finally { outcome.Lease?.Dispose(); }
        };
        source.Release.TrySetResult(true);
        await notified.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await AssertTargets(newBranch, newTargets, null);
        using var newFrame = await AcquireAsync(session, f => f.IsComplete && f.Viewport == moved);
        Assert.True(newFrame.IsComplete);
        var afterWork = newBranch.Coordinator.CaptureWorkDiagnostics(newBranch.CurrentSubmission.Handle!)!;
        var sameCoordinator = ReferenceEquals(oldCoordinator, newBranch.Coordinator);
        Assert.Equal(1, afterWork.FetchStartCount - beforeWork.FetchStartCount);
        Assert.Equal(1, afterWork.DecodeStartCount - beforeWork.DecodeStartCount);
        Assert.Equal(1, afterWork.PrepareStartCount - beforeWork.PrepareStartCount);
        Console.WriteLine($"NotFound={oldOnlyNotFound}; retained={sameCoordinator}; "
            + $"pan fetch/decode/prepare starts={afterWork.FetchStartCount - (sameCoordinator ? beforeWork.FetchStartCount : 0)}/"
            + $"{afterWork.DecodeStartCount - (sameCoordinator ? beforeWork.DecodeStartCount : 0)}/"
            + $"{afterWork.PrepareStartCount - (sameCoordinator ? beforeWork.PrepareStartCount : 0)}; "
            + $"fake fetch calls={source.Fetches.Count - beforeFetches.Length}");
        Assert.Equal(start, oldFrame.Viewport);
        var oldPixels = RenderBufferedFrame(oldFrame, explicitSrgb: false);
        Assert.Equal(originalPixels, oldPixels);
        var newPixels = RenderBufferedFrame(newFrame, explicitSrgb: false);
        Assert.Contains(oldPixels, pixel => pixel == 0xffff0000);
        Assert.Contains(newPixels, pixel => pixel == 0xffff0000);
        Assert.Equal(oldPixels, RenderBufferedFrame(oldFrame, explicitSrgb: false));
        Assert.All(source.Fetches, tile => Assert.Contains(tile, oldTargets.Union(newTargets)));
        // Fetch calls belong to this fake source, not an HTTP or timing measurement.
        Assert.True(source.Fetches.Count >= beforeFetches.Length);
    }

    private sealed class OneOldTileNotFoundSource : IMvtTileSource
    {
        private readonly RenamedSource inner = new("a");
        internal TileId? Missing;
        internal NoDataReason MissingReason = NoDataReason.NotFound;
        internal TileId? Blocked;
        internal TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ConcurrentQueue<TileId> Fetches { get; } = new();
        public MvtTileSourceDescriptor Descriptor => inner.Descriptor;
        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken token)
        {
            Fetches.Enqueue(tile);
            if (Blocked == tile)
            {
                Started.TrySetResult(true);
                await Release.Task.WaitAsync(token);
            }
            return Missing == tile
                ? MvtFetchResult.FromNoData(tile, MissingReason)
                : await inner.FetchAsync(tile, token);
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RetentionStillRejectsRequiredMissingOrOldEmpty(bool differentWrap, bool oldEmpty)
    {
        var start = new ViewportSnapshot(new CameraState(new WorldXY(0, WebMercator.WorldExtentMeters / 8),
            3, 0, Insets.Zero), new ViewportMetrics(new SizeD(512, 128), 1));
        var moved = new ViewportSnapshot(new CameraState(new WorldXY(
            differentWrap ? 2 * WebMercator.WorldExtentMeters : 2 * WebMercator.WorldExtentMeters / 8,
            start.Camera.CenterWorld.Y), 3, 0, Insets.Zero), start.Metrics);
        var source = new OneOldTileNotFoundSource();
        var oldCoverage = TileCoverage.ComputeNorthUp(start.Camera.CenterWorld, 3, start.Metrics, source.Descriptor.Pyramid).ToArray();
        var newCoverage = TileCoverage.ComputeNorthUp(moved.Camera.CenterWorld, 3, moved.Metrics, source.Descriptor.Pyramid).ToArray();
        source.Missing = oldEmpty
            ? Assert.Single(oldCoverage.Select(p => p.Tile).Except(newCoverage.Select(p => p.Tile)))
            : oldCoverage.Select(p => p.Tile).Intersect(newCoverage.Select(p => p.Tile)).First();
        source.MissingReason = oldEmpty ? NoDataReason.Empty : NoDataReason.NotFound;
        if (differentWrap)
        {
            var oldPlacement = oldCoverage.First(p => p.Tile == source.Missing);
            Assert.Contains(newCoverage, p => p.Tile == source.Missing && p.Wrap != oldPlacement.Wrap);
        }
        var (style, binding) = SingleStyle();
        await using var session = new MultiSourceMapSession(start, enableRetainedTilePresentation: true);
        session.SetContent(style, binding, [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), source)]);
        session.Start();
        using var before = await AcquireAsync(session, f => f.IsComplete);
        var oldBranch = Assert.Single(session.BranchesForTesting);
        var acquired = oldBranch.CurrentSubmission.Handle!.TryAcquire(source.Missing.Value);
        try
        {
            Assert.Equal(TileLoadOutcomeKind.NoData, acquired.Outcome.Kind);
            Assert.Equal(source.MissingReason, acquired.Outcome.NoDataReason);
        }
        finally { acquired.Lease?.Dispose(); }
        var runtime = session.RuntimeForTesting;
        session.SetViewport(moved);
        Assert.NotSame(runtime, session.RuntimeForTesting);
        Assert.NotSame(oldBranch, Assert.Single(session.BranchesForTesting));
        using var after = await AcquireAsync(session, f => f.IsComplete && f.Viewport == moved);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task BackgroundWhileBranchPendingRemainsIncompleteThenCompletes()
    {
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{"a":{"type":"vector","tiles":["x"]}},
            "layers":[{"id":"bg","type":"background","paint":{"background-color":"#00ff00"}},
            {"id":"land","type":"fill","source":"a","source-layer":"land"}]}
            """), new StyleBaseLocation("base"));
        var source = new BlockingSource("a");
        var viewport = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(32, 32), 1));
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), source)]);
        session.Start();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var pending = await AcquireAsync(session, frame => !frame.IsComplete);
        Assert.False(pending!.IsComplete);
        Assert.Empty(pending.Items);
        using var surface = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        surface.Canvas.Clear(SKColors.Transparent);
        pending.Render(surface);
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = SKBitmap.FromImage(image);
        Assert.Equal(SKColors.Lime, pixels.GetPixel(16, 16));
        source.Release.TrySetResult(true);
        using var complete = await AcquireAsync(session, frame => frame.IsComplete);
        Assert.True(complete.IsComplete);
        Assert.False(pending.IsComplete); // A captured partial frame never mutates.
    }

    private const int RequiredReadinessRepetitions = 10;

    [Trait("Category", "E2E")]
    [Fact]
    public async Task OptInPanKeepsRuntimeWhilePendingGlyphUsesLatestViewport()
    {
        var start = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        var context = GlobalMixedLabelContext(); var resolver = new BlockingResolver();
        await using var session = new MultiSourceMapSession(start, enableRetainedTilePresentation: true);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        using var partial = await AcquireAsync(session, f => !f.IsComplete && f.Items.Count > 0);
        await resolver.GlyphStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var runtime = session.RuntimeForTesting;
        var branch = Assert.Single(session.BranchesForTesting);
        // A quarter logical pixel pan; canonical tile and zoom remain unchanged.
        var meters = 2 * WebMercator.WorldExtentMeters / 512;
        var moved = new ViewportSnapshot(new CameraState(new WorldXY(.25 * meters, 0), 0, 0, Insets.Zero), start.Metrics);
        session.SetViewport(moved);
        Assert.Same(runtime, session.RuntimeForTesting);
        Assert.Same(branch, Assert.Single(session.BranchesForTesting));
        resolver.ReleaseGlyph.TrySetResult(StyleAssetResult.FromFound(GlyphPbf(65, 66)));
        using var final = await AcquireAsync(session, f => f.IsComplete && f.Viewport == moved && f.LabelPlanForTesting.Placements.Count > 0);
        Assert.Contains(final.LabelPlanForTesting.Placements, p => Math.Abs(p.ScreenPosition.X - 127.75) < 1e-6);
        using var g = SkiaRenderSurface.CreateOwned(moved.Metrics);
        using var l = SkiaRenderSurface.CreateOwned(moved.Metrics);
        g.Canvas.Clear(SKColors.Transparent); l.Canvas.Clear(SKColors.Transparent);
        final.RenderSeparated(g, l);
        using var image = l.OwnedSurface!.Snapshot(); using var pixels = SKBitmap.FromImage(image);
        Assert.Contains(pixels.Pixels, p => p.Alpha > 0);
        Assert.Equal(start, partial.Viewport);
        Assert.False(partial.IsComplete);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task OptInLinePanRetiresOldPhaseAndRejectsStaleBuild()
    {
        var start = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        var context = GlobalLineContext(singleSource: true);
        await using var session = new MultiSourceMapSession(start, enableRetainedTilePresentation: true);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new LineGeometrySource("a"))]);
        session.Start();
        // Asset readiness can precede line-phase admission when an invalidation arrives mid-build.
        using var old = await AcquireAsync(session, f => f.IsComplete
            && f.LabelPlanForTesting.Placements.Count > 0
            && session.CurrentLinePhaseTokenForTesting is not null);
        var token = Assert.IsType<LinePhasePresentationToken>(session.CurrentLinePhaseTokenForTesting);
        var runtime = session.RuntimeForTesting;
        var branch = Assert.Single(session.BranchesForTesting);
        var meters = 2 * WebMercator.WorldExtentMeters / 512;
        ViewportSnapshot At(double dx) => new(new CameraState(new WorldXY(dx * meters, 0), 0, 0, Insets.Zero), start.Metrics);
        session.SetViewport(At(.25));
        Assert.Same(runtime, session.RuntimeForTesting);
        Assert.Same(branch, Assert.Single(session.BranchesForTesting));
        var invoked = false;
        session.BeforeCompositePointPlanForTesting = () =>
        {
            if (invoked) return;
            invoked = true;
            session.SetViewport(At(.5));
        };
        try { Assert.Null(session.TryAcquireFrame()); }
        finally { session.BeforeCompositePointPlanForTesting = null; }
        Assert.True(invoked);
        using var current = await AcquireAsync(session, f => f.IsComplete && f.Viewport == At(.5)
            && f.LabelPlanForTesting.Placements.Count > 0
            && session.CurrentLinePhaseTokenForTesting is not null);
        Assert.NotSame(token, session.CurrentLinePhaseTokenForTesting);
        Assert.NotSame(old.LabelPlanForTesting, current.LabelPlanForTesting);
        Assert.Equal(start, old.Viewport);
        old.Dispose();
        Assert.True(old.LabelPlanForTesting.IsDisposed);
        await token.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, token.BuildPermitCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetainedGeometryRendersWhileGlyphsArePendingWithoutCompletingFrame()
    {
        var viewport = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        var context = GlobalMixedLabelContext();
        var resolver = new BlockingResolver();
        await using var session = new MultiSourceMapSession(viewport, enableRetainedTilePresentation: true);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        using var partial = await AcquireAsync(session, static f => !f.IsComplete && f.Items.Count > 0);
        await resolver.GlyphStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(partial.LabelPlanForTesting.Placements);
        var tileContext = session.TileLayerContextForTesting!;
        using var beforeGeometry = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        using var beforeLabels = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        Render(partial, beforeGeometry, beforeLabels);
        Assert.Equal((1L, 0L), tileContext.PathCountsForTesting);
        var generated = tileContext.DiagnosticsForTesting.GeneratedImages;
        Assert.True(generated > 0);
        using (var image = beforeLabels.OwnedSurface!.Snapshot())
        using (var pixels = SKBitmap.FromImage(image)) Assert.All(pixels.Pixels, pixel => Assert.Equal(0, pixel.Alpha));
        resolver.ReleaseGlyph.TrySetResult(StyleAssetResult.FromFound(GlyphPbf(65, 66)));
        using var final = await AcquireAsync(session, static f => f.IsComplete && f.LabelPlanForTesting.Placements.Count > 0);
        using var finalGeometry = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        using var finalLabels = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        Render(final, finalGeometry, finalLabels);
        Assert.Equal((2L, 0L), tileContext.PathCountsForTesting);
        Assert.Equal(generated, tileContext.DiagnosticsForTesting.GeneratedImages);
        Assert.False(partial.IsComplete);
        using var bi = beforeGeometry.OwnedSurface!.Snapshot();
        using var bp = SKBitmap.FromImage(bi);
        using var fi = finalGeometry.OwnedSurface!.Snapshot();
        using var fp = SKBitmap.FromImage(fi);
        Assert.Equal(new SKColor(51, 102, 153), bp.GetPixel(32, 32));
        Assert.Equal(bp.Pixels, fp.Pixels);
        using var li = finalLabels.OwnedSurface!.Snapshot();
        using var lp = SKBitmap.FromImage(li);
        Assert.Contains(lp.Pixels, pixel => pixel.Alpha > 0);

        static void Render(MultiSourceMapFrame frame, SkiaRenderSurface geometry, SkiaRenderSurface labels)
        {
            geometry.Canvas.Clear(SKColors.Transparent);
            labels.Canvas.Clear(SKColors.Transparent);
            frame.RenderSeparated(geometry, labels);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task SeparatedRetainedGeometryKeepsRealLabelsIdenticalToLegacyAndRecoversFromLabelFault()
    {
        var context = GlobalMixedLabelContext();
        var viewport = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        var source = new MixedGeometrySource("a");
        var binding = new MultiSourceBranchBinding(new CompositeSourceIdentity(Guid.NewGuid(), "a"), source);
        await using var legacy = new MultiSourceMapSession(viewport);
        await using var retained = new MultiSourceMapSession(viewport, enableRetainedTilePresentation: true);
        var queue = new RecordingR0Queue();
        foreach (var session in new[] { legacy, retained })
        {
            session.SetContent(context.Style, new StyleRuntimeBinding(context, new FoundGlyphResolver()), [binding]);
            session.StartWithCorrelation(CreateSubmissionCorrelation(queue));
        }
        using var oldFrame = await AcquireAsync(legacy, static f => f.IsComplete && f.Items.Count > 0 && f.LabelPlanForTesting.Placements.Count > 0);
        using var newFrame = await AcquireAsync(retained, static f => f.IsComplete && f.Items.Count > 0 && f.LabelPlanForTesting.Placements.Count > 0);
        Assert.Equal(CaptureReadinessPlacements(oldFrame.LabelPlanForTesting), CaptureReadinessPlacements(newFrame.LabelPlanForTesting));
        using var oldGeometry = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        using var oldLabels = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        using var newGeometry = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        using var newLabels = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        Render(oldFrame, oldGeometry, oldLabels);
        Render(newFrame, newGeometry, newLabels);
        var tileContext = retained.TileLayerContextForTesting!;
        Assert.Equal((1L, 0L), tileContext.PathCountsForTesting);
        var generated = tileContext.DiagnosticsForTesting.GeneratedImages;
        Assert.True(generated > 0);
        using var oldLabelImage = oldLabels.OwnedSurface!.Snapshot();
        using var oldLabelPixels = SKBitmap.FromImage(oldLabelImage);
        using var labelImage = newLabels.OwnedSurface!.Snapshot();
        using var labelPixels = SKBitmap.FromImage(labelImage);
        Assert.Equal(oldLabelPixels.Pixels, labelPixels.Pixels);
        Assert.Contains(labelPixels.Pixels, pixel => pixel.Alpha > 0);
        using var geometryImage = newGeometry.OwnedSurface!.Snapshot();
        using var geometryPixels = SKBitmap.FromImage(geometryImage);
        Assert.Equal(new SKColor(51, 102, 153), geometryPixels.GetPixel(32, 32));
        // Wherever a label is visible, the underlying interior polygon remains
        // its independently known color, rather than containing baked text.
        var checkedLabelPixels = 0;
        for (var y = 4; y < 252; y++)
        for (var x = 4; x < 252; x++)
            if (labelPixels.GetPixel(x, y).Alpha > 0)
            {
                Assert.Equal(new SKColor(51, 102, 153), geometryPixels.GetPixel(x, y));
                checkedLabelPixels++;
            }
        Assert.True(checkedLabelPixels > 0);
        Render(newFrame, newGeometry, newLabels);
        Assert.Equal(generated, tileContext.DiagnosticsForTesting.GeneratedImages);
        using (var combined = SkiaRenderSurface.CreateOwned(viewport.Metrics))
        {
            combined.Canvas.Clear(SKColors.Transparent);
            var before = tileContext.PathCountsForTesting.Admitted;
            newFrame.Render(combined);
            Assert.Equal(before + 1, tileContext.PathCountsForTesting.Admitted);
            Assert.Equal(0, tileContext.PathCountsForTesting.Fallback);
            Assert.Equal(generated, tileContext.DiagnosticsForTesting.GeneratedImages);
            using var combinedImage = combined.OwnedSurface!.Snapshot();
            using var combinedPixels = SKBitmap.FromImage(combinedImage);
            Assert.Contains(combinedPixels.Pixels, pixel => pixel.Alpha > 0 && pixel != new SKColor(51, 102, 153));
        }

        var failure = new InvalidOperationException("retained real label draw fault");
        var beforeFaults = queue.Events.Count(e => e.Kind == R0InternalEventKind.DrawFault);
        var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
        try
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = stage => { if (stage == "DrawLabels") throw failure; };
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => Render(newFrame, newGeometry, newLabels)));
        }
        finally { MultiSourceMapFrame.RenderStageObserverForTesting = previous; }
        Assert.Equal(beforeFaults + 1, queue.Events.Count(e => e.Kind == R0InternalEventKind.DrawFault));
        var moved = new ViewportSnapshot(new CameraState(new WorldXY(100, 0), 0, 0, Insets.Zero), viewport.Metrics);
        retained.SetViewport(moved);
        using var next = await AcquireAsync(retained, static f => f.IsComplete && f.LabelPlanForTesting.Placements.Count > 0);
        var admitted = tileContext.PathCountsForTesting.Admitted;
        using var nextGeometry = SkiaRenderSurface.CreateOwned(moved.Metrics);
        using var nextLabels = SkiaRenderSurface.CreateOwned(moved.Metrics);
        Render(next, nextGeometry, nextLabels);
        Assert.Equal(admitted + 1, tileContext.PathCountsForTesting.Admitted);
        Assert.Equal(0, tileContext.PathCountsForTesting.Fallback);
        Assert.Empty(queue.ProducerFailures);

        static void Render(MultiSourceMapFrame frame, SkiaRenderSurface geometry, SkiaRenderSurface labels)
        {
            geometry.Canvas.Clear(SKColors.Transparent);
            labels.Canvas.Clear(SKColors.Transparent);
            frame.RenderSeparated(geometry, labels);
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(81, 79, 1.75)]
    [InlineData(80, 76, 1.75)]
    [InlineData(81, 79, 1)]
    public async Task SeparatedTargetsUseOwnedCeilingDimensionsAndRejectEitherWrongSide(
        int logicalWidth, int logicalHeight, double dpi)
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(logicalWidth, logicalHeight), dpi));
        var context = PixelParityContext();
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        using var frame = await AcquireAsync(session, static candidate => candidate.IsComplete && candidate.Items.Count > 0);
        var width = (int)Math.Ceiling(logicalWidth * dpi);
        var height = (int)Math.Ceiling(logicalHeight * dpi);
        using var geometry = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        using var labels = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        Assert.Equal(new SizeD(width, height), geometry.BackingSize);
        foreach (var (badWidth, badHeight) in new[]
            { (width - 1, height), (width + 1, height), (width, height - 1), (width, height + 1), (width - 1, height - 1) })
        {
            using var wrong = SkiaRenderSurface.CreateOwned(badWidth, badHeight);
            Assert.Throws<ArgumentException>(() => frame.RenderSeparated(geometry, wrong));
            Assert.Throws<ArgumentException>(() => frame.RenderSeparated(wrong, labels));
        }
        geometry.Canvas.Clear(SKColors.Transparent);
        labels.Canvas.Clear(SKColors.Transparent);
        frame.RenderSeparated(geometry, labels);
        Assert.False(geometry.IsFrameActive);
        Assert.False(labels.IsFrameActive);
        using var pixels = geometry.OwnedSurface!.PeekPixels();
        Assert.Equal(width, pixels.Width);
        Assert.Equal(height, pixels.Height);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(null, false)]
    [InlineData("BeginFrame", false)]
    [InlineData("DrawTileLayerSlice", false)]
    [InlineData("DrawTileLayerSlice", true)]
    [InlineData("DrawLabels", false)]
    [InlineData("DisposeInRender", false)]
    public async Task R0_C1_StageTimingCapturesReachedStagesAndKeepsPrimaryAndLifetime(
        string? faultStage, bool canonicalFallback)
    {
        var context = GlobalMixedLabelContext();
        var queue = new RecordingR0Queue();
        using var refusedCache = canonicalFallback ? new GeometryRasterCache(0, maximumBytes: 0) : null;
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport(),
            geometryRasterCacheForTesting: refusedCache);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.StartWithCorrelation(CreateSubmissionCorrelation(queue));
        using var frame = await AcquireAsync(session, static f => f.IsComplete && f.LabelPlanForTesting.Placements.Count > 0);
        var count = frame.LabelPlanForTesting.Placements.Count;
        var expected = new InvalidOperationException("primary draw failure");
        var oldStage = MultiSourceMapFrame.RenderStageObserverForTesting;
        var oldLayer = SkiaTileRenderer.LayerDrawObserverForTesting;
        var oldPath = MultiSourceMapFrame.GeometryRasterPathObserverForTesting;
        var paths = new List<string>();
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = paths.Add;
        SkiaTileRenderer.LayerDrawObserverForTesting = _ =>
        {
            if (faultStage == "DrawTileLayerSlice") throw expected;
        };
        MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
        {
            if (faultStage == "DisposeInRender" && stage == "DrawLabels") frame.Dispose();
            if (stage == faultStage && faultStage != "DrawTileLayerSlice") throw expected;
        };
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            if (faultStage is null or "DisposeInRender") frame.Render(surface);
            else Assert.Same(expected, Assert.Throws<InvalidOperationException>(() => frame.Render(surface)));
            Assert.False(surface.IsFrameActive);
        }
        finally
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = oldStage;
            SkiaTileRenderer.LayerDrawObserverForTesting = oldLayer;
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = oldPath;
        }
        if (faultStage == "DrawTileLayerSlice")
            Assert.Equal(canonicalFallback ? new[] { "Miss", "BuildRefused" } : new[] { "Miss" }, paths);
        var terminal = Assert.Single(queue.Events, e => e.Kind is R0InternalEventKind.DrawFault or R0InternalEventKind.SkiaDrawCompleted);
        var timing = Assert.IsType<R0RenderTiming>(terminal.RenderTiming);
        Assert.All(queue.Events.Where(e => e != terminal), e => Assert.Null(e.RenderTiming));
        Assert.Equal(frame.HostingFrame, terminal.HostingFrame);
        Assert.Equal(frame.IsComplete, timing.IsComplete);
        Assert.Equal(frame.Items.Count, timing.GeometrySliceCount);
        Assert.Equal(count, timing.LabelPlacementCount);
        Assert.NotNull(timing.BeginFrameTicks);
        Assert.NotNull(timing.TerminalTicks);
        Assert.Equal(faultStage is not (null or "DisposeInRender"), timing.Fault);
        Assert.Equal(faultStage == "BeginFrame" ? null : false, timing.NoOp);
        Assert.Equal(faultStage != "BeginFrame", timing.GeometryTicks.HasValue);
        Assert.True(timing.GeometryTimingValid);
        var reachedSlices = faultStage is "BeginFrame" or "DrawTileLayerSlice" ? 0 : frame.Items.Count;
        // The renderer fault occurs inside preparation, so that slice must still be cleaned up.
        var preparedSlices = faultStage == "DrawTileLayerSlice" ? 1 : reachedSlices;
        Assert.Equal(preparedSlices, timing.GeometryPrepareCount);
        Assert.Equal(reachedSlices, timing.GeometryDrawCount);
        Assert.Equal(preparedSlices, timing.GeometryCleanupCount);
        Assert.Equal(preparedSlices > 0, timing.GeometryPrepareTicks.HasValue);
        Assert.Equal(reachedSlices > 0, timing.GeometryDrawTicks.HasValue);
        Assert.Equal(preparedSlices > 0, timing.GeometryCleanupTicks.HasValue);
        Assert.True(timing.GeometryTicks.GetValueOrDefault() >= timing.GeometryPrepareTicks.GetValueOrDefault()
            + timing.GeometryDrawTicks.GetValueOrDefault() + timing.GeometryCleanupTicks.GetValueOrDefault());
        Assert.Equal(faultStage is not ("BeginFrame" or "DrawTileLayerSlice"), timing.LabelsTicks.HasValue);
        Assert.True(timing.TotalTicks >= timing.BeginFrameTicks.GetValueOrDefault()
            + timing.GeometryTicks.GetValueOrDefault() + timing.LabelsTicks.GetValueOrDefault()
            + timing.TerminalTicks.GetValueOrDefault());
        var eventsBeforeDispose = queue.Events.Count;
        frame.Dispose();
        Assert.Equal(eventsBeforeDispose, queue.Events.Count);
        Assert.Equal(1, frame.DisposeCountForTesting);
        Assert.True(frame.LabelPlanForTesting.IsDisposed);
        Assert.Empty(queue.ProducerFailures);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R0_C1_GeometryOnlyAndThrowingCollectorDoNotChangeRendering(bool throwOnWrite)
    {
        var context = PixelParityContext();
        var queue = new RecordingR0Queue(throwOnWrite: throwOnWrite);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.StartWithCorrelation(CreateSubmissionCorrelation(queue));
        using var frame = await AcquireAsync(session, static f => f.IsComplete && f.Items.Count > 0);
        var pixels = RenderMultiSourceFramePixels(frame);
        Assert.Contains(pixels, static pixel => pixel != 0);
        if (throwOnWrite)
        {
            Assert.NotEmpty(queue.ProducerFailures);
            Assert.Empty(queue.Events);
        }
        else
        {
            var timing = Assert.IsType<R0RenderTiming>(Assert.Single(queue.Events,
                e => e.Kind == R0InternalEventKind.SkiaDrawCompleted).RenderTiming);
            Assert.True(timing.GeometrySliceCount > 0);
            Assert.Equal(0, timing.LabelPlacementCount);
            Assert.NotNull(timing.LabelsTicks);
            Assert.False(timing.Fault);
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.75)]
    public async Task E2b_SessionReusesGeometryAcrossLabelOnlyFrameAndDrawsLatestLabels(double deviceScale)
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, new Insets(4, 3, 2, 1)),
            new ViewportMetrics(new SizeD(160, 120), deviceScale));
        var context = GlobalMixedLabelContext();
        var resolver = new BlockingResolver();
        var queue = new RecordingR0Queue();
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.StartWithCorrelation(CreateSubmissionCorrelation(queue));
        await WaitForAllBranchOutcomesAsync(session);

        using var first = await AcquireAsync(session, static candidate =>
            !candidate.IsComplete && candidate.Items.Count > 0
            && candidate.LabelPlanForTesting.Placements.Count == 0);
        await resolver.GlyphStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var firstKeyItems = first.Items.Select(static item => item.Key).ToArray();
        Assert.True(first.SubmissionRevision > 0);
        Assert.Empty(first.LabelPlanForTesting.Placements);

        var firstPaths = new List<string>();
        var firstDraws = new List<string>();
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = firstPaths.Add;
        SkiaTileRenderer.LayerDrawObserverForTesting = firstDraws.Add;
        try
        {
            _ = RenderBufferedFrame(first, explicitSrgb: true);
        }
        finally
        {
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
        }

        Assert.Equal(new[] { "Miss", "Composite", "Published" }, firstPaths);
        Assert.Equal(first.Items.Count, firstDraws.Count);
        var missTiming = Assert.IsType<R0RenderTiming>(queue.Events.Last(
            static item => item.Kind == R0InternalEventKind.SkiaDrawCompleted).RenderTiming);
        Assert.True(missTiming.GeometryTimingValid);
        Assert.Equal(first.Items.Count, missTiming.GeometryPrepareCount);
        Assert.Equal(first.Items.Count, missTiming.GeometryDrawCount);
        Assert.Equal(first.Items.Count, missTiming.GeometryCleanupCount);
        Assert.NotNull(missTiming.GeometryTicks);
        Assert.NotNull(missTiming.GeometryPrepareTicks);
        Assert.NotNull(missTiming.GeometryDrawTicks);
        Assert.NotNull(missTiming.GeometryCleanupTicks);
        Assert.True(missTiming.GeometryTicks!.Value >= missTiming.GeometryPrepareTicks!.Value
            + missTiming.GeometryDrawTicks!.Value + missTiming.GeometryCleanupTicks!.Value);
        var geometryBytes = checked((long)Math.Ceiling(viewport.Metrics.PhysicalSize.Width)
            * (long)Math.Ceiling(viewport.Metrics.PhysicalSize.Height) * 4);
        Assert.Equal((1, 0, 0, geometryBytes), session.GeometryRasterCacheForTesting.Snapshot);

        resolver.ReleaseGlyph.TrySetResult(StyleAssetResult.FromFound(GlyphPbf(65, 66)));
        using var second = await AcquireAsync(session, candidate =>
            candidate.IsComplete && candidate.Items.Count == first.Items.Count
            && candidate.LabelPlanForTesting.Placements.Count > 0
            && candidate.SubmissionRevision == first.SubmissionRevision
            && candidate.InvalidationSequence > first.InvalidationSequence);
        Assert.NotSame(first.LabelPlanForTesting, second.LabelPlanForTesting);
        Assert.Equal(firstKeyItems, second.Items.Select(static item => item.Key).ToArray());
        Assert.Equal(first.Generation, second.Generation);
        Assert.Equal(first.SubmissionRevision, second.SubmissionRevision);
        Assert.True(second.InvalidationSequence > first.InvalidationSequence);
        Assert.NotEmpty(second.LabelPlanForTesting.Placements);

        var secondPaths = new List<string>();
        var secondDraws = new List<string>();
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = secondPaths.Add;
        SkiaTileRenderer.LayerDrawObserverForTesting = secondDraws.Add;
        uint[] reusedPixels;
        try
        {
            reusedPixels = RenderBufferedFrame(second, explicitSrgb: false);
        }
        finally
        {
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
        }
        Assert.Equal(new[] { "Hit", "Composite" }, secondPaths);
        Assert.Empty(secondDraws);
        var hitTiming = Assert.IsType<R0RenderTiming>(queue.Events.Last(
            static item => item.Kind == R0InternalEventKind.SkiaDrawCompleted).RenderTiming);
        Assert.True(hitTiming.GeometryTimingValid);
        Assert.Equal(0, hitTiming.GeometryPrepareCount);
        Assert.Equal(0, hitTiming.GeometryDrawCount);
        Assert.Equal(0, hitTiming.GeometryCleanupCount);
        Assert.Null(hitTiming.GeometryDrawTicks);
        Assert.NotNull(hitTiming.GeometryTicks);
        Assert.Empty(queue.ProducerFailures);
        Assert.Equal((1, 0, 0, geometryBytes), session.GeometryRasterCacheForTesting.Snapshot);

        var directPixels = RenderBufferedFrame(second, explicitSrgb: false, direct: true);
        var parity = ComparePixelArrays(reusedPixels, directPixels);
        Console.WriteLine($"E2b target=null scale={deviceScale} backing=viewport+64x48 path=hit differingPixels={parity.DifferingPixels} maxChannelDifference={parity.MaximumChannelDifference} totalChannelDifference={parity.TotalChannelDifference}");
        Assert.True(parity.MaximumChannelDifference <= 1,
            $"The approved CPU-raster display gate is 1 LSB; observed {parity}.");

        var translatedPaths = new List<string>();
        var translatedDraws = new List<string>();
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = translatedPaths.Add;
        SkiaTileRenderer.LayerDrawObserverForTesting = translatedDraws.Add;
        uint[] explicitSrgbPixels;
        try
        {
            explicitSrgbPixels = RenderBufferedFrame(second, explicitSrgb: true, originX: 5);
        }
        finally
        {
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
        }
        Assert.Equal(new[] { "Miss", "Composite", "Published" }, translatedPaths);
        Assert.Equal(second.Items.Count, translatedDraws.Count);

        translatedPaths.Clear();
        translatedDraws.Clear();
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = translatedPaths.Add;
        SkiaTileRenderer.LayerDrawObserverForTesting = translatedDraws.Add;
        try
        {
            explicitSrgbPixels = RenderBufferedFrame(second, explicitSrgb: true, originX: 5);
        }
        finally
        {
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
        }
        Assert.Equal(new[] { "Hit", "Composite" }, translatedPaths);
        Assert.Empty(translatedDraws);
        var directSrgbPixels = RenderBufferedFrame(
            second, explicitSrgb: true, direct: true, originX: 5);
        var translatedParity = ComparePixelArrays(explicitSrgbPixels, directSrgbPixels);
        Console.WriteLine($"E2b target=explicit-srgb translation=(5,0) scale={deviceScale} backing=viewport+64x48 padding={viewport.Camera.PaddingLogical} path=hit differingPixels={translatedParity.DifferingPixels} maxChannelDifference={translatedParity.MaximumChannelDifference} totalChannelDifference={translatedParity.TotalChannelDifference}");
        Assert.True(translatedParity.MaximumChannelDifference <= 1,
            $"The approved CPU-raster display gate is 1 LSB; observed {translatedParity}.");
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task E2b_BorrowedImageAndChargeSurviveGenerationRetirementAndSessionDispose()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, new Insets(4, 3, 2, 1)),
            new ViewportMetrics(new SizeD(160, 120), 1.75));
        var disposedImages = new ConcurrentQueue<SKImage>();
        var cache = new GeometryRasterCache(0, disposedObserver: disposedImages.Enqueue);
        await using var session = new MultiSourceMapSession(
            viewport, geometryRasterCacheForTesting: cache);
        var context = PixelParityContext();
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();

        var frame = await AcquireAsync(session, static candidate =>
            candidate.IsComplete && candidate.Items.Count > 0);
        using var hitEntered = new ManualResetEventSlim();
        using var releaseHit = new ManualResetEventSlim();
        var paths = new ConcurrentQueue<string>();
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = path =>
        {
            paths.Enqueue(path);
            if (path == "Hit")
            {
                hitEntered.Set();
                if (!releaseHit.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("The borrowed-image render was not released.");
            }
        };
        try
        {
            _ = RenderBufferedFrame(frame, explicitSrgb: true);
            Assert.Equal(new[] { "Miss", "Composite", "Published" }, paths.ToArray());
            paths.Clear();
            var geometryBytes = checked((long)Math.Ceiling(viewport.Metrics.PhysicalSize.Width)
                * (long)Math.Ceiling(viewport.Metrics.PhysicalSize.Height) * 4);
            Assert.Equal((1, 0, 0, geometryBytes), cache.Snapshot);

            var hitRender = Task.Run(() => RenderBufferedFrame(frame, explicitSrgb: true));
            Assert.True(hitEntered.Wait(TimeSpan.FromSeconds(5)), "The frame never borrowed the cached image.");
            session.SetViewport(new ViewportSnapshot(
                new CameraState(new WorldXY(1, 0), 0, 13, viewport.Camera.PaddingLogical),
                viewport.Metrics));
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal((0, 1, 0, geometryBytes), cache.Snapshot);
            Assert.Empty(disposedImages);
            releaseHit.Set();
            _ = await hitRender.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new[] { "Hit", "Composite" }, paths.ToArray());
            Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
            Assert.Single(disposedImages);
        }
        finally
        {
            releaseHit.Set();
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            frame.Dispose();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("camera")]
    [InlineData("zoom")]
    [InlineData("padding")]
    public async Task E2b_CameraZoomAndPaddingChangesMissThroughSessionFrameRender(string change)
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, new Insets(4, 3, 2, 1)),
            new ViewportMetrics(new SizeD(160, 120), 1.75));
        var context = PixelParityContext();
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();

        var firstGeneration = session.Generation;
        using (var first = await AcquireAsync(session, candidate =>
            candidate.IsComplete && candidate.Items.Count > 0 && candidate.Generation == firstGeneration))
        {
            var initialPaths = new List<string>();
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = initialPaths.Add;
            try { _ = RenderBufferedFrame(first, explicitSrgb: true); }
            finally { MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null; }
            Assert.Equal(new[] { "Miss", "Composite", "Published" }, initialPaths);
        }

        var camera = change switch
        {
            "camera" => new CameraState(new WorldXY(1, 0), viewport.Camera.BearingDegrees,
                viewport.Camera.Zoom, viewport.Camera.PaddingLogical),
            "zoom" => new CameraState(viewport.Camera.CenterWorld, viewport.Camera.BearingDegrees,
                viewport.Camera.Zoom + 1, viewport.Camera.PaddingLogical),
            "padding" => new CameraState(viewport.Camera.CenterWorld, viewport.Camera.BearingDegrees,
                viewport.Camera.Zoom, new Insets(8, 3, 2, 1)),
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        session.SetViewport(new ViewportSnapshot(camera, viewport.Metrics));
        using var changed = await AcquireAsync(session, candidate =>
            candidate.IsComplete && candidate.Items.Count > 0 && candidate.Generation > firstGeneration);
        var paths = new List<string>();
        var draws = new List<string>();
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = paths.Add;
        SkiaTileRenderer.LayerDrawObserverForTesting = draws.Add;
        try { _ = RenderBufferedFrame(changed, explicitSrgb: true); }
        finally
        {
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
        }

        Assert.Equal(new[] { "Miss", "Composite", "Published" }, paths);
        Assert.Equal(changed.Items.Count, draws.Count);
        var snapshot = session.GeometryRasterCacheForTesting.Snapshot;
        var geometryBytes = checked((long)Math.Ceiling(viewport.Metrics.PhysicalSize.Width)
            * (long)Math.Ceiling(viewport.Metrics.PhysicalSize.Height) * 4);
        Assert.Equal((1, 0, 0, geometryBytes), snapshot);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task E2b_GeometryInputChangeAndIncompleteAdditionalSourceMissWithoutWhiteFrame()
    {
        var context = TwoSourceFillContext();
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, new Insets(4, 3, 2, 1)),
            new ViewportMetrics(new SizeD(160, 120), 1.75));
        var blocked = new BlockingMixedGeometrySource("b");
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()),
        [
            new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a")),
            new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), blocked),
        ]);
        session.Start();
        using var incomplete = await AcquireAsync(session, static candidate =>
            !candidate.IsComplete && candidate.Items.Count > 0);
        await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(incomplete.Items);
        var paths = new List<string>();
        var draws = new List<string>();
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = paths.Add;
        SkiaTileRenderer.LayerDrawObserverForTesting = draws.Add;
        try
        {
            var pixels = RenderBufferedFrame(incomplete, explicitSrgb: true);
            Assert.Contains(pixels, static pixel => pixel != (uint)SKColors.White);
        }
        finally
        {
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
            blocked.Release.TrySetResult(true);
        }
        Assert.Equal(new[] { "Miss", "Composite", "Published" }, paths);
        Assert.Single(draws);

        using var complete = await AcquireAsync(session, static candidate => candidate.IsComplete);
        Assert.Equal(2, complete.Items.Count);
        var completePaths = new List<string>();
        var completeDraws = new List<string>();
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = completePaths.Add;
        SkiaTileRenderer.LayerDrawObserverForTesting = completeDraws.Add;
        try
        {
            _ = RenderBufferedFrame(complete, explicitSrgb: true);
        }
        finally
        {
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
        }
        Assert.Equal(new[] { "Miss", "Composite", "Published" }, completePaths);
        Assert.Equal(2, completeDraws.Count);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task E2b_GenerationTransitionInvalidatesCacheBeforePublishingSessionGeneration(bool changeViewport)
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, Insets.Zero),
            new ViewportMetrics(new SizeD(160, 120), 1));
        var disposedImages = new ConcurrentQueue<(SKImage Image, bool SessionGateEntered)>();
        MultiSourceMapSession? sessionForDisposeObserver = null;
        using var cache = new GeometryRasterCache(
            0,
            maximumBytes: 128,
            maximumSide: 8,
            disposedObserver: image => disposedImages.Enqueue((image, sessionForDisposeObserver!.IsGateEnteredForTesting)));
        await using var session = new MultiSourceMapSession(viewport, geometryRasterCacheForTesting: cache);
        sessionForDisposeObserver = session;

        var context = GlobalMixedLabelContext();
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);

        if (changeViewport)
        {
            session.Start();
            using var priorFrame = await AcquireAsync(session, static frame => frame.Items.Count > 0);
            Assert.Equal(session.Generation, priorFrame.Generation);
        }

        var oldGeneration = session.Generation;
        var oldFlightKey = GenerationTransitionKey(oldGeneration, viewport, originX: 0);
        var oldCandidateKey = GenerationTransitionKey(oldGeneration, viewport, originX: 1);
        Assert.True(cache.TryReserve(oldFlightKey, out var oldFlightReservation));
        Assert.True(cache.TryReserve(oldCandidateKey, out var oldCandidateReservation));
        var oldCandidateImage = CreateGenerationTransitionImage();
        Assert.True(cache.TryPublish(oldCandidateReservation!, oldCandidateImage));

        using var transitionPaused = new ManualResetEventSlim();
        using var resumeTransition = new ManualResetEventSlim();
        var order = new ConcurrentQueue<string>();
        session.AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting = nextGeneration =>
        {
            order.Enqueue("cache-admission-invalidated");
            if (nextGeneration != oldGeneration + 1)
                throw new InvalidOperationException("Unexpected next session generation.");
            transitionPaused.Set();
            if (!resumeTransition.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Generation transition was not released.");
        };

        var transition = Task.Run(() =>
        {
            if (changeViewport)
            {
                session.SetViewport(new ViewportSnapshot(
                    new CameraState(new WorldXY(1, 0), 0, 13, Insets.Zero),
                    viewport.Metrics));
            }
            else
            {
                session.Start();
            }
        });
        var generationReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<long>? generationRead = null;
        SKImage? staleImage = null;
        try
        {
            Assert.True(transitionPaused.Wait(TimeSpan.FromSeconds(5)));
            generationRead = Task.Run(() =>
            {
                generationReadStarted.TrySetResult();
                return session.Generation;
            });
            await generationReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(generationRead.IsCompleted);

            staleImage = CreateGenerationTransitionImage();
            var stalePublished = await Task.Run(() => cache.TryPublish(oldFlightReservation!, staleImage))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(stalePublished);
            order.Enqueue("old-flight-publish-rejected");

            resumeTransition.Set();
            await transition.WaitAsync(TimeSpan.FromSeconds(5));
            var expectedGeneration = oldGeneration + 1;
            Assert.Equal(expectedGeneration, await generationRead.WaitAsync(TimeSpan.FromSeconds(5)));
            order.Enqueue("session-generation-published");

            using var frame = await AcquireAsync(session, candidate =>
                candidate.Generation == expectedGeneration && candidate.Items.Count > 0);
            Assert.Equal(expectedGeneration, frame.Generation);
            order.Enqueue("new-generation-frame-acquired");

            Assert.Equal(
                new[]
                {
                    "cache-admission-invalidated",
                    "old-flight-publish-rejected",
                    "session-generation-published",
                    "new-generation-frame-acquired",
                },
                order.ToArray());
            Assert.Equal(0, cache.Snapshot.ReservationCount);
            Assert.Equal(0, cache.PendingCleanupCount);
            Assert.All(disposedImages, item => Assert.False(item.SessionGateEntered));
            Assert.Single(disposedImages, item => ReferenceEquals(item.Image, oldCandidateImage));
            Assert.Single(disposedImages, item => ReferenceEquals(item.Image, staleImage));
        }
        finally
        {
            resumeTransition.Set();
            if (!transition.IsCompleted)
                await transition.WaitAsync(TimeSpan.FromSeconds(5));
            if (generationRead is { IsCompleted: false })
                await generationRead.WaitAsync(TimeSpan.FromSeconds(5));
            oldFlightReservation!.Dispose();
            oldCandidateReservation!.Dispose();
            staleImage?.Dispose();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task E2b_StopCallbackFailureCompletesGenerationAndRunsDeferredCacheCleanup()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, Insets.Zero),
            new ViewportMetrics(new SizeD(160, 120), 1));
        var disposedImages = new ConcurrentQueue<(SKImage Image, bool SessionGateEntered)>();
        MultiSourceMapSession? sessionForDisposeObserver = null;
        using var cache = new GeometryRasterCache(
            0,
            maximumBytes: 128,
            maximumSide: 8,
            disposedObserver: image => disposedImages.Enqueue((image, sessionForDisposeObserver!.IsGateEnteredForTesting)));
        await using var session = new MultiSourceMapSession(viewport, geometryRasterCacheForTesting: cache);
        sessionForDisposeObserver = session;

        var context = GlobalMixedLabelContext();
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        using (var initialFrame = await AcquireAsync(session, static frame => frame.Items.Count > 0))
            Assert.Equal(session.Generation, initialFrame.Generation);

        var oldGeneration = session.Generation;
        var oldCandidateKey = GenerationTransitionKey(oldGeneration, viewport, originX: 1);
        Assert.True(cache.TryReserve(oldCandidateKey, out var oldCandidateReservation));
        var oldCandidateImage = CreateGenerationTransitionImage();
        Assert.True(cache.TryPublish(oldCandidateReservation!, oldCandidateImage));

        var callbackFailure = new InvalidOperationException("synthetic stop transition callback failure");
        session.AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting = nextGeneration =>
        {
            Assert.Equal(oldGeneration + 1, nextGeneration);
            throw callbackFailure;
        };

        try
        {
            Assert.Same(callbackFailure, Assert.Throws<InvalidOperationException>(session.Stop));
            Assert.False(session.IsRunningForTesting);
            Assert.Equal(oldGeneration + 1, session.Generation);
            Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
            Assert.Equal(0, cache.PendingCleanupCount);
            var disposedCandidate = Assert.Single(disposedImages);
            Assert.Same(oldCandidateImage, disposedCandidate.Image);
            Assert.False(disposedCandidate.SessionGateEntered);

            session.AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting = null;
            session.Start();
            var expectedGeneration = oldGeneration + 2;
            using var resumedFrame = await AcquireAsync(session, candidate =>
                candidate.Generation == expectedGeneration && candidate.Items.Count > 0);
            Assert.Equal(expectedGeneration, resumedFrame.Generation);
        }
        finally
        {
            session.AfterGeometryCacheAdmissionBeforeSessionGenerationForTesting = null;
            oldCandidateReservation!.Dispose();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("budget")]
    [InlineData("no-op")]
    public async Task E2b_BudgetAndNoOpBuildRefusalFallBackToCanonicalGeometryOnce(string refusal)
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, new Insets(4, 3, 2, 1)),
            new ViewportMetrics(new SizeD(160, 120), 1.75));
        var cache = refusal == "budget" ? new GeometryRasterCache(0, maximumBytes: 0) : null;
        var context = refusal == "budget"
            ? PixelParityContext()
            : StyleDocumentContext.Load(
                System.Text.Encoding.UTF8.GetBytes("""{"version":8,"sources":{},"layers":[]}"""),
                new StyleBaseLocation("base"));
        await using var session = new MultiSourceMapSession(viewport, geometryRasterCacheForTesting: cache);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()),
            refusal == "budget"
                ? [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]
                : []);
        session.Start();
        using var frame = await AcquireAsync(session, static candidate => candidate.IsComplete);
        Assert.Equal(refusal == "budget", frame.Items.Count > 0);

        var paths = new List<string>();
        var draws = new List<string>();
        var fallbackCount = 0;
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = paths.Add;
        MultiSourceMapFrame.CanonicalGeometryFallbackObserverForTesting = () => fallbackCount++;
        SkiaTileRenderer.LayerDrawObserverForTesting = draws.Add;
        try
        {
            _ = RenderBufferedFrame(frame, explicitSrgb: true);
        }
        finally
        {
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            MultiSourceMapFrame.CanonicalGeometryFallbackObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
        }

        Assert.Equal(new[] { "Miss", "BuildRefused" }, paths);
        Assert.Equal(1, fallbackCount);
        Assert.Equal(frame.Items.Count, draws.Count);
        Assert.Equal((0, 0, 0, 0L), session.GeometryRasterCacheForTesting.Snapshot);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task E2b_NarrowStartClipFaultsBeforeCacheAdmissionOrCanonicalDraw()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, new Insets(4, 3, 2, 1)),
            new ViewportMetrics(new SizeD(160, 120), 1.75));
        var context = PixelParityContext();
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        using var frame = await AcquireAsync(session, static candidate => candidate.IsComplete && candidate.Items.Count > 0);

        var physical = viewport.Metrics.PhysicalSize;
        var width = checked((int)Math.Ceiling(physical.Width) + 64);
        var height = checked((int)Math.Ceiling(physical.Height) + 48);
        using var colorSpace = SKColorSpace.CreateSrgb();
        using var target = SKSurface.Create(new SKImageInfo(
            width, height, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace))!;
        var scale = (float)viewport.Metrics.DeviceScale;
        target.Canvas.Scale(scale);
        target.Canvas.ClipRect(new SKRect(0, 0, width / (2 * scale), height / scale));
        using var surface = SkiaRenderSurface.Borrow(
            target.Canvas, new SizeD(width, height), new PhysicalPoint(0, 0), canvasHasDeviceScale: true);

        var paths = new List<string>();
        var stages = new List<string>();
        var draws = 0;
        var fallbackCount = 0;
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = paths.Add;
        MultiSourceMapFrame.RenderStageObserverForTesting = stages.Add;
        MultiSourceMapFrame.CanonicalGeometryFallbackObserverForTesting = () => fallbackCount++;
        SkiaTileRenderer.LayerDrawObserverForTesting = _ => draws++;
        Exception? observed;
        try { observed = Record.Exception(() => frame.Render(surface)); }
        finally
        {
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            MultiSourceMapFrame.RenderStageObserverForTesting = null;
            MultiSourceMapFrame.CanonicalGeometryFallbackObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
        }

        Assert.NotNull(observed);
        Assert.Contains("BeginFrame", stages);
        Assert.DoesNotContain("DrawLabels", stages);
        Assert.Empty(paths);
        Assert.Equal(0, fallbackCount);
        Assert.Equal(0, draws);
        Assert.Equal((0, 0, 0, 0L), session.GeometryRasterCacheForTesting.Snapshot);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("composition")]
    [InlineData("stale-publish")]
    public async Task E2b_RasterPrimaryFailureSurvivesImageCleanupFailureAndRetainsOwnerUntilRetry(string failureStage)
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, new Insets(4, 3, 2, 1)),
            new ViewportMetrics(new SizeD(160, 120), 1.75));
        var context = PixelParityContext();
        var primary = new InvalidOperationException($"synthetic {failureStage} primary failure");
        var cleanupFailure = new InvalidOperationException("synthetic build-image cleanup failure");
        var physical = viewport.Metrics.PhysicalSize;
        var imageBytes = checked((long)Math.Ceiling(physical.Width) * (long)Math.Ceiling(physical.Height) * 4);
        var unpublishedDisposeCalls = 0;
        var imageDisposeCalls = 0;
        using var cache = new GeometryRasterCache(
            0,
            maximumBytes: imageBytes * 2,
            unpublishedImageDisposer: image =>
            {
                if (failureStage == "stale-publish" && Interlocked.Increment(ref unpublishedDisposeCalls) == 1)
                    throw primary;
                image.Dispose();
            });
        await using var session = new MultiSourceMapSession(
            viewport,
            geometryRasterCacheForTesting: cache,
            geometryRasterBuilderFactoryForTesting: (renderer, rasterCache) => new GeometryRasterBuilder(
                renderer,
                rasterCache,
                imageDisposer: image =>
                {
                    if (Interlocked.Increment(ref imageDisposeCalls) == 1) throw cleanupFailure;
                    image.Dispose();
                }));
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        using var frame = await AcquireAsync(session, static candidate => candidate.IsComplete && candidate.Items.Count > 0);

        var paths = new List<string>();
        var drawCount = 0;
        var fallbackCount = 0;
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = path =>
        {
            paths.Add(path);
            if (failureStage == "stale-publish" && path == "Composite")
                cache.AdvanceGeneration(frame.Generation + 1);
        };
        MultiSourceMapFrame.CanonicalGeometryFallbackObserverForTesting = () => fallbackCount++;
        SkiaTileRenderer.LayerDrawObserverForTesting = _ => drawCount++;
        Exception? observed;
        try
        {
            if (failureStage == "composition")
            {
                var width = checked((int)Math.Ceiling(physical.Width) + 64);
                var height = checked((int)Math.Ceiling(physical.Height) + 48);
                using var colorSpace = SKColorSpace.CreateSrgb();
                using var target = SKSurface.Create(new SKImageInfo(
                    width, height, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace))!;
                target.Canvas.Scale((float)viewport.Metrics.DeviceScale);
                using var surface = SkiaRenderSurface.ForTesting(
                    target.Canvas, new SizeD(width, height), new PhysicalPoint(0, 0),
                    canvasHasDeviceScale: true, beforeDrawImageForTesting: _ => throw primary);
                observed = Record.Exception(() => frame.Render(surface));
            }
            else
            {
                observed = Record.Exception(() => RenderBufferedFrame(frame, explicitSrgb: true));
            }
        }
        finally
        {
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            MultiSourceMapFrame.CanonicalGeometryFallbackObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
        }

        Assert.Same(primary, observed);
        Assert.Equal(failureStage == "composition" ? new[] { "Miss" } : new[] { "Miss", "Composite" }, paths);
        Assert.Equal(frame.Items.Count, drawCount);
        Assert.Equal(0, fallbackCount);
        Assert.Equal(failureStage == "stale-publish" ? 1 : 0, unpublishedDisposeCalls);
        Assert.Equal(1, imageDisposeCalls);
        Assert.Equal((0, 0, 1, imageBytes), cache.Snapshot);
        Assert.Equal(1, cache.PendingCleanupCount);

        cache.RetryPendingCleanups();

        Assert.Equal(2, imageDisposeCalls);
        Assert.Equal(0, cache.PendingCleanupCount);
        Assert.Equal((0, 0, 0, 0L), cache.Snapshot);
        Assert.Equal(frame.Items.Count, drawCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task E2b_HitCompositionFailureRemainsPrimaryWhenLeaseCleanupAlsoThrows()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, new Insets(4, 3, 2, 1)),
            new ViewportMetrics(new SizeD(160, 120), 1.75));
        var context = PixelParityContext();
        var primary = new InvalidOperationException("synthetic hit composition failure");
        var cleanupFailure = new InvalidOperationException("synthetic hit lease cleanup failure");
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        using var frame = await AcquireAsync(session, static candidate => candidate.IsComplete && candidate.Items.Count > 0);
        _ = RenderBufferedFrame(frame, explicitSrgb: true);
        var cachedBytes = session.GeometryRasterCacheForTesting.Snapshot.AccountedBytes;
        Assert.True(cachedBytes > 0);

        var paths = new List<string>();
        var drawCount = 0;
        var fallbackCount = 0;
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = paths.Add;
        MultiSourceMapFrame.GeometryRasterLeaseCleanupObserverForTesting = () => throw cleanupFailure;
        MultiSourceMapFrame.CanonicalGeometryFallbackObserverForTesting = () => fallbackCount++;
        SkiaTileRenderer.LayerDrawObserverForTesting = _ => drawCount++;
        Exception? observed;
        try
        {
            var physical = viewport.Metrics.PhysicalSize;
            var width = checked((int)Math.Ceiling(physical.Width) + 64);
            var height = checked((int)Math.Ceiling(physical.Height) + 48);
            using var colorSpace = SKColorSpace.CreateSrgb();
            using var target = SKSurface.Create(new SKImageInfo(
                width, height, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace))!;
            target.Canvas.Scale((float)viewport.Metrics.DeviceScale);
            using var surface = SkiaRenderSurface.ForTesting(
                target.Canvas, new SizeD(width, height), new PhysicalPoint(0, 0),
                canvasHasDeviceScale: true, beforeDrawImageForTesting: _ => throw primary);
            observed = Record.Exception(() => frame.Render(surface));
        }
        finally
        {
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            MultiSourceMapFrame.GeometryRasterLeaseCleanupObserverForTesting = null;
            MultiSourceMapFrame.CanonicalGeometryFallbackObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
        }

        Assert.Same(primary, observed);
        Assert.Equal(new[] { "Hit" }, paths);
        Assert.Equal(0, drawCount);
        Assert.Equal(0, fallbackCount);
        Assert.Equal((1, 0, 0, cachedBytes), session.GeometryRasterCacheForTesting.Snapshot);
        Assert.Equal(0, session.GeometryRasterCacheForTesting.PendingCleanupCount);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("geometry")]
    [InlineData("restore")]
    [InlineData("snapshot")]
    [InlineData("composition")]
    public async Task E2b_RenderFaultDoesNotRetryCanonicalGeometry(string faultStage)
    {
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, new Insets(4, 3, 2, 1)),
            new ViewportMetrics(new SizeD(160, 120), 1.75));
        var context = PixelParityContext();
        var failure = new InvalidOperationException($"synthetic {faultStage} failure");
        var restoreFailure = new InvalidOperationException("synthetic restore failure");
        SKSurface? offscreen = null;
        await using var session = new MultiSourceMapSession(
            viewport,
            geometryRasterBuilderFactoryForTesting: (renderer, cache) => new GeometryRasterBuilder(
                renderer,
                cache,
                surfaceFactory: faultStage == "restore"
                    ? (width, height, colorSpace) =>
                    {
                        offscreen = SKSurface.Create(new SKImageInfo(
                            width, height, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace));
                        if (offscreen is null) return null;
                        return SkiaRenderSurface.ForTesting(
                            new ThrowingRestoreAdapter(offscreen.Canvas, restoreFailure),
                            new SizeD(width, height), new PhysicalPoint(0, 0));
                    }
                    : null,
                snapshotter: faultStage == "snapshot" ? _ => throw failure : null,
                surfaceDisposer: faultStage == "restore"
                    ? surface =>
                    {
                        surface.Dispose();
                        offscreen?.Dispose();
                        offscreen = null;
                    }
                    : null));
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        using var frame = await AcquireAsync(session, static candidate => candidate.IsComplete && candidate.Items.Count > 0);

        var paths = new List<string>();
        var draws = 0;
        var fallbackCount = 0;
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = paths.Add;
        MultiSourceMapFrame.CanonicalGeometryFallbackObserverForTesting = () => fallbackCount++;
        SkiaTileRenderer.LayerDrawObserverForTesting = _ =>
        {
            draws++;
            if (faultStage == "geometry" && draws == 1) throw failure;
        };
        Exception? observed;
        try
        {
            if (faultStage == "composition")
            {
                var physical = viewport.Metrics.PhysicalSize;
                var width = checked((int)Math.Ceiling(physical.Width) + 64);
                var height = checked((int)Math.Ceiling(physical.Height) + 48);
                using var colorSpace = SKColorSpace.CreateSrgb();
                using var target = SKSurface.Create(new SKImageInfo(
                    width, height, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace))!;
                target.Canvas.Scale((float)viewport.Metrics.DeviceScale);
                using var surface = SkiaRenderSurface.ForTesting(
                    target.Canvas, new SizeD(width, height), new PhysicalPoint(0, 0),
                    canvasHasDeviceScale: true, beforeDrawImageForTesting: _ => throw failure);
                observed = Record.Exception(() => frame.Render(surface));
            }
            else
            {
                observed = Record.Exception(() => RenderBufferedFrame(frame, explicitSrgb: true));
            }
        }
        finally
        {
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            MultiSourceMapFrame.CanonicalGeometryFallbackObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
        }

        Assert.Same(faultStage == "restore" ? restoreFailure : failure, observed);
        Assert.Equal(new[] { "Miss" }, paths);
        Assert.Equal(0, fallbackCount);
        Assert.Equal(faultStage == "geometry" ? 1 : frame.Items.Count, draws);
        if (faultStage == "restore")
        {
            session.GeometryRasterCacheForTesting.RetryPendingCleanups();
            Assert.Equal(0, session.GeometryRasterCacheForTesting.PendingCleanupCount);
        }
        Assert.Equal((0, 0, 0, 0L), session.GeometryRasterCacheForTesting.Snapshot);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("bgra")]
    [InlineData("linear-profile")]
    [InlineData("scale-mismatch")]
    [InlineData("half-pixel-translation")]
    [InlineData("fractional-physical-size")]
    [InlineData("surface-absent")]
    public async Task E2b_UnsupportedTargetFallsBackOnceWithoutBorrowBuildOrComposition(string condition)
    {
        var logicalSize = condition == "fractional-physical-size"
            ? new SizeD(160.2, 120)
            : new SizeD(160, 120);
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 13, new Insets(4, 3, 2, 1)),
            new ViewportMetrics(logicalSize, 1.75));
        var context = PixelParityContext();
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        using var frame = await AcquireAsync(session, static candidate =>
            candidate.IsComplete && candidate.Items.Count > 0);

        var paths = new List<string>();
        var draws = new List<string>();
        MultiSourceMapFrame.GeometryRasterPathObserverForTesting = paths.Add;
        SkiaTileRenderer.LayerDrawObserverForTesting = draws.Add;
        try
        {
            if (condition == "surface-absent")
            {
                var physical = frame.Viewport.Metrics.PhysicalSize;
                var width = checked((int)Math.Ceiling(physical.Width) + 64);
                var height = checked((int)Math.Ceiling(physical.Height) + 48);
                using var bitmap = new SKBitmap(new SKImageInfo(
                    width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
                using var canvas = new SKCanvas(bitmap);
                canvas.Scale((float)frame.Viewport.Metrics.DeviceScale);
                using var surface = SkiaRenderSurface.ForTesting(
                    canvas, new SizeD(width, height), new PhysicalPoint(0, 0),
                    canvasHasDeviceScale: true, beforeDrawImageForTesting: static _ => { });
                Assert.Null(surface.Canvas.Surface);
                frame.Render(surface);
            }
            else
            {
                _ = RenderBufferedFrame(
                    frame,
                    explicitSrgb: false,
                    direct: false,
                    colorType: condition == "bgra" ? SKColorType.Bgra8888 : SKColorType.Rgba8888,
                    linearProfile: condition == "linear-profile",
                    startScale: condition == "scale-mismatch" ? 2f : null,
                    originX: condition == "half-pixel-translation" ? 0.5 : 0);
            }
        }
        finally
        {
            MultiSourceMapFrame.GeometryRasterPathObserverForTesting = null;
            SkiaTileRenderer.LayerDrawObserverForTesting = null;
        }

        Assert.Equal(new[] { "Unsupported" }, paths);
        Assert.Equal(frame.Items.Count, draws.Count);
        Assert.Equal((0, 0, 0, 0L), session.GeometryRasterCacheForTesting.Snapshot);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_C1_NoOpHasNullUnreachedStagesButEmptyGeometryHasZeroReachedTime()
    {
        var context = GlobalPointContext(singleSource: true);
        var viewport = HeadlessRenderTests.Viewport();
        var zero = new ViewportSnapshot(viewport.Camera, new ViewportMetrics(new SizeD(0, 0), 1));
        foreach (var view in new[] { zero, viewport })
        {
            var queue = new RecordingR0Queue();
            await using var session = new MultiSourceMapSession(view);
            session.SetContent(context.Style, new StyleRuntimeBinding(context, new FoundGlyphResolver()),
                [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new FaultSource("a"))]);
            session.StartWithCorrelation(CreateSubmissionCorrelation(queue));
            using var frame = await AcquireAsync(session, static f => f.IsComplete);
            R0RenderClock.TimestampForTesting = () => 100;
            try
            {
                using var surface = SkiaRenderSurface.CreateOwned(view.Metrics);
                frame.Render(surface);
            }
            finally { R0RenderClock.TimestampForTesting = null; }
            var timing = Assert.IsType<R0RenderTiming>(Assert.Single(queue.Events,
                e => e.Kind == R0InternalEventKind.SkiaDrawCompleted).RenderTiming);
            Assert.Equal(view == zero, timing.NoOp);
            Assert.Equal(0, timing.TotalTicks);
            Assert.Equal(0, timing.GeometrySliceCount);
            Assert.True(timing.GeometryTimingValid);
            Assert.Equal(0, timing.GeometryPrepareCount);
            Assert.Equal(0, timing.GeometryDrawCount);
            Assert.Equal(0, timing.GeometryCleanupCount);
            Assert.Null(timing.GeometryPrepareTicks);
            Assert.Null(timing.GeometryDrawTicks);
            Assert.Null(timing.GeometryCleanupTicks);
            Assert.Equal(0, timing.LabelPlacementCount);
            Assert.Equal(view == zero ? (long?)null : 0, timing.GeometryTicks);
            Assert.Equal(view == zero ? (long?)null : 0, timing.LabelsTicks);
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R0_C1_ClockFailureIsOptInAndDoesNotReplaceDrawFailure(bool enabled)
    {
        var context = GlobalMixedLabelContext();
        var queue = new RecordingR0Queue();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        if (enabled) session.StartWithCorrelation(CreateSubmissionCorrelation(queue)); else session.Start();
        using var frame = await AcquireAsync(session, static f => f.Items.Count > 0);
        var clockCalls = 0;
        var clockFailure = new IOException("clock failure");
        var primary = new InvalidOperationException("draw failure");
        R0RenderClock.TimestampForTesting = () => { clockCalls++; throw clockFailure; };
        MultiSourceMapFrame.RenderStageObserverForTesting = _ => throw primary;
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            Assert.Same(primary, Assert.Throws<InvalidOperationException>(() => frame.Render(surface)));
        }
        finally
        {
            R0RenderClock.TimestampForTesting = null;
            MultiSourceMapFrame.RenderStageObserverForTesting = null;
        }
        Assert.Equal(enabled ? 1 : 0, clockCalls);
        if (enabled)
        {
            Assert.Same(clockFailure, Assert.Single(queue.ProducerFailures));
            Assert.Null(Assert.Single(queue.Events, e => e.Kind == R0InternalEventKind.DrawFault).RenderTiming);
        }
        else Assert.Empty(queue.Events);
    }

    // Hand oracle: each tile contains a line10..502 at y256 and a point256.
    // Extent512 normalizes by16. Width2 gives offset(1+48)*16=784,
    // so the two line anchors are x59,309 (spacing250); point256 no longer
    // collides with either. Four tiles therefore have8 line descriptors and
    // 12 placements; withholding NW leaves6 descriptors and9 placements.
    // Draw order is document layer (point before line), then stable X/Y tile
    // order. Expected anchors below are projected from these hand-picked tile
    // coordinates, never captured from the implementation's candidate output.
    private static IReadOnlyList<CanonicalReadinessProofEntry> CanonicalEntries(bool early)
    {
        var tiles = new[] { new TileId(3,6,2), new TileId(3,6,3), new TileId(3,7,2), new TileId(3,7,3) };
        var selected = early ? tiles.Skip(1).ToArray() : tiles;
        var projector = new ScreenProjector(HeadlessRenderTests.Viewport());
        var entries = new List<CanonicalReadinessProofEntry>();
        var attempt = new LinePhaseAttemptResult(early ? 6 : 8, LinePhaseAttemptOutcome.Committed);
        foreach (var point in new[] { true, false })
        foreach (var tile in selected)
        foreach (var x in point ? new[] { 256d } : new[] { 59d, 309d })
        {
            var screen = projector.Project(new RenderInputPoint.TileLocal(
                new TileLocalPoint(x,256), new TileGeometryContext(new TilePlacement(tile,0),512)));
            entries.Add(new CanonicalReadinessProofEntry(point ? "Point" : "Registered",
                CanonicalAnchor(screen), attempt, 1, point ? "a/point/1/Text" : "a/line/0/Text"));
        }
        return entries;
    }

    private static string CanonicalAnchor(ScreenPoint anchor) =>
        FormattableString.Invariant($"{Math.Round(anchor.X,6):F6}/{Math.Round(anchor.Y,6):F6}");

    private static readonly IReadOnlyList<CanonicalReadinessProofEntry> CanonicalEarlyEntries = CanonicalEntries(true);
    private static readonly IReadOnlyList<CanonicalReadinessProofEntry> CanonicalLateEntries = CanonicalEntries(false);
    private static readonly IReadOnlyList<CanonicalReadinessProofEntry> CanonicalMultiEntries = CanonicalLateEntries;
    private static readonly IReadOnlyList<string> CanonicalEarlyEvents = CanonicalEarlyEntries
        .Select(e => $"{e.Identity}/{e.Anchor}/{e.GlyphCount}/{e.DiagnosticLabels}").ToArray();
    private static readonly IReadOnlyList<string> CanonicalLateEvents = CanonicalLateEntries
        .Select(e => $"{e.Identity}/{e.Anchor}/{e.GlyphCount}/{e.DiagnosticLabels}").ToArray();

    private static readonly HostingFrameId CanonicalMapEarlyHostingFrame =
        HostingFrameId.Create(3, 1, 3, HeadlessRenderTests.Viewport());
    private static readonly HostingFrameId CanonicalMapLateHostingFrame =
        HostingFrameId.Create(3, 1, 4, HeadlessRenderTests.Viewport());

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_B2b1_Records_each_committed_submission_and_captures_frame_origin()
    {
        var context = GlobalMixedLabelContext();
        var binding = new StyleRuntimeBinding(context, new FoundGlyphResolver());
        var source = new MixedGeometrySource("a");
        var sourceBinding = new MultiSourceBranchBinding(
            new CompositeSourceIdentity(Guid.NewGuid(), "a"),
            source);
        var queue = new RecordingR0Queue();
        var viewport = HeadlessRenderTests.Viewport();
        var key = new R0RequestKey(
            31,
            new MapCamera(new LngLat(139.7, 35.6), 3),
            new MapViewport(320, 240, 1.5));
        var correlation = new R0SubmissionCorrelation(
            key,
            queue,
            new R0SubmissionOrigin(77, 31));

        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, binding, [sourceBinding]);
        Assert.Empty(queue.Events);

        session.StartWithCorrelation(correlation);
        AssertSessionSubmission(queue.Events.Single(), correlation, session.Generation, session.SubmissionRevision);

        session.SetViewportWithCorrelation(viewport, correlation);
        Assert.Single(queue.Events);

        var changedViewport = ViewportAtZoom(2);
        session.SetViewportWithCorrelation(changedViewport, correlation);
        Assert.Equal(2, queue.Events.Count);
        var viewportSubmission = queue.Events.ToArray()[1];
        AssertSessionSubmission(viewportSubmission, correlation, session.Generation, session.SubmissionRevision);
        Assert.Equal(2, viewportSubmission.SubmissionRevision);

        session.SetContentWithCorrelation(context.Style, binding, [sourceBinding], correlation);
        Assert.Equal(3, queue.Events.Count);
        var contentSubmission = queue.Events.ToArray()[2];
        AssertSessionSubmission(contentSubmission, correlation, session.Generation, session.SubmissionRevision);
        Assert.Equal(3, contentSubmission.SubmissionRevision);

        session.StartWithCorrelation(correlation);
        Assert.Equal(3, queue.Events.Count);

        using var frame = await AcquireAsync(session, static candidate => candidate.Items.Count > 0);
        var frameCapture = Assert.IsType<R0SubmissionCapture>(frame.RequestCorrelationForTesting);
        Assert.Equal(key, frameCapture.RequestKey);
        Assert.Equal(new R0SubmissionOrigin(77, 31), frameCapture.Origin);
        Assert.Equal(session.Generation, frameCapture.Generation);
        Assert.Equal(frame.SubmissionRevision, frameCapture.SubmissionRevision);

        var frameEvent = Assert.Single(queue.Events, value => value.Kind == R0InternalEventKind.FrameAcquired);
        Assert.Equal(key, frameEvent.RequestKey);
        Assert.Equal(frame.Generation, frameEvent.Generation);
        Assert.Equal(frame.SubmissionRevision, frameEvent.SubmissionRevision);
        Assert.Equal(frame.HostingFrame.PresentationRevision, frameEvent.PresentationRevision);
        Assert.Equal(frame.HostingFrame, frameEvent.HostingFrame);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_B2b3_Multi_source_draw_events_keep_frame_identity_when_retained_frame_draws_late()
    {
        var context = GlobalMixedLabelContext();
        var queue = new RecordingR0Queue();
        var correlationA = CreateSubmissionCorrelation(queue);
        var correlationB = correlationA with
        {
            RequestKey = new R0RequestKey(
                43,
                new MapCamera(new LngLat(139.8, 35.7), 4),
                new MapViewport(320, 240, 1.5)),
            Origin = new R0SubmissionOrigin(78, 32),
        };
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.StartWithCorrelation(correlationA);

        using var oldFrame = await AcquireAsync(session, static candidate => candidate.Items.Count > 0);
        session.SetViewportWithCorrelation(ViewportAtZoom(2), correlationB);
        using var currentFrame = await AcquireAsync(
            session,
            candidate => candidate.Items.Count > 0 && candidate.HostingFrame != oldFrame.HostingFrame);

        Assert.Equal(correlationA.RequestKey, oldFrame.RequestCorrelationForTesting?.RequestKey);
        Assert.Equal(correlationB.RequestKey, currentFrame.RequestCorrelationForTesting?.RequestKey);
        Assert.NotEqual(oldFrame.HostingFrame, currentFrame.HostingFrame);

        // A compositor-held old operation may draw after B is already current.
        // Its captured frame identity must remain A rather than being rebound.
        _ = RenderMultiSourceFramePixels(oldFrame);
        _ = RenderMultiSourceFramePixels(currentFrame);

        var oldDrawEvents = queue.Events
            .Where(value => value.HostingFrame == oldFrame.HostingFrame
                && value.Kind is R0InternalEventKind.SkiaDrawStarted
                    or R0InternalEventKind.SkiaDrawCompleted
                    or R0InternalEventKind.DrawFault)
            .ToArray();
        Assert.Equal(
            new[] { R0InternalEventKind.SkiaDrawStarted, R0InternalEventKind.SkiaDrawCompleted },
            oldDrawEvents.Select(static value => value.Kind).ToArray());
        Assert.All(oldDrawEvents, value =>
        {
            Assert.Equal(correlationA.RequestKey, value.RequestKey);
            Assert.Equal(oldFrame.Generation, value.Generation);
            Assert.Equal(oldFrame.SubmissionRevision, value.SubmissionRevision);
            Assert.Equal(oldFrame.HostingFrame.PresentationRevision, value.PresentationRevision);
            Assert.Equal(oldFrame.HostingFrame, value.HostingFrame);
        });

        var currentDrawEvents = queue.Events
            .Where(value => value.HostingFrame == currentFrame.HostingFrame
                && value.Kind is R0InternalEventKind.SkiaDrawStarted
                    or R0InternalEventKind.SkiaDrawCompleted
                    or R0InternalEventKind.DrawFault)
            .ToArray();
        Assert.Equal(
            new[] { R0InternalEventKind.SkiaDrawStarted, R0InternalEventKind.SkiaDrawCompleted },
            currentDrawEvents.Select(static value => value.Kind).ToArray());
        Assert.All(currentDrawEvents, value => Assert.Equal(correlationB.RequestKey, value.RequestKey));
        Assert.Empty(queue.ProducerFailures);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_B2b3_Multi_source_draw_fault_is_recorded_once_without_completed_event()
    {
        var context = GlobalMixedLabelContext();
        var queue = new RecordingR0Queue();
        var correlation = CreateSubmissionCorrelation(queue);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.StartWithCorrelation(correlation);
        using var frame = await AcquireAsync(session, static candidate => candidate.Items.Count > 0);

        var expected = new InvalidOperationException("Injected late multi-source draw failure.");
        MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
        {
            if (stage == "BeginFrame") throw expected;
        };
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            Assert.Same(expected, Assert.Throws<InvalidOperationException>(() => frame.Render(surface)));
        }
        finally
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = null;
        }

        var drawEvents = queue.Events.Where(value => value.HostingFrame == frame.HostingFrame
            && value.Kind is R0InternalEventKind.SkiaDrawStarted
                or R0InternalEventKind.SkiaDrawCompleted
                or R0InternalEventKind.DrawFault).ToArray();
        var started = Assert.Single(drawEvents, value => value.Kind == R0InternalEventKind.SkiaDrawStarted);
        var fault = Assert.Single(drawEvents, value => value.Kind == R0InternalEventKind.DrawFault);
        Assert.DoesNotContain(drawEvents, value => value.Kind == R0InternalEventKind.SkiaDrawCompleted);
        Assert.Equal(correlation.RequestKey, started.RequestKey);
        Assert.Equal(correlation.RequestKey, fault.RequestKey);
        Assert.Equal(frame.HostingFrame, started.HostingFrame);
        Assert.Equal(frame.HostingFrame, fault.HostingFrame);
        Assert.Equal(frame.Generation, fault.Generation);
        Assert.Equal(frame.SubmissionRevision, fault.SubmissionRevision);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_B2b3_Correlation_on_and_off_keep_multi_source_pixels_and_frame_state_equal()
    {
        var context = GlobalMixedLabelContext();
        var queue = new RecordingR0Queue();
        var correlation = CreateSubmissionCorrelation(queue);
        await using var correlated = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        await using var uncorrelated = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        var bindingId = Guid.Parse("2a08f8d4-3030-4dd2-a112-525fc233a810");
        correlated.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(bindingId, "a"), new MixedGeometrySource("a"))]);
        uncorrelated.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(bindingId, "a"), new MixedGeometrySource("a"))]);
        correlated.StartWithCorrelation(correlation);
        uncorrelated.Start();

        using var withCorrelation = await AcquireAsync(correlated, static candidate => candidate.Items.Count > 0);
        using var withoutCorrelation = await AcquireAsync(uncorrelated, static candidate => candidate.Items.Count > 0);
        Assert.Equal(withoutCorrelation.Viewport, withCorrelation.Viewport);
        Assert.Equal(withoutCorrelation.Generation, withCorrelation.Generation);
        Assert.Equal(withoutCorrelation.SubmissionRevision, withCorrelation.SubmissionRevision);
        Assert.Equal(withoutCorrelation.Items.Count, withCorrelation.Items.Count);
        Assert.Null(withoutCorrelation.RequestCorrelationForTesting);
        Assert.Equal(correlation.RequestKey, withCorrelation.RequestCorrelationForTesting?.RequestKey);

        var uncorrelatedPixels = RenderMultiSourceFramePixels(withoutCorrelation);
        var correlatedPixels = RenderMultiSourceFramePixels(withCorrelation);
        Assert.Contains(correlatedPixels, static pixel => pixel != 0);
        Assert.Equal(uncorrelatedPixels, correlatedPixels);
        Assert.All(queue.Events.Where(value => value.Kind is R0InternalEventKind.SkiaDrawStarted
            or R0InternalEventKind.SkiaDrawCompleted), value =>
        {
            Assert.Equal(correlation.RequestKey, value.RequestKey);
            Assert.Equal(withCorrelation.HostingFrame, value.HostingFrame);
        });
        Assert.Equal(2, queue.Events.Count(value => value.Kind is R0InternalEventKind.SkiaDrawStarted
            or R0InternalEventKind.SkiaDrawCompleted));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_B2b1_Submitted_tick_is_captured_before_retirement_and_frame_acquisition()
    {
        var context = GlobalMixedLabelContext();
        var queue = new RecordingR0Queue();
        var correlation = CreateSubmissionCorrelation(queue);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        using (await AcquireAsync(session, static candidate => candidate.Items.Count > 0)) { }

        using var retirementStarted = new ManualResetEventSlim();
        using var releaseRetirement = new ManualResetEventSlim();
        var blockFirstCleanup = 0;
        session.RetirementCleanupStartedForTesting = () =>
        {
            if (Interlocked.Exchange(ref blockFirstCleanup, 1) != 0) return;
            retirementStarted.Set();
            if (!releaseRetirement.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The retirement cleanup barrier was not released.");
        };

        var submission = Task.Run(() => session.SetViewportWithCorrelation(ViewportAtZoom(2), correlation));
        Assert.True(retirementStarted.Wait(TimeSpan.FromSeconds(5)), "The old submission did not reach retirement.");
        MultiSourceMapFrame? frame = null;
        try
        {
            frame = await AcquireAsync(session, static candidate => candidate.Items.Count > 0);
        }
        finally
        {
            releaseRetirement.Set();
        }

        using (frame)
        {
            await submission.WaitAsync(TimeSpan.FromSeconds(5));
            var submitted = Assert.Single(queue.Events, value =>
                value.Kind == R0InternalEventKind.SessionSubmitted
                && value.RequestKey == correlation.RequestKey);
            var acquired = Assert.Single(queue.Events, value =>
                value.Kind == R0InternalEventKind.FrameAcquired
                && value.RequestKey == correlation.RequestKey);

            Assert.Equal(frame!.Generation, acquired.Generation);
            Assert.Equal(frame.SubmissionRevision, acquired.SubmissionRevision);
            Assert.True(submitted.StopwatchTicks <= acquired.StopwatchTicks,
                "The submission timestamp must be captured at commit, before retirement allows frame acquisition.");
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_B2b1_Failed_submission_does_not_adopt_or_emit_request_key()
    {
        var context = GlobalMixedLabelContext();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        var priorRevision = session.SubmissionRevision;
        var queue = new RecordingR0Queue();
        var correlation = CreateSubmissionCorrelation(queue);
        session.SubmissionFailureForTesting = static () => new InvalidOperationException("candidate failure");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            session.SetViewportWithCorrelation(ViewportAtZoom(2), correlation));

        Assert.Equal("candidate failure", failure.Message);
        Assert.Equal(priorRevision, session.SubmissionRevision);
        Assert.Empty(queue.Events);
        Assert.Empty(queue.ProducerFailures);

        session.SubmissionFailureForTesting = null;
        session.SetViewport(ViewportAtZoom(2));
        Assert.Empty(queue.Events);
        using var frame = await AcquireAsync(session, static candidate => candidate.Items.Count > 0);
        Assert.Null(frame.RequestCorrelationForTesting);
        Assert.Empty(queue.Events);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_B2b1_Originless_replacement_cannot_rekey_an_existing_frame()
    {
        var context = GlobalMixedLabelContext();
        var queue = new RecordingR0Queue();
        var correlation = CreateSubmissionCorrelation(queue);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.StartWithCorrelation(correlation);

        using var originalFrame = await AcquireAsync(session, static candidate => candidate.Items.Count > 0);
        var originalCapture = Assert.IsType<R0SubmissionCapture>(originalFrame.RequestCorrelationForTesting);
        Assert.Equal(correlation.RequestKey, originalCapture.RequestKey);

        session.SetViewport(ViewportAtZoom(2));
        using var replacementFrame = await AcquireAsync(session, static candidate => candidate.Items.Count > 0);

        Assert.Equal(correlation.RequestKey, originalCapture.RequestKey);
        Assert.Null(replacementFrame.RequestCorrelationForTesting);
        Assert.Equal(1, queue.Events.Count(value => value.Kind == R0InternalEventKind.SessionSubmitted));
        var acquired = Assert.Single(queue.Events, value => value.Kind == R0InternalEventKind.FrameAcquired);
        Assert.Equal(originalFrame.HostingFrame, acquired.HostingFrame);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_B2b1_Failed_new_candidate_preserves_previous_frame_correlation()
    {
        var context = GlobalMixedLabelContext();
        var queue = new RecordingR0Queue();
        var priorCorrelation = CreateSubmissionCorrelation(queue);
        var nextKey = new R0RequestKey(
            42,
            new MapCamera(new LngLat(139.8, 35.7), 4),
            new MapViewport(320, 240, 1.5));
        var nextCorrelation = priorCorrelation with
        {
            RequestKey = nextKey,
            Origin = new R0SubmissionOrigin(78, 32),
        };
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.StartWithCorrelation(priorCorrelation);

        using var originalFrame = await AcquireAsync(session, static candidate => candidate.Items.Count > 0);
        var originalCapture = Assert.IsType<R0SubmissionCapture>(originalFrame.RequestCorrelationForTesting);
        var priorRevision = originalFrame.SubmissionRevision;
        session.SubmissionFailureForTesting = static () => new InvalidOperationException("next candidate failed");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            session.SetViewportWithCorrelation(ViewportAtZoom(2), nextCorrelation));

        Assert.Equal("next candidate failed", failure.Message);
        Assert.Equal(priorRevision, session.SubmissionRevision);
        session.SubmissionFailureForTesting = null;
        using var laterFrame = await AcquireAsync(session, static candidate => candidate.Items.Count > 0);
        var laterCapture = Assert.IsType<R0SubmissionCapture>(laterFrame.RequestCorrelationForTesting);
        Assert.Equal(priorCorrelation.RequestKey, originalCapture.RequestKey);
        Assert.Equal(priorCorrelation.RequestKey, laterCapture.RequestKey);
        Assert.DoesNotContain(queue.Events, value =>
            value.Kind == R0InternalEventKind.SessionSubmitted
            && value.RequestKey == nextCorrelation.RequestKey);
        var acquired = Assert.Single(queue.Events, value =>
            value.Kind == R0InternalEventKind.FrameAcquired
            && value.HostingFrame == laterFrame.HostingFrame);
        Assert.Equal(priorCorrelation.RequestKey, acquired.RequestKey);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_B2b1_Producer_callback_failure_does_not_change_submission_or_frame_result()
    {
        var context = GlobalMixedLabelContext();
        var queue = new RecordingR0Queue(throwOnWrite: true);
        var correlation = CreateSubmissionCorrelation(queue);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);

        var startingRevision = session.SubmissionRevision;
        session.StartWithCorrelation(correlation);
        Assert.Equal(startingRevision + 1, session.SubmissionRevision);
        Assert.Empty(queue.Events);
        Assert.Single(queue.ProducerFailures);

        using var frame = await AcquireAsync(session, static candidate => candidate.Items.Count > 0);
        Assert.Equal(session.SubmissionRevision, frame.SubmissionRevision);
        Assert.NotNull(frame.RequestCorrelationForTesting);
        Assert.Equal(2, queue.ProducerFailures.Count);
        Assert.Empty(queue.Events);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task R0_B2b1_Rejected_measurement_queue_does_not_change_submission_or_frame_result()
    {
        var context = GlobalMixedLabelContext();
        var queue = new RecordingR0Queue(returnFalse: true);
        var correlation = CreateSubmissionCorrelation(queue);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);

        session.StartWithCorrelation(correlation);
        Assert.Equal(1, session.SubmissionRevision);
        Assert.Empty(queue.Events);
        Assert.Empty(queue.ProducerFailures);

        using var frame = await AcquireAsync(session, static candidate => candidate.Items.Count > 0);
        Assert.Equal(session.SubmissionRevision, frame.SubmissionRevision);
        Assert.NotNull(frame.RequestCorrelationForTesting);
        Assert.Empty(queue.Events);
        Assert.Empty(queue.ProducerFailures);
    }

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0b1_A3_D0b2_A6_PointAndLinePlanRendersOnceThroughSharedLinePhase()
    {
        var (context, binding, registration, collector) = PointAndLineStyle();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(context.Style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();

        var runtime = session.RuntimeForTesting!;
        var registry = runtime.LineRepeatPhaseRegistry;
        var lineInputs = new List<PreparedLabelData>();
        var previousLineObserver = CompositeLabelIdentityContext.LineInputObserverForTesting;
        CompositeLabelIdentityContext.LineInputObserverForTesting = identity => lineInputs.Add(identity);
        MultiSourceMapFrame frame;
        try
        {
            frame = await AcquireAsync(session, candidate =>
                candidate.IsComplete
                && candidate.LabelPlanForTesting.Placements.Count != 0
                && session.CurrentLinePhaseTokenForTesting is not null
                && registry.CommitEpoch != 0);
        }
        finally
        {
            CompositeLabelIdentityContext.LineInputObserverForTesting = previousLineObserver;
        }
        using (frame)
        {
        var plan = frame.LabelPlanForTesting;
        Assert.Contains(plan.Placements, static placement => placement.LineRepeatDisplayIdentity is null);
        var currentLineToken = Assert.IsType<LinePhasePresentationToken>(
            session.CurrentLinePhaseTokenForTesting);
        Assert.Equal(1UL, registry.CommitEpoch);
        Assert.Equal(1UL, currentLineToken.NextBuildAttemptSequence);
        Assert.Equal(0, currentLineToken.BuildPermitCount);
        Assert.Equal(0, registry.ContentKeyCount);
        Assert.Equal(0, registry.ActiveFrameKeyCount);
        Assert.NotEmpty(lineInputs);
        Assert.Contains(lineInputs, static input => input.Identity.StyleLayerId == "point");
        Assert.Contains(lineInputs, static input => input.Identity.StyleLayerId == "line");

        var stages = new List<string>();
        var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
        var geometryLayers = new List<string>();
        var previousLayer = SkiaTileRenderer.LayerDrawObserverForTesting;
        var labelDraws = new List<SkiaLabelDrawResourceDiagnosticsSnapshot>();
        var previousLabelDraws = SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = labelDraws.Add;
        SkiaTileRenderer.LayerDrawObserverForTesting = geometryLayers.Add;
        MultiSourceMapFrame.RenderStageObserverForTesting = stages.Add;
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            frame.Render(surface);
        }
        finally
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = previous;
            SkiaTileRenderer.LayerDrawObserverForTesting = previousLayer;
            SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting = previousLabelDraws;
        }
        Assert.NotEmpty(geometryLayers);
        Assert.Equal(frame.Items.Select(item => context.Style.Layers[item.DocumentLayerIndex].Id), geometryLayers);
        Assert.Equal("DrawLabels", stages[^1]);
        Assert.Equal(1, stages.Count(static stage => stage == "DrawLabels"));
        Assert.Equal(frame.Items.Count, geometryLayers.Count);
        var expectedGlyphDraws = plan.Placements.Sum(placement => placement.Glyphs.Count);
        Assert.True(expectedGlyphDraws > 0);
        Assert.Equal(expectedGlyphDraws, Assert.Single(labelDraws).GlyphDrawSubmitCount);

        frame.Dispose();
        frame.Dispose();
        Assert.True(plan.IsDisposed);
        Assert.Equal(1, frame.DisposeCountForTesting);
        Assert.Equal(1UL, registry.CommitEpoch);
        Assert.Equal(0, registry.ActiveFrameKeyCount);
        Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
        collector.Retire();
        }
    }

    [Fact]
    public void D0b2_A2l_LineStableContentUsesBindingIdentityAsFinalTieBreak()
    {
        var feature = LineRepeatFeatureDiscriminator.FromFeatureId(7);
        var firstBinding = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var secondBinding = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var first = new LineRepeatStableContentKey(
            "a", "land", "line", 1, LineSymbolRoleSet.Text,
            "road", new[] { "Test" }, string.Empty, feature,
            bindingId: firstBinding);
        var same = new LineRepeatStableContentKey(
            "a", "land", "line", 1, LineSymbolRoleSet.Text,
            "road", new[] { "Test" }, string.Empty, feature,
            bindingId: firstBinding);
        var rebound = new LineRepeatStableContentKey(
            "a", "land", "line", 1, LineSymbolRoleSet.Text,
            "road", new[] { "Test" }, string.Empty, feature,
            bindingId: secondBinding);

        Assert.Equal(first, same);
        Assert.Equal(first.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(first, rebound);
        Assert.True(first.CompareTo(rebound) < 0);
        Assert.Equal(firstBinding, first.BindingId);
        Assert.Equal(secondBinding, rebound.BindingId);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0b2_A2l_RebindingSameSourceChangesCompositePromotionDigest()
    {
        var first = await CaptureLinePromotionDigestAsync(
            Guid.Parse("11111111-1111-1111-1111-111111111111"));
        var rebound = await CaptureLinePromotionDigestAsync(
            Guid.Parse("22222222-2222-2222-2222-222222222222"));

        Assert.NotEqual(first, rebound);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0b2_A2l_A8l_RebindRejectsOldLinePlanPermitAndLateDiagnostics()
    {
        var context = GlobalLineContext(singleSource: true);
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            var binding = new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink);
            var oldIdentity = new CompositeSourceIdentity(
                Guid.Parse("11111111-1111-1111-1111-111111111111"), "a");
            var newIdentity = new CompositeSourceIdentity(
                Guid.Parse("22222222-2222-2222-2222-222222222222"), "a");
            await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
            session.SetContent(context.Style, binding, [new(oldIdentity, new LineGeometrySource("a"))]);
            session.Start();
            using (var initial = await AcquireAsync(session, static candidate =>
                       candidate.IsComplete
                       && candidate.LabelPlanForTesting.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Committed))
            {
            }

            var oldRuntime = session.RuntimeForTesting!;
            var oldToken = Assert.IsType<LinePhasePresentationToken>(session.CurrentLinePhaseTokenForTesting);
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            ResolvedLabelFramePlan<SkiaPreparedTile>? rejectedPlan = null;
            session.AfterCompositePointPlanForTesting = plan =>
            {
                rejectedPlan = plan;
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
            };
            var priorSequence = session.InvalidationSequence;
            session.QueueInvalidationForTesting(session.Generation);
            await WaitUntilAsync(() => session.InvalidationSequence > priorSequence);
            var acquisition = Task.Run(session.TryAcquireFrame);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

            session.SetContent(context.Style, binding, [new(newIdentity, new LineGeometrySource("a"))]);
            release.Set();
            Assert.Null(await acquisition.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.NotNull(rejectedPlan);
            Assert.True(rejectedPlan!.IsDisposed);
            await oldToken.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, oldToken.BuildPermitCount);
            Assert.Equal(0, oldRuntime.LineRepeatPhaseRegistry.ActiveFrameKeyCount);

            session.AfterCompositePointPlanForTesting = null;
            using var rebound = await AcquireAsync(session, static candidate =>
                candidate.IsComplete
                && candidate.LabelPlanForTesting.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Committed);
            Assert.All(
                rebound.LabelPlanForTesting.Placements.SelectMany(static placement => placement.DiagnosticLabels),
                trace => Assert.Equal(newIdentity, Assert.IsType<CompositeLabelIdentity>(trace.CompositeIdentity).Source));
            using (var surface = SkiaRenderSurface.CreateOwned(rebound.Viewport.Metrics))
            {
                rebound.Render(surface);
            }
            rebound.Dispose();
            var currentBundle = collector.GetExport().PresentationFrameBundles
                .Where(item => item.HostingFrame == rebound.HostingFrame)
                .Last();
            Assert.All(
                currentBundle.PresentationSnapshot.Events
                    .SelectMany(static item => new[] { item.Label, item.BlockingLabel })
                    .Where(static item => item?.CompositeIdentity is not null),
                trace => Assert.Equal(newIdentity, trace!.Value.CompositeIdentity!.Value.Source));
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0b2_A6_PartialLineInputIsProvisionalAndCompleteInputCommitsOnce()
    {
        var context = GlobalLineContext();
        var blocked = new BlockingLineGeometrySource("b");
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [
                new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new LineGeometrySource("a")),
                new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), blocked),
            ]);
        session.Start();
        var registry = session.RuntimeForTesting!.LineRepeatPhaseRegistry;

        using var partial = await AcquireAsync(session, frame =>
            !frame.IsComplete
            && frame.LabelPlanForTesting.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Provisional
            && frame.LabelPlanForTesting.Placements.Any(static item => item.LineRepeatDisplayIdentity is not null));
        Assert.Equal(0UL, registry.CommitEpoch);
        Assert.Equal(LinePhaseAttemptOutcome.Provisional, partial.LabelPlanForTesting.LinePhaseAttempt.Outcome);
        blocked.Release.TrySetResult(true);

        var complete = await AcquireAsync(session, frame =>
            frame.IsComplete
            && frame.LabelPlanForTesting.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Committed
            && registry.CommitEpoch == 1);
        Assert.Equal(LinePhaseAttemptOutcome.Committed, complete.LabelPlanForTesting.LinePhaseAttempt.Outcome);
        Assert.Equal(1UL, registry.CommitEpoch);
        Assert.Equal(1UL, session.CurrentLinePhaseTokenForTesting!.NextBuildAttemptSequence);
        Assert.True(registry.ContentKeyCount > 0);
        Assert.Equal(1, registry.ActiveFrameKeyCount);
        complete.Dispose();
        Assert.Equal(0, registry.ActiveFrameKeyCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0b2_A5_A6_TwoSourcesShareOneLineAttemptCollisionAndReplayPermit()
    {
        var context = GlobalLineContext();
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
            var a = new CompositeSourceIdentity(
                Guid.Parse("11111111-1111-1111-1111-111111111111"), "a");
            var b = new CompositeSourceIdentity(
                Guid.Parse("22222222-2222-2222-2222-222222222222"), "b");
            session.SetContent(
                context.Style,
                new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
                [new(a, new LineGeometrySource("a")), new(b, new LineGeometrySource("b"))]);
            session.Start();
            var runtime = session.RuntimeForTesting!;
            var frame = await AcquireAsync(session, static candidate =>
                candidate.IsComplete
                && candidate.LabelPlanForTesting.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Committed);
            var plan = frame.LabelPlanForTesting;
            var token = Assert.IsType<LinePhasePresentationToken>(session.CurrentLinePhaseTokenForTesting);
            Assert.True(plan.LinePhaseAttempt.DescriptorCount > 1);
            Assert.Equal(1UL, token.NextBuildAttemptSequence);
            Assert.Equal(0, token.BuildPermitCount);
            Assert.Equal(1UL, runtime.LineRepeatPhaseRegistry.CommitEpoch);
            Assert.Equal(1, runtime.LineRepeatPhaseRegistry.ActiveFrameKeyCount);
            var winnerSources = plan.Placements
                .Where(static placement => placement.LineRepeatDisplayIdentity is not null)
                .SelectMany(static placement => placement.DiagnosticLabels)
                .Select(static trace => Assert.IsType<CompositeLabelIdentity>(trace.CompositeIdentity).Source)
                .ToHashSet();
            Assert.NotEmpty(winnerSources);
            Assert.True(winnerSources.Count < 2, "Overlapping cross-source line candidates must have one global survivor source.");

            using (frame)
            using (var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics))
            {
                frame.Render(surface);
            }
            Assert.Equal(0, runtime.LineRepeatPhaseRegistry.ActiveFrameKeyCount);
            Assert.Equal(1, frame.DisposeCountForTesting);
            var bundle = Assert.Single(collector.GetExport().PresentationFrameBundles,
                item => item.HostingFrame == frame.HostingFrame);
            var observedSources = bundle.PresentationSnapshot.Events
                .SelectMany(static item => new[] { item.Label, item.BlockingLabel })
                .Where(static item => item?.CompositeIdentity is not null)
                .Select(static item => item!.Value.CompositeIdentity!.Value.Source)
                .ToHashSet();
            Assert.Contains(a, observedSources);
            Assert.Contains(b, observedSources);
            Assert.Contains(bundle.PresentationSnapshot.Events, static item =>
                item.Reason == LabelDiagnosticReason.CollisionBlocked
                && item.Label?.CompositeIdentity is not null
                && item.BlockingLabel?.CompositeIdentity is not null
                && item.Label.Value.CompositeIdentity.Value.Source
                    != item.BlockingLabel.Value.CompositeIdentity.Value.Source);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0b2_A6_CompleteEmptyCompositeCommitsOneGlobalPhase()
    {
        var context = GlobalLineContext();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new NoopResolver()),
            [
                new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new NoDataSource("a")),
                new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new NoDataSource("b")),
            ]);
        session.Start();
        var registry = session.RuntimeForTesting!.LineRepeatPhaseRegistry;

        using var frame = await AcquireAsync(session, candidate =>
            candidate.IsComplete && registry.CommitEpoch == 1);
        Assert.Empty(frame.Items);
        Assert.Empty(frame.LabelPlanForTesting.Placements);
        Assert.Equal(1UL, registry.CommitEpoch);
        Assert.Equal(0, registry.ContentKeyCount);
        Assert.Equal(0, registry.ActiveFrameKeyCount);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("late-twice", (int)LinePhaseAttemptOutcome.ProvisionalStale)]
    [InlineData("claim-rejected", (int)LinePhaseAttemptOutcome.Failed)]
    [InlineData("rebuild-failed", (int)LinePhaseAttemptOutcome.Failed)]
    public async Task D0b2_A6_LineDescriptorFailureNeverFallsBackToEmptyCommit(
        string failure,
        int expectedOutcome)
    {
        var rejectReached = 0;
        var firstAdvanced = 0;
        var secondAdvanced = 0;
        var rebuildReached = 0;
        var context = GlobalLineContext(singleSource: true);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.LineCandidateHooksForTesting = new PointLabelCandidatePlannerTestHooks
        {
            BeforeLineRepeatResolveAttempt = attempt =>
            {
                if (failure == "late-twice" && attempt <= 2
                    || failure == "rebuild-failed" && attempt == 1)
                {
                    session.RuntimeForTesting!.AdvanceLineLabelPrerequisiteRevisionForTesting();
                    if (attempt == 1) Interlocked.Increment(ref firstAdvanced);
                    if (attempt == 2) Interlocked.Increment(ref secondAdvanced);
                }
            },
            RejectLineRepeatCommitClaim = () =>
            {
                if (failure != "claim-rejected") return false;
                Interlocked.Increment(ref rejectReached);
                return true;
            },
            FailLineRepeatRebuild = attempt =>
            {
                if (failure != "rebuild-failed" || attempt != 2) return false;
                Interlocked.Increment(ref rebuildReached);
                return true;
            },
        };
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new LineGeometrySource("a"))]);
        session.Start();
        var runtime = session.RuntimeForTesting!;

        var frame = await AcquireAsync(session, candidate => AcceptsInjectedLineFailureFrame(
            candidate.IsComplete,
            candidate.LabelPlanForTesting.LinePhaseAttempt,
            (LinePhaseAttemptOutcome)expectedOutcome,
            failure switch
            {
                "late-twice" => Volatile.Read(ref firstAdvanced) > 0 && Volatile.Read(ref secondAdvanced) > 0,
                "claim-rejected" => Volatile.Read(ref rejectReached) > 0,
                "rebuild-failed" => Volatile.Read(ref rebuildReached) > 0,
                _ => false,
            }));
        using (frame)
        {
            var attempt = frame.LabelPlanForTesting.LinePhaseAttempt;
            Assert.True(frame.IsComplete);
            Assert.True(attempt.DescriptorCount > 0);
            Assert.Equal((LinePhaseAttemptOutcome)expectedOutcome, attempt.Outcome);
            switch (failure)
            {
                case "late-twice":
                    Assert.True(Volatile.Read(ref firstAdvanced) > 0);
                    Assert.True(Volatile.Read(ref secondAdvanced) > 0);
                    break;
                case "claim-rejected":
                    Assert.True(Volatile.Read(ref rejectReached) > 0);
                    break;
                case "rebuild-failed":
                    Assert.True(Volatile.Read(ref firstAdvanced) > 0);
                    Assert.True(Volatile.Read(ref rebuildReached) > 0);
                    break;
            }
            Assert.Equal(0UL, runtime.LineRepeatPhaseRegistry.CommitEpoch);
            Assert.Equal(0, runtime.LineRepeatPhaseRegistry.ActiveFrameKeyCount);
            Assert.Equal(0, session.CurrentLinePhaseTokenForTesting!.BuildPermitCount);
        }
        Assert.Equal(1, frame.DisposeCountForTesting);
    }

    private static bool AcceptsInjectedLineFailureFrame(
        bool isComplete,
        LinePhaseAttemptResult attempt,
        LinePhaseAttemptOutcome expectedOutcome,
        bool injectionReached) =>
        isComplete && attempt.HasLineDescriptors
        && attempt.Outcome == expectedOutcome && injectionReached;

    [Fact]
    public void InjectedLineFailureAcceptanceTruthTable()
    {
        foreach (var complete in new[] { false, true })
        foreach (var descriptors in new[] { 0, 1 })
        foreach (var reached in new[] { false, true })
        foreach (var actual in Enum.GetValues<LinePhaseAttemptOutcome>())
        foreach (var expected in new[] { LinePhaseAttemptOutcome.Failed, LinePhaseAttemptOutcome.ProvisionalStale })
        {
            var accepted = complete && descriptors == 1 && reached && actual == expected;
            Assert.Equal(accepted, AcceptsInjectedLineFailureFrame(
                complete, new LinePhaseAttemptResult(descriptors, actual), expected, reached));
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task InjectedLineFailureThreeCasesForFiftyIterations()
    {
        for (var iteration = 0; iteration < 50; iteration++)
        {
            await D0b2_A6_LineDescriptorFailureNeverFallsBackToEmptyCommit("late-twice", (int)LinePhaseAttemptOutcome.ProvisionalStale);
            await D0b2_A6_LineDescriptorFailureNeverFallsBackToEmptyCommit("claim-rejected", (int)LinePhaseAttemptOutcome.Failed);
            await D0b2_A6_LineDescriptorFailureNeverFallsBackToEmptyCommit("rebuild-failed", (int)LinePhaseAttemptOutcome.Failed);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0b2_A7_SixteenRetiredTokensReadmitOnlyLatestWithOneInvalidation()
    {
        var context = GlobalLineContext(singleSource: true);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new NoDataSource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
        var owners = new List<LinePhaseBuildPermitOwner>();
        Action? queued = null;
        var queueCalls = 0;
        session.LinePhaseReadmissionQueueForTesting = action =>
        {
            Assert.Null(queued);
            Interlocked.Increment(ref queueCalls);
            queued = action;
            return true;
        };
        var invalidations = 0;
        var readmissionInvalidations = 0;
        session.LinePhaseReadmissionInvalidationQueuedForTesting =
            () => Interlocked.Increment(ref readmissionInvalidations);
        session.FrameInvalidated += (_, _) => Interlocked.Increment(ref invalidations);

        try
        {
            for (var revision = 100L; revision < 116L; revision++)
            {
                session.PromoteLinePhaseTokenForTesting(revision);
                var token = Assert.IsType<LinePhasePresentationToken>(
                    session.CurrentLinePhaseTokenForTesting);
                Assert.True(token.TryAcquireBuildAttempt(out var owner, out _));
                owners.Add(Assert.IsType<LinePhaseBuildPermitOwner>(owner));
            }

            session.PromoteLinePhaseTokenForTesting(116);
            session.PromoteLinePhaseTokenForTesting(117);
            session.PromoteLinePhaseTokenForTesting(118);
            Assert.Null(session.CurrentLinePhaseTokenForTesting);
            Assert.Equal(16, session.RetainedLinePhaseTokenCountForTesting);
            Assert.Equal(118, session.SuppressedLinePhasePromotionRevisionForTesting);

            owners[0].Dispose();
            await WaitUntilAsync(() => queued is not null);
            owners[1].Dispose();
            Assert.Equal(1, Volatile.Read(ref queueCalls));
            Assert.True(session.LinePhaseReadmissionScheduledForTesting);
            queued!();
            await WaitUntilAsync(() => session.CurrentLinePhaseTokenForTesting is not null);
            Assert.Equal(118, session.CurrentLinePhaseTokenForTesting!.PromotionGeneration);
            await WaitUntilAsync(() => Volatile.Read(ref invalidations) == 1);
            Assert.Equal(1, Volatile.Read(ref invalidations));
            Assert.Equal(1, Volatile.Read(ref readmissionInvalidations));
            Assert.Equal(0UL, session.ActiveLinePhaseReadmissionTicketForTesting);
            Assert.False(session.LinePhaseReadmissionScheduledForTesting);
            Assert.Equal(0, session.SuppressedLinePhasePromotionRevisionForTesting);
        }
        finally
        {
            foreach (var owner in owners) owner.Dispose();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0b2_A8l_StopMakesDelayedReadmissionWorkerAStaleNoOp()
    {
        var context = GlobalLineContext(singleSource: true);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new NoDataSource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
        var owners = new List<LinePhaseBuildPermitOwner>();
        Action? queued = null;
        session.LinePhaseReadmissionQueueForTesting = action =>
        {
            queued = action;
            return true;
        };
        var invalidations = 0;
        var readmissionInvalidations = 0;
        session.LinePhaseReadmissionInvalidationQueuedForTesting =
            () => Interlocked.Increment(ref readmissionInvalidations);
        session.FrameInvalidated += (_, _) => Interlocked.Increment(ref invalidations);

        try
        {
            for (var revision = 200L; revision < 216L; revision++)
            {
                session.PromoteLinePhaseTokenForTesting(revision);
                var token = Assert.IsType<LinePhasePresentationToken>(
                    session.CurrentLinePhaseTokenForTesting);
                Assert.True(token.TryAcquireBuildAttempt(out var owner, out _));
                owners.Add(Assert.IsType<LinePhaseBuildPermitOwner>(owner));
            }
            session.PromoteLinePhaseTokenForTesting(216);
            owners[0].Dispose();
            await WaitUntilAsync(() => queued is not null);

            session.Stop();
            queued!();
            Assert.Null(session.CurrentLinePhaseTokenForTesting);
            Assert.Equal(0, session.SuppressedLinePhasePromotionRevisionForTesting);
            Assert.Equal(0UL, session.ActiveLinePhaseReadmissionTicketForTesting);
            Assert.False(session.LinePhaseReadmissionScheduledForTesting);
            Assert.Equal(0, Volatile.Read(ref invalidations));
            Assert.Equal(0, Volatile.Read(ref readmissionInvalidations));
        }
        finally
        {
            foreach (var owner in owners) owner.Dispose();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0b2_A7_A8l_DisposeMakesQueuedReadmissionStaleAndDrainsOwnersOnce()
    {
        var context = GlobalLineContext(singleSource: true);
        var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new NoDataSource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
        Action? queued = null;
        session.LinePhaseReadmissionQueueForTesting = action =>
        {
            queued = action;
            return true;
        };
        var invalidations = 0;
        session.LinePhaseReadmissionInvalidationQueuedForTesting = () =>
            Interlocked.Increment(ref invalidations);
        var owners = new List<LinePhaseBuildPermitOwner>();
        try
        {
            for (var revision = 800L; revision < 816L; revision++)
            {
                session.PromoteLinePhaseTokenForTesting(revision);
                Assert.True(session.CurrentLinePhaseTokenForTesting!
                    .TryAcquireBuildAttempt(out var owner, out _));
                owners.Add(Assert.IsType<LinePhaseBuildPermitOwner>(owner));
            }
            session.PromoteLinePhaseTokenForTesting(816);
            owners[0].Dispose();
            await WaitUntilAsync(() => queued is not null);

            var disposing = session.DisposeAsync().AsTask();
            queued!();
            Assert.False(session.LinePhaseReadmissionScheduledForTesting);
            Assert.Equal(0UL, session.ActiveLinePhaseReadmissionTicketForTesting);
            Assert.Equal(0, Volatile.Read(ref invalidations));
            foreach (var owner in owners) owner.Dispose();
            await disposing.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(session.CurrentLinePhaseTokenForTesting);
            Assert.Equal(0, session.RetainedLinePhaseTokenCountForTesting);
        }
        finally
        {
            foreach (var owner in owners) owner.Dispose();
            await session.DisposeAsync();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task D0b2_A7_QueueRejectOrThrowCleansTicketAndReadmitsSynchronously(bool throws)
    {
        var context = GlobalLineContext(singleSource: true);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new NoDataSource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
        Action? retained = null;
        session.LinePhaseReadmissionQueueForTesting = action =>
        {
            retained = action;
            if (throws) throw new InvalidOperationException("synthetic queue failure");
            return false;
        };
        var invalidations = 0;
        var readmissionInvalidations = 0;
        session.LinePhaseReadmissionInvalidationQueuedForTesting =
            () => Interlocked.Increment(ref readmissionInvalidations);
        session.FrameInvalidated += (_, _) => Interlocked.Increment(ref invalidations);
        var owners = new List<LinePhaseBuildPermitOwner>();
        try
        {
            for (var revision = 300L; revision < 316L; revision++)
            {
                session.PromoteLinePhaseTokenForTesting(revision);
                var token = Assert.IsType<LinePhasePresentationToken>(
                    session.CurrentLinePhaseTokenForTesting);
                Assert.True(token.TryAcquireBuildAttempt(out var owner, out _));
                owners.Add(Assert.IsType<LinePhaseBuildPermitOwner>(owner));
            }
            session.PromoteLinePhaseTokenForTesting(316);

            owners[0].Dispose();
            await WaitUntilAsync(() => session.CurrentLinePhaseTokenForTesting is not null);
            await WaitUntilAsync(() => Volatile.Read(ref invalidations) == 1);
            Assert.False(session.LinePhaseReadmissionScheduledForTesting);
            Assert.Equal(0UL, session.ActiveLinePhaseReadmissionTicketForTesting);
            Assert.Equal(316, session.CurrentLinePhaseTokenForTesting!.PromotionGeneration);
            Assert.Equal(1, Volatile.Read(ref readmissionInvalidations));
            if (throws)
            {
                Assert.NotNull(retained);
                retained!();
                Assert.Equal(1, Volatile.Read(ref invalidations));
            }
        }
        finally
        {
            foreach (var owner in owners) owner.Dispose();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task D0b2_A7_WorkerThrowAndInvalidationCallbackReentryLeaveNoTicket(
        bool crossThread)
    {
        var context = GlobalLineContext(singleSource: true);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new NoDataSource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
        Action? queued = null;
        session.LinePhaseReadmissionQueueForTesting = action =>
        {
            queued = action;
            return true;
        };
        session.LinePhaseReadmissionWorkerForTesting = () =>
            throw new InvalidOperationException("synthetic worker failure");
        var callbackCount = 0;
        session.LinePhaseReadmissionInvalidationQueuedForTesting = () =>
        {
            Assert.False(session.IsGateEnteredForTesting);
            Interlocked.Increment(ref callbackCount);
            var current = HeadlessRenderTests.Viewport();
            var changed = new ViewportSnapshot(
                new CameraState(
                    current.Camera.CenterWorld,
                    current.Camera.Zoom + 1,
                    current.Camera.BearingDegrees,
                    current.Camera.PaddingLogical),
                current.Metrics);
            if (crossThread)
            {
                Task.Run(() => session.SetViewport(changed))
                    .GetAwaiter().GetResult();
            }
            else
            {
                session.SetViewport(changed);
            }
        };
        var owners = new List<LinePhaseBuildPermitOwner>();
        try
        {
            for (var revision = 700L; revision < 716L; revision++)
            {
                session.PromoteLinePhaseTokenForTesting(revision);
                Assert.True(session.CurrentLinePhaseTokenForTesting!
                    .TryAcquireBuildAttempt(out var owner, out _));
                owners.Add(Assert.IsType<LinePhaseBuildPermitOwner>(owner));
            }
            session.PromoteLinePhaseTokenForTesting(716);
            owners[0].Dispose();
            await WaitUntilAsync(() => queued is not null);
            queued!();

            Assert.Equal(1, Volatile.Read(ref callbackCount));
            Assert.False(session.LinePhaseReadmissionScheduledForTesting);
            Assert.Equal(0UL, session.ActiveLinePhaseReadmissionTicketForTesting);
            Assert.Equal(0, session.SuppressedLinePhasePromotionRevisionForTesting);
            Assert.Null(session.CurrentLinePhaseTokenForTesting);
        }
        finally
        {
            foreach (var owner in owners) owner.Dispose();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0b2_A7_TicketMaxValueTransitionsToSynchronousReadmissionWithoutStuckState()
    {
        var context = GlobalLineContext(singleSource: true);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new NoDataSource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
        Action? queued = null;
        var queueCalls = 0;
        session.LinePhaseReadmissionQueueForTesting = action =>
        {
            Interlocked.Increment(ref queueCalls);
            queued = action;
            return true;
        };
        var invalidations = 0;
        session.FrameInvalidated += (_, _) => Interlocked.Increment(ref invalidations);
        var owners = new List<LinePhaseBuildPermitOwner>();
        try
        {
            session.SetLinePhaseReadmissionTicketCounterForTesting(ulong.MaxValue - 1);
            Fill(500);
            owners[0].Dispose();
            await WaitUntilAsync(() => queued is not null);
            Assert.Equal(ulong.MaxValue, session.LinePhaseReadmissionTicketCounterForTesting);
            Assert.Equal(ulong.MaxValue, session.ActiveLinePhaseReadmissionTicketForTesting);
            queued!();
            await WaitUntilAsync(() => session.CurrentLinePhaseTokenForTesting is not null);
            await WaitUntilAsync(() => Volatile.Read(ref invalidations) == 1);
            Assert.False(session.LinePhaseReadmissionScheduledForTesting);
            Assert.Equal(0UL, session.ActiveLinePhaseReadmissionTicketForTesting);

            foreach (var owner in owners) owner.Dispose();
            owners.Clear();
            queued = null;
            Fill(600);
            owners[0].Dispose();
            await WaitUntilAsync(() => session.CurrentLinePhaseTokenForTesting is not null);
            await WaitUntilAsync(() => Volatile.Read(ref invalidations) == 2);
            Assert.Null(queued);
            Assert.Equal(1, Volatile.Read(ref queueCalls));
            Assert.Equal(ulong.MaxValue, session.LinePhaseReadmissionTicketCounterForTesting);
            Assert.False(session.LinePhaseReadmissionScheduledForTesting);
            Assert.Equal(0UL, session.ActiveLinePhaseReadmissionTicketForTesting);
        }
        finally
        {
            foreach (var owner in owners) owner.Dispose();
        }

        void Fill(long firstRevision)
        {
            for (var revision = firstRevision; revision < firstRevision + 16; revision++)
            {
                session.PromoteLinePhaseTokenForTesting(revision);
                var token = Assert.IsType<LinePhasePresentationToken>(
                    session.CurrentLinePhaseTokenForTesting);
                Assert.True(token.TryAcquireBuildAttempt(out var owner, out _));
                owners.Add(Assert.IsType<LinePhaseBuildPermitOwner>(owner));
            }
            session.PromoteLinePhaseTokenForTesting(firstRevision + 16);
            Assert.Null(session.CurrentLinePhaseTokenForTesting);
        }
    }

    [Fact]
    public void D0b2_A9l_OneSourceLineRegistrySemanticsMatchAfterIdentityNormalization()
    {
        using var singleRegistry = new LineRepeatPhaseRegistry(1);
        using var compositeRegistry = new LineRepeatPhaseRegistry(1);
        var bindingId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var singleDescriptor = Descriptor(default, null);
        var compositeIdentity = new CompositeLabelIdentity(
            new CompositeSourceIdentity(bindingId, "a"),
            singleDescriptor.PreparedIdentity);
        var compositeDescriptor = Descriptor(bindingId, compositeIdentity);
        var key = new LineRepeatPhaseFrameKey(
            1, 1, 1, 1, 1, LineRepeatPhaseInputState.Committed, 1);

        using var single = singleRegistry.Resolve(key, [singleDescriptor]);
        using var composite = compositeRegistry.Resolve(key, [compositeDescriptor]);
        Assert.Equal(Normalize(single), Normalize(composite));
        Assert.Equal(1, singleRegistry.ActiveFrameKeyCount);
        Assert.Equal(1, compositeRegistry.ActiveFrameKeyCount);

        using var singleReplay = singleRegistry.Resolve(key, [singleDescriptor]);
        using var compositeReplay = compositeRegistry.Resolve(key, [compositeDescriptor]);
        Assert.True(singleReplay.Replayed);
        Assert.True(compositeReplay.Replayed);
        Assert.Equal(Normalize(singleReplay), Normalize(compositeReplay));
        Assert.Equal(1UL, singleRegistry.CommitEpoch);
        Assert.Equal(1UL, compositeRegistry.CommitEpoch);

        static string[] Normalize(LineRepeatPhaseResolveResult result) =>
            result.Descriptors.Select(static item =>
                    $"{item.Descriptor.PreparedIdentity.SourceId}/" +
                    $"{item.Descriptor.PreparedIdentity.StyleLayerId}/" +
                    $"{item.Descriptor.SourcePartOrdinal}/" +
                    $"{item.Descriptor.RawRepeatOrdinal}/" +
                    $"{item.DisplayIdentity.Kind}/" +
                    $"{item.CanonicalWorldAnchor.X:R}/{item.CanonicalWorldAnchor.Y:R}")
                .ToArray();

        static LineRepeatPhaseDescriptor Descriptor(
            Guid bindingId,
            CompositeLabelIdentity? compositeIdentity)
        {
            var placement = new TilePlacement(new TileId(1, 0, 0), 0);
            var prepared = new PreparedLabelIdentity(
                "a", placement.Tile, new TileContentRevision(1), 1,
                "line", 0, "land", 7, 0);
            var stable = new LineRepeatStableContentKey(
                "a", "land", "line", 0, LineSymbolRoleSet.Text,
                "Road", new[] { "Test" }, string.Empty,
                LineRepeatFeatureDiscriminator.FromFeatureId(7),
                bindingId);
            var presentation = new LineRepeatPresentationKey(
                24, 1.2, 0, 0, 0, 0, 0, false, false, false, null, 250);
            var support = new LineSupportFingerprint(
                new WorldXY(10, 20), new WorldXY(9, 20), new WorldXY(11, 20),
                new ScreenPoint(10, 20), new ScreenPoint(9, 20), new ScreenPoint(11, 20),
                0, 0);
            return new LineRepeatPhaseDescriptor(
                0, prepared, placement, MapPresentationOrigin.Target,
                stable, presentation, support, 10, 0, 0,
                new StableGroupOrderKey(
                    new StableSourceLayerIdentity("a", "line"),
                    placement, 7, 0, bindingId),
                CompositeIdentity: compositeIdentity);
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task D0b2_A9l_OneBranchSessionMatchesMapSessionForLineAndMixedFrames(bool mixed)
    {
        var context = mixed ? GlobalMixedLabelContext() : GlobalLineContext(singleSource: true);
        var single = await CaptureSingleSourceLineParityAsync(context, multiSource: false, mixed);
        var multi = await CaptureSingleSourceLineParityAsync(context, multiSource: true, mixed);

        Assert.Equal(single.Pixels, multi.Pixels);
        Assert.Equal(single.Placements.Length, multi.Placements.Length);
        // Placement coordinates can differ in their last binary digits across the two paths.
        // Only X/Y get a tolerance (one millionth of a screen pixel).
        for (var i = 0; i < single.Placements.Length; i++)
        {
            var expected = single.Placements[i];
            var actual = multi.Placements[i];
            Assert.Equal(expected.Identity, actual.Identity);
            Assert.InRange(Math.Abs(expected.Position.X - actual.Position.X), 0, 1e-6);
            Assert.InRange(Math.Abs(expected.Position.Y - actual.Position.Y), 0, 1e-6);
        }
        Assert.Equal(single.Events, multi.Events);
        Assert.Equal(single.TerminalReason, multi.TerminalReason);
        Assert.Equal(single.LineOutcome, multi.LineOutcome);
        Assert.Equal(single.DescriptorCount, multi.DescriptorCount);
        Assert.True(single.SequencesStrictlyIncrease);
        Assert.True(multi.SequencesStrictlyIncrease);
        Assert.Equal(single.PinCount, single.ReleasedPinCount);
        Assert.Equal(multi.PinCount, multi.ReleasedPinCount);
        Assert.Equal(1, single.FrameDisposeCount);
        Assert.Equal(1, multi.FrameDisposeCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0b2_A9l_OneBranchReadmissionMatchesMapSessionCountsAndState()
    {
        var single = await CaptureLineReadmissionParityAsync(multiSource: false);
        var multi = await CaptureLineReadmissionParityAsync(multiSource: true);

        Assert.Equal(single, multi);
        Assert.Equal(916, single.CurrentPromotionRevision);
        Assert.Equal(1, single.QueueCalls);
        Assert.Equal(1, single.InvalidationCount);
        Assert.Equal(15, single.RetainedCount);
        Assert.False(single.Scheduled);
        Assert.Equal(0UL, single.ActiveTicket);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0b2_A9l_OneBranchProvisionalThenCommittedMatchesMapSession()
    {
        var single = await CaptureProgressiveSessionAsync(multiSource: false);
        var multi = await CaptureProgressiveSessionAsync(multiSource: true);

        Assert.True(single.ProvisionalNonEmpty);
        Assert.True(multi.ProvisionalNonEmpty);
        Assert.Equal(LinePhaseAttemptOutcome.Provisional, single.ProvisionalOutcome);
        Assert.Equal(LinePhaseAttemptOutcome.Provisional, multi.ProvisionalOutcome);
        Assert.Equal(LinePhaseAttemptOutcome.Committed, single.FinalOutcome);
        Assert.Equal(LinePhaseAttemptOutcome.Committed, multi.FinalOutcome);
        Assert.Equal(single.FinalDescriptorCount, multi.FinalDescriptorCount);
        Assert.Equal(single.FinalPlacements, multi.FinalPlacements);
        Assert.Equal(single.FinalPixels, multi.FinalPixels);
        // Four tiles, two line anchors59/309 per tile, no point layer.
        Assert.Equal(8, single.FinalDescriptorCount);
        Assert.Equal(8, single.FinalPlacements.Length);
        Assert.Equal(1UL, single.CommitEpoch);
        Assert.Equal(1UL, multi.CommitEpoch);
        Assert.Equal(0, single.ActiveFrameKeyCount);
        Assert.Equal(0, multi.ActiveFrameKeyCount);
        Assert.Equal(1, single.ProvisionalDisposeCount);
        Assert.Equal(1, multi.ProvisionalDisposeCount);
        Assert.Equal(1, single.FinalDisposeCount);
        Assert.Equal(1, multi.FinalDisposeCount);
        Assert.Equal(0, single.ActiveFetchCount);
        Assert.Equal(0, multi.ActiveFetchCount);
        Assert.Equal(0, single.UnfinishedReleaseCount);
        Assert.Equal(0, multi.UnfinishedReleaseCount);
        Assert.True(single.SessionClean);
        Assert.True(multi.SessionClean);
    }

    [Fact]
    public void P8_3_C1F_A9lProgressionOracleAcceptsIndependentLegalSchedules()
    {
        Assert.True(AcceptProgression(
            [
                new(LinePhaseAttemptOutcome.Provisional, 3, HasDrawable: true, IsComplete: false),
                new(LinePhaseAttemptOutcome.Committed, 4, HasDrawable: true, IsComplete: true),
            ],
            expectedFinalDescriptorCount: 4));
        Assert.True(AcceptProgression(
            [
                new(LinePhaseAttemptOutcome.Provisional, 4, HasDrawable: true, IsComplete: false),
                new(LinePhaseAttemptOutcome.Committed, 4, HasDrawable: true, IsComplete: true),
            ],
            expectedFinalDescriptorCount: 4));
        Assert.False(AcceptProgression(
            [
                new(LinePhaseAttemptOutcome.Committed, 3, HasDrawable: true, IsComplete: false),
                new(LinePhaseAttemptOutcome.Committed, 4, HasDrawable: true, IsComplete: true),
            ],
            expectedFinalDescriptorCount: 4));
        Assert.False(AcceptProgression(
            [
                new(LinePhaseAttemptOutcome.Provisional, 0, HasDrawable: false, IsComplete: false),
                new(LinePhaseAttemptOutcome.Committed, 4, HasDrawable: true, IsComplete: true),
            ],
            expectedFinalDescriptorCount: 4));
        Assert.False(AcceptProgression(
            [
                new(LinePhaseAttemptOutcome.Committed, 3, HasDrawable: true, IsComplete: false),
                new(LinePhaseAttemptOutcome.Provisional, 4, HasDrawable: true, IsComplete: false),
                new(LinePhaseAttemptOutcome.Committed, 4, HasDrawable: true, IsComplete: true),
            ],
            expectedFinalDescriptorCount: 4));
        Assert.False(AcceptProgression(
            [
                new(LinePhaseAttemptOutcome.Provisional, 0, HasDrawable: false, IsComplete: false),
                new(LinePhaseAttemptOutcome.Provisional, 4, HasDrawable: true, IsComplete: false),
                new(LinePhaseAttemptOutcome.Committed, 4, HasDrawable: true, IsComplete: true),
            ],
            expectedFinalDescriptorCount: 4));
        Assert.False(AcceptProgression(
            [
                new(LinePhaseAttemptOutcome.Provisional, 3, HasDrawable: true, IsComplete: false),
            ],
            expectedFinalDescriptorCount: 4));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P8_3_C1F_A2_TestPresentationOwnerKeepsPresentableFrameAcrossRejectsAndSwapsAtomically()
    {
        await ExerciseSinglePresentationOwnerAsync();
        await ExerciseMultiPresentationOwnerAsync();
    }

    [Fact]
    public void P8_3_C1F_A9lSourceShapeDoesNotComparePartialCountSequences()
    {
        var source = ReadCurrentTestSource();
        var start = source.IndexOf(
            "public async Task D0b2_A9l_OneBranchProvisionalThenCommittedMatchesMapSession()",
            StringComparison.Ordinal);
        var end = source.IndexOf(
            "public async Task D0b2_A9l_LineCapableCompleteEmptyCommitsAndCleansUpWithSessionParity()",
            start,
            StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var body = source.Substring(start, end - start);
        Assert.DoesNotContain("DescriptorCounts", body, StringComparison.Ordinal);
        Assert.DoesNotContain("ProvisionalPlacements", body, StringComparison.Ordinal);
        Assert.Contains("FinalPlacements", body, StringComparison.Ordinal);
        Assert.Contains("FinalPixels", body, StringComparison.Ordinal);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0b2_A9l_LineCapableCompleteEmptyCommitsAndCleansUpWithSessionParity()
    {
        var single = await CaptureCompleteEmptyLineParityAsync(multiSource: false);
        var multi = await CaptureCompleteEmptyLineParityAsync(multiSource: true);

        Assert.Equal(single.Pixels, multi.Pixels);
        Assert.Equal(single.Events, multi.Events);
        Assert.Equal(single.LineOutcome, multi.LineOutcome);
        Assert.Equal(single.DescriptorCount, multi.DescriptorCount);
        Assert.Equal(single.CommitEpoch, multi.CommitEpoch);
        Assert.Equal(single.ContentKeyCount, multi.ContentKeyCount);
        Assert.Equal(single.ActiveFrameKeyCount, multi.ActiveFrameKeyCount);
        Assert.Equal(single.TerminalReason, multi.TerminalReason);
        Assert.Equal(single.SequencesStrictlyIncrease, multi.SequencesStrictlyIncrease);
        Assert.Equal(single.InvalidationCount, multi.InvalidationCount);
        Assert.Equal(single.ReadmissionQueueCount, multi.ReadmissionQueueCount);
        Assert.Equal(single.PinCount, multi.PinCount);
        Assert.Equal(single.ReleasedPinCount, multi.ReleasedPinCount);
        Assert.Equal(single.PlanDisposed, multi.PlanDisposed);
        Assert.Equal(single.FrameDisposeCount, multi.FrameDisposeCount);
        Assert.Equal(single.TokenDrained, multi.TokenDrained);
        Assert.Equal(single.CurrentTokenCleared, multi.CurrentTokenCleared);
        Assert.Equal(single.RetainedTokenCount, multi.RetainedTokenCount);
        Assert.Equal(LinePhaseAttemptOutcome.NoDescriptors, single.LineOutcome);
        Assert.Equal(0, single.DescriptorCount);
        Assert.Equal(1UL, single.CommitEpoch);
        Assert.Equal(0, single.ContentKeyCount);
        Assert.Equal(0, single.ActiveFrameKeyCount);
        Assert.Equal(LabelPresentationTerminalReason.NoLabelPlacements, single.TerminalReason);
        Assert.True(single.SequencesStrictlyIncrease);
        Assert.Equal(0, single.InvalidationCount);
        Assert.Equal(0, single.ReadmissionQueueCount);
        Assert.Equal(single.PinCount, single.ReleasedPinCount);
        Assert.True(single.PlanDisposed);
        Assert.Equal(1, single.FrameDisposeCount);
        Assert.True(single.TokenDrained);
        Assert.True(single.CurrentTokenCleared);
        Assert.Equal(0, single.RetainedTokenCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P8_3_C1F_ControlledTargetReadinessProvesMapThreeToFourAndMultiCompleteFour()
    {
        var context = GlobalMixedLabelContext();

        var oneCasePerTarget = new List<ControlledReadinessAttempt>();
        for (var targetIndex = 0; targetIndex < 4; targetIndex++)
        {
            oneCasePerTarget.Add(await CaptureControlledReadinessAttemptAsync(
                context,
                targetIndex,
                CanonicalEarlyEvents,
                CanonicalLateEvents));
        }

        var matching = oneCasePerTarget
            .Where(attempt => attempt.MapEarly.SequenceEqual(CanonicalEarlyEvents, StringComparer.Ordinal))
            .ToArray();
        Assert.True(
            matching.Length == 1,
            $"Expected exactly one early three-placement case, observed {matching.Length}: "
            + string.Join(" || ", oneCasePerTarget.Select(attempt =>
                $"{attempt.HeldTargetIndex}=[{string.Join(";", attempt.MapEarly)}]")));
        var selectedIndex = matching[0].HeldTargetIndex;

        var proof = await CaptureReadinessProofAsync(
            context,
            selectedIndex,
            CanonicalEarlyEvents,
            CanonicalLateEvents);
        AssertCanonicalEarlySignature(proof.Early);
        AssertCanonicalLateSignature(proof.Late);
        AssertCanonicalMultiSignature(proof.Multi);
        AssertCanonicalProofEntries(proof);

        var repeatedMap = new List<ControlledReadinessAttempt>();
        var repeatedMulti = new List<ControlledMultiReadinessAttempt>();
        for (var run = 0; run < RequiredReadinessRepetitions; run++)
        {
            repeatedMap.Add(await CaptureControlledReadinessAttemptAsync(
                context,
                selectedIndex,
                CanonicalEarlyEvents,
                CanonicalLateEvents));
            repeatedMulti.Add(await CaptureControlledMultiReadinessAttemptAsync(
                context,
                selectedIndex,
                CanonicalLateEvents));
        }

        Assert.True(repeatedMap.Count == RequiredReadinessRepetitions);
        Assert.True(repeatedMulti.Count == RequiredReadinessRepetitions);
        Assert.All(repeatedMap, attempt =>
        {
            Assert.True(
                attempt.MapEarly.SequenceEqual(CanonicalEarlyEvents, StringComparer.Ordinal)
                && attempt.MapLate.SequenceEqual(CanonicalLateEvents, StringComparer.Ordinal)
                && attempt.LatePresentationRevision > attempt.EarlyPresentationRevision,
                $"map attempt held={attempt.HeldTargetIndex} early=[{string.Join(";", attempt.MapEarly)}] "
                + $"late=[{string.Join(";", attempt.MapLate)}] revisions={attempt.EarlyPresentationRevision}->{attempt.LatePresentationRevision}");
            Assert.Equal(CanonicalEarlyEvents, attempt.MapEarly);
            Assert.Equal(CanonicalLateEvents, attempt.MapLate);
            Assert.Equal(LinePhaseAttemptOutcome.Committed, attempt.EarlyOutcome);
            Assert.Equal(LinePhaseAttemptOutcome.Committed, attempt.LateOutcome);
            Assert.Equal(attempt.Generation, attempt.LateGeneration);
            Assert.Equal(attempt.SubmissionRevision, attempt.LateSubmissionRevision);
            Assert.True(attempt.LatePresentationRevision > attempt.EarlyPresentationRevision);
            Assert.Equal(attempt.HeldTile, attempt.HeldTileAfterRelease);
        });
        Assert.All(repeatedMulti, attempt =>
        {
            Assert.Equal(CanonicalLateEvents, attempt.Placements);
            Assert.True(attempt.CompleteAfterRelease);
            Assert.Equal(LinePhaseAttemptOutcome.Committed, attempt.Outcome);
            Assert.True(attempt.PreReleaseFrameCount > 0);
            Assert.Equal(0, attempt.PreReleaseCompleteFrameCount);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P8_3_C1F_ReadinessProofRecordMatchesCanonicalSignatures()
    {
        var context = GlobalMixedLabelContext();
        var matching = new List<ControlledReadinessAttempt>();
        for (var targetIndex = 0; targetIndex < 4; targetIndex++)
        {
            matching.Add(await CaptureControlledReadinessAttemptAsync(
                context,
                targetIndex,
                CanonicalEarlyEvents,
                CanonicalLateEvents));
        }

        var selected = Assert.Single(
            matching,
            attempt => attempt.MapEarly.SequenceEqual(CanonicalEarlyEvents, StringComparer.Ordinal));
        var proof = await CaptureReadinessProofAsync(
            context,
            selected.HeldTargetIndex,
            CanonicalEarlyEvents,
            CanonicalLateEvents);

        Assert.Equal(selected.HeldTile, proof.HeldTile);
        Assert.Equal(CanonicalEarlyEvents, proof.Early);
        Assert.Equal(CanonicalLateEvents, proof.Late);
        Assert.Equal(CanonicalLateEvents, proof.Multi);
        AssertCanonicalProofEntries(proof);
        Assert.Equal(proof.Generation, proof.LateGeneration);
        Assert.Equal(proof.SubmissionRevision, proof.LateSubmissionRevision);
        Assert.True(proof.LatePresentationRevision > proof.EarlyPresentationRevision);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P8_3_C1F_ReadinessProofUsesActualLineAttemptAndHostingFrameKey()
    {
        var context = GlobalMixedLabelContext();
        var matching = new List<ControlledReadinessAttempt>();
        for (var targetIndex = 0; targetIndex < 4; targetIndex++)
        {
            matching.Add(await CaptureControlledReadinessAttemptAsync(
                context,
                targetIndex,
                CanonicalEarlyEvents,
                CanonicalLateEvents));
        }

        var selected = Assert.Single(
            matching,
            attempt => attempt.MapEarly.SequenceEqual(CanonicalEarlyEvents, StringComparer.Ordinal));
        var proof = await CaptureReadinessProofAsync(
            context,
            selected.HeldTargetIndex,
            CanonicalEarlyEvents,
            CanonicalLateEvents);

        AssertCanonicalProofEntries(proof);
        Assert.All(proof.EarlyEntries, entry =>
        {
            // Three ready tiles, two line anchors59/309 per tile.
            Assert.Equal(6, entry.Attempt.DescriptorCount);
            Assert.Equal(LinePhaseAttemptOutcome.Committed, entry.Attempt.Outcome);
            Assert.NotEqual(entry.GlyphCount, entry.Attempt.DescriptorCount);
            Assert.Equal(FormatHostingFrameKey(entry.HostingFrame), entry.FrameKey);
            Assert.NotEqual(entry.DiagnosticLabels, entry.FrameKey);
        });
        Assert.All(proof.LateEntries.Concat(proof.MultiEntries), entry =>
        {
            Assert.Equal(8, entry.Attempt.DescriptorCount);
            Assert.Equal(LinePhaseAttemptOutcome.Committed, entry.Attempt.Outcome);
            Assert.NotEqual(entry.GlyphCount, entry.Attempt.DescriptorCount);
            Assert.Equal(FormatHostingFrameKey(entry.HostingFrame), entry.FrameKey);
            Assert.NotEqual(entry.DiagnosticLabels, entry.FrameKey);
        });
    }

    [Fact]
    public void P8_3_C1F_ReadinessProofRecordDeepSnapshotsOrderedEntryFields()
    {
        var hostingFrame = CanonicalMapEarlyHostingFrame;
        var lineAttempt = new LinePhaseAttemptResult(2, LinePhaseAttemptOutcome.Committed);
        var frameKey = FormatHostingFrameKey(hostingFrame);
        var early = new List<ReadinessProofEntry>
        {
            new("Registered", "1/2", lineAttempt, hostingFrame, frameKey, 3, "frame-a"),
            new("Registered", "4/5", lineAttempt, hostingFrame, frameKey, 6, "frame-b"),
        };
        var late = new List<ReadinessProofEntry>
        {
            new("Registered", "7/8", lineAttempt, hostingFrame, frameKey, 9, "frame-c"),
        };
        var multi = new List<ReadinessProofEntry>
        {
            new("Registered", "10/11", lineAttempt, hostingFrame, frameKey, 12, "frame-d"),
        };
        var expectedEarly = early.ToArray();
        var expectedLate = late.ToArray();
        var expectedMulti = multi.ToArray();
        var record = new ReadinessProofRecord(
            new TileId(1, 1, 1),
            early,
            late,
            multi,
            10,
            11,
            12,
            13,
            14,
            15);

        early[0] = new ReadinessProofEntry(
            "mutated",
            "0/0",
            new LinePhaseAttemptResult(0, LinePhaseAttemptOutcome.Failed),
            hostingFrame,
            "changed",
            0,
            "changed");
        early.Reverse();
        late.Clear();
        multi[0] = new ReadinessProofEntry(
            "mutated",
            "0/0",
            new LinePhaseAttemptResult(0, LinePhaseAttemptOutcome.Failed),
            hostingFrame,
            "changed",
            0,
            "changed");

        Assert.Equal(expectedEarly, record.EarlyEntries);
        Assert.Equal(expectedLate, record.LateEntries);
        Assert.Equal(expectedMulti, record.MultiEntries);
        Assert.Equal(expectedEarly.Select(static entry => entry.Signature), record.Early);
        Assert.Equal(expectedLate.Select(static entry => entry.Signature), record.Late);
        Assert.Equal(expectedMulti.Select(static entry => entry.Signature), record.Multi);
    }

    [Fact]
    public void P8_3_C1F_RequiredReadinessRepetitionsIsFixedAtTen()
    {
        Assert.Equal(10, RequiredReadinessRepetitions);
    }

    [Fact]
    public void P8_3_C1F_SourceShapePinsCanonicalOracleAndNoBlockingSleep()
    {
        var source = ReadCurrentTestSource();
        Assert.Equal(1, CountOrdinal(source, "AssertCanonicalEarlySignature(" + "proof.Early)"));
        Assert.Equal(1, CountOrdinal(source, "AssertCanonicalLateSignature(" + "proof.Late)"));
        Assert.Equal(1, CountOrdinal(source, "AssertCanonicalMultiSignature(" + "proof.Multi)"));
        Assert.Equal(1, CountOrdinal(source, "Assert.Equal(CanonicalEarlyEvents, " + "actual)"));
        Assert.Equal(1, CountOrdinal(source, "Assert.Equal(CanonicalLateEvents, " + "actual)"));
        Assert.DoesNotContain("ReadinessProofEntry." + "Parse", source, StringComparison.Ordinal);
        Assert.Contains("frame.LinePhaseAttempt", source, StringComparison.Ordinal);
        Assert.Contains("frame.HostingFrame", source, StringComparison.Ordinal);
        Assert.Contains("FormatHostingFrameKey(frame.HostingFrame)", source, StringComparison.Ordinal);
        var helperStart = source.IndexOf(
            "private static async Task<MapReadiness" + "Snapshot>",
            StringComparison.Ordinal);
        var helperEnd = source.IndexOf(
            "private static async Task<Map" + "Frame>",
            helperStart,
            StringComparison.Ordinal);
        Assert.True(helperStart >= 0 && helperEnd > helperStart);
        var helperSource = source.Substring(helperStart, helperEnd - helperStart);
        Assert.Contains("var targets = session.TargetPlacementsForTesting", helperSource);
        Assert.DoesNotContain("var targets = session.PlacementsForTesting", helperSource);
        Assert.DoesNotContain("Thread." + "Sleep", source, StringComparison.Ordinal);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P8_3_C1F_MapSessionReadinessDropsReplacedHandleSnapshot()
    {
        var context = GlobalMixedLabelContext();
        var original = new ControlledPointLineGeometrySource("a");
        var replacement = new ControlledPointLineGeometrySource("a");
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            await using var session = new MapSession(HeadlessRenderTests.Viewport());
            session.SetRuntimeBinding(new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink));
            session.SetSource(original);
            session.Start();
            await original.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var originalHandle = session.CurrentHandleForTesting;
            Assert.NotNull(originalHandle);
            var originalSessionGeneration = session.Generation;
            original.ReleaseAll();

            var replaced = 0;
            var readiness = WaitForMapSessionTargetOutcomesAsync(
                session,
                afterOutcomeCompletion: snapshot =>
                {
                    if (Interlocked.Exchange(ref replaced, 1) == 0)
                    {
                        session.SetSource(replacement);
                    }
                });
            await replacement.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            replacement.ReleaseAll();
            var finalSnapshot = await readiness.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, replaced);
            Assert.NotSame(originalHandle, finalSnapshot.Handle);
            Assert.NotEqual(originalSessionGeneration, finalSnapshot.Generation);
            Assert.Equal(session.Generation, finalSnapshot.Generation);
            Assert.Equal(session.SubmissionRevision, finalSnapshot.SubmissionRevision);
            Assert.Equal(
                session.TargetPlacementsForTesting.Select(static placement => placement.Tile).Distinct(),
                finalSnapshot.Targets);
            Assert.True(original.UnfinishedReleaseCount == 0);
            Assert.True(replacement.UnfinishedReleaseCount == 0);
        }
        finally
        {
            original.ReleaseAll();
            replacement.ReleaseAll();
            await original.WaitForIdleAsync(TimeSpan.FromSeconds(5));
            await replacement.WaitForIdleAsync(TimeSpan.FromSeconds(5));
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P8_3_C1F_MapReadinessRejectsStaleFrameAfterSetSourceBeforeAcceptance()
    {
        var context = GlobalMixedLabelContext();
        var original = new ControlledPointLineGeometrySource("a");
        var replacement = new ControlledPointLineGeometrySource("a");
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            await using var session = new MapSession(HeadlessRenderTests.Viewport());
            session.SetRuntimeBinding(new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink));
            session.SetSource(original);
            session.Start();
            await original.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            original.ReleaseAll();
            var readiness = await WaitForMapSessionTargetOutcomesAsync(session);
            var staleHosting = Assert.IsType<HostingFrameId>(
                HostingFrameId.Create(
                    readiness.Generation,
                    readiness.SubmissionRevision,
                    readiness.PresentationRevision,
                    HeadlessRenderTests.Viewport()));
            var replacementRequested = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var acceptedTask = AcquireCommittedMapFrameAsync(
                session,
                readiness,
                // Two line anchors plus one point per ready tile.
                3 * readiness.Targets.Length,
                beforeCandidateAcceptance: _ =>
                {
                    session.SetSource(replacement);
                    replacementRequested.TrySetResult(true);
                });

            Assert.True(await replacementRequested.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await replacement.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            replacement.ReleaseAll();
            using var accepted = await acceptedTask.WaitAsync(TimeSpan.FromSeconds(5));
            var acceptedHosting = Assert.IsType<HostingFrameId>(accepted.HostingFrame);
            Assert.NotEqual(staleHosting, acceptedHosting);
            Assert.Equal(session.Generation, accepted.Generation);
            Assert.Equal(session.SubmissionRevision, accepted.SubmissionRevision);
            Assert.Equal(session.PresentationRevisionForTesting, acceptedHosting.PresentationRevision);
            Assert.Equal(accepted.Generation, acceptedHosting.Generation);
            Assert.Equal(accepted.SubmissionRevision, acceptedHosting.SubmissionRevision);
            Assert.Equal(accepted.PresentationRevisionForTesting, acceptedHosting.PresentationRevision);
            Assert.True(accepted.Generation != readiness.Generation
                || accepted.SubmissionRevision != readiness.SubmissionRevision
                || accepted.HostingFrame != staleHosting);
        }
        finally
        {
            original.ReleaseAll();
            replacement.ReleaseAll();
            await original.WaitForIdleAsync(TimeSpan.FromSeconds(5));
            await replacement.WaitForIdleAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, original.UnfinishedReleaseCount);
            Assert.Equal(0, replacement.UnfinishedReleaseCount);
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P8_3_C1F_MapReadinessWaitsForHeldTargetBeforeCompleting()
    {
        var context = GlobalMixedLabelContext();
        var source = new ControlledPointLineGeometrySource("a");
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            await using var session = new MapSession(HeadlessRenderTests.Viewport());
            session.SetRuntimeBinding(new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink));
            session.SetSource(source);
            session.Start();
            await source.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var targets = session.TargetPlacementsForTesting
                .Select(static placement => placement.Tile)
                .Distinct()
                .OrderBy(static tile => tile.Z)
                .ThenBy(static tile => tile.Y)
                .ThenBy(static tile => tile.X)
                .ToArray();
            Assert.Equal(4, targets.Length);
            var held = targets[^1];
            session.PromoteLinePhaseTokenForTesting(1);

            var snapshotCaptured = new TaskCompletionSource<MapReadinessSnapshot>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var readiness = WaitForMapSessionTargetOutcomesAsync(
                session,
                afterSnapshotCapture: snapshot => snapshotCaptured.TrySetResult(snapshot));
            var snapshot = await snapshotCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(held, snapshot.Targets);
            source.ReleaseExcept(held);
            Assert.NotNull(session.CurrentHandleForTesting);
            var handle = session.CurrentHandleForTesting!;
            foreach (var tile in targets.Where(tile => tile != held))
            {
                await handle.WaitForOutcomeAsync(tile).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }

            await Task.Yield();
            Assert.False(readiness.IsCompleted);
            source.Release(held);
            var completed = await readiness.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(held, completed.Targets);
            Assert.Equal(session.Generation, completed.Generation);
            Assert.Same(session.CurrentHandleForTesting, completed.Handle);
        }
        finally
        {
            source.ReleaseAll();
            await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, source.UnfinishedReleaseCount);
            Assert.Equal(0, source.ActiveFetchCount);
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P8_3_C1F_ControlledSourceCleanupReleasesEveryHeldWaiter()
    {
        var context = GlobalMixedLabelContext();
        var source = new ControlledPointLineGeometrySource("a");
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            var session = new MapSession(HeadlessRenderTests.Viewport());
            try
            {
                session.SetRuntimeBinding(new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink));
                session.SetSource(source);
                session.Start();
                await source.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(source.UnfinishedReleaseCount > 0);
            }
            finally
            {
                await session.DisposeAsync();
            }
        }
        finally
        {
            source.ReleaseAll();
            await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, source.UnfinishedReleaseCount);
            Assert.Equal(0, source.ActiveFetchCount);
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P8_3_C1F_MultiSourceRejectsIncompleteCandidateIndependentlyOfPlacementCount()
    {
        var context = GlobalMixedLabelContext();
        var source = new ControlledPointLineGeometrySource("a");
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
            session.SetContent(
                context.Style,
                new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
                [new(new CompositeSourceIdentity(
                    Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "a"), source)]);
            session.Start();
            await source.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var branch = Assert.Single(session.BranchesForTesting);
            var targets = branch.Targets.Select(static placement => placement.Tile).Distinct().ToArray();
            Assert.Equal(4, targets.Length);
            var held = targets.OrderBy(static tile => tile.Z).ThenBy(static tile => tile.Y).ThenBy(static tile => tile.X).Last();
            session.PromoteLinePhaseTokenForTesting(1);
            Assert.NotNull(branch.Handle);
            var handle = branch.Handle!;
            source.ReleaseExcept(held);
            foreach (var tile in targets.Where(tile => tile != held))
            {
                await handle.WaitForOutcomeAsync(tile).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }

            using var cancellation = new CancellationTokenSource();
            var rejected = 0;
            var observed = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            // Three ready tiles, each with two line anchors and one point.
            var partialPlacementCount = 9;
            var acquisition = AcquireCommittedMultiFrameAsync(
                session,
                candidateRejected: candidate =>
                {
                    if (!candidate.IsComplete
                        && candidate.LabelPlanForTesting.Placements.Count == partialPlacementCount)
                    {
                        Interlocked.Increment(ref rejected);
                        observed.TrySetResult(true);
                        cancellation.Cancel();
                    }
                },
                cancellationToken: cancellation.Token);

            Assert.True(
                await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)),
                "Actual committed-frame helper did not expose the partial candidate rejection.");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => acquisition.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, rejected);
            Assert.True(cancellation.IsCancellationRequested);
        }
        finally
        {
            source.ReleaseAll();
            await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, source.UnfinishedReleaseCount);
            Assert.Equal(0, source.ActiveFetchCount);
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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
            LinePhaseAttemptResult singleLineAttempt;
            await using (var single = new MapSession(HeadlessRenderTests.Viewport()))
            {
                single.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink));
                single.SetSource(new MixedGeometrySource("a"));
                single.Start();
                var frame = await AcquireCompleteSingleSourceParityFrameAsync(single);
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
                singleLineAttempt = Assert.IsType<ResolvedLabelFramePlan<SkiaPreparedTile>>(singlePlan)
                    .LinePhaseAttempt;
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
            Assert.Equal(LinePhaseAttemptResult.NoDescriptors, singleLineAttempt);
            Assert.Equal(singleLineAttempt, plan.LinePhaseAttempt);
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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
        try
        {
            await Task.WhenAll(a.Started.Task, b.Started.Task).WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(() =>
            {
                using var frame = session.TryAcquireFrame();
                Assert.Null(frame);
            }).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            a.Release.TrySetResult(true);
            b.Release.TrySetResult(true);
        }
    }

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0a_OneBranchHasSingleSourceMapSessionPixelParity()
    {
        var context = PixelParityContext();
        var binding = new StyleRuntimeBinding(context, new NoopResolver());

        await using var single = new MapSession(HeadlessRenderTests.Viewport());
        single.SetSource(new RenamedSource("a"));
        single.SetRuntimeBinding(binding);
        single.Start();
        var singleFrame = await AcquireCompleteSingleSourceParityFrameAsync(single);
        uint[] singlePixels;
        try
        {
            Assert.Equal(single.TargetPlacementsForTesting.Count, singleFrame.OriginsForTesting.Count);
            Assert.All(singleFrame.OriginsForTesting,
                static origin => Assert.Equal(MapPresentationOrigin.Target, origin));
            using var surface = SkiaRenderSurface.CreateOwned(singleFrame.Viewport.Metrics);
            singleFrame.Render(surface);
            singlePixels = Pixels(surface);
        }
        finally
        {
            singleFrame.Dispose();
        }
        Assert.Equal(1, singleFrame.DisposeCountForTesting);
        Assert.Contains(0xFF336699u, singlePixels);

        var multiContext = PixelParityContext();
        var multiBinding = new StyleRuntimeBinding(multiContext, new NoopResolver());
        await using var multi = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        multi.SetContent(multiContext.Style, multiBinding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
        multi.Start();
        var multiFrame = await AcquireAsync(multi, static frame => frame.IsComplete);
        uint[] multiPixels;
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(multiFrame.Viewport.Metrics);
            multiFrame.Render(surface);
            multiPixels = Pixels(surface);
        }
        finally
        {
            multiFrame.Dispose();
        }
        Assert.Equal(1, multiFrame.DisposeCountForTesting);
        Assert.Contains(0xFF336699u, multiPixels);
        Assert.Equal(singlePixels, multiPixels);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0a_CompleteSingleSourceParityRejectsPartialBeforeHeldTileRelease()
    {
        await RunCompleteSingleSourceParityBarrierAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0a_CompleteSingleSourceParityBarrierAndParityRepeatFiftyIterations()
    {
        for (var iteration = 0; iteration < 50; iteration++)
        {
            await RunCompleteSingleSourceParityBarrierAsync();
        }
    }

    [Fact]
    public void D0a_CompleteSingleSourceParityOracleUsesExactTargetCoverage()
    {
        const int expected = 4;
        var cases = new (MapPresentationOrigin[] Origins, int Expected, bool Accepted)[]
        {
            ([], expected, false),
            ([MapPresentationOrigin.Target], expected, false),
            ([MapPresentationOrigin.Target, MapPresentationOrigin.Target, MapPresentationOrigin.Target], expected, false),
            ([MapPresentationOrigin.Target, MapPresentationOrigin.Target, MapPresentationOrigin.Target, MapPresentationOrigin.Target], expected, true),
            ([MapPresentationOrigin.Target, MapPresentationOrigin.Target, MapPresentationOrigin.Target, MapPresentationOrigin.Target, MapPresentationOrigin.Target], expected, false),
            ([MapPresentationOrigin.Target, MapPresentationOrigin.Target, MapPresentationOrigin.Target, MapPresentationOrigin.StableFallback], expected, false),
            ([], 0, false),
        };

        foreach (var (origins, expectedCount, accepted) in cases)
        {
            Assert.Equal(
                accepted,
                AcceptsCompleteSingleSourceParityFrame(origins, expectedCount));
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0a_CompleteSingleSourceParityFailureReleasesSourceBeforeSessionDispose()
    {
        var viewport = HeadlessRenderTests.Viewport();
        var descriptor = new MvtTileSourceDescriptor(
            "a",
            new TilePyramidSpec(0, 4, wrapX: true));
        var expectedTargetCount = TileCoverage.ComputeNorthUp(
            viewport.Camera.CenterWorld,
            viewport.Camera.Zoom,
            viewport.Metrics,
            descriptor.Pyramid).Count;
        Assert.InRange(expectedTargetCount, 2, TileCoverage.MaxTileCount);
        var source = new ControlledParitySource("a", expectedTargetCount);
        var options = new TileLoadCoordinatorOptions(
            maxConcurrentFetches: expectedTargetCount,
            maxConcurrentDecodePrepares: expectedTargetCount,
            workerCount: expectedTargetCount);

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await using (var session = new MapSession(
                    viewport,
                    renderer: null,
                    coordinatorOptions: options,
                    timeProvider: null))
                {
                    session.ShutdownContinuationBeforeGateForTesting =
                        source.ObserveSessionDisposeForTesting;
                    session.SetSource(source);
                    session.SetRuntimeBinding(new StyleRuntimeBinding(
                        PixelParityContext(),
                        new NoopResolver()));
                    session.Start();
                    await source.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                    try
                    {
                        throw new InvalidOperationException("D0a cleanup order probe");
                    }
                    finally
                    {
                        source.ReleaseAll();
                        await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
                    }
                }
            });

            await source.SessionDisposeObserved.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(source.ReleaseAllSequenceForTesting > 0);
            Assert.True(source.SessionDisposeSequenceForTesting > source.ReleaseAllSequenceForTesting);
        }
        finally
        {
            source.ReleaseAll();
            await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task D0a_CompleteSingleSourceParityFailureDisposesAcquisitionBeforeSessionDispose()
    {
        var probe = new AcquisitionCleanupProbe();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunCompleteSingleSourceParityBarrierAsync(
                injectFailureAfterFirstReject: true,
                observeSessionDispose: true,
                cleanupObserver: probe.Observe));

        Assert.Equal("D0a acquisition cleanup probe", exception.Message);
        var observation = await probe.Observed.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(observation.Started);
        Assert.True(observation.TerminalObserved);
        Assert.Equal(TaskStatus.RanToCompletion, observation.Status);
        Assert.True(observation.ReturnedFrame);
        Assert.Equal(1, observation.ReturnedFrameDisposeCount);
        Assert.True(observation.SourceIdle);
        Assert.Null(observation.TerminalException);
        Assert.Null(probe.CleanupException);
        Assert.NotNull(probe.Source);
        Assert.True(probe.Source!.ReleaseAllSequenceForTesting > 0);
        Assert.True(probe.Source.AcquisitionDisposeSequenceForTesting > probe.Source.ReleaseAllSequenceForTesting);
        Assert.True(probe.Source.SessionDisposeSequenceForTesting > probe.Source.AcquisitionDisposeSequenceForTesting);
    }

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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
            new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(256, 256), 1)),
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
            var request = resolver.Requests[index - 1];
            var codePoint = request.Range switch
            {
                "0-255" => 65U,
                "256-511" => 256U,
                "512-767" => 512U,
                _ => throw new InvalidOperationException($"Unexpected glyph range: {request.Range}"),
            };
            resolver.ReleaseNext(StyleAssetResult.FromFound(GlyphPbf(codePoint)));
            if (index == 1) await resolver.WaitForCallCountAsync(2);
            if (index == 2) await WaitForResolverCallAsync(session, resolver, 3);
        }
        using var complete = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.True(complete.InvalidationSequence > first.InvalidationSequence);
        Assert.Equal(3, resolver.CallCount);
        Assert.Equal(new[] { "0-255", "256-511", "512-767" }, resolver.Requests.Select(request => request.Range).Order());
        Assert.NotEmpty(complete.LabelPlanForTesting.Placements);
        Assert.All(complete.LabelPlanForTesting.Placements, placement =>
            Assert.Equal(new[] { 65, 256, 512 }, placement.Glyphs.Select(glyph => glyph.CodePoint)));
        var stages = new List<string>();
        var oldStage = MultiSourceMapFrame.RenderStageObserverForTesting;
        try
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = stages.Add;
            _ = RenderMultiSourceFramePixels(complete);
            Assert.Single(stages, stage => stage == "DrawLabels");
        }
        finally { MultiSourceMapFrame.RenderStageObserverForTesting = oldStage; }
        using var geometry = SkiaRenderSurface.CreateOwned(complete.Viewport.Metrics);
        using var labels = SkiaRenderSurface.CreateOwned(complete.Viewport.Metrics);
        geometry.Canvas.Clear(SKColors.Transparent);
        labels.Canvas.Clear(SKColors.Transparent);
        complete.RenderSeparated(geometry, labels);
        Assert.Contains(Pixels(labels), static pixel => (pixel >> 24) != 0);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task TerminalMissingGlyphRangeExcludesLabelBundleWithoutBlockingMapCompletion()
    {
        const string json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"fill","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}},
              {"id":"label","type":"symbol","source":"a","source-layer":"land","layout":{"text-field":"AĀȀ","text-font":["Test"]}}]}
            """;
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new SequencedBlockingResolver();
        await using var session = new MultiSourceMapSession(
            new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(256, 256), 1)),
            glyphOptions: GlyphAssetManagerOptions.Create(maxPendingFlights: 1,
                maxReadyEntries: 3, maxFailureStates: 3, maxSuppressedKeys: 1));
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        using var partial = await AcquireAsync(session, static frame => !frame.IsComplete && frame.Items.Count > 0);
        await resolver.WaitForCallCountAsync(1);
        Assert.Equal("0-255", resolver.Requests[0].Range);
        resolver.ReleaseNext(StyleAssetResult.FromNotFound());
        await resolver.WaitForCallCountAsync(2);
        Assert.Equal("256-511", resolver.Requests[1].Range);
        resolver.ReleaseNext(StyleAssetResult.FromFound(GlyphPbf(256)));
        using var complete = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.Empty(complete.LabelPlanForTesting.Placements);
        Assert.NotEmpty(complete.Items);
        Assert.Contains(RenderMultiSourceFramePixels(complete), static pixel => pixel != 0);
        for (var index = 0; index < 3; index++)
        {
            // No new invalidation need produce a frame, but any emitted frame must remain complete.
            using var repeated = session.TryAcquireFrame();
            if (repeated is not null)
            {
                Assert.True(repeated.IsComplete);
                Assert.Empty(repeated.LabelPlanForTesting.Placements);
            }
        }
        Assert.Equal(new[] { "0-255", "256-511" }, resolver.Requests.Select(request => request.Range));
        Assert.Equal(2, resolver.CallCount);
    }

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FinalBranchCompletionNotifiesAfterEarlierProgressWasCapturedIncomplete()
    {
        var (style, binding) = SingleStyle();
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, WebMercator.WorldExtentMeters / 2), 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 128), 1));
        var source = new ControlledNoDataSource();
        using var monitorPaused = new ManualResetEventSlim();
        using var resumeMonitor = new ManualResetEventSlim();
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), source)]);
        var initialNotice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progressNotice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalNotice = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = 0;
        session.FrameInvalidated += (_, args) =>
        {
            switch (Interlocked.Increment(ref notifications))
            {
                case 1: initialNotice.TrySetResult(); break;
                case 2: progressNotice.TrySetResult(); break;
                default: finalNotice.TrySetResult(args.Sequence); break;
            }
        };
        session.AfterBranchProgressInvalidationQueuedForTesting = _ =>
        {
            monitorPaused.Set();
            Assert.True(resumeMonitor.Wait(TimeSpan.FromSeconds(5)));
        };
        try
        {
            session.Start();
            var branch = Assert.Single(session.BranchesForTesting);
            var tiles = branch.Targets.Select(item => item.Tile).Distinct().OrderBy(tile => tile.X).ToArray();
            Assert.Equal(2, tiles.Length);
            await initialNotice.Task.WaitAsync(TimeSpan.FromSeconds(5));

            source.Release(tiles[0]);
            Assert.True(monitorPaused.Wait(TimeSpan.FromSeconds(5)));
            await progressNotice.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TileLoadOutcomeKind.Pending, branch.Handle!.TryAcquire(tiles[1]).Outcome.Kind);
            Assert.False(branch.Capture().IsComplete);
            using var incomplete = session.TryAcquireFrame();
            Assert.Null(incomplete);
            var capturedSequence = session.InvalidationSequence;

            source.Release(tiles[1]);
            var terminal = await branch.Handle.WaitForOutcomeAsync(tiles[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TileLoadOutcomeKind.NoData, terminal.Kind);
            Assert.True(branch.Capture().IsComplete);
            resumeMonitor.Set();
            await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));

            // Completion must wake a renderer that already consumed the earlier progress signal.
            var finalSequence = await finalNotice.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(finalSequence > capturedSequence);
            using var complete = session.TryAcquireFrame();
            Assert.NotNull(complete);
            Assert.True(complete.IsComplete);
        }
        finally
        {
            resumeMonitor.Set();
            source.ReleaseAll();
            session.AfterBranchProgressInvalidationQueuedForTesting = null;
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task TransientGlyphFailureCompletesWithoutLabelAndExplicitInvalidationRestoresIt()
    {
        const string json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"fill","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}},
              {"id":"label","type":"symbol","source":"a","source-layer":"land","layout":{"text-field":"A","text-font":["Test"]}}]}
            """;
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new SequencedBlockingResolver();
        var viewport = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        using var partial = await AcquireAsync(session, static frame => !frame.IsComplete && frame.Items.Count != 0);
        await resolver.WaitForCallCountAsync(1);
        resolver.ReleaseNext(StyleAssetResult.FromFailure(
            new FailureInfo("transient glyph"), StyleAssetRetryDisposition.Transient));
        using var withoutLabel = await AcquireAsync(session, static frame => frame.IsComplete && frame.Items.Count > 0);
        Assert.Empty(withoutLabel.LabelPlanForTesting.Placements);
        Assert.Contains(RenderMultiSourceFramePixels(withoutLabel), static pixel => pixel != 0);
        Assert.Equal(1, resolver.CallCount);
        session.RuntimeForTesting!.InvalidateGlyphDemandForTesting(["Test"], 65);
        await WaitForResolverCallAsync(session, resolver, 2);
        resolver.ReleaseNext(StyleAssetResult.FromFound(GlyphPbf(65)));
        using var complete = await AcquireAsync(session, static frame => frame.IsComplete && frame.LabelPlanForTesting.Placements.Count > 0);
        Assert.Equal(2, resolver.CallCount);
        Assert.Equal(new[] { "0-255", "0-255" }, resolver.Requests.Select(request => request.Range));
        Assert.Equal(partial.SubmissionRevision, complete.SubmissionRevision);
        Assert.Equal(withoutLabel.Generation, complete.Generation);
        using var geometry = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        using var labels = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        geometry.Canvas.Clear(SKColors.Transparent);
        labels.Canvas.Clear(SKColors.Transparent);
        complete.RenderSeparated(geometry, labels);
        Assert.Contains(Pixels(labels), static pixel => (pixel >> 24) != 0);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task D0a_TransientSpriteFailureRemainsPartialUntilOwnerInvalidatesAndRetries(bool fillPattern)
    {
        var json = fillPattern ? """
            {"version":8,"sprite":"opaque-sprite","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"base","type":"fill","source":"a","source-layer":"land"},
              {"id":"pattern","type":"fill","source":"a","source-layer":"land","paint":{"fill-pattern":"marker"}}]}
            """ : """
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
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

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("SetContent")]
    [InlineData("SetViewport")]
    [InlineData("Stop")]
    public async Task P9_7a1_A7_RetirementAdmissionPrecedesConcurrentDispose(string operation)
    {
        var timeout = TimeSpan.FromSeconds(30);
        var (style, binding) = SingleStyle();
        var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding,
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        using var frame = await AcquireAsync(session, static candidate => candidate.IsComplete);
        var oldRaw = FrameRawTiles(frame);
        Assert.NotEmpty(oldRaw);
        Assert.All(oldRaw, static tile => Assert.False(tile.IsDisposed));

        var admissionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admissionReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifecycleStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifecycleReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registeredCount = 0;
        var beforeCount = 0;
        session.BeforeRetirementAdmissionForTesting = () =>
        {
            if (Interlocked.Increment(ref beforeCount) != 1) return;
            admissionEntered.TrySetResult();
            admissionReleased.Task.GetAwaiter().GetResult();
        };
        session.AfterRetirementAdmissionForTesting = () =>
        {
            registeredCount = session.RetirementTaskCountForTesting;
            registered.TrySetResult();
        };
        session.RetirementCleanupStartedForTesting = () =>
        {
            lifecycleStarted.TrySetResult();
            lifecycleReleased.Task.GetAwaiter().GetResult();
        };

        var lifecycle = Task.Run(async () =>
        {
            switch (operation)
            {
                case "SetContent":
                    session.SetContent(style, binding,
                        [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
                    break;
                case "SetViewport":
                    var viewport = session.ViewportForTesting;
                    var camera = viewport.Camera;
                    session.SetViewport(new ViewportSnapshot(
                        new CameraState(camera.CenterWorld, camera.Zoom, camera.BearingDegrees, new Insets(1, 0, 0, 0)),
                        viewport.Metrics));
                    break;
                case "Stop": session.Stop(); break;
                default: throw new InvalidOperationException(operation);
            }
        });
        await admissionEntered.Task.WaitAsync(timeout);

        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispose = Task.Run(async () =>
        {
            disposeStarted.TrySetResult();
            await session.DisposeAsync();
        });
        await disposeStarted.Task.WaitAsync(timeout);
        Assert.False(dispose.IsCompleted);
        Assert.False(registered.Task.IsCompleted);

        admissionReleased.TrySetResult();
        await registered.Task.WaitAsync(timeout);
        Assert.True(registeredCount > 0);
        await lifecycleStarted.Task.WaitAsync(timeout);
        Assert.False(dispose.IsCompleted);
        using (var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics))
        {
            frame.Render(surface);
        }
        lifecycleReleased.TrySetResult();
        await lifecycle.WaitAsync(timeout);
        await dispose.WaitAsync(timeout);
        using (var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics))
        {
            frame.Render(surface);
        }
        Assert.All(oldRaw, static tile => Assert.False(tile.IsDisposed));
        frame.Dispose();
        Assert.All(oldRaw, static tile => Assert.True(tile.IsDisposed));
        Assert.Equal(0, session.RetirementTaskCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("Start")]
    [InlineData("SetViewport")]
    [InlineData("SetContent")]
    public async Task P9_7a1_A7_PartialSubmissionFailureRollsBackAfterGate(string operation)
    {
        var (style, binding) = Style();
        var initialBindings = new[]
        {
            new MultiSourceBranchBinding(
                new CompositeSourceIdentity(Guid.NewGuid(), "a"),
                new RenamedSource("a")),
            new MultiSourceBranchBinding(
                new CompositeSourceIdentity(Guid.NewGuid(), "b"),
                new RenamedSource("b")),
        };
        var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(style, binding, initialBindings);
        if (operation != "Start")
        {
            session.Start();
            await WaitForAllBranchOutcomesAsync(session);
        }

        var gate = typeof(MultiSourceMapSession).GetField(
            "_gate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(session)!;
        var cleanupStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupEvents = new ConcurrentQueue<string>();
        var cleanupStartCount = 0;
        var completionWasTerminalAtNotification = false;
        var cleanupException = new InvalidOperationException("rollback cleanup fault");
        var submissionException = new InvalidOperationException("partial submission failure");
        session.RetirementCleanupStartedForTesting = () =>
        {
            if (Interlocked.Increment(ref cleanupStartCount) != 1) return;
            _ = session.BranchCount;
            cleanupStarted.TrySetResult(Monitor.IsEntered(gate));
            throw cleanupException;
        };
        session.RetirementCleanupObserverForTesting = phase =>
        {
            cleanupEvents.Enqueue(phase);
            if (phase == "completed")
            {
                completionWasTerminalAtNotification =
                    session.RetirementCompletionForTesting?.IsCompleted == true;
                cleanupCompleted.TrySetResult();
            }
        };
        session.SubmissionFailureForTesting = () => submissionException;

        Exception? caught = null;
        try
        {
            switch (operation)
            {
                case "Start":
                    session.Start();
                    break;
                case "SetViewport":
                    session.SetViewport(ViewportAtZoom(1));
                    break;
                case "SetContent":
                    session.SetContent(
                    style,
                    binding,
                    [
                        new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a")),
                        new(new CompositeSourceIdentity(Guid.NewGuid(), "b"), new RenamedSource("b")),
                    ]);
                    break;
                default:
                    throw new InvalidOperationException(operation);
            }
        }
        catch (Exception exception)
        {
            caught = exception;
        }

        Assert.NotNull(caught);
        Assert.Same(submissionException, caught);
        Assert.Contains("CreateSubmission", caught!.StackTrace, StringComparison.Ordinal);
        Assert.False(await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await cleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, cleanupStartCount);
        Assert.Equal(2, cleanupEvents.Count(static phase => phase == "branch-attempt"));
        Assert.Equal(2, cleanupEvents.Count(static phase => phase == "branch-completed"));
        Assert.Equal(1, cleanupEvents.Count(static phase => phase == "runtime-attempt"));
        Assert.Equal(1, cleanupEvents.Count(static phase => phase == "runtime-completed"));
        Assert.Equal(1, cleanupEvents.Count(static phase => phase == "started"));
        Assert.Equal(1, cleanupEvents.Count(static phase => phase == "completed"));
        Assert.True(completionWasTerminalAtNotification);
        await session.RetirementTrackingCompletionForTesting!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, session.RetirementTaskCountForTesting);

        session.RetirementCleanupStartedForTesting = null;
        session.RetirementCleanupObserverForTesting = null;
        var dispose = session.DisposeAsync().AsTask();
        var disposeException = await Assert.ThrowsAsync<InvalidOperationException>(() => dispose);
        Assert.Same(cleanupException, disposeException);
        Assert.Equal(0, session.RetirementTaskCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("branch-attempt")]
    [InlineData("runtime-attempt")]
    public async Task P9_7a1_A7_RetirementFaultContinuesAndPropagates(string faultPhase)
    {
        var (style, binding) = Style();
        var initialBindings = new[]
        {
            new MultiSourceBranchBinding(
                new CompositeSourceIdentity(Guid.NewGuid(), "a"),
                new RenamedSource("a")),
            new MultiSourceBranchBinding(
                new CompositeSourceIdentity(Guid.NewGuid(), "b"),
                new RenamedSource("b")),
        };
        var replacementBindings = new[]
        {
            new MultiSourceBranchBinding(
                new CompositeSourceIdentity(Guid.NewGuid(), "a"),
                new RenamedSource("a")),
            new MultiSourceBranchBinding(
                new CompositeSourceIdentity(Guid.NewGuid(), "b"),
                new RenamedSource("b")),
        };
        var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        try
        {
            session.SetContent(style, binding, initialBindings);
            session.Start();
            await WaitForAllBranchOutcomesAsync(session);

            var cleanupCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupEvents = new ConcurrentQueue<string>();
            var completionWasTerminalAtNotification = false;
            var fault = new InvalidOperationException($"retirement {faultPhase} fault");
            var faultIssued = 0;
            session.RetirementCleanupFailureForTesting = phase =>
                phase == faultPhase && Interlocked.Exchange(ref faultIssued, 1) == 0
                    ? fault
                    : null;
            session.RetirementCleanupObserverForTesting = phase =>
            {
                cleanupEvents.Enqueue(phase);
                if (phase == "completed")
                {
                    completionWasTerminalAtNotification =
                        session.RetirementCompletionForTesting?.IsCompleted == true;
                    cleanupCompleted.TrySetResult();
                }
            };

            session.SetContent(style, binding, replacementBindings);
            await cleanupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await session.RetirementTrackingCompletionForTesting!.WaitAsync(TimeSpan.FromSeconds(5));

            var completion = session.RetirementCompletionForTesting;
            Assert.NotNull(completion);
            var completionException = await Assert.ThrowsAsync<InvalidOperationException>(
                () => completion!);
            Assert.Same(fault, completionException);
            Assert.True(completionWasTerminalAtNotification);
            Assert.Equal(1, cleanupEvents.Count(static phase => phase == "started"));
            Assert.Equal(2, cleanupEvents.Count(static phase => phase == "branch-attempt"));
            Assert.Equal(faultPhase == "branch-attempt" ? 1 : 2,
                cleanupEvents.Count(static phase => phase == "branch-completed"));
            Assert.Equal(1, cleanupEvents.Count(static phase => phase == "runtime-attempt"));
            Assert.Equal(faultPhase == "runtime-attempt" ? 0 : 1,
                cleanupEvents.Count(static phase => phase == "runtime-completed"));
            Assert.Equal(1, cleanupEvents.Count(static phase => phase == "completed"));
            Assert.Equal(0, session.RetirementTaskCountForTesting);

            session.RetirementCleanupFailureForTesting = null;
            session.RetirementCleanupObserverForTesting = null;
            var disposeException = await Assert.ThrowsAsync<InvalidOperationException>(
                () => session.DisposeAsync().AsTask());
            Assert.Same(fault, disposeException);
            Assert.Equal(0, session.RetirementTaskCountForTesting);
        }
        finally
        {
            try { await session.DisposeAsync(); }
            catch (Exception) { }
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_7a1_A7_MultiSourceRetiresOnlyRemovedBranchesAfterFrameRelease()
    {
        var (style, binding) = Style();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        var a = new CompositeSourceIdentity(Guid.NewGuid(), "a");
        var b = new CompositeSourceIdentity(Guid.NewGuid(), "b");
        session.SetContent(style, binding,
            [new(a, new MixedGeometrySource("a")), new(b, new MixedGeometrySource("b"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        Assert.Equal(2, session.BranchCount);
        var removedBranch = session.BranchesForTesting.Single(branch =>
            branch.Binding.Identity.SourceId == "a");
        using var frame = await AcquireAsync(session, static candidate => candidate.IsComplete);
        Assert.True(frame.LeaseCountForTesting > 0);

        const string oneSourceJson = """
            {"version":8,"sources":{"b":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"b1","type":"fill","source":"b","source-layer":"land","paint":{"fill-color":"#00ff00"}}]}
            """;
        var oneSourceContext = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(oneSourceJson), new StyleBaseLocation("p9-7a1"));
        session.SetContent(
            oneSourceContext.Style,
            new StyleRuntimeBinding(oneSourceContext, new NoopResolver()),
            [new(b, new MixedGeometrySource("b"))]);
        Assert.Equal(1, session.BranchCount);
        var currentBranch = session.BranchesForTesting.Single();
        Assert.Equal("b", currentBranch.Binding.Identity.SourceId);
        await WaitForAllBranchOutcomesAsync(session);
        using var current = await AcquireAsync(session, static candidate => candidate.IsComplete);
        Assert.True(current.LeaseCountForTesting > 0);
        var disposedField = typeof(SourceTileBranch).GetField(
            "_disposed",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(disposedField);
        Assert.Equal(0, (int)disposedField!.GetValue(currentBranch)!);

        frame.Dispose();
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, (int)disposedField.GetValue(removedBranch)!);
        Assert.Equal(1, (int)disposedField.GetValue(currentBranch)!);
        Assert.Equal(0, session.BranchCount);
        Assert.Equal(0, session.RetirementTaskCountForTesting);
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
            var source = new MixedGeometrySource("a");
            var expectedPlacementCount = TileCoverage.ComputeNorthUp(
                    HeadlessRenderTests.Viewport().Camera.CenterWorld,
                    HeadlessRenderTests.Viewport().Camera.Zoom,
                    HeadlessRenderTests.Viewport().Metrics,
                    source.Descriptor.Pyramid)
                .Count;
            HostingFrameId? hostingFrame = null;
            PresentationFrameBundle? selectedBundle = null;
            uint[] pixels;
            if (multiSource)
            {
                await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
                session.SetContent(
                    context.Style,
                    new StyleRuntimeBinding(context, resolver ?? new FoundGlyphResolver(), diagnosticSink: sink),
                    [new(new CompositeSourceIdentity(
                        Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "a"),
                        source)]);
                session.Start();
                using var frame = await AcquireAsync(session, candidate =>
                    candidate.IsComplete
                    && candidate.LabelPlanForTesting.Placements.Count == expectedPlacementCount);
                hostingFrame = frame.HostingFrame;
                using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
                var previousSnapshotSequence = LastPresentationSnapshotSequence(collector);
                frame.Render(surface);
                selectedBundle = CaptureCompletedPresentationBundle(
                    collector, previousSnapshotSequence, frame.HostingFrame);
                pixels = Pixels(surface);
            }
            else
            {
                await using var session = new MapSession(HeadlessRenderTests.Viewport());
                session.SetRuntimeBinding(new StyleRuntimeBinding(
                    context,
                    resolver ?? new FoundGlyphResolver(),
                    diagnosticSink: sink));
                session.SetSource(source);
                session.Start();
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                MapFrame? accepted = null;
                uint[]? acceptedPixels = null;
                while (DateTime.UtcNow < deadline)
                {
                    if (session.StablePlacementsForTesting.Count
                        != session.TargetPlacementsForTesting.Count)
                    {
                        await Task.Delay(10);
                        continue;
                    }
                    var candidate = session.TryAcquireFrame();
                    if (candidate is null)
                    {
                        await Task.Delay(10);
                        continue;
                    }
                    var candidatePlan = (ResolvedLabelFramePlan<SkiaPreparedTile>?)
                        typeof(MapFrame).GetField("_labelPlan", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                            .GetValue(candidate);
                    if (candidatePlan is null
                        || candidatePlan.Placements.Count != expectedPlacementCount)
                    {
                        candidate.Dispose();
                        continue;
                    }

                    using (candidate)
                    using (var surface = SkiaRenderSurface.CreateOwned(candidate.Viewport.Metrics))
                    {
                        var previousSnapshotSequence = LastPresentationSnapshotSequence(collector);
                        candidate.Render(surface);
                        acceptedPixels = Pixels(surface);
                        var candidateHostingFrame = Assert.IsType<HostingFrameId>(candidate.HostingFrame);
                        selectedBundle = CaptureCompletedPresentationBundle(
                            collector, previousSnapshotSequence, candidateHostingFrame);
                        accepted = candidate;
                        hostingFrame = candidateHostingFrame;
                    }
                    break;
                }
                Assert.NotNull(accepted);
                pixels = Assert.IsType<uint[]>(acceptedPixels);
            }

            _ = Assert.IsType<HostingFrameId>(hostingFrame);
            var bundle = Assert.IsType<PresentationFrameBundle>(selectedBundle);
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

    private static async Task<LineParitySnapshot> CaptureSingleSourceLineParityAsync(
        StyleDocumentContext context,
        bool multiSource,
        bool mixed)
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            ResolvedLabelFramePlan<SkiaPreparedTile> plan;
            HostingFrameId hostingFrame;
            PresentationFrameBundle bundle;
            uint[] pixels;
            int frameDisposeCount;
            if (multiSource)
            {
                await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
                session.SetContent(
                    context.Style,
                    new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
                    [new(new CompositeSourceIdentity(
                        Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "a"),
                        mixed ? new PointLineGeometrySource("a") : new LineGeometrySource("a"))]);
                session.Start();
                var frame = await AcquireCommittedMultiFrameAsync(session);
                plan = frame.LabelPlanForTesting;
                // Each of4 tiles: line anchors59/309; mixed adds point256.
                Assert.Equal(mixed ? 12 : 8, plan.Placements.Count);
                hostingFrame = frame.HostingFrame;
                using (frame)
                using (var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics))
                {
                    var previousSnapshotSequence = LastPresentationSnapshotSequence(collector);
                    frame.Render(surface);
                    bundle = CaptureCompletedPresentationBundle(
                        collector, previousSnapshotSequence, frame.HostingFrame);
                    pixels = Pixels(surface);
                }
                frameDisposeCount = frame.DisposeCountForTesting;
            }
            else
            {
                await using var session = new MapSession(HeadlessRenderTests.Viewport());
                session.SetRuntimeBinding(new StyleRuntimeBinding(
                    context,
                    new FoundGlyphResolver(),
                    diagnosticSink: sink));
                session.SetSource(mixed ? new PointLineGeometrySource("a") : new LineGeometrySource("a"));
                session.Start();
                var readiness = await WaitForMapSessionTargetOutcomesAsync(session);
                var accepted = await AcquireCommittedMapFrameAsync(
                    session,
                    readiness,
                    (mixed ? 3 : 2) * readiness.Targets.Length);
                plan = GetMapFramePlan(accepted);
                Assert.Equal(mixed ? 12 : 8, plan.Placements.Count);
                hostingFrame = Assert.IsType<HostingFrameId>(accepted.HostingFrame);
                using (accepted)
                using (var surface = SkiaRenderSurface.CreateOwned(accepted.Viewport.Metrics))
                {
                    var previousSnapshotSequence = LastPresentationSnapshotSequence(collector);
                    accepted.Render(surface);
                    bundle = CaptureCompletedPresentationBundle(
                        collector, previousSnapshotSequence, hostingFrame);
                    pixels = Pixels(surface);
                }
                frameDisposeCount = accepted.DisposeCountForTesting;
            }

            var sequences = bundle.PresentationSnapshot.Events.Select(static item => item.Sequence).ToArray();
            return new LineParitySnapshot(
                pixels,
                plan.Placements.Select(NormalizeLinePlacement).ToArray(),
                NormalizePointEvents(bundle),
                bundle.PresentationSnapshot.TerminalReason,
                plan.LinePhaseAttempt.Outcome,
                plan.LinePhaseAttempt.DescriptorCount,
                sequences.Zip(sequences.Skip(1)).All(static pair => pair.First < pair.Second),
                plan.PinCountForTesting,
                plan.ReleasedPinCountForTesting,
                frameDisposeCount);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }

        static LineParityPlacement NormalizeLinePlacement(LabelPlacementResult placement)
        {
            var identity = placement.LineRepeatDisplayIdentity?.Kind.ToString() ?? "Point";
            var labels = string.Join(",", placement.DiagnosticLabels.Select(static label =>
                $"{label.Prepared.SourceId}/{label.Prepared.StyleLayerId}/{label.Prepared.FeatureStableOrdinal}/{label.Role}"));
            return new($"{identity}/{placement.Glyphs.Count}/{labels}", placement.ScreenPosition);
        }
    }

    private static async Task<ControlledReadinessAttempt> CaptureControlledReadinessAttemptAsync(
        StyleDocumentContext context,
        int heldTargetIndex,
        IReadOnlyList<string> expectedEarly,
        IReadOnlyList<string> expectedLate)
    {
        var source = new ControlledPointLineGeometrySource("a");
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink));
        session.SetSource(source);
        session.Start();
        await source.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var targets = session.TargetPlacementsForTesting
            .Select(static placement => placement.Tile)
            .Distinct()
            .OrderBy(static tile => tile.Z)
            .ThenBy(static tile => tile.Y)
            .ThenBy(static tile => tile.X)
            .ToArray();
        Assert.Equal(4, targets.Length);
        Assert.InRange(heldTargetIndex, 0, targets.Length - 1);
        var heldTile = targets[heldTargetIndex];
        session.PromoteLinePhaseTokenForTesting(1);
        Assert.NotNull(session.CurrentHandleForTesting);
        var handle = session.CurrentHandleForTesting!;
        source.ReleaseExcept(heldTile);
        foreach (var tile in targets.Where(tile => tile != heldTile))
        {
            await handle.WaitForOutcomeAsync(tile).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }

        var early = await AcquireCommittedMapFrameAsync(session, targets.Length - 1, 3 * (targets.Length - 1));
        try
        {
            using (var surface = SkiaRenderSurface.CreateOwned(early.Viewport.Metrics))
            {
                early.Render(surface);
            }
            var earlyPlan = GetMapFramePlan(early);
            var mapEarly = NormalizeLinePlacementsForProbe(earlyPlan);
            var earlyHosting = Assert.NotNull(early.HostingFrame);
            var earlyObservation = CaptureReadinessFrame(earlyPlan, earlyHosting);
            // Width2 line anchors59/309 plus point256: three per ready tile.
            Assert.Equal(3 * (targets.Length - 1), mapEarly.Length);

            // All tiles can be ready before the session publishes the new presentation revision.
            var lateFrameAfterRelease = AcquireCommittedMapFrameAsync(
                session, targets.Length, 3 * targets.Length, earlyHosting.PresentationRevision);
            await Task.Yield();
            Assert.False(lateFrameAfterRelease.IsCompleted);
            using var lateInvalidations = new SemaphoreSlim(0);
            void OnLateInvalidated(object? sender, MapFrameInvalidatedEventArgs args) => lateInvalidations.Release();
            session.FrameInvalidated += OnLateInvalidated;
            try
            {
                source.Release(heldTile);
                await handle.WaitForOutcomeAsync(heldTile).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                while (session.PresentationRevisionForTesting <= earlyHosting.PresentationRevision)
                {
                    await lateInvalidations.WaitAsync(TimeSpan.FromSeconds(5));
                }

                var late = await lateFrameAfterRelease.WaitAsync(TimeSpan.FromSeconds(5));
                try
                {
                    using (var surface = SkiaRenderSurface.CreateOwned(late.Viewport.Metrics))
                    {
                        late.Render(surface);
                    }
                    var latePlan = GetMapFramePlan(late);
                    var mapLate = NormalizeLinePlacementsForProbe(latePlan);
                    Assert.Equal(3 * targets.Length, mapLate.Length);
                    var lateHosting = Assert.NotNull(late.HostingFrame);
                    var lateObservation = CaptureReadinessFrame(latePlan, lateHosting);
                    return new ControlledReadinessAttempt(
                        heldTargetIndex,
                        heldTile,
                        heldTile,
                        mapEarly,
                        mapLate,
                        earlyPlan.LinePhaseAttempt.Outcome,
                        latePlan.LinePhaseAttempt.Outcome,
                        early.Generation,
                        late.Generation,
                        early.SubmissionRevision,
                        late.SubmissionRevision,
                        earlyHosting.PresentationRevision,
                        lateHosting.PresentationRevision,
                        earlyObservation,
                        lateObservation);
                }
                finally
                {
                    late.Dispose();
                }
            }
            finally
            {
                session.FrameInvalidated -= OnLateInvalidated;
            }
        }
        finally
        {
            early.Dispose();
        }
        }
        finally
        {
            source.ReleaseAll();
            await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, source.UnfinishedReleaseCount);
            Assert.Equal(0, source.ActiveFetchCount);
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    private static async Task<ControlledMultiReadinessAttempt> CaptureControlledMultiReadinessAttemptAsync(
        StyleDocumentContext context,
        int heldTargetIndex,
        IReadOnlyList<string> expectedLate)
    {
        var source = new ControlledPointLineGeometrySource("a");
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
            [new(new CompositeSourceIdentity(
                Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "a"), source)]);
        session.Start();
        await source.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var branch = Assert.Single(session.BranchesForTesting);
        var targets = branch.Targets
            .Select(static placement => placement.Tile)
            .Distinct()
            .OrderBy(static tile => tile.Z)
            .ThenBy(static tile => tile.Y)
            .ThenBy(static tile => tile.X)
            .ToArray();
        Assert.Equal(4, targets.Length);
        Assert.InRange(heldTargetIndex, 0, targets.Length - 1);
        var heldTile = targets[heldTargetIndex];
        session.PromoteLinePhaseTokenForTesting(1);
        Assert.NotNull(branch.Handle);
        var handle = branch.Handle!;
        source.ReleaseExcept(heldTile);
        foreach (var tile in targets.Where(tile => tile != heldTile))
        {
            await handle.WaitForOutcomeAsync(tile).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }

        var preReleaseFrameCount = 0;
        var preReleaseCompleteFrameCount = 0;
        using (var preRelease = session.TryAcquireFrame())
        {
            if (preRelease is not null)
            {
                preReleaseFrameCount++;
                if (preRelease.IsComplete) preReleaseCompleteFrameCount++;
            }
        }

        var completeFrameAfterRelease = AcquireCommittedMultiFrameAsync(session);
        await Task.Yield();
        Assert.False(completeFrameAfterRelease.IsCompleted);
        source.Release(heldTile);
        await handle.WaitForOutcomeAsync(heldTile).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var frame = await completeFrameAfterRelease.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            using (var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics))
            {
                frame.Render(surface);
            }
            var hosting = Assert.IsType<HostingFrameId>(frame.HostingFrame);
            var observation = CaptureReadinessFrame(frame.LabelPlanForTesting, hosting);
            var placements = observation.Placements
                .Select(static placement => placement.Signature)
                .ToArray();
            return new ControlledMultiReadinessAttempt(
                placements,
                frame.IsComplete,
                frame.LabelPlanForTesting.LinePhaseAttempt.Outcome,
                preReleaseFrameCount,
                preReleaseCompleteFrameCount,
                observation);
        }
        finally
        {
            frame.Dispose();
        }
        }
        finally
        {
            source.ReleaseAll();
            await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, source.UnfinishedReleaseCount);
            Assert.Equal(0, source.ActiveFetchCount);
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    private static async Task<ReadinessProofRecord> CaptureReadinessProofAsync(
        StyleDocumentContext context,
        int heldTargetIndex,
        IReadOnlyList<string> expectedEarly,
        IReadOnlyList<string> expectedLate)
    {
        var map = await CaptureControlledReadinessAttemptAsync(
            context,
            heldTargetIndex,
            expectedEarly,
            expectedLate);
        var multi = await CaptureControlledMultiReadinessAttemptAsync(
            context,
            heldTargetIndex,
            expectedLate);
        return new ReadinessProofRecord(
            map.HeldTile,
            BuildReadinessProofEntries(map.EarlyFrame),
            BuildReadinessProofEntries(map.LateFrame),
            BuildReadinessProofEntries(multi.Frame),
            map.Generation,
            map.LateGeneration,
            map.SubmissionRevision,
            map.LateSubmissionRevision,
            map.EarlyPresentationRevision,
            map.LatePresentationRevision);
    }

    private static ReadinessProofEntry[] BuildReadinessProofEntries(
        ReadinessFrameObservation frame) =>
        frame.Placements
            .Select(placement => new ReadinessProofEntry(
                placement.Identity,
                placement.Anchor,
                frame.LineAttempt,
                frame.HostingFrame,
                FormatHostingFrameKey(frame.HostingFrame),
                placement.GlyphCount,
                placement.DiagnosticLabels))
            .ToArray();

    private static void AssertCanonicalEarlySignature(IReadOnlyList<string> actual) =>
        Assert.Equal(CanonicalEarlyEvents, actual);

    private static void AssertCanonicalLateSignature(IReadOnlyList<string> actual) =>
        Assert.Equal(CanonicalLateEvents, actual);

    private static void AssertCanonicalMultiSignature(IReadOnlyList<string> actual) =>
        AssertCanonicalLateSignature(actual);

    private static void AssertCanonicalProofEntries(ReadinessProofRecord proof)
    {
        AssertCanonicalReadinessEntries(
            CanonicalEarlyEntries,
            proof.EarlyEntries,
            static frame => Assert.Equal(CanonicalMapEarlyHostingFrame, frame));
        AssertCanonicalReadinessEntries(
            CanonicalLateEntries,
            proof.LateEntries,
            static frame => Assert.Equal(CanonicalMapLateHostingFrame, frame));

        var canonicalMultiFrame = HostingFrameId.Create(
            generation: 2,
            submissionRevision: 1,
            presentationRevision: 0,
            HeadlessRenderTests.Viewport());
        AssertCanonicalReadinessEntries(
            CanonicalMultiEntries,
            proof.MultiEntries,
            frame =>
            {
                Assert.Equal(canonicalMultiFrame.Generation, frame.Generation);
                Assert.Equal(canonicalMultiFrame.SubmissionRevision, frame.SubmissionRevision);
                Assert.True(frame.PresentationRevision > 0);
                Assert.Equal(canonicalMultiFrame.CameraDigest, frame.CameraDigest);
                Assert.Equal(canonicalMultiFrame.ViewportDigest, frame.ViewportDigest);
            });
    }

    private static void AssertCanonicalReadinessEntries(
        IReadOnlyList<CanonicalReadinessProofEntry> expected,
        IReadOnlyList<ReadinessProofEntry> actual,
        Action<HostingFrameId> assertFrame)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var index = 0; index < expected.Count; index++)
        {
            var expectedEntry = expected[index];
            var actualEntry = actual[index];
            Assert.Equal(expectedEntry.Identity, actualEntry.Identity);
            Assert.Equal(expectedEntry.Anchor, actualEntry.Anchor);
            Assert.Equal(expectedEntry.Attempt, actualEntry.Attempt);
            Assert.Equal(expectedEntry.GlyphCount, actualEntry.GlyphCount);
            Assert.Equal(expectedEntry.DiagnosticLabels, actualEntry.DiagnosticLabels);
            assertFrame(actualEntry.HostingFrame);
            Assert.Equal(FormatHostingFrameKey(actualEntry.HostingFrame), actualEntry.FrameKey);
            Assert.NotEqual(actualEntry.DiagnosticLabels, actualEntry.FrameKey);
        }
    }

    private static string ReadCurrentTestSource([CallerFilePath] string path = "")
    {
        var sourceFromCheckout = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../MultiSourceMapSessionTests.cs"));
        if (File.Exists(sourceFromCheckout))
        {
            return File.ReadAllText(sourceFromCheckout);
        }

        return File.ReadAllText(path);
    }

    private static int CountOrdinal(string value, string searched)
    {
        var count = 0;
        var offset = 0;
        while ((offset = value.IndexOf(searched, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += searched.Length;
        }

        return count;
    }

    private static async Task<MapReadinessSnapshot> WaitForMapSessionTargetOutcomesAsync(
        MapSession session,
        Action<MapReadinessSnapshot>? afterSnapshotCapture = null,
        Action<MapReadinessSnapshot>? afterOutcomeCompletion = null)
    {
        using var invalidations = new SemaphoreSlim(0);
        void OnInvalidated(object? sender, MapFrameInvalidatedEventArgs args) => invalidations.Release();
        session.FrameInvalidated += OnInvalidated;
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var generation = session.Generation;
                var revision = session.SubmissionRevision;
                var presentationRevision = session.PresentationRevisionForTesting;
                var handle = session.CurrentHandleForTesting;
                var targets = session.TargetPlacementsForTesting
                    .Select(static placement => placement.Tile)
                    .Distinct()
                    .ToArray();
                if (handle is not null && targets.Length != 0)
                {
                    var snapshot = new MapReadinessSnapshot(
                        generation,
                        revision,
                        presentationRevision,
                        handle,
                        targets);
                    afterSnapshotCapture?.Invoke(snapshot);
                    var remaining = deadline - DateTime.UtcNow;
                    await Task.WhenAll(targets.Select(tile =>
                        handle.WaitForOutcomeAsync(tile).AsTask())).WaitAsync(remaining);
                    afterOutcomeCompletion?.Invoke(snapshot);
                    if (generation == session.Generation
                        && revision == session.SubmissionRevision
                        && presentationRevision == session.PresentationRevisionForTesting
                        && ReferenceEquals(handle, session.CurrentHandleForTesting))
                    {
                        return snapshot;
                    }

                    continue;
                }

                await invalidations.WaitAsync(deadline - DateTime.UtcNow);
            }

            throw new TimeoutException("MapSession target outcome readiness did not stabilize.");
        }
        finally
        {
            session.FrameInvalidated -= OnInvalidated;
        }
    }

    private static async Task<MapFrame> AcquireCommittedMapFrameAsync(
        MapSession session,
        int expectedTargetCount,
        int expectedPlacementCount,
        long? afterPresentationRevision = null)
    {
        using var invalidations = new SemaphoreSlim(0);
        void OnInvalidated(object? sender, MapFrameInvalidatedEventArgs args) => invalidations.Release();
        session.FrameInvalidated += OnInvalidated;
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var candidate = session.TryAcquireFrame();
                if (candidate is not null)
                {
                    var plan = GetMapFramePlan(candidate);
                    if (plan.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Committed
                        && candidate.OriginsForTesting.Count == expectedTargetCount
                        && (afterPresentationRevision is null
                            || candidate.PresentationRevisionForTesting > afterPresentationRevision.Value)
                        // Committed line phase can precede point-glyph readiness.
                        // This count is hand-calculated by the caller (3 per
                        // tile), never the obsolete fixed four-placement rule.
                        && plan.Placements.Count == expectedPlacementCount)
                    {
                        return candidate;
                    }

                    candidate.Dispose();
                }

                await invalidations.WaitAsync(deadline - DateTime.UtcNow);
            }

            throw new TimeoutException(
                $"MapSession did not produce a committed {expectedPlacementCount}-placement frame.");
        }
        finally
        {
            session.FrameInvalidated -= OnInvalidated;
        }
    }

    private static async Task<MapFrame> AcquireCommittedMapFrameAsync(
        MapSession session,
        MapReadinessSnapshot readiness,
        int expectedPlacementCount,
        Action<MapReadinessSnapshot>? beforeCandidateAcceptance = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        using var invalidations = new SemaphoreSlim(0);
        void OnInvalidated(object? sender, MapFrameInvalidatedEventArgs args) => invalidations.Release();
        session.FrameInvalidated += OnInvalidated;
        try
        {
            var callbackPending = beforeCandidateAcceptance;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrentMapReadiness(session, readiness))
                {
                    readiness = await WaitForMapSessionTargetOutcomesAsync(session);
                    continue;
                }

                var candidate = session.TryAcquireFrame();
                if (candidate is not null)
                {
                    var callback = callbackPending;
                    callbackPending = null;
                    callback?.Invoke(readiness);
                    var hosting = candidate.HostingFrame;
                    var postCapture = CaptureCurrentMapReadinessSnapshot(session);
                    var plan = GetMapFramePlan(candidate);
                    if (hosting is { } frameKey
                        && candidate.Generation == readiness.Generation
                        && candidate.SubmissionRevision == readiness.SubmissionRevision
                        && candidate.PresentationRevisionForTesting == readiness.PresentationRevision
                        && frameKey.Generation == readiness.Generation
                        && frameKey.SubmissionRevision == readiness.SubmissionRevision
                        && frameKey.PresentationRevision == readiness.PresentationRevision
                        && IsCurrentMapReadiness(session, readiness)
                        && postCapture is not null
                        && IsSameMapReadiness(readiness, postCapture)
                        && plan.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Committed
                        && candidate.OriginsForTesting.Count == readiness.Targets.Length
                        && plan.Placements.Count == expectedPlacementCount)
                    {
                        return candidate;
                    }

                    candidate.Dispose();
                    readiness = await WaitForMapSessionTargetOutcomesAsync(session);
                    continue;
                }

                await invalidations.WaitAsync(deadline - DateTime.UtcNow, cancellationToken);
            }

            throw new TimeoutException(
                $"MapSession did not produce a committed {expectedPlacementCount}-placement frame for the captured readiness.");
        }
        finally
        {
            session.FrameInvalidated -= OnInvalidated;
        }
    }

    private static MapReadinessSnapshot? CaptureCurrentMapReadinessSnapshot(MapSession session)
    {
        var handle = session.CurrentHandleForTesting;
        var targets = session.TargetPlacementsForTesting
            .Select(static placement => placement.Tile)
            .Distinct()
            .ToArray();
        return handle is null || targets.Length == 0
            ? null
            : new MapReadinessSnapshot(
                session.Generation,
                session.SubmissionRevision,
                session.PresentationRevisionForTesting,
                handle,
                targets);
    }

    private static bool IsCurrentMapReadiness(
        MapSession session,
        MapReadinessSnapshot snapshot)
    {
        var current = CaptureCurrentMapReadinessSnapshot(session);
        return current is not null && IsSameMapReadiness(snapshot, current);
    }

    private static bool IsSameMapReadiness(
        MapReadinessSnapshot expected,
        MapReadinessSnapshot actual) =>
        expected.Generation == actual.Generation
        && expected.SubmissionRevision == actual.SubmissionRevision
        && expected.PresentationRevision == actual.PresentationRevision
        && ReferenceEquals(expected.Handle, actual.Handle)
        && expected.Targets.SequenceEqual(actual.Targets);

    private static async Task<MultiSourceMapFrame> AcquireCommittedMultiFrameAsync(
        MultiSourceMapSession session,
        Action<MultiSourceMapFrame>? candidateRejected = null,
        CancellationToken cancellationToken = default)
    {
        using var invalidations = new SemaphoreSlim(0);
        void OnInvalidated(object? sender, MultiSourceFrameInvalidatedEventArgs args) => invalidations.Release();
        session.FrameInvalidated += OnInvalidated;
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = session.TryAcquireFrame();
                if (candidate is not null)
                {
                    var plan = candidate.LabelPlanForTesting;
                    // Wait for target/asset readiness (IsComplete) and the
                    // committed line phase. Callers assert placement counts separately.
                    var targetsAndAssetsReady = candidate.IsComplete;
                    if (targetsAndAssetsReady
                        && plan.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Committed)
                    {
                        return candidate;
                    }

                    if (!targetsAndAssetsReady)
                    {
                        candidateRejected?.Invoke(candidate);
                    }
                    candidate.Dispose();
                }

                await invalidations.WaitAsync(deadline - DateTime.UtcNow, cancellationToken);
            }

            throw new TimeoutException(
                "MultiSourceMapSession did not produce a target/asset-complete frame with a committed line phase.");
        }
        finally
        {
            session.FrameInvalidated -= OnInvalidated;
        }
    }

    private static ResolvedLabelFramePlan<SkiaPreparedTile> GetMapFramePlan(MapFrame frame) =>
        Assert.IsType<ResolvedLabelFramePlan<SkiaPreparedTile>>(
            typeof(MapFrame)
                .GetField("_labelPlan", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(frame));

    private static ReadinessFrameObservation CaptureReadinessFrame(
        ResolvedLabelFramePlan<SkiaPreparedTile> plan,
        HostingFrameId hostingFrame) =>
        new(
            CaptureReadinessPlacements(plan),
            hostingFrame,
            plan.LinePhaseAttempt);

    private static ReadinessPlacementSnapshot[] CaptureReadinessPlacements(
        ResolvedLabelFramePlan<SkiaPreparedTile> plan) =>
        plan.Placements.Select(static placement => new ReadinessPlacementSnapshot(
            placement.LineRepeatDisplayIdentity?.Kind.ToString() ?? "Point",
            CanonicalAnchor(placement.ScreenPosition),
            placement.Glyphs.Count,
            string.Join(",", placement.DiagnosticLabels.Select(static label =>
                $"{label.Prepared.SourceId}/{label.Prepared.StyleLayerId}/{label.Prepared.FeatureStableOrdinal}/{label.Role}")))).ToArray();

    private static string[] NormalizeLinePlacementsForProbe(
        ResolvedLabelFramePlan<SkiaPreparedTile> plan) =>
        CaptureReadinessPlacements(plan)
            .Select(static placement => placement.Signature)
            .ToArray();

    private static string FormatHostingFrameKey(HostingFrameId hostingFrame) =>
        $"{hostingFrame.Generation}:{hostingFrame.SubmissionRevision}:{hostingFrame.PresentationRevision}:"
        + $"{hostingFrame.CameraDigest}:{hostingFrame.ViewportDigest}";

    private sealed record ControlledReadinessAttempt(
        int HeldTargetIndex,
        TileId HeldTile,
        TileId HeldTileAfterRelease,
        string[] MapEarly,
        string[] MapLate,
        LinePhaseAttemptOutcome EarlyOutcome,
        LinePhaseAttemptOutcome LateOutcome,
        long Generation,
        long LateGeneration,
        long SubmissionRevision,
        long LateSubmissionRevision,
        long EarlyPresentationRevision,
        long LatePresentationRevision,
        ReadinessFrameObservation EarlyFrame,
        ReadinessFrameObservation LateFrame);

    private sealed record ControlledMultiReadinessAttempt(
        string[] Placements,
        bool CompleteAfterRelease,
        LinePhaseAttemptOutcome Outcome,
        int PreReleaseFrameCount,
        int PreReleaseCompleteFrameCount,
        ReadinessFrameObservation Frame);

    private sealed record ReadinessFrameObservation(
        IReadOnlyList<ReadinessPlacementSnapshot> Placements,
        HostingFrameId HostingFrame,
        LinePhaseAttemptResult LineAttempt);

    private readonly record struct ReadinessPlacementSnapshot(
        string Identity,
        string Anchor,
        int GlyphCount,
        string DiagnosticLabels)
    {
        internal string Signature =>
            $"{Identity}/{Anchor}/{GlyphCount}/{DiagnosticLabels}";
    }

    private sealed record MapReadinessSnapshot(
        long Generation,
        long SubmissionRevision,
        long PresentationRevision,
        TileSnapshotHandle<SkiaPreparedTile> Handle,
        TileId[] Targets);

    private readonly record struct CanonicalReadinessProofEntry(
        string Identity,
        string Anchor,
        LinePhaseAttemptResult Attempt,
        int GlyphCount,
        string DiagnosticLabels);

    private readonly record struct ReadinessProofEntry(
        string Identity,
        string Anchor,
        LinePhaseAttemptResult Attempt,
        HostingFrameId HostingFrame,
        string FrameKey,
        int GlyphCount,
        string DiagnosticLabels)
    {
        internal string Signature =>
            $"{Identity}/{Anchor}/{GlyphCount}/{DiagnosticLabels}";
    }

    private sealed class ReadinessProofRecord
    {
        internal ReadinessProofRecord(
            TileId heldTile,
            IEnumerable<ReadinessProofEntry> early,
            IEnumerable<ReadinessProofEntry> late,
            IEnumerable<ReadinessProofEntry> multi,
            long generation,
            long lateGeneration,
            long submissionRevision,
            long lateSubmissionRevision,
            long earlyPresentationRevision,
            long latePresentationRevision)
        {
            HeldTile = heldTile;
            EarlyEntries = Array.AsReadOnly((early ?? throw new ArgumentNullException(nameof(early))).ToArray());
            LateEntries = Array.AsReadOnly((late ?? throw new ArgumentNullException(nameof(late))).ToArray());
            MultiEntries = Array.AsReadOnly((multi ?? throw new ArgumentNullException(nameof(multi))).ToArray());
            Early = Array.AsReadOnly(EarlyEntries.Select(static entry => entry.Signature).ToArray());
            Late = Array.AsReadOnly(LateEntries.Select(static entry => entry.Signature).ToArray());
            Multi = Array.AsReadOnly(MultiEntries.Select(static entry => entry.Signature).ToArray());
            Generation = generation;
            LateGeneration = lateGeneration;
            SubmissionRevision = submissionRevision;
            LateSubmissionRevision = lateSubmissionRevision;
            EarlyPresentationRevision = earlyPresentationRevision;
            LatePresentationRevision = latePresentationRevision;
        }

        internal TileId HeldTile { get; }
        internal IReadOnlyList<string> Early { get; }
        internal IReadOnlyList<string> Late { get; }
        internal IReadOnlyList<string> Multi { get; }
        internal IReadOnlyList<ReadinessProofEntry> EarlyEntries { get; }
        internal IReadOnlyList<ReadinessProofEntry> LateEntries { get; }
        internal IReadOnlyList<ReadinessProofEntry> MultiEntries { get; }
        internal long Generation { get; }
        internal long LateGeneration { get; }
        internal long SubmissionRevision { get; }
        internal long LateSubmissionRevision { get; }
        internal long EarlyPresentationRevision { get; }
        internal long LatePresentationRevision { get; }
    }

    private static async Task<LineReadmissionParitySnapshot> CaptureLineReadmissionParityAsync(
        bool multiSource)
    {
        var context = GlobalLineContext(singleSource: true);
        var blocked = new BlockingLineGeometrySource("a");
        var owners = new List<LinePhaseBuildPermitOwner>();
        if (multiSource)
        {
            await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
            session.SetContent(
                context.Style,
                new StyleRuntimeBinding(context, new FoundGlyphResolver()),
                [new(new CompositeSourceIdentity(
                    Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "a"), blocked)]);
            session.Start();
            await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Action? queued = null;
            var queueCalls = 0;
            var invalidations = 0;
            session.LinePhaseReadmissionQueueForTesting = action =>
            {
                Interlocked.Increment(ref queueCalls);
                queued = action;
                return true;
            };
            session.FrameInvalidated += (_, _) => Interlocked.Increment(ref invalidations);
            try
            {
                Fill(revision =>
                {
                    session.PromoteLinePhaseTokenForTesting(revision);
                    return session.CurrentLinePhaseTokenForTesting;
                });
                session.PromoteLinePhaseTokenForTesting(916);
                owners[0].Dispose();
                await WaitUntilAsync(() => queued is not null);
                Interlocked.Exchange(ref invalidations, 0);
                queued!();
                await WaitUntilAsync(() => Volatile.Read(ref invalidations) > 0);
                return new LineReadmissionParitySnapshot(
                    session.CurrentLinePhaseTokenForTesting!.PromotionGeneration,
                    Volatile.Read(ref queueCalls),
                    Volatile.Read(ref invalidations),
                    session.RetainedLinePhaseTokenCountForTesting,
                    session.LinePhaseReadmissionScheduledForTesting,
                    session.ActiveLinePhaseReadmissionTicketForTesting);
            }
            finally
            {
                foreach (var owner in owners) owner.Dispose();
                blocked.Release.TrySetResult(true);
            }
        }

        await using (var session = new MapSession(HeadlessRenderTests.Viewport()))
        {
            session.SetRuntimeBinding(new StyleRuntimeBinding(context, new FoundGlyphResolver()));
            session.SetSource(blocked);
            session.Start();
            await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Action? queued = null;
            var queueCalls = 0;
            var invalidations = 0;
            session.LinePhaseReadmissionQueueForTesting = action =>
            {
                Interlocked.Increment(ref queueCalls);
                queued = action;
                return true;
            };
            session.FrameInvalidated += (_, _) => Interlocked.Increment(ref invalidations);
            try
            {
                Fill(revision =>
                {
                    session.PromoteLinePhaseTokenForTesting(revision);
                    return session.CurrentLinePhaseTokenForTesting;
                });
                session.PromoteLinePhaseTokenForTesting(916);
                owners[0].Dispose();
                await WaitUntilAsync(() => queued is not null);
                Interlocked.Exchange(ref invalidations, 0);
                queued!();
                await WaitUntilAsync(() => Volatile.Read(ref invalidations) > 0);
                return new LineReadmissionParitySnapshot(
                    session.CurrentLinePhaseTokenForTesting!.PromotionGeneration,
                    Volatile.Read(ref queueCalls),
                    Volatile.Read(ref invalidations),
                    session.RetainedLinePhaseTokenCountForTesting,
                    session.LinePhaseReadmissionScheduledForTesting,
                    session.ActiveLinePhaseReadmissionTicketForTesting);
            }
            finally
            {
                foreach (var owner in owners) owner.Dispose();
                blocked.Release.TrySetResult(true);
            }
        }

        void Fill(Func<long, LinePhasePresentationToken?> promote)
        {
            for (var revision = 900L; revision < 916L; revision++)
            {
                var token = Assert.IsType<LinePhasePresentationToken>(promote(revision));
                Assert.True(token.TryAcquireBuildAttempt(out var owner, out _));
                owners.Add(Assert.IsType<LinePhaseBuildPermitOwner>(owner));
            }
        }
    }

    private static async Task<CompleteEmptyLineParitySnapshot> CaptureCompleteEmptyLineParityAsync(
        bool multiSource)
    {
        var context = GlobalEmptyLineContext();
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            var invalidations = 0;
            var readmissionQueues = 0;
            ResolvedLabelFramePlan<SkiaPreparedTile> plan;
            PresentationFrameBundle bundle;
            LinePhasePresentationToken token;
            SymbolPreparationRuntime runtime;
            uint[] pixels;
            int frameDisposeCount;
            bool currentTokenCleared;
            int retainedTokenCount;

            if (multiSource)
            {
                await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
                session.LinePhaseReadmissionInvalidationQueuedForTesting = () => invalidations++;
                session.LinePhaseReadmissionQueueForTesting = _ =>
                {
                    readmissionQueues++;
                    return false;
                };
                session.SetContent(
                    context.Style,
                    new StyleRuntimeBinding(context, new FoundGlyphResolver(), diagnosticSink: sink),
                    [new(new CompositeSourceIdentity(
                        Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "a"),
                        new LineGeometrySource("a"))]);
                session.Start();
                runtime = Assert.IsType<SymbolPreparationRuntime>(session.RuntimeForTesting);
                var frame = await AcquireAsync(session, candidate =>
                    candidate.IsComplete
                    && runtime.LineRepeatPhaseRegistry.CommitEpoch == 1);
                using (frame)
                {
                    plan = frame.LabelPlanForTesting;
                    token = Assert.IsType<LinePhasePresentationToken>(session.CurrentLinePhaseTokenForTesting);
                    using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
                    var previousSnapshotSequence = LastPresentationSnapshotSequence(collector);
                    frame.Render(surface);
                    bundle = CaptureCompletedPresentationBundle(
                        collector, previousSnapshotSequence, frame.HostingFrame);
                    pixels = Pixels(surface);
                }
                frameDisposeCount = frame.DisposeCountForTesting;
                await session.DisposeAsync();
                currentTokenCleared = session.CurrentLinePhaseTokenForTesting is null;
                retainedTokenCount = session.RetainedLinePhaseTokenCountForTesting;
            }
            else
            {
                await using var session = new MapSession(HeadlessRenderTests.Viewport());
                session.LinePhaseReadmissionInvalidationQueuedForTesting = () => invalidations++;
                session.LinePhaseReadmissionQueueForTesting = _ =>
                {
                    readmissionQueues++;
                    return false;
                };
                session.SetRuntimeBinding(new StyleRuntimeBinding(
                    context, new FoundGlyphResolver(), diagnosticSink: sink));
                session.SetSource(new LineGeometrySource("a"));
                session.Start();
                runtime = await WaitForMapRuntimeAsync(session);
                var frame = await AcquireAsync(session, candidate =>
                {
                    var candidatePlan = (ResolvedLabelFramePlan<SkiaPreparedTile>?)
                        typeof(MapFrame).GetField("_labelPlan", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                            .GetValue(candidate);
                    return candidatePlan?.LinePhaseAttempt == LinePhaseAttemptResult.NoDescriptors
                        && runtime.LineRepeatPhaseRegistry.CommitEpoch == 1;
                });
                using (frame)
                {
                    plan = Assert.IsType<ResolvedLabelFramePlan<SkiaPreparedTile>>(
                        typeof(MapFrame).GetField("_labelPlan", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                            .GetValue(frame));
                    token = Assert.IsType<LinePhasePresentationToken>(session.CurrentLinePhaseTokenForTesting);
                    Assert.Equal(1UL, runtime.LineRepeatPhaseRegistry.CommitEpoch);
                    var hostingFrame = Assert.IsType<HostingFrameId>(frame.HostingFrame);
                    using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
                    var previousSnapshotSequence = LastPresentationSnapshotSequence(collector);
                    frame.Render(surface);
                    bundle = CaptureCompletedPresentationBundle(
                        collector, previousSnapshotSequence, hostingFrame);
                    pixels = Pixels(surface);
                }
                frameDisposeCount = frame.DisposeCountForTesting;
                await session.DisposeAsync();
                currentTokenCleared = session.CurrentLinePhaseTokenForTesting is null;
                retainedTokenCount = session.RetainedLinePhaseTokenCountForTesting;
            }

            var sequences = bundle.PresentationSnapshot.Events.Select(static item => item.Sequence).ToArray();
            return new CompleteEmptyLineParitySnapshot(
                plan.LinePhaseAttempt.Outcome,
                plan.LinePhaseAttempt.DescriptorCount,
                runtime.LineRepeatPhaseRegistry.CommitEpoch,
                runtime.LineRepeatPhaseRegistry.ContentKeyCount,
                runtime.LineRepeatPhaseRegistry.ActiveFrameKeyCount,
                pixels,
                NormalizePointEvents(bundle),
                bundle.PresentationSnapshot.TerminalReason,
                sequences.Zip(sequences.Skip(1)).All(static pair => pair.First < pair.Second),
                invalidations,
                readmissionQueues,
                plan.PinCountForTesting,
                plan.ReleasedPinCountForTesting,
                plan.IsDisposed,
                frameDisposeCount,
                token.DrainCompletion.IsCompleted,
                currentTokenCleared,
                retainedTokenCount);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    private static async Task<SymbolPreparationRuntime> WaitForMapRuntimeAsync(MapSession session)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (session.RuntimeForTesting is { } runtime) return runtime;
            await Task.Delay(10);
        }
        throw new TimeoutException("The single-source runtime was not created.");
    }

    private static async Task<ProgressiveSessionSnapshot> CaptureProgressiveSessionAsync(
        bool multiSource)
    {
        return multiSource
            ? await CaptureProgressiveMultiSourceAsync()
            : await CaptureProgressiveSingleSourceAsync();
    }

    private static async Task<ProgressiveSessionSnapshot> CaptureProgressiveSingleSourceAsync()
    {
        var context = GlobalLineContext(singleSource: true);
        var source = new ControlledPointLineGeometrySource("a");
        var settled = false;
        var hooks = new PointLabelCandidatePlannerTestHooks
        {
            LinePhaseInputSettledOverride = _ => Volatile.Read(ref settled),
        };
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.LineCandidateHooksForTesting = hooks;
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new FoundGlyphResolver()));
        session.SetSource(source);
        session.Start();

        await source.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var targets = session.TargetPlacementsForTesting
            .Select(static placement => placement.Tile)
            .Distinct()
            .OrderBy(static tile => tile.Z)
            .ThenBy(static tile => tile.Y)
            .ThenBy(static tile => tile.X)
            .ToArray();
        Assert.Equal(4, targets.Length);
        var held = targets[^1];
        source.ReleaseExcept(held);
        await WaitUntilAsync(() => source.UnfinishedReleaseCount == 1);

        var provisional = await AcquireAsync(session, frame =>
        {
            var plan = GetMapFramePlan(frame);
            return frame.OriginsForTesting.Count < targets.Length
                && plan.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Provisional
                && plan.Placements.Count > 0;
        });
        var provisionalPlan = GetMapFramePlan(provisional);
        var provisionalSnapshot = new ProgressionAttempt(
            provisionalPlan.LinePhaseAttempt.Outcome,
            provisionalPlan.LinePhaseAttempt.DescriptorCount,
            HasDrawable: provisionalPlan.Placements.Count > 0,
            IsComplete: provisional.OriginsForTesting.Count == targets.Length);
        var provisionalPlacements = NormalizeLinePlacementsForProbe(provisionalPlan);
        Assert.True(AcceptProgressionPrefix(provisionalSnapshot));
        provisional.Dispose();
        Assert.Equal(1, provisional.DisposeCountForTesting);

        source.Release(held);
        await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
        Volatile.Write(ref settled, true);
        session.Refresh();
        var runtime = await WaitForMapRuntimeAsync(session);
        var committed = await AcquireAsync(session, frame =>
        {
            var plan = GetMapFramePlan(frame);
            return frame.OriginsForTesting.Count == targets.Length
                && plan.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Committed;
        });
        var committedPlan = GetMapFramePlan(committed);
        var committedSnapshot = new ProgressionAttempt(
            committedPlan.LinePhaseAttempt.Outcome,
            committedPlan.LinePhaseAttempt.DescriptorCount,
            HasDrawable: committedPlan.Placements.Count > 0,
            IsComplete: committed.OriginsForTesting.Count == targets.Length);
        // AcceptProgression compares descriptor count, not target count:
        // four tiles * two anchors59/309 =8 (old center-out had4).
        Assert.Equal(2 * targets.Length, committedSnapshot.DescriptorCount);
        Assert.True(AcceptProgression([provisionalSnapshot, committedSnapshot], 2 * targets.Length));
        var finalPlacements = NormalizeLinePlacementsForProbe(committedPlan);
        var finalPixels = RenderSingleFramePixels(committed);
        var finalPinCount = committedPlan.PinCountForTesting;
        committed.Dispose();
        Assert.Equal(1, committed.DisposeCountForTesting);
        Assert.Equal(finalPinCount, committedPlan.ReleasedPinCountForTesting);
        Assert.True(committedPlan.IsDisposed);
        var commitEpoch = runtime.LineRepeatPhaseRegistry.CommitEpoch;
        var activeFrameKeyCount = runtime.LineRepeatPhaseRegistry.ActiveFrameKeyCount;

        await session.DisposeAsync();
        await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
        return new ProgressiveSessionSnapshot(
            ProvisionalNonEmpty: provisionalSnapshot.HasDrawable,
            ProvisionalOutcome: provisionalSnapshot.Outcome,
            ProvisionalDescriptorCount: provisionalSnapshot.DescriptorCount,
            ProvisionalPlacements: provisionalPlacements,
            FinalOutcome: committedSnapshot.Outcome,
            FinalDescriptorCount: committedSnapshot.DescriptorCount,
            FinalPlacements: finalPlacements,
            FinalPixels: finalPixels,
            CommitEpoch: commitEpoch,
            ActiveFrameKeyCount: activeFrameKeyCount,
            ProvisionalDisposeCount: provisional.DisposeCountForTesting,
            FinalDisposeCount: committed.DisposeCountForTesting,
            FinalPinCount: finalPinCount,
            FinalReleasedPinCount: committedPlan.ReleasedPinCountForTesting,
            ActiveFetchCount: source.ActiveFetchCount,
            UnfinishedReleaseCount: source.UnfinishedReleaseCount,
            SessionClean: session.CurrentHandleForTesting is null
                && session.CurrentLinePhaseTokenForTesting is null
                && session.RetainedLinePhaseTokenCountForTesting == 0
                && runtime.LineRepeatPhaseRegistry.ActiveFrameKeyCount == 0);
    }

    private static async Task<ProgressiveSessionSnapshot> CaptureProgressiveMultiSourceAsync()
    {
        var context = GlobalLineContext(singleSource: true);
        var source = new ControlledPointLineGeometrySource("a");
        var settled = false;
        var hooks = new PointLabelCandidatePlannerTestHooks
        {
            LinePhaseInputSettledOverride = _ => Volatile.Read(ref settled),
        };
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.LineCandidateHooksForTesting = hooks;
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(
                Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "a"), source)]);
        session.Start();

        await source.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var branch = Assert.Single(session.BranchesForTesting);
        var targets = branch.Targets
            .Select(static placement => placement.Tile)
            .Distinct()
            .OrderBy(static tile => tile.Z)
            .ThenBy(static tile => tile.Y)
            .ThenBy(static tile => tile.X)
            .ToArray();
        Assert.Equal(4, targets.Length);
        var held = targets[^1];
        source.ReleaseExcept(held);
        await WaitUntilAsync(() => source.UnfinishedReleaseCount == 1);

        var provisional = await AcquireAsync(session, frame =>
            !frame.IsComplete
            && frame.Items.Select(static item => item.Placement.Tile).Distinct().Count() < targets.Length
            && frame.LabelPlanForTesting.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Provisional
            && frame.LabelPlanForTesting.Placements.Count > 0);
        var provisionalPlan = provisional.LabelPlanForTesting;
        var provisionalSnapshot = new ProgressionAttempt(
            provisionalPlan.LinePhaseAttempt.Outcome,
            provisionalPlan.LinePhaseAttempt.DescriptorCount,
            HasDrawable: provisionalPlan.Placements.Count > 0,
            IsComplete: provisional.IsComplete);
        var provisionalPlacements = NormalizeLinePlacementsForProbe(provisionalPlan);
        Assert.True(AcceptProgressionPrefix(provisionalSnapshot));
        provisional.Dispose();
        Assert.Equal(1, provisional.DisposeCountForTesting);

        source.Release(held);
        await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
        Volatile.Write(ref settled, true);
        var priorSequence = session.InvalidationSequence;
        session.QueueInvalidationForTesting(session.Generation);
        await WaitUntilAsync(() => session.InvalidationSequence > priorSequence);
        var runtime = Assert.IsType<SymbolPreparationRuntime>(session.RuntimeForTesting);
        var committed = await AcquireAsync(session, frame =>
            frame.IsComplete
            && frame.LabelPlanForTesting.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Committed);
        var committedPlan = committed.LabelPlanForTesting;
        var committedSnapshot = new ProgressionAttempt(
            committedPlan.LinePhaseAttempt.Outcome,
            committedPlan.LinePhaseAttempt.DescriptorCount,
            HasDrawable: committedPlan.Placements.Count > 0,
            IsComplete: committed.IsComplete);
        Assert.Equal(2 * targets.Length, committedSnapshot.DescriptorCount);
        Assert.True(AcceptProgression([provisionalSnapshot, committedSnapshot], 2 * targets.Length));
        var finalPlacements = NormalizeLinePlacementsForProbe(committedPlan);
        var finalPixels = RenderMultiSourceFramePixels(committed);
        var finalPinCount = committedPlan.PinCountForTesting;
        committed.Dispose();
        Assert.Equal(1, committed.DisposeCountForTesting);
        Assert.Equal(finalPinCount, committedPlan.ReleasedPinCountForTesting);
        Assert.True(committedPlan.IsDisposed);
        var commitEpoch = runtime.LineRepeatPhaseRegistry.CommitEpoch;
        var activeFrameKeyCount = runtime.LineRepeatPhaseRegistry.ActiveFrameKeyCount;

        await session.DisposeAsync();
        await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
        return new ProgressiveSessionSnapshot(
            ProvisionalNonEmpty: provisionalSnapshot.HasDrawable,
            ProvisionalOutcome: provisionalSnapshot.Outcome,
            ProvisionalDescriptorCount: provisionalSnapshot.DescriptorCount,
            ProvisionalPlacements: provisionalPlacements,
            FinalOutcome: committedSnapshot.Outcome,
            FinalDescriptorCount: committedSnapshot.DescriptorCount,
            FinalPlacements: finalPlacements,
            FinalPixels: finalPixels,
            CommitEpoch: commitEpoch,
            ActiveFrameKeyCount: activeFrameKeyCount,
            ProvisionalDisposeCount: provisional.DisposeCountForTesting,
            FinalDisposeCount: committed.DisposeCountForTesting,
            FinalPinCount: finalPinCount,
            FinalReleasedPinCount: committedPlan.ReleasedPinCountForTesting,
            ActiveFetchCount: source.ActiveFetchCount,
            UnfinishedReleaseCount: source.UnfinishedReleaseCount,
            SessionClean: session.BranchesForTesting.Count == 0
                && session.CurrentLinePhaseTokenForTesting is null
                && session.RetainedLinePhaseTokenCountForTesting == 0
                && runtime.LineRepeatPhaseRegistry.ActiveFrameKeyCount == 0);
    }

    private static bool AcceptProgressionPrefix(ProgressionAttempt attempt) =>
        attempt.Outcome == LinePhaseAttemptOutcome.Provisional
        && attempt.DescriptorCount > 0
        && attempt.HasDrawable
        && !attempt.IsComplete;

    private static bool AcceptProgression(
        IReadOnlyList<ProgressionAttempt> attempts,
        int expectedFinalDescriptorCount)
    {
        if (attempts.Count < 2) return false;
        var final = attempts[^1];
        var prefixes = attempts
            .Take(attempts.Count - 1)
            .ToArray();
        return prefixes.Length >= 1
            && prefixes.All(AcceptProgressionPrefix)
            && final.Outcome == LinePhaseAttemptOutcome.Committed
            && final.IsComplete
            && final.HasDrawable
            && final.DescriptorCount == expectedFinalDescriptorCount;
    }

    private static uint[] RenderSingleFramePixels(MapFrame frame)
    {
        using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        frame.Render(surface);
        return Pixels(surface);
    }

    private static uint[] RenderMultiSourceFramePixels(MultiSourceMapFrame frame)
    {
        using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        frame.Render(surface);
        return Pixels(surface);
    }

    private static async Task ExerciseSinglePresentationOwnerAsync()
    {
        const uint expectedColor = 0xFF336699u;
        const uint rejectedColor = 0xFFCC5500u;
        var context = PixelParityContext();
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.SetSource(new RenamedSource("a"));
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        session.Start();
        var owner = new TestPresentationOwner<MapFrame>(frame =>
            RenderSingleFramePixels(frame).Contains(expectedColor));
        var first = await AcquireCompleteSingleSourceParityFrameAsync(session);
        Assert.True(owner.TryPresent(first));
        Assert.Same(first, owner.Current);
        var firstPixels = owner.RenderCurrent(RenderSingleFramePixels);
        Assert.Contains(expectedColor, firstPixels);

        Assert.False(owner.TryPresent((MapFrame?)null));
        Assert.Same(first, owner.Current);
        Assert.Equal(firstPixels, owner.RenderCurrent(RenderSingleFramePixels));

        var rejectedContext = PixelParityContext("#CC5500");
        await using var rejectedSession = new MapSession(HeadlessRenderTests.Viewport());
        rejectedSession.SetSource(new RenamedSource("a"));
        rejectedSession.SetRuntimeBinding(new StyleRuntimeBinding(rejectedContext, new NoopResolver()));
        rejectedSession.Start();
        var rejected = await AcquireCompleteSingleSourceParityFrameAsync(rejectedSession);
        var rejectedPixels = RenderSingleFramePixels(rejected);
        Assert.Contains(rejectedColor, rejectedPixels);
        Assert.DoesNotContain(expectedColor, rejectedPixels);
        Assert.False(owner.TryPresent(rejected));
        Assert.Equal(1, rejected.DisposeCountForTesting);
        Assert.Same(first, owner.Current);
        Assert.Equal(firstPixels, owner.RenderCurrent(RenderSingleFramePixels));

        var currentCamera = HeadlessRenderTests.Viewport().Camera;
        session.SetCamera(new CameraState(
            currentCamera.CenterWorld,
            currentCamera.Zoom + 1,
            currentCamera.BearingDegrees,
            currentCamera.PaddingLogical));
        var replacement = await AcquireCompleteSingleSourceParityFrameAsync(session);
        Assert.True(owner.TryPresent(replacement));
        Assert.Same(replacement, owner.Current);
        Assert.Equal(1, first.DisposeCountForTesting);
        Assert.Contains(expectedColor, owner.RenderCurrent(RenderSingleFramePixels));
        owner.Dispose();
        Assert.Null(owner.Current);
        Assert.Equal(1, replacement.DisposeCountForTesting);
        Assert.Equal(1, owner.RejectedCount);
        Assert.Equal(1, owner.NullCandidateCount);
    }

    private static async Task ExerciseMultiPresentationOwnerAsync()
    {
        const uint expectedColor = 0xFF336699u;
        const uint rejectedColor = 0xFFCC5500u;
        var context = PixelParityContext();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new NoopResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
        session.Start();
        var owner = new TestPresentationOwner<MultiSourceMapFrame>(frame =>
            RenderMultiSourceFramePixels(frame).Contains(expectedColor));
        var first = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.True(owner.TryPresent(first));
        Assert.Same(first, owner.Current);
        var firstPixels = owner.RenderCurrent(RenderMultiSourceFramePixels);
        Assert.Contains(expectedColor, firstPixels);

        Assert.False(owner.TryPresent((MultiSourceMapFrame?)null));
        Assert.Same(first, owner.Current);
        Assert.Equal(firstPixels, owner.RenderCurrent(RenderMultiSourceFramePixels));

        var rejectedContext = PixelParityContext("#CC5500");
        await using var rejectedSession = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        rejectedSession.SetContent(
            rejectedContext.Style,
            new StyleRuntimeBinding(rejectedContext, new NoopResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
        rejectedSession.Start();
        var rejected = await AcquireAsync(rejectedSession, static frame => frame.IsComplete);
        var rejectedPixels = RenderMultiSourceFramePixels(rejected);
        Assert.Contains(rejectedColor, rejectedPixels);
        Assert.DoesNotContain(expectedColor, rejectedPixels);
        Assert.False(owner.TryPresent(rejected));
        Assert.Equal(1, rejected.DisposeCountForTesting);
        Assert.Same(first, owner.Current);
        Assert.Equal(firstPixels, owner.RenderCurrent(RenderMultiSourceFramePixels));

        var viewport = HeadlessRenderTests.Viewport();
        session.SetViewport(new ViewportSnapshot(
            new CameraState(
                viewport.Camera.CenterWorld,
                viewport.Camera.Zoom + 1,
                viewport.Camera.BearingDegrees,
                viewport.Camera.PaddingLogical),
            viewport.Metrics));
        var replacement = await AcquireAsync(session, static frame => frame.IsComplete);
        Assert.True(owner.TryPresent(replacement));
        Assert.Same(replacement, owner.Current);
        Assert.Equal(1, first.DisposeCountForTesting);
        Assert.Contains(expectedColor, owner.RenderCurrent(RenderMultiSourceFramePixels));
        owner.Dispose();
        Assert.Null(owner.Current);
        Assert.Equal(1, replacement.DisposeCountForTesting);
        Assert.Equal(1, owner.RejectedCount);
        Assert.Equal(1, owner.NullCandidateCount);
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
                var targetCount = session.BranchesForTesting.Sum(branch => branch.CurrentSubmission.Targets.Count);
                using var frame = await AcquireAsync(session, candidate => !candidate.IsComplete
                    && candidate.LabelPlanForTesting.PinCountForTesting == targetCount);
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
                using var frame = await AcquireCompleteSingleSourceParityFrameAsync(session);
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

    private static PresentationFrameBundle CaptureCompletedPresentationBundle(
        LabelPathDiagnosticCollector collector,
        long previousSnapshotSequence,
        HostingFrameId hostingFrame)
    {
        var export = collector.GetExport();
        var bundle = Assert.Single(export.PresentationFrameBundles,
            candidate => candidate.SnapshotSequence > previousSnapshotSequence);
        Assert.Equal(hostingFrame, bundle.HostingFrame);
        Assert.NotEqual(LabelPresentationTerminalReason.None, bundle.PresentationSnapshot.TerminalReason);
        return bundle;
    }

    private static long LastPresentationSnapshotSequence(LabelPathDiagnosticCollector collector)
    {
        var bundles = collector.GetExport().PresentationFrameBundles;
        return bundles.Count == 0
            ? 0
            : bundles.Max(static bundle => bundle.SnapshotSequence);
    }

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

    private static async Task<ulong> CaptureLinePromotionDigestAsync(Guid bindingId)
    {
        var context = GlobalLineContext(singleSource: true);
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        session.SetContent(
            context.Style,
            new StyleRuntimeBinding(context, new FoundGlyphResolver()),
            [new(new CompositeSourceIdentity(bindingId, "a"), new MixedGeometrySource("a"))]);
        session.Start();
        using var frame = await AcquireAsync(session, candidate =>
            candidate.IsComplete
            && session.CurrentLinePhaseTokenForTesting is not null
            && session.RuntimeForTesting!.LineRepeatPhaseRegistry.CommitEpoch == 1);
        return session.CurrentLinePhaseTokenForTesting!.PromotionInputDigest;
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

    private static StyleDocumentContext PixelParityContext(string fillColor = "#336699")
    {
        const string json = """
            {"version":8,"sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"a1","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#336699","fill-opacity":1}}]}
            """;
        return StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json.Replace("#336699", fillColor, StringComparison.Ordinal)),
            new StyleBaseLocation("base"));
    }

    private static StyleDocumentContext TwoSourceFillContext()
    {
        const string json = """
            {"version":8,"sources":{"a":{"type":"vector","tiles":["x"]},"b":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"a-fill","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#336699","fill-opacity":1}},
              {"id":"b-fill","type":"fill","source":"b","source-layer":"land","paint":{"fill-color":"#993366","fill-opacity":1}}]}
            """;
        return StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
    }

    private static StyleDocumentContext GlobalLineContext(bool singleSource = false)
    {
        var json = singleSource
            ? """
              {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
                {"id":"a-line","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"line","symbol-spacing":250,"text-field":"A","text-font":["Test"],"text-size":24}}]}
              """
            : """
              {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]},"b":{"type":"vector","tiles":["x"]}},"layers":[
                {"id":"a-line","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"line","symbol-spacing":250,"text-field":"A","text-font":["Test"],"text-size":24}},
                {"id":"b-line","type":"symbol","source":"b","source-layer":"land","layout":{"symbol-placement":"line","symbol-spacing":250,"text-field":"B","text-font":["Test"],"text-size":24}}]}
              """;
        return StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
    }

    private static StyleDocumentContext GlobalMixedLabelContext()
    {
        const string json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"fill","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#336699"}},
              {"id":"point","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"point","text-field":"A","text-font":["Test"],"text-size":24}},
              {"id":"line","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"line","text-field":"B","text-font":["Test"],"text-size":24}}]}
            """;
        return StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
    }

    private static StyleDocumentContext GlobalEmptyLineContext()
    {
        const string json = """
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"line","type":"symbol","source":"a","source-layer":"land","layout":{"symbol-placement":"line","text-field":"","text-font":["Test"],"text-size":24}}]}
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

    private sealed record LineParitySnapshot(
        uint[] Pixels,
        LineParityPlacement[] Placements,
        string[] Events,
        LabelPresentationTerminalReason TerminalReason,
        LinePhaseAttemptOutcome LineOutcome,
        int DescriptorCount,
        bool SequencesStrictlyIncrease,
        int PinCount,
        int ReleasedPinCount,
        int FrameDisposeCount);

    private readonly record struct LineParityPlacement(string Identity, ScreenPoint Position);

    private sealed record LineReadmissionParitySnapshot(
        long CurrentPromotionRevision,
        int QueueCalls,
        int InvalidationCount,
        int RetainedCount,
        bool Scheduled,
        ulong ActiveTicket);

    private readonly record struct ProgressionAttempt(
        LinePhaseAttemptOutcome Outcome,
        int DescriptorCount,
        bool HasDrawable,
        bool IsComplete);

    private sealed record ProgressiveSessionSnapshot(
        bool ProvisionalNonEmpty,
        LinePhaseAttemptOutcome ProvisionalOutcome,
        int ProvisionalDescriptorCount,
        string[] ProvisionalPlacements,
        LinePhaseAttemptOutcome FinalOutcome,
        int FinalDescriptorCount,
        string[] FinalPlacements,
        uint[] FinalPixels,
        ulong CommitEpoch,
        int ActiveFrameKeyCount,
        int ProvisionalDisposeCount,
        int FinalDisposeCount,
        int FinalPinCount,
        int FinalReleasedPinCount,
        int ActiveFetchCount,
        int UnfinishedReleaseCount,
        bool SessionClean);

    private sealed record CompleteEmptyLineParitySnapshot(
        LinePhaseAttemptOutcome LineOutcome,
        int DescriptorCount,
        ulong CommitEpoch,
        int ContentKeyCount,
        int ActiveFrameKeyCount,
        uint[] Pixels,
        string[] Events,
        LabelPresentationTerminalReason TerminalReason,
        bool SequencesStrictlyIncrease,
        int InvalidationCount,
        int ReadmissionQueueCount,
        int PinCount,
        int ReleasedPinCount,
        bool PlanDisposed,
        int FrameDisposeCount,
        bool TokenDrained,
        bool CurrentTokenCleared,
        int RetainedTokenCount);

    private sealed record PartialParitySnapshot(
        uint[] Pixels,
        bool IsComplete,
        int LabelPlacementCount,
        string[] Events,
        LabelPresentationTerminalReason TerminalReason,
        int PinCount,
        int ReleasedPinCount,
        int FrameDisposeCount);

    private sealed class TestPresentationOwner<TFrame>(Func<TFrame, bool> canPresent)
        : IDisposable
        where TFrame : class, IDisposable
    {
        private readonly object _gate = new();
        private TFrame? _current;
        private int _rejectedCount;
        private int _nullCandidateCount;

        internal TFrame? Current
        {
            get { lock (_gate) return _current; }
        }

        internal int RejectedCount => Volatile.Read(ref _rejectedCount);

        internal int NullCandidateCount => Volatile.Read(ref _nullCandidateCount);

        internal bool TryPresent(TFrame? candidate)
        {
            if (candidate is null)
            {
                Interlocked.Increment(ref _nullCandidateCount);
                return false;
            }

            if (!canPresent(candidate))
            {
                candidate.Dispose();
                Interlocked.Increment(ref _rejectedCount);
                return false;
            }

            TFrame? previous;
            lock (_gate)
            {
                previous = _current;
                _current = candidate;
            }
            previous?.Dispose();
            return true;
        }

        internal TResult RenderCurrent<TResult>(Func<TFrame, TResult> render)
        {
            TFrame current;
            lock (_gate)
            {
                current = _current ?? throw new InvalidOperationException("No frame is currently presented.");
            }
            return render(current);
        }

        public void Dispose()
        {
            TFrame? previous;
            lock (_gate)
            {
                previous = _current;
                _current = null;
            }
            previous?.Dispose();
        }
    }

    private static IReadOnlyList<SkiaPreparedTile> FrameRawTiles(MultiSourceMapFrame frame)
    {
        var leases = (IEnumerable<PreparedTileLease<SkiaPreparedTile>>)typeof(MultiSourceMapFrame)
            .GetField("_leases", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(frame)!;
        var raw = new List<SkiaPreparedTile>();
        foreach (var lease in leases)
        {
            using var pin = lease.AcquireDrawPin();
            raw.Add(pin.Raw);
        }

        return raw;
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

    private static R0SubmissionCorrelation CreateSubmissionCorrelation(RecordingR0Queue queue)
    {
        var key = new R0RequestKey(
            41,
            new MapCamera(new LngLat(139.7, 35.6), 3),
            new MapViewport(320, 240, 1.5));
        return new R0SubmissionCorrelation(
            key,
            queue,
            new R0SubmissionOrigin(91, 41));
    }

    private static void AssertSessionSubmission(
        R0InternalEvent value,
        R0SubmissionCorrelation correlation,
        long generation,
        long submissionRevision)
    {
        Assert.Equal(R0InternalEventKind.SessionSubmitted, value.Kind);
        Assert.Equal(correlation.RequestKey, value.RequestKey);
        Assert.Equal(generation, value.Generation);
        Assert.Equal<long?>(submissionRevision, value.SubmissionRevision);
        Assert.Null(value.PresentationRevision);
        Assert.Null(value.HostingFrame);
    }

    private sealed class RecordingR0Queue(bool throwOnWrite = false, bool returnFalse = false) : IR0InternalEventQueue
    {
        private readonly ConcurrentQueue<R0InternalEvent> _events = new();
        private readonly ConcurrentQueue<Exception> _producerFailures = new();
        private readonly ConcurrentQueue<long> _requestCorrelationLosses = new();

        internal IReadOnlyList<R0InternalEvent> Events => _events.ToArray();
        internal IReadOnlyList<Exception> ProducerFailures => _producerFailures.ToArray();
        internal IReadOnlyList<long> RequestCorrelationLosses => _requestCorrelationLosses.ToArray();

        public bool TryWrite(in R0InternalEvent value)
        {
            if (throwOnWrite) throw new InvalidOperationException("synthetic producer queue failure");
            if (returnFalse) return false;
            _events.Enqueue(value);
            return true;
        }

        public void RecordProducerFailure(Exception exception) => _producerFailures.Enqueue(exception);

        public void RecordRequestCorrelationLoss(long count) => _requestCorrelationLosses.Enqueue(count);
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

    private static async Task<MapFrame> AcquireAsync(
        MapSession session,
        Func<MapFrame, bool> predicate)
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
        throw new TimeoutException("A matching single-source frame was not produced.");
    }

    private static bool AcceptsCompleteSingleSourceParityFrame(
        IReadOnlyList<MapPresentationOrigin> origins,
        int expectedTargetPlacementCount) =>
        expectedTargetPlacementCount > 0
        && origins.Count == expectedTargetPlacementCount
        && origins.All(static origin => origin == MapPresentationOrigin.Target);

    private static async Task<MapFrame> AcquireCompleteSingleSourceParityFrameAsync(
        MapSession session,
        Action<RejectedSingleSourceParityCandidate>? rejectObserver = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var expectedTargetPlacementCount = session.TargetPlacementsForTesting.Count;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (session.TryAcquireFrame() is { } candidate)
            {
                var origins = candidate.OriginsForTesting.ToArray();
                var accepted = AcceptsCompleteSingleSourceParityFrame(
                    origins,
                    expectedTargetPlacementCount);
                if (accepted) return candidate;

                candidate.Dispose();
                rejectObserver?.Invoke(new RejectedSingleSourceParityCandidate(
                    candidate,
                    origins,
                    accepted,
                    candidate.DisposeCountForTesting));
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("A complete single-source parity frame was not produced.");
    }

    private static async Task<AcquisitionCleanupObservation> ObserveAndDisposeAcquisitionAsync(
        Task<MapFrame>? acquisition)
    {
        if (acquisition is null)
        {
            return new AcquisitionCleanupObservation(
                Started: false,
                TerminalObserved: true,
                Status: TaskStatus.Created,
                ReturnedFrame: false,
                ReturnedFrameDisposeCount: 0,
                TerminalException: null,
                SourceIdle: false);
        }

        try
        {
            var frame = await acquisition.WaitAsync(TimeSpan.FromSeconds(5));
            frame.Dispose();
            return new AcquisitionCleanupObservation(
                Started: true,
                TerminalObserved: true,
                Status: acquisition.Status,
                ReturnedFrame: true,
                ReturnedFrameDisposeCount: frame.DisposeCountForTesting,
                TerminalException: null,
                SourceIdle: false);
        }
        catch (Exception exception)
        {
            return new AcquisitionCleanupObservation(
                Started: true,
                TerminalObserved: acquisition.IsCompleted,
                Status: acquisition.Status,
                ReturnedFrame: false,
                ReturnedFrameDisposeCount: 0,
                TerminalException: exception,
                SourceIdle: false);
        }
    }

    private static async Task RunCompleteSingleSourceParityBarrierAsync(
        bool injectFailureAfterFirstReject = false,
        bool observeSessionDispose = false,
        Action<ControlledParitySource, AcquisitionCleanupObservation, Exception?>? cleanupObserver = null)
    {
        var viewport = HeadlessRenderTests.Viewport();
        var context = PixelParityContext();
        var binding = new StyleRuntimeBinding(context, new NoopResolver());
        var descriptor = new MvtTileSourceDescriptor(
            "a",
            new TilePyramidSpec(0, 4, wrapX: true));
        var expectedTargetCount = TileCoverage.ComputeNorthUp(
            viewport.Camera.CenterWorld,
            viewport.Camera.Zoom,
            viewport.Metrics,
            descriptor.Pyramid).Count;
        Assert.InRange(expectedTargetCount, 2, TileCoverage.MaxTileCount);
        var source = new ControlledParitySource("a", expectedTargetCount);
        var options = new TileLoadCoordinatorOptions(
            maxConcurrentFetches: expectedTargetCount,
            maxConcurrentDecodePrepares: expectedTargetCount,
            workerCount: expectedTargetCount);
        Assert.Equal(expectedTargetCount, options.MaxConcurrentFetches);
        Assert.Equal(expectedTargetCount, options.MaxConcurrentDecodePrepares);
        Assert.Equal(expectedTargetCount, options.WorkerCount);

        Task<MapFrame>? acquisition = null;
        Exception? primaryException = null;
        Exception? cleanupException = null;

        try
        {
            await using (var single = new MapSession(
                viewport,
                renderer: null,
                coordinatorOptions: options,
                timeProvider: null))
            {
                if (observeSessionDispose)
                {
                    single.ShutdownContinuationBeforeGateForTesting =
                        source.ObserveSessionDisposeForTesting;
                }

                var cleanupObservation = new AcquisitionCleanupObservation(
                    Started: false,
                    TerminalObserved: true,
                    Status: TaskStatus.Created,
                    ReturnedFrame: false,
                    ReturnedFrameDisposeCount: 0,
                    TerminalException: null,
                    SourceIdle: false);
                try
                {
                    single.SetSource(source);
                    single.SetRuntimeBinding(binding);
                    single.Start();

                    var targets = single.TargetPlacementsForTesting
                        .Select(static placement => placement.Tile)
                        .Distinct()
                        .ToArray();
                    Assert.Equal(expectedTargetCount, targets.Length);
                    Assert.InRange(targets.Length, 2, options.MaxConcurrentFetches);
                    await source.AllTargetsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal(expectedTargetCount, source.StartedCount);

                    var held = targets.OrderBy(static tile => tile.Z)
                        .ThenBy(static tile => tile.Y)
                        .ThenBy(static tile => tile.X)
                        .Last();
                    source.ReleaseExcept(held);
                    Assert.Equal(expectedTargetCount - 1, source.ReleasedCount);
                    Assert.Equal(1, source.UnreleasedCount);

                    var rejected = new RejectedSingleSourceParityCollector();
                    acquisition = AcquireCompleteSingleSourceParityFrameAsync(
                        single,
                        rejected.Capture);
                    var first = await Task.WhenAny(rejected.FirstObserved, acquisition)
                        .WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Same(rejected.FirstObserved, first);
                    var partial = await rejected.FirstObserved.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Same(partial.Frame, rejected.First.Frame);
                    await rejected.SecondObserved.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(rejected.CallbackCount >= 2);
                    Assert.Same(partial.Frame, rejected.First.Frame);
                    Assert.Same(partial.Origins, rejected.First.Origins);
                    Assert.False(rejected.First.OracleAccepted);
                    Assert.Equal(1, rejected.First.DisposeCount);
                    Assert.InRange(partial.Origins.Count, 1, expectedTargetCount - 1);
                    Assert.All(partial.Origins,
                        static origin => Assert.Equal(MapPresentationOrigin.Target, origin));
                    Assert.Equal(1, partial.DisposeCount);
                    Assert.Equal(1, partial.Frame.DisposeCountForTesting);
                    Assert.False(acquisition.IsCompleted);
                    Assert.Equal(expectedTargetCount - 1, source.ReleasedCount);
                    Assert.Equal(1, source.UnreleasedCount);

                    if (injectFailureAfterFirstReject)
                    {
                        throw new InvalidOperationException("D0a acquisition cleanup probe");
                    }

                    source.Release(held);
                    Assert.Equal(expectedTargetCount, await source.WaitForReleasedCountAsync(expectedTargetCount));
                    var complete = await acquisition.WaitAsync(TimeSpan.FromSeconds(5));
                    uint[] singlePixels;
                    try
                    {
                        Assert.Equal(expectedTargetCount, complete.OriginsForTesting.Count);
                        Assert.All(complete.OriginsForTesting,
                            static origin => Assert.Equal(MapPresentationOrigin.Target, origin));
                        using var surface = SkiaRenderSurface.CreateOwned(complete.Viewport.Metrics);
                        complete.Render(surface);
                        singlePixels = Pixels(surface);
                        Assert.Contains(0xFF336699u, singlePixels);
                    }
                    finally
                    {
                        complete.Dispose();
                    }
                    Assert.Equal(1, complete.DisposeCountForTesting);

                    await using var multi = new MultiSourceMapSession(viewport);
                    multi.SetContent(
                        context.Style,
                        binding,
                        [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
                    multi.Start();
                    var multiFrame = await AcquireAsync(multi, static frame => frame.IsComplete);
                    uint[] multiPixels;
                    try
                    {
                        using var surface = SkiaRenderSurface.CreateOwned(multiFrame.Viewport.Metrics);
                        multiFrame.Render(surface);
                        multiPixels = Pixels(surface);
                        Assert.Contains(0xFF336699u, multiPixels);
                    }
                    finally
                    {
                        multiFrame.Dispose();
                    }
                    Assert.Equal(1, multiFrame.DisposeCountForTesting);
                    Assert.Equal(singlePixels, multiPixels);
                }
                catch (Exception exception)
                {
                    primaryException = exception;
                }
                finally
                {
                    source.ReleaseAll();
                    try
                    {
                        cleanupObservation = await ObserveAndDisposeAcquisitionAsync(acquisition);
                        if (!cleanupObservation.TerminalObserved)
                        {
                            cleanupException ??= cleanupObservation.TerminalException
                                ?? new TimeoutException("Acquisition did not reach a terminal state during cleanup.");
                        }
                        if (cleanupObservation.ReturnedFrame)
                        {
                            source.ObserveAcquisitionDisposeForTesting();
                        }
                    }
                    catch (Exception exception)
                    {
                        cleanupException ??= exception;
                    }

                    try
                    {
                        await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
                        cleanupObservation = cleanupObservation with { SourceIdle = true };
                    }
                    catch (Exception exception)
                    {
                        cleanupException ??= exception;
                    }

                    try
                    {
                        cleanupObserver?.Invoke(source, cleanupObservation, cleanupException);
                    }
                    catch (Exception exception)
                    {
                        cleanupException ??= exception;
                    }
                }
            }
        }
        catch (Exception exception)
        {
            primaryException ??= exception;
        }
        finally
        {
            try
            {
                source.ReleaseAll();
            }
            catch (Exception exception)
            {
                cleanupException ??= exception;
            }

            try
            {
                await source.WaitForIdleAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception exception)
            {
                cleanupException ??= exception;
            }
        }

        if (primaryException is not null)
        {
            ExceptionDispatchInfo.Capture(primaryException).Throw();
        }

        if (cleanupException is not null)
        {
            ExceptionDispatchInfo.Capture(cleanupException).Throw();
        }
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
        return Pixels(image);
    }

    private sealed class ThrowingRestoreAdapter(SKCanvas canvas, Exception failure) : ICanvasAdapter
    {
        private readonly SkiaCanvasAdapter _inner = new(canvas);
        private int _restoreCount;
        public int Save() => _inner.Save();
        public void RestoreToCount(int count)
        {
            _inner.RestoreToCount(count);
            if (Interlocked.Increment(ref _restoreCount) == 1) throw failure;
        }
        public void Translate(float x, float y) => _inner.Translate(x, y);
        public void Scale(float scale) => _inner.Scale(scale);
        public void RotateDegrees(float degrees) => _inner.RotateDegrees(degrees);
        public void ClipRect(float left, float top, float right, float bottom) => _inner.ClipRect(left, top, right, bottom);
        public void DrawPath(SKPath path, SKPaint paint) => _inner.DrawPath(path, paint);
        public void Clear(SKColor color) => _inner.Clear(color);
        public void DrawImage(SKImage image, SKRect source, SKRect destination, SKSamplingOptions sampling, SKPaint paint) =>
            _inner.DrawImage(image, source, destination, sampling, paint);
        public void Concat(SKMatrix matrix) => _inner.Concat(matrix);
        public SKMatrix TotalMatrix => _inner.TotalMatrix;
        public bool IsClipRect => _inner.IsClipRect;
        public SKRectI DeviceClipBounds => _inner.DeviceClipBounds;
        public int SaveCount => _inner.SaveCount;
    }

    private static uint[] RenderBufferedFrame(
        MultiSourceMapFrame frame,
        bool explicitSrgb,
        bool direct = false,
        SKColorType colorType = SKColorType.Rgba8888,
        bool linearProfile = false,
        float? startScale = null,
        double originX = 0,
        float startTranslationX = 0)
    {
        var viewport = frame.Viewport;
        var physical = viewport.Metrics.PhysicalSize;
        var width = checked((int)Math.Ceiling(physical.Width) + 64);
        var height = checked((int)Math.Ceiling(physical.Height) + 48);
        var scale = startScale ?? (float)viewport.Metrics.DeviceScale;
        SKColorSpace? colorSpace = explicitSrgb
            ? SKColorSpace.CreateSrgb()
            : linearProfile
                ? SKColorSpace.CreateSrgbLinear()
                : null;
        try
        {
            using var target = SKSurface.Create(new SKImageInfo(
                width, height, colorType, SKAlphaType.Premul, colorSpace))
                ?? throw new InvalidOperationException("Could not create E2b CPU-raster target.");
            target.Canvas.Clear(SKColors.White);
            target.Canvas.Scale(scale);
            if (startTranslationX != 0) target.Canvas.Translate(startTranslationX / scale, 0);
            using var borrowed = SkiaRenderSurface.Borrow(
                target.Canvas,
                new SizeD(width, height),
                new PhysicalPoint(originX, 0),
                canvasHasDeviceScale: true);

            if (!direct)
            {
                frame.Render(borrowed);
            }
            else
            {
                var renderer = new SkiaTileRenderer();
                using var renderFrame = renderer.BeginFrame(borrowed, viewport);
                foreach (var item in frame.Items)
                {
                    renderer.DrawTileLayerSlice(
                        renderFrame,
                        item.Lease,
                        item.Placement,
                        item.DocumentLayerIndex);
                }
                renderer.DrawLabels(renderFrame, frame.LabelPlanForTesting);
            }

            using var image = target.Snapshot();
            return Pixels(image);
        }
        finally
        {
            colorSpace?.Dispose();
        }
    }

    private static uint[] Pixels(SKImage image)
    {
        using var pixels = image.PeekPixels();
        var result = new uint[image.Width * image.Height];
        var offset = 0;
        for (var y = 0; y < image.Height; y++)
        for (var x = 0; x < image.Width; x++)
            result[offset++] = (uint)pixels!.GetPixelColor(x, y);
        return result;
    }

    private readonly record struct PixelDifference(
        int DifferingPixels,
        int MaximumChannelDifference,
        long TotalChannelDifference);

    private static PixelDifference ComparePixelArrays(uint[] first, uint[] second)
    {
        Assert.Equal(first.Length, second.Length);
        var differingPixels = 0;
        var maximum = 0;
        long total = 0;
        for (var index = 0; index < first.Length; index++)
        {
            var pixelDiffers = false;
            for (var shift = 0; shift <= 24; shift += 8)
            {
                var left = (int)((first[index] >> shift) & 0xff);
                var right = (int)((second[index] >> shift) & 0xff);
                var difference = Math.Abs(left - right);
                if (difference == 0) continue;
                pixelDiffers = true;
                maximum = Math.Max(maximum, difference);
                total += difference;
            }
            if (pixelDiffers) differingPixels++;
        }
        return new PixelDifference(differingPixels, maximum, total);
    }

    [Fact]
    public void A1_MultiSourceBranchBindingFactoryBuildsTypedHostingIdentity()
    {
        var id = Guid.NewGuid();
        var source = new RenamedSource("a");
        var binding = MultiSourceBranchBinding.Create(id, "a", source);

        Assert.Equal(id, binding.Identity.BindingId);
        Assert.Equal("a", binding.Identity.SourceId);
        Assert.Same(source, binding.Source);
        Assert.Throws<ArgumentNullException>(() =>
            MultiSourceBranchBinding.Create(id, "a", null!));
        Assert.Throws<ArgumentException>(() =>
            MultiSourceBranchBinding.Create(Guid.Empty, "a", source));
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

    private sealed record AcquisitionCleanupObservation(
        bool Started,
        bool TerminalObserved,
        TaskStatus Status,
        bool ReturnedFrame,
        int ReturnedFrameDisposeCount,
        Exception? TerminalException,
        bool SourceIdle);

    private sealed class AcquisitionCleanupProbe
    {
        private readonly TaskCompletionSource<AcquisitionCleanupObservation> _observed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task<AcquisitionCleanupObservation> Observed => _observed.Task;
        internal ControlledParitySource? Source { get; private set; }
        internal Exception? CleanupException { get; private set; }

        internal void Observe(
            ControlledParitySource source,
            AcquisitionCleanupObservation observation,
            Exception? cleanupException)
        {
            Source = source;
            CleanupException = cleanupException;
            _observed.TrySetResult(observation);
        }
    }

    private sealed record RejectedSingleSourceParityCandidate(
        MapFrame Frame,
        IReadOnlyList<MapPresentationOrigin> Origins,
        bool OracleAccepted,
        int DisposeCount);

    private sealed class RejectedSingleSourceParityCollector
    {
        private readonly TaskCompletionSource<RejectedSingleSourceParityCandidate> _firstObserved =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _secondObserved =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private RejectedSingleSourceParityCandidate? _first;
        private int _callbackCount;

        internal Task<RejectedSingleSourceParityCandidate> FirstObserved => _firstObserved.Task;
        internal Task<int> SecondObserved => _secondObserved.Task;
        internal int CallbackCount => Volatile.Read(ref _callbackCount);
        internal RejectedSingleSourceParityCandidate First =>
            Volatile.Read(ref _first) ?? throw new InvalidOperationException("No reject was captured.");

        internal void Capture(RejectedSingleSourceParityCandidate candidate)
        {
            var count = Interlocked.Increment(ref _callbackCount);
            if (Interlocked.CompareExchange(ref _first, candidate, null) is null)
            {
                _firstObserved.TrySetResult(candidate);
            }

            if (count >= 2)
            {
                _secondObserved.TrySetResult(count);
            }
        }
    }

    private sealed class ControlledNoDataSource : IMvtTileSource
    {
        private readonly ConcurrentDictionary<TileId, TaskCompletionSource> _releases = new();
        public MvtTileSourceDescriptor Descriptor { get; } = new("a", new TilePyramidSpec(0, 4, true));
        private TaskCompletionSource Gate(TileId tile) => _releases.GetOrAdd(tile,
            static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            await Gate(tile).Task.WaitAsync(cancellationToken);
            return MvtFetchResult.FromNoData(tile, NoDataReason.NotFound);
        }
        internal void Release(TileId tile) => Gate(tile).TrySetResult();
        internal void ReleaseAll()
        {
            foreach (var gate in _releases.Values) gate.TrySetResult();
        }
    }

    private sealed class ControlledParitySource(string id, int expectedTargetCount) : IMvtTileSource
    {
        private readonly HeadlessRenderTests.DataSource _inner = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<
            TileId, TaskCompletionSource<bool>> _releaseByTile = new();
        private readonly int _expectedTargetCount = expectedTargetCount > 0
            ? expectedTargetCount
            : throw new ArgumentOutOfRangeException(nameof(expectedTargetCount));
        private int _releasedCount;
        private int _sequence;
        private int _releaseAllSequence;
        private int _acquisitionDisposeSequence;
        private int _sessionDisposeSequence;
        private readonly TaskCompletionSource<bool> _sessionDisposeObserved =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MvtTileSourceDescriptor Descriptor { get; } =
            new(id, new TilePyramidSpec(0, 4, wrapX: true));
        internal TaskCompletionSource<bool> AllTargetsStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int StartedCount => _releaseByTile.Count;
        internal int ReleasedCount => Volatile.Read(ref _releasedCount);
        internal int UnreleasedCount =>
            _releaseByTile.Values.Count(static release => !release.Task.IsCompleted);
        internal Task SessionDisposeObserved => _sessionDisposeObserved.Task;
        internal int ReleaseAllSequenceForTesting => Volatile.Read(ref _releaseAllSequence);
        internal int AcquisitionDisposeSequenceForTesting => Volatile.Read(ref _acquisitionDisposeSequence);
        internal int SessionDisposeSequenceForTesting => Volatile.Read(ref _sessionDisposeSequence);

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            var release = _releaseByTile.GetOrAdd(
                tile,
                static _ => new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously));
            if (_releaseByTile.Count >= _expectedTargetCount)
            {
                AllTargetsStarted.TrySetResult(true);
            }

            await release.Task.WaitAsync(cancellationToken);
            return await _inner.FetchAsync(tile, cancellationToken);
        }

        internal void ReleaseExcept(TileId held)
        {
            foreach (var pair in _releaseByTile)
            {
                if (pair.Key != held) Release(pair.Key);
            }
        }

        internal void Release(TileId tile)
        {
            if (_releaseByTile.TryGetValue(tile, out var release)
                && release.TrySetResult(true))
            {
                Interlocked.Increment(ref _releasedCount);
            }
        }

        internal void ObserveSessionDisposeForTesting()
        {
            var sequence = Interlocked.Increment(ref _sequence);
            Interlocked.CompareExchange(ref _sessionDisposeSequence, sequence, 0);
            _sessionDisposeObserved.TrySetResult(true);
        }

        internal void ObserveAcquisitionDisposeForTesting()
        {
            var sequence = Interlocked.Increment(ref _sequence);
            Interlocked.CompareExchange(ref _acquisitionDisposeSequence, sequence, 0);
        }

        internal void ReleaseAll()
        {
            var sequence = Interlocked.Increment(ref _sequence);
            Interlocked.CompareExchange(ref _releaseAllSequence, sequence, 0);
            foreach (var tile in _releaseByTile.Keys) Release(tile);
        }

        internal async Task<int> WaitForReleasedCountAsync(int expected)
        {
            await WaitUntilAsync(() => ReleasedCount >= expected);
            return ReleasedCount;
        }

        internal async Task WaitForIdleAsync(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (UnreleasedCount == 0) return;
                await Task.Delay(10);
            }

            throw new TimeoutException("Controlled parity source did not become idle.");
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
        internal bool WetlandOnRight { get; init; }
        public MvtTileSourceDescriptor Descriptor { get; } =
            new(id, new TilePyramidSpec(0, 4, wrapX: true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, MvtTile(
                WetlandOnRight && tile.X >= 4 ? "wetland" : "land", 512,
                MvtFeature(3,
                [
                    MoveTo(1), ZigZag(1), ZigZag(1),
                    LineTo(3), ZigZag(510), ZigZag(0), ZigZag(0), ZigZag(510), ZigZag(-510), ZigZag(0),
                    ClosePath(),
                ]),
                MvtFeature(1, [MoveTo(1), ZigZag(256), ZigZag(256)]))));
    }

    private sealed class LineGeometrySource(string id) : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new(id, new TilePyramidSpec(0, 4, wrapX: true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, MvtTile(
                "land", 512,
                MvtFeature(2,
                [
                    MoveTo(1), ZigZag(10), ZigZag(256),
                    LineTo(1), ZigZag(492), ZigZag(0),
                ]))));
    }

    private sealed class PointLineGeometrySource(string id) : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new(id, new TilePyramidSpec(0, 4, wrapX: true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, MvtTile(
                "land", 512,
                MvtFeature(2,
                [
                    MoveTo(1), ZigZag(10), ZigZag(256),
                    LineTo(1), ZigZag(492), ZigZag(0),
                ]),
                MvtFeature(1, [MoveTo(1), ZigZag(256), ZigZag(256)]))));
    }

    private sealed class ControlledPointLineGeometrySource(string id) : IMvtTileSource
    {
        private readonly PointLineGeometrySource _inner = new(id);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<
            TileId, TaskCompletionSource<bool>> _releaseByTile = new();
        private int _activeFetchCount;
        private int _cancelledFetchCount;
        private int _completedFetchCount;

        public MvtTileSourceDescriptor Descriptor => _inner.Descriptor;
        internal TaskCompletionSource<bool> AllTargetsStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ActiveFetchCount => Volatile.Read(ref _activeFetchCount);
        internal int CancelledFetchCount => Volatile.Read(ref _cancelledFetchCount);
        internal int CompletedFetchCount => Volatile.Read(ref _completedFetchCount);
        internal int UnfinishedReleaseCount =>
            _releaseByTile.Values.Count(static release => !release.Task.IsCompleted);

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _activeFetchCount);
            try
            {
                var release = _releaseByTile.GetOrAdd(
                    tile,
                    static _ => new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously));
                if (_releaseByTile.Count >= 4) AllTargetsStarted.TrySetResult(true);
                await release.Task.WaitAsync(cancellationToken);
                return await _inner.FetchAsync(tile, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _cancelledFetchCount);
                throw;
            }
            finally
            {
                Interlocked.Increment(ref _completedFetchCount);
                Interlocked.Decrement(ref _activeFetchCount);
            }
        }

        internal async Task WaitForIdleAsync(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (ActiveFetchCount != 0)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException("Controlled source did not become idle.");
                }

                await Task.WhenAny(
                    Task.Delay(TimeSpan.FromMilliseconds(1)),
                    Task.Delay(remaining));
            }
        }

        internal void ReleaseExcept(TileId held)
        {
            foreach (var pair in _releaseByTile)
            {
                if (pair.Key != held) pair.Value.TrySetResult(true);
            }
        }

        internal void Release(TileId tile)
        {
            if (_releaseByTile.TryGetValue(tile, out var release))
            {
                release.TrySetResult(true);
            }
        }

        internal void ReleaseAll()
        {
            foreach (var release in _releaseByTile.Values) release.TrySetResult(true);
        }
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

    private sealed class BlockingLineGeometrySource(string id) : IMvtTileSource
    {
        private readonly LineGeometrySource _inner = new(id);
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
        private readonly ConcurrentQueue<GlyphAssetBindingRequest> _requests = new();
        internal GlyphAssetBindingRequest[] Requests => _requests.ToArray();
        private int _callCount;
        internal int CallCount => Volatile.Read(ref _callCount);
        public async ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request, CancellationToken cancellationToken)
        {
            var source = new TaskCompletionSource<StyleAssetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.Enqueue(source);
            _requests.Enqueue(request);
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

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1, "marker")]
    [InlineData(1.5, "marker")]
    [InlineData(1, "missing")]
    [InlineData(1, null)]
    public async Task FillPattern_OnlyReadyLayersEnterRetainedGeometry(double dpi, string? name)
    {
        const string baseLayer = """{"id":"base","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}}""";
        var pattern = $$$"""{"id":"pattern","type":"fill","source":"a","source-layer":"land","paint":{"fill-pattern":"{{{name}}}"}}""";
        var onlyPattern = name == "marker" && dpi == 1;
        var layers = name is null ? baseLayer : onlyPattern ? pattern : baseLayer + "," + pattern;
        var json = $$$"""
            {"version":8,"sprite":"opaque-sprite","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[{{{layers}}}]}
            """;
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new DelayedPatternResolver();
        var viewport = new ViewportSnapshot(HeadlessRenderTests.Viewport().Camera, new ViewportMetrics(new SizeD(320, 240), dpi));
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a"))]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        using var first = await AcquireAsync(session, f => f.IsComplete == (name is null));
        var before = onlyPattern ? new SKColor(0, 0, 0, 0) : SKColors.Red;
        if (onlyPattern) Assert.Empty(first.Items);
        Assert.Equal(before, Pixel(first));
        Assert.All(first.Items, item => Assert.Equal(0, item.DocumentLayerIndex));
        if (name is null)
        {
            Assert.Empty(resolver.Requests);
            return;
        }
        resolver.Release.SetResult(true);
        using var final = await AcquireAsync(session, f => f.IsComplete);
        Assert.True(final.InvalidationSequence > first.InvalidationSequence);
        var expected = name == "marker" ? SKColors.White : SKColors.Red;
        Assert.Equal(expected, Pixel(final));
        Assert.Equal(before, Pixel(first));
        // A completed submission cannot be acquired twice. Pan slightly to
        // request a fresh frame backed by the same sprite atlas.
        var center = viewport.Camera.CenterWorld;
        var moved = new ViewportSnapshot(new CameraState(new WorldXY(center.X + 1, center.Y),
            viewport.Camera.Zoom, 0, Insets.Zero), viewport.Metrics);
        session.SetViewport(moved);
        using var again = await AcquireAsync(session, f => f.IsComplete && f.Viewport == moved);
        Assert.Equal(expected, Pixel(again));
        Assert.Equal(2, resolver.Requests.Count);
        Assert.All(resolver.Requests, ratio => Assert.Equal(dpi == 1 ? SpritePixelRatio.OneX : SpritePixelRatio.TwoX, ratio));

        static SKColor Pixel(MultiSourceMapFrame frame)
        {
            using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            surface.Canvas.Clear(SKColors.Transparent);
            frame.Render(surface);
            using var image = surface.OwnedSurface!.Snapshot();
            using var pixels = SKBitmap.FromImage(image);
            return pixels.GetPixel(image.Width / 2, image.Height / 2);
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("wetland", "", false)]
    [InlineData("land", """, "filter":["==","kind","wetland"]""", false)]
    [InlineData("land", """, "filter":[">=",["zoom"],3.25]""", false)]
    [InlineData("wetland", "", true)]
    public async Task FillPattern_OnlyRequestsForMatchingTiles(string layer, string filter, bool wetlandOnRight)
    {
        var json = $$$"""
            {"version":8,"sprite":"opaque-sprite","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[
              {"id":"base","type":"fill","source":"a","source-layer":"land","paint":{"fill-color":"#ff0000"}},
              {"id":"pattern","type":"fill","source":"a","source-layer":"{{{layer}}}"{{{filter}}},"paint":{"fill-pattern":"marker"}}]}
            """;
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        Assert.Equal(2, context.Style.Layers.Count);
        var resolver = new DelayedPatternResolver();
        var viewport = new ViewportSnapshot(new CameraState(new WorldXY(0, WebMercator.WorldExtentMeters / 8),
            3.5, 0, Insets.Zero), new ViewportMetrics(new SizeD(320, 240), 1));
        await using var session = new MultiSourceMapSession(viewport);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new MixedGeometrySource("a") { WetlandOnRight = wetlandOnRight })]);
        session.Start();
        await WaitForAllBranchOutcomesAsync(session);
        using var first = await AcquireAsync(session, f => f.Items.Count > 0);
        Assert.Equal(!wetlandOnRight, first.IsComplete);
        using var surface = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        first.Render(surface);
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = SKBitmap.FromImage(image);
        Assert.Equal(SKColors.Red, pixels.GetPixel(80, 120));
        if (!wetlandOnRight)
        {
            Assert.Empty(resolver.Requests);
            return;
        }
        resolver.Release.SetResult(true);
        using var final = await AcquireAsync(session, f => f.IsComplete);
        Assert.Contains(final.Items, item => item.DocumentLayerIndex == 1 && item.Placement.Tile.X == 4);
        Assert.Equal(2, resolver.Requests.Count);
    }

    private sealed class DelayedPatternResolver : IStyleAssetResolver
    {
        internal readonly ConcurrentQueue<SpritePixelRatio> Requests = new();
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
            => throw new InvalidOperationException();
        public async ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.PixelRatio);
            await Release.Task.WaitAsync(cancellationToken);
            return await new FoundGlyphAndSpriteResolver().ResolveAsync(request, cancellationToken);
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

    private static GeometryRasterKey GenerationTransitionKey(
        long generation,
        ViewportSnapshot viewport,
        double originX)
    {
        var tile = new TileId(1, 0, 0);
        var sourceKey = new CompositePreparedTileKey(
            new CompositeSourceIdentity(Guid.Parse("11111111-1111-1111-1111-111111111111"), "a"),
            new PreparedTileKey("a", tile, new TileContentRevision(1), 4, RenderBackendKind.Skia));
        var slice = new GeometryRasterSlice(
            sourceKey,
            0,
            new TilePlacement(tile, 0),
            originX,
            0);
        return new GeometryRasterKey(
            generation,
            1,
            new object(),
            new object(),
            viewport,
            new GeometryRasterDescriptor(
                2,
                2,
                originX,
                0,
                false,
                SKColorType.Rgba8888,
                SKAlphaType.Premul,
                GeometryRasterDescriptor.SupportedColorSpaceIdentity),
            [slice]);
    }

    private static SKImage CreateGenerationTransitionImage()
    {
        using var colorSpace = SKColorSpace.CreateSrgb();
        using var bitmap = new SKBitmap(new SKImageInfo(
            2,
            2,
            SKColorType.Rgba8888,
            SKAlphaType.Premul,
            colorSpace));
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.Transparent);
        return SKImage.FromBitmap(bitmap);
    }

    internal static byte[] GlyphPbf(params uint[] ids)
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
