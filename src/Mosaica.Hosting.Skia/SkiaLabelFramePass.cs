using Mosaica.Rendering;
using Mosaica.Rendering.Skia;

namespace Mosaica.Hosting.Skia;

/// <summary>
/// UI-independent composition of the existing point-label planner and Skia
/// label renderer.  The pass is owned by one runtime binding generation and
/// is used only while a frame-build permit is held.
/// </summary>
internal sealed class SkiaLabelFramePass
{
    internal SkiaLabelFramePass(SymbolPreparationRuntime runtime, SkiaTileRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(renderer);
        Planner = new PointTextLabelFramePlanner<SkiaPreparedTile>(
            new PointLabelCandidatePlanner(runtime),
            static tile => tile.PreparedSymbols);
        Renderer = renderer;
        Runtime = runtime;
    }

    internal PointTextLabelFramePlanner<SkiaPreparedTile> Planner { get; }
    internal SkiaTileRenderer Renderer { get; }
    internal SymbolPreparationRuntime Runtime { get; }
}
