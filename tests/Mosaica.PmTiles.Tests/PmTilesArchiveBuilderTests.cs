namespace Mosaica.PmTiles.Tests;

public sealed class PmTilesArchiveBuilderTests
{
    [Fact]
    public void BuilderIsDeterministic()
    {
        var first = CreateBuilder().Build();
        var second = CreateBuilder().Build();

        Assert.Equal(first, second);
    }

    [Fact]
    public void InternalAndTileCompressionAreIndependent()
    {
        var archive = CreateBuilder()
            .WithInternalCompression(PmTilesCompression.Gzip)
            .WithTileCompression(PmTilesCompression.Brotli)
            .Build();
        var header = PmTilesHeader.Parse(archive);

        Assert.Equal(PmTilesCompression.Gzip, header.InternalCompression);
        Assert.Equal(PmTilesCompression.Brotli, header.TileCompression);

        var rootCompressed = archive.AsSpan(
            checked((int)header.RootDirectoryOffset),
            checked((int)header.RootDirectoryLength));
        var root = PmTilesDirectory.Parse(
            PmTilesDecompressor.Decompress(
                rootCompressed, header.InternalCompression, PmTilesDecompressor.MaxDirectoryBytes));
        var tile = root.Find(PmTilesTileId.ToTileId(new Mosaica.Core.TileId(1, 0, 0)))!.Value;
        var tileCompressed = archive.AsSpan(
            checked((int)(header.TileDataOffset + tile.Offset)),
            checked((int)tile.Length));
        var tileBytes = PmTilesDecompressor.Decompress(
            tileCompressed, header.TileCompression, PmTilesDecompressor.MaxTileBytes);

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, tileBytes);
    }

    [Fact]
    public void InternalCompressionIsUsedForDirectoriesOnly()
    {
        var archive = CreateBuilder()
            .WithInternalCompression(PmTilesCompression.Gzip)
            .WithTileCompression(PmTilesCompression.None)
            .Build();
        var header = PmTilesHeader.Parse(archive);
        var rootCompressed = archive.AsSpan(
            checked((int)header.RootDirectoryOffset),
            checked((int)header.RootDirectoryLength));

        var root = PmTilesDirectory.Parse(
            PmTilesDecompressor.Decompress(
                rootCompressed, header.InternalCompression, PmTilesDecompressor.MaxDirectoryBytes));

        Assert.Equal(3, root.Count);
    }

    [Fact]
    public void TileCompressionIsUsedForTileContentsOnly()
    {
        var archive = CreateBuilder()
            .WithInternalCompression(PmTilesCompression.None)
            .WithTileCompression(PmTilesCompression.Gzip)
            .Build();
        var header = PmTilesHeader.Parse(archive);
        var root = PmTilesDirectory.Parse(
            PmTilesDecompressor.Decompress(
                archive.AsSpan(
                    checked((int)header.RootDirectoryOffset),
                    checked((int)header.RootDirectoryLength)),
                header.InternalCompression,
                PmTilesDecompressor.MaxDirectoryBytes));
        var entry = root.Entries[0];
        var tile = PmTilesDecompressor.Decompress(
            archive.AsSpan(
                checked((int)(header.TileDataOffset + entry.Offset)),
                checked((int)entry.Length)),
            header.TileCompression,
            PmTilesDecompressor.MaxTileBytes);

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, tile);
    }

    [Fact]
    public void ForceLeafDirectoriesProducesMultipleLeaves()
    {
        var archive = CreateBuilder().ForceLeafDirectories(2).Build();
        var header = PmTilesHeader.Parse(archive);

        Assert.True(header.LeafDirectoriesLength > 0);
        Assert.True(header.TileDataOffset > header.LeafDirectoriesOffset);
    }

    [Fact]
    public void TruncateToCanProduceAShortArchive()
    {
        var archive = CreateBuilder().TruncateTo(140).Build();

        Assert.Equal(140, archive.Length);
        Assert.NotNull(PmTilesHeader.Parse(archive));
    }

    private static PmTilesArchiveBuilder CreateBuilder() => new PmTilesArchiveBuilder()
        .WithZoomRange(0, 4)
        .AddTile(1, 0, 0, [1, 2, 3, 4])
        .AddTile(1, 0, 1, [5, 6])
        .AddTile(1, 1, 1, [7, 8, 9]);
}
