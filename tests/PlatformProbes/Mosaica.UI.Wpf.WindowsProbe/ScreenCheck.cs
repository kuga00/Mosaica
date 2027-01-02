using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Mosaica.Control;
using Mosaica.Core;
using Point = System.Windows.Point;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace Mosaica.UI.Wpf.LibreProbe;

internal sealed class ScreenCheck : IDisposable
{
    private readonly string folder;
    private readonly string test;
    private readonly StreamWriter log;
    private readonly Timer timeout;
    private nint handle;
    private Rectangle area;
    private double scale;
    private MapCamera? complete;
    private volatile bool faulted;
    private volatile bool lostFocus;
    private bool done;
    private long? closeDeadline;
    private bool pressed;
    private bool shiftDown;
    private bool aborted;
    private readonly object button = new();
    internal bool Passed => done && !faulted;

    internal static int Suite(string[] args)
    {
        string[] passive = ["pan", "resize", "resize-burst", "close-rendering", "close-loading"];
        string[] cases = args switch
        {
            [_, _, "--initial-only"] => ["initial"],
            [_, _, "--no-input"] => passive,
            [_, _] => [.. passive, "drag", "wheel", "outside", "paused-drag", "paused-wheel",
                "double-in", "double-shift", "double-max", "double-min", "double-limit", "double-drag",
                "double-wheel", "double-lost", "double-close"],
            _ => throw new ArgumentException("--check <dir> [--initial-only|--no-input]")
        };
        var root = Directory.CreateDirectory(args[1]).FullName;
        var results = new List<string>();
        foreach (var name in cases)
        {
            var path = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true
            };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(ScreenCheck).Assembly.Location);
            foreach (var arg in new[] { "--case", path, name }) start.ArgumentList.Add(arg);
            Console.WriteLine($"START {name}");
            using var child = System.Diagnostics.Process.Start(start)!;
            var output = child.StandardOutput.ReadToEndAsync();
            var errors = child.StandardError.ReadToEndAsync();
            bool exited = child.WaitForExit(48000);
            if (!exited) { child.Kill(); child.WaitForExit(); }
            var stdout = output.GetAwaiter().GetResult();
            var stderr = errors.GetAwaiter().GetResult();
            File.WriteAllText(Path.Combine(path, "app.log"), stdout + stderr);
            bool ok = exited && child.ExitCode == 0 && stderr.Length == 0 && stdout.Contains("CLOSED");
            results.Add($"{(ok ? "PASS" : "FAIL")} {name} exit={child.ExitCode} timeout={!exited}");
            if (!ok) Console.Error.WriteLine(stdout + stderr);
        }
        File.WriteAllLines(Path.Combine(root, "summary.log"), results);
        foreach (var line in results) Console.WriteLine(line);
        return results.All(line => line.StartsWith("PASS", StringComparison.Ordinal)) ? 0 : 1;
    }

    internal ScreenCheck(string path, string name)
    {
        folder = Directory.CreateDirectory(path).FullName;
        test = name;
        log = new StreamWriter(PathFor("check.log")) { AutoFlush = true };
        timeout = new Timer(_ =>
        {
            try
            {
                lock (button)
                {
                    aborted = true;
                    Release();
                    if (shiftDown) SetShift(false);
                }
                Note("FAIL timeout");
            }
            finally { Environment.Exit(2); }
        }, null, 45000, Timeout.Infinite);
    }

    private string PathFor(string name) => Path.Combine(folder, name);
    private void Note(string line)
    {
        lock (log) log.WriteLine(line);
        Console.WriteLine(line);
    }

    internal void Attach(Window window, WpfMap map)
    {
        handle = new WindowInteropHelper(window).Handle;
        window.Deactivated += (_, _) => lostFocus = true;
        var core = typeof(Visual).Assembly;
        Note($"PresentationCore={core.FullName} path={core.Location}");
        Note($"Tier={RenderCapability.Tier >> 16} ProcessRenderMode={RenderOptions.ProcessRenderMode}");
        map.FramePresented += (camera, _, _, _, _, ready) => complete = ready ? camera : null;
        map.Faulted += error => { faulted = true; Note($"FAIL Faulted: {error}"); };
    }

    internal bool OnClosing(WpfMap? map)
    {
        if (test != "close-rendering" || closeDeadline is not { } limit) return true;
        bool drawing = map?.IsDrawing == true;
        done = drawing && Environment.TickCount64 < limit;
        Note($"CLOSING drawing={drawing}");
        return done;
    }

    private void Foreground()
    {
        if (lostFocus || GetForegroundWindow() != handle) throw new InvalidOperationException("Window not foreground");
        if (faulted) throw new InvalidOperationException("Faulted");
    }

    private void Measure(WpfMap map)
    {
        var start = map.PointToScreen(new Point());
        var end = map.PointToScreen(new Point(map.ActualWidth, map.ActualHeight));
        scale = VisualTreeHelper.GetDpi(map).DpiScaleX;
        var next = Rectangle.FromLTRB((int)Math.Round(start.X), (int)Math.Round(start.Y),
            (int)Math.Round(end.X), (int)Math.Round(end.Y));
        if (!area.IsEmpty && next != area) throw new InvalidOperationException("Map bounds changed");
        area = next;
    }

    internal async Task RunAsync(Window window, WpfMap map, FixtureTiles tiles, CancellationToken token)
    {
        try
        {
            await Task.Delay(100, token);
            Foreground();
            Measure(map);
            Note($"map={area} logical={map.ActualWidth}x{map.ActualHeight} scale={scale}");
            var initial = await Compare("initial");
            if (initial.X < 0) throw new InvalidOperationException("Missing reference marker");
            var before = map.Camera;
            if (test is "pan" or "close-loading")
            {
                bool loading = test == "close-loading";
                if (loading) tiles.Pause();
                map.Camera = new MapCamera(new LngLat(loading ? 112.5 : 25.3125, before.Center.Latitude), before.Zoom);
                if (map.Camera.Center.Longitude <= before.Center.Longitude) throw new InvalidOperationException("Pan failed");
                if (loading) await Blocked();
                else await Compare("program-pan");
            }
            else if (test == "close-rendering")
            {
                var limit = Environment.TickCount64 + 5000;
                closeDeadline = limit;
                try
                {
                    window.Height = 1000;
                    while (Environment.TickCount64 < limit)
                    {
                        window.Width = window.Width == 1600 ? 1592 : 1600;
                        var retryAt = Math.Min(limit, Environment.TickCount64 + 250);
                        while (Environment.TickCount64 < retryAt && !map.IsDrawing)
                            await Task.Delay(1, token);
                        if (!map.IsDrawing || Environment.TickCount64 >= limit) continue;

                        // Closing runs synchronously. A missed draw leaves the window open for another resize.
                        window.Close();
                        if (done) return;
                        await Task.Delay(16, token);
                    }
                    throw new InvalidOperationException("Not drawing at close");
                }
                finally { closeDeadline = null; }
            }
            else if (test is "resize" or "resize-burst")
            {
                for (int i = test == "resize" ? 0 : 12; i >= 0; i--)
                {
                    complete = null;
                    window.Width = 620 - 8 * i;
                    window.Height = 420 - 4 * i;
                    await Task.Delay(16, token);
                }
                area = default;
                await Until(() => map.ActualWidth == 620 && map.ActualHeight == 420, "Resize not applied");
                Measure(map);
                Note($"map={area} logical={map.ActualWidth}x{map.ActualHeight} scale={scale}");
                await Compare(test);
            }
            else if (test != "initial")
            {
                await Task.Run(() => Settle(token), token);
                Measure(map);
                if (test.StartsWith("double-", StringComparison.Ordinal))
                    await DoubleClick();
                else if (test == "wheel")
                {
                    await Wheel(initial, 120, "zoom-in");
                    await Wheel(initial, -120, "zoom-out");
                }
                else if (test == "paused-wheel")
                {
                    var target = new Point(32 * scale, 120 * scale);
                    await Task.Run(() => Move((int)Math.Round(target.X), (int)Math.Round(target.Y)), token);
                    CheckCursor();
                    var cursor = CursorPosition();
                    var anchor = map.PointFromScreen(new Point(cursor.X, cursor.Y));

                    // Offset the start so the anchored zoom-out crosses the tile edge
                    // and ends on whole device pixels for the exact headless comparison.
                    const double startZoom = 3.25;
                    double Correction(double distance)
                    {
                        double shift = distance * (1 - Math.Pow(2, before.Zoom - startZoom)) * scale;
                        return (Math.Round(shift) - shift) / scale;
                    }
                    double dx = Correction(map.ActualWidth / 2 - anchor.X);
                    double dy = Correction(map.ActualHeight / 2 - anchor.Y);
                    double radiansPerPixel = 2 * Math.PI / (512 * Math.Pow(2, before.Zoom));
                    double mercatorY = Math.Asinh(Math.Tan(before.Center.Latitude * Math.PI / 180));
                    var start = new LngLat(before.Center.Longitude + dx * radiansPerPixel * 180 / Math.PI,
                        Math.Atan(Math.Sinh(mercatorY - dy * radiansPerPixel)) * 180 / Math.PI);
                    map.Camera = new MapCamera(start, startZoom);
                    var marker = await Compare("before-wheel");
                    tiles.Pause();
                    await Wheel(target, -120, "wheel-final", marker);
                }
                else if (test is "drag" or "paused-drag" or "outside")
                {
                    bool outside = test == "outside", pause = test == "paused-drag";
                    int dx = pause ? (int)Math.Round(100 * scale) : 48;
                    int x = outside ? area.Width - 24 : 130;
                    if (pause) tiles.Pause();
                    try
                    {
                        await Task.Run(() => Drag(x, dx, token), token);
                        await Until(() => map.Camera.Center.Longitude < before.Center.Longitude &&
                            map.Camera.Center.Latitude > before.Center.Latitude && map.Camera.Zoom == before.Zoom,
                            "Camera did not move west/north");
                        Note($"camera={before.Center} -> {map.Camera.Center}");
                        if (pause) await Blocked();
                        await Held(initial + new Vector(dx, 24));
                    }
                    finally { await Task.Run(Release); }
                    await Until(() => !map.IsMouseCaptured, "Mouse still captured");
                    if (pause) await VerifyRetained(initial + new Vector(dx, 24), dx / 2);
                    if (outside)
                    {
                        var released = map.Camera;
                        await Task.Run(() => { Move(120, 110); Thread.Sleep(100); Move(180, 140); }, token);
                        await Task.Delay(200, token);
                        CheckCursor();
                        if (map.Camera != released) throw new InvalidOperationException("Pan continued after release");
                    }
                    var marker = await Compare("drag-final");
                    if (outside) await Wheel(marker, 120, "outside-wheel");
                }
                else throw new ArgumentException(test);
            }
            Foreground();
            done = true;
        }
        catch (Exception error)
        {
            Note($"FAIL {error}");
            if (GetForegroundWindow() == handle && map.IsVisible)
            {
                try
                {
                    Measure(map);
                    using var last = Capture();
                    last.Save(PathFor("last.png"), ImageFormat.Png);
                }
                catch (Exception failure) { Note($"Last capture failed: {failure.Message}"); }
            }
            throw;
        }

        async Task DoubleClick()
        {
            bool shift = test is "double-shift" or "double-min";
            if (test is "double-max" or "double-min")
                map.Camera = new MapCamera(map.Camera.Center, shift ? 0.5 : 29.5);
            await Until(() => complete == map.Camera, "Starting zoom not ready");
            var start = map.Camera;
            const int x = 130, y = 110;
            int dx = test switch
            {
                "double-limit" => (int)Math.Floor(3 * scale),
                "double-drag" => (int)Math.Floor(3 * scale) + 1,
                _ => 0
            };
            await Task.Run(() => Move(x, y), token);
            await Task.Delay(100, token);
            CheckCursor();
            var anchor = map.PointFromScreen(new Point(sent.X + dx, sent.Y));
            var world = map.WorldAt(test == "double-drag" ? map.PointFromScreen(new Point(sent.X, sent.Y)) : anchor);
            bool closeHeld = false;
            try
            {
                Press();
                Release();
                await Task.Delay(50, token);
                Press();
                await Until(() => map.IsMouseCaptured && !map.IsPanning, "No double-click candidate");
                if (map.Camera != start) throw new InvalidOperationException("Zoomed on press");
                if (test == "double-close")
                {
                    closeHeld = true; // Keep the button down through map disposal.
                    return;
                }
                if (dx != 0)
                {
                    Move(x + dx, y);
                    await Task.Delay(100, token);
                    CheckCursor();
                }
                if (test == "double-drag")
                    await Until(() => map.IsPanning && map.IsMouseCaptured && map.Camera != start, "No drag");
                else if (map.Camera != start) throw new InvalidOperationException("Moved before release");
                if (test == "double-lost") map.ReleaseMouseCapture();
                if (test == "double-wheel")
                {
                    Send(0x0800, data: 120);
                    await Until(() => !map.IsMouseCaptured && map.Camera.Zoom == start.Zoom + .25, "Wheel ignored");
                }
                if (shift) SetShift(true);
                Release();
                await Until(() => !map.IsMouseCaptured, "Still captured");
                await Task.Delay(100, token);
            }
            finally
            {
                if (!closeHeld) Release();
                if (shiftDown) SetShift(false);
            }

            double expected = test switch
            {
                "double-wheel" => start.Zoom + .25,
                "double-lost" or "double-drag" => start.Zoom,
                _ => Math.Clamp(start.Zoom + (shift ? -1 : 1), 0, 30)
            };
            var actual = map.WorldAt(anchor);
            var drift = Math.Max(Math.Abs(actual.X - world.X), Math.Abs(actual.Y - world.Y));
            Note($"{test} zoom={map.Camera.Zoom} dx={dx / scale} drift={drift:R}");
            if (map.Camera.Zoom != expected || !(drift <= 1e-7))
                throw new InvalidOperationException("Wrong double-click zoom or anchor");
        }

        async Task Blocked()
        {
            await Until(() => tiles.Waiting > 0, "No blocked tiles");
            Note($"TILES waiting={tiles.Waiting}");
        }

        async Task Held(Point expected)
        {
            await Until(() =>
            {
                Measure(map);
                using var held = Capture();
                CheckCursor();
                var actual = Marker(Pixels(held));
                Note($"held marker={actual} expected={expected} waiting={tiles.Waiting}");
                if (test.StartsWith("paused-", StringComparison.Ordinal) && tiles.Waiting == 0)
                    throw new InvalidOperationException("No blocked tiles");
                if (!Near(actual, expected)) return false;
                held.Save(PathFor(test + "-held.png"), ImageFormat.Png);
                return true;
            }, "Marker displacement mismatch");
        }

        async Task VerifyRetained(Point expected, int x)
        {
            await Task.Delay(500, token);
            Foreground();
            Measure(map);
            using var screen = Capture();
            int waiting = tiles.Waiting;
            var rgb = Pixels(screen);
            var actual = Marker(rgb);
            int y = area.Height / 2;
            int color = rgb[y * area.Width + x];
            Note($"retained 500ms waiting={waiting} marker={actual} expected={expected} band=({x},{y}) RGB=0x{color:x6}");
            screen.Save(PathFor(test + "-retained.png"), ImageFormat.Png);
            if (waiting == 0) throw new InvalidOperationException("No blocked tiles");
            if (!Near(actual, expected)) throw new InvalidOperationException("Retained marker displacement mismatch");
            if (color != 0xe0f1fa)
                throw new InvalidOperationException($"Retained image band RGB 0x{color:x6} does not match the style background 0xe0f1fa");
            tiles.Resume();
        }

        async Task Wheel(Point target, int delta, string name, Point? paused = null)
        {
            if (target.X < 0) throw new InvalidOperationException("No anchor marker");
            await Task.Run(() => Move((int)Math.Round(target.X), (int)Math.Round(target.Y)), token);
            await Task.Delay(100, token);
            CheckCursor();
            var p = CursorPosition();
            var anchor = map.PointFromScreen(new Point(p.X, p.Y));
            var world = map.WorldAt(anchor);
            var zoom = map.Camera.Zoom;
            await Task.Run(() => Send(0x0800, data: unchecked((uint)delta)), token);
            await Until(() => (map.Camera.Zoom - zoom) * delta > 0, "Wheel not applied");
            var after = map.WorldAt(anchor);
            var drift = Math.Max(Math.Abs(after.X - world.X), Math.Abs(after.Y - world.Y));
            Note($"{name} world drift={drift:R} zoom={map.Camera.Zoom}");
            if (!(drift <= 1e-7)) throw new InvalidOperationException("World anchor drift");
            if (paused is { } marker)
            {
                await Blocked();
                var center = new Point(p.X - area.X - .5, p.Y - area.Y - .5);
                double ratio = Math.Pow(2, map.Camera.Zoom - zoom);
                var expected = center + (marker - center) * ratio;
                await Held(expected);
                double rightBand = (area.Width - (p.X - area.X)) * (1 - ratio);
                await VerifyRetained(expected, (int)(area.Width - rightBand / 2));
            }
            var final = await Compare(name);
            CheckCursor();
            Note($"{name} marker={final} anchor={target}");
            if (paused == null && !Near(final, target)) throw new InvalidOperationException("Marker drift");
        }

        static bool Near(Point actual, Point expected) => actual.X >= 0 &&
            Math.Abs(actual.X - expected.X) <= 1 && Math.Abs(actual.Y - expected.Y) <= 1;

        async Task Until(Func<bool> condition, string failure)
        {
            var limit = Environment.TickCount64 + 5000;
            do
            {
                token.ThrowIfCancellationRequested();
                Foreground();
                if (pressed) CheckCursor();
                if (condition()) return;
                await Task.Delay(60, token);
            } while (Environment.TickCount64 < limit);
            throw new InvalidOperationException(failure);
        }

        async Task<Point> Compare(string name)
        {
            await Until(() => complete is { } camera && camera.Equals(map.Camera), "No complete frame");
            var path = PathFor(name + "-headless.png");
            await File.WriteAllBytesAsync(path, await map.RenderHeadlessAsync(), token);
            using var reference = new Bitmap(path);
            var expected = Pixels(reference);
            int rows = area.Height - (int)Math.Ceiling(32 * scale);
            var presentedPath = PathFor(name + "-presented.png");
            Program.SavePresented(map, presentedPath);
            using var presented = new Bitmap(presentedPath);
            var pixels = Pixels(presented);
            LogDifference("presented-headless", pixels, presented.Size, expected, reference.Size);
            int[]? lastScreen = null;
            try
            {
                if (map.Camera.Zoom % 1 != 0 && test is "wheel" or "paused-wheel" or "outside")
                {
                    if (presented.Size != reference.Size || presented.Size != area.Size)
                        throw new InvalidOperationException("Presented image size mismatch");
                    if (!Near(Marker(pixels), Marker(expected)))
                        throw new InvalidOperationException("Presented marker drift");
                    int differences = 0;
                    for (int i = 0; i < rows * area.Width; i++)
                    {
                        if (pixels[i] == expected[i]) continue;
                        // Allow one pixel of filtering at an edge shared by both images.
                        // A seam in a flat area or a missing shape has an edge on only one side.
                        if (!AtEdge(expected, i, area.Width, rows) || !AtEdge(pixels, i, area.Width, rows))
                            throw new InvalidOperationException($"Difference outside edges at {i % area.Width},{i / area.Width}");
                        if (!WithinEdgeColors(expected, pixels[i], i, area.Width, rows))
                            throw new InvalidOperationException($"Unexpected edge color at {i % area.Width},{i / area.Width}");
                        differences++;
                    }
                    Note($"{name} headlessEdgeDifferences={differences}");
                    expected = pixels;
                }
                await Until(() =>
                {
                    Measure(map);
                    using var screen = Capture();
                    screen.Save(PathFor(name + "-screen.png"), ImageFormat.Png);
                    Note($"{name} screen={screen.Size} headless={reference.Size} comparedRows={rows}");
                    if (screen.Size != reference.Size || rows <= 0)
                        throw new InvalidOperationException("Image size mismatch");
                    lastScreen = Pixels(screen);
                    int count = 0;
                    for (int i = 0; i < rows * area.Width; i++)
                        if (lastScreen[i] != expected[i]) count++;
                    Note($"{name} differingPixels={count}");
                    return count == 0;
                }, name + " map pixels differ");
            }
            finally
            {
                // A marker or edge check can fail before the first screen comparison.
                if (lastScreen is null)
                {
                    using var screen = Capture();
                    screen.Save(PathFor(name + "-screen.png"), ImageFormat.Png);
                    lastScreen = Pixels(screen);
                }
                LogDifference("screen-presented", lastScreen, area.Size, pixels, presented.Size);
            }
            Note($"PASS {name}");
            return Marker(expected);

            void LogDifference(string pair, int[] left, System.Drawing.Size leftSize, int[] right, System.Drawing.Size rightSize)
            {
                if (leftSize != rightSize || leftSize != area.Size || rows <= 0)
                {
                    Note($"{name} {pair} cannot compare sizes={leftSize}/{rightSize} comparedRows={rows}");
                    return;
                }

                int count = 0, maxDelta = 0;
                var samples = new List<string>();
                for (int i = 0; i < rows * leftSize.Width; i++)
                {
                    int a = left[i], b = right[i];
                    if (a == b) continue;
                    count++;
                    for (int shift = 0; shift <= 16; shift += 8)
                        maxDelta = Math.Max(maxDelta, Math.Abs(((a >> shift) & 255) - ((b >> shift) & 255)));
                    if (count <= 5)
                        samples.Add($"({i % leftSize.Width},{i / leftSize.Width}) #{a:X6}/#{b:X6}");
                }
                Note($"{name} {pair} differingPixels={count} maxChannelDelta={maxDelta} RGB={string.Join(" ", samples)}");
            }
        }
    }

    private static bool AtEdge(int[] pixels, int index, int width, int rows)
    {
        int x = index % width, y = index / width;
        for (int j = Math.Max(0, y - 1); j <= Math.Min(rows - 1, y + 1); j++)
            for (int i = Math.Max(0, x - 1); i <= Math.Min(width - 1, x + 1); i++)
                if (pixels[j * width + i] != pixels[index]) return true;
        return false;
    }

    private static bool WithinEdgeColors(int[] reference, int presented, int index, int width, int rows)
    {
        // Zoom-in filtering exceeded the local range by at most 4 per channel.
        // Allow twice that for rounding variation while rejecting unrelated colors.
        const int tolerance = 8;
        int x = index % width, y = index / width;
        for (int shift = 0; shift <= 16; shift += 8)
        {
            int min = 255, max = 0;
            for (int j = Math.Max(0, y - 1); j <= Math.Min(rows - 1, y + 1); j++)
                for (int i = Math.Max(0, x - 1); i <= Math.Min(width - 1, x + 1); i++)
                {
                    int channel = (reference[j * width + i] >> shift) & 0xff;
                    min = Math.Min(min, channel);
                    max = Math.Max(max, channel);
                }
            int value = (presented >> shift) & 0xff;
            if (value < min - tolerance || value > max + tolerance) return false;
        }
        return true;
    }

    private Bitmap Capture()
    {
        var image = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb);
        try
        {
            using var graphics = Graphics.FromImage(image);
            graphics.CopyFromScreen(area.Location, System.Drawing.Point.Empty, area.Size);
            return image;
        }
        catch (Exception error)
        {
            image.Dispose();
            throw new InvalidOperationException("Screen capture failed", error);
        }
    }

    private static int[] Pixels(Bitmap image)
    {
        var rgb = new int[image.Width * image.Height];
        var data = image.LockBits(new Rectangle(default, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < image.Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, rgb, y * image.Width, image.Width);
        }
        finally { image.UnlockBits(data); }
        for (int i = 0; i < rgb.Length; i++) rgb[i] &= 0xffffff;
        return rgb;
    }

    private Point Marker(int[] rgb)
    {
        double x = 0, y = 0, count = 0;
        for (int i = 0; i < area.Width * (area.Height - Math.Ceiling(32 * scale)); i++)
        {
            if (rgb[i] != 0xd12742) continue;
            x += i % area.Width;
            y += i / area.Width;
            count++;
        }
        return count == 0 ? new Point(-1, -1) : new Point(x / count, y / count);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint Extra;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out System.Drawing.Point point);

    private static System.Drawing.Point CursorPosition() => GetCursorPos(out var point)
        ? point : throw new InvalidOperationException($"GetCursorPos failed: {Marshal.GetLastWin32Error()}");

    private System.Drawing.Point sent;

    private void CheckCursor()
    {
        var actual = CursorPosition();
        Note($"cursor actual={actual} sent={sent}");
        if (Math.Abs(actual.X - sent.X) > 1 || Math.Abs(actual.Y - sent.Y) > 1)
            throw new InvalidOperationException("Cursor moved by other input");
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, ref Input input, int size);

    private void Send(uint flags, int x = 0, int y = 0, uint data = 0)
    {
        var input = new Input { Mouse = new MouseInput { Flags = flags, Data = data, X = x, Y = y } };
        if (flags != 4) Foreground();
        if (SendInput(1, ref input, Marshal.SizeOf<Input>()) != 1)
            throw new InvalidOperationException($"SendInput flags={flags} sent=0/1 error={Marshal.GetLastWin32Error()}");
    }

    private void Press()
    {
        lock (button)
        {
            if (aborted) throw new OperationCanceledException("Double-click timed out");
            Send(2);
            pressed = true;
        }
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);

    private void SetShift(bool down)
    {
        lock (button)
        {
            if (down && aborted) throw new OperationCanceledException("Double-click timed out");
            keybd_event(0x10, 0, down ? 0u : 2u, 0);
            shiftDown = down;
        }
    }

    private void Release()
    {
        lock (button)
        {
            if (!pressed) return;
            Send(4);
            pressed = false;
        }
    }

    private void Move(int x, int y)
    {
        // Absolute coordinates are normalized across the virtual desktop.
        static int Axis(int pixel, int index) =>
            (int)((pixel - GetSystemMetrics(index) + 0.5) * 65536 / GetSystemMetrics(index + 2));
        sent = new System.Drawing.Point(area.Left + x, area.Top + y);
        Send(0xC001, Axis(sent.X, 76), Axis(sent.Y, 77));
    }

    private void Settle(CancellationToken token)
    {

        var previous = CursorPosition();
        long stableSince = Environment.TickCount64, deadline = stableSince + 15000;
        while (true)
        {
            Thread.Sleep(20);
            token.ThrowIfCancellationRequested();
            Foreground();
            var current = CursorPosition();
            long now = Environment.TickCount64;
            if (now > deadline) throw new InvalidOperationException("Cursor did not settle");
            if (current != previous) stableSince = now;
            if (now - stableSince >= 1000) break;
            previous = current;
        }
    }

    private void Drag(int x, int dx, CancellationToken token)
    {
        Move(x, 110);
        Thread.Sleep(60);
        token.ThrowIfCancellationRequested();
        lock (button)
        {
            CheckCursor();
            if (aborted) throw new OperationCanceledException("Drag timed out");
            Send(2);
            pressed = true;
        }
        Thread.Sleep(60);
        token.ThrowIfCancellationRequested();
        Move(x + dx, 134);
        CheckCursor();
    }

    public void Dispose()
    {
        timeout.Dispose();
        Release();
        log.Dispose();
    }
}
