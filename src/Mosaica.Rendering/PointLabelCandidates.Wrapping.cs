using System.Globalization;

namespace Mosaica.Rendering;

internal sealed partial class PointLabelCandidatePlanner
{
    private readonly record struct PointBreak(int End, double X, double Cost, int Previous, int Older);

    private List<List<GlyphItem>> WrapPointText(
        string text, List<GlyphItem> glyphs, double maxEm, double spacingEm)
    {
        // Use the glyph grid (24 units/em), independent of the output zoom and DPI.
        var spacing = spacingEm * 24;
        var limit = maxEm * 24;
        double total = 0;
        bool nondecreasing = true;
        foreach (var glyph in glyphs)
        {
            if (glyph.IsLineBreak) continue;
            var advance = glyph.Glyph.Advance + spacing;
            if (advance < 0) nondecreasing = false;
            total += advance;
        }

        var fits = nondecreasing && total > 0 && total <= limit && !text.Contains('\n');
        if (fits && !VerticalPointText.IsWhitespace(glyphs[0].CodePoint)
            && !VerticalPointText.IsWhitespace(glyphs[^1].CodePoint))
            return [glyphs];

        // Map UTF-16 grapheme boundaries to the prepared scalar indices. Vertical
        // punctuation substitutions are one-to-one; use the shaped scalar for breaks.
        var starts = StringInfo.ParseCombiningCharacters(text);
        var ends = new int[starts.Length + 1];
        var spaces = new bool[starts.Length];
        for (int c = 0; c < starts.Length; c++)
        {
            var stop = c + 1 == starts.Length ? text.Length : starts[c + 1];
            var index = ends[c];
            spaces[c] = true;
            for (int p = starts[c]; p < stop; p += char.IsHighSurrogate(text[p]) ? 2 : 1)
            {
                var g = glyphs[index++];
                spaces[c] &= g.IsLineBreak || VerticalPointText.IsWhitespace(g.CodePoint);
            }
            ends[c + 1] = index;
        }

        var lines = new List<List<GlyphItem>>();
        void AddLine(int first, int end)
        {
            while (first < end && spaces[first]) first++;
            while (first < end && spaces[end - 1]) end--;
            lines.Add(glyphs.GetRange(ends[first], ends[end] - ends[first]));
        }

        if (fits)
        {
            AddLine(0, starts.Length);
            return lines;
        }

        // Zero width still permits breaks, but never forces a split inside a word.
        var target = limit == 0 ? 0 : total / Math.Max(1, Math.Ceiling(total / limit));
        var choices = new List<PointBreak> { new(0, 0, 0, -1, -1) };
        double x = 0;
        int required = 0;
        for (int c = 0; c < starts.Length; c++)
        {
            var head = glyphs[ends[c]];
            if (!head.IsLineBreak && !VerticalPointText.IsWhitespace(head.CodePoint))
                for (int k = ends[c]; k < ends[c + 1]; k++)
                    x += glyphs[k].Glyph.Advance + spacing;

            int end = c + 1;
            if (end == starts.Length) break;
            if (!head.IsLineBreak && !AllowsPointBreak(head.CodePoint)
                && !(end + 1 < starts.Length && glyphs[ends[end]].CodePoint == '('))
                continue;

            Consider(end, false, head.IsLineBreak);
            if (head.IsLineBreak) required = choices.Count - 1;
        }

        Consider(starts.Length, true);
        for (int i = choices.Count - 1; i > 0; i = choices[i].Previous)
            AddLine(choices[choices[i].Previous].End, choices[i].End);
        lines.Reverse();
        return lines;

        void Consider(int end, bool final, bool mandatory = false)
        {
            double best = double.PositiveInfinity;
            int previous = required;
            for (int i = choices.Count - 1; i >= required; i = choices[i].Older)
            {
                _testHooks?.PointBreakCompared?.Invoke();
                var delta = x - choices[i].X - target;
                var error = delta * delta;
                if (final) error *= delta < 0 ? 0.5 : 2;
                // Earlier starts only widen this line when advances are nonnegative.
                if (nondecreasing && delta >= 0 && error >= best) break;
                var cost = choices[i].Cost + error;
                if (cost >= best) continue;
                best = cost;
                previous = i;
            }
            // Equal X gives identical future line widths. Keep the cheaper start
            // (latest on ties) for scans, but preserve Previous for reconstruction.
            int older = choices.Count - 1;
            if (!final && !mandatory && x == choices[older].X)
            {
                if (best > choices[older].Cost) return;
                older = choices[older].Older;
            }
            choices.Add(new PointBreak(end, x, best, previous, older));
        }
    }

    private static bool AllowsPointBreak(int value) => value is
        ' ' or '&' or ')' or '+' or '-' or '/' or 0xAD or 0xB7 or 0x200B or 0x2010 or 0x2013 or 0x2027
        // Unicode 17.0 Scripts.txt (Han, Kana, Bopomofo, Yi, Khitan Small Script,
        // Nushu, Tangut) and Blocks.txt (CJK forms, punctuation, radicals, enclosed
        // symbols, kana extensions, vertical and halfwidth/fullwidth forms).
        or >= 0x2EA and <= 0x2EB
        or >= 0x2E80 and <= 0x2FDF
        or >= 0x2FF0 and <= 0x303F
        or >= 0x3041 and <= 0x3096
        or >= 0x309D and <= 0x309F
        or >= 0x30A1 and <= 0x30FA
        or >= 0x30FD and <= 0x30FF
        or >= 0x3105 and <= 0x312F
        or >= 0x31A0 and <= 0x4DBF
        or >= 0x4E00 and <= 0xA48C
        or >= 0xA490 and <= 0xA4C6
        or >= 0xF900 and <= 0xFA6D
        or >= 0xFA70 and <= 0xFAD9
        or >= 0xFE10 and <= 0xFE1F
        or >= 0xFE30 and <= 0xFE4F
        or >= 0xFF00 and <= 0xFFEF
        or >= 0x16FE0 and <= 0x18CD5
        or >= 0x18CFF and <= 0x18D1E
        or >= 0x18D80 and <= 0x18DF2
        or >= 0x1AFF0 and <= 0x1B2FB
        or >= 0x1F200 and <= 0x1F2FF
        or >= 0x20000 and <= 0x2A6DF
        or >= 0x2A700 and <= 0x2B81D
        or >= 0x2B820 and <= 0x2CEAD
        or >= 0x2CEB0 and <= 0x2EBE0
        or >= 0x2EBF0 and <= 0x2EE5D
        or >= 0x2F800 and <= 0x2FA1D
        or >= 0x30000 and <= 0x3134A
        or >= 0x31350 and <= 0x33479;
}
