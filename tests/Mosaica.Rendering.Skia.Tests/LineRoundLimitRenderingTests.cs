using SkiaSharp;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Style;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class LineRoundLimitRenderingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LineSortKeyControlsOverlapAndEqualKeysRetainSourceOrder(bool sameKey)
    {
        var features = new[]
        {
            Feature([[new(100,256), new(400,256)]], 2, "#ff0000"),
            Feature([[new(100,256), new(400,256)]], sameKey ? 2 : 1, "#0000ff"),
        };
        using var bitmap = Render(features, "\"line-sort-key\":[\"get\",\"order\"]",
            "\"line-width\":40,\"line-color\":[\"get\",\"color\"]");
        Assert.Equal(sameKey ? SKColors.Blue : SKColors.Red, bitmap.GetPixel(256,256));
    }

    [Fact]
    public void MissingAndInvalidLineSortKeysAreStableAtZero()
    {
        var features = new[]
        {
            Feature([[new(1,20),new(30,20)]], 2, "#ff0000", 0),
            Feature([[new(1,20),new(30,20)]], null, "#ff0000", 1),
            Feature([[new(1,20),new(30,20)]], -1, "#ff0000", 2),
            Feature([[new(1,20),new(30,20)]], "invalid", "#ff0000", 3),
            Feature([[new(1,20),new(30,20)]], 0, "#ff0000", 4),
            Feature([[new(1,20),new(30,20)]], 1, "#ff0000", 5),
        };
        var style = Compile("\"line-sort-key\":[\"get\",\"order\"]", "\"line-color\":[\"get\",\"color\"]");
        using var prepared = new SkiaTileRenderer().PrepareTile("s", new(0,0,0),
            new DecodedVectorTile([new DecodedLayer("roads",2,512,features)]), style, default);
        var batch = Assert.Single(Assert.Single(prepared.TypedDrawables).Batches);
        Assert.Equal(features.Length, batch.Features.Count);
        var expected = new[] {2,1,3,4,5,0};
        for (var i=0; i<expected.Length; i++)
            Assert.Equal(features[expected[i]].Geometry is MvtLineGeometry line ? line.Lines[0][0].Y : -1,
                batch.Features[i].Paths[0].Points[0].Y);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("\"line-round-limit\":1.57,", true)]
    public void RightAngleUsesMiterOnlyForTheLargerRoundLimit(string limit, bool pointed)
    {
        using var bitmap = Render([Feature([[new(160,256),new(256,256),new(256,352)]])],
            limit + "\"line-join\":\"round\"", "\"line-width\":40,\"line-color\":\"#ff0000\"");
        Assert.Equal(pointed, bitmap.GetPixel(272,240).Alpha > 200);
    }

    [Theory]
    [InlineData("#ff0000",1,255)]
    [InlineData("#ff000080",1,128)]
    [InlineData("#ff000080",0.5,64)]
    public void SharpRoundJoinDoesNotDoubleApplyOpacity(string color, double opacity, byte alpha)
    {
        using var bitmap = Render([Feature([[new(96,192),new(256,256),new(96,320)]])],
            "\"line-join\":\"round\",\"line-round-limit\":1.57",
            $"\"line-width\":40,\"line-color\":\"{color}\",\"line-opacity\":{opacity.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        Assert.InRange(bitmap.GetPixel(256,256).Alpha, alpha-1, alpha+1);
        Assert.Equal(bitmap.GetPixel(176,224),bitmap.GetPixel(256,256));
        Assert.True(bitmap.GetPixel(274,256).Alpha > 0);
        Assert.Equal(0,bitmap.GetPixel(290,256).Alpha);
    }

    [Fact]
    public void RoundVerticesAreComputedWithinPartsWithoutCapsOrDuplicatePoints()
    {
        var parts = new TileLocalPoint[][]
        {
            [new(0,0),new(10,0)],
            [new(20,10),new(20,20)],
            [new(40,0),new(50,0),new(50,0),new(40,0)],
            [new(60,0),new(70,0),new(70,10),new(60,0)],
        };
        using var prepared = new SkiaTileRenderer().PrepareTile("s", new(0,0,0),
            new DecodedVectorTile([new DecodedLayer("roads",2,512,[Feature(parts)])]),
            Compile("\"line-join\":\"round\",\"line-round-limit\":1.57",""),default);
        var vertices = Assert.Single(Assert.Single(Assert.Single(prepared.TypedDrawables).Batches).Features).RoundJoinVertices;
        Assert.Equal(new TileLocalPoint[] {new(50,0),new(70,10)}, vertices);
        using var capBitmap = Render([Feature([[new(160,256),new(256,256),new(96,320)]])],
            "\"line-join\":\"round\",\"line-round-limit\":1.57", "\"line-width\":40");
        Assert.Equal(0,capBitmap.GetPixel(150,256).Alpha);
    }

    [Fact]
    public void DeviceSpaceRoundVerticesMatchStrokeAndStayInsideTileClip()
    {
        var path = new TileLocalPoint[] { new(350,192),new(510,256),new(350,320) };
        var normal = Feature([path],1,"#ff0000");
        var tiny = Feature([[new(0,0),new(1,0)]],1,"#ff0000");
        var props = new Dictionary<string,MvtValue>(normal.Properties) {["width"]=MvtValue.FromDouble(40)};
        normal = new DecodedFeature(null,normal.Geometry,props);
        tiny = new DecodedFeature(null,tiny.Geometry,new Dictionary<string,MvtValue>{["width"]=MvtValue.FromDouble(1e-45)});
        const string layout="\"line-join\":\"round\",\"line-round-limit\":1.57";
        const string paint="\"line-width\":[\"get\",\"width\"],\"line-color\":\"#ff0000\"";
        using var expected = Render([normal],layout,paint,zoom:1,size:1200);
        var diagnostics = new SkiaGeometryDrawResourceDiagnostics();
        using var actual = Render([tiny,normal],layout,paint,zoom:1,size:1200,diagnostics:diagnostics);
        Assert.Equal(1, diagnostics.ScratchPathCreateCount);
        Assert.Equal(expected.Pixels,actual.Pixels);
        Assert.True(actual.GetPixel(1110,600).Alpha>0);
        Assert.Equal(0,actual.GetPixel(1115,600).Alpha);
    }

    [Fact]
    public void PaintReuseSeparatesMiterLimits()
    {
        using var scope = new SkiaGeometryDrawResourceScope(null);
        scope.BeginNativePhase();
        var descriptor = new SkiaPaintDescriptor(SkiaGeometryDrawResourceTestFactory.Color(255,0,0),1,20);
        var first = scope.GetPaint(descriptor,1,SKPaintStyle.Stroke,null,1.57f);
        var second = scope.GetPaint(descriptor,1,SKPaintStyle.Stroke,null,1.9f);
        Assert.NotSame(first,second);
        Assert.Equal(1.57f,first.Paint.StrokeMiter);
        Assert.Equal(1.9f,second.Paint.StrokeMiter);
        Assert.Same(first,scope.GetPaint(descriptor,1,SKPaintStyle.Stroke,null,1.57f));
    }

    [Theory]
    [InlineData("#ff0000", true, false)]
    [InlineData("#ff000080", false, false)]
    [InlineData("#ff000080", true, true)]
    public void CompositingLayerIsOnlyUsedForTranslucentRoundVertices(string color, bool sharp, bool savesLayer)
    {
        var points = sharp
            ? new TileLocalPoint[] { new(96,192),new(256,256),new(96,320) }
            : [new(160,256),new(256,256),new(256,352)];
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s",new(0,0,0),
            new DecodedVectorTile([new DecodedLayer("roads",2,512,[Feature([points])])]),
            Compile("\"line-join\":\"round\",\"line-round-limit\":1.57",
                $"\"line-width\":40,\"line-color\":\"{color}\""), default);
        var canvas = new TestCanvasAdapter { DeviceClipBounds = new SKRectI(0, 0, 512, 512) };
        using var surface = SkiaRenderSurface.ForTesting(canvas,new SizeD(512,512),new PhysicalPoint(0,0));
        using(var frame=renderer.BeginFrame(surface,SkiaTestFixtures.Viewport(new SizeD(512,512))))
            renderer.DrawTile(frame,prepared,new TilePlacement(prepared.Key.Tile,0));
        Assert.Equal(savesLayer?1:0,canvas.Operations.Count(operation=>operation.StartsWith("save-layer:")));
        Assert.Equal(1,canvas.SaveCount);
    }

    [Theory]
    [InlineData(256, true)]
    [InlineData(700, false)]
    public void ShortTranslucentRoadClipsItsLayerToGeometryBeforeSaving(int x, bool visible)
    {
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile("s", new(0, 0, 0),
            new DecodedVectorTile([new DecodedLayer("roads", 2, 512,
                [Feature([[new(x - 16, 252), new(x, 256), new(x - 16, 260)]])])]),
            Compile("\"line-join\":\"round\",\"line-round-limit\":1.57",
                "\"line-width\":4,\"line-color\":\"#ff000080\""), default);
        var canvas = new TestCanvasAdapter { DeviceClipBounds = new SKRectI(0, 0, 4096, 4096) };
        using var surface = SkiaRenderSurface.ForTesting(canvas, new SizeD(4096, 4096), new PhysicalPoint(0, 0));
        using (var frame = renderer.BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(4096, 4096))))
            renderer.DrawTile(frame, prepared, new TilePlacement(prepared.Key.Tile, 0));

        var layerIndex = canvas.Operations.FindIndex(operation => operation.StartsWith("save-layer:"));
        if (visible)
        {
            Assert.True(layerIndex > 0);
            Assert.StartsWith("clip:", canvas.Operations[layerIndex - 1]);
            var clip = canvas.ClipRects[^1];
            Assert.InRange(clip.Width, 16, 32);
            Assert.InRange(clip.Height, 8, 24);
            Assert.True(clip.Contains(x, 256));
            Assert.True(clip.Left <= x - 20 && clip.Right >= x + 4);
        }
        else
        {
            Assert.Equal(-1, layerIndex);
            Assert.Empty(canvas.DrawnPathBounds);
        }
        Assert.Equal(1, canvas.SaveCount);
    }

    private static DecodedFeature Feature(TileLocalPoint[][] parts, object? order=null, string color="#ff0000",int? id=null)
    {
        if(id is { } offset) parts = parts.Select(part=>part.Select(p=>new TileLocalPoint(p.X,p.Y+offset)).ToArray()).ToArray();
        var properties = new Dictionary<string,MvtValue>{["color"]=MvtValue.FromString(color)};
        if(order is int number) properties["order"]=MvtValue.FromInt64(number);
        if(order is string text) properties["order"]=MvtValue.FromString(text);
        return new(null,new MvtLineGeometry(parts),properties);
    }

    private static CompiledStyle Compile(string layout,string paint) => StyleCompiler.Compile($$$"""
        {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},"layers":[
        {"id":"road","type":"line","source":"s","source-layer":"roads","layout":{ {{{layout}}} },"paint":{ {{{paint}}} } }]}
        """);

    private static SKBitmap Render(DecodedFeature[] features,string layout,string paint,double zoom=0,int size=512,
        SkiaGeometryDrawResourceDiagnostics? diagnostics=null)
    {
        var style=Compile(layout,paint);
        Assert.Empty(style.Diagnostics);
        var renderer=new SkiaTileRenderer(diagnostics);
        using var prepared=renderer.PrepareTile("s",new(0,0,0),
            new DecodedVectorTile([new DecodedLayer("roads",2,512,features)]),style,default);
        using var surface=SkiaRenderSurface.CreateOwned(new SizeD(size,size),1);
        surface.Canvas.Clear(SKColors.Transparent);
        using(var frame=renderer.BeginFrame(surface,SkiaTestFixtures.Viewport(new SizeD(size,size),zoom)))
            renderer.DrawTile(frame,prepared,new TilePlacement(prepared.Key.Tile,0));
        using var image=surface.OwnedSurface!.Snapshot();
        return SKBitmap.FromImage(image);
    }

    [Theory]
    [InlineData(1.55, true)]
    [InlineData(1.59, false)]
    public void SkiaMiterLimitUsesTheReciprocalHalfTurnCosine(double miterLength, bool pointed)
    {
        using var surface = SKSurface.Create(new SKImageInfo(256, 256));
        surface.Canvas.Clear(SKColors.Transparent);
        using var path = new SKPath();
        var dx = (float)(80 * Math.Sqrt(miterLength * miterLength - 1));
        path.MoveTo(140 - dx, 48);
        path.LineTo(140, 128);
        path.LineTo(140 - dx, 208);
        using var paint = new SKPaint
        {
            Style = SKPaintStyle.Stroke, Color = SKColors.Red, StrokeWidth = 32,
            StrokeJoin = SKStrokeJoin.Miter, StrokeMiter = 1.57f, IsAntialias = false,
        };
        surface.Canvas.DrawPath(path, paint);
        using var image = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        Assert.Equal(pointed, bitmap.GetPixel(163, 128).Alpha > 0);
    }
}
