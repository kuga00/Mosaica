using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia;

/// <summary>Chooses a bounded, presentation-only viewport around the public viewport.</summary>
internal static class PanBufferViewport
{
    private const double MarginFraction = 0.25;
    private const double MaxPhysicalPixels = 16_000_000;
    private const int TileMultiplier = 3;

    internal static ViewportSnapshot Create(MapSnapshot snapshot, bool outerTileRing = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Create(snapshot.Camera, snapshot.Viewport, snapshot.Content, outerTileRing);
    }

    internal static ViewportSnapshot Create(MapCamera camera, MapViewport viewport, MapContent? content,
        bool outerTileRing = false)
    {
        var visible = CreateViewport(camera, viewport);
        if (outerTileRing && content is not null && viewport.Width > 0 && viewport.Height > 0)
        {
            if (content.Sources.Count == 0) return visible;
            var margin = content.Sources.Max(source => 512 * Math.Pow(2,
                camera.Zoom - source.Source.Descriptor.Pyramid.SelectDataZoom(camera.Zoom)));
            var width = viewport.Width + 2 * margin;
            var height = viewport.Height + 2 * margin;
            var pixels = Math.Ceiling(width * viewport.DeviceScale) * Math.Ceiling(height * viewport.DeviceScale);
            if (!double.IsFinite(pixels) || pixels > MaxPhysicalPixels)
                throw new ArgumentOutOfRangeException(nameof(viewport), "Outer tile ring exceeds 16 million physical pixels.");
            return new ViewportSnapshot(visible.Camera,
                new ViewportMetrics(new SizeD(width, height), viewport.DeviceScale));
        }
        if (content is null || viewport.Width < 256 || viewport.Height < 256)
            return visible;

        var baseline = content.Sources.Select(source => TileCoverage.ComputeNorthUp(
            visible.Camera.CenterWorld,
            visible.Camera.Zoom,
            visible.Metrics,
            source.Source.Descriptor.Pyramid).Count).ToArray();

        foreach (var fraction in new[] { MarginFraction, MarginFraction / 2, MarginFraction / 4 })
        {
            var width = viewport.Width * (1 + 2 * fraction);
            var height = viewport.Height * (1 + 2 * fraction);
            var physicalPixels = width * height * viewport.DeviceScale * viewport.DeviceScale;
            if (!double.IsFinite(physicalPixels) || physicalPixels > MaxPhysicalPixels)
                continue;

            var buffered = new ViewportSnapshot(
                visible.Camera,
                new ViewportMetrics(new SizeD(width, height), viewport.DeviceScale));
            var withinTileBudget = true;
            for (var i = 0; i < baseline.Length; i++)
            {
                var source = content.Sources[i];
                try
                {
                    var count = TileCoverage.ComputeNorthUp(
                        buffered.Camera.CenterWorld,
                        buffered.Camera.Zoom,
                        buffered.Metrics,
                        source.Source.Descriptor.Pyramid).Count;
                    if (count > Math.Max(1, baseline[i]) * TileMultiplier)
                    {
                        withinTileBudget = false;
                        break;
                    }
                }
                catch (ArgumentException)
                {
                    withinTileBudget = false;
                    break;
                }
            }
            if (withinTileBudget) return buffered;
        }
        return visible;
    }

    private static ViewportSnapshot CreateViewport(MapCamera camera, MapViewport viewport) =>
        new(
            new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale));
}
