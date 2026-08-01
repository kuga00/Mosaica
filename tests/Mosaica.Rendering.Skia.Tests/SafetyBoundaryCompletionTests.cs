using System.Reflection;
using Mosaica.Core;
using Mosaica.Rendering;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class SafetyBoundaryCompletionTests
{
    [Fact]
    public void DefaultContentRevisionIsAcceptedAndDraws()
    {
        var renderer = new SkiaTileRenderer();
        var style = SkiaTestFixtures.LineStyle();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(),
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

        renderer.DrawTile(
            frame,
            prepared,
            new TilePlacement(new TileId(0, 0, 0), 0));

        Assert.Equal(default, prepared.Key.ContentRevision);
        Assert.Contains("draw", canvas.Operations);
    }

    [Fact]
    public void PaddingBeyondViewportIsRejectedBeforeCanvasMutation()
    {
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var viewport = SkiaTestFixtures.Viewport(
            new SizeD(20, 20),
            padding: new Insets(11, 0, 10, 0));

        Assert.Throws<ArgumentException>(() =>
            new SkiaTileRenderer().BeginFrame(surface, viewport));
        Assert.Empty(canvas.Operations);
    }

    [Fact]
    public void FloatUnrepresentableTileTranslationIsRejectedBeforeTileCanvasMutation()
    {
        var renderer = new SkiaTileRenderer();
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(double.MaxValue, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(20, 20), 1));
        using var frame = renderer.BeginFrame(surface, viewport);
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));
        var before = canvas.Operations.ToArray();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 0)));

        Assert.Equal(before, canvas.Operations);
    }

    [Fact]
    public void OwnedSurfaceDisposeReleasesOwnedNativeSurface()
    {
        var surface = SkiaRenderSurface.CreateOwned(new SizeD(8, 8), 1);
        var owned = surface.OwnedSurface;
        Assert.NotNull(owned);

        surface.Dispose();

        Assert.True(IsDisposed(owned!));
    }

    [Fact]
    public void BorrowedViewportThatExceedsBackingIsRejectedBeforeCanvasMutation()
    {
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(80, 0));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SkiaTileRenderer().BeginFrame(
                surface,
                SkiaTestFixtures.Viewport(new SizeD(30, 20))));
        Assert.Empty(canvas.Operations);
    }

    [Fact]
    public void SurfaceDoesNotOwnDeviceScaleProperty()
    {
        Assert.Null(typeof(SkiaRenderSurface).GetProperty(
            "DeviceScale",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance));
    }

    [Fact]
    public void FrameDisposeIsIdempotentAndRestoresOnce()
    {
        var canvas = new TestCanvasAdapter();
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        var frame = new SkiaTileRenderer().BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20)));

        frame.Dispose();
        frame.Dispose();

        Assert.Equal(1, canvas.Operations.Count(operation => operation == "restore:1"));
    }

    [Fact]
    public void FaultedFrameRejectsSubsequentDrawWithoutCanvasMutation()
    {
        var renderer = new SkiaTileRenderer();
        var canvas = new TestCanvasAdapter
        {
            RestoreFailure = count => count == 2
                ? new InvalidOperationException("injected tile restore failure")
                : null,
        };
        using var surface = SkiaRenderSurface.ForTesting(
            canvas,
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));
        using var frame = renderer.BeginFrame(
            surface,
            SkiaTestFixtures.Viewport(new SizeD(20, 20)));
        using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));

        Assert.Throws<InvalidOperationException>(() =>
            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 0)));
        var beforeSecondDraw = canvas.Operations.ToArray();
        canvas.RestoreFailure = null;

        Assert.Throws<InvalidOperationException>(() =>
            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 0)));
        Assert.Equal(beforeSecondDraw, canvas.Operations);
    }

    private static bool IsDisposed(SKNativeObject value)
    {
        var property = typeof(SKNativeObject).GetProperty(
            "IsDisposed",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(property);
        return (bool)property.GetValue(value)!;
    }
}
