using Mosaica.Core;

namespace Mosaica.Core.Tests;

public class InsetsTests
{
    [Theory]
    [InlineData(double.NaN, 0, 0, 0)]
    [InlineData(0, double.NaN, 0, 0)]
    [InlineData(0, 0, double.NaN, 0)]
    [InlineData(0, 0, 0, double.NaN)]
    [InlineData(double.PositiveInfinity, 0, 0, 0)]
    [InlineData(0, double.PositiveInfinity, 0, 0)]
    [InlineData(0, 0, double.NegativeInfinity, 0)]
    [InlineData(0, 0, 0, double.NegativeInfinity)]
    public void Constructor_NonFinite_Throws(double l, double t, double r, double b)
    {
        Assert.Throws<ArgumentException>(() => new Insets(l, t, r, b));
    }

    [Theory]
    [InlineData(-1, 0, 0, 0)]
    [InlineData(0, -1, 0, 0)]
    [InlineData(0, 0, -1, 0)]
    [InlineData(0, 0, 0, -1)]
    public void Constructor_Negative_Throws(double l, double t, double r, double b)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Insets(l, t, r, b));
    }

    [Fact]
    public void Default_IsZero()
    {
        Insets insets = default;

        Assert.Equal(Insets.Zero, insets);
        Assert.Equal(0.0, insets.Horizontal);
        Assert.Equal(0.0, insets.Vertical);
    }

    [Fact]
    public void Horizontal_And_Vertical_SumOppositeSides()
    {
        var insets = new Insets(left: 10, top: 20, right: 30, bottom: 40);

        Assert.Equal(40.0, insets.Horizontal);
        Assert.Equal(60.0, insets.Vertical);
    }

    [Theory]
    [InlineData(double.MaxValue, 0.0, double.MaxValue, 0.0)]   // Left + Right overflows.
    [InlineData(0.0, double.MaxValue, 0.0, double.MaxValue)]   // Top + Bottom overflows.
    public void Constructor_SumOverflows_Throws(double l, double t, double r, double b)
    {
        // Finite components can still overflow when added.
        // Reject at construction so Horizontal and Vertical never return infinity.
        Assert.Throws<ArgumentOutOfRangeException>(() => new Insets(l, t, r, b));
    }

    [Fact]
    public void Constructor_LargeButNonOverflowingSum_Succeeds()
    {
        var insets = new Insets(double.MaxValue / 4, 0, double.MaxValue / 4, 0);

        Assert.True(double.IsFinite(insets.Horizontal));
    }

    [Fact]
    public void Equality_ComparesAllSides()
    {
        var reference = new Insets(1, 2, 3, 4);

        Assert.Equal(new Insets(1, 2, 3, 4), reference);
        Assert.NotEqual(new Insets(9, 2, 3, 4), reference);
        Assert.NotEqual(new Insets(1, 9, 3, 4), reference);
        Assert.NotEqual(new Insets(1, 2, 9, 4), reference);
        Assert.NotEqual(new Insets(1, 2, 3, 9), reference);
    }

    [Fact]
    public void Equality_SameValue_SharesHashCode()
    {
        Assert.Equal(new Insets(1, 2, 3, 4).GetHashCode(), new Insets(1, 2, 3, 4).GetHashCode());
    }
}
