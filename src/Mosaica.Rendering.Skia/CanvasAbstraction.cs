using SkiaSharp;

namespace Mosaica.Rendering.Skia;

internal interface ICanvasAdapter
{
    int Save();
    int SaveLayer(SKPaint paint) => throw new NotSupportedException("This canvas adapter does not support compositing layers.");
    void RestoreToCount(int count);
    void Translate(float x, float y);
    void Scale(float scale);
    void RotateDegrees(float degrees);
    void ClipRect(float left, float top, float right, float bottom);
    void DrawPath(SKPath path, SKPaint paint);
    void Clear(SKColor color) => throw new NotSupportedException("This canvas adapter does not support clearing.");
    void DrawImage(
        SKImage image,
        SKRect source,
        SKRect destination,
        SKSamplingOptions sampling,
        SKPaint paint) => throw new NotSupportedException("This canvas adapter does not support image drawing.");
    void Concat(SKMatrix matrix);
    SKMatrix TotalMatrix { get; }
    bool IsClipRect { get; }
    SKRectI DeviceClipBounds { get; }
    int SaveCount { get; }
}

internal sealed class SkiaCanvasAdapter(SKCanvas canvas, Action<SKImage>? beforeDrawImageForTesting = null) : ICanvasAdapter
{
    internal SKCanvas Canvas => canvas;
    public int Save() => canvas.Save();
    public int SaveLayer(SKPaint paint) => canvas.SaveLayer(paint);
    public void RestoreToCount(int count) => canvas.RestoreToCount(count);
    public void Translate(float x, float y) => canvas.Translate(x, y);
    public void Scale(float scale) => canvas.Scale(scale);
    public void RotateDegrees(float degrees) => canvas.RotateDegrees(degrees);
    public void ClipRect(float left, float top, float right, float bottom) => canvas.ClipRect(new SKRect(left, top, right, bottom));
    public void DrawPath(SKPath path, SKPaint paint) => canvas.DrawPath(path, paint);
    public void Clear(SKColor color) => canvas.Clear(color);
    public void DrawImage(
        SKImage image,
        SKRect source,
        SKRect destination,
        SKSamplingOptions sampling,
        SKPaint paint)
    {
        beforeDrawImageForTesting?.Invoke(image);
        canvas.DrawImage(image, source, destination, sampling, paint);
    }
    public void Concat(SKMatrix matrix) => canvas.Concat(matrix);
    public SKMatrix TotalMatrix => canvas.TotalMatrix;
    public bool IsClipRect => canvas.IsClipRect;
    public SKRectI DeviceClipBounds => canvas.DeviceClipBounds;
    public int SaveCount => canvas.SaveCount;
}
