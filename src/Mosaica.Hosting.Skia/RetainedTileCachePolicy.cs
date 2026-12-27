namespace Mosaica.Hosting.Skia;

// S5 allows headroom above S4's measured 292 MB image-cache peak (150% DPI, 1280x800).
// These bound distinct resources, not process memory.
internal static class RetainedTileCachePolicy
{
    internal const int MaxOffscreenReadyTiles = 144;
    internal const long TileImageBytes = 1L * 1024 * 1024 * 1024;
    internal const long SceneProtectionBytes = 1L * 1024 * 1024 * 1024;
}
