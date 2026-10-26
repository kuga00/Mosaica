using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using Mosaica.UI.Avalonia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class RetainedTileBufferTests
{
    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(1.75, false)]
    [InlineData(1.25, true)]
    [InlineData(1.75, true)]
    [InlineData(2, true)]
    public async Task OwnedBufferMatchesPreviousBorrowedPipelineAndReusesImages(double dpi, bool enabled)
    {
        var context = StyleDocumentContext.Load("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["offline"]}},"layers":[
            {"id":"r","type":"fill","source":"s","source-layer":"land","paint":{
            "fill-color":"#ff0000","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}},
            {"id":"b","type":"fill","source":"s","source-layer":"land","paint":{
            "fill-color":"#0000ff","fill-opacity":0.5,"fill-outline-color":"rgba(0,0,0,0)"}}]}
            """u8, new StyleBaseLocation("offline"));
        var span = 2 * WebMercator.WorldExtentMeters / 16384;
        ViewportSnapshot At(int offset) => new(new CameraState(new WorldXY((272.0 + offset) / 512 * span,
            -176.0 / 512 * span), 14, 0, Insets.Zero), new ViewportMetrics(new SizeD(64, 64), dpi));
        await using var session = new MultiSourceMapSession(At(0), enableRetainedTilePresentation: enabled);
        var source = new Source();
        session.SetContent(context.Style, new StyleRuntimeBinding(context, source),
            [new(new CompositeSourceIdentity(Guid.NewGuid(), "s"), source)]);
        session.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var offset in new[] { 0, 8 })
        {
            session.SetViewport(At(offset));
            var branch = Assert.Single(session.BranchesForTesting);
            var snapshot = branch.CurrentSubmission;
            foreach (var tile in snapshot.Targets)
                Assert.Equal(TileLoadOutcomeKind.Ready, (await snapshot.Handle!.WaitForOutcomeAsync(tile.Tile, timeout.Token)).Kind);
            var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            var lifetime = new AcceptedFrameLifetime(frame);
            using var owner = lifetime.AcquireOwnerReference();
            var actualImage = owner.GetBufferedImage();
            Assert.Same(actualImage, owner.GetBufferedImage());
            var size = frame.Viewport.Metrics.PhysicalSize;
            using var old = SKSurface.Create(new SKImageInfo((int)Math.Ceiling(size.Width),
                (int)Math.Ceiling(size.Height), SKColorType.Rgba8888, SKAlphaType.Premul));
            old.Canvas.Scale((float)dpi);
            using (var target = SkiaRenderSurface.Borrow(old.Canvas, size, new PhysicalPoint(0, 0), canvasHasDeviceScale: true))
                frame.Render(target); // Reproduces the old buffer pipeline; Borrow is deliberately ineligible.
            using var expectedImage = old.Snapshot();
            using var actual = SKBitmap.FromImage(actualImage);
            using var expected = SKBitmap.FromImage(expectedImage);
            Assert.Equal(expected.Width, actual.Width);
            Assert.Equal(expected.Height, actual.Height);
            Assert.Equal(expected.Pixels, actual.Pixels);
            Assert.Contains(actual.Pixels, color => color.Alpha > 0);
            Assert.Contains(actual.Pixels, color => color.Alpha == 0);
            if (enabled)
            {
                Assert.Equal(1, session.TileLayerContextForTesting!.DiagnosticsForTesting.GeneratedImages);
                Assert.Equal(offset == 0 ? (1L, 1L) : (2L, 2L),
                    session.TileLayerContextForTesting.PathCountsForTesting);
            }
            else Assert.Null(session.TileLayerContextForTesting);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InstanceOptInIsPassedToAdapterAndCannotChangeAfterCreation(bool outerRing)
        => await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            await using var control = new MapControl { RetainedTileExperiment = true, RetainedTileOuterRing = outerRing };
            await using var adapter = control.CreatePresentationAdapterForTesting();
            Assert.NotNull(adapter.SessionForTesting.TileLayerContextForTesting);
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var options = Assert.IsType<TileLoadCoordinatorOptions>(typeof(MultiSourceMapSession)
                .GetField("_coordinatorOptions", flags)!.GetValue(adapter.SessionForTesting));
            Assert.Equal(outerRing ? 64 : 16, options.MaxOffscreenReadyTiles);
            Assert.Equal(TimeSpan.FromSeconds(outerRing ? 30 : 5), options.OffscreenReadyLifetime);
            Assert.Contains("累積", control.RetainedTileSummary);
            var context = adapter.SessionForTesting.TileLayerContextForTesting!;
            Assert.Equal(outerRing ? 8L * 1024 * 1024 * 1024 : 64L * 1024 * 1024,
                typeof(TileLayerPresentationContext).GetField("_maxRetainedPixelBytes", flags)!.GetValue(context));
            var sceneBudget = typeof(TileLayerPresentationContext).GetField("_sceneBudget", flags)!.GetValue(context)!;
            var sceneLimit = outerRing ? 16L * 1024 * 1024 * 1024 : 64L * 1024 * 1024;
            var reserve = sceneBudget.GetType().GetMethod("TryReserve", flags)!;
            using (var reservation = Assert.IsAssignableFrom<IDisposable>(reserve.Invoke(sceneBudget, [sceneLimit])))
                Assert.Null(reserve.Invoke(sceneBudget, [1L]));
            Assert.Equal((0L, 0), context.SceneProtectionForTesting);
            var gate = typeof(TileLayerPresentationContext).GetField("_gate", flags)!.GetValue(context)!;
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var blocked = Task.Run(() => { lock (gate) { entered.Set(); release.Wait(); } });
            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                Assert.Null(context.TryGetComparisonSummary()); // Not a blocking lock on the UI thread.
                Assert.Contains("tiles=on", control.RetainedTileSummary);
            }
            finally { release.Set(); await blocked; }
            Assert.Throws<InvalidOperationException>(() => control.RetainedTileExperiment = false);
            Assert.Throws<InvalidOperationException>(() => control.RetainedTileOuterRing = false);
            await using var standard = new MapControl();
            await using var defaultAdapter = standard.CreatePresentationAdapterForTesting();
            Assert.Null(defaultAdapter.SessionForTesting.TileLayerContextForTesting);
            Assert.Null(typeof(MultiSourceMapSession).GetField("_coordinatorOptions", flags)!.GetValue(defaultAdapter.SessionForTesting));
            Assert.Equal("tiles=off", standard.RetainedTileSummary);
        });

    private sealed class Source : IMvtTileSource, IStyleAssetResolver
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new("s", new TilePyramidSpec(14, 14, false));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
            => ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile,
                Convert.FromHexString("1A1E0A046C616E6412111803220D098004C0021A400000407F000F2880047802")));
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
