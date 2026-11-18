using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class TileSubregionRasterTests
{
    [Fact]
    public void ScratchReusesOneSurfaceAndCopiesIndependentPixelsAfterClearing()
    {
        var a = new TileSubregionLayout(17,14,1,2,5);
        var b = new TileSubregionLayout(17,14,1,3,5);
        using var prepared = Prepare(a);
        using var scratch = new TileSubregionScratch();
        var allocations = 0;
        SKSurface? allocated = null;
        var hooks = new SkiaTileRasterTestHooks { CreateSurface = info => { allocations++; return allocated=SKSurface.Create(info); } };
        var renderer = new SkiaTileRenderer();
        using var first = SkiaTileLayerRaster.CreateSubregionGroup(renderer,prepared,Placement,[1],a,SKColorType.Rgba8888,hooks:hooks,scratch:scratch);
        Assert.NotNull(allocated);
        Assert.Equal(SKMatrix.Identity,allocated.Canvas.TotalMatrix);
        Assert.Equal(1,allocated.Canvas.SaveCount);
        Assert.Equal(new SKRectI(0,0,a.PixelWidth+64,a.PixelHeight+64),allocated.Canvas.DeviceClipBounds);
        using var firstPixels = first.PeekPixels();
        var before = firstPixels.GetPixelSpan().ToArray();
        Assert.Contains(before, b => b != 0);
        using var next = SkiaTileLayerRaster.CreateSubregionGroup(renderer,prepared,Placement,[1],b,SKColorType.Rgba8888,hooks:hooks,scratch:scratch);
        Assert.Equal(SKMatrix.Identity,allocated.Canvas.TotalMatrix);
        Assert.Equal(1,allocated.Canvas.SaveCount);
        using var nextPixels = next.PeekPixels();
        Assert.Equal(1, allocations);
        Assert.Equal(0, nextPixels.GetPixelSpan()[(next.Height / 2) * nextPixels.RowBytes + (next.Width - 6)*4+3]);
        Assert.Equal(before, firstPixels.GetPixelSpan().ToArray());
        using var fresh = SkiaTileLayerRaster.CreateSubregionGroup(renderer,prepared,Placement,[1],b,SKColorType.Rgba8888);
        using var freshPixels = fresh.PeekPixels();
        using var recapturedFirst = first.PeekPixels();
        Assert.Equal(freshPixels.GetPixelSpan().ToArray(),nextPixels.GetPixelSpan().ToArray());
        Assert.Equal(before,recapturedFirst.GetPixelSpan().ToArray());
    }

    [Fact]
    public void ScratchLimitsIncludeBothSidesAndDoNotClipTheRequest()
    {
        var valid = TileSubregionScratch.Measure(3936,3936,32,SKColorType.Rgba8888);
        Assert.Equal(4000,valid.Width);
        Assert.Equal(4000,valid.Height);
        Assert.Throws<InvalidOperationException>(() => TileSubregionScratch.Measure(3937,3936,32,SKColorType.Rgba8888));
        Assert.Throws<InvalidOperationException>(() => TileSubregionScratch.Measure(int.MaxValue,int.MaxValue,int.MaxValue,SKColorType.Rgba8888));
        Assert.Throws<InvalidOperationException>(() => TileSubregionScratch.MeasurePadding(double.PositiveInfinity,2));
        Assert.Throws<InvalidOperationException>(() => TileSubregionScratch.MeasurePadding(double.MaxValue,2));
    }

    private static readonly TileId Tile = new(14, 8192, 8192);
    private static readonly TilePlacement Placement = new(Tile, 0);

    [Theory]
    [InlineData(15.25, 1)]
    [InlineData(15.25, 1.5)]
    [InlineData(17, 1)]
    [InlineData(17, 1.5)]
    [InlineData(17, 1.25)]
    [InlineData(17, 1.75)]
    [InlineData(17, 2)]
    public void FixedGridUsesIndependentSharedEdgesAndBoundedBacking(double zoom, double dpi)
    {
        var divisions = 1 << ((int)Math.Floor(zoom) - 14);
        var p = 512 * Math.Pow(2, zoom - Math.Floor(zoom)) * dpi;
        var coordinates = new List<(int Column, int Row)> { (0, 0), (divisions - 1, divisions - 1), (0, divisions - 1) };
        if (divisions >= 8) coordinates.Add((2, 5));
        foreach (var (column, row) in coordinates)
        {
            var layout = new TileSubregionLayout(zoom, 14, dpi, column, row);
            var left = (long)Math.Ceiling(column * p - .5);
            var right = (long)Math.Ceiling((column + 1) * p - .5);
            var top = (long)Math.Ceiling(row * p - .5);
            var bottom = (long)Math.Ceiling((row + 1) * p - .5);
            Assert.Equal(left, layout.Left); Assert.Equal(right, layout.Right);
            Assert.Equal(top, layout.Top); Assert.Equal(bottom, layout.Bottom);
            Assert.Equal(column * p, layout.ExactLeft);
            Assert.Equal(row * p, layout.ExactTop);
            Assert.Equal((int)(right - left + 4), layout.PixelWidth);
            Assert.Equal((int)(bottom - top + 4), layout.PixelHeight);
            Assert.Equal(new SKRect(2, 2, layout.PixelWidth - 2, layout.PixelHeight - 2), layout.SourceCore);
            Assert.Equal((left + right) / 2.0 / (Math.Pow(2, zoom - 14) * dpi), layout.CenterLocal.X);
            Assert.Equal((top + bottom) / 2.0 / (Math.Pow(2, zoom - 14) * dpi), layout.CenterLocal.Y);
            Assert.InRange(layout.LogicalBacking.Width,
                Math.BitDecrement(layout.PixelWidth / dpi), layout.PixelWidth / dpi);
            Assert.InRange(layout.LogicalBacking.Height,
                Math.BitDecrement(layout.PixelHeight / dpi), layout.PixelHeight / dpi);
            Assert.Equal(layout.PixelWidth, Math.Ceiling(layout.LogicalBacking.Width * dpi));
            Assert.Equal(layout.PixelHeight, Math.Ceiling(layout.LogicalBacking.Height * dpi));
            Assert.True(layout.PixelWidth < 1600);
            if (column > 0) Assert.Equal(new TileSubregionLayout(zoom, 14, dpi, column - 1, row).Right, layout.Left);
            if (row > 0) Assert.Equal(new TileSubregionLayout(zoom, 14, dpi, column, row - 1).Bottom, layout.Top);
        }
        if (zoom == 17 && dpi == 1.5) Assert.Equal(772, new TileSubregionLayout(zoom,14,dpi,7,7).PixelWidth);
        var extreme = new TileSubregionLayout(30, 0, 1, (1 << 30) - 1, 0);
        Assert.True(extreme.Left > int.MaxValue);
        Assert.Equal(516, extreme.PixelWidth);
    }

    [Theory]
    [InlineData(15.25, 1, 0, 0)]
    [InlineData(15.25, 1.5, 1, 1)]
    [InlineData(17, 1, 3, 3)]
    [InlineData(17, 1.5, 7, 7)]
    [InlineData(17, 1, 2, 5)]
    [InlineData(17, 1.5, 2, 5)]
    [InlineData(17, 1.25, 2, 5)]
    [InlineData(17, 1.75, 2, 5)]
    [InlineData(17, 2, 2, 5)]
    public void SubregionDrawsParentGeometryAtCurrentPaintAndOwnsOnlyOneSmallImage(double zoom, double dpi, int column, int row)
    {
        var layout = new TileSubregionLayout(zoom, 14, dpi, column, row);
        using var prepared = Prepare(layout);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        var layers = new List<int> { 0, 1 };
        SkiaRenderFrame? observed = null;
        using var image = SkiaTileLayerRaster.CreateSubregionGroup(new SkiaTileRenderer(), prepared, Placement,
            layers, layout, SKColorType.Rgba8888, diagnostics, frame =>
            {
                observed = frame; layers.Clear(); layers.Add(99);
                Assert.Equal(zoom, frame.Viewport.Camera.Zoom);
                Assert.Equal(dpi, frame.Viewport.Metrics.DeviceScale);
                Assert.Equal(new SizeD(layout.LogicalExtent(layout.PixelWidth + 64),
                    layout.LogicalExtent(layout.PixelHeight + 64)), frame.Viewport.Metrics.LogicalSize);
            }, new SkiaTileRasterTestHooks { Edge = new TileRasterEdgeHooks
                { BeforeCopy = _ => throw new InvalidOperationException("Subregions must not replicate edge pixels.") } });
        Assert.Equal(layout.PixelWidth, image.Width);
        Assert.Equal(layout.PixelHeight, image.Height);
        Assert.Equal(1, diagnostics.OwnedSurfaceCreateCount);
        Assert.Equal(1, diagnostics.NativeDisposeCount);
        Assert.Equal(1, diagnostics.SnapshotCount);
        Assert.True(observed!.IsDisposed);
        using var bitmap = SKBitmap.FromImage(image);
        var p = 512 * Math.Pow(2, zoom - Math.Floor(zoom)) * dpi;
        SKColor At(double x, double y) => bitmap.GetPixel(
            (int)Math.Floor((column + x) * p - Math.Ceiling(column * p - .5) + 2),
            (int)Math.Floor((row + y) * p - Math.Ceiling(row * p - .5) + 2));
        // Red at camera zoom; the same style is green at data zoom 14.
        Assert.Equal(new SKColor(255, 0, 0, 128), At(.2,.2));
        Assert.Equal(0, At(.5,.375).Alpha); // asymmetric parent-local hole catches swapped axes/center.
        Assert.Equal(new SKColor(255, 0, 0, 128), At(.5,.6));
        // Premul red64/blue128/alpha192, unpremultiplied by GetPixel to red85/blue170.
        Assert.Equal(new SKColor(85, 0, 170, 192), At(.8,.2));
        if (column == 0 && row == 0) Assert.Equal(0, bitmap.GetPixel(0, 0).Alpha); // real parent clip, not edge replication.
    }

    [Fact]
    public void BackingLimitIncludesGutterAndRoundedOwnershipOnBothAxes()
    {
        var exact = new TileSubregionLayout(17, 14, 3996.0 / 512, 2, 5);
        Assert.Equal(4000, exact.PixelWidth);
        Assert.Equal(4000, exact.PixelHeight);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileSubregionLayout(17,14,3997.0/512,0,0));
        // P=3996.5 is below the earlier P<=4000 gate. Adjacent ownership widths alternate.
        var rounded = new TileSubregionLayout(17,14,3996.5/512,0,0);
        Assert.Equal(4000, rounded.PixelWidth);
        Assert.Equal(4000, rounded.PixelHeight);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileSubregionLayout(17,14,3996.5/512,1,0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileSubregionLayout(17,14,3996.5/512,0,1));
        // Managed layout construction only: no native surface or 4000-square image is needed.
    }

    [Theory]
    [InlineData(double.NaN, 14, 1, 0, 0)]
    [InlineData(13, 14, 1, 0, 0)]
    [InlineData(31, 14, 1, 0, 0)]
    [InlineData(17, 14, 0, 0, 0)]
    [InlineData(17, 14, double.PositiveInfinity, 0, 0)]
    [InlineData(17, 14, 1e-9, 0, 0)]
    [InlineData(17, 14, 8, 0, 0)]
    [InlineData(17, 14, 1, -1, 0)]
    [InlineData(17, 14, 1, 8, 0)]
    [InlineData(17, 14, 1, 0, 8)]
    public void InvalidLayoutNeverAllocates(double zoom, int dataZoom, double dpi, int column, int row)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileSubregionLayout(zoom,dataZoom,dpi,column,row));
    }

    [Fact]
    public void InvalidGroupAndMismatchedParentFailBeforeNativeAllocation()
    {
        var layout = new TileSubregionLayout(17,14,1.5,7,7);
        using var prepared = Prepare(layout);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        foreach (var layers in new int[][] { [], [1,0], [0,0], [-1], [99] })
            Assert.IsAssignableFrom<ArgumentException>(Record.Exception(() => SkiaTileLayerRaster.CreateSubregionGroup(
                new SkiaTileRenderer(),prepared,Placement,layers,layout,SKColorType.Rgba8888,diagnostics)));
        Assert.Throws<ArgumentException>(() => SkiaTileLayerRaster.CreateSubregionGroup(new SkiaTileRenderer(),
            prepared, Placement,[0],new TileSubregionLayout(17,13,1,0,0),SKColorType.Rgba8888,diagnostics));
        Assert.Equal(0,diagnostics.OwnedSurfaceCreateCount);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("snapshot")]
    [InlineData("cleanup")]
    [InlineData("pin")]
    [InlineData("snapshot-cleanup-pin")]
    [InlineData("draw-cleanup-pin")]
    public void SubregionSharesFirstFaultAndPinCleanup(string mode)
    {
        var layout = new TileSubregionLayout(17,14,1.5,7,7);
        using var prepared = Prepare(layout, invalidExtent:mode.StartsWith("draw"));
        var pins = 0;
        var primary = new InvalidOperationException("snapshot");
        var cleanup = new InvalidOperationException("cleanup");
        var pinFault = new InvalidOperationException("pin");
        var layers = new List<int> { 0,1 };
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key, _ =>
        {
            pins++; layers.Clear(); layers.Add(99);
            return new LeaseDrawPin<SkiaPreparedTile>(prepared, () => { pins--; if(mode.Contains("pin")) throw pinFault; });
        }, static _ => { });
        SKImage? snapshot = null;
        SKImage? result = null;
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        var error = Record.Exception(() => result = SkiaTileLayerRaster.CreateSubregionGroup(new SkiaTileRenderer(),
            lease,Placement,layers,layout,SKColorType.Rgba8888,diagnostics,hooks:new SkiaTileRasterTestHooks
            {
                AfterSnapshot = image => { snapshot = image; if(mode.StartsWith("snapshot")) throw primary; },
                AfterSurfaceDisposed = () => { if(mode.Contains("cleanup")) throw cleanup; }
            }));
        Assert.Equal(0,pins);
        Assert.Equal(1,diagnostics.NativeDisposeCount);
        if(mode.StartsWith("draw"))
        {
            Assert.IsType<ArgumentOutOfRangeException>(error);
            Assert.Null(snapshot); Assert.Null(result);
            return;
        }
        Assert.NotNull(snapshot);
        if(mode == "success") { Assert.Null(error); Assert.Same(snapshot,result); result!.Dispose(); }
        else
        {
            Assert.Null(result);
            Assert.Same(mode.StartsWith("snapshot") ? primary : mode == "cleanup" ? cleanup : pinFault,error);
            Assert.Equal(IntPtr.Zero,snapshot.Handle);
        }
    }

    private static SkiaPreparedTile Prepare(TileSubregionLayout layout, bool invalidExtent = false)
    {
        var style=StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"red","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":{"stops":[[14,"#00ff00"],[15,"#ff0000"]]},"fill-opacity":0.5}},
            {"id":"blue","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"rgba(0,0,255,0.5)"}}]}
            """);
        var side=512.0/layout.Divisions;
        var x=layout.Column*side; var y=layout.Row*side;
        var red=new SKPath { FillType=SKPathFillType.EvenOdd };
        red.AddRect(new SKRect(0,0,512,512));
        red.AddRect(new SKRect((float)(x+.4*side),(float)(y+.3*side),(float)(x+.6*side),(float)(y+.45*side)));
        var blue=new SKPath();
        blue.AddRect(new SKRect((float)(x+.7*side),(float)y,(float)(x+side),(float)(y+side)));
        return new SkiaPreparedTile(new PreparedTileKey("s",Tile,default,style.Revision,RenderBackendKind.Skia),
            new[] { red,blue }.Select((path,i)=>new SkiaPreparedDrawable(style.Layers[i],
                [new SkiaExtentBatch(invalidExtent ? 0u : 512u,[new SkiaPreparedFeature(MvtGeometryKind.Polygon,[path],null,null)])])).ToList());
    }
}
