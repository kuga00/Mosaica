using Mosaica.Core;

namespace Mosaica.Core.Tests;

public class SizeDTests
{
    [Theory]
    [InlineData(double.NaN, 0.0)]
    [InlineData(0.0, double.NaN)]
    [InlineData(double.PositiveInfinity, 0.0)]
    [InlineData(0.0, double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity, 0.0)]
    [InlineData(0.0, double.NegativeInfinity)]
    public void Constructor_NonFinite_Throws(double width, double height)
    {
        Assert.Throws<ArgumentException>(() => new SizeD(width, height));
    }

    [Theory]
    [InlineData(-1.0, 0.0)]
    [InlineData(0.0, -1.0)]
    [InlineData(-0.001, -0.001)]
    public void Constructor_Negative_Throws(double width, double height)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SizeD(width, height));
    }

    [Fact]
    public void Default_IsZeroAndValid()
    {
        SizeD size = default;

        // Valid state before layout completes.
        Assert.Equal(0.0, size.Width);
        Assert.Equal(0.0, size.Height);
        Assert.Equal(new SizeD(0, 0), size);
    }

    [Theory]
    [InlineData(0.0, 0.0, true)]
    [InlineData(0.0, 100.0, true)]
    [InlineData(100.0, 0.0, true)]
    [InlineData(1.0, 1.0, false)]
    public void IsEmpty_WhenEitherSideIsZero(double width, double height, bool expected)
    {
        Assert.Equal(expected, new SizeD(width, height).IsEmpty);
    }

    [Fact]
    public void Constructor_LargeFiniteValues_Succeeds()
    {
        var size = new SizeD(double.MaxValue, double.MaxValue);

        Assert.Equal(double.MaxValue, size.Width);
        Assert.Equal(double.MaxValue, size.Height);
    }

    [Fact]
    public void Equality_ComparesBothComponents()
    {
        Assert.Equal(new SizeD(1, 2), new SizeD(1, 2));
        Assert.NotEqual(new SizeD(1, 2), new SizeD(1, 3));
        Assert.NotEqual(new SizeD(1, 2), new SizeD(2, 2));
    }

    [Fact]
    public void Equality_SameValue_SharesHashCode()
    {
        Assert.Equal(new SizeD(1.5, 2.5).GetHashCode(), new SizeD(1.5, 2.5).GetHashCode());
    }

    [Fact]
    public void ToString_UsesInvariantCulture()
    {
        Assert.Equal("1.5x2.5", new SizeD(1.5, 2.5).ToString());
    }
}
