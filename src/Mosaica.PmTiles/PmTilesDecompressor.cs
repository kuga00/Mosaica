using System.Buffers;
using System.IO.Compression;

namespace Mosaica.PmTiles;

internal static class PmTilesDecompressor
{
    internal const int MaxCompressedBytes = 8 * 1024 * 1024;
    internal const int MaxDirectoryBytes = 16 * 1024 * 1024;
    internal const int MaxTileBytes = 8 * 1024 * 1024;

    internal static byte[] Decompress(
        ReadOnlySpan<byte> compressed,
        PmTilesCompression compression,
        int maxOutputBytes) =>
        Decompress(compressed, compression, maxOutputBytes, MaxCompressedBytes);

    internal static byte[] Decompress(
        ReadOnlySpan<byte> compressed,
        PmTilesCompression compression,
        int maxOutputBytes,
        int maxCompressedBytes)
    {
        if (maxOutputBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutputBytes));
        }

        if (maxCompressedBytes <= 0 || maxCompressedBytes > MaxCompressedBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCompressedBytes));
        }

        if (compressed.Length > maxCompressedBytes)
        {
            throw new PmTilesArchiveException(
                $"The compressed PMTiles section exceeds {maxCompressedBytes} bytes.");
        }

        if (compression == PmTilesCompression.None)
        {
            if (compressed.Length > maxOutputBytes)
            {
                throw new PmTilesArchiveException("The PMTiles section exceeds its decompressed size limit.");
            }

            return compressed.ToArray();
        }

        if (compression is not PmTilesCompression.Gzip and not PmTilesCompression.Brotli)
        {
            throw new NotSupportedException($"Compression '{compression}' is not supported.");
        }

        if (compression == PmTilesCompression.Brotli)
        {
            return DecompressBrotli(compressed, maxOutputBytes);
        }

        if (compression == PmTilesCompression.Gzip && compressed.Length < 18)
        {
            throw new PmTilesArchiveException("The gzip PMTiles section is truncated.");
        }

        var compressedCopy = compressed.ToArray();
        var output = ArrayPool<byte>.Shared.Rent(checked(maxOutputBytes + 1));
        try
        {
            using var input = new MemoryStream(compressedCopy, writable: false);
            using var decoder = compression == PmTilesCompression.Gzip
                ? (Stream)new GZipStream(input, CompressionMode.Decompress, leaveOpen: false)
                : new BrotliStream(input, CompressionMode.Decompress, leaveOpen: false);

            var total = 0;
            while (total < output.Length)
            {
                var read = decoder.Read(output, total, output.Length - total);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            if (total > maxOutputBytes)
            {
                throw new PmTilesArchiveException(
                    "The decompressed PMTiles section exceeds its size limit.");
            }

            return output.AsSpan(0, total).ToArray();
        }
        catch (PmTilesArchiveException)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            throw new PmTilesArchiveException("The PMTiles compressed section is invalid.", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new PmTilesArchiveException("The PMTiles compressed section is invalid.", ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(output);
        }
    }

    private static byte[] DecompressBrotli(ReadOnlySpan<byte> compressed, int maxOutputBytes)
    {
        var output = ArrayPool<byte>.Shared.Rent(checked(maxOutputBytes + 1));
        try
        {
            if (!BrotliDecoder.TryDecompress(
                    compressed,
                    output.AsSpan(0, maxOutputBytes + 1),
                    out var total))
            {
                throw new PmTilesArchiveException(
                    "The PMTiles Brotli section is invalid or exceeds its size limit.");
            }

            if (total > maxOutputBytes)
            {
                throw new PmTilesArchiveException(
                    "The decompressed PMTiles section exceeds its size limit.");
            }

            return output.AsSpan(0, total).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(output);
        }
    }
}
