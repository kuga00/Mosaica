using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class TileGroupRasterTests
{
    private static readonly TileId Tile = new(2, 1, 1);
    private static readonly TilePlacement Placement = new(Tile, 0);

    private static SkiaPreparedTile Prepare(bool empty = false, uint lastExtent = 512)
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"red","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"rgba(255,0,0,0.5)"}},
            {"id":"blue","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"rgba(0,0,255,0.5)"}},
            {"id":"road","type":"line","source":"s","source-layer":"land","paint":{"line-color":"rgba(0,255,0,0.5)","line-width":17}},
            {"id":"label","type":"symbol","source":"s","source-layer":"land","layout":{"text-field":"x"}}]}
            """);
        var drawables = new List<SkiaPreparedDrawable>();
        for (var i = 0; i < 4; i++)
        {
            var features = new List<SkiaPreparedFeature>();
            if (!empty)
            {
                var path = new SKPath();
                if (i == 2) { path.MoveTo(-32, 80.25f); path.LineTo(544, 400.75f); }
                else path.AddRect(i == 0 ? new SKRect(-16, -16, 400, 400) : new SKRect(128, 128, 528, 528));
                features.Add(new SkiaPreparedFeature(i == 2 ? MvtGeometryKind.LineString : MvtGeometryKind.Polygon,
                    [path], null, null));
            }
            drawables.Add(new SkiaPreparedDrawable(style.Layers[i],
                [new SkiaExtentBatch(i == 2 ? lastExtent : 512, features)]));
        }
        return new SkiaPreparedTile(new PreparedTileKey("s", Tile, default, style.Revision, RenderBackendKind.Skia), drawables);
    }

    [Theory]
    [InlineData(SKColorType.Rgba8888)]
    [InlineData(SKColorType.Bgra8888)]
    public void GroupMatchesOrderedSameSurfaceIncludingTranslucencyAndBufferedAntialiasedLine(SKColorType colorType)
    {
        var renderer = new SkiaTileRenderer();
        using var prepared = Prepare();
        using var reference = SKSurface.Create(new SKImageInfo(512,512,colorType,SKAlphaType.Premul))!;
        reference.Canvas.Clear(SKColors.Transparent);
        using var surface = SkiaRenderSurface.Borrow(reference.Canvas, new SizeD(512,512), new PhysicalPoint(0,0));
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint(256,256),new TileGeometryContext(Placement,512));
        var view = new ViewportSnapshot(new CameraState(center,2,0,Insets.Zero),new ViewportMetrics(new SizeD(512,512),1));
        using (var frame = renderer.BeginFrame(surface,view))
            for (var i = 0; i < 3; i++) renderer.DrawTileLayerSlice(frame,prepared,Placement,i);
        using var expected = reference.Snapshot();
        var layers = new List<int> { 0, 1, 2 };
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        using var actual = SkiaTileLayerRaster.CreateGroup(renderer,prepared,Placement,layers,2,1,colorType,diagnostics,
            _ => { layers.Clear(); layers.Add(3); }); // Never reread caller's mutable list after capture.
        using var a = SKBitmap.FromImage(actual);
        using var e = SKBitmap.FromImage(expected);
        Assert.Equal(e.Bytes,a.Bytes);
        Assert.Equal(512,actual.Width); Assert.Equal(512,actual.Height);
        Assert.Equal(colorType,actual.ColorType); Assert.Equal(SKAlphaType.Premul,actual.AlphaType);
        var red = a.GetPixel(32,32); var overlap = a.GetPixel(180,180);
        Assert.True(red.Red > 240 && red.Blue < 5 && red.Alpha is >= 126 and <= 129);
        Assert.True(overlap.Blue > overlap.Red && overlap.Alpha > red.Alpha);
        Assert.Equal(1,diagnostics.SnapshotCount); Assert.Equal(1,diagnostics.NativeDisposeCount);
        using var single = SkiaTileLayerRaster.Create(renderer,prepared,Placement,1,2,1,colorType);
        using var oneGroup = SkiaTileLayerRaster.CreateGroup(renderer,prepared,Placement,[1],2,1,colorType);
        using var s = SKBitmap.FromImage(single); using var g = SKBitmap.FromImage(oneGroup);
        Assert.Equal(s.Bytes,g.Bytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1,0")]
    [InlineData("0,0")]
    [InlineData("-1")]
    [InlineData("0,9")]
    [InlineData("0,3")]
    public void InvalidGroupsAreRejectedBeforeAllocation(string indices)
    {
        using var prepared = Prepare();
        var layers = indices.Length == 0 ? [] : indices.Split(',').Select(int.Parse).ToArray();
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        Assert.IsAssignableFrom<ArgumentException>(Record.Exception(() => SkiaTileLayerRaster.CreateGroup(
            new SkiaTileRenderer(),prepared,Placement,layers,2,1,SKColorType.Rgba8888,diagnostics)));
        Assert.Equal(0,diagnostics.OwnedSurfaceCreateCount); Assert.Equal(0,diagnostics.SnapshotCount);
    }

    [Fact]
    public void AllEmptyProducesTransparentImageButVisibleInvalidEmptyExtentStillRejects()
    {
        using var prepared = Prepare(empty:true);
        using var image = SkiaTileLayerRaster.CreateGroup(new SkiaTileRenderer(),prepared,Placement,[0,1,2],2,1,SKColorType.Rgba8888);
        using var bitmap = SKBitmap.FromImage(image);
        Assert.All(bitmap.Bytes,b => Assert.Equal(0,b));
        using var invalid = Prepare(empty:true,lastExtent:0);
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        Assert.Throws<ArgumentOutOfRangeException>(() => SkiaTileLayerRaster.CreateGroup(
            new SkiaTileRenderer(),invalid,Placement,[0,2],2,1,SKColorType.Rgba8888,diagnostics));
        Assert.Equal(0,diagnostics.OwnedSurfaceCreateCount);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("snapshot")]
    [InlineData("cleanup")]
    [InlineData("pin")]
    [InlineData("snapshot-cleanup-pin")]
    [InlineData("draw-cleanup-pin")]
    public void GroupOwnsOneSurfaceAndReclaimsFailedCandidatePreservingFirstFault(string mode)
    {
        using var prepared = Prepare(lastExtent: mode.StartsWith("draw") ? 0u : 512u);
        var pins = 0;
        var primary = new InvalidOperationException("snapshot");
        var cleanup = new InvalidOperationException("cleanup");
        var pinFault = new InvalidOperationException("pin");
        var layers = new List<int> { 0,1,2 };
        using var lease = new PreparedTileLease<SkiaPreparedTile>(prepared.Key, _ =>
        {
            pins++; layers.Clear(); layers.Add(3); // Snapshot must precede acquiring the pin too.
            return new LeaseDrawPin<SkiaPreparedTile>(prepared, () => { pins--; if (mode.Contains("pin")) throw pinFault; });
        }, static _ => { });
        SKImage? snapshot = null; SkiaRenderFrame? observed = null; SKImage? result = null;
        var diagnostics = new SkiaRenderSurfaceDiagnostics();
        var error = Record.Exception(() => result = SkiaTileLayerRaster.CreateGroup(new SkiaTileRenderer(),lease,Placement,
            layers,2,1,SKColorType.Rgba8888,diagnostics,frame => observed = frame,new SkiaTileRasterTestHooks
            {
                AfterSnapshot = image => { snapshot = image; if (mode.StartsWith("snapshot")) throw primary; },
                AfterSurfaceDisposed = () => { if (mode.Contains("cleanup")) throw cleanup; }
            }));
        Assert.Equal(0,pins); Assert.NotNull(observed); Assert.True(observed.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => observed.Surface.ThrowIfDisposed());
        Assert.Equal(1,diagnostics.NativeDisposeCount);
        if (mode == "success") { Assert.Null(error); Assert.Same(snapshot,result); result!.Dispose(); }
        else
        {
            Assert.Null(result);
            if (mode.StartsWith("draw")) { Assert.IsType<ArgumentOutOfRangeException>(error); Assert.Null(snapshot); }
            else
            {
                Assert.Same(mode.StartsWith("snapshot") ? primary : mode == "cleanup" ? cleanup : pinFault,error);
                Assert.NotNull(snapshot); Assert.Equal(IntPtr.Zero,snapshot.Handle);
            }
        }
    }
}
