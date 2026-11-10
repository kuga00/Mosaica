using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>Separates gap coverage transactions without changing ordinary stroke paths.</summary>
internal sealed class SkiaGapContours : IDisposable
{
    private readonly List<SKPath> _paths = [];
    internal IReadOnlyList<SKPath> Paths => _paths;

    internal SkiaGapContours(IReadOnlyList<SKPath> source)
    {
        try
        {
            foreach (var path in source)
            {
                using var iterator = path.CreateRawIterator();
                var points = new SKPoint[4];
                SKPath? contour = null;
                SKPathVerb verb;
                while ((verb = iterator.Next(points)) != SKPathVerb.Done)
                {
                    if (verb == SKPathVerb.Move)
                    {
                        contour = new SKPath();
                        _paths.Add(contour);
                        contour.MoveTo(points[0]);
                        continue;
                    }
                    switch (verb)
                    {
                        case SKPathVerb.Line: contour!.LineTo(points[1]); break;
                        case SKPathVerb.Quad: contour!.QuadTo(points[1], points[2]); break;
                        case SKPathVerb.Conic: contour!.ConicTo(points[1], points[2], iterator.ConicWeight()); break;
                        case SKPathVerb.Cubic: contour!.CubicTo(points[1], points[2], points[3]); break;
                        case SKPathVerb.Close: contour!.Close(); break;
                    }
                }
            }
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var path in _paths) path.Dispose();
        _paths.Clear();
    }
}
