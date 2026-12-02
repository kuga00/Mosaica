using Mosaica.Core;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

internal static class SkiaBackgroundRenderer
{
    internal static Action<SKCanvas, SizeD>? Prepare(CompiledStyle? style, double zoom)
    {
        var backgrounds = style?.EvaluateBackgrounds(zoom);
        return backgrounds is { Length: > 0 } ? (canvas, size) => Draw(canvas, size, backgrounds) : null;
    }

    internal static void DrawOutside(SKCanvas canvas, SizeD size, SKRect? covered,
        Action<SKCanvas, SizeD>? background)
    {
        if (background is null) return;
        var save = canvas.Save();
        try
        {
            canvas.ClipRect(SKRect.Create((float)size.Width, (float)size.Height));
            if (covered is { } area) canvas.ClipRect(area, SKClipOperation.Difference);
            background(canvas, size);
        }
        finally { canvas.RestoreToCount(save); }
    }

    // Called once on the geometry frame, never on tile caches or label targets.
    internal static void Draw(SkiaRenderFrame frame, IReadOnlyList<BackgroundPaint> backgrounds)
    {
        frame.VerifyCallerThreadAndNotDisposed();
        if (frame.IsNoOp || backgrounds.Count == 0) return;
        Draw(frame.Surface.Canvas, frame.Viewport.Metrics.LogicalSize, backgrounds);
    }

    internal static void Draw(SKCanvas canvas, SizeD size, IReadOnlyList<BackgroundPaint> backgrounds)
    {
        if (backgrounds.Count == 0 || size.Width == 0 || size.Height == 0) return;
        using var paint = new SKPaint { BlendMode = SKBlendMode.SrcOver, IsAntialias = false };
        foreach (var background in backgrounds)
        {
            var color = background.Color;
            paint.Color = new SKColor(color.R, color.G, color.B,
                (byte)Math.Clamp(Math.Round(color.A * background.Opacity), 0, 255));
            canvas.DrawRect(0, 0, (float)size.Width, (float)size.Height, paint);
        }
    }
}
