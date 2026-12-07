using Mosaica.Core;

namespace Mosaica.UI.Avalonia;

/// <summary>Describes one committed MapControl camera transaction.</summary>
internal sealed class LegacyMapCameraChangedEventArgs : EventArgs
{
    internal LegacyMapCameraChangedEventArgs(
        LngLat oldCenter,
        double oldZoom,
        LngLat newCenter,
        double newZoom)
    {
        OldCenter = oldCenter;
        OldZoom = oldZoom;
        NewCenter = newCenter;
        NewZoom = newZoom;
        OldCamera = new CameraState(WebMercator.Project(oldCenter), oldZoom, 0, Insets.Zero);
        NewCamera = new CameraState(WebMercator.Project(newCenter), newZoom, 0, Insets.Zero);
    }

    public LngLat OldCenter { get; }
    public double OldZoom { get; }
    public LngLat NewCenter { get; }
    public double NewZoom { get; }
    internal CameraState OldCamera { get; }
    internal CameraState NewCamera { get; }

    internal LngLat PreviousCenter => OldCenter;
    internal double PreviousZoom => OldZoom;
}
