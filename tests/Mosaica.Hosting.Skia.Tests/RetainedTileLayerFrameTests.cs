using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class RetainedTileLayerFrameTests
{
    [Fact]
    public async Task ReadyHostingItemsFeedRetainedPresentationWithoutReselectingCoverage()
    {
        const string json = """
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},
             "layers":[
              {"id":"red","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
              {"id":"blue","type":"fill","source":"s","source-layer":"land",
               "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var tile = new TileId(14, 8192, 8192);
        var placement = new TilePlacement(tile, 0);
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(272.0 / 512 * span, -176.0 / 512 * span), 14, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(64, 64), 1));
        var renderer = new SkiaTileRenderer();
        // The semaphore outlives session shutdown, including any final notifications.
        using var changed = new SemaphoreSlim(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var session = new MultiSourceMapSession(viewport, renderer,
            new TileLoadCoordinatorOptions(1, 1, 2) { Decoder = static _ => Geometry() });
        session.FrameInvalidated += (_, _) => changed.Release();
        var source = new CompositeSourceIdentity(Guid.Parse("323fe28c-56ee-4cdd-9c35-e6efa85b62b1"), "s");
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoAssets()), [new(source, new Source())]);
        session.Start();
        MultiSourceMapFrame ready;
        while (true)
        {
            var candidate = session.TryAcquireFrame();
            if (candidate is not null)
            {
                if (candidate.IsComplete && candidate.Items.Count == 2) { ready = candidate; break; }
                candidate.Dispose();
            }
            await changed.WaitAsync(timeout.Token);
        }
        using var frame = ready;
        // No awaits from owner construction to owner/frame disposal.
        using var referencePrepared = renderer.PrepareTile("s", tile, Geometry(), context.Style, default);
        var info = new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var owner = new SkiaTileLayerImages(renderer, info.ColorType);
        Assert.True(frame.IsComplete);
        Assert.Empty(frame.LabelPlanForTesting.Placements);
        Assert.Equal(new[] { (placement, 0), (placement, 1) },
            frame.Items.Select(i => (i.Placement, i.DocumentLayerIndex)).ToArray());
        Assert.All(frame.Items, item => Assert.Equal(source, item.Key.Source));
        var items = frame.Items.Select(item => new SkiaTileLayerLeasePresentationItem(
            item.Lease, item.Placement, item.DocumentLayerIndex)).ToArray();
        for (var i = 0; i < items.Length; i++) Assert.Same(frame.Items[i].Lease, items[i].Lease);
        using var direct = SKSurface.Create(info);
        direct.Canvas.Clear(SKColors.White);
        using (var target = SkiaRenderSurface.Borrow(direct.Canvas, new SizeD(64, 64), new PhysicalPoint(0, 0)))
        using (var renderFrame = renderer.BeginFrame(target, viewport))
        {
            renderer.DrawTileLayerSlice(renderFrame, referencePrepared, placement, 0);
            renderer.DrawTileLayerSlice(renderFrame, referencePrepared, placement, 1);
        }
        using var expectedImage = direct.Snapshot();
        using var expected = SKBitmap.FromImage(expectedImage);
        SKImage[]? retained = null;
        for (var repeat = 0; repeat < 2; repeat++)
        {
            using var result = SKSurface.Create(info);
            result.Canvas.Clear(SKColors.White);
            SkiaTileLayerPresentation.Draw(result.Canvas, frame.Viewport, owner, items);
            Assert.Equal(2, owner.GeneratedImageCount);
            var images = items.Select(item => owner.GetOrCreate(item.Lease, item.Placement, item.DocumentLayerIndex)).ToArray();
            if (retained is not null)
                for (var i = 0; i < 2; i++) Assert.Same(retained[i], images[i]);
            retained = images;
            using var actualImage = result.Snapshot();
            using var actual = SKBitmap.FromImage(actualImage);
            Assert.Equal(new SKColor(127, 63, 191, 255), actual.GetPixel(24, 24));
            Assert.Equal(SKColors.White, actual.GetPixel(63, 63));
            Assert.Equal(expected.Pixels, actual.Pixels);
        }
        owner.Dispose();
        using var after = SKSurface.Create(info);
        after.Canvas.Clear(SKColors.White);
        using (var target = SkiaRenderSurface.Borrow(after.Canvas, new SizeD(64, 64), new PhysicalPoint(0, 0)))
        using (var renderFrame = renderer.BeginFrame(target, viewport))
            foreach (var item in frame.Items)
            {
                Assert.False(item.Lease.IsDisposed);
                renderer.DrawTileLayerSlice(renderFrame, item.Lease, item.Placement, item.DocumentLayerIndex);
            }
        using var afterImage = after.Snapshot();
        using var afterPixels = SKBitmap.FromImage(afterImage);
        Assert.Equal(expected.Pixels, afterPixels.Pixels);
    }

    // MVT v2 land/extent512 polygon: (256,160),(288,160),(288,192),(256,192),close.
    // Decode through the public boundary; Hosting tests do not construct Core's internal models.
    private static DecodedVectorTile Geometry() => MvtDecoder.Decode(Convert.FromHexString(
        "1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802"));

    private sealed class Source : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new("s", new TilePyramidSpec(14, 14, false));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
            => new(MvtFetchResult.FromData(tile, [1]));
    }

    private sealed class NoAssets : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
