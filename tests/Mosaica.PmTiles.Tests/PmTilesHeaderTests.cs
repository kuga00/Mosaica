using System.Buffers.Binary;
using Mosaica.Core.Sources;

namespace Mosaica.PmTiles.Tests;

public sealed class PmTilesHeaderTests
{
    [Fact]
    public void ValidHeaderParsesAndAllZeroBoundsMeanUnrestricted()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(2, 12)
            .AddTile(2, 1, 1, [1, 2, 3])
            .Build();

        var header = PmTilesHeader.Parse(archive);

        Assert.Equal(3, header.SpecVersion);
        Assert.Equal(PmTilesHeader.SerializedLength, header.RootDirectoryOffset);
        Assert.True(header.RootDirectoryLength > 0);
        Assert.Equal(2, header.MinZoom);
        Assert.Equal(12, header.MaxZoom);
        Assert.Equal(PmTilesCompression.None, header.InternalCompression);
        Assert.Equal(PmTilesCompression.None, header.TileCompression);
        Assert.Equal(PmTilesTileType.Mvt, header.TileType);
        Assert.Null(header.Bounds);
        Assert.Equal(0, header.MinLongitude);
        Assert.Equal(0, header.CenterLongitude);
    }

    [Fact]
    public void BoundsAndCenterAreDecodedInE7()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithBounds(122.5, 20.25, 154.75, 45.5)
            .AddTile(0, 0, 0, [1])
            .Build();

        var header = PmTilesHeader.Parse(archive);

        Assert.Equal(new GeoBounds(122.5, 20.25, 154.75, 45.5), header.Bounds);
        Assert.Equal(122.5, header.MinLongitude);
        Assert.Equal(20.25, header.MinLatitude);
    }

    [Theory]
    [InlineData("XMTiles")]
    [InlineData("PMXiles")]
    [InlineData("PMTlles")]
    [InlineData("PMTiXes")]
    [InlineData("PMTil es")]
    [InlineData("PMTilex")]
    [InlineData("PXTiles")]
    public void EachMagicPositionIsValidated(string magic)
    {
        var archive = new PmTilesArchiveBuilder()
            .WithMagic(magic)
            .AddTile(0, 0, 0, [1])
            .Build();

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(255)]
    public void OnlySpecVersion3IsAccepted(byte version)
    {
        var archive = new PmTilesArchiveBuilder()
            .WithSpecVersion(version)
            .AddTile(0, 0, 0, [1])
            .Build();

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(4, 1)]
    [InlineData(1, 4)]
    public void UnknownAndZstdCompressionAreRejected(byte internalValue, byte tileValue)
    {
        var builder = new PmTilesArchiveBuilder()
            .WithInternalCompression((PmTilesCompression)internalValue)
            .WithTileCompression((PmTilesCompression)tileValue)
            .AddTile(0, 0, 0, [1]);

        var archive = builder.Build();

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(6)]
    public void NonMvtTileTypesAreRejected(byte tileType)
    {
        var archive = new PmTilesArchiveBuilder()
            .WithTileType((PmTilesTileType)tileType)
            .AddTile(0, 0, 0, [1])
            .Build();

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Fact]
    public void InvalidZoomRangeIsRejected()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(10, 9)
            .AddTile(0, 0, 0, [1])
            .Build();

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Fact]
    public void MaxZoomAboveHilbertLimitIsRejected()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithZoomRange(0, 27)
            .AddTile(0, 0, 0, [1])
            .Build();

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Fact]
    public void RootDirectoryMustRemainInFirst16KiB()
    {
        var archive = new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build();
        BinaryPrimitives.WriteUInt64LittleEndian(archive.AsSpan(16), 16_258);

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Fact]
    public void TruncatedHeaderIsRejected()
    {
        var archive = new PmTilesArchiveBuilder()
            .AddTile(0, 0, 0, [1])
            .TruncateTo(PmTilesHeader.SerializedLength - 1)
            .Build();

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Fact]
    public void InvalidBoundsAreRejected()
    {
        var archive = new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build();
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(106), 91 * 10_000_000);

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Fact]
    public void ReversedLongitudeBoundsAreRejected()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithBounds(154.75, 20.25, 122.5, 45.5)
            .AddTile(0, 0, 0, [1])
            .Build();

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Fact]
    public void ReversedLatitudeBoundsAreRejected()
    {
        var archive = new PmTilesArchiveBuilder()
            .WithBounds(122.5, 20.25, 154.75, 45.5)
            .AddTile(0, 0, 0, [1])
            .Build();
        var south = BinaryPrimitives.ReadInt32LittleEndian(archive.AsSpan(106));
        var north = BinaryPrimitives.ReadInt32LittleEndian(archive.AsSpan(114));
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(106), north);
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(114), south);

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(255)]
    public void InvalidClusteredFlagsAreRejected(byte clustered)
    {
        var archive = new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build();
        archive[96] = clustered;

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(255)]
    public void UndefinedCompressionValuesAreRejected(byte compression)
    {
        var archive = new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build();
        archive[97] = compression;

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(255)]
    public void UndefinedTileCompressionValuesAreRejected(byte compression)
    {
        var archive = new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build();
        archive[98] = compression;

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(255)]
    public void NonMvtTileTypeValuesAreRejected(byte tileType)
    {
        var archive = new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build();
        archive[99] = tileType;

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Fact]
    public void InvalidCenterZoomIsRejected()
    {
        var archive = new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build();
        archive[118] = 27;

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Theory]
    [InlineData(119, 180_000_0001)]
    [InlineData(123, 900_000_001)]
    public void InvalidCenterCoordinatesAreRejected(int offset, int value)
    {
        var archive = new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build();
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(offset), value);

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Theory]
    [InlineData(8, 16)]
    [InlineData(24, 32)]
    [InlineData(40, 48)]
    [InlineData(56, 64)]
    public void SectionOffsetLengthOverflowIsRejected(int offsetField, int lengthField)
    {
        var archive = new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build();
        BinaryPrimitives.WriteUInt64LittleEndian(
            archive.AsSpan(offsetField), (ulong)long.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(archive.AsSpan(lengthField), 1);

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Theory]
    [InlineData(8, 16)]
    [InlineData(24, 32)]
    [InlineData(40, 48)]
    [InlineData(56, 64)]
    public void NonEmptySectionInsideHeaderIsRejected(int offsetField, int lengthField)
    {
        var archive = new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build();
        BinaryPrimitives.WriteUInt64LittleEndian(archive.AsSpan(offsetField), 126);
        BinaryPrimitives.WriteUInt64LittleEndian(archive.AsSpan(lengthField), 1);

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Theory]
    [InlineData(72, "addressed tile count")]
    [InlineData(80, "tile entry count")]
    [InlineData(88, "tile content count")]
    public void ArchiveCountsAboveInt64AreRejected(int fieldOffset, string fieldName)
    {
        var archive = new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build();
        BinaryPrimitives.WriteUInt64LittleEndian(archive.AsSpan(fieldOffset), MaxInt64PlusOne);

        var exception = Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
        Assert.Contains(fieldName, exception.Message);
    }

    [Fact]
    public void OffsetAboveInt64IsRejected()
    {
        var archive = new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build();
        BinaryPrimitives.WriteUInt64LittleEndian(archive.AsSpan(8), MaxInt64PlusOne);

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    [Fact]
    public void EmptyRootDirectoryIsRejected()
    {
        var archive = new PmTilesArchiveBuilder().AddTile(0, 0, 0, [1]).Build();
        BinaryPrimitives.WriteUInt64LittleEndian(archive.AsSpan(16), 0);

        Assert.Throws<PmTilesArchiveException>(() => PmTilesHeader.Parse(archive));
    }

    private const ulong MaxInt64PlusOne = (ulong)long.MaxValue + 1;
}
