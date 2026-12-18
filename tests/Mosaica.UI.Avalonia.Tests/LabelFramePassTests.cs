using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using System.Reflection;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class LabelFramePassTests
{
    [Fact]
    public void A12_LabelPassPendingThenInvalidateBuildsIconPlanAndSkiaPixel()
    {
        var ready = false;
        var pass = new AvaloniaLabelFramePass(
            new SequencedPlanner(() => ready ? IconPlan() : EmptyPlan()),
            new SkiaTileRenderer());
        var viewport = new ViewportSnapshot(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(32, 32), 1));
        using (var pending = pass.Planner.PrepareFrame(Array.Empty<LabelFrameItem<SkiaPreparedTile>>(), viewport, CancellationToken.None))
        {
            Assert.Empty(pending.Placements);
        }

        ready = true;
        using var plan = pass.Planner.PrepareFrame(Array.Empty<LabelFrameItem<SkiaPreparedTile>>(), viewport, CancellationToken.None);
        Assert.Single(plan.Placements);
        Assert.NotNull(plan.Placements[0].Icon);

        using var surface = SkiaRenderSurface.CreateOwned(new SizeD(32, 32), 1);
        surface.Canvas.Clear(SkiaSharp.SKColors.Transparent);
        using var frame = new SkiaTileRenderer().BeginFrame(surface, viewport);
        pass.Renderer.DrawLabels(frame, plan);
        using var image = surface.OwnedSurface!.Snapshot();
        Assert.True(image.Width > 0 && image.Height > 0);
        using var pixels = image.PeekPixels();
        Assert.NotNull(pixels);
        var nonBackground = 0;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                if (pixels!.GetPixelAlpha(x, y) != 0)
                {
                    nonBackground++;
                }
            }
        }

        Assert.True(nonBackground > 0);
    }

    [Fact]
    public async Task DefaultOwnerWiresExactProductionPlannerAndExactSkiaRenderer()
    {
        var controller = new MapController(TestViewport());
        try
        {
            controller.SetStyleRuntimeBinding(new StyleRuntimeBinding(Context(), new NoopResolver()));
            var pass = controller.LabelPassForTesting;
            Assert.NotNull(pass);
            var planner = Assert.IsType<PointTextLabelFramePlanner<SkiaPreparedTile>>(pass!.Planner);
            Assert.Same(controller.RendererForTesting, pass.Renderer);
            Assert.IsType<SkiaTileRenderer>(pass.Renderer);

            var candidateField = typeof(PointTextLabelFramePlanner<SkiaPreparedTile>)
                .GetField("_candidatePlanner", BindingFlags.Instance | BindingFlags.NonPublic);
            var candidate = Assert.IsType<PointLabelCandidatePlanner>(candidateField!.GetValue(planner));
            var runtimeField = typeof(PointLabelCandidatePlanner)
                .GetField("_runtime", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.Same(controller.SymbolRuntime, runtimeField!.GetValue(candidate));

            var extractorField = typeof(PointTextLabelFramePlanner<SkiaPreparedTile>)
                .GetField("_preparedSymbols", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(extractorField);
            Assert.Equal(
                typeof(Func<SkiaPreparedTile, PreparedSymbolTileData?>),
                extractorField!.FieldType);
        }
        finally
        {
            await controller.DisposeAsync();
        }
    }

    [Fact]
    public void PassRequiresBothPlannerAndRendererAndExactConsumerRetainsNothing()
    {
        var planner = new RecordingPlanner(acquirePins: false);
        var renderer = new RecordingRenderer();
        Assert.Throws<ArgumentNullException>(() => new AvaloniaLabelFramePass(null!, renderer));
        Assert.Throws<ArgumentNullException>(() => new AvaloniaLabelFramePass(planner, null!));

        var exactRenderer = new SkiaTileRenderer();
        var pass = new AvaloniaLabelFramePass(planner, exactRenderer);
        Assert.Same(planner, pass.Planner);
        Assert.Same(exactRenderer, pass.Renderer);
        Assert.False(typeof(AvaloniaLabelFramePass).IsPublic);
        Assert.Contains(
            typeof(SkiaTileRenderer).GetInterfaces(),
            static type => type.IsGenericType
                && type.GetGenericTypeDefinition() == typeof(ILabelRenderer<,>));
        Assert.DoesNotContain(
            typeof(FrameDrawOperation).GetFields(
                System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Public),
            static field => field.FieldType.IsGenericType
                && field.FieldType.GetGenericTypeDefinition() == typeof(ResolvedLabelFramePlan<>));
    }

    [Fact]
    public void OperationSnapshotsOrderedWrapItemsAndExactLeaseInstances()
    {
        var viewport = TestViewport();
        var key = PreparedKey(new TileId(2, 3, 2));
        var first = CreateLease(key);
        var second = CreateLease(key);
        var items = new[]
        {
            new FrameDrawItem(new TilePlacement(key.Tile, -1), first),
            new FrameDrawItem(new TilePlacement(key.Tile, 1), second),
        };
        var pass = new AvaloniaLabelFramePass(
            new RecordingPlanner(acquirePins: false),
            new RecordingRenderer());
        var operation = new FrameDrawOperation(
            viewport,
            items,
            new[] { first, second },
            new SkiaTileRenderer(),
            new SizeD(100, 100),
            new PhysicalPoint(0, 0),
            pass);

        var labelItems = Assert.IsAssignableFrom<IReadOnlyList<LabelFrameItem<SkiaPreparedTile>>>(
            operation.LabelItemsForTesting);
        Assert.Equal(2, labelItems.Count);
        Assert.Equal(-1, labelItems[0].Placement.Wrap);
        Assert.Equal(1, labelItems[1].Placement.Wrap);
        Assert.Same(first, labelItems[0].Lease);
        Assert.Same(second, labelItems[1].Lease);
        Assert.Same(pass, operation.LabelPassForTesting);

        operation.Dispose();
    }

    [Fact]
    public async Task BoundOwnerKeepsPassAcrossSourceSwapAndReplacesItWithBinding()
    {
        var controller = new MapController(TestViewport());
        var firstBinding = new StyleRuntimeBinding(Context(), new NoopResolver());
        var previousFactory = MapController.LabelPassFactoryForTesting;
        try
        {
            MapController.LabelPassFactoryForTesting = _ => new AvaloniaLabelFramePass(
                new RecordingPlanner(acquirePins: false),
                new RecordingRenderer());
            controller.SetStyleRuntimeBinding(firstBinding);
            Assert.NotNull(controller.LabelPassForTesting);
            var firstPass = controller.LabelPassForTesting!;

            controller.SetSource(new Source());
            Assert.Null(controller.LabelPassForTesting);
            controller.SetCamera(new CameraState(
                controller.Viewport.Camera.CenterWorld,
                1,
                controller.Viewport.Camera.BearingDegrees,
                controller.Viewport.Camera.PaddingLogical));
            Assert.Null(controller.LabelPassForTesting);

            var secondBinding = new StyleRuntimeBinding(Context(), new NoopResolver());
            controller.SetStyleRuntimeBinding(secondBinding);
            Assert.NotNull(controller.LabelPassForTesting);
            var secondPass = controller.LabelPassForTesting!;
            Assert.NotSame(firstPass, secondPass);

            controller.SetStyle(StyleCompiler.Compile(
                "{\"version\":8,\"sources\":{},\"layers\":[]}"u8));
            Assert.Null(controller.LabelPassForTesting);
        }
        finally
        {
            MapController.LabelPassFactoryForTesting = previousFactory;
            await controller.DisposeAsync();
        }
    }

    [Fact]
    public void SkiaRendererRejectsMissingFrameWithoutRetainingPlan()
    {
        var renderer = new SkiaTileRenderer();
        var plan = new ResolvedLabelFramePlan<SkiaPreparedTile>(
            Array.Empty<LabelPlacementResult>(),
            Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
        Assert.Throws<ArgumentNullException>(() => renderer.DrawLabels(null!, plan));
        Assert.False(plan.IsDisposed);
        plan.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task BoundRenderUsesOnePlanInCanonicalOrderAndDisposesIt()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var planner = new RecordingPlanner(acquirePins: true);
            var renderer = new RecordingRenderer();
            var pass = new AvaloniaLabelFramePass(planner, renderer);
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            var previousStages = FrameDrawOperation.RenderStageObserverForTesting;
            var stages = new List<string>();
            MapController.LabelPassFactoryForTesting = _ => pass;
            FrameDrawOperation.RenderStageObserverForTesting = stages.Add;
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                Source = new Source(),
            };
            var window = new Window { Width = 64, Height = 64, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(64, 64));
                window.Arrange(new Rect(0, 0, 64, 64));
                await WaitForReadyAsync(control);
                stages.Clear();
                control.InvalidateVisual();
                using (var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window))
                {
                    Assert.NotNull(frame);
                }
                control.InvalidateVisual();
                using (var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window))
                {
                    Assert.NotNull(frame);
                }

                var expected = new[]
                {
                    "PrepareFrame",
                    "FeatureLease",
                    "SurfaceBorrow",
                    "BeginFrame",
                    "DrawTile",
                    "DrawLabels",
                    "PlanDispose",
                };
                Assert.Contains(
                    stages,
                    static stage => stage == "PrepareFrame");
                Assert.True(
                    ContainsSubsequence(stages, expected),
                    $"stages: {string.Join(",", stages)}");
                Assert.NotNull(planner.Items);
                Assert.Equal(CancellationToken.None, planner.CancellationToken);
                Assert.NotNull(renderer.Frame);
                Assert.Same(planner.LastPlan, renderer.Plan);
                Assert.True(renderer.Plan!.IsDisposed);
                Assert.True(planner.Plans.Count >= 2);
                Assert.True(planner.Plans.Select(static plan => plan)
                    .Distinct(ReferenceEqualityComparer.Instance)
                    .Count() >= 2);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
                FrameDrawOperation.RenderStageObserverForTesting = previousStages;
                MapController.LabelPassFactoryForTesting = previousPassFactory;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task BoundRenderRunsAllTilesBeforeOneConsumerAndPlanDispose()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var planner = new RecordingPlanner(acquirePins: true);
            var renderer = new RecordingRenderer();
            var pass = new AvaloniaLabelFramePass(planner, renderer);
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            var previousStages = FrameDrawOperation.RenderStageObserverForTesting;
            var stages = new List<string>();
            MapController.LabelPassFactoryForTesting = _ => pass;
            FrameDrawOperation.RenderStageObserverForTesting = stages.Add;
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                Source = new Source(maxZoom: 2),
            };
            var window = new Window { Width = 512, Height = 512, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(512, 512));
                window.Arrange(new Rect(0, 0, 512, 512));
                control.Controller.SetCamera(new CameraState(
                    control.Controller.Viewport.Camera.CenterWorld,
                    2,
                    control.Controller.Viewport.Camera.BearingDegrees,
                    control.Controller.Viewport.Camera.PaddingLogical));
                await WaitForReadyAsync(control);
                stages.Clear();
                planner.Reset();
                renderer.Reset();
                control.InvalidateVisual();
                using (var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window))
                {
                    Assert.NotNull(frame);
                }

                var last = LastFrameStages(stages);
                Assert.Equal(1, last.Count(static stage => stage == "PrepareFrame"));
                Assert.Equal(1, last.Count(static stage => stage == "FeatureLease"));
                Assert.Equal(1, last.Count(static stage => stage == "SurfaceBorrow"));
                Assert.Equal(1, last.Count(static stage => stage == "BeginFrame"));
                Assert.Equal(1, last.Count(static stage => stage == "DrawLabels"));
                Assert.Equal(1, last.Count(static stage => stage == "PlanDispose"));
                var firstTile = IndexOfStage(last, "DrawTile");
                var labels = IndexOfStage(last, "DrawLabels");
                Assert.True(firstTile >= 0 && labels > firstTile, string.Join(",", last));
                Assert.True(
                    last.Take(labels).Count(static stage => stage == "DrawTile") >= 2,
                    $"expected at least two DrawTile stages: {string.Join(",", last)}");
                Assert.NotNull(planner.LastPlan);
                Assert.True(planner.LastPlan!.IsDisposed);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
                FrameDrawOperation.RenderStageObserverForTesting = previousStages;
                MapController.LabelPassFactoryForTesting = previousPassFactory;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("PrepareFrame")]
    [InlineData("FeatureLease")]
    [InlineData("SurfaceBorrow")]
    [InlineData("BeginFrame")]
    [InlineData("DrawTile")]
    public async Task EachRenderStageFailureCleansThePlanAndStopsLaterStages(string failingStage)
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var planner = new RecordingPlanner(acquirePins: true)
            {
                ThrowAfterPrepare = failingStage == "PrepareFrame"
                    ? new InvalidOperationException("prepare failure")
                    : null,
            };
            var renderer = new RecordingRenderer();
            var pass = new AvaloniaLabelFramePass(planner, renderer);
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            var previousStages = FrameDrawOperation.RenderStageObserverForTesting;
            var stages = new List<string>();
            MapController.LabelPassFactoryForTesting = _ => pass;
            FrameDrawOperation.RenderStageObserverForTesting = stage =>
            {
                stages.Add(stage);
                if (stage == failingStage && failingStage != "PrepareFrame")
                {
                    throw new InvalidOperationException($"{failingStage} failure");
                }
            };
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                Source = new Source(),
            };
            var window = new Window { Width = 32, Height = 32, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(32, 32));
                window.Arrange(new Rect(0, 0, 32, 32));
                await WaitForReadyAsync(control);
                planner.Reset();
                stages.Clear();
                try
                {
                    using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                }
                catch (Exception)
                {
                    // Custom-operation failures may be surfaced by capture or
                    // only through Avalonia's render scheduler.
                }

                Assert.NotNull(planner.LastPlan);
                Assert.True(planner.LastPlan!.IsDisposed);
                var failureIndex = stages.IndexOf(failingStage);
                Assert.True(failureIndex >= 0, $"missing {failingStage}: {string.Join(",", stages)}");
                var forbidden = failingStage switch
                {
                    "PrepareFrame" => new[] { "FeatureLease", "SurfaceBorrow", "BeginFrame", "DrawTile", "DrawLabels" },
                    "FeatureLease" => new[] { "SurfaceBorrow", "BeginFrame", "DrawTile", "DrawLabels" },
                    "SurfaceBorrow" => new[] { "BeginFrame", "DrawTile", "DrawLabels" },
                    "BeginFrame" => new[] { "DrawTile", "DrawLabels" },
                    _ => new[] { "DrawLabels" },
                };
                Assert.DoesNotContain(stages.Skip(failureIndex + 1), stage => forbidden.Contains(stage));
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
                FrameDrawOperation.RenderStageObserverForTesting = previousStages;
                MapController.LabelPassFactoryForTesting = previousPassFactory;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task BoundNoOpFramePreparesAndDisposesPlanWithoutTileOrConsumer()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var planner = new RecordingPlanner(acquirePins: true);
            var renderer = new RecordingRenderer();
            var pass = new AvaloniaLabelFramePass(planner, renderer);
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            var previousStages = FrameDrawOperation.RenderStageObserverForTesting;
            var stages = new List<string>();
            MapController.LabelPassFactoryForTesting = _ => pass;
            FrameDrawOperation.RenderStageObserverForTesting = stages.Add;
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                Source = new Source(),
            };
            var window = new Window { Width = 1, Height = 1, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(1, 1));
                window.Arrange(new Rect(0, 0, 1, 1));
                await WaitForReadyAsync(control);
                control.Controller.SetCamera(new CameraState(
                    control.Controller.Viewport.Camera.CenterWorld,
                    control.Controller.Viewport.Camera.Zoom,
                    control.Controller.Viewport.Camera.BearingDegrees,
                    new Insets(0.5, 0, 0.5, 0)));
                Assert.Equal(1, control.Controller.Viewport.Metrics.LogicalSize.Width);
                Assert.Equal(1, control.Controller.Viewport.Camera.PaddingLogical.Horizontal);
                await Task.Yield();
                planner.Reset();
                renderer.Reset();
                stages.Clear();
                control.InvalidateVisual();
                using (var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window))
                {
                    Assert.NotNull(frame);
                }

                Assert.Contains("PrepareFrame", stages);
                Assert.Contains("BeginFrame", stages);
                Assert.Contains("PlanDispose", stages);
                var lastFrameStages = LastFrameStages(stages);
                Assert.DoesNotContain("DrawTile", lastFrameStages);
                Assert.DoesNotContain("DrawLabels", lastFrameStages);
                Assert.NotNull(planner.LastPlan);
                Assert.True(planner.LastPlan!.IsDisposed);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
                FrameDrawOperation.RenderStageObserverForTesting = previousStages;
                MapController.LabelPassFactoryForTesting = previousPassFactory;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task NoOpPlanCleanupNonFatalExceptionReachesCommonCompletion()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var cleanupFailure = new InvalidOperationException("no-op cleanup failure");
            var planner = new RecordingPlanner(acquirePins: true)
            {
                PinDisposeException = cleanupFailure,
            };
            var renderer = new RecordingRenderer();
            var pass = new AvaloniaLabelFramePass(planner, renderer);
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            var previousFailureObserver = FrameDrawOperation.RenderFailureObserverForTesting;
            var previousStages = FrameDrawOperation.RenderStageObserverForTesting;
            Exception? observedFailure = null;
            var stages = new List<string>();
            MapController.LabelPassFactoryForTesting = _ => pass;
            FrameDrawOperation.RenderFailureObserverForTesting = exception =>
            {
                var lastFrameStages = LastFrameStages(stages);
                if (!lastFrameStages.Contains("DrawTile")
                    && !lastFrameStages.Contains("DrawLabels"))
                {
                    observedFailure = exception;
                }
            };
            FrameDrawOperation.RenderStageObserverForTesting = stages.Add;
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                Source = new Source(),
            };
            var window = new Window { Width = 1, Height = 1, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(1, 1));
                window.Arrange(new Rect(0, 0, 1, 1));
                await WaitForReadyAsync(control);
                control.Controller.SetCamera(new CameraState(
                    control.Controller.Viewport.Camera.CenterWorld,
                    control.Controller.Viewport.Camera.Zoom,
                    control.Controller.Viewport.Camera.BearingDegrees,
                    new Insets(0.5, 0, 0.5, 0)));
                await Task.Yield();
                stages.Clear();
                observedFailure = null;
                control.InvalidateVisual();
                Exception? thrown = null;
                try
                {
                    using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                }
                catch (Exception exception)
                {
                    thrown = exception;
                }

                Assert.NotNull(planner.LastPlan);
                Assert.True(planner.LastPlan!.IsDisposed);
                Assert.Same(cleanupFailure, observedFailure);
                if (thrown is not null)
                {
                    Assert.Same(cleanupFailure, thrown);
                }

                var lastFrameStages = LastFrameStages(stages);
                Assert.Contains("PlanDispose", lastFrameStages);
                Assert.DoesNotContain("DrawTile", lastFrameStages);
                Assert.DoesNotContain("DrawLabels", lastFrameStages);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
                FrameDrawOperation.RenderStageObserverForTesting = previousStages;
                FrameDrawOperation.RenderFailureObserverForTesting = previousFailureObserver;
                MapController.LabelPassFactoryForTesting = previousPassFactory;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task NoOpPlanCleanupFatalExceptionEscapesCommonCompletion()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var cleanupFailure = new BadImageFormatException("no-op fatal cleanup");
            var planner = new RecordingPlanner(acquirePins: true)
            {
                PinDisposeException = cleanupFailure,
            };
            var renderer = new RecordingRenderer();
            var pass = new AvaloniaLabelFramePass(planner, renderer);
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            var previousFailureObserver = FrameDrawOperation.RenderFailureObserverForTesting;
            var previousStages = FrameDrawOperation.RenderStageObserverForTesting;
            Exception? observedFailure = null;
            var stages = new List<string>();
            MapController.LabelPassFactoryForTesting = _ => pass;
            FrameDrawOperation.RenderFailureObserverForTesting = exception =>
            {
                var lastFrameStages = LastFrameStages(stages);
                if (!lastFrameStages.Contains("DrawTile")
                    && !lastFrameStages.Contains("DrawLabels"))
                {
                    observedFailure = exception;
                }
            };
            FrameDrawOperation.RenderStageObserverForTesting = stages.Add;
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                Source = new Source(),
            };
            var window = new Window { Width = 1, Height = 1, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(1, 1));
                window.Arrange(new Rect(0, 0, 1, 1));
                await WaitForReadyAsync(control);
                control.Controller.SetCamera(new CameraState(
                    control.Controller.Viewport.Camera.CenterWorld,
                    control.Controller.Viewport.Camera.Zoom,
                    control.Controller.Viewport.Camera.BearingDegrees,
                    new Insets(0.5, 0, 0.5, 0)));
                await Task.Yield();
                stages.Clear();
                observedFailure = null;
                control.InvalidateVisual();
                Exception? thrown = null;
                try
                {
                    using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                }
                catch (Exception exception)
                {
                    thrown = exception;
                }

                Assert.NotNull(planner.LastPlan);
                Assert.True(planner.LastPlan!.IsDisposed);
                Assert.Same(cleanupFailure, observedFailure);
                if (thrown is not null)
                {
                    Assert.Same(cleanupFailure, thrown);
                }

                var lastFrameStages = LastFrameStages(stages);
                Assert.Contains("PlanDispose", lastFrameStages);
                Assert.DoesNotContain("DrawTile", lastFrameStages);
                Assert.DoesNotContain("DrawLabels", lastFrameStages);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
                FrameDrawOperation.RenderStageObserverForTesting = previousStages;
                FrameDrawOperation.RenderFailureObserverForTesting = previousFailureObserver;
                MapController.LabelPassFactoryForTesting = previousPassFactory;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task BoundRenderWithoutSkiaFeatureSkipsPlannerAndConsumer()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var planner = new RecordingPlanner(acquirePins: true);
            var renderer = new RecordingRenderer();
            var pass = new AvaloniaLabelFramePass(planner, renderer);
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            var previousFeatureLookup = FrameDrawOperation.FeatureLookupForTesting;
            MapController.LabelPassFactoryForTesting = _ => pass;
            FrameDrawOperation.FeatureLookupForTesting = static _ => null;
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                Source = new Source(),
            };
            var window = new Window { Width = 16, Height = 16, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(16, 16));
                window.Arrange(new Rect(0, 0, 16, 16));
                await WaitForReadyAsync(control);
                planner.Reset();
                renderer.Reset();
                control.InvalidateVisual();
                using (var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window))
                {
                    Assert.NotNull(frame);
                }

                Assert.Null(planner.Items);
                Assert.Null(renderer.Frame);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
                FrameDrawOperation.FeatureLookupForTesting = previousFeatureLookup;
                MapController.LabelPassFactoryForTesting = previousPassFactory;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ConsumerExceptionStillDisposesFramePlan()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var planner = new RecordingPlanner(acquirePins: true);
            var renderer = new RecordingRenderer(throwOnDraw: true);
            var pass = new AvaloniaLabelFramePass(planner, renderer);
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            MapController.LabelPassFactoryForTesting = _ => pass;
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                Source = new Source(),
            };
            var window = new Window { Width = 16, Height = 16, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(16, 16));
                window.Arrange(new Rect(0, 0, 16, 16));
                await WaitForReadyAsync(control);
                planner.Reset();
                try
                {
                    using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                }
                catch (Exception)
                {
                    // Avalonia may surface a custom-operation exception directly
                    // or during the capture; both paths must have cleaned the plan.
                }

                Assert.NotNull(planner.LastPlan);
                Assert.True(planner.LastPlan!.IsDisposed);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
                MapController.LabelPassFactoryForTesting = previousPassFactory;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ConsumerExceptionRemainsPrimaryWhenPlanCleanupFails()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var planner = new RecordingPlanner(acquirePins: true)
            {
                ThrowOnPinDispose = true,
            };
            var renderer = new RecordingRenderer(throwOnDraw: true);
            var pass = new AvaloniaLabelFramePass(planner, renderer);
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            var previousFailureObserver = FrameDrawOperation.RenderFailureObserverForTesting;
            Exception? observedFailure = null;
            MapController.LabelPassFactoryForTesting = _ => pass;
            FrameDrawOperation.RenderFailureObserverForTesting = exception => observedFailure = exception;
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                Source = new Source(),
            };
            var window = new Window { Width = 16, Height = 16, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(16, 16));
                window.Arrange(new Rect(0, 0, 16, 16));
                await WaitForReadyAsync(control);
                planner.Reset();
                try
                {
                    using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                }
                catch (Exception)
                {
                }

                Assert.NotNull(planner.LastPlan);
                Assert.True(planner.LastPlan!.IsDisposed);
                Assert.NotNull(observedFailure);
                Assert.Contains("label consumer failure", observedFailure!.ToString(), StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
                FrameDrawOperation.RenderFailureObserverForTesting = previousFailureObserver;
                MapController.LabelPassFactoryForTesting = previousPassFactory;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task NonFatalCleanupDiagnosticsAreNoThrowAndKeepConsumerPrimary()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var planner = new RecordingPlanner(acquirePins: true)
            {
                PinDisposeException = new ThrowingToStringException(),
            };
            var renderer = new RecordingRenderer(throwOnDraw: true);
            var pass = new AvaloniaLabelFramePass(planner, renderer);
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            var previousFailureObserver = FrameDrawOperation.RenderFailureObserverForTesting;
            var previousDiagnosticObserver = FrameDrawOperation.CleanupDiagnosticObserverForTesting;
            Exception? observedFailure = null;
            var diagnosticListenerCalls = 0;
            MapController.LabelPassFactoryForTesting = _ => pass;
            FrameDrawOperation.RenderFailureObserverForTesting = exception => observedFailure = exception;
            FrameDrawOperation.CleanupDiagnosticObserverForTesting = _ =>
            {
                diagnosticListenerCalls++;
                throw new InvalidOperationException("hostile debug listener");
            };
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                Source = new Source(),
            };
            var window = new Window { Width = 16, Height = 16, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(16, 16));
                window.Arrange(new Rect(0, 0, 16, 16));
                await WaitForReadyAsync(control);
                planner.Reset();
                observedFailure = null;
                diagnosticListenerCalls = 0;
                control.InvalidateVisual();

                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                Exception? lastCaptureFailure = null;
                while (DateTime.UtcNow < deadline
                    && (planner.LastPlan is null || observedFailure is null || diagnosticListenerCalls == 0))
                {
                    try
                    {
                        using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                    }
                    catch (Exception exception)
                    {
                        lastCaptureFailure = exception;
                    }

                    if (planner.LastPlan is not null
                        && observedFailure is not null
                        && diagnosticListenerCalls > 0)
                    {
                        break;
                    }

                    control.InvalidateVisual();
                    await Task.Delay(10);
                }

                var observedState = $"plan={planner.LastPlan is not null},"
                    + $"disposed={planner.LastPlan?.IsDisposed},"
                    + $"failure={observedFailure is not null},"
                    + $"diagnostics={diagnosticListenerCalls},"
                    + $"captureFailure={lastCaptureFailure?.GetType().Name ?? "none"}";
                Assert.True(
                    planner.LastPlan is not null
                        && observedFailure is not null
                        && diagnosticListenerCalls > 0,
                    $"Timed out waiting for the rendered cleanup observation: {observedState}");
                try
                {
                    using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                }
                catch (Exception)
                {
                }

                Assert.NotNull(planner.LastPlan);
                Assert.True(planner.LastPlan!.IsDisposed);
                Assert.NotNull(observedFailure);
                Assert.Contains("label consumer failure", observedFailure!.ToString(), StringComparison.Ordinal);
                Assert.True(diagnosticListenerCalls > 0);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
                FrameDrawOperation.CleanupDiagnosticObserverForTesting = previousDiagnosticObserver;
                FrameDrawOperation.RenderFailureObserverForTesting = previousFailureObserver;
                MapController.LabelPassFactoryForTesting = previousPassFactory;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FatalPlanCleanupEscapesEvenWhenRenderHasPrimaryFailure()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var planner = new RecordingPlanner(acquirePins: true)
            {
                PinDisposeException = new BadImageFormatException("fatal plan cleanup"),
            };
            var renderer = new RecordingRenderer(throwOnDraw: true);
            var pass = new AvaloniaLabelFramePass(planner, renderer);
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            var previousFailureObserver = FrameDrawOperation.RenderFailureObserverForTesting;
            Exception? observedFailure = null;
            MapController.LabelPassFactoryForTesting = _ => pass;
            FrameDrawOperation.RenderFailureObserverForTesting = exception => observedFailure = exception;
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                Source = new Source(),
            };
            var window = new Window { Width = 16, Height = 16, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(16, 16));
                window.Arrange(new Rect(0, 0, 16, 16));
                await WaitForReadyAsync(control);
                try
                {
                    using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                }
                catch (Exception)
                {
                    // Avalonia may surface the fatal custom-operation failure
                    // directly or only record it in the render scheduler.
                }

                Assert.NotNull(planner.LastPlan);
                Assert.True(planner.LastPlan!.IsDisposed);
                Assert.IsType<BadImageFormatException>(observedFailure);
                Assert.Contains("fatal plan cleanup", observedFailure!.Message, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
                FrameDrawOperation.RenderFailureObserverForTesting = previousFailureObserver;
                MapController.LabelPassFactoryForTesting = previousPassFactory;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RenderDoesNotDisposeOperationOwnedLeases()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var planner = new RecordingPlanner(acquirePins: true);
            var pass = new AvaloniaLabelFramePass(planner, new RecordingRenderer());
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            var previousLeaseObserver = FrameDrawOperation.RenderLeaseStateObserverForTesting;
            var observedDisposed = new List<bool>();
            MapController.LabelPassFactoryForTesting = _ => pass;
            FrameDrawOperation.RenderLeaseStateObserverForTesting = leases =>
                observedDisposed.Add(leases.Any(static lease => lease.IsDisposed));
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                Source = new Source(),
            };
            var window = new Window { Width = 16, Height = 16, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(16, 16));
                window.Arrange(new Rect(0, 0, 16, 16));
                await WaitForReadyAsync(control);
                observedDisposed.Clear();
                control.InvalidateVisual();
                using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                Assert.NotEmpty(observedDisposed);
                Assert.DoesNotContain(true, observedDisposed);
            }
            finally
            {
                window.Close();
                await control.DisposeAsync();
                FrameDrawOperation.RenderLeaseStateObserverForTesting = previousLeaseObserver;
                MapController.LabelPassFactoryForTesting = previousPassFactory;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task OperationRetainsGenerationPassAfterBindingReplacement()
    {
        var options = new TileLoadCoordinatorOptions(
            maxConcurrentFetches: 1,
            maxConcurrentDecodePrepares: 1,
            workerCount: 1)
        {
            Decoder = static _ => new DecodedVectorTile([]),
        };
        var controller = new MapController(TestViewport(), renderer: null, options);
        try
        {
            controller.SetStyleRuntimeBinding(new StyleRuntimeBinding(Context(), new NoopResolver()));
            var oldPass = controller.LabelPassForTesting;
            Assert.NotNull(oldPass);
            controller.SetSource(new Source());
            controller.Attach();
            await WaitForReadyAsync(controller);
            var framePlan = controller.TryCreateFramePlan();
            Assert.NotNull(framePlan);
            var sourcePass = controller.LabelPassForTesting;
            Assert.NotNull(sourcePass);
            Assert.NotSame(oldPass, sourcePass);
            Assert.Same(sourcePass, framePlan!.Operation.LabelPassForTesting);

            controller.SetStyleRuntimeBinding(new StyleRuntimeBinding(Context(), new NoopResolver()));
            Assert.NotNull(controller.LabelPassForTesting);
            Assert.NotSame(sourcePass, controller.LabelPassForTesting);
            Assert.Same(sourcePass, framePlan.Operation.LabelPassForTesting);
            framePlan.Operation.Dispose();
        }
        finally
        {
            await controller.DisposeAsync();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LabelAwareRenderDisposesPlanBeforeConcurrentOperationLease()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var planner = new RecordingPlanner(acquirePins: true);
            var renderer = new RecordingRenderer();
            var pass = new AvaloniaLabelFramePass(planner, renderer);
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            var previousOperationObserver = FrameDrawOperation.RenderOperationObserverForTesting;
            var previousStages = FrameDrawOperation.RenderStageObserverForTesting;
            var previousLeaseObserver = FrameDrawOperation.RenderLeaseStateObserverForTesting;
            var operationSeen = new TaskCompletionSource<FrameDrawOperation>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var disposeStarted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var stages = new List<string>();
            var disposeBlocked = false;
            Task? disposeTask = null;
            FrameDrawOperation? operation = null;
            FrameDrawOperation? disposedOperation = null;
            var leaseWasAliveAfterPlanDispose = false;
            MapController.LabelPassFactoryForTesting = _ => pass;
            FrameDrawOperation.RenderOperationObserverForTesting = current =>
            {
                operation = current;
                current.BeforeDisposeLockForTesting = () => disposeStarted.TrySetResult(true);
                operationSeen.TrySetResult(current);
            };
            FrameDrawOperation.RenderStageObserverForTesting = stage =>
            {
                stages.Add(stage);
                if (stage == "DrawLabels" && disposeTask is null)
                {
                    var currentOperation = operation!;
                    disposedOperation = currentOperation;
                    disposeTask = Task.Run(currentOperation.Dispose);
                    Assert.True(disposeStarted.Task.Wait(TimeSpan.FromSeconds(2)));
                    disposeBlocked = !disposeTask.IsCompleted;
                }
            };
            FrameDrawOperation.RenderLeaseStateObserverForTesting = leases =>
                leaseWasAliveAfterPlanDispose = leases.All(static lease => !lease.IsDisposed);
            var options = new TileLoadCoordinatorOptions(
                maxConcurrentFetches: 1,
                maxConcurrentDecodePrepares: 1,
                workerCount: 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            };
            var control = new MapControl(null, options)
            {
                StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                Source = new Source(),
            };
            var window = new Window { Width = 32, Height = 32, Content = control };
            try
            {
                window.Show();
                window.Measure(new Size(32, 32));
                window.Arrange(new Rect(0, 0, 32, 32));
                await WaitForReadyAsync(control);
                stages.Clear();
                using (var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window))
                {
                    Assert.NotNull(frame);
                }

                await disposeTask!.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.True(operationSeen.Task.IsCompletedSuccessfully);
                Assert.True(disposeBlocked);
                Assert.True(leaseWasAliveAfterPlanDispose);
                Assert.NotNull(planner.LastPlan);
                Assert.True(planner.LastPlan!.IsDisposed);
                Assert.All(disposedOperation!.LeasesForTesting, static lease => Assert.True(lease.IsDisposed));
                Assert.Equal("DrawLabels", stages.Last(static stage => stage == "DrawLabels"));
            }
            finally
            {
                window.Close();
                if (disposeTask is not null)
                {
                    await disposeTask.WaitAsync(TimeSpan.FromSeconds(2));
                }

                await control.DisposeAsync();
                FrameDrawOperation.RenderLeaseStateObserverForTesting = previousLeaseObserver;
                FrameDrawOperation.RenderStageObserverForTesting = previousStages;
                FrameDrawOperation.RenderOperationObserverForTesting = previousOperationObserver;
                MapController.LabelPassFactoryForTesting = previousPassFactory;
            }
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DisposeFirstMakesLabelAwareRenderPlannerAndCanvasNeutral()
    {
        var planner = new RecordingPlanner(acquirePins: true);
        var pass = new AvaloniaLabelFramePass(planner, new RecordingRenderer());
        var previousPassFactory = MapController.LabelPassFactoryForTesting;
        var previousStages = FrameDrawOperation.RenderStageObserverForTesting;
        var stages = new List<string>();
        MapController.LabelPassFactoryForTesting = _ => pass;
        FrameDrawOperation.RenderStageObserverForTesting = stages.Add;
        var options = new TileLoadCoordinatorOptions(
            maxConcurrentFetches: 1,
            maxConcurrentDecodePrepares: 1,
            workerCount: 1)
        {
            Decoder = static _ => new DecodedVectorTile([]),
        };
        var controller = new MapController(TestViewport(), renderer: null, options);
        try
        {
            controller.SetStyleRuntimeBinding(new StyleRuntimeBinding(Context(), new NoopResolver()));
            controller.SetSource(new Source());
            controller.Attach();
            await WaitForReadyAsync(controller);
            var plan = controller.TryCreateFramePlan();
            Assert.NotNull(plan);
            planner.Reset();
            plan!.Operation.Dispose();
            plan.Operation.Render(null!);
            Assert.Equal(0, planner.PrepareCount);
            Assert.Empty(stages);
            Assert.All(plan.Operation.LeasesForTesting, static lease => Assert.True(lease.IsDisposed));
        }
        finally
        {
            await controller.DisposeAsync();
            FrameDrawOperation.RenderStageObserverForTesting = previousStages;
            MapController.LabelPassFactoryForTesting = previousPassFactory;
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetiringGenerationKeepsOldRenderPinnedBeforeNewPlannerUsesNewRuntime()
    {
        await Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var oldPlanner = new RecordingPlanner(acquirePins: true);
            var newPlanner = new RecordingPlanner(acquirePins: true);
            var oldRenderer = new RecordingRenderer();
            var newRenderer = new RecordingRenderer();
            var oldPass = new AvaloniaLabelFramePass(oldPlanner, oldRenderer);
            var newPass = new AvaloniaLabelFramePass(newPlanner, newRenderer);
            var previousPassFactory = MapController.LabelPassFactoryForTesting;
            var previousOperationObserver = FrameDrawOperation.RenderOperationObserverForTesting;
            var previousStages = FrameDrawOperation.RenderStageObserverForTesting;
            var useNewGeneration = 0;
            Func<SymbolPreparationRuntime, AvaloniaLabelFramePass>? passFactory = null;
            SymbolPreparationRuntime? oldRuntime = null;
            SymbolPreparationRuntime? newRuntime = null;
            FrameDrawOperation? oldOperation = null;
            FrameDrawOperation? newOperation = null;
            MapController? controller = null;
            MapControl? control = null;
            Window? window = null;
            var capturedOperations = new List<FrameDrawOperation>();
            var oldDrawObserved = false;
            var newDrawObserved = false;
            PreparedTileLease<SkiaPreparedTile>? newLease = null;
            var drawLabelsCount = 0;
            try
            {
                passFactory = _ =>
                    Volatile.Read(ref useNewGeneration) == 0 ? oldPass : newPass;
                MapController.LabelPassFactoryForTesting = passFactory;

                FrameDrawOperation.RenderOperationObserverForTesting = operation =>
                {
                    if (capturedOperations.Any(captured => ReferenceEquals(captured, operation)))
                    {
                        return;
                    }

                    capturedOperations.Add(operation);
                    var pass = operation.LabelPassForTesting;
                    Assert.NotNull(pass);
                    if (ReferenceEquals(pass, oldPass) && oldOperation is null)
                    {
                        oldOperation = operation;
                        // The production binding swap is intentionally made
                        // from the operation observer, before the old pass
                        // enters DrawLabels.  The operation still owns its
                        // old-generation leases while the new runtime is
                        // installed, which is the lifetime boundary under test.
                        Volatile.Write(ref useNewGeneration, 1);
                        // The render callback may run under an execution
                        // context that did not inherit the test AsyncLocal.
                        // Reinstall the same factory instance (never a new
                        // lambda) before the production binding swap so
                        // asynchronous session callbacks capture it too.
                        MapController.LabelPassFactoryForTesting = passFactory;
                        controller!.SetStyleRuntimeBinding(
                            new StyleRuntimeBinding(Context(), new NoopResolver()));
                        newRuntime = controller!.SymbolRuntime;
                    }
                    else if (ReferenceEquals(pass, newPass))
                    {
                        newOperation ??= operation;
                    }
                };

                FrameDrawOperation.RenderStageObserverForTesting = stage =>
                {
                    if (stage != "DrawLabels")
                    {
                        return;
                    }

                    Interlocked.Increment(ref drawLabelsCount);
                };

                oldRenderer.DrawObserver = _ =>
                {
                    if (oldDrawObserved)
                    {
                        return;
                    }

                    oldDrawObserved = true;
                    Assert.NotNull(oldRuntime);
                    Assert.True(oldRuntime!.IsExternalRetiring);
                    Assert.False(oldRuntime.ExternalRetirementCompletion.IsCompleted);
                    Assert.NotNull(oldOperation);
                    Assert.NotEmpty(oldOperation!.LeasesForTesting);
                    Assert.All(oldOperation.LeasesForTesting, static lease => Assert.False(lease.IsDisposed));
                    Assert.NotNull(oldPlanner.Items);
                    Assert.NotEmpty(oldPlanner.Items!);
                    using var pin = oldPlanner.Items![0].Lease.AcquireDrawPin();
                    var payload = controller!.GetPreparedSymbolsForTesting(pin.Raw);
                    Assert.NotNull(payload);
                    Assert.True(oldRuntime.IsOwnedPrepared(payload!));
                };

                newRenderer.DrawObserver = _ =>
                {
                    if (newDrawObserved)
                    {
                        return;
                    }

                    newDrawObserved = true;
                    Assert.NotNull(newRuntime);
                    Assert.NotNull(newOperation);
                    Assert.NotNull(newPlanner.Items);
                    Assert.NotEmpty(newPlanner.Items!);
                    newLease = newPlanner.Items![0].Lease;
                    using var pin = newLease.AcquireDrawPin();
                    var payload = controller!.GetPreparedSymbolsForTesting(pin.Raw);
                    Assert.NotNull(payload);
                    Assert.True(newRuntime!.IsOwnedPrepared(payload!));
                    Assert.False(oldRuntime!.IsOwnedPrepared(payload!));
                };

                var options = new TileLoadCoordinatorOptions(
                    maxConcurrentFetches: 1,
                    maxConcurrentDecodePrepares: 1,
                    workerCount: 1)
                {
                    Decoder = static _ => new DecodedVectorTile([]),
                };
                control = new MapControl(null, options)
                {
                    StyleRuntimeBinding = new StyleRuntimeBinding(Context(), new NoopResolver()),
                    Source = new Source(),
                };
                var activeController = control.Controller;
                controller = activeController;
                window = new Window { Width = 32, Height = 32, Content = control };
                window.Show();
                window.Measure(new Size(32, 32));
                window.Arrange(new Rect(0, 0, 32, 32));
                await WaitForReadyAsync(control);
                oldRuntime = activeController.SymbolRuntime;
                Assert.NotNull(oldRuntime);
                Assert.True(oldRuntime!.LiveRegistrationCount > 0);
                using (var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window))
                {
                    Assert.NotNull(frame);
                }

                Assert.True(oldDrawObserved);
                Assert.NotNull(oldOperation);
                oldOperation!.Dispose();
                Assert.All(oldOperation.LeasesForTesting, static lease => Assert.True(lease.IsDisposed));
                await oldRuntime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.True(oldRuntime.ExternalRetirementCompletion.IsCompleted);
                Assert.NotNull(newRuntime);
                Assert.NotSame(oldRuntime, newRuntime);
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                {
                    while (!newDrawObserved && !timeout.IsCancellationRequested)
                    {
                        using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window);
                        Assert.NotNull(frame);
                        if (!newDrawObserved)
                        {
                            await Task.Delay(10);
                        }
                    }
                }

                Assert.True(newDrawObserved);
                Assert.NotNull(newOperation);
                Assert.True(drawLabelsCount >= 2);
                Assert.NotSame(oldOperation, newOperation);
                Assert.True(capturedOperations.Count >= 2);
                Assert.Same(oldPass, oldOperation!.LabelPassForTesting);
                Assert.Same(newPass, newOperation!.LabelPassForTesting);
                Assert.NotNull(newLease);
                newOperation!.Dispose();
                newOperation.Dispose();
                Assert.All(newOperation.LeasesForTesting, static lease => Assert.True(lease.IsDisposed));
                Assert.True(newLease!.IsDisposed);
                Assert.Throws<ObjectDisposedException>(() => newLease.AcquireDrawPin());
            }
            finally
            {
                // Restore all static hooks before any resource cleanup so a
                // throwing window/control cleanup cannot leak test state.
                FrameDrawOperation.RenderStageObserverForTesting = previousStages;
                FrameDrawOperation.RenderOperationObserverForTesting = previousOperationObserver;
                MapController.LabelPassFactoryForTesting = previousPassFactory;
                try
                {
                    window?.Close();
                }
                finally
                {
                    if (control is not null)
                    {
                        await control.DisposeAsync();
                    }
                }
            }

            Assert.Same(previousStages, FrameDrawOperation.RenderStageObserverForTesting);
            Assert.Same(previousOperationObserver, FrameDrawOperation.RenderOperationObserverForTesting);
            Assert.Same(previousPassFactory, MapController.LabelPassFactoryForTesting);
        });
    }

    private static PreparedTileLease<SkiaPreparedTile> CreateLease(PreparedTileKey key)
    {
        return new PreparedTileLease<SkiaPreparedTile>(
            key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(null!, static () => { }),
            static _ => { });
    }

    private static PreparedTileKey PreparedKey(TileId tile) => new(
        "source",
        tile,
        new TileContentRevision(1),
        1,
        RenderBackendKind.Skia);

    private static ViewportSnapshot TestViewport() => new(
        new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(100, 100), 1));

    private static bool ContainsSubsequence(
        IReadOnlyList<string> actual,
        IReadOnlyList<string> expected)
    {
        for (var start = 0; start <= actual.Count - expected.Count; start++)
        {
            var match = true;
            for (var index = 0; index < expected.Count; index++)
            {
                if (!string.Equals(actual[start + index], expected[index], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    private static int IndexOfStage(IReadOnlyList<string> stages, string expected)
    {
        for (var index = 0; index < stages.Count; index++)
        {
            if (string.Equals(stages[index], expected, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private static IReadOnlyList<string> LastFrameStages(IReadOnlyList<string> stages)
    {
        var start = 0;
        for (var index = stages.Count - 1; index >= 0; index--)
        {
            if (string.Equals(stages[index], "PrepareFrame", StringComparison.Ordinal))
            {
                start = index;
                break;
            }
        }

        return stages.Skip(start).ToArray();
    }

    private static async Task WaitForReadyAsync(MapControl control)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var handle = control.Controller.CurrentHandle;
            var placements = control.Placements;
            if (handle is not null && placements.Count > 0)
            {
                var outcome = await handle.WaitForOutcomeAsync(placements[0].Tile)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind);
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("bound label pass did not submit a ready tile snapshot");
    }

    private static async Task WaitForReadyAsync(MapController controller)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var handle = controller.CurrentHandle;
            var placements = controller.Placements;
            if (handle is not null && placements.Count > 0)
            {
                var outcome = await handle.WaitForOutcomeAsync(placements[0].Tile)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind);
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("controller did not submit a ready tile snapshot");
    }

    private static StyleDocumentContext Context() => StyleDocumentContext.Load(
        "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{},\"layers\":[]}"u8,
        new StyleBaseLocation("base"));

    private static ResolvedLabelFramePlan<SkiaPreparedTile> EmptyPlan() =>
        new(Array.Empty<LabelPlacementResult>(), Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());

    private static ResolvedLabelFramePlan<SkiaPreparedTile> IconPlan()
    {
        var tile = new TileId(0, 0, 0);
        var placement = new TilePlacement(tile, 0);
        var identity = new PreparedLabelIdentity(
            "src", tile, new TileContentRevision(1), 1, "label", 0, "roads", 0, 0);
        var slice = new SpriteImageSlice(
            "marker",
            SpritePixelRatio.OneX,
            1,
            1,
            1,
            new byte[] { 255, 255, 255, 255 },
            false);
        var layout = new PointIconLayout(
            identity,
            placement,
            "label",
            "marker",
            SpritePixelRatio.OneX,
            slice,
            1,
            1,
            0,
            1,
            PointLabelOrderMode.Source,
            null);
        var command = new LabelIconDrawCommand(layout);
        var result = new LabelPlacementResult(
            "label",
            new ScreenPoint(16, 16),
            1,
            0,
            default,
            default,
            1,
            0,
            0,
            Array.Empty<LabelGlyphDrawCommand>(),
            command);
        return new ResolvedLabelFramePlan<SkiaPreparedTile>(
            new[] { result },
            Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
    }

    private sealed class SequencedPlanner(Func<ResolvedLabelFramePlan<SkiaPreparedTile>> factory)
        : ILabelFramePlanner<SkiaPreparedTile>
    {
        private readonly Func<ResolvedLabelFramePlan<SkiaPreparedTile>> _factory = factory;

        public ResolvedLabelFramePlan<SkiaPreparedTile> PrepareFrame(
            IReadOnlyList<LabelFrameItem<SkiaPreparedTile>> items,
            ViewportSnapshot viewport,
            CancellationToken cancellationToken) => _factory();
    }

    private sealed class RecordingPlanner(bool acquirePins) : ILabelFramePlanner<SkiaPreparedTile>
    {
        private readonly bool _acquirePins = acquirePins;
        internal IReadOnlyList<LabelFrameItem<SkiaPreparedTile>>? Items { get; private set; }
        internal CancellationToken CancellationToken { get; private set; }
        internal ResolvedLabelFramePlan<SkiaPreparedTile>? LastPlan { get; private set; }
        internal int PrepareCount { get; private set; }
        internal List<ResolvedLabelFramePlan<SkiaPreparedTile>> Plans { get; } = [];
        internal bool ThrowOnPinDispose { get; init; }
        internal Exception? PinDisposeException { get; init; }
        internal Exception? ThrowAfterPrepare { get; init; }

        internal void Reset()
        {
            Items = null;
            CancellationToken = default;
            LastPlan = null;
            PrepareCount = 0;
            Plans.Clear();
        }

        public ResolvedLabelFramePlan<SkiaPreparedTile> PrepareFrame(
            IReadOnlyList<LabelFrameItem<SkiaPreparedTile>> items,
            ViewportSnapshot viewport,
            CancellationToken cancellationToken)
        {
            PrepareCount++;
            Items = items.ToArray();
            CancellationToken = cancellationToken;
            if (!_acquirePins)
            {
                var empty = new ResolvedLabelFramePlan<SkiaPreparedTile>(
                    Array.Empty<LabelPlacementResult>(),
                    Array.Empty<LeaseDrawPin<SkiaPreparedTile>>());
                return CompletePlan(empty);
            }

            var pins = new List<LeaseDrawPin<SkiaPreparedTile>>();
            var seen = new HashSet<PreparedTileLease<SkiaPreparedTile>>(ReferenceEqualityComparer.Instance);
            foreach (var item in items)
            {
                if (seen.Add(item.Lease))
                {
                    pins.Add(ThrowOnPinDispose
                        ? new LeaseDrawPin<SkiaPreparedTile>(null!, static () => throw new InvalidOperationException("plan cleanup failure"))
                        : PinDisposeException is { } pinFailure
                            ? new LeaseDrawPin<SkiaPreparedTile>(null!, () => throw pinFailure)
                        : item.Lease.AcquireDrawPin());
                }
            }

            var plan = new ResolvedLabelFramePlan<SkiaPreparedTile>(
                Array.Empty<LabelPlacementResult>(),
                pins);
            return CompletePlan(plan);
        }

        private ResolvedLabelFramePlan<SkiaPreparedTile> CompletePlan(
            ResolvedLabelFramePlan<SkiaPreparedTile> plan)
        {
            LastPlan = plan;
            Plans.Add(plan);
            if (ThrowAfterPrepare is { } failure)
            {
                plan.Dispose();
                throw failure;
            }

            return plan;
        }
    }

    private sealed class RecordingRenderer(bool throwOnDraw = false) : ILabelRenderer<SkiaPreparedTile, SkiaRenderFrame>
    {
        private readonly bool _throwOnDraw = throwOnDraw;
        internal SkiaRenderFrame? Frame { get; private set; }
        internal ResolvedLabelFramePlan<SkiaPreparedTile>? Plan { get; private set; }
        internal Action<ResolvedLabelFramePlan<SkiaPreparedTile>>? DrawObserver { get; set; }

        internal void Reset()
        {
            Frame = null;
            Plan = null;
        }

        public void DrawLabels(SkiaRenderFrame frame, ResolvedLabelFramePlan<SkiaPreparedTile> plan)
        {
            if (_throwOnDraw)
            {
                throw new InvalidOperationException("label consumer failure");
            }

            Frame = frame;
            Plan = plan;
            DrawObserver?.Invoke(plan);
        }
    }

    private sealed class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            new(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            new(StyleAssetResult.FromNotFound());
    }

    private sealed class ThrowingToStringException : Exception
    {
        public override string ToString() => throw new InvalidOperationException("exception formatting failure");
    }

    private sealed class Source : IMvtTileSource
    {
        public Source(int maxZoom = 0) => Descriptor = new MvtTileSourceDescriptor(
            "source",
            new TilePyramidSpec(0, maxZoom, wrapX: false));

        public MvtTileSourceDescriptor Descriptor { get; }

        public ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromData(tile, [1]));
    }
}
