using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace Mosaica.UI.Wpf;

internal sealed class MapBitmap : FrameworkElement
{
    private BitmapSource? _bitmap;

    internal static BitmapSource Freeze(SKPixmap pixels, double dpiX, double dpiY)
    {
        if (pixels.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888)
            || pixels.AlphaType != SKAlphaType.Premul)
            throw new ArgumentException("Expected premultiplied 32-bit color pixels.", nameof(pixels));

        var bytes = pixels.GetPixelSpan().ToArray();
        if (pixels.ColorType == SKColorType.Rgba8888)
        {
            // Match the headless RGBA raster, then reorder its channels for WPF.
            for (int y = 0; y < pixels.Height; y++)
            {
                int row = y * pixels.RowBytes;
                for (int x = 0; x < pixels.Width; x++)
                {
                    int red = row + x * 4;
                    (bytes[red], bytes[red + 2]) = (bytes[red + 2], bytes[red]);
                }
            }
        }
        var bitmap = BitmapSource.Create(pixels.Width, pixels.Height, dpiX, dpiY,
            PixelFormats.Pbgra32, null, bytes, pixels.RowBytes);
        bitmap.Freeze();
        return bitmap;
    }

    internal void Present(BitmapSource bitmap, Matrix transform)
    {
        _bitmap = bitmap;
        InvalidateAndTransform(this, transform);
    }

    internal static void InvalidateAndTransform(FrameworkElement element, Matrix transform)
    {
        // LibreWPF preview.74 can miss content changes until input arrives.
        // A new transform invalidates its retained visual even when the values match.
        element.InvalidateVisual();
        element.RenderTransform = new MatrixTransform(transform);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (_bitmap is { } bitmap)
            drawingContext.DrawImage(bitmap, new Rect(0, 0, bitmap.Width, bitmap.Height));
    }
}
