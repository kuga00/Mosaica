using System.Collections.ObjectModel;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>Immutable paint values stored by a prepared drawable.</summary>
public readonly record struct SkiaPaintDescriptor(StyleColor Color, double Opacity, double Width = 0)
{
    internal SkiaPaintDescriptor(
        StyleColor color,
        double opacity,
        double width,
        LineCap cap,
        LineJoin join,
        IReadOnlyList<double>? dashArray)
        : this(color, opacity, width)
    {
        Cap = cap;
        Join = join;
        DashArray = dashArray ?? Array.Empty<double>();
    }

    internal LineCap Cap { get; } = LineCap.Butt;
    internal LineJoin Join { get; } = LineJoin.Miter;
    internal IReadOnlyList<double> DashArray { get; } = Array.Empty<double>();
}

/// <summary>A prepared feature. Native paths are never modified during drawing.</summary>
public sealed class SkiaPreparedFeature
{
    internal SkiaPreparedFeature(
        MvtGeometryKind kind,
        IReadOnlyList<SKPath> paths,
        SkiaPaintDescriptor? paint,
        SkiaPaintDescriptor? outline)
    {
        Kind = kind;
        Paths = paths;
        Paint = paint;
        Outline = outline;
    }

    public MvtGeometryKind Kind { get; }
    public IReadOnlyList<SKPath> Paths { get; }
    public SkiaPaintDescriptor? Paint { get; }
    public SkiaPaintDescriptor? Outline { get; }
}

/// <summary>One decoded layer/extent drawing batch.</summary>
public sealed class SkiaExtentBatch
{
    internal SkiaExtentBatch(uint extent, IReadOnlyList<SkiaPreparedFeature> features)
    {
        Extent = extent;
        Features = features;
    }

    public uint Extent { get; }
    public IReadOnlyList<SkiaPreparedFeature> Features { get; }
}

/// <summary>A style layer and its decoded-layer batches in source order.</summary>
public sealed class SkiaPreparedDrawable : IPreparedDrawable
{
    internal SkiaPreparedDrawable(CompiledLayer layer, IReadOnlyList<SkiaExtentBatch> batches)
    {
        Layer = layer;
        Batches = batches;
    }

    public CompiledLayer Layer { get; }
    public IReadOnlyList<SkiaExtentBatch> Batches { get; }
    public IReadOnlyList<SkiaExtentBatch> ExtentBatches => Batches;
}

/// <summary>
/// Prepared Skia paths. Preparation may run on a background thread; drawing is
/// safe from multiple surfaces because no mutable paint is retained here.
/// </summary>
public sealed class SkiaPreparedTile : IPreparedTile
{
    private int _disposed;

    internal SkiaPreparedTile(PreparedTileKey key, IReadOnlyList<SkiaPreparedDrawable> drawables)
    {
        Key = key;
        TypedDrawables = drawables;
        Drawables = new ReadOnlyCollection<IPreparedDrawable>(drawables.Cast<IPreparedDrawable>().ToList());
    }

    public PreparedTileKey Key { get; }
    public IReadOnlyList<SkiaPreparedDrawable> TypedDrawables { get; }
    public IReadOnlyList<IPreparedDrawable> Drawables { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal void ThrowIfDisposed()
    {
        if (IsDisposed)
        {
            throw new ObjectDisposedException(nameof(SkiaPreparedTile));
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var drawable in TypedDrawables)
        {
            foreach (var batch in drawable.Batches)
            {
                foreach (var feature in batch.Features)
                {
                    foreach (var path in feature.Paths)
                    {
                        path.Dispose();
                    }
                }
            }
        }
    }
}

internal static class SkiaPathBuilder
{
    // Test-only observation point for proving ownership rollback. Production
    // callers leave this null; the renderer does not depend on it.
    private static readonly AsyncLocal<Action<SKPath>?> PathObserver = new();
    private static readonly AsyncLocal<Action<SKPath>?> TransientPathObserver = new();

    internal static Action<SKPath>? PathCreatedForTesting
    {
        get => PathObserver.Value;
        set => PathObserver.Value = value;
    }

    internal static Action<SKPath>? TransientPathCreatedForTesting
    {
        get => TransientPathObserver.Value;
        set => TransientPathObserver.Value = value;
    }

    internal static SkiaPreparedFeature CreateFeature(DecodedFeature feature, CompiledLayer layer)
    {
        if (feature.Geometry is MvtPolygonGeometry polygon && layer.Type == StyleLayerType.Fill)
            {
                var paths = new List<SKPath>(polygon.Polygons.Count);
                try
                {
                    foreach (var item in polygon.Polygons)
                    {
                        paths.Add(CreatePolygonPath(item));
                    }

                    var paint = layer.TryGetConstantFillColor(out var fillColor)
                        && layer.TryGetConstantFillOpacity(out var fillOpacity)
                        ? new SkiaPaintDescriptor(fillColor, fillOpacity)
                        : (SkiaPaintDescriptor?)null;
                    var outline = layer.TryGetConstantFillOutlineColor(out var outlineColor)
                        && layer.TryGetConstantFillOpacity(out var outlineOpacity)
                        ? new SkiaPaintDescriptor(outlineColor, outlineOpacity, 1.0)
                        : (SkiaPaintDescriptor?)null;

                    return new SkiaPreparedFeature(
                        MvtGeometryKind.Polygon,
                        paths.AsReadOnly(),
                        paint,
                        outline);
                }
                catch
                {
                    foreach (var path in paths)
                    {
                        path.Dispose();
                    }

                    throw;
                }
            }

        if (feature.Geometry is MvtLineGeometry line && layer.Type == StyleLayerType.Line)
        {
            var paint = layer.TryGetConstantLineColor(out var lineColor)
                && layer.TryGetConstantLineOpacity(out var lineOpacity)
                && layer.TryGetConstantLineWidth(out var lineWidth)
                && layer.TryGetConstantLineCap(out var lineCap)
                && layer.TryGetConstantLineJoin(out var lineJoin)
                && layer.TryGetConstantLineDashArray(out var dashArray)
                ? new SkiaPaintDescriptor(lineColor, lineOpacity, lineWidth, lineCap, lineJoin, dashArray)
                : (SkiaPaintDescriptor?)null;

            return new SkiaPreparedFeature(
                MvtGeometryKind.LineString,
                [CreateLinePath(line)],
                paint,
                null);
        }

        throw new InvalidOperationException("The feature geometry does not match its style layer.");
    }

    private static SKPath CreatePolygonPath(MvtPolygon polygon)
    {
        var path = new SKPath { FillType = SKPathFillType.EvenOdd };
        try
        {
            PathCreatedForTesting?.Invoke(path);
            AddClosedContour(path, polygon.Exterior);
            foreach (var hole in polygon.Holes)
            {
                AddClosedContour(path, hole);
            }

            return path;
        }
        catch
        {
            path.Dispose();
            throw;
        }
    }

    private static SKPath CreateLinePath(MvtLineGeometry line)
    {
        var path = new SKPath();
        try
        {
            PathCreatedForTesting?.Invoke(path);
            foreach (var part in line.Lines)
            {
                if (part.Count == 0)
                {
                    continue;
                }

                path.MoveTo(ToFloat(part[0].X), ToFloat(part[0].Y));
                for (var index = 1; index < part.Count; index++)
                {
                    path.LineTo(ToFloat(part[index].X), ToFloat(part[index].Y));
                }
            }

            return path;
        }
        catch
        {
            path.Dispose();
            throw;
        }
    }

    private static void AddClosedContour(SKPath path, IReadOnlyList<TileLocalPoint> points)
    {
        if (points.Count == 0)
        {
            return;
        }

        path.MoveTo(ToFloat(points[0].X), ToFloat(points[0].Y));
        for (var index = 1; index < points.Count; index++)
        {
            path.LineTo(ToFloat(points[index].X), ToFloat(points[index].Y));
        }

        path.Close();
    }

    private static float ToFloat(double value)
    {
        var converted = (float)value;
        if (!float.IsFinite(converted))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Geometry coordinate is not representable as a float.");
        }

        return converted;
    }
}
