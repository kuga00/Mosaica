using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;
using System.Reflection;
using System.Text;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class OverlayRenderingTests
{
    [Fact]
    public void P9_6b_A1_PaintCacheReusesCompleteKeyAndDiagnosticsPreservePixels()
    {
        var viewport = new MapViewport(100, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var red = new MapOverlayColor(220, 30, 40, 255);
        var overlays = new MapOverlay[]
        {
            new MapMarker("m1", AtScreen(12, 12, camera, viewport), red, 8),
            new MapMarker("m2", AtScreen(28, 12, camera, viewport), red, 8),
            new MapPolygon("p", Ring(45, 10, 65, 30, camera, viewport), [], red),
            new MapPolyline("l1", [AtScreen(10, 55, camera, viewport), AtScreen(35, 55, camera, viewport)],
                red, 2, 1, MapOverlayLineJoin.Miter, MapOverlayLineCap.Butt),
            new MapPolyline("l2", [AtScreen(45, 55, camera, viewport), AtScreen(70, 55, camera, viewport)],
                red, 2, 1, MapOverlayLineJoin.Miter, MapOverlayLineCap.Butt),
        };
        var paints = new List<SKPaint>();
        SkiaOverlayResourceDiagnosticsSnapshot? observed = null;
        var prior = SkiaOverlayRenderer.HooksForTesting;
        SKBitmap withDiagnostics;
        try
        {
            SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
            {
                BeforeDraw = (_, _, paint) => paints.Add(paint),
                ResourceDiagnosticsObserved = value => observed = value,
            };
            withDiagnostics = Render(overlays, camera, viewport);
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = prior;
        }

        using (withDiagnostics)
        {
            Assert.Equal(5, paints.Count);
            Assert.Same(paints[0], paints[1]);
            Assert.Same(paints[0], paints[2]);
            Assert.Same(paints[3], paints[4]);
            Assert.NotSame(paints[0], paints[3]);
            Assert.True(observed.HasValue);
            Assert.Equal(5, observed.Value.PaintRequests);
            Assert.Equal(2, observed.Value.PaintCreates);
            Assert.Equal(3, observed.Value.PaintReuseHits);
            Assert.Equal(5, observed.Value.ScratchPathRequests);
            Assert.Equal(1, observed.Value.ScratchPathCreates);
            Assert.Equal(5, observed.Value.ScratchPathResetUses);
            Assert.Equal(1, observed.Value.ScratchPathDisposes);
            Assert.Equal(5, observed.Value.DrawSubmits);
            Assert.Equal(3, observed.Value.CleanupAttempts);
            Assert.Equal(0, observed.Value.CleanupFailures);

            var baseline = Render(overlays, camera, viewport);
            using (baseline)
                Assert.Equal(Digest(baseline), Digest(withDiagnostics));
        }
    }

    [Fact]
    public void P9_6b_A2_PaintKeyIncludesStyleColorAlphaWidthCapAndJoin()
    {
        var viewport = new MapViewport(180, 120, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var paints = new List<SKPaint>();
        var overlays = new List<MapOverlay>
        {
            new MapMarker("style", AtScreen(8, 8, camera, viewport), new MapOverlayColor(1, 2, 3, 255), 6,
                strokeColor: new MapOverlayColor(1, 2, 3, 255), strokeWidth: 1),
        };

        void AddLine(string id, byte r, byte g, byte b, byte a, double width,
            MapOverlayLineCap cap = MapOverlayLineCap.Butt,
            MapOverlayLineJoin join = MapOverlayLineJoin.Miter,
            double opacity = 1)
        {
            var y = 15 + overlays.Count * 6;
            overlays.Add(new MapPolyline(id,
                [AtScreen(5, y, camera, viewport), AtScreen(35, y, camera, viewport)],
                new MapOverlayColor(r, g, b, a), width, opacity, join, cap));
        }

        AddLine("rgb-a", 10, 20, 30, 255, 2);
        AddLine("rgb-b", 11, 20, 30, 255, 2);
        AddLine("alpha-a", 10, 20, 30, 200, 2);
        AddLine("alpha-b", 10, 20, 30, 201, 2);
        AddLine("width-a", 10, 20, 30, 255, 3);
        AddLine("width-b", 10, 20, 30, 255, 4);
        AddLine("cap-a", 10, 20, 30, 255, 5, MapOverlayLineCap.Butt);
        AddLine("cap-b", 10, 20, 30, 255, 5, MapOverlayLineCap.Round);
        AddLine("join-a", 10, 20, 30, 255, 6, MapOverlayLineCap.Butt, MapOverlayLineJoin.Miter);
        AddLine("join-b", 10, 20, 30, 255, 6, MapOverlayLineCap.Butt, MapOverlayLineJoin.Bevel);
        AddLine("quantized-a", 40, 50, 60, 100, 7, opacity: .5);
        AddLine("quantized-b", 40, 50, 60, 50, 7);

        var prior = SkiaOverlayRenderer.HooksForTesting;
        try
        {
            SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
            {
                BeforeDraw = (_, _, paint) => paints.Add(paint),
            };
            using var bitmap = Render(overlays, camera, viewport);
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = prior;
        }

        Assert.Equal(14, paints.Count);
        Assert.NotSame(paints[0], paints[1]); // fill versus stroke
        Assert.NotSame(paints[2], paints[3]); // final RGB
        Assert.NotSame(paints[4], paints[5]); // final alpha
        Assert.NotSame(paints[6], paints[7]); // effective width
        Assert.NotSame(paints[8], paints[9]); // cap
        Assert.NotSame(paints[10], paints[11]); // join
        Assert.Same(paints[12], paints[13]); // raw opacity converges to one final alpha

        using var scope = new SkiaOverlayDrawResourceScope(null);
        var fillWithWidth = scope.GetPaint(new MapOverlayColor(90, 91, 92, 255), 1,
            SKPaintStyle.Fill, 2, SKStrokeCap.Butt, SKStrokeJoin.Miter, "fill");
        var strokeWithWidth = scope.GetPaint(new MapOverlayColor(90, 91, 92, 255), 1,
            SKPaintStyle.Stroke, 0, SKStrokeCap.Butt, SKStrokeJoin.Miter, "stroke");
        Assert.NotSame(fillWithWidth, strokeWithWidth);
    }

    [Fact]
    public void P9_6b_A3_ScratchPathResetsBetweenItemsAndSharesMarkerAndPolygonStages()
    {
        var viewport = new MapViewport(120, 100, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var overlays = new MapOverlay[]
        {
            new MapMarker("marker-1", AtScreen(12, 12, camera, viewport),
                new MapOverlayColor(240, 20, 20, 255), 8),
            new MapPolygon("hole", Ring(30, 10, 60, 40, camera, viewport),
                [Ring(40, 20, 50, 30, camera, viewport)], new MapOverlayColor(20, 240, 20, 255)),
            new MapPolyline("line", [AtScreen(70, 12, camera, viewport), AtScreen(95, 12, camera, viewport)],
                new MapOverlayColor(20, 20, 240, 255), 3),
            new MapPolygon("plain", Ring(30, 55, 60, 85, camera, viewport), [],
                new MapOverlayColor(20, 240, 240, 255)),
            new MapMarker("marker-2", AtScreen(90, 75, camera, viewport),
                new MapOverlayColor(240, 20, 240, 255), 8),
        };
        var paths = new List<SKPath>();
        var pathReferences = new List<SKPath>();
        var stages = new List<string>();
        SkiaOverlayResourceDiagnosticsSnapshot? observed = null;
        var prior = SkiaOverlayRenderer.HooksForTesting;
        SKBitmap observedBitmap;
        try
        {
            SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
            {
                BeforeDraw = (stage, path, _) =>
                {
                    stages.Add(stage);
                    pathReferences.Add(path);
                    paths.Add(new SKPath(path));
                },
                ResourceDiagnosticsObserved = value => observed = value,
            };
            observedBitmap = Render(overlays, camera, viewport);
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = prior;
        }

        try
        {
            Assert.Equal(new[] { "MarkerFill", "PolygonFill", "PolylineStroke", "PolygonFill", "MarkerFill" }, stages);
            Assert.Equal(5, paths.Count);
            Assert.All(pathReferences, path => Assert.True(ReferenceEquals(pathReferences[0], path)));
            Assert.Equal(new[]
            {
                SKPathFillType.Winding, SKPathFillType.EvenOdd, SKPathFillType.Winding,
                SKPathFillType.EvenOdd, SKPathFillType.Winding,
            }, paths.Select(path => path.FillType));
            Assert.Equal(8, paths[1].PointCount);
            Assert.Equal(2, paths[2].PointCount);
            Assert.Equal(4, paths[3].PointCount);
            Assert.Equal(paths[0].PointCount, paths[4].PointCount);
            Assert.True(observed.HasValue);
            Assert.Equal(5, observed.Value.ScratchPathRequests);
            Assert.Equal(1, observed.Value.ScratchPathCreates);
            Assert.Equal(5, observed.Value.ScratchPathResetUses);
            Assert.Equal(1, observed.Value.ScratchPathDisposes);

            using var baseline = Render(overlays, camera, viewport);
            Assert.Equal(Digest(baseline), Digest(observedBitmap));
        }
        finally
        {
            foreach (var path in paths) path.Dispose();
            observedBitmap.Dispose();
        }
    }

    [Fact]
    public void P9_6b_A4_ResourceDiagnosticsPreserveOrderPixelsAndHit()
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var overlays = new MapOverlay[]
        {
            new MapPolygon("polygon", Ring(45, 10, 70, 35, camera, viewport), [],
                new MapOverlayColor(0, 180, 0, 255), zIndex: -1),
            new MapPolyline("line", [AtScreen(10, 45, camera, viewport), AtScreen(70, 45, camera, viewport)],
                new MapOverlayColor(0, 0, 255, 255), 4),
            new MapMarker("marker", AtScreen(25, 25, camera, viewport),
                new MapOverlayColor(255, 0, 0, 255), 12, zIndex: 1),
        };
        var snapshot = Snapshot(overlays, camera, viewport);

        (PixelDigest Pixels, string[] Order, string? Hit, int Diagnostics) Execute(bool diagnosticsEnabled)
        {
            var order = new List<string>();
            var diagnostics = 0;
            var prior = SkiaOverlayRenderer.HooksForTesting;
            try
            {
                SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
                {
                    StageObserved = stage => order.Add(stage),
                    BeforeDraw = (stage, _, _) => order.Add(stage),
                    ResourceDiagnosticsObserved = diagnosticsEnabled ? _ => diagnostics++ : null,
                };
                using var surface = SkiaRenderSurface.CreateOwned(
                    new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale);
                surface.Canvas.Clear(SKColors.Transparent);
                SkiaOverlayRenderer.Render(surface, Viewport(camera, viewport), snapshot);
                using var image = surface.OwnedSurface!.Snapshot();
                using var bitmap = new SKBitmap(image.Info);
                Assert.True(image.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0));
                return (Digest(bitmap), order.ToArray(), snapshot.HitTest(new ScreenPoint(25, 25))?.Id,
                    diagnostics);
            }
            finally
            {
                SkiaOverlayRenderer.HooksForTesting = prior;
            }
        }

        var without = Execute(false);
        var with = Execute(true);
        Assert.Equal(without.Order, with.Order);
        Assert.Equal(without.Pixels, with.Pixels);
        Assert.Equal(without.Hit, with.Hit);
        Assert.Equal(0, without.Diagnostics);
        Assert.Equal(1, with.Diagnostics);
    }

    [Fact]
    public void P9_6b_A5_BodyAndCleanupFaultsPreserveBodyAndContinueLifoCleanup()
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var body = new InjectedOverlayDrawException("body");
        var cleanup = new InvalidOperationException("cleanup");
        var created = new List<SKObject>();
        var disposeAttempts = new List<string>();
        Exception? fault = null;
        var faultCount = 0;
        SkiaOverlayResourceDiagnosticsSnapshot? observed = null;
        var prior = SkiaOverlayRenderer.HooksForTesting;
        try
        {
            SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
            {
                NativeCreated = (_, value) => created.Add(value),
                NativeDisposed = (stage, _) =>
                {
                    disposeAttempts.Add(stage);
                    if (stage == "MarkerFill") throw cleanup;
                },
                BeforeDraw = (stage, _, _) =>
                {
                    if (stage == "MarkerStroke") throw body;
                },
                FaultObserved = exception =>
                {
                    faultCount++;
                    fault = exception;
                    throw new InvalidOperationException("fault callback");
                },
                ResourceDiagnosticsObserved = value => observed = value,
            };
            var thrown = Assert.Throws<InjectedOverlayDrawException>(() => Render([
                new MapMarker("marker", AtScreen(20, 20, camera, viewport),
                    new MapOverlayColor(1, 2, 3, 255), 10,
                    strokeColor: new MapOverlayColor(4, 5, 6, 255), strokeWidth: 2),
            ], camera, viewport));
            Assert.Same(body, thrown);
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = prior;
        }

        Assert.Equal(3, created.Count);
        Assert.Equal(new[] { "MarkerStroke", "MarkerFill", "ScratchPath" }, disposeAttempts);
        Assert.Equal(1, faultCount);
        Assert.Same(body, fault);
        Assert.True(observed.HasValue);
        Assert.Equal(3, observed.Value.CleanupAttempts);
        Assert.Equal(1, observed.Value.CleanupFailures);

        using var healthy = Render([
            new MapMarker("healthy", AtScreen(20, 20, camera, viewport),
                new MapOverlayColor(10, 20, 30, 255), 10),
        ], camera, viewport);
        Assert.NotEqual((byte)0, healthy.GetPixel(20, 20).Alpha);
    }

    [Theory]
    [InlineData("ScratchPath")]
    [InlineData("MarkerFill")]
    public void P9_6b_A5_NativeCreatedFailureStillCleansOwnedResources(string failingStage)
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var expected = new InjectedOverlayDrawException(failingStage);
        var disposed = new List<string>();
        Exception? observedFault = null;
        SkiaOverlayResourceDiagnosticsSnapshot? diagnostics = null;
        var prior = SkiaOverlayRenderer.HooksForTesting;
        try
        {
            SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
            {
                NativeCreated = (stage, _) =>
                {
                    if (stage == failingStage) throw expected;
                },
                NativeDisposed = (stage, _) => disposed.Add(stage),
                FaultObserved = exception => observedFault = exception,
                ResourceDiagnosticsObserved = value => diagnostics = value,
            };
            var thrown = Assert.Throws<InjectedOverlayDrawException>(() => Render([
                new MapMarker("marker", AtScreen(20, 20, camera, viewport),
                    new MapOverlayColor(1, 2, 3, 255), 10),
            ], camera, viewport));
            Assert.Same(expected, thrown);
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = prior;
        }

        Assert.Same(expected, observedFault);
        Assert.True(diagnostics.HasValue);
        Assert.Equal(failingStage == "ScratchPath" ? 1 : 2, diagnostics.Value.CleanupAttempts);
        Assert.Contains(failingStage, disposed);
        Assert.Equal(0, diagnostics.Value.PaintReuseHits);
        if (failingStage == "ScratchPath")
        {
            Assert.Equal(1, diagnostics.Value.ScratchPathCreates);
            Assert.Equal(0, diagnostics.Value.PaintCreates);
            Assert.Equal(0, diagnostics.Value.PaintRequests);
            Assert.Equal(0, diagnostics.Value.DrawSubmits);
        }
        else
        {
            Assert.Equal(1, diagnostics.Value.ScratchPathCreates);
            Assert.Equal(1, diagnostics.Value.PaintCreates);
            Assert.Equal(1, diagnostics.Value.PaintRequests);
            Assert.Equal(0, diagnostics.Value.DrawSubmits);
        }
    }

    [Fact]
    public void P9_6b_A5_CleanupOnlyFaultUsesFirstCleanupAndSwallowsFaultCallback()
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var cleanup = new InvalidOperationException("cleanup-only");
        Exception? observedFault = null;
        var faultCount = 0;
        var disposed = new List<string>();
        var prior = SkiaOverlayRenderer.HooksForTesting;
        try
        {
            SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
            {
                NativeDisposed = (stage, _) =>
                {
                    disposed.Add(stage);
                    if (stage == "ScratchPath") throw cleanup;
                },
                FaultObserved = exception =>
                {
                    faultCount++;
                    observedFault = exception;
                    throw new InvalidOperationException("fault callback");
                },
            };
            var thrown = Assert.Throws<InvalidOperationException>(() => Render([
                new MapMarker("marker", AtScreen(20, 20, camera, viewport),
                    new MapOverlayColor(1, 2, 3, 255), 10),
            ], camera, viewport));
            Assert.Same(cleanup, thrown);
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = prior;
        }

        Assert.Equal(new[] { "MarkerFill", "ScratchPath" }, disposed);
        Assert.Equal(1, faultCount);
        Assert.Same(cleanup, observedFault);
    }

    [Fact]
    public void P9_6b_A5_AfterDrawFaultUsesBodyPrecedence()
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var body = new InjectedOverlayDrawException("after-draw");
        Exception? fault = null;
        var prior = SkiaOverlayRenderer.HooksForTesting;
        try
        {
            SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
            {
                AfterDraw = (_, _, _) => throw body,
                FaultObserved = exception => fault = exception,
            };
            var thrown = Assert.Throws<InjectedOverlayDrawException>(() => Render([
                new MapMarker("marker", AtScreen(20, 20, camera, viewport),
                    new MapOverlayColor(1, 2, 3, 255), 10),
            ], camera, viewport));
            Assert.Same(body, thrown);
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = prior;
        }

        Assert.Same(body, fault);
    }

    [Fact]
    public void P9_6b_A5_NativeCreatedSeesInitializedPaintProperties()
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        (bool IsAntialias, SKPaintStyle Style, SKColor Color, float StrokeWidth)? observedPaint = null;
        var prior = SkiaOverlayRenderer.HooksForTesting;
        try
        {
            SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
            {
                NativeCreated = (stage, value) =>
                {
                    if (stage == "MarkerFill")
                    {
                        var paint = Assert.IsType<SKPaint>(value);
                        observedPaint = (paint.IsAntialias, paint.Style, paint.Color, paint.StrokeWidth);
                    }
                },
            };
            using var bitmap = Render([
                new MapMarker("marker", AtScreen(20, 20, camera, viewport),
                    new MapOverlayColor(11, 22, 33, 255), 10),
            ], camera, viewport);
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = prior;
        }

        Assert.NotNull(observedPaint);
        Assert.True(observedPaint!.Value.IsAntialias);
        Assert.Equal(SKPaintStyle.Fill, observedPaint.Value.Style);
        Assert.Equal(new SKColor(11, 22, 33, 255), observedPaint.Value.Color);
        Assert.Equal(0, observedPaint.Value.StrokeWidth);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_6b_A6_ParallelRendersHaveDisjointScopeAndNativeReferences()
    {
        var viewport = new MapViewport(100, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var snapshot = Snapshot([
            new MapMarker("m1", AtScreen(20, 20, camera, viewport), new MapOverlayColor(255, 0, 0, 255), 10),
            new MapMarker("m2", AtScreen(40, 20, camera, viewport), new MapOverlayColor(255, 0, 0, 255), 10),
            new MapPolyline("line", [AtScreen(10, 60, camera, viewport), AtScreen(80, 60, camera, viewport)],
                new MapOverlayColor(0, 0, 255, 255), 3),
        ], camera, viewport);
        var createPlan = typeof(SkiaOverlayRenderer).GetMethod(
            "CreatePlan", BindingFlags.Static | BindingFlags.NonPublic)!;
        var plan = createPlan.Invoke(null, [snapshot])!;
        var renderWithPlan = typeof(SkiaOverlayRenderer).GetMethod(
            "Render", BindingFlags.Static | BindingFlags.NonPublic, null,
            [typeof(SkiaRenderSurface), typeof(ViewportSnapshot), plan.GetType(), typeof(IReadOnlyList<MapOverlay>)], null)!;
        using var barrier = new Barrier(2);

        async Task<ParallelOverlayResult> RenderOneAsync() => await Task.Run(() =>
        {
            var created = new List<SKObject>();
            var disposed = new List<SKObject>();
            var order = new List<string>();
            var firstDraw = true;
            var prior = SkiaOverlayRenderer.HooksForTesting;
            try
            {
                SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
                {
                    NativeCreated = (_, value) => created.Add(value),
                    NativeDisposed = (_, value) => disposed.Add(value),
                    BeforeDraw = (stage, _, _) =>
                    {
                        order.Add(stage);
                        if (firstDraw)
                        {
                            firstDraw = false;
                            barrier.SignalAndWait(TimeSpan.FromSeconds(5));
                        }
                    },
                };
                using var surface = SkiaRenderSurface.CreateOwned(
                    new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale);
                surface.Canvas.Clear(SKColors.Transparent);
                renderWithPlan.Invoke(null, [surface, Viewport(camera, viewport), plan, null]);
                using var image = surface.OwnedSurface!.Snapshot();
                using var bitmap = new SKBitmap(image.Info);
                Assert.True(image.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0));
                return new ParallelOverlayResult(created, disposed, order, Digest(bitmap));
            }
            finally
            {
                SkiaOverlayRenderer.HooksForTesting = prior;
            }
        });

        var results = await Task.WhenAll(RenderOneAsync(), RenderOneAsync()).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, results.Length);
        Assert.Equal(results[0].DrawOrder, results[1].DrawOrder);
        Assert.Equal(results[0].Pixels, results[1].Pixels);
        Assert.Equal(results[0].Created.Count, results[1].Created.Count);
        Assert.Equal(results[0].Disposed.Count, results[1].Disposed.Count);
        foreach (var first in results[0].Created)
            Assert.All(results[1].Created, second => Assert.False(ReferenceEquals(first, second)));
        foreach (var first in results[0].Disposed)
            Assert.All(results[1].Disposed, second => Assert.False(ReferenceEquals(first, second)));
    }

    [Fact]
    public void P9_6b_A7_InvisibleItemsDoNotRequestNativeResources()
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var stages = new List<string>();
        SkiaOverlayResourceDiagnosticsSnapshot? diagnostics = null;
        var prior = SkiaOverlayRenderer.HooksForTesting;
        try
        {
            SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
            {
                BeforeDraw = (stage, _, _) => stages.Add(stage),
                ResourceDiagnosticsObserved = value => diagnostics = value,
            };
            using var bitmap = Render([
                new MapMarker("hidden", AtScreen(10, 10, camera, viewport),
                    new MapOverlayColor(1, 2, 3, 255), 10, isVisible: false),
                new MapMarker("shown", AtScreen(30, 30, camera, viewport),
                    new MapOverlayColor(4, 5, 6, 255), 10),
            ], camera, viewport);
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = prior;
        }

        Assert.Equal(["MarkerFill"], stages);
        Assert.True(diagnostics.HasValue);
        Assert.Equal(1, diagnostics.Value.ScratchPathRequests);
        Assert.Equal(1, diagnostics.Value.ScratchPathCreates);
        Assert.Equal(1, diagnostics.Value.PaintRequests);
        Assert.Equal(1, diagnostics.Value.PaintCreates);
        Assert.Equal(1, diagnostics.Value.DrawSubmits);
    }

    [Fact]
    public void P9_6b_A7_EmptyPlanDoesNotCreateResourceScope()
    {
        var viewport = new MapViewport(40, 40, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var created = 0;
        var diagnosticsObserved = false;
        var stages = new List<string>();
        var prior = SkiaOverlayRenderer.HooksForTesting;
        try
        {
            SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
            {
                StageObserved = stage => stages.Add(stage),
                NativeCreated = (_, _) => created++,
                ResourceDiagnosticsObserved = _ => diagnosticsObserved = true,
            };
            using var bitmap = Render([], camera, viewport);
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = prior;
        }

        Assert.Equal(["Empty"], stages);
        Assert.Equal(0, created);
        Assert.False(diagnosticsObserved);
    }

    [Fact]
    public void P9_6b_A8_ResourceScopeHasNoStaticNativeStateOrPublicSurface()
    {
        foreach (var type in new[] { typeof(SkiaOverlayRenderer), typeof(SkiaOverlayDrawResourceScope) })
        {
            foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                Assert.False(ContainsNativeType(field.FieldType), $"Static native field: {type}.{field.Name}");
                Assert.False(typeof(SkiaOverlayDrawResourceScope).IsAssignableFrom(field.FieldType),
                    $"Static resource scope field: {type}.{field.Name}");
            }
        }

        Assert.NotNull(typeof(SkiaOverlayDrawResourceScope).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(SkiaOverlayRendererTestHooks)], null));
        Assert.Empty(typeof(SkiaOverlayDrawResourceScope).GetFields(BindingFlags.Instance | BindingFlags.Public));
    }

    [Fact]
    public void P9_6a_A1_DiagnosticsNullAndEnabledPreservePlanPixelOrderAndHit()
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var overlays = new MapOverlay[]
        {
            new MapPolygon("polygon", Ring(50, 10, 70, 30, camera, viewport), [],
                new MapOverlayColor(0, 180, 0, 255), zIndex: -1),
            new MapPolyline("line", [AtScreen(10, 40, camera, viewport), AtScreen(70, 40, camera, viewport)],
                new MapOverlayColor(0, 0, 255, 255), 4, zIndex: 0),
            new MapMarker("marker", AtScreen(25, 25, camera, viewport),
                new MapOverlayColor(255, 0, 0, 255), 12, zIndex: 1),
        };

        var without = RunObservedPlan(overlays, camera, viewport, diagnosticsEnabled: false);
        var with = RunObservedPlan(overlays, camera, viewport, diagnosticsEnabled: true);

        Assert.Equal(without.PlanOrder, with.PlanOrder);
        Assert.Equal(without.DrawOrder, with.DrawOrder);
        Assert.Equal(without.Pixels, with.Pixels);
        Assert.Equal(without.HitId, with.HitId);
        Assert.Equal(0, without.TerminalDiagnostics);
        Assert.Equal(1, with.TerminalDiagnostics);
        Assert.NotNull(with.Diagnostic);
        Assert.Equal(3, with.Diagnostic!.Value.ProjectedItemCount);
    }

    [Fact]
    public void A6_MarkerAnchorFillAndStrokeProduceDistinctPixels()
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var marker = new MapMarker("marker", AtScreen(30, 20, camera, viewport),
            new MapOverlayColor(255, 0, 0, 255), diameter: 12, anchor: MapMarkerAnchor.Top,
            strokeColor: new MapOverlayColor(0, 0, 255, 255), strokeWidth: 2);

        using var bitmap = Render([marker], camera, viewport);

        Assert.Equal(new SKColor(255, 0, 0, 255), bitmap.GetPixel(30, 27));
        Assert.Equal(new SKColor(0, 0, 255, 255), bitmap.GetPixel(30, 21));
        Assert.Equal(0, bitmap.GetPixel(30, 19).Alpha);
    }

    [Theory]
    [InlineData(MapOverlayLineCap.Butt, SKStrokeCap.Butt)]
    [InlineData(MapOverlayLineCap.Round, SKStrokeCap.Round)]
    [InlineData(MapOverlayLineCap.Square, SKStrokeCap.Square)]
    public void A6_PolylinePreservesPointOrderWidthCapJoinAndMultipliedAlpha(
        MapOverlayLineCap cap, SKStrokeCap expectedCap)
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        SKPath? observedPath = null;
        (float Width, SKStrokeCap Cap, SKStrokeJoin Join, SKPaintStyle Style)? observedPaint = null;
        SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
        {
            BeforeDraw = (stage, path, paint) =>
            {
                if (stage != "PolylineStroke") return;
                observedPath = new SKPath(path);
                observedPaint = (paint.StrokeWidth, paint.StrokeCap, paint.StrokeJoin, paint.Style);
            },
        };
        try
        {
            using var bitmap = Render([
                new MapPolyline("line",
                    [AtScreen(10, 15, camera, viewport), AtScreen(40, 15, camera, viewport), AtScreen(40, 45, camera, viewport)],
                    new MapOverlayColor(10, 20, 30, 200), 6, .5,
                    MapOverlayLineJoin.Bevel, cap),
            ], camera, viewport);
            using var pixels = bitmap.PeekPixels();
            Assert.Equal(SKColorType.Rgba8888, bitmap.ColorType);
            Assert.Equal(SKAlphaType.Premul, bitmap.AlphaType);
            var pixel = pixels.GetPixelSpan().Slice(15 * pixels.RowBytes + 25 * 4, 4);
            Assert.Equal(100, pixel[3]);
            Assert.InRange(pixel[0], (byte)3, (byte)4);
            Assert.InRange(pixel[1], (byte)7, (byte)8);
            Assert.InRange(pixel[2], (byte)11, (byte)12);
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = null;
        }

        using (observedPath)
        {
            Assert.NotNull(observedPath);
            Assert.NotNull(observedPaint);
            Assert.Equal(6, observedPaint.Value.Width);
            Assert.Equal(expectedCap, observedPaint.Value.Cap);
            Assert.Equal(SKStrokeJoin.Bevel, observedPaint.Value.Join);
            Assert.Equal(SKPaintStyle.Stroke, observedPaint.Value.Style);
            Assert.Equal(3, observedPath.PointCount);
            Assert.Equal(new SKPoint(10, 15), observedPath.GetPoint(0));
            Assert.Equal(new SKPoint(40, 15), observedPath.GetPoint(1));
            Assert.Equal(new SKPoint(40, 45), observedPath.GetPoint(2));
        }
    }

    [Fact]
    public void A6_PolygonUsesOneEvenOddPathWithAllHolesAndFillThenOutline()
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var stages = new List<string>();
        var pathInstances = new List<SKPath>();
        SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
        {
            BeforeDraw = (stage, path, _) =>
            {
                stages.Add(stage);
                pathInstances.Add(path);
                Assert.Equal(SKPathFillType.EvenOdd, path.FillType);
            },
        };
        try
        {
            using var bitmap = Render([
                new MapPolygon("polygon",
                    Ring(10, 10, 60, 60, camera, viewport),
                    [Ring(25, 25, 45, 45, camera, viewport)],
                    new MapOverlayColor(0, 200, 0, 255), .5,
                    new MapOverlayColor(255, 255, 0, 255), 4, 1, MapOverlayLineJoin.Round),
            ], camera, viewport);

            Assert.Equal(new[] { "PolygonFill", "PolygonOutline" }, stages);
            Assert.Same(pathInstances[0], pathInstances[1]);
            var fillPixel = bitmap.GetPixel(18, 18);
            Assert.Equal(128, fillPixel.Alpha);
            Assert.InRange(fillPixel.Green, (byte)199, (byte)200);
            Assert.Equal(0, bitmap.GetPixel(35, 35).Alpha);
            Assert.Equal(new SKColor(255, 255, 0, 255), bitmap.GetPixel(10, 30));
            Assert.Equal(new SKColor(255, 255, 0, 255), bitmap.GetPixel(25, 35));
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = null;
        }
    }

    [Fact]
    public void A6_ZOrderAndLaterEqualZItemDetermineOpaqueOverlap()
    {
        var viewport = new MapViewport(60, 60, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var center = AtScreen(30, 30, camera, viewport);
        using var bitmap = Render([
            new MapMarker("high", center, new MapOverlayColor(255, 0, 0, 255), 20, zIndex: 5),
            new MapMarker("low", center, new MapOverlayColor(0, 255, 0, 255), 24, zIndex: -1),
            new MapMarker("later", center, new MapOverlayColor(0, 0, 255, 255), 12, zIndex: 5),
        ], camera, viewport);

        Assert.Equal(new SKColor(0, 0, 255, 255), bitmap.GetPixel(30, 30));
        Assert.Equal(new SKColor(255, 0, 0, 255), bitmap.GetPixel(38, 30));
        Assert.Equal(new SKColor(0, 255, 0, 255), bitmap.GetPixel(41, 30));
    }

    [Theory]
    [InlineData(1.0, 40, 40, 10)]
    [InlineData(2.0, 80, 80, 20)]
    public void A6_DeviceScaleConvertsLogicalGeometryExactlyOnce(
        double scale, int expectedWidth, int expectedHeight, int expectedPhysicalDiameter)
    {
        var viewport = new MapViewport(40, 40, scale);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        using var bitmap = Render([
            new MapMarker("marker", AtScreen(20, 20, camera, viewport),
                new MapOverlayColor(255, 0, 0, 255), 10),
        ], camera, viewport);

        Assert.Equal(expectedWidth, bitmap.Width);
        Assert.Equal(expectedHeight, bitmap.Height);
        var center = 20 * (int)scale;
        var colored = Enumerable.Range(0, bitmap.Width)
            .Count(x => bitmap.GetPixel(x, center).Alpha != 0);
        Assert.Equal(expectedPhysicalDiameter, colored);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public void A6_ExtremeOverlayIsOmittedWithoutSuppressingFollowingNormalOverlay(double zoom)
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), zoom);
        var normal = new MapMarker("normal", AtScreen(40, 40, camera, viewport),
            new MapOverlayColor(255, 0, 0, 255), 10, zIndex: 1);
        var extreme = new MapPolyline("extreme",
            [new LngLat(1e200, 0), new LngLat(1e200 + 1e184, 0)],
            new MapOverlayColor(0, 255, 0, 255), 4, zIndex: 0);

        using var bitmap = Render([extreme, normal], camera, viewport);

        Assert.Equal(new SKColor(255, 0, 0, 255), bitmap.GetPixel(40, 40));
    }

    [Theory]
    [InlineData("MarkerFill")]
    [InlineData("MarkerStroke")]
    [InlineData("PolylineStroke")]
    [InlineData("PolygonFill")]
    [InlineData("PolygonOutline")]
    public void A6_NativePathsAndPaintsAreDisposedOnceWhenEachDrawStageFaults(string faultStage)
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var created = new List<(string Stage, SKObject Object)>();
        var disposed = new List<(string Stage, SKObject Object)>();
        SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
        {
            NativeCreated = (stage, value) => created.Add((stage, value)),
            NativeDisposed = (stage, value) => disposed.Add((stage, value)),
            BeforeDraw = (stage, _, _) =>
            {
                if (stage == faultStage) throw new InjectedOverlayDrawException(stage);
            },
        };
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(80, 80), 1);
        var snapshot = Snapshot([
            new MapMarker("marker", AtScreen(15, 15, camera, viewport), new MapOverlayColor(1, 2, 3, 255), 8,
                strokeColor: new MapOverlayColor(4, 5, 6, 255), strokeWidth: 2),
            new MapPolyline("line", [AtScreen(10, 30, camera, viewport), AtScreen(30, 30, camera, viewport)],
                new MapOverlayColor(7, 8, 9, 255), 2),
            new MapPolygon("polygon", Ring(40, 40, 60, 60, camera, viewport), [],
                new MapOverlayColor(10, 11, 12, 255), outlineColor: new MapOverlayColor(13, 14, 15, 255), outlineWidth: 2),
        ], camera, viewport);

        try
        {
            Assert.Throws<InjectedOverlayDrawException>(() =>
                SkiaOverlayRenderer.Render(surface, Viewport(camera, viewport), snapshot));
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = null;
        }

        Assert.NotEmpty(created);
        Assert.Equal(created.Count, disposed.Count);
        Assert.All(created, item =>
            Assert.Single(disposed, candidate =>
                candidate.Stage == item.Stage && ReferenceEquals(candidate.Object, item.Object)));
        Assert.False(surface.IsFaulted);
    }

    [Fact]
    public void A6_EmptyOverlayPlanDoesNotClaimOrDrawSurface()
    {
        var viewport = new MapViewport(20, 20, 1);
        var camera = new MapCamera(new LngLat(0, 0), 0);
        var stages = new List<string>();
        SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks { StageObserved = stages.Add };
        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(20, 20), 1);
        try
        {
            SkiaOverlayRenderer.Render(surface, Viewport(camera, viewport), Snapshot([], camera, viewport));
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = null;
        }

        Assert.Equal(["Empty"], stages);
        Assert.False(surface.IsFaulted);
        surface.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_HeadlessPngContainsAllThreeKindsInProjectedOrder()
    {
        var viewport = new MapViewport(100, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var overlays = new MapOverlay[]
        {
            new MapPolygon("polygon", Ring(55, 10, 90, 45, camera, viewport), [],
                new MapOverlayColor(0, 200, 0, 255), zIndex: -1),
            new MapPolyline("line", [AtScreen(10, 60, camera, viewport), AtScreen(90, 60, camera, viewport)],
                new MapOverlayColor(0, 0, 255, 255), 6, zIndex: 0),
            new MapMarker("marker", AtScreen(25, 25, camera, viewport),
                new MapOverlayColor(255, 0, 0, 255), 14, zIndex: 1),
        };
        await using var model = await RunningModelAsync(camera, viewport, overlays);
        await using var renderer = new HeadlessMapRendererCore();

        var result = await renderer.RenderAsync(model.Snapshot, Options());
        using var bitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(result.ImageBytes.ToArray()));

        Assert.Equal(new SKColor(255, 0, 0, 255), bitmap.GetPixel(25, 25));
        Assert.Equal(new SKColor(0, 0, 255, 255), bitmap.GetPixel(25, 60));
        Assert.Equal(new SKColor(0, 200, 0, 255), bitmap.GetPixel(70, 25));
        Assert.Equal(model.Snapshot.Revision, result.Revision);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task A7_HeadlessOmitsExtremeOverlayAndRendersFollowingNormal(double zoom)
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), zoom);
        var overlays = new MapOverlay[]
        {
            new MapPolyline("extreme", [new LngLat(1e200, 0), new LngLat(1e200 + 1e184, 0)],
                new MapOverlayColor(0, 255, 0, 255), 8),
            new MapMarker("normal", AtScreen(40, 40, camera, viewport),
                new MapOverlayColor(255, 0, 0, 255), 12),
        };
        await using var model = await RunningModelAsync(camera, viewport, overlays);
        await using var renderer = new HeadlessMapRendererCore();

        var result = await renderer.RenderAsync(model.Snapshot, Options());
        using var bitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(result.ImageBytes.ToArray()));

        Assert.Equal(new SKColor(255, 0, 0, 255), bitmap.GetPixel(40, 40));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_AdmittedRequestKeepsExactOverlaySnapshotWhileLaterRequestUsesReplacement()
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        var center = AtScreen(40, 40, camera, viewport);
        var oldMarker = new MapMarker("marker", center, new MapOverlayColor(255, 0, 0, 255), 14);
        var newMarker = new MapMarker("marker", center, new MapOverlayColor(0, 0, 255, 255), 14);
        await using var model = await RunningModelAsync(camera, viewport, [oldMarker]);
        var oldSnapshot = model.Snapshot;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IReadOnlyList<MapOverlay>? captured = null;
        SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
        {
            CapturedOverlaysObserved = overlays =>
            {
                if (captured is not null) return;
                captured = overlays;
            },
            StageObserved = stage =>
            {
                if (stage != "Overlay" || !entered.TrySetResult()) return;
                release.Task.GetAwaiter().GetResult();
            },
        };
        await using var renderer = new HeadlessMapRendererCore();

        try
        {
            var first = renderer.RenderAsync(oldSnapshot, Options()).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            MapSnapshot? newSnapshot = null;
            try
            {
                Assert.Same(oldSnapshot.Overlays, captured);
                model.UpdateOverlay(newMarker);
                newSnapshot = model.Snapshot;
            }
            finally
            {
                release.TrySetResult();
            }

            var firstResult = await first.WaitAsync(TimeSpan.FromSeconds(5));
            using var firstBitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(firstResult.ImageBytes.ToArray()));
            Assert.Equal(new SKColor(255, 0, 0, 255), firstBitmap.GetPixel(40, 40));
            Assert.Equal(oldSnapshot.Revision, firstResult.Revision);

            Assert.NotNull(newSnapshot);
            var secondResult = await renderer.RenderAsync(newSnapshot, Options());
            using var secondBitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(secondResult.ImageBytes.ToArray()));
            Assert.Equal(new SKColor(0, 0, 255, 255), secondBitmap.GetPixel(40, 40));
            Assert.Equal(newSnapshot.Revision, secondResult.Revision);
        }
        finally
        {
            release.TrySetResult();
            SkiaOverlayRenderer.HooksForTesting = null;
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_AttributionBurnRunsAfterOverlayAndCoversItsPixels()
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        await using var model = await RunningModelAsync(camera, viewport,
            [new MapMarker("marker", AtScreen(40, 40, camera, viewport),
                new MapOverlayColor(255, 0, 0, 255), 20)], declaredAttribution: true);
        var stages = new List<string>();
        SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
        {
            StageObserved = stages.Add,
        };
        var attributionPlan = HeadlessAttributionRenderer.Prepare(
            model.Snapshot.Attribution, 80, 80, HeadlessAttributionOutput.BurnIntoImage,
            new HeadlessAttributionTextOptions(new byte[] { 1 }, 12),
            new HeadlessAttributionTestHooks
            {
                ValidateFont = static _ => true,
                HasGlyph = static _ => true,
                Metrics = new HeadlessFontMetrics(-10, 3, 14),
                Measure = static text => new HeadlessTextMeasurement(text.Length * 5, new SKRect(0, -10, text.Length * 5, 3)),
                DrawOverride = static (canvas, _) =>
                {
                    using var paint = new SKPaint { Color = SKColors.Yellow, Style = SKPaintStyle.Fill };
                    canvas.DrawRect(35, 35, 10, 10, paint);
                },
            });
        await using var renderer = new HeadlessMapRendererCore();
        try
        {
            var result = await renderer.RenderAsync(model.Snapshot, Options(attributionPlan));
            using var bitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(result.ImageBytes.ToArray()));
            Assert.Equal(["Overlay"], stages);
            Assert.Equal(SKColors.Yellow, bitmap.GetPixel(40, 40));
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = null;
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A7_HeadlessStageOrderIsLabelsThenOverlayThenAttribution()
    {
        var viewport = new MapViewport(80, 80, 1);
        var camera = new MapCamera(new LngLat(0, 0), 8);
        await using var model = await RunningModelAsync(camera, viewport,
            [new MapMarker("marker", AtScreen(40, 40, camera, viewport),
                new MapOverlayColor(255, 0, 0, 255), 12)]);
        var stages = new List<string>();
        SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
        {
            StageObserved = stages.Add,
        };
        var prior = MultiSourceMapFrame.RenderStageObserverForTesting;
        MultiSourceMapFrame.RenderStageObserverForTesting = stage =>
        {
            if (stage == "DrawLabels") stages.Add("Labels");
        };
        await using var renderer = new HeadlessMapRendererCore();
        try
        {
            _ = await renderer.RenderAsync(model.Snapshot, Options());
        }
        finally
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = prior;
            SkiaOverlayRenderer.HooksForTesting = null;
        }

        Assert.Equal(new[] { "Labels", "Overlay" }, stages);
    }

    private static SKBitmap Render(IReadOnlyList<MapOverlay> overlays, MapCamera camera, MapViewport viewport)
    {
        using var surface = SkiaRenderSurface.CreateOwned(
            new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale);
        surface.Canvas.Clear(SKColors.Transparent);
        SkiaOverlayRenderer.Render(surface, Viewport(camera, viewport), Snapshot(overlays, camera, viewport));
        using var image = surface.OwnedSurface!.Snapshot();
        var bitmap = new SKBitmap(image.Info);
        Assert.True(image.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0));
        return bitmap;
    }

    private static PixelDigest Digest(SKBitmap bitmap)
    {
        using var pixels = bitmap.PeekPixels();
        Assert.NotNull(pixels);
        var digest = 14_695_981_039_346_656_037UL;
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                digest ^= unchecked((uint)pixels!.GetPixelColor(x, y));
                digest *= 1_099_511_628_211UL;
            }
        }

        return new PixelDigest(digest);
    }

    private static bool ContainsNativeType(Type type)
    {
        if (typeof(SKObject).IsAssignableFrom(type)) return true;
        return type.IsGenericType && type.GetGenericArguments().Any(ContainsNativeType);
    }

    private static ObservedPlanResult RunObservedPlan(
        IReadOnlyList<MapOverlay> overlays,
        MapCamera camera,
        MapViewport viewport,
        bool diagnosticsEnabled)
    {
        var snapshot = Snapshot(overlays, camera, viewport);
        var planOrder = new List<string>();
        var drawOrder = new List<string>();
        var terminal = new List<SkiaOverlayProjectionDiagnosticsSnapshot>();
        var previousDiagnostics = SkiaOverlayRenderer.ProjectionDiagnosticsForTesting;
        var previousHooks = SkiaOverlayRenderer.HooksForTesting;
        SkiaOverlayRenderer.ProjectionDiagnosticsForTesting = diagnosticsEnabled ? terminal.Add : null;
        SkiaOverlayRenderer.HooksForTesting = new SkiaOverlayRendererTestHooks
        {
            StageObserved = stage => drawOrder.Add(stage),
            BeforeDraw = (stage, _, _) => drawOrder.Add(stage),
        };
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(
                new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale);
            surface.Canvas.Clear(SKColors.Transparent);
            SkiaOverlayRenderer.Render(surface, Viewport(camera, viewport), snapshot);
            planOrder.AddRange(drawOrder.Where(stage => stage != "Overlay"));
            using var image = surface.OwnedSurface!.Snapshot();
            using var pixels = image.PeekPixels();
            Assert.NotNull(pixels);
            var digest = 14_695_981_039_346_656_037UL;
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < image.Width; x++)
                {
                    digest ^= unchecked((uint)pixels!.GetPixelColor(x, y));
                    digest *= 1_099_511_628_211UL;
                }
            }

            return new ObservedPlanResult(
                planOrder.ToArray(),
                drawOrder.ToArray(),
                new PixelDigest(digest),
                snapshot.HitTest(new ScreenPoint(25, 25))?.Id,
                terminal.Count,
                terminal.Count == 1 ? terminal[0] : null);
        }
        finally
        {
            SkiaOverlayRenderer.HooksForTesting = previousHooks;
            SkiaOverlayRenderer.ProjectionDiagnosticsForTesting = previousDiagnostics;
        }
    }

    private static HeadlessCoreRenderOptions Options(HeadlessAttributionRenderPlan? attribution = null) =>
        new(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(15), attribution);

    private static async Task<MapModel> RunningModelAsync(
        MapCamera camera,
        MapViewport viewport,
        IReadOnlyList<MapOverlay> overlays,
        bool declaredAttribution = false)
    {
        var model = new MapModel(new SnapshotAdapter(), camera, viewport);
        model.SetContent(Content(declaredAttribution));
        model.ReplaceOverlays(overlays);
        await model.StartAsync();
        return model;
    }

    private static MapContent Content(bool declaredAttribution)
    {
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(
            "{\"version\":8,\"sources\":{\"a\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"l\",\"type\":\"line\",\"source\":\"a\",\"source-layer\":\"r\"}]}"),
            new StyleBaseLocation("base"));
        var declaration = declaredAttribution
            ? AttributionDeclaration.Declared([
                new AttributionEntry("provider", "Credit", Array.Empty<AttributionLink>()),
            ])
            : AttributionDeclaration.NotRequired("test");
        var inputs = new[] { new AttributionDeclarationInput(AttributionInputKind.Caller, 0, declaration) };
        var source = new NoDataSource();
        var binding = MapSourceBinding.CreateCaller(source, context.Style, "a", "content-a",
            AttributionResourceOriginKind.Caller, inputs);
        return new MapContent([binding], MapStyleBinding.Create(context.Style,
                declaredAttribution
                    ? [new AttributionDeclarationInput(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("style"))]
                    : inputs),
            new StyleRuntimeBinding(context, new Resolver()), Array.Empty<MapAssetBinding>(),
            AttributionPolicy.RequireResolved);
    }

    private static MapSnapshot Snapshot(
        IReadOnlyList<MapOverlay> overlays, MapCamera camera, MapViewport viewport)
    {
        var adapter = new SnapshotAdapter();
        var model = new MapModel(adapter, camera, viewport);
        model.ReplaceOverlays(overlays);
        return model.Snapshot;
    }

    private static ViewportSnapshot Viewport(MapCamera camera, MapViewport viewport) =>
        new(new CameraState(WebMercator.Project(camera.Center), camera.Zoom, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(viewport.Width, viewport.Height), viewport.DeviceScale));

    private static LngLat AtScreen(double x, double y, MapCamera camera, MapViewport viewport)
    {
        var projector = new ScreenProjector(Viewport(camera, viewport));
        return WebMercator.Unproject(projector.Unproject(new ScreenPoint(x, y)));
    }

    private static IReadOnlyList<LngLat> Ring(
        double left, double top, double right, double bottom, MapCamera camera, MapViewport viewport) =>
        [AtScreen(left, top, camera, viewport), AtScreen(right, top, camera, viewport),
            AtScreen(right, bottom, camera, viewport), AtScreen(left, bottom, camera, viewport)];

    private sealed record ObservedPlanResult(
        string[] PlanOrder,
        string[] DrawOrder,
        PixelDigest Pixels,
        string? HitId,
        int TerminalDiagnostics,
        SkiaOverlayProjectionDiagnosticsSnapshot? Diagnostic);

    private readonly record struct PixelDigest(ulong Value);

    private sealed record ParallelOverlayResult(
        List<SKObject> Created,
        List<SKObject> Disposed,
        List<string> DrawOrder,
        PixelDigest Pixels);

    private sealed class SnapshotAdapter : IMapPresentationAdapter
    {
        public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoDataSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new("a", new TilePyramidSpec(0, 30, true));

        public ValueTask<MvtFetchResult> FetchAsync(
            TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromNoData(tile, NoDataReason.NotFound));
    }

    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class InjectedOverlayDrawException(string stage) : Exception(stage);
}
