using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Wpf.LibreProbe;

internal sealed class TouchCheck : IDisposable
{
    private readonly Window _window;
    private readonly WpfMap _map;
    private readonly CancellationToken _token;
    private MapCamera? _complete;
    private ulong _completeRevision;
    private (double Width, double Height) _completeSize;
    private int _frameNotices;
    private Exception? _fault;

    internal TouchCheck(Window window, WpfMap map, CancellationToken token)
    {
        _window = window;
        _map = map;
        _token = token;
        map.FramePresented += ObserveFrame;
        map.Faulted += ObserveFault;
    }

    internal async Task RunAsync(string scenario, FixtureTiles tiles)
    {
        await Settled();
        switch (scenario)
        {
            case "drag-pinch": await DragPinch(); break;
            case "tap": await Taps(); break;
            case "tap-next": await DoubleTapBeforeNextContact(); break;
            case "third" or "lost" or "deactivated": await Cancelled(scenario); break;
            case "reentry": await CameraFromFrameNotice(); break;
            case "reentry-close": await CloseFromFrameNotice(); break;
            case "reentry-touch": await TouchFromMouseCaptureNotice(); break;
            case "capture-close": await CloseWithCapturedFinger(); break;
            case "partial-fill": await PartialFill(tiles); break;
            case "flick" or "press" or "wheel" or "resize" or "dpi" or "camera" or "close":
                await Flick(scenario);
                break;
            default: throw new ArgumentException($"Unknown touch check: {scenario}", nameof(scenario));
        }
        if (_fault is { } fault) throw new InvalidOperationException("Map faulted", fault);
        Console.WriteLine($"TOUCH PASS {scenario}");
    }

    private async Task PartialFill(FixtureTiles tiles)
    {
        const int drag = 192;
        const int sampleRow = 110;
        var initial = Program.PresentedBitmap(_map);
        using var finger = FingerAt(1);
        var start = new Point(300, 110);
        var ground = _map.WorldAt(start);
        tiles.Pause();
        try
        {
            finger.Down(start);
            var end = new Point(start.X - drag, start.Y);
            finger.Move(end);
            await Until(() => GroundMatches(ground, _map.WorldAt(end)) && tiles.Waiting > 0);
            await Task.Delay(400, _token);

            var moving = CaptureRow();
            int edge = moving.Length - drag;
            var exposed = moving[edge..];
            Require(moving[..edge].Any(pixel => pixel != 0xffffff), "The complete frame was missing during the drag");
            Require(exposed.All(pixel => pixel == 0xffffff), "The exposed strip was painted during the drag");

            var notices = _frameNotices;
            finger.Up();
            await Until(() => !_map.IsPanning && _frameNotices > notices);
            Require(tiles.Waiting > 0 && _completeRevision != _map.Revision, "The fill reported completion");
            Require(ReferenceEquals(initial, Program.PresentedBitmap(_map)), "The fill replaced the complete bitmap");

            uint[] filled = [];
            await Until(() =>
            {
                filled = CaptureRow();
                return filled[edge..].All(pixel => pixel != 0xffffff);
            });
            Require(filled[..edge].SequenceEqual(moving[..edge]), "The fill changed the previously covered pixels");

            // Map the sampled screen row back through the centered 2x zoom.
            var beforeZoom = CaptureRow((sampleRow + (int)_map.ActualHeight / 2) / 2);
            var bitmap = _map.Children.OfType<MapBitmap>().Single();
            var camera = _map.Camera;
            _map.Camera = new MapCamera(camera.Center, camera.Zoom + 1);
            await Until(() => bitmap.RenderTransform.Value.M11 == 2);

            int center = filled.Length / 2;
            int zoomedEdge = center + 2 * (edge - center);
            uint[] zoomed = [];
            await Until(() =>
            {
                zoomed = CaptureRow();
                return !zoomed[..edge].SequenceEqual(filled[..edge]);
            });
            Require(ReferenceEquals(initial, Program.PresentedBitmap(_map)) && _completeRevision != _map.Revision,
                "Zoom replaced the complete source while tiles were paused");
            Require(zoomed[zoomedEdge..].All(pixel => pixel != 0xffffff), "Zoom exposed a white strip where the fill was");
            foreach (int offset in new[] { -16, 16 })
                Require(zoomed[zoomedEdge + offset] == beforeZoom[edge + offset / 2],
                    "The complete bitmap and fill did not stay aligned across the zoomed edge");

            tiles.Resume();
            await Settled();
            Require(!ReferenceEquals(initial, Program.PresentedBitmap(_map)), "The complete frame did not replace the old bitmap");
            await Until(() => !CaptureRow()[zoomedEdge..].SequenceEqual(zoomed[zoomedEdge..]));
        }
        finally { tiles.Resume(); }

        uint[] CaptureRow(int row = sampleRow)
        {
            int width = (int)_map.ActualWidth;
            var pixels = new uint[width];
            if (OperatingSystem.IsLinux())
            {
                var start = _map.PointToScreen(new Point(0, row));
                X11ReadRow((int)start.X, (int)start.Y, pixels);
                return pixels;
            }

            _map.UpdateLayout();
            var target = new RenderTargetBitmap(width, (int)_map.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            target.Render(_map);
            target.CopyPixels(new Int32Rect(0, row, width, 1), pixels, width * sizeof(uint), 0);
            for (int i = 0; i < pixels.Length; i++) pixels[i] &= 0xffffff;
            return pixels;
        }
    }

    // RenderTargetBitmap requires the native Windows WPF renderer in LibreWPF preview.74.
    private static void X11ReadRow(int x, int y, uint[] pixels)
    {
        var display = XOpenDisplay(0);
        Require(display != 0, "Could not open the X11 display");
        try
        {
            var image = XGetImage(display, XDefaultRootWindow(display), x, y, (uint)pixels.Length, 1, nuint.MaxValue, 2);
            Require(image != 0, "Could not capture the X11 display");
            try
            {
                for (int i = 0; i < pixels.Length; i++) pixels[i] = (uint)XGetPixel(image, i, 0) & 0xffffff;
            }
            finally { XDestroyImage(image); }
        }
        finally { XCloseDisplay(display); }
    }

    [DllImport("libX11.so.6")]
    private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")]
    private static extern nuint XDefaultRootWindow(nint display);
    [DllImport("libX11.so.6")]
    private static extern nint XGetImage(nint display, nuint window, int x, int y, uint width, uint height,
        nuint planes, int format);
    [DllImport("libX11.so.6")]
    private static extern nuint XGetPixel(nint image, int x, int y);
    [DllImport("libX11.so.6")]
    private static extern int XDestroyImage(nint image);
    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(nint display);

    private async Task DragPinch()
    {
        using var a = FingerAt(1);
        using var b = FingerAt(2);
        var first = new Point(105, 100);
        var dragged = new Point(130, 112);
        var initial = _map.Camera;
        var ground = _map.WorldAt(first);
        a.Down(first);
        Require(ReferenceEquals(a.Captured, _map), "First touch was not captured");
        a.Move(dragged);
        await Until(() => _map.Camera != initial);
        SameGround(ground, dragged);
        Require(_map.Camera.Zoom == initial.Zoom, "One-finger drag changed zoom");

        b.Down(new(230, 112));
        Require(ReferenceEquals(b.Captured, _map), "Second touch was not captured");
        var pairStart = _map.Camera;
        var midpoint = _map.WorldAt(new(180, 112));
        a.Move(new(120, 125));
        b.Move(new(270, 125));
        await Until(() => _map.Camera.Zoom != pairStart.Zoom);
        SameGround(midpoint, new(195, 125));
        Require(Math.Abs(_map.Camera.Zoom - pairStart.Zoom - Math.Log2(1.5)) < 1e-10, "Pinch scale was wrong");

        var pinched = _map.Camera;
        b.Up();
        Require(_map.Camera == pinched && b.Captured is null, "Lifting the second finger changed the camera or kept capture");
        var remaining = _map.WorldAt(new(120, 125));
        a.Move(new(153, 142));
        await Until(() => _map.Camera != pinched);
        SameGround(remaining, new(153, 142));
        await Task.Delay(10, _token);
        a.Move(new(182, 142));
        await Until(() => GroundMatches(remaining, _map.WorldAt(new(182, 142))));
        var end = _map.Camera;
        Require(end.Zoom == pinched.Zoom, "Remaining finger changed zoom");
        a.Up();
        await Settled();
        Require(_map.Camera == end && a.Captured is null, "Pinch release glided or kept capture");
    }

    private async Task Taps()
    {
        using var finger = FingerAt(1);
        var point = new Point(130, 110);
        var initial = _map.Camera;
        finger.Down(point);
        finger.Move(new(point.X + 3, point.Y));
        Require(MouseButtonDown().Handled && !_map.IsMouseCaptured, "Mouse captured during touch");
        Require(MouseMove().Handled && Wheel().Handled, "Mouse move or wheel was not consumed during touch");
        MouseButtonUp();
        await Task.Delay(40, _token);
        Require(_map.Camera == initial, "Tap slop or mouse input moved the map");
        finger.Up();
        await Settled();
        Require(_map.Camera == initial, "Single tap moved the map");

        await Task.Delay(360, _token);
        var ground = _map.WorldAt(point);
        finger.Down(point);
        finger.Up();
        finger.Down(point);
        finger.Up();
        await Until(() => _map.Camera.Zoom != initial.Zoom);
        await Settled();
        Require(_map.Camera.Zoom == initial.Zoom + 1, "Double tap did not zoom by one");
        SameGround(ground, point);

        var zoomed = _map.Camera;
        finger.Down(point);
        finger.Move(new(point.X + 31, point.Y));
        finger.Up();
        Require(MouseButtonDown().Handled && !_map.IsMouseCaptured && Wheel().Handled,
            "Mouse input was not blocked while the released finger still had work");
        MouseButtonUp();
        await Until(() => _map.Camera != zoomed);
        await Settled();
        SameGround(ground, new(point.X + 31, point.Y));
    }

    private async Task DoubleTapBeforeNextContact()
    {
        using var finger = FingerAt(1);
        var point = new Point(130, 110);
        var ground = _map.WorldAt(point);
        var zoom = _map.Camera.Zoom;
        for (var tap = 0; tap < 3; tap++)
        {
            finger.Down(point);
            finger.Up();
        }
        await Settled();
        Require(_map.Camera.Zoom == zoom + 1, "The next contact discarded the double-tap zoom");
        SameGround(ground, point);
    }

    private async Task Cancelled(string scenario)
    {
        using var a = FingerAt(1);
        using var b = FingerAt(2);
        using var c = FingerAt(3);
        a.Down(new(100, 100));
        b.Down(new(200, 100));
        b.Move(new(217, 100));
        if (scenario == "lost") b.Capture(null);
        else if (scenario == "deactivated") b.Vanish();
        else c.Down(new(300, 100));
        var initial = _map.Camera;
        a.Move(new(125, 100));
        if (scenario == "lost") b.Move(new(1000, 1000));
        b.Up();
        c.Up();
        a.Move(new(151, 100));
        await Task.Delay(40, _token);
        Require(_map.Camera == initial, "Cancelled touch still moved the map");
        a.Up();
        await Settled();

        a.Down(new(100, 100));
        a.Move(new(125, 100));
        await Until(() => _map.Camera != initial);
        a.Up();
        await Settled();
        Require(a.Captured is null && b.Captured is null && c.Captured is null, "Touch capture remained");
    }

    private async Task Flick(string scenario)
    {
        using var a = FingerAt(1);
        var first = new Point(70, 100);
        var last = new Point(175, 100);
        var ground = _map.WorldAt(first);
        a.Down(first);
        await Task.Delay(16, _token);
        a.Move(new(105, 100));
        await Task.Delay(16, _token);
        a.Move(new(140, 100));
        await Task.Delay(16, _token);
        a.Move(last);
        await Until(() => GroundMatches(ground, _map.WorldAt(last)));
        var dragged = _map.Camera;
        a.Up();
        await Until(() => _map.Camera != dragged);
        Require(_map.IsPanning, "Touch did not enter glide");

        switch (scenario)
        {
            case "flick":
                await Settled();
                Require(_map.Camera.Center.Longitude < dragged.Center.Longitude, "Flick did not move past release");
                return;
            case "press":
                Require(MouseButtonDown().Handled && _map.IsMouseCaptured, "Mouse press did not take over");
                MouseButtonUp();
                break;
            case "wheel":
                Require(Wheel().Handled && _map.Camera.Zoom == dragged.Zoom + .25, "Wheel did not stop glide and zoom");
                break;
            case "resize":
                _window.Width += 40;
                _window.UpdateLayout();
                break;
            case "dpi":
                VisualTreeHelper.SetRootDpi(_window, new System.Windows.DpiScale(1.25, 1.25));
                Require(VisualTreeHelper.GetDpi(_map).DpiScaleX == 1.25, "DPI was not changed");
                break;
            case "camera":
                _map.Camera = new MapCamera(new(12, 14), 4);
                Require(_map.Camera == new MapCamera(new(12, 14), 4), "Camera assignment was lost");
                break;
            case "close":
                await CloseMap(a);
                return;
        }
        Require(!_map.IsPanning, "Glide continued after interruption");
        var stopped = _map.Camera;
        await Settled();
        Require(_map.Camera == stopped, "An old glide step changed the stopped camera");
        if (scenario == "dpi")
        {
            var bitmap = Program.PresentedBitmap(_map);
            Require(bitmap.DpiX == 120 && bitmap.DpiY == 120, "The completed bitmap retained the old DPI");
        }
    }

    private async Task CloseWithCapturedFinger()
    {
        using var finger = FingerAt(1);
        finger.Down(new(100, 100));
        Require(ReferenceEquals(finger.Captured, _map), "Touch was not captured before disposal");
        finger.Move(new(140, 100)); // Leave a frame callback queued through disposal.
        await CloseMap(finger);
    }

    private async Task CloseMap(Finger finger)
    {
        var camera = _map.Camera;
        var notices = _frameNotices;
        await _map.DisposeAsync();
        await Task.Delay(30, _token);
        Require(!_map.IsPanning && _map.Camera == camera && _frameNotices == notices && finger.Captured is null,
            "Glide, capture or frame delivery continued after disposal");
    }

    private async Task CameraFromFrameNotice()
    {
        using var finger = FingerAt(1);
        var target = new MapCamera(new(13, 20), 4);
        var initial = _map.Camera;
        void ChangeCamera(MapCamera camera, ulong revision, long sequence, double width, double height, bool complete)
        {
            if (camera == initial) return;
            _map.FramePresented -= ChangeCamera;
            _window.Width += 30;
            _window.UpdateLayout();
            _map.Camera = target;
        }
        _map.FramePresented += ChangeCamera;
        try
        {
            finger.Down(new(100, 100));
            finger.Move(new(146, 100));
            await Until(() => _map.Camera == target);
            finger.Move(new(166, 100));
            finger.Up();
            await Settled();
            Require(_map.Camera == target, "Cancelled finger overrode camera from the frame notice");
        }
        finally { _map.FramePresented -= ChangeCamera; }
    }

    private async Task CloseFromFrameNotice()
    {
        using var finger = FingerAt(1);
        var initial = _map.Camera;
        Task? disposing = null;
        void CloseOnMove(MapCamera camera, ulong revision, long sequence, double width, double height, bool complete)
        {
            if (camera == initial) return;
            _map.FramePresented -= CloseOnMove;
            disposing = CloseMap(finger);
        }
        _map.FramePresented += CloseOnMove;
        try
        {
            finger.Down(new(100, 100));
            finger.Move(new(146, 100));
            await Until(() => disposing is not null);
            await disposing!;
        }
        finally { _map.FramePresented -= CloseOnMove; }
    }

    private async Task TouchFromMouseCaptureNotice()
    {
        using var outer = FingerAt(1);
        using var nested = FingerAt(2);
        var start = new Point(215, 110);
        var target = new Point(244, 110);
        var ground = _map.WorldAt(start);
        var initial = _map.Camera;
        Require(MouseButtonDown().Handled && _map.IsMouseCaptured, "Mouse did not capture before touch");

        void BeginNestedTouch(object sender, MouseEventArgs e) => nested.Down(start);
        _map.LostMouseCapture += BeginNestedTouch;
        try { outer.Down(new(100, 100)); }
        finally { _map.LostMouseCapture -= BeginNestedTouch; }
        Require(ReferenceEquals(nested.Captured, _map), "The capture notice did not start the newer touch");
        Require(outer.Captured is null, "The older touch took over after the capture notice");

        nested.Move(target);
        await Until(() => _map.Camera != initial);
        SameGround(ground, target);
        nested.Up();
        outer.Up();
        await Settled();
    }

    private MouseButtonEventArgs MouseButtonDown() => RaiseMouse(
        new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent });

    private void MouseButtonUp() => RaiseMouse(
        new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.MouseUpEvent });

    private MouseEventArgs MouseMove() => RaiseMouse(
        new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseMoveEvent });

    private MouseWheelEventArgs Wheel() => RaiseMouse(
        new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120) { RoutedEvent = Mouse.MouseWheelEvent });

    private T RaiseMouse<T>(T e) where T : MouseEventArgs
    {
        _map.RaiseEvent(e);
        return e;
    }

    private void SameGround((double X, double Y) expected, Point at)
    {
        var actual = _map.WorldAt(at);
        Require(GroundMatches(expected, actual), $"Ground moved at {at}: {expected} to {actual}");
    }

    private static bool GroundMatches((double X, double Y) expected, (double X, double Y) actual) =>
        Math.Abs(expected.X - actual.X) < 1e-6 && Math.Abs(expected.Y - actual.Y) < 1e-6;

    private Task Settled() => Until(() => !_map.IsPanning && _completeRevision == _map.Revision && _complete == _map.Camera
        && _completeSize == (_map.ActualWidth, _map.ActualHeight));

    private async Task Until(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            while (!condition())
            {
                if (_fault is { } fault) throw new InvalidOperationException("Map faulted", fault);
                await Task.Delay(5, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!_token.IsCancellationRequested)
        { throw new TimeoutException($"Touch check did not reach its expected state. Camera: {_map.Camera}"); }
    }

    private void ObserveFrame(MapCamera camera, ulong revision, long sequence, double width, double height, bool complete)
    {
        _frameNotices++;
        if (!complete) return;
        _complete = camera;
        _completeRevision = revision;
        _completeSize = (width, height);
    }

    private void ObserveFault(Exception fault) => _fault = fault;

    public void Dispose()
    {
        _map.FramePresented -= ObserveFrame;
        _map.Faulted -= ObserveFault;
    }

    private Finger FingerAt(int id) => new(id, _window, _map);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Finger(int id, Window window, WpfMap map) : TouchDevice(id), IDisposable
    {
        private Point _point;
        private TouchAction _action;

        internal void Down(Point point)
        {
            _point = point;
            _action = TouchAction.Down;
            SetActiveSource(PresentationSource.FromVisual(window));
            Activate();
            ReportDown();
        }

        internal void Move(Point point)
        {
            _point = point;
            _action = TouchAction.Move;
            ReportMove();
        }

        internal void Up()
        {
            if (!IsActive) return;
            _action = TouchAction.Up;
            ReportUp();
            Deactivate();
        }

        internal void Vanish() => Deactivate();

        public override TouchPoint GetTouchPoint(IInputElement relativeTo)
        {
            var point = relativeTo is System.Windows.UIElement element ? map.TranslatePoint(_point, element) : _point;
            return new TouchPoint(this, point, new Rect(point, new Size(1, 1)), _action);
        }

        public override TouchPointCollection GetIntermediateTouchPoints(IInputElement relativeTo) => [GetTouchPoint(relativeTo)];

        public void Dispose() => Up();
    }
}
