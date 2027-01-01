using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia;

internal sealed class DisplayedHitTicket(long epoch, bool supported, bool supportsVisualPlacement = false)
{
    private PresentationPacket? _packet;
    internal long Epoch => epoch;
    internal void Bind(PresentationPacket packet) => _packet = packet;
    internal bool Supports(PresentationPacket packet) => supported && ReferenceEquals(_packet, packet);
    // Visual evidence must not change which packets are sent or deduplicated.
    internal bool CanCapture(PresentationPacket packet) => (supported || supportsVisualPlacement)
        && ReferenceEquals(_packet, packet);
}

internal sealed record DisplayedMapHitEvidence(long Epoch, PresentationStamp Stamp, ViewportSnapshot Viewport,
    SKRect Clip, IReadOnlyList<DrawnOverlay> Drawn)
{
    internal WheelOverlayTransform? OverlayTransform { get; init; }
    internal DisplayedRasterLocation? RasterLocation { get; init; }
    internal bool Contains(double x, double y) => MapHitGeometry.Contains(Clip, x, y);
    internal LngLat Location(double x, double y) =>
        RasterLocation?.Location(x, y) ?? MapHitGeometry.Location(Viewport, x, y);
    internal IReadOnlyList<MapOverlay> HitTest(double x, double y, double tolerance) =>
        OverlayTransform is { } transform
            ? MapHitGeometry.HitTestTransformed(Drawn, Clip, transform.ScaleX, transform.ScaleY,
                transform.X, transform.Y, x, y, tolerance)
            : MapHitGeometry.HitTest(Drawn, Clip, x, y, tolerance);
}

// Invert the drawn SKRects before converting physical raster pixels to logical coordinates.
internal readonly record struct DisplayedRasterLocation(ViewportSnapshot RasterViewport, SKRect Source, SKRect Destination)
{
    internal LngLat Location(double x, double y)
    {
        var dpi = RasterViewport.Metrics.DeviceScale;
        return MapHitGeometry.Location(RasterViewport,
            (Source.Left + (x - Destination.Left) * Source.Width / Destination.Width) / dpi,
            (Source.Top + (y - Destination.Top) * Source.Height / Destination.Height) / dpi);
    }
}
