namespace Mosaica.UI.Avalonia;

// Stage 3 starts with the previously device-checked outer-ring capacities.
// These bound distinct resources, not process memory. S5 will set measured limits.
internal static class RetainedTileCachePolicy
{
    internal const int MaxOffscreenReadyTiles = 64;
    internal static readonly TimeSpan OffscreenReadyLifetime = TimeSpan.FromSeconds(30);
    internal const long TileImageBytes = 8L * 1024 * 1024 * 1024;
    internal const long SceneProtectionBytes = 16L * 1024 * 1024 * 1024;
}
