using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Wpf.LibreProbe;

internal sealed partial class TouchCheck
{
    private readonly List<MapClickedEventArgs> _clicks = [];

    internal async Task ClickBeforeFirstFrame()
    {
        using var finger = FingerAt(1);
        var point = new Point(240, OverlayRow);
        _map.Map.Clicked += ObserveClick;
        try
        {
            Require(_map.Map.HitTest(point.X, point.Y).Count == 0, "An unpresented map reported a hit");
            Tap(finger, point);
            await DrainClicks();
            Require(_clicks.Count == 0, "An unpresented map reported a click");
        }
        finally { _map.Map.Clicked -= ObserveClick; }
    }

    internal async Task RunClickAsync(string scenario, FixtureTiles tiles)
    {
        await Settled();
        _map.Map.Clicked += ObserveClick;
        try
        {
            switch (scenario)
            {
                case "display": await ClickDisplayed(tiles); break;
                case "fill": await ClickFill(tiles); break;
                case "mouse": await MouseClicks(); break;
                case "touch": await TouchClicks(); break;
                case "touch-double": await DoubleTapClicks(); break;
                case "notify": await ClickNotifications(); break;
                case "resize": await ResizeDropsClick(); break;
                case "zoom-queue": await ZoomKeepsQueuedClick(); break;
                case "style": await StyleDropsClick(); break;
                default: throw new ArgumentException($"Unknown click check: {scenario}", nameof(scenario));
            }
            if (_fault is { } fault) throw new InvalidOperationException("Map faulted", fault);
            Console.WriteLine($"CLICK PASS {scenario}");
        }
        finally { _map.Map.Clicked -= ObserveClick; }
    }

    private async Task ClickDisplayed(FixtureTiles tiles)
    {
        var point = new Point(240, OverlayRow);
        var old = MarkerAt(240, Blue);
        var replacement = MarkerAt(390, Blue);
        _map.Map.AddOverlay(old);
        await Until(() => CaptureRow()[240] == BluePixel);
        using var finger = FingerAt(1);
        await TapHits(finger, point, old);

        var hook = OverlayDrawHook();
        var draw = new DrawGate();
        hook.SetValue(null, (Action)(() =>
        {
            draw.Entered.TrySetResult();
            draw.Release.Task.GetAwaiter().GetResult();
        }));
        tiles.Pause();
        try
        {
            var camera = _map.Camera;
            var retained = Program.PresentedBitmap(_map);
            var center = new Point(_map.ActualWidth / 2, _map.ActualHeight / 2);
            var overlayVisual = ((WpfMapAdapter)OverlayAdapter()).OverlayVisual;
            var basis = overlayVisual.RenderTransform.Value;
            var mapVisual = _map.Children.OfType<MapBitmap>().Single();
            var mapPlacement = mapVisual.RenderTransform.Value;
            var stalePoint = new Point(point.X + 14, point.Y);
            var displayedLocation = _map.LocationAt(stalePoint);
            _map.Camera = new MapCamera(_map.LocationAt(new Point(center.X + 48, center.Y)), camera.Zoom);
            Require(Math.Abs(_map.LocationAt(stalePoint).Longitude - displayedLocation.Longitude) > 1
                && mapVisual.RenderTransform.Value == mapPlacement
                && ReferenceEquals(retained, Program.PresentedBitmap(_map)),
                "The model camera and displayed map did not diverge before the tap");
            await TapHits(finger, stalePoint, old, displayedLocation);

            _map.Map.UpdateOverlay(replacement);
            await Until(() => draw.Entered.Task.IsCompleted && overlayVisual.RenderTransform.Value != basis
                && CaptureRow()[192] == BluePixel);

            Require(ReferenceEquals(retained, Program.PresentedBitmap(_map)), "The retained map bitmap was replaced");
            Require(_map.Map.HitTest(342, OverlayRow).Count == 0, "The undrawn replacement marker was hit");
            await TapHits(finger, new Point(192, OverlayRow), old);

            var shifted = overlayVisual.RenderTransform.Value;
            var source = new Point((192 - shifted.OffsetX) / shifted.M11, (OverlayRow - shifted.OffsetY) / shifted.M22);
            camera = _map.Camera;
            _map.Camera = new MapCamera(camera.Center, camera.Zoom + 1);
            await Until(() => overlayVisual.RenderTransform.Value.M11 == 2);
            var zoomed = overlayVisual.RenderTransform.Value.Transform(source);
            await Until(() => CaptureRow((int)Math.Round(zoomed.Y))[(int)Math.Round(zoomed.X)] == BluePixel);
            Require(_map.Map.HitTest(zoomed.X + 37, zoomed.Y, 4).Count == 0,
                "Zoom scaled the screen tolerance up");
            Require(ReferenceEquals(_map.Map.HitTest(zoomed.X + 35, zoomed.Y, 4).Single(), old),
                "Zoom lost the marker within the screen tolerance");
            await TapHits(finger, zoomed, old);
        }
        finally
        {
            hook.SetValue(null, null);
            draw.Release.TrySetResult();
            tiles.Resume();
        }
    }

    private async Task ClickFill(FixtureTiles tiles)
    {
        var retained = Program.PresentedBitmap(_map);
        var adapter = OverlayAdapter();
        var deferred = adapter.GetType().GetField("_deferredFill", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var drag = FingerAt(1);
        using var tap = FingerAt(2);
        var point = new Point(375, OverlayRow);
        tiles.Pause();
        try
        {
            drag.Down(new Point(300, OverlayRow));
            drag.Move(new Point(108, OverlayRow));
            await Until(() => tiles.Waiting > 0 && deferred.GetValue(adapter) is not null);
            var marker = MarkerAt(375, Blue);
            _map.Map.AddOverlay(marker);
            await Until(() => CaptureRow()[375] == BluePixel);
            Require(CaptureRow()[410] == 0xffffff && ReferenceEquals(_map.Map.HitTest(375, OverlayRow).Single(), marker),
                "The displayed marker over the exposed strip was missed");
            drag.Up();
            await Until(() => CaptureRow()[410] != 0xffffff);
            Require(ReferenceEquals(retained, Program.PresentedBitmap(_map)), "No partial map fill under the marker");
            await TapHits(tap, point, marker);
        }
        finally { tiles.Resume(); }
    }

    private async Task MouseClicks()
    {
        var point = new Point(240, OverlayRow);
        var marker = MarkerAt(240, Blue);
        _map.Map.AddOverlay(marker);
        await Until(() => CaptureRow()[240] == BluePixel);
        await PlaceMouse(new Point(259, OverlayRow));
        BeginMouseClick();
        MouseButtonUp();
        Require(_clicks.Count == 0, "Mouse click was delivered during input");
        await DrainClicks();
        Require(ReferenceEquals(_clicks.Single().Overlays.Single(), marker), "Mouse tolerance missed the marker");

        await PlaceMouse(new Point(261, OverlayRow));
        BeginMouseClick();
        MouseButtonUp();
        await DrainClicks();
        Require(_clicks.Count == 2 && _clicks[^1].Overlays.Count == 0, "Mouse tolerance exceeded 4");

        await PlaceMouse(point);
        BeginMouseClick();
        await PlaceMouse(new Point(point.X + 1, point.Y));
        MouseMove();
        await PlaceMouse(point);
        MouseMove();
        MouseButtonUp();
        BeginMouseClick();
        _map.ReleaseMouseCapture();
        MouseButtonUp();
        RaiseMouse(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
            { RoutedEvent = Mouse.MouseDownEvent });
        RaiseMouse(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
            { RoutedEvent = Mouse.MouseUpEvent });
        await DrainClicks();
        Require(_clicks.Count == 2, "Moved, uncaptured or right-button mouse input clicked");

        var zoom = _map.Camera.Zoom;
        BeginMouseClick();
        MouseButtonUp();
        await DrainClicks();
        Require(_clicks.Count == 3, "First mouse click was delayed");
        BeginMouseClick(clickCount: 2);
        MouseButtonUp();
        await DrainClicks();
        Require(_clicks.Count == 3 && _map.Camera.Zoom == zoom + 1, "Double click failed to zoom or clicked twice");

        await Settled();
        await Until(() => CaptureRow()[240] == BluePixel);
        var oldLocation = _map.LocationAt(point);
        BeginMouseClick();
        var camera = _map.Camera;
        _map.Camera = new MapCamera(_map.LocationAt(new Point(280, _map.ActualHeight / 2)), camera.Zoom);
        _map.Map.UpdateOverlay(MarkerAt(350, Blue));
        await Until(() => CaptureRow()[350] == BluePixel && CaptureRow()[240] != BluePixel);
        MouseButtonUp();
        await DrainClicks();
        Require(_clicks.Count == 4 && ReferenceEquals(_clicks[^1].Overlays.Single(), marker),
            "A camera or overlay edit discarded the pressed marker");
        Require(_clicks[^1].Location == oldLocation, "Click location was recomputed after the camera moved");

        BeginMouseClick(clickCount: 3);
        MouseButtonUp();
        await DrainClicks();
        Require(_clicks.Count == 5, "ClickCount 3 did not deliver exactly one click");
    }

    private async Task TouchClicks()
    {
        var marker = MarkerAt(240, Blue);
        _map.Map.AddOverlay(marker);
        await Until(() => CaptureRow()[240] == BluePixel);
        using var a = FingerAt(1);
        using var b = FingerAt(2);
        var point = new Point(267, OverlayRow);
        a.Down(point);
        a.Move(new Point(268, OverlayRow));
        Require(MouseButtonDown().Handled, "Mouse input was accepted during touch");
        MouseButtonUp();
        a.Up();
        await DrainClicks();
        Require(ReferenceEquals(_clicks.Single().Overlays.Single(), marker), "Touch tolerance missed the marker");

        a.Down(point);
        a.Capture(null);
        a.Up();
        a.Down(point);
        b.Down(new Point(340, OverlayRow));
        b.Up();
        a.Up();
        a.Down(point);
        a.Move(new Point(point.X + 4, point.Y));
        a.Move(point);
        a.Up();
        await DrainClicks();
        Require(_clicks.Count == 1, "Uncaptured, multi-touch or moved contact clicked");
        Tap(a, new Point(269, OverlayRow));
        await DrainClicks();
        Require(_clicks.Count == 2 && _clicks[^1].Overlays.Count == 0, "Touch tolerance exceeded 12");

        await Until(() => !_map.IsPanning);
        var start = new Point(100, OverlayRow);
        var ground = _map.WorldAt(start);
        a.Down(start);
        foreach (var x in new[] { 135, 170, 205, 240 })
        {
            var next = new Point(x, OverlayRow);
            a.Move(next);
            await Until(() => GroundMatches(ground, _map.WorldAt(next)));
        }
        a.Up();
        Require(_map.IsPanning, "No touch glide at press");
        Tap(b, point);
        await DrainClicks();
        Require(_clicks.Count == 2 && !_map.IsPanning, "The tap that stopped the glide clicked");
    }

    private async Task DoubleTapClicks()
    {
        using var finger = FingerAt(1);
        var point = new Point(150, OverlayRow);
        var zoom = _map.Camera.Zoom;
        Tap(finger, point);
        await DrainClicks();
        Require(_clicks.Count == 1 && _clicks[0].Overlays.Count == 0, "The first empty-map tap was delayed");
        Tap(finger, point);
        await DrainClicks();
        Require(_clicks.Count == 1 && _map.Camera.Zoom == zoom + 1, "Double tap failed to zoom or clicked twice");
    }

    private async Task ClickNotifications()
    {
        var point = new Point(240, OverlayRow);
        var marker = MarkerAt(240, Blue);
        _map.Map.AddOverlay(marker);
        await Until(() => CaptureRow()[240] == BluePixel);
        var target = new MapCamera(new LngLat(12, 14), 4);
        var fault = new InvalidOperationException("Test click subscriber fault");
        Task? disposing = null;
        var later = 0;
        var closing = false;
        _map.Map.Clicked += (_, _) =>
        {
            if (closing) disposing = _map.DisposeAsync().AsTask();
            else
            {
                _map.Camera = target;
                _map.Map.RemoveOverlay(marker.Id);
                throw fault;
            }
        };
        _map.Map.Clicked += (_, _) => later++;
        using var finger = FingerAt(1);
        Tap(finger, point);
        Require(_clicks.Count == 0, "Click callbacks ran during touch release");
        await DrainClicks();
        Require(ReferenceEquals(_fault, fault) && later == 1 && _map.Camera == target,
            "Click callbacks could not edit the map and continue after a fault");
        Require(ReferenceEquals(_clicks.Single().Overlays.Single(), marker), "Click evidence was altered during delivery");
        _fault = null;
        await Settled();
        closing = true;
        Tap(finger, point);
        await DrainClicks();
        Require(disposing is not null && later == 1, "Closing did not stop callbacks for the click");
        await disposing!;
    }

    private async Task ZoomKeepsQueuedClick()
    {
        var point = new Point(240, OverlayRow);
        var marker = MarkerAt(240, Blue);
        _map.Map.AddOverlay(marker);
        await Until(() => CaptureRow()[240] == BluePixel);
        var location = _map.LocationAt(point);
        var bitmap = Program.PresentedBitmap(_map);
        var adapter = (WpfMapAdapter)OverlayAdapter();
        var camera = _map.Camera;
        var apply = _map.Dispatcher.InvokeAsync(() =>
        {
            _map.Camera = new MapCamera(camera.Center, camera.Zoom + 1);
            ApplyClickSnapshot(adapter);
            Require(_map.Children.OfType<MapBitmap>().Single().RenderTransform.Value.M11 == 2
                && ReferenceEquals(Program.PresentedBitmap(_map), bitmap), "The retained map had not scaled");
            Require(_clicks.Count == 0, "The click was delivered before the preview");
        }, DispatcherPriority.Send);
        using var finger = FingerAt(1);
        Tap(finger, point);
        await apply.Task;
        await DrainClicks();
        var click = _clicks.Single();
        Require(ReferenceEquals(click.Overlays.Single(), marker) && click.Location == location,
            "The scaled preview did not preserve the pressed marker and location");
    }

    private async Task StyleDropsClick()
    {
        var point = new Point(240, OverlayRow);
        _map.Map.AddOverlay(MarkerAt(240, Blue));
        await Until(() => CaptureRow()[240] == BluePixel);
        var adapter = (WpfMapAdapter)OverlayAdapter();
        var apply = _map.Dispatcher.InvokeAsync(() =>
        {
            typeof(MapModel).GetMethod("SetContent", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(_map.Map, [null]);
            ApplyClickSnapshot(adapter);
        }, DispatcherPriority.Send);
        using var finger = FingerAt(1);
        Tap(finger, point);
        await apply.Task;
        await DrainClicks();
        Require(_clicks.Count == 0, "A style change delivered the queued click");
    }

    // Apply on the dispatcher before the queued notification can run.
    private void ApplyClickSnapshot(WpfMapAdapter adapter) =>
        typeof(WpfMapAdapter).GetMethod("Apply", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(adapter, [_map.Snapshot, _token]);

    private async Task ResizeDropsClick()
    {
        var point = new Point(240, OverlayRow);
        _map.Map.AddOverlay(MarkerAt(240, Blue));
        await Until(() => CaptureRow()[240] == BluePixel);
        using var finger = FingerAt(1);
        Tap(finger, point);
        _window.Width += 40;
        _window.UpdateLayout();
        Require(_map.ActualWidth == 520, "The map did not resize before dispatch");
        Require(_map.Map.HitTest(point.X, point.Y).Count == 0, "Resize left old hit evidence");
        Tap(finger, point);
        await DrainClicks();
        Require(_clicks.Count == 0, "Resize did not discard an old click or suppress a pre-frame click");
    }

    private async Task TapHits(Finger finger, Point point, MapMarker marker, LngLat? displayedLocation = null)
    {
        Require(ReferenceEquals(_map.Map.HitTest(point.X, point.Y).Single(), marker), "HitTest missed the visible marker");
        var location = displayedLocation ?? _map.LocationAt(point);
        var count = _clicks.Count;
        Tap(finger, point);
        await DrainClicks();
        Require(_clicks.Count == count + 1 && ReferenceEquals(_clicks[^1].Overlays.Single(), marker),
            "Click missed the visible marker");
        var actual = _clicks[^1].Location;
        Require(Math.Abs(actual.Longitude - location.Longitude) < 1e-8
            && Math.Abs(actual.Latitude - location.Latitude) < 1e-8, "Click location differed from the displayed map");
    }

    private static void Tap(Finger finger, Point point)
    {
        finger.Down(point);
        finger.Up();
    }

    private void ObserveClick(object? sender, MapClickedEventArgs args) => _clicks.Add(args);

    private Task DrainClicks() => _map.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background).Task;

    private void BeginMouseClick(int clickCount = 1)
    {
        var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = Mouse.MouseDownEvent };
        typeof(MouseButtonEventArgs).GetProperty(nameof(e.ClickCount))!.SetValue(e, clickCount);
        Require(RaiseMouse(e).Handled && _map.IsMouseCaptured, "Mouse press did not capture");
    }

    private async Task PlaceMouse(Point point)
    {
        var screen = _map.PointToScreen(point);
        var start = new ProcessStartInfo("xdotool") { UseShellExecute = false };
        start.ArgumentList.Add("mousemove");
        start.ArgumentList.Add(((int)screen.X).ToString());
        start.ArgumentList.Add(((int)screen.Y).ToString());
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync(_token);
        Require(process.ExitCode == 0, "Mouse move failed");
        await Until(() => Mouse.GetPosition(_map) == point);
    }
}
