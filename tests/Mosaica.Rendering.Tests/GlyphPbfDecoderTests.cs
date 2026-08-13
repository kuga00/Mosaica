using System.Buffers;
using System.Text;

namespace Mosaica.Rendering.Tests;

public sealed class GlyphPbfDecoderTests
{
    [Theory]
    [InlineData(0, "0-255")]
    [InlineData(255, "0-255")]
    [InlineData(256, "256-511")]
    [InlineData(12288, "12288-12543")]
    [InlineData(0x10FFFF, "1113856-1114111")]
    public void A1_RangeGenerationUsesUnicodeScalarBlocks(int codePoint, string expected)
        => Assert.Equal(expected, GlyphAssetManager.GenerateRange(codePoint));

    [Theory]
    [InlineData(-1)]
    [InlineData(0xD800)]
    [InlineData(0xDFFF)]
    [InlineData(0x110000)]
    public void A1_RangeGenerationRejectsNonScalars(int codePoint)
        => Assert.Throws<ArgumentOutOfRangeException>(() => GlyphAssetManager.GenerateRange(codePoint));

    [Fact]
    public void A3_DecodesMetricsBitmapUnknownAndOptionalRange()
    {
        var decoder = new GlyphPbfDecoder();
        var layout = GlyphBitmapLayout.Create(0, 0);
        var payload = Stack("Noto Sans", null,
            Glyph(65, [1, 2, 3, 4], 2, 2, -1, 2, 12),
            Glyph(66, [], 0, 0, 0, 0, 11));

        var range = decoder.Decode(payload, "Noto Sans", "0-255", layout);

        Assert.Equal("Noto Sans", range.FontstackName);
        Assert.Equal("0-255", range.Range);
        Assert.Equal(2, range.Glyphs.Count);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, range.Glyphs[65].Bitmap.ToArray());
        Assert.Empty(range.Glyphs[66].Bitmap.ToArray());
        Assert.Throws<NotSupportedException>(() => ((ICollection<KeyValuePair<uint, GlyphRecord>>)range.Glyphs).Add(default));

        var withUnknown = Unknown(99, 123).Concat(payload).ToArray();
        Assert.Equal(2, decoder.Decode(withUnknown, "Noto Sans", "0-255", layout).Glyphs.Count);
    }

    [Fact]
    public void A4_LayoutAndBitmapLimitsAreEnforced()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => GlyphBitmapLayout.Create(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => GlyphBitmapLayout.Create(65, 0));
        var decoder = new GlyphPbfDecoder();
        var payload = Stack("Noto Sans", "0-255", Glyph(65, [1, 2, 3], 2, 2, 0, 0, 1));
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(payload, "Noto Sans", "0-255", GlyphBitmapLayout.Create(0, 0)));
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(
            payload, "Noto Sans", "0-255", GlyphBitmapLayout.Create(0, 0),
            new GlyphPbfDecoderOptions(decodedBitmapByteLimit: 2)));

        var padded = decoder.Decode(
            Stack("Noto Sans", "0-255", Glyph(65, new byte[64], 2, 2, 0, 0, 1)),
            "Noto Sans", "0-255", GlyphBitmapLayout.Create(3, 3));
        Assert.Equal(8, padded.Glyphs[65].BitmapWidth);
        Assert.Equal(8, padded.Glyphs[65].BitmapHeight);
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(
            Stack("Noto Sans", "0-255", Glyph(65, [1], uint.MaxValue, 1, 0, 0, 1)),
            "Noto Sans", "0-255", GlyphBitmapLayout.Create(3, 3)));
    }

    [Fact]
    public void A5_DuplicatesMismatchAndInvalidGlyphsAreRejected()
    {
        var decoder = new GlyphPbfDecoder();
        var layout = GlyphBitmapLayout.Create(0, 0);
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(
            Stack("Noto Sans", "1-2", Glyph(65, [], 0, 0, 0, 0, 1)), "Noto Sans", "0-255", layout));
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(
            Stack("Noto Sans", "0-255", Glyph(65, [], 0, 0, 0, 0, 1), Glyph(65, [], 0, 0, 0, 0, 1)), "Noto Sans", "0-255", layout));
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(
            Stack("Noto Sans", "0-255", Glyph(0xD800, [], 0, 0, 0, 0, 1)), "Noto Sans", "0-255", layout));
        var duplicateStacks = Stack("Noto Sans", "0-255", Glyph(65, [], 0, 0, 0, 0, 1))
            .Concat(Stack("Noto Sans", "0-255", Glyph(66, [], 0, 0, 0, 0, 1))).ToArray();
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(duplicateStacks, "Noto Sans", "0-255", layout));
        var duplicateIdField = new ArrayBufferWriter<byte>();
        Varint(duplicateIdField, 8, 65);
        duplicateIdField.Write(Glyph(65, [], 0, 0, 0, 0, 1));
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(
            Stack("Noto Sans", "0-255", duplicateIdField.WrittenSpan.ToArray()), "Noto Sans", "0-255", layout));
    }

    [Theory]
    [InlineData("0-255", 256u)]
    [InlineData("1113856-1114111", 65u)]
    public void A5_M2_GlyphIdMustBeInsideRequestedCanonicalRange(string range, uint glyphId)
    {
        var payload = Stack("Noto Sans", range, Glyph(glyphId, [], 0, 0, 0, 0, 1));
        Assert.Throws<GlyphPbfDecodeException>(() => new GlyphPbfDecoder().Decode(
            payload, "Noto Sans", range, GlyphBitmapLayout.Create(0, 0)));
    }

    [Theory]
    [InlineData("00-255")]
    [InlineData("1-256")]
    [InlineData("0-254")]
    [InlineData("55296-55551")]
    [InlineData("0 -255")]
    public void A5_ExpectedRangeMustBeCanonical(string range)
    {
        Assert.Throws<GlyphPbfDecodeException>(() => new GlyphPbfDecoder().Decode(
            Stack("Noto Sans", range, Glyph(65, [], 0, 0, 0, 0, 1)),
            "Noto Sans", range, GlyphBitmapLayout.Create(0, 0)));
    }

    [Fact]
    public void A6_TruncatedAndInvalidWireAreRejected()
    {
        var decoder = new GlyphPbfDecoder();
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(new byte[] { 0x0A, 0x05, 0x01 }, "Noto Sans", "0-255", GlyphBitmapLayout.Create(0, 0)));
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(new byte[] { 0x0B }, "Noto Sans", "0-255", GlyphBitmapLayout.Create(0, 0)));
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(new byte[] { 0x00 }, "Noto Sans", "0-255", GlyphBitmapLayout.Create(0, 0)));
        var normal = Stack("Noto Sans", "0-255", Glyph(65, [], 0, 0, 0, 0, 1));
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(
            normal, "Noto Sans", "0-255", GlyphBitmapLayout.Create(0, 0),
            new GlyphPbfDecoderOptions(payloadByteLimit: normal.Length - 1)));
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(
            normal, "Noto Sans", "0-255", GlyphBitmapLayout.Create(0, 0),
            new GlyphPbfDecoderOptions(maxNestingDepth: 1)));
    }

    [Fact]
    public void A6_P2_1_UnknownGroupsAndSint32BoundariesUseCodedInputStream()
    {
        var normal = Stack("raw", "0-255", Glyph(65, [], 0, 0, int.MinValue, int.MaxValue, 1));
        var grouped = new byte[] { 0x53, 0x58, 0x01, 0x54 }.Concat(normal).ToArray();
        var decoded = new GlyphPbfDecoder().Decode(grouped, "ignored", "0-255", GlyphBitmapLayout.Create(0, 0));
        Assert.Equal(int.MinValue, decoded.Glyphs[65].Left);
        Assert.Equal(int.MaxValue, decoded.Glyphs[65].Top);
        Assert.Throws<GlyphPbfDecodeException>(() => new GlyphPbfDecoder().Decode(
            new byte[] { 0x53, 0x58, 0x01 }, "ignored", "0-255", GlyphBitmapLayout.Create(0, 0)));
    }

    [Fact]
    public void A6_P1_1_NestingLimitAppliesToRootStackAndGlyphStreams()
    {
        var layout = GlyphBitmapLayout.Create(0, 0);
        var options = new GlyphPbfDecoderOptions(maxNestingDepth: 2);
        var decoder = new GlyphPbfDecoder();

        Assert.Single(decoder.Decode(
            UnknownGroup(2, Unknown(11, 1)).Concat(Stack("raw", "0-255", Glyph(65, [], 0, 0, 0, 0, 1))).ToArray(),
            "ignored", "0-255", layout, options).Glyphs);
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(
            UnknownGroup(3, Unknown(11, 1)).Concat(Stack("raw", "0-255", Glyph(65, [], 0, 0, 0, 0, 1))).ToArray(),
            "ignored", "0-255", layout, options));

        Assert.Single(decoder.Decode(
            StackWithUnknownGroup("raw", "0-255", Glyph(65, [], 0, 0, 0, 0, 1), 1),
            "ignored", "0-255", layout, options).Glyphs);
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(
            StackWithUnknownGroup("raw", "0-255", Glyph(65, [], 0, 0, 0, 0, 1), 2),
            "ignored", "0-255", layout, options));

        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(
            Stack("raw", "0-255", GlyphWithUnknownGroup(65, 1)),
            "ignored", "0-255", layout, options));
        var widerOptions = new GlyphPbfDecoderOptions(maxNestingDepth: 3);
        Assert.Single(decoder.Decode(
            Stack("raw", "0-255", GlyphWithUnknownGroup(65, 1)),
            "ignored", "0-255", layout, widerOptions).Glyphs);
        Assert.Throws<GlyphPbfDecodeException>(() => decoder.Decode(
            Stack("raw", "0-255", GlyphWithUnknownGroup(65, 2)),
            "ignored", "0-255", layout, widerOptions));
    }

    [Fact]
    public void A8_DecodedModelCopiesInputBuffer()
    {
        var bytes = new byte[] { 7, 8, 9, 10 };
        var decoded = new GlyphPbfDecoder().Decode(Stack("Noto Sans", "0-255", Glyph(65, bytes, 2, 2, 0, 0, 1)), "Noto Sans", "0-255", GlyphBitmapLayout.Create(0, 0));
        bytes[0] = 99;
        Assert.Equal(7, decoded.Glyphs[65].Bitmap.Span[0]);
    }

    private static byte[] Stack(string name, string? range, params byte[][] glyphs)
    {
        var body = new ArrayBufferWriter<byte>();
        Field(body, 1, Encoding.UTF8.GetBytes(name));
        if (range is not null) Field(body, 2, Encoding.UTF8.GetBytes(range));
        foreach (var glyph in glyphs) Field(body, 3, glyph);
        return FieldBytes(1, body.WrittenSpan.ToArray());
    }

    private static byte[] Glyph(uint id, byte[] bitmap, uint width, uint height, int left, int top, uint advance)
    {
        var body = new ArrayBufferWriter<byte>();
        Varint(body, 8, id);
        Field(body, 2, bitmap);
        Varint(body, 24, width);
        Varint(body, 32, height);
        Varint(body, 40, Zig(left));
        Varint(body, 48, Zig(top));
        Varint(body, 56, advance);
        return body.WrittenSpan.ToArray();
    }

    private static byte[] StackWithUnknownGroup(string name, string range, byte[] glyph, int depth)
    {
        var body = new ArrayBufferWriter<byte>();
        Field(body, 1, Encoding.UTF8.GetBytes(name));
        Field(body, 2, Encoding.UTF8.GetBytes(range));
        body.Write(UnknownGroup(depth, Unknown(11, 1)));
        Field(body, 3, glyph);
        return FieldBytes(1, body.WrittenSpan.ToArray());
    }

    private static byte[] GlyphWithUnknownGroup(uint id, int depth)
    {
        var body = new ArrayBufferWriter<byte>();
        body.Write(UnknownGroup(depth, Unknown(11, 1)));
        Varint(body, 8, id);
        Varint(body, 56, 1);
        return body.WrittenSpan.ToArray();
    }

    private static byte[] UnknownGroup(int depth, byte[] content)
    {
        var result = content;
        for (var index = 0; index < depth; index++)
            result = new byte[] { 0x53 }.Concat(result).Append((byte)0x54).ToArray();
        return result;
    }

    private static byte[] Unknown(uint field, uint value)
    {
        var body = new ArrayBufferWriter<byte>();
        Varint(body, field << 3, value);
        return body.WrittenSpan.ToArray();
    }

    private static byte[] FieldBytes(uint field, byte[] value)
    {
        var body = new ArrayBufferWriter<byte>();
        Field(body, field, value);
        return body.WrittenSpan.ToArray();
    }

    private static void Field(ArrayBufferWriter<byte> writer, uint field, byte[] value)
    {
        Varint(writer, field << 3 | 2, (uint)value.Length);
        writer.Write(value);
    }

    private static void Varint(ArrayBufferWriter<byte> writer, uint tag, ulong value)
    {
        VarintCore(writer, tag);
        VarintCore(writer, value);
    }

    private static void VarintCore(ArrayBufferWriter<byte> writer, ulong value)
    {
        while (value >= 0x80)
        {
            writer.GetSpan(1)[0] = (byte)(value | 0x80);
            writer.Advance(1);
            value >>= 7;
        }
        writer.GetSpan(1)[0] = (byte)value;
        writer.Advance(1);
    }

    private static ulong Zig(int value) => (ulong)((value << 1) ^ (value >> 31));
}
