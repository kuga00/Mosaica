using Mosaica.Core;

namespace Mosaica.Control;

/// <summary>
/// The effective camera zoom range of one map instance. It is always inside the
/// physical range 0..<see cref="TileId.MaxZoomLevel"/> and never inverted.
/// </summary>
internal readonly record struct MapZoomRange
{
    private MapZoomRange(double minimum, double maximum)
    {
        Minimum = minimum;
        Maximum = maximum;
    }

    internal static MapZoomRange Physical { get; } = new(0, TileId.MaxZoomLevel);

    internal double Minimum { get; }
    internal double Maximum { get; }

    /// <summary>
    /// The only normalization of a requested range. Both values must already be
    /// finite and inside the physical range; an inverted request is corrected by
    /// raising the effective maximum to the minimum.
    /// </summary>
    internal static MapZoomRange Normalize(double minimum, double maximum)
    {
        if (!IsPhysical(minimum))
            throw new ArgumentOutOfRangeException(nameof(minimum), minimum, "The minimum zoom is outside the physical range.");
        if (!IsPhysical(maximum))
            throw new ArgumentOutOfRangeException(nameof(maximum), maximum, "The maximum zoom is outside the physical range.");
        return new MapZoomRange(minimum, Math.Max(minimum, maximum));
    }

    internal static bool IsPhysical(double zoom) =>
        double.IsFinite(zoom) && zoom >= 0 && zoom <= TileId.MaxZoomLevel;

    internal double Clamp(double zoom) => Math.Clamp(zoom, Minimum, Maximum);

    internal bool Contains(double zoom) => zoom >= Minimum && zoom <= Maximum;
}
