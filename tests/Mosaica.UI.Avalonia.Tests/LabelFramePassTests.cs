using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using System.Reflection;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class LabelFramePassTests
{
    [Fact]
    public void SkiaRendererRejectsMissingFrameWithoutRetainingPlan()
    {
        var renderer = new SkiaTileRenderer();
        var plan = new ResolvedLabelFramePlan<SkiaPreparedTile>(
            Array.Empty<LabelPlacementResult>(),
            Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
        Assert.Throws<ArgumentNullException>(() => renderer.DrawLabels(null!, plan));
        Assert.False(plan.IsDisposed);
        plan.Dispose();
    }
}
