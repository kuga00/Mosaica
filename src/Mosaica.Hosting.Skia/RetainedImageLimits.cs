namespace Mosaica.Hosting.Skia;

internal static class RetainedImageLimits
{
    internal const long MaxImagePixels = 24_000_000;

    internal static bool TryCountPixels(double width, double height, double scale, out long pixels)
    {
        pixels = 0;
        var w = Math.Ceiling(width * scale);
        var h = Math.Ceiling(height * scale);
        if (!double.IsFinite(w) || !double.IsFinite(h) || scale <= 0
            || w < 1 || h < 1 || w > int.MaxValue || h > int.MaxValue) return false;
        pixels = checked((long)w * (long)h);
        return true;
    }
}
