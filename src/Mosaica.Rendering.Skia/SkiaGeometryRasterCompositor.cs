using Mosaica.Core;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>Strict CPU-raster admission and 1:1 image composition for geometry reuse.</summary>
internal static class SkiaGeometryRasterCompositor
{
    internal static bool IsSupportedTarget(
        SkiaRenderSurface surface,
        SKMatrix startMatrix,
        double deviceScale,
        SizeD logicalSize,
        int pixelWidth,
        int pixelHeight)
    {
        ArgumentNullException.ThrowIfNull(surface);
        if (!double.IsFinite(deviceScale) || deviceScale <= 0
            || pixelWidth <= 0 || pixelHeight <= 0
            || !double.IsFinite(logicalSize.Width) || !double.IsFinite(logicalSize.Height)
            || logicalSize.Width <= 0 || logicalSize.Height <= 0)
            return false;

        var physicalWidth = logicalSize.Width * deviceScale;
        var physicalHeight = logicalSize.Height * deviceScale;
        if (!IsExactPositivePixelSize(physicalWidth, pixelWidth)
            || !IsExactPositivePixelSize(physicalHeight, pixelHeight))
            return false;

        var expectedScale = (float)deviceScale;
        if (!float.IsFinite(expectedScale) || expectedScale <= 0)
            return false;

        if (surface.CanvasHasDeviceScale)
        {
            if (!IsAxisAlignedUniform(startMatrix)
                || startMatrix.ScaleX != expectedScale
                || startMatrix.ScaleY != expectedScale)
                return false;
        }
        else if (!IsIdentity(startMatrix))
        {
            return false;
        }

        var matrix = surface.Adapter.TotalMatrix;
        if (!IsAxisAlignedUniform(matrix)
            || matrix.ScaleX != expectedScale
            || matrix.ScaleY != expectedScale
            || !IsIntegerDevicePixel(matrix.TransX)
            || !IsIntegerDevicePixel(matrix.TransY))
            return false;

        var logicalWidth = (float)logicalSize.Width;
        var logicalHeight = (float)logicalSize.Height;
        if (!float.IsFinite(logicalWidth) || !float.IsFinite(logicalHeight)
            || (double)logicalWidth * matrix.ScaleX != pixelWidth
            || (double)logicalHeight * matrix.ScaleY != pixelHeight)
            return false;

        try
        {
            var targetSurface = surface.Canvas.Surface;
            if (targetSurface is null)
                return false;

            using var pixmap = targetSurface.PeekPixels();
            if (pixmap is null)
                return false;

            var info = pixmap.Info;
            if (info.ColorType != SKColorType.Rgba8888
                || info.AlphaType != SKAlphaType.Premul
                || info.BytesPerPixel != 4)
                return false;

            var colorSpace = info.ColorSpace;
            return colorSpace is null || colorSpace.IsSrgb;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static void Compose(
        SkiaRenderSurface surface,
        SKImage image,
        SizeD logicalSize,
        int pixelWidth,
        int pixelHeight)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(image);

        using var paint = new SKPaint
        {
            BlendMode = SKBlendMode.SrcOver,
            Color = SKColors.White,
            IsAntialias = false,
        };
        surface.Adapter.DrawImage(
            image,
            new SKRect(0, 0, pixelWidth, pixelHeight),
            new SKRect(0, 0, (float)logicalSize.Width, (float)logicalSize.Height),
            new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None),
            paint);
    }

    private static bool IsExactPositivePixelSize(double value, int expected) =>
        double.IsFinite(value) && value > 0 && value <= int.MaxValue
        && value == Math.Truncate(value) && value == expected;

    private static bool IsIntegerDevicePixel(float value) =>
        float.IsFinite(value) && value == MathF.Truncate(value);

    private static bool IsAxisAlignedUniform(SKMatrix matrix) =>
        float.IsFinite(matrix.ScaleX) && float.IsFinite(matrix.ScaleY)
        && float.IsFinite(matrix.SkewX) && float.IsFinite(matrix.SkewY)
        && float.IsFinite(matrix.TransX) && float.IsFinite(matrix.TransY)
        && float.IsFinite(matrix.Persp0) && float.IsFinite(matrix.Persp1)
        && float.IsFinite(matrix.Persp2)
        && matrix.ScaleX > 0 && matrix.ScaleX == matrix.ScaleY
        && matrix.SkewX == 0 && matrix.SkewY == 0
        && matrix.Persp0 == 0 && matrix.Persp1 == 0 && matrix.Persp2 == 1;

    private static bool IsIdentity(SKMatrix matrix) =>
        matrix.ScaleX == 1 && matrix.SkewX == 0 && matrix.TransX == 0
        && matrix.SkewY == 0 && matrix.ScaleY == 1 && matrix.TransY == 0
        && matrix.Persp0 == 0 && matrix.Persp1 == 0 && matrix.Persp2 == 1;
}
