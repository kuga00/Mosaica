using SkiaSharp;

namespace Mosaica.Rendering.Skia;

// The immutable frame command keeps a strong reference to the managed Skia
// typeface. Never Dispose a shared face when a cache binding is evicted.
internal sealed class SkiaLocalFace(SKTypeface face, ushort id, float offset) : LocalGlyphFace
{
    internal SKTypeface Typeface { get; } = face;
    internal ushort GlyphId { get; } = id;
    internal float Offset { get; } = offset;
}

// Called serially by the session's batch worker, never by the layout thread.
internal sealed class SkiaLocalGlyphResolver(
    Func<string?, SKFontStyle, string, int, SKTypeface?>? match = null) : ILocalGlyphResolver
{
    private readonly record struct Key(SKTypeface Typeface, int Weight, SKFontStyleSlant Slant, int Scalar);
    private readonly Dictionary<Key, (GlyphRecord Record, LinkedListNode<Key> Node)> _metrics = [];
    private readonly LinkedList<Key> _lru = new();

    public GlyphRecord? Resolve(IReadOnlyList<string> stack, int codePoint)
    {
        var (_, weight, italic) = Parse(stack[0]);
        using var style = new SKFontStyle(weight, 5, italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
        var language = codePoint is >= 0x1100 and <= 0x11ff or >= 0x3130 and <= 0x318f
            or >= 0xa960 and <= 0xa97f or >= 0xac00 and <= 0xd7ff or >= 0xffa0 and <= 0xffdc ? "ko" : "ja";

        foreach (var name in stack)
        {
            if (Find(name) is { } exact) return exact;
            var family = Parse(name).Family;
            if (family != name && family.Length > 0 && Find(family) is { } stripped) return stripped;
        }
        return Find(null);

        GlyphRecord? Find(string? name)
        {
            var face = match is not null ? match(name, style, language, codePoint)
                : name is null ? SKFontManager.Default.MatchCharacter(null, style, [language], codePoint)
                : SKFontManager.Default.MatchFamily(name, style);
            if (face is null) return null;
            var key = new Key(face, face.FontWeight, face.FontSlant, codePoint);
            if (_metrics.TryGetValue(key, out var cached))
            {
                _lru.Remove(cached.Node);
                _lru.AddLast(cached.Node);
                return cached.Record;
            }
            using var font = new SKFont(face, 24);
            var id = font.GetGlyph(codePoint);
            if (id == 0) return null;
            var width = font.MeasureText(char.ConvertFromUtf32(codePoint), out var bounds);
            var sample = font.GetGlyph('東') != 0 ? "東" : font.GetGlyph('한') != 0 ? "한" : null;
            var center = (font.Metrics.Ascent + font.Metrics.Descent) / 2;
            if (sample is not null)
            {
                font.MeasureText(sample, out var reference);
                center = reference.MidY;
            }
            var offset = 17 - center;
            int left = (int)Math.Floor(bounds.Left), top = (int)Math.Floor(bounds.Top + offset);
            var glyph = new GlyphRecord((uint)codePoint, default, 0, 0,
                checked((uint)(Math.Ceiling(bounds.Right) - left)),
                checked((uint)(Math.Ceiling(bounds.Bottom + offset) - top)), left, -top,
                checked((uint)Math.Round(width))) { LocalFace = new SkiaLocalFace(face, id, offset) };
            if (_metrics.Count >= 4096)
            {
                _metrics.Remove(_lru.First!.Value);
                _lru.RemoveFirst();
            }
            _metrics.Add(key, (glyph, _lru.AddLast(key)));
            return glyph;
        }
    }

    internal static (string Family, int Weight, bool Italic) Parse(string name)
    {
        var italic = name.EndsWith(" Italic", StringComparison.OrdinalIgnoreCase);
        var family = italic ? name[..^7] : name;
        var i = family.LastIndexOf(' ');
        int weight = family[(i + 1)..].ToLowerInvariant() switch
        {
            "thin" => 100, "extralight" => 200, "light" => 300, "regular" or "normal" => 400,
            "medium" => 500, "semibold" => 600, "bold" => 700, "extrabold" => 800, "black" => 900,
            _ => 0
        };
        return (weight > 0 && i > 0 ? family[..i] : family, weight > 0 ? weight : 400, italic);
    }
}
