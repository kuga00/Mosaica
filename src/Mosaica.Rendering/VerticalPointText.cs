namespace Mosaica.Rendering;

/// <summary>Character decisions for vertical point labels before requesting glyphs.</summary>
internal static class VerticalPointText
{
    internal static bool HasUprightCharacter(IReadOnlyList<int> codePoints)
    {
        foreach (var codePoint in codePoints)
            if (IsUprightCharacter(codePoint)) return true;
        return false;
    }

    internal static IReadOnlyList<int> ReplacePunctuation(IReadOnlyList<int> codePoints)
    {
        int[]? replaced = null;
        for (var i = 0; i < codePoints.Count; i++)
        {
            var codePoint = codePoints[i];
            var replacement = VerticalPunctuation(codePoint);
            if (replacement == codePoint
                || (i > 0 && !AllowsPunctuationReplacement(codePoints[i - 1]))
                || (i + 1 < codePoints.Count && !AllowsPunctuationReplacement(codePoints[i + 1])))
                continue;
            replaced ??= codePoints.ToArray();
            replaced[i] = replacement;
        }
        return replaced ?? codePoints;
    }

    // ECMAScript whitespace and Script=Arabic match the reference point shaping.
    internal static bool StaysUpright(int codePoint) =>
        !IsWhitespace(codePoint) && !IsComplexShaping(codePoint);

    internal static bool IsWhitespace(int codePoint) =>
        codePoint is >= 0x9 and <= 0xD or 0x20 or 0xA0 or 0x1680 or >= 0x2000 and <= 0x200A
            or 0x2028 or 0x2029 or 0x202F or 0x205F or 0x3000 or 0xFEFF;

    internal static bool IsComplexShaping(int codePoint) => Contains(VerticalTextTables.Arabic, codePoint);

    internal static bool IsUprightCharacter(int codePoint) => Contains(VerticalTextTables.Upright, codePoint);

    // Mosaica policy: use vertical forms only next to upright or replaceable characters.
    // Unicode Vertical_Orientation does not prescribe this neighbor rule.
    private static bool AllowsPunctuationReplacement(int codePoint) =>
        IsUprightCharacter(codePoint) || VerticalPunctuation(codePoint) != codePoint;

    private static bool Contains(ReadOnlySpan<(int Start, int End)> ranges, int codePoint)
    {
        var left = 0;
        var right = ranges.Length - 1;
        while (left <= right)
        {
            var middle = left + (right - left) / 2;
            var (start, end) = ranges[middle];
            if (codePoint < start) right = middle - 1;
            else if (codePoint > end) left = middle + 1;
            else return true;
        }
        return false;
    }

    // Inverse single-code-point UCD vertical forms, with selected width aliases.
    internal static int VerticalPunctuation(int codePoint) => VerticalTextTables.VerticalPunctuation(codePoint);
}
