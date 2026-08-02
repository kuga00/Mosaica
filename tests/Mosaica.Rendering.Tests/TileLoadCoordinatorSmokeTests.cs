using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed class TileLoadCoordinatorSmokeTests
{
    [Fact]
    public async Task SubmitFetchDecodePreparePublishesStatusAndLease()
    {
        var source = new FakeSource();
        var preparer = new FakePreparer();
        var options = new TileLoadCoordinatorOptions(1, 1, 2)
        {
            Decoder = static _ => new DecodedVectorTile([]),
        };
        await using var coordinator = new TileLoadCoordinator<FakePreparedTile>(
            preparer,
            source,
            options);

        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(new TilePlacement(tile, 0), 0)],
            TestStyle());

        var outcome = await handle.WaitForOutcomeAsync(tile);

        Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind);
        Assert.Equal(1, source.FetchCount);
        Assert.Equal(1, preparer.PrepareCount);

        var acquired = handle.TryAcquire(tile);
        Assert.True(acquired.IsReady);
        Assert.NotNull(acquired.Lease);
        Assert.Equal(tile, acquired.Lease!.Key.Tile);
        acquired.Lease.Dispose();
    }

    [Fact]
    public async Task WrappedPlacementsLoadCanonicalTileOnce()
    {
        var source = new FakeSource();
        var preparer = new FakePreparer();
        var options = new TileLoadCoordinatorOptions(2, 1, 3)
        {
            Decoder = static _ => new DecodedVectorTile([]),
        };
        await using var coordinator = new TileLoadCoordinator<FakePreparedTile>(
            source,
            preparer,
            options);

        var tile = new TileId(2, 1, 1);
        var handle = coordinator.SubmitSnapshot(
            [
                new TileSnapshotItem(new TilePlacement(tile, -1), 5),
                new TileSnapshotItem(new TilePlacement(tile, 0), 2),
                new TileSnapshotItem(new TilePlacement(tile, 1), 9),
            ],
            TestStyle());

        var outcome = await handle.WaitForOutcomeAsync(tile);

        Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind);
        Assert.Equal(1, source.FetchCount);
        Assert.Equal(1, preparer.PrepareCount);
    }

    private static CompiledStyle TestStyle() => StyleCompiler.Compile(
        """{"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[]}""");

    private sealed class FakeSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new(
            "s",
            new TileUriTemplate("https://example.com/{z}/{x}/{y}.pbf"),
            TileScheme.Xyz,
            new TilePyramidSpec(0, 14, wrapX: true));

        public int FetchCount;

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref FetchCount);
            return new ValueTask<MvtFetchResult>(MvtFetchResult.FromData(tile, [1]));
        }
    }

    private sealed class FakePreparer : ITilePreparer<FakePreparedTile>
    {
        public RenderBackendKind BackendKind => RenderBackendKind.Skia;
        public int PrepareCount;

        public FakePreparedTile PrepareTile(
            string sourceId,
            TileId tile,
            DecodedVectorTile decoded,
            CompiledStyle style,
            TileContentRevision contentRevision)
        {
            Interlocked.Increment(ref PrepareCount);
            return new FakePreparedTile(new PreparedTileKey(
                sourceId,
                tile,
                contentRevision,
                style.Revision,
                BackendKind));
        }
    }

    private sealed class FakePreparedTile(PreparedTileKey key) : IPreparedTile
    {
        public PreparedTileKey Key { get; } = key;
        public IReadOnlyList<IPreparedDrawable> Drawables { get; } = [];
        public int DisposeCount;

        public void Dispose() => Interlocked.Increment(ref DisposeCount);
    }
}
