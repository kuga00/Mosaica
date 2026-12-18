using System.Runtime.InteropServices;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

[Collection("SharedHookSerial")]
public sealed class S7bSkiaAcceptanceTests
{
    [Fact]
    public void A8_IconDrawRunsBeforeTextWithinOneJoinedPlacement()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
        var viewport = SkiaTestFixtures.Viewport(new SizeD(32, 32));
        using var frame = new SkiaTileRenderer().BeginFrame(surface, viewport);
        var slice = Slice("marker", SpritePixelRatio.OneX, 2, 2,
            [255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255]);
        using var plan = Plan(PlacementWithIcon(slice, includeGlyph: true));

        new SkiaTileRenderer().DrawLabels(frame, plan);

        Assert.True(adapter.Operations.IndexOf("draw-image") >= 0);
        Assert.Equal(2, adapter.DrawnImages.Count);
        Assert.Equal(2, adapter.DrawnImageSources[0].Width);
        Assert.Equal(1, adapter.DrawnImageSources[1].Width);
        Assert.Contains("draw-image", adapter.Operations);
        Assert.True(adapter.Operations.IndexOf("draw-image") < adapter.Operations.LastIndexOf("draw-image"));
    }

    [Fact]
    public void A9_NativeSpriteCopyIsSnapshotOwnedAndSurvivesSourceMutation()
    {
        var source = new byte[] { 255, 0, 0, 255 };
        var copies = new List<SkiaSpriteCopySnapshot>();
        var previousCopy = SkiaTileRenderer.SpriteCopyForTesting;
        SkiaTileRenderer.SpriteCopyForTesting = copies.Add;
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(new SizeD(16, 16), 1);
            var viewport = new ViewportSnapshot(
                new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
                new ViewportMetrics(new SizeD(16, 16), 1));
            using var frame = new SkiaTileRenderer().BeginFrame(surface, viewport);
            var slice = Slice("marker", SpritePixelRatio.OneX, 1, 1, source);
            using var plan = Plan(PlacementWithIcon(slice, screenPosition: new ScreenPoint(8, 8)));
            new SkiaTileRenderer().DrawLabels(frame, plan);

            var copy = Assert.Single(copies);
            Assert.NotEqual(copy.SourceAddress, copy.NativeAddress);
            Assert.Equal(source, copy.NativeBytes);
            using var before = surface.OwnedSurface!.Snapshot();
            using var beforeEncoded = before.Encode(SKEncodedImageFormat.Png, 100);
            var beforeBytes = beforeEncoded.ToArray();
            source[0] = 0;
            source[1] = 255;

            using var after = surface.OwnedSurface!.Snapshot();
            using var afterEncoded = after.Encode(SKEncodedImageFormat.Png, 100);
            Assert.Equal(beforeBytes, afterEncoded.ToArray());
            using var afterBitmap = SKBitmap.Decode(afterEncoded);
            Assert.NotNull(afterBitmap);
            Assert.Contains(
                Enumerable.Range(0, afterBitmap!.Width * afterBitmap.Height),
                index => afterBitmap.GetPixel(index % afterBitmap.Width, index / afterBitmap.Width).Alpha > 0);
            Assert.Contains(
                Enumerable.Range(0, afterBitmap.Width * afterBitmap.Height),
                index =>
                {
                    var pixel = afterBitmap.GetPixel(index % afterBitmap.Width, index / afterBitmap.Width);
                    return pixel.Red > 200 && pixel.Green < 50 && pixel.Blue < 50 && pixel.Alpha > 0;
                });
        }
        finally
        {
            SkiaTileRenderer.SpriteCopyForTesting = previousCopy;
        }
    }

    [Theory]
    [InlineData(1, 1d, 2, 4)]
    [InlineData(1, 2d, 2, 4)]
    [InlineData(2, 1d, 4, 8)]
    [InlineData(2, 2d, 4, 8)]
    public void A9_RatioDeviceScaleCornersRotationAndOpacityAreObserved(
        int ratioValue,
        double deviceScale,
        int pixelWidth,
        int pixelHeight)
    {
        var ratio = ratioValue == 1 ? SpritePixelRatio.OneX : SpritePixelRatio.TwoX;
        var adapter = new TestCanvasAdapter();
        adapter.DeviceClipBounds = new SKRectI(0, 0, (int)(64 * deviceScale), (int)(64 * deviceScale));
        using var surface = SkiaRenderSurface.ForTesting(
            adapter,
            new SizeD(64 * deviceScale, 64 * deviceScale),
            new PhysicalPoint(0, 0));
        using var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(64, 64), deviceScale: deviceScale));
        var copies = new List<SkiaSpriteCopySnapshot>();
        var previousCopy = SkiaTileRenderer.SpriteCopyForTesting;
        SkiaTileRenderer.SpriteCopyForTesting = copies.Add;
        try
        {
            var slice = Slice(
                "corner",
                ratio,
                pixelWidth,
                pixelHeight,
                Enumerable.Repeat((byte)255, checked(pixelWidth * pixelHeight * 4)).ToArray());
            using var plan = Plan(
                PlacementWithIcon(slice, screenPosition: new ScreenPoint(8, 8), iconRotation: 30, iconOpacity: 0.5),
                PlacementWithIcon(slice, screenPosition: new ScreenPoint(56, 8), iconRotation: 30, iconOpacity: 0.5),
                PlacementWithIcon(slice, screenPosition: new ScreenPoint(8, 56), iconRotation: 30, iconOpacity: 0.5),
                PlacementWithIcon(slice, screenPosition: new ScreenPoint(56, 56), iconRotation: 30, iconOpacity: 0.5));

            new SkiaTileRenderer().DrawLabels(frame, plan);

            var copy = Assert.Single(copies);
            Assert.Equal(pixelWidth, copy.Width);
            Assert.Equal(pixelHeight, copy.Height);
            Assert.Equal(4, adapter.DrawnImages.Count);
            Assert.All(adapter.DrawnImageSources, source =>
            {
                Assert.Equal(pixelWidth, source.Width);
                Assert.Equal(pixelHeight, source.Height);
            });
            Assert.Equal(4, adapter.Operations.Count(operation => operation == "draw-image"));
            Assert.Equal(4, adapter.Operations.Count(operation => operation == "rotate:30"));
            Assert.Equal(8, adapter.Operations.Count(operation => operation.StartsWith("restore:", StringComparison.Ordinal)));
        }
        finally
        {
            SkiaTileRenderer.SpriteCopyForTesting = previousCopy;
        }
    }

    [Theory]
    [InlineData(1, 1d)]
    [InlineData(1, 2d)]
    [InlineData(2, 1d)]
    [InlineData(2, 2d)]
    public void A9_OffscreenPixelsVerifyRatioDeviceScaleAndOpacity(
        int ratioValue,
        double deviceScale)
    {
        var ratio = ratioValue == 1 ? SpritePixelRatio.OneX : SpritePixelRatio.TwoX;
        var sourceSize = ratioValue == 1 ? 2 : 4;
        var logicalSize = new SizeD(32, 32);
        using var surface = SkiaRenderSurface.CreateOwned(logicalSize, deviceScale);
        using var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(logicalSize, deviceScale: deviceScale));
        var slice = Slice(
            "corners",
            ratio,
            sourceSize,
            sourceSize,
            CornerPixels(sourceSize));
        using var plan = Plan(
            PlacementWithIcon(
                slice,
                screenPosition: new ScreenPoint(16, 16),
                iconOpacity: 0.5,
                iconWidthLogical: 8,
                iconHeightLogical: 8));

        new SkiaTileRenderer().DrawLabels(frame, plan);

        using var snapshot = surface.OwnedSurface!.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        using var bitmap = SKBitmap.Decode(encoded);
        Assert.NotNull(bitmap);
        var scale = (int)deviceScale;
        var left = 12 * scale;
        var top = 12 * scale;
        var quadrant = 2 * scale;
        var topLeft = bitmap!.GetPixel(left + quadrant / 2, top + quadrant / 2);
        var topRight = bitmap.GetPixel(left + 4 * scale + quadrant / 2, top + quadrant / 2);
        var bottomLeft = bitmap.GetPixel(left + quadrant / 2, top + 4 * scale + quadrant / 2);
        var bottomRight = bitmap.GetPixel(left + 4 * scale + quadrant / 2, top + 4 * scale + quadrant / 2);

        AssertPixel(topLeft, red: true, green: false, blue: false, alphaMin: 110, alphaMax: 145);
        AssertPixel(topRight, red: false, green: true, blue: false, alphaMin: 75, alphaMax: 115);
        AssertPixel(bottomLeft, red: false, green: false, blue: true, alphaMin: 45, alphaMax: 85);
        AssertPixel(bottomRight, red: true, green: true, blue: false, alphaMin: 110, alphaMax: 145);
        Assert.Equal(0, bitmap.GetPixel(left - scale, top - scale).Alpha);
    }

    [Fact]
    public void A9_OffscreenPixelsVerifyIconRotationPermutesSourceCorners()
    {
        const int scale = 1;
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(32, 32), scale);
        using var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(32, 32), deviceScale: scale));
        var slice = Slice("rotated", SpritePixelRatio.OneX, 2, 2, CornerPixels(2));
        using var plan = Plan(PlacementWithIcon(
            slice,
            screenPosition: new ScreenPoint(16, 16),
            iconRotation: 90,
            iconOpacity: 1,
            iconWidthLogical: 8,
            iconHeightLogical: 8));

        new SkiaTileRenderer().DrawLabels(frame, plan);

        using var snapshot = surface.OwnedSurface!.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        using var bitmap = SKBitmap.Decode(encoded);
        Assert.NotNull(bitmap);
        AssertPixel(bitmap!.GetPixel(13, 13), red: false, green: false, blue: true, 100, 155);
        AssertPixel(bitmap.GetPixel(19, 13), red: true, green: false, blue: false, 220, 255);
        AssertPixel(bitmap.GetPixel(13, 19), red: true, green: true, blue: false, 220, 255);
        AssertPixel(bitmap.GetPixel(19, 19), red: false, green: true, blue: false, 165, 220);
    }

    [Theory]
    [InlineData(4d, 1d, 220, 255)]
    [InlineData(8d, 0.5d, 110, 145)]
    public void A9_OffscreenPixelsVerifyLogicalIconSizeAndOpacity(
        double iconSize,
        double opacity,
        byte alphaMin,
        byte alphaMax)
    {
        const double deviceScale = 2;
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(32, 32), deviceScale);
        using var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(32, 32), deviceScale: deviceScale));
        var slice = Slice("sized", SpritePixelRatio.OneX, 2, 2, CornerPixels(2));
        using var plan = Plan(PlacementWithIcon(
            slice,
            screenPosition: new ScreenPoint(16, 16),
            iconOpacity: opacity,
            iconWidthLogical: iconSize,
            iconHeightLogical: iconSize));

        new SkiaTileRenderer().DrawLabels(frame, plan);

        using var snapshot = surface.OwnedSurface!.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        using var bitmap = SKBitmap.Decode(encoded);
        Assert.NotNull(bitmap);
        var left = (int)((16 - iconSize / 2) * deviceScale);
        var top = left;
        var half = (int)(iconSize / 2 * deviceScale);
        AssertPixel(bitmap!.GetPixel(left + half / 2, top + half / 2), true, false, false, alphaMin, alphaMax);
        Assert.Equal(0, bitmap.GetPixel(left - 2, top - 2).Alpha);
        Assert.Equal(0, bitmap.GetPixel(left + (int)(iconSize * deviceScale) + 1, top + 1).Alpha);
    }

    [Fact]
    public void A10_SameSliceIsCopiedOnceAndNoOpDoesNotAllocateSpriteResources()
    {
        var adapter = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(64, 64), new PhysicalPoint(0, 0));
        var viewport = SkiaTestFixtures.Viewport(new SizeD(64, 64));
        var copies = 0;
        var previousCopy = SkiaTileRenderer.SpriteCopyForTesting;
        SkiaTileRenderer.SpriteCopyForTesting = _ => copies++;
        try
        {
            var slice = Slice("marker", SpritePixelRatio.OneX, 1, 1, [255, 255, 255, 255]);
            using var frame = new SkiaTileRenderer().BeginFrame(surface, viewport);
            using var sameSlice = Plan(
                PlacementWithIcon(slice, screenPosition: new ScreenPoint(16, 16)),
                PlacementWithIcon(slice, screenPosition: new ScreenPoint(48, 48)));
            new SkiaTileRenderer().DrawLabels(frame, sameSlice);
            Assert.Equal(1, copies);
            Assert.Equal(2, adapter.DrawnImages.Count);

            copies = 0;
            using var empty = EmptyPlan();
            new SkiaTileRenderer().DrawLabels(frame, empty);
            Assert.Equal(0, copies);

            using var differentSlices = Plan(
                PlacementWithIcon(Slice("first", SpritePixelRatio.OneX, 1, 1, [255, 0, 0, 255]), screenPosition: new ScreenPoint(8, 8)),
                PlacementWithIcon(Slice("second", SpritePixelRatio.OneX, 2, 1, [0, 255, 0, 255, 0, 255, 0, 255]), screenPosition: new ScreenPoint(56, 56)));
            new SkiaTileRenderer().DrawLabels(frame, differentSlices);
            Assert.Equal(2, copies);

            var noOpAdapter = new TestCanvasAdapter();
            using var noOpSurface = SkiaRenderSurface.ForTesting(
                noOpAdapter,
                new SizeD(32, 32),
                new PhysicalPoint(0, 0));
            using var noOpFrame = new SkiaTileRenderer().BeginFrame(
                noOpSurface,
                SkiaTestFixtures.Viewport(new SizeD(32, 32)));
            noOpAdapter.Operations.Clear();
            using var noOpPlacement = Plan(PlacementWithoutResources());
            new SkiaTileRenderer().DrawLabels(noOpFrame, noOpPlacement);
            Assert.Empty(noOpAdapter.Operations);
        }
        finally
        {
            SkiaTileRenderer.SpriteCopyForTesting = previousCopy;
        }
    }

    [Fact]
    public void A10_SpriteImageAndBitmapCleanupContinueAfterInjectedFault()
    {
        var imageDisposed = 0;
        var bitmapDisposed = 0;
        var disposalOrder = new List<string>();
        var previousImage = SkiaTileRenderer.SpriteImageDisposedForTesting;
        var previousBitmap = SkiaTileRenderer.SpriteBitmapDisposedForTesting;
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        SkiaTileRenderer.SpriteImageDisposedForTesting = _ =>
        {
            imageDisposed++;
            disposalOrder.Add("image");
        };
        SkiaTileRenderer.SpriteBitmapDisposedForTesting = _ =>
        {
            bitmapDisposed++;
            disposalOrder.Add("bitmap");
        };
        SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
            kind == SkiaLabelResourceKind.SpriteImage ? new InvalidOperationException("sprite image cleanup") : null;
        try
        {
            var adapter = new TestCanvasAdapter();
            using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
            using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
            using var plan = Plan(PlacementWithIcon(Slice("marker", SpritePixelRatio.OneX, 1, 1, [255, 0, 0, 255])));
            var error = Assert.Throws<InvalidOperationException>(() => new SkiaTileRenderer().DrawLabels(frame, plan));
            Assert.Equal("sprite image cleanup", error.Message);
            Assert.Equal(1, imageDisposed);
            Assert.Equal(1, bitmapDisposed);
            Assert.Equal(new[] { "image", "bitmap" }, disposalOrder);
        }
        finally
        {
            SkiaTileRenderer.SpriteImageDisposedForTesting = previousImage;
            SkiaTileRenderer.SpriteBitmapDisposedForTesting = previousBitmap;
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
        }
    }

    [Fact]
    public void A10_PrimaryDrawFailureWinsSpriteCleanupFailureAndRestoresCanvas()
    {
        var imageDisposed = 0;
        var bitmapDisposed = 0;
        var paintDisposed = 0;
        var disposalOrder = new List<string>();
        var previousImage = SkiaTileRenderer.SpriteImageDisposedForTesting;
        var previousBitmap = SkiaTileRenderer.SpriteBitmapDisposedForTesting;
        var previousPaint = SkiaTileRenderer.LabelPaintDisposedForTesting;
        var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
        SkiaTileRenderer.SpriteImageDisposedForTesting = _ =>
        {
            imageDisposed++;
            disposalOrder.Add("image");
        };
        SkiaTileRenderer.SpriteBitmapDisposedForTesting = _ =>
        {
            bitmapDisposed++;
            disposalOrder.Add("bitmap");
        };
        SkiaTileRenderer.LabelPaintDisposedForTesting = _ => paintDisposed++;
        SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
            kind == SkiaLabelResourceKind.SpriteImage
                ? new InvalidOperationException("sprite cleanup")
                : null;
        try
        {
            var adapter = new TestCanvasAdapter { ThrowOnImageDraw = true };
            using var surface = SkiaRenderSurface.ForTesting(adapter, new SizeD(32, 32), new PhysicalPoint(0, 0));
            using var frame = new SkiaTileRenderer().BeginFrame(surface, SkiaTestFixtures.Viewport(new SizeD(32, 32)));
            using var plan = Plan(PlacementWithIcon(Slice("marker", SpritePixelRatio.OneX, 1, 1, [255, 0, 0, 255])));

            var error = Assert.Throws<InvalidOperationException>(() => new SkiaTileRenderer().DrawLabels(frame, plan));

            Assert.Equal("injected image draw failure", error.Message);
            Assert.Equal(1, imageDisposed);
            Assert.Equal(1, bitmapDisposed);
            Assert.Equal(1, paintDisposed);
            Assert.Equal(new[] { "image", "bitmap" }, disposalOrder);
            Assert.Contains("restore:2", adapter.Operations);
        }
        finally
        {
            SkiaTileRenderer.SpriteImageDisposedForTesting = previousImage;
            SkiaTileRenderer.SpriteBitmapDisposedForTesting = previousBitmap;
            SkiaTileRenderer.LabelPaintDisposedForTesting = previousPaint;
            SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
        }
    }

    [Fact]
    public void A10_SpriteFaultMatrixCleansCreatedResourcesExactlyOnce()
    {
        var cases = new[]
        {
            (Fault: SkiaLabelResourceKind.SpriteBitmap, Images: 0, Bitmaps: 0, Paints: 0, Restores: false),
            (Fault: SkiaLabelResourceKind.SpriteCopy, Images: 0, Bitmaps: 1, Paints: 0, Restores: false),
            (Fault: SkiaLabelResourceKind.SpriteImageCreate, Images: 0, Bitmaps: 1, Paints: 0, Restores: false),
            (Fault: SkiaLabelResourceKind.SpritePaintCreate, Images: 1, Bitmaps: 1, Paints: 0, Restores: true),
            (Fault: SkiaLabelResourceKind.SpriteImageDraw, Images: 1, Bitmaps: 1, Paints: 1, Restores: true),
        };

        foreach (var testCase in cases)
        {
            var imageDisposed = 0;
            var bitmapDisposed = 0;
            var paintDisposed = 0;
            var disposalOrder = new List<string>();
            var previousImage = SkiaTileRenderer.SpriteImageDisposedForTesting;
            var previousBitmap = SkiaTileRenderer.SpriteBitmapDisposedForTesting;
            var previousPaint = SkiaTileRenderer.LabelPaintDisposedForTesting;
            var previousFault = SkiaTileRenderer.LabelResourceFaultForTesting;
            SkiaTileRenderer.SpriteImageDisposedForTesting = _ =>
            {
                imageDisposed++;
                disposalOrder.Add("image");
            };
            SkiaTileRenderer.SpriteBitmapDisposedForTesting = _ =>
            {
                bitmapDisposed++;
                disposalOrder.Add("bitmap");
            };
            SkiaTileRenderer.LabelPaintDisposedForTesting = _ => paintDisposed++;
            SkiaTileRenderer.LabelResourceFaultForTesting = kind =>
                kind == testCase.Fault
                    ? new InvalidOperationException($"injected {kind}")
                    : null;
            try
            {
                var adapter = new TestCanvasAdapter();
                using var surface = SkiaRenderSurface.ForTesting(
                    adapter,
                    new SizeD(32, 32),
                    new PhysicalPoint(0, 0));
                using var frame = new SkiaTileRenderer().BeginFrame(
                    surface,
                    SkiaTestFixtures.Viewport(new SizeD(32, 32)));
                using var plan = Plan(
                    PlacementWithIcon(
                        Slice("marker", SpritePixelRatio.OneX, 1, 1, [255, 0, 0, 255])));

                var error = Assert.Throws<InvalidOperationException>(
                    () => new SkiaTileRenderer().DrawLabels(frame, plan));

                Assert.Equal($"injected {testCase.Fault}", error.Message);
                Assert.Equal(testCase.Images, imageDisposed);
                Assert.Equal(testCase.Bitmaps, bitmapDisposed);
                Assert.Equal(testCase.Paints, paintDisposed);
                var expectedOrder = testCase.Images == 1
                    ? new[] { "image", "bitmap" }
                    : testCase.Bitmaps == 1
                        ? new[] { "bitmap" }
                        : Array.Empty<string>();
                Assert.Equal(expectedOrder, disposalOrder);
                if (testCase.Restores)
                {
                    Assert.Contains("restore:2", adapter.Operations);
                }
            }
            finally
            {
                SkiaTileRenderer.SpriteImageDisposedForTesting = previousImage;
                SkiaTileRenderer.SpriteBitmapDisposedForTesting = previousBitmap;
                SkiaTileRenderer.LabelPaintDisposedForTesting = previousPaint;
                SkiaTileRenderer.LabelResourceFaultForTesting = previousFault;
            }
        }
    }

    private static ResolvedLabelFramePlan<SkiaPreparedTile> EmptyPlan() =>
        new(Array.Empty<LabelPlacementResult>(), Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());

    private static ResolvedLabelFramePlan<SkiaPreparedTile> Plan(params LabelPlacementResult[] placements) =>
        new(placements, Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());

    private static LabelPlacementResult PlacementWithIcon(
        SpriteImageSlice slice,
        bool includeGlyph = false,
        ScreenPoint? screenPosition = null,
        double iconRotation = 0,
        double iconOpacity = 1,
        double? iconWidthLogical = null,
        double? iconHeightLogical = null)
    {
        var tile = new TileId(0, 0, 0);
        var placement = new TilePlacement(tile, 0);
        var identity = new PreparedLabelIdentity(
            "src", tile, new TileContentRevision(1), 1, "label", 0, "roads", 0, 0);
        var layout = new PointIconLayout(
            identity,
            placement,
            "label",
            slice.Name,
            slice.RequestedRatio,
            slice,
            iconWidthLogical ?? (slice.PixelWidth / slice.PixelRatio),
            iconHeightLogical ?? (slice.PixelHeight / slice.PixelRatio),
            iconRotation,
            iconOpacity,
            PointLabelOrderMode.Source,
            null);
        var glyphs = includeGlyph
            ? new[]
            {
                new LabelGlyphDrawCommand(
                    65,
                    new byte[] { 255 },
                    1,
                    1,
                    1,
                    1,
                    0,
                    1,
                    1,
                    0,
                    1,
                    0),
            }
            : Array.Empty<LabelGlyphDrawCommand>();
        return new LabelPlacementResult(
            "label",
            screenPosition ?? new ScreenPoint(0, 0),
            24,
            0,
            LabelColor("#ffffff"),
            LabelColor("#00000000"),
            1,
            0,
            0,
            glyphs,
            new LabelIconDrawCommand(layout));
    }

    private static LabelPlacementResult PlacementWithoutResources() =>
        new(
            "noop",
            new ScreenPoint(0, 0),
            24,
            0,
            LabelColor("#ffffff"),
            LabelColor("#00000000"),
            1,
            0,
            0,
            Array.Empty<LabelGlyphDrawCommand>());

    private static SpriteImageSlice Slice(
        string name,
        SpritePixelRatio ratio,
        int width,
        int height,
        byte[] bytes) =>
        new(name, ratio, ratio == SpritePixelRatio.OneX ? 1 : 2, width, height, bytes, false);

    private static StyleColor LabelColor(string color) =>
        StyleCompiler.Compile(
            System.Text.Encoding.UTF8.GetBytes(
                $"{{\"version\":8,\"sources\":{{\"s\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}}},\"layers\":[{{\"id\":\"line\",\"type\":\"line\",\"source\":\"s\",\"source-layer\":\"roads\",\"paint\":{{\"line-color\":\"{color}\"}}}}]}}"))
            .Layers[0]
            .Line!
            .Color;

    private static byte[] CornerPixels(int size)
    {
        var bytes = new byte[checked(size * size * 4)];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var top = y < size / 2;
                var left = x < size / 2;
                var offset = checked((y * size + x) * 4);
                var pixel = top
                    ? left ? new byte[] { 255, 0, 0, 255 } : new byte[] { 0, 192, 0, 192 }
                    : left ? new byte[] { 0, 0, 128, 128 } : new byte[] { 255, 255, 0, 255 };
                pixel.CopyTo(bytes, offset);
            }
        }

        return bytes;
    }

    private static void AssertPixel(
        SKColor pixel,
        bool red,
        bool green,
        bool blue,
        byte alphaMin,
        byte alphaMax)
    {
        Assert.InRange(pixel.Alpha, alphaMin, alphaMax);
        if (red) Assert.True(pixel.Red > 170);
        else Assert.True(pixel.Red < 100);
        if (green) Assert.True(pixel.Green > 170);
        else Assert.True(pixel.Green < 100);
        if (blue) Assert.True(pixel.Blue > 70);
        else Assert.True(pixel.Blue < 100);
    }
}
