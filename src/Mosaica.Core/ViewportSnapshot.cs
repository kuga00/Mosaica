namespace Mosaica.Core;

/// <summary>
/// Camera and screen metrics at a particular instant.
/// </summary>
/// <remarks>
/// <para>
/// Use <see cref="WithMetrics"/> for resizing and DPI changes.
/// Replacing metrics while retaining the camera changes the visible area
/// without changing the map scale.
/// </para>
/// <para>
/// Do not use Viewbox, Stretch or similar content-fitting mechanisms.
/// They change scale with window size while keeping the visible area fixed,
/// the opposite of the intended map behavior.
/// </para>
/// <para>
/// This camera represents desired state before CameraConstraints.
/// Constraints such as maxBounds may adjust it later.
/// </para>
/// </remarks>
internal sealed record ViewportSnapshot
{
    /// <summary>View center, scale and orientation.</summary>
    public CameraState Camera { get; }

    /// <summary>Visible pixel dimensions and scale.</summary>
    public ViewportMetrics Metrics { get; }

    /// <summary>
    /// Creates a viewport.
    /// </summary>
    /// <exception cref="ArgumentNullException">The metrics are null.</exception>
    public ViewportSnapshot(CameraState camera, ViewportMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);

        Camera = camera;
        Metrics = metrics;
    }

    /// <summary>
    /// Returns a new viewport with updated metrics and the same camera.
    /// </summary>
    /// <remarks>
    /// Single entry point for atomic size and DPI updates.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The metrics are null.</exception>
    public ViewportSnapshot WithMetrics(ViewportMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);

        return new ViewportSnapshot(Camera, metrics);
    }
}
