namespace Mosaica.Core;

/// <summary>
/// Canonical tile identifier used for fetching and caching.
/// </summary>
/// <remarks>
/// <para>
/// (Z, X, Y) maps directly to the XYZ URL template {z}/{x}/{y}.
/// </para>
/// <para>
/// Equality ignores world copies along the longitude axis.
/// A view crossing the antimeridian may show the same tile multiple times but needs one fetch.
/// <see cref="TilePlacement"/> determines where each copy appears.
/// </para>
/// <para>
/// The default (0, 0, 0) is the valid root tile covering the entire world,
/// so constructor validation suffices to preserve the invariants.
/// </para>
/// </remarks>
internal readonly struct TileId : IEquatable<TileId>
{
    /// <summary>
    /// Maximum zoom level, keeping tile counts below 2^31 per axis.
    /// </summary>
    public const int MaxZoomLevel = 30;

    /// <summary>Zoom from zero through <see cref="MaxZoomLevel"/>.</summary>
    public int Z { get; }

    /// <summary>Tile X from zero through 2^Z - 1.</summary>
    public int X { get; }

    /// <summary>Tile Y from zero through 2^Z - 1.</summary>
    public int Y { get; }

    /// <summary>
    /// Creates a tile identifier.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Zoom is outside zero through <see cref="MaxZoomLevel"/>,
    /// or X or Y is outside zero through 2^z - 1.
    /// </exception>
    public TileId(int z, int x, int y)
    {
        if (z < 0 || z > MaxZoomLevel)
        {
            throw new ArgumentOutOfRangeException(
                nameof(z), z, $"Z must be in [0, {MaxZoomLevel}].");
        }

        var count = TileCount(z);

        if (x < 0 || x >= count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(x), x, $"X must be in [0, {count - 1}] at Z={z}.");
        }

        if (y < 0 || y >= count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(y), y, $"Y must be in [0, {count - 1}] at Z={z}.");
        }

        Z = z;
        X = x;
        Y = y;
    }

    /// <summary>
    /// Tiles per axis at the specified zoom (2^z).
    /// </summary>
    /// <remarks>
    /// With <see cref="MaxZoomLevel"/> set to 30, at most 2^30 tiles
    ///  (about 1.07 billion) fit in an int.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Zoom is outside zero through <see cref="MaxZoomLevel"/>.
    /// </exception>
    public static int TileCount(int z)
    {
        if (z < 0 || z > MaxZoomLevel)
        {
            throw new ArgumentOutOfRangeException(
                nameof(z), z, $"Z must be in [0, {MaxZoomLevel}].");
        }

        return 1 << z;
    }

    /// <summary>
    /// Parent one level up, or null at the root (z = 0).
    /// </summary>
    /// <remarks>
    /// Right shifts express floor division. C# division truncates toward zero,
    /// which happens to give the same result for nonnegative X and Y.
    /// Use shifts to make the rounding intent explicit.
    /// </remarks>
    public TileId? Parent => Z == 0 ? null : new TileId(Z - 1, X >> 1, Y >> 1);

    /// <summary>
    /// Ancestor at the given zoom, or this tile at its own zoom.
    /// </summary>
    /// <param name="z">Ancestor zoom from zero through this tile's <see cref="Z"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Zoom is outside zero through <see cref="Z"/>.
    /// Treat a nonexistent ancestor as a caller error rather than returning null.
    /// </exception>
    public TileId AncestorAt(int z)
    {
        if (z < 0 || z > Z)
        {
            throw new ArgumentOutOfRangeException(
                nameof(z), z, $"Ancestor zoom must be in [0, {Z}].");
        }

        var shift = Z - z;
        return new TileId(z, X >> shift, Y >> shift);
    }

    /// <inheritdoc />
    public bool Equals(TileId other) => Z == other.Z && X == other.X && Y == other.Y;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is TileId other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Z, X, Y);

    /// <inheritdoc />
    public override string ToString() => $"{Z}/{X}/{Y}";

    public static bool operator ==(TileId left, TileId right) => left.Equals(right);

    public static bool operator !=(TileId left, TileId right) => !left.Equals(right);
}
