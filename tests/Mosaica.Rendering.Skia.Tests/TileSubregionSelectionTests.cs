using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class TileSubregionSelectionTests
{
    private static readonly TilePlacement Placement = new(new TileId(14, 9000, 7000), 0);

    [Theory]
    [InlineData(15.25, 1)]
    [InlineData(15.25, 1.5)]
    [InlineData(17, 1)]
    [InlineData(17, 1.5)]
    public void BinarySelectionMatchesExhaustiveIndependentOwnershipOracle(double zoom, double dpi)
    {
        var p = 512 * Math.Pow(2, zoom - Math.Floor(zoom)) * dpi;
        var n = 1 << ((int)Math.Floor(zoom) - 14);
        foreach (var (dx, dy) in new (double, double)[]
                 { (0,0), (40.25,0), (-40.25,0), (0,55.25), (0,-55.25), (100.25,-80.25), (-100.25,80.25), (0,0) })
        {
            var view = View(Placement, zoom, dpi, 100 - (n > 2 ? 2 : 0) * p + dx,
                90 - (n > 2 ? 5 : 0) * p + dy, 1200, 900);
            Assert.Equal(Oracle(view, Placement), Ids(TileSubregionSelection.Select(view, Placement, 100)));
        }
    }

    [Theory]
    [InlineData(-1024, 0)]
    [InlineData(-1023.5, 0)]
    [InlineData(-1023.5001, 0)]
    [InlineData(-1023.4999, 0)]
    [InlineData(512, 0)]
    [InlineData(511.5, 0)]
    [InlineData(511.5001, 0)]
    [InlineData(511.4999, 0)]
    [InlineData(0, -1024)]
    [InlineData(0, 512)]
    [InlineData(-512.5, -512.5)]
    public void HalfPixelTouchAndFullyOffscreenUseCoreNotGutter(double qx, double qy)
    {
        var originZero = new TilePlacement(new TileId(14, 8192, 8192), 0);
        var view = View(originZero, 15, 1, qx, qy, 512, 512);
        var actual = TileSubregionSelection.Select(view, originZero, 16);
        Assert.Equal(Oracle(view, originZero), Ids(actual));
        if (qx == -1024 || qx == 512 || qy == -1024 || qy == 512) Assert.Empty(actual);
    }

    [Fact]
    public void HighOverzoomSelectsOnlyFourNearLastIdsWithoutEnumeratingParent()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var n = 1 << 30;
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint(512.0 * (n - .5) / n, 512.0 * (n - .5) / n),
            new TileGeometryContext(placement, 512));
        var view = new ViewportSnapshot(new CameraState(center, 30, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(800, 600), 1));
        var selected = TileSubregionSelection.Select(view, placement, 4);
        Assert.Equal(new[] { (n-2,n-2), (n-1,n-2), (n-2,n-1), (n-1,n-1) }, Ids(selected));
        Assert.All(selected, layout => { Assert.Equal(516, layout.PixelWidth); Assert.True(layout.Left > int.MaxValue); });
    }

    [Fact]
    public void SelectionCountAndEachRoundedBackingAreValidatedBeforeReturn()
    {
        var all = View(Placement, 17, 1, 0, 0, 4096, 4096);
        Assert.Throws<ArgumentOutOfRangeException>(() => TileSubregionSelection.Select(all, Placement, 63));
        Assert.Equal(64, TileSubregionSelection.Select(all, Placement, 64).Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => TileSubregionSelection.Select(all, Placement, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => TileSubregionSelection.Select(all, Placement, 0));
        Assert.Empty(TileSubregionSelection.Select(View(Placement, 17, 1, 10000, 10000, 100, 100), Placement, 0));
        // P=3996.5: ID0 has 4000 backing, ID1 has 4001. Seed validation cannot replace per-ID validation.
        var dpi = 3996.5 / 512;
        var first = View(Placement, 17, dpi, 0, 0, 100, 100);
        Assert.Single(TileSubregionSelection.Select(first, Placement, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => TileSubregionSelection.Select(
            View(Placement, 17, dpi, -3996, 0, 100, 100), Placement, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => TileSubregionSelection.Select(
            View(Placement, 17, dpi, 0, -3996, 100, 100), Placement, 2));
        var reverseDpi = 3996.75 / 512;
        var valid = Assert.Single(TileSubregionSelection.Select(
            View(Placement,17,reverseDpi,-3997,-3997,100,100),Placement,1));
        Assert.Equal((1,1),(valid.Column,valid.Row));
        Assert.Equal(4000,valid.PixelWidth);
        Assert.Equal(4000,valid.PixelHeight);
        Assert.Throws<ArgumentOutOfRangeException>(() => TileSubregionSelection.Select(
            View(Placement,17,reverseDpi,0,0,100,100),Placement,1));
    }

    [Fact]
    public void UnsupportedViewportsAreRejectedWithoutSelectingIds()
    {
        var center = new WorldXY(0,0);
        var metrics = new ViewportMetrics(new SizeD(800,600),1);
        var views = new[]
        {
            new ViewportSnapshot(new CameraState(center,13,0,Insets.Zero),metrics),
            new ViewportSnapshot(new CameraState(center,31,0,Insets.Zero),metrics),
            new ViewportSnapshot(new CameraState(center,17,15,Insets.Zero),metrics),
            new ViewportSnapshot(new CameraState(center,17,0,new Insets(1,0,0,0)),metrics),
            new ViewportSnapshot(new CameraState(center,17,0,Insets.Zero),new ViewportMetrics(new SizeD(0,600),1)),
            new ViewportSnapshot(new CameraState(center,17,0,Insets.Zero),new ViewportMetrics(new SizeD(1e20,600),1))
        };
        foreach(var view in views)
            Assert.ThrowsAny<ArgumentException>(()=>TileSubregionSelection.Select(view,Placement,16));
    }

    [Fact]
    public void PanAndReversalReuseSelectedImagesAndDrawContinuousPixels()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"red","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"rgba(255,0,0,0.5)"}}]}
            """);
        var path = new SKPath(); path.AddRect(new SKRect(0,0,512,512));
        using var prepared = new SkiaPreparedTile(new PreparedTileKey("s",Placement.Tile,default,style.Revision,RenderBackendKind.Skia),
            [new SkiaPreparedDrawable(style.Layers[0],[new SkiaExtentBatch(512,
                [new SkiaPreparedFeature(MvtGeometryKind.Polygon,[path],null,null)])])]);
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(prepared, static () => { }), static _ => { });
        using var owner = new SkiaTileSubregionImages(new SkiaTileRenderer(),SKColorType.Rgba8888,32_000_000);
        var handles = new Dictionary<(int,int), IntPtr>();
        var allIds = new HashSet<(int,int)>();
        byte[]? initial = null;
        foreach (var delta in new[] { 0.0, -400.25, -800.25, -400.25, 0.0 })
        {
            var view = View(Placement,17,1.5,-1500+delta,-3500-delta/2,800,600);
            var selected = TileSubregionSelection.Select(view,Placement,16);
            var references = new List<SharedTileImage.Reference>();
            try
            {
                foreach (var layout in selected)
                {
                    var reference = owner.Acquire(lease,Placement,[0],layout);
                    references.Add(reference);
                    var id = (layout.Column,layout.Row);
                    if (handles.TryGetValue(id,out var old)) Assert.Equal(old,reference.Image.Handle);
                    handles[id] = reference.Image.Handle; allIds.Add(id);
                }
                Assert.Equal(allIds.Count,owner.GeneratedImageCount);
                using var surface = SKSurface.Create(new SKImageInfo(800,600,SKColorType.Rgba8888,SKAlphaType.Premul))!;
                surface.Canvas.Clear(SKColors.Transparent);
                SkiaTileSubregionPresentation.Draw(surface.Canvas,view,selected.Select((layout,i) =>
                    new SkiaTileSubregionItem(references[i].Image,Placement,layout)).ToArray());
                using var image = surface.Snapshot();
                using var bitmap = SKBitmap.FromImage(image);
                Assert.All(bitmap.Pixels,pixel => Assert.Equal(new SKColor(255,0,0,128),pixel));
                if (initial is null) initial = bitmap.Bytes;
                else if (delta == 0) Assert.Equal(initial,bitmap.Bytes);
            }
            finally { foreach (var reference in references) reference.Dispose(); }
        }
    }

    private static (int,int)[] Ids(IReadOnlyList<TileSubregionLayout> layouts)
        => layouts.Select(l => (l.Column,l.Row)).ToArray();

    private static (int,int)[] Oracle(ViewportSnapshot view, TilePlacement placement)
    {
        var dpi = view.Metrics.DeviceScale;
        var zoom = view.Camera.Zoom;
        var n = 1 << ((int)Math.Floor(zoom)-placement.Tile.Z);
        var gridZoom = (int)Math.Floor(zoom);
        var projector = new ScreenProjector(view);
        double Boundary(int column, int row, bool x)
        {
            // Enumerate the finer XYZ lattice itself rather than infer a screen
            // edge from the independently rounded raster allocation.
            var gx = placement.UnwrappedX * n + column;
            var gy = (long)placement.Tile.Y * n + row;
            var span = 2 * WebMercator.WorldExtentMeters / (1L << gridZoom);
            var world = new WorldXY(gx * span - WebMercator.WorldExtentMeters,
                WebMercator.WorldExtentMeters - gy * span);
            var screen = projector.Project(new RenderInputPoint.World(world));
            return Math.Ceiling((x ? screen.X : screen.Y) * dpi - .5);
        }
        var list = new List<(int,int)>();
        for (var row=0;row<n;row++)
        for (var col=0;col<n;col++)
        {
            var left = Boundary(col,row,true);
            var right = Boundary(col+1,row,true);
            var top = Boundary(col,row,false);
            var bottom = Boundary(col,row+1,false);
            if (Math.Max(0,left)<Math.Min(Math.Ceiling(view.Metrics.PhysicalSize.Width),right)
                && Math.Max(0,top)<Math.Min(Math.Ceiling(view.Metrics.PhysicalSize.Height),bottom)) list.Add((col,row));
        }
        return list.ToArray();
    }

    private static ViewportSnapshot View(TilePlacement placement,double zoom,double dpi,double qx,double qy,double width,double height)
    {
        var scale = Math.Pow(2,zoom-placement.Tile.Z)*dpi;
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint((width/2-qx)/scale,(height/2-qy)/scale),
            new TileGeometryContext(placement,512));
        return new ViewportSnapshot(new CameraState(center,zoom,0,Insets.Zero),
            new ViewportMetrics(new SizeD(width/dpi,height/dpi),dpi));
    }
}
