using System.Diagnostics;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using Mosaica.Control;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Wpf;

internal sealed partial class WpfMap
{
    private static readonly Brush LinkBrush = CreateLinkBrush();
    private readonly HashSet<int> _linkTouches = [];
    private AttributionEntry[] _credits = [];

    /// <summary>Opens a credit link. Replaced only by checks that must not start a browser.</summary>
    internal Action<Uri> OpenLink { get; set; } = static uri =>
    {
        using var browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    };

    internal string Attribution => string.Join(" · ", _credits.Select(entry => entry.DisplayText));

    internal void SetAttribution(AttributionSnapshot attribution)
    {
        AttributionEntry[] credits = attribution.SupplementalEntry is { } supplement
            ? [.. attribution.Entries, supplement] : [.. attribution.Entries];
        // Keep a link that is being pressed when the same credits arrive with a new picture.
        if (credits.SequenceEqual(_credits)) return;
        _credits = credits;
        var inlines = _attribution.Inlines;
        inlines.Clear();
        foreach (var credit in credits)
        {
            if (inlines.Count > 0) inlines.Add(new LineBreak());
            foreach (var part in AttributionText.Split(credit))
                inlines.Add(part.Uri is { } uri ? CreateLink(part.Text, uri) : new Run(part.Text));
        }
        MapBitmap.InvalidateAndTransform(_attribution, Matrix.Identity);
    }

    private Hyperlink CreateLink(string text, Uri uri)
    {
        var link = new Hyperlink(new Run(text))
        {
            NavigateUri = uri,
            Foreground = LinkBrush,
            TextDecorations = TextDecorations.Underline,
        };
        link.RequestNavigate += (_, e) =>
        {
            // Otherwise a surrounding Frame would show the page inside the app.
            e.Handled = true;
            try { OpenLink(uri); }
            catch (Exception error) when (!MapStyle.IsFatal(error)) { ReportFault(error); }
        };
        return link;
    }

    // WPF turns an unhandled touch into mouse input, which presses the link.
    private bool LeaveTouchToLink(int id, object source)
    {
        if (!_touch.HasContacts && source is Hyperlink or TextElement { Parent: Hyperlink })
        {
            _linkTouches.Add(id);
            return true;
        }
        _linkTouches.Remove(id);
        return false;
    }

    private static Brush CreateLinkBrush()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0x00, 0x50, 0xb3));
        brush.Freeze();
        return brush;
    }
}
