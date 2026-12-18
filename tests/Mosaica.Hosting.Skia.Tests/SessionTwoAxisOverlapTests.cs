using System.Collections.Concurrent;
using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class SessionTwoAxisOverlapTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoAxisPanAddsOnlyMissingTilesAndReusesSharedImages(bool diagonal)
    {
        const string json = """
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
             {"id":"red","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
             {"id":"blue","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var source = new Source();
        var decodes = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var session = new MultiSourceMapSession(At(128, 128),
            coordinatorOptions: new TileLoadCoordinatorOptions(1, 1, 4)
            {
                Decoder = _ => { Interlocked.Increment(ref decodes); return Geometry(); }
            });
        session.SetContent(context.Style, new StyleRuntimeBinding(context, source),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "s"), source)]);
        session.Start();
        MultiSourceMapFrame? initial = null, final = null;
        try
        {
            var branch = Assert.Single(session.BranchesForTesting);
            await Ready(branch, timeout.Token);
            initial = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            Assert.True(initial.IsComplete);
            var initialTiles = new[] { Tile(8192, 8192), Tile(8193, 8192), Tile(8192, 8193), Tile(8193, 8193) };
            CheckTargets(branch.CurrentSubmission, initialTiles);
            var old = branch.CurrentSubmission;
            var coordinator = branch.Coordinator;
            var runtime = session.RuntimeForTesting;
            var preparer = session.PreparerForTesting;
            var pass = session.LabelPassForTesting;
            var generation = session.Generation;
            var revision = session.SubmissionRevision;
            var left = diagonal ? 640 : 128;
            var finalTiles = diagonal
                ? new[] { Tile(8193, 8193), Tile(8194, 8193), Tile(8193, 8194), Tile(8194, 8194) }
                : new[] { Tile(8192, 8193), Tile(8193, 8193), Tile(8192, 8194), Tile(8193, 8194) };
            session.SetViewport(At(left, 640));
            Assert.Same(branch, Assert.Single(session.BranchesForTesting));
            Assert.Same(coordinator, branch.Coordinator);
            Assert.Same(runtime, session.RuntimeForTesting);
            Assert.Same(preparer, session.PreparerForTesting);
            Assert.Same(pass, session.LabelPassForTesting);
            Assert.NotSame(old, branch.CurrentSubmission);
            Assert.NotSame(old.Handle, branch.CurrentSubmission.Handle);
            CheckTargets(branch.CurrentSubmission, finalTiles);
            Assert.Equal(generation + 1, session.Generation);
            Assert.Equal(revision + 1, session.SubmissionRevision);
            await Ready(branch, timeout.Token);
            await session.BranchMonitoringCompletionForTesting.WaitAsync(timeout.Token);
            final = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            Assert.True(final.IsComplete);
            Assert.Equal(At(left, 640), final.Viewport);
            var shared = diagonal ? new[] { Tile(8193, 8193) } : new[] { Tile(8192, 8193), Tile(8193, 8193) };
            foreach (var tile in shared)
            {
                using var a = initial.Items.First(item => item.Placement.Tile == tile).Lease.AcquireDrawPin();
                using var b = final.Items.First(item => item.Placement.Tile == tile).Lease.AcquireDrawPin();
                Assert.Same(a.Raw, b.Raw);
            }
            var allTiles = initialTiles.Union(finalTiles).ToArray();
            var expectedWork = diagonal ? 7 : 6;
            Assert.Equal(expectedWork, allTiles.Length);
            Assert.Equal(expectedWork, source.Fetches.Count);
            Assert.All(allTiles, tile => Assert.Equal(1, source.Fetches[tile]));
            Assert.Equal(expectedWork, Volatile.Read(ref decodes));
            var work = branch.Coordinator.CaptureWorkDiagnostics(branch.CurrentSubmission.Handle!);
            Assert.NotNull(work);
            Assert.Equal(expectedWork, work.FetchStartCount);
            Assert.Equal(expectedWork, work.DecodeStartCount);
            Assert.Equal(expectedWork, work.PrepareStartCount);
            // No awaits below: the short-lived image owner remains on its creation thread.
            CheckImages(initial, final, initialTiles, finalTiles, shared, context, left, expectedWork * 2);
        }
        finally { final?.Dispose(); initial?.Dispose(); }
    }

    private static void CheckImages(MultiSourceMapFrame initial, MultiSourceMapFrame final,
        TileId[] initialTiles, TileId[] finalTiles, TileId[] shared, StyleDocumentContext context,
        int left, int finalImageCount)
    {
        var renderer = new SkiaTileRenderer();
        var info = new SKImageInfo(768, 768, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var owner = new SkiaTileLayerImages(renderer, info.ColorType);
        var oldImages = new Dictionary<(TileId, int), SKImage>();
        foreach (var (frame, tiles, x, y, count) in new[]
            { (initial, initialTiles, 128, 128, 8), (final, finalTiles, left, 640, finalImageCount) })
        {
            using var actual = SKSurface.Create(info);
            actual.Canvas.Clear(SKColors.White);
            using (var surface = SkiaRenderSurface.Borrow(actual.Canvas, new SizeD(768, 768), new PhysicalPoint(0, 0)))
                frame.RenderWithRetainedTilesForTesting(surface, owner);
            Assert.Equal(count, owner.GeneratedImageCount);
            foreach (var tile in shared)
                foreach (var layer in new[] { 0, 1 })
                {
                    var item = frame.Items.Single(item => item.Placement.Tile == tile && item.DocumentLayerIndex == layer);
                    var image = owner.GetOrCreate(item.Lease, item.Placement, layer);
                    if (ReferenceEquals(frame, initial)) oldImages.Add((tile, layer), image);
                    else Assert.Same(oldImages[(tile, layer)], image);
                }
            // Expected tiles and viewport come from explicit test inputs, never the frame's items/selection.
            using var expected = SKSurface.Create(info);
            expected.Canvas.Clear(SKColors.White);
            var prepared = tiles.Select(tile => renderer.PrepareTile("s", tile, Geometry(), context.Style, default)).ToArray();
            try
            {
                using (var surface = SkiaRenderSurface.Borrow(expected.Canvas, new SizeD(768, 768), new PhysicalPoint(0, 0)))
                using (var render = renderer.BeginFrame(surface, At(x, y)))
                    foreach (var layer in new[] { 0, 1 })
                        for (var index = 0; index < tiles.Length; index++)
                            renderer.DrawTileLayerSlice(render, prepared[index], new(tiles[index], 0), layer);
                using var ai = actual.Snapshot(); using var ei = expected.Snapshot();
                using var ap = SKBitmap.FromImage(ai); using var ep = SKBitmap.FromImage(ei);
                Assert.Equal(ep.Pixels, ap.Pixels);
                // First visible tile: tile origin + local(264,168) - viewport(left,top).
                // Both initial and final origins are 128px into their first tile, hence screen(136,40).
                Assert.Equal(new SKColor(127, 63, 191, 255), ap.GetPixel(136, 40));
                Assert.Equal(SKColors.White, ap.GetPixel(136, 0));
            }
            finally { foreach (var item in prepared) item.Dispose(); }
        }
    }

    private static void CheckTargets(SourceTileBranch.SubmissionSnapshot snapshot, TileId[] expected)
        => Assert.Equal(expected.OrderBy(t => t.Y).ThenBy(t => t.X),
            snapshot.Targets.Select(t => t.Tile).OrderBy(t => t.Y).ThenBy(t => t.X));

    private static async Task Ready(SourceTileBranch branch, CancellationToken token)
    {
        var snapshot = branch.CurrentSubmission;
        foreach (var placement in snapshot.Targets)
            Assert.Equal(TileLoadOutcomeKind.Ready,
                (await snapshot.Handle!.WaitForOutcomeAsync(placement.Tile, token)).Kind);
    }

    private static TileId Tile(int x, int y) => new(14, x, y);
    private static ViewportSnapshot At(int left, int top)
    {
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        return new(new CameraState(new WorldXY((left + 384.0) / 512 * span, -(top + 384.0) / 512 * span), 14, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(768, 768), 1));
    }
    private static DecodedVectorTile Geometry() => MvtDecoder.Decode(Convert.FromHexString(
        "1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802"));

    private sealed class Source : IMvtTileSource, IStyleAssetResolver
    {
        internal ConcurrentDictionary<TileId, int> Fetches { get; } = new();
        public MvtTileSourceDescriptor Descriptor { get; } = new("s", new TilePyramidSpec(14, 14, false));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Fetches.AddOrUpdate(tile, 1, static (_, count) => count + 1);
            return ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, [1]));
        }
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
