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
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("multi-source")]
    [InlineData("image-budget")]
    [InlineData("hosting-default")]
    public async Task RemainingDirectRenderEntriesDrawGeometry(string entry)
    {
        var ids = entry == "multi-source" ? new[] { "s", "t" } : new[] { "s" };
        var sourcesJson = string.Join(",", ids.Select(id => $"\"{id}\":{{\"type\":\"vector\",\"tiles\":[\"unused\"]}}"));
        var layersJson = string.Join(",", ids.Select(id =>
            $"{{\"id\":\"{id}\",\"type\":\"fill\",\"source\":\"{id}\",\"source-layer\":\"land\",\"paint\":{{\"fill-color\":\"#ff0000\"}}}}"));
        var style = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(
            $"{{\"version\":8,\"sources\":{{{sourcesJson}}},\"layers\":[{layersJson}]}}"), new StyleBaseLocation("base"));
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(272.0 / 512 * span, -176.0 / 512 * span), 14, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(64, 64), 1));
        var options = new TileLoadCoordinatorOptions(1, 1, 2) { Decoder = static _ => Geometry() };
        // The default is asserted below, rather than silently using it as test setup.
        await using var session = entry == "hosting-default"
            ? new MultiSourceMapSession(viewport, coordinatorOptions: options)
            : new MultiSourceMapSession(viewport, coordinatorOptions: options,
                enableRetainedTilePresentation: true, retainedTilePixelBudget: entry == "image-budget" ? 1 : 64L * 1024 * 1024);
        Assert.Equal(entry != "hosting-default", session.TileLayerContextForTesting is not null);
        session.SetContent(style.Style, new StyleRuntimeBinding(style, new NoAssets()),
            ids.Select(id => new MultiSourceBranchBinding(new CompositeSourceIdentity(Guid.NewGuid(), id), new Source(id))).ToArray());
        session.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var branch in session.BranchesForTesting)
            foreach (var target in branch.CurrentSubmission.Targets)
                Assert.Equal(TileLoadOutcomeKind.Ready,
                    (await branch.CurrentSubmission.Handle!.WaitForOutcomeAsync(target.Tile, timeout.Token)).Kind);
        using var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        Assert.True(frame.IsComplete);
        Assert.NotEmpty(frame.Items);
        var directBegins = 0;
        var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
        try
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
            { if (stage == "BeginFrame") directBegins++; };
            using var surface = SkiaRenderSurface.CreateOwned(viewport.Metrics);
            frame.Render(surface);
            Assert.Equal(1, directBegins);
            using var image = surface.OwnedSurface!.Snapshot();
            using var bitmap = SKBitmap.FromImage(image);
            Assert.Contains(bitmap.Pixels, pixel => pixel.Red > 200 && pixel.Green < 20 && pixel.Alpha > 200);
            if (entry == "image-budget")
            {
                Assert.Equal((0L, 1L), session.TileLayerContextForTesting!.PathCountsForTesting);
                Assert.Contains("Budget", session.TileLayerContextForTesting.AdmissionDiagnosticForTesting);
            }
            if (entry == "multi-source")
                Assert.Equal((0L, 0L), session.TileLayerContextForTesting!.PathCountsForTesting);
        }
        finally { MultiSourceMapFrame.RenderStageObserverForTesting = previous; }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeparatePanFramesReuseTileImagesAtEachRequestedViewport(bool bounded)
    {
        const string json = """
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
             {"id":"red","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
             {"id":"blue","type":"fill","source":"s","source-layer":"land",
              "paint":{"fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var a = new TileId(14, 8192, 8192);
        var b = new TileId(14, 8193, 8192);
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        ViewportSnapshot At(int left) => new(
            new CameraState(new WorldXY((left + 384.0) / 512 * span, -256.0 / 512 * span), 14, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(768, 256), 1));
        var renderer = new SkiaTileRenderer();
        using var changed = new SemaphoreSlim(0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var session = new MultiSourceMapSession(At(128), renderer,
            new TileLoadCoordinatorOptions(1, 1, 4) { Decoder = static _ => Geometry() });
        session.FrameInvalidated += (_, _) => changed.Release();
        var source = new CompositeSourceIdentity(Guid.Parse("14272f61-b1b4-4271-91d4-c9fd42f660e2"), "s");
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoAssets()), [new(source, new Source())]);
        session.Start();
        var frames = new List<MultiSourceMapFrame>();
        var lefts = new[] { 128, 192, 128 };
        try
        {
            foreach (var left in lefts)
            {
                var requested = At(left);
                session.SetViewport(requested);
                while (true)
                {
                    var candidate = session.TryAcquireFrame();
                    if (candidate is not null)
                    {
                        if (candidate.IsComplete && candidate.Items.Count == 4
                            && candidate.Viewport.Camera == requested.Camera
                            && candidate.Viewport.Metrics == requested.Metrics)
                        { frames.Add(candidate); break; }
                        candidate.Dispose();
                    }
                    await changed.WaitAsync(timeout.Token);
                }
            }
            Assert.NotSame(frames[0], frames[1]);
            Assert.NotSame(frames[1], frames[2]);
            Assert.NotSame(frames[0], frames[2]);
            // All acquisition awaits are over. Owner and render frames stay on this thread.
            using var pa = renderer.PrepareTile("s", a, Geometry(), context.Style, default);
            using var pb = renderer.PrepareTile("s", b, Geometry(), context.Style, default);
            var info = new SKImageInfo(768, 256, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var owner = new SkiaTileLayerImages(renderer, info.ColorType,
                maxRetainedPixelBytes: (bounded ? 2 : 4) * SkiaTileLayerImages.ImagePixelBytes);
            var retained = new Dictionary<(TileId, int), SKImage>();
            var expectedItems = new[] { (new TilePlacement(a, 0), 0), (new TilePlacement(b, 0), 0),
                (new TilePlacement(a, 0), 1), (new TilePlacement(b, 0), 1) };
            for (var index = 0; index < frames.Count; index++)
            {
                var frame = frames[index];
                Assert.Equal(expectedItems, frame.Items.Select(i => (i.Placement, i.DocumentLayerIndex)).ToArray());
                Assert.All(frame.Items, item => Assert.Equal(source, item.Key.Source));
                if (bounded) owner.PrepareBoundedWorkingSet(frame.Items.Select(item =>
                    new SkiaTileLayerLeasePresentationItem(item.Lease, item.Placement, item.DocumentLayerIndex)).ToArray());
                using var actualSurface = SKSurface.Create(info);
                actualSurface.Canvas.Clear(SKColors.White);
                using (var target = SkiaRenderSurface.Borrow(actualSurface.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
                    frame.RenderWithRetainedTilesForTesting(target, owner, bounded);
                Assert.Equal(bounded ? 2 : 4, owner.GeneratedImageCount);
                Assert.Equal(bounded ? 2 * (index + 1) : 0, owner.TemporaryImageCount);
                foreach (var item in frame.Items)
                {
                    Assert.False(item.Lease.IsDisposed);
                    if (bounded && item.DocumentLayerIndex == 1) continue;
                    var key = (item.Placement.Tile, item.DocumentLayerIndex);
                    var image = owner.GetOrCreate(item.Lease, item.Placement, item.DocumentLayerIndex);
                    retained.TryAdd(key, image);
                    Assert.Same(retained[key], image);
                }
                using var direct = SKSurface.Create(info);
                direct.Canvas.Clear(SKColors.White);
                using (var target = SkiaRenderSurface.Borrow(direct.Canvas, new SizeD(768, 256), new PhysicalPoint(0, 0)))
                using (var renderFrame = renderer.BeginFrame(target, At(lefts[index])))
                    foreach (var layer in new[] { 0, 1 })
                    {
                        renderer.DrawTileLayerSlice(renderFrame, pa, new(a, 0), layer);
                        renderer.DrawTileLayerSlice(renderFrame, pb, new(b, 0), layer);
                    }
                using var actualImage = actualSurface.Snapshot();
                using var directImage = direct.Snapshot();
                using var actual = SKBitmap.FromImage(actualImage);
                using var expected = SKBitmap.FromImage(directImage);
                foreach (var x in new[] { 264 - lefts[index], 776 - lefts[index] })
                {
                    Assert.Equal(new SKColor(127, 63, 191, 255), actual.GetPixel(x, 40));
                    Assert.Equal(SKColors.White, actual.GetPixel(x, 0)); // local y128, above geometry y160.
                }
                Assert.Equal(expected.Pixels, actual.Pixels);
            }
            owner.Dispose();
            Assert.All(frames.SelectMany(f => f.Items), item => Assert.False(item.Lease.IsDisposed));
        }
        finally
        {
            foreach (var frame in frames) frame.Dispose();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReadyHostingItemsFeedRetainedPresentationWithoutReselectingCoverage()
        => await VerifyPresentation(integrated: false);

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ExplicitRetainedRenderMatchesDefaultAndRestoresGateAfterBudgetFailure()
        => await VerifyPresentation(integrated: true);

    private static async Task VerifyPresentation(bool integrated)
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
        void AssertDefaultRender()
        {
            using var ordinary = SKSurface.Create(info);
            ordinary.Canvas.Clear(SKColors.White);
            using (var target = SkiaRenderSurface.Borrow(ordinary.Canvas, new SizeD(64, 64), new PhysicalPoint(0, 0)))
            {
                var matrix = ordinary.Canvas.TotalMatrix;
                var clip = ordinary.Canvas.DeviceClipBounds;
                var saves = ordinary.Canvas.SaveCount;
                frame.Render(target);
                Assert.Equal(matrix, ordinary.Canvas.TotalMatrix);
                Assert.Equal(clip, ordinary.Canvas.DeviceClipBounds);
                Assert.Equal(saves, ordinary.Canvas.SaveCount);
            }
            using var image = ordinary.Snapshot();
            using var pixels = SKBitmap.FromImage(image);
            Assert.Equal(expected.Pixels, pixels.Pixels);
        }
        if (integrated) AssertDefaultRender();
        SKImage[]? retained = null;
        for (var repeat = 0; repeat < 2; repeat++)
        {
            using var result = SKSurface.Create(info);
            result.Canvas.Clear(SKColors.White);
            if (integrated)
            {
                using var target = SkiaRenderSurface.Borrow(result.Canvas, new SizeD(64, 64), new PhysicalPoint(0, 0));
                Assert.Equal(new PhysicalPoint(0, 0), target.ViewportOriginPhysical);
                Assert.Equal(1, frame.Viewport.Metrics.DeviceScale);
                Assert.Equal(SKMatrix.Identity, result.Canvas.TotalMatrix);
                var clip = result.Canvas.DeviceClipBounds;
                var saves = result.Canvas.SaveCount;
                frame.RenderWithRetainedTilesForTesting(target, owner);
                Assert.Equal(SKMatrix.Identity, result.Canvas.TotalMatrix);
                Assert.Equal(clip, result.Canvas.DeviceClipBounds);
                Assert.Equal(saves, result.Canvas.SaveCount);
            }
            else SkiaTileLayerPresentation.Draw(result.Canvas, frame.Viewport, owner, items);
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
        if (integrated)
        {
            AssertDefaultRender();
            using var emptyOwner = new SkiaTileLayerImages(renderer, info.ColorType, maxRetainedPixelBytes: 0);
            using var failed = SKSurface.Create(info);
            failed.Canvas.Clear(SKColors.Lime);
            var clip = failed.Canvas.DeviceClipBounds;
            var saves = failed.Canvas.SaveCount;
            using (var target = SkiaRenderSurface.Borrow(failed.Canvas, new SizeD(64, 64), new PhysicalPoint(0, 0)))
                Assert.Throws<InvalidOperationException>(() => frame.RenderWithRetainedTilesForTesting(target, emptyOwner));
            Assert.Equal(0, emptyOwner.GeneratedImageCount);
            Assert.Equal(SKMatrix.Identity, failed.Canvas.TotalMatrix);
            Assert.Equal(clip, failed.Canvas.DeviceClipBounds);
            Assert.Equal(saves, failed.Canvas.SaveCount);
            using var failedImage = failed.Snapshot();
            using var failedPixels = SKBitmap.FromImage(failedImage);
            Assert.All(failedPixels.Pixels, color => Assert.Equal(SKColors.Lime, color));
            AssertDefaultRender(); // Gate released despite geometry failure; no fallback draw took place.
        }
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

    private sealed class Source(string id = "s") : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(14, 14, false));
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
