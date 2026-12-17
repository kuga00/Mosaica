using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.UI.Avalonia;

namespace Mosaica.Sample.Avalonia;

public sealed partial class MainWindow : Window
{
    private static readonly LngLat TokyoStation = new(139.767, 35.681);
    private readonly SampleInputs _inputs;
    private readonly MapControl _map;
    private readonly MapModel _model;
    private readonly Button _gsiProvider;
    private readonly Button _osmProvider;
    private readonly TextBlock _status;
    private readonly TextBlock _click;
    private bool _closingStarted;
    private bool? _isGsi;

    public MainWindow() : this(SampleInputs.Empty) { }

    internal MainWindow(SampleInputs inputs)
    {
        _inputs = inputs;
        AvaloniaXamlLoader.Load(this);
        _map = this.FindControl<MapControl>("MapView")!;
        _gsiProvider = this.FindControl<Button>("GsiProvider")!;
        _osmProvider = this.FindControl<Button>("OsmProvider")!;
        _gsiProvider.IsEnabled = inputs.GsiStyle is not null;
        _osmProvider.IsEnabled = inputs.OsmStyle is not null;
        _status = this.FindControl<TextBlock>("LoadStatus")!;
        _click = this.FindControl<TextBlock>("ClickResult")!;
        _map.Center = TokyoStation;
        // The range given at startup is set through the public properties only.
        if (inputs.MinimumZoom is { } minimum) _map.MinimumZoom = minimum;
        if (inputs.MaximumZoom is { } maximum) _map.MaximumZoom = maximum;
        _model = _map.Map;
        _model.AddOverlay(new MapMarker("tokyo-station", TokyoStation, new MapOverlayColor(212, 50, 43, 255),
            diameter: 20, strokeColor: new MapOverlayColor(255, 255, 255, 255), strokeWidth: 2));
        _model.LoadStateChanged += OnLoadStateChanged;
        _model.Clicked += OnMapClicked;
        _gsiProvider.Click += OnGsiClicked;
        _osmProvider.Click += OnOsmClicked;
        Closing += OnClosing;
        if (_gsiProvider.IsEnabled || _osmProvider.IsEnabled)
            SelectProvider(gsi: _gsiProvider.IsEnabled);
        else
            _status.Text = "No style specified: " + SampleInputs.Usage;
    }

    private void OnGsiClicked(object? sender, RoutedEventArgs args) => SelectProvider(gsi: true);
    private void OnOsmClicked(object? sender, RoutedEventArgs args) => SelectProvider(gsi: false);

    private void SelectProvider(bool gsi)
    {
        var uri = gsi ? _inputs.GsiStyle : _inputs.OsmStyle;
        if (uri is null || _isGsi == gsi) return;
        _isGsi = gsi;
        _gsiProvider.Background = gsi ? Brushes.LightBlue : Brushes.White;
        _osmProvider.Background = gsi ? Brushes.White : Brushes.LightBlue;
        _map.StyleUri = null;
        _map.StyleLoadOptions = gsi && _inputs.GsiArchive is { } archive
            ? new MapStyleLoadOptions { MapResourceUri = key => key == _inputs.GsiArchiveKey ? archive : null }
            : null;
        _click.Text = "Click the map or a marker.";
        _status.Text = "Loading map…";
        _map.StyleUri = uri;
    }

    private void OnLoadStateChanged(object? sender, MapLoadStateChangedEventArgs args)
    {
        if (_map.StyleUri is null) return;
        _status.Text = args.Failures.Count == 0
            ? $"Map status: {args.State}"
            : $"Map status: {args.State} — {string.Join(" / ", args.Failures.Select(f => $"{f.Kind}: {f.Reason}"))}";
    }

    private void OnMapClicked(object? sender, MapClickedEventArgs args)
    {
        var ids = args.Overlays.Count == 0 ? "no overlays" : string.Join(", ", args.Overlays.Select(overlay => overlay.Id));
        _click.Text = FormattableString.Invariant(
            $"Clicked: longitude {args.Location.Longitude:F6}, latitude {args.Location.Latitude:F6} — {ids}");
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs args)
    {
        args.Cancel = true;
        if (_closingStarted) return;
        _closingStarted = true;
        _gsiProvider.Click -= OnGsiClicked;
        _osmProvider.Click -= OnOsmClicked;
        _model.Clicked -= OnMapClicked;
        _model.LoadStateChanged -= OnLoadStateChanged;
        try { await _map.DisposeAsync(); }
        catch (Exception exception) { Console.Error.WriteLine(exception); }
        finally
        {
            Closing -= OnClosing;
            Close();
        }
    }
}
