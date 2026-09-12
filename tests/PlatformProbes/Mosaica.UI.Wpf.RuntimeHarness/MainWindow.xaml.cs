using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.IO;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.UI.Wpf;

namespace Mosaica.UI.Wpf.RuntimeHarness;

internal sealed partial class MainWindow : Window
{
    internal const string BaseTitle = "WPF architecture proof — not a public sample";
    internal const string InteractiveReadyTitle =
        "WPF architecture proof — not a public sample — interactive-ready";
    internal const string InteractiveReadySignal =
        "interactive-ready: map, marker, polyline, polygon, attribution";

    private readonly WpfMapControl _mapControl;
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? _disposeFault;
    private Exception? _loadFault;

    internal MainWindow()
    {
        InitializeComponent();
        _mapControl = new WpfMapControl();
        MapHost.Children.Add(_mapControl);
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    internal WpfMapControl MapControl => _mapControl;
    internal TextBlock StatusElement => StatusText;
    internal Border StatusVisual => StatusBorder;
    internal Task DisposeCompletion => _disposeCompletion.Task;
    internal Exception? DisposeFaultForTesting => _disposeFault;
    internal Exception? LoadFaultForTesting => _loadFault;
    internal bool InteractiveReadyForTesting { get; private set; }
    internal event Action<Exception>? LoadFailedForTesting;
    internal Task? CloseTaskForTesting { get; set; }

    internal void MarkInteractiveReadyForTesting()
    {
        if (!Dispatcher.CheckAccess())
            throw new InvalidOperationException("Interactive-ready must be published on the WPF dispatcher.");
        if (InteractiveReadyForTesting) return;

        // The supervisor calls this only after rendering and inspecting the
        // actual visual root.  The title is therefore a same-executable
        // readiness signal for the no-args launch gate, while retaining the
        // architecture-proof disclaimer.
        InteractiveReadyForTesting = true;
        Title = InteractiveReadyTitle;
        StatusText.Text = $"WPF architecture proof — not a public sample • {InteractiveReadySignal}";
        var nativeHandle = new WindowInteropHelper(this).Handle;
        var readyFile = Environment.GetEnvironmentVariable("MOSAICA_WPF_READY_FILE");
        if (!string.IsNullOrWhiteSpace(readyFile))
            File.WriteAllText(readyFile, $"{InteractiveReadySignal}|hwnd={nativeHandle.ToInt64()}");
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        _ = sender;
        _ = args;
        try
        {
            MapControl.SetContentForTesting(SyntheticMapContent.Create());
            MapControl.ModelForTesting.SetCamera(new MapCamera(new LngLat(0, 0), 2));
            MapControl.ModelForTesting.AddOverlay(new MapMarker(
                "synthetic-marker",
                new LngLat(0, 0),
                new MapOverlayColor(230, 70, 70, 255),
                diameter: 16,
                zIndex: 3));
            MapControl.ModelForTesting.AddOverlay(new MapPolyline(
                "synthetic-line",
                [new LngLat(-4, -2), new LngLat(4, 2)],
                new MapOverlayColor(70, 185, 235, 255),
                width: 5,
                zIndex: 1));
            MapControl.ModelForTesting.AddOverlay(new MapPolygon(
                "synthetic-polygon",
                [new LngLat(-2, 1), new LngLat(2, 1), new LngLat(2, -1), new LngLat(-2, -1)],
                [],
                new MapOverlayColor(80, 205, 115, 190),
                fillOpacity: 0.8,
                zIndex: 2));
            await MapControl.StartForTesting();
            var dpi = VisualTreeHelper.GetDpi(MapControl);
            var scale = double.IsFinite(dpi.DpiScaleX) && dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
            MapControl.ModelForTesting.SetViewport(new MapViewport(
                Math.Max(1, MapControl.ActualWidth),
                Math.Max(1, MapControl.ActualHeight),
                scale));
        }
        catch (Exception exception)
        {
            _loadFault ??= exception;
            try { LoadFailedForTesting?.Invoke(exception); }
            catch (Exception callbackException) { _loadFault ??= callbackException; }
            StatusText.Text = $"WPF architecture proof failed: {exception.Message}";
            CloseTaskForTesting = Task.CompletedTask;
        }
    }

    private async void OnClosed(object? sender, EventArgs args)
    {
        _ = sender;
        _ = args;
        try { await MapControl.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) { _disposeFault ??= exception; }
        finally
        {
            try { _ = Dispatcher.BeginInvoke(new Action(() => Application.Current?.Shutdown())); }
            catch (Exception exception) { _disposeFault ??= exception; }
            _disposeCompletion.TrySetResult();
        }
    }
}
