using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class MapSessionTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task BackgroundFrameIsAvailableWhileSourceIsPending()
    {
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes("""
            {"version":8,"sources":{"source":{"type":"vector","tiles":["x"]}},
            "layers":[{"id":"bg","type":"background","paint":{"background-color":"#00ff00"}},
            {"id":"land","type":"fill","source":"source","source-layer":"land"}]}
            """), new StyleBaseLocation("base"));
        var source = new BlockingSource();
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.SetStyle(context.Style);
        session.SetSource(source);
        session.Start();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var frame = session.TryAcquireFrame();
        Assert.NotNull(frame);
        Assert.Empty(frame!.OriginsForTesting);
        using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
        surface.Canvas.Clear(SkiaSharp.SKColors.Transparent);
        frame.Render(surface);
        using var image = surface.OwnedSurface!.Snapshot();
        using var pixels = SkiaSharp.SKBitmap.FromImage(image);
        Assert.Equal(SkiaSharp.SKColors.Lime, pixels.GetPixel(image.Width / 2, image.Height / 2));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_CameraAndViewportChangeRetainPreparedResidentAndPublishNewFrame()
    {
        const string json =
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"labels\",\"type\":\"symbol\",\"source\":\"source\",\"source-layer\":\"land\",\"layout\":{\"text-field\":\"{name}\",\"text-font\":[\"A\"],\"text-size\":12}}]}";
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("p9-4b"));
        var preparationDiagnostics = new SymbolPreparationDiagnostics();
        await using var session = new MapSession(Viewport());
        var bridge = (IMapSessionDiagnosticsBridge)session;
        bridge.SetRuntimeFactory((runtimeBinding, invalidate) =>
            new SymbolPreparationRuntime(
                runtimeBinding.Context,
                runtimeBinding.AssetResolver,
                GlyphBitmapLayout.Create(runtimeBinding.GlyphPaddingX, runtimeBinding.GlyphPaddingY),
                invalidate,
                testHooks: new SymbolPreparationRuntimeTestHooks
                {
                    PreparationDiagnostics = preparationDiagnostics,
                }));
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        session.SetSource(new HeadlessRenderTests.DataSource());
        session.Start();

        var firstHandle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(session.CurrentHandleForTesting);
        foreach (var tile in session.TargetPlacementsForTesting.Select(static item => item.Tile).Distinct())
        {
            Assert.Equal(TileLoadOutcomeKind.Ready, (await firstHandle.WaitForOutcomeAsync(tile)).Kind);
        }

        var coordinator = Assert.IsType<TileLoadCoordinator<SkiaPreparedTile>>(bridge.CoordinatorObject);
        var observedTile = session.TargetPlacementsForTesting
            .Select(static item => item.Tile)
            .Distinct()
            .First();
        var firstAcquire = firstHandle.TryAcquire(observedTile);
        Assert.True(firstAcquire.IsReady);
        Assert.NotNull(firstAcquire.Lease);
        using var firstLease = firstAcquire.Lease!;
        using var firstPin = firstLease.AcquireDrawPin();
        var firstRaw = firstPin.Raw;
        var beforeCoordinator = coordinator.CaptureWorkDiagnostics(firstHandle);
        Assert.NotNull(beforeCoordinator);
        var beforePreparation = preparationDiagnostics.GetSnapshot();
        Assert.True(beforePreparation.BuildStarts > 0);
        Assert.True(beforePreparation.LinePrepares > 0);
        var beforeSubmission = session.SubmissionRevision;
        var beforeTarget = session.TargetPlacementsForTesting.ToArray();
        var nextCamera = new CameraState(
            session.Viewport.Camera.CenterWorld,
            session.Viewport.Camera.Zoom,
            session.Viewport.Camera.BearingDegrees + 15,
            session.Viewport.Camera.PaddingLogical);

        session.SetCamera(nextCamera);
        var secondHandle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(session.CurrentHandleForTesting);
        foreach (var tile in session.TargetPlacementsForTesting.Select(static item => item.Tile).Distinct())
        {
            Assert.Equal(TileLoadOutcomeKind.Ready, (await secondHandle.WaitForOutcomeAsync(tile)).Kind);
        }

        var secondAcquire = secondHandle.TryAcquire(observedTile);
        Assert.True(secondAcquire.IsReady);
        Assert.NotNull(secondAcquire.Lease);
        using var secondLease = secondAcquire.Lease!;
        using var secondPin = secondLease.AcquireDrawPin();
        Assert.Same(firstRaw, secondPin.Raw);
        Assert.Same(firstRaw.PreparedSymbols, secondPin.Raw.PreparedSymbols);

        var afterCoordinator = coordinator.CaptureWorkDiagnostics(secondHandle);
        Assert.NotNull(afterCoordinator);
        var afterPreparation = preparationDiagnostics.GetSnapshot();
        Assert.Equal(beforeTarget, session.TargetPlacementsForTesting);
        Assert.Equal(nextCamera, session.Viewport.Camera);
        Assert.Equal(beforePreparation.BuildStarts, afterPreparation.BuildStarts);
        Assert.Equal(beforePreparation.PointPrepares, afterPreparation.PointPrepares);
        Assert.Equal(beforePreparation.LinePrepares, afterPreparation.LinePrepares);
        Assert.Equal(beforePreparation.Publishes, afterPreparation.Publishes);
        Assert.Equal(beforeCoordinator.FetchStartCount, afterCoordinator.FetchStartCount);
        Assert.Equal(beforeCoordinator.DecodeStartCount, afterCoordinator.DecodeStartCount);
        Assert.Equal(beforeCoordinator.PrepareStartCount, afterCoordinator.PrepareStartCount);
        Assert.True(afterCoordinator.ReadyCurrentReuseCount >= beforeCoordinator.ReadyCurrentReuseCount + 1);
        Assert.True(session.SubmissionRevision > beforeSubmission);

        using var frame = session.TryAcquireFrame();
        Assert.NotNull(frame);
        Assert.Equal(nextCamera, frame!.Viewport.Camera);

        var nextMetrics = new ViewportMetrics(session.Viewport.Metrics.LogicalSize, 2);
        var beforeMetricPreparation = preparationDiagnostics.GetSnapshot();
        var beforeMetricCoordinator = coordinator.CaptureWorkDiagnostics(secondHandle);
        session.SetViewportMetrics(nextMetrics);
        var thirdHandle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(session.CurrentHandleForTesting);
        foreach (var tile in session.TargetPlacementsForTesting.Select(static item => item.Tile).Distinct())
        {
            Assert.Equal(TileLoadOutcomeKind.Ready, (await thirdHandle.WaitForOutcomeAsync(tile)).Kind);
        }

        var thirdAcquire = thirdHandle.TryAcquire(observedTile);
        Assert.True(thirdAcquire.IsReady);
        Assert.NotNull(thirdAcquire.Lease);
        using var thirdLease = thirdAcquire.Lease!;
        using var thirdPin = thirdLease.AcquireDrawPin();
        Assert.Same(firstRaw, thirdPin.Raw);
        Assert.Same(firstRaw.PreparedSymbols, thirdPin.Raw.PreparedSymbols);

        var afterMetricCoordinator = coordinator.CaptureWorkDiagnostics(thirdHandle);
        Assert.NotNull(afterMetricCoordinator);
        var afterMetricPreparation = preparationDiagnostics.GetSnapshot();
        Assert.Equal(beforeMetricPreparation.BuildStarts, afterMetricPreparation.BuildStarts);
        Assert.Equal(beforeMetricPreparation.PointPrepares, afterMetricPreparation.PointPrepares);
        Assert.Equal(beforeMetricPreparation.LinePrepares, afterMetricPreparation.LinePrepares);
        Assert.Equal(beforeMetricPreparation.Publishes, afterMetricPreparation.Publishes);
        Assert.Equal(beforeMetricCoordinator!.FetchStartCount, afterMetricCoordinator.FetchStartCount);
        Assert.Equal(beforeMetricCoordinator.DecodeStartCount, afterMetricCoordinator.DecodeStartCount);
        Assert.Equal(beforeMetricCoordinator.PrepareStartCount, afterMetricCoordinator.PrepareStartCount);
        Assert.True(afterMetricCoordinator.ReadyCurrentReuseCount >= beforeMetricCoordinator.ReadyCurrentReuseCount + 1);
        using var metricFrame = session.TryAcquireFrame();
        Assert.NotNull(metricFrame);
        Assert.Equal(nextMetrics, metricFrame!.Viewport.Metrics);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P94c_A9_MapSessionRuntimeFactoryInjectsFrameDiagnosticsForOneAcquire()
    {
        const string json =
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"labels\",\"type\":\"symbol\",\"source\":\"source\",\"source-layer\":\"land\",\"layout\":{\"text-field\":\"{name}\",\"text-font\":[\"A\"],\"text-size\":12}}]}";
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("p9-4c"));
        var diagnostics = new LabelFrameDiagnostics();
        await using var session = new MapSession(Viewport());
        var bridge = (IMapSessionDiagnosticsBridge)session;
        bridge.SetRuntimeFactory((runtimeBinding, invalidate) =>
            new SymbolPreparationRuntime(
                runtimeBinding.Context,
                runtimeBinding.AssetResolver,
                GlyphBitmapLayout.Create(runtimeBinding.GlyphPaddingX, runtimeBinding.GlyphPaddingY),
                invalidate,
                testHooks: new SymbolPreparationRuntimeTestHooks
                {
                    FrameDiagnostics = diagnostics,
                    EnsureRangeRequested = static (_, _) => GlyphEnsureResult.Accepted,
                    TryGetGlyph = static (_, codePoint) => new GlyphRecord(
                        (uint)codePoint,
                        new byte[64],
                        8,
                        8,
                        8,
                        8,
                        0,
                        8,
                        8),
                }));
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        session.SetSource(new HeadlessRenderTests.DataSource());
        session.Start();

        var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(session.CurrentHandleForTesting);
        foreach (var tile in session.TargetPlacementsForTesting.Select(static item => item.Tile).Distinct())
        {
            Assert.Equal(TileLoadOutcomeKind.Ready, (await handle.WaitForOutcomeAsync(tile)).Kind);
        }

        using var frame = session.TryAcquireFrame();
        Assert.NotNull(frame);
        Assert.Same(handle, session.CurrentHandleForTesting);
        var plan = Assert.IsType<ResolvedLabelFramePlan<SkiaPreparedTile>>(
            typeof(MapFrame).GetField(
                "_labelPlan",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(frame));
        var snapshot = diagnostics.GetSnapshot();
        Assert.Equal(1, snapshot.CandidatePasses);
        Assert.Equal(1, snapshot.CollisionPasses);
        Assert.Equal(plan.Placements.Count, snapshot.CollisionWinners);
        Assert.Equal(
            snapshot.PointCandidates + snapshot.LineCandidates,
            snapshot.CollisionEvaluations);
        Assert.True(snapshot.CollisionEvaluations >= snapshot.CollisionWinners);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_GlyphAndSpriteAssetInvalidationNotifiesFrameWithoutResubmittingCoverage()
    {
        const string json =
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"sprite\",\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"labels\",\"type\":\"symbol\",\"source\":\"source\",\"source-layer\":\"land\",\"layout\":{\"text-field\":\"{name}\",\"text-font\":[\"A\"],\"text-size\":12,\"icon-image\":\"marker\",\"icon-optional\":true}}]}";
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("p9-4b"));
        var preparationDiagnostics = new SymbolPreparationDiagnostics();
        Action? invalidate = null;
        await using var session = new MapSession(Viewport());
        var bridge = (IMapSessionDiagnosticsBridge)session;
        bridge.SetRuntimeFactory((runtimeBinding, callback) =>
        {
            invalidate = callback;
            return new SymbolPreparationRuntime(
                runtimeBinding.Context,
                runtimeBinding.AssetResolver,
                GlyphBitmapLayout.Create(runtimeBinding.GlyphPaddingX, runtimeBinding.GlyphPaddingY),
                callback,
                testHooks: new SymbolPreparationRuntimeTestHooks
                {
                    PreparationDiagnostics = preparationDiagnostics,
                    EnsureRangeRequested = static (_, _) => GlyphEnsureResult.AlreadyTracked,
                    TryGetGlyph = static (_, codePoint) => new GlyphRecord(
                        (uint)codePoint,
                        new byte[64],
                        8,
                        8,
                        8,
                        8,
                        0,
                        8,
                        8),
                    EnsureAtlasRequested = ratio => SpriteEnsureResult.AlreadyTracked(new SpriteAtlasIdentity(
                        runtimeBinding.AssetResolver,
                        runtimeBinding.Context.Base,
                        runtimeBinding.Context.Style.Sprite!,
                        ratio)),
                    TryGetSprite = (ratio, name) => ratio == SpritePixelRatio.OneX
                        ? new SpriteImageSlice(name, ratio, 1, 1, 1, new byte[] { 255, 255, 255, 255 }, false)
                        : new SpriteImageSlice(name, ratio, 2, 2, 2, new byte[16], false),
                });
        });
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        session.SetSource(new HeadlessRenderTests.DataSource());
        var readyMonitorDisposals = session.ReadyMonitorCancellationDisposeCountForTesting;
        session.Start();

        var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(session.CurrentHandleForTesting);
        foreach (var tile in session.TargetPlacementsForTesting.Select(static item => item.Tile).Distinct())
        {
            Assert.Equal(TileLoadOutcomeKind.Ready, (await handle.WaitForOutcomeAsync(tile)).Kind);
        }

        // Tile outcomes can be ready before the monitor delivers startup invalidations.
        await WaitForAsync(() => session.ReadyMonitorCancellationDisposeCountForTesting > readyMonitorDisposals,
            "startup tile invalidations to finish");

        var coordinator = Assert.IsType<TileLoadCoordinator<SkiaPreparedTile>>(bridge.CoordinatorObject);
        var before = coordinator.CaptureWorkDiagnostics(handle);
        Assert.NotNull(before);
        var beforePreparation = preparationDiagnostics.GetSnapshot();
        Assert.True(beforePreparation.BuildStarts > 0);
        Assert.True(beforePreparation.LinePrepares > 0);
        Assert.True(beforePreparation.Publishes > 0);
        var beforeGeneration = session.Generation;
        var beforeSubmission = session.SubmissionRevision;
        var beforeHandle = session.CurrentHandleForTesting;
        var observedTile = session.TargetPlacementsForTesting
            .Select(static item => item.Tile)
            .Distinct()
            .First();
        var beforeAcquire = handle.TryAcquire(observedTile);
        Assert.True(beforeAcquire.IsReady);
        Assert.NotNull(beforeAcquire.Lease);
        using var beforeLease = beforeAcquire.Lease!;
        using var beforePin = beforeLease.AcquireDrawPin();
        var beforeRaw = beforePin.Raw;
        Assert.NotNull(beforeRaw.PreparedSymbols);
        var invalidations = 0;
        var invalidationFrames = new System.Collections.Concurrent.ConcurrentQueue<
            (MapFrame Frame, MapFrameInvalidatedEventArgs Args)>();
        var invalidationError = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<MapFrameInvalidatedEventArgs>? invalidationHandler = null;
        invalidationHandler = (_, args) =>
        {
            try
            {
                var frame = session.TryAcquireFrame();
                if (frame is null)
                {
                    throw new InvalidOperationException("Frame invalidation did not yield a frame.");
                }

                invalidationFrames.Enqueue((frame, args));
            }
            catch (Exception exception)
            {
                invalidationError.TrySetResult(exception);
            }

            var count = Interlocked.Increment(ref invalidations);
            if (count >= 2) session.FrameInvalidated -= invalidationHandler;
        };
        session.FrameInvalidated += invalidationHandler;

        // GlyphAssetManager and SpriteAssetManager are both wired to this one
        // runtime invalidate entry. Two callbacks model glyph and sprite
        // readiness independently while exercising the same coverage owner.
        Assert.NotNull(invalidate);
        invalidate!();
        await WaitForAsync(
            () => invalidationFrames.Count >= 1 || invalidationError.Task.IsCompleted,
            "first invalidated frame");
        Assert.False(invalidationError.Task.IsCompleted);
        Assert.True(invalidationFrames.TryDequeue(out var firstInvalidation));
        using (firstInvalidation.Frame)
        {
            Assert.Equal(beforeGeneration, firstInvalidation.Frame.Generation);
            Assert.Equal(beforeSubmission, firstInvalidation.Frame.SubmissionRevision);
            Assert.Equal(beforeGeneration, firstInvalidation.Args.Generation);
            Assert.Equal(beforeSubmission, firstInvalidation.Args.SubmissionRevision);
            Assert.True(firstInvalidation.Frame.HasResolvedLabelPlanForTesting);
        }
        Assert.Same(beforeHandle, session.CurrentHandleForTesting);
        var firstReacquire = handle.TryAcquire(observedTile);
        Assert.True(firstReacquire.IsReady);
        Assert.NotNull(firstReacquire.Lease);
        using (firstReacquire.Lease!)
        using (var firstReacquirePin = firstReacquire.Lease!.AcquireDrawPin())
        {
            Assert.Same(beforeRaw, firstReacquirePin.Raw);
            Assert.Same(beforeRaw.PreparedSymbols, firstReacquirePin.Raw.PreparedSymbols);
        }

        invalidate!();
        await WaitForAsync(
            () => invalidationFrames.Count >= 1 || invalidationError.Task.IsCompleted,
            "second invalidated frame");
        Assert.False(invalidationError.Task.IsCompleted);
        Assert.True(invalidationFrames.TryDequeue(out var secondInvalidation));
        using (secondInvalidation.Frame)
        {
            Assert.Equal(beforeGeneration, secondInvalidation.Frame.Generation);
            Assert.Equal(beforeSubmission, secondInvalidation.Frame.SubmissionRevision);
            Assert.Equal(beforeGeneration, secondInvalidation.Args.Generation);
            Assert.Equal(beforeSubmission, secondInvalidation.Args.SubmissionRevision);
            Assert.True(secondInvalidation.Frame.HasResolvedLabelPlanForTesting);
        }
        Assert.Same(beforeHandle, session.CurrentHandleForTesting);
        var secondReacquire = handle.TryAcquire(observedTile);
        Assert.True(secondReacquire.IsReady);
        Assert.NotNull(secondReacquire.Lease);
        using (secondReacquire.Lease!)
        using (var secondReacquirePin = secondReacquire.Lease!.AcquireDrawPin())
        {
            Assert.Same(beforeRaw, secondReacquirePin.Raw);
            Assert.Same(beforeRaw.PreparedSymbols, secondReacquirePin.Raw.PreparedSymbols);
        }

        var after = coordinator.CaptureWorkDiagnostics(handle);
        Assert.NotNull(after);
        var afterPreparation = preparationDiagnostics.GetSnapshot();
        Assert.Same(beforeHandle, session.CurrentHandleForTesting);
        Assert.Equal(beforeGeneration, session.Generation);
        Assert.Equal(beforeSubmission, session.SubmissionRevision);
        Assert.Equal(before!.FetchStartCount, after!.FetchStartCount);
        Assert.Equal(before.DecodeStartCount, after.DecodeStartCount);
        Assert.Equal(before.PrepareStartCount, after.PrepareStartCount);
        Assert.Equal(before.ReadyCurrentReuseCount, after.ReadyCurrentReuseCount);
        Assert.Equal(before.InputDuplicateCollapseCount, after.InputDuplicateCollapseCount);
        Assert.Equal(before.QueuedJoinCount, after.QueuedJoinCount);
        Assert.Equal(before.InFlightJoinCount, after.InFlightJoinCount);
        Assert.Equal(before.DecodedReuseCount, after.DecodedReuseCount);
        Assert.Equal(before.RetiredProtectedCount, after.RetiredProtectedCount);
        Assert.Equal(before.SourceWorkCount, after.SourceWorkCount);
        Assert.Equal(before.PrepareWorkCount, after.PrepareWorkCount);
        Assert.Equal(before.ReadyCount, after.ReadyCount);
        Assert.Equal(before.ReadyCurrentCount, after.ReadyCurrentCount);
        Assert.Equal(before.LatestGeneration, after.LatestGeneration);
        Assert.Equal(before.CoordinatorState, after.CoordinatorState);
        Assert.Equal(beforePreparation.BuildStarts, afterPreparation.BuildStarts);
        Assert.Equal(beforePreparation.PointPrepares, afterPreparation.PointPrepares);
        Assert.Equal(beforePreparation.LinePrepares, afterPreparation.LinePrepares);
        Assert.Equal(beforePreparation.Publishes, afterPreparation.Publishes);
        Assert.Equal(2, Volatile.Read(ref invalidations));
    }

    [Fact]
    public async Task StartBeforeInputsIsRunningButHasNoFrame()
    {
        await using var session = new MapSession(Viewport());

        session.Start();

        Assert.True(session.IsRunning);
        Assert.Null(session.Source);
        Assert.Null(session.Style);
        Assert.Null(session.TryAcquireFrame());
    }

    [Fact]
    public async Task RendererInjectionPreservesIdentityAndFrameEventPayloadIsImmutable()
    {
        var renderer = new SkiaTileRenderer();
        await using var session = new MapSession(Viewport(), renderer);
        Assert.Same(renderer, session.Renderer);

        var args = new MapFrameInvalidatedEventArgs(4, 7);
        Assert.Equal(4, args.Generation);
        Assert.Equal(7, args.SubmissionRevision);
        Assert.DoesNotContain(args.GetType().GetProperties(), property =>
            property.PropertyType == typeof(Exception)
            || property.PropertyType.Name.Contains("Lease", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DisposeIsIdempotentAndPublicMethodsRejectLaterCalls()
    {
        var session = new MapSession(Viewport());
        var first = session.DisposeAsync().AsTask();
        var second = session.DisposeAsync().AsTask();
        await Task.WhenAll(first, second);

        Assert.Throws<ObjectDisposedException>(() => session.Start());
        Assert.Throws<ObjectDisposedException>(() => session.Stop());
        Assert.Throws<ObjectDisposedException>(() => session.Refresh());
        Assert.Throws<ObjectDisposedException>(() => session.TryAcquireFrame());
    }

    [Fact]
    public async Task StopAllowsRestartAndDoesNotDisposeCallerViewport()
    {
        var viewport = Viewport();
        await using var session = new MapSession(viewport);
        session.Start();
        var firstGeneration = session.Generation;
        session.Stop();
        Assert.False(session.IsRunning);
        session.Start();
        Assert.True(session.IsRunning);
        Assert.True(session.Generation > firstGeneration);
        Assert.Same(viewport, session.Viewport);
    }

    [Fact]
    public async Task SameSourceAndStyleAreNoOpWithoutASecondSubmission()
    {
        var source = new EmptySource();
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();

        var generation = session.Generation;
        var revision = session.SubmissionRevision;
        session.SetSource(source);
        session.SetStyle(style);

        Assert.Equal(generation, session.Generation);
        Assert.Equal(revision, session.SubmissionRevision);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task TryAcquireFrameReturnsImmediatelyWhileTileIsPending()
    {
        var source = new BlockingSource();
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();

        var started = await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(started);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(session.TryAcquireFrame());
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(250));
        source.Release.TrySetResult(true);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DisposeWaitsForCoordinatorShutdownBeforeCompleting()
    {
        var source = new BlockingSource();
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        var session = new MapSession(Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var dispose = session.DisposeAsync().AsTask();
        Assert.False(dispose.IsCompleted);
        source.Release.TrySetResult(true);
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SubmissionRevisionOverflowLeavesStateUnchanged()
    {
        var source = new EmptySource();
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();

        var revisionField = typeof(MapSession).GetField(
            "_submissionRevision",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(revisionField);
        revisionField!.SetValue(session, long.MaxValue);
        Assert.Throws<OverflowException>(() => session.Refresh());
        Assert.Equal(long.MaxValue, session.SubmissionRevision);
    }

    [Fact]
    public async Task CounterOverflowTransactionsLeaveEverySessionFieldUnchanged()
    {
        var source = new EmptySource();
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");

        async Task AssertUnchanged(
            Action<MapSession> seed,
            Action<MapSession> operation,
            bool generationOverflow,
            bool revisionOverflow)
        {
            await using var session = new MapSession(Viewport());
            seed(session);
            SetPrivate(session, "_generation", generationOverflow ? long.MaxValue : 11L);
            SetPrivate(session, "_submissionRevision", revisionOverflow ? long.MaxValue : 17L);
            var before = Snapshot(session);

            Assert.Throws<OverflowException>(() => operation(session));

            var after = Snapshot(session);
            Assert.Equal(before, after);
        }

        await AssertUnchanged(
            session =>
            {
                session.SetSource(source);
                session.SetStyle(style);
            },
            static session => session.Start(),
            generationOverflow: true,
            revisionOverflow: true);

        await AssertUnchanged(
            session => session.SetSource(source),
            session => session.SetSource(new EmptySource()),
            generationOverflow: true,
            revisionOverflow: false);

        await AssertUnchanged(
            session => session.SetStyle(style),
            session => session.SetStyle(StyleCompiler.Compile(
                "{\"version\":8,\"sources\":{},\"layers\":[]}")),
            generationOverflow: true,
            revisionOverflow: false);

        await AssertUnchanged(
            static session => { },
            session => session.SetRuntimeBinding(new StyleRuntimeBinding(
                StyleDocumentContext.Load(
                    "{\"version\":8,\"sources\":{},\"layers\":[]}"u8,
                    new StyleBaseLocation("base")),
                new NoopResolver())),
            generationOverflow: true,
            revisionOverflow: false);

        await AssertUnchanged(
            session =>
            {
                session.SetSource(source);
                session.SetStyle(style);
                SetPrivate(session, "_running", true);
            },
            session => session.SetCamera(new CameraState(
                session.Viewport.Camera.CenterWorld,
                3,
                session.Viewport.Camera.BearingDegrees,
                session.Viewport.Camera.PaddingLogical)),
            generationOverflow: false,
            revisionOverflow: true);

        await AssertUnchanged(
            session =>
            {
                session.SetSource(source);
                session.SetStyle(style);
                SetPrivate(session, "_running", true);
            },
            session => session.SetViewportMetrics(new ViewportMetrics(
                session.Viewport.Metrics.LogicalSize,
                2)),
            generationOverflow: false,
            revisionOverflow: true);

        await AssertUnchanged(
            session =>
            {
                session.SetSource(source);
                session.SetStyle(style);
                SetPrivate(session, "_running", true);
            },
            static session => session.Refresh(),
            generationOverflow: false,
            revisionOverflow: true);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task StopAtMaxGenerationRetiresAllOwnedWorkWithoutIncrementing()
    {
        var source = new EmptySource();
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();
        SetPrivate(session, "_generation", long.MaxValue);
        SetPrivate(session, "_submissionRevision", long.MaxValue);

        var bridge = (IMapSessionDiagnosticsBridge)session;
        Assert.NotNull(bridge.CurrentHandleObject);
        Assert.NotNull(bridge.CoordinatorObject);
        session.Stop();

        Assert.False(session.IsRunning);
        Assert.Equal(long.MaxValue, session.Generation);
        Assert.Equal(long.MaxValue, session.SubmissionRevision);
        Assert.Null(bridge.CurrentHandleObject);
        Assert.Null(bridge.CoordinatorObject);
        var shutdowns = bridge.ShutdownTasks;
        if (shutdowns.Count > 0)
        {
            await Task.WhenAll(shutdowns).WaitAsync(TimeSpan.FromSeconds(5));
        }

        session.Stop();
        Assert.False(session.IsRunning);
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RetiredRuntimeCallbackCannotInvalidateTheNewSourceGeneration()
    {
        var callbacks = new List<Action>();
        var styleContext = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{},\"layers\":[]}"u8,
            new StyleBaseLocation("base"));
        var binding = new StyleRuntimeBinding(styleContext, new NoopResolver());
        var captureReached = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCapture = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var barrierUsed = 0;
        var normalCleanupCount = 0;
        var ledger = new List<NotificationObservation>();
        var ledgerGate = new object();
        var observationSequence = 0L;
        var postReleaseObservation = new TaskCompletionSource<NotificationObservation>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        long releaseBoundarySequence = -1;
        NotificationObservation currentObservation = default;
        long currentGeneration = 0;
        long currentRevision = 0;
        var oldSource = new ReadySource();
        var newSource = new ReadySource();
        await using var session = new MapSession(Viewport());
        var bridge = (IMapSessionDiagnosticsBridge)session;
        session.ReadyMonitorBeforeCaptureForTesting = () =>
        {
            if (Interlocked.Exchange(ref barrierUsed, 1) != 0) return;
            captureReached.TrySetResult(true);
            releaseCapture.Task.GetAwaiter().GetResult();
        };
        session.FrameInvalidated += (_, args) =>
        {
            lock (ledgerGate)
            {
                var observation = new NotificationObservation(
                    ++observationSequence,
                    args.Generation,
                    args.SubmissionRevision);
                ledger.Add(observation);
                if (releaseBoundarySequence >= 0
                    && observation.Sequence > releaseBoundarySequence)
                {
                    postReleaseObservation.TrySetResult(observation);
                }
            }
        };

        try
        {
            try
            {
                bridge.SetRuntimeFactory((runtimeBinding, invalidate) =>
                {
                    callbacks.Add(invalidate);
                    return new SymbolPreparationRuntime(
                        runtimeBinding.Context,
                        runtimeBinding.AssetResolver,
                        GlyphBitmapLayout.Create(runtimeBinding.GlyphPaddingX, runtimeBinding.GlyphPaddingY),
                        invalidate);
                });

                session.SetRuntimeBinding(binding);
                session.SetSource(oldSource);
                session.Start();
                await oldSource.FirstFetch.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await captureReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, Volatile.Read(ref barrierUsed));
                Assert.True(oldSource.FetchCount > 0);
                Assert.False(releaseCapture.Task.IsCompleted);

                int baselineCount;
                long baselineSequence;
                lock (ledgerGate)
                {
                    baselineCount = ledger.Count;
                    baselineSequence = observationSequence;
                }

                Assert.True(callbacks.Count >= 2);
                var oldCallback = callbacks[^1];
                var oldRuntime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);

                session.SetSource(newSource);
                Assert.True(callbacks.Count >= 3);
                var newCallback = callbacks[^1];
                var newRuntime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);
                Assert.NotSame(oldRuntime, newRuntime);
                Assert.NotSame(oldCallback, newCallback);

                await oldRuntime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(oldRuntime.ExternalRetirementCompletion.IsCompleted);
                Assert.False(releaseCapture.Task.IsCompleted);

                lock (ledgerGate) Assert.Equal(baselineCount, ledger.Count);
                oldCallback();
                lock (ledgerGate) Assert.Equal(baselineCount, ledger.Count);

                Assert.False(releaseCapture.Task.IsCompleted);
                currentGeneration = session.Generation;
                currentRevision = session.SubmissionRevision;
                newCallback();

                lock (ledgerGate)
                {
                    Assert.Equal(baselineCount + 1, ledger.Count);
                    currentObservation = ledger[^1];
                }

                Assert.Equal(baselineSequence + 1, currentObservation.Sequence);
                Assert.Equal(currentGeneration, currentObservation.Generation);
                Assert.Equal(currentRevision, currentObservation.SubmissionRevision);
            }
            finally
            {
                Interlocked.Increment(ref normalCleanupCount);
                lock (ledgerGate)
                {
                    releaseBoundarySequence = observationSequence;
                    releaseCapture.TrySetResult(true);
                }
                session.ReadyMonitorBeforeCaptureForTesting = null;
            }

            Assert.Equal(1, Volatile.Read(ref normalCleanupCount));
            Assert.True(releaseCapture.Task.IsCompleted);
            Assert.Null(session.ReadyMonitorBeforeCaptureForTesting);
            var postRelease = await postReleaseObservation.Task.WaitAsync(TimeSpan.FromSeconds(5));
            long observedReleaseBoundary;
            lock (ledgerGate) observedReleaseBoundary = releaseBoundarySequence;
            Assert.True(observedReleaseBoundary >= 0);
            Assert.True(postRelease.Sequence > observedReleaseBoundary);
            Assert.True(postRelease.Sequence > currentObservation.Sequence);
            Assert.Equal(currentGeneration, postRelease.Generation);
            Assert.Equal(currentRevision, postRelease.SubmissionRevision);
            await newSource.FirstFetch.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(newSource.FetchCount > 0);
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, session.ActiveTargetCancellationCountForTesting);
            Assert.Equal(0, session.RawShutdownTaskCountForTesting);
        }
        finally
        {
            releaseCapture.TrySetResult(true);
            session.ReadyMonitorBeforeCaptureForTesting = null;
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task OldReadyMonitorCannotNotifyAfterNewSubmissionLinearizes()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#ff0000\"}}]}");
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        var captureReached = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCapture = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var barrierUsed = 0;
        session.ReadyMonitorBeforeCaptureForTesting = () =>
        {
            if (Interlocked.Exchange(ref barrierUsed, 1) != 0) return;
            captureReached.TrySetResult(true);
            releaseCapture.Task.GetAwaiter().GetResult();
        };
        var notifications = new List<MapFrameInvalidatedEventArgs>();
        var notificationsGate = new object();
        session.FrameInvalidated += (_, args) =>
        {
            lock (notificationsGate) notifications.Add(args);
        };
        session.SetSource(new HeadlessRenderTests.DataSource());
        session.SetStyle(style);
        session.Start();

        await captureReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var oldRevision = session.SubmissionRevision;
        var oldHandle = session.CurrentHandleForTesting;
        Assert.NotNull(oldHandle);
        var newNotification = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameInvalidated += (_, args) =>
        {
            if (args.SubmissionRevision > oldRevision) newNotification.TrySetResult(true);
        };
        session.SetCamera(new CameraState(
            session.Viewport.Camera.CenterWorld,
            session.Viewport.Camera.Zoom + 1,
            session.Viewport.Camera.BearingDegrees,
            session.Viewport.Camera.PaddingLogical));
        var newRevision = session.SubmissionRevision;
        var newHandle = session.CurrentHandleForTesting;
        Assert.True(newRevision > oldRevision);
        Assert.NotSame(oldHandle, newHandle);
        foreach (var placement in session.PlacementsForTesting.DistinctBy(static item => item.Tile))
        {
            await newHandle!.WaitForOutcomeAsync(placement.Tile)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        releaseCapture.TrySetResult(true);
        session.ReadyMonitorBeforeCaptureForTesting = null;
        await newNotification.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        lock (notificationsGate)
        {
            Assert.DoesNotContain(
                notifications,
                args => args.SubmissionRevision == oldRevision);
            Assert.Contains(
                notifications,
                args => args.SubmissionRevision == newRevision);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReadyMonitorCancellationAndCompletionAreOwnedExactlyOnce()
    {
        await RunReadyMonitorOwnershipScenarioAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReadyMonitorOwnershipIsLinearizedForFiftyInProcessIterations()
    {
        for (var iteration = 0; iteration < 50; iteration++)
        {
            await RunReadyMonitorOwnershipScenarioAsync();
        }
    }

    private static async Task RunReadyMonitorOwnershipScenarioAsync()
    {
        var source = new BlockingSource();
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(Viewport());
        try
        {
            session.SetSource(source);
            session.SetStyle(style);
            session.Start();
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitForAsync(
                () => session.ActiveTargetCancellationCountForTesting == 1,
                "ready monitor target cancellation ownership");

            Assert.Equal(1, session.MonitorPumpCountForTesting);
            Assert.Equal(1, session.ActiveTargetCancellationCountForTesting);
            Assert.Equal(0, session.ReadyMonitorCancellationDisposeCountForTesting);
            Assert.Equal(0, session.ReadyMonitorCancellationCountForTesting);

            var first = session.DisposeAsync();
            var firstTask = first.AsTask();
            source.Release.TrySetResult(true);
            await firstTask.WaitAsync(TimeSpan.FromSeconds(5));

            var targetDisposeCountBeforeSecond =
                session.ReadyMonitorCancellationDisposeCountForTesting;
            var lifetimeDisposeCountBeforeSecond = session.MonitorLifetimeDisposeCountForTesting;
            var signalDisposeCountBeforeSecond = session.MonitorSignalDisposeCountForTesting;
            var second = session.DisposeAsync();
            var secondTask = second.AsTask();
            Assert.Same(firstTask, secondTask);
            await secondTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.InRange(session.ReadyMonitorCancellationCountForTesting, 0, 1);
            Assert.Equal(1, session.ReadyMonitorCancellationDisposeCountForTesting);
            Assert.Equal(0, session.ActiveTargetCancellationCountForTesting);
            Assert.Equal(0, session.RawShutdownTaskCountForTesting);
            Assert.Equal(1, session.MonitorLifetimeDisposeCountForTesting);
            Assert.Equal(1, session.MonitorSignalDisposeCountForTesting);
            Assert.True(session.MonitorLifetimeDisposedForTesting);
            Assert.True(session.MonitorSignalDisposedForTesting);
            Assert.Equal(
                targetDisposeCountBeforeSecond,
                session.ReadyMonitorCancellationDisposeCountForTesting);
            Assert.Equal(lifetimeDisposeCountBeforeSecond, session.MonitorLifetimeDisposeCountForTesting);
            Assert.Equal(signalDisposeCountBeforeSecond, session.MonitorSignalDisposeCountForTesting);
        }
        finally
        {
            source.Release.TrySetResult(true);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReadyMonitorRegenerationAndThrowingCallbacksStillShutdownCleanly()
    {
        await RunReadyMonitorRegenerationScenarioAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReadyMonitorRegenerationIsLinearizedForFiftyInProcessIterations()
    {
        for (var iteration = 0; iteration < 50; iteration++)
        {
            await RunReadyMonitorRegenerationScenarioAsync();
        }
    }

    private static async Task RunReadyMonitorRegenerationScenarioAsync()
    {
        var source = new BlockingSource();
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(Viewport());
        var callbackReached = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCount = 0;
        session.FrameInvalidated += (_, _) =>
        {
            Interlocked.Increment(ref callbackCount);
            callbackReached.TrySetResult(true);
            throw new InvalidOperationException("callback");
        };
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForAsync(
            () => session.ActiveTargetCancellationCountForTesting == 1,
            "the first ready monitor to own its target cancellation");
        Assert.Equal(0, session.ReadyMonitorCancellationCountForTesting);
        Assert.Equal(0, session.ReadyMonitorCancellationDisposeCountForTesting);

        session.Stop();
        await WaitForAsync(
            () => session.ReadyMonitorCancellationDisposeCountForTesting == 1
                && session.ActiveTargetCancellationCountForTesting == 0,
            "the stopped monitor target cancellation to be disposed");
        var stoppedCancellationCount = session.ReadyMonitorCancellationCountForTesting;
        Assert.InRange(stoppedCancellationCount, 0, 1);

        session.Start();
        await WaitForAsync(
            () => session.ActiveTargetCancellationCountForTesting == 1,
            "the regenerated ready monitor to own its target cancellation");
        source.Release.TrySetResult(true);
        await callbackReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForAsync(
            () => session.ActiveTargetCancellationCountForTesting == 0
                && session.ReadyMonitorCancellationDisposeCountForTesting == 2,
            "the regenerated monitor callback and target disposal to complete");
        Assert.Equal(stoppedCancellationCount, session.ReadyMonitorCancellationCountForTesting);
        Assert.Equal(1, Volatile.Read(ref callbackCount));

        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForAsync(
            () => session.RawShutdownTaskCountForTesting == 0,
            "all ready-monitor shutdown tasks to retire");
        Assert.Equal(stoppedCancellationCount, session.ReadyMonitorCancellationCountForTesting);
        Assert.Equal(2, session.ReadyMonitorCancellationDisposeCountForTesting);
        Assert.Equal(1, Volatile.Read(ref callbackCount));
        Assert.Equal(0, session.ActiveTargetCancellationCountForTesting);
        Assert.Equal(0, session.RawShutdownTaskCountForTesting);
        Assert.Equal(1, session.MonitorLifetimeDisposeCountForTesting);
        Assert.Equal(1, session.MonitorSignalDisposeCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ThousandsOfRapidSubmissionsKeepOnlyLatestTargetAndOneMonitorPump()
    {
        var source = new BlockingSource();
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var baseline = session.Viewport.Camera;
        for (var index = 1; index <= 1_000; index++)
        {
            session.SetCamera(new CameraState(
                new WorldXY(
                    baseline.CenterWorld.X + (index * 0.000_001),
                    baseline.CenterWorld.Y),
                baseline.Zoom,
                baseline.BearingDegrees,
                baseline.PaddingLogical));
        }

        Assert.Equal(1, session.MonitorPumpCountForTesting);
        Assert.Equal(1, session.MonitorCaptureRetentionCountForTesting);
        Assert.InRange(session.ActiveTargetCancellationCountForTesting, 0, 1);
        Assert.True(session.StablePlacementsForTesting.Count <= TileCoverage.MaxTileCount);
        Assert.True(session.TargetPlacementsForTesting.Count <= TileCoverage.MaxTileCount);
        Assert.True(session.SubmittedPlacementsForTesting.Count <= 2 * TileCoverage.MaxTileCount);

        source.Release.TrySetResult(true);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (session.ActiveTargetCancellationCountForTesting != 0
               && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(0, session.ActiveTargetCancellationCountForTesting);
        var shutdownDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (session.RawShutdownTaskCountForTesting != 0
               && DateTime.UtcNow < shutdownDeadline)
        {
            await Task.Delay(10);
        }
        Assert.Equal(0, session.RawShutdownTaskCountForTesting);
        Assert.Empty(((IMapSessionDiagnosticsBridge)session).ShutdownTasks);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CompletedShutdownTasksAreRemovedAndContinuationCanReenterOutsideGate()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(Viewport());
        session.SetSource(new EmptySource());
        session.SetStyle(style);
        session.Start();
        await WaitForEmptyPromotionAsync(session);

        var reentered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var once = 0;
        session.ShutdownContinuationBeforeGateForTesting = () =>
        {
            if (Interlocked.Exchange(ref once, 1) != 0) return;
            var refresh = Task.Run(session.Refresh);
            reentered.TrySetResult(refresh.Wait(TimeSpan.FromSeconds(1)));
        };
        session.SetSource(new EmptySource());

        Assert.True(await reentered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (session.RawShutdownTaskCountForTesting != 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        Assert.Equal(0, session.RawShutdownTaskCountForTesting);
        session.ShutdownContinuationBeforeGateForTesting = null;
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CompletedOldTargetCannotPromoteAfterNewSubmissionLinearizes()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        var source = new ZoomGateSource(blockedZoom: 4);
        await using var session = new MapSession(Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();
        await WaitForPromotionAsync(session, 2);

        var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var once = 0;
        session.ReadyMonitorBeforePromotionForTesting = () =>
        {
            if (Interlocked.Exchange(ref once, 1) != 0) return;
            reached.TrySetResult(true);
            release.Task.GetAwaiter().GetResult();
        };
        var observed = new List<long>();
        session.FrameInvalidated += (_, args) => { lock (observed) observed.Add(args.SubmissionRevision); };

        var camera = session.Viewport.Camera;
        session.SetCamera(new CameraState(camera.CenterWorld, 4, camera.BearingDegrees, camera.PaddingLogical));
        var oldRevision = session.SubmissionRevision;
        await source.BlockedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        source.ReleaseBlocked.TrySetResult(true);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lock (observed) observed.Clear();

        session.SetCamera(new CameraState(camera.CenterWorld, 3, camera.BearingDegrees, camera.PaddingLogical));
        var newRevision = session.SubmissionRevision;
        release.TrySetResult(true);
        await WaitForPromotionAsync(session, 3);
        session.ReadyMonitorBeforePromotionForTesting = null;

        lock (observed)
        {
            Assert.DoesNotContain(oldRevision, observed);
            Assert.Contains(newRevision, observed);
        }
        Assert.All(session.StablePlacementsForTesting, static item => Assert.Equal(3, item.Tile.Z));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task SourceGenerationChangeClearsOldStableImmediately()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(Viewport());
        session.SetSource(new HeadlessRenderTests.DataSource());
        session.SetStyle(style);
        session.Start();
        await WaitForPromotionAsync(session, 2);

        var next = new BlockingSource();
        session.SetSource(next);
        await next.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(session.StablePlacementsForTesting);
        Assert.DoesNotContain(
            ((IMapSessionDiagnosticsBridge)session).PresentationSnapshot.DrawablePlacements,
            static item => item.Origin == MapPresentationOrigin.StableFallback);
        next.Release.TrySetResult(true);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RepeatedPromotionsKeepOnlyTheLatestStableCoverage()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(Viewport());
        session.SetSource(new HeadlessRenderTests.DataSource());
        session.SetStyle(style);
        session.Start();
        await WaitForPromotionAsync(session, 2);

        for (var zoom = 3; zoom <= 4; zoom++)
        {
            var camera = session.Viewport.Camera;
            session.SetCamera(new CameraState(
                camera.CenterWorld,
                zoom,
                camera.BearingDegrees,
                camera.PaddingLogical));
            await WaitForPromotionAsync(session, zoom);
            Assert.All(session.StablePlacementsForTesting, item => Assert.Equal(zoom, item.Tile.Z));
            Assert.True(session.StablePlacementsForTesting.Count <= TileCoverage.MaxTileCount);
            Assert.Equal(1, session.MonitorCaptureRetentionCountForTesting);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FallbackFrameRebuildsLabelPlanAtCurrentViewportWithTargetFirstInputs()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}"u8,
            new StyleBaseLocation("base"));
        var source = new PartialZoomGateSource(blockedZoom: 4);
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        session.SetSource(source);
        session.Start();
        await WaitForPromotionAsync(session, 2);

        var camera = session.Viewport.Camera;
        session.SetCamera(new CameraState(camera.CenterWorld, 4, camera.BearingDegrees, camera.PaddingLogical));
        await source.BlockedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        MapFrame? frame = null;
        for (var attempt = 0; attempt < 100 && frame is null; attempt++)
        {
            var candidate = session.TryAcquireFrame();
            if (candidate is not null
                && candidate.LabelOriginsForTesting.Contains(MapPresentationOrigin.Target)
                && candidate.LabelOriginsForTesting.Contains(MapPresentationOrigin.StableFallback))
            {
                frame = candidate;
                break;
            }
            candidate?.Dispose();
            await Task.Delay(10);
        }
        using (frame)
        {
            Assert.NotNull(frame);
            Assert.Equal(4, frame!.Viewport.Camera.Zoom);
            Assert.Equal(frame.Viewport, frame.LabelPlanViewportForTesting);
            Assert.NotEmpty(frame.LabelOriginsForTesting);
            var origins = frame.LabelOriginsForTesting.ToArray();
            Assert.Contains(MapPresentationOrigin.Target, origins);
            Assert.Contains(MapPresentationOrigin.StableFallback, origins);
            Assert.True(
                Array.LastIndexOf(origins, MapPresentationOrigin.Target)
                < Array.IndexOf(origins, MapPresentationOrigin.StableFallback));
        }
        source.ReleaseBlocked.TrySetResult(true);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DisposeWhilePromotionIsCapturedSuppressesLateStateAndInvalidation()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        var source = new ZoomGateSource(blockedZoom: 4);
        var session = new MapSession(Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();
        await WaitForPromotionAsync(session, 2);

        var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var once = 0;
        session.ReadyMonitorBeforePromotionForTesting = () =>
        {
            if (Interlocked.Exchange(ref once, 1) != 0) return;
            reached.TrySetResult(true);
            release.Task.GetAwaiter().GetResult();
        };
        var notifications = 0;
        session.FrameInvalidated += (_, _) => Interlocked.Increment(ref notifications);
        var camera = session.Viewport.Camera;
        session.SetCamera(new CameraState(camera.CenterWorld, 4, camera.BearingDegrees, camera.PaddingLogical));
        await source.BlockedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        source.ReleaseBlocked.TrySetResult(true);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Volatile.Write(ref notifications, 0);

        var dispose = session.DisposeAsync().AsTask();
        release.TrySetResult(true);
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, Volatile.Read(ref notifications));
        Assert.Empty(session.StablePlacementsForTesting);
        Assert.Equal(0, session.ActiveTargetCancellationCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ShutdownFaultStillAwaitsPumpAndDisposesOwnedResourcesExactlyOnce()
    {
        var session = new MapSession(Viewport());
        var pumpReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePump = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.MonitorPumpBeforeExitForTesting = () =>
        {
            pumpReached.TrySetResult(true);
            releasePump.Task.GetAwaiter().GetResult();
        };
        var shutdown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.TrackShutdownForTesting(shutdown.Task);

        var dispose = session.DisposeAsync().AsTask();
        await pumpReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var fault = new InvalidOperationException("shutdown fault");
        shutdown.TrySetException(fault);
        await Task.Delay(50);
        Assert.False(dispose.IsCompleted);

        releasePump.TrySetResult(true);
        var observed = await Assert.ThrowsAsync<InvalidOperationException>(
            () => dispose.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("shutdown fault", observed.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.DisposeAsync().AsTask());

        Assert.Equal(0, session.ActiveTargetCancellationCountForTesting);
        Assert.Equal(0, session.MonitorCaptureRetentionCountForTesting);
        Assert.Equal(0, session.RawShutdownTaskCountForTesting);
        Assert.Equal(1, session.MonitorLifetimeDisposeCountForTesting);
        Assert.Equal(1, session.MonitorSignalDisposeCountForTesting);
        Assert.True(session.MonitorLifetimeDisposedForTesting);
        Assert.True(session.MonitorSignalDisposedForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DeviceScaleChangeSubmitsNewRevisionAndFrameViewport()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#ff0000\"}}]}");
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.SetSource(new HeadlessRenderTests.DataSource());
        session.SetStyle(style);
        session.Start();
        var oldHandle = session.CurrentHandleForTesting;
        var oldRevision = session.SubmissionRevision;
        var invalidated = new TaskCompletionSource<MapFrameInvalidatedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameInvalidated += (_, args) =>
        {
            if (args.SubmissionRevision > oldRevision)
            {
                invalidated.TrySetResult(args);
            }
        };

        session.SetViewportMetrics(new ViewportMetrics(
            session.Viewport.Metrics.LogicalSize,
            2));

        Assert.Equal(oldRevision + 1, session.SubmissionRevision);
        Assert.NotSame(oldHandle, session.CurrentHandleForTesting);
        var args = await invalidated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(session.SubmissionRevision, args.SubmissionRevision);

        MapFrame? frame = null;
        for (var attempt = 0; attempt < 100 && frame is null; attempt++)
        {
            frame = session.TryAcquireFrame();
            if (frame is null) await Task.Delay(10);
        }

        Assert.NotNull(frame);
        Assert.Equal(2, frame!.Viewport.Metrics.DeviceScale);
        frame.Dispose();
        var stableRevision = session.SubmissionRevision;
        var stableHandle = session.CurrentHandleForTesting;
        session.SetViewportMetrics(new ViewportMetrics(
            session.Viewport.Metrics.LogicalSize,
            2));
        Assert.Equal(stableRevision, session.SubmissionRevision);
        Assert.Same(stableHandle, session.CurrentHandleForTesting);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task P9_7a1_A5_SourceAndRuntimeRetirementKeepOldFrameUsable(bool runtimeOnly)
    {
        var styleJson =
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#ff0000\"}}]}";
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(styleJson), new StyleBaseLocation("p9-7a1"));
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.SetSource(new HeadlessRenderTests.DataSource());
        session.SetStyle(context.Style);
        if (runtimeOnly)
        {
            session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        }
        session.Start();

        var oldHandle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(session.CurrentHandleForTesting);
        foreach (var tile in session.TargetPlacementsForTesting.Select(static item => item.Tile).Distinct())
        {
            Assert.Equal(TileLoadOutcomeKind.Ready, (await oldHandle.WaitForOutcomeAsync(tile)).Kind);
        }

        using var oldFrame = session.TryAcquireFrame();
        Assert.NotNull(oldFrame);
        Assert.Equal(0, oldFrame!.DisposeCountForTesting);
        var oldRaw = FrameRawTiles(oldFrame);
        Assert.NotEmpty(oldRaw);
        Assert.All(oldRaw, static tile => Assert.False(tile.IsDisposed));

        var lifecycleEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifecycleGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ShutdownContinuationBeforeGateForTesting = () => lifecycleEntered.TrySetResult(true);
        session.TrackShutdownForTesting(lifecycleGate.Task);

        if (runtimeOnly)
        {
            session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        }
        else
        {
            session.SetSource(new HeadlessRenderTests.DataSource());
        }
        var newHandle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(session.CurrentHandleForTesting);
        Assert.NotSame(oldHandle, newHandle);
        foreach (var tile in session.TargetPlacementsForTesting.Select(static item => item.Tile).Distinct())
        {
            Assert.Equal(TileLoadOutcomeKind.Ready, (await newHandle.WaitForOutcomeAsync(tile)).Kind);
        }
        using var newFrame = session.TryAcquireFrame();
        Assert.NotNull(newFrame);
        Assert.InRange(session.MonitorCaptureRetentionCountForTesting, 0, 1);
        Assert.True(await lifecycleEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        using var oldSurface = SkiaRenderSurface.CreateOwned(oldFrame.Viewport.Metrics);
        oldFrame.Render(oldSurface);
        using var newSurface = SkiaRenderSurface.CreateOwned(newFrame!.Viewport.Metrics);
        newFrame.Render(newSurface);

        var dispose = session.DisposeAsync().AsTask();
        Assert.False(dispose.IsCompleted);
        lifecycleGate.TrySetResult(true);
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        session.ShutdownContinuationBeforeGateForTesting = null;
        Assert.Equal(0, session.RawShutdownTaskCountForTesting);
        Assert.Empty(((IMapSessionDiagnosticsBridge)session).ShutdownTasks);
        Assert.Equal(0, oldFrame.DisposeCountForTesting);

        using var postDisposeSurface = SkiaRenderSurface.CreateOwned(oldFrame.Viewport.Metrics);
        oldFrame.Render(postDisposeSurface);
        Assert.All(oldRaw, static tile => Assert.False(tile.IsDisposed));

        oldFrame.Dispose();
        Assert.All(oldRaw, static tile => Assert.True(tile.IsDisposed));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_7a1_A6_StopClearsCurrentPresentationAndDisposeDrainsShutdowns()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#ff0000\"}}]}");
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.SetSource(new HeadlessRenderTests.DataSource());
        session.SetStyle(style);
        session.Start();
        var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(session.CurrentHandleForTesting);
        foreach (var tile in session.TargetPlacementsForTesting.Select(static item => item.Tile).Distinct())
        {
            Assert.Equal(TileLoadOutcomeKind.Ready, (await handle.WaitForOutcomeAsync(tile)).Kind);
        }

        using var frame = session.TryAcquireFrame();
        Assert.NotNull(frame);
        session.Stop();
        Assert.Null(session.CurrentHandleForTesting);
        Assert.Equal(0, session.MonitorCaptureRetentionCountForTesting);
        Assert.Empty(session.PlacementsForTesting);
        Assert.NotNull(frame);

        frame.Dispose();
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, session.RawShutdownTaskCountForTesting);
        Assert.Empty(((IMapSessionDiagnosticsBridge)session).ShutdownTasks);
    }

    private static SessionState Snapshot(MapSession session)
    {
        static object? Field(MapSession value, string name) =>
            value.GetType().GetField(
                name,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(value);

        return new SessionState(
            session.Viewport,
            session.Source,
            session.Style,
            session.RuntimeBinding,
            session.IsRunning,
            session.Generation,
            session.SubmissionRevision,
            Field(session, "_runtimeOwner"),
            Field(session, "_coordinator"),
            Field(session, "_currentHandle"),
            Field(session, "_drawablePlacements"),
            ((IMapSessionDiagnosticsBridge)session).ShutdownTasks.Count);
    }

    private static IReadOnlyList<SkiaPreparedTile> FrameRawTiles(MapFrame frame)
    {
        var leases = (IEnumerable<PreparedTileLease<SkiaPreparedTile>>)typeof(MapFrame)
            .GetField("_leases", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(frame)!;
        var raw = new List<SkiaPreparedTile>();
        foreach (var lease in leases)
        {
            using var pin = lease.AcquireDrawPin();
            raw.Add(pin.Raw);
        }

        return raw;
    }

    private static void SetPrivate(MapSession session, string name, object value) =>
        session.GetType().GetField(
            name,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .SetValue(session, value);

    private sealed record SessionState(
        ViewportSnapshot Viewport,
        IMvtTileSource? Source,
        CompiledStyle? Style,
        StyleRuntimeBinding? RuntimeBinding,
        bool IsRunning,
        long Generation,
        long SubmissionRevision,
        object? RuntimeOwner,
        object? Coordinator,
        object? CurrentHandle,
        object? Placements,
        int ShutdownCount);

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ThrowingInvalidationHandlerDoesNotStopLaterHandlers()
    {
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\"}]}" );
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.FrameInvalidated += (_, _) =>
        {
            first.TrySetResult(true);
            throw new InvalidOperationException("callback failure");
        };
        session.FrameInvalidated += (_, _) => second.TrySetResult(true);
        session.SetSource(new HeadlessRenderTests.DataSource());
        session.SetStyle(style);
        session.Start();

        await Task.WhenAll(first.Task, second.Task).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task InvalidationHandlerCanReenterSessionWithoutHoldingSessionGate()
    {
        var reentry = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\"}]}" );
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.FrameInvalidated += (_, _) =>
        {
            var refresh = Task.Run(session.Refresh);
            reentry.TrySetResult(refresh.Wait(TimeSpan.FromSeconds(1)));
        };
        session.SetSource(new HeadlessRenderTests.DataSource());
        session.SetStyle(style);
        session.Start();

        Assert.True(await reentry.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DeferredCameraUpdatesViewportWithoutSubmittingUntilRefresh()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(Viewport());
        session.SetSource(new EmptySource());
        session.SetStyle(style);
        session.Start();
        await WaitForEmptyPromotionAsync(session);

        var bridge = (IMapSessionDiagnosticsBridge)session;
        var before = bridge.PresentationSnapshot;
        var camera = new CameraState(
            session.Viewport.Camera.CenterWorld,
            session.Viewport.Camera.Zoom + 0.25,
            session.Viewport.Camera.BearingDegrees,
            session.Viewport.Camera.PaddingLogical);

        bridge.SetCamera(camera, refreshCoverage: false);

        var deferred = bridge.PresentationSnapshot;
        Assert.Equal(camera, session.Viewport.Camera);
        Assert.Equal(before.SubmissionRevision, deferred.SubmissionRevision);
        Assert.Equal(before.PresentationRevision, deferred.PresentationRevision);
        Assert.Same(before.SubmittedHandleObject, deferred.SubmittedHandleObject);

        session.Refresh();
        var committed = bridge.PresentationSnapshot;
        Assert.Equal(before.SubmissionRevision + 1, committed.SubmissionRevision);
        Assert.NotSame(before.SubmittedHandleObject, committed.SubmittedHandleObject);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PendingTargetKeepsStableReadyCoverageUntilExactPromotion()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#ff0000\"}}]}");
        var source = new ZoomGateSource(blockedZoom: 4);
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();

        await WaitForPromotionAsync(session, expectedStableZoom: 3);
        var stable = session.StablePlacementsForTesting;
        Assert.NotEmpty(stable);
        Assert.All(stable, static placement => Assert.Equal(3, placement.Tile.Z));

        session.SetCamera(new CameraState(
            session.Viewport.Camera.CenterWorld,
            4,
            session.Viewport.Camera.BearingDegrees,
            session.Viewport.Camera.PaddingLogical));
        await source.BlockedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var bridge = (IMapSessionDiagnosticsBridge)session;
        var pending = bridge.PresentationSnapshot;
        Assert.All(pending.TargetPlacements, static placement => Assert.Equal(4, placement.Tile.Z));
        Assert.Contains(pending.DrawablePlacements, static placement =>
            placement.Origin == MapPresentationOrigin.StableFallback
            && placement.Placement.Tile.Z == 3);
        Assert.Contains(pending.DrawablePlacements, static placement =>
            placement.Origin == MapPresentationOrigin.Target
            && placement.Placement.Tile.Z == 4);
        Assert.True(session.SubmittedPlacementsForTesting.Count
            <= stable.Count + pending.TargetPlacements.Count);
        using (var fallbackFrame = session.TryAcquireFrame())
        {
            Assert.NotNull(fallbackFrame);
            Assert.Equal(4, fallbackFrame!.Viewport.Camera.Zoom);
        }

        var pendingPresentationRevision = pending.PresentationRevision;
        source.ReleaseBlocked.TrySetResult(true);
        await WaitForPromotionAsync(session, expectedStableZoom: 4);
        var promoted = bridge.PresentationSnapshot;
        Assert.True(promoted.PresentationRevision > pendingPresentationRevision);
        Assert.All(promoted.DrawablePlacements, static placement =>
        {
            Assert.Equal(MapPresentationOrigin.Target, placement.Origin);
            Assert.Equal(4, placement.Placement.Tile.Z);
        });
        Assert.Contains(session.SubmittedPlacementsForTesting, static placement => placement.Tile.Z == 3);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task OneReadyTargetTileCannotPromoteWhileAnotherTargetTileIsPending()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        var source = new PartialZoomGateSource(blockedZoom: 4);
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();
        await WaitForPromotionAsync(session, expectedStableZoom: 3);

        var camera = session.Viewport.Camera;
        session.SetCamera(new CameraState(
            camera.CenterWorld,
            4,
            camera.BearingDegrees,
            camera.PaddingLogical));
        await source.BlockedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var handle = session.CurrentHandleForTesting!;
        var readyDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        var observedReady = false;
        while (!observedReady && DateTime.UtcNow < readyDeadline)
        {
            foreach (var tile in session.TargetPlacementsForTesting.Select(static p => p.Tile).Distinct())
            {
                var acquired = handle.TryAcquire(tile);
                if (acquired.IsReady)
                {
                    acquired.Lease?.Dispose();
                    observedReady = true;
                    break;
                }
            }

            if (!observedReady) await Task.Delay(10);
        }

        Assert.True(observedReady);
        using (var mixedFrame = session.TryAcquireFrame())
        {
            Assert.NotNull(mixedFrame);
            var origins = mixedFrame!.OriginsForTesting.ToArray();
            Assert.Contains(MapPresentationOrigin.StableFallback, origins);
            Assert.Contains(MapPresentationOrigin.Target, origins);
            Assert.True(
                Array.LastIndexOf(origins, MapPresentationOrigin.StableFallback)
                < Array.IndexOf(origins, MapPresentationOrigin.Target));
        }

        Assert.All(
            session.StablePlacementsForTesting,
            static placement => Assert.Equal(3, placement.Tile.Z));

        source.ReleaseBlocked.TrySetResult(true);
        await WaitForPromotionAsync(session, expectedStableZoom: 4);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task SameCoverageSubmissionDoesNotDuplicateStableAndTargetPlacement()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.SetSource(new HeadlessRenderTests.DataSource());
        session.SetStyle(style);
        session.Start();
        await WaitForPromotionAsync(session, expectedStableZoom: 3);

        var camera = session.Viewport.Camera;
        session.SetCamera(new CameraState(
            new WorldXY(camera.CenterWorld.X + 0.000_000_1, camera.CenterWorld.Y),
            camera.Zoom,
            camera.BearingDegrees,
            camera.PaddingLogical));

        Assert.Equal(
            session.SubmittedPlacementsForTesting.Count,
            session.SubmittedPlacementsForTesting.Distinct().Count());
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedTargetKeepsLastSuccessfulStableCoverage(bool transient)
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#ff0000\"}}]}");
        var source = new ZoomFailureSource(failedZoom: 4, transient);
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();
        await WaitForPromotionAsync(session, expectedStableZoom: 3);

        var camera = session.Viewport.Camera;
        session.SetCamera(new CameraState(
            camera.CenterWorld,
            4,
            camera.BearingDegrees,
            camera.PaddingLogical));
        var handle = session.CurrentHandleForTesting!;
        foreach (var tile in session.TargetPlacementsForTesting.Select(static p => p.Tile).Distinct())
        {
            var outcome = await handle.WaitForOutcomeAsync(tile)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(
                transient ? TileLoadOutcomeKind.TransientFailure : TileLoadOutcomeKind.PermanentFailure,
                outcome.Kind);
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (session.ActiveTargetCancellationCountForTesting != 0
               && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.All(
            session.StablePlacementsForTesting,
            static placement => Assert.Equal(3, placement.Tile.Z));
        Assert.Contains(
            ((IMapSessionDiagnosticsBridge)session).PresentationSnapshot.DrawablePlacements,
            static placement => placement.Origin == MapPresentationOrigin.StableFallback);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task AllNoDataPromotesToEmptyWithoutCarryingOldRequests()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        var source = new EmptySource();
        await using var session = new MapSession(Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();
        await WaitForEmptyPromotionAsync(session);

        Assert.Empty(session.StablePlacementsForTesting);
        Assert.Empty(((IMapSessionDiagnosticsBridge)session).PresentationSnapshot.DrawablePlacements);
        var firstFetches = source.FetchCount;

        session.SetCamera(new CameraState(
            session.Viewport.Camera.CenterWorld,
            session.Viewport.Camera.Zoom + 1,
            session.Viewport.Camera.BearingDegrees,
            session.Viewport.Camera.PaddingLogical));
        await WaitForEmptyPromotionAsync(session);

        Assert.Empty(session.StablePlacementsForTesting);
        Assert.Equal(
            session.TargetPlacementsForTesting.Select(static placement => placement.Tile).Distinct().Count(),
            source.FetchCount - firstFetches);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LateBlockedTargetCannotReplaceNewerPromotedCoverage()
    {
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#ff0000\"}}]}");
        var source = new ZoomGateSource(blockedZoom: 4);
        await using var session = new MapSession(HeadlessRenderTests.Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();
        await WaitForPromotionAsync(session, expectedStableZoom: 3);

        var baseline = session.Viewport.Camera;
        session.SetCamera(new CameraState(
            baseline.CenterWorld,
            4,
            baseline.BearingDegrees,
            baseline.PaddingLogical));
        await source.BlockedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        session.SetCamera(new CameraState(
            baseline.CenterWorld,
            2,
            baseline.BearingDegrees,
            baseline.PaddingLogical));
        await WaitForPromotionAsync(session, expectedStableZoom: 2);
        var promotedRevision = session.PresentationRevisionForTesting;
        Assert.DoesNotContain(
            session.SubmittedPlacementsForTesting,
            static placement => placement.Tile.Z == 4);

        source.ReleaseBlocked.TrySetResult(true);
        await Task.Delay(100);

        Assert.Equal(promotedRevision, session.PresentationRevisionForTesting);
        Assert.All(
            session.StablePlacementsForTesting,
            static placement => Assert.Equal(2, placement.Tile.Z));
        Assert.All(
            ((IMapSessionDiagnosticsBridge)session).PresentationSnapshot.DrawablePlacements,
            static placement => Assert.Equal(2, placement.Placement.Tile.Z));
    }

    private static async Task WaitForAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }

        throw new TimeoutException($"Timed out waiting for {description}.");
    }

    private static async Task WaitForPromotionAsync(MapSession session, int expectedStableZoom)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (session.StablePlacementsForTesting.Count > 0
                && session.StablePlacementsForTesting.All(placement => placement.Tile.Z == expectedStableZoom))
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException(
            $"The target did not promote within the test timeout. "
            + $"target=[{string.Join(',', session.TargetPlacementsForTesting.Select(p => p.Tile.Z))}] "
            + $"stable=[{string.Join(',', session.StablePlacementsForTesting.Select(p => p.Tile.Z))}] "
            + $"active={session.ActiveTargetCancellationCountForTesting}.");
    }

    private static async Task WaitForEmptyPromotionAsync(MapSession session)
    {
        var bridge = (IMapSessionDiagnosticsBridge)session;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var current = bridge.PresentationSnapshot;
            if (current.TargetPlacements.Count > 0
                && current.DrawablePlacements.Count == 0)
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("The all-NoData target did not promote within the test timeout.");
    }

    private static ViewportSnapshot Viewport() =>
        new(
            new CameraState(
                WebMercator.Project(new LngLat(0, 0)),
                2,
                0,
                Insets.Zero),
            new ViewportMetrics(new SizeD(256, 256), 1));

    private sealed class EmptySource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new("source", new TilePyramidSpec(0, 4, wrapX: true));

        internal int FetchCount;

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref FetchCount);
            return new(MvtFetchResult.FromNoData(tile, NoDataReason.Empty));
        }
    }

    private sealed class ReadySource : IMvtTileSource
    {
        private readonly HeadlessRenderTests.DataSource _inner = new();

        public MvtTileSourceDescriptor Descriptor => _inner.Descriptor;

        internal int FetchCount;

        internal TaskCompletionSource<bool> FirstFetch { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref FetchCount);
            FirstFetch.TrySetResult(true);
            return await _inner.FetchAsync(tile, cancellationToken);
        }
    }

    private sealed class ZoomGateSource(int blockedZoom) : IMvtTileSource
    {
        private readonly HeadlessRenderTests.DataSource _inner = new();

        public MvtTileSourceDescriptor Descriptor => _inner.Descriptor;
        internal TaskCompletionSource<bool> BlockedStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> ReleaseBlocked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            if (tile.Z == blockedZoom)
            {
                BlockedStarted.TrySetResult(true);
                await ReleaseBlocked.Task.WaitAsync(cancellationToken);
            }

            return await _inner.FetchAsync(tile, cancellationToken);
        }
    }

    private sealed class ZoomFailureSource(int failedZoom, bool transient) : IMvtTileSource
    {
        private readonly HeadlessRenderTests.DataSource _inner = new();

        public MvtTileSourceDescriptor Descriptor => _inner.Descriptor;

        public ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            if (tile.Z == failedZoom)
            {
                var failure = new FailureInfo("target failed");
                return new(transient
                    ? MvtFetchResult.FromTransientFailure(tile, failure)
                    : MvtFetchResult.FromPermanentFailure(tile, failure));
            }

            return _inner.FetchAsync(tile, cancellationToken);
        }
    }

    private sealed class PartialZoomGateSource(int blockedZoom) : IMvtTileSource
    {
        private readonly HeadlessRenderTests.DataSource _inner = new();
        private int _claimed;

        public MvtTileSourceDescriptor Descriptor => _inner.Descriptor;
        internal TaskCompletionSource<bool> BlockedStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> ReleaseBlocked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            if (tile.Z == blockedZoom && Interlocked.CompareExchange(ref _claimed, 1, 0) == 0)
            {
                BlockedStarted.TrySetResult(true);
                await ReleaseBlocked.Task.WaitAsync(cancellationToken);
            }

            return await _inner.FetchAsync(tile, cancellationToken);
        }
    }

    private sealed class BlockingSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new("source", new TilePyramidSpec(0, 4, wrapX: true));

        internal TaskCompletionSource<bool> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
            return MvtFetchResult.FromNoData(tile, NoDataReason.Empty);
        }
    }

    private readonly record struct NotificationObservation(
        long Sequence,
        long Generation,
        long SubmissionRevision);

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
