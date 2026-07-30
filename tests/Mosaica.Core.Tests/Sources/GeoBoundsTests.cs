using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.Core.Tests.Sources;

/// <summary>
/// Source bounds invariants and tile intersection tests.
/// </summary>
public class GeoBoundsTests
{
    private const double MaxLat = WebMercator.MaxLatitudeDegrees;

    [Theory]
    [InlineData(double.NaN, 0, 10, 10)]
    [InlineData(0, double.NaN, 10, 10)]
    [InlineData(0, 0, double.NaN, 10)]
    [InlineData(0, 0, 10, double.NaN)]
    [InlineData(double.PositiveInfinity, 0, 10, 10)]
    [InlineData(0, double.NegativeInfinity, 10, 10)]
    public void NonFiniteValues_Throw(double west, double south, double east, double north)
    {
        Assert.Throws<ArgumentException>(() => new GeoBounds(west, south, east, north));
    }

    [Fact]
    public void SouthAboveNorth_Throws()
    {
        // Latitude cannot wrap, so reversed bounds are invalid.
        Assert.Throws<ArgumentOutOfRangeException>(() => new GeoBounds(-10, 20, 10, -20));
    }

    [Theory]
    [InlineData(-181.0, 0, 10, 10)]
    [InlineData(181.0, 0, 10, 10)]
    [InlineData(0, 0, -181.0, 10)]
    [InlineData(0, 0, 181.0, 10)]
    public void LongitudeOutsideRange_Throws(double west, double south, double east, double north)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new GeoBounds(west, south, east, north));
    }

    [Theory]
    [InlineData(0, -91.0, 10, 10)]
    [InlineData(0, 0, 10, 91.0)]
    public void LatitudeOutsideRange_Throws(double west, double south, double east, double north)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new GeoBounds(west, south, east, north));
    }

    // Keep provider latitudes of ±90 without clamping or rejecting them.
    [Fact]
    public void FullLatitudeRange_IsAcceptedVerbatim()
    {
        var bounds = new GeoBounds(-180, -90, 180, 90);

        Assert.Equal(-90.0, bounds.South);
        Assert.Equal(90.0, bounds.North);
    }

    // Unlike latitude, longitude may reverse to encode antimeridian crossings.
    [Fact]
    public void WestGreaterThanEast_IsAcceptedAsCrossing()
    {
        var bounds = new GeoBounds(170, -10, -170, 10);

        Assert.True(bounds.CrossesAntimeridian);
    }

    [Fact]
    public void NormalRange_DoesNotCrossAntimeridian()
    {
        Assert.False(new GeoBounds(-10, -10, 10, 10).CrossesAntimeridian);
    }

    // Zero width or height intersects no tiles, not the entire world.
    [Fact]
    public void ZeroWidth_IntersectsNothing()
    {
        var bounds = new GeoBounds(10, -10, 10, 10);

        foreach (var tile in AllTiles(2))
        {
            Assert.False(bounds.Intersects(tile), $"Tile {tile} should not intersect a zero-width range.");
        }
    }

    [Fact]
    public void ZeroHeight_IntersectsNothing()
    {
        var bounds = new GeoBounds(-10, 10, 10, 10);

        foreach (var tile in AllTiles(2))
        {
            Assert.False(bounds.Intersects(tile), $"Tile {tile} should not intersect a zero-height range.");
        }
    }

    [Fact]
    public void TileFullyInside_Intersects()
    {
        // Enclose z=2, x=2, y=1, roughly [0,90) × [0,66.5).
        var bounds = new GeoBounds(-1, -1, 91, 86);

        Assert.True(bounds.Intersects(new TileId(2, 2, 1)));
    }

    [Fact]
    public void TileFullyOutside_DoesNotIntersect()
    {
        // Compare a western tile with eastern bounds.
        var bounds = new GeoBounds(100, 10, 170, 60);

        Assert.False(bounds.Intersects(new TileId(2, 0, 1)));
    }

    // Smaller bounds inside the tile still overlap it.
    // Requiring full containment would fail here.
    [Fact]
    public void BoundsSmallerThanTile_Intersects()
    {
        var bounds = new GeoBounds(1, 1, 2, 2);

        Assert.True(bounds.Intersects(new TileId(0, 0, 0)));
    }

    // Half-open intervals exclude a tile whose eastern edge only touches West.
    [Fact]
    public void TileEastEdgeTouchingWest_DoesNotIntersect()
    {
        // At z=2, x=1 spans [-90,0). Set West to its eastern edge, zero.
        var bounds = new GeoBounds(0, -10, 90, 10);

        Assert.False(bounds.Intersects(new TileId(2, 1, 1)));
        // The adjacent tile [0,90) overlaps the interior.
        Assert.True(bounds.Intersects(new TileId(2, 2, 1)));
    }

    [Fact]
    public void TileWestEdgeTouchingEast_DoesNotIntersect()
    {
        // At z=2, x=2 spans [0,90). Set East to its western edge, zero.
        var bounds = new GeoBounds(-90, -10, 0, 10);

        Assert.False(bounds.Intersects(new TileId(2, 2, 1)));
        Assert.True(bounds.Intersects(new TileId(2, 1, 1)));
    }

    // Touching alone is insufficient even across the antimeridian.
    // Use nonzero width to avoid the early return.
    [Theory]
    [InlineData(0, true)]   // [-180,-90) lies inside.
    [InlineData(1, false)]  // [-90,0) only touches East at -90.
    [InlineData(2, false)]  // [0,90) only touches West at 90.
    [InlineData(3, true)]   // [90,180) lies inside.
    public void CrossingBounds_TouchingOnlyDoesNotIntersect(int x, bool expected)
    {
        var bounds = new GeoBounds(90, -10, -90, 10);

        Assert.True(bounds.CrossesAntimeridian);
        Assert.Equal(expected, bounds.Intersects(new TileId(2, x, 1)));
    }

    // A simple west < x < east check misses both sides of a crossing.
    [Theory]
    [InlineData(0, true)]   // [-180,-90) overlaps [-180,-170).
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]   // [90,180) overlaps [170,180).
    public void CrossingBounds_MatchesBothSides(int x, bool expected)
    {
        var bounds = new GeoBounds(170, -10, -170, 10);

        Assert.Equal(expected, bounds.Intersects(new TileId(2, x, 1)));
    }

    // Worldwide bounds of ±90 include all tile latitudes (about ±85.05).
    [Fact]
    public void WholeWorldBounds_IntersectsEveryTile()
    {
        var bounds = new GeoBounds(-180, -90, 180, 90);

        foreach (var tile in AllTiles(2))
        {
            Assert.True(bounds.Intersects(tile), $"Tile {tile} should intersect the whole world.");
        }
    }

    // A polar range beyond Web Mercator yields an empty set,
    // not an exception.
    [Fact]
    public void PolarOnlyBounds_IntersectsNothing()
    {
        var bounds = new GeoBounds(-180, 88, 180, 90);

        foreach (var tile in AllTiles(3))
        {
            Assert.False(bounds.Intersects(tile), $"Tile {tile} lies outside the Mercator range.");
        }
    }

    // Zero height at MaxLatitude. The northern edge is anchored exactly
    // to MaxLatitude, so closed intervals would incorrectly match.
    [Fact]
    public void ZeroAreaBoundsTouchingMaxLatitude_DoesNotIntersect()
    {
        var bounds = new GeoBounds(-180, MaxLat, 180, MaxLat);

        Assert.False(bounds.Intersects(new TileId(0, 0, 0)));
        Assert.False(bounds.Intersects(new TileId(2, 0, 0)));
    }

    // A nonzero height extending south from the northern edge overlaps.
    [Fact]
    public void BoundsEndingAtMaxLatitude_IntersectsTopRow()
    {
        var bounds = new GeoBounds(-180, MaxLat - 1.0, 180, MaxLat);

        Assert.True(bounds.Intersects(new TileId(2, 0, 0)));
    }

    [Fact]
    public void EastEdgeAt180_Intersects()
    {
        var bounds = new GeoBounds(170, -10, 180, 10);
        var last = TileId.TileCount(2) - 1;

        Assert.True(bounds.Intersects(new TileId(2, last, 1)));
    }

    [Fact]
    public void ZoomZero_IntersectsWholeWorld()
    {
        var bounds = new GeoBounds(-180, -90, 180, 90);

        Assert.True(bounds.Intersects(new TileId(0, 0, 0)));
    }

    [Fact]
    public void MaxZoomEdgeTile_Intersects()
    {
        var bounds = new GeoBounds(-180, -90, 180, 90);
        var last = TileId.TileCount(TileId.MaxZoomLevel) - 1;

        Assert.True(bounds.Intersects(new TileId(TileId.MaxZoomLevel, last, last)));
    }

    [Fact]
    public void Equality_ComparesAllEdges()
    {
        var a = new GeoBounds(1, 2, 3, 4);

        Assert.Equal(a, new GeoBounds(1, 2, 3, 4));
        Assert.NotEqual(a, new GeoBounds(1, 2, 3, 5));
        Assert.Equal(a.GetHashCode(), new GeoBounds(1, 2, 3, 4).GetHashCode());
    }

    private static IEnumerable<TileId> AllTiles(int z)
    {
        var count = TileId.TileCount(z);

        for (var x = 0; x < count; x++)
        {
            for (var y = 0; y < count; y++)
            {
                yield return new TileId(z, x, y);
            }
        }
    }
}
