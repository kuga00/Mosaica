using System.Globalization;
using System.Text;
using Google.Protobuf;

namespace Mosaica.Rendering;

internal sealed class GlyphBitmapLayout
{
    internal GlyphBitmapLayout(int paddingX, int paddingY)
    {
        ValidatePadding(paddingX, nameof(paddingX));
        ValidatePadding(paddingY, nameof(paddingY));
        PaddingX = paddingX;
        PaddingY = paddingY;
    }

    internal int PaddingX { get; }
    internal int PaddingY { get; }
    internal static GlyphBitmapLayout Create(int paddingX, int paddingY) => new(paddingX, paddingY);

    private static void ValidatePadding(int value, string name)
    {
        if (value is < 0 or > 64) throw new ArgumentOutOfRangeException(name, value, "Padding must be between 0 and 64.");
    }

    internal (int Width, int Height, int Length) Dimensions(uint width, uint height)
    {
        try
        {
            var bitmapWidth = checked((int)width + checked(2 * PaddingX));
            var bitmapHeight = checked((int)height + checked(2 * PaddingY));
            return (bitmapWidth, bitmapHeight, checked(bitmapWidth * bitmapHeight));
        }
        catch (OverflowException exception)
        {
            throw new GlyphPbfDecodeException("Glyph bitmap dimensions overflowed.", exception);
        }
    }
}

internal sealed class GlyphPbfDecoderOptions
{
    internal const int DefaultPayloadByteLimit = 4 * 1024 * 1024;
    internal const int DefaultDecodedBitmapByteLimit = 32 * 1024 * 1024;
    internal const int DefaultMaxNestingDepth = 8;

    internal GlyphPbfDecoderOptions(int payloadByteLimit = DefaultPayloadByteLimit, int maxFontstackCount = 1,
        int decodedBitmapByteLimit = DefaultDecodedBitmapByteLimit, int maxNestingDepth = DefaultMaxNestingDepth)
    {
        PayloadByteLimit = Positive(payloadByteLimit, nameof(payloadByteLimit));
        MaxFontstackCount = Positive(maxFontstackCount, nameof(maxFontstackCount));
        DecodedBitmapByteLimit = Positive(decodedBitmapByteLimit, nameof(decodedBitmapByteLimit));
        MaxNestingDepth = Positive(maxNestingDepth, nameof(maxNestingDepth));
    }

    internal int PayloadByteLimit { get; }
    internal int MaxFontstackCount { get; }
    internal int DecodedBitmapByteLimit { get; }
    internal int MaxNestingDepth { get; }
    internal static GlyphPbfDecoderOptions Default { get; } = new();
    private static int Positive(int value, string name)
    {
        if (value <= 0) throw new ArgumentOutOfRangeException(name, value, "The limit must be positive.");
        return value;
    }
}

internal sealed class GlyphPbfDecodeException : Exception
{
    internal GlyphPbfDecodeException(string message) : base(message) { }
    internal GlyphPbfDecodeException(string message, Exception innerException) : base(message, innerException) { }
}

internal sealed class GlyphPbfDecoder
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    internal GlyphRange Decode(ReadOnlyMemory<byte> payload, string expectedRange, GlyphBitmapLayout layout,
        GlyphPbfDecoderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(expectedRange);
        ArgumentNullException.ThrowIfNull(layout);
        options ??= GlyphPbfDecoderOptions.Default;
        var expectedBounds = ParseCanonicalRange(expectedRange);
        if (payload.Length > options.PayloadByteLimit) throw new GlyphPbfDecodeException("Glyph payload exceeds the configured limit.");

        try
        {
            using var stream = new MemoryStream(payload.ToArray(), writable: false);
            using var input = CodedInputStream.CreateWithLimits(stream, options.PayloadByteLimit,
                EffectiveRecursionLimit(options.MaxNestingDepth));
            var stacks = new List<StackData>();
            while (!input.IsAtEnd)
            {
                var tag = input.ReadTag();
                if (tag == 0) break;
                var field = (int)(tag >> 3);
                var wire = (int)(tag & 7);
                if (field == 1)
                {
                    RequireWire(wire, 2);
                    if (stacks.Count >= options.MaxFontstackCount) throw new GlyphPbfDecodeException("Glyph payload contains too many fontstacks.");
                    stacks.Add(ParseStack(input.ReadBytes().ToByteArray(), expectedBounds, layout, options, 1));
                }
                else
                {
                    input.SkipLastField();
                }
            }

            if (stacks.Count != 1) throw new GlyphPbfDecodeException("Glyph payload must contain exactly one fontstack.");
            var stack = stacks[0];
            if (stack.Range is not null && !string.Equals(stack.Range, expectedRange, StringComparison.Ordinal))
                throw new GlyphPbfDecodeException("Glyph range does not match the request.");
            return new GlyphRange(stack.Name, expectedRange, stack.Glyphs);
        }
        catch (GlyphPbfDecodeException) { throw; }
        catch (InvalidProtocolBufferException exception)
        {
            throw new GlyphPbfDecodeException("Glyph protobuf wire is invalid.", exception);
        }
        catch (Exception exception) when (exception is EndOfStreamException or InvalidOperationException or OverflowException)
        {
            throw new GlyphPbfDecodeException("Glyph protobuf wire is invalid.", exception);
        }
    }

    // Compatibility overload retained for existing internal fixtures. The request's first font is intentionally ignored.
    internal GlyphRange Decode(ReadOnlyMemory<byte> payload, string ignoredExpectedFontstack, string expectedRange,
        GlyphBitmapLayout layout, GlyphPbfDecoderOptions? options = null) => Decode(payload, expectedRange, layout, options);

    private static StackData ParseStack(byte[] bytes, (uint Start, uint End) expectedBounds, GlyphBitmapLayout layout,
        GlyphPbfDecoderOptions options, int depth)
    {
        if (depth > options.MaxNestingDepth) throw new GlyphPbfDecodeException("Glyph protobuf nesting depth exceeds the configured limit.");
        var remainingBudget = RemainingBudget(options, depth);
        using var stream = new MemoryStream(bytes, writable: false);
        using var input = CodedInputStream.CreateWithLimits(stream, Math.Min(bytes.Length, options.PayloadByteLimit),
            EffectiveRecursionLimit(remainingBudget));
        string? name = null;
        string? range = null;
        var glyphs = new Dictionary<uint, GlyphRecord>();
        var bitmapBytes = 0;
        while (!input.IsAtEnd)
        {
            var tag = input.ReadTag();
            if (tag == 0) break;
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            switch (field)
            {
                case 1:
                    RequireWire(wire, 2);
                    if (name is not null) throw Duplicate("fontstack name");
                    name = ReadStrictString(input.ReadBytes());
                    break;
                case 2:
                    RequireWire(wire, 2);
                    if (range is not null) throw Duplicate("fontstack range");
                    range = ReadStrictString(input.ReadBytes());
                    if (string.IsNullOrWhiteSpace(range)) throw new GlyphPbfDecodeException("Fontstack range must not be blank.");
                    break;
                case 3:
                    RequireWire(wire, 2);
                    var glyph = ParseGlyph(input.ReadBytes().ToByteArray(), layout, options, depth + 1);
                    if (glyph.Id < expectedBounds.Start || glyph.Id > expectedBounds.End) throw new GlyphPbfDecodeException("Glyph id is outside the requested range.");
                    bitmapBytes = checked(bitmapBytes + glyph.Bitmap.Length);
                    if (bitmapBytes > options.DecodedBitmapByteLimit) throw new GlyphPbfDecodeException("Decoded glyph bitmaps exceed the configured limit.");
                    if (!glyphs.TryAdd(glyph.Id, glyph)) throw Duplicate("glyph id");
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }
        if (string.IsNullOrWhiteSpace(name)) throw new GlyphPbfDecodeException("Fontstack name must not be blank.");
        return new StackData(name, range, glyphs);
    }

    private static GlyphRecord ParseGlyph(byte[] bytes, GlyphBitmapLayout layout, GlyphPbfDecoderOptions options, int depth)
    {
        if (depth > options.MaxNestingDepth) throw new GlyphPbfDecodeException("Glyph protobuf nesting depth exceeds the configured limit.");
        var remainingBudget = RemainingBudget(options, depth);
        using var stream = new MemoryStream(bytes, writable: false);
        using var input = CodedInputStream.CreateWithLimits(stream, Math.Min(bytes.Length, options.PayloadByteLimit),
            EffectiveRecursionLimit(remainingBudget));
        uint id = 0, width = 0, height = 0, advance = 0;
        var left = 0; var top = 0;
        ByteString bitmap = ByteString.Empty;
        var seen = new HashSet<int>();
        while (!input.IsAtEnd)
        {
            var tag = input.ReadTag();
            if (tag == 0) break;
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (field is >= 1 and <= 7 && !seen.Add(field)) throw Duplicate($"glyph field {field}");
            switch (field)
            {
                case 1: RequireWire(wire, 0); id = input.ReadUInt32(); ValidateScalar(id); break;
                case 2: RequireWire(wire, 2); bitmap = input.ReadBytes(); break;
                case 3: RequireWire(wire, 0); width = input.ReadUInt32(); break;
                case 4: RequireWire(wire, 0); height = input.ReadUInt32(); break;
                case 5: RequireWire(wire, 0); left = input.ReadSInt32(); break;
                case 6: RequireWire(wire, 0); top = input.ReadSInt32(); break;
                case 7: RequireWire(wire, 0); advance = input.ReadUInt32(); break;
                default: input.SkipLastField(); break;
            }
        }
        if (!seen.Contains(1)) throw new GlyphPbfDecodeException("Glyph id is required.");
        if (bitmap.Length > 0 && (width == 0 || height == 0)) throw new GlyphPbfDecodeException("Bitmap glyphs must have positive dimensions.");
        var dimensions = bitmap.Length > 0 ? layout.Dimensions(width, height) : (0, 0, 0);
        if (bitmap.Length > 0 && bitmap.Length != dimensions.Item3) throw new GlyphPbfDecodeException("Glyph bitmap length does not match its dimensions.");
        if (bitmap.Length > options.DecodedBitmapByteLimit) throw new GlyphPbfDecodeException("Decoded glyph bitmap exceeds the configured limit.");
        return new GlyphRecord(id, bitmap.ToByteArray(), dimensions.Item1, dimensions.Item2, width, height, left, top, advance);
    }

    private static string ReadStrictString(ByteString value)
    {
        try { return StrictUtf8.GetString(value.ToByteArray()); }
        catch (DecoderFallbackException exception) { throw new GlyphPbfDecodeException("Glyph protobuf contains invalid UTF-8.", exception); }
    }

    private static void ValidateScalar(uint id)
    {
        if (id > 0x10FFFF || id is >= 0xD800 and <= 0xDFFF) throw new GlyphPbfDecodeException("Glyph id is not a Unicode scalar.");
    }

    private static (uint Start, uint End) ParseCanonicalRange(string range)
    {
        var separator = range.IndexOf('-');
        if (separator <= 0 || separator != range.LastIndexOf('-') || separator == range.Length - 1
            || !uint.TryParse(range.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            || !uint.TryParse(range.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var end)
            || start > 0x10FFFF || end > 0x10FFFF || start % 256 != 0 || end != Math.Min(start + 255u, 0x10FFFFu)
            || start is >= 0xD800 and <= 0xDFFF
            || !string.Equals(range, $"{start.ToString(CultureInfo.InvariantCulture)}-{end.ToString(CultureInfo.InvariantCulture)}", StringComparison.Ordinal))
            throw new GlyphPbfDecodeException("Expected glyph range is not canonical.");
        return (start, end);
    }

    private static GlyphPbfDecodeException Duplicate(string field) => new($"Duplicate {field} field.");
    private static int RemainingBudget(GlyphPbfDecoderOptions options, int currentKnownDepth)
    {
        var remaining = options.MaxNestingDepth - currentKnownDepth;
        if (remaining < 0) throw new GlyphPbfDecodeException("Glyph protobuf nesting depth exceeds the configured limit.");
        return remaining;
    }

    private static int EffectiveRecursionLimit(int nestingBudget) =>
        nestingBudget == int.MaxValue ? int.MaxValue : nestingBudget + 1;
    private static void RequireWire(int actual, int expected)
    {
        if (actual != expected) throw new GlyphPbfDecodeException("Glyph protobuf field has an invalid wire type.");
    }
    private sealed record StackData(string Name, string? Range, Dictionary<uint, GlyphRecord> Glyphs);
}
