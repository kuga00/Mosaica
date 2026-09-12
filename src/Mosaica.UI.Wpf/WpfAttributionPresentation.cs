using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Mosaica.Control;

namespace Mosaica.UI.Wpf;

internal readonly record struct WpfAttributionHitTarget(Rect Bounds, Uri Uri, int EntryIndex, int LinkIndex, ulong Revision);

/// <summary>
/// Immutable attribution text and hit geometry captured with a WPF accepted
/// presentation.  The arrays are copied and exposed read-only so a later
/// snapshot cannot mutate the layout belonging to an earlier accepted tuple.
/// </summary>
internal sealed class WpfAttributionLayout
{
    internal WpfAttributionLayout(
        ulong revision,
        Rect backgroundBounds,
        IReadOnlyList<WpfAttributionTextLine> lines,
        IReadOnlyList<WpfAttributionHitTarget> targets)
    {
        Revision = revision;
        BackgroundBounds = backgroundBounds;
        Lines = Array.AsReadOnly(lines?.ToArray() ?? throw new ArgumentNullException(nameof(lines)));
        Targets = Array.AsReadOnly(targets?.ToArray() ?? throw new ArgumentNullException(nameof(targets)));
    }

    internal ulong Revision { get; }
    internal Rect BackgroundBounds { get; }
    internal IReadOnlyList<WpfAttributionTextLine> Lines { get; }
    internal IReadOnlyList<WpfAttributionHitTarget> Targets { get; }
}

internal readonly record struct WpfAttributionTextLine(
    string Text,
    Point Origin,
    double Width,
    double Height);

/// <summary>
/// Creates and draws an immutable attribution layout.  It intentionally owns
/// no current snapshot or hit targets; those belong to WpfAcceptedPresentation.
/// </summary>
internal static class WpfAttributionPresentation
{
    private const double FontSize = 11;
    private const double Padding = 4;
    private const double LineGap = 2;
    private static readonly Typeface Typeface = new("Segoe UI");
    private static readonly Brush Foreground = Brushes.White;
    private static readonly Brush Background = new SolidColorBrush(Color.FromArgb(190, 0, 0, 0));

    internal static WpfAttributionLayout CreateLayout(AttributionSnapshot snapshot, Size logicalSize)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return BuildLayout(snapshot, logicalSize);
    }

    internal static void Draw(DrawingContext context, WpfAttributionLayout layout)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(layout);
        if (layout.BackgroundBounds.IsEmpty) return;

        context.DrawRectangle(Background, null, layout.BackgroundBounds);
        foreach (var line in layout.Lines)
            context.DrawText(CreateText(line.Text), line.Origin);
    }

    internal static bool TryGetTarget(
        WpfAttributionLayout? layout,
        Point point,
        ulong revision,
        out WpfAttributionHitTarget target)
    {
        if (layout is null || layout.Revision != revision)
        {
            target = default;
            return false;
        }
        foreach (var candidate in layout.Targets)
        {
            if (candidate.Revision == revision && candidate.Bounds.Contains(point))
            {
                target = candidate;
                return true;
            }
        }
        target = default;
        return false;
    }

    private static WpfAttributionLayout BuildLayout(AttributionSnapshot snapshot, Size logicalSize)
    {
        if (logicalSize.Width <= 0 || logicalSize.Height <= 0 || snapshot.Entries.Count == 0)
            return new WpfAttributionLayout(snapshot.Revision, Rect.Empty, [], []);

        var lines = new FormattedText[snapshot.Entries.Count];
        var width = 0d;
        var height = Padding * 2;
        for (var index = 0; index < lines.Length; index++)
        {
            lines[index] = CreateText(snapshot.Entries[index].DisplayText);
            width = Math.Max(width, lines[index].WidthIncludingTrailingWhitespace);
            height += lines[index].Height;
            if (index > 0) height += LineGap;
        }

        width += Padding * 2;
        var origin = new Point(Math.Max(0, logicalSize.Width - width), Math.Max(0, logicalSize.Height - height));
        var backgroundBounds = new Rect(origin, new Size(width, height));

        var textLines = new WpfAttributionTextLine[lines.Length];
        var targets = new List<WpfAttributionHitTarget>();
        var y = origin.Y + Padding;
        for (var entryIndex = 0; entryIndex < snapshot.Entries.Count; entryIndex++)
        {
            var entry = snapshot.Entries[entryIndex];
            var line = lines[entryIndex];
            var lineOrigin = new Point(origin.X + Padding, y);
            textLines[entryIndex] = new WpfAttributionTextLine(
                entry.DisplayText,
                lineOrigin,
                line.WidthIncludingTrailingWhitespace,
                line.Height);
            AddLinkTargets(targets, entry, entryIndex, lineOrigin, line.Height,
                line.WidthIncludingTrailingWhitespace, snapshot.Revision);
            y += line.Height + LineGap;
        }

        return new WpfAttributionLayout(snapshot.Revision, backgroundBounds, textLines, targets);
    }

    private static void AddLinkTargets(
        List<WpfAttributionHitTarget> targets,
        AttributionEntry entry,
        int entryIndex,
        Point origin,
        double lineHeight,
        double lineWidth,
        ulong revision)
    {
        var searchStart = 0;
        for (var linkIndex = 0; linkIndex < entry.Links.Count; linkIndex++)
        {
            var link = entry.Links[linkIndex];
            var found = entry.DisplayText.IndexOf(link.Label, searchStart, StringComparison.Ordinal);
            Rect bounds;
            if (found >= 0)
            {
                var prefixWidth = Measure(entry.DisplayText[..found]);
                var labelWidth = Math.Max(1, Measure(link.Label));
                bounds = new Rect(origin.X + prefixWidth, origin.Y, labelWidth, lineHeight);
                searchStart = found + link.Label.Length;
            }
            else
            {
                var segmentWidth = Math.Max(1, lineWidth / Math.Max(1, entry.Links.Count));
                bounds = new Rect(origin.X + segmentWidth * linkIndex, origin.Y, segmentWidth, lineHeight);
            }
            targets.Add(new WpfAttributionHitTarget(bounds, link.Uri, entryIndex, linkIndex, revision));
        }
    }

    private static FormattedText CreateText(string text) => new(
        text,
        CultureInfo.InvariantCulture,
        FlowDirection.LeftToRight,
        Typeface,
        FontSize,
        Foreground,
        1.0);

    private static double Measure(string text) => text.Length == 0 ? 0 : CreateText(text).WidthIncludingTrailingWhitespace;
}
