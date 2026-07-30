using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.Core.Tests.Sources;

/// <summary>
/// Tile edge coordinates, especially exact anchors at world limits.
/// </summary>
public class TileEdgesTests
{
    // Use constants at world edges. Equivalent formulas can differ
    // by one ULP with different evaluation orders. Exact equality
    // detects the resulting drift if anchors are removed.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(30)]
    public void NorthEdgeOfTopRow_IsExactlyMaxLatitude(int z)
    {
        Assert.Equal(WebMercator.MaxLatitudeDegrees, TileEdges.LatitudeNorth(z, 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(30)]
    public void SouthEdgeOfBottomRow_IsExactlyNegativeMaxLatitude(int z)
    {
        var last = TileId.TileCount(z) - 1;

        Assert.Equal(-WebMercator.MaxLatitudeDegrees, TileEdges.LatitudeSouth(z, last));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(30)]
    public void WestEdgeOfFirstColumn_IsExactlyMinus180(int z)
    {
        Assert.Equal(-180.0, TileEdges.LongitudeWest(z, 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(30)]
    public void EastEdgeOfLastColumn_IsExactly180(int z)
    {
        var last = TileId.TileCount(z) - 1;

        Assert.Equal(180.0, TileEdges.LongitudeEast(z, last));
    }

    // Longitude is linear, so endpoints remain exactly ±180 even without branches.
    // Longitude anchors document intent rather than correct rounding.
    // Unlike latitude, removing this branch has no observable effect.
    // Record that equivalence here.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(30)]
    public void LongitudeFormula_IsAlreadyExactAtWorldEdges(int z)
    {
        var count = TileId.TileCount(z);

        // Raw formula without anchoring.
        Assert.Equal(-180.0, 0.0 / count * 360.0 - 180.0);
        Assert.Equal(180.0, (double)count / count * 360.0 - 180.0);
    }

    // Neighboring tiles must share exact edges to avoid gaps and overlaps.
    // Identical inputs and formulas guarantee identical interior edges.
    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(10)]
    public void AdjacentRows_ShareTheirLatitudeEdge(int z)
    {
        var count = TileId.TileCount(z);

        for (var y = 0; y < count - 1; y++)
        {
            Assert.Equal(TileEdges.LatitudeSouth(z, y), TileEdges.LatitudeNorth(z, y + 1));
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(10)]
    public void AdjacentColumns_ShareTheirLongitudeEdge(int z)
    {
        var count = TileId.TileCount(z);

        for (var x = 0; x < count - 1; x++)
        {
            Assert.Equal(TileEdges.LongitudeEast(z, x), TileEdges.LongitudeWest(z, x + 1));
        }
    }

    // At zoom 1 the equator is an interior edge computed exactly as zero.
    [Fact]
    public void EquatorAtZoomOne_IsExactlyZero()
    {
        Assert.Equal(0.0, TileEdges.LatitudeSouth(1, 0));
        Assert.Equal(0.0, TileEdges.LatitudeNorth(1, 1));
    }

    // The prime meridian is also exactly zero.
    [Fact]
    public void PrimeMeridianAtZoomOne_IsExactlyZero()
    {
        Assert.Equal(0.0, TileEdges.LongitudeEast(1, 0));
        Assert.Equal(0.0, TileEdges.LongitudeWest(1, 1));
    }

    // Check doubling near the int boundary at zoom 30, where Y reaches 2^30 - 1.
    [Fact]
    public void HighZoom_DoesNotOverflow()
    {
        const int z = 30;
        var last = TileId.TileCount(z) - 1;

        var north = TileEdges.LatitudeNorth(z, last);
        var south = TileEdges.LatitudeSouth(z, last);

        Assert.True(double.IsFinite(north));
        Assert.True(north < 0, $"The southernmost row should be south of the equator, but was {north}.");
        Assert.Equal(-WebMercator.MaxLatitudeDegrees, south);
    }

    // Latitude decreases monotonically as Y increases southward.
    [Fact]
    public void LatitudeDecreasesSouthward()
    {
        const int z = 4;
        var count = TileId.TileCount(z);

        for (var y = 0; y < count - 1; y++)
        {
            Assert.True(
                TileEdges.LatitudeNorth(z, y) > TileEdges.LatitudeNorth(z, y + 1),
                $"Latitude should decrease as Y increases, but failed at y={y}.");
        }
    }

    // Tile latitudes stay within ±MaxLatitudeDegrees,
    // so bounds of ±90 cover all tile latitudes.
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(8)]
    public void LatitudeNeverExceedsMercatorLimit(int z)
    {
        var count = TileId.TileCount(z);

        for (var y = 0; y < count; y++)
        {
            Assert.True(TileEdges.LatitudeNorth(z, y) <= WebMercator.MaxLatitudeDegrees);
            Assert.True(TileEdges.LatitudeSouth(z, y) >= -WebMercator.MaxLatitudeDegrees);
        }
    }

    [Fact]
    public void OutOfRangeColumn_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TileEdges.LongitudeWest(1, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => TileEdges.LongitudeWest(1, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => TileEdges.LongitudeEast(1, 2));
    }

    [Fact]
    public void OutOfRangeRow_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TileEdges.LatitudeNorth(1, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => TileEdges.LatitudeNorth(1, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => TileEdges.LatitudeSouth(1, 2));
    }
}
