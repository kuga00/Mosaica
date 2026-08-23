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
        Assert.NotEmpty(shutdowns);
        await Task.WhenAll(shutdowns).WaitAsync(TimeSpan.FromSeconds(5));

        session.Stop();
        Assert.False(session.IsRunning);
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RetiredRuntimeCallbackCannotInvalidateTheNewSourceGeneration()
    {
        var callbacks = new List<Action>();
        var styleContext = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{},\"layers\":[]}"u8,
            new StyleBaseLocation("base"));
        var binding = new StyleRuntimeBinding(styleContext, new NoopResolver());
        await using var session = new MapSession(Viewport());
        var bridge = (IMapSessionDiagnosticsBridge)session;
        bridge.SetRuntimeFactory((runtimeBinding, invalidate) =>
        {
            callbacks.Add(invalidate);
            return new SymbolPreparationRuntime(
                runtimeBinding.Context,
                runtimeBinding.AssetResolver,
                GlyphBitmapLayout.Create(runtimeBinding.GlyphPaddingX, runtimeBinding.GlyphPaddingY),
                invalidate);
        });

        var notifications = 0;
        session.FrameInvalidated += (_, _) => Interlocked.Increment(ref notifications);
        session.SetRuntimeBinding(binding);
        session.SetSource(new EmptySource());
        session.Start();
        Assert.True(callbacks.Count >= 2);
        var oldCallback = callbacks[^1];
        var oldRuntime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);

        session.SetSource(new EmptySource());
        Assert.True(callbacks.Count >= 3);
        var newCallback = callbacks[^1];
        await oldRuntime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));

        oldCallback();
        Assert.Equal(0, Volatile.Read(ref notifications));
        newCallback();
        Assert.Equal(1, Volatile.Read(ref notifications));
    }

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

    [Fact]
    public async Task ReadyMonitorCancellationAndCompletionAreOwnedExactlyOnce()
    {
        var source = new BlockingSource();
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(Viewport());
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var bridge = (IMapSessionDiagnosticsBridge)session;
        Assert.NotEmpty(bridge.ShutdownTasks);
        var first = session.DisposeAsync().AsTask();
        source.Release.TrySetResult(true);
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, session.ReadyMonitorCancellationCountForTesting);
        Assert.Equal(1, session.ReadyMonitorCancellationDisposeCountForTesting);
    }

    [Fact]
    public async Task ReadyMonitorRegenerationAndThrowingCallbacksStillShutdownCleanly()
    {
        var source = new BlockingSource();
        var style = StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}");
        await using var session = new MapSession(Viewport());
        session.FrameInvalidated += (_, _) => throw new InvalidOperationException("callback");
        session.SetSource(source);
        session.SetStyle(style);
        session.Start();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        session.Stop();
        session.Start();
        source.Release.TrySetResult(true);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (session.ReadyMonitorCancellationCountForTesting < 1
            && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(session.ReadyMonitorCancellationCountForTesting, 1, 2);
        var disposalDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (session.ReadyMonitorCancellationDisposeCountForTesting
                   < session.ReadyMonitorCancellationCountForTesting
            && DateTime.UtcNow < disposalDeadline)
        {
            await Task.Delay(10);
        }
        Assert.Equal(
            session.ReadyMonitorCancellationCountForTesting,
            session.ReadyMonitorCancellationDisposeCountForTesting);
    }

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
            Field(session, "_placements"),
            ((IMapSessionDiagnosticsBridge)session).ShutdownTasks.Count);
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

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromNoData(tile, NoDataReason.Empty));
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
