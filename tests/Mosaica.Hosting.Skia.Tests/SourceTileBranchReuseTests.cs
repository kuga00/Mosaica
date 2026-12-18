using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class SourceTileBranchReuseTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task ChangedCoverageReusesOverlapAndOnlyPreparesArrivingTile()
    {
        const string json = """
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
             {"id":"red","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
             {"id":"blue","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var a = new TileId(14, 8192, 8192);
        var b = new TileId(14, 8193, 8192);
        var c = new TileId(14, 8194, 8192);
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        ViewportSnapshot At(int left) => new(
            new CameraState(new WorldXY((left + 384.0) / 512 * span, -256.0 / 512 * span), 14, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(768, 256), 1));
        var source = new Source();
        var decodeCount = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var runtime = new SymbolPreparationRuntime(context, new NoAssets(),
            GlyphBitmapLayout.Create(0, 0), static () => { });
        var preparer = new SkiaSymbolTilePreparer(new SkiaTileRenderer(), runtime);
        await using var branch = new SourceTileBranch(new MultiSourceBranchSnapshot(
            new CompositeSourceIdentity(Guid.Parse("1e13788a-bbbc-4c24-8e13-e6359636500d"), "s"),
            source, source, source.Descriptor), preparer, new TileLoadCoordinatorOptions(1, 1, 4)
        {
            Decoder = _ =>
            {
                Interlocked.Increment(ref decodeCount);
                return MvtDecoder.Decode(Convert.FromHexString(
                    "1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802"));
            }
        });
        // Outside a draw pin these are identity tokens only, never accessed as payloads.
        var prepared = new Dictionary<TileId, object>();
        var symbols = new Dictionary<TileId, object>();
        TileSnapshotHandle<SkiaPreparedTile>? previous = null;
        foreach (var step in new[] { (Left: 128, Tiles: new[] { a, b }, Count: 2),
                     (Left: 640, Tiles: new[] { b, c }, Count: 3) })
        {
            branch.Submit(At(step.Left), context.Style);
            var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(branch.Handle);
            Assert.NotSame(previous, handle);
            previous = handle;
            var placements = step.Tiles.Select(tile => new TilePlacement(tile, 0)).ToArray();
            Assert.Equal(placements, branch.Targets);
            if (step.Left == 640)
            {
                var overlap = handle.TryAcquire(b); // Immediate resident inheritance, not a wait.
                try
                {
                    Assert.Equal(TileLoadOutcomeKind.Ready, overlap.Outcome.Kind);
                    Assert.NotNull(overlap.Lease);
                }
                finally { overlap.Lease?.Dispose(); }
            }
            foreach (var tile in step.Tiles)
                Assert.Equal(TileLoadOutcomeKind.Ready,
                    (await handle.WaitForOutcomeAsync(tile, timeout.Token)).Kind);
            var capture = branch.Capture();
            try
            {
                Assert.True(capture.IsComplete);
                Assert.True(capture.HasDrawable);
                Assert.Equal(2, capture.Items.Count);
                Assert.Equal(2, capture.Leases.Count);
                Assert.Equal(placements, capture.Items.Select(item => item.Placement));
                Assert.Equal(placements, capture.Outcomes.Select(item => item.Placement));
                Assert.All(capture.Outcomes, item => Assert.Equal(TileLoadOutcomeKind.Ready, item.Outcome));
                foreach (var item in capture.Items)
                {
                    using var pin = item.Lease.AcquireDrawPin();
                    var payload = pin.Raw.PreparedSymbols;
                    Assert.NotNull(payload);
                    if (item.Placement.Tile == c)
                        foreach (var original in new[] { a, b })
                        {
                            Assert.NotSame(prepared[original], pin.Raw);
                            Assert.NotSame(symbols[original], payload);
                        }
                    prepared.TryAdd(item.Placement.Tile, pin.Raw);
                    symbols.TryAdd(item.Placement.Tile, payload);
                    Assert.Same(prepared[item.Placement.Tile], pin.Raw);
                    Assert.Same(symbols[item.Placement.Tile], payload);
                }
                var work = branch.Coordinator.CaptureWorkDiagnostics(handle);
                Assert.NotNull(work);
                Assert.Equal(step.Count, work.FetchStartCount);
                Assert.Equal(step.Count, work.DecodeStartCount);
                Assert.Equal(step.Count, work.PrepareStartCount);
                Assert.Equal(step.Count, source.FetchCount);
                Assert.Equal(step.Count, Volatile.Read(ref decodeCount));
            }
            finally { foreach (var lease in capture.Leases) lease.Dispose(); }
            Assert.All(capture.Leases, lease => Assert.True(lease.IsDisposed));
        }
        Assert.Equal(3, source.Fetches.Count);
        Assert.All(new[] { a, b, c }, tile => Assert.Equal(1, source.Fetches[tile]));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task SameBranchPanRetainsReadyPreparedAfterCaptureLeasesAreReleased()
    {
        const string json = """
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
             {"id":"red","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
             {"id":"blue","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var a = new TileId(14, 8192, 8192);
        var b = new TileId(14, 8193, 8192);
        var expected = new[] { new TilePlacement(a, 0), new TilePlacement(b, 0) };
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        ViewportSnapshot At(int left) => new(
            new CameraState(new WorldXY((left + 384.0) / 512 * span, -256.0 / 512 * span), 14, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(768, 256), 1));
        var source = new Source();
        var decodeCount = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var runtime = new SymbolPreparationRuntime(context, new NoAssets(),
            GlyphBitmapLayout.Create(0, 0), static () => { });
        var preparer = new SkiaSymbolTilePreparer(new SkiaTileRenderer(), runtime);
        var binding = new MultiSourceBranchSnapshot(new CompositeSourceIdentity(
            Guid.Parse("3de86626-97bd-49b6-ad42-ed2f5b4dc216"), "s"), source, source, source.Descriptor);
        // Reverse await-using disposal shuts the branch down before its borrowed runtime.
        await using var branch = new SourceTileBranch(binding, preparer, new TileLoadCoordinatorOptions(1, 1, 4)
        {
            Decoder = _ =>
            {
                Interlocked.Increment(ref decodeCount);
                return MvtDecoder.Decode(Convert.FromHexString(
                    "1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802"));
            }
        });
        var handles = new List<TileSnapshotHandle<SkiaPreparedTile>>();
        // These references are comparison tokens only; never read or render them outside a pin.
        var prepared = new Dictionary<TileId, object>();
        var symbols = new Dictionary<TileId, object>();
        foreach (var left in new[] { 128, 192, 128 })
        {
            branch.Submit(At(left), context.Style);
            var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(branch.Handle);
            Assert.All(handles, previous => Assert.NotSame(previous, handle));
            handles.Add(handle);
            Assert.Equal(expected, branch.Targets);
            foreach (var tile in new[] { a, b })
                Assert.Equal(TileLoadOutcomeKind.Ready,
                    (await handle.WaitForOutcomeAsync(tile, timeout.Token)).Kind);

            var capture = branch.Capture();
            try
            {
                Assert.True(capture.IsComplete);
                Assert.True(capture.HasDrawable);
                Assert.Equal(2, capture.Items.Count);
                Assert.Equal(2, capture.Leases.Count);
                Assert.Equal(expected, capture.Items.Select(item => item.Placement));
                Assert.Equal(expected, capture.Outcomes.Select(outcome => outcome.Placement));
                Assert.All(capture.Outcomes, outcome => Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Outcome));
                foreach (var item in capture.Items)
                {
                    using var pin = item.Lease.AcquireDrawPin();
                    var payload = pin.Raw.PreparedSymbols;
                    Assert.NotNull(payload); // Same(null, null) would not demonstrate payload reuse.
                    prepared.TryAdd(item.Placement.Tile, pin.Raw);
                    symbols.TryAdd(item.Placement.Tile, payload);
                    Assert.Same(prepared[item.Placement.Tile], pin.Raw);
                    Assert.Same(symbols[item.Placement.Tile], payload);
                }
                var work = branch.Coordinator.CaptureWorkDiagnostics(handle);
                Assert.NotNull(work);
                Assert.Equal(2, work.FetchStartCount);
                Assert.Equal(2, work.DecodeStartCount);
                Assert.Equal(2, work.PrepareStartCount);
                Assert.Equal(2, source.FetchCount);
                Assert.Equal(2, Volatile.Read(ref decodeCount));
            }
            finally
            {
                foreach (var lease in capture.Leases) lease.Dispose();
            }
            Assert.All(capture.Leases, lease => Assert.True(lease.IsDisposed));
            // No capture lease or draw pin survives into the next Submit.
        }
        Assert.Equal(3, handles.Count);
    }

    private sealed class Source : IMvtTileSource
    {
        private int _fetchCount;
        public System.Collections.Concurrent.ConcurrentDictionary<TileId, int> Fetches { get; } = new();
        public int FetchCount => Volatile.Read(ref _fetchCount);
        public MvtTileSourceDescriptor Descriptor { get; } = new("s", new TilePyramidSpec(14, 14, false));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _fetchCount);
            Fetches.AddOrUpdate(tile, 1, static (_, count) => count + 1);
            return new(MvtFetchResult.FromData(tile, [1]));
        }
    }

    private sealed class NoAssets : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
