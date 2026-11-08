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

        // Continued line: ratio16, spacing250 -> offset2000 normalized units,
        // then4000. These project to x125 and375, not the old midpoint256.
        Assert.Equal(new[] { 125d, 375d }, plan.Placements.Select(p => Math.Round(p.ScreenPosition.X, 8)).Order().ToArray());
        Assert.Equal(2, plan.Placements.Count);
        foreach (var placement in plan.Placements)
        {
        Assert.Equal(30, placement.RotationDegreesScreen, 8);
        Assert.True(placement.IsCurved);
        Assert.Equal(new[] { 30d }, placement.GlyphRotations);
        Assert.Single(placement.Glyphs);
        Assert.Equal(65, placement.Glyphs[0].CodePoint);
        Assert.Equal(1, pinCount);
        var expectedScreen = new ScreenProjector(viewport).Project(
            new RenderInputPoint.TileLocal(
                new TileLocalPoint(placement.ScreenPosition.X * 8, 2048),
                new TileGeometryContext(new TilePlacement(tileId, 0), 4096)));
        Assert.Equal(expectedScreen.X, placement.ScreenPosition.X, 8);
        Assert.Equal(expectedScreen.Y, placement.ScreenPosition.Y, 8);
        }
        // Both placements share the single prepared-tile draw pin.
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
        var opaque = Enumerable.Range(0, rendered.Width * rendered.Height)
            .Where(index => rendered.GetPixel(index % rendered.Width, index / rendered.Width).Alpha > 0)
            .Select(index => (X: index % rendered.Width, Y: index / rendered.Width))
            .ToArray();
        Assert.True(opaque.Max(static point => point.Y) - opaque.Min(static point => point.Y) + 1 >= 4);

        plan.Dispose();
        Assert.Equal(0, pinCount);
    }

    [Theory]
    [InlineData("center")]
    [InlineData("left")]
    [InlineData("right")]
    [InlineData("top")]
    [InlineData("bottom")]
    [InlineData("top-left")]
    [InlineData("top-right")]
    [InlineData("bottom-left")]
    [InlineData("bottom-right")]
    public async Task A2_A10_AllTextAnchorsRenderEquivalentRigidAndCurvedPixels(string anchor)
    {
        var rigid = await RenderRealLineAsync(anchor, "viewport", curvedPath: false);
        var curved = await RenderRealLineAsync(anchor, "map", curvedPath: false);

        Assert.Equal(rigid.Width, curved.Width);
        Assert.Equal(rigid.Height, curved.Height);
        Assert.True(rigid.Pixels.SequenceEqual(curved.Pixels), $"pixel mismatch for text-anchor {anchor}");
        Assert.Contains(curved.Pixels, static pixel => pixel.Alpha > 0 && pixel.Green > pixel.Red);
        Assert.Contains(curved.Pixels, static pixel => pixel.Alpha > 0 && pixel.Red > pixel.Green);
    }

    [Fact]
    public async Task A10_CurvedMultiGlyphDrawsBodyAndHaloAtDistinctLocalTangents()
    {
        // Keep text-rotate at zero here; A6 records its known along-line difference.
        var rendered = await RenderRealLineAsync("center", "map", curvedPath: true, textRotate: 0);

        Assert.Equal(2, rendered.GlyphRotations.Count);
        Assert.Equal(0, rendered.GlyphRotations[0]);
        Assert.Equal(-90, rendered.GlyphRotations[1]);
        Assert.Contains(rendered.Pixels, static pixel => pixel.Alpha > 0 && pixel.Green > pixel.Red);
        Assert.Contains(rendered.Pixels, static pixel => pixel.Alpha > 0 && pixel.Red > pixel.Green);
        Assert.Equal(
            "68825BB7BDFB79F9075E9CB12FA146658E9C4DB90F062E0047E6EE1F5BD28682",
            PixelHash(rendered.Pixels));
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

    private static async Task<(int Width, int Height, SKColor[] Pixels, IReadOnlyList<double> GlyphRotations)>
        RenderRealLineAsync(string anchor, string alignment, bool curvedPath, int textRotate = 30)
    {
        var json = string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},",
            "\"layers\":[{\"id\":\"line\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"layout\":{\"symbol-placement\":\"line-center\",\"text-field\":\"AB\",\"text-font\":[\"A\"],",
            "\"text-size\":24,\"text-anchor\":\"", anchor, "\",\"text-offset\":[0.25,-0.5],",
            "\"text-rotate\":", textRotate.ToString(System.Globalization.CultureInfo.InvariantCulture), ",\"text-max-angle\":90,\"text-rotation-alignment\":\"", alignment, "\",\"icon-image\":\"\"},",
            "\"paint\":{\"text-color\":\"#00ff00\",\"text-halo-color\":\"#ff0000\",\"text-halo-width\":2}}]}" );
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = static (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                textRotate == 0
                    ? Enumerable.Range(0, 48).Select(i => (byte)(i % 6 is 0 or 5 || i / 6 is 0 or 7 ? 0
                        : i % 6 is 1 or 4 || i / 6 is 1 or 6 ? 160 : 255)).ToArray()
                    : Enumerable.Repeat((byte)255, 6 * 8).ToArray(),
                6,
                8,
                6,
                8,
                0,
                8,
                8),
        };
        await using var runtime = new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            testHooks: hooks);
        var tileId = new TileId(0, 0, 0);
        IReadOnlyList<TileLocalPoint> part = curvedPath
            ? [new TileLocalPoint(0, 2048), new TileLocalPoint(2048, 2048), new TileLocalPoint(2048, 0)]
            : [new TileLocalPoint(0, 2048), new TileLocalPoint(4096, 2048)];
        var decoded = new DecodedVectorTile(new[]
        {
            new DecodedLayer("roads", 2, 4096, new[]
            {
                new DecodedFeature(null, new MvtLineGeometry(new[] { part }), new Dictionary<string, MvtValue>()),
            }),
        });
        using var prepared = new SkiaSymbolTilePreparer(new SkiaTileRenderer(), runtime)
            .PrepareTile("src", tileId, decoded, context.Style, new TileContentRevision(1));
        using var lease = new PreparedTileLease<SkiaPreparedTile>(
            prepared.Key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(prepared, static () => { }),
            static _ => { });
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(128, 128), 1));
        var renderer = new SkiaTileRenderer();
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(128, 128), 1);
        using var frame = renderer.BeginFrame(surface, viewport);
        var planner = new PointTextLabelFramePlanner<SkiaPreparedTile>(
            new PointLabelCandidatePlanner(runtime),
            candidate => candidate.IsDisposed ? null : candidate.PreparedSymbols);
        using var plan = planner.PrepareFrame(
            [new LabelFrameItem<SkiaPreparedTile>(new TilePlacement(tileId, 0), lease)],
            viewport,
            CancellationToken.None);
        var placement = Assert.Single(plan.Placements);
        Assert.Equal(2, placement.Glyphs.Count);
        Assert.Equal(alignment == "map", placement.IsCurved);
        renderer.DrawLabels(frame, plan);
        using var snapshot = surface.OwnedSurface!.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        using var bitmap = SKBitmap.Decode(encoded);
        Assert.NotNull(bitmap);
        var pixels = Enumerable.Range(0, bitmap!.Width * bitmap.Height)
            .Select(index => bitmap.GetPixel(index % bitmap.Width, index / bitmap.Width))
            .ToArray();
        return (bitmap.Width, bitmap.Height, pixels, placement.GlyphRotations.ToArray());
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

    private static string PixelHash(IReadOnlyList<SKColor> pixels)
    {
        var bytes = new byte[pixels.Count * 4];
        for (var index = 0; index < pixels.Count; index++)
        {
            bytes[index * 4] = pixels[index].Red;
            bytes[index * 4 + 1] = pixels[index].Green;
            bytes[index * 4 + 2] = pixels[index].Blue;
            bytes[index * 4 + 3] = pixels[index].Alpha;
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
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
