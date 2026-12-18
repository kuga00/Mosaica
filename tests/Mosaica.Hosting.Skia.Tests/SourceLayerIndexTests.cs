using System.Text;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;
using Xunit.Abstractions;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class SourceLayerIndexTests(ITestOutputHelper output)
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SkippedLayersPreserveDocumentIndicesAndActualDrawing(bool leading, bool middle)
    {
        var layers = new List<string>();
        if (leading) layers.Add("""{"id":"skip-leading","type":"raster"}""");
        var redIndex = layers.Count;
        layers.Add("""{"id":"red","type":"fill","source":"a","source-layer":"red","paint":{"fill-color":"#ff0000"}}""");
        if (middle) layers.Add("""{"id":"skip-middle","type":"raster"}""");
        var blueIndex = layers.Count;
        layers.Add("""{"id":"blue","type":"fill","source":"a","source-layer":"blue","paint":{"fill-color":"#0000ff"}}""");
        var json = "{\"version\":8,\"sources\":{\"a\":{\"type\":\"vector\",\"tiles\":[\"tile\"]}},\"layers\":["
            + string.Join(',', layers) + "]}";
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        Assert.Equal(new[] { "red", "blue" }, context.Style.Layers.Select(l => l.Id));
        var skipped = context.Style.Diagnostics.Where(d => d.Disposition == DiagnosticDisposition.SkipLayer).ToArray();
        Assert.Equal((leading ? 1 : 0) + (middle ? 1 : 0), skipped.Length);
        Assert.All(skipped, d => Assert.Equal(StyleErrorCode.Unsupported, d.Code));
        Assert.All(skipped, d => Assert.Contains("Layer type 'raster' is unsupported", d.Message));
        var view = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        var assets = new NoAssets();
        await using var session = new MultiSourceMapSession(view);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, assets),
            [MultiSourceBranchBinding.Create(Guid.NewGuid(), "a", new TwoPolygons())]);
        session.Start();
        await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
        MultiSourceMapFrame? frame = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (frame is null)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var candidate = session.TryAcquireFrame();
            if (candidate?.IsComplete == true) frame = candidate;
            else { candidate?.Dispose(); await Task.Delay(10, timeout.Token); }
        }
        using (frame)
        {
            var ids = new List<string>(); var paths = new List<string>();
            var oldLayer = SkiaTileRenderer.LayerDrawObserverForTesting;
            var oldPath = MultiSourceMapFrame.GeometryRasterPathObserverForTesting;
            try
            {
                SkiaTileRenderer.LayerDrawObserverForTesting = ids.Add;
                MultiSourceMapFrame.GeometryRasterPathObserverForTesting = paths.Add;
                using var direct = SkiaRenderSurface.CreateOwned(view.Metrics);
                direct.Canvas.Clear(SKColors.White);
                var renderer = new SkiaTileRenderer();
                using (var draw = renderer.BeginFrame(direct, view))
                    foreach (var item in frame.Items)
                        renderer.DrawTileLayerSlice(draw, item.Lease, item.Placement, item.DocumentLayerIndex);
                var directIds = ids.ToArray(); var directColors = ReadColors(direct);
                ids.Clear();
                using var cached = SkiaRenderSurface.CreateOwned(view.Metrics);
                cached.Canvas.Clear(SKColors.White); frame.Render(cached);
                var buildIds = ids.ToArray(); var buildPaths = paths.ToArray(); var buildColors = ReadColors(cached);
                ids.Clear(); paths.Clear();
                cached.Canvas.Clear(SKColors.White); frame.Render(cached);
                var hitIds = ids.ToArray(); var hitPaths = paths.ToArray(); var hitColors = ReadColors(cached);
                output.WriteLine($"leading={leading} middle={middle} expected_indices={redIndex},{blueIndex} actual_indices={string.Join(',', frame.Items.Select(i => i.DocumentLayerIndex))}");
                output.WriteLine($"direct_ids={string.Join(',', directIds)} build_ids={string.Join(',', buildIds)} hit_ids={string.Join(',', hitIds)} build_paths={string.Join(',', buildPaths)} hit_paths={string.Join(',', hitPaths)}");
                output.WriteLine($"direct_colors={string.Join(',', directColors)} build_colors={string.Join(',', buildColors)} hit_colors={string.Join(',', hitColors)}");
                Assert.Equal(new[] { redIndex, blueIndex }, frame.Items.Select(i => i.DocumentLayerIndex));
                Assert.Equal(new[] { "red", "blue" }, directIds);
                Assert.Equal(new[] { "red", "blue" }, buildIds);
                Assert.Empty(hitIds);
                Assert.Contains("Miss", buildPaths); Assert.Contains("Published", buildPaths); Assert.Contains("Composite", buildPaths);
                Assert.Equal(new[] { "Hit", "Composite" }, hitPaths);
                var expected = new[] { SKColors.Red, SKColors.Blue, SKColors.Blue, SKColors.White };
                Assert.Equal(expected, directColors); Assert.Equal(expected, buildColors); Assert.Equal(expected, hitColors);
                Assert.False(direct.IsFaulted); Assert.False(cached.IsFaulted); Assert.Equal(0, assets.Calls);
            }
            finally
            {
                SkiaTileRenderer.LayerDrawObserverForTesting = oldLayer;
                MultiSourceMapFrame.GeometryRasterPathObserverForTesting = oldPath;
            }
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LeadingBackgroundCompilesAndRendersBehindDocumentIndexedGeometry()
    {
        const string json = """
            {"version":8,"sources":{"a":{"type":"vector","tiles":["tile"]}},"layers":[
              {"id":"background","type":"background","paint":{"background-color":"#00ff00"}},
              {"id":"red","type":"fill","source":"a","source-layer":"red","paint":{"fill-color":"#ff0000"}},
              {"id":"blue","type":"fill","source":"a","source-layer":"blue","paint":{"fill-color":"#0000ff"}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        Assert.Empty(context.Style.Diagnostics);
        Assert.Equal(new[] { "red", "blue" }, context.Style.Layers.Select(layer => layer.Id));
        var view = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        var assets = new NoAssets();
        await using var session = new MultiSourceMapSession(view);
        session.SetContent(context.Style, new StyleRuntimeBinding(context, assets),
            [MultiSourceBranchBinding.Create(Guid.NewGuid(), "a", new TwoPolygons())]);
        session.Start();
        await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            using var frame = session.TryAcquireFrame();
            if (frame?.IsComplete != true) { await Task.Delay(10, timeout.Token); continue; }
            Assert.Equal(new[] { 1, 2 }, frame.Items.Select(item => item.DocumentLayerIndex));
            using var surface = SkiaRenderSurface.CreateOwned(view.Metrics);
            surface.Canvas.Clear(SKColors.White);
            frame.Render(surface);
            Assert.Equal(new[] { SKColors.Red, SKColors.Blue, SKColors.Blue, SKColors.Lime }, ReadColors(surface));
            surface.Canvas.Clear(SKColors.White);
            frame.Render(surface);
            Assert.Equal(new[] { SKColors.Red, SKColors.Blue, SKColors.Blue, SKColors.Lime }, ReadColors(surface));
            Assert.False(surface.IsFaulted);
            Assert.Equal(0, assets.Calls);
            break;
        }
    }

    private static SKColor[] ReadColors(SkiaRenderSurface surface)
    {
        surface.Canvas.Flush();
        using var image = surface.OwnedSurface!.Snapshot(); using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        // Independent red/blue regions, overlap (blue must be last), and untouched background.
        return new[] { pixels.GetPixelColor(32, 32), pixels.GetPixelColor(200, 100),
            pixels.GetPixelColor(120, 100), pixels.GetPixelColor(220, 20) };
    }

    private sealed class NoAssets : IStyleAssetResolver
    {
        internal int Calls;
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken token)
        { Calls++; throw new InvalidOperationException("No glyphs expected."); }
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken token)
        { Calls++; throw new InvalidOperationException("No sprites expected."); }
    }

    private sealed class TwoPolygons : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } = new("a", new TilePyramidSpec(0, 0, wrapX: true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken token) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile,
                Message((3, 2, Layer("red", 128, 128, 160, 256)), (3, 2, Layer("blue", 224, 192, 160, 224)))));
        private static byte[] Layer(string name, uint x, uint y, uint width, uint height)
        {
            var commands = new uint[] { 9, x * 2, y * 2, 26, width * 2, 0, 0, height * 2, width * 2 - 1, 0, 15 };
            var polygon = Message((3, 0, V(3)), (4, 2, commands.SelectMany(V).ToArray()));
            return Message((1, 2, Encoding.UTF8.GetBytes(name)), (2, 2, polygon), (5, 0, V(512)), (15, 0, V(2)));
        }
    }
    private static byte[] Message(params (uint Field, uint Wire, byte[] Bytes)[] fields) => fields
        .SelectMany(f => V((f.Field << 3) | f.Wire).Concat(f.Wire == 2 ? V((uint)f.Bytes.Length) : []).Concat(f.Bytes)).ToArray();
    private static byte[] V(uint value)
    {
        var bytes = new List<byte>();
        while (value >= 128) { bytes.Add((byte)(value | 128)); value >>= 7; }
        bytes.Add((byte)value); return bytes.ToArray();
    }
}
