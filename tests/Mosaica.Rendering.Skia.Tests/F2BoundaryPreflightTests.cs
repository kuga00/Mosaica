using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

// Acceptance tests first run against 55036a4. They intentionally fail before the F2 fix.
public sealed class F2BoundaryPreflightTests
{
    private const int Size = 80;
    private const double Zoom = 16.75;
    private static readonly TilePlacement Left = new(new TileId(14, 14552, 6451), 0);
    private static readonly TilePlacement Right = new(new TileId(14, 14553, 6451), 0);

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(2)]
    public void T1_FourParentsOwnEveryPixelExactlyOnceInBothAxes(double dpi)
    {
        const int size = 12;
        var origin = TileGrid.TileLocalToWorld(new TileLocalPoint(0,0), new TileGeometryContext(Right,512));
        var ppm = RenderMath.ComputeWorldPixelsPerMeter(Zoom) * dpi;
        var items = new List<SkiaTileSubregionItem>();
        try
        {
            for (var y=0;y<2;y++)
            for (var x=0;x<2;x++)
            {
                var layout = new TileSubregionLayout(Zoom,14,dpi,x==0?3:0,y==0?3:0);
                using var bitmap = new SKBitmap(layout.PixelWidth,layout.PixelHeight,SKColorType.Rgba8888,SKAlphaType.Premul);
                // Alpha 128 for one owner; 0 for a hole, 192 for two owners.
                bitmap.Erase(new SKColor(40,100,160,128));
                items.Add(new(SKImage.FromBitmap(bitmap),new TilePlacement(new TileId(14,14552+x,6450+y),0),layout));
            }
            using var surface = SKSurface.Create(new SKImageInfo(size,size,SKColorType.Rgba8888,SKAlphaType.Premul))!;
            var phases = new[]{.25,.49,.5,.51,.75};
            foreach (var px in phases)
            foreach (var py in phases)
            {
                var center = new WorldXY(origin.X-px/ppm,origin.Y+py/ppm);
                var view = new ViewportSnapshot(new CameraState(center,Zoom,0,Insets.Zero),
                    new ViewportMetrics(new SizeD(size/dpi,size/dpi),dpi));
                surface.Canvas.Clear(SKColors.Transparent);
                SkiaTileSubregionPresentation.Draw(surface.Canvas,view,items);
                using var pixels = surface.PeekPixels();
                for (var y=0;y<size;y++)
                for (var x=0;x<size;x++)
                {
                    var a = pixels.GetPixelSpan().Slice(y*pixels.RowBytes+x*4,4);
                    Assert.True(a.SequenceEqual(new byte[]{20,50,80,128}), $"DPI={dpi}, phase=({px},{py}), pixel=({x},{y}), alpha={a[3]}");
                }
            }
        }
        finally { foreach (var item in items) item.Image.Dispose(); }
    }

    [Fact]
    public void T1_OpaqueBackingsCoverTheSharedParentBoundary()
        => WithPair(255, generated: false, (images, layouts) =>
        {
            var pixels = Draw(40.51, (canvas, view) => SkiaTileSubregionPresentation.Draw(canvas, view,
                [new(images[0], Left, layouts[0]), new(images[1], Right, layouts[1])]));
            Assert.Equal(new byte[] {255,255,255,255,255}, pixels);
        });

    [Fact]
    public void T2_BufferedOpaqueFillStaysOpaqueWithoutAnyOwnershipGap()
        => VerifyGeneratedFill(255);

    [Fact]
    public void T3_BufferedHalfAlphaFillStaysHalfAlphaWithoutAnyOwnershipGap()
        => VerifyGeneratedFill(128);

    [Theory]
    [InlineData(.25)]
    [InlineData(.49)]
    [InlineData(.5)]
    [InlineData(.51)]
    [InlineData(.75)]
    public void T2_ContinuousBufferedFillAtEveryPhaseWithBothSubmissionOrders(double phase)
    {
        WithPair(255,generated:true,(images,layouts)=>
        {
            foreach(var order in new[]{new[]{0,1},new[]{1,0}})
            {
                var pixels=Draw(40+phase,(canvas,view)=>SkiaTileSubregionPresentation.Draw(canvas,view,
                    order.Select(i=>new SkiaTileSubregionItem(images[i],i==0?Left:Right,layouts[i])).ToArray()));
                Assert.Equal(new byte[]{255,255,255,255,255},pixels);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectionIncludesTheLastCellOwningViewportPixelZero(bool vertical)
    {
        var view = View(.51, vertical);
        var placement = vertical ? new TilePlacement(new TileId(14,14553,6450),0) : Left;
        var layouts = TileSubregionSelection.Select(view, placement, 16);
        Assert.Contains(layouts, layout => vertical ? layout.Row == 3 : layout.Column == 3);
    }

    [Fact]
    public void ScenePanReprojectsSharedOwnershipWithTheSameBackings()
        => WithPair(255, generated: false, (images, layouts) =>
        {
            // Owners acquire independent SKImage handles so the input pair remains caller-owned.
            using var left = new SharedTileImage(Clone(images[0]));
            using var right = new SharedTileImage(Clone(images[1]));
            using var scene = SkiaTileImageScene.TryCreateSubregions(
                [new(left.Acquire(),Left,layouts[0]),new(right.Acquire(),Right,layouts[1])],
                new TileSceneBudget())!;
            var original = Draw(40.25, scene.Draw);
            var moved = Draw(35.51, scene.Draw);
            var restored = Draw(40.25, scene.Draw);
            Assert.Equal(new byte[] {255,255,255,255,255}, original);
            Assert.Equal(original, restored);
            Assert.Equal(original, moved);
        });

    private static void VerifyGeneratedFill(byte alpha)
        => WithPair(alpha, generated: true, (images, layouts) =>
        {
            // At .25 the old clips meet, so a drop here is not an ownership gap.
            var pixels = Draw(40.25, (canvas, view) => SkiaTileSubregionPresentation.Draw(canvas, view,
                [new(images[0], Left, layouts[0]), new(images[1], Right, layouts[1])]));
            Assert.All(pixels, value => Assert.InRange(value, alpha == 255 ? 255 : alpha - 1, alpha == 255 ? 255 : alpha + 1));
        });

    private static SKImage Clone(SKImage source)
    {
        using var bitmap = SKBitmap.FromImage(source);
        return SKImage.FromBitmap(bitmap);
    }

    private static ViewportSnapshot View(double boundary, bool vertical = false)
    {
        var origin = TileGrid.TileLocalToWorld(new TileLocalPoint(0,0), new TileGeometryContext(Right,512));
        var ppm = RenderMath.ComputeWorldPixelsPerMeter(Zoom);
        var span = 2 * WebMercator.WorldExtentMeters / (1 << 14);
        var center = vertical ? new WorldXY(origin.X + .625 * span, origin.Y - (Size / 2.0 - boundary) / ppm)
            : new WorldXY(origin.X + (Size / 2.0 - boundary) / ppm, origin.Y - .625 * span);
        return new(new CameraState(center,Zoom,0,Insets.Zero),new ViewportMetrics(new SizeD(Size,Size),1));
    }

    private static byte[] Draw(double boundary, Action<SKCanvas,ViewportSnapshot> draw)
    {
        using var surface = SKSurface.Create(new SKImageInfo(Size,Size,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        surface.Canvas.Clear(SKColors.Transparent);
        draw(surface.Canvas, View(boundary));
        using var pixels = surface.PeekPixels();
        var result = new byte[5];
        for (var i=0; i<5; i++) result[i] = pixels.GetPixelSpan()[40 * pixels.RowBytes + (38+i)*4+3];
        return result;
    }

    private static void WithPair(byte alpha, bool generated, Action<SKImage[],TileSubregionLayout[]> verify)
    {
        TileSubregionLayout[] layouts = [new(Zoom,14,1,3,2),new(Zoom,14,1,0,2)];
        using var left = Make(Left,layouts[0]);
        using var right = Make(Right,layouts[1]);
        verify([left,right],layouts);
        SKImage Make(TilePlacement placement, TileSubregionLayout layout)
        {
            if (!generated)
            {
                using var bitmap = new SKBitmap(layout.PixelWidth,layout.PixelHeight,SKColorType.Rgba8888,SKAlphaType.Premul);
                bitmap.Erase(new SKColor(40,100,160,alpha));
                return SKImage.FromBitmap(bitmap);
            }
            var json = """{"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[{"id":"land","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"#2864a0","fill-outline-color":"rgba(0,0,0,0)","fill-opacity":OPACITY}}]}""";
            var style = StyleCompiler.Compile(json.Replace("OPACITY",alpha == 255 ? "1" : "0.5", StringComparison.Ordinal));
            var path = new SKPath(); path.AddRect(new SKRect(-32,-32,544,544));
            using var prepared = new SkiaPreparedTile(new PreparedTileKey("s",placement.Tile,default,style.Revision,RenderBackendKind.Skia),
                [new SkiaPreparedDrawable(style.Layers[0],[new SkiaExtentBatch(512,
                    [new SkiaPreparedFeature(MvtGeometryKind.Polygon,[path],null,null)])])]);
            return SkiaTileLayerRaster.CreateSubregionGroup(new SkiaTileRenderer(),prepared,placement,[0],layout,SKColorType.Rgba8888);
        }
    }
}
