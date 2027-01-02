using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using SkiaSharp;

namespace Mosaica.UI.Wpf.LibreProbe;

internal static class Program
{
    private const int Width = 480;
    private const int Height = 360;

    [STAThread]
    private static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args is ["--foundation", var foundation])
        {
            Foundation.Run(foundation);
            return 0;
        }

        var evidence = args is ["--evidence", var folder] ? folder : null;
        var touchCase = args is ["--touch-check", var scenario] ? scenario : null;
        var clickCase = args is ["--click-check", var click] ? click : null;
        var overlayCase = args is ["--overlay-check", var overlay] ? overlay : null;
        var styleCase = args is ["--style-check", var styleScenario] ? styleScenario : null;
        var backgroundCase = args is ["--background-check", var background] ? background : null;
        var controlCase = args is ["--control-check", var control] ? control : null;
#if WINDOWS_PROBE
        if (args is ["--check", ..]) return ScreenCheck.Suite(args);
        using var check = args is ["--case", var path, var test] ? new ScreenCheck(path, test) : null;
        if (check != null) evidence = args[1];
#else
        if (args is ["--check"]) return TouchCheck.RunOverlaySuite();
#endif
        bool interactive = evidence is null && touchCase is null && overlayCase is null
            && clickCase is null && backgroundCase is null && styleCase is null && controlCase is null;
        var uri = args switch
        {
            ["--style", var url] => new Uri(url),
            ["--style", var url, "--markers", _] => new Uri(url),
            _ => null,
        };
        var markers = args is ["--style", _, "--markers", var count] ? int.Parse(count) : 0;
        ArgumentOutOfRangeException.ThrowIfNegative(markers);
        var tiles = new FixtureTiles();
        using var client = new HttpClient(tiles);
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new Window
        {
            Title = "Mosaica WPF map",
            Width = Width,
            Height = Height,
            Left = 40,
            Top = 40,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = interactive ? WindowStyle.SingleBorderWindow : WindowStyle.None,
            ResizeMode = interactive ? ResizeMode.CanResize : ResizeMode.NoResize,
        };

        WpfMap? map = null;
        using var shutdown = new CancellationTokenSource();
        var cancellation = shutdown.Token;
        Task workflow = Task.CompletedTask;
        bool closing = false;
        bool shuttingDown = false;
        window.Loaded += async (_, _) =>
        {
            workflow = RunAsync();
            try
            {
                await workflow;
            }
            catch
            {
                if (!closing) window.Close();
            }
        };
        window.Closing += async (_, e) =>
        {
            if (shuttingDown) return;
            e.Cancel = true;
            if (closing) return;
#if WINDOWS_PROBE
            if (check?.OnClosing(map) == false) return;
#endif
            closing = true;
            int exitCode = 0;
            try
            {
                try
                {
                    shutdown.Cancel();
                    await workflow;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                finally
                {
                    if (map is not null) await map.DisposeAsync();
                }
                Console.WriteLine("CLOSED");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                exitCode = 1;
            }
            shuttingDown = true;
            application.Shutdown(exitCode);
        };
        int result = application.Run(window);
#if WINDOWS_PROBE
        if (check != null && !check.Passed) return 1;
#endif
        return result;

        async Task RunAsync()
        {
            if (controlCase is not null)
            {
                await ControlCheck.RunAsync(window, controlCase, cancellation);
                if (!closing) window.Close();
                return;
            }
            var style = uri is null ? FixtureTiles.Style(client,
                translucent: touchCase == "partial-fill" || overlayCase is "motion" or "fill-edits"
                    || clickCase == "fill" || backgroundCase == "translucent",
                background: backgroundCase == "none" ? null : "#e0f1fa")
                : null;
            cancellation.ThrowIfCancellationRequested();
            var camera = uri is null ? new MapCamera(new LngLat(22.5, -21.943045533438177), 3)
                : new MapCamera(new LngLat(139.767, 35.681), 12);
            map = new WpfMap(camera);
            map.FramePresented += (view, revision, sequence, width, height, complete) =>
                Console.WriteLine($"FRAME revision={revision} sequence={sequence} complete={complete} size={width}x{height} camera={view.Center.Longitude:R},{view.Center.Latitude:R},{view.Zoom:R} attribution={map.Attribution}");
            map.Faulted += error => Console.Error.WriteLine(error);
            window.Content = backgroundCase is null ? map : new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x20, 0x40, 0x60)),
                Child = map,
            };
            if (styleCase is not null)
            {
                await StyleCheck.RunAsync(window, map, styleCase, cancellation);
                if (!closing) window.Close();
                return;
            }
            if (markers > 0)
                map.Map.ReplaceOverlays(OverlayExamples.Create(markers, map, Width, Height));
            if (overlayCase == "changes") tiles.Pause();
            using var touchCheck = touchCase is null && overlayCase is null && clickCase is null && backgroundCase is null
                ? null : new TouchCheck(window, map, cancellation);
#if WINDOWS_PROBE
            check?.Attach(window, map);
#endif
            if (clickCase == "display") await touchCheck!.ClickBeforeFirstFrame();
            if (backgroundCase is not null)
            {
                await touchCheck!.RunBackgroundAsync(backgroundCase, style!, tiles, client);
                if (!closing) window.Close();
                return;
            }
            if (uri is null) map.SetMapStyle(style);
            else map.SetMapStyle(uri, null);
            cancellation.ThrowIfCancellationRequested();
            if (clickCase is not null)
            {
                await touchCheck!.RunClickAsync(clickCase, tiles);
                if (!closing) window.Close();
                return;
            }
            if (overlayCase is not null)
            {
                await touchCheck!.RunOverlayAsync(overlayCase, tiles);
                if (!closing) window.Close();
                return;
            }
            if (touchCheck is not null)
            {
                await touchCheck.RunAsync(touchCase!, tiles);
                if (!closing) window.Close();
                return;
            }
#if WINDOWS_PROBE
            if (check != null)
            {
                await check.RunAsync(window, map, tiles, cancellation);
                if (!closing) window.Close();
                return;
            }
#endif
            if (evidence is not null)
                await ReadCommandsAsync(window, map, tiles, evidence, cancellation);
        }
    }

    internal static BitmapSource PresentedBitmap(WpfMap map)
    {
        // Inspect the actual frozen source without adding a capture API to the control.
        var element = map.Children.OfType<MapBitmap>().Single();
        var field = typeof(MapBitmap).GetField("_bitmap", BindingFlags.Instance | BindingFlags.NonPublic);
        if (field?.GetValue(element) is not BitmapSource source)
            throw new InvalidOperationException("No presented map bitmap");
        return source;
    }

    internal static void SavePresented(WpfMap map, string path)
    {
        var source = PresentedBitmap(map);
        using var bitmap = new SKBitmap(source.PixelWidth, source.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        source.CopyPixels(Int32Rect.Empty, bitmap.GetPixels(), bitmap.ByteCount, bitmap.RowBytes);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(path);
        png.SaveTo(file);
    }

    private static async Task ReadCommandsAsync(Window window, WpfMap map, FixtureTiles tiles, string output, CancellationToken cancellationToken)
    {
        while (await Task.Run(Console.ReadLine).WaitAsync(cancellationToken) is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                case ["tiles", var action] when action is "pause" or "resume" or "status":
                    if (action == "pause") tiles.Pause();
                    if (action == "resume") tiles.Resume();
                    Console.WriteLine($"TILES {action} waiting={tiles.Waiting}");
                    break;
                case ["pan", var longitude, var latitude]:
                    map.Camera = new MapCamera(new LngLat(double.Parse(longitude), double.Parse(latitude)), map.Camera.Zoom);
                    break;
                case ["size", var width, var height]:
                    window.Width = double.Parse(width);
                    window.Height = double.Parse(height);
                    break;
                case ["anchor", var label, var x, var y]:
                    var point = map.WorldAt(new Point(double.Parse(x), double.Parse(y)));
                    Console.WriteLine($"ANCHOR {label} x={point.X:R} y={point.Y:R}");
                    break;
                case ["save", var name]:
                    SavePresented(map, Path.Combine(output, name + "-presented.png"));
                    var image = await map.RenderHeadlessAsync();
                    await File.WriteAllBytesAsync(Path.Combine(output, name + "-headless.png"), image);
                    Console.WriteLine($"SAVED {name}");
                    break;
                case ["close-rendering"]:
                    window.Width = 1600;
                    window.Height = 1000;
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (!map.IsDrawing && DateTime.UtcNow < deadline)
                        await Task.Delay(1);
                    Console.WriteLine($"CLOSING drawing={map.IsDrawing}");
                    window.Close();
                    return;
                case ["close"]:
                    window.Close();
                    return;
            }
        }
    }
}
