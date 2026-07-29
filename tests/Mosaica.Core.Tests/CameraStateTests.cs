using Mosaica.Core;

namespace Mosaica.Core.Tests;

public class CameraStateTests
{
    private static CameraState Camera(
        double zoom = 13.7, double bearing = 0.0) =>
        new(new WorldXY(100, 200), zoom, bearing, Insets.Zero);

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Constructor_NonFiniteZoom_Throws(double zoom)
    {
        Assert.Throws<ArgumentException>(
            () => new CameraState(new WorldXY(0, 0), zoom, 0, Insets.Zero));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Constructor_NonFiniteBearing_Throws(double bearing)
    {
        Assert.Throws<ArgumentException>(
            () => new CameraState(new WorldXY(0, 0), 0, bearing, Insets.Zero));
    }

    [Theory]
    [InlineData(double.NaN, 0.0)]
    [InlineData(0.0, double.PositiveInfinity)]
    public void Constructor_NonFiniteCenter_Throws(double x, double y)
    {
        Assert.Throws<ArgumentException>(
            () => new CameraState(new WorldXY(x, y), 0, 0, Insets.Zero));
    }

    [Theory]
    [InlineData(13.7, 13.7)]
    [InlineData(0.0, 0.0)]
    [InlineData(-5.5, -5.5)]      // Preserve negative zoom.
    [InlineData(1e9, 1e9)]        // Do not clamp large values.
    [InlineData(22.999999, 22.999999)]
    public void Zoom_IsNeitherQuantizedNorClamped(double input, double expected)
    {
        // SelectDataZoom handles rounding; the camera retains fractional zoom.
        Assert.Equal(expected, Camera(zoom: input).Zoom);
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(90.0, 90.0)]
    [InlineData(-90.0, -90.0)]
    [InlineData(179.0, 179.0)]
    [InlineData(180.0, -180.0)]    // Half-open interval excludes the upper bound.
    [InlineData(-180.0, -180.0)]
    [InlineData(360.0, 0.0)]
    [InlineData(-360.0, 0.0)]
    [InlineData(540.0, -180.0)]
    [InlineData(-540.0, -180.0)]
    [InlineData(450.0, 90.0)]
    public void Bearing_IsNormalizedToHalfOpenRange(double input, double expected)
    {
        Assert.Equal(expected, Camera(bearing: input).BearingDegrees);
    }

    [Fact]
    public void Bearing_JustBelowAndAtBoundary()
    {
        // Just below 180 stays unchanged.
        Assert.Equal(
            Math.BitDecrement(180.0),
            Camera(bearing: Math.BitDecrement(180.0)).BearingDegrees);

        // Exactly 180 wraps to -180.
        Assert.Equal(-180.0, Camera(bearing: 180.0).BearingDegrees);

        // Just above 180 wraps to just above -180.
        Assert.Equal(
            Math.BitIncrement(-180.0),
            Camera(bearing: Math.BitIncrement(180.0)).BearingDegrees);
    }

    [Fact]
    public void Bearing_NegativeZero_BecomesPositiveZero()
    {
        var bearing = Camera(bearing: -0.0).BearingDegrees;

        // Keep one canonical representation even for equal values.
        Assert.Equal(
            BitConverter.DoubleToInt64Bits(0.0),
            BitConverter.DoubleToInt64Bits(bearing));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(90.0)]
    [InlineData(180.0)]
    [InlineData(-180.0)]
    [InlineData(540.0)]
    [InlineData(1e9)]
    public void Bearing_NormalizationIsIdempotent(double input)
    {
        // Only the constructor normalizes bearings.
        var once = Camera(bearing: input).BearingDegrees;
        var twice = Camera(bearing: once).BearingDegrees;

        Assert.Equal(once, twice);
    }

    [Theory]
    [InlineData(1e9)]
    [InlineData(-1e9)]
    [InlineData(1e15)]
    [InlineData(double.MaxValue)]
    [InlineData(double.MinValue)]
    public void Bearing_LargeFiniteValue_StaysInRange(double input)
    {
        var bearing = Camera(bearing: input).BearingDegrees;

        Assert.InRange(bearing, -180.0, Math.BitDecrement(180.0));
    }

    [Fact]
    public void Default_IsValid()
    {
        CameraState camera = default;

        Assert.Equal(new WorldXY(0, 0), camera.CenterWorld);
        Assert.Equal(0.0, camera.Zoom);
        Assert.Equal(0.0, camera.BearingDegrees);
        Assert.Equal(Insets.Zero, camera.PaddingLogical);
    }

    [Fact]
    public void Equality_ComparesAllComponents()
    {
        var reference = new CameraState(new WorldXY(1, 2), 3, 4, new Insets(5, 6, 7, 8));

        Assert.Equal(new CameraState(new WorldXY(1, 2), 3, 4, new Insets(5, 6, 7, 8)), reference);
        Assert.NotEqual(new CameraState(new WorldXY(9, 2), 3, 4, new Insets(5, 6, 7, 8)), reference);
        Assert.NotEqual(new CameraState(new WorldXY(1, 2), 9, 4, new Insets(5, 6, 7, 8)), reference);
        Assert.NotEqual(new CameraState(new WorldXY(1, 2), 3, 9, new Insets(5, 6, 7, 8)), reference);
        Assert.NotEqual(new CameraState(new WorldXY(1, 2), 3, 4, new Insets(9, 6, 7, 8)), reference);
    }

    [Fact]
    public void Equality_BearingComparedAfterNormalization()
    {
        // 360 and 0 normalize to the same bearing.
        Assert.Equal(Camera(bearing: 0.0), Camera(bearing: 360.0));
    }
}
