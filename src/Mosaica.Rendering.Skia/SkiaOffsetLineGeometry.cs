using Mosaica.Core;
using Mosaica.Core.Mvt;
using SkiaSharp;

namespace Mosaica.Rendering.Skia;

/// <summary>Immutable offset normals and a single, synchronized native path cache.</summary>
internal sealed class SkiaOffsetLineGeometry : IDisposable
{
    private sealed record Contour(TileLocalPoint[] Points, TileLocalPoint[] Normals, bool[] Round, bool Closed);
    private readonly List<Contour> _contours = [];
    private readonly object _gate = new();
    private SKPath? _path;
    private IReadOnlyList<TileLocalPoint> _round = [];
    private IReadOnlyList<int> _contourRoundJoinCounts = [];
    private double _offset;
    private float _scale;
    private bool _disposed;

    internal SkiaOffsetLineGeometry(MvtGeometry geometry, double? roundLimit)
    {
        if (geometry is MvtLineGeometry line)
            foreach (var part in line.Lines) Add(part, false);
        else if (geometry is MvtPolygonGeometry polygons)
            foreach (var polygon in polygons.Polygons)
            {
                Add(polygon.Exterior, true);
                foreach (var hole in polygon.Holes) Add(hole, true);
            }

        void Add(IReadOnlyList<TileLocalPoint> source, bool closed)
        {
            var unique = new List<TileLocalPoint>();
            foreach (var point in source)
                if (unique.Count == 0 || unique[^1] != point) unique.Add(point);
            if (closed && unique.Count > 1 && unique[0] == unique[^1]) unique.RemoveAt(unique.Count - 1);
            if (unique.Count < (closed ? 3 : 2)) return;
            var points = unique.ToArray();
            var normals = new TileLocalPoint[points.Length];
            var round = new bool[points.Length];
            TileLocalPoint Normal(int a, int b)
            {
                var dx = points[b].X - points[a].X;
                var dy = points[b].Y - points[a].Y;
                var length = Math.Sqrt(dx * dx + dy * dy);
                return new(-dy / length, dx / length);
            }
            for (var i = 0; i < points.Length; i++)
            {
                if (!closed && i == 0) { normals[i] = Normal(0, 1); continue; }
                if (!closed && i == points.Length - 1) { normals[i] = Normal(i - 1, i); continue; }
                var a = Normal((i + points.Length - 1) % points.Length, i);
                var b = Normal(i, (i + 1) % points.Length);
                var x = a.X + b.X; var y = a.Y + b.Y;
                var length = Math.Sqrt(x * x + y * y);
                var nx = length > 0 ? x / length : 0;
                var ny = length > 0 ? y / length : 0;
                var cosine = Math.Clamp(nx * b.X + ny * b.Y, 0, 1);
                var miter = cosine > 0 ? 1 / cosine : double.PositiveInfinity;
                var bounded = Math.Min(miter, 2);
                normals[i] = new(nx * bounded, ny * bounded);
                round[i] = roundLimit is { } limit && miter >= limit;
            }
            _contours.Add(new(points, normals, round, closed));
        }
    }

    internal Lease? Acquire(double offset, float scale)
    {
        if (offset == 0) return null;
        Monitor.Enter(_gate);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_path is null || offset != _offset || scale != _scale)
            {
                var replacement = new SKPath();
                var round = new List<TileLocalPoint>();
                var contourRoundJoinCounts = new List<int>();
                try
                {
                    foreach (var contour in _contours)
                    {
                        var points = new TileLocalPoint[contour.Points.Length];
                        var before = round.Count;
                        for (var i = 0; i < points.Length; i++)
                        {
                            points[i] = new(contour.Points[i].X + contour.Normals[i].X * offset / scale,
                                contour.Points[i].Y + contour.Normals[i].Y * offset / scale);
                            if (contour.Round[i]) round.Add(points[i]);
                        }
                        var start = contour.Closed ? points.Length - 1 : 0;
                        replacement.MoveTo(ToFloat(points[start].X), ToFloat(points[start].Y));
                        for (var i = contour.Closed ? 0 : 1; i < (contour.Closed ? points.Length - 1 : points.Length); i++)
                            replacement.LineTo(ToFloat(points[i].X), ToFloat(points[i].Y));
                        if (contour.Closed) replacement.Close();
                        contourRoundJoinCounts.Add(round.Count - before);
                    }
                }
                catch { replacement.Dispose(); throw; }
                _path?.Dispose();
                _path = replacement;
                _round = round.AsReadOnly();
                _contourRoundJoinCounts = contourRoundJoinCounts.AsReadOnly();
                _offset = offset;
                _scale = scale;
            }
            return new Lease(_gate, _path, _round, _contourRoundJoinCounts);
        }
        catch { Monitor.Exit(_gate); throw; }
    }

    private static float ToFloat(double value) => double.IsFinite(value) && float.IsFinite((float)value)
        ? (float)value : throw new ArgumentOutOfRangeException(nameof(value), "Offset coordinates must be representable.");

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _path?.Dispose();
            _path = null;
        }
    }

    internal sealed class Lease(object gate, SKPath path, IReadOnlyList<TileLocalPoint> round,
        IReadOnlyList<int> contourRoundJoinCounts) : IDisposable
    {
        internal IReadOnlyList<SKPath> Paths { get; } = [path];
        internal IReadOnlyList<TileLocalPoint> RoundJoinVertices { get; } = round;
        internal IReadOnlyList<int> ContourRoundJoinCounts { get; } = contourRoundJoinCounts;
        public void Dispose() => Monitor.Exit(gate);
    }
}
