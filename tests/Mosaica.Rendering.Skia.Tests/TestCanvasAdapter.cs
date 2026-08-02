using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

internal sealed class TestCanvasAdapter : ICanvasAdapter
{
    private int _saveCount = 1;

    public bool ThrowOnSave { get; set; }
    public bool ThrowOnClip { get; set; }
    public bool ThrowOnDraw { get; set; }
    public Action? BeforeDraw { get; set; }
    public Func<int, Exception?>? RestoreFailure { get; set; }
    public List<string> Operations { get; } = [];
    public List<SKPaint> DrawnPaints { get; } = [];
    public List<float> DrawnStrokeWidths { get; } = [];
    public List<SKPaintStyle> DrawnStyles { get; } = [];
    public List<SKColor> DrawnColors { get; } = [];
    public List<SKMatrix> ConcatenatedMatrices { get; } = [];
    public List<SKRect> ClipRects { get; } = [];
    public List<SKRect> DrawnPathBounds { get; } = [];
    public int SaveCount => _saveCount;
    public SKMatrix TotalMatrix { get; set; } = SKMatrix.Identity;
    public bool IsClipRect { get; set; } = true;
    public SKRectI DeviceClipBounds { get; set; } = new(0, 0, 100, 100);

    public int Save()
    {
        Operations.Add("save");
        if (ThrowOnSave)
        {
            throw new InvalidOperationException("injected save failure");
        }

        return _saveCount++;
    }

    public void RestoreToCount(int count)
    {
        Operations.Add($"restore:{count}");
        var failure = RestoreFailure?.Invoke(count);
        if (failure is not null)
        {
            throw failure;
        }

        _saveCount = count;
    }

    public void Translate(float x, float y) => Operations.Add($"translate:{x}:{y}");

    public void Scale(float scale) => Operations.Add($"scale:{scale}");

    public void RotateDegrees(float degrees) => Operations.Add($"rotate:{degrees}");

    public void ClipRect(float left, float top, float right, float bottom)
    {
        Operations.Add($"clip:{left}:{top}:{right}:{bottom}");
        ClipRects.Add(new SKRect(left, top, right, bottom));
        if (ThrowOnClip)
        {
            throw new InvalidOperationException("injected clip failure");
        }
    }

    public void DrawPath(SKPath path, SKPaint paint)
    {
        BeforeDraw?.Invoke();
        Operations.Add("draw");
        DrawnPaints.Add(paint);
        DrawnStrokeWidths.Add(paint.StrokeWidth);
        DrawnStyles.Add(paint.Style);
        DrawnColors.Add(paint.Color);
        DrawnPathBounds.Add(path.Bounds);
        if (ThrowOnDraw)
        {
            throw new InvalidOperationException("injected draw failure");
        }
    }

    public void Concat(SKMatrix matrix)
    {
        Operations.Add("concat");
        ConcatenatedMatrices.Add(matrix);
    }

    public void Dispose()
    {
    }
}
