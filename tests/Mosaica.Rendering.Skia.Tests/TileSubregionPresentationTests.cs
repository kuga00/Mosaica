using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class TileSubregionPresentationTests
{
    private static readonly TilePlacement Placement = new(new TileId(14, 9000, 7000), 0);
    private const int Size = 2000;

    [Theory]
    [InlineData(15.25, 1, false)]
    [InlineData(15.25, 1.5, false)]
    [InlineData(17, 1, false)]
    [InlineData(17, 1.5, false)]
    [InlineData(15.25, 1, true)]
    [InlineData(15.25, 1.5, true)]
    [InlineData(17, 1, true)]
    [InlineData(17, 1.5, true)]
    public void GeneratedNeighborsReuseImagesAcrossPanAndReversalWithoutSeam(double zoom, double dpi, bool vertical)
    {
        var col = zoom == 17 ? 2 : 0;
        var row = zoom == 17 ? 5 : 0;
        var a = new TileSubregionLayout(zoom, 14, dpi, col, row);
        var b = new TileSubregionLayout(zoom, 14, dpi, col + (vertical ? 0 : 1), row + (vertical ? 1 : 0));
        using var prepared = Prepare(a);
        using var first = SkiaTileLayerRaster.CreateSubregionGroup(new SkiaTileRenderer(), prepared, Placement, [0], a, SKColorType.Rgba8888);
        using var second = SkiaTileLayerRaster.CreateSubregionGroup(new SkiaTileRenderer(), prepared, Placement, [0], b, SKColorType.Rgba8888);
        var handles = (first.Handle, second.Handle);
        using var surface = SKSurface.Create(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul))!;
        byte[]? initial = null;
        foreach (var phase in new[] { 0.0, .25, -.25, 32.25, -17.25, 0.0 })
        {
            var qx = 50 - a.Left + phase;
            var qy = 60 - a.Top - phase;
            var viewport = View(a, qx, qy);
            surface.Canvas.Clear(SKColors.Transparent);
            // Adding B must not erase already presented A.
            SkiaTileSubregionPresentation.Draw(surface.Canvas, viewport, [new(first, Placement, a)]);
            using var beforeImage = surface.Snapshot();
            using var before = SKBitmap.FromImage(beforeImage);
            SkiaTileSubregionPresentation.Draw(surface.Canvas, viewport, [new(second, Placement, b)]);
            using var image = surface.Snapshot();
            using var bitmap = SKBitmap.FromImage(image);
            var p = 512 * Math.Pow(2, zoom - Math.Floor(zoom)) * dpi;
            var x = (int)Math.Floor(qx + (col + .2) * p);
            var y = (int)Math.Floor(qy + (row + .6) * p);
            Assert.Equal(new SKColor(255, 0, 0, 128), bitmap.GetPixel(x, y));
            Assert.Equal(before.GetPixel(x, y), bitmap.GetPixel(x, y));
            // Independent parent-local hole, not derived from presentation layout fields.
            var hx = (int)Math.Floor(qx + (col + .35) * p);
            var hy = (int)Math.Floor(qy + (row + .3) * p);
            Assert.Equal(0, bitmap.GetPixel(hx, hy).Alpha);
            var seam = (int)Math.Ceiling((vertical ? qy + b.Top : qx + b.Left) - .5);
            for (var d = -3; d <= 3; d++)
                Assert.Equal(new SKColor(255, 0, 0, 128), bitmap.GetPixel(vertical ? x : seam + d, vertical ? seam + d : y));
            Assert.Equal(handles, (first.Handle, second.Handle));
            if (initial is null) initial = bitmap.Bytes;
            else if (phase == 0) Assert.Equal(initial, bitmap.Bytes);
        }
    }

    [Theory]
    [InlineData(false, .25)]
    [InlineData(false, -.25)]
    [InlineData(true, .25)]
    [InlineData(true, -.25)]
    public void FractionalBoundarySamplesRealGutterLikeAnUnsplitParent(bool vertical, double phase)
    {
        var a = new TileSubregionLayout(15, 14, 1, 0, 0);
        var b = new TileSubregionLayout(15, 14, 1, vertical ? 0 : 1, vertical ? 1 : 0);
        // An independent parent-pixel pattern, including pixels on both sides of the seam.
        using var parent = new SKBitmap(1028, 1028, SKColorType.Rgba8888, SKAlphaType.Premul);
        for (var y = 0; y < parent.Height; y++)
        for (var x = 0; x < parent.Width; x++)
        {
            var coordinate = (vertical ? y : x) - 2;
            parent.SetPixel(x, y, (coordinate & 1) == 0
                ? new SKColor(240, 40, 0, 128) : new SKColor(0, 80, 240, 224));
        }
        SKImage Region(TileSubregionLayout layout)
        {
            using var pixels = new SKBitmap(layout.PixelWidth, layout.PixelHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
            for (var y = 0; y < pixels.Height; y++)
            for (var x = 0; x < pixels.Width; x++)
                pixels.SetPixel(x, y, parent.GetPixel((int)layout.Left + x, (int)layout.Top + y));
            return SKImage.FromBitmap(pixels);
        }
        using var first = Region(a);
        using var second = Region(b);
        using var whole = SKImage.FromBitmap(parent);
        using var actual = SKSurface.Create(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul))!;
        using var reference = SKSurface.Create(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul))!;
        using var nearest = SKSurface.Create(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul))!;
        using var cropped = SKSurface.Create(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul))!;
        var q = 20 + phase;
        foreach (var target in new[] { actual, reference, nearest, cropped }) target.Canvas.Clear(SKColors.Transparent);
        SkiaTileSubregionPresentation.Draw(actual.Canvas, View(a, q, q),
            [new(first, Placement, a), new(second, Placement, b)]);
        var linear = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
        using var samplingPaint = new SKPaint { IsAntialias = true };
        // Unsplit parent oracle has no subregion clipping, offsets or cropped sampling boundary.
        reference.Canvas.DrawImage(whole, (float)(q - 2), (float)(q - 2), linear, samplingPaint);
        nearest.Canvas.DrawImage(whole, (float)(q - 2), (float)(q - 2),
            new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None), samplingPaint);
        foreach (var (image, layout) in new[] { (first, a), (second, b) })
        {
            // Deliberately wrong alternative: discard the genuine gutter before sampling.
            cropped.Canvas.DrawImage(image, layout.SourceCore,
                new SKRect((float)(q + layout.Left), (float)(q + layout.Top),
                    (float)(q + layout.Right), (float)(q + layout.Bottom)), linear, samplingPaint);
        }
        using var actualImage = actual.Snapshot();
        using var referenceImage = reference.Snapshot();
        using var nearestImage = nearest.Snapshot();
        using var croppedImage = cropped.Snapshot();
        using var actualPixels = SKBitmap.FromImage(actualImage);
        using var expected = SKBitmap.FromImage(referenceImage);
        using var wrongNearest = SKBitmap.FromImage(nearestImage);
        using var wrongCrop = SKBitmap.FromImage(croppedImage);
        var seam = (int)Math.Ceiling(q + 512 - .5);
        var nearestDifferences = 0;
        var cropDifferences = 0;
        for (var d = -2; d <= 2; d++)
        {
            var x = vertical ? 120 : seam + d;
            var y = vertical ? seam + d : 120;
            Assert.Equal(expected.GetPixel(x, y), actualPixels.GetPixel(x, y));
            if (expected.GetPixel(x, y) != wrongNearest.GetPixel(x, y)) nearestDifferences++;
            if (expected.GetPixel(x, y) != wrongCrop.GetPixel(x, y)) cropDifferences++;
        }
        Assert.True(nearestDifferences > 0, "Fixture must reject Nearest sampling.");
        Assert.True(cropDifferences > 0, "Fixture must reject core-only cropped sampling.");
    }

    [Theory]
    [InlineData("dimensions")]
    [InlineData("zoom")]
    [InlineData("dpi")]
    [InlineData("parent")]
    [InlineData("disposed")]
    [InlineData("null-image")]
    [InlineData("null-layout")]
    [InlineData("alpha")]
    public void InvalidLaterItemDoesNotModifyTarget(string fault)
    {
        var a = new TileSubregionLayout(17, 14, 1, 2, 5);
        using var surface = SKSurface.Create(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul))!;
        using var bitmap = new SKBitmap(a.PixelWidth, a.PixelHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        bitmap.Erase(SKColors.Red);
        using var good = SKImage.FromBitmap(bitmap);
        using var badBitmap = new SKBitmap(fault == "dimensions" ? 1 : a.PixelWidth, a.PixelHeight,
            SKColorType.Rgba8888, fault == "alpha" ? SKAlphaType.Opaque : SKAlphaType.Premul);
        using var bad = SKImage.FromBitmap(badBitmap);
        if (fault == "disposed") bad.Dispose();
        var layout = fault switch
        {
            "zoom" => new TileSubregionLayout(17.25, 14, 1, 2, 5),
            "dpi" => new TileSubregionLayout(17, 14, 1.5, 2, 5),
            "parent" => new TileSubregionLayout(17, 13, 1, 2, 5),
            "null-layout" => null!,
            _ => a
        };
        surface.Canvas.Clear(SKColors.Green);
        var error = Record.Exception(() => SkiaTileSubregionPresentation.Draw(surface.Canvas, View(a, -a.Left, -a.Top),
            [new(good, Placement, a), new(fault == "null-image" ? null! : bad, Placement, layout)]));
        if (fault == "disposed") Assert.IsType<ObjectDisposedException>(error);
        else Assert.IsAssignableFrom<ArgumentException>(error);
        using var result = surface.Snapshot();
        using var pixels = SKBitmap.FromImage(result);
        Assert.All(pixels.Pixels, pixel => Assert.Equal(SKColors.Green, pixel));
    }

    [Fact]
    public void BorrowedImagesComposeInSuppliedDocumentOrderAndTransformedCanvasIsRejected()
    {
        var a = new TileSubregionLayout(17, 14, 1, 2, 5);
        using var redBitmap = new SKBitmap(a.PixelWidth, a.PixelHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var blueBitmap = new SKBitmap(a.PixelWidth, a.PixelHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        redBitmap.Erase(new SKColor(255, 0, 0, 128));
        blueBitmap.Erase(new SKColor(0, 0, 255, 128));
        using var red = SKImage.FromBitmap(redBitmap);
        using var blue = SKImage.FromBitmap(blueBitmap);
        using var target = SKSurface.Create(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Premul))!;
        target.Canvas.Clear(SKColors.Transparent);
        var view = View(a, -a.Left, -a.Top);
        SkiaTileSubregionPresentation.Draw(target.Canvas, view, [new(red, Placement, a), new(blue, Placement, a)]);
        using var image = target.Snapshot();
        using var pixels = SKBitmap.FromImage(image);
        Assert.Equal(new SKColor(85, 0, 170, 192), pixels.GetPixel(100, 100));
        target.Canvas.Translate(1, 0);
        var matrix = target.Canvas.TotalMatrix;
        Assert.Throws<ArgumentException>(() => SkiaTileSubregionPresentation.Draw(target.Canvas, view, [new(red, Placement, a)]));
        Assert.Equal(matrix, target.Canvas.TotalMatrix);
    }

    [Fact]
    public void FaultRestoresBorrowedCanvasClipMatrixAndSaveCountWithoutDisposingImage()
    {
        var a = new TileSubregionLayout(17, 14, 1, 2, 5);
        using var bitmap = new SKBitmap(a.PixelWidth, a.PixelHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        bitmap.Erase(SKColors.Red);
        using var image = SKImage.FromBitmap(bitmap);
        using var target = SKSurface.Create(new SKImageInfo(Size, Size))!;
        var canvas = target.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.ClipRect(new SKRect(20, 30, 1800, 1700));
        var clip = canvas.DeviceClipBounds;
        var matrix = canvas.TotalMatrix;
        var count = canvas.SaveCount;
        var error = new InvalidOperationException("after-clip");
        Assert.Same(error, Record.Exception(() => SkiaTileSubregionPresentation.Draw(canvas, View(a, -a.Left, -a.Top),
            [new(image, Placement, a)], () => { canvas.Translate(10, 20); throw error; })));
        Assert.Equal(clip, canvas.DeviceClipBounds);
        Assert.Equal(matrix, canvas.TotalMatrix);
        Assert.Equal(count, canvas.SaveCount);
        Assert.NotEqual(IntPtr.Zero, image.Handle);
        SkiaTileSubregionPresentation.Draw(canvas, View(a, -a.Left, -a.Top), [new(image, Placement, a)]);
        using var snapshot = target.Snapshot();
        using var result = SKBitmap.FromImage(snapshot);
        Assert.Equal(0, result.GetPixel(19, 30).Alpha);
        Assert.Equal(SKColors.Red, result.GetPixel(25, 35));
    }

    private static ViewportSnapshot View(TileSubregionLayout layout, double qx, double qy)
    {
        var scale = Math.Pow(2, layout.Zoom - 14) * layout.DeviceScale;
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint((Size / 2.0 - qx) / scale,
            (Size / 2.0 - qy) / scale), new TileGeometryContext(Placement, 512));
        return new ViewportSnapshot(new CameraState(center, layout.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(Size / layout.DeviceScale, Size / layout.DeviceScale), layout.DeviceScale));
    }

    private static SkiaPreparedTile Prepare(TileSubregionLayout a)
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"red","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"rgba(255,0,0,0.5)"}}]}
            """);
        var side = 512.0 / a.Divisions;
        var path = new SKPath { FillType = SKPathFillType.EvenOdd };
        path.AddRect(new SKRect(0, 0, 512, 512));
        path.AddRect(new SKRect((float)((a.Column + .25) * side), (float)((a.Row + .2) * side),
            (float)((a.Column + .45) * side), (float)((a.Row + .4) * side)));
        return new SkiaPreparedTile(new PreparedTileKey("s", Placement.Tile, default, style.Revision, RenderBackendKind.Skia),
            [new SkiaPreparedDrawable(style.Layers[0], [new SkiaExtentBatch(512,
                [new SkiaPreparedFeature(MvtGeometryKind.Polygon, [path], null, null)])])]);
    }
}
