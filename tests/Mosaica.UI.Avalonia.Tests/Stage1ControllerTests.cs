using Avalonia;
using Avalonia.Headless;
using Avalonia.Skia;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.UI.Avalonia;
using Mosaica.Style;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class Stage1ControllerTests
{
    [Fact]
    public async Task ResizeAndDpiChangesAdvanceSubmissionButKeepCoverageAndCamera()
    {
        var initialViewport = new ViewportSnapshot(
            new CameraState(WebMercator.Project(new LngLat(0, 0)), 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));
        var controller = new MapController(initialViewport);
        var source = new FakeSource();
        var style = CreateStyle();
        controller.SetSource(source);
        controller.SetStyle(style);
        controller.Attach();

        var initialCamera = controller.Viewport.Camera;
        var initialPlacements = controller.SessionForTesting.TargetPlacementsForTesting.Count;
        var initialSubmits = controller.SubmitCount;

        controller.SetViewportMetrics(new ViewportMetrics(new SizeD(2048, 256), 1));

        Assert.Equal(initialCamera, controller.Viewport.Camera);
        Assert.True(controller.SessionForTesting.TargetPlacementsForTesting.Count > initialPlacements);
        Assert.True(controller.SubmitCount > initialSubmits);

        var logicalResizeSubmits = controller.SubmitCount;
        var logicalPlacements = controller.SessionForTesting.TargetPlacementsForTesting.Count;
        controller.SetViewportMetrics(new ViewportMetrics(new SizeD(2048, 256), 2));

        Assert.Equal(initialCamera, controller.Viewport.Camera);
        Assert.Equal(logicalPlacements, controller.SessionForTesting.TargetPlacementsForTesting.Count);
        Assert.Equal(logicalResizeSubmits + 1, controller.SubmitCount);
        Assert.Equal(2, controller.Viewport.Metrics.DeviceScale);

        var stableSubmitCount = controller.SubmitCount;
        controller.SetViewportMetrics(new ViewportMetrics(new SizeD(2048, 256), 2));
        Assert.Equal(stableSubmitCount, controller.SubmitCount);

        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void MapControlCameraBatchEmitsOneCommittedEvent() =>
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
    {
        EnsureAvaloniaHeadless();
        var control = new MapControl();
        try
        {
            var events = new List<LegacyMapCameraChangedEventArgs>();
            control.LegacyCameraChanged += (_, args) =>
            {
                events.Add(args);
                if (events.Count == 1)
                {
                    control.Center = new LngLat(20, 20);
                }
            };

            control.SetCamera(new LngLat(10, 20), 3);

            Assert.Equal(2, events.Count);
            var change = events[0];
            Assert.Equal(new LngLat(0, 0), change.OldCenter);
            Assert.Equal(0, change.OldZoom);
            Assert.Equal(new LngLat(10, 20), change.NewCenter);
            Assert.Equal(3, change.NewZoom);
            Assert.Equal(20, control.Center.Longitude);
            Assert.Equal(20, control.Center.Latitude);
            Assert.Equal(3, control.Zoom);
            Assert.Equal(2, control.InvalidateRequestCount);
            Assert.Equal(10, events[1].OldCenter.Longitude, precision: 8);
            Assert.Equal(20, events[1].OldCenter.Latitude, precision: 8);
            Assert.Equal(new LngLat(20, 20), events[1].NewCenter);
        }
        finally
        {
            control.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    });

    [Trait("Category", "E2E")]
    [Fact]
    public void MapControlCoercesMercatorLatitudeAndUsesIndependentCameraRange() =>
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
    {
        EnsureAvaloniaHeadless();

        var control = new MapControl();
        try
        {
            control.Center = new LngLat(12, 90);
            Assert.Equal(WebMercator.MaxLatitudeDegrees, control.Center.Latitude, precision: 12);

            control.Source = new FakeSource(new TilePyramidSpec(2, 4, wrapX: true));
            control.Zoom = 16;
            Assert.Equal(16, control.Zoom);
            control.Zoom = 99;
            Assert.Equal(TileId.MaxZoomLevel, control.Zoom);
        }
        finally
        {
            control.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    });

    [Fact]
    public async Task StyleNullRetiresOldSnapshotWithoutDisposingSource()
    {
        var controller = new MapController(new ViewportSnapshot(
            new CameraState(WebMercator.Project(new LngLat(0, 0)), 1, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(0, 0), 1)));
        var source = new FakeSource();
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.Attach();
        var before = controller.SubmitCount;

        controller.SetStyle(null);

        Assert.True(controller.SubmitCount > before);
        Assert.Empty(controller.Placements);
        Assert.Same(source, controller.Source);
        await controller.DisposeAsync();
        Assert.False(source.Disposed);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task StyleNullToNonnullResubmitsCurrentCoverage()
    {
        var controller = new MapController(TestViewport());
        var source = new FakeSource();
        var style = CreateStyle();
        controller.SetSource(source);
        controller.SetStyle(style);
        controller.Attach();
        controller.SetStyle(null);

        var before = controller.SubmitCount;
        controller.SetStyle(style);

        Assert.True(controller.SubmitCount > before);
        var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(controller.CurrentHandle);
        var outcome = await handle.WaitForOutcomeAsync(new TileId(0, 0, 0)).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(TileLoadOutcomeKind.NoData, outcome.Kind);
        Assert.Same(style, controller.Style);
        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task StyleNullOnFaultedCoordinatorAdvancesEpochWithoutResubmit()
    {
        var options = new TileLoadCoordinatorOptions(
            maxConcurrentFetches: 1,
            maxConcurrentDecodePrepares: 1,
            workerCount: 1);
        options.Decoder = static _ => null!;

        var controller = new MapController(TestViewport(), renderer: null, options);
        var source = new FakeSource(returnData: true);
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.Attach();

        var handle = controller.CurrentHandle;
        Assert.NotNull(handle);
        var tile = controller.Placements[0].Tile;
        var outcome = await handle.WaitForOutcomeAsync(tile).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(TileLoadOutcomeKind.Faulted, outcome.Kind);

        var before = controller.Epoch;
        controller.SetStyle(null);

        Assert.True(controller.Epoch > before);
        Assert.Null(controller.Style);
        await controller.DisposeAsync();
    }

    [Fact]
    public async Task StyleNullOnDisposedCoordinatorAdvancesEpochWithoutResubmit()
    {
        var controller = new MapController(TestViewport());
        var source = new FakeSource();
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.Attach();

        var handle = controller.CurrentHandle;
        Assert.NotNull(handle);
        await handle.Owner.DisposeAsync();
        var before = controller.Epoch;

        controller.SetStyle(null);

        Assert.True(controller.Epoch > before);
        Assert.Null(controller.Style);
        await controller.DisposeAsync();
    }

    [Fact]
    public async Task DetachAndReattachUseFreshEpochWithoutOwningSource()
    {
        var controller = new MapController();
        var source = new FakeSource();
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.Attach();
        var attachedEpoch = controller.Epoch;
        var attachedSubmits = controller.SubmitCount;

        controller.Detach();
        Assert.True(controller.Epoch > attachedEpoch);
        Assert.False(controller.IsAttached);
        Assert.Null(controller.CurrentHandle);
        Assert.Equal(attachedSubmits, controller.SubmitCount);
        Assert.Null(controller.TryCreateFramePlan());

        controller.Attach();
        Assert.True(controller.IsAttached);
        Assert.True(controller.Epoch > attachedEpoch);
        await controller.DisposeAsync();
        Assert.False(source.Disposed);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DetachSuppressesLateSourceCompletionAndDrawPlanCreation()
    {
        var controller = new MapController(TestViewport());
        var source = new SlowThrowingSource();
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.Attach();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var submits = controller.SubmitCount;
        controller.Detach();
        await source.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(submits, controller.SubmitCount);
        Assert.Null(controller.CurrentHandle);
        Assert.Null(controller.TryCreateFramePlan());
        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReadyNotificationIgnoresCompletionAfterDetach()
    {
        var notifications = new System.Collections.Concurrent.ConcurrentQueue<MapController.ReadyNotification>();
        var options = ReadyTestOptions();
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            options,
            notifications.Enqueue);
        var source = new BlockingDataSource("detach-source");
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.Attach();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        controller.Detach();
        source.Release.TrySetResult(true);
        await source.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitForReadyMonitorDrain(controller);

        Assert.Empty(notifications);
        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReadyNotificationIgnoresCompletionAfterSourceChange()
    {
        var notifications = new System.Collections.Concurrent.ConcurrentQueue<MapController.ReadyNotification>();
        var options = ReadyTestOptions();
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            options,
            notifications.Enqueue);
        var first = new BlockingDataSource("first-source");
        controller.SetSource(first);
        controller.SetStyle(CreateStyle());
        controller.Attach();
        await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var second = new FakeSource();
        controller.SetSource(second);
        first.Release.TrySetResult(true);
        await first.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitForReadyMonitorDrain(controller);

        Assert.DoesNotContain(
            notifications,
            notification => ReferenceEquals(notification.Source, first));
        Assert.All(
            notifications,
            notification => Assert.Same(second, notification.Source));
        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReadyNotificationIgnoresCompletionAfterStyleChange()
    {
        var notifications = new System.Collections.Concurrent.ConcurrentQueue<MapController.ReadyNotification>();
        var options = ReadyTestOptions();
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            options,
            notifications.Enqueue);
        var source = new BlockingDataSource("style-source");
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.Attach();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        controller.SetStyle(null);
        source.Release.TrySetResult(true);
        await source.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitForReadyMonitorDrain(controller);

        Assert.Empty(notifications);
        await controller.DisposeAsync();
    }

    [Fact]
    public async Task DelayedReadyNotificationRejectsOldHandleWithinSameEpoch()
    {
        var controller = new MapController(TestViewport());
        var source = new FakeSource();
        var style = CreateStyle();
        controller.SetSource(source);
        controller.SetStyle(style);
        controller.Attach();

        var oldHandle = controller.CurrentHandle;
        Assert.NotNull(oldHandle);
        var epoch = controller.Epoch;
        var delayed = new MapController.ReadyNotification(epoch, oldHandle!, source, style);

        controller.SetCamera(new CameraState(
            WebMercator.Project(new LngLat(11, 0)),
            controller.Viewport.Camera.Zoom,
            controller.Viewport.Camera.BearingDegrees,
            controller.Viewport.Camera.PaddingLogical));

        var currentHandle = controller.CurrentHandle;
        Assert.NotNull(currentHandle);
        Assert.NotSame(oldHandle, currentHandle);
        Assert.Equal(epoch, controller.Epoch);
        Assert.False(controller.IsCurrentReadyNotification(delayed));
        Assert.True(controller.IsCurrentReadyNotification(
            new MapController.ReadyNotification(epoch, currentHandle, source, style)));

        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReadyMonitorsDoNotAccumulateAcrossRapidCoverageUpdates()
    {
        var options = ReadyTestOptions();
        var controller = new MapController(TestViewport(), renderer: null, options);
        var source = new BlockingDataSource("monitor-source");
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.Attach();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        for (var i = 0; i < 8; i++)
        {
            controller.SetCamera(new CameraState(
                WebMercator.Project(new LngLat(i + 1, 0)),
                0,
                0,
                Insets.Zero));
            Assert.InRange(controller.PendingReadyMonitorCount, 0, 1);
        }

        source.Release.TrySetResult(true);
        await source.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await controller.DisposeAsync();
        Assert.Equal(0, controller.PendingReadyMonitorCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RapidSourceChangesObserveShutdownsAndKeepSourcesCallerOwned()
    {
        var controller = new MapController(TestViewport());
        var style = CreateStyle();
        var first = new SlowThrowingSource();
        controller.SetSource(first);
        controller.SetStyle(style);
        controller.Attach();
        await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var replacements = Enumerable.Range(0, 8)
            .Select(_ => new FakeSource())
            .ToArray();
        foreach (var replacement in replacements)
        {
            controller.SetSource(replacement);
        }

        await controller.DisposeAsync();
        await first.Completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, controller.PendingShutdownCount);
        Assert.False(first.Disposed);
        Assert.All(replacements, source => Assert.False(source.Disposed));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task OperationSurvivesSourceChangeBeforeExecution()
    {
        var options = new TileLoadCoordinatorOptions(
            maxConcurrentFetches: 1,
            maxConcurrentDecodePrepares: 1,
            workerCount: 1);
        options.Decoder = static _ => new DecodedVectorTile([]);

        var controller = new MapController(TestViewport(), renderer: null, options);
        var first = new FakeSource(returnData: true);
        controller.SetSource(first);
        controller.SetStyle(CreateStyle());
        controller.Attach();

        var handle = controller.CurrentHandle;
        Assert.NotNull(handle);
        var tile = controller.Placements[0].Tile;
        var outcome = await handle.WaitForOutcomeAsync(tile).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind);

        var plan = controller.TryCreateFramePlan();
        Assert.NotNull(plan);
        controller.SetSource(new FakeSource(returnData: true));

        // The old coordinator is now disposing, but the immutable operation
        // still owns its lease until its own disposal.
        plan.Operation.Dispose();
        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ProductionMapFramePlanUsesHostingFrameOwner()
    {
        var options = new TileLoadCoordinatorOptions(
            maxConcurrentFetches: 1,
            maxConcurrentDecodePrepares: 1,
            workerCount: 1)
        {
            Decoder = static _ => new DecodedVectorTile([]),
        };
        var controller = new MapController(TestViewport(), renderer: null, options);
        var source = new FakeSource(returnData: true);
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.Attach();
        var handle = controller.CurrentHandle;
        Assert.NotNull(handle);
        var tile = controller.Placements[0].Tile;
        Assert.Equal(TileLoadOutcomeKind.Ready,
            (await handle!.WaitForOutcomeAsync(tile)).Kind);

        var plan = controller.TryCreateMapFramePlan();
        Assert.NotNull(plan);
        Assert.True(plan!.Operation.UsesHostingMapFrameForTesting);
        plan.Operation.Dispose();
        plan.DisposeLeases();
        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task HostingMapFrameOperationDisposesCapturedFrame()
    {
        var options = new TileLoadCoordinatorOptions(
            maxConcurrentFetches: 1,
            maxConcurrentDecodePrepares: 1,
            workerCount: 1)
        {
            Decoder = static _ => new DecodedVectorTile([]),
        };
        var controller = new MapController(TestViewport(), renderer: null, options);
        var source = new FakeSource(returnData: true);
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.Attach();
        var handle = controller.CurrentHandle;
        Assert.NotNull(handle);
        Assert.Equal(TileLoadOutcomeKind.Ready,
            (await handle!.WaitForOutcomeAsync(controller.Placements[0].Tile)).Kind);

        var plan = controller.TryCreateMapFramePlan();
        Assert.NotNull(plan);
        Assert.True(plan!.Operation.UsesHostingMapFrameForTesting);
        var mapFrameField = typeof(FrameDrawOperation).GetField(
            "_mapFrame",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var mapFrame = mapFrameField!.GetValue(plan.Operation);
        Assert.NotNull(mapFrame);
        var disposedField = mapFrame!.GetType().GetField(
            "_disposed",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        plan.Operation.Dispose();
        Assert.Equal(1, (int)disposedField!.GetValue(mapFrame)!);
        plan.DisposeLeases();
        await controller.DisposeAsync();
    }

    [Fact]
    public void EmptyFrameOperationIsHitTestableAndIdempotentlyDisposable()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(100, 50), 1));
        var operation = new FrameDrawOperation(
            viewport,
            Array.Empty<FrameDrawItem>(),
            Array.Empty<Mosaica.Rendering.PreparedTileLease<Mosaica.Rendering.Skia.SkiaPreparedTile>>());

        Assert.True(operation.HitTest(new Point(20, 20)));
        Assert.False(operation.HitTest(new Point(101, 20)));
        operation.Dispose();
        operation.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RenderAndDisposeAreSerializedByOperationGate()
    {
        var viewport = TestViewport();
        var disposed = 0;
        var lease = CreateLease(() => Interlocked.Increment(ref disposed));
        var operation = new FrameDrawOperation(
            viewport,
            new[] { new FrameDrawItem(new TilePlacement(new TileId(0, 0, 0), 0), lease) },
            new[] { lease });
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        operation.BeforeRenderForTesting = () =>
        {
            entered.TrySetResult(true);
            release.Task.GetAwaiter().GetResult();
        };
        operation.BeforeDisposeLockForTesting = () => disposeStarted.TrySetResult(true);
        operation.AfterDisposeLockForTesting = () => disposeEntered.TrySetResult(true);

        var render = Task.Run(() => Assert.Throws<ArgumentNullException>(() => operation.Render(null!)));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var dispose = Task.Run(operation.Dispose);
        await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(50);
        Assert.False(dispose.IsCompleted);
        Assert.False(disposeEntered.Task.IsCompleted);

        release.SetResult(true);
        await render;
        await dispose;
        Assert.True(disposeEntered.Task.IsCompletedSuccessfully);
        Assert.Equal(1, disposed);
    }

    [Fact]
    public void RenderAfterDisposeIsCanvasNeutralNoOp()
    {
        var operation = new FrameDrawOperation(
            TestViewport(),
            Array.Empty<FrameDrawItem>(),
            Array.Empty<PreparedTileLease<SkiaPreparedTile>>());

        operation.Dispose();
        var canvasOperations = 0;
        operation.RenderForTesting(() => canvasOperations++);
        Assert.Equal(0, canvasOperations);
    }

    [Fact]
    public void WrapPlacementsAcquireOneLeaseAndCreateTwoDrawItems()
    {
        var viewport = TestViewport();
        var tile = new TileId(2, 1, 1);
        var placements = new[]
        {
            new TilePlacement(tile, -1),
            new TilePlacement(tile, 1),
        };
        var acquireCount = 0;
        var disposeCount = 0;
        var lease = CreateLease(() => disposeCount++);

        var plan = FrameDrawPlanBuilder.Build(
            viewport,
            placements,
            requestedTile =>
            {
                Assert.Equal(tile, requestedTile);
                acquireCount++;
                return new TileAcquireResult<SkiaPreparedTile>(TileLoadOutcome.Ready, lease);
            },
            new SkiaTileRenderer(),
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));

        Assert.NotNull(plan);
        Assert.Equal(1, acquireCount);
        Assert.Equal(2, plan.Operation.ItemsForTesting.Count);
        Assert.Equal(
            new[] { -1, 1 },
            plan.Operation.ItemsForTesting.Select(static item => item.Placement.Wrap));
        Assert.Single(plan.Operation.LeasesForTesting);
        plan.Operation.Dispose();
        plan.DisposeLeases();
        Assert.Equal(1, disposeCount);
    }

    [Fact]
    public void NotReadyThenReadyIsAllOrNothingPerFrame()
    {
        var viewport = TestViewport();
        var tile = new TileId(1, 0, 0);
        var placements = new[]
        {
            new TilePlacement(tile, 0),
            new TilePlacement(tile, 1),
        };
        var ready = false;
        var acquireCount = 0;

        var first = FrameDrawPlanBuilder.Build(
            viewport,
            placements,
            _ =>
            {
                acquireCount++;
                return ready
                    ? new TileAcquireResult<SkiaPreparedTile>(
                        TileLoadOutcome.Ready,
                        CreateLease(() => { }))
                    : new TileAcquireResult<SkiaPreparedTile>(TileLoadOutcome.Pending, null);
            },
            new SkiaTileRenderer(),
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));

        Assert.Null(first);
        ready = true;
        var second = FrameDrawPlanBuilder.Build(
            viewport,
            placements,
            _ =>
            {
                acquireCount++;
                return new TileAcquireResult<SkiaPreparedTile>(
                    TileLoadOutcome.Ready,
                    CreateLease(() => { }));
            },
            new SkiaTileRenderer(),
            new SizeD(100, 100),
            new PhysicalPoint(0, 0));

        Assert.NotNull(second);
        Assert.Equal(2, second.Operation.ItemsForTesting.Count);
        Assert.Equal(2, acquireCount);
        second.Operation.Dispose();
    }

    [Fact]
    public void PlanBuilderDoesNotRetainLeaseWhenAcquireFails()
    {
        var viewport = TestViewport();
        var firstTile = new TileId(1, 0, 0);
        var secondTile = new TileId(1, 1, 0);
        var disposeCount = 0;
        var firstLease = CreateLease(() => disposeCount++);

        Assert.Throws<InvalidOperationException>(() => FrameDrawPlanBuilder.Build(
            viewport,
            new[]
            {
                new TilePlacement(firstTile, 0),
                new TilePlacement(secondTile, 0),
            },
            tile => tile == firstTile
                ? new TileAcquireResult<SkiaPreparedTile>(TileLoadOutcome.Ready, firstLease)
                : throw new InvalidOperationException("injected TryAcquire failure"),
            new SkiaTileRenderer(),
            new SizeD(100, 100),
            new PhysicalPoint(0, 0)));

        Assert.Equal(1, disposeCount);
    }

    [Fact]
    public void PlanBuilderFailureInjectionCoversGroupingDictionaryAndConstructor()
    {
        var viewport = TestViewport();
        var tile = new TileId(0, 0, 0);

        var groupDispose = 0;
        var groupLease = CreateLease(() => groupDispose++);
        var groupingHooks = new FrameDrawPlanBuildHooks
        {
            GroupPlacements = YieldOneGroupThenThrow,
        };
        Assert.Throws<InvalidOperationException>(() => FrameDrawPlanBuilder.Build(
            viewport,
            new[]
            {
                new TilePlacement(tile, 0),
                new TilePlacement(new TileId(1, 0, 0), 0),
            },
            _ => new TileAcquireResult<SkiaPreparedTile>(TileLoadOutcome.Ready, groupLease),
            new SkiaTileRenderer(),
            new SizeD(100, 100),
            new PhysicalPoint(0, 0),
            groupingHooks));
        Assert.Equal(1, groupDispose);

        var dictionaryDispose = 0;
        var dictionaryLease = CreateLease(() => dictionaryDispose++);
        var dictionaryHooks = new FrameDrawPlanBuildHooks
        {
            BeforeDictionaryAdd = (_, _) => throw new InvalidOperationException("injected dictionary failure"),
        };
        Assert.Throws<InvalidOperationException>(() => FrameDrawPlanBuilder.Build(
            viewport,
            new[] { new TilePlacement(tile, 0) },
            _ => new TileAcquireResult<SkiaPreparedTile>(TileLoadOutcome.Ready, dictionaryLease),
            new SkiaTileRenderer(),
            new SizeD(100, 100),
            new PhysicalPoint(0, 0),
            dictionaryHooks));
        Assert.Equal(1, dictionaryDispose);

        var constructorDispose = 0;
        var constructorLease = CreateLease(() => constructorDispose++);
        var constructorHooks = new FrameDrawPlanBuildHooks
        {
            CreateOperation = (_, _, _, _, _, _) =>
                throw new InvalidOperationException("injected operation constructor failure"),
        };
        Assert.Throws<InvalidOperationException>(() => FrameDrawPlanBuilder.Build(
            viewport,
            new[] { new TilePlacement(tile, 0) },
            _ => new TileAcquireResult<SkiaPreparedTile>(TileLoadOutcome.Ready, constructorLease),
            new SkiaTileRenderer(),
            new SizeD(100, 100),
            new PhysicalPoint(0, 0),
            constructorHooks));
        Assert.Equal(1, constructorDispose);

        static IEnumerable<IGrouping<TileId, TilePlacement>> YieldOneGroupThenThrow(
            IReadOnlyList<TilePlacement> placements)
        {
            yield return new[] { placements[0] }
                .GroupBy(static placement => placement.Tile)
                .Single();
            throw new InvalidOperationException("injected grouping enumeration failure");
        }
    }

    [Fact]
    public void CustomFailureTransfersOwnershipBeforeDispose()
    {
        var failedDispose = 0;
        var failedLease = CreateLease(() => failedDispose++);
        var failedOperation = new FrameDrawOperation(
            TestViewport(),
            new[] { new FrameDrawItem(new TilePlacement(new TileId(0, 0, 0), 0), failedLease) },
            new[] { failedLease });
        var fallbackCalls = 0;
        Assert.Throws<InvalidOperationException>(() => FrameDrawOwnership.Transfer(
            failedOperation,
            _ => throw new InvalidOperationException("injected Custom failure"),
            () => fallbackCalls++));
        Assert.Equal(1, failedDispose);
        Assert.Equal(0, fallbackCalls);

        var successDispose = 0;
        var successLease = CreateLease(() => successDispose++);
        var successOperation = new FrameDrawOperation(
            TestViewport(),
            new[] { new FrameDrawItem(new TilePlacement(new TileId(0, 0, 0), 0), successLease) },
            new[] { successLease });
        FrameDrawOwnership.Transfer(successOperation, _ => { }, () => fallbackCalls++);
        Assert.Equal(0, fallbackCalls);
        successOperation.Dispose();
        Assert.Equal(1, successDispose);
    }

    [Fact]
    public void OperationDisposalSwallowsNonFatalAndPropagatesFatal()
    {
        var viewport = TestViewport();
        var nonFatal = CreateLease(() => throw new InvalidOperationException("nonfatal"));
        var nonFatalOperation = new FrameDrawOperation(
            viewport,
            new[] { new FrameDrawItem(new TilePlacement(new TileId(0, 0, 0), 0), nonFatal) },
            new[] { nonFatal });
        nonFatalOperation.Dispose();

        var fatal = CreateLease(() => throw new BadImageFormatException("fatal"));
        var fatalOperation = new FrameDrawOperation(
            viewport,
            new[] { new FrameDrawItem(new TilePlacement(new TileId(0, 0, 0), 0), fatal) },
            new[] { fatal });
        Assert.Throws<BadImageFormatException>(() => fatalOperation.Dispose());
    }

    private static CompiledStyle CreateStyle() => StyleCompiler.Compile(
        """
        {
          "version": 8,
          "sources": {
            "source": { "type": "vector", "tiles": ["https://example.com/{z}/{x}/{y}.pbf"] }
          },
          "layers": []
        }
        """);

    private static ViewportSnapshot TestViewport() => new(
        new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(100, 100), 1));

    private static TileLoadCoordinatorOptions ReadyTestOptions()
    {
        var options = new TileLoadCoordinatorOptions(
            maxConcurrentFetches: 1,
            maxConcurrentDecodePrepares: 1,
            workerCount: 1);
        options.Decoder = static _ => new DecodedVectorTile([]);
        return options;
    }

    private static PreparedTileLease<SkiaPreparedTile> CreateLease(Action release)
    {
        var key = new PreparedTileKey(
            "source",
            new TileId(0, 0, 0),
            new TileContentRevision(1),
            1,
            RenderBackendKind.Skia);
        return new PreparedTileLease<SkiaPreparedTile>(
            key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(null!, static () => { }),
            _ => release());
    }

    private static void EnsureAvaloniaHeadless()
    {
        if (Application.Current is not null)
        {
            return;
        }

        AppBuilder.Configure<Application>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
    }

    private sealed class FakeSource : IMvtTileSource, IAsyncDisposable
    {
        private readonly bool _returnData;

        public FakeSource(TilePyramidSpec? pyramid = null, bool returnData = false)
        {
            _returnData = returnData;
            Descriptor = new MvtTileSourceDescriptor(
                "source",
                pyramid ?? new TilePyramidSpec(0, 4, wrapX: true));
        }

        public MvtTileSourceDescriptor Descriptor { get; }
        public bool Disposed { get; private set; }

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            new(_returnData
                ? MvtFetchResult.FromData(tile, new byte[] { 1 })
                : MvtFetchResult.FromNoData(tile, NoDataReason.Empty));

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SlowThrowingSource : IMvtTileSource, IAsyncDisposable
    {
        public SlowThrowingSource()
        {
            Descriptor = new MvtTileSourceDescriptor(
                "slow-source",
                new TilePyramidSpec(0, 4, wrapX: true));
        }

        public MvtTileSourceDescriptor Descriptor { get; }
        public TaskCompletionSource<bool> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }

        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Started.TrySetResult(true);
            await Task.Delay(75).ConfigureAwait(false);
            Completed.TrySetResult(true);
            throw new InvalidOperationException("injected source failure after shutdown");
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingDataSource : IMvtTileSource
    {
        public BlockingDataSource(string id)
        {
            Descriptor = new MvtTileSourceDescriptor(
                id,
                new TilePyramidSpec(0, 0, wrapX: false));
        }

        public MvtTileSourceDescriptor Descriptor { get; }
        public TaskCompletionSource<bool> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult(true);
            await Release.Task.ConfigureAwait(false);
            Completed.TrySetResult(true);
            return MvtFetchResult.FromData(tile, new byte[] { 1 });
        }
    }

    private static async Task WaitForReadyMonitorDrain(MapController controller)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (controller.PendingReadyMonitorCount == 0)
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Equal(0, controller.PendingReadyMonitorCount);
    }
}
