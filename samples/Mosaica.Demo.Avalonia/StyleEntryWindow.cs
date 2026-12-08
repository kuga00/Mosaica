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
    // One opaque green pixel; the public marker API supplies its logical size.
    private const string PinPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAEElEQVR4AQEFAPr/ABiRRv8DowHvABWc0QAAAABJRU5ErkJggg==";
    private readonly MapControl _map;
    private readonly MapModel _windowMap;
    private string _loadTitle = "style entry";
    private string _clickTitle = "";
    private string _overlayNote = "";
    private bool _shutdownStarted;
    private bool _shutdownFinished;

    internal StyleEntryWindow(StyleEntryOptions options)
    {
        Title = "Mosaica — style entry";
        Width = 1280;
        Height = 800;
        _map = new MapControl { Center = new LngLat(139.7671, 35.6812), Zoom = 14 };
        _windowMap = _map.Map;
        _windowMap.LoadStateChanged += OnMapLoadStateChanged;
        _windowMap.Clicked += OnMapClicked;
        AddExampleOverlays();
        Content = _map;
        _map.StyleLoadOptions = options.LoadOptions;
        _map.StyleUri = options.Style;
    }

    private void AddExampleOverlays()
    {
        var c = _map.Center;
        LngLat At(double lng, double lat) => new(c.Longitude + lng, c.Latitude + lat);
        _windowMap.AddOverlay(new MapPolygon("area",
            [At(-.003,-.002), At(.003,-.002), At(.003,.002), At(-.003,.002)], [], new(35, 116, 169, 180)));
        _windowMap.AddOverlay(new MapPolyline("road", [At(-.004,0), At(.004,0)], new(255, 229, 122, 255), 7, zIndex: 1));
        var icon = new MapMarkerIcon(Convert.FromBase64String(PinPng), 20, 20);
        var text = new MapMarkerText("東京都", new(170, 29, 52, 255));
        try { _windowMap.AddOverlay(new MapMarker("pin", c, new(245, 245, 245, 255), icon, text, zIndex: 2)); }
        catch (ArgumentException exception)
        {
            _overlayNote = $" — {exception.Message}";
            _windowMap.AddOverlay(new MapMarker("pin", c, new(245, 245, 245, 255), icon, null, zIndex: 2));
        }
    }

    private void OnMapLoadStateChanged(object? sender, MapLoadStateChangedEventArgs args)
    {
        _loadTitle = args.Failures.Count == 0 ? $"{args.State}" : $"{args.State}: {args.Failures[0].Reason}";
        UpdateTitle();
    }

    private void OnMapClicked(object? sender, MapClickedEventArgs args)
    {
        _clickTitle = " — Click: " + (args.Overlays.Count == 0 ? "(none)" : string.Join(", ", args.Overlays.Select(o => o.Id)));
        UpdateTitle();
    }

    private void UpdateTitle() => Title = $"Mosaica — {_loadTitle}{_clickTitle}{_overlayNote}";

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
        _windowMap.LoadStateChanged -= OnMapLoadStateChanged;
        _windowMap.Clicked -= OnMapClicked;
        try { await _map.DisposeAsync(); }
        finally
        {
            _shutdownFinished = true;
            Close();
        }
    }
}
