namespace Mosaica.Core;

/// <summary>
/// Screen dimensions and DPI scale.
/// </summary>
/// <remarks>
/// <para>
/// Resize and DPI changes affect only these metrics.
/// Separating them from <see cref="CameraState"/> makes it explicit
/// that changing the display does not move the camera
///  (see <see cref="ViewportSnapshot.WithMetrics"/>).
/// </para>
/// <para>
/// Derive physical size from <see cref="LogicalSize"/>
/// to distinguish logical from physical pixels.
/// </para>
/// <para>
/// A reference type avoids a default struct with a zero device scale,
/// which would violate the positive scale invariant.
/// </para>
/// </remarks>
internal sealed record ViewportMetrics
{
    /// <summary>Screen size in logical pixels.</summary>
    public SizeD LogicalSize { get; }

    /// <summary>Finite positive DPI scale.</summary>
    public double DeviceScale { get; }

    /// <summary>
    /// Physical pixel size: <see cref="LogicalSize"/> × <see cref="DeviceScale"/>.
    /// </summary>
    /// <remarks>Compute at construction so the getter cannot unexpectedly throw.</remarks>
    public SizeD PhysicalSize { get; }

    /// <summary>
    /// Creates viewport metrics.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Device scale is NaN or infinite.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Device scale is not positive,
    /// or the physical size exceeds the range of a double.
    /// </exception>
    public ViewportMetrics(SizeD logicalSize, double deviceScale)
    {
        if (!double.IsFinite(deviceScale))
        {
            throw new ArgumentException(
                $"Device scale must be finite, but was {deviceScale}.", nameof(deviceScale));
        }

        if (deviceScale <= 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(deviceScale), deviceScale, "Device scale must be greater than zero.");
        }

        var physicalWidth = logicalSize.Width * deviceScale;
        var physicalHeight = logicalSize.Height * deviceScale;

        // The product can overflow even with finite factors.
        if (!double.IsFinite(physicalWidth) || !double.IsFinite(physicalHeight))
        {
            throw new ArgumentOutOfRangeException(
                nameof(deviceScale), deviceScale,
                "The physical size overflows the range of double.");
        }

        LogicalSize = logicalSize;
        DeviceScale = deviceScale;
        PhysicalSize = new SizeD(physicalWidth, physicalHeight);
    }
}
