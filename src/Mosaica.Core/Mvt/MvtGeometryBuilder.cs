using System.Collections.ObjectModel;

namespace Mosaica.Core.Mvt;

/// <summary>
/// Validates the traversal and optionally builds geometry.
/// </summary>
/// <remarks>
/// <para>
/// Both <see cref="MvtGeometryMode.Validate"/> and
/// <see cref="MvtGeometryMode.Materialize"/> use this implementation.
/// Only this code checks winding, area and point counts.
/// </para>
/// <para>
/// Even validation must buffer one feature's points to check lines and rings.
/// Scratch space is bounded. The full tile model is allocated only
/// after all validation succeeds, so malformed input never leaves
/// a partial result.
/// </para>
/// </remarks>
internal sealed class MvtGeometryBuilder : IMvtGeometrySink
{
    private readonly MvtGeometryKind _kind;
    private readonly MvtGeometryMode _mode;
    private readonly int _maxPoints;
    private readonly MvtBudget _budget;

    private readonly List<TileLocalPoint> _current = [];
    private readonly List<IReadOnlyList<TileLocalPoint>> _parts = [];
    private readonly List<MvtPolygon> _polygons = [];

    private List<TileLocalPoint>? _pendingExterior;
    private List<IReadOnlyList<TileLocalPoint>>? _pendingHoles;

    private int _pointCount;
    private int _leadSign;

    public MvtGeometryBuilder(
        MvtGeometryKind kind,
        MvtGeometryMode mode,
        int maxPoints,
        MvtBudget budget)
    {
        _kind = kind;
        _mode = mode;
        _maxPoints = maxPoints;
        _budget = budget;
    }

    public void BeginPart(MvtGeometryKind kind, in MvtErrorContext context, int wordIndex)
    {
        // All points in a point collection belong to one part.
        if (kind == MvtGeometryKind.Point)
        {
            return;
        }

        // The next MoveTo completes the preceding line.
        // ClosePath already completed each polygon ring.
        FlushLine(context, wordIndex);
    }

    public void AddPoint(long x, long y, in MvtErrorContext context, int wordIndex)
    {
        _pointCount++;

        if (_pointCount > _maxPoints)
        {
            throw context.Limit($"The feature decodes to more than {_maxPoints} points.");
        }

        // Charge the aggregate budget only during validation to avoid double counting.
        if (_mode is MvtGeometryMode.Validate)
        {
            _budget.ConsumeDecodedPoint(context);
        }

        _current.Add(new TileLocalPoint(x, y));
    }

    public void CloseRing(in MvtErrorContext context, int wordIndex)
    {
        // One MoveTo point and at least two LineTo points give at least three at closure.
        if (_current.Count < 3)
        {
            throw context.Geometry(
                $"A polygon ring needs at least 3 explicit points, but had {_current.Count}.",
                wordIndex);
        }

        // The specification forbids ending at the starting point before closure
        // because that would create a zero-length segment.
        if (_current[^1] == _current[0])
        {
            throw context.Geometry(
                "The last point of a ring must not repeat its first point; ClosePath closes it.",
                wordIndex);
        }

        var area = SignedArea(_current);

        if (area == Int128.Zero)
        {
            throw context.Geometry("A polygon ring encloses zero area.", wordIndex);
        }

        // Some producers reverse all rings. Relative to the first ring in this feature,
        // matching signs identify exteriors and opposite signs identify holes.
        var sign = area > Int128.Zero ? 1 : -1;
        if (_leadSign == 0)
        {
            _leadSign = sign;
        }

        var isExterior = sign == _leadSign;

        if (_mode is MvtGeometryMode.Materialize)
        {
            var ring = new ReadOnlyCollection<TileLocalPoint>(_current.ToArray());

            if (isExterior)
            {
                FlushPolygon();
                _pendingExterior = [.. ring];
                _pendingHoles = [];
            }
            else
            {
                _pendingHoles!.Add(ring);
            }
        }
        else if (isExterior)
        {
            // Even during validation, remember whether an exterior exists to own holes.
            _pendingExterior = [];
            _pendingHoles = [];
        }

        _current.Clear();
    }

    public void Complete(in MvtErrorContext context)
    {
        switch (_kind)
        {
            case MvtGeometryKind.Point:
                if (_current.Count == 0)
                {
                    throw context.Geometry("A point geometry needs at least one point.", null);
                }

                break;

            case MvtGeometryKind.LineString:
                FlushLine(context, null);
                break;

            case MvtGeometryKind.Polygon:
                if (_mode is MvtGeometryMode.Materialize)
                {
                    FlushPolygon();
                }

                break;
        }
    }

    /// <summary>Returns the assembled geometry.</summary>
    public MvtGeometry Build() => _kind switch
    {
        MvtGeometryKind.Point =>
            new MvtPointGeometry(new ReadOnlyCollection<TileLocalPoint>(_current.ToArray())),

        MvtGeometryKind.LineString =>
            new MvtLineGeometry(
                new ReadOnlyCollection<IReadOnlyList<TileLocalPoint>>(_parts.ToArray())),

        _ => new MvtPolygonGeometry(new ReadOnlyCollection<MvtPolygon>(_polygons.ToArray())),
    };

    private void FlushLine(in MvtErrorContext context, int? wordIndex)
    {
        if (_kind is not MvtGeometryKind.LineString || _current.Count == 0)
        {
            return;
        }

        if (_current.Count < 2)
        {
            throw context.Geometry(
                $"A line needs at least 2 points, but had {_current.Count}.", wordIndex);
        }

        if (_mode is MvtGeometryMode.Materialize)
        {
            _parts.Add(new ReadOnlyCollection<TileLocalPoint>(_current.ToArray()));
        }

        _current.Clear();
    }

    private void FlushPolygon()
    {
        if (_pendingExterior is null)
        {
            return;
        }

        var holes = _pendingHoles!.Count == 0
            ? MvtPolygon.NoHoles
            : new ReadOnlyCollection<IReadOnlyList<TileLocalPoint>>(_pendingHoles.ToArray());

        _polygons.Add(new MvtPolygon(
            new ReadOnlyCollection<TileLocalPoint>(_pendingExterior.ToArray()),
            holes));

        _pendingExterior = null;
        _pendingHoles = null;
    }

    /// <summary>
    /// Twice the signed area from the shoelace formula.
    /// </summary>
    /// <remarks>
    /// Coordinates fit in 32 bits, but terms can reach 2^62. A few terms can overflow
    /// <see cref="long"/> and reverse the sign, swapping exteriors and holes.
    /// Use <see cref="Int128"/> and add the last-to-first term without duplicating the point.
    /// </remarks>
    private static Int128 SignedArea(IReadOnlyList<TileLocalPoint> ring)
    {
        Int128 sum = Int128.Zero;

        checked
        {
            for (var i = 0; i < ring.Count; i++)
            {
                var current = ring[i];
                var next = ring[(i + 1) % ring.Count];

                sum += (Int128)(long)current.X * (long)next.Y
                     - (Int128)(long)next.X * (long)current.Y;
            }
        }

        return sum;
    }
}

/// <summary>Purpose of the geometry traversal.</summary>
internal enum MvtGeometryMode
{
    /// <summary>Validate without building a model.</summary>
    Validate,

    /// <summary>Validate and build the model.</summary>
    Materialize,
}
