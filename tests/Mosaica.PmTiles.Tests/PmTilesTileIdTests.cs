using Mosaica.Core;

namespace Mosaica.PmTiles.Tests;

public sealed class PmTilesTileIdTests
{
    [Theory]
    [InlineData(0, 0, 0, 0L)]
    [InlineData(1, 0, 0, 1L)]
    [InlineData(1, 0, 1, 2L)]
    [InlineData(1, 1, 1, 3L)]
    [InlineData(1, 1, 0, 4L)]
    [InlineData(2, 0, 0, 5L)]
    public void OfficialVectorsMatch(int z, int x, int y, long expected)
    {
        Assert.Equal(expected, PmTilesTileId.ToTileId(new TileId(z, x, y)));
    }

    [Fact]
    public void Z26UsesLongArithmetic()
    {
        var corner = new TileId(26, (1 << 26) - 1, (1 << 26) - 1);

        var id = PmTilesTileId.ToTileId(corner);

        Assert.Equal(corner, PmTilesTileId.FromTileId(id));
        Assert.True(id > int.MaxValue);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(1, 0, 0)]
    [InlineData(1, 1, 0)]
    [InlineData(1, 0, 1)]
    [InlineData(2, 0, 0)]
    [InlineData(2, 3, 0)]
    [InlineData(2, 0, 3)]
    [InlineData(2, 3, 3)]
    [InlineData(26, 0, 0)]
    [InlineData(26, (1 << 26) - 1, 0)]
    [InlineData(26, 0, (1 << 26) - 1)]
    [InlineData(26, (1 << 26) - 1, (1 << 26) - 1)]
    public void EncodeDecodeRoundTrips(int z, int x, int y)
    {
        var tile = new TileId(z, x, y);

        Assert.Equal(tile, PmTilesTileId.FromTileId(PmTilesTileId.ToTileId(tile)));
    }

    [Fact]
    public void Zoom27IsRejected()
    {
        var tile = new TileId(27, 0, 0);

        Assert.Throws<ArgumentOutOfRangeException>(() => PmTilesTileId.ToTileId(tile));
    }

    [Theory]
    [InlineData(-1L)]
    public void NegativeTileIdIsRejected(long tileId)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PmTilesTileId.FromTileId(tileId));
    }

    [Fact]
    public void BeyondMaximumTileIdIsRejected()
    {
        var last = ((1L << 54) - 1) / 3 - 1;

        Assert.Throws<ArgumentOutOfRangeException>(() => PmTilesTileId.FromTileId(last + 1));
    }
}
