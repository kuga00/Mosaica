using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

/// <summary>Backend gate for the S8b straight-line text connection.</summary>
public sealed class S8bStraightLineTextSkiaTests
{
    [Fact]
    public void A9_NonZeroLineRotationReachesSkiaAndProducesPixels()
    {
        var rotated = RenderPixels(30);
        var unrotated = RenderPixels(0);
        Assert.Contains(rotated.Pixels, static pixel => pixel.Alpha > 0);
        Assert.Contains(rotated.Pixels, static pixel => pixel.Alpha > 0 && pixel.Red > 150);

        var rotatedBounds = NonZeroBounds(rotated);
        var unrotatedBounds = NonZeroBounds(unrotated);
        Assert.True(rotatedBounds.Width > 0 && rotatedBounds.Height > 0);
        Assert.True(unrotatedBounds.Width > 0 && unrotatedBounds.Height > 0);
        Assert.False(rotated.Pixels.SequenceEqual(unrotated.Pixels));
    }

    [Fact]
    public async Task A9_RealLineStringFramePlanKeepsGlyphCommandsAndPinsThroughSkiaDraw()
    {
        const string json = "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"line\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"symbol-placement\":\"line\",\"text-field\":\"A\",\"text-font\":[\"A\"],\"text-size\":24,\"text-rotate\":30,\"text-rotation-alignment\":\"map\",\"icon-image\":\"\"}}]}";
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = static (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = static (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                Enumerable.Repeat((byte)255, 8 * 2).ToArray(),
                8,
                2,
                8,
                2,
                0,
                2,
                8),
        };

        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        var tileId = new TileId(0, 0, 0);
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        });
        var decoded = new DecodedVectorTile(new[]
        {
            new DecodedLayer("roads", 2, 4096, new[]
            {
                new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>()),
            }),
        });
        using var prepared = new SkiaSymbolTilePreparer(
                new SkiaTileRenderer(),
                runtime)
            .PrepareTile("src", tileId, decoded, context.Style, new TileContentRevision(1));

        var pinCount = 0;
        using var lease = new PreparedTileLease<SkiaPreparedTile>(
            prepared.Key,
            _ =>
            {
                Interlocked.Increment(ref pinCount);
                return new LeaseDrawPin<SkiaPreparedTile>(
                    prepared,
                    () => Interlocked.Decrement(ref pinCount));
            },
            static _ => { });
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(64, 64), 1));
        var renderer = new SkiaTileRenderer();
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(64, 64), 1);
        using var frame = renderer.BeginFrame(surface, viewport);
        var framePlanner = new PointTextLabelFramePlanner<SkiaPreparedTile>(
            new PointLabelCandidatePlanner(runtime),
            candidate => candidate.IsDisposed ? null : candidate.PreparedSymbols);
        using var plan = framePlanner.PrepareFrame(
            [new LabelFrameItem<SkiaPreparedTile>(new TilePlacement(tileId, 0), lease)],
            viewport,
            CancellationToken.None);

        var placement = Assert.Single(plan.Placements);
        Assert.Equal(30, placement.RotationDegreesScreen, 8);
        Assert.Single(placement.Glyphs);
        Assert.Equal(65, placement.Glyphs[0].CodePoint);
        Assert.Equal(1, pinCount);
        var expectedScreen = new ScreenProjector(viewport).Project(
            new RenderInputPoint.TileLocal(
                new TileLocalPoint(2048, 2048),
                new TileGeometryContext(new TilePlacement(tileId, 0), 4096)));
        Assert.Equal(expectedScreen.X, placement.ScreenPosition.X, 8);
        Assert.Equal(expectedScreen.Y, placement.ScreenPosition.Y, 8);

        renderer.DrawLabels(frame, plan);
        using var snapshot = surface.OwnedSurface!.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        using var rendered = SKBitmap.Decode(encoded);
        Assert.NotNull(rendered);
        Assert.Contains(
            Enumerable.Range(0, rendered!.Width * rendered.Height)
                .Select(index => rendered.GetPixel(index % rendered.Width, index / rendered.Width)),
            static pixel => pixel.Alpha > 0);

        plan.Dispose();
        Assert.Equal(0, pinCount);
    }

    [Fact]
    public async Task A11_RepeatedLinePlanProducesMultipleGlyphCommandsAndOneSharedPin()
    {
        const string json = "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"line\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{\"symbol-placement\":\"line\",\"symbol-spacing\":20,\"text-field\":\"A\",\"text-font\":[\"A\"],\"text-size\":24,\"text-rotate\":0,\"text-rotation-alignment\":\"map\",\"icon-image\":\"\"}}]}";
        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = static (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = static (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                Enumerable.Repeat((byte)255, 8 * 2).ToArray(),
                8,
                2,
                8,
                2,
                0,
                2,
                8),
        };

        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        var tileId = new TileId(0, 0, 0);
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        });
        var decoded = new DecodedVectorTile(new[]
        {
            new DecodedLayer("roads", 2, 4096, new[]
            {
                new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>()),
            }),
        });
        using var prepared = new SkiaSymbolTilePreparer(
                new SkiaTileRenderer(),
                runtime)
            .PrepareTile("src", tileId, decoded, context.Style, new TileContentRevision(1));

        var pinCount = 0;
        using var lease = new PreparedTileLease<SkiaPreparedTile>(
            prepared.Key,
            _ =>
            {
                Interlocked.Increment(ref pinCount);
                return new LeaseDrawPin<SkiaPreparedTile>(
                    prepared,
                    () => Interlocked.Decrement(ref pinCount));
            },
            static _ => { });
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(512, 512), 1));
        var renderer = new SkiaTileRenderer();
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(512, 512), 1);
        using var frame = renderer.BeginFrame(surface, viewport);
        var framePlanner = new PointTextLabelFramePlanner<SkiaPreparedTile>(
            new PointLabelCandidatePlanner(runtime),
            candidate => candidate.IsDisposed ? null : candidate.PreparedSymbols);
        using var plan = framePlanner.PrepareFrame(
            [new LabelFrameItem<SkiaPreparedTile>(new TilePlacement(tileId, 0), lease)],
            viewport,
            CancellationToken.None);

        Assert.True(plan.Placements.Count > 1);
        Assert.Equal(plan.Placements.Count, plan.Placements.Select(static placement => placement.GroupId).Distinct(StringComparer.Ordinal).Count());
        Assert.All(plan.Placements, static placement => Assert.Single(placement.Glyphs));
        Assert.Equal(1, pinCount);

        renderer.DrawLabels(frame, plan);
        using var snapshot = surface.OwnedSurface!.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        using var rendered = SKBitmap.Decode(encoded);
        Assert.NotNull(rendered);
        Assert.Contains(
            Enumerable.Range(0, rendered!.Width * rendered.Height)
                .Select(index => rendered.GetPixel(index % rendered.Width, index / rendered.Width)),
            static pixel => pixel.Alpha > 0);

        plan.Dispose();
        Assert.Equal(0, pinCount);
    }

    private static (int Width, int Height, SKColor[] Pixels) RenderPixels(double rotation)
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(64, 64), 1);
        using var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            new ViewportSnapshot(
                new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(64, 64), 1)));

        var bitmap = Enumerable.Repeat((byte)255, 8 * 2).ToArray();
        var glyph = new LabelGlyphDrawCommand(
            65,
            bitmap,
            8,
            2,
            8,
            2,
            0,
            0,
            8,
            -4,
            2,
            0);
        var white = LabelColor("#ffffff");
        var transparent = LabelColor("#00000000");
        using var plan = new ResolvedLabelFramePlan<SkiaPreparedTile>(
            [new LabelPlacementResult(
                "line",
                new ScreenPoint(32, 32),
                24,
                rotation,
                white,
                transparent,
                1,
                0,
                0,
                [glyph])],
            Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());

        new SkiaTileRenderer().DrawLabels(frame, plan);

        using var snapshot = surface.OwnedSurface!.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        using var rendered = SKBitmap.Decode(encoded);
        Assert.NotNull(rendered);
        var pixels = Enumerable.Range(0, rendered!.Width * rendered.Height)
            .Select(index => rendered.GetPixel(index % rendered.Width, index / rendered.Width))
            .ToArray();
        return (rendered.Width, rendered.Height, pixels);
    }

    private static (int Width, int Height) NonZeroBounds((int Width, int Height, SKColor[] Pixels) image)
    {
        var coordinates = Enumerable.Range(0, image.Pixels.Length)
            .Where(index => image.Pixels[index].Alpha > 0)
            .Select(index => (X: index % image.Width, Y: index / image.Width))
            .ToArray();
        Assert.NotEmpty(coordinates);
        return (
            coordinates.Max(point => point.X) - coordinates.Min(point => point.X) + 1,
            coordinates.Max(point => point.Y) - coordinates.Min(point => point.Y) + 1);
    }

    private static StyleColor LabelColor(string color) =>
        StyleCompiler.Compile(
                Encoding.UTF8.GetBytes(
                    $"{{\"version\":8,\"sources\":{{\"s\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}}},\"layers\":[{{\"id\":\"line\",\"type\":\"line\",\"source\":\"s\",\"source-layer\":\"roads\",\"paint\":{{\"line-color\":\"{color}\"}}}}]}}"))
            .Layers[0]
            .Line!
            .Color;

    private sealed class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
