using Mosaica.Core;

namespace Mosaica.Core.Tests;

public class TilePyramidSpecTests
{
    /// <summary>GSI vector tiles cover z4..16; z17 uses overzoomed z16 tiles.</summary>
    private static readonly TilePyramidSpec Gsi = new(minZoom: 4, maxZoom: 16, wrapX: true);

    [Theory]
    [InlineData(13.7, 13)]
    [InlineData(13.0, 13)]
    [InlineData(13.5, 13)]
    [InlineData(14.0, 14)]
    [InlineData(4.0, 4)]
    [InlineData(16.0, 16)]
    public void SelectDataZoom_FloorsWithinRange(double cameraZoom, int expected)
    {
        Assert.Equal(expected, Gsi.SelectDataZoom(cameraZoom));
    }

    [Fact]
    public void SelectDataZoom_JustBelowInteger_DoesNotRoundUp()
    {
        // No epsilon at the boundary: stay at 13 until reaching 14.0.
        Assert.Equal(13, Gsi.SelectDataZoom(Math.BitDecrement(14.0)));
        Assert.Equal(14, Gsi.SelectDataZoom(14.0));
    }

    [Theory]
    [InlineData(16.5)]
    [InlineData(17.0)]
    [InlineData(22.0)]
    [InlineData(1e9)]
    [InlineData(double.MaxValue)]
    public void SelectDataZoom_AboveMax_ClampsToMax(double cameraZoom)
    {
        // Requests above the limit use overzoom. The floor of double.MaxValue exceeds
        // the int range, so clamp as a double before casting.
        Assert.Equal(16, Gsi.SelectDataZoom(cameraZoom));
    }

    [Theory]
    [InlineData(3.9)]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(-1e9)]
    [InlineData(double.MinValue)]
    public void SelectDataZoom_BelowMin_ClampsToMin(double cameraZoom)
    {
        Assert.Equal(4, Gsi.SelectDataZoom(cameraZoom));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void SelectDataZoom_NonFinite_Throws(double cameraZoom)
    {
        Assert.Throws<ArgumentException>(() => Gsi.SelectDataZoom(cameraZoom));
    }

    [Fact]
    public void SelectDataZoom_AlwaysWithinSpecRange()
    {
        var spec = new TilePyramidSpec(minZoom: 6, maxZoom: 9, wrapX: false);

        foreach (var cameraZoom in new[] { -100.0, 0.0, 5.99, 6.0, 7.5, 9.0, 9.01, 100.0 })
        {
            var z = spec.SelectDataZoom(cameraZoom);

            Assert.InRange(z, spec.MinZoom, spec.MaxZoom);
        }
    }

    [Fact]
    public void SelectDataZoom_SingleZoomSpec_AlwaysReturnsThatZoom()
    {
        var spec = new TilePyramidSpec(minZoom: 10, maxZoom: 10, wrapX: false);

        Assert.Equal(10, spec.SelectDataZoom(0.0));
        Assert.Equal(10, spec.SelectDataZoom(10.5));
        Assert.Equal(10, spec.SelectDataZoom(30.0));
    }

    [Theory]
    [InlineData(-1, 10)]
    [InlineData(0, 31)]
    [InlineData(31, 31)]
    [InlineData(10, 9)]   // Min > Max
    [InlineData(5, -1)]
    public void Constructor_InvalidRange_Throws(int minZoom, int maxZoom)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new TilePyramidSpec(minZoom, maxZoom, wrapX: true));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 30)]
    [InlineData(4, 16)]
    [InlineData(30, 30)]
    public void Constructor_ValidRange_Succeeds(int minZoom, int maxZoom)
    {
        var spec = new TilePyramidSpec(minZoom, maxZoom, wrapX: true);

        Assert.Equal(minZoom, spec.MinZoom);
        Assert.Equal(maxZoom, spec.MaxZoom);
        Assert.True(spec.WrapX);
    }

    [Fact]
    public void Equality_IncludesAllComponents()
    {
        Assert.Equal(new TilePyramidSpec(4, 16, true), new TilePyramidSpec(4, 16, true));
        Assert.NotEqual(new TilePyramidSpec(4, 16, true), new TilePyramidSpec(4, 16, false));
        Assert.NotEqual(new TilePyramidSpec(4, 16, true), new TilePyramidSpec(4, 15, true));
        Assert.NotEqual(new TilePyramidSpec(4, 16, true), new TilePyramidSpec(3, 16, true));
    }
}
