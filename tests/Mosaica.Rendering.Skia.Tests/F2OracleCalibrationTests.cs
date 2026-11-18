using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;
using Xunit.Abstractions;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class F2OracleCalibrationTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(.25)]
    [InlineData(.49)]
    [InlineData(.5)]
    [InlineData(.51)]
    [InlineData(.75)]
    public void UnsplitPatternAndKnownGoodGuttersAgreeInPremul(double phase)
    {
        const int width = 80;
        const int side = 512;
        var placement = new TilePlacement(new TileId(14, 8192, 8192), 0);
        var metrics = new ViewportMetrics(new SizeD(width,width), 1);
        var origin = width / 2.0 + phase - side;
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint((width / 2.0 - origin) / 2,
            (width / 2.0 - origin) / 2), new TileGeometryContext(placement, 512));
        var view = new ViewportSnapshot(new CameraState(center, 15, 0, Insets.Zero), metrics);
        using var whole = new SKBitmap(1028, 1028, SKColorType.Rgba8888, SKAlphaType.Premul);
        // Independent image in one pixel lattice. No product layout or clip to make expected pixels.
        for (var y = 0; y < whole.Height; y++)
        for (var x = 0; x < whole.Width; x++)
            whole.SetPixel(x, y, Pattern(x - 2, y - 2));
        var images = new List<SKImage>();
        var items = new List<SkiaTileSubregionItem>();
        try
        {
            for (var y = 0; y < 2; y++)
            for (var x = 0; x < 2; x++)
            {
                var layout = new TileSubregionLayout(15, 14, 1, x, y);
                using var region = new SKBitmap(side + 4, side + 4, SKColorType.Rgba8888, SKAlphaType.Premul);
                for (var iy = 0; iy < region.Height; iy++)
                for (var ix = 0; ix < region.Width; ix++)
                    region.SetPixel(ix, iy, Pattern(x * side + ix - 2, y * side + iy - 2));
                var image = SKImage.FromBitmap(region);
                images.Add(image);
                items.Add(new(image, placement, layout));
            }
            using var unsplit = SKImage.FromBitmap(whole);
            using var paint = new SKPaint { IsAntialias = true };
            var linear = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
            foreach (var background in new[] { SKColors.Transparent, new SKColor(31, 80, 151) })
            {
                var info = new SKImageInfo(width, width, SKColorType.Rgba8888, SKAlphaType.Premul);
                using var actual = SKSurface.Create(info)!;
                using var reference = SKSurface.Create(info)!;
                actual.Canvas.Clear(background);
                reference.Canvas.Clear(background);
                SkiaTileSubregionPresentation.Draw(actual.Canvas, view, items);
                reference.Canvas.DrawImage(unsplit, (float)(origin - 2), (float)(origin - 2), linear, paint);
                using var ap = actual.PeekPixels();
                using var rp = reference.PeekPixels();
                var max = 0;
                for (var y = 0; y < width; y++)
                for (var x = 0; x < width; x++)
                {
                    if (Math.Abs(x - 40) > 2 && Math.Abs(y - 40) > 2) continue;
                    var a = ap.GetPixelSpan().Slice(y * ap.RowBytes + x * 4, 4);
                    var r = rp.GetPixelSpan().Slice(y * rp.RowBytes + x * 4, 4);
                    for (var c = 0; c < 4; c++) max = Math.Max(max, Math.Abs(a[c] - r[c]));
                    if (r[3] is 0 or 255) Assert.Equal(r[3], a[3]);
                }
                output.WriteLine($"phase={phase:R}, background={background}, maximum premul RGBA delta={max}");
                Assert.InRange(max, 0, 1);
            }
        }
        finally { foreach (var image in images) image.Dispose(); }
    }

    private static SKColor Pattern(int x, int y)
    {
        if (y < 506) return new SKColor(60, 90, 120);
        if (x is >= 507 and < 511 && y is >= 510 and < 525) return SKColors.Transparent;
        if (Math.Abs(x - y) <= 1) return new SKColor(240, 20, 30, 224);
        return ((x ^ y) & 1) == 0 ? new SKColor(238, 40, 0, 128) : new SKColor(0, 80, 240, 224);
    }
}
