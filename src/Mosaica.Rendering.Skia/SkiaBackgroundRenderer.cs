using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

internal static class SkiaBackgroundRenderer
{
    // Called once on the geometry frame, never on tile caches or label targets.
    internal static void Draw(SkiaRenderFrame frame, IReadOnlyList<BackgroundPaint> backgrounds)
    {
        frame.VerifyCallerThreadAndNotDisposed();
        if (frame.IsNoOp || backgrounds.Count == 0) return;
        var size = frame.Viewport.Metrics.LogicalSize;
        using var paint = new SKPaint { BlendMode = SKBlendMode.SrcOver, IsAntialias = false };
        foreach (var background in backgrounds)
        {
            var color = background.Color;
            paint.Color = new SKColor(color.R, color.G, color.B,
                (byte)Math.Clamp(Math.Round(color.A * background.Opacity), 0, 255));
            frame.Surface.Canvas.DrawRect(0, 0, (float)size.Width, (float)size.Height, paint);
        }
    }
}
