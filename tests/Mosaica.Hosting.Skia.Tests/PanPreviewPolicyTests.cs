using Mosaica.Core;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class PanPreviewPolicyTests
{
    // The adapters have already admitted the candidate, and the old image leaves an exposed strip.
    [Theory]
    [InlineData(false, "None", 80, "FillBlank")]
    [InlineData(true, "None", 80, "KeepPrevious")]
    [InlineData(false, "Center", 80, "KeepPrevious")]
    [InlineData(false, "Zoom", 80, "KeepPrevious")]
    [InlineData(false, "Width", 80, "KeepPrevious")]
    [InlineData(false, "Scale", 80, "KeepPrevious")]
    // Only Avalonia can supply a different bearing or padding.
    [InlineData(false, "Bearing", 80, "KeepPrevious")]
    [InlineData(false, "Padding", 80, "KeepPrevious")]
    [InlineData(false, "None", 99.99999999999999, "FillBlank")]
    [InlineData(false, "None", 100, "Replace")]
    [InlineData(true, "None", 100, "Replace")]
    [InlineData(false, "MissingImage", 80, "Replace")]
    public void MatchesPriorPartialFrameDecisions(bool moving, string difference, double oldLeft, string expected)
    {
        var current = Viewport(new WorldXY(0, 0), 10, 100, 1, 0, Insets.Zero);
        var candidateCenter = difference == "Center" ? new WorldXY(1, 0) : current.Camera.CenterWorld;
        var previous = Viewport(current.Camera.CenterWorld, difference == "Zoom" ? 9 : 10,
            difference == "Width" ? 101 : 100, difference == "Scale" ? 2 : 1,
            difference == "Bearing" ? 1 : 0, difference == "Padding" ? new Insets(1, 0, 0, 0) : Insets.Zero);
        var previousUsable = difference != "MissingImage"
            && PanImagePlacement.OverlapsViewport(oldLeft, 0, 100, 100, current.Metrics.LogicalSize);
        var atRequestedCenter = candidateCenter == current.Camera.CenterWorld;

        var action = PanPreviewPolicy.ChoosePartial(previousUsable, moving,
            atRequestedCenter && PanPreviewPolicy.CanCompositeProgress(previous, current));

        Assert.Equal(expected, action.ToString());
    }

    private static ViewportSnapshot Viewport(WorldXY center, double zoom, double width, double scale,
        double bearing, Insets padding) =>
        new(new CameraState(center, zoom, bearing, padding), new ViewportMetrics(new SizeD(width, 100), scale));
}
