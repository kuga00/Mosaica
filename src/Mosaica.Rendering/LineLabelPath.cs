using Mosaica.Core;
using Mosaica.Core.Mvt;

namespace Mosaica.Rendering;

/// <summary>
/// One sample on an immutable, frame-local line-label screen path.
/// </summary>
internal readonly struct LineLabelSample
{
    internal LineLabelSample(
        ScreenPoint position,
        double tangentDegreesScreen,
        int sourceSegmentOrdinal,
        double segmentFraction)
    {
        Position = position;
        TangentDegreesScreen = tangentDegreesScreen;
        SourceSegmentOrdinal = sourceSegmentOrdinal;
        SegmentFraction = segmentFraction;
    }

    internal ScreenPoint Position { get; }
    internal double TangentDegreesScreen { get; }
    internal int SourceSegmentOrdinal { get; }
    internal double SegmentFraction { get; }
}

internal readonly struct LineLabelScreenSegment
{
    internal LineLabelScreenSegment(
        ScreenPoint start,
        ScreenPoint end,
        int sourceSegmentOrdinal,
        double startDistance,
        double length)
    {
        Start = start;
        End = end;
        SourceSegmentOrdinal = sourceSegmentOrdinal;
        StartDistance = startDistance;
        Length = length;
        EndDistance = startDistance + length;
    }

    internal ScreenPoint Start { get; }
    internal ScreenPoint End { get; }
    internal int SourceSegmentOrdinal { get; }
    internal double StartDistance { get; }
    internal double Length { get; }
    internal double EndDistance { get; }
}

/// <summary>One source line after projection and zero-length segment removal.</summary>
internal sealed class LineLabelScreenPart
{
    private readonly LineLabelScreenSegment[] _segments;

    private LineLabelScreenPart(
        int sourcePartOrdinal,
        ScreenPoint[] points,
        LineLabelScreenSegment[] segments,
        double[] cumulativeLengths,
        double totalLengthLogical)
    {
        SourcePartOrdinal = sourcePartOrdinal;
        Points = Array.AsReadOnly(points);
        CumulativeLengths = Array.AsReadOnly(cumulativeLengths);
        TotalLengthLogical = totalLengthLogical;
        _segments = segments;
    }

    internal int SourcePartOrdinal { get; }
    internal IReadOnlyList<ScreenPoint> Points { get; }
    internal IReadOnlyList<double> CumulativeLengths { get; }
    internal double TotalLengthLogical { get; }

    internal LineLabelSample Sample(double distanceLogical)
    {
        ValidateDistance(distanceLogical);

        var segmentIndex = FindSegment(distanceLogical);
        var segment = _segments[segmentIndex];
        var fraction = distanceLogical == TotalLengthLogical
            ? 1.0
            : (distanceLogical - segment.StartDistance) / segment.Length;
        if (!double.IsFinite(fraction) || fraction < 0.0 || fraction > 1.0)
        {
            throw new InvalidOperationException("Line-label segment fraction is not finite.");
        }

        var position = new ScreenPoint(
            segment.Start.X + (segment.End.X - segment.Start.X) * fraction,
            segment.Start.Y + (segment.End.Y - segment.Start.Y) * fraction);
        RequireFinite(position, nameof(distanceLogical));

        var tangent = Math.Atan2(
                segment.End.Y - segment.Start.Y,
                segment.End.X - segment.Start.X)
            * 180.0 / Math.PI;
        if (!double.IsFinite(tangent))
        {
            throw new InvalidOperationException("Line-label tangent is not finite.");
        }

        return new LineLabelSample(
            position,
            tangent,
            segment.SourceSegmentOrdinal,
            fraction);
    }

    /// <summary>
    /// Samples a valid distance.  The method returns true for every valid
    /// distance; invalid distances throw rather than becoming a false end.
    /// </summary>
    internal bool TrySample(double distanceLogical, out LineLabelSample sample)
    {
        sample = Sample(distanceLogical);
        return true;
    }

    internal LineLabelSample TrySample(double distanceLogical) => Sample(distanceLogical);

    internal ScreenPoint SegmentEndAt(double distanceLogical)
    {
        ValidateDistance(distanceLogical);
        return _segments[FindSegment(distanceLogical)].End;
    }

    private void ValidateDistance(double distanceLogical)
    {
        if (!double.IsFinite(distanceLogical)
            || distanceLogical < 0.0
            || distanceLogical > TotalLengthLogical)
        {
            throw new ArgumentOutOfRangeException(
                nameof(distanceLogical),
                distanceLogical,
                "Distance must be finite and within the screen path.");
        }
    }

    private int FindSegment(double distanceLogical)
    {
        if (distanceLogical == TotalLengthLogical)
        {
            return _segments.Length - 1;
        }

        var low = 0;
        var high = _segments.Length - 1;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (distanceLogical < _segments[middle].EndDistance)
            {
                high = middle;
            }
            else
            {
                low = middle + 1;
            }
        }

        return low;
    }

    private static void RequireFinite(ScreenPoint point, string paramName)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
        {
            throw new InvalidOperationException(
                $"Projected screen point from {paramName} is not finite.");
        }
    }

    internal static LineLabelScreenPart Create(
        int sourcePartOrdinal,
        IReadOnlyList<ScreenPoint> points,
        IReadOnlyList<LineLabelScreenSegment> segments,
        IReadOnlyList<double> cumulativeLengths,
        double totalLengthLogical)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(cumulativeLengths);
        if (points.Count != segments.Count + 1
            || segments.Count != cumulativeLengths.Count)
        {
            throw new ArgumentException("Screen part arrays have inconsistent lengths.");
        }

        if (sourcePartOrdinal < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourcePartOrdinal));
        }

        if (!double.IsFinite(totalLengthLogical) || totalLengthLogical <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalLengthLogical));
        }

        var pointSnapshot = points.ToArray();
        var cumulativeSnapshot = cumulativeLengths.ToArray();
        for (var index = 0; index < pointSnapshot.Length; index++)
        {
            RequireFinite(pointSnapshot[index], nameof(points));
        }

        var previous = 0.0;
        var segmentSnapshot = segments.ToArray();
        for (var index = 0; index < segmentSnapshot.Length; index++)
        {
            var segment = segmentSnapshot[index];
            var end = cumulativeSnapshot[index];
            if (!double.IsFinite(end) || end <= previous || end > totalLengthLogical
                || segment.SourceSegmentOrdinal < 0
                || segment.Start != pointSnapshot[index]
                || segment.End != pointSnapshot[index + 1]
                || segment.StartDistance != previous
                || !double.IsFinite(segment.Length)
                || segment.Length <= 0.0
                || segment.EndDistance != end)
            {
                throw new ArgumentException(
                    "Screen segment metadata and cumulative lengths are inconsistent.");
            }

            previous = end;
        }

        if (previous != totalLengthLogical)
        {
            throw new ArgumentException(
                "The final cumulative length must equal the total length.",
                nameof(cumulativeLengths));
        }

        var part = new LineLabelScreenPart(
            sourcePartOrdinal,
            pointSnapshot,
            segmentSnapshot,
            cumulativeSnapshot,
            totalLengthLogical);
        return part;
    }
}

/// <summary>Immutable collection of projected line parts for one frame.</summary>
internal sealed class LineLabelScreenPath
{
    internal LineLabelScreenPath(IReadOnlyList<LineLabelScreenPart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var snapshot = parts.ToArray();
        if (snapshot.Any(static part => part is null))
        {
            throw new ArgumentException("Path parts must not contain null entries.", nameof(parts));
        }

        Parts = Array.AsReadOnly(snapshot);
    }

    internal IReadOnlyList<LineLabelScreenPart> Parts { get; }
}

/// <summary>Builds an immutable screen path from MVT line geometry.</summary>
internal static class LineLabelPathBuilder
{
    private static readonly AsyncLocal<Action?> BuildObserverScope = new();

    /// <summary>
    /// Test-only call-count seam.  The S8b frame gate uses it to prove that a
    /// line path is built once per visible label/placement and not rebuilt for
    /// working-set admission or candidate construction.
    /// </summary>
    internal static Action? BuildObserverForTesting
    {
        get => BuildObserverScope.Value;
        set => BuildObserverScope.Value = value;
    }

    internal static LineLabelScreenPath Build(
        MvtLineGeometry geometry,
        TileGeometryContext tileContext,
        IScreenProjector projector)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return Build(geometry.Lines, tileContext, projector);
    }

    internal static LineLabelScreenPath Build(
        IReadOnlyList<IReadOnlyList<TileLocalPoint>> lines,
        TileGeometryContext tileContext,
        IScreenProjector projector)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(tileContext);
        ArgumentNullException.ThrowIfNull(projector);
        BuildObserverForTesting?.Invoke();

        var parts = new List<LineLabelScreenPart>(lines.Count);
        for (var sourcePartOrdinal = 0; sourcePartOrdinal < lines.Count; sourcePartOrdinal++)
        {
            var sourcePoints = lines[sourcePartOrdinal];
            if (sourcePoints is null || sourcePoints.Count < 2)
            {
                continue;
            }

            var points = new List<ScreenPoint>(sourcePoints.Count);
            var segments = new List<LineLabelScreenSegment>(sourcePoints.Count - 1);
            var totalLength = 0.0;
            ScreenPoint previous = default;
            var hasPrevious = false;

            for (var sourceIndex = 0; sourceIndex < sourcePoints.Count; sourceIndex++)
            {
                var projected = projector.Project(
                    new RenderInputPoint.TileLocal(sourcePoints[sourceIndex], tileContext));
                RequireFinite(projected, nameof(projector));

                if (!hasPrevious)
                {
                    previous = projected;
                    points.Add(projected);
                    hasPrevious = true;
                    continue;
                }

                var sourceSegmentOrdinal = sourceIndex - 1;
                if (projected == previous)
                {
                    // Keep walking the source sequence so a later segment
                    // retains its original source ordinal.
                    continue;
                }

                var length = ComputeLength(previous, projected);
                if (length == 0.0)
                {
                    continue;
                }

                var startDistance = totalLength;
                totalLength = AddFinite(totalLength, length);
                segments.Add(new LineLabelScreenSegment(
                    previous,
                    projected,
                    sourceSegmentOrdinal,
                    startDistance,
                    length));
                points.Add(projected);
                previous = projected;
            }

            if (segments.Count == 0)
            {
                continue;
            }

            var cumulativeLengths = segments
                .Select(static segment => segment.EndDistance)
                .ToArray();

            parts.Add(LineLabelScreenPart.Create(
                sourcePartOrdinal,
                points,
                segments,
                cumulativeLengths,
                totalLength));
        }

        return new LineLabelScreenPath(parts);
    }

    private static void RequireFinite(ScreenPoint point, string paramName)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
        {
            throw new InvalidOperationException(
                $"Projected screen point from {paramName} is not finite.");
        }
    }

    private static double ComputeLength(ScreenPoint start, ScreenPoint end)
    {
        var deltaX = end.X - start.X;
        var deltaY = end.Y - start.Y;
        if (!double.IsFinite(deltaX) || !double.IsFinite(deltaY))
        {
            throw new InvalidOperationException("Line-label segment delta is not finite.");
        }

        var absoluteX = Math.Abs(deltaX);
        var absoluteY = Math.Abs(deltaY);
        var largest = Math.Max(absoluteX, absoluteY);
        if (largest == 0.0)
        {
            return 0.0;
        }

        var smallest = Math.Min(absoluteX, absoluteY);
        var ratio = smallest / largest;
        var length = largest * Math.Sqrt(1.0 + ratio * ratio);
        if (!double.IsFinite(length) || length <= 0.0)
        {
            throw new InvalidOperationException("Line-label segment length is not finite.");
        }

        return length;
    }

    private static double AddFinite(double current, double increment)
    {
        var result = current + increment;
        if (!double.IsFinite(result))
        {
            throw new InvalidOperationException("Line-label path length overflowed.");
        }

        return result;
    }

}
