namespace Mosaica.Control;

/// <summary>Part of a displayed credit. It is a link when <see cref="Uri"/> is set.</summary>
internal readonly record struct AttributionTextPart(string Text, Uri? Uri = null);

internal static class AttributionText
{
    /// <summary>Divides a credit into plain text and links, in display order. Links whose label is not in the text follow it.</summary>
    internal static IReadOnlyList<AttributionTextPart> Split(AttributionEntry entry)
    {
        var text = entry.DisplayText;
        var found = new List<(int Start, AttributionLink Link)>();
        var missing = new List<AttributionLink>();
        var next = 0;
        foreach (var link in entry.Links)
        {
            // Equal labels belong to successive links, but links can also be declared in another order.
            var start = Find(link.Label, next);
            if (start < 0) start = Find(link.Label, 0);
            if (start < 0)
            {
                missing.Add(link);
                continue;
            }
            found.Add((start, link));
            next = start + link.Label.Length;
        }

        var parts = new List<AttributionTextPart>();
        var end = 0;
        foreach (var (start, link) in found.OrderBy(static item => item.Start))
        {
            if (start > end) parts.Add(new(text[end..start]));
            parts.Add(new(link.Label, link.Uri));
            end = start + link.Label.Length;
        }
        if (end < text.Length) parts.Add(new(text[end..]));
        foreach (var link in missing)
        {
            parts.Add(new(" · "));
            parts.Add(new(link.Label, link.Uri));
        }
        return parts;

        int Find(string label, int from)
        {
            while ((from = text.IndexOf(label, from, StringComparison.Ordinal)) >= 0)
            {
                var limit = from + label.Length;
                if (!found.Any(item => item.Start < limit && from < item.Start + item.Link.Label.Length)) return from;
                from++;
            }
            return -1;
        }
    }
}
