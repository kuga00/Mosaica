using Mosaica.Core;

namespace Mosaica.Core.Tests;

public class TileLocalPointTests
{
    [Theory]
    [InlineData(double.NaN, 0.0)]
    [InlineData(0.0, double.NaN)]
    [InlineData(double.PositiveInfinity, 0.0)]
    [InlineData(0.0, double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity, 0.0)]
    [InlineData(0.0, double.NegativeInfinity)]
    public void Constructor_NonFinite_Throws(double x, double y)
    {
        Assert.Throws<ArgumentException>(() => new TileLocalPoint(x, y));
    }

    [Fact]
    public void Default_IsTileNorthWestCorner()
    {
        TileLocalPoint point = default;

        Assert.Equal(0.0, point.X);
        Assert.Equal(0.0, point.Y);
        Assert.Equal(new TileLocalPoint(0, 0), point);
    }

    [Theory]
    [InlineData(-64.0, -64.0)]      // Buffered beyond the northwest corner.
    [InlineData(4160.0, 4160.0)]    // Beyond extent=4096 to the southeast.
    [InlineData(-1e6, 1e6)]
    public void Constructor_OutsideExtent_IsPreserved(double x, double y)
    {
        // MVT geometry can cross tile boundaries. Do not clamp it.
        var point = new TileLocalPoint(x, y);

        Assert.Equal(x, point.X);
        Assert.Equal(y, point.Y);
    }

    [Fact]
    public void Constructor_FractionalValue_IsPreserved()
    {
        // Converting from WorldXY can produce fractional coordinates.
        var point = new TileLocalPoint(2048.5, 1024.25);

        Assert.Equal(2048.5, point.X);
        Assert.Equal(1024.25, point.Y);
    }

    [Fact]
    public void Equality_ComparesBothComponents()
    {
        Assert.Equal(new TileLocalPoint(1, 2), new TileLocalPoint(1, 2));
        Assert.NotEqual(new TileLocalPoint(1, 2), new TileLocalPoint(1, 3));
        Assert.NotEqual(new TileLocalPoint(1, 2), new TileLocalPoint(2, 2));
    }

    [Fact]
    public void Equality_SameValue_SharesHashCode()
    {
        Assert.Equal(
            new TileLocalPoint(1.5, -2.5).GetHashCode(),
            new TileLocalPoint(1.5, -2.5).GetHashCode());
    }

    [Fact]
    public void ToString_UsesInvariantCulture()
    {
        // The decimal separator must not depend on the locale.
        Assert.Equal("(1.5, -2.5)", new TileLocalPoint(1.5, -2.5).ToString());
    }
}
