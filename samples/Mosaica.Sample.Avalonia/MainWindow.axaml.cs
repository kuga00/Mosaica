using Avalonia.Controls;
using Avalonia.Markup.Xaml;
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
    private readonly TextBlock _status;
    private readonly TextBlock _click;
    private bool _closingStarted;
    private readonly CancellationTokenSource _closing = new();

    public MainWindow() : this(SampleInputs.Default) { }

    internal MainWindow(SampleInputs inputs)
    {
        _inputs = inputs;
        AvaloniaXamlLoader.Load(this);
        _map = this.FindControl<MapControl>("MapView")!;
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
        Closing += OnClosing;
        _status.Text = "Loading map…";
        if (inputs.Archive is null)
            _map.StyleUri = inputs.Style;
        else
            Opened += OnOpened;
    }

    private async void OnOpened(object? sender, EventArgs args)
    {
        Opened -= OnOpened;
        var token = _closing.Token;
        try
        {
            var style = await Task.Run(() => _inputs.LoadMappedStyleAsync(token), token);
            if (!token.IsCancellationRequested) _map.SetMapStyle(style);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested) _status.Text = $"Could not load the map: {exception.Message}";
        }
    }

    private void OnLoadStateChanged(object? sender, MapLoadStateChangedEventArgs args)
    {
        _status.Text = args.Failures.Count == 0
            ? $"Map status: {args.State}"
            : $"Map status: {args.State} — {string.Join(" / ", args.Failures.Select(f =>
                f.SourceId is { } id ? $"{f.Kind} ({id}): {f.Reason}" : $"{f.Kind}: {f.Reason}"))}";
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
        _closing.Cancel();
        _closing.Dispose();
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
