using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia;

/// <summary>Fixed logical-pixel margins, reduced only to fit image and source coverage budgets.</summary>
internal static class PanBufferViewport
{
    internal const int MarginLogicalPixels = 500;
    private const int TileMultiplier = 3;

    internal static ViewportSnapshot Create(MapSnapshot snapshot, bool outerTileRing = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Create(snapshot.Camera, snapshot.Viewport, snapshot.Content, outerTileRing);
    }

    internal static ViewportSnapshot Create(MapCamera camera, MapViewport viewport, MapContent? content,
        bool outerTileRing = false)
    {
        // The flag still controls cache policy at its callers, not this common margin rule.
        var visible = new ViewportSnapshot(
            new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale));
        if (content is null || content.Sources.Count == 0 || visible.Metrics.LogicalSize.IsEmpty)
            return visible;
        if (!FitsImageBudget(viewport.Width, viewport.Height, viewport.DeviceScale)) return visible;
        var baseline = new int[content.Sources.Count];
        for (var i = 0; i < baseline.Length; i++)
        {
            try
            {
                baseline[i] = TileCoverage.ComputeNorthUp(visible.Camera.CenterWorld, camera.Zoom,
                    visible.Metrics, content.Sources[i].Source.Descriptor.Pyramid).Count;
            }
            catch (ArgumentException error) when (IsCoverageLimit(error)) { return visible; }
        }
        ViewportSnapshot At(int margin) => new(visible.Camera, new ViewportMetrics(
            new SizeD(viewport.Width + 2 * margin, viewport.Height + 2 * margin), viewport.DeviceScale));
        bool Fits(int margin)
        {
            var width = viewport.Width + 2 * margin;
            var height = viewport.Height + 2 * margin;
            if (!FitsImageBudget(width, height, viewport.DeviceScale)) return false;
            var candidate = At(margin);
            for (var i = 0; i < baseline.Length; i++)
            {
                try
                {
                    var count = TileCoverage.ComputeNorthUp(visible.Camera.CenterWorld, camera.Zoom,
                        candidate.Metrics, content.Sources[i].Source.Descriptor.Pyramid).Count;
                    if (count > Math.Max(1, baseline[i]) * (long)TileMultiplier) return false;
                }
                catch (ArgumentException error) when (IsCoverageLimit(error)) { return false; }
            }
            return true;
        }
        if (Fits(MarginLogicalPixels)) return At(MarginLogicalPixels);
        var low = 0;
        var high = MarginLogicalPixels;
        while (low + 1 < high)
        {
            var middle = low + (high - low) / 2;
            if (Fits(middle)) low = middle;
            else high = middle;
        }
        return low == 0 ? visible : At(low);
    }

    // TileCoverage has no dedicated capacity exception. Match only that error, not input failures.
    private static bool IsCoverageLimit(ArgumentException error)
        => error.GetType() == typeof(ArgumentException) && error.ParamName is null
            && error.Message.StartsWith("The requested coverage needs more than ", StringComparison.Ordinal);

    private static bool FitsImageBudget(double width, double height, double scale) =>
        RetainedImageBudget.TryCountPixels(width, height, scale, out var pixels)
        && pixels <= RetainedImageBudget.MaxImagePixels;
}
