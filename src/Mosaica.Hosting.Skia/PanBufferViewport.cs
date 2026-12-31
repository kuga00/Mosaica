using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.Hosting.Skia;

/// <summary>Buffer local tiles within image and coverage limits; never prefetch network margins.</summary>
internal static class PanBufferViewport
{
    internal const int MarginLogicalPixels = 500;

    // Use the reference visible viewport at the destination's logical size. A buffered
    // reference can reach the threshold at rest. For an image-based reference, as in
    // Avalonia, pass the Translation offset to the four-argument overload.
    internal static bool ReachedThreshold(ViewportSnapshot reference, ViewportSnapshot destination, SizeD image)
    {
        var (_, x, y) = PanImagePlacement.Scaled(reference, destination);
        return ReachedThreshold(image, destination.Metrics.LogicalSize, x, y);
    }

    internal static bool ReachedThreshold(SizeD image, SizeD visible, double offsetX, double offsetY)
        => TryGetMargins(image, visible, out var margins) && ReachedHalfMargin(margins, offsetX, offsetY);

    internal static bool ShouldRequestWhileMoving(ViewportSnapshot reference, ViewportSnapshot destination, SizeD image)
    {
        if (!TryGetMargins(image, destination.Metrics.LogicalSize, out var margins)) return true;
        var (_, x, y) = PanImagePlacement.Scaled(reference, destination);
        return ReachedHalfMargin(margins, x, y);
    }

    internal static bool ShouldRequestWhileMoving(SizeD image, SizeD visible, double offsetX, double offsetY)
        => !TryGetMargins(image, visible, out var margins) || ReachedHalfMargin(margins, offsetX, offsetY);

    private static bool TryGetMargins(SizeD image, SizeD visible, out (double X, double Y) margins)
    {
        margins = ((image.Width - visible.Width) / 2, (image.Height - visible.Height) / 2);
        return margins.X > 0 && margins.Y > 0;
    }

    private static bool ReachedHalfMargin((double X, double Y) margins, double offsetX, double offsetY)
        => Math.Abs(offsetX) >= margins.X / 2 || Math.Abs(offsetY) >= margins.Y / 2;

    internal static LngLat PredictInertiaCenter(
        ViewportSnapshot basis, MapPanInertia motion, TimeSpan elapsed, TimeSpan? bufferDuration)
    {
        var lookAhead = bufferDuration ?? TimeSpan.FromMilliseconds(200);
        var displacement = motion.At(elapsed + lookAhead);
        return MapInputInteraction.DragCenter(basis, default, displacement, subtractBeforeAdding: false);
    }

    internal static ViewportSnapshot Create(MapSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Create(snapshot.Camera, snapshot.Viewport, snapshot.Content);
    }

    internal static ViewportSnapshot Create(MapCamera camera, MapViewport viewport, MapContent? content)
    {
        var visible = new ViewportSnapshot(
            new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale));
        if (content is null || content.HasNetworkTileSource || content.Sources.Count == 0 || visible.Metrics.LogicalSize.IsEmpty)
            return visible;
        if (!FitsImageBudget(viewport.Width, viewport.Height, viewport.DeviceScale)) return visible;
        for (var i = 0; i < content.Sources.Count; i++)
        {
            try
            {
                _ = TileCoverage.ComputeNorthUp(visible.Camera.CenterWorld, camera.Zoom,
                    visible.Metrics, content.Sources[i].Source.Descriptor.Pyramid);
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
            for (var i = 0; i < content.Sources.Count; i++)
            {
                try
                {
                    _ = TileCoverage.ComputeNorthUp(visible.Camera.CenterWorld, camera.Zoom,
                        candidate.Metrics, content.Sources[i].Source.Descriptor.Pyramid);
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
        RetainedImageLimits.TryCountPixels(width, height, scale, out var pixels)
        && pixels <= RetainedImageLimits.MaxImagePixels;
}
