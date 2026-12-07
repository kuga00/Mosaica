using Avalonia.Controls;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.UI.Avalonia;

namespace Mosaica.Demo.Avalonia;

internal sealed record StyleEntryOptions(Uri Style, Uri? MappedArchive)
{
    private const string GsiArchiveKey = "pmtiles://https://cyberjapandata.gsi.go.jp/xyz/optimal_bvmap-v1/optimal_bvmap-v1.pmtiles";

    internal static bool TryParse(string[] args, out StyleEntryOptions? options)
    {
        options = null;
        if (args.Length is not (2 or 4) || !Uri.TryCreate(args[1], UriKind.Absolute, out var style)
            || style.Scheme is not ("http" or "https" or "file") || style.Fragment.Length != 0) return false;
        Uri? mapped = null;
        if (args.Length == 4)
        {
            if (args[2] != "--pmtiles-map" || !Path.IsPathFullyQualified(args[3]) || !File.Exists(args[3])) return false;
            mapped = new Uri(Path.GetFullPath(args[3]), UriKind.Absolute);
        }
        options = new(style, mapped);
        return true;
    }

    internal MapStyleLoadOptions LoadOptions => new()
    {
        MapResourceUri = MappedArchive is { } archive ? key =>
            string.Equals(key, GsiArchiveKey, StringComparison.Ordinal) ? archive : null : null,
    };
}

internal sealed class StyleEntryWindow : Window
{
    private readonly MapControl _map;
    private bool _shutdownStarted;
    private bool _shutdownFinished;

    internal StyleEntryWindow(StyleEntryOptions options)
    {
        Title = "Mosaica — style entry";
        Width = 1280;
        Height = 800;
        _map = new MapControl { Center = new LngLat(139.7671, 35.6812), Zoom = 14 };
        _map.LoadStateChanged += OnMapLoadStateChanged;
        Content = _map;
        _map.StyleLoadOptions = options.LoadOptions;
        _map.StyleUri = options.Style;
    }

    private void OnMapLoadStateChanged(object? sender, MapLoadStateChangedEventArgs args) =>
        Title = args.Failures.Count == 0 ? $"Mosaica — {args.State}"
            : $"Mosaica — {args.State}: {args.Failures[0].Reason}";

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_shutdownFinished) return;
        e.Cancel = true;
        if (_shutdownStarted) return;
        _shutdownStarted = true;
        _ = CloseAsync();
    }

    private async Task CloseAsync()
    {
        _map.LoadStateChanged -= OnMapLoadStateChanged;
        try { await _map.DisposeAsync(); }
        finally
        {
            _shutdownFinished = true;
            Close();
        }
    }
}
