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
        var factory = new FourGlyphRasterizer(Environment.GetEnvironmentVariable("MOSAICA_REAL_LABEL_PREVIEW_DIR")!);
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

    // Test only. 18px, black, no halo, scale 1, fixed origin; anything but the four glyphs is rejected.
    // No text shaping, collision, async work or product cache. Uses the existing DrawLabels as is.
    private sealed class FourGlyphRasterizer
    {
        private readonly Dictionary<uint, GlyphRecord> _glyphs = new();
        private readonly SkiaTileRenderer _renderer = new();
        private readonly StyleColor _color = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"l","type":"line","source":"s","source-layer":"roads"}]}
            """).Layers[0].Line!.Color;
        internal int BuildCount { get; private set; }
        internal int FontReadCount { get; private set; }

        internal FourGlyphRasterizer(string directory)
        {
            foreach (var start in "千代田区".Select(c => c / 256 * 256).Distinct())
            {
                var range = $"{start}-{start + 255}";
                var payload = File.ReadAllBytes(Path.Combine(directory, $"noto-sans-regular-{range}.pbf"));
                FontReadCount++;
                var decoded = new GlyphPbfDecoder().Decode(payload, range, GlyphBitmapLayout.Create(3, 3));
                foreach (var c in "千代田区".Where(c => c / 256 * 256 == start)) _glyphs[c] = decoded.Glyphs[c];
            }
        }

        internal Bitmap CreateBitmap(string text)
        {
            using var stream = new MemoryStream(CreatePng(text));
            return new Bitmap(stream);
        }

        internal byte[] CreatePng(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > 4 || text.Any(c => !_glyphs.ContainsKey(c)))
                throw new ArgumentException("取得済み4文字だけ、長さ1〜4の固定試作です。", nameof(text));
            var commands = new List<LabelGlyphDrawCommand>();
            double cursor = 0;
            foreach (var c in text)
            {
                var g = _glyphs[c];
                commands.Add(new LabelGlyphDrawCommand(c, g.Bitmap, g.BitmapWidth, g.BitmapHeight,
                    g.Width, g.Height, g.Left, g.Top, g.Advance, cursor, 0, 0));
                cursor += g.Advance * .75;
            }
            var size = new SizeD(160, 96);
            using var surface = SkiaRenderSurface.CreateOwned(size, 1);
            surface.Canvas.Clear(SKColors.Transparent);
            using (var frame = _renderer.BeginFrame(surface, new ViewportSnapshot(
                new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero), new ViewportMetrics(size, 1))))
            using (var plan = new ResolvedLabelFramePlan<SkiaPreparedTile>(
                [new LabelPlacementResult(text, new ScreenPoint(32, 32), 18, 0, _color, _color, 1, 0, 0, commands)],
                Array.Empty<LeaseDrawPin<SkiaPreparedTile>>()))
                _renderer.DrawLabels(frame, plan);
            surface.Canvas.Flush();
            using var image = surface.OwnedSurface!.Snapshot();
            using var pixels = image.PeekPixels();
            var left = image.Width;
            var top = image.Height;
            var right = 0;
            var bottom = 0;
            for (var y = 0; y < image.Height; y++)
                for (var x = 0; x < image.Width; x++)
                    if (pixels.GetPixelColor(x, y).Alpha != 0)
                    {
                        left = Math.Min(left, x); top = Math.Min(top, y);
                        right = Math.Max(right, x + 1); bottom = Math.Max(bottom, y + 1);
                    }
            if (right <= left || bottom <= top) throw new InvalidOperationException("文字画像が空です。");
            using var cropped = image.Subset(new SKRectI(left, top, right, bottom));
            using var encoded = cropped.Encode(SKEncodedImageFormat.Png, 100);
            var result = encoded.ToArray();
            BuildCount++;
            return result;
        }
    }
}
