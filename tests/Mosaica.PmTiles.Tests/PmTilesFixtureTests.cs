using System.Security.Cryptography;
using Mosaica.Core;

namespace Mosaica.PmTiles.Tests;

public sealed class PmTilesFixtureTests
{
    [Fact]
    public void SyntheticCliFixtureMatchesIndependentHeaderRootLeafAndTileValues()
    {
        var archive = ReadFixture();

        Assert.Equal(
            "002fdf6b79fe985ce2e8a060454aae1d07ab93cda64fb4a65680d777289c41e8",
            Sha256(archive));

        var header = PmTilesHeader.Parse(archive);

        Assert.Equal(127, header.RootDirectoryOffset);
        Assert.Equal(42, header.RootDirectoryLength);
        Assert.Equal(169, header.JsonMetadataOffset);
        Assert.Equal(98, header.JsonMetadataLength);
        Assert.Equal(267, header.LeafDirectoriesOffset);
        Assert.Equal(17_022, header.LeafDirectoriesLength);
        Assert.Equal(17_289, header.TileDataOffset);
        Assert.Equal(40, header.TileDataLength);
        Assert.Equal(7_000, header.NumAddressedTiles);
        Assert.Equal(7_000, header.NumTileEntries);
        Assert.Equal(1, header.NumTileContents);
        Assert.True(header.Clustered);
        Assert.Equal(PmTilesCompression.Gzip, header.InternalCompression);
        Assert.Equal(PmTilesCompression.Gzip, header.TileCompression);
        Assert.Equal(PmTilesTileType.Mvt, header.TileType);
        Assert.Equal(14, header.MinZoom);
        Assert.Equal(14, header.MaxZoom);
        Assert.Equal(-180, header.MinLongitude);
        Assert.Equal(-85, header.MinLatitude);
        Assert.Equal(180, header.MaxLongitude);
        Assert.Equal(85, header.MaxLatitude);
        Assert.Equal(14, header.CenterZoom);
        Assert.Equal(0, header.CenterLongitude);
        Assert.Equal(0, header.CenterLatitude);

        var rootBytes = PmTilesDecompressor.Decompress(
            archive.AsSpan(
                checked((int)header.RootDirectoryOffset),
                checked((int)header.RootDirectoryLength)),
            header.InternalCompression,
            PmTilesDecompressor.MaxDirectoryBytes);
        var root = PmTilesDirectory.Parse(rootBytes);

        Assert.Equal(2, root.Count);
        Assert.True(root.Entries[0].IsLeaf);
        Assert.True(root.Entries[1].IsLeaf);
        Assert.Equal(89_538_112, root.Entries[0].TileId);
        Assert.Equal(9_955, root.Entries[0].Length);
        Assert.Equal(0, root.Entries[0].Offset);
        Assert.Equal(248_117_236, root.Entries[1].TileId);
        Assert.Equal(7_067, root.Entries[1].Length);
        Assert.Equal(9_955, root.Entries[1].Offset);

        var firstPointer = root.Entries[0];
        var leafStart = checked((int)(header.LeafDirectoriesOffset + firstPointer.Offset));
        var leafBytes = PmTilesDecompressor.Decompress(
            archive.AsSpan(leafStart, checked((int)firstPointer.Length)),
            header.InternalCompression,
            PmTilesDecompressor.MaxDirectoryBytes);
        var leaf = PmTilesDirectory.Parse(leafBytes);

        Assert.Equal(4_096, leaf.Count);
        var firstTile = leaf.Find(89_538_112);
        Assert.True(firstTile.HasValue);
        Assert.False(firstTile.Value.IsLeaf);
        Assert.Equal(89_538_112, firstTile.Value.TileId);
        Assert.Equal(0, firstTile.Value.Offset);
        Assert.Equal(40, firstTile.Value.Length);
        Assert.Equal(1, firstTile.Value.RunLength);

        var storedTile = archive.AsSpan(
            checked((int)(header.TileDataOffset + firstTile.Value.Offset)),
            checked((int)firstTile.Value.Length));
        Assert.Equal(
            "9db5f65fc0619173d6e27568abee66fffbbbeac0133bda8198325cce903a8338",
            Sha256(storedTile));

        var tile = PmTilesDecompressor.Decompress(
            storedTile,
            header.TileCompression,
            PmTilesDecompressor.MaxTileBytes);
        Assert.Equal(16, tile.Length);
        Assert.Equal(
            "c41c0d205d2e9c49713832e24a2b9c348bb4116ceea60df3d8d4c30a528ff2b9",
            Sha256(tile));
    }

    private static byte[] ReadFixture()
    {
        var assembly = typeof(PmTilesFixtureTests).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .Single(name => name.EndsWith(
                ".Fixtures.mosaica-synthetic-leaf.pmtiles",
                StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("The PMTiles fixture resource is missing.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static string Sha256(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
