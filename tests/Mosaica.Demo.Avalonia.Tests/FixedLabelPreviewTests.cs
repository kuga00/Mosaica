using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Mosaica.Demo.Avalonia.Tests;

public sealed class FixedLabelPreviewTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(9, false)]
    [InlineData(9, true)]
    public Task MapComparisonObservesDragWithoutTakingPointerCapture(int labelCount, bool differentImages) => SampleLifecycleTests.RunOnUiThread(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"mosaica-fixed-label-{Guid.NewGuid():N}.png");
        var paths = differentImages ? Enumerable.Range(0, 9).Select(i => path + $"-{i}.png").ToArray() : new[] { path };
        var colors = Enumerable.Range(0, paths.Length).Select(i => differentImages ? new SKColor((byte)(20 + i * 20), 30, 60) : SKColors.Black).ToArray();
        var widths = Enumerable.Range(0, paths.Length).Select(i => 20 + i * 2).ToArray();
        for (var i = 0; i < paths.Length; i++)
        {
            using var raster = SKSurface.Create(new SKImageInfo(widths[i], 10));
            raster.Canvas.Clear(colors[i]);
            using var image = raster.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(paths[i], data.ToArray());
        }
        var anchor = new Mosaica.Core.LngLat(139.75, 35.68);
        var map = new Mosaica.UI.Avalonia.MapControl { Center = anchor, Zoom = 10 };
        var keys = differentImages
            ? new[] { "千", "代", "田", "区", "千代", "代田", "田区", "千代田", "千代田区" }
            : paths;
        var label = new FixedLabelOnMapControl(map, anchor, paths, labelCount, keys);
        // Also checks that every operation works with the loaded images alone, without reading the files again.
        foreach (var imagePath in paths) File.Delete(imagePath);
        var grid = new Grid();
        grid.Children.Add(map);
        grid.Children.Add(label);
        var window = new Window { Width = 600, Height = 400, Content = grid };
        try
        {
            window.Show();
            window.Measure(new Size(600, 400));
            window.Arrange(new Rect(0, 0, 600, 400));
            var initial = label.ImagePositionForTesting;
            SKColor[] CapturePixels()
            {
                using var captured = window.CaptureRenderedFrame();
                Assert.NotNull(captured);
                using var png = new MemoryStream();
                captured.Save(png, PngBitmapEncoderOptions.Default);
                using var decoded = SKBitmap.Decode(png.ToArray());
                return decoded.Pixels;
            }
            void AssertImagePixels()
            {
                var pixels = CapturePixels();
                for (var i = 0; i < colors.Length; i++)
                    Assert.Equal(differentImages ? widths[i] * 10 : labelCount * 20 * 10,
                        pixels.Count(p => p == colors[i]));
            }
            AssertImagePixels();
            if (differentImages)
            {
                var before = CapturePixels();
                var renderCount = map.RenderPassCountForTesting;
                var camera = map.Center;
                var zoom = map.Zoom;
                var factoryCalls = 0;
                Bitmap CreateReplacement()
                {
                    factoryCalls++;
                    using var raster = SKSurface.Create(new SKImageInfo(40, 10));
                    raster.Canvas.Clear(SKColors.Red);
                    using var image = raster.Snapshot();
                    using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
                    using var stream = new MemoryStream(encoded.ToArray());
                    return new Bitmap(stream);
                }
                Assert.False(label.ReplaceTextImage(0, "千", CreateReplacement));
                Assert.Equal(0, factoryCalls);
                Assert.Equal(before, CapturePixels());
                Assert.True(label.ReplaceTextImage(0, "千代田区", CreateReplacement));
                Assert.Equal(1, factoryCalls);
                var after = CapturePixels();
                Assert.DoesNotContain(after, pixel => pixel == colors[0]);
                Assert.Equal(400, after.Count(p => p == SKColors.Red));
                foreach (var color in colors.Skip(1))
                    Assert.Equal(before.Select(p => p == color), after.Select(p => p == color));
                Assert.Equal(initial, label.ImagePositionForTesting);
                Assert.Equal(camera, map.Center);
                Assert.Equal(zoom, map.Zoom);
                Assert.Equal(renderCount, map.RenderPassCountForTesting);
                Assert.False(label.ReplaceTextImage(0, "千代田区", CreateReplacement));
                Assert.Equal(1, factoryCalls);
                Assert.Throws<InvalidOperationException>(() => label.ReplaceTextImage(0, "区", () => throw new InvalidOperationException("生成失敗")));
                Assert.Equal(after, CapturePixels());
                Assert.False(label.ReplaceTextImage(0, "千代田区", CreateReplacement)); // A failure does not change the key either.
                colors[0] = SKColors.Red;
                widths[0] = 40;
            }
            Assert.False(label.IsHitTestVisible);
            window.MouseDown(new Point(20, 20), MouseButton.Left);
            window.MouseMove(new Point(120, 70));
            Assert.Equal(initial + new Vector(100, 50), label.ImagePositionForTesting);
            AssertImagePixels();
            Assert.NotEqual(anchor, map.Center); // The map also receives the input and moves.
            window.MouseUp(new Point(120, 70), MouseButton.Left);
            Assert.False(label.IsDraggingForTesting);
            Assert.Equal(initial + new Vector(100, 50), label.ImagePositionForTesting);
            AssertImagePixels();
            window.MouseMove(new Point(150, 100));
            Assert.Equal(initial + new Vector(100, 50), label.ImagePositionForTesting);
            map.Center = anchor;
            Assert.Equal(initial, label.ImagePositionForTesting);
        }
        finally
        {
            window.Close();
            label.Dispose();
            await map.DisposeAsync();
            foreach (var imagePath in paths) File.Delete(imagePath);
        }
    });

    [Fact]
    public Task RetainedImageMovesByPointerDeltaAndStaysAtRelease() => SampleLifecycleTests.RunOnUiThread(() =>
    {
        using var raster = SKSurface.Create(new SKImageInfo(20, 10));
        raster.Canvas.Clear(SKColors.Black);
        using var image = raster.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = new MemoryStream(data.ToArray());
        using var bitmap = new Bitmap(stream);
        var control = new FixedLabelDragControl(bitmap);
        var window = new Window { Width = 600, Height = 400, Content = control };
        try
        {
            window.Show();
            window.Measure(new Size(600, 400));
            window.Arrange(new Rect(0, 0, 600, 400));
            window.MouseDown(new Point(20, 20), MouseButton.Left);
            window.MouseMove(new Point(120, 70));
            Assert.Equal(new Point(300, 200), control.ImagePositionForTesting);
            window.MouseMove(new Point(180, 90));
            window.MouseUp(new Point(180, 90), MouseButton.Left);
            Assert.Equal(new Point(360, 220), control.ImagePositionForTesting);
            window.MouseMove(new Point(200, 100));
            Assert.Equal(new Point(360, 220), control.ImagePositionForTesting);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });
}
