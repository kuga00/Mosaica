using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Wpf.LibreProbe;

/// <summary>Checks the public map control the way an app uses it.</summary>
internal sealed partial class ControlCheck(Window window, CancellationToken token)
{
    private const string Namespaces =
        "xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:mosaica=\"clr-namespace:Mosaica.UI.Wpf;assembly=Mosaica.UI.Wpf\"";
    private static readonly Uri First = new("https://fixture.invalid/first.json");
    private static readonly Uri Second = new("https://fixture.invalid/second.json");

    internal static async Task RunAsync(Window window, string scenario, CancellationToken token)
    {
        var check = new ControlCheck(window, token);
        switch (scenario)
        {
            case "xaml": await check.Xaml(); break;
            case "camera": await check.Camera(); break;
            case "source": await check.SourceChangesValue(); break;
            case "zoom": await check.ZoomRange(); break;
            case "style": await check.Styles(); break;
            case "attribution": await check.Attribution(); break;
            case "layout": await check.Layout(); break;
            case "dispose": await check.Dispose(); break;
            case "links": await check.Links(); break;
            case "tabs": await check.Tabs(); break;
            case "away-changes": await check.ChangesWhileAway(); break;
            case "away-loading": await check.LeavesWhileLoading(); break;
            case "away-dispose": await check.DisposesWhileAway(); break;
            default: throw new ArgumentException($"Unknown control check: {scenario}", nameof(scenario));
        }
        Console.WriteLine($"CONTROL PASS {scenario}");
    }

    private async Task Xaml()
    {
        using var client = new HttpClient(new StyleServer());
        var map = (MapControl)XamlReader.Parse(
            $"<mosaica:MapControl {Namespaces} Zoom=\"3\" MaximumZoom=\"10\" StyleUri=\"{First}\" AttributionDisplayMode=\"Default\" />");
        map.StyleLoadOptions = new MapStyleLoadOptions { HttpClient = client };
        Require(map.Focusable && map.FocusVisualStyle is null, "The focus defaults are wrong.");
        window.Content = map;
        await Until(() => map.Map.LoadState == MapLoadState.Loaded);
        Require(map.Zoom == 3 && map.MaximumZoom == 10 && map.Map.Camera.Zoom == 3, "XAML values did not reach the map.");
        Require(Program.PresentedBitmap(map.InnerMap).PixelWidth > 0, "No map was drawn.");
        await map.DisposeAsync();
    }

    private async Task Camera()
    {
        var source = new CameraSource { Center = new LngLat(5, 6), Zoom = 4 };
        var map = new MapControl();
        Bind(map, source, BindingMode.TwoWay);
        // Both halves reach a map that nobody has read yet.
        Require(map.Map.Camera == new MapCamera(new LngLat(5, 6), 4), "The bound values did not reach the map.");

        // A move made through the map before it starts is not lost, and a later property keeps its other half.
        map.Map.SetCamera(new MapCamera(new LngLat(7, 8), 4));
        map.Zoom = 5;
        Require(map.Map.Camera == new MapCamera(new LngLat(7, 8), 5), "One property overwrote the other half of the camera.");
        await Until(() => map.Center == new LngLat(7, 8) && source.Center == map.Center && source.Zoom == 5);
        await Show(map);

        map.Center = new LngLat(10, 11);
        map.Zoom = 6;
        Require(map.Map.Camera == new MapCamera(new LngLat(10, 11), 6), "Setting both values lost one of them.");

        map.Map.SetCamera(new MapCamera(new LngLat(12, 13), 7));
        await Until(() => source.Center == new LngLat(12, 13) && source.Zoom == 7);

        object? inputSource = null;
        map.AddHandler(UIElement.MouseWheelEvent, new MouseWheelEventHandler((_, args) => inputSource = args.Source), true);
        await MoveMouse(map, new Point(200, 150));
        Wheel(map, 120);
        await Until(() => source.Zoom > 7 && source.Zoom == map.Map.Camera.Zoom && map.Zoom == source.Zoom);
        Require(ReferenceEquals(inputSource, map), "Input events exposed the inner element.");

        var beforeDrag = source.Center;
        Press(map, Mouse.MouseDownEvent);
        await MoveMouse(map, new Point(260, 150));
        map.InnerMap.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseMoveEvent });
        await Until(() => source.Center != beforeDrag);
        Press(map, Mouse.MouseUpEvent);
        await Until(() => !map.InnerMap.IsPanning && source.Center == map.Map.Camera.Center);

        // The bindings survive user input, and the returned values send no second move.
        Require(BindingOperations.IsDataBound(map, MapControl.CenterProperty)
            && BindingOperations.IsDataBound(map, MapControl.ZoomProperty), "User input removed a binding.");
        var revision = map.InnerMap.Revision;
        await Idle(map);
        Require(map.InnerMap.Revision == revision, "A returned value moved the map again.");
        source.Zoom = 5;
        source.Center = new LngLat(1, 2);
        Require(map.Map.Camera == new MapCamera(new LngLat(1, 2), 5), "The source no longer moves the map.");

        // A one-way source stays attached too, without receiving the value.
        Bind(map, source, BindingMode.OneWay);
        map.Map.SetCamera(new MapCamera(new LngLat(3, 4), 6));
        await Until(() => map.Zoom == 6 && map.Center == new LngLat(3, 4));
        Require(source.Zoom == 5, "A one-way binding wrote to its source.");
        source.Zoom = 4;
        Require(map.Map.Camera == new MapCamera(new LngLat(3, 4), 4), "A one-way source was detached by a map move.");
        Require(MapControl.ZoomProperty.GetMetadata(map) is FrameworkPropertyMetadata { BindsTwoWayByDefault: false },
            "The default binding direction changed.");
        await map.DisposeAsync();
    }

    // The source keeps whole zoom levels, so the value that returns differs from the one the map sent.
    private async Task SourceChangesValue()
    {
        var source = new CameraSource { Zoom = 4, WholeZoom = true };
        var map = new MapControl();
        Bind(map, source, BindingMode.TwoWay);
        await Show(map);
        map.Map.SetCamera(new MapCamera(default, 6.3));
        await Until(() => map.Zoom == 6 && map.Map.Camera.Zoom == 6);

        // App code that moves the map from a change notice wins over the value being returned.
        var reacted = false;
        DependencyPropertyDescriptor.FromProperty(MapControl.CenterProperty, typeof(MapControl))
            .AddValueChanged(map, (_, _) =>
            {
                if (reacted) return;
                reacted = true;
                map.Zoom = 9;
            });
        map.Map.SetCamera(new MapCamera(new LngLat(20, 10), 7));
        await Until(() => reacted);
        await Idle(map);
        Require(map.Zoom == 9 && map.Map.Camera == new MapCamera(new LngLat(20, 10), 9), "A reentrant change was lost.");
        await map.DisposeAsync();
    }

    private async Task ZoomRange()
    {
        foreach (var value in new[] { double.NaN, double.PositiveInfinity, -0.1, 30.1 })
        {
            var invalid = new MapControl();
            Throws<ArgumentOutOfRangeException>(() => invalid.MinimumZoom = value);
            Throws<ArgumentOutOfRangeException>(() => invalid.MaximumZoom = value);
            Throws<ArgumentException>(() => invalid.SetValue(MapControl.MinimumZoomProperty, value));
            Require(invalid.MinimumZoom == 0 && invalid.MaximumZoom == 30, "A rejected limit was kept.");
            await invalid.DisposeAsync();
        }

        var limitsFirst = new MapControl { MinimumZoom = 3, MaximumZoom = 5, Zoom = 12 };
        var zoomFirst = new MapControl { Zoom = 12, MaximumZoom = 5, MinimumZoom = 3 };
        foreach (var control in new[] { limitsFirst, zoomFirst })
            Require(control.Zoom == 5 && control.Map.Camera.Zoom == 5, "The order of the properties changed the result.");
        zoomFirst.MaximumZoom = 20;
        Require(zoomFirst.Zoom == 5, "A wider range moved the map.");
        zoomFirst.MinimumZoom = 25;
        Require(zoomFirst is { MinimumZoom: 25, MaximumZoom: 20, Zoom: 25 } && zoomFirst.Map.Camera.Zoom == 25,
            "An inverted range was not corrected.");
        await zoomFirst.DisposeAsync();

        var map = limitsFirst;
        await Show(map);
        map.Zoom = -4;
        Require(map.Zoom == 3, "Zoom left the lower limit.");
        Throws<ArgumentException>(() => map.Zoom = double.NaN);
        // Returning to the applied camera at once must still correct the property.
        map.Map.SetCamera(new MapCamera(default, 20));
        await Until(() => map.Zoom == 5);
        await MoveMouse(map, new Point(200, 150));
        for (var i = 0; i < 4; i++) Wheel(map, 120);
        Require(map.Map.Camera.Zoom == 5, "The wheel passed the upper limit.");
        for (var i = 0; i < 20; i++) Wheel(map, -120);
        Require(map.Map.Camera.Zoom == 3, "The wheel did not stop at the lower limit.");
        map.Zoom = 4.9;
        Press(map, Mouse.MouseDownEvent, clicks: 2);
        Press(map, Mouse.MouseUpEvent);
        Require(map.Map.Camera.Zoom == 5, "A double click did not stop at the upper limit.");
        await map.DisposeAsync();
    }

    private async Task Styles()
    {
        var server = new StyleServer();
        using var client = new HttpClient(server);
        var map = new MapControl { StyleLoadOptions = new MapStyleLoadOptions { HttpClient = client } };
        window.Content = map;
        await Until(() => map.ActualWidth > 0);

        // The latest request wins, and clearing StyleUri keeps a style set from code.
        var hold = server.Hold();
        map.StyleUri = First;
        await Until(() => server.Requests == 1);
        Require(map.AppliedMapStyle is null, "A style was applied before it was loaded.");
        var direct = Parse("#a05228");
        map.SetMapStyle(direct);
        map.StyleUri = null;
        hold.SetResult();
        await Until(() => map.Map.LoadState == MapLoadState.Loaded);
        Require(ReferenceEquals(map.AppliedMapStyle, direct), "Clearing StyleUri removed the style set from code.");

        // Options reload only a style that came from StyleUri.
        map.StyleLoadOptions = new MapStyleLoadOptions { HttpClient = client };
        await Idle(map);
        Require(server.Requests == 1 && ReferenceEquals(map.AppliedMapStyle, direct), "New options reloaded a style set from code.");
        map.StyleUri = Second;
        await Until(() => !ReferenceEquals(map.AppliedMapStyle, direct) && map.Map.LoadState == MapLoadState.Loaded);
        var loaded = map.AppliedMapStyle;
        map.StyleLoadOptions = new MapStyleLoadOptions { HttpClient = client };
        await Until(() => server.Requests == 3 && !ReferenceEquals(map.AppliedMapStyle, loaded)
            && map.Map.LoadState == MapLoadState.Loaded);

        // A failed or cleared request leaves the applied style.
        loaded = map.AppliedMapStyle;
        map.StyleUri = new Uri("https://fixture.invalid/missing");
        await Until(() => map.Map.LoadState == MapLoadState.Failed);
        Require(ReferenceEquals(map.AppliedMapStyle, loaded), "A failed style replaced the applied one.");
        map.StyleUri = null;
        Require(map.Map.LoadState is null && ReferenceEquals(map.AppliedMapStyle, loaded), "Clearing StyleUri did not clear its request.");
        Throws<ArgumentNullException>(() => map.SetMapStyle(null!));
        await map.DisposeAsync();
    }

    private async Task Attribution()
    {
        using var tiles = new HttpClient(new FixtureTiles(immediate: true));
        var map = new MapControl { Zoom = 3 };
        var notices = new List<string>();
        DependencyPropertyDescriptor.FromProperty(MapControl.CurrentAttributionProperty, typeof(MapControl))
            .AddValueChanged(map, (_, _) => notices.Add(Credits()));
        window.Content = map;
        Require(map.CurrentAttribution is null, "Credits existed before a map.");
        map.SetMapStyle(FixtureTiles.Style(tiles, attribution: "old"));
        await Until(() => map.Map.LoadState == MapLoadState.Loaded);
        Require(notices.Count > 0 && Credits() == "old" && map.InnerMap.Attribution == "old", "The first credits are wrong.");
        var text = map.InnerMap.Children.OfType<TextBlock>().Single();
        Require(text.IsVisible, "The built-in credits are hidden.");

        map.AttributionDisplayMode = AttributionDisplayMode.HostProvided;
        map.SetMapStyle(FixtureTiles.Style(tiles, attribution: "new"));
        var old = Program.PresentedBitmap(map.InnerMap);
        Require(Credits() == "old", "Credits changed before the picture.");
        await Until(() => Credits() == "new");
        Require(!ReferenceEquals(old, Program.PresentedBitmap(map.InnerMap)) && notices[^1] == "new" && !text.IsVisible,
            "The new credits did not arrive with the picture, or the map still drew them.");
        Throws<ArgumentException>(() => map.AttributionDisplayMode = (AttributionDisplayMode)7);
        map.AttributionDisplayMode = AttributionDisplayMode.Default;
        await Idle(map);
        Require(text.IsVisible, "The built-in credits did not return.");
        await map.DisposeAsync();

        string Credits() => string.Join("|", map.CurrentAttribution!.Entries.Select(entry => entry.DisplayText));
    }

    private async Task Layout()
    {
        using var tiles = new HttpClient(new FixtureTiles(immediate: true));
        foreach (var panel in new FrameworkElement[]
        {
            new StackPanel(), new StackPanel { Orientation = Orientation.Horizontal },
            new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto }, new Grid(),
        })
        {
            var map = new MapControl { Zoom = 3 };
            if (panel is ScrollViewer scroll) scroll.Content = map;
            else ((Panel)panel).Children.Add(map);
            if (panel is Grid grid) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            window.Content = panel;
            map.SetMapStyle(FixtureTiles.Style(tiles));
            window.UpdateLayout();
            Require(map.DesiredSize == default && double.IsFinite(map.ActualWidth) && double.IsFinite(map.ActualHeight),
                "An unconstrained map asked for a size.");
            map.Width = 200;
            map.Height = 120;
            await Until(() => map.Map.LoadState == MapLoadState.Loaded);
            Require(map.ActualWidth == 200 && map.ActualHeight == 120 && map.InnerMap.ActualWidth == 200
                && map.InnerMap.ActualHeight == 120 && map.DesiredSize == new Size(200, 120), "An explicit size was not used.");
            await map.DisposeAsync();
        }
    }

    private async Task Dispose()
    {
        var server = new StyleServer();
        using var client = new HttpClient(server);
        var map = new MapControl { Zoom = 3 };
        await Show(map);
        var applied = map.AppliedMapStyle;
        Require(applied is not null, "No style was applied.");
        await Task.Run(() =>
        {
            Throws<InvalidOperationException>(() => _ = map.Zoom);
            Throws<InvalidOperationException>(() => map.Zoom = 4);
            Throws<InvalidOperationException>(() => _ = map.Map);
            Throws<InvalidOperationException>(() => _ = map.AppliedMapStyle);
            Throws<InvalidOperationException>(() => map.SetMapStyle(applied!));
            Throws<InvalidOperationException>(() => _ = map.DisposeAsync());
        }, token);

        var hold = server.Hold();
        map.StyleLoadOptions = new MapStyleLoadOptions { HttpClient = client };
        map.StyleUri = First;
        await Until(() => server.Requests == 1);
        var model = map.Map;
        var first = map.DisposeAsync().AsTask();
        Require(ReferenceEquals(first, map.DisposeAsync().AsTask()) && !first.IsCompleted, "Disposal did not share one running task.");
        Verify();
        hold.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10), token);
        Verify();
        window.Width += 20;
        window.UpdateLayout();
        window.Content = null;
        await map.DisposeAsync();

        var unused = new MapControl();
        await unused.DisposeAsync();

        void Verify()
        {
            map.Zoom = 9;
            map.Center = new LngLat(1, 1);
            map.MinimumZoom = 8;
            map.AttributionDisplayMode = AttributionDisplayMode.HostProvided;
            map.SetValue(MapControl.MaximumZoomProperty, 2d);
            map.ClearValue(MapControl.MaximumZoomProperty);
            map.StyleUri = Second;
            map.StyleUri = null;
            Require(map is { Zoom: 3, MinimumZoom: 0, AttributionDisplayMode: AttributionDisplayMode.Default }
                && model.Camera.Zoom == 3 && server.Requests == 1, "A disposed map accepted a change.");
            Require(map.AppliedMapStyle is null, "A disposed map reported an applied style.");
            Throws<ObjectDisposedException>(() => _ = map.Map);
            Throws<ObjectDisposedException>(() => map.SetMapStyle(applied!));
        }
    }

    private async Task Show(MapControl map)
    {
        window.Content = map;
        map.SetMapStyle(Parse("#123456"));
        await Until(() => map.Map.LoadState == MapLoadState.Loaded);
    }

    private static MapStyle Parse(string color) => MapStyle.Parse(StyleServer.Json(color));

    private static void Bind(MapControl map, CameraSource source, BindingMode mode)
    {
        map.SetBinding(MapControl.CenterProperty, new Binding(nameof(source.Center)) { Source = source, Mode = mode });
        map.SetBinding(MapControl.ZoomProperty, new Binding(nameof(source.Zoom)) { Source = source, Mode = mode });
    }

    private static Task Idle(MapControl map) =>
        map.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;

    private static void Wheel(MapControl map, int delta) => map.InnerMap.RaiseEvent(
        new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.MouseWheelEvent });

    private static void Press(MapControl map, RoutedEvent routed, int clicks = 1)
    {
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = routed };
        typeof(MouseButtonEventArgs).GetProperty(nameof(args.ClickCount))!.SetValue(args, clicks);
        map.InnerMap.RaiseEvent(args);
    }

    private async Task MoveMouse(MapControl map, Point point)
    {
        var screen = map.PointToScreen(point);
        using var process = Process.Start(new ProcessStartInfo("xdotool",
            ["mousemove", ((int)screen.X).ToString(), ((int)screen.Y).ToString()]) { UseShellExecute = false })!;
        await process.WaitForExitAsync(token);
        Require(process.ExitCode == 0, "Mouse move failed.");
        // Below a tab header the map may not start on a whole pixel.
        await Until(() => (Mouse.GetPosition(map) - point).Length < 1.5);
    }

    private async Task Until(Func<bool> condition, [CallerLineNumber] int line = 0)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(10))
                throw new TimeoutException($"The control did not reach the state expected at line {line}.");
            await Task.Delay(5, token);
        }
    }

    private static void Throws<T>(Action action, [CallerLineNumber] int line = 0) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"{typeof(T).Name} was not thrown at line {line}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class CameraSource : INotifyPropertyChanged
    {
        private LngLat _center;
        private double _zoom;

        public event PropertyChangedEventHandler? PropertyChanged;
        public bool WholeZoom { get; init; }

        public LngLat Center
        {
            get => _center;
            set
            {
                _center = value;
                PropertyChanged?.Invoke(this, new(nameof(Center)));
            }
        }

        public double Zoom
        {
            get => _zoom;
            set
            {
                _zoom = WholeZoom ? Math.Round(value) : value;
                PropertyChanged?.Invoke(this, new(nameof(Zoom)));
            }
        }
    }

    private sealed class StyleServer : HttpMessageHandler
    {
        private TaskCompletionSource? _hold;
        private int _requests;

        internal int Requests => Volatile.Read(ref _requests);
        internal TaskCompletionSource Hold() => _hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal static string Json(string color) =>
            """{"version":8,"sources":{},"layers":[{"id":"base","type":"background","paint":{"background-color":"COLOR"}}]}"""
                .Replace("COLOR", color, StringComparison.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            // Ignore cancellation, like a server that answers late.
            if (_hold is { } hold) await hold.Task.ConfigureAwait(false);
            return request.RequestUri!.AbsolutePath.EndsWith(".json", StringComparison.Ordinal)
                ? new(HttpStatusCode.OK) { Content = new StringContent(Json("#123456")) }
                : new(HttpStatusCode.NotFound);
        }
    }
}
