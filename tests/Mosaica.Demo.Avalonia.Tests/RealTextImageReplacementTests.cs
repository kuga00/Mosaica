using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Mosaica.Demo.Avalonia.Tests;

// Uses local prototype PNGs made with a real font. When they are not given, the test is skipped rather than passed.
public sealed class ExistingTextImagesFactAttribute : FactAttribute
{
    public ExistingTextImagesFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")))
            Skip = "既存の実フォントPNGを指定した場合だけ実行するローカル試験。";
    }
}

public sealed class RealTextImageReplacementTests
{
    [ExistingTextImagesFact]
    public Task OneRealTextImageChangesWithoutChangingOtherEight() => RunReplacement(false);

    [ExistingTextImagesFact]
    public Task ManualButtonChangesOneRealTextImageAndRestoresIt() => RunReplacement(true);

    private static Task RunReplacement(bool manual) => SampleLifecycleTests.RunOnUiThread(async () =>
    {
        var directory = Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")!;
        var paths = Enumerable.Range(0, 9).Select(i => Path.Combine(directory, $"text-{i}.png")).ToArray();
        foreach (var path in paths) Assert.True(File.Exists(path), $"文字画像が必要: {path}");
        var bytes = paths.Select(File.ReadAllBytes).ToArray();
        Assert.Equal(9, bytes.Select(b => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b))).Distinct().Count());
        string[] keys = ["千", "代", "田", "区", "千代", "代田", "田区", "千代田", "千代田区"];
        var anchor = new Mosaica.Core.LngLat(139.75, 35.68);
        var map = new Mosaica.UI.Avalonia.MapControl { Center = anchor, Zoom = 10 };
        using var label = new FixedLabelOnMapControl(map, anchor, paths, 9, keys);
        var grid = new Grid();
        grid.Children.Add(map);
        grid.Children.Add(label);
        var panel = manual ? new FixedTextReplacementPanel(label, bytes[0], bytes[8]) : null;
        if (panel is not null) grid.Children.Add(panel);
        var window = new Window { Width = 600, Height = 400, Content = grid };
        try
        {
            window.Show();
            window.Measure(new Size(600, 400));
            window.Arrange(new Rect(0, 0, 600, 400));
            SKColor[] Capture()
            {
                using var captured = window.CaptureRenderedFrame();
                Assert.NotNull(captured);
                using var stream = new MemoryStream();
                captured.Save(stream, PngBitmapEncoderOptions.Default);
                using var decoded = SKBitmap.Decode(stream.ToArray());
                Assert.Equal(600, decoded.Width);
                Assert.Equal(400, decoded.Height);
                return decoded.Pixels;
            }
            var initial = Capture();
            var initialPanelBounds = panel?.Bounds ?? default;
            void ClickToggle()
            {
                var button = panel!.ToggleButton;
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
                Assert.NotNull(point);
                window.MouseDown(point.Value, MouseButton.Left);
                window.MouseUp(point.Value, MouseButton.Left);
            }
            var renderCount = map.RenderPassCountForTesting;
            var factoryCalls = 0;
            Bitmap LoadImage(int index)
            {
                factoryCalls++;
                using var stream = new MemoryStream(bytes[index]);
                return new Bitmap(stream);
            }
            Assert.False(label.ReplaceTextImage(0, "千", () => LoadImage(0)));
            Assert.Equal(0, factoryCalls);
            Assert.Equal(initial, Capture());
            if (manual) ClickToggle();
            else Assert.True(label.ReplaceTextImage(0, "千代田区", () => LoadImage(8)));
            Assert.Equal(manual ? 0 : 1, factoryCalls);
            var changed = Capture();
            // Only the first cell changes. The other eight cells and the area around them match exactly.
            var changedPixelCount = 0;
            for (var y = 0; y < 400; y++)
                for (var x = 0; x < 600; x++)
                {
                    var i = y * 600 + x;
                    if (manual && (initialPanelBounds.Contains(new Point(x, y)) || panel!.Bounds.Contains(new Point(x, y)))) continue;
                    if (x is >= 100 and < 220 && y is >= 110 and < 170)
                    {
                        if (initial[i] != changed[i]) changedPixelCount++;
                    }
                    else Assert.Equal(initial[i], changed[i]);
                }
            Assert.True(changedPixelCount > 0);
            Assert.False(label.ReplaceTextImage(0, "千代田区", () => LoadImage(8)));
            Assert.Equal(manual ? 0 : 1, factoryCalls);
            Assert.Equal(changed, Capture());
            if (manual) ClickToggle();
            else Assert.True(label.ReplaceTextImage(0, "千", () => LoadImage(0)));
            Assert.Equal(manual ? 0 : 2, factoryCalls);
            Assert.Equal(initial, Capture());
            Assert.Equal(anchor, map.Center);
            Assert.Equal(10, map.Zoom);
            Assert.Equal(renderCount, map.RenderPassCountForTesting);
        }
        finally
        {
            window.Close();
            await map.DisposeAsync();
        }
    });
}
