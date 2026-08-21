using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Mosaica.Rendering.Tests;

public sealed class SpritePngDecoderTests
{
    [Fact]
    public void A5_DecodesRgbaAndPremultipliesWithRoundToNearest()
    {
        var png = Png(2, 1, 6, [0, 0, 0, 0, 0, 100, 50, 25, 128]);
        var image = new SpritePngDecoder().Decode(png);
        Assert.Equal(2, image.Width);
        Assert.Equal(1, image.Height);
        Assert.Equal([0, 0, 0, 0, 50, 25, 13, 128], image.PremultipliedRgba.ToArray());
    }

    [Fact]
    public void A5_DecodesRgbWithOpaqueAlpha()
    {
        var png = Png(1, 1, 2, [0, 12, 34, 56]);
        var image = new SpritePngDecoder().Decode(png);
        Assert.Equal([12, 34, 56, 255], image.PremultipliedRgba.ToArray());
    }

    [Fact]
    public void A5_SplitsIdatAndSkipsAncillaryOutsideIdatRun()
    {
        var raw = new byte[] { 0, 1, 2, 3, 255 };
        var compressed = Compress(raw);
        var png = PngWithChunks(1, 1, 6,
            ("tEXt", Encoding.UTF8.GetBytes("before")),
            ("IDAT", compressed[..1]),
            ("IDAT", compressed[1..]),
            ("tEXt", Encoding.UTF8.GetBytes("after")));
        Assert.Equal([1, 2, 3, 255], new SpritePngDecoder().Decode(png).PremultipliedRgba.ToArray());
    }

    [Fact]
    public void A5_MultiPixelMultiRowPredictorsAndPremultiplyBoundariesAreDecoded()
    {
        var pixels = new byte[]
        {
            200, 100, 50, 0,
            100, 200, 50, 1,
            1, 2, 3, 127,
            4, 5, 6, 128,
            7, 8, 9, 254,
            10, 11, 12, 255,
        };
        var expected = new byte[pixels.Length];
        for (var pixel = 0; pixel < pixels.Length / 4; pixel++)
        {
            var source = pixel * 4;
            var target = source;
            var alpha = pixels[source + 3];
            expected[target] = Premultiply(pixels[source], alpha);
            expected[target + 1] = Premultiply(pixels[source + 1], alpha);
            expected[target + 2] = Premultiply(pixels[source + 2], alpha);
            expected[target + 3] = alpha;
        }

        for (byte filter = 1; filter <= 4; filter++)
        {
            var filtered = EncodeFilteredRows(pixels, width: 3, height: 2, channels: 4, filter);
            Assert.Equal(expected, new SpritePngDecoder().Decode(Png(3, 2, 6, filtered)).PremultipliedRgba.ToArray());
        }
    }

    [Fact]
    public void A6_CrcSignatureOrderingAndProfilesAreStrict()
    {
        var valid = Png(1, 1, 6, [0, 1, 2, 3, 255]);
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(valid[..^1]));

        var badCrc = valid.ToArray();
        var idat = Encoding.ASCII.GetBytes("IDAT");
        var idatType = valid.AsSpan().IndexOf(idat);
        var idatLength = BinaryPrimitives.ReadUInt32BigEndian(valid.AsSpan(idatType - 4, 4));
        badCrc[idatType + 4 + (int)idatLength] ^= 1;
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(badCrc));

        var trailing = valid.Concat(new byte[] { 0 }).ToArray();
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(trailing));

        var palette = Png(1, 1, 3, [0, 0, 0, 0]);
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(palette));
        var plte = PngWithChunks(1, 1, 6, ("PLTE", new byte[] { 1, 2, 3 }));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(plte));
        var unknownCritical = PngWithChunks(1, 1, 6, ("ABCD", new byte[] { 1, 2, 3 }));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(unknownCritical));
    }

    [Fact]
    public void A6_IdatMissingOrNonContiguousAndChunkLengthsAreRejected()
    {
        var noIdat = PngWithChunks(1, 1, 6, ("tEXt", [1]));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(noIdat));
        var compressed = Compress([0, 1, 2, 3, 255]);
        var nonContiguous = PngWithChunks(1, 1, 6,
            ("IDAT", compressed[..1]), ("tEXt", [1]), ("IDAT", compressed[1..]));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(nonContiguous));

        var malformedIhdr = PngWithChunks(1, 1, 6, ("IHDR", new byte[12]));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(malformedIhdr));
    }

    [Fact]
    public void A6_IhdrIendOrderingMultiplicityAndProfileBoundariesAreIndependent()
    {
        var valid = Png(1, 1, 6, [0, 1, 2, 3, 255]);
        var ihdr = ChunkData(valid, "IHDR");
        var idat = ChunkData(valid, "IDAT");
        var iend = ChunkData(valid, "IEND");
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(
            RawPng(("tEXt", [1]), ("IHDR", ihdr), ("IDAT", idat), ("IEND", []))));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(
            RawPng(("IHDR", ihdr), ("IHDR", ihdr), ("IDAT", idat), ("IEND", []))));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(
            RawPng(("IHDR", ihdr), ("IDAT", idat))));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(
            RawPng(("IHDR", ihdr), ("IDAT", idat), ("IEND", [1]))));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(
            RawPng(("IHDR", ihdr), ("IDAT", idat), ("IEND", []), ("IEND", []))));

        var ihdrOffset = 8 + 4 + 4;
        var grayscale = valid.ToArray();
        grayscale[ihdrOffset + 9] = 0; // IHDR color type, not bit depth.
        RewriteCrc(grayscale, ihdrOffset - 8, 13);
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(grayscale));

        var sixteenBit = valid.ToArray();
        sixteenBit[ihdrOffset + 8] = 16; // IHDR bit depth is independently invalid.
        RewriteCrc(sixteenBit, ihdrOffset - 8, 13);
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(sixteenBit));

        var interlaced = valid.ToArray();
        interlaced[ihdrOffset + 12] = 1;
        RewriteCrc(interlaced, ihdrOffset - 8, 13);
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(interlaced));
    }

    [Fact]
    public void A6_DimensionAreaAndEncodedLimitsAcceptExactAndRejectPlusOne()
    {
        var png = Png(2, 1, 6, [0, 1, 2, 3, 255, 4, 5, 6, 255]);
        Assert.NotNull(new SpritePngDecoder().Decode(png, SpritePngDecoderOptions.Create(
            maxWidth: 2, maxHeight: 1, maxDecodedPixels: 2, maxDecodedBytes: 8, maxEncodedBytes: png.Length)));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(png,
            SpritePngDecoderOptions.Create(maxWidth: 1)));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(png,
            SpritePngDecoderOptions.Create(maxDecodedPixels: 1)));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(png,
            SpritePngDecoderOptions.Create(maxEncodedBytes: png.Length - 1)));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(png,
            SpritePngDecoderOptions.Create(maxDecodedPixels: 1)));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(png,
            SpritePngDecoderOptions.Create(maxDecodedBytes: 7)));

        var heightPng = Png(1, 2, 6, [0, 1, 2, 3, 255, 0, 4, 5, 6, 255]);
        Assert.NotNull(new SpritePngDecoder().Decode(heightPng,
            SpritePngDecoderOptions.Create(maxHeight: 2, maxDecodedPixels: 2)));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(heightPng,
            SpritePngDecoderOptions.Create(maxHeight: 1)));
    }

    [Fact]
    public void A6_ZlibShortAndAncillaryBeforeAfterIdatAreCovered()
    {
        var compressed = Compress([0, 1, 2, 3, 255]);
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(
            PngWithChunks(1, 1, 6, ("IDAT", compressed[..1]))));
        var valid = PngWithChunks(1, 1, 6,
            ("tEXt", Encoding.UTF8.GetBytes("before")),
            ("IDAT", compressed),
            ("tEXt", Encoding.UTF8.GetBytes("after")));
        Assert.Equal([1, 2, 3, 255], new SpritePngDecoder().Decode(valid).PremultipliedRgba.ToArray());
    }

    [Fact]
    public void A6_ZeroLengthIdatIsAcceptedWhenTheCombinedStreamIsValid()
    {
        var compressed = Compress([0, 1, 2, 3, 255]);
        var png = PngWithChunks(1, 1, 6, ("IDAT", []), ("IDAT", compressed));
        Assert.Equal([1, 2, 3, 255], new SpritePngDecoder().Decode(png).PremultipliedRgba.ToArray());
    }

    [Fact]
    public void A6_FilterTypesAndInflatedTailSeamAreBounded()
    {
        // A one-pixel row has identical filter reconstruction for all filters.
        for (byte filter = 0; filter <= 4; filter++)
        {
            var png = Png(1, 1, 6, [filter, 10, 20, 30, 255]);
            Assert.Equal([10, 20, 30, 255], new SpritePngDecoder().Decode(png).PremultipliedRgba.ToArray());
        }

        var raw = new byte[] { 0, 10, 20, 30, 255 };
        var seen = new List<long>();
        var options = SpritePngDecoderOptions.Create(
            createInflatedStreamForTesting: _ => new MemoryStream(raw.Concat(new byte[1024]).ToArray()),
            inflatedBytesReadObserver: seen.Add);
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(Png(1, 1, 6, raw), options));
        Assert.True(seen.Count > 0);
        Assert.All(seen, value => Assert.InRange(value, 0, 6));
    }

    [Fact]
    public void A6_DimensionAndDecodedByteLimitsAreEnforced()
    {
        var png = Png(2, 1, 6, [0, 1, 2, 3, 255, 4, 5, 6, 7, 128]);
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(
            png, SpritePngDecoderOptions.Create(maxWidth: 1)));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(
            png, SpritePngDecoderOptions.Create(maxDecodedPixels: 1)));
        Assert.Throws<SpritePngDecodeException>(() => new SpritePngDecoder().Decode(
            png, SpritePngDecoderOptions.Create(maxDecodedBytes: 4)));
    }

    private static byte[] Png(int width, int height, byte colorType, byte[] raw)
    {
        var compressed = Compress(raw);
        return PngWithChunks(width, height, colorType, ("IDAT", compressed));
    }

    private static byte[] PngWithChunks(int width, int height, byte colorType, params (string Type, byte[] Data)[] chunks)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)height);
        ihdr[8] = 8;
        ihdr[9] = colorType;
        WriteChunk(output, "IHDR", ihdr);
        foreach (var chunk in chunks) WriteChunk(output, chunk.Type, chunk.Data);
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static byte[] Compress(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw);
        return output.ToArray();
    }

    private static byte[] EncodeFilteredRows(byte[] pixels, int width, int height, int channels, byte filter)
    {
        var rowBytes = width * channels;
        var raw = new byte[(rowBytes + 1) * height];
        var previous = new byte[rowBytes];
        for (var row = 0; row < height; row++)
        {
            var rowStart = row * rowBytes;
            var output = row * (rowBytes + 1);
            raw[output] = filter;
            for (var index = 0; index < rowBytes; index++)
            {
                var left = index >= channels ? pixels[rowStart + index - channels] : (byte)0;
                var up = previous[index];
                var upperLeft = index >= channels ? previous[index - channels] : (byte)0;
                var predictor = filter switch
                {
                    1 => left,
                    2 => up,
                    3 => (byte)((left + up) / 2),
                    4 => Paeth(left, up, upperLeft),
                    _ => (byte)0,
                };
                raw[output + 1 + index] = (byte)(pixels[rowStart + index] - predictor);
            }
            pixels.AsSpan(rowStart, rowBytes).CopyTo(previous);
        }
        return raw;
    }

    private static byte Premultiply(byte value, byte alpha) =>
        alpha == 0 ? (byte)0 : alpha == 255 ? value : (byte)((value * alpha + 127) / 255);

    private static byte Paeth(byte a, byte b, byte c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static byte[] RawPng(params (string Type, byte[] Data)[] chunks)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        foreach (var chunk in chunks) WriteChunk(output, chunk.Type, chunk.Data);
        return output.ToArray();
    }

    private static byte[] ChunkData(byte[] png, string wanted)
    {
        var offset = 8;
        while (offset < png.Length)
        {
            var length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset, 4)));
            var type = Encoding.ASCII.GetString(png, offset + 4, 4);
            if (type == wanted) return png.AsSpan(offset + 8, length).ToArray();
            offset += 12 + length;
        }
        throw new InvalidOperationException($"Missing chunk {wanted}.");
    }

    private static void RewriteCrc(byte[] png, int chunkOffset, int dataLength)
    {
        var type = png.AsSpan(chunkOffset + 4, 4).ToArray();
        var data = png.AsSpan(chunkOffset + 8, dataLength).ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(chunkOffset + 8 + dataLength, 4), Crc(type, data));
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        var typeBytes = Encoding.ASCII.GetBytes(type);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        output.Write(length);
        output.Write(typeBytes);
        output.Write(data);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc(typeBytes, data));
        output.Write(crc);
    }

    private static uint Crc(byte[] type, byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var value in type) crc = Update(crc, value);
        foreach (var value in data) crc = Update(crc, value);
        return ~crc;
    }

    private static uint Update(uint crc, byte value)
    {
        crc ^= value;
        for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        return crc;
    }
}
