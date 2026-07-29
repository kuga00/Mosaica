using Mosaica.Core;

namespace Mosaica.Core.Tests;

public class TileGridTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Canonicalize_WithinRange_HasZeroWrap(int x)
    {
        var placement = TileGrid.Canonicalize(z: 2, x, y: 1);

        Assert.Equal(0, placement.Wrap);
        Assert.Equal(x, placement.Tile.X);
    }

    [Theory]
    // Four tiles across at z=2 (X = 0..3).
    [InlineData(-1, 3, -1)]   // Eastern edge one wrap west.
    [InlineData(-2, 2, -1)]
    [InlineData(-4, 0, -1)]
    [InlineData(-5, 3, -2)]   // Two wraps west.
    [InlineData(4, 0, 1)]     // Western edge one wrap east.
    [InlineData(7, 3, 1)]
    [InlineData(8, 0, 2)]     // Two wraps east.
    public void Canonicalize_OutOfRange_SplitsIntoTileAndWrap(long x, int expectedX, int expectedWrap)
    {
        var placement = TileGrid.Canonicalize(z: 2, x, y: 1);

        Assert.Equal(expectedX, placement.Tile.X);
        Assert.Equal(expectedWrap, placement.Wrap);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-5)]
    [InlineData(-2)]
    public void Canonicalize_NegativeX_DiffersFromRemainderOperator(long x)
    {
        var placement = TileGrid.Canonicalize(z: 2, x, y: 0);

        // The C# remainder operator keeps the sign of the left operand, giving a negative result here.
        // Euclidean modulo is nonnegative, which makes the difference when fetching this tile.
        var naive = x % 4;
        Assert.True(naive < 0);
        Assert.True(placement.Tile.X >= 0);
        Assert.NotEqual(naive, placement.Tile.X);
    }

    [Theory]
    [InlineData(2, -1)]
    [InlineData(2, 4)]
    [InlineData(0, 1)]
    [InlineData(0, -1)]
    public void Canonicalize_YOutOfRange_Throws(int z, int y)
    {
        // The poles do not connect, so Y never wraps.
        Assert.Throws<ArgumentOutOfRangeException>(() => TileGrid.Canonicalize(z, x: 0, y));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(31)]
    public void Canonicalize_ZOutOfRange_Throws(int z)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TileGrid.Canonicalize(z, x: 0, y: 0));
    }

    [Theory]
    [InlineData(2, 3, 0)]
    [InlineData(2, 3, -1)]
    [InlineData(2, 3, 1)]
    [InlineData(2, 0, -3)]
    [InlineData(30, 5, 2)]
    [InlineData(30, 5, -2)]
    public void Canonicalize_RoundTripsWithUnwrappedX(int z, int x, int wrap)
    {
        var original = new TilePlacement(new TileId(z, x, 0), wrap);

        var restored = TileGrid.Canonicalize(z, original.UnwrappedX, y: 0);

        Assert.Equal(original, restored);
    }

    [Fact]
    public void Canonicalize_WrapWithinIntRange_Succeeds()
    {
        // At z=0 one tile spans a wrap, so Wrap equals x.
        var placement = TileGrid.Canonicalize(z: 0, x: int.MaxValue, y: 0);

        Assert.Equal(0, placement.Tile.X);
        Assert.Equal(int.MaxValue, placement.Wrap);
    }

    [Theory]
    [InlineData((long)int.MaxValue + 1)]
    [InlineData((long)int.MinValue - 1)]
    public void Canonicalize_WrapBeyondIntRange_Throws(long x)
    {
        // At z=0 the wrap count equals x and must fit in an int.
        Assert.Throws<ArgumentOutOfRangeException>(() => TileGrid.Canonicalize(z: 0, x, y: 0));
    }

    [Fact]
    public void Canonicalize_LargeXAtHighZoom_IsExact()
    {
        // Check integer arithmetic at magnitudes where double would lose precision.
        const long x = (1L << 30) * 1000 + 12345;

        var placement = TileGrid.Canonicalize(z: 30, x, y: 0);

        Assert.Equal(1000, placement.Wrap);
        Assert.Equal(12345, placement.Tile.X);
        Assert.Equal(x, placement.UnwrappedX);
    }
}
