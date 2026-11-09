using Mosaica.Core;

namespace Mosaica.Rendering.Tests;

public sealed class LineLabelTileSliceTests
{
    [Theory]
    [InlineData(14.5, 14)]
    [InlineData(15.2, 15)]
    [InlineData(16, 16)]
    [InlineData(18.9, 18)]
    [InlineData(19.5, 18)]
    public void LayoutZoomCapsAtMapLibreDefaultSplitLimit(double zoom, int expected) =>
        Assert.Equal(expected, LineLabelTileSlice.LayoutZoom(zoom, 14));

    [Fact]
    public void SliceScalesOffsetsAndKeepsUnroundedBufferedIntersections()
    {
        // Parent0 -> child(1,0), scale2, offsetX4096: x1900->-296,
        // x2300->504. Buffer clips at-128; t168/800=.21, y200+6*.21=201.26.
        var sliced = LineLabelTileSlice.Slice(
            [[new(1900,100), new(2300,103)]], 4096, new(0,0,0), new(1,1,0));
        var line = Assert.Single(sliced);
        Assert.Equal(-128, line[0].X, 8);
        Assert.Equal(201.26, line[0].Y, 8);
        Assert.Equal(new TileLocalPoint(504,206), line[1]);
        // load_geometry rounds only after clipping: multiply by8192/4096=2.
        Assert.Equal(403, TileLineAnchors.Round(line[0].Y * 2));
    }

    [Fact]
    public void BufferExitAndReentrySplitPartsAndOutsideFeatureDisappears()
    {
        // Scale2: middle vertexx5000 exceeds upper buffer4224. On return
        // a new line part is required, even when the same point is crossed.
        var parts = LineLabelTileSlice.Slice(
            [[new(1000,1000), new(2500,1000), new(1000,1500)]],4096,new(0,0,0),new(1,0,0));
        Assert.Equal(2, parts.Count);
        Assert.Equal(4224, parts[0][^1].X);
        Assert.Equal(4224, parts[1][0].X);
        Assert.Empty(LineLabelTileSlice.Slice(
            [[new(2500,2500),new(2600,2600)]],4096,new(0,0,0),new(1,0,0)));
    }
}
