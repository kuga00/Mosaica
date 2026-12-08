using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.Control.WpfProbe;

internal static class PublicControlProbe
{
    // Compile-only check for a framework client receiving an already-owned model.
    // The WPF RuntimeHarness separately exercises real construction and lifetime.
    internal static MapCamera ExercisePublicModel(MapModel model)
    {
        var previous = model.Camera;
        model.SetCamera(new MapCamera(new LngLat(12.5, 34.5), 4.75));
        _ = model.LoadState;
        _ = model.LoadFailures;
        return previous;
    }
}
