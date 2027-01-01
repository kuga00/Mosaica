using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.UI.Avalonia;

internal sealed class DisplayedHitTicket(long epoch, bool supported)
{
    private PresentationPacket? _packet;
    internal long Epoch => epoch;
    internal void Bind(PresentationPacket packet) => _packet = packet;
    internal bool Supports(PresentationPacket packet) => supported && ReferenceEquals(_packet, packet);
}

internal sealed record DisplayedMapHitEvidence(long Epoch, PresentationStamp Stamp, ViewportSnapshot Viewport,
    SKRect Clip, IReadOnlyList<DrawnOverlay> Drawn)
{
    internal long DeliveryEpoch { get; init; }
    internal bool Contains(double x, double y) => MapHitGeometry.Contains(Clip, x, y);
    internal LngLat Location(double x, double y) => MapHitGeometry.Location(Viewport, x, y);
    internal IReadOnlyList<MapOverlay> HitTest(double x, double y, double tolerance) =>
        MapHitGeometry.HitTest(Drawn, Clip, x, y, tolerance);
}
