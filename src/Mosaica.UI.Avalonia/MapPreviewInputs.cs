using Mosaica.Control;

namespace Mosaica.UI.Avalonia;

internal static class MapPreviewInputs
{
    internal static bool SameMapPreviewInputs(this MapSnapshot basis, MapSnapshot current) =>
        basis.Viewport == current.Viewport && ReferenceEquals(basis.Content, current.Content)
        && basis.VisibleSourceIds.SequenceEqual(current.VisibleSourceIds);

    internal static bool SameMapPosition(this MapSnapshot basis, MapSnapshot current) =>
        basis.IsRunning == current.IsRunning && basis.Camera == current.Camera
        && basis.ZoomRange == current.ZoomRange && basis.SameMapPreviewInputs(current);
}
