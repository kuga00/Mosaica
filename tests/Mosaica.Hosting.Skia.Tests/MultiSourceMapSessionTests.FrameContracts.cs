using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Hosting.Skia.Tests;

public sealed partial class MultiSourceMapSessionTests
{
    private static async Task AdvanceFrameAsync(MultiSourceMapSession session)
    {
        var before = session.InvalidationSequence;
        session.QueueInvalidationForTesting(session.Generation);
        await WaitUntilAsync(() => session.InvalidationSequence > before && !session.IsInvalidationDispatcherRunningForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameContract_ExhaustedBuildRollsBackOnlyTheNewCaptureAndCanRetry()
    {
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        BindOneBranch(session, new PointLineGeometrySource("a"), GlobalMixedLabelContext(), new FoundGlyphResolver());
        session.Start();
        using var first = await AcquireAsync(session, f => f.IsComplete && f.LabelPlanForTesting.Placements.Count > 0);
        await session.BranchMonitoringCompletionForTesting;
        var pixels = RenderMultiSourceFramePixels(first);
        await AdvanceFrameAsync(session);
        var sequence = session.InvalidationSequence;
        Assert.True(sequence > first.InvalidationSequence);

        // Prime the real token with the current coverage digest without issuing this sequence.
        var stop = new InvalidOperationException("before admission");
        session.BeforeFinalAdmissionForTesting = () => throw stop;
        try { Assert.Same(stop, Assert.Throws<InvalidOperationException>(() => session.TryAcquireFrame())); }
        finally { session.BeforeFinalAdmissionForTesting = null; }
        var token = Assert.IsType<LinePhasePresentationToken>(session.CurrentLinePhaseTokenForTesting);
        Assert.Equal(sequence, token.PromotionGeneration);
        var owners = new List<LinePhaseBuildPermitOwner>();
        var previous = PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting;
        var rolledBack = 0;
        var released = 0;
        try
        {
            while (token.TryAcquireBuildAttempt(out var owner, out _)) owners.Add(owner!);
            Assert.NotEmpty(owners);
            var before = token.NextBuildAttemptSequence;
            var primed = session.LastFrameBuildAttemptForTesting;
            PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = (_, category) =>
            {
                if (category == PreparedTileLeaseReleaseCategory.CaptureFailureCleanup) Interlocked.Increment(ref rolledBack);
                if (category == PreparedTileLeaseReleaseCategory.FrameOwnership) Interlocked.Increment(ref released);
            };
            Assert.Null(session.TryAcquireFrame());
            var attempt = session.LastFrameBuildAttemptForTesting!;
            Assert.NotSame(primed, attempt);
            Assert.Equal((1, 0), attempt.Snapshot);
            Assert.Equal((1, 1), attempt.PermitSnapshot);
            Assert.Same(token, session.CurrentLinePhaseTokenForTesting);
            Assert.Equal(before, token.NextBuildAttemptSequence);
            Assert.Equal(owners.Count, token.BuildPermitCount);
            Assert.True(session.LastCapturedLeaseCountForTesting > 0);
            Assert.Equal(session.LastCapturedLeaseCountForTesting, rolledBack);
            Assert.Equal(pixels, RenderMultiSourceFramePixels(first));
            owners[0].Dispose();
            using var next = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            Assert.True(next.IsComplete);
            Assert.Equal(sequence, next.InvalidationSequence);
            Assert.Same(token, session.CurrentLinePhaseTokenForTesting);
            Assert.Equal(before + 1, token.NextBuildAttemptSequence);
            Assert.Equal(pixels, RenderMultiSourceFramePixels(next));
            int total = first.LeaseCountForTesting + next.LeaseCountForTesting;
            next.Dispose();
            first.Dispose();
            Assert.Equal(total, released);
            Assert.Equal(first.LabelPlanForTesting.PinCountForTesting, first.LabelPlanForTesting.ReleasedPinCountForTesting);
            Assert.Equal(next.LabelPlanForTesting.PinCountForTesting, next.LabelPlanForTesting.ReleasedPinCountForTesting);
        }
        finally
        {
            PreparedTileLease<SkiaPreparedTile>.CategorizedReleaseForTesting = previous;
            foreach (var owner in owners) owner.Dispose();
        }
        Assert.Equal(0, token.BuildPermitCount);
        Assert.Equal(0, token.CommitClaimCount);
        await session.DisposeAsync();
        Assert.True(token.IsDrained);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameContract_DuplicateSequenceCannotDisplaceOrTerminateTheFirstFrame()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        try
        {
            var callbacks = new List<Func<bool>>();
            await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
            session.RuntimeInvalidationCreatedForTesting = callbacks.Add;
            for (var i = 0; i < 100; i++)
            {
                var context = PixelParityContext();
                session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink),
                    [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
                if (i == 0) session.Start();
                await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
                await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
                if (i > 0 && i % 2 == 0) Assert.False(callbacks[^2]());
                using var first = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
                Assert.True(first.IsComplete);
                var lease = Assert.IsType<LabelPathPresentationLease>(first.PresentationLeaseForTesting);
                Assert.Equal(first.InvalidationSequence, session.InvalidationSequence);
                Assert.Null(session.TryAcquireFrame());
                if (i % 2 != 0) Assert.False(callbacks[^2]());
                Assert.True(lease.IsActive);
                Assert.Equal(0, first.DisposeCountForTesting);
                AssertFillReference(RenderMultiSourceFramePixels(first));
                Assert.False(lease.IsActive);
                Assert.Equal(0, collector.ActiveScopeCount);
            }
        }
        finally { Assert.True(LabelPathDiagnosticRegistry.Detach(registration)); collector.Retire(); }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameContract_DiagnosticCapacityDoesNotPreventRendering()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var frames = new List<MultiSourceMapFrame>();
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        try
        {
            var context = PixelParityContext();
            session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink),
                [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
            session.Start();
            await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
            for (int i = 0; i <= LabelPathDiagnosticCollector.MaxActivePresentationScopes; i++)
            {
                await AdvanceFrameAsync(session);
                frames.Add(Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame()));
            }
            Assert.All(frames.SkipLast(1), f => Assert.True(f.PresentationLeaseForTesting!.IsActive));
            Assert.Null(frames[^1].PresentationLeaseForTesting);
            AssertFillReference(RenderMultiSourceFramePixels(frames[^1]));
            Assert.Equal(LabelPathDiagnosticCollector.MaxActivePresentationScopes, collector.ActiveScopeCount);
            Assert.Equal(1, collector.DroppedPresentationScopeCount);
            Assert.Empty(collector.GetExport().PresentationFrameBundles);
            Assert.DoesNotContain(collector.GetSnapshot().SelectMany(s => s.Events), e => e.HostingFrame == frames[^1].HostingFrame);
        }
        finally
        {
            foreach (var frame in frames) frame.Dispose();
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
        Assert.Equal(0, collector.ActiveScopeCount);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("BeginFrame")]
    [InlineData("DrawTileLayerSlice")]
    [InlineData("DrawLabels")]
    [InlineData("Constructor")]
    public async Task FrameContract_FailureReportsOnlyItsOwnTerminalBoundary(string stage)
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
        var layer = SkiaTileRenderer.LayerDrawObserverForTesting;
        var constructor = MultiSourceMapFrame.ConstructorObserverForTesting;
        try
        {
            await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
            var context = PixelParityContext();
            session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink),
                [new(new CompositeSourceIdentity(Guid.NewGuid(), "a"), new RenamedSource("a"))]);
            session.Start();
            await WaitForAllBranchOutcomesAsync(session);
            var error = new InvalidOperationException(stage);
            if (stage == "Constructor")
            {
                MultiSourceMapFrame.ConstructorObserverForTesting = () => throw error;
                Assert.Same(error, Assert.Throws<InvalidOperationException>(() => session.TryAcquireFrame()));
                var export = collector.GetExport();
                Assert.Empty(export.PresentationFrameBundles);
                Assert.Equal(1, export.PresentationControlState.ConstructorFailureCount);
                Assert.Equal(0, export.PresentationControlState.FrameUnavailableCount);
                return;
            }
            using var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
            SkiaTileRenderer.LayerDrawObserverForTesting = _ => { if (stage == "DrawTileLayerSlice") throw error; };
            MultiSourceMapFrame.RenderStageObserverForTesting = s => { if (s == stage) throw error; };
            using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
            Assert.Same(error, Assert.Throws<InvalidOperationException>(() => frame.Render(surface)));
            var snapshot = Assert.Single(collector.GetExport().PresentationFrameBundles).PresentationSnapshot;
            Assert.Equal(stage == "DrawLabels" ? LabelPresentationTerminalReason.LabelDrawFailed
                : LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels, snapshot.TerminalReason);
            Assert.DoesNotContain(snapshot.Events, e => e.Stage == LabelDiagnosticStage.D9Skia);
        }
        finally
        {
            MultiSourceMapFrame.RenderStageObserverForTesting = previous;
            MultiSourceMapFrame.ConstructorObserverForTesting = constructor;
            SkiaTileRenderer.LayerDrawObserverForTesting = layer;
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameContract_PermitsAreThreadBoundAndBothMustDrain()
    {
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        BindOneBranch(session, new RenamedSource("a"));
        session.Start();
        var runtime = session.RuntimeForTesting!;
        Assert.True(runtime.TryAcquireFrameBuildPermit(out var first));
        using (first)
        {
            Assert.True(runtime.TryAcquireFrameBuildPermit(out var second));
            using (second)
            {
                Assert.True(runtime.ValidateFrameBuildPermit(first!));
                var foreign = await Task.Factory.StartNew(() => runtime.ValidateFrameBuildPermit(first!),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Assert.False(foreign);
                runtime.RequestExternalRetirement();
                Assert.False(runtime.ExternalRetirementCompletion.IsCompleted);
                first!.Dispose();
                Assert.False(runtime.ExternalRetirementCompletion.IsCompleted);
            }
        }
        await runtime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameContract_ResolvedTextAndIconRenderAfterShutdownWithoutReacquiring()
    {
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        BindOneBranch(session, new MixedGeometrySource("a"), TextAndIconContext(), new FoundGlyphAndSpriteResolver());
        session.Start();
        var runtime = session.RuntimeForTesting!;
        using var frame = await AcquireAsync(session, f => f.IsComplete);
        var plan = frame.LabelPlanForTesting;
        Assert.NotEmpty(plan.Placements);
        Assert.All(plan.Placements, p =>
        {
            Assert.NotEmpty(p.Glyphs);
            Assert.NotNull(p.Icon);
        });
        var count = runtime.FramePermitGateAcquireCount;
        await session.DisposeAsync();
        var previous = MultiSourceMapFrame.RenderStageObserverForTesting;
        var stages = new List<string>();
        MultiSourceMapFrame.RenderStageObserverForTesting = stages.Add;
        try { AssertTransparentReference(RenderMultiSourceFramePixels(frame)); }
        finally { MultiSourceMapFrame.RenderStageObserverForTesting = previous; }
        Assert.Single(stages, s => s == "DrawLabels");
        Assert.Equal(count, runtime.FramePermitGateAcquireCount);
        frame.Dispose();
        Assert.Equal(plan.PinCountForTesting, plan.ReleasedPinCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameContract_ViewportWorkTracksCoverageAndPendingCompletion()
    {
        var view = HeadlessRenderTests.Viewport();
        var source = new BlockingSource("a");
        await using var session = new MultiSourceMapSession(view);
        BindOneBranch(session, source);
        session.Start();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
        var revision = session.SubmissionRevision;
        var branch = Assert.Single(session.BranchesForTesting);
        var handle = branch.Handle!;
        var notices = new System.Collections.Concurrent.ConcurrentQueue<long>();
        session.FrameInvalidated += (_, e) => notices.Enqueue(e.SubmissionRevision);
        session.SetViewport(new ViewportSnapshot(view.Camera, view.Metrics));
        Assert.Same(handle, Assert.Single(session.BranchesForTesting).Handle);
        Assert.Empty(notices);
        source.Release.SetResult(true);
        await session.BranchMonitoringCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => !session.IsInvalidationDispatcherRunningForTesting);
        Assert.NotEmpty(notices);
        Assert.All(notices, r => Assert.Equal(revision, r));
        using var ready = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        Assert.True(ready.IsComplete);
        var work = branch.Coordinator.CaptureWorkDiagnostics(handle)!;
        var targets = branch.Targets.ToArray();
        var sequence = session.InvalidationSequence;
        foreach (var delta in new[] { 0d, 0.25, 1 })
        {
            var camera = new CameraState(view.Camera.CenterWorld, view.Camera.Zoom + delta, 0, Insets.Zero);
            var expected = TileCoverage.ComputeNorthUp(camera.CenterWorld, camera.Zoom, view.Metrics, source.Descriptor.Pyramid);
            session.SetViewport(new ViewportSnapshot(camera, view.Metrics));
            var current = Assert.Single(session.BranchesForTesting);
            Assert.Equal(expected, current.Targets);
            if (delta == 0)
            {
                Assert.Equal(sequence, session.InvalidationSequence);
                Assert.Equal(revision, session.SubmissionRevision);
            }
            else
            {
                using var frame = await AcquireAsync(session, f => f.IsComplete);
                Assert.Equal(camera, frame.Viewport.Camera);
                Assert.True(frame.SubmissionRevision > revision);
                revision = frame.SubmissionRevision;
            }
            var after = current.Coordinator.CaptureWorkDiagnostics(current.Handle!)!;
            if (delta < 1)
            {
                Assert.Same(handle, current.Handle);
                Assert.Equal(targets, current.Targets);
                Assert.Equal(work.FetchStartCount, after.FetchStartCount);
                Assert.Equal(work.DecodeStartCount, after.DecodeStartCount);
                Assert.Equal(work.PrepareStartCount, after.PrepareStartCount);
            }
            else
            {
                Assert.False(targets.SequenceEqual(current.Targets));
                Assert.True(after.FetchStartCount > work.FetchStartCount);
            }
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameContract_AllNoDataCommitsOneEmptyPhaseAndDrains()
    {
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        BindOneBranch(session, new NoDataSource("a"), GlobalLineContext(true));
        session.Start();
        var registry = session.RuntimeForTesting!.LineRepeatPhaseRegistry;
        using var frame = await AcquireAsync(session, f => f.IsComplete);
        Assert.Empty(frame.Items);
        Assert.Empty(frame.LabelPlanForTesting.Placements);
        Assert.Equal(1UL, registry.CommitEpoch);
        Assert.Equal(0, registry.ActiveFrameKeyCount);
        var token = session.CurrentLinePhaseTokenForTesting!;
        Assert.Equal(0, token.BuildPermitCount);
        frame.Dispose();
        await session.DisposeAsync();
        Assert.True(token.IsDrained);
        Assert.Equal(0, session.RetainedLinePhaseTokenCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameContract_LateRejectedWorkerCannotReplaceNewerTicket()
    {
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        BindOneBranch(session, new NoDataSource("a"), GlobalLineContext(true));
        session.Start();
        await session.BranchMonitoringCompletionForTesting;
        Action? stale = null;
        var queued = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.LinePhaseReadmissionQueueForTesting = worker =>
        {
            if (stale is null)
            {
                stale = worker;
                throw new InvalidOperationException("retain old worker");
            }
            return queued.TrySetResult(worker);
        };
        var notifications = 0;
        session.LinePhaseReadmissionInvalidationQueuedForTesting = () => Interlocked.Increment(ref notifications);
        var owners = new List<LinePhaseBuildPermitOwner>();
        try
        {
            for (var i = 240; i < 256; i++)
            {
                session.PromoteLinePhaseTokenForTesting(i);
                Assert.True(session.CurrentLinePhaseTokenForTesting!.TryAcquireBuildAttempt(out var owner, out _));
                owners.Add(owner!);
            }
            session.PromoteLinePhaseTokenForTesting(256);
            owners[0].Dispose();
            await WaitUntilAsync(() => Volatile.Read(ref notifications) == 1);
            Assert.True(session.CurrentLinePhaseTokenForTesting!.TryAcquireBuildAttempt(out var retained, out _));
            owners.Add(retained!);
            session.PromoteLinePhaseTokenForTesting(257);
            Assert.Null(session.CurrentLinePhaseTokenForTesting);
            owners[1].Dispose();
            var newest = await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
            newest();
            var admitted = session.CurrentLinePhaseTokenForTesting!;
            Assert.Equal(257, admitted.PromotionGeneration);
            stale!();
            Assert.Same(admitted, session.CurrentLinePhaseTokenForTesting);
            Assert.Equal(2, notifications);
            Assert.False(session.LinePhaseReadmissionScheduledForTesting);
            Assert.Equal(0UL, session.ActiveLinePhaseReadmissionTicketForTesting);
        }
        finally { foreach (var owner in owners) owner.Dispose(); }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    public async Task FrameContract_SymbolWorkUsesOnePermitAndRenderingDoesNotPrepareAgain(int layers)
    {
        var definitions = Enumerable.Range(0, layers).Select(i => $$$"""
            {"id":"p{{{i}}}","type":"symbol","source":"a","source-layer":"land","layout":{"text-field":"A","text-font":["Test"],"text-size":24,"text-allow-overlap":true}}
            """);
        var json = $$$"""
            {"version":8,"glyphs":"opaque/{fontstack}/{range}.pbf","sources":{"a":{"type":"vector","tiles":["x"]}},"layers":[{{{string.Join(",", definitions)}}}]}
            """;
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json), new StyleBaseLocation("work"));
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        BindOneBranch(session, new MixedGeometrySource("a"), context, new FoundGlyphResolver());
        session.Start();
        using var warm = await AcquireAsync(session, f => f.IsComplete);
        var runtime = session.RuntimeForTesting!;
        var branch = Assert.Single(session.BranchesForTesting);
        var work = branch.Coordinator.CaptureWorkDiagnostics(branch.Handle!)!;
        var count = runtime.FramePermitGateAcquireCount;
        await AdvanceFrameAsync(session);
        var observed = 0;
        session.FrameBuildPermitCaptureForTesting = _ =>
        {
            observed++;
            throw new InvalidOperationException("observer");
        };
        using var frame = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        Assert.Equal(1, observed);
        Assert.Equal(4 * layers, frame.LabelPlanForTesting.Placements.Count);
        Assert.Equal(4, frame.LeaseCountForTesting);
        Assert.Equal((1, 1), frame.FrameBuildAttemptForTesting.PermitSnapshot);
        Assert.Equal(count + 1, runtime.FramePermitGateAcquireCount);
        using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        frame.Render(surface);
        Assert.False(surface.IsFaulted);
        Assert.Equal(count + 1, runtime.FramePermitGateAcquireCount);
        var after = branch.Coordinator.CaptureWorkDiagnostics(branch.Handle!)!;
        Assert.Equal(work.FetchStartCount, after.FetchStartCount);
        Assert.Equal(work.DecodeStartCount, after.DecodeStartCount);
        Assert.Equal(work.PrepareStartCount, after.PrepareStartCount);
    }

    private static void BackgroundOnly(MultiSourceMapSession session, string color)
    {
        var json = """{"version":8,"sources":{},"layers":[{"id":"bg","type":"background","paint":{"background-color":COLOR}}]}""";
        var context = StyleDocumentContext.Load(System.Text.Encoding.UTF8.GetBytes(json.Replace("COLOR", color)),
            new StyleBaseLocation("background"));
        session.SetContent(context.Style, new StyleRuntimeBinding(context, new NoopResolver()), []);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameContract_BackgroundsSurviveZoomStyleChangeAndStop()
    {
        var metrics = new ViewportMetrics(new SizeD(32, 32), 1);
        ViewportSnapshot View(int z) => new(new CameraState(new WorldXY(0, 0), z, 0, Insets.Zero), metrics);
        await using var session = new MultiSourceMapSession(View(0));
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameInvalidated += (_, _) => notified.TrySetResult();
        BackgroundOnly(session, """{"stops":[[0,"#ff0000"],[2,"#0000ff"]]}""");
        session.Start();
        await notified.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var red = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        session.SetViewport(View(2));
        using var blue = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        Assert.True(blue.SubmissionRevision > red.SubmissionRevision);
        BackgroundOnly(session, "\"#ff000080\"");
        using var translucent = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        session.Stop();
        Assert.Null(session.TryAcquireFrame());
        Assert.Equal((uint)SKColors.Red, RenderMultiSourceFramePixels(red)[16 * 32 + 16]);
        Assert.Equal((uint)SKColors.Blue, RenderMultiSourceFramePixels(blue)[16 * 32 + 16]);
        Assert.Equal(0x80ff0000u, RenderMultiSourceFramePixels(translucent)[16 * 32 + 16]);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FrameContract_SupersededBackgroundCannotBeAdmitted(bool fail)
    {
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        BackgroundOnly(session, "\"#ff0000\"");
        session.Start();
        var runtime = session.RuntimeForTesting!;
        var error = new InvalidOperationException("superseded");
        session.BeforeFinalAdmissionForTesting = () =>
        {
            BackgroundOnly(session, "\"#0000ff\"");
            if (fail) throw error;
        };
        try
        {
            if (fail) Assert.Same(error, Assert.Throws<InvalidOperationException>(() => session.TryAcquireFrame()));
            else Assert.Null(session.TryAcquireFrame());
        }
        finally { session.BeforeFinalAdmissionForTesting = null; }
        await runtime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        using var current = Assert.IsType<MultiSourceMapFrame>(session.TryAcquireFrame());
        Assert.Equal((uint)SKColors.Blue, RenderMultiSourceFramePixels(current)[0]);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameContract_RetainedFrameEncodesNonEmptyPngAfterDisposal()
    {
        await using var session = new MultiSourceMapSession(HeadlessRenderTests.Viewport());
        BindOneBranch(session, new RenamedSource("a"));
        session.Start();
        using var frame = await AcquireAsync(session, f => f.IsComplete);
        await session.DisposeAsync();
        using var surface = SkiaRenderSurface.CreateOwned(frame.Viewport.Metrics);
        surface.Canvas.Clear(SKColors.Transparent);
        frame.Render(surface);
        Assert.False(surface.IsFaulted);
        AssertFillReference(Pixels(surface));
        using var image = surface.OwnedSurface!.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        Assert.True(data.Size > 0);
        using var decoded = SKBitmap.Decode(data);
        Assert.Contains(decoded.Pixels, p => p.Alpha != 0);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FrameContract_FreshSessionsDoNotShareExhaustedTickets()
    {
        for (int i = 0; i < 3; i++)
            await D0b2_A7_TicketMaxValueTransitionsToSynchronousReadmissionWithoutStuckState();
    }
}
