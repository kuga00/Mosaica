using Mosaica.Core;

namespace Mosaica.Core.Tests;

public class TileGeometryContextTests
{
    private static TilePlacement Placement => new(new TileId(4, 7, 6), 0);

    [Fact]
    public void Constructor_ZeroExtent_Throws()
    {
        // A tile cannot have zero subdivisions.
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new TileGeometryContext(Placement, extent: 0));
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2048u)]
    [InlineData(4096u)]
    [InlineData(8192u)]
    [InlineData(uint.MaxValue)]
    public void Constructor_PositiveExtent_Succeeds(uint extent)
    {
        // MVT sets no upper limit on extent.
        var context = new TileGeometryContext(Placement, extent);

        Assert.Equal(extent, context.Extent);
    }

    [Fact]
    public void Tile_ExposesCanonicalId()
    {
        var placement = new TilePlacement(new TileId(4, 7, 6), -2);
        var context = new TileGeometryContext(placement, 4096);

        // Extract the canonical TileId for cache sharing.
        Assert.Equal(new TileId(4, 7, 6), context.Tile);
        Assert.Equal(-2, context.Placement.Wrap);
    }

    [Fact]
    public void Equality_IncludesPlacementAndExtent()
    {
        var a = new TileGeometryContext(Placement, 4096);
        var b = new TileGeometryContext(Placement, 4096);
        var differentExtent = new TileGeometryContext(Placement, 2048);
        var differentWrap = new TileGeometryContext(new TilePlacement(new TileId(4, 7, 6), 1), 4096);

        Assert.Equal(a, b);
        Assert.NotEqual(a, differentExtent);
        Assert.NotEqual(a, differentWrap);
    }
}
