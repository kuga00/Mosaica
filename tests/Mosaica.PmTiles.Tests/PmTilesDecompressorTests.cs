using System.IO.Compression;
using System.Text;

namespace Mosaica.PmTiles.Tests;

public sealed class PmTilesDecompressorTests
{
    [Fact]
    public void NoneReturnsAnIndependentCopy()
    {
        var source = new byte[] { 1, 2, 3 };

        var result = PmTilesDecompressor.Decompress(
            source, PmTilesCompression.None, PmTilesDecompressor.MaxTileBytes);
        result[0] = 9;

        Assert.Equal(1, source[0]);
    }

    [Theory]
    [InlineData(PmTilesCompression.Gzip)]
    [InlineData(PmTilesCompression.Brotli)]
    public void StandardCompressionRoundTrips(object compressionValue)
    {
        var compression = (PmTilesCompression)compressionValue;
        var source = Encoding.UTF8.GetBytes(new string('a', 100_000));
        var compressed = Compress(source, compression);

        var result = PmTilesDecompressor.Decompress(
            compressed, compression, PmTilesDecompressor.MaxTileBytes);

        Assert.Equal(source, result);
    }

    [Fact]
    public void DecompressedLimitStopsBombBeforeReturningBytes()
    {
        var source = Encoding.UTF8.GetBytes(new string('x', 100_000));
        var compressed = Compress(source, PmTilesCompression.Gzip);

        Assert.Throws<PmTilesArchiveException>(() =>
            PmTilesDecompressor.Decompress(compressed, PmTilesCompression.Gzip, 1024));
    }

    [Fact]
    public void CompressedLimitIsChecked()
    {
        var source = new byte[PmTilesDecompressor.MaxCompressedBytes + 1];

        Assert.Throws<PmTilesArchiveException>(() =>
            PmTilesDecompressor.Decompress(source, PmTilesCompression.None, PmTilesDecompressor.MaxTileBytes));
    }

    [Fact]
    public void BrokenGzipIsRejected()
    {
        Assert.Throws<PmTilesArchiveException>(() =>
            PmTilesDecompressor.Decompress([0x1f, 0x8b, 0], PmTilesCompression.Gzip, 1024));
    }

    [Fact]
    public void TruncatedBrotliIsRejected()
    {
        var compressed = Compress(Encoding.UTF8.GetBytes("brotli payload"), PmTilesCompression.Brotli);

        Assert.Throws<PmTilesArchiveException>(() =>
            PmTilesDecompressor.Decompress(compressed[..^1], PmTilesCompression.Brotli, 1024));
    }

    [Fact]
    public void InvalidBrotliIsRejected()
    {
        Assert.Throws<PmTilesArchiveException>(() =>
            PmTilesDecompressor.Decompress([0xff, 0xff, 0xff], PmTilesCompression.Brotli, 1024));
    }

    [Theory]
    [InlineData(PmTilesCompression.Unknown)]
    [InlineData(PmTilesCompression.Zstd)]
    public void UnsupportedCompressionIsRejected(object compressionValue)
    {
        var compression = (PmTilesCompression)compressionValue;
        Assert.Throws<NotSupportedException>(() =>
            PmTilesDecompressor.Decompress([1], compression, 1024));
    }

    private static byte[] Compress(byte[] source, PmTilesCompression compression)
    {
        using var output = new MemoryStream();
        using (var encoder = compression == PmTilesCompression.Gzip
                   ? (Stream)new GZipStream(output, CompressionMode.Compress, leaveOpen: true)
                   : new BrotliStream(output, CompressionMode.Compress, leaveOpen: true))
        {
            encoder.Write(source);
        }

        return output.ToArray();
    }
}
