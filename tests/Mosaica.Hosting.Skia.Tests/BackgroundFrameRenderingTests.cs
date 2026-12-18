using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;
using Mosaica.Control;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class BackgroundFrameRenderingTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(15.25, 1)]
    [InlineData(17, 1.5)]
    public async Task ActualSubregionMissAndHitMatchCanonicalWithOneBackground(double zoom, double dpi)
    {
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint(272, 176),
            new TileGeometryContext(new TilePlacement(new TileId(14, 8192, 8192), 0), 512));
        var view = new ViewportSnapshot(new CameraState(center, zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(64, 64), dpi));
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["unused"]}},"layers":[
            {"id":"bg","type":"background","paint":{"background-color":"#0000ff80"}},
            {"id":"land","type":"fill","source":"s","source-layer":"land",
             "paint":{"fill-color":"#ff000080","fill-outline-color":"#00000000"}}]}
            """), new StyleBaseLocation("base"));
        await using var session = new MultiSourceMapSession(view, new SkiaTileRenderer(),
            new TileLoadCoordinatorOptions(1, 1, 8) { Decoder = static _ => MvtDecoder.Decode(Convert.FromHexString(
                "1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802")) });
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new UnusedResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "s"), new OverzoomSource())]);
        session.Start();
        MultiSourceMapFrame? frame = null;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var candidate = session.TryAcquireFrame();
            if (candidate is { IsComplete: true } && candidate.Items.Count > 0) { frame = candidate; break; }
            candidate?.Dispose(); await Task.Delay(10);
        }
        Assert.NotNull(frame);
        using (frame)
        using (var canonical = SkiaRenderSurface.CreateOwned(view.Metrics))
        using (var cache = new TileLayerPresentationContext(new SkiaTileRenderer(), SKColorType.Rgba8888))
        {
            canonical.Canvas.Clear(SKColors.Transparent); frame!.Render(canonical);
            using var expectedImage = canonical.OwnedSurface!.Snapshot();
            using var expected = SKBitmap.FromImage(expectedImage);
            var generated = 0;
            for (var pass = 0; pass < 2; pass++)
            {
                using var geometry = SkiaRenderSurface.CreateOwned(view.Metrics);
                using var labels = SkiaRenderSurface.CreateOwned(view.Metrics);
                geometry.Canvas.Clear(SKColors.Transparent); labels.Canvas.Clear(SKColors.Transparent);
                Assert.True(cache.TryPresentSeparated(frame, geometry, labels, null));
                Assert.True(cache.UsesSubregionsForTesting);
                using var image = geometry.OwnedSurface!.Snapshot(); using var actual = SKBitmap.FromImage(image);
                Assert.Equal(expected.Pixels, actual.Pixels);
                Assert.All(actual.Pixels, pixel => Assert.Equal((byte)192, pixel.Alpha));
                using var textImage = labels.OwnedSurface!.Snapshot(); using var text = SKBitmap.FromImage(textImage);
                Assert.All(text.Pixels, pixel => Assert.Equal(0, pixel.Alpha));
                if (pass == 0) { generated = cache.DiagnosticsForTesting.GeneratedImages; Assert.True(generated > 0); }
                else Assert.Equal(generated, cache.DiagnosticsForTesting.GeneratedImages);
            }
        }
    }

    [Fact]
    public async Task SessionZoomChangeUpdatesBackgroundButDoesNotMutateOldFrame()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{},"layers":[{"id":"bg","type":"background",
            "paint":{"background-color":{"stops":[[0,"#ff0000"],[2,"#0000ff"]]}}}]}
            """);
        await using var session = new MapSession(Viewport(0));
        session.SetStyle(style); session.Start();
        using var old = session.TryAcquireFrame(); Assert.NotNull(old);
        session.SetCamera(Viewport(2).Camera);
        using var current = session.TryAcquireFrame(); Assert.NotNull(current);
        Assert.True(current!.SubmissionRevision > old!.SubmissionRevision);
        foreach (var (frame, color) in new[] { (old, SKColors.Red), (current, SKColors.Blue) })
        {
            using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            surface.Canvas.Clear(SKColors.Transparent); frame.Render(surface);
            using var image = surface.OwnedSurface!.Snapshot(); using var bitmap = SKBitmap.FromImage(image);
            Assert.Equal(color, bitmap.GetPixel(16, 16));
        }
    }

    private sealed class OverzoomSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new("s", new TilePyramidSpec(14, 14, false));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromData(tile, [1]));
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleSessionRetiresBackgroundFrameSupersededDuringConstruction(bool throwDuringConstruction)
    {
        var context = Context();
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new UnusedResolver()));
        session.Start();
        var runtime = Assert.IsType<SymbolPreparationRuntime>(((IMapSessionDiagnosticsBridge)session).RuntimeObject);
        var previous = MapFrame.ConstructorObserverForTesting;
        MapFrame.ConstructorObserverForTesting = () =>
        {
            session.SetStyle(Context("#0000ff").Style);
            if (throwDuringConstruction) throw new InvalidOperationException("constructor injection");
        };
        try
        {
            if (throwDuringConstruction) Assert.Throws<InvalidOperationException>(() => session.TryAcquireFrame());
            else Assert.Null(session.TryAcquireFrame());
        }
        finally { MapFrame.ConstructorObserverForTesting = previous; }
        await runtime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        using var current = session.TryAcquireFrame();
        Assert.NotNull(current);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task TileCacheMissAndHitDoNotAccumulateBackgroundAlpha()
    {
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{"source":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"bg","type":"background","paint":{"background-color":"#0000ff80"}},
            {"id":"land","type":"fill","source":"source","source-layer":"land",
             "paint":{"fill-color":"#00ff00","fill-opacity":0.5}}]}
            """), new StyleBaseLocation("base"));
        await using var session = new MultiSourceMapSession(Viewport());
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new UnusedResolver()),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "source"), new HeadlessRenderTests.DataSource())]);
        session.Start();
        MultiSourceMapFrame? frame = null;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var candidate = session.TryAcquireFrame();
            if (candidate is { IsComplete: true } && candidate.Items.Count > 0) { frame = candidate; break; }
            candidate?.Dispose();
            await Task.Delay(10);
        }
        Assert.NotNull(frame);
        using (frame)
        using (var owner = new SkiaTileLayerImages(new SkiaTileRenderer(), SKColorType.Rgba8888))
        using (var normal = SkiaRenderSurface.CreateOwned(Viewport().Metrics))
        {
            normal.Canvas.Clear(SKColors.Transparent);
            frame!.Render(normal);
            using var normalImage = normal.OwnedSurface!.Snapshot();
            using var expected = SKBitmap.FromImage(normalImage);
            var generated = 0;
            for (var pass = 0; pass < 2; pass++)
            {
                using var target = SkiaRenderSurface.CreateOwned(Viewport().Metrics);
                target.Canvas.Clear(SKColors.Transparent);
                frame.RenderWithRetainedTilesForTesting(target, owner);
                using var image = target.OwnedSurface!.Snapshot();
                using var actual = SKBitmap.FromImage(image);
                Assert.Equal(expected.Pixels, actual.Pixels);
                Assert.All(actual.Pixels, pixel => Assert.InRange(pixel.Alpha, (byte)128, (byte)192));
                if (pass == 0) { generated = owner.GeneratedImageCount; Assert.True(generated > 0); }
                else Assert.Equal(generated, owner.GeneratedImageCount);
            }
        }
    }

    [Fact]
    public async Task OrderedTranslucentBackgroundsMatchNormalAndSeparatedComposition()
    {
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{},"layers":[
            {"id":"red","type":"background","paint":{"background-color":"#ff0000","background-opacity":0.5}},
            {"id":"blue","type":"background","paint":{"background-color":"#0000ff","background-opacity":0.5}}]}
            """), new StyleBaseLocation("base"));
        await using var session = new MultiSourceMapSession(Viewport());
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new UnusedResolver()), []);
        session.Start();
        using var frame = session.TryAcquireFrame();
        Assert.NotNull(frame);
        using var normal = SkiaRenderSurface.CreateOwned(Viewport().Metrics);
        using var geometry = SkiaRenderSurface.CreateOwned(Viewport().Metrics);
        using var labels = SkiaRenderSurface.CreateOwned(Viewport().Metrics);
        normal.Canvas.Clear(SKColors.Transparent); geometry.Canvas.Clear(SKColors.Transparent); labels.Canvas.Clear(SKColors.Transparent);
        frame!.Render(normal);
        frame.RenderSeparated(geometry, labels);
        using var labelImage = labels.OwnedSurface!.Snapshot();
        geometry.Canvas.DrawImage(labelImage, 0, 0);
        using var expectedImage = normal.OwnedSurface!.Snapshot();
        using var actualImage = geometry.OwnedSurface!.Snapshot();
        using var expected = SKBitmap.FromImage(expectedImage);
        using var actual = SKBitmap.FromImage(actualImage);
        Assert.Equal(expected.Pixels, actual.Pixels);
        // Independent SrcOver expectation: blue half over red half, not
        // two opaque clears and not alpha accumulated once per tile.
        var center = actual.GetPixel(16, 16);
        Assert.Equal((byte)192, center.Alpha);
        Assert.InRange(center.Red, (byte)84, (byte)86);
        Assert.Equal((byte)0, center.Green);
        Assert.InRange(center.Blue, (byte)169, (byte)171);
    }

    [Fact]
    public async Task BackgroundThenGeometryFailureRestoresCanvasBoundary()
    {
        var context = Context();
        await using var session = new MultiSourceMapSession(Viewport());
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new UnusedResolver()), []);
        session.Start();
        using var frame = session.TryAcquireFrame();
        Assert.NotNull(frame);
        using var surface = SkiaRenderSurface.CreateOwned(Viewport().Metrics);
        surface.Canvas.Clear(SKColors.Transparent);
        var matrix = surface.Canvas.TotalMatrix;
        var clip = surface.Canvas.DeviceClipBounds;
        var failure = new InvalidOperationException("geometry after background");
        var error = Assert.Throws<InvalidOperationException>(() =>
            frame!.RenderWithSubregions(surface, null, null, _ => throw failure));
        Assert.Same(failure, error);
        Assert.Equal(matrix, surface.Canvas.TotalMatrix);
        Assert.Equal(clip, surface.Canvas.DeviceClipBounds);
        frame!.Dispose();
        Assert.Equal(1, frame.DisposeCountForTesting);
        Assert.True(frame.LabelPlanForTesting.IsDisposed);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PublicHeadlessCompletesBackgroundOnlyWithoutFetchingUnusedAssets()
    {
        var context = Context("#123456");
        var resolver = new UnusedResolver();
        var declarations = new[] { new AttributionDeclarationInput(AttributionInputKind.Caller, 0,
            AttributionDeclaration.NotRequired("test background")) };
        var assets = new[] {
            MapAssetBinding.CreateCaller(AttributionResourceKind.Glyphs, context.Style.Glyphs!, context.Style.Glyphs!, AttributionResourceOriginKind.Caller, declarations),
            MapAssetBinding.CreateCaller(AttributionResourceKind.Sprite, context.Style.Sprite!, context.Style.Sprite!, AttributionResourceOriginKind.Caller, declarations) };
        var content = new MapContent([], MapStyleBinding.Create(context.Style, declarations),
            new StyleRuntimeBinding(context, resolver), assets, AttributionPolicy.RequireResolved);
        await using var adapter = new SnapshotAdapter();
        await using var model = new MapModel(adapter, new MapCamera(new LngLat(0, 0), 0), new MapViewport(32, 32, 1));
        model.SetContent(content);
        await model.StartAsync();
        await using var renderer = new HeadlessMapRenderer();
        var result = await renderer.RenderAsync(model.Snapshot, new HeadlessRenderOptions(
            HeadlessAttributionOutput.AdjacentManifest, HeadlessFrameReadiness.CompleteVisibleTiles,
            TimeSpan.FromSeconds(5)));
        Assert.True(result.IsComplete);
        using var pixels = SKBitmap.Decode(result.ImageBytes.ToArray());
        Assert.NotNull(pixels);
        Assert.Equal(new SKColor(0x12, 0x34, 0x56), pixels.GetPixel(16, 16));
        Assert.Equal(0, resolver.Calls);
    }

    private static ViewportSnapshot Viewport(double zoom = 0) => new(
        new CameraState(new WorldXY(0, 0), zoom, 0, Insets.Zero), new ViewportMetrics(new SizeD(32, 32), 1));
    private static StyleDocumentContext Context(string color = "#ff000080") => StyleDocumentContext.Load(
        System.Text.Encoding.UTF8.GetBytes("""
        {"version":8,"sources":{},"glyphs":"unused/{fontstack}/{range}.pbf","sprite":"unused",
        "layers":[{"id":"bg","type":"background","paint":{"background-color":"COLOR"}}]}
        """.Replace("COLOR", color)), new StyleBaseLocation("base"));

    [Trait("Category", "E2E")]
    [Fact]
    public async Task SingleSessionBackgroundWithoutSourceSurvivesStyleChangeAndStop()
    {
        await using var session = new MapSession(Viewport());
        var notification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameInvalidated += (_, _) => notification.TrySetResult();
        session.SetStyle(Context().Style);
        session.Start();
        await notification.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var old = session.TryAcquireFrame();
        Assert.NotNull(old);
        session.SetStyle(Context("#0000ff").Style);
        using var current = session.TryAcquireFrame();
        Assert.NotNull(current);
        session.Stop();
        Assert.Null(session.TryAcquireFrame());
        using var oldSurface = SkiaRenderSurface.CreateOwned(Viewport().Metrics);
        oldSurface.Canvas.Clear(SKColors.Transparent);
        old!.Render(oldSurface);
        using var oldImage = oldSurface.OwnedSurface!.Snapshot();
        using var oldPixels = SKBitmap.FromImage(oldImage);
        Assert.Equal(new SKColor(255, 0, 0, 128), oldPixels.GetPixel(16, 16));
        using var newSurface = SkiaRenderSurface.CreateOwned(Viewport().Metrics);
        newSurface.Canvas.Clear(SKColors.Transparent);
        current!.Render(newSurface);
        using var newImage = newSurface.OwnedSurface!.Snapshot();
        using var newPixels = SKBitmap.FromImage(newImage);
        Assert.Equal(SKColors.Blue, newPixels.GetPixel(16, 16));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultiSessionEmptyBranchesCompletesAndPaintsGeometryOnly(bool retained)
    {
        var context = Context();
        var resolver = new UnusedResolver();
        await using var session = new MultiSourceMapSession(Viewport(), enableRetainedTilePresentation: retained);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, resolver), []);
        session.Start();
        using var frame = session.TryAcquireFrame();
        Assert.NotNull(frame);
        Assert.True(frame!.IsComplete);
        Assert.Empty(frame.Items);
        using var geometry = SkiaRenderSurface.CreateOwned(Viewport().Metrics);
        using var labels = SkiaRenderSurface.CreateOwned(Viewport().Metrics);
        geometry.Canvas.Clear(SKColors.Transparent); labels.Canvas.Clear(SKColors.Transparent);
        frame.RenderSeparated(geometry, labels);
        using var image = geometry.OwnedSurface!.Snapshot();
        using var pixels = SKBitmap.FromImage(image);
        Assert.Equal(new SKColor(255, 0, 0, 128), pixels.GetPixel(16, 16));
        using var textImage = labels.OwnedSurface!.Snapshot();
        using var textPixels = SKBitmap.FromImage(textImage);
        Assert.All(textPixels.Pixels, pixel => Assert.Equal(0, pixel.Alpha));
        Assert.Equal(0, resolver.Calls);
    }

    private sealed class UnusedResolver : IStyleAssetResolver
    {
        internal int Calls;
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
        { Calls++; throw new InvalidOperationException("Unused glyph must not be fetched."); }
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
        { Calls++; throw new InvalidOperationException("Unused sprite must not be fetched."); }
    }

    private sealed class SnapshotAdapter : IMapPresentationAdapter
    {
        public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
