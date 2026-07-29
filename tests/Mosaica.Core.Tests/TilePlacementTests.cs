using Mosaica.Core;

namespace Mosaica.Core.Tests;

public class TilePlacementTests
{
    [Fact]
    public void Equality_IncludesWrap()
    {
        var tile = new TileId(2, 3, 1);

        // Different placements are distinct.
        Assert.NotEqual(new TilePlacement(tile, -1), new TilePlacement(tile, 0));
        Assert.NotEqual(new TilePlacement(tile, 0), new TilePlacement(tile, 1));
        Assert.Equal(new TilePlacement(tile, -1), new TilePlacement(tile, -1));
    }

    [Fact]
    public void UnderlyingTileId_EqualityExcludesWrap()
    {
        var west = new TilePlacement(new TileId(2, 3, 1), -1);
        var east = new TilePlacement(new TileId(2, 3, 1), +1);

        // Different placements need the same data.
        // Using Tile as the cache key lets one fetch serve both placements.
        Assert.NotEqual(west, east);
        Assert.Equal(west.Tile, east.Tile);

        var cache = new Dictionary<TileId, string> { [west.Tile] = "data" };
        Assert.True(cache.ContainsKey(east.Tile));
        Assert.Single(cache);
    }

    [Theory]
    [InlineData(2, 3, 0, 3)]
    [InlineData(2, 3, -1, -1)]   // 3 - 4
    [InlineData(2, 0, 1, 4)]     // 0 + 4
    [InlineData(2, 3, 2, 11)]    // 3 + 8
    [InlineData(0, 0, -3, -3)]   // At z=0 there is one tile, so the value equals Wrap.
    public void UnwrappedX_ExpandsWrap(int z, int x, int wrap, long expected)
    {
        var placement = new TilePlacement(new TileId(z, x, 0), wrap);

        Assert.Equal(expected, placement.UnwrappedX);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(-3)]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    public void UnwrappedX_AtMaxZoom_DoesNotOverflowInt(int wrap)
    {
        // At z=30 a wrap spans 2^30 tiles. Even extreme int wrap counts fit in long after scaling.
        var placement = new TilePlacement(new TileId(30, 5, 0), wrap);

        var expected = 5L + (long)wrap * 1073741824L;
        Assert.Equal(expected, placement.UnwrappedX);

        // Verify that the result would overflow int arithmetic.
        // With wrap=-2, 5-2^31 is just above int.MinValue,
        // so use -3 for the negative case.
        Assert.True(expected > int.MaxValue || expected < int.MinValue);
    }

    [Fact]
    public void Parent_PreservesWrap()
    {
        var placement = new TilePlacement(new TileId(3, 7, 5), -2);

        var parent = placement.Parent;

        Assert.NotNull(parent);
        Assert.Equal(new TileId(2, 3, 2), parent!.Value.Tile);
        Assert.Equal(-2, parent.Value.Wrap);
    }

    [Fact]
    public void Parent_AtRoot_IsNull()
    {
        Assert.Null(new TilePlacement(new TileId(0, 0, 0), 3).Parent);
    }

    [Fact]
    public void ToString_OmitsWrapWhenZero()
    {
        Assert.Equal("2/3/1", new TilePlacement(new TileId(2, 3, 1), 0).ToString());
        Assert.Equal("2/3/1@-1", new TilePlacement(new TileId(2, 3, 1), -1).ToString());
        Assert.Equal("2/3/1@+1", new TilePlacement(new TileId(2, 3, 1), 1).ToString());
    }
}
