using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

internal sealed class CoordinatorFakeSource : IMvtTileSource
{
    public MvtTileSourceDescriptor Descriptor { get; } = new(
        "s",
        new TileUriTemplate("https://example.com/{z}/{x}/{y}.pbf"),
        TileScheme.Xyz,
        new TilePyramidSpec(0, 14, wrapX: true));

    public Func<TileId, CancellationToken, ValueTask<MvtFetchResult>>? FetchHandler { get; set; }
    public int FetchCount;
    public List<TileId> FetchedTiles { get; } = [];

    public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref FetchCount);
        lock (FetchedTiles) FetchedTiles.Add(tile);
        return FetchHandler?.Invoke(tile, cancellationToken)
            ?? new ValueTask<MvtFetchResult>(MvtFetchResult.FromData(tile, [1]));
    }
}

internal sealed class CoordinatorFakePreparer : ITilePreparer<CoordinatorFakePreparedTile>
{
    public RenderBackendKind BackendKind => RenderBackendKind.Skia;
    public Func<string, TileId, DecodedVectorTile, CompiledStyle, TileContentRevision, CoordinatorFakePreparedTile>? PrepareHandler { get; set; }
    public int PrepareCount;
    public int ActivePrepare;
    public int MaxActivePrepare;
    public List<CoordinatorFakePreparedTile> Prepared { get; } = [];
    public List<long> Styles { get; } = [];
    public List<PreparedTileKey> Keys { get; } = [];

    public CoordinatorFakePreparedTile PrepareTile(
        string sourceId,
        TileId tile,
        DecodedVectorTile decoded,
        CompiledStyle style,
        TileContentRevision contentRevision)
    {
        var active = Interlocked.Increment(ref ActivePrepare);
        while (true)
        {
            var current = Volatile.Read(ref MaxActivePrepare);
            if (active <= current || Interlocked.CompareExchange(ref MaxActivePrepare, active, current) == current)
            {
                break;
            }
        }

        try
        {
            Interlocked.Increment(ref PrepareCount);
            lock (Styles) Styles.Add(style.Revision);
            var prepared = PrepareHandler?.Invoke(sourceId, tile, decoded, style, contentRevision)
                ?? new CoordinatorFakePreparedTile(new PreparedTileKey(
                    sourceId, tile, contentRevision, style.Revision, BackendKind));
            lock (Prepared)
            {
                Prepared.Add(prepared);
                Keys.Add(prepared.Key);
            }

            return prepared;
        }
        finally
        {
            Interlocked.Decrement(ref ActivePrepare);
        }
    }
}

internal sealed class CoordinatorFakePreparedTile(PreparedTileKey key) : IPreparedTile
{
    public PreparedTileKey Key { get; } = key;
    public IReadOnlyList<IPreparedDrawable> Drawables { get; } = [];
    public int DisposeCount;
    public Action? DisposeAction { get; set; }

    public void Dispose()
    {
        Interlocked.Increment(ref DisposeCount);
        DisposeAction?.Invoke();
    }
}

internal static class CoordinatorTestSupport
{
    internal static CompiledStyle Style() => StyleCompiler.Compile(
        """{"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[]}""");

    internal static TileLoadCoordinatorOptions Options(
        int fetch = 2,
        int cpu = 1,
        int workers = 4,
        DecodeTileDelegate? decoder = null)
    {
        var options = new TileLoadCoordinatorOptions(fetch, cpu, workers);
        if (decoder is not null)
        {
            options.Decoder = decoder;
        }

        return options;
    }

    internal static TileLoadCoordinatorOptions DecoderOptions(
        int fetch = 2,
        int cpu = 1,
        int workers = 4) =>
        new TileLoadCoordinatorOptions(fetch, cpu, workers)
        {
            Decoder = static _ => new DecodedVectorTile([]),
        };

    internal static async Task AwaitReadyAsync(
        TileSnapshotHandle<CoordinatorFakePreparedTile> handle,
        TileId tile) =>
        Assert.Equal(
            TileLoadOutcomeKind.Ready,
            (await handle.WaitForOutcomeAsync(tile)).Kind);
}
