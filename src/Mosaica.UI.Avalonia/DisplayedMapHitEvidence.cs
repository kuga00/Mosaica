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
    internal bool Contains(double x, double y) => x >= Clip.Left && x < Clip.Right && y >= Clip.Top && y < Clip.Bottom;
    internal LngLat Location(double x, double y) =>
        WebMercator.Unproject(new ScreenProjector(Viewport).Unproject(new ScreenPoint(x, y)));

    internal IReadOnlyList<MapOverlay> HitTest(double x, double y, double tolerance)
    {
        if (!Contains(x, y)) return Array.Empty<MapOverlay>();
        var hits = new List<MapOverlay>();
        for (int i = Drawn.Count - 1; i >= 0; i--)
            if (Drawn[i].Hits((float)x, (float)y, tolerance, Clip)) hits.Add(Drawn[i].Item.Source);
        return hits.Count == 0 ? Array.Empty<MapOverlay>() : hits.AsReadOnly();
    }
}
