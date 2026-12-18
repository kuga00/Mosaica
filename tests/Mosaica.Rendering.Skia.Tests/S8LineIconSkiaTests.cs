using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class S8LineIconSkiaTests
{
    [Theory]
    [InlineData(false, 1, 1)]
    [InlineData(false, 1.5, 1)]
    [InlineData(false, 2, 1)]
    [InlineData(false, 1.5, 2)]
    [InlineData(false, 2, 2)]
    [InlineData(true, 1, 1)]
    [InlineData(true, 1.5, 1)]
    [InlineData(true, 2, 1)]
    [InlineData(true, 1.5, 2)]
    [InlineData(true, 2, 2)]
    public async Task Style04_PointAndLineRenderActualRatioAtEveryDpi(bool line, double dpi, int actual)
    {
        var placement = line ? "line-center" : "point";
        var json = $$$"""
            {"version":8,"sprite":"sprites","sources":{"src":{"type":"vector","tiles":["x"]}},
            "layers":[{"id":"icons","type":"symbol","source":"src","source-layer":"roads",
            "layout":{"symbol-placement":"{{{placement}}}","icon-image":"神社","icon-size":1.25,"icon-padding":0}}]}
            """;
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new NoopResolver();
        var rgba = new byte[64 * actual * 64 * actual * 4];
        for (var i = 0; i < rgba.Length; i += 4) { rgba[i] = 160; rgba[i + 3] = 255; }
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureAtlasRequested = ratio => SpriteEnsureResult.Accepted(new SpriteAtlasIdentity(resolver, context.Base, context.Style.Sprite!, ratio)),
            TryGetSprite = (ratio, name) => new SpriteImageSlice(name, ratio, actual, 64 * actual, 64 * actual, rgba, false),
        };
        await using var runtime = new SymbolPreparationRuntime(context, resolver, GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        MvtGeometry geometry = line
            ? new MvtLineGeometry(new[] { (IReadOnlyList<TileLocalPoint>)new[] { new TileLocalPoint(0, 2048), new TileLocalPoint(4096, 2048) } })
            : new MvtPointGeometry(new[] { new TileLocalPoint(2048, 2048) });
        using var prepared = runtime.PrepareTile("src", new TileId(0, 0, 0),
            new DecodedVectorTile(new[] { new DecodedLayer("roads", 2, 4096, new[] { new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>()) }) }), new TileContentRevision(1));
        var viewport = new ViewportSnapshot(new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero), new ViewportMetrics(new SizeD(512, 512), dpi));
        var candidates = new PointLabelCandidatePlanner(runtime).PrepareFrame([new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))], viewport);
        var icon = Assert.Single(candidates.IconCandidates);
        var command = new LabelPlacementResult(icon.Candidate.GroupId, icon.Candidate.ScreenAnchor, 1, 0, default, default, 1, 0, 0,
            Array.Empty<LabelGlyphDrawCommand>(), new LabelIconDrawCommand(icon.Layout));
        using var plan = new ResolvedLabelFramePlan<SkiaPreparedTile>([command], Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(512, 512), dpi);
        var renderer = new SkiaTileRenderer();
        using var frame = renderer.BeginFrame(surface, viewport);
        renderer.DrawLabels(frame, plan);
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        var count = 0;
        for (var y = 0; y < image.Height; y++)
            for (var x = 0; x < image.Width; x++)
            {
                var color = pixels!.GetPixelColor(x, y);
                if (color.Alpha == 0) continue;
                Assert.Equal(new SKColor(160, 0, 0, 255), color);
                count++;
            }
        Assert.Equal((int)(80 * dpi * 80 * dpi), count);
    }

    [Theory]
    [InlineData("", "oneway", 90)]
    [InlineData("A", "shield", 37)]
    public async Task A13_LineCandidateJoinsFramePlanAndProducesRotatedSkiaPixels(
        string text,
        string iconName,
        double rotation)
    {
        var json = $"{{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"sprites\",\"sources\":{{\"src\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}}},\"layers\":[{{\"id\":\"line\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{{\"symbol-placement\":\"line\",\"symbol-spacing\":100,\"text-field\":\"{text}\",\"text-font\":[\"A\"],\"text-size\":24,\"text-line-height\":1,\"text-max-width\":0,\"icon-image\":\"{iconName}\",\"icon-rotate\":{rotation},\"icon-rotation-alignment\":\"viewport\"}}}}]}}";
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new NoopResolver();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = static (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = static (_, codePoint) => new GlyphRecord(
                (uint)codePoint, Enumerable.Repeat((byte)255, 8 * 12).ToArray(),
                8, 12, 8, 12, 0, 10, 8),
            EnsureAtlasRequested = ratio => SpriteEnsureResult.Accepted(
                new SpriteAtlasIdentity(resolver, context.Base, context.Style.Sprite!, ratio)),
            TryGetSprite = static (ratio, name) => Slice(name, ratio),
        };
        await using var runtime = new SymbolPreparationRuntime(
            context, resolver, GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        using var prepared = runtime.PrepareTile(
            "src", new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[]
                {
                    new DecodedFeature(null, new MvtLineGeometry(new[]
                    {
                        (IReadOnlyList<TileLocalPoint>)new[]
                        {
                            new TileLocalPoint(0, 2048), new TileLocalPoint(4096, 2048),
                        },
                    }), new Dictionary<string, MvtValue>()),
                }),
            }),
            new TileContentRevision(1));
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(512, 512), 1));
        var candidates = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))], viewport);
        var icon = candidates.IconCandidates.First();
        var textCandidate = candidates.Candidates.FirstOrDefault(candidate =>
            candidate.Candidate.GroupId == icon.Candidate.GroupId);
        if (text.Length == 0) Assert.Null(textCandidate);
        else Assert.NotNull(textCandidate);

        var glyphs = textCandidate?.Layout.Glyphs.Select(static positioned => new LabelGlyphDrawCommand(
            positioned.CodePoint,
            positioned.Glyph.Bitmap,
            positioned.Glyph.BitmapWidth,
            positioned.Glyph.BitmapHeight,
            positioned.Glyph.Width,
            positioned.Glyph.Height,
            positioned.Glyph.Left,
            positioned.Glyph.Top,
            positioned.Glyph.Advance,
            positioned.BaselineX,
            positioned.BaselineY,
            positioned.LineIndex)).ToArray() ?? Array.Empty<LabelGlyphDrawCommand>();
        var textLayout = textCandidate?.Layout;
        var placement = new LabelPlacementResult(
            icon.Candidate.GroupId,
            icon.Candidate.ScreenAnchor,
            textLayout?.TextSizeLogical ?? 1,
            textLayout?.RotationDegreesScreen ?? 0,
            textLayout?.Color ?? default,
            textLayout?.HaloColor ?? default,
            textLayout?.Opacity ?? 1,
            textLayout?.HaloWidth ?? 0,
            textLayout?.HaloBlur ?? 0,
            glyphs,
            new LabelIconDrawCommand(icon.Layout),
            lineRepeatDisplayIdentity: icon.Candidate.LineRepeatDisplayIdentity);
        using var plan = new ResolvedLabelFramePlan<SkiaPreparedTile>(
            [placement], Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(512, 512), 1);
        using var frame = new SkiaTileRenderer().BeginFrame(surface, viewport);
        new SkiaTileRenderer().DrawLabels(frame, plan);

        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        Assert.Contains(
            Enumerable.Range(0, 512 * 512),
            index => pixels!.GetPixelColor(index % 512, index / 512).Alpha > 0);
        Assert.Equal(rotation, icon.Layout.RotationDegreesScreen, 10);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("", "oneway", 90, 1.0, 1.0)]
    [InlineData("", "oneway", 90, 2.0, 0.5)]
    [InlineData("A", "shield", 37, 1.0, 1.0)]
    [InlineData("A", "shield", 37, 2.0, 0.5)]
    public async Task A13_LineCandidateCollisionPlannerFramePlanAndSkiaPreserveRotatedShapeAndLifetime(
        string text,
        string iconName,
        double rotation,
        double scale,
        double opacity)
    {
        var json = $"{{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"sprites\",\"sources\":{{\"src\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}}},\"layers\":[{{\"id\":\"line\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{{\"symbol-placement\":\"line\",\"symbol-spacing\":1000,\"text-field\":\"{text}\",\"text-font\":[\"A\"],\"text-size\":24,\"text-line-height\":1,\"text-max-width\":0,\"icon-image\":\"{iconName}\",\"icon-rotate\":{rotation},\"icon-rotation-alignment\":\"viewport\"}},\"paint\":{{\"icon-opacity\":{opacity.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}}}]}}";
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new NoopResolver();
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = static (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = static (_, codePoint) => new GlyphRecord(
                (uint)codePoint, Enumerable.Repeat((byte)255, 8 * 12).ToArray(),
                8, 12, 8, 12, 0, 10, 8),
            EnsureAtlasRequested = ratio => SpriteEnsureResult.Accepted(
                new SpriteAtlasIdentity(resolver, context.Base, context.Style.Sprite!, ratio)),
            TryGetSprite = static (ratio, name) => DirectionalSlice(name, ratio),
        };
        await using var runtime = new SymbolPreparationRuntime(
            context, resolver, GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
        var tileId = new TileId(0, 0, 0);
        using var prepared = new SkiaSymbolTilePreparer(new SkiaTileRenderer(), runtime).PrepareTile(
            "src", tileId,
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[]
                {
                    new DecodedFeature(null, new MvtLineGeometry(new[]
                    {
                        (IReadOnlyList<TileLocalPoint>)new[]
                        {
                            new TileLocalPoint(0, 2048), new TileLocalPoint(4096, 2048),
                        },
                    }), new Dictionary<string, MvtValue>()),
                }),
            }),
            context.Style, new TileContentRevision(1));
        var pinCount = 0;
        using var lease = new PreparedTileLease<SkiaPreparedTile>(
            prepared.Key,
            _ =>
            {
                Interlocked.Increment(ref pinCount);
                return new LeaseDrawPin<SkiaPreparedTile>(
                    prepared, () => Interlocked.Decrement(ref pinCount));
            },
            static _ => { });
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(512, 512), scale));
        var framePlanner = new PointTextLabelFramePlanner<SkiaPreparedTile>(
            new PointLabelCandidatePlanner(runtime),
            candidate => candidate.IsDisposed ? null : candidate.PreparedSymbols);
        using var plan = framePlanner.PrepareFrame(
            [new LabelFrameItem<SkiaPreparedTile>(new TilePlacement(tileId, 0), lease)],
            viewport, CancellationToken.None);
        using var concurrentPlan = framePlanner.PrepareFrame(
            [new LabelFrameItem<SkiaPreparedTile>(new TilePlacement(tileId, 0), lease)],
            viewport, CancellationToken.None);
        Assert.Single(plan.Placements);
        Assert.Single(concurrentPlan.Placements);
        Assert.Equal(2, pinCount);
        Assert.All(plan.Placements, placement =>
        {
            Assert.NotNull(placement.Icon);
            Assert.Equal(rotation, placement.Icon!.RotationDegreesScreen, 10);
            Assert.Equal(opacity, placement.Icon.Opacity, 10);
            var expectedRatio = scale == 1 ? SpritePixelRatio.OneX : SpritePixelRatio.TwoX;
            Assert.Equal(expectedRatio, placement.Icon.PixelRatio);
            Assert.Equal(placement.Icon.Slice.PixelWidth / scale, placement.Icon.WidthLogical, 10);
            Assert.Equal(placement.Icon.Slice.PixelHeight / scale, placement.Icon.HeightLogical, 10);
            if (text.Length == 0) Assert.Empty(placement.Glyphs);
            else Assert.NotEmpty(placement.Glyphs);
        });

        plan.Dispose();
        Assert.Equal(1, pinCount);
        var runtimeDispose = runtime.DisposeAsync().AsTask();

        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(512, 512), scale);
        using var frame = new SkiaTileRenderer().BeginFrame(surface, viewport);
        new SkiaTileRenderer().DrawLabels(frame, concurrentPlan);
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        var nonZero = Enumerable.Range(0, pixels!.Width * pixels.Height)
            .Select(index => (X: index % pixels.Width, Y: index / pixels.Width,
                Color: pixels.GetPixelColor(index % pixels.Width, index / pixels.Width)))
            .Where(static pixel => pixel.Color.Alpha > 0)
            .ToArray();
        Assert.NotEmpty(nonZero);
        var marker = nonZero.Where(static pixel => pixel.Color.Red > pixel.Color.Blue * 2).ToArray();
        Assert.NotEmpty(marker);
        var minX = marker.Min(static pixel => pixel.X);
        var maxX = marker.Max(static pixel => pixel.X);
        var minY = marker.Min(static pixel => pixel.Y);
        var maxY = marker.Max(static pixel => pixel.Y);
        if (rotation == 90)
        {
            Assert.True(maxY - minY > maxX - minX, "90 degree rotation must exchange the non-square marker axes.");
        }
        else
        {
            Assert.InRange(maxX - minX, (int)Math.Floor(8 * scale), (int)Math.Ceiling(13 * scale));
            Assert.InRange(maxY - minY, (int)Math.Floor(5 * scale), (int)Math.Ceiling(12 * scale));
            var tail = marker.Where(pixel => pixel.Color.Green < 70).ToArray();
            var head = marker.Where(pixel => pixel.Color.Green > 100).ToArray();
            Assert.NotEmpty(tail);
            Assert.NotEmpty(head);
            Assert.True(head.Average(static pixel => pixel.X) > tail.Average(static pixel => pixel.X));
            Assert.True(head.Average(static pixel => pixel.Y) > tail.Average(static pixel => pixel.Y));
        }
        Assert.Contains(nonZero, pixel => pixel.Color.Alpha is > 0 and < 255 || opacity == 1);

        concurrentPlan.Dispose();
        Assert.Equal(0, pinCount);
        frame.Dispose();
        await runtimeDispose.WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.DisposeAsync();
    }

    private static SpriteImageSlice Slice(string name, SpritePixelRatio ratio)
    {
        var scale = ratio == SpritePixelRatio.OneX ? 1 : 2;
        return new SpriteImageSlice(
            name, ratio, scale, 8 * scale, 4 * scale,
            Enumerable.Repeat((byte)255, 8 * scale * 4 * scale * 4).ToArray(), false);
    }

    private static SpriteImageSlice DirectionalSlice(string name, SpritePixelRatio ratio)
    {
        var scale = ratio == SpritePixelRatio.OneX ? 1 : 2;
        var width = 9 * scale;
        var height = 5 * scale;
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var logicalX = x / scale;
            var logicalY = y / scale;
            if (logicalY == 2 && logicalX <= 6 || logicalX >= 5 && Math.Abs(logicalY - 2) <= logicalX - 5)
            {
                var index = (y * width + x) * 4;
                rgba[index] = 255;
                rgba[index + 1] = (byte)(logicalX * 20);
                rgba[index + 2] = 32;
                rgba[index + 3] = 255;
            }
        }

        return new SpriteImageSlice(name, ratio, scale, width, height, rgba, false);
    }

    private sealed class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
