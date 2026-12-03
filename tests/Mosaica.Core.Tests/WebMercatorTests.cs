using Mosaica.Core;

namespace Mosaica.Core.Tests;

/// <summary>
/// Tests the Web Mercator projection contract.
/// </summary>
/// <remarks>
/// These tests specify behavior independently of the implementation.
/// In particular, <see cref="Project_DoesNotWrapLongitude"/> and
/// <see cref="RoundTrip_PreservesLongitudeBeyond180"/> verify that projection preserves unwrapped longitude.
/// </remarks>
public class WebMercatorTests
{
    /// <summary>Coordinate tolerance in meters.</summary>
    private const double MeterTolerance = 1e-6;

    /// <summary>Angular tolerance in degrees. At the equator, 1e-9 degrees is about 0.1 mm.</summary>
    private const double DegreeTolerance = 1e-9;

    [Fact]
    public void Project_Origin_IsZero()
    {
        var world = WebMercator.Project(new LngLat(Longitude: 0.0, Latitude: 0.0));

        Assert.Equal(0.0, world.X, MeterTolerance);
        Assert.Equal(0.0, world.Y, MeterTolerance);
    }

    [Theory]
    [InlineData(180.0)]
    [InlineData(-180.0)]
    public void Project_AtAntimeridian_XIsWorldExtent(double longitude)
    {
        var world = WebMercator.Project(new LngLat(longitude, Latitude: 0.0));

        var expected = Math.Sign(longitude) * WebMercator.WorldExtentMeters;
        Assert.Equal(expected, world.X, MeterTolerance);
    }

    [Theory]
    [InlineData(WebMercator.MaxLatitudeDegrees)]
    [InlineData(-WebMercator.MaxLatitudeDegrees)]
    public void Project_AtMaxLatitude_YIsWorldExtent(double latitude)
    {
        var world = WebMercator.Project(new LngLat(Longitude: 0.0, latitude));

        var expected = Math.Sign(latitude) * WebMercator.WorldExtentMeters;

        // Maximum latitude is a rounded approximation of atan(sinh(π)), so projected meters differ slightly.
        // A 1 mm tolerance suffices to check that the world fits in a square.
        Assert.Equal(expected, world.Y, 0.001);
    }

    [Theory]
    [InlineData(139.7671, 35.6812)]   // Tokyo.
    [InlineData(-74.0060, 40.7128)]   // New York.
    [InlineData(0.0, 51.4779)]        // Greenwich.
    [InlineData(151.2093, -33.8688)]  // Sydney (southern hemisphere).
    [InlineData(-58.3816, -34.6037)]  // Buenos Aires (west and south).
    public void RoundTrip_PreservesOrdinaryPoints(double longitude, double latitude)
    {
        var original = new LngLat(longitude, latitude);

        var actual = WebMercator.Unproject(WebMercator.Project(original));

        Assert.Equal(original.Longitude, actual.Longitude, DegreeTolerance);
        Assert.Equal(original.Latitude, actual.Latitude, DegreeTolerance);
    }

    [Theory]
    [InlineData(90.0)]
    [InlineData(-90.0)]
    [InlineData(85.5)]
    [InlineData(1000.0)]
    public void Project_BeyondMaxLatitude_SaturatesAtMaxLatitude(double latitude)
    {
        var world = WebMercator.Project(new LngLat(Longitude: 0.0, latitude));
        var result = WebMercator.Unproject(world);

        var expected = Math.Sign(latitude) * WebMercator.MaxLatitudeDegrees;
        Assert.Equal(expected, result.Latitude, DegreeTolerance);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(-1.0)]
    [InlineData(2.0)]
    [InlineData(-2.0)]
    public void Unproject_AtAndBeyondWorldEdge_ReturnsExactValidLatitude(double edgeMultiple)
    {
        var result = WebMercator.Unproject(new WorldXY(0, edgeMultiple * WebMercator.WorldExtentMeters));
        Assert.Equal(Math.CopySign(WebMercator.MaxLatitudeDegrees, edgeMultiple), result.Latitude);
    }

    [Theory]
    [InlineData(540.0)]
    [InlineData(-540.0)]
    [InlineData(181.0)]
    [InlineData(360.0)]
    public void RoundTrip_PreservesLongitudeBeyond180(double longitude)
    {
        var original = new LngLat(longitude, Latitude: 35.6812);

        var actual = WebMercator.Unproject(WebMercator.Project(original));

        // Projection does not wrap longitude into [-180, 180). A longitude of 540 degrees round-trips unchanged.
        Assert.Equal(longitude, actual.Longitude, DegreeTolerance);
    }

    [Fact]
    public void Project_DoesNotWrapLongitude()
    {
        var world = WebMercator.Project(new LngLat(Longitude: 540.0, Latitude: 0.0));

        // 540 degrees equals 3 × 180 degrees, so X = 3πR is allowed outside the world extent.
        Assert.Equal(3.0 * WebMercator.WorldExtentMeters, world.X, MeterTolerance);
    }

    [Theory]
    [InlineData(double.NaN, 0.0)]
    [InlineData(0.0, double.NaN)]
    [InlineData(double.PositiveInfinity, 0.0)]
    [InlineData(0.0, double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity, 0.0)]
    [InlineData(0.0, double.NegativeInfinity)]
    public void Project_NonFiniteInput_Throws(double longitude, double latitude)
    {
        Assert.Throws<ArgumentException>(
            () => WebMercator.Project(new LngLat(longitude, latitude)));
    }

    [Theory]
    [InlineData(double.NaN, 0.0)]
    [InlineData(0.0, double.NaN)]
    [InlineData(double.PositiveInfinity, 0.0)]
    [InlineData(0.0, double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity, 0.0)]
    [InlineData(0.0, double.NegativeInfinity)]
    public void Unproject_NonFiniteInput_Throws(double x, double y)
    {
        Assert.Throws<ArgumentException>(
            () => WebMercator.Unproject(new WorldXY(x, y)));
    }

    [Theory]
    [InlineData(double.MaxValue)]
    [InlineData(double.MinValue)]
    public void Project_FiniteLongitudeThatOverflows_Throws(double longitude)
    {
        // The input is finite, but X exceeds the double range.
        // Never silently return a nonfinite WorldXY.
        Assert.Throws<ArgumentOutOfRangeException>(
            () => WebMercator.Project(new LngLat(longitude, Latitude: 0.0)));
    }

    [Theory]
    // 1e303 exceeds double.MaxValue / R (about 2.8e301).
    // Multiplying R by longitude first would overflow here,
    // whereas combining the coefficients first keeps X finite. This value distinguishes the two.
    [InlineData(1e303)]
    [InlineData(-1e303)]
    [InlineData(1e10)]
    public void Project_LargeButRepresentableLongitude_ReturnsFiniteX(double longitude)
    {
        var world = WebMercator.Project(new LngLat(longitude, Latitude: 0.0));

        Assert.True(double.IsFinite(world.X));

        // The round trip succeeds because longitude is not wrapped.
        var actual = WebMercator.Unproject(world);
        Assert.Equal(longitude, actual.Longitude, Math.Abs(longitude) * 1e-12);
    }

    [Theory]
    [InlineData(2.0)]
    [InlineData(-2.0)]
    public void Unproject_BeyondWorldExtentY_SaturatesAtMaxLatitude(double extentMultiplier)
    {
        var y = extentMultiplier * WebMercator.WorldExtentMeters;

        var result = WebMercator.Unproject(new WorldXY(X: 0.0, y));

        var expected = Math.Sign(extentMultiplier) * WebMercator.MaxLatitudeDegrees;
        Assert.Equal(expected, result.Latitude, DegreeTolerance);
    }
}
