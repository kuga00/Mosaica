using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Themes.Fluent;
using Mosaica.Hosting.Skia;
using Xunit.Abstractions;

namespace Mosaica.UI.Avalonia.Tests;

// C9: when Tab stops on the map, the focus is visible in real pixels. The check
// compares the same perimeter band of the map (and, as a control, of a Fluent
// Button) before focus, on focus and after focus moves on. The map interior is
// not used. Rendering is Skia (UseHeadlessDrawing = false) with a local style.
[Collection("AvaloniaHeadless")]
public sealed class MapFocusVisualTests(ITestOutputHelper output)
{
    private const string Background = """{"version":8,"sources":{},"layers":[{"id":"bg","type":"background","paint":{"background-color":"#32465a"}}]}""";

    [Trait("Category", "E2E")]
    [Fact]
    public Task TabFocusOnTheMapIsVisibleOnItsPerimeterAndClearsWhenFocusMovesOn() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var before = new Button { Content = "Before", Margin = new Thickness(8) };
            var map = new MapControl { Zoom = 14, Margin = new Thickness(8) };
            var after = new Button { Content = "After", Margin = new Thickness(8) };
            var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
            Grid.SetRow(map, 1);
            Grid.SetRow(after, 2);
            grid.Children.Add(before);
            grid.Children.Add(map);
            grid.Children.Add(after);
            var window = new Window { Width = 320, Height = 280, Content = grid };
            window.Styles.Add(new FluentTheme());
            try
            {
                _ = map.Map;
                window.Show();
                map.SetMapStyle(MapStyle.Parse(Background));
                await Pump(window, () => map.AdapterFrameLifetimeForTesting?.HasReadyImages == true
                    && map.CompositionPacketForTesting is not null);

                Tab(window);
                Assert.Same(before, window.FocusManager?.GetFocusedElement());
                using var onBefore = await Settled(window);

                Tab(window);
                Assert.Same(map, window.FocusManager?.GetFocusedElement());
                var layer = AdornerLayer.GetAdornerLayer(map);
                output.WriteLine($"adorner layer: {layer is not null}; map FocusAdorner set: {map.IsSet(global::Avalonia.Controls.Control.FocusAdornerProperty)}; "
                    + $"layer DefaultFocusAdorner: {layer?.DefaultFocusAdorner is not null}");
                using var onMap = await Settled(window);

                Tab(window);
                Assert.Same(after, window.FocusManager?.GetFocusedElement());
                using var onAfter = await Settled(window);

                var mapBand = Band(map, window);
                var buttonBand = Band(before, window);
                var mapOn = Changed(onBefore, onMap, mapBand);
                var mapOff = Changed(onBefore, onAfter, mapBand);
                var buttonOn = Changed(onMap, onBefore, buttonBand);
                var buttonOff = Changed(onMap, onAfter, buttonBand);
                output.WriteLine($"map band: on {Describe(mapOn)}, after {Describe(mapOff)}");
                output.WriteLine($"button band (control): focused {Describe(buttonOn)}, after {Describe(buttonOff)}");

                // The comparison works: the reference button shows and clears its ring.
                AssertRing(buttonOn, "reference button on focus");
                Assert.Equal(0, buttonOff.Total);
                // The map shows a ring on all four sides and it clears afterwards.
                AssertRing(mapOn, "map on focus");
                Assert.Equal(0, mapOff.Total);
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });

    private static void Tab(Window window)
    {
        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
    }

    // A ring counts when each side has a changed run covering most of its length.
    private static void AssertRing(SideCounts counts, string what)
    {
        Assert.True(counts.Top >= counts.Width / 2 && counts.Bottom >= counts.Width / 2
            && counts.Left >= counts.Height / 2 && counts.Right >= counts.Height / 2,
            $"{what}: no ring on every side ({Describe(counts)}).");
    }

    private static string Describe(SideCounts c) =>
        $"total {c.Total}, top {c.Top}/{c.Width}, bottom {c.Bottom}/{c.Width}, left {c.Left}/{c.Height}, right {c.Right}/{c.Height}";

    private readonly record struct BandRect(int X0, int Y0, int X1, int Y1);
    private readonly record struct SideCounts(int Total, int Top, int Bottom, int Left, int Right, int Width, int Height);

    // The perimeter band: 4 px outside to 2 px inside the control's bounds.
    private static BandRect Band(global::Avalonia.Controls.Control control, Window window)
    {
        var origin = control.TranslatePoint(default, window)!.Value;
        return new BandRect((int)origin.X - 4, (int)origin.Y - 4,
            (int)(origin.X + control.Bounds.Width) + 4, (int)(origin.Y + control.Bounds.Height) + 4);
    }

    // Counts, per column (top/bottom) or row (left/right), whether any band pixel changed.
    private static SideCounts Changed(Bitmap a, Bitmap b, BandRect band)
    {
        var pa = Pixels(a, out var width, out var height);
        var pb = Pixels(b, out _, out _);
        bool Diff(int x, int y) => x >= 0 && y >= 0 && x < width && y < height && pa[y * width + x] != pb[y * width + x];
        int total = 0, top = 0, bottom = 0, left = 0, right = 0;
        const int depth = 6; // 4 outside + 2 inside
        for (var x = band.X0 + depth; x < band.X1 - depth; x++)
        {
            var t = false; var bo = false;
            for (var d = 0; d < depth; d++) { if (Diff(x, band.Y0 + d)) { t = true; total++; } if (Diff(x, band.Y1 - 1 - d)) { bo = true; total++; } }
            if (t) top++; if (bo) bottom++;
        }
        for (var y = band.Y0 + depth; y < band.Y1 - depth; y++)
        {
            var l = false; var r = false;
            for (var d = 0; d < depth; d++) { if (Diff(band.X0 + d, y)) { l = true; total++; } if (Diff(band.X1 - 1 - d, y)) { r = true; total++; } }
            if (l) left++; if (r) right++;
        }
        return new SideCounts(total, top, bottom, left, right, band.X1 - band.X0 - 2 * depth, band.Y1 - band.Y0 - 2 * depth);
    }

    private static uint[] Pixels(Bitmap bitmap, out int width, out int height)
    {
        width = bitmap.PixelSize.Width;
        height = bitmap.PixelSize.Height;
        var bytes = width * height * 4;
        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(bytes);
        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, width, height), buffer, bytes, width * 4);
            var raw = new int[width * height];
            System.Runtime.InteropServices.Marshal.Copy(buffer, raw, 0, raw.Length);
            return Array.ConvertAll(raw, value => unchecked((uint)value));
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer); }
    }

    private static async Task<Bitmap> Settled(Window window)
    {
        for (var i = 0; i < 5; i++) { using var frame = window.CaptureRenderedFrame(); await Task.Delay(20); }
        return window.CaptureRenderedFrame()!;
    }

    private static async Task Pump(Window window, Func<bool> complete)
    {
        for (var i = 0; !complete() && i < 500; i++)
        { using var image = window.CaptureRenderedFrame(); await Task.Delay(10); }
        Assert.True(complete(), "Timed out.");
    }
}
