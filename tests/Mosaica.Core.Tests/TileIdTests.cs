using Mosaica.Core;

namespace Mosaica.Core.Tests;

public class TileIdTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(14, 16384)]
    [InlineData(30, 1073741824)]
    public void TileCount_IsPowerOfTwo(int z, int expected)
    {
        Assert.Equal(expected, TileId.TileCount(z));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(31)]
    public void TileCount_OutOfRange_Throws(int z)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TileId.TileCount(z));
    }

    [Fact]
    public void Default_IsRootTile()
    {
        // default(TileId) is (0,0,0), the root tile at z0.
        // The default is valid, so constructor validation suffices to maintain the invariant.
        TileId id = default;

        Assert.Equal(0, id.Z);
        Assert.Equal(0, id.X);
        Assert.Equal(0, id.Y);
        Assert.Equal(new TileId(0, 0, 0), id);
    }

    [Theory]
    [InlineData(-1, 0, 0)]   // Negative z.
    [InlineData(31, 0, 0)]   // Zoom above the limit.
    [InlineData(0, 1, 0)]    // At z=0 only X=0 is valid.
    [InlineData(0, 0, 1)]    // At z=0 only Y=0 is valid.
    [InlineData(2, -1, 0)]   // Negative X.
    [InlineData(2, 4, 0)]    // X at the exclusive limit (2^2 = 4).
    [InlineData(2, 0, -1)]   // Negative Y.
    [InlineData(2, 0, 4)]    // Y at the exclusive limit.
    public void Constructor_OutOfRange_Throws(int z, int x, int y)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileId(z, x, y));
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(2, 3, 3)]
    [InlineData(30, 1073741823, 1073741823)]
    public void Constructor_WithinRange_Succeeds(int z, int x, int y)
    {
        var id = new TileId(z, x, y);

        Assert.Equal(z, id.Z);
        Assert.Equal(x, id.X);
        Assert.Equal(y, id.Y);
    }

    [Fact]
    public void Parent_AtRoot_IsNull()
    {
        Assert.Null(new TileId(0, 0, 0).Parent);
    }

    [Theory]
    [InlineData(3, 6, 4, 2, 3, 2)]
    [InlineData(3, 7, 5, 2, 3, 2)]  // A different one of the four siblings.
    [InlineData(1, 1, 1, 0, 0, 0)]
    public void Parent_HalvesCoordinates(int z, int x, int y, int pz, int px, int py)
    {
        var parent = new TileId(z, x, y).Parent;

        Assert.Equal(new TileId(pz, px, py), parent);
    }

    [Fact]
    public void Parent_OfFourSiblings_IsIdentical()
    {
        var parent = new TileId(2, 3, 2);

        // Parent (2,3,2) has children (3,6,4), (3,7,4), (3,6,5) and (3,7,5).
        Assert.Equal(parent, new TileId(3, 6, 4).Parent);
        Assert.Equal(parent, new TileId(3, 7, 4).Parent);
        Assert.Equal(parent, new TileId(3, 6, 5).Parent);
        Assert.Equal(parent, new TileId(3, 7, 5).Parent);
    }

    [Theory]
    [InlineData(5, 20, 13, 5, 20, 13)]  // The tile itself.
    [InlineData(5, 20, 13, 4, 10, 6)]
    [InlineData(5, 20, 13, 3, 5, 3)]
    [InlineData(5, 20, 13, 0, 0, 0)]    // All the way to the root.
    public void AncestorAt_ReturnsExpected(int z, int x, int y, int az, int ax, int ay)
    {
        var ancestor = new TileId(z, x, y).AncestorAt(az);

        Assert.Equal(new TileId(az, ax, ay), ancestor);
    }

    [Fact]
    public void AncestorAt_MatchesRepeatedParent()
    {
        var id = new TileId(10, 512, 300);

        var viaParent = id;
        for (var i = 0; i < 4; i++)
        {
            viaParent = viaParent.Parent!.Value;
        }

        Assert.Equal(viaParent, id.AncestorAt(6));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(6)]  // Greater than the tile's own Z=5.
    public void AncestorAt_OutOfRange_Throws(int ancestorZoom)
    {
        var id = new TileId(5, 20, 13);

        // Treat a nonexistent ancestor as caller error instead of returning null.
        Assert.Throws<ArgumentOutOfRangeException>(() => id.AncestorAt(ancestorZoom));
    }

    [Fact]
    public void Equality_IgnoresNothing()
    {
        Assert.Equal(new TileId(2, 1, 1), new TileId(2, 1, 1));
        Assert.NotEqual(new TileId(2, 1, 1), new TileId(2, 1, 2));
        Assert.NotEqual(new TileId(2, 1, 1), new TileId(3, 1, 1));
    }

    [Fact]
    public void Equality_SameValue_SharesHashCode()
    {
        Assert.Equal(new TileId(7, 65, 42).GetHashCode(), new TileId(7, 65, 42).GetHashCode());
    }

    [Fact]
    public void ToString_MatchesUrlOrder()
    {
        Assert.Equal("14/14552/6451", new TileId(14, 14552, 6451).ToString());
    }
}
