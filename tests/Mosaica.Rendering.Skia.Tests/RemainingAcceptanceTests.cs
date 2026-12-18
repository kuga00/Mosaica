using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;
using System.Globalization;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class RemainingAcceptanceTests
{
    [Fact]
    public void TileClipPreventsBufferedLineFromBleedingPastWestBoundary()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(100, 100), 1);
        surface.Canvas.Clear(SKColors.Transparent);
        var renderer = new SkiaTileRenderer();
        using var prepared = CreatePreparedLine(
            new TileLocalPoint(-40, 256),
            new TileLocalPoint(40, 256),
            width: 10);
        var viewport = new ViewportSnapshot(
            new CameraState(
                new WorldXY(-WebMercator.WorldExtentMeters, 0),
                0,
                0,
                Insets.Zero),
            new ViewportMetrics(new SizeD(100, 100), 1));

        using (var frame = renderer.BeginFrame(surface, viewport))
        {
            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 0));
        }

        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        Assert.Equal(0, pixels!.GetPixelAlpha(40, 50));
        Assert.True(pixels.GetPixelAlpha(60, 50) > 0);
    }

    [Fact]
    public void TileClipStillPreventsBleedWithBearingAndWrappedPlacement()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(100, 100), 1);
        surface.Canvas.Clear(SKColors.Transparent);
        var renderer = new SkiaTileRenderer();
        using var prepared = CreatePreparedLine(
            new TileLocalPoint(-40, 256),
            new TileLocalPoint(40, 256),
            width: 10);
        var viewport = new ViewportSnapshot(
            new CameraState(
                new WorldXY(WebMercator.WorldExtentMeters, 0),
                0,
                90,
                Insets.Zero),
            new ViewportMetrics(new SizeD(100, 100), 1));

        using (var frame = renderer.BeginFrame(surface, viewport))
        {
            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 1));
        }

        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        Assert.Equal(0, pixels!.GetPixelAlpha(50, 60));
        Assert.True(pixels.GetPixelAlpha(50, 40) > 0);
    }

    [Fact]
    public void BorrowedViewportOriginMovesRenderedPixelsAndLeavesPrefixUntouched()
    {
        using var native = SKSurface.Create(new SKImageInfo(64, 64));
        native.Canvas.Clear(SKColors.Transparent);
        using var surface = SkiaRenderSurface.Borrow(
            native.Canvas,
            new SizeD(64, 64),
            new PhysicalPoint(10, 12));
        var renderer = new SkiaTileRenderer();
        using var prepared = CreatePreparedLine(
            new TileLocalPoint(250, 256),
            new TileLocalPoint(262, 256),
            width: 4);
        using (var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20))))
        {
            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 0));
        }

        using var image = native.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        Assert.Equal(0, pixels!.GetPixelAlpha(10, 10));
        Assert.True(pixels.GetPixelAlpha(20, 22) > 0);
    }

    [Fact]
    public void DeviceScaledBorrowedViewportOriginUsesPhysicalPixelsOnce()
    {
        using var native = SKSurface.Create(new SKImageInfo(80, 80));
        native.Canvas.Clear(SKColors.Transparent);
        native.Canvas.Scale(2, 2);
        using var surface = SkiaRenderSurface.Borrow(
            native.Canvas,
            new SizeD(64, 64),
            new PhysicalPoint(10, 12),
            canvasHasDeviceScale: true);
        var renderer = new SkiaTileRenderer();
        using var prepared = CreatePreparedLine(
            new TileLocalPoint(250, 256),
            new TileLocalPoint(262, 256),
            width: 4);

        using (var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20), deviceScale: 2)))
        {
            Assert.Equal(2, native.Canvas.TotalMatrix.ScaleX);
            Assert.Equal(2, native.Canvas.TotalMatrix.ScaleY);
            Assert.Equal(10, native.Canvas.TotalMatrix.TransX, precision: 5);
            Assert.Equal(12, native.Canvas.TotalMatrix.TransY, precision: 5);

            var clip = native.Canvas.DeviceClipBounds;
            Assert.Equal(10, clip.Left);
            Assert.Equal(12, clip.Top);
            Assert.Equal(50, clip.Right);
            Assert.Equal(52, clip.Bottom);

            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 0));
        }

        using var image = native.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        Assert.True(
            pixels!.GetPixelAlpha(30, 32) > 0,
            "the line must land at physical origin + logical geometry * 2");
        Assert.Equal(0, pixels.GetPixelAlpha(40, 44));
    }

    [Theory]
    [InlineData(0.0, 256u, 1.0)]
    [InlineData(1.5, 4096u, 1.0)]
    [InlineData(3.0, 512u, 2.25)]
    public void LineWidthStaysTwoLogicalPixelsAcrossZoomExtentAndDeviceScale(
        double zoom,
        uint extent,
        double deviceScale)
    {
        var renderer = new SkiaTileRenderer();
        var canvas = new TestCanvasAdapter
        {
            DeviceClipBounds = new SKRectI(0, 0, 500, 500),
        };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(500, 500),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20), zoom, deviceScale));
        using var prepared = SkiaTestFixtures.PreparedLineTile(
            new TileId(0, 0, 0),
            extent: extent);

        renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(0, 0, 0), 0));

        var matrix = Assert.Single(canvas.ConcatenatedMatrices);
        var strokeWidth = Assert.Single(canvas.DrawnStrokeWidths);
        Assert.Equal(2, strokeWidth * matrix.ScaleX, precision: 5);
    }

    [Theory]
    [InlineData(0.0, 256u, 1.0)]
    [InlineData(1.5, 4096u, 2.25)]
    public void FillOutlineStaysOneLogicalPixelAcrossZoomExtentAndDeviceScale(
        double zoom,
        uint extent,
        double deviceScale)
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
                         "paint":{"fill-color":"#00ff00","fill-outline-color":"#ff0000"}}]}
            """);
        var polygon = new MvtPolygon(
            [
                new TileLocalPoint(0, 0),
                new TileLocalPoint(10, 0),
                new TileLocalPoint(10, 10),
                new TileLocalPoint(0, 10),
            ],
            MvtPolygon.NoHoles);
        var decoded = new DecodedVectorTile([
            new DecodedLayer(
                "land",
                2,
                extent,
                [new DecodedFeature(
                    null,
                    new MvtPolygonGeometry([polygon]),
                    new Dictionary<string, MvtValue>())]),
        ]);
        var renderer = new SkiaTileRenderer();
        var canvas = new TestCanvasAdapter
        {
            DeviceClipBounds = new SKRectI(0, 0, 500, 500),
        };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(500, 500),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20), zoom, deviceScale));
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            decoded,
            style,
            default);

        renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(0, 0, 0), 0));

        var matrix = Assert.Single(canvas.ConcatenatedMatrices);
        Assert.Equal(2, canvas.DrawnStrokeWidths.Count);
        Assert.Equal(0, canvas.DrawnStrokeWidths[0]);
        Assert.Equal(1, canvas.DrawnStrokeWidths[1] * matrix.ScaleX, precision: 5);
    }

    [Fact]
    public void FractionalLogicalSizeUsesCeilingBackingAndExactLogicalClip()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(100.5, 80.5), 1.25);
        Assert.Equal(new SizeD(126, 101), surface.BackingSize);

        var canvas = new TestCanvasAdapter
        {
            DeviceClipBounds = new SKRectI(0, 0, 126, 101),
        };
        using var testSurface = SkiaRenderSurface.ForTesting(
            canvas,
            surface.BackingSize,
            new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(
            testSurface,
            SkiaTestFixtures.Viewport(new SizeD(100.5, 80.5), deviceScale: 1.25));

        Assert.Contains(new SKRect(0, 0, 100.5f, 80.5f), canvas.ClipRects);
    }

    [Fact]
    public void FractionalDpiCeilingMarginPixelRemainsTransparent()
    {
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(100.1, 20.1), 1.25);
        Assert.Equal(new SizeD(126, 26), surface.BackingSize);
        surface.Canvas.Clear(SKColors.Transparent);
        var renderer = new SkiaTileRenderer();
        using var prepared = CreatePreparedFullTileFill();

        using (var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(
                new SizeD(100.1, 20.1),
                deviceScale: 1.25)))
        {
            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 0));
        }

        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        Assert.True(pixels!.GetPixelAlpha(124, 10) > 0);
        Assert.Equal(0, pixels.GetPixelAlpha(125, 10));
    }

    [Fact]
    public void BorrowedViewportOriginIsTranslatedBeforeLogicalClip()
    {
        var canvas = new TestCanvasAdapter
        {
            DeviceClipBounds = new SKRectI(0, 0, 200, 150),
        };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(200, 150),
            new PhysicalPoint(17, 23));
        using var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(40, 30), deviceScale: 2));

        Assert.Equal(
            ["save", "translate:17:23", "scale:2", "clip:0:0:40:30"],
            canvas.Operations);
    }

    [Fact]
    public void PaddingEqualToSizeCreatesCanvasNeutralNoOpFrame()
    {
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var before = canvas.Operations.ToArray();
        var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(
                new SizeD(20, 20),
                padding: new Insets(10, 0, 10, 0)));

        Assert.True(frame.IsNoOp);
        Assert.Equal(before, canvas.Operations);
        frame.Dispose();
        Assert.Equal(before, canvas.Operations);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void NoOpFrameRejectsDisposeFromAnotherThread()
    {
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(0, 20)));
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                frame.Dispose();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });

        thread.Start();
        thread.Join();

        Assert.IsType<InvalidOperationException>(failure);
        Assert.False(frame.IsDisposed);
        frame.Dispose();
    }

    [Fact]
    public void TruePositiveZoomOverflowFailsBeforeCanvasMutation()
    {
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SkiaTileRenderer().BeginFrame(
                surface,
                SkiaTestFixtures.Viewport(new SizeD(20, 20), zoom: 1060)));
        Assert.Empty(canvas.Operations);
    }

    [Fact]
    public void EveryBatchIsPrevalidatedBeforeAnyTileCanvasMutation()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[
               {"id":"normal","type":"line","source":"s","source-layer":"normal",
                "paint":{"line-width":2}},
               {"id":"unrepresentable","type":"line","source":"s","source-layer":"extreme",
                "paint":{"line-width":1e300}}
             ]}
            """);
        var line = new MvtLineGeometry([
            [new TileLocalPoint(0, 0), new TileLocalPoint(1, 1)],
        ]);
        var properties = new Dictionary<string, MvtValue>();
        var decoded = new DecodedVectorTile([
            new DecodedLayer("normal", 2, 256, [new DecodedFeature(null, line, properties)]),
            new DecodedLayer("extreme", 2, 4096, [new DecodedFeature(null, line, properties)]),
        ]);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            decoded,
            style,
            default);
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        var before = canvas.Operations.ToArray();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 0)));

        Assert.Equal(before, canvas.Operations);
        Assert.Empty(canvas.DrawnStrokeWidths);
    }

    [Fact]
    public void SeparateFramesProduceTheSameTileTransform()
    {
        var renderer = new SkiaTileRenderer();
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20), deviceScale: 2);

        using (var frame = renderer.BeginFrame(surface, viewport))
        {
            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 0));
        }

        using (var frame = renderer.BeginFrame(surface, viewport))
        {
            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 0));
        }

        Assert.Equal(2, canvas.ConcatenatedMatrices.Count);
        Assert.Equal(canvas.ConcatenatedMatrices[0], canvas.ConcatenatedMatrices[1]);
    }

    private static SkiaPreparedTile CreatePreparedLine(
        TileLocalPoint start,
        TileLocalPoint end,
        double width)
    {
        var json = """
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"l","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":WIDTH}}]}
            """.Replace(
                "WIDTH",
                width.ToString("R", CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
        var style = StyleCompiler.Compile(json);
        return new SkiaTileRenderer().PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(start.X, start.Y, end.X, end.Y),
            style,
            default);
    }

    private static SkiaPreparedTile CreatePreparedFullTileFill()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"land","type":"fill","source":"s","source-layer":"land",
                         "paint":{"fill-color":"#00ff00"}}]}
            """);
        var fill = style.Layers[0].Fill!;
        var path = new SKPath();
        path.AddRect(new SKRect(0, 0, 512, 512));
        var feature = new SkiaPreparedFeature(
            MvtGeometryKind.Polygon,
            [path],
            new SkiaPaintDescriptor(fill.Color, fill.Opacity),
            null);
        return new SkiaPreparedTile(
            new PreparedTileKey(
                "s",
                new TileId(0, 0, 0),
                default,
                style.Revision,
                RenderBackendKind.Skia),
            [new SkiaPreparedDrawable(
                style.Layers[0],
                [new SkiaExtentBatch(512, [feature])])]);
    }

}
