using System.Globalization;
using System.Text;
using Mosaica.Core;

namespace Mosaica.Rendering;

/// <summary>Vertical alternatives for centered, map-aligned line labels.</summary>
internal static class VerticalLineText
{
    internal readonly record struct Character(int CodePoint, bool Upright);
    internal readonly record struct Glyph(PositionedGlyph Source, double Center, bool Upright);
    internal sealed record Shape(IReadOnlyList<Glyph> Glyphs, double AnchorWidth);

    // MapLibre GL JS v6.16.0 shaping.ts: the PBF path has no font-face alternates.
    internal static Character[] Analyze(IReadOnlyList<int> text)
    {
        var substituted = VerticalPointText.ReplacePunctuation(text);
        var first = 0;
        var last = substituted.Count;
        while (first < last && VerticalPointText.IsWhitespace(substituted[first])) first++;
        while (last > first && VerticalPointText.IsWhitespace(substituted[last - 1])) last--;
        var characters = new Character[last - first];
        for (var i = 0; i < characters.Length; i++)
        {
            var codePoint = substituted[first + i];
            characters[i] = new Character(codePoint, !VerticalPointText.IsWhitespace(codePoint)
                && VerticalPointText.IsUprightCharacter(codePoint));
        }

        for (var start = 0; start < characters.Length;)
        {
            if (!IsRunCharacter(characters[start]))
            {
                start++;
                continue;
            }
            var end = start + 1;
            while (end < characters.Length && IsRunCharacter(characters[end])) end++;

            var hasDigit = false;
            var number = true;
            var code = end - start <= 3;
            for (var i = start; i < end; i++)
            {
                var category = Rune.GetUnicodeCategory(new Rune(characters[i].CodePoint));
                var digit = category == UnicodeCategory.DecimalDigitNumber;
                hasDigit |= digit;
                number &= digit || IsSymbolOrPunctuation(category);
                code &= digit || category == UnicodeCategory.UppercaseLetter;
            }
            if ((hasDigit && number) || code)
            {
                for (var i = start; i < end; i++)
                {
                    var cp = characters[i].CodePoint;
                    var category = Rune.GetUnicodeCategory(new Rune(cp));
                    if ((category is UnicodeCategory.DecimalDigitNumber or UnicodeCategory.UppercaseLetter)
                        && !VerticalPointText.IsComplexShaping(cp))
                        characters[i] = new Character(cp, true);
                }
            }
            start = end;
        }

        for (var i = 0; i < characters.Length; i++)
        {
            var character = characters[i];
            if (character.Upright || (i > 0 && !characters[i - 1].Upright)
                || (i + 1 < characters.Length && !characters[i + 1].Upright)) continue;
            var replacement = VerticalPointText.VerticalPunctuation(character.CodePoint);
            if (replacement != character.CodePoint) characters[i] = new Character(replacement, true);
        }
        return characters;

        static bool IsRunCharacter(Character character) =>
            !character.Upright && !VerticalPointText.IsWhitespace(character.CodePoint);

        static bool IsSymbolOrPunctuation(UnicodeCategory category) => category is
            UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation
            or UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation
            or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OtherPunctuation or UnicodeCategory.MathSymbol
            or UnicodeCategory.CurrencySymbol or UnicodeCategory.ModifierSymbol or UnicodeCategory.OtherSymbol;
    }

    internal static Shape? Build(Character[] characters, GlyphRecord[] records, double scale, double letterGap)
    {
        if (characters.Length == 0) return null;
        var result = new Glyph[characters.Length];
        var pen = 0d;
        for (var i = 0; i < result.Length; i++)
        {
            var character = characters[i];
            var record = records[i];
            result[i] = new Glyph(new PositionedGlyph(character.CodePoint, record, 0, 0, 0),
                pen + record.Advance * scale / 2, character.Upright);
            pen += (character.Upright ? 24 : record.Advance) * scale;
            if (i + 1 < result.Length) pen += letterGap;
        }
        var last = result[^1];
        // Justification uses the final glyph's actual advance, unlike the anchor width.
        var shift = (last.Center + last.Source.Glyph.Advance * scale / 2) / 2;
        if (!double.IsFinite(shift) || !double.IsFinite(pen)) return null;
        for (var i = 0; i < result.Length; i++)
            result[i] = result[i] with { Center = result[i].Center - shift };
        return new Shape(result, pen);
    }

    internal static bool TryGetHorizontalDirection(
        IReadOnlyList<PositionedGlyph> glyphs, LineLabelScreenPart path, double anchor, double scale,
        out bool steep)
    {
        steep = false;
        if (!TryGetDirection(path, anchor, glyphs.Count,
                glyphs[0].BaselineX + glyphs[0].Glyph.Advance * scale / 2,
                glyphs[^1].BaselineX + glyphs[^1].Glyph.Advance * scale / 2, out var first, out var last))
            return false;
        steep = Math.Abs(last.Y - first.Y) > Math.Abs(last.X - first.X);
        return true;
    }

    internal static bool TryPlace(
        Shape shape, LineLabelScreenPart path, double anchor, ScreenPoint screenAnchor, double scale,
        out IReadOnlyList<CurvedGlyphLayout>? layouts)
    {
        layouts = null;
        var glyphs = shape.Glyphs;
        if (!TryGetDirection(path, anchor, glyphs.Count, glyphs[0].Center, glyphs[^1].Center,
                out var first, out var last)) return false;
        var flip = first.Y > last.Y;
        var placed = new CurvedGlyphLayout[glyphs.Count];
        for (var i = 0; i < glyphs.Count; i++)
        {
            var glyph = glyphs[i];
            var distance = anchor + (flip ? -glyph.Center : glyph.Center);
            if (!Fits(path, distance)) return false;
            var sample = path.Sample(distance);
            var tangent = sample.TangentDegreesScreen + (flip ? 180 : 0);
            var radians = tangent * Math.PI / 180;
            var cos = Math.Cos(radians);
            var sin = Math.Sin(radians);
            var halfAdvance = glyph.Source.Glyph.Advance / 2d;
            // Bake the reference quad's pivot translation into the Skia baseline.
            // Bitmap left/top and its padding are still applied by the renderer.
            var x = (-halfAdvance - (glyph.Upright ? 7 : 0)) * scale;
            var y = (glyph.Upright ? halfAdvance : -17) * scale;
            var baselineX = sample.Position.X - screenAnchor.X + x * cos - y * sin;
            var baselineY = sample.Position.Y - screenAnchor.Y + x * sin + y * cos;
            if (!double.IsFinite(baselineX) || !double.IsFinite(baselineY)) return false;
            placed[i] = new CurvedGlyphLayout(glyph.Source, baselineX, baselineY,
                tangent - (glyph.Upright ? 90 : 0));
        }
        layouts = placed;
        return true;
    }

    private static bool TryGetDirection(LineLabelScreenPart path, double anchor, int count,
        double firstCenter, double lastCenter, out ScreenPoint first, out ScreenPoint last)
    {
        first = last = default;
        if (count == 1)
        {
            first = path.Sample(anchor).Position;
            last = path.SegmentEndAt(anchor);
            return true;
        }
        var start = anchor + firstCenter;
        var end = anchor + lastCenter;
        if (!Fits(path, start) || !Fits(path, end)) return false;
        first = path.Sample(start).Position;
        last = path.Sample(end).Position;
        return true;
    }

    private static bool Fits(LineLabelScreenPart path, double distance) =>
        double.IsFinite(distance) && distance >= 0 && distance <= path.TotalLengthLogical;
}
