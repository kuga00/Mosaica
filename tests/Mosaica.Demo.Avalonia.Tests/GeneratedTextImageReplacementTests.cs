using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Demo.Avalonia.Tests;

public sealed class GeneratedTextImageReplacementTests
{
    [ExistingTextImagesFact]
    public Task ChangedTextIsRasterizedOnceAndOtherEightStayUnchanged() => SampleLifecycleTests.RunOnUiThread(async () =>
    {
        var factory = new FixedGlyphTextRasterizer(Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")!);
        string[] keys = ["千", "代", "田", "区", "千代", "代田", "田区", "千代田", "千代田区"];
        var directory = Path.Combine(Path.GetTempPath(), $"mosaica-generated-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var paths = keys.Select((_, i) => Path.Combine(directory, $"{i}.png")).ToArray();
        Mosaica.UI.Avalonia.MapControl? map = null;
        FixedLabelOnMapControl? label = null;
        Window? window = null;
        try
        {
            // The initial nine images are also created from the PBF. No existing comparison PNG is used.
            for (var i = 0; i < keys.Length; i++) File.WriteAllBytes(paths[i], factory.CreatePng(keys[i]));
            Assert.Equal(9, factory.BuildCount);
            var reads = factory.FontReadCount;
            var anchor = new LngLat(139.75, 35.68);
            map = new Mosaica.UI.Avalonia.MapControl { Center = anchor, Zoom = 10 };
            label = new FixedLabelOnMapControl(map, anchor, paths, 9, keys);
            foreach (var path in paths) File.Delete(path);
            var grid = new Grid();
            grid.Children.Add(map);
            grid.Children.Add(label);
            window = new Window { Width = 600, Height = 400, Content = grid };
            window.Show();
            window.Measure(new Size(600, 400));
            window.Arrange(new Rect(0, 0, 600, 400));
            SKColor[] Capture()
            {
                using var captured = window.CaptureRenderedFrame();
                Assert.NotNull(captured);
                using var stream = new MemoryStream();
                captured.Save(stream, PngBitmapEncoderOptions.Default);
                using var bitmap = SKBitmap.Decode(stream.ToArray());
                Assert.Equal(600, bitmap.Width);
                Assert.Equal(400, bitmap.Height);
                return bitmap.Pixels;
            }
            var before = Capture();
            var mapRenders = map.RenderPassCountForTesting;
            Assert.False(label.ReplaceTextImage(0, "千", () => factory.CreateBitmap("千")));
            Assert.Equal(9, factory.BuildCount);
            Assert.True(label.ReplaceTextImage(0, "千代田区", () => factory.CreateBitmap("千代田区")));
            Assert.Equal(10, factory.BuildCount);
            var after = Capture();
            var changes = 0;
            for (var y = 0; y < 400; y++)
                for (var x = 0; x < 600; x++)
                {
                    var i = y * 600 + x;
                    if (x is >= 100 and < 220 && y is >= 110 and < 170)
                    {
                        if (before[i] != after[i]) changes++;
                    }
                    else Assert.Equal(before[i], after[i]);
                }
            Assert.True(changes > 0);
            Assert.False(label.ReplaceTextImage(0, "千代田区", () => factory.CreateBitmap("千代田区")));
            Assert.Equal(10, factory.BuildCount);
            Assert.Equal(after, Capture());
            Assert.Throws<ArgumentException>(() => label.ReplaceTextImage(0, "新", () => factory.CreateBitmap("新")));
            Assert.Equal(10, factory.BuildCount);
            Assert.Equal(after, Capture());
            Assert.False(label.ReplaceTextImage(0, "千代田区", () => factory.CreateBitmap("千代田区")));
            Assert.True(label.ReplaceTextImage(0, "千", () => factory.CreateBitmap("千")));
            Assert.Equal(11, factory.BuildCount);
            Assert.Equal(before, Capture());
            Assert.Equal(reads, factory.FontReadCount);
            Assert.Equal(anchor, map.Center);
            Assert.Equal(10, map.Zoom);
            Assert.Equal(mapRenders, map.RenderPassCountForTesting);
        }
        finally
        {
            window?.Close();
            label?.Dispose();
            if (map is not null) await map.DisposeAsync();
            foreach (var path in paths) File.Delete(path);
            Directory.Delete(directory); // Only this test's own empty folder. Not recursive.
        }
    });

}
