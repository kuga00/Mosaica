using System.Text;
using System.Text.Json;
using Mosaica.Style;

namespace Mosaica.Rendering;

internal sealed class SpriteIndexDecodeException : Exception
{
    internal SpriteIndexDecodeException(string message)
        : base(message) { }

    internal SpriteIndexDecodeException(string message, Exception inner)
        : base(message, inner) { }
}

internal sealed class SpriteIndexDecoderOptions
{
    internal const int DefaultMaxJsonBytes = SpriteAssetManagerOptions.DefaultJsonBytes;
    internal const int DefaultMaxEntries = SpriteAssetManagerOptions.DefaultMaxEntries;
    internal const int DefaultMaxNameBytes = SpriteAssetManagerOptions.DefaultMaxNameBytes;
    internal const int DefaultMaxTotalNameBytes = SpriteAssetManagerOptions.DefaultMaxTotalNameBytes;
    internal const int DefaultMaxNestingDepth = SpriteAssetManagerOptions.DefaultMaxNestingDepth;
    internal const int DefaultMaxStretchSegmentsPerAxis = SpriteAssetManagerOptions.DefaultMaxStretchSegmentsPerAxis;
    internal const int DefaultMaxStretchSegmentsTotal = SpriteAssetManagerOptions.DefaultMaxStretchSegmentsTotal;
    internal static SpriteIndexDecoderOptions Default { get; } = new();

    internal int MaxJsonBytes { get; init; } = SpriteAssetManagerOptions.DefaultJsonBytes;
    internal int MaxEntries { get; init; } = SpriteAssetManagerOptions.DefaultMaxEntries;
    internal int MaxNameBytes { get; init; } = SpriteAssetManagerOptions.DefaultMaxNameBytes;
    internal int MaxTotalNameBytes { get; init; } = SpriteAssetManagerOptions.DefaultMaxTotalNameBytes;
    internal int MaxNestingDepth { get; init; } = SpriteAssetManagerOptions.DefaultMaxNestingDepth;
    internal int MaxStretchSegmentsPerAxis { get; init; } = SpriteAssetManagerOptions.DefaultMaxStretchSegmentsPerAxis;
    internal int MaxStretchSegmentsTotal { get; init; } = SpriteAssetManagerOptions.DefaultMaxStretchSegmentsTotal;

    internal static SpriteIndexDecoderOptions Create(
        int maxJsonBytes = SpriteAssetManagerOptions.DefaultJsonBytes,
        int maxEntries = SpriteAssetManagerOptions.DefaultMaxEntries,
        int maxNameBytes = SpriteAssetManagerOptions.DefaultMaxNameBytes,
        int maxTotalNameBytes = SpriteAssetManagerOptions.DefaultMaxTotalNameBytes,
        int maxNestingDepth = SpriteAssetManagerOptions.DefaultMaxNestingDepth,
        int maxStretchSegmentsPerAxis = SpriteAssetManagerOptions.DefaultMaxStretchSegmentsPerAxis,
        int maxStretchSegmentsTotal = SpriteAssetManagerOptions.DefaultMaxStretchSegmentsTotal)
    {
        Positive(maxJsonBytes, nameof(maxJsonBytes));
        Positive(maxEntries, nameof(maxEntries));
        Positive(maxNameBytes, nameof(maxNameBytes));
        Positive(maxTotalNameBytes, nameof(maxTotalNameBytes));
        Positive(maxNestingDepth, nameof(maxNestingDepth));
        Positive(maxStretchSegmentsPerAxis, nameof(maxStretchSegmentsPerAxis));
        Positive(maxStretchSegmentsTotal, nameof(maxStretchSegmentsTotal));
        return new SpriteIndexDecoderOptions
        {
            MaxJsonBytes = maxJsonBytes,
            MaxEntries = maxEntries,
            MaxNameBytes = maxNameBytes,
            MaxTotalNameBytes = maxTotalNameBytes,
            MaxNestingDepth = maxNestingDepth,
            MaxStretchSegmentsPerAxis = maxStretchSegmentsPerAxis,
            MaxStretchSegmentsTotal = maxStretchSegmentsTotal,
        };
    }

    private static void Positive(int value, string name)
    {
        if (value <= 0) throw new ArgumentOutOfRangeException(name, value, "The value must be positive.");
    }
}

internal sealed class SpriteIndexEntry
{
    internal SpriteIndexEntry(
        string name,
        int x,
        int y,
        int width,
        int height,
        double pixelRatio,
        bool sdf,
        SpriteContentRect? content,
        IReadOnlyList<SpriteStretchSegment> stretchX,
        IReadOnlyList<SpriteStretchSegment> stretchY,
        SpriteTextFit textFitWidth,
        SpriteTextFit textFitHeight)
    {
        Name = name;
        X = x;
        Y = y;
        Width = width;
        Height = height;
        PixelRatio = pixelRatio;
        IsSdf = sdf;
        Content = content;
        StretchX = Array.AsReadOnly(stretchX.ToArray());
        StretchY = Array.AsReadOnly(stretchY.ToArray());
        TextFitWidth = textFitWidth;
        TextFitHeight = textFitHeight;
    }

    internal string Name { get; }
    internal int X { get; }
    internal int Y { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal double PixelRatio { get; }
    internal bool IsSdf { get; }
    internal SpriteContentRect? Content { get; }
    internal IReadOnlyList<SpriteStretchSegment> StretchX { get; }
    internal IReadOnlyList<SpriteStretchSegment> StretchY { get; }
    internal SpriteTextFit TextFitWidth { get; }
    internal SpriteTextFit TextFitHeight { get; }
}

internal sealed class SpriteIndexModel
{
    internal SpriteIndexModel(IReadOnlyDictionary<string, SpriteIndexEntry> entries, long metadataChargeBytes, int duplicateNameCount = 0)
    {
        Entries = new System.Collections.ObjectModel.ReadOnlyDictionary<string, SpriteIndexEntry>(
            new Dictionary<string, SpriteIndexEntry>(entries, StringComparer.Ordinal));
        MetadataChargeBytes = metadataChargeBytes;
        DuplicateNameCount = duplicateNameCount;
    }

    internal IReadOnlyDictionary<string, SpriteIndexEntry> Entries { get; }
    internal long MetadataChargeBytes { get; }
    internal int DuplicateNameCount { get; }
    internal int Count => Entries.Count;
}

internal sealed class SpriteIndexDecoder
{
    internal SpriteIndexModel Decode(
        ReadOnlyMemory<byte> utf8Json,
        SpritePixelRatio requestedRatio,
        SpriteIndexDecoderOptions? options = null) =>
        Decode(utf8Json.Span, requestedRatio, options);

    internal SpriteIndexModel Decode(
        ReadOnlySpan<byte> utf8Json,
        SpritePixelRatio requestedRatio,
        SpriteIndexDecoderOptions? options = null)
    {
        if (!Enum.IsDefined(requestedRatio)) throw new ArgumentOutOfRangeException(nameof(requestedRatio));
        options ??= SpriteIndexDecoderOptions.Default;
        if (utf8Json.Length > options.MaxJsonBytes)
            throw new SpriteIndexDecodeException("The sprite index exceeds the byte limit.");

        try
        {
            var reader = new Utf8JsonReader(
                utf8Json,
                new JsonReaderOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = options.MaxNestingDepth,
                });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new SpriteIndexDecodeException("The sprite index root must be an object.");

            var entries = new Dictionary<string, SpriteIndexEntry>(StringComparer.Ordinal);
            long totalNameBytes = 0;
            long totalNameChars = 0;
            var totalStretchSegments = 0;
            var entryCount = 0;
            var duplicateNameCount = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new SpriteIndexDecodeException("A sprite entry name was expected.");
                string name = reader.GetString() ?? throw new SpriteIndexDecodeException("A sprite name was null.");
                var nameBytes = Encoding.UTF8.GetByteCount(name);
                if (nameBytes > options.MaxNameBytes)
                    throw new SpriteIndexDecodeException("A sprite name exceeds the byte limit.");
                totalNameBytes = checked(totalNameBytes + nameBytes);
                totalNameChars = checked(totalNameChars + name.Length);
                if (totalNameBytes > options.MaxTotalNameBytes)
                    throw new SpriteIndexDecodeException("Sprite names exceed the aggregate byte limit.");
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                    throw new SpriteIndexDecodeException("A sprite entry must be an object.");
                var entry = ParseEntry(ref reader, name, requestedRatio, options, ref totalStretchSegments);
                if (entries.ContainsKey(name)) duplicateNameCount++;
                entries[name] = entry;
                if (++entryCount > options.MaxEntries)
                    throw new SpriteIndexDecodeException("The sprite entry count exceeds the limit.");
            }

            if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
                throw new SpriteIndexDecodeException("Trailing JSON data is not allowed.");

            var charge = ComputeMetadataCharge(entries.Values, totalNameChars, totalStretchSegments);
            return new SpriteIndexModel(entries, charge, duplicateNameCount);
        }
        catch (SpriteIndexDecodeException)
        {
            throw;
        }
        catch (JsonException exception)
        {
            throw new SpriteIndexDecodeException("The sprite index is not valid strict JSON.", exception);
        }
        catch (FormatException exception)
        {
            throw new SpriteIndexDecodeException("The sprite index contains an invalid value.", exception);
        }
        catch (OverflowException exception)
        {
            throw new SpriteIndexDecodeException("The sprite index exceeds a checked limit.", exception);
        }
    }

    internal static long ComputeMetadataCharge(
        IEnumerable<SpriteIndexEntry> entries,
        long totalNameCharCount,
        int totalStretchSegmentCount)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var values = entries as ICollection<SpriteIndexEntry> ?? entries.ToArray();
        long contentAux = 0;
        long stretchAux = 0;
        foreach (var entry in values)
        {
            if (entry.Content is not null) contentAux = checked(contentAux + 4L * sizeof(int));
            stretchAux = checked(stretchAux + 8L * (entry.StretchX.Count + entry.StretchY.Count));
        }
        return checked(
            256L * values.Count
            + 2L * totalNameCharCount
            + 64L * totalStretchSegmentCount
            + contentAux
            + stretchAux
            + 1L * 1024 * 1024);
    }

    private static SpriteIndexEntry ParseEntry(
        ref Utf8JsonReader reader,
        string name,
        SpritePixelRatio requestedRatio,
        SpriteIndexDecoderOptions options,
        ref int totalStretchSegments)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var x = 0;
        var y = 0;
        var width = 0;
        var height = 0;
        var pixelRatio = 0d;
        var sdf = false;
        SpriteContentRect? content = null;
        var stretchX = Array.Empty<SpriteStretchSegment>();
        var stretchY = Array.Empty<SpriteStretchSegment>();
        var fitWidth = SpriteTextFit.StretchOrShrink;
        var fitHeight = SpriteTextFit.StretchOrShrink;
        var hasX = false;
        var hasY = false;
        var hasWidth = false;
        var hasHeight = false;
        var hasPixelRatio = false;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new SpriteIndexDecodeException("A sprite entry property was expected.");
            var property = reader.GetString() ?? throw new SpriteIndexDecodeException("A property name was null.");
            if (!seen.Add(property)) throw new SpriteIndexDecodeException("Duplicate sprite entry property.");
            if (!reader.Read()) throw new SpriteIndexDecodeException("A sprite entry value was truncated.");
            switch (property)
            {
                case "x": x = ReadNonNegativeInt(ref reader); hasX = true; break;
                case "y": y = ReadNonNegativeInt(ref reader); hasY = true; break;
                case "width": width = ReadPositiveInt(ref reader); hasWidth = true; break;
                case "height": height = ReadPositiveInt(ref reader); hasHeight = true; break;
                case "pixelRatio":
                    if (reader.TokenType != JsonTokenType.Number || !reader.TryGetDouble(out pixelRatio)
                        || !double.IsFinite(pixelRatio)
                        || (pixelRatio != 1d && pixelRatio != 2d)
                        || pixelRatio != (int)requestedRatio
                        )
                        throw new SpriteIndexDecodeException("Sprite pixelRatio does not match the requested ratio.");
                    hasPixelRatio = true;
                    break;
                case "sdf":
                    if (reader.TokenType is not JsonTokenType.True and not JsonTokenType.False)
                        throw new SpriteIndexDecodeException("Sprite sdf must be boolean.");
                    sdf = reader.GetBoolean();
                    break;
                case "content": content = ReadContent(ref reader); break;
                case "stretchX":
                    stretchX = ReadStretch(ref reader, options.MaxStretchSegmentsPerAxis, options.MaxStretchSegmentsTotal, ref totalStretchSegments);
                    break;
                case "stretchY":
                    stretchY = ReadStretch(ref reader, options.MaxStretchSegmentsPerAxis, options.MaxStretchSegmentsTotal, ref totalStretchSegments);
                    break;
                case "textFitWidth": fitWidth = ReadTextFit(ref reader); break;
                case "textFitHeight": fitHeight = ReadTextFit(ref reader); break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject || !hasX || !hasY || !hasWidth || !hasHeight || !hasPixelRatio)
            throw new SpriteIndexDecodeException("Sprite entry is missing a required field.");
        // Optional bounds are checked after all required dimensions have been read.
        if (content is { } c && (c.Left < 0 || c.Top < 0 || c.Right < c.Left || c.Bottom < c.Top || c.Right > width || c.Bottom > height))
            throw new SpriteIndexDecodeException("Sprite content is outside the entry.");
        ValidateStretch(stretchX, width);
        ValidateStretch(stretchY, height);
        return new SpriteIndexEntry(name, x, y, width, height, pixelRatio, sdf, content, stretchX, stretchY, fitWidth, fitHeight);
    }

    private static int ReadNonNegativeInt(ref Utf8JsonReader reader) =>
        ReadInt(ref reader, positive: false);

    private static int ReadPositiveInt(ref Utf8JsonReader reader) =>
        ReadInt(ref reader, positive: true);

    private static int ReadInt(ref Utf8JsonReader reader, bool positive)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var value) || (positive ? value <= 0 : value < 0))
            throw new SpriteIndexDecodeException("Sprite integer field is invalid.");
        return value;
    }

    private static SpriteContentRect ReadContent(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new SpriteIndexDecodeException("Sprite content must be an array.");
        var values = new int[4];
        for (var index = 0; index < values.Length; index++)
        {
            if (!reader.Read()) throw new SpriteIndexDecodeException("Sprite content was truncated.");
            values[index] = ReadNonNegativeInt(ref reader);
        }
        if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray)
            throw new SpriteIndexDecodeException("Sprite content must contain exactly four integers.");
        return new SpriteContentRect(values[0], values[1], values[2], values[3]);
    }

    private static SpriteStretchSegment[] ReadStretch(
        ref Utf8JsonReader reader,
        int maxPerAxis,
        int maxTotal,
        ref int total)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new SpriteIndexDecodeException("Sprite stretch must be an array.");
        var segments = new List<SpriteStretchSegment>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartArray || segments.Count >= maxPerAxis)
                throw new SpriteIndexDecodeException("Sprite stretch segment limit or shape is invalid.");
            if (!reader.Read()) throw new SpriteIndexDecodeException("Sprite stretch was truncated.");
            var from = ReadNonNegativeInt(ref reader);
            if (!reader.Read()) throw new SpriteIndexDecodeException("Sprite stretch was truncated.");
            var to = ReadNonNegativeInt(ref reader);
            if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray || from >= to)
                throw new SpriteIndexDecodeException("Sprite stretch bounds are invalid.");
            if (segments.Count > 0 && from < segments[^1].To)
                throw new SpriteIndexDecodeException("Sprite stretch segments are not ordered.");
            segments.Add(new SpriteStretchSegment(from, to));
            total = checked(total + 1);
            if (total > maxTotal)
                throw new SpriteIndexDecodeException("Sprite stretch aggregate limit exceeded.");
        }
        if (reader.TokenType != JsonTokenType.EndArray) throw new SpriteIndexDecodeException("Sprite stretch was truncated.");
        return segments.ToArray();
    }

    private static void ValidateStretch(IReadOnlyList<SpriteStretchSegment> segments, int bound)
    {
        foreach (var segment in segments)
        {
            if (segment.From < 0 || segment.From >= segment.To || segment.To > bound)
                throw new SpriteIndexDecodeException("Sprite stretch bounds are invalid.");
        }
    }

    private static SpriteTextFit ReadTextFit(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new SpriteIndexDecodeException("Sprite text-fit must be an ordinal string.");
        return reader.GetString() switch
        {
            "stretchOrShrink" => SpriteTextFit.StretchOrShrink,
            "stretchOnly" => SpriteTextFit.StretchOnly,
            "proportional" => SpriteTextFit.Proportional,
            _ => throw new SpriteIndexDecodeException("Sprite text-fit value is unknown."),
        };
    }
}
