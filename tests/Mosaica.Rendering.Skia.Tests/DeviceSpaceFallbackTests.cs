using System.Collections.Concurrent;
using System.Reflection;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Rendering.Skia.Tests;

[Collection("SharedHookSerial")]
public sealed class DeviceSpaceFallbackTests
{
    [Fact]
    public void NormalScaleDoesNotClonePreparedPath()
    {
        var clones = new List<SKPath>();
        SkiaPathBuilder.TransientPathCreatedForTesting = clones.Add;
        try
        {
            var renderer = new SkiaTileRenderer();
            var canvas = new TestCanvasAdapter();
            using var surface = SkiaRenderSurface.ForTesting(
                canvas,
                new SizeD(100, 100),
                new PhysicalPoint(0, 0));
            using var frame = renderer.BeginFrame(
                surface,
                SkiaTestFixtures.Viewport(new SizeD(20, 20)));
            using var prepared = SkiaTestFixtures.PreparedLineTile(new TileId(0, 0, 0));

            renderer.DrawTile(
                frame,
                prepared,
                new TilePlacement(new TileId(0, 0, 0), 0));
        }
        finally
        {
            SkiaPathBuilder.TransientPathCreatedForTesting = null;
        }

        Assert.Empty(clones);
    }

    [Fact]
    public void NormalScaleWithRepresentableExtremeWidthUsesDisposedTransientPath()
    {
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"l","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":3e38}}]}
            """);
        var renderer = new SkiaTileRenderer();
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(extent: 1024),
            style,
            default);
        var clones = new List<SKPath>();
        SkiaPathBuilder.TransientPathCreatedForTesting = clones.Add;
        var canvas = new TestCanvasAdapter();
        try
        {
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
        }
        finally
        {
            SkiaPathBuilder.TransientPathCreatedForTesting = null;
        }

        Assert.Equal(0.5f, (float)RenderMath.ComputeLocalScale(1024, 0, 0));
        Assert.Equal(3e38f, Assert.Single(canvas.DrawnStrokeWidths));
        var clone = Assert.Single(clones);
        Assert.True(IsDisposed(clone));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ConcurrentExtremeWidthDrawKeepsOriginalPathUnchangedAndDisposesClones()
    {
        var renderer = new SkiaTileRenderer();
        var style = StyleCompiler.Compile("""
            {"version":8,"sources":{"s":{"type":"vector","tiles":["x"]}},
             "layers":[{"id":"l","type":"line","source":"s","source-layer":"roads",
                         "paint":{"line-width":3e38}}]}
            """);
        using var prepared = renderer.PrepareTile(
            "s",
            new TileId(0, 0, 0),
            SkiaTestFixtures.LineTile(extent: 1024),
            style,
            default);
        var originalPath = prepared.TypedDrawables[0].Batches[0].Features[0].Paths[0];
        var originalBounds = originalPath.Bounds;
        var clones = new ConcurrentBag<SKPath>();
        SkiaPathBuilder.TransientPathCreatedForTesting = clones.Add;
        try
        {
            var viewport = SkiaTestFixtures.Viewport(new SizeD(20, 20));
            var gate = new Barrier(2);
            var tasks = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                var canvas = new TestCanvasAdapter();
                using var surface = SkiaRenderSurface.ForTesting(
                    canvas,
                    new SizeD(100, 100),
                    new PhysicalPoint(0, 0));
                using var frame = renderer.BeginFrame(surface, viewport);
                gate.SignalAndWait();
                renderer.DrawTile(
                    frame,
                    prepared,
                    new TilePlacement(new TileId(0, 0, 0), 0));
            }));

            await Task.WhenAll(tasks);
        }
        finally
        {
            SkiaPathBuilder.TransientPathCreatedForTesting = null;
        }

        Assert.Equal(originalBounds, originalPath.Bounds);
        Assert.False(IsDisposed(originalPath));
        Assert.Equal(2, clones.Count);
        Assert.All(clones, clone => Assert.True(IsDisposed(clone)));
    }

    private static bool IsDisposed(SKPath path)
    {
        var property = typeof(SKNativeObject).GetProperty(
            "IsDisposed",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(property);
        return (bool)property.GetValue(path)!;
    }
}
