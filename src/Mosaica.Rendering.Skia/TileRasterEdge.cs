using SkiaSharp;

namespace Mosaica.Rendering.Skia;

internal static class TileRasterEdge
{
    // After frame disposal, before first snapshot. All borrowed pointers are gone before drawing.
    internal static void Extend(SKSurface surface, TileRasterLayout layout, TileRasterEdgeHooks? hooks = null)
    {
        if (layout.ScratchPixelBytes == 0) return;
        if (layout.ScratchPixelBytes > 32_000) throw new ArgumentOutOfRangeException(nameof(layout));
        var n = layout.PixelSide; var last = layout.LastCoreCenter;
        var canvas = surface.Canvas;
        if (canvas.TotalMatrix != SKMatrix.Identity || !canvas.IsClipRect
            || canvas.DeviceClipBounds != new SKRectI(0, 0, n, n))
            throw new InvalidOperationException("Tile edge copy requires restored physical canvas state.");
        using var column = Copy(new SKRectI(last, 0, last + 1, last + 1), 0);
        using var row = Copy(new SKRectI(0, last, last + 1, last + 1), 1);
        using var corner = Copy(new SKRectI(last, last, last + 1, last + 1), 2);
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src, Color = SKColors.White, IsAntialias = false, IsDither = false };
        Draw(column, n - 1, 0, 0); Draw(row, 0, n - 1, 1); Draw(corner, n - 1, n - 1, 2);

        SKImage Copy(SKRectI rect, int index)
        {
            hooks?.BeforeCopy?.Invoke(index);
            using var pixels = surface.PeekPixels() ?? throw new InvalidOperationException("CPU pixels unavailable.");
            if (pixels.Width != n || pixels.Height != n || pixels.Info.BytesPerPixel != 4
                || pixels.AlphaType != SKAlphaType.Premul
                || pixels.ColorType is not (SKColorType.Rgba8888 or SKColorType.Bgra8888))
                throw new InvalidOperationException("Unexpected tile raster format.");
            using var subset = pixels.ExtractSubset(rect) ?? throw new InvalidOperationException("Cannot borrow tile edge.");
            var image = SKImage.FromPixelCopy(subset) ?? throw new InvalidOperationException("Cannot copy tile edge.");
            try { hooks?.AfterCopy?.Invoke(image); return image; }
            catch { image.Dispose(); throw; }
        }
        void Draw(SKImage image, int x, int y, int index)
        {
            hooks?.BeforeDraw?.Invoke(index);
            canvas.DrawImage(image, x, y, new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None), paint);
        }
    }
}

internal sealed class TileRasterEdgeHooks
{
    internal Action<int>? BeforeCopy { get; init; }
    internal Action<SKImage>? AfterCopy { get; init; }
    internal Action<int>? BeforeDraw { get; init; }
}
