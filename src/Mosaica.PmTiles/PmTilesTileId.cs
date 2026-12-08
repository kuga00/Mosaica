using Mosaica.Core;

namespace Mosaica.PmTiles;

/// <summary>Converts canonical XYZ tiles to and from PMTiles Hilbert tile ids.</summary>
internal static class PmTilesTileId
{
    /// <summary>The highest zoom representable by the PMTiles tile-id space.</summary>
    public const int MaxZoom = 26;

    /// <summary>Converts a canonical XYZ tile to its PMTiles tile id.</summary>
    public static long ToTileId(TileId tile)
    {
        if (tile.Z > MaxZoom)
        {
            throw new ArgumentOutOfRangeException(
                nameof(tile), tile.Z, $"PMTiles tile ids support zooms through {MaxZoom}.");
        }

        var side = 1L << tile.Z;
        var hilbert = HilbertIndex(side, tile.X, tile.Y);
        return checked(LevelStart(tile.Z) + hilbert);
    }

    /// <summary>Converts a PMTiles tile id to a canonical XYZ tile.</summary>
    public static TileId FromTileId(long tileId)
    {
        if (tileId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tileId), tileId, "Tile id must be non-negative.");
        }

        for (var zoom = 0; zoom <= MaxZoom; zoom++)
        {
            var start = LevelStart(zoom);
            var next = checked(start + (1L << (2 * zoom)));
            if (tileId < next)
            {
                var local = tileId - start;
                var side = 1L << zoom;
                var (x, y) = HilbertCoordinates(side, local);
                return new TileId(zoom, checked((int)x), checked((int)y));
            }
        }

        throw new ArgumentOutOfRangeException(nameof(tileId), tileId, "Tile id exceeds the PMTiles range.");
    }

    private static long LevelStart(int zoom)
    {
        // 0 + 1 + 4 + ... + 4^(zoom-1) = (4^zoom - 1) / 3.
        return zoom == 0 ? 0 : ((1L << (2 * zoom)) - 1) / 3;
    }

    private static long HilbertIndex(long side, long x, long y)
    {
        var d = 0L;
        for (var step = side / 2; step > 0; step /= 2)
        {
            var rx = (x & step) != 0 ? 1 : 0;
            var ry = (y & step) != 0 ? 1 : 0;
            d += step * step * ((3 * rx) ^ ry);
            (x, y) = Rotate(step, x, y, rx, ry);
        }

        return d;
    }

    private static (long X, long Y) HilbertCoordinates(long side, long distance)
    {
        var x = 0L;
        var y = 0L;
        for (var step = 1L; step < side; step *= 2)
        {
            var rx = (distance / 2) & 1;
            var ry = (distance ^ rx) & 1;
            (x, y) = Rotate(step, x, y, (int)rx, (int)ry);
            x += step * rx;
            y += step * ry;
            distance /= 4;
        }

        return (x, y);
    }

    private static (long X, long Y) Rotate(long side, long x, long y, int rx, int ry)
    {
        if (ry == 0)
        {
            if (rx != 0)
            {
                x = side - 1 - x;
                y = side - 1 - y;
            }

            (x, y) = (y, x);
        }

        return (x, y);
    }
}
