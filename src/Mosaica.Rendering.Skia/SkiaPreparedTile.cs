using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>Immutable paint values stored by a prepared drawable.</summary>
internal readonly record struct SkiaPaintDescriptor(StyleColor Color, double Opacity, double Width = 0)
{
    internal SkiaPaintDescriptor(
        StyleColor color,
        double opacity,
        double width,
        LineCap cap,
        LineJoin join,
        IReadOnlyList<double>? dashArray,
        double offset = 0,
        double gapWidth = 0)
        : this(color, opacity, width)
    {
        Cap = cap;
        Join = join;
        DashArray = dashArray ?? Array.Empty<double>();
        Offset = offset;
        GapWidth = Math.Max(0, gapWidth);
    }

    internal LineCap Cap { get; } = LineCap.Butt;
    internal LineJoin Join { get; } = LineJoin.Miter;
    internal IReadOnlyList<double> DashArray { get; } = Array.Empty<double>();
    internal double Offset { get; }
    internal double GapWidth { get; }
}

/// <summary>A prepared feature. Native paths are never modified during drawing.</summary>
internal sealed class SkiaPreparedFeature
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
    internal DecodedFeature? FilterFeature { get; init; }
    internal FeaturePaintValues? FeaturePaint { get; init; }
    internal IReadOnlyList<TileLocalPoint> RoundJoinVertices { get; init; } = Array.Empty<TileLocalPoint>();
    internal IReadOnlyList<int> ContourRoundJoinCounts { get; init; } = [];
    internal double? RoundLimit { get; init; }
    internal SkiaOffsetLineGeometry? OffsetGeometry { get; init; }
}

/// <summary>One decoded layer/extent drawing batch.</summary>
internal sealed class SkiaExtentBatch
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
internal sealed class SkiaPreparedDrawable : IPreparedDrawable
{
    internal SkiaPreparedDrawable(CompiledLayer layer, IReadOnlyList<SkiaExtentBatch> batches)
    {
        Layer = layer;
        Batches = batches;
    }

    public CompiledLayer Layer { get; }
    public IReadOnlyList<SkiaExtentBatch> Batches { get; }
    public IReadOnlyList<SkiaExtentBatch> ExtentBatches => Batches;

    // Prepared tiles may be shared by frames at different display scales.
    // Publish immutable atlas slices, never native paints or shaders.
    private SpriteImageSlice? _oneX, _twoX;

    internal bool HasPatternCandidates(double zoom)
    {
        if (!Layer.Filter.Dependencies.HasFlag(StyleDependencies.Zoom))
            return Batches.Any(static batch => batch.Features.Count != 0);

        var bucketZoom = Math.Floor(zoom);
        return Batches.Any(batch => batch.Features.Any(feature => MatchesBucket(feature, bucketZoom)));
    }

    internal bool MatchesBucket(SkiaPreparedFeature feature, double bucketZoom) =>
        feature.FilterFeature is { } original && Layer.MatchesAtBucketZoom(original, bucketZoom);

    internal void BindPattern(SpriteImageSlice slice)
    {
        if (slice.RequestedRatio == SpritePixelRatio.OneX) Volatile.Write(ref _oneX, slice);
        else Volatile.Write(ref _twoX, slice);
    }

    internal SpriteImageSlice? PatternAt(double deviceScale) =>
        SpriteAssetManager.SelectPixelRatio(deviceScale) == SpritePixelRatio.OneX
            ? Volatile.Read(ref _oneX) : Volatile.Read(ref _twoX);
}

/// <summary>
/// Prepared Skia paths. Preparation may run on a background thread; drawing is
/// safe from multiple surfaces because no mutable paint is retained here.
/// </summary>
internal sealed class SkiaPreparedTileTestHooks
{
    internal Action<SKPath>? PathRelease { get; init; }
    internal Action<PreparedSymbolTileData>? SymbolRelease { get; init; }
    internal Action? BeforeOwnershipCommit { get; init; }
    internal Action? BeforeDisposeAttempt { get; init; }
    internal Func<PreparedTileKey, PreparedTileKey>? KeyOverride { get; init; }
}

internal sealed class SkiaPreparedTile : IPreparedTile
{
    private int _disposed;
    private readonly PreparedSymbolTileData? _preparedSymbols;
    private readonly Action<SKPath> _pathRelease;
    private readonly Action<PreparedSymbolTileData> _symbolRelease;
    private readonly Action? _beforeDisposeAttempt;

    internal SkiaPreparedTile(
        PreparedTileKey key,
        IReadOnlyList<SkiaPreparedDrawable> drawables,
        PreparedSymbolTileData? preparedSymbols = null,
        SkiaPreparedTileTestHooks? testHooks = null)
    {
        ArgumentNullException.ThrowIfNull(drawables);
        if (preparedSymbols is not null)
        {
            if (!string.Equals(preparedSymbols.SourceId, key.SourceId, StringComparison.Ordinal)
                || preparedSymbols.Tile != key.Tile
                || preparedSymbols.ContentRevision != key.ContentRevision
                || preparedSymbols.StyleRevision != key.StyleRevision)
            {
                throw new ArgumentException(
                    "Prepared symbol data identity does not match the prepared tile key.",
                    nameof(preparedSymbols));
            }
        }

        Key = key;
        TypedDrawables = drawables;
        Drawables = new ReadOnlyCollection<IPreparedDrawable>(drawables.Cast<IPreparedDrawable>().ToList());
        _pathRelease = testHooks?.PathRelease ?? (static path => path.Dispose());
        _symbolRelease = testHooks?.SymbolRelease ?? (static symbols => symbols.Dispose());
        _beforeDisposeAttempt = testHooks?.BeforeDisposeAttempt;
        testHooks?.BeforeOwnershipCommit?.Invoke();
        _preparedSymbols = preparedSymbols;
    }

    public PreparedTileKey Key { get; }
    public IReadOnlyList<SkiaPreparedDrawable> TypedDrawables { get; }
    public IReadOnlyList<IPreparedDrawable> Drawables { get; }
    internal PreparedSymbolTileData? PreparedSymbols => _preparedSymbols;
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
        // The seam is invoked before the atomic gate so a parallel test can
        // deliberately align competing callers without changing production
        // ownership semantics.
        _beforeDisposeAttempt?.Invoke();
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ExceptionDispatchInfo? firstFailure = null;
        for (var drawableIndex = TypedDrawables.Count - 1; drawableIndex >= 0; drawableIndex--)
        {
            var drawable = TypedDrawables[drawableIndex];
            for (var batchIndex = drawable.Batches.Count - 1; batchIndex >= 0; batchIndex--)
            {
                var batch = drawable.Batches[batchIndex];
                for (var featureIndex = batch.Features.Count - 1; featureIndex >= 0; featureIndex--)
                {
                    var feature = batch.Features[featureIndex];
                    try { feature.OffsetGeometry?.Dispose(); }
                    catch (Exception exception) when (!IsProcessFatal(exception))
                    {
                        firstFailure ??= ExceptionDispatchInfo.Capture(exception);
                    }
                    for (var pathIndex = feature.Paths.Count - 1; pathIndex >= 0; pathIndex--)
                    {
                        var path = feature.Paths[pathIndex];
                        try
                        {
                            _pathRelease(path);
                        }
                        catch (Exception exception) when (!IsProcessFatal(exception))
                        {
                            firstFailure ??= ExceptionDispatchInfo.Capture(exception);
                        }
                    }
                }
            }
        }

        if (_preparedSymbols is not null)
        {
            try
            {
                _symbolRelease(_preparedSymbols);
            }
            catch (Exception exception) when (!IsProcessFatal(exception))
            {
                firstFailure ??= ExceptionDispatchInfo.Capture(exception);
            }
        }

        firstFailure?.Throw();
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or BadImageFormatException
            or AppDomainUnloadedException;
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
        if (feature.Geometry is MvtPolygonGeometry polygon
            && layer.Type is StyleLayerType.Fill or StyleLayerType.FillExtrusion)
        {
            var paths = new List<SKPath>(polygon.Polygons.Count);
            try
            {
                foreach (var item in polygon.Polygons)
                {
                    paths.Add(CreatePolygonPath(item));
                }

                SkiaPaintDescriptor? paint;
                SkiaPaintDescriptor? outline;
                if (layer.Type == StyleLayerType.Fill)
                {
                    paint = layer.TryGetConstantFillColor(out var fillColor)
                        && layer.TryGetConstantFillOpacity(out var fillOpacity)
                        ? new SkiaPaintDescriptor(fillColor, fillOpacity)
                        : (SkiaPaintDescriptor?)null;
                    outline = layer.TryGetConstantFillOutlineColor(out var outlineColor)
                        && layer.TryGetConstantFillOpacity(out var outlineOpacity)
                        ? new SkiaPaintDescriptor(outlineColor, outlineOpacity, 1.0)
                        : (SkiaPaintDescriptor?)null;
                }
                else
                {
                    paint = layer.TryGetConstantFillExtrusionColor(out var extrusionColor)
                        && layer.TryGetConstantFillExtrusionOpacity(out var extrusionOpacity)
                        ? new SkiaPaintDescriptor(extrusionColor, extrusionOpacity)
                        : (SkiaPaintDescriptor?)null;
                    outline = null;
                }

                return new SkiaPreparedFeature(
                    MvtGeometryKind.Polygon,
                    paths.AsReadOnly(),
                    paint,
                    outline)
                {
                    FilterFeature = layer.Filter.Dependencies.HasFlag(StyleDependencies.Zoom) ? feature : null,
                    FeaturePaint = layer.BindFeaturePaint(feature)
                };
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

        if (layer.Type == StyleLayerType.Line && feature.Geometry is MvtLineGeometry or MvtPolygonGeometry)
        {
            var roundLimit = layer.TryGetConstantLineJoin(out var join) && join == LineJoin.Round && layer.LineRoundLimit > 1.05
                ? layer.LineRoundLimit : (double?)null;
            var vertices = roundLimit.HasValue ? new List<TileLocalPoint>() : null;
            List<int>? contourRoundJoinCounts = roundLimit.HasValue
                && ((!layer.TryGetConstantLineGapWidth(out var fixedGap) || fixedGap > 0)
                    || (!layer.TryGetConstantLineDashArray(out var fixedDash) || fixedDash.Count > 0))
                ? [] : null;
            var paint = layer.TryGetConstantLineColor(out var lineColor)
                && layer.TryGetConstantLineOpacity(out var lineOpacity)
                && layer.TryGetConstantLineWidth(out var lineWidth)
                && layer.TryGetConstantLineCap(out var lineCap)
                && layer.TryGetConstantLineJoin(out var lineJoin)
                && layer.TryGetConstantLineDashArray(out var dashArray)
                && layer.TryGetConstantLineOffset(out var offset) && layer.TryGetConstantLineGapWidth(out var gapWidth)
                ? new SkiaPaintDescriptor(lineColor, lineOpacity, lineWidth, lineCap, lineJoin, dashArray, offset, gapWidth)
                : (SkiaPaintDescriptor?)null;

            return new SkiaPreparedFeature(
                feature.Kind,
                [CreateStrokePath(feature.Geometry, roundLimit, vertices, contourRoundJoinCounts)],
                paint,
                null)
            {
                FilterFeature = layer.Filter.Dependencies.HasFlag(StyleDependencies.Zoom) ? feature : null,
                FeaturePaint = layer.BindFeaturePaint(feature),
                RoundLimit = roundLimit,
                RoundJoinVertices = vertices is null ? Array.Empty<TileLocalPoint>() : vertices.AsReadOnly(),
                ContourRoundJoinCounts = contourRoundJoinCounts is null ? [] : contourRoundJoinCounts.AsReadOnly(),
                OffsetGeometry = layer.TryGetConstantLineOffset(out var fixedOffset) && fixedOffset == 0
                    ? null : new SkiaOffsetLineGeometry(feature.Geometry, roundLimit),
            };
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

    private static void AddRoundJoinVertices(
        IReadOnlyList<TileLocalPoint> points, int count, bool closed, double roundLimit, List<TileLocalPoint> vertices)
    {
        for (var i = closed ? 0 : 1; i < (closed ? count : count - 1); i++)
        {
            var a = points[i == 0 ? count - 1 : i - 1];
            var b = points[i];
            var c = points[i + 1 == count ? 0 : i + 1];
            var ux = b.X - a.X; var uy = b.Y - a.Y;
            var vx = c.X - b.X; var vy = c.Y - b.Y;
            var dot = (ux * vx + uy * vy) / (Math.Sqrt(ux * ux + uy * uy) * Math.Sqrt(vx * vx + vy * vy));
            var halfCos = Math.Sqrt(Math.Max(0, (1 + Math.Clamp(dot, -1, 1)) / 2));
            if (halfCos == 0 || 1 / halfCos >= roundLimit) vertices.Add(b);
        }
    }

    private static SKPath CreateStrokePath(MvtGeometry geometry, double? roundLimit,
        List<TileLocalPoint>? vertices, List<int>? contourRoundJoinCounts)
    {
        var path = new SKPath();
        try
        {
            PathCreatedForTesting?.Invoke(path);
            if (geometry is MvtLineGeometry line)
            {
                foreach (var part in line.Lines)
                {
                    // An isolated move can be replaced by the next move in Skia.
                    // It has no butt stroke and must not occupy a contour index.
                    if (part.Count == 0 || (contourRoundJoinCounts is not null && part.Count == 1)) continue;
                    path.MoveTo(ToFloat(part[0].X), ToFloat(part[0].Y));
                    for (var index = 1; index < part.Count; index++)
                        path.LineTo(ToFloat(part[index].X), ToFloat(part[index].Y));
                    if (roundLimit is { } limit)
                    {
                        var points = WithoutAdjacentDuplicates(part);
                        RecordRoundJoins(points, points.Count, false, limit);
                    }
                }
            }
            else if (geometry is MvtPolygonGeometry polygon)
            {
                foreach (var item in polygon.Polygons)
                {
                    AddStrokeRing(item.Exterior);
                    foreach (var hole in item.Holes) AddStrokeRing(hole);
                }
            }

            return path;

            void AddStrokeRing(IReadOnlyList<TileLocalPoint> ring)
            {
                var points = WithoutAdjacentDuplicates(ring);
                var count = points.Count;
                if (count > 1 && points[0] == points[count - 1]) count--;
                if (count < 3) return;

                // Start the dash distance at the last real vertex, as the
                // closing edge precedes the first vertex in MapLibre's distances.
                path.MoveTo(ToFloat(points[count - 1].X), ToFloat(points[count - 1].Y));
                for (var index = 0; index < count - 1; index++)
                    path.LineTo(ToFloat(points[index].X), ToFloat(points[index].Y));
                path.Close();
                if (roundLimit is { } limit)
                    RecordRoundJoins(points, count, true, limit);
            }

            void RecordRoundJoins(IReadOnlyList<TileLocalPoint> points, int count, bool closed, double limit)
            {
                var before = vertices!.Count;
                AddRoundJoinVertices(points, count, closed, limit, vertices);
                contourRoundJoinCounts?.Add(vertices.Count - before);
            }
        }
        catch
        {
            path.Dispose();
            throw;
        }
    }

    private static IReadOnlyList<TileLocalPoint> WithoutAdjacentDuplicates(IReadOnlyList<TileLocalPoint> points)
    {
        for (var index = 1; index < points.Count; index++)
        {
            if (points[index] != points[index - 1]) continue;
            var distinct = new List<TileLocalPoint>(points.Count);
            for (var prior = 0; prior < index; prior++) distinct.Add(points[prior]);
            for (; index < points.Count; index++)
                if (points[index] != distinct[^1]) distinct.Add(points[index]);
            return distinct;
        }
        return points;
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
