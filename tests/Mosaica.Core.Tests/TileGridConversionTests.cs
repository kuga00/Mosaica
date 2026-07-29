using Mosaica.Core;

namespace Mosaica.Core.Tests;

/// <summary>
/// Tests conversions between <see cref="WorldXY"/> and <see cref="TileLocalPoint"/>.
/// </summary>
public class TileGridConversionTests
{
    private const double W = WebMercator.WorldExtentMeters;

    private static TileGeometryContext Context(int z, int x, int y, uint extent = 4096, int wrap = 0) =>
        new(new TilePlacement(new TileId(z, x, y), wrap), extent);

    /// <summary>
    /// Relative error alone fails for extreme fixtures. Set a floor on the round-trip
    /// tolerance based on the ULP of the expected value.
    /// </summary>
    private static double Tolerance(double expected, double fixedFloor) =>
        Math.Max(fixedFloor, 8 * Ulp(expected));

    /// <summary>
    /// Round-trip tolerance in local units for local → world → local.
    /// </summary>
    /// <remarks>
    /// At high zoom and large extents, a local unit can be smaller than one ULP of WorldXY.
    /// The intermediate world coordinate loses precision. World resolution, not the local
    /// value, sets the error floor, so convert world ULPs to local units.
    /// <para>
    /// Evaluate each axis separately. When wrapping makes only X large, a shared
    /// tolerance would be too loose for Y.
    /// </para>
    /// </remarks>
    /// <param name="expectedLocal">Expected local coordinate on this axis.</param>
    /// <param name="intermediateWorldAxis">Intermediate world coordinate on the same axis.</param>
    private static double LocalRoundTripTolerance(
        double expectedLocal, double intermediateWorldAxis, int z, uint extent)
    {
        var metersPerUnit = MetersPerUnit(z, extent);
        var worldUlpInUnits = Ulp(intermediateWorldAxis) / metersPerUnit;

        return Math.Max(Tolerance(expectedLocal, 1e-6), 8 * worldUlpInUnits);
    }

    /// <summary>Meters per local unit.</summary>
    private static double MetersPerUnit(int z, uint extent) =>
        2.0 * W / TileId.TileCount(z) / extent;

    private static double Ulp(double value)
    {
        var magnitude = Math.Abs(value);
        return magnitude == 0 ? double.Epsilon : Math.BitIncrement(magnitude) - magnitude;
    }

    [Fact]
    public void WorldToTileLocal_RootTile_MapsCornersToExtent()
    {
        var context = Context(0, 0, 0);

        // One tile covers the world at z0, from (0,0) in the northwest to (extent, extent) in the southeast.
        var northWest = TileGrid.WorldToTileLocal(new WorldXY(-W, W), context);
        var southEast = TileGrid.WorldToTileLocal(new WorldXY(W, -W), context);
        var center = TileGrid.WorldToTileLocal(new WorldXY(0, 0), context);

        Assert.Equal(0.0, northWest.X, 1e-6);
        Assert.Equal(0.0, northWest.Y, 1e-6);
        Assert.Equal(4096.0, southEast.X, 1e-6);
        Assert.Equal(4096.0, southEast.Y, 1e-6);
        Assert.Equal(2048.0, center.X, 1e-6);
        Assert.Equal(2048.0, center.Y, 1e-6);
    }

    [Fact]
    public void WorldToTileLocal_InvertsYAxis()
    {
        var context = Context(0, 0, 0);

        // Positive Y points north in WorldXY and south in TileLocalPoint.
        var north = TileGrid.WorldToTileLocal(new WorldXY(0, W * 0.5), context);
        var south = TileGrid.WorldToTileLocal(new WorldXY(0, -W * 0.5), context);

        Assert.True(north.Y < south.Y, "Northern point must have smaller local Y.");

        // X increases in the same direction in both systems.
        var west = TileGrid.WorldToTileLocal(new WorldXY(-W * 0.5, 0), context);
        var east = TileGrid.WorldToTileLocal(new WorldXY(W * 0.5, 0), context);

        Assert.True(west.X < east.X, "Western point must have smaller local X.");
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(1, 1, 0)]
    [InlineData(1, 0, 1)]
    [InlineData(1, 1, 1)]
    public void WorldToTileLocal_TileNorthWestCorner_IsOrigin(int z, int x, int y)
    {
        var context = Context(z, x, y);
        var span = 2.0 * W / (1 << z);

        var corner = new WorldXY(-W + x * span, W - y * span);

        var local = TileGrid.WorldToTileLocal(corner, context);

        Assert.Equal(0.0, local.X, 1e-6);
        Assert.Equal(0.0, local.Y, 1e-6);
    }

    [Theory]
    [InlineData(2048u)]
    [InlineData(4096u)]
    [InlineData(8192u)]
    public void WorldToTileLocal_ExtentScalesLinearly(uint extent)
    {
        var context = Context(0, 0, 0, extent);

        var center = TileGrid.WorldToTileLocal(new WorldXY(0, 0), context);

        Assert.Equal(extent / 2.0, center.X, extent * 1e-12);
        Assert.Equal(extent / 2.0, center.Y, extent * 1e-12);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void TileLocalToWorld_WrapShiftsByFullWorld(int wrap)
    {
        var context = Context(0, 0, 0, 4096, wrap);

        var world = TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0), context);

        // At z0 one wrap spans the world width 2W. The west edge is -W + wrap * 2W.
        Assert.Equal(-W + wrap * 2 * W, world.X, Tolerance(-W + wrap * 2 * W, 1e-6));

        // Wrapping does not affect Y.
        Assert.Equal(W, world.Y, 1e-6);
    }

    [Fact]
    public void TileLocalToWorld_ConnectsToNonWrappingProjection()
    {
        // Projection preserves longitude 540 degrees as X = 3πR without wrapping.
        // This point lies on the z0 tile with wrap=1.
        var world540 = WebMercator.Project(new LngLat(540.0, 0.0));
        Assert.Equal(3 * W, world540.X, 1e-6);

        var context = Context(0, 0, 0, 4096, wrap: 1);

        var local = TileGrid.WorldToTileLocal(world540, context);

        // That tile spans W..3W, placing 540 degrees at the east edge (extent).
        Assert.Equal(4096.0, local.X, 1e-6);

        // Converting back recovers the original WorldXY.
        var restored = TileGrid.TileLocalToWorld(local, context);
        Assert.Equal(world540.X, restored.X, Tolerance(world540.X, 1e-6));
    }

    [Theory]
    [InlineData(-64.0, -64.0)]
    [InlineData(4160.0, 4160.0)]
    [InlineData(-1000.0, 5000.0)]
    public void RoundTrip_PreservesBufferOutsideExtent(double localX, double localY)
    {
        // Buffered coordinates round-trip without clamping.
        var context = Context(14, 14552, 6451);
        var original = new TileLocalPoint(localX, localY);

        var world = TileGrid.TileLocalToWorld(original, context);
        var restored = TileGrid.WorldToTileLocal(world, context);

        Assert.Equal(original.X, restored.X, 1e-6);
        Assert.Equal(original.Y, restored.Y, 1e-6);
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(14, 14552, 6451, 0)]
    [InlineData(14, 14552, 6451, -1)]
    [InlineData(14, 14552, 6451, 1)]
    [InlineData(30, 1073741823, 1073741823, 0)]
    public void RoundTrip_LocalToWorldToLocal(int z, int x, int y, int wrap)
    {
        const uint extent = 4096;
        var context = Context(z, x, y, extent, wrap);
        var original = new TileLocalPoint(1234.5, 3210.25);

        var world = TileGrid.TileLocalToWorld(original, context);
        var restored = TileGrid.WorldToTileLocal(world, context);

        Assert.Equal(
            original.X, restored.X,
            LocalRoundTripTolerance(original.X, world.X, z, extent));
        Assert.Equal(
            original.Y, restored.Y,
            LocalRoundTripTolerance(original.Y, world.Y, z, extent));
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(4, 7, 6)]
    [InlineData(14, 14552, 6451)]
    public void RoundTrip_WorldToLocalToWorld(int z, int x, int y)
    {
        var context = Context(z, x, y);
        var span = 2.0 * W / (1 << z);

        // An arbitrary point inside the tile.
        var original = new WorldXY(-W + (x + 0.3) * span, W - (y + 0.7) * span);

        var local = TileGrid.WorldToTileLocal(original, context);
        var restored = TileGrid.TileLocalToWorld(local, context);

        Assert.Equal(original.X, restored.X, Tolerance(original.X, 1e-6));
        Assert.Equal(original.Y, restored.Y, Tolerance(original.Y, 1e-6));
    }

    [Theory]
    [InlineData(1073741823, 1073741823)]  // Southeast corner: world coordinate magnitudes approach WorldExtent.
    [InlineData(0, 0)]                    // Northwest corner: same magnitudes, opposite signs.
    public void RoundTrip_AtExtremeResolution_StaysWithinWorldUlpBasedTolerance(int x, int y)
    {
        // At z30 with uint.MaxValue, one local unit is smaller than one WorldXY ULP.
        // A round trip can lose hundreds of local units. Relative error alone is inadequate,
        // so use a tolerance derived from world resolution.
        const int z = 30;
        const uint extent = uint.MaxValue;

        var context = Context(z, x, y, extent);
        var original = new TileLocalPoint(1234.5, 3210.25);

        var world = TileGrid.TileLocalToWorld(original, context);
        var restored = TileGrid.WorldToTileLocal(world, context);

        var metersPerUnit = MetersPerUnit(z, extent);
        var unitsPerWorldUlpX = Ulp(world.X) / metersPerUnit;
        var unitsPerWorldUlpY = Ulp(world.Y) / metersPerUnit;

        // Ensure world precision is actually coarser than a local unit in this fixture.
        // Near the center of the world, coordinates approach zero and ULPs are tiny,
        // so the test could otherwise pass without exercising this case.
        Assert.True(
            unitsPerWorldUlpX > 100,
            $"Fixture is not stressing precision: {unitsPerWorldUlpX:F1} units per world ULP on X.");
        Assert.True(
            unitsPerWorldUlpY > 100,
            $"Fixture is not stressing precision: {unitsPerWorldUlpY:F1} units per world ULP on Y.");

        // Limit loss to eight world ULPs, potentially hundreds of local units.
        Assert.True(
            Math.Abs(restored.X - original.X) <= 8 * unitsPerWorldUlpX,
            $"X drift {Math.Abs(restored.X - original.X)} exceeded {8 * unitsPerWorldUlpX} units.");
        Assert.True(
            Math.Abs(restored.Y - original.Y) <= 8 * unitsPerWorldUlpY,
            $"Y drift {Math.Abs(restored.Y - original.Y)} exceeded {8 * unitsPerWorldUlpY} units.");
    }

    [Fact]
    public void WorldToTileLocal_NullContext_Throws()
    {
        Assert.Throws<ArgumentNullException>(
            () => TileGrid.WorldToTileLocal(new WorldXY(0, 0), null!));
    }

    [Fact]
    public void TileLocalToWorld_NullContext_Throws()
    {
        Assert.Throws<ArgumentNullException>(
            () => TileGrid.TileLocalToWorld(new TileLocalPoint(0, 0), null!));
    }

    [Theory]
    [InlineData(double.NaN, 0.0)]
    [InlineData(0.0, double.NaN)]
    [InlineData(double.PositiveInfinity, 0.0)]
    [InlineData(0.0, double.NegativeInfinity)]
    public void WorldToTileLocal_NonFiniteInput_Throws(double x, double y)
    {
        Assert.Throws<ArgumentException>(
            () => TileGrid.WorldToTileLocal(new WorldXY(x, y), Context(0, 0, 0)));
    }

    [Fact]
    public void WorldToTileLocal_ResultOverflow_Throws()
    {
        // The tiny span at z30 can make division of a huge world coordinate overflow double.
        var context = Context(30, 0, 0);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => TileGrid.WorldToTileLocal(new WorldXY(double.MaxValue, 0), context));
    }

    [Fact]
    public void TileLocalToWorld_ResultOverflow_Throws()
    {
        // At extent=1 and z0, the maximum span can make multiplication overflow for huge local values.
        var context = Context(0, 0, 0, extent: 1);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => TileGrid.TileLocalToWorld(new TileLocalPoint(double.MaxValue, 0), context));
    }
}
