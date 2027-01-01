using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Hosting.Skia;

internal static class MapHitGeometry
{
    internal static bool Contains(SKRect clip, double x, double y) => x >= clip.Left && x < clip.Right && y >= clip.Top && y < clip.Bottom;
    internal static LngLat Location(ViewportSnapshot viewport, double x, double y) =>
        WebMercator.Unproject(new ScreenProjector(viewport).Unproject(new ScreenPoint(x, y)));

    internal static IReadOnlyList<MapOverlay> HitTest(IReadOnlyList<DrawnOverlay> drawn, SKRect clip,
        double x, double y, double tolerance)
    {
        if (!Contains(clip, x, y)) return Array.Empty<MapOverlay>();
        var hits = new List<MapOverlay>();
        for (int i = drawn.Count - 1; i >= 0; i--)
            if (drawn[i].Hits((float)x, (float)y, tolerance, clip)) hits.Add(drawn[i].Item.Source);
        return hits.Count == 0 ? Array.Empty<MapOverlay>() : hits.AsReadOnly();
    }

    internal static IReadOnlyList<MapOverlay> HitTestTransformed(IReadOnlyList<DrawnOverlay> drawn, SKRect imageClip,
        SKRect screenClip, double scale, double offsetX, double offsetY, double x, double y, double tolerance)
    {
        if (!Contains(screenClip, x, y) || !(scale > 0) || !double.IsFinite(scale))
            return Array.Empty<MapOverlay>();

        var visible = new SKRect(
            (float)((screenClip.Left - offsetX) / scale), (float)((screenClip.Top - offsetY) / scale),
            (float)((screenClip.Right - offsetX) / scale), (float)((screenClip.Bottom - offsetY) / scale));
        if (!imageClip.IntersectsWith(visible)) return Array.Empty<MapOverlay>();
        imageClip.Intersect(visible);

        return HitTest(drawn, imageClip, (x - offsetX) / scale, (y - offsetY) / scale, tolerance / scale);
    }
}
