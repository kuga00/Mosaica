using System.Buffers.Binary;
using System.IO.Compression;

namespace Mosaica.Rendering;

internal sealed class SpritePngDecodeException : Exception
{
    internal SpritePngDecodeException(string message) : base(message) { }
    internal SpritePngDecodeException(string message, Exception inner) : base(message, inner) { }
}

internal sealed class SpritePngDecoderOptions
{
    internal const int DefaultMaxEncodedBytes = SpriteAssetManagerOptions.DefaultPngBytes;
    internal const int DefaultMaxWidth = 4096;
    internal const int DefaultMaxHeight = 4096;
    internal const long DefaultMaxDecodedPixels = 4L * 1024 * 1024;
    internal const long DefaultMaxDecodedBytes = 16L * 1024 * 1024;
    internal const long DefaultMaxSliceBytes = 16L * 1024 * 1024;
    internal static SpritePngDecoderOptions Default { get; } = new();

    internal int MaxEncodedBytes { get; init; } = SpriteAssetManagerOptions.DefaultPngBytes;
    internal int MaxWidth { get; init; } = 4096;
    internal int MaxHeight { get; init; } = 4096;
    internal long MaxDecodedPixels { get; init; } = 4L * 1024 * 1024;
    internal long MaxDecodedBytes { get; init; } = 16L * 1024 * 1024;
    internal long MaxSliceBytes { get; init; } = 16L * 1024 * 1024;
    internal Func<ReadOnlyMemory<byte>, Stream>? CreateInflatedStreamForTesting { get; init; }
    internal Action<long>? InflatedBytesReadObserver { get; init; }

    internal static SpritePngDecoderOptions Create(
        int maxEncodedBytes = SpriteAssetManagerOptions.DefaultPngBytes,
        int maxWidth = 4096,
        int maxHeight = 4096,
        long maxDecodedPixels = 4L * 1024 * 1024,
        long maxDecodedBytes = 16L * 1024 * 1024,
        long maxSliceBytes = 16L * 1024 * 1024,
        Func<ReadOnlyMemory<byte>, Stream>? createInflatedStreamForTesting = null,
        Action<long>? inflatedBytesReadObserver = null)
    {
        if (maxEncodedBytes <= 0 || maxWidth <= 0 || maxHeight <= 0 || maxDecodedPixels <= 0 || maxDecodedBytes <= 0 || maxSliceBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEncodedBytes));
        return new SpritePngDecoderOptions
        {
            MaxEncodedBytes = maxEncodedBytes,
            MaxWidth = maxWidth,
            MaxHeight = maxHeight,
            MaxDecodedPixels = maxDecodedPixels,
            MaxDecodedBytes = maxDecodedBytes,
            MaxSliceBytes = maxSliceBytes,
            CreateInflatedStreamForTesting = createInflatedStreamForTesting,
            InflatedBytesReadObserver = inflatedBytesReadObserver,
        };
    }
}

internal sealed class SpriteDecodedPng
{
    internal SpriteDecodedPng(int width, int height, byte[] premultipliedRgba)
    {
        Width = width;
        Height = height;
        PremultipliedRgba = premultipliedRgba;
    }

    internal int Width { get; }
    internal int Height { get; }
    internal ReadOnlyMemory<byte> PremultipliedRgba { get; }
    internal ReadOnlyMemory<byte> Pixels => PremultipliedRgba;
}

internal sealed class SpritePngDecoder
{
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    internal SpriteDecodedPng Decode(ReadOnlyMemory<byte> png, SpritePngDecoderOptions? options = null)
    {
        options ??= SpritePngDecoderOptions.Default;
        if (png.Length > options.MaxEncodedBytes)
            throw new SpritePngDecodeException("The PNG exceeds the encoded byte limit.");
        var bytes = png.Span;
        if (bytes.Length < Signature.Length || !bytes[..Signature.Length].SequenceEqual(Signature))
            throw new SpritePngDecodeException("Invalid PNG signature.");

        var offset = Signature.Length;
        var seenIhdr = false;
        var seenIdat = false;
        var idatEnded = false;
        var seenIend = false;
        var width = 0;
        var height = 0;
        var channels = 0;
        using var compressed = new MemoryStream();

        while (offset < bytes.Length)
        {
            if (bytes.Length - offset < 12) throw new SpritePngDecodeException("Truncated PNG chunk.");
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4));
            offset += 4;
            if (length > int.MaxValue || length > bytes.Length - offset - 8)
                throw new SpritePngDecodeException("PNG chunk length is invalid.");
            var type = bytes.Slice(offset, 4);
            offset += 4;
            if (!type.ToArray().All(static value => (value is >= (byte)'A' and <= (byte)'Z') || (value is >= (byte)'a' and <= (byte)'z')))
                throw new SpritePngDecodeException("PNG chunk type is invalid.");
            var data = bytes.Slice(offset, checked((int)length));
            offset += checked((int)length);
            var expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4));
            offset += 4;
            if (ComputeCrc(type, data) != expectedCrc)
                throw new SpritePngDecodeException("PNG chunk CRC mismatch.");

            if (type.SequenceEqual("IHDR"u8))
            {
                if (seenIhdr || seenIdat || length != 13) throw new SpritePngDecodeException("PNG IHDR is invalid.");
                seenIhdr = true;
                var encodedWidth = BinaryPrimitives.ReadUInt32BigEndian(data[..4]);
                var encodedHeight = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
                if (encodedWidth > int.MaxValue || encodedHeight > int.MaxValue)
                    throw new SpritePngDecodeException("PNG dimensions exceed the integer limit.");
                width = (int)encodedWidth;
                height = (int)encodedHeight;
                var bitDepth = data[8];
                var colorType = data[9];
                var compressionMethod = data[10];
                var filterMethod = data[11];
                var interlace = data[12];
                if (width <= 0 || height <= 0 || width > options.MaxWidth || height > options.MaxHeight
                    || (long)width * height > options.MaxDecodedPixels
                    || bitDepth != 8 || (colorType is not 2 and not 6)
                    || compressionMethod != 0 || filterMethod != 0 || interlace != 0)
                    throw new SpritePngDecodeException("PNG image profile is not supported.");
                channels = colorType == 6 ? 4 : 3;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (!seenIhdr || idatEnded) throw new SpritePngDecodeException("PNG IDAT ordering is invalid.");
                seenIdat = true;
                compressed.Write(data);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                if (!seenIhdr || !seenIdat || seenIend || length != 0) throw new SpritePngDecodeException("PNG IEND is invalid.");
                seenIend = true;
                if (offset != bytes.Length) throw new SpritePngDecodeException("Trailing bytes follow PNG IEND.");
            }
            else
            {
                if (!seenIhdr)
                    throw new SpritePngDecodeException("PNG IHDR must be the first chunk.");
                var critical = (type[0] & 0x20) == 0;
                if (critical || type.SequenceEqual("PLTE"u8))
                    throw new SpritePngDecodeException("The PNG contains an unsupported critical chunk.");
                if (seenIdat) idatEnded = true;
            }

            // A non-IDAT chunk after IDAT ends the contiguous IDAT run. A later
            // IDAT is rejected above; IEND is the one permitted terminal chunk.
            if (seenIdat && !type.SequenceEqual("IDAT"u8) && !type.SequenceEqual("IEND"u8))
                idatEnded = true;
            if (seenIend) break;
        }

        if (!seenIhdr || !seenIdat || !seenIend)
            throw new SpritePngDecodeException("PNG is missing IHDR, IDAT, or IEND.");

        var rowBytes = checked(width * channels);
        var expectedInflated = checked((rowBytes + 1L) * height);
        if (expectedInflated > int.MaxValue)
            throw new SpritePngDecodeException("PNG scanline size is too large.");
        var outputLength = checked((long)width * height * 4);
        if (outputLength > options.MaxDecodedBytes)
            throw new SpritePngDecodeException("PNG decoded bytes exceed the limit.");

        byte[] rgba;
        try
        {
            using var source = options.CreateInflatedStreamForTesting is not null
                ? options.CreateInflatedStreamForTesting(compressed.ToArray())
                : new ZLibStream(new MemoryStream(compressed.ToArray(), writable: false), CompressionMode.Decompress);
            rgba = DecodeScanlines(source, width, height, channels, (int)expectedInflated, options, (int)outputLength);
        }
        catch (SpritePngDecodeException)
        {
            throw;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or OverflowException)
        {
            throw new SpritePngDecodeException("PNG zlib stream is invalid.", exception);
        }
        return new SpriteDecodedPng(width, height, rgba);
    }

    private static byte[] DecodeScanlines(
        Stream source,
        int width,
        int height,
        int channels,
        int expectedInflated,
        SpritePngDecoderOptions options,
        int outputLength)
    {
        var previous = new byte[width * channels];
        var current = new byte[width * channels];
        var output = new byte[outputLength];
        var consumed = 0L;
        var outputOffset = 0;
        for (var y = 0; y < height; y++)
        {
            var filter = ReadExact(source, 1, expectedInflated, options, ref consumed)[0];
            if (filter > 4) throw new SpritePngDecodeException("PNG filter type is invalid.");
            var filtered = ReadExact(source, current.Length, expectedInflated, options, ref consumed);
            Unfilter(filter, filtered, previous, current, channels);
            for (var x = 0; x < width; x++)
            {
                var sourceOffset = x * channels;
                var targetOffset = outputOffset + x * 4;
                var r = current[sourceOffset];
                var g = current[sourceOffset + 1];
                var b = current[sourceOffset + 2];
                var a = channels == 4 ? current[sourceOffset + 3] : (byte)255;
                output[targetOffset] = Premultiply(r, a);
                output[targetOffset + 1] = Premultiply(g, a);
                output[targetOffset + 2] = Premultiply(b, a);
                output[targetOffset + 3] = a;
            }
            (previous, current) = (current, previous);
            outputOffset += width * 4;
        }

        // Probe exactly one byte past the expected output. This both rejects
        // decompression bombs and avoids materialising an unbounded tail.
        var extra = source.ReadByte();
        if (extra >= 0)
        {
            consumed++;
            options.InflatedBytesReadObserver?.Invoke(consumed);
            throw new SpritePngDecodeException("PNG zlib stream has trailing decompressed bytes.");
        }
        if (consumed != expectedInflated)
            throw new SpritePngDecodeException("PNG inflated length is invalid.");
        options.InflatedBytesReadObserver?.Invoke(consumed);
        return output;
    }

    private static byte[] ReadExact(Stream source, int count, int expectedInflated, SpritePngDecoderOptions options, ref long consumed)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = source.Read(buffer, offset, count - offset);
            if (read <= 0) throw new SpritePngDecodeException("PNG zlib stream ended early.");
            offset += read;
            consumed += read;
            options.InflatedBytesReadObserver?.Invoke(consumed);
            if (consumed > expectedInflated)
                throw new SpritePngDecodeException("PNG inflated output is too large.");
        }
        return buffer;
    }

    private static void Unfilter(byte filter, byte[] filtered, byte[] previous, byte[] current, int bpp)
    {
        for (var i = 0; i < filtered.Length; i++)
        {
            var left = i >= bpp ? current[i - bpp] : (byte)0;
            var up = previous[i];
            var upperLeft = i >= bpp ? previous[i - bpp] : (byte)0;
            current[i] = filter switch
            {
                0 => filtered[i],
                1 => (byte)(filtered[i] + left),
                2 => (byte)(filtered[i] + up),
                3 => (byte)(filtered[i] + ((left + up) / 2)),
                4 => (byte)(filtered[i] + Paeth(left, up, upperLeft)),
                _ => throw new SpritePngDecodeException("PNG filter type is invalid."),
            };
        }
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static byte Premultiply(byte value, byte alpha) =>
        alpha == 0 ? (byte)0 : alpha == 255 ? value : checked((byte)((value * alpha + 127) / 255));

    private static uint ComputeCrc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var value in type) crc = UpdateCrc(crc, value);
        foreach (var value in data) crc = UpdateCrc(crc, value);
        return ~crc;
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= value;
        for (var bit = 0; bit < 8; bit++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        return crc;
    }
}
