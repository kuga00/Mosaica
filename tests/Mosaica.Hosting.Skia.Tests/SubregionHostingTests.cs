using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class SubregionHostingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScratchAllocationFailureAbortsWholePresentationWithoutPublishingFailedTile(bool fatal)
    {
        using var fixture = new FixedFrame(17, 1.5, labels: true, width: 800);
        using var cache = new TileLayerPresentationContext(new SkiaTileRenderer(), SKColorType.Rgba8888);
        using var target = SkiaRenderSurface.CreateOwned(fixture.Frame.Viewport.Metrics);
        var oom = new OutOfMemoryException("test injection");
        cache.SubregionRasterHooksForTesting = new SkiaTileRasterTestHooks
        {
            CreateSurface = _ => fatal ? throw oom : null
        };
        var fault = Record.Exception(() => cache.TryPresent(fixture.Frame,target));
        if (fatal) Assert.Same(oom,fault);
        else Assert.Contains("allocate subregion scratch", Assert.IsType<InvalidOperationException>(fault).Message);
        Assert.Equal(0,cache.DiagnosticsForTesting.GeneratedImages);
        Assert.False(target.IsFrameActive);
        Assert.Null(cache.TryAcquireCompleteScene(fixture.Frame));
        cache.SubregionRasterHooksForTesting = null;
        Assert.True(cache.TryPresent(fixture.Frame,target));
        Assert.True(cache.DiagnosticsForTesting.GeneratedImages > 0);
    }

    [Fact]
    public void C1_DirectSingleStopsBeforeNextUnitAndLabels()
    {
        using var fixture = new FixedFrame(14, labels: true);
        using var target = SkiaRenderSurface.CreateOwned(fixture.Frame.Viewport.Metrics);
        var prior = MultiSourceMapFrame.RenderStageObserverForTesting;
        var units = 0; var labels = 0; var obsolete = false;
        MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
        {
            if (stage == "DrawTileLayerSlice") { units++; obsolete = true; }
            if (stage == "DrawLabels") labels++;
        };
        try
        {
            Assert.Throws<ObsoleteFrameRenderException>(() => fixture.Frame.Render(target, () => obsolete));
            Assert.Equal(1, units);
            Assert.Equal(0, labels);
            Assert.False(target.IsFrameActive);
        }
        finally { MultiSourceMapFrame.RenderStageObserverForTesting = prior; }
    }

    [Fact]
    public void C1_SubregionSingleStopsAndReusesCompletedTile()
    {
        using var fixture = new FixedFrame(17, 1.5, labels: true, width: 800);
        using var cache = new TileLayerPresentationContext(new SkiaTileRenderer(), SKColorType.Rgba8888);
        using var oracle = new TileLayerPresentationContext(new SkiaTileRenderer(), SKColorType.Rgba8888);
        using var target = SkiaRenderSurface.CreateOwned(fixture.Frame.Viewport.Metrics);
        using var expected = SkiaRenderSurface.CreateOwned(fixture.Frame.Viewport.Metrics);
        Assert.True(oracle.TryPresent(fixture.Frame, expected));
        var fullCount = oracle.DiagnosticsForTesting.GeneratedImages;
        Assert.True(fullCount > 1);
        var obsolete = false; var labels = 0;
        var prior = MultiSourceMapFrame.RenderStageObserverForTesting;
        MultiSourceMapFrame.RenderStageObserverForTesting = stage => { if (stage == "DrawLabels") labels++; };
        cache.SubregionRasterHooksForTesting = new SkiaTileRasterTestHooks { AfterSnapshot = _ => obsolete = true };
        try
        {
            Assert.Throws<ObsoleteFrameRenderException>(() => cache.TryPresent(fixture.Frame, target, () => obsolete));
            Assert.Equal(1, cache.DiagnosticsForTesting.GeneratedImages);
            Assert.Equal(0, labels);
            Assert.False(target.IsFrameActive);
            cache.SubregionRasterHooksForTesting = null;
            Assert.True(cache.TryPresent(fixture.Frame, target));
            Assert.Equal(fullCount, cache.DiagnosticsForTesting.GeneratedImages);
            Assert.True(cache.TryPresent(fixture.Frame, target));
            Assert.Equal(fullCount, cache.DiagnosticsForTesting.GeneratedImages);
        }
        finally { MultiSourceMapFrame.RenderStageObserverForTesting = prior; }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(15.25,1)]
    [InlineData(15.25,1.5)]
    [InlineData(17,1)]
    [InlineData(17,1.5)]
    public async Task ActualFrameUsesSmallRegionsAndReusesThemWithoutSkippingLabels(double zoom,double dpi)
    {
        await WithFrames([View(zoom,dpi)],frames=>
        {
            using var context=new TileLayerPresentationContext(new SkiaTileRenderer(),SKColorType.Rgba8888);
            var labels=0; var maxWidth=0;
            MultiSourceMapFrame.RenderStageObserverForTesting=stage=>{if(stage=="DrawLabels")labels++;};
            try
            {
                context.SubregionRasterHooksForTesting=new SkiaTileRasterTestHooks { AfterSnapshot=image=>maxWidth=Math.Max(maxWidth,image.Width) };
                Draw(context,frames[0]);
                Assert.True(context.UsesSubregionsForTesting);
                var count=context.DiagnosticsForTesting.GeneratedImages;
                Assert.InRange(count,1,4); Assert.InRange(maxWidth,1,920);
                using var scene=context.TryAcquireCompleteScene(frames[0]);
                Assert.NotNull(scene);
                Draw(context,frames[0]);
                Assert.Equal(count,context.DiagnosticsForTesting.GeneratedImages);
                Assert.Equal(2,labels);
            }
            finally { MultiSourceMapFrame.RenderStageObserverForTesting=null; }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(16777217)]
    [InlineData(0)]
    public async Task LowOverLowSwitchUsesFullBudgetAndPreservesExternalScene(long budget)
    {
        await WithFrames([View(14,1),View(17,1.5),View(14,1)],frames=>
        {
            using var context=new TileLayerPresentationContext(new SkiaTileRenderer(),SKColorType.Rgba8888,budget);
            Draw(context,frames[0],budget!=0);
            using var scene=budget==0?null:context.TryAcquireCompleteScene(frames[0]);
            if(budget!=0)Assert.NotNull(scene);
            Draw(context,frames[1]); Assert.True(context.UsesSubregionsForTesting);
            Assert.InRange(context.DiagnosticsForTesting.RetainedBytes,0,budget);
            if(scene is not null)
            {
                using var target=SkiaRenderSurface.CreateOwned(frames[0].Viewport.Metrics);
                target.Canvas.Clear(SKColors.Transparent); scene.Draw(target.Canvas,frames[0].Viewport);
                AssertRed(target,32,32);
            }
            var count=context.DiagnosticsForTesting.GeneratedImages;
            Draw(context,frames[1]);
            if(budget==0)Assert.True(context.DiagnosticsForTesting.GeneratedImages>count);
            else Assert.Equal(count,context.DiagnosticsForTesting.GeneratedImages);
            Draw(context,frames[2],budget!=0);
            Assert.Equal(budget==0,context.UsesSubregionsForTesting);
            Assert.InRange(context.DiagnosticsForTesting.RetainedBytes,0,budget);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task AdmissionAndPreSwitchFaultPreserveOldCacheButGenerationFaultDoesNotRestoreIt()
    {
        await WithFrames([View(14,1),View(17,1.5)],frames=>
        {
            using var context=new TileLayerPresentationContext(new SkiaTileRenderer(),SKColorType.Rgba8888);
            Draw(context,frames[0]); var old=context.DiagnosticsForTesting;
            using(var bad=SkiaRenderSurface.CreateOwned(frames[1].Viewport.Metrics))
            {bad.Canvas.Translate(1,0);Assert.False(context.TryPresent(frames[1],bad));}
            Assert.Equal(old,context.DiagnosticsForTesting);
            var fault=new InvalidOperationException("new-owner");
            context.BeforeOwnerCreationForTesting=()=>throw fault;
            using(var target=SkiaRenderSurface.CreateOwned(frames[1].Viewport.Metrics))
                Assert.Same(fault,Record.Exception(()=>context.TryPresent(frames[1],target)));
            Assert.False(context.UsesSubregionsForTesting); Assert.Equal(old,context.DiagnosticsForTesting);
            context.BeforeOwnerCreationForTesting=null;
            using(var geometry=SkiaRenderSurface.CreateOwned(frames[1].Viewport.Metrics))
            using(var labels=SkiaRenderSurface.CreateOwned(frames[1].Viewport.Metrics))
                Assert.Throws<ObsoleteFrameRenderException>(()=>context.TryPresentSeparated(frames[1],geometry,labels,()=>true));
            Assert.Equal(old,context.DiagnosticsForTesting);
            SKImage? candidate=null;
            context.SubregionRasterHooksForTesting=new SkiaTileRasterTestHooks {AfterSnapshot=image=>{candidate=image;throw fault;}};
            using(var target=SkiaRenderSurface.CreateOwned(frames[1].Viewport.Metrics))
                Assert.Same(fault,Record.Exception(()=>context.TryPresent(frames[1],target)));
            Assert.True(context.UsesSubregionsForTesting); Assert.Equal(0,context.DiagnosticsForTesting.RetainedBytes);
            Assert.NotNull(candidate); Assert.Equal(IntPtr.Zero,candidate.Handle);
            context.SubregionRasterHooksForTesting=null; Draw(context,frames[1]);
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostSwitchObsoleteOrLaterGenerationFaultKeepsOnlyCompletedEntries(bool obsolete)
    {
        var view=View(17,1.5).WithMetrics(new ViewportMetrics(new SizeD(800,64),1.5));
        await WithFrames([view],frames=>
        {
            using var context=new TileLayerPresentationContext(new SkiaTileRenderer(),SKColorType.Rgba8888);
            var images=new List<SKImage>();var abort=false;
            var fault=new InvalidOperationException("second-generation");
            context.SubregionRasterHooksForTesting=new SkiaTileRasterTestHooks {AfterSnapshot=image=>
            {
                images.Add(image);
                if(obsolete)abort=true;
                else if(images.Count==2)throw fault;
            }};
            using var geometry=SkiaRenderSurface.CreateOwned(view.Metrics);
            using var labels=SkiaRenderSurface.CreateOwned(view.Metrics);
            var error=Record.Exception(()=>context.TryPresentSeparated(frames[0],geometry,labels,()=>abort));
            if(obsolete)Assert.IsType<ObsoleteFrameRenderException>(error);
            else Assert.Same(fault,error);
            Assert.True(context.UsesSubregionsForTesting);
            Assert.NotEmpty(images);
            Assert.NotEqual(IntPtr.Zero,images[0].Handle);
            if(!obsolete){Assert.Equal(2,images.Count);Assert.Equal(IntPtr.Zero,images[1].Handle);}
            Assert.Equal((long)images[0].Width*images[0].Height*4,context.DiagnosticsForTesting.RetainedBytes);
            context.Dispose();Assert.Equal(IntPtr.Zero,images[0].Handle);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdmissionPropagatesPinArgumentOutOfRangeInsteadOfFallingBack(bool release)
    {
        using var low=new FixedFrame(14);
        using var high=new FixedFrame(17);
        using var context=new TileLayerPresentationContext(new SkiaTileRenderer(),SKColorType.Rgba8888);
        using(var oldTarget=SkiaRenderSurface.CreateOwned(low.Frame.Viewport.Metrics))Assert.True(context.TryPresent(low.Frame,oldTarget));
        var before=context.DiagnosticsForTesting;
        var fault=new ArgumentOutOfRangeException("pin-fault");
        high.PinFault=fault;high.FailRelease=release;
        using var surface=SkiaRenderSurface.CreateOwned(high.Frame.Viewport.Metrics);
        Assert.Same(fault,Record.Exception(()=>context.TryPresent(high.Frame,surface)));
        Assert.Equal(0,high.Pins);
        Assert.False(context.UsesSubregionsForTesting);
        Assert.Equal(before,context.DiagnosticsForTesting);
    }

    [Fact]
    public void ExcessiveSelectionRejectsBeforeGeneratingAndLeavesOldCacheUnchanged()
    {
        using var low=new FixedFrame(14);
        using var huge=new FixedFrame(30,dataZoom:0,width:512*4097);
        using var context=new TileLayerPresentationContext(new SkiaTileRenderer(),SKColorType.Rgba8888);
        using(var oldTarget=SkiaRenderSurface.CreateOwned(low.Frame.Viewport.Metrics))Assert.True(context.TryPresent(low.Frame,oldTarget));
        var before=context.DiagnosticsForTesting;
        using var smallTarget=SkiaRenderSurface.CreateOwned(64,64);
        Assert.False(context.TryPresent(huge.Frame,smallTarget));
        Assert.Contains("SubregionLayoutOrCount",context.AdmissionDiagnosticForTesting);
        Assert.Equal(before,context.DiagnosticsForTesting);
        Assert.False(context.UsesSubregionsForTesting);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    public void SubregionFramePreservesLayerOrderBoundaryHoleAndActualGlyphInk(double dpi)
    {
        using var fixture=new FixedFrame(17,dpi,labels:true);
        using var context=new TileLayerPresentationContext(new SkiaTileRenderer(),SKColorType.Rgba8888);
        using var target=SkiaRenderSurface.CreateOwned(fixture.Frame.Viewport.Metrics);
        target.Canvas.Clear(SKColors.Transparent);
        var actualLabelCalls=0;
        var prior=SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting;
        SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting=_=>actualLabelCalls++;
        try{Assert.True(context.TryPresent(fixture.Frame,target));}
        finally{SkiaTileRenderer.LabelDrawResourceDiagnosticsForTesting=prior;}
        Assert.True(context.UsesSubregionsForTesting);
        Assert.Equal(1,actualLabelCalls);
        using var image=target.OwnedSurface!.Snapshot();using var pixels=SKBitmap.FromImage(image);
        var seam=(int)(32*dpi);
        // Boundary is parent-local x256, also an internal subregion boundary.
        for(var d=-3;d<=3;d++)
            Assert.Equal(d<0?new SKColor(255,0,0,128):new SKColor(85,0,170,192),pixels.GetPixel(seam+d,(int)(40*dpi)));
        Assert.Equal(0,pixels.GetPixel((int)(8*dpi),(int)(20*dpi)).Alpha); // asymmetric parent-local hole.
        var black=0;
        for(var y=0;y<(int)(18*dpi);y++)for(var x=0;x<(int)(24*dpi);x++)
        {var p=pixels.GetPixel(x,y);if(p.Alpha>200&&p.Red<20&&p.Green<20&&p.Blue<20)black++;}
        Assert.True(black>0,"Nonempty fixed glyph commands must reach the real label renderer.");
    }

    private sealed class FixedFrame:IDisposable
    {
        internal MultiSourceMapFrame Frame{get;}
        internal Exception? PinFault;
        internal bool FailRelease;
        internal int Pins;
        internal Action? OnPinAcquire;
        private readonly SkiaPreparedTile _prepared;
        private readonly GeometryRasterCache _cache=new(0);
        private readonly GeometryRasterBuilder _builder;
        internal FixedFrame(double zoom,double dpi=1,bool labels=false,int dataZoom=14,int width=64,
            bool sceneBackground=false,bool ungrouped=false)
        {
            var background = sceneBackground
                ? """{"id":"ground","type":"background","paint":{"background-color":"#00ff00","background-opacity":0.5}},"""
                : "";
            var style=StyleCompiler.Compile($$$"""
                {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
                {{{background}}}
                {"id":"red","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"rgba(255,0,0,0.5)","fill-outline-color":"rgba(0,0,0,0)"}},
                {"id":"blue","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"rgba(0,0,255,0.5)","fill-outline-color":"rgba(0,0,0,0)"}}]}
                """);
            var tile=new TileId(dataZoom,dataZoom==0?0:8192,dataZoom==0?0:8192);
            var placement=new TilePlacement(tile,0);
            var red=new SKPath{FillType=SKPathFillType.EvenOdd};
            var blue=new SKPath();
            if (sceneBackground)
            {
                red.AddRect(new SKRect(248,168,264,184));
                blue.AddRect(new SKRect(0,0,32,32));
            }
            else
            {
                red.AddRect(new SKRect(0,0,512,512));
                red.AddRect(new SKRect(252,174,254,175));
                blue.AddRect(new SKRect(256,0,512,512));
            }
            _prepared=new SkiaPreparedTile(new PreparedTileKey("s",tile,default,style.Revision,RenderBackendKind.Skia),
                new[]{red,blue}.Select((path,i)=>new SkiaPreparedDrawable(style.Layers[i],
                    [new SkiaExtentBatch(512,[new SkiaPreparedFeature(MvtGeometryKind.Polygon,[path],null,null)])])).ToArray());
            var lease=new PreparedTileLease<SkiaPreparedTile>(_prepared.Key,_=>
            {
                OnPinAcquire?.Invoke();
                if(PinFault is not null&&!FailRelease)throw PinFault;
                Pins++;return new LeaseDrawPin<SkiaPreparedTile>(_prepared,()=>{Pins--;if(PinFault is not null)throw PinFault;});
            },static _=>{});
            var source=new CompositeSourceIdentity(Guid.NewGuid(),"s");
            var secondSource=ungrouped ? new CompositeSourceIdentity(Guid.NewGuid(),"s") : source;
            var items=new[]{0,1}.Select(i=>new SourceLayerFrameItem<SkiaPreparedTile>(
                new CompositePreparedTileKey(i == 0 ? source : secondSource,_prepared.Key),
                i + (sceneBackground ? 1 : 0),placement,lease)).ToArray();
            var center=TileGrid.TileLocalToWorld(new TileLocalPoint(256,176),new TileGeometryContext(placement,512));
            var view=new ViewportSnapshot(new CameraState(center,zoom,0,Insets.Zero),new ViewportMetrics(new SizeD(width,64),dpi));
            var color=style.Layers[0].Fill!.Color;
            var black=StyleCompiler.Compile("""
                {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
                {"id":"black","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"#000000"}}]}
                """).Layers[0].Fill!.Color;
            var placements=labels?new[]{new LabelPlacementResult("fixed-A",new ScreenPoint(12,4),24,0,black,color,1,0,0,
                [new LabelGlyphDrawCommand(65,Enumerable.Repeat((byte)255,16).ToArray(),8,2,8,2,0,0,8,-4,2,0)])}:Array.Empty<LabelPlacementResult>();
            var plan=new ResolvedLabelFramePlan<SkiaPreparedTile>(placements,[]);
            var renderer=new SkiaTileRenderer();_builder=new GeometryRasterBuilder(renderer,_cache);
            Frame=new MultiSourceMapFrame(1,1,1,true,view,renderer,_cache,_builder,style,
                new GeometryRasterSourceBindingIdentity(ungrouped ? [source,secondSource] : [source]),
                items,[lease],plan,default,null,null,null,new CompositePointFrameBuildAttempt());
        }
        public void Dispose(){Frame.Dispose();_cache.Dispose();_prepared.Dispose();}
    }

    [Theory]
    [InlineData("items", 14)]
    [InlineData("groups", 14)]
    [InlineData("subregions", 15)]
    public void AcquiredSceneDrawsBackgroundOnceUnderGeometryInPhysicalPixels(string route, int zoom)
    {
        using var fixture = new FixedFrame(zoom, 1.5, sceneBackground: true, ungrouped: route == "items");
        var viewport = fixture.Frame.Viewport;
        using var cache = new TileLayerPresentationContext(new SkiaTileRenderer(), SKColorType.Rgba8888);
        using (var warm = SkiaRenderSurface.CreateOwned(viewport.Metrics))
            Assert.True(cache.TryPresent(fixture.Frame, warm));
        Assert.Equal(route == "items", fixture.Frame.GetGeometryGroups() is null);
        Assert.Equal(route == "subregions", cache.UsesSubregionsForTesting);
        using var scene = Assert.IsType<SkiaTileImageScene>(cache.TryAcquireCompleteScene(fixture.Frame));
        using var target = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        target.Canvas.Clear(SKColors.Transparent);
        scene.Draw(target.Canvas, viewport);
        using var image = target.OwnedSurface!.Snapshot();
        using var pixels = SKBitmap.FromImage(image);

        // 88 is past the logical width of 64, but within the physical width of 96.
        Assert.Equal(new SKColor(0, 255, 0, 128), pixels.GetPixel(88, 88));
        using var blend = SKSurface.Create(new SKImageInfo(1,1,SKColorType.Rgba8888,SKAlphaType.Premul))!;
        blend.Canvas.Clear(new SKColor(0,255,0,128));
        using var red = new SKPaint { Color = new SKColor(255,0,0,128), BlendMode = SKBlendMode.SrcOver };
        blend.Canvas.DrawRect(0,0,1,1,red);
        using var blended = blend.Snapshot();
        using var expected = SKBitmap.FromImage(blended);
        Assert.Equal(expected.GetPixel(0,0), pixels.GetPixel(48,48));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AcquiredSceneDoesNotPaintWhenViewportIsRejected(bool subregions)
    {
        using var fixture = new FixedFrame(subregions ? 15 : 14, 1.5,
            sceneBackground: true, ungrouped: !subregions);
        var viewport = fixture.Frame.Viewport;
        using var cache = new TileLayerPresentationContext(new SkiaTileRenderer(), SKColorType.Rgba8888);
        using (var warm = SkiaRenderSurface.CreateOwned(viewport.Metrics))
            Assert.True(cache.TryPresent(fixture.Frame, warm));
        using var scene = Assert.IsType<SkiaTileImageScene>(cache.TryAcquireCompleteScene(fixture.Frame));
        using var target = SkiaRenderSurface.CreateOwned(viewport.Metrics);
        target.Canvas.Clear(new SKColor(12,34,56,255));
        using var beforeImage = target.OwnedSurface!.Snapshot();
        using var before = SKBitmap.FromImage(beforeImage);
        var wrongDpi = viewport.WithMetrics(new ViewportMetrics(viewport.Metrics.LogicalSize, 1.25));
        Assert.Throws<ArgumentException>(() => scene.Draw(target.Canvas, wrongDpi));
        using var afterImage = target.OwnedSurface.Snapshot();
        using var after = SKBitmap.FromImage(afterImage);
        Assert.Equal(before.Bytes, after.Bytes);
    }

    [Fact]
    public void CachedSceneNeverGeneratesAndSurvivesRouteSwitchAndPan()
    {
        using var high=new FixedFrame(17,1.5);
        using var low=new FixedFrame(14);
        using var context=new TileLayerPresentationContext(new SkiaTileRenderer(),SKColorType.Rgba8888);
        Assert.Null(context.TryAcquireCompleteScene(high.Frame));
        Assert.Equal(0,context.DiagnosticsForTesting.GeneratedImages);
        using(var target=SkiaRenderSurface.CreateOwned(high.Frame.Viewport.Metrics))Assert.True(context.TryPresent(high.Frame,target));
        var before=context.DiagnosticsForTesting;
        using var scene=context.TryAcquireCompleteScene(high.Frame);
        Assert.NotNull(scene);Assert.Equal(before,context.DiagnosticsForTesting);
        using(var target=SkiaRenderSurface.CreateOwned(low.Frame.Viewport.Metrics))Assert.True(context.TryPresent(low.Frame,target));
        var after=context.DiagnosticsForTesting;
        Assert.Null(context.TryAcquireCompleteScene(high.Frame)); // No switch back to regenerate.
        Assert.Equal(after,context.DiagnosticsForTesting);
        using var reference=scene.AcquireReference();scene.Dispose();context.Dispose();
        var center=TileGrid.TileLocalToWorld(new TileLocalPoint(257,176),new TileGeometryContext(new TilePlacement(new TileId(14,8192,8192),0),512));
        var pan=new ViewportSnapshot(new CameraState(center,17,0,Insets.Zero),high.Frame.Viewport.Metrics);
        using var buffer=SkiaRenderSurface.CreateOwned(pan.Metrics);
        buffer.Canvas.Clear(SKColors.Transparent);reference.Draw(buffer.Canvas,pan);
        using var snapshot=buffer.OwnedSurface!.Snapshot();using var pixels=SKBitmap.FromImage(snapshot);
        Assert.Equal(new SKColor(255,0,0,128),pixels.GetPixel(33,60)); // seam moves left by12 physical pixels.
        Assert.Equal(new SKColor(85,0,170,192),pixels.GetPixel(39,60));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartialMissOrSceneBudgetFailureReleasesAllUntransferredReferences(bool sceneBudgetFailure)
    {
        using var frame=new FixedFrame(17,1.5);
        var regionBytes=772L*772*4;
        using var context=new TileLayerPresentationContext(new SkiaTileRenderer(),SKColorType.Rgba8888,
            sceneBudgetFailure?8*regionBytes:regionBytes,sceneBudgetFailure?1:8*regionBytes);
        var images=new List<SKImage>();
        context.SubregionRasterHooksForTesting=new SkiaTileRasterTestHooks{AfterSnapshot=image=>images.Add(image)};
        using(var target=SkiaRenderSurface.CreateOwned(frame.Frame.Viewport.Metrics))Assert.True(context.TryPresent(frame.Frame,target));
        var before=context.DiagnosticsForTesting;
        var source=frame.Frame;
        var nextCenter=TileGrid.TileLocalToWorld(new TileLocalPoint(320,176),new TileGeometryContext(source.Items[0].Placement,512));
        var nextView=new ViewportSnapshot(new CameraState(nextCenter,17,0,Insets.Zero),source.Viewport.Metrics);
        using var rasterCache=new GeometryRasterCache(0);
        var renderer=new SkiaTileRenderer();
        using var shifted=new MultiSourceMapFrame(1,1,1,true,nextView,renderer,rasterCache,new GeometryRasterBuilder(renderer,rasterCache),
            new object(),new GeometryRasterSourceBindingIdentity([source.Items[0].Key.Source]),source.Items,[],
            new ResolvedLabelFramePlan<SkiaPreparedTile>([],[]),default,null,null,null,new CompositePointFrameBuildAttempt());
        Assert.Null(context.TryAcquireCompleteScene(sceneBudgetFailure?source:shifted));
        Assert.Equal(before,context.DiagnosticsForTesting);
        Assert.Equal((0L,0),context.SceneProtectionForTesting);
        context.Dispose();Assert.All(images,image=>Assert.Equal(IntPtr.Zero,image.Handle));
    }

    [Theory]
    [InlineData("acquire")]
    [InlineData("release")]
    [InlineData("reentry")]
    public void CachedSceneFaultDoesNotLeakReferencesOrAlterOwner(string mode)
    {
        using var fixture=new FixedFrame(17,1.5);
        using var context=new TileLayerPresentationContext(new SkiaTileRenderer(),SKColorType.Rgba8888);
        var images=new List<SKImage>();
        context.SubregionRasterHooksForTesting=new SkiaTileRasterTestHooks{AfterSnapshot=image=>images.Add(image)};
        using(var target=SkiaRenderSurface.CreateOwned(fixture.Frame.Viewport.Metrics))Assert.True(context.TryPresent(fixture.Frame,target));
        var before=context.DiagnosticsForTesting;
        var fault=new ArgumentOutOfRangeException("cached-pin");
        if(mode=="reentry")fixture.OnPinAcquire=()=>context.Dispose();
        else{fixture.PinFault=fault;fixture.FailRelease=mode=="release";}
        var error=Record.Exception(()=>context.TryAcquireCompleteScene(fixture.Frame));
        if(mode=="reentry")Assert.IsType<InvalidOperationException>(error);else Assert.Same(fault,error);
        Assert.Equal(0,fixture.Pins);Assert.Equal(before,context.DiagnosticsForTesting);
        Assert.Equal((0L,0),context.SceneProtectionForTesting);
        fixture.OnPinAcquire=null;fixture.PinFault=null;
        using(var scene=context.TryAcquireCompleteScene(fixture.Frame))Assert.NotNull(scene);
        context.Dispose();Assert.All(images,image=>Assert.Equal(IntPtr.Zero,image.Handle));
    }

    private static void Draw(TileLayerPresentationContext context,MultiSourceMapFrame frame,bool admitted=true)
    {
        using var target=SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        target.Canvas.Clear(SKColors.Transparent);
        Assert.Equal(admitted,context.TryPresent(frame,target));
        if(admitted)AssertRed(target,(int)(32*frame.Viewport.Metrics.DeviceScale),(int)(32*frame.Viewport.Metrics.DeviceScale));
    }
    private static void AssertRed(SkiaRenderSurface target,int x,int y)
    {
        using var image=target.OwnedSurface!.Snapshot();using var pixels=SKBitmap.FromImage(image);
        Assert.Equal(new SKColor(255,0,0,128),pixels.GetPixel(x,y));
    }
    private static ViewportSnapshot View(double zoom,double dpi)
    {
        var center=TileGrid.TileLocalToWorld(new TileLocalPoint(272,176),new TileGeometryContext(new TilePlacement(new TileId(14,8192,8192),0),512));
        return new(new CameraState(center,zoom,0,Insets.Zero),new ViewportMetrics(new SizeD(64,64),dpi));
    }
    private static async Task WithFrames(ViewportSnapshot[] views,Action<List<MultiSourceMapFrame>> action)
    {
        const string json="""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"red","type":"fill","source":"s","source-layer":"land","paint":{"fill-color":"rgba(255,0,0,0.5)","fill-outline-color":"rgba(0,0,0,0)"}}]}
            """;
        var style=StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json),new StyleBaseLocation("base"));
        using var changed=new SemaphoreSlim(0);using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var session=new MultiSourceMapSession(views[0],new SkiaTileRenderer(),new TileLoadCoordinatorOptions(1,1,8)
            {Decoder=static _=>MvtDecoder.Decode(Convert.FromHexString("1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802"))});
        session.FrameInvalidated+=(_,_)=>changed.Release();
        session.SetContent(style.Style,new StyleRuntimeBinding(style,new NoAssets()),[new(new CompositeSourceIdentity(Guid.NewGuid(),"s"),new Source())]);
        session.Start();var frames=new List<MultiSourceMapFrame>();
        try
        {
            foreach(var view in views)
            {
                session.SetViewport(view);
                while(true)
                {
                    var frame=session.TryAcquireFrame();
                    if(frame is not null)
                    {if(frame.IsComplete&&frame.Items.Count>0&&frame.Viewport==view){frames.Add(frame);break;}frame.Dispose();}
                    await changed.WaitAsync(timeout.Token);
                }
            }
            action(frames);
        }
        finally{foreach(var frame in frames)frame.Dispose();}
    }
    private sealed class Source:IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor{get;}=new("s",new TilePyramidSpec(14,14,false));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile,CancellationToken cancellationToken)=>new(MvtFetchResult.FromData(tile,[1]));
    }
    private sealed class NoAssets:IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request,CancellationToken cancellationToken)=>ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request,CancellationToken cancellationToken)=>ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
