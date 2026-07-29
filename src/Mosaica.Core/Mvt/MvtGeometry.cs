using System.Collections.ObjectModel;

namespace Mosaica.Core.Mvt;

/// <summary>Geometry type.</summary>
public enum MvtGeometryKind
{
    /// <summary>One or more points.</summary>
    Point,

    /// <summary>One or more polylines.</summary>
    LineString,

    /// <summary>One or more polygons.</summary>
    Polygon,
}

/// <summary>
/// Feature geometry in tile-local coordinates.
/// </summary>
/// <remarks>
/// <see cref="TileLocalPoint"/> preserves buffered coordinates outside the tile.
/// The extent comes from <see cref="DecodedLayer.Extent"/>.
/// </remarks>
public abstract class MvtGeometry
{
    private protected MvtGeometry()
    {
    }

    /// <summary>Type of this geometry.</summary>
    public abstract MvtGeometryKind Kind { get; }
}

/// <summary>
/// A common representation for single and multiple points.
/// </summary>
/// <remarks>
/// An MVT MoveTo count of two or more denotes a MultiPoint.
/// A shared type saves callers from branching on point count.
/// </remarks>
public sealed class MvtPointGeometry : MvtGeometry
{
    internal MvtPointGeometry(IReadOnlyList<TileLocalPoint> points)
    {
        Points = points;
    }

    /// <inheritdoc />
    public override MvtGeometryKind Kind => MvtGeometryKind.Point;

    /// <summary>Sequence of at least one point.</summary>
    public IReadOnlyList<TileLocalPoint> Points { get; }
}

/// <summary>One or more polylines.</summary>
public sealed class MvtLineGeometry : MvtGeometry
{
    internal MvtLineGeometry(IReadOnlyList<IReadOnlyList<TileLocalPoint>> lines)
    {
        Lines = lines;
    }

    /// <inheritdoc />
    public override MvtGeometryKind Kind => MvtGeometryKind.LineString;

    /// <summary>Polylines with at least two points each.</summary>
    public IReadOnlyList<IReadOnlyList<TileLocalPoint>> Lines { get; }
}

/// <summary>One or more polygons.</summary>
public sealed class MvtPolygonGeometry : MvtGeometry
{
    internal MvtPolygonGeometry(IReadOnlyList<MvtPolygon> polygons)
    {
        Polygons = polygons;
    }

    /// <inheritdoc />
    public override MvtGeometryKind Kind => MvtGeometryKind.Polygon;

    /// <summary>Polygon sequence. Two or more form a MultiPolygon.</summary>
    public IReadOnlyList<MvtPolygon> Polygons { get; }
}

/// <summary>
/// A polygon with an exterior ring and interior holes.
/// </summary>
/// <remarks>
/// <para>
/// Exterior rings and holes are told apart by the signed area of the ring. Because Y grows downward on screen,
/// <b>a positive area (clockwise on screen) is an exterior ring and a negative area (counterclockwise) is a hole</b>.
/// </para>
/// <para>
/// Rings close implicitly. Do not repeat the first point at the end.
/// Exterior and interior rings therefore need at least three points.
/// </para>
/// </remarks>
public sealed class MvtPolygon
{
    internal MvtPolygon(
        IReadOnlyList<TileLocalPoint> exterior,
        IReadOnlyList<IReadOnlyList<TileLocalPoint>> holes)
    {
        Exterior = exterior;
        Holes = holes;
    }

    /// <summary>Exterior ring with at least three points and no repeated closing point.</summary>
    public IReadOnlyList<TileLocalPoint> Exterior { get; }

    /// <summary>Hole rings with at least three points each. Empty if there are no holes.</summary>
    public IReadOnlyList<IReadOnlyList<TileLocalPoint>> Holes { get; }

    internal static readonly IReadOnlyList<IReadOnlyList<TileLocalPoint>> NoHoles =
        new ReadOnlyCollection<IReadOnlyList<TileLocalPoint>>([]);
}
