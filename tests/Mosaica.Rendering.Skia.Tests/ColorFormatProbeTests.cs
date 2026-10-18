using SkiaSharp;
using Xunit.Abstractions;

namespace Mosaica.Rendering.Skia.Tests;

// Diagnostic isolation: raw Skia only, no Mosaica renderer, tiles, cache or UI.
public sealed class ColorFormatProbeTests(ITestOutputHelper output)
{
    [Fact]
    public void ObserveIdenticalSourceOverAcrossColorFormatsAndDrawingPrimitives()
    {
        foreach (var type in new[] { SKColorType.Bgra8888, SKColorType.Rgba8888 })
            foreach (var path in new[] { false, true })
                foreach (var intermediate in new[] { false, true })
                {
                    var info = new SKImageInfo(32, 32, type, SKAlphaType.Premul);
                    using var target = SKSurface.Create(info);
                    target.Canvas.Clear(SKColors.White);
                    foreach (var color in new[] { new SKColor(255, 0, 0, 128), new SKColor(0, 0, 255, 128) })
                    {
                        using var paint = new SKPaint { Color = color, IsAntialias = true, BlendMode = SKBlendMode.SrcOver };
                        using var shape = new SKPath();
                        shape.MoveTo(4, 4); shape.LineTo(28, 4); shape.LineTo(28, 28); shape.LineTo(4, 28); shape.Close();
                        void Draw(SKCanvas canvas)
                        {
                            if (path) canvas.DrawPath(shape, paint);
                            else canvas.DrawRect(new SKRect(4, 4, 28, 28), paint);
                        }
                        if (intermediate)
                        {
                            using var layer = SKSurface.Create(info);
                            layer.Canvas.Clear(SKColors.Transparent);
                            Draw(layer.Canvas);
                            using var image = layer.Snapshot();
                            target.Canvas.DrawImage(image, 0, 0);
                        }
                        else Draw(target.Canvas);
                    }
                    using var result = target.Snapshot();
                    using var bitmap = SKBitmap.FromImage(result);
                    var center = bitmap.GetPixel(16, 16);
                    output.WriteLine($"format={type} alpha={info.AlphaType} colorSpace=null primitive={(path ? "path" : "rect")} intermediate={intermediate} center=({center.Red},{center.Green},{center.Blue},{center.Alpha}) background={bitmap.GetPixel(0, 0)}");
                    Assert.Equal(SKColors.White, bitmap.GetPixel(0, 0));
                    Assert.Equal(255, center.Alpha);
                    Assert.True(center.Blue > center.Red && center.Red > center.Green);
                }
    }
}
