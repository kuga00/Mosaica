namespace Mosaica.Core;

/// <summary>
/// The center, scale and orientation of the view.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ViewportMetrics"/> holds the screen dimensions separately.
/// Resizing or changing DPI therefore leaves the camera unchanged
/// as expressed by <see cref="ViewportSnapshot.WithMetrics"/>.
/// </para>
/// <para>
/// Label fades, frame times and asynchronous generation numbers
/// belong to the rendering context, not the camera.
/// </para>
/// </remarks>
internal readonly struct CameraState : IEquatable<CameraState>
{
    /// <summary>
    /// Map center, always represented internally as <see cref="WorldXY"/>.
    /// </summary>
    /// <remarks>Convert geographic coordinates at the public API boundary using <see cref="WebMercator"/>.</remarks>
    public WorldXY CenterWorld { get; }

    /// <summary>
    /// Continuous zoom level.
    /// </summary>
    /// <remarks>
    /// Never quantized or clamped here. Integer zoom selection belongs to
    /// <see cref="TilePyramidSpec.SelectDataZoom"/>.
    /// The camera retains fractional values for smooth zooming.
    /// </remarks>
    public double Zoom { get; }

    /// <summary>
    /// Bearing in degrees, clockwise positive, with north up at zero.
    /// </summary>
    /// <remarks>
    /// Normalized to <c>[-180, 180)</c> on construction: 360 becomes 0 and 180 becomes -180.
    /// </remarks>
    public double BearingDegrees { get; }

    /// <summary>Insets of the usable viewport in logical pixels.</summary>
    /// <remarks>
    /// Check that combined insets fit the screen when pairing the camera
    /// with <see cref="ViewportMetrics"/>.
    /// The camera alone cannot establish this.
    /// </remarks>
    public Insets PaddingLogical { get; }

    /// <summary>
    /// Creates a camera state.
    /// </summary>
    /// <param name="centerWorld">Map center with two finite coordinates.</param>
    /// <param name="zoom">Finite zoom level.</param>
    /// <param name="bearingDegrees">
    /// Any finite bearing in degrees, stored in <c>[-180, 180)</c>.
    /// </param>
    /// <param name="paddingLogical">Insets of the usable viewport.</param>
    /// <exception cref="ArgumentException">A value is NaN or infinite.</exception>
    public CameraState(
        WorldXY centerWorld,
        double zoom,
        double bearingDegrees,
        Insets paddingLogical)
    {
        RequireFinite(centerWorld.X, nameof(centerWorld), "X");
        RequireFinite(centerWorld.Y, nameof(centerWorld), "Y");
        RequireFinite(zoom, nameof(zoom), null);
        RequireFinite(bearingDegrees, nameof(bearingDegrees), null);

        CenterWorld = centerWorld;
        Zoom = zoom;
        BearingDegrees = NormalizeBearing(bearingDegrees);
        PaddingLogical = paddingLogical;
    }

    /// <summary>
    /// Normalizes bearing to <c>[-180, 180)</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Canonicalize negative zero to positive zero. They compare and hash alike,
    /// but a single representation keeps serialization and logs stable.
    /// </para>
    /// <para>
    /// The constructor already rejected nonfinite values. Keep this private
    /// so callers cannot bypass validation and get NaN.
    /// </para>
    /// </remarks>
    private static double NormalizeBearing(double bearingDegrees)
    {
        var normalized = bearingDegrees % 360.0;

        if (normalized >= 180.0)
        {
            normalized -= 360.0;
        }
        else if (normalized < -180.0)
        {
            normalized += 360.0;
        }

        // Convert negative zero to positive zero.
        return normalized == 0.0 ? 0.0 : normalized;
    }

    private static void RequireFinite(double value, string paramName, string? component)
    {
        if (!double.IsFinite(value))
        {
            var label = component is null ? "Value" : component;
            throw new ArgumentException(
                $"{label} must be finite, but was {value}.", paramName);
        }
    }

    /// <inheritdoc />
    public bool Equals(CameraState other) =>
        CenterWorld.Equals(other.CenterWorld) &&
        Zoom.Equals(other.Zoom) &&
        BearingDegrees.Equals(other.BearingDegrees) &&
        PaddingLogical.Equals(other.PaddingLogical);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is CameraState other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(CenterWorld, Zoom, BearingDegrees, PaddingLogical);

    /// <inheritdoc />
    public override string ToString() =>
        $"center=({CenterWorld.X}, {CenterWorld.Y}) zoom={Zoom} bearing={BearingDegrees}";

    public static bool operator ==(CameraState left, CameraState right) => left.Equals(right);

    public static bool operator !=(CameraState left, CameraState right) => !left.Equals(right);
}
