using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace Mosaica.UI.Wpf;

internal sealed class MapBitmap : FrameworkElement
{
    private BitmapSource? _bitmap;
    private (BitmapSource Bitmap, Rect Bounds)? _fill;
    private Action? _drawn;
    private Action? _fillDrawn;

    internal MapBitmap()
    {
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && (_drawn is not null || _fillDrawn is not null))
                InvalidateVisual();
        };
    }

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

    internal void Present(BitmapSource bitmap, Matrix transform, Action? drawn = null)
    {
        _bitmap = bitmap;
        _drawn = drawn;
        _fill = null;
        _fillDrawn = null;
        InvalidateAndTransform(this, transform);
    }

    internal void FillBlank(BitmapSource bitmap, Rect bounds, Matrix transform, Action drawn)
    {
        _fill = (bitmap, bounds);
        _fillDrawn = drawn;
        InvalidateAndTransform(this, transform);
    }

    internal void ClearFill()
    {
        if (_fill is null) return;
        _fill = null;
        _fillDrawn = null;
        InvalidateAndTransform(this, RenderTransform.Value);
    }

    internal static void InvalidateAndTransform(FrameworkElement element, Matrix transform)
    {
        // LibreWPF preview.74 can miss content changes until input arrives.
        // A new transform invalidates its retained visual even when the values match.
        element.InvalidateVisual();
        element.RenderTransform = new MatrixTransform(transform);
    }

    internal void CancelDrawNotification()
    {
        _drawn = null;
        _fillDrawn = null;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (_bitmap is not { } bitmap) return;

        var covered = new Rect(0, 0, bitmap.Width, bitmap.Height);
        if (_fill is { } fill)
        {
            // Disjoint rectangular clips preserve the old image even where it is translucent.
            var bounds = fill.Bounds;
            var top = Math.Max(bounds.Top, covered.Top);
            var bottom = Math.Min(bounds.Bottom, covered.Bottom);
            DrawPart(bounds.Left, bounds.Top, bounds.Right, Math.Min(bounds.Bottom, covered.Top));
            DrawPart(bounds.Left, Math.Max(bounds.Top, covered.Bottom), bounds.Right, bounds.Bottom);
            DrawPart(bounds.Left, top, Math.Min(bounds.Right, covered.Left), bottom);
            DrawPart(Math.Max(bounds.Left, covered.Right), top, bounds.Right, bottom);

            void DrawPart(double left, double top, double right, double bottom)
            {
                if (left >= right || top >= bottom) return;
                drawingContext.PushClip(new RectangleGeometry(new Rect(left, top, right - left, bottom - top)));
                drawingContext.DrawImage(fill.Bitmap, bounds);
                drawingContext.Pop();
            }
        }
        drawingContext.DrawImage(bitmap, covered);
        if (!IsVisible) return;
        var drawn = _drawn;
        var fillDrawn = _fillDrawn;
        CancelDrawNotification();
        drawn?.Invoke();
        fillDrawn?.Invoke();
    }
}
