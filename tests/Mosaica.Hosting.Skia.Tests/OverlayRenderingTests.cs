using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;
using System.Text;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class OverlayRenderingTests
{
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
            var pixel = bitmap.GetPixel(25, 15);
            Assert.Equal(100, pixel.Alpha);
            Assert.InRange(pixel.Red, (byte)9, (byte)11);
            Assert.InRange(pixel.Green, (byte)19, (byte)21);
            Assert.InRange(pixel.Blue, (byte)29, (byte)31);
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
