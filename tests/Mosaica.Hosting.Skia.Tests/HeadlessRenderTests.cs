using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.Rendering.Skia;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class HeadlessRenderTests
{
    [Fact]
    public async Task FrameIsNullUntilSourceAndStyleAreConfigured()
    {
        await using var session = new MapSession(Viewport());
        session.Start();

        using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
        Assert.Null(session.TryAcquireFrame());
        Assert.False(surface.IsFaulted);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReadyFrameOwnsItsLeasePastSessionDispose()
    {
        await using var session = new MapSession(Viewport());
        session.SetSource(new DataSource());
        session.SetStyle(StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#ff0000\",\"fill-opacity\":1}}]}"));
        session.Start();

        MapFrame? frame = null;
        for (var attempt = 0; attempt < 100 && frame is null; attempt++)
        {
            frame = session.TryAcquireFrame();
            if (frame is null) await Task.Delay(10);
        }

        if (frame is null && session.CurrentHandleForTesting is { } diagnosticHandle)
        {
            var outcomes = new List<TileLoadOutcomeKind>();
            foreach (var placement in session.PlacementsForTesting.DistinctBy(static item => item.Tile))
            {
                outcomes.Add((await diagnosticHandle.WaitForOutcomeAsync(placement.Tile)).Kind);
            }

            Assert.Fail(string.Join(",", outcomes));
        }

        Assert.NotNull(frame);
        await session.DisposeAsync();
        using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
        surface.Canvas.Clear(SkiaSharp.SKColors.Transparent);
        frame!.Render(surface);
        Assert.False(surface.IsFaulted);
        using var image = surface.OwnedSurface!.Snapshot();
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

        // The headless gate must observe the owned vertical slice after the
        // actual PNG boundary too, not only the in-memory Skia surface.  This
        // keeps an accidentally blank/invalid encoder path from passing the
        // geometry assertion above.
        using var encoded = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        Assert.NotNull(encoded);
        Assert.True(encoded!.Size > 0);
        using var decoded = SkiaSharp.SKBitmap.Decode(encoded);
        Assert.NotNull(decoded);
        var decodedNonBackground = 0;
        for (var y = 0; y < decoded.Height; y++)
        {
            for (var x = 0; x < decoded.Width; x++)
            {
                if (decoded.GetPixel(x, y).Alpha != 0)
                {
                    decodedNonBackground++;
                }
            }
        }

        Assert.True(decodedNonBackground > 0);
        frame.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RenderUsesCapturedFrameWithoutReacquiringRuntimePermit()
    {
        const string json =
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#ff0000\",\"fill-opacity\":1}}]}";
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("base"));
        await using var session = new MapSession(Viewport());
        session.SetSource(new DataSource());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        session.Start();

        var bridge = (IMapSessionDiagnosticsBridge)session;
        var runtime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);
        var handle = session.CurrentHandleForTesting;
        Assert.NotNull(handle);
        foreach (var placement in session.PlacementsForTesting.DistinctBy(static item => item.Tile))
        {
            await handle.WaitForOutcomeAsync(placement.Tile);
        }

        var acquireCountBefore = runtime.FramePermitGateAcquireCount;
        var frame = session.TryAcquireFrame();
        Assert.NotNull(frame);
        var acquireCount = runtime.FramePermitGateAcquireCount;
        var stages = new List<string>();
        MapFrame.RenderStageObserverForTesting = stages.Add;
        try
        {
            using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
            // Exercise the same captured frame with more than one placement.
            // Render must remain draw-only: the permit is acquired once while
            // the frame is built, regardless of the number of tile draws.
            var placementCount = session.PlacementsForTesting.Count;
            Assert.True(placementCount > 1);
            for (var iteration = 0; iteration < Math.Max(2, placementCount); iteration++)
            {
                surface.Canvas.Clear(SkiaSharp.SKColors.Transparent);
                frame.Render(surface);
            }
        }
        finally
        {
            MapFrame.RenderStageObserverForTesting = null;
        }

        Assert.Equal(1, acquireCount - acquireCountBefore);
        Assert.Equal(acquireCount, runtime.FramePermitGateAcquireCount);
        Assert.True(stages.Count(static stage => stage == "DrawTile") > 1);
        Assert.DoesNotContain(stages, static stage =>
            stage is "PrepareFrame" or "FeatureLease" or "AssetResolve" or "Decode" or "Fetch");
        frame.Dispose();
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A13_TryAcquireFrameUsesOnePermitForSmallAndLargeSymbolWorkAndRenderIsDrawOnly(bool holdVisibleTile)
    {
        await using var small = await PermitGateFixture.CreateAsync(featureCount: 1, holdVisibleTile);
        await using var many = await PermitGateFixture.CreateAsync(featureCount: 12);

        if (holdVisibleTile) await small.WaitForOtherTilesAsync();
        var captured = new List<MapSessionFrameObservation>();
        ((IMapSessionDiagnosticsBridge)small.Session).SetFrameObserver(captured.AddRange);

        var acquireSmall = small.AcquireFrameAsync();
        if (holdVisibleTile)
        {
            Assert.False(acquireSmall.IsCompleted);
            Assert.Empty(captured);
            small.Source.ReleaseVisibleTile();
        }
        using var smallFrame = await acquireSmall;
        using var manyFrame = await many.AcquireFrameAsync();
        Assert.Contains(captured, observation => observation.Placement.Tile == small.Source.HeldTile && observation.Included);
        Assert.Equal(4, captured.Count(observation => observation.Included));

        var smallPermitDelta = small.LastAcquirePermitDelta;
        var manyPermitDelta = many.LastAcquirePermitDelta;
        Assert.Equal(1, smallPermitDelta);
        Assert.Equal(smallPermitDelta, manyPermitDelta);
        Assert.True(many.PreparedLabelCountForFirstTile() > small.PreparedLabelCountForFirstTile());

        using var smallSurface = SkiaRenderSurface.CreateOwned(small.Session.Viewport.Metrics);
        using var manySurface = SkiaRenderSurface.CreateOwned(many.Session.Viewport.Metrics);
        var smallSessionBeforeRender = small.Session.TryAcquireFrameCountForTesting;
        var manySessionBeforeRender = many.Session.TryAcquireFrameCountForTesting;
        var smallSourceWorkBeforeRender = small.Coordinator.SourceWorkCount;
        var smallPrepareWorkBeforeRender = small.Coordinator.PrepareWorkCount;
        var manySourceWorkBeforeRender = many.Coordinator.SourceWorkCount;
        var manyPrepareWorkBeforeRender = many.Coordinator.PrepareWorkCount;
        var smallPermitBeforeRender = small.Runtime.FramePermitGateAcquireCount;
        var manyPermitBeforeRender = many.Runtime.FramePermitGateAcquireCount;
        var smallBeforeRender = small.Counters.Snapshot(small.Source.FetchCount);
        var manyBeforeRender = many.Counters.Snapshot(many.Source.FetchCount);

        var stages = new List<string>();
        var previousObserver = MapFrame.RenderStageObserverForTesting;
        MapFrame.RenderStageObserverForTesting = stages.Add;
        try
        {
            smallFrame.Render(smallSurface);
            manyFrame.Render(manySurface);
        }
        finally
        {
            MapFrame.RenderStageObserverForTesting = previousObserver;
        }

        AssertNonTransparentPixels(smallSurface);
        AssertNonTransparentPixels(manySurface);

        Assert.Equal(smallBeforeRender, small.Counters.Snapshot(small.Source.FetchCount));
        Assert.Equal(manyBeforeRender, many.Counters.Snapshot(many.Source.FetchCount));
        Assert.Equal(smallSessionBeforeRender, small.Session.TryAcquireFrameCountForTesting);
        Assert.Equal(manySessionBeforeRender, many.Session.TryAcquireFrameCountForTesting);
        Assert.Equal(smallSourceWorkBeforeRender, small.Coordinator.SourceWorkCount);
        Assert.Equal(smallPrepareWorkBeforeRender, small.Coordinator.PrepareWorkCount);
        Assert.Equal(manySourceWorkBeforeRender, many.Coordinator.SourceWorkCount);
        Assert.Equal(manyPrepareWorkBeforeRender, many.Coordinator.PrepareWorkCount);
        Assert.Equal(smallPermitBeforeRender, small.Runtime.FramePermitGateAcquireCount);
        Assert.Equal(manyPermitBeforeRender, many.Runtime.FramePermitGateAcquireCount);
        Assert.Contains("DrawTile", stages);
        Assert.Contains("DrawLabels", stages);
        Assert.DoesNotContain(stages, static stage =>
            stage is "PrepareFrame" or "FeatureLease" or "AssetResolve" or "Decode" or "Fetch");
    }

    private static void AssertNonTransparentPixels(SkiaRenderSurface surface)
    {
        using var image = surface.OwnedSurface!.Snapshot();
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

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("BeginFrame")]
    [InlineData("DrawTile")]
    [InlineData("DrawLabels")]
    public async Task A2_RenderStageFailureKeepsTheExactTerminalBoundary(string failingStage)
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#ff0000\"}}]}"u8,
            new StyleBaseLocation("base"));
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink));
        session.SetSource(new DataSource());
        session.Start();
        try
        {
            var handle = session.CurrentHandleForTesting;
            Assert.NotNull(handle);
            foreach (var placement in session.PlacementsForTesting.DistinctBy(static item => item.Tile))
            {
                await handle!.WaitForOutcomeAsync(placement.Tile).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }

            using var frame = session.TryAcquireFrame();
            Assert.NotNull(frame);
            Assert.True(frame!.HasResolvedLabelPlanForTesting);
            var previous = MapFrame.RenderStageObserverForTesting;
            MapFrame.RenderStageObserverForTesting = stage =>
            {
                if (stage == failingStage)
                {
                    throw new InvalidOperationException(failingStage + " failure");
                }
            };
            try
            {
                using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
                Assert.Throws<InvalidOperationException>(() => frame.Render(surface));
            }
            finally
            {
                MapFrame.RenderStageObserverForTesting = previous;
            }

            var bundle = Assert.Single(collector.GetExport().PresentationFrameBundles);
            var expected = failingStage == "DrawLabels"
                ? LabelPresentationTerminalReason.LabelDrawFailed
                : LabelPresentationTerminalReason.FrameRenderAbortedBeforeLabels;
            Assert.Equal(expected, bundle.PresentationSnapshot.TerminalReason);
            Assert.DoesNotContain(
                bundle.PresentationSnapshot.Events,
                static @event => @event.Stage == LabelDiagnosticStage.D9Skia);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A2_MapFrameConstructorFailureIsAControlAndNotFrameUnavailable()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\"}]}"u8,
            new StyleBaseLocation("base"));
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink));
        session.SetSource(new DataSource());
        session.Start();
        var previous = MapFrame.ConstructorObserverForTesting;
        MapFrame.ConstructorObserverForTesting = () =>
            throw new InvalidOperationException("constructor failure");
        try
        {
            var handle = session.CurrentHandleForTesting;
            Assert.NotNull(handle);
            foreach (var placement in session.PlacementsForTesting.DistinctBy(static item => item.Tile))
            {
                await handle!.WaitForOutcomeAsync(placement.Tile).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }

            Assert.Throws<InvalidOperationException>(() => session.TryAcquireFrame());
            var export = collector.GetExport();
            Assert.Empty(export.PresentationFrameBundles);
            Assert.Equal(1, export.PresentationControlState.ConstructorFailureCount);
            Assert.Equal(0, export.PresentationControlState.FrameUnavailableCount);
            Assert.Contains(collector.PresentationControls, static control =>
                control.Reason == LabelPresentationTerminalReason.ConstructorFailure);
        }
        finally
        {
            MapFrame.ConstructorObserverForTesting = previous;
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_SameHostingFrameAcquisitionsKeepIndependentExactPresentationLeases()
    {
        await RunSameHostingFrameLeaseScenarioAsync(includeRejectedPair: true);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_SameHostingFrameLeaseScenarioIsDeterministicForOneHundredInProcessIterations()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            await RunSameHostingFrameLeaseScenarioAsync(includeRejectedPair: true, iteration);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_AndRetiredRuntimeCallbackRemainIsolatedInBothAdjacentOrders()
    {
        for (var iteration = 0; iteration < 20; iteration++)
        {
            await new MapSessionTests().RetiredRuntimeCallbackCannotInvalidateTheNewSourceGeneration();
            await RunSameHostingFrameLeaseScenarioAsync(includeRejectedPair: false);
        }

        for (var iteration = 0; iteration < 20; iteration++)
        {
            await RunSameHostingFrameLeaseScenarioAsync(includeRejectedPair: false);
            await new MapSessionTests().RetiredRuntimeCallbackCannotInvalidateTheNewSourceGeneration();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("null", 1)]
    [InlineData("null", 2)]
    [InlineData("null", 3)]
    [InlineData("null", 4)]
    [InlineData("throw", 1)]
    [InlineData("throw", 2)]
    [InlineData("throw", 3)]
    [InlineData("throw", 4)]
    public async Task A13_SameFrameAcquisitionHarness_CleansPartialCandidates(
        string failureKind,
        int failureOrdinal)
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}"u8,
            new StyleBaseLocation("same-frame-partial"));
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink));
        session.SetSource(new DataSource());
        session.Start();
        var observations = new List<AcquisitionObservation>();
        var claimed = new HashSet<long>();
        var acquiredFrameIds = new string?[4];
        try
        {
            await WaitForCurrentCoverageAsync(session);
            var exception = await Record.ExceptionAsync(async () =>
                await AcquireSameHostingFrameCandidatesAsync(
                    iteration: 73,
                    candidateCount: 4,
                    maxAttempts: 1,
                    (_, _, ordinal) =>
                    {
                        if (ordinal == failureOrdinal)
                        {
                            if (failureKind == "throw")
                                throw new InvalidOperationException("partial acquisition");
                            return ValueTask.FromResult<MapFrame?>(null);
                        }
                        var frame = session.TryAcquireFrame();
                        acquiredFrameIds[ordinal - 1] = frame?.HostingFrame.ToString();
                        return ValueTask.FromResult(frame);
                    },
                    (candidate, attempt, ordinal) =>
                    {
                        var observation = ObserveTerminal(
                            collector,
                            candidate,
                            accepted: false,
                            acquisitionSequence: observations.Count + 1,
                            terminalAction: $"Partial{attempt}.{ordinal}.Dispose",
                            LabelPresentationTerminalReason.DisposedBeforeExecution,
                            candidate.Dispose,
                            claimed);
                        observations.Add(observation);
                        return observation;
                    },
                    (candidate, attempt, ordinal) =>
                    {
                        var observation = ObserveAlreadyTerminal(
                            collector,
                            candidate,
                            accepted: false,
                            acquisitionSequence: observations.Count + 1,
                            terminalAction: $"Partial{attempt}.{ordinal}.Fallback",
                            LabelPresentationTerminalReason.DisposedBeforeExecution,
                            claimed);
                        observations.Add(observation);
                        return observation;
                    }));

            Assert.NotNull(exception);
            Assert.Contains("iteration=73", exception.Message, StringComparison.Ordinal);
            Assert.Contains("attempt=1", exception.Message, StringComparison.Ordinal);
            Assert.Contains($"ordinal={failureOrdinal}", exception.Message, StringComparison.Ordinal);
            Assert.Contains($"frames={FormatOrdinalValues(acquiredFrameIds)}", exception.Message, StringComparison.Ordinal);
            Assert.Contains(
                $"acquisitions={FormatOrdinalValues(Enumerable.Range(1, 4).Select(ordinal => ordinal <= failureOrdinal ? (int?)ordinal : null).ToArray())}",
                exception.Message,
                StringComparison.Ordinal);
            Assert.Contains(
                $"terminalObservations={FormatOrdinalValues(Enumerable.Range(0, 4).Select(index => index < observations.Count ? (long?)observations[index].SnapshotSequence : null).ToArray())}",
                exception.Message,
                StringComparison.Ordinal);
            Assert.Equal(0, collector.ActiveScopeCount);
            Assert.Equal(
                observations.Select(static item => item.SnapshotSequence).Order(),
                collector.GetExport().PresentationFrameBundles
                    .Select(static bundle => bundle.SnapshotSequence).Order());
        }
        finally
        {
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("none")]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("fallback")]
    public async Task A13_SameFrameAcquisitionHarness_RejectsForcedMismatchAndContainsTerminalThrow(
        string terminalThrowMode)
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}"u8,
            new StyleBaseLocation("same-frame-mismatch"));
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink));
        session.SetSource(new DataSource());
        session.Start();
        var observations = new List<AcquisitionObservation>();
        var claimed = new HashSet<long>();
        var terminalThrew = 0;
        var canonicalTerminalCalls = 0;
        var recoveryCalls = 0;
        var acquiredLeases = new List<LabelPathPresentationLease>();
        var acquiredFrameIds = new Dictionary<(int Attempt, int Ordinal), string>();
        try
        {
            await WaitForCurrentCoverageAsync(session);
            var exception = await Record.ExceptionAsync(async () =>
                await AcquireSameHostingFrameCandidatesAsync(
                    iteration: 91,
                    candidateCount: 4,
                    maxAttempts: terminalThrowMode == "none" ? 2 : 1,
                    async (_, attempt, ordinal) =>
                    {
                        if (ordinal == 4)
                        {
                            var before = session.PresentationRevisionForTesting;
                            var camera = session.Viewport.Camera;
                            session.SetCamera(new CameraState(
                                camera.CenterWorld,
                                camera.Zoom + 1,
                                camera.BearingDegrees,
                                camera.PaddingLogical));
                            await WaitForCurrentCoverageAsync(session);
                            await WaitUntilAsync(() => session.PresentationRevisionForTesting > before);
                        }
                        var frame = session.TryAcquireFrame();
                        if (frame is not null)
                        {
                            acquiredFrameIds[(attempt, ordinal)] = frame.HostingFrame.ToString() ?? "null";
                            if (frame.PresentationLeaseForTesting is { } lease) acquiredLeases.Add(lease);
                        }
                        return await ValueTask.FromResult(frame);
                    },
                    (candidate, attempt, ordinal) =>
                    {
                        Interlocked.Increment(ref canonicalTerminalCalls);
                        if (terminalThrowMode == "fallback" && ordinal == 1)
                            throw new InvalidOperationException("terminal fallback");
                        var observation = ObserveTerminal(
                            collector,
                            candidate,
                            accepted: false,
                            acquisitionSequence: observations.Count + 1,
                            terminalAction: $"Mismatch{attempt}.{ordinal}.Dispose",
                            LabelPresentationTerminalReason.DisposedBeforeExecution,
                            candidate.Dispose,
                            claimed);
                        observations.Add(observation);
                        return observation;
                    },
                    (candidate, attempt, ordinal) =>
                    {
                        Interlocked.Increment(ref recoveryCalls);
                        var observation = ObserveAlreadyTerminal(
                            collector,
                            candidate,
                            accepted: false,
                            acquisitionSequence: observations.Count + 1,
                            terminalAction: $"Mismatch{attempt}.{ordinal}.Fallback",
                            LabelPresentationTerminalReason.DisposedBeforeExecution,
                            claimed);
                        observations.Add(observation);
                        return observation;
                    },
                    terminalThrowMode is "none" or "fallback"
                        ? null
                        : (candidate, attempt, ordinal, terminate) =>
                        {
                            if (Interlocked.Exchange(ref terminalThrew, 1) != 0) return terminate();
                            if (terminalThrowMode == "before")
                                throw new InvalidOperationException("terminal interceptor before");
                            var observation = terminate();
                            throw new InvalidOperationException("terminal interceptor after");
                        }));

            Assert.NotNull(exception);
            Assert.Contains("iteration=91", exception.Message, StringComparison.Ordinal);
            Assert.Contains(terminalThrowMode == "none" ? "lastAttempt=2" : "attempt=1", exception.Message, StringComparison.Ordinal);
            Assert.Contains($"ordinal={(terminalThrowMode == "none" ? 4 : 1)}", exception.Message, StringComparison.Ordinal);
            var diagnosticAttempt = terminalThrowMode == "none" ? 2 : 1;
            Assert.Contains(
                $"frames={FormatOrdinalValues(Enumerable.Range(1, 4).Select(ordinal => acquiredFrameIds[(diagnosticAttempt, ordinal)]).ToArray())}",
                exception.Message,
                StringComparison.Ordinal);
            Assert.Contains(
                $"acquisitions={FormatOrdinalValues(Enumerable.Range(1, 4).Select(ordinal => ((diagnosticAttempt - 1) * 4) + ordinal).ToArray())}",
                exception.Message,
                StringComparison.Ordinal);
            Assert.Contains(
                $"terminalObservations={FormatOrdinalValues(observations.Where(observation => observation.TerminalAction.StartsWith($"Mismatch{diagnosticAttempt}.", StringComparison.Ordinal)).Select(static observation => (long?)observation.SnapshotSequence).ToArray())}",
                exception.Message,
                StringComparison.Ordinal);
            if (terminalThrowMode == "after")
            {
                Assert.Contains("cleanupFailures=[]", exception.Message, StringComparison.Ordinal);
                Assert.Equal(4, canonicalTerminalCalls);
                Assert.Equal(0, recoveryCalls);
            }
            Assert.Equal(0, collector.ActiveScopeCount);
            Assert.All(acquiredLeases, static lease => Assert.False(lease.IsActive));
            var exportSequences = collector.GetExport().PresentationFrameBundles
                .Select(static bundle => bundle.SnapshotSequence).ToArray();
            Assert.Equal(exportSequences.Length, exportSequences.Distinct().Count());
            Assert.Equal(exportSequences.Order(), observations.Select(static item => item.SnapshotSequence).Order());
        }
        finally
        {
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    private static async Task RunSameHostingFrameLeaseScenarioAsync(bool includeRejectedPair, int iteration = 0)
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}"u8,
            new StyleBaseLocation("same-frame-leases"));
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink));
        session.SetSource(new DataSource());
        session.Start();
        var observations = new List<AcquisitionObservation>();
        var claimedSnapshotSequences = new HashSet<long>();
        var promotionObservations = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var observationSequence = 0;
        session.FrameInvalidated += (_, args) => promotionObservations.Enqueue(
            $"{Interlocked.Increment(ref observationSequence)}:invalidated submission={args.SubmissionRevision} presentation={session.PresentationRevisionForTesting}");
        try
        {
            promotionObservations.Enqueue(
                $"{Interlocked.Increment(ref observationSequence)}:coverage-before submission={session.SubmissionRevision} presentation={session.PresentationRevisionForTesting}");
            await WaitForCurrentCoverageAsync(session);
            promotionObservations.Enqueue(
                $"{Interlocked.Increment(ref observationSequence)}:coverage-after submission={session.SubmissionRevision} presentation={session.PresentationRevisionForTesting}");

            var sameFrameCandidates = await AcquireSameHostingFrameCandidatesAsync(
                iteration,
                includeRejectedPair ? 4 : 3,
                maxAttempts: 100,
                (_, _, _) => ValueTask.FromResult(session.TryAcquireFrame()),
                (candidate, attempt, ordinal) =>
                {
                    var observation = ObserveTerminal(
                        collector,
                        candidate,
                        accepted: false,
                        acquisitionSequence: observations.Count + 1,
                        terminalAction: $"SearchAttempt{attempt}Candidate{ordinal}.Dispose",
                        LabelPresentationTerminalReason.DisposedBeforeExecution,
                        candidate.Dispose,
                        claimedSnapshotSequences);
                    observations.Add(observation);
                    return observation;
                },
                (candidate, attempt, ordinal) =>
                {
                    var observation = ObserveAlreadyTerminal(
                        collector,
                        candidate,
                        accepted: false,
                        acquisitionSequence: observations.Count + 1,
                        terminalAction: $"SearchAttempt{attempt}Candidate{ordinal}.Fallback",
                        LabelPresentationTerminalReason.DisposedBeforeExecution,
                        claimedSnapshotSequences);
                    observations.Add(observation);
                    return observation;
                });

            using var frameA = sameFrameCandidates[0];
            using var frameB = sameFrameCandidates[1];
            Assert.Equal(frameA.HostingFrame, frameB.HostingFrame);
            var leaseA = Assert.IsType<LabelPathPresentationLease>(frameA.PresentationLeaseForTesting);
            var leaseB = Assert.IsType<LabelPathPresentationLease>(frameB.PresentationLeaseForTesting);
            Assert.NotSame(leaseA, leaseB);
            Assert.True(leaseA.IsActive);
            Assert.True(leaseB.IsActive);

            using var frameC = sameFrameCandidates[2];
            var leaseC = Assert.IsType<LabelPathPresentationLease>(frameC.PresentationLeaseForTesting);
            Assert.Equal(frameA.HostingFrame, frameC.HostingFrame);
            Assert.NotSame(leaseA, leaseC);
            Assert.NotSame(leaseB, leaseC);

            HostingFrameId? rejectedHostingFrame = null;
            if (includeRejectedPair)
            {
                // Capture a fourth lease on the accepted hosting frame, then
                // force a new submission between the two candidates.  The
                // pair is deterministically rejected because its hosting
                // frames differ; rejectedA is the legitimate fourth bundle
                // that the old hosting-frame-wide count misattributed.
                var rejectedA = sameFrameCandidates[3];
                promotionObservations.Enqueue(
                    $"{Interlocked.Increment(ref observationSequence)}:rejectedA submission={session.SubmissionRevision} presentation={session.PresentationRevisionForTesting} A={frameA.HostingFrame} B={frameB.HostingFrame} C={frameC.HostingFrame} rejectedA={rejectedA.HostingFrame}");
                Assert.True(
                    frameA.HostingFrame == rejectedA.HostingFrame,
                    $"iteration={iteration}; {string.Join(" | ", promotionObservations)}");
                var rejectedLeaseA = Assert.IsType<LabelPathPresentationLease>(rejectedA.PresentationLeaseForTesting);
                Assert.NotSame(leaseA, rejectedLeaseA);
                Assert.NotSame(leaseB, rejectedLeaseA);
                Assert.NotSame(leaseC, rejectedLeaseA);
                rejectedHostingFrame = Assert.IsType<HostingFrameId>(rejectedA.HostingFrame);
                var camera = session.Viewport.Camera;
                session.SetCamera(new CameraState(
                    camera.CenterWorld,
                    camera.Zoom + 1,
                    camera.BearingDegrees,
                    camera.PaddingLogical));
                await WaitForCurrentCoverageAsync(session);
                var rejectedB = await AcquireFrameAsync(session);
                Assert.NotEqual(rejectedA.HostingFrame, rejectedB.HostingFrame);

                observations.Add(ObserveTerminal(
                    collector,
                    rejectedA,
                    accepted: false,
                    acquisitionSequence: observations.Count + 1,
                    terminalAction: "RejectedA.Dispose",
                    LabelPresentationTerminalReason.DisposedBeforeExecution,
                    rejectedA.Dispose,
                    claimedSnapshotSequences));
                observations.Add(ObserveTerminal(
                    collector,
                    rejectedB,
                    accepted: false,
                    acquisitionSequence: observations.Count + 1,
                    terminalAction: "RejectedB.Dispose",
                    LabelPresentationTerminalReason.DisposedBeforeExecution,
                    rejectedB.Dispose,
                    claimedSnapshotSequences));
            }

            using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
            observations.Add(ObserveTerminal(
                collector,
                frameA,
                accepted: true,
                acquisitionSequence: observations.Count + 1,
                terminalAction: "A.Render",
                LabelPresentationTerminalReason.NoLabelPlacements,
                () => frameA.Render(surface),
                claimedSnapshotSequences));
            Assert.False(leaseA.IsActive);
            Assert.True(leaseB.IsActive);
            Assert.True(leaseC.IsActive);
            Assert.Equal(2, collector.ActiveScopeCount);

            observations.Add(ObserveTerminal(
                collector,
                frameB,
                accepted: true,
                acquisitionSequence: observations.Count + 1,
                terminalAction: "B.Render",
                LabelPresentationTerminalReason.NoLabelPlacements,
                () => frameB.Render(surface),
                claimedSnapshotSequences));
            Assert.False(leaseB.IsActive);
            Assert.True(leaseC.IsActive);
            Assert.Equal(1, collector.ActiveScopeCount);
            observations.Add(ObserveTerminal(
                collector,
                frameC,
                accepted: true,
                acquisitionSequence: observations.Count + 1,
                terminalAction: "C.Dispose",
                LabelPresentationTerminalReason.DisposedBeforeExecution,
                frameC.Dispose,
                claimedSnapshotSequences));
            Assert.Equal(0, collector.ActiveScopeCount);

            var accepted = observations.Where(static observation => observation.Accepted).ToArray();
            Assert.Equal(3, accepted.Length);
            Assert.Equal(3, accepted.Select(static observation => observation.SnapshotSequence).Distinct().Count());
            Assert.All(accepted, static observation => Assert.Equal(1, observation.BundleCount));
            Assert.Equal(frameA.HostingFrame, accepted[0].HostingFrame);
            Assert.Equal(frameB.HostingFrame, accepted[1].HostingFrame);
            Assert.Equal(frameC.HostingFrame, accepted[2].HostingFrame);
            Assert.Equal(
                2,
                accepted.Count(observation =>
                    observation.TerminalReason == LabelPresentationTerminalReason.NoLabelPlacements));
            Assert.Single(
                accepted,
                observation => observation.TerminalReason
                    == LabelPresentationTerminalReason.DisposedBeforeExecution);
            Assert.All(
                accepted.Where(observation =>
                    observation.TerminalReason == LabelPresentationTerminalReason.NoLabelPlacements),
                observation => Assert.Contains(
                    observation.Bundle.PresentationSnapshot.Events,
                    @event => @event.Stage is LabelDiagnosticStage.D8Command or LabelDiagnosticStage.D9Skia));

            AssertNoAdditionalBundle(collector, () => frameA.Render(surface));
            AssertNoAdditionalBundle(collector, frameA.Dispose);
            AssertNoAdditionalBundle(collector, frameB.Dispose);
            AssertNoAdditionalBundle(collector, frameC.Dispose);

            if (includeRejectedPair)
            {
                var rejected = observations.Where(static observation => !observation.Accepted).ToArray();
                Assert.True(rejected.Length >= 2);
                Assert.All(rejected, static observation =>
                    Assert.Equal(LabelPresentationTerminalReason.DisposedBeforeExecution, observation.TerminalReason));
                var sameHostingFrameRejected = Assert.Single(
                    rejected,
                    observation => observation.TerminalAction == "RejectedA.Dispose");
                Assert.Equal(rejectedHostingFrame, sameHostingFrameRejected.HostingFrame);
                Assert.Equal(accepted[0].HostingFrame, sameHostingFrameRejected.HostingFrame);

                var allBundlesForAcceptedHostingFrame = collector.GetExport().PresentationFrameBundles
                    .Where(bundle => bundle.HostingFrame == accepted[0].HostingFrame)
                    .ToArray();
                var rejectedForAcceptedHostingFrame = rejected
                    .Where(observation => observation.HostingFrame == accepted[0].HostingFrame)
                    .ToArray();
                Assert.Equal(accepted.Length + rejectedForAcceptedHostingFrame.Length, allBundlesForAcceptedHostingFrame.Length);
                Assert.Contains(
                    allBundlesForAcceptedHostingFrame,
                    bundle => bundle.SnapshotSequence == sameHostingFrameRejected.SnapshotSequence);
                Assert.Equal(
                    accepted.Concat(rejectedForAcceptedHostingFrame)
                        .Select(static observation => observation.SnapshotSequence)
                        .Order()
                        .ToArray(),
                    allBundlesForAcceptedHostingFrame
                        .Select(static bundle => bundle.SnapshotSequence)
                        .Order()
                        .ToArray());

                using var racedFrame = await AcquireFrameAsync(session);
                using var racedSurface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
                observations.Add(await ObserveConcurrentTerminalAsync(
                    collector,
                    racedFrame,
                    racedSurface,
                    acquisitionSequence: observations.Count + 1,
                    claimedSnapshotSequences));
                AssertNoAdditionalBundle(collector, racedFrame.Dispose);
            }

            Assert.Equal(observations.Count, claimedSnapshotSequences.Count);
            Assert.Equal(0, collector.ActiveScopeCount);
        }
        finally
        {
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, session.ActiveTargetCancellationCountForTesting);
            Assert.Equal(0, session.RawShutdownTaskCountForTesting);
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            Assert.False(LabelPathDiagnosticRegistry.TryGet(sink, out _));
            collector.Retire();
        }
    }

    private static async Task WaitForCurrentCoverageAsync(MapSession session)
    {
        var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(session.CurrentHandleForTesting);
        foreach (var placement in session.PlacementsForTesting.DistinctBy(static item => item.Tile))
        {
            await handle.WaitForOutcomeAsync(placement.Tile).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task<MapFrame> AcquireFrameAsync(MapSession session)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (session.TryAcquireFrame() is { } frame) return frame;
            await Task.Delay(10);
        }

        return Assert.IsType<MapFrame>(session.TryAcquireFrame());
    }

    private static async Task<MapFrame[]> AcquireSameHostingFrameCandidatesAsync(
        int iteration,
        int candidateCount,
        int maxAttempts,
        Func<int, int, int, ValueTask<MapFrame?>> acquire,
        Func<MapFrame, int, int, AcquisitionObservation> terminal,
        Func<MapFrame, int, int, AcquisitionObservation> recoverTerminal,
        Func<MapFrame, int, int, Func<AcquisitionObservation>, AcquisitionObservation>? terminalInterceptor = null)
    {
        string[] lastFrameIds = [];
        int?[] lastAcquisitionSequences = [];
        long?[] lastTerminalObservationSequences = [];
        var lastFailureOrdinal = 0;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var candidates = new MapFrame?[candidateCount];
            var acquisitionSequences = new int?[candidateCount];
            var terminalObservationSequences = new long?[candidateCount];
            Exception? failure = null;
            var failureOrdinal = 0;
            for (var ordinal = 1; ordinal <= candidateCount; ordinal++)
            {
                acquisitionSequences[ordinal - 1] = ((attempt - 1) * candidateCount) + ordinal;
                try
                {
                    candidates[ordinal - 1] = await acquire(iteration, attempt, ordinal);
                    if (candidates[ordinal - 1] is null)
                    {
                        failureOrdinal = ordinal;
                        break;
                    }
                }
                catch (Exception exception)
                {
                    failure = exception;
                    failureOrdinal = ordinal;
                    break;
                }
            }

            lastFrameIds = candidates
                .Select(static candidate => candidate?.HostingFrame.ToString() ?? "null")
                .ToArray();
            lastAcquisitionSequences = acquisitionSequences;
            if (failure is null
                && candidates.All(static candidate => candidate is not null)
                && candidates.Skip(1).All(candidate =>
                    candidate!.HostingFrame == candidates[0]!.HostingFrame))
            {
                return candidates.Select(static candidate => candidate!).ToArray();
            }

            if (failureOrdinal == 0)
            {
                failureOrdinal = Array.FindIndex(
                    candidates,
                    candidate => candidate is null || candidate.HostingFrame != candidates[0]!.HostingFrame) + 1;
            }
            lastFailureOrdinal = failureOrdinal;

            Exception? terminalFailure = null;
            var terminalFailureOrdinal = 0;
            var cleanupFailures = new List<string>();
            for (var index = 0; index < candidates.Length; index++)
            {
                var candidate = candidates[index];
                if (candidate is null) continue;
                AcquisitionObservation? observation = null;
                AcquisitionObservation TerminateOnce()
                {
                    if (observation is not null) return observation;
                    observation = terminal(candidate, attempt, index + 1);
                    return observation;
                }
                try
                {
                    observation = terminalInterceptor is null
                        ? TerminateOnce()
                        : terminalInterceptor(candidate, attempt, index + 1, TerminateOnce);
                }
                catch (Exception exception)
                {
                    terminalFailure ??= exception;
                    if (terminalFailureOrdinal == 0) terminalFailureOrdinal = index + 1;
                    if (observation is null) try
                    {
                        observation = candidate.PresentationLeaseForTesting is { IsActive: true }
                            ? TerminateOnce()
                            : recoverTerminal(candidate, attempt, index + 1);
                    }
                    catch (Exception fallbackException)
                    {
                        cleanupFailures.Add($"ordinal={index + 1}:{fallbackException.GetType().Name}");
                        try { candidate.Dispose(); }
                        catch (Exception disposeException)
                        {
                            cleanupFailures.Add($"ordinal={index + 1}:dispose:{disposeException.GetType().Name}");
                        }
                        try { observation = recoverTerminal(candidate, attempt, index + 1); }
                        catch (Exception recoveryException)
                        {
                            cleanupFailures.Add($"ordinal={index + 1}:recovery:{recoveryException.GetType().Name}");
                        }
                    }
                }
                terminalObservationSequences[index] = observation?.SnapshotSequence;
            }
            lastTerminalObservationSequences = terminalObservationSequences;

            if (failure is not null || terminalFailure is not null)
            {
                var diagnosticOrdinal = failure is not null ? failureOrdinal : terminalFailureOrdinal;
                throw new InvalidOperationException(
                    $"Same-frame acquisition failed: iteration={iteration}, attempt={attempt}, ordinal={diagnosticOrdinal}, "
                    + $"frames={FormatOrdinalValues(lastFrameIds)}, acquisitions={FormatOrdinalValues(acquisitionSequences)}, "
                    + $"terminalObservations={FormatOrdinalValues(terminalObservationSequences)}, cleanupFailures=[{string.Join(", ", cleanupFailures)}].",
                    failure ?? terminalFailure);
            }

            await Task.Yield();
        }

        throw new TimeoutException(
            $"Same-frame acquisition exhausted: iteration={iteration}, attempt={maxAttempts}, lastAttempt={maxAttempts}, ordinal={lastFailureOrdinal}, "
            + $"frames={FormatOrdinalValues(lastFrameIds)}, acquisitions={FormatOrdinalValues(lastAcquisitionSequences)}, "
            + $"terminalObservations={FormatOrdinalValues(lastTerminalObservationSequences)}.");
    }

    private static string FormatOrdinalValues<T>(IReadOnlyList<T> values) =>
        $"[{string.Join(", ", values.Select((value, index) => $"{index + 1}:{(value is null ? "null" : value.ToString())}"))}]";

    private static AcquisitionObservation ObserveTerminal(
        LabelPathDiagnosticCollector collector,
        MapFrame frame,
        bool accepted,
        int acquisitionSequence,
        string terminalAction,
        LabelPresentationTerminalReason expectedReason,
        Action terminal,
        ISet<long> claimedSnapshotSequences)
    {
        var lease = Assert.IsType<LabelPathPresentationLease>(frame.PresentationLeaseForTesting);
        Assert.True(lease.IsActive);
        var before = collector.GetExport().PresentationFrameBundles
            .Select(static bundle => bundle.SnapshotSequence)
            .ToHashSet();

        terminal();

        var added = collector.GetExport().PresentationFrameBundles
            .Where(bundle => !before.Contains(bundle.SnapshotSequence))
            .ToArray();
        var bundle = Assert.Single(added);
        Assert.True(claimedSnapshotSequences.Add(bundle.SnapshotSequence));
        Assert.Equal(frame.HostingFrame, bundle.HostingFrame);
        Assert.Equal(expectedReason, bundle.PresentationSnapshot.TerminalReason);
        Assert.False(lease.IsActive);
        return new AcquisitionObservation(
            acquisitionSequence,
            Assert.IsType<HostingFrameId>(frame.HostingFrame),
            frame,
            lease,
            accepted,
            terminalAction,
            bundle.SnapshotSequence,
            bundle.PresentationSnapshot.TerminalReason,
            added.Length,
            bundle);
    }

    private static AcquisitionObservation ObserveAlreadyTerminal(
        LabelPathDiagnosticCollector collector,
        MapFrame frame,
        bool accepted,
        int acquisitionSequence,
        string terminalAction,
        LabelPresentationTerminalReason expectedReason,
        ISet<long> claimedSnapshotSequences)
    {
        var lease = Assert.IsType<LabelPathPresentationLease>(frame.PresentationLeaseForTesting);
        Assert.False(lease.IsActive);
        var bundle = Assert.Single(
            collector.GetExport().PresentationFrameBundles,
            item => !claimedSnapshotSequences.Contains(item.SnapshotSequence));
        Assert.True(claimedSnapshotSequences.Add(bundle.SnapshotSequence));
        Assert.Equal(frame.HostingFrame, bundle.HostingFrame);
        Assert.Equal(expectedReason, bundle.PresentationSnapshot.TerminalReason);
        return new AcquisitionObservation(
            acquisitionSequence,
            Assert.IsType<HostingFrameId>(frame.HostingFrame),
            frame,
            lease,
            accepted,
            terminalAction,
            bundle.SnapshotSequence,
            bundle.PresentationSnapshot.TerminalReason,
            BundleCount: 1,
            bundle);
    }

    private static void AssertNoAdditionalBundle(LabelPathDiagnosticCollector collector, Action terminal)
    {
        var before = collector.GetExport().PresentationFrameBundles
            .Select(static bundle => bundle.SnapshotSequence)
            .ToArray();
        terminal();
        Assert.Equal(
            before,
            collector.GetExport().PresentationFrameBundles
                .Select(static bundle => bundle.SnapshotSequence)
                .ToArray());
    }

    private static async Task<AcquisitionObservation> ObserveConcurrentTerminalAsync(
        LabelPathDiagnosticCollector collector,
        MapFrame frame,
        SkiaRenderSurface surface,
        int acquisitionSequence,
        ISet<long> claimedSnapshotSequences)
    {
        var lease = Assert.IsType<LabelPathPresentationLease>(frame.PresentationLeaseForTesting);
        Assert.True(lease.IsActive);
        var before = collector.GetExport().PresentationFrameBundles
            .Select(static bundle => bundle.SnapshotSequence)
            .ToHashSet();
        using var start = new ManualResetEventSlim();
        Exception? renderFailure = null;
        Exception? disposeFailure = null;
        var render = Task.Run(() =>
        {
            start.Wait();
            try { frame.Render(surface); }
            catch (ObjectDisposedException) { }
            catch (Exception exception) { renderFailure = exception; }
        });
        var dispose = Task.Run(() =>
        {
            start.Wait();
            try { frame.Dispose(); }
            catch (Exception exception) { disposeFailure = exception; }
        });
        start.Set();
        await Task.WhenAll(render, dispose).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(renderFailure);
        Assert.Null(disposeFailure);

        var added = collector.GetExport().PresentationFrameBundles
            .Where(bundle => !before.Contains(bundle.SnapshotSequence))
            .ToArray();
        var bundle = Assert.Single(added);
        Assert.True(claimedSnapshotSequences.Add(bundle.SnapshotSequence));
        Assert.Equal(frame.HostingFrame, bundle.HostingFrame);
        Assert.Contains(
            bundle.PresentationSnapshot.TerminalReason,
            new[]
            {
                LabelPresentationTerminalReason.NoLabelPlacements,
                LabelPresentationTerminalReason.DisposedBeforeExecution,
            });
        Assert.False(lease.IsActive);
        return new AcquisitionObservation(
            acquisitionSequence,
            Assert.IsType<HostingFrameId>(frame.HostingFrame),
            frame,
            lease,
            Accepted: true,
            TerminalAction: "RenderDisposeRace",
            bundle.SnapshotSequence,
            bundle.PresentationSnapshot.TerminalReason,
            added.Length,
            bundle);
    }

    private sealed record AcquisitionObservation(
        int AcquisitionSequence,
        HostingFrameId HostingFrame,
        MapFrame Frame,
        LabelPathPresentationLease Lease,
        bool Accepted,
        string TerminalAction,
        long SnapshotSequence,
        LabelPresentationTerminalReason TerminalReason,
        int BundleCount,
        PresentationFrameBundle Bundle);

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A13_PresentationCapacityReturnsRenderableFrameWithNullLeaseAndNoFallbackDiagnostics()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[]}"u8,
            new StyleBaseLocation("no-op-presentation"));
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver(), diagnosticSink: sink));
        session.SetSource(new DataSource());
        session.Start();
        var frames = new List<MapFrame>();
        try
        {
            var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(session.CurrentHandleForTesting);
            foreach (var placement in session.PlacementsForTesting.DistinctBy(static item => item.Tile))
            {
                await handle.WaitForOutcomeAsync(placement.Tile).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }

            for (var index = 0; index < LabelPathDiagnosticCollector.MaxActivePresentationScopes; index++)
            {
                frames.Add(Assert.IsType<MapFrame>(session.TryAcquireFrame()));
            }

            var hostingFrame = Assert.IsType<HostingFrameId>(frames[0].HostingFrame);
            var hostingEventCountBeforeNoOp = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Count(@event => @event.HostingFrame == hostingFrame);
            frames.Add(Assert.IsType<MapFrame>(session.TryAcquireFrame()));

            Assert.All(
                frames.Take(LabelPathDiagnosticCollector.MaxActivePresentationScopes),
                static frame => Assert.NotNull(frame.PresentationLeaseForTesting));
            var noOpFrame = frames[^1];
            Assert.Null(noOpFrame.PresentationLeaseForTesting);
            Assert.Equal(LabelPathDiagnosticCollector.MaxActivePresentationScopes, collector.ActiveScopeCount);
            Assert.Equal(1, collector.DroppedPresentationScopeCount);

            using var surface = SkiaRenderSurface.CreateOwned(session.Viewport.Metrics);
            noOpFrame.Render(surface);
            Assert.False(surface.IsFaulted);
            Assert.Equal(LabelPathDiagnosticCollector.MaxActivePresentationScopes, collector.ActiveScopeCount);
            Assert.Equal(
                hostingEventCountBeforeNoOp,
                collector.GetSnapshot()
                    .SelectMany(static snapshot => snapshot.Events)
                    .Count(@event => @event.HostingFrame == hostingFrame));
            Assert.Empty(collector.GetExport().PresentationFrameBundles);
        }
        finally
        {
            foreach (var frame in frames)
            {
                frame.Dispose();
            }

            Assert.Equal(0, collector.ActiveScopeCount);
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
    }

    [Fact]
    public void MapFrameDisposeReleasesEveryCapturedLeaseExactlyOnce()
    {
        var releases = 0;
        var tile = new TileId(0, 0, 0);
        var key = new PreparedTileKey(
            "source",
            tile,
            new TileContentRevision(1),
            1,
            RenderBackendKind.Skia);
        var lease = new PreparedTileLease<SkiaPreparedTile>(
            key,
            _ => new LeaseDrawPin<SkiaPreparedTile>(null!, static () => { }),
            _ => releases++);
        using var frame = new MapFrame(
            1,
            1,
            Viewport(),
            new SkiaTileRenderer(),
            Array.Empty<MapFrame.FrameItem>(),
            new[] { lease },
            labelPlan: null);

        frame.Dispose();
        frame.Dispose();
        Assert.Equal(1, releases);
        Assert.Equal(1, frame.DisposeCountForTesting);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ThrowingFrameObserverDoesNotBreakFrameOwnership()
    {
        await using var session = new MapSession(Viewport());
        session.SetSource(new DataSource());
        session.SetStyle(StyleCompiler.Compile(
            "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"land\",\"type\":\"fill\",\"source\":\"source\",\"source-layer\":\"land\",\"paint\":{\"fill-color\":\"#00ff00\"}}]}"));
        var bridge = (IMapSessionDiagnosticsBridge)session;
        bridge.SetFrameObserver(_ => throw new InvalidOperationException("diagnostic observer"));
        session.Start();

        MapFrame? frame = null;
        for (var attempt = 0; attempt < 100 && frame is null; attempt++)
        {
            frame = session.TryAcquireFrame();
            if (frame is null) await Task.Delay(10);
        }

        Assert.NotNull(frame);
        frame!.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FramePermitRejectsForeignThreadEvenWhileActive()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{},\"layers\":[]}"u8,
            new StyleBaseLocation("base"));
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        var bridge = (IMapSessionDiagnosticsBridge)session;
        var runtime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);
        Assert.True(runtime.TryAcquireFrameBuildPermit(out var permit));
        Assert.NotNull(permit);
        Assert.True(runtime.ValidateFrameBuildPermit(permit!));
        var foreignResult = await Task.Run(() => runtime.ValidateFrameBuildPermit(permit!));
        Assert.False(foreignResult);
        permit!.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task TwoFramePermitsRetainExternalRuntimeUntilBothRelease()
    {
        var context = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{},\"layers\":[]}"u8,
            new StyleBaseLocation("base"));
        await using var session = new MapSession(Viewport());
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        var bridge = (IMapSessionDiagnosticsBridge)session;
        var runtime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);
        Assert.True(runtime.TryAcquireFrameBuildPermit(out var first));
        Assert.True(runtime.TryAcquireFrameBuildPermit(out var second));
        runtime.RequestExternalRetirement();
        Assert.False(runtime.ExternalRetirementCompletion.IsCompleted);

        first!.Dispose();
        await Task.Delay(100);
        Assert.False(runtime.ExternalRetirementCompletion.IsCompleted);
        second!.Dispose();
        await runtime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
    }


    internal static ViewportSnapshot Viewport() =>
        new(
            new CameraState(
                WebMercator.Project(new LngLat(139.7, 35.6)),
                3,
                0,
                Insets.Zero),
            new ViewportMetrics(new SizeD(320, 240), 1.5));

    internal sealed class DataSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new("source", new TilePyramidSpec(0, 4, wrapX: true));

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromData(tile, MvtTile(
                "land",
                512,
                MvtFeature(3, [
                    MoveTo(1), ZigZag(1), ZigZag(1),
                    LineTo(3), ZigZag(510), ZigZag(0), ZigZag(0), ZigZag(510), ZigZag(-510), ZigZag(0),
                    ClosePath()] ))));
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

    private sealed class Sink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event) { }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S8c2_A9_PromotionOwnsOneSharedTokenAcrossConcurrentFrameAcquisition()
    {
        await using var fixture = await PermitGateFixture.CreateAsync(featureCount: 2);
        await WaitUntilAsync(() => fixture.Session.CurrentLinePhaseTokenForTesting is not null);
        fixture.Session.PromoteLinePhaseTokenForTesting(1);
        using var first = await fixture.AcquireFrameAsync();
        Assert.NotNull(first.HostingFrame);
        var token = Assert.IsType<LinePhasePresentationToken>(
            fixture.Session.CurrentLinePhaseTokenForTesting);
        using var second = await fixture.AcquireFrameAsync();

        Assert.Same(token, fixture.Session.CurrentLinePhaseTokenForTesting);
        Assert.Equal(0, token.BuildPermitCount);
        Assert.Equal(0, token.CommitClaimCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S8c2_A9_FailedBuildAttemptDoesNotAcquirePreparedLease()
    {
        await using var fixture = await PermitGateFixture.CreateAsync(featureCount: 1);
        using var ready = await fixture.AcquireFrameAsync();
        fixture.Session.PromoteLinePhaseTokenForTesting(2);
        var token = Assert.IsType<LinePhasePresentationToken>(
            fixture.Session.CurrentLinePhaseTokenForTesting);
        var owners = new List<LinePhaseBuildPermitOwner>();
        while (token.TryAcquireBuildAttempt(out var owner, out _))
        {
            owners.Add(Assert.IsType<LinePhaseBuildPermitOwner>(owner));
        }

        var before = fixture.Session.PreparedAcquireCountForTesting;
        Assert.Null(fixture.Session.TryAcquireFrame());
        Assert.Equal(before, fixture.Session.PreparedAcquireCountForTesting);

        foreach (var owner in owners) owner.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S8c2_A9_SixteenRetiringTokensSuppressSeventeenthAndDrainReadmitsExactlyOnce()
    {
        await using var fixture = await PermitGateFixture.CreateAsync(featureCount: 1);
        using var ready = await fixture.AcquireFrameAsync();
        var owners = new List<LinePhaseBuildPermitOwner>();
        Action? queued = null;
        fixture.Session.LinePhaseReadmissionQueueForTesting = action =>
        {
            Assert.Null(queued);
            queued = action;
            return true;
        };
        var invalidated = 0;
        fixture.Session.FrameInvalidated += (_, _) => Interlocked.Increment(ref invalidated);

        for (var revision = 100L; revision < 116L; revision++)
        {
            fixture.Session.PromoteLinePhaseTokenForTesting(revision);
            var token = Assert.IsType<LinePhasePresentationToken>(
                fixture.Session.CurrentLinePhaseTokenForTesting);
            Assert.True(token.TryAcquireBuildAttempt(out var owner, out _));
            owners.Add(Assert.IsType<LinePhaseBuildPermitOwner>(owner));
        }

        fixture.Session.PromoteLinePhaseTokenForTesting(116);
        Assert.Null(fixture.Session.CurrentLinePhaseTokenForTesting);
        Assert.Equal(16, fixture.Session.RetainedLinePhaseTokenCountForTesting);
        Assert.Equal(116, fixture.Session.SuppressedLinePhasePromotionRevisionForTesting);

        owners[0].Dispose();
        await WaitUntilAsync(() => queued is not null);
        Assert.True(fixture.Session.LinePhaseReadmissionScheduledForTesting);
        queued!();
        await WaitUntilAsync(() => fixture.Session.CurrentLinePhaseTokenForTesting is not null);
        Assert.Equal(0, fixture.Session.SuppressedLinePhasePromotionRevisionForTesting);
        Assert.Equal(1, Volatile.Read(ref invalidated));
        Assert.Equal(0UL, fixture.Session.ActiveLinePhaseReadmissionTicketForTesting);
        Assert.False(fixture.Session.LinePhaseReadmissionScheduledForTesting);

        foreach (var owner in owners.Skip(1)) owner.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S8c2_A9_ReadmissionQueueRejectionCleansTicketAndAdmitsSynchronously()
    {
        await using var fixture = await PermitGateFixture.CreateAsync(featureCount: 1);
        using var ready = await fixture.AcquireFrameAsync();
        var owners = new List<LinePhaseBuildPermitOwner>();
        fixture.Session.LinePhaseReadmissionQueueForTesting = _ => false;
        for (var revision = 200L; revision < 216L; revision++)
        {
            fixture.Session.PromoteLinePhaseTokenForTesting(revision);
            var token = Assert.IsType<LinePhasePresentationToken>(fixture.Session.CurrentLinePhaseTokenForTesting);
            Assert.True(token.TryAcquireBuildAttempt(out var owner, out _));
            owners.Add(Assert.IsType<LinePhaseBuildPermitOwner>(owner));
        }

        fixture.Session.PromoteLinePhaseTokenForTesting(216);
        owners[0].Dispose();
        await WaitUntilAsync(() => fixture.Session.CurrentLinePhaseTokenForTesting is not null);
        Assert.False(fixture.Session.LinePhaseReadmissionScheduledForTesting);
        Assert.Equal(0UL, fixture.Session.ActiveLinePhaseReadmissionTicketForTesting);
        foreach (var owner in owners.Skip(1)) owner.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S8c2_A9_ReadmissionQueueThrowAfterRetainCleansTicketAndOldActionIsNoOp()
    {
        await using var fixture = await PermitGateFixture.CreateAsync(featureCount: 1);
        using var ready = await fixture.AcquireFrameAsync();
        Action? oldAction = null;
        fixture.Session.LinePhaseReadmissionQueueForTesting = action =>
        {
            oldAction = action;
            throw new InvalidOperationException("queue failed after retaining action");
        };
        var notifications = 0;
        fixture.Session.FrameInvalidated += (_, _) => throw new InvalidOperationException("handler");
        fixture.Session.FrameInvalidated += (_, _) => throw new OperationCanceledException("handler");
        fixture.Session.FrameInvalidated += (_, _) => Interlocked.Increment(ref notifications);
        var owners = FillRetainedLinePhaseCapacity(fixture, 220);

        owners[0].Dispose();
        await WaitUntilAsync(() => fixture.Session.CurrentLinePhaseTokenForTesting is not null);
        Assert.NotNull(oldAction);
        Assert.Equal(1, Volatile.Read(ref notifications));
        Assert.False(fixture.Session.LinePhaseReadmissionScheduledForTesting);
        Assert.Equal(0UL, fixture.Session.ActiveLinePhaseReadmissionTicketForTesting);

        oldAction!();
        Assert.Equal(1, Volatile.Read(ref notifications));
        Assert.NotNull(fixture.Session.CurrentLinePhaseTokenForTesting);
        foreach (var owner in owners.Skip(1)) owner.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S8c2_A9_NewReadmissionTicketWinsWhenRetainedOldAndNewActionsRunInReverse()
    {
        await using var fixture = await PermitGateFixture.CreateAsync(featureCount: 1);
        using var ready = await fixture.AcquireFrameAsync();
        Action? oldAction = null;
        Action? newAction = null;
        var queueCalls = 0;
        fixture.Session.LinePhaseReadmissionQueueForTesting = action =>
        {
            if (Interlocked.Increment(ref queueCalls) == 1)
            {
                oldAction = action;
                throw new InvalidOperationException("retained old action");
            }

            newAction = action;
            return true;
        };
        var notifications = 0;
        fixture.Session.FrameInvalidated += (_, _) => Interlocked.Increment(ref notifications);
        var owners = FillRetainedLinePhaseCapacity(fixture, 240);

        owners[0].Dispose();
        await WaitUntilAsync(() => fixture.Session.CurrentLinePhaseTokenForTesting is not null);
        var admitted = Assert.IsType<LinePhasePresentationToken>(
            fixture.Session.CurrentLinePhaseTokenForTesting);
        Assert.True(admitted.TryAcquireBuildAttempt(out var admittedOwner, out _));
        fixture.Session.PromoteLinePhaseTokenForTesting(257);
        Assert.Null(fixture.Session.CurrentLinePhaseTokenForTesting);

        owners[1].Dispose();
        await WaitUntilAsync(() => newAction is not null);
        newAction!();
        oldAction!();
        await WaitUntilAsync(() => fixture.Session.CurrentLinePhaseTokenForTesting is not null);
        Assert.Equal(2, Volatile.Read(ref notifications));
        Assert.False(fixture.Session.LinePhaseReadmissionScheduledForTesting);
        Assert.Equal(0UL, fixture.Session.ActiveLinePhaseReadmissionTicketForTesting);

        admittedOwner!.Dispose();
        foreach (var owner in owners.Skip(2)) owner.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S8c2_A9_DisposeBeforeQueuedReadmissionMakesWorkerNoOp()
    {
        var fixture = await PermitGateFixture.CreateAsync(featureCount: 1);
        using var ready = await fixture.AcquireFrameAsync();
        Action? queued = null;
        fixture.Session.LinePhaseReadmissionQueueForTesting = action =>
        {
            queued = action;
            return true;
        };
        var notifications = 0;
        fixture.Session.FrameInvalidated += (_, _) => Interlocked.Increment(ref notifications);
        var owners = FillRetainedLinePhaseCapacity(fixture, 270);
        owners[0].Dispose();
        await WaitUntilAsync(() => queued is not null);

        var disposeTask = fixture.DisposeAsync().AsTask();
        queued!();
        Assert.Equal(0, Volatile.Read(ref notifications));
        Assert.False(fixture.Session.LinePhaseReadmissionScheduledForTesting);
        Assert.Equal(0UL, fixture.Session.ActiveLinePhaseReadmissionTicketForTesting);
        foreach (var owner in owners.Skip(1)) owner.Dispose();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task S8c2_A9_MaxReadmissionTicketDoesNotWrapAndExhaustedDrainAdmitsOnce() =>
        RunMaxReadmissionTicketScenarioAsync(iteration: 0);

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S8c2_A9_MaxReadmissionTicketScenario_IsDeterministicAcrossFreshSessions()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            await RunMaxReadmissionTicketScenarioAsync(iteration);
        }
    }

    private static async Task RunMaxReadmissionTicketScenarioAsync(int iteration)
    {
        PermitGateFixture? fixture = null;
        MapFrame? ready = null;
        MapFrame? tryAcquireWinner = null;
        LinePhaseBuildPermitOwner? currentOwner = null;
        var owners = new List<LinePhaseBuildPermitOwner>();
        using var readmissionEntered = new ManualResetEventSlim();
        using var releaseReadmission = new ManualResetEventSlim();
        var readmissionCallbackCompleted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var exhaustedDrainStarted = 0;

        try
        {
            fixture = await PermitGateFixture.CreateAsync(featureCount: 1);
            ready = await fixture.AcquireFrameAsync();
            Action? queued = null;
            var probe = new ReadmissionInvalidationProbe();
            var phase = "FixtureAcquired";
            fixture.Session.LinePhaseReadmissionQueueForTesting = action =>
            {
                Assert.Null(queued);
                queued = () => probe.ExecuteQueued(
                    action,
                    queuedPhase => ReadmissionProbeInput.Capture(iteration, queuedPhase, fixture.Session));
                return true;
            };
            var barrierReleased = 0;
            fixture.Session.FrameInvalidated += (_, args) => probe.Observe(
                ReadmissionProbeInput.Capture(iteration, phase, fixture.Session, args.SubmissionRevision));
            fixture.Session.FrameInvalidated += (_, _) =>
            {
                _ = fixture.Session.CurrentLinePhaseTokenForTesting;
                throw new OperationCanceledException("callback fault must be contained");
            };

            // Own the fixture's initial token before retiring it. Otherwise its zero-owner
            // drain continuation can race ahead and consume the ticket being injected below.
            await WaitUntilAsync(() => fixture.Session.CurrentLinePhaseTokenForTesting is not null);
            var initialToken = Assert.IsType<LinePhasePresentationToken>(
                fixture.Session.CurrentLinePhaseTokenForTesting);
            Assert.True(initialToken.TryAcquireBuildAttempt(out var initialOwner, out _));
            owners.Add(Assert.IsType<LinePhaseBuildPermitOwner>(initialOwner));

            for (var revision = 300L; revision < 315L; revision++)
            {
                fixture.Session.PromoteLinePhaseTokenForTesting(revision);
                var token = Assert.IsType<LinePhasePresentationToken>(
                    fixture.Session.CurrentLinePhaseTokenForTesting);
                Assert.True(token.TryAcquireBuildAttempt(out var owner, out _));
                owners.Add(Assert.IsType<LinePhaseBuildPermitOwner>(owner));
            }

            fixture.Session.PromoteLinePhaseTokenForTesting(316);
            phase = "ManualPromotions";
            Assert.Equal(16, fixture.Session.RetainedLinePhaseTokenCountForTesting);
            Assert.Equal(316, fixture.Session.SuppressedLinePhasePromotionRevisionForTesting);
            fixture.Session.SetLinePhaseReadmissionTicketCounterForTesting(ulong.MaxValue - 1);
            owners[0].Dispose();
            await WaitUntilAsync(() => queued is not null);
            Assert.Equal(ulong.MaxValue, fixture.Session.LinePhaseReadmissionTicketCounterForTesting);
            Assert.Equal(ulong.MaxValue, fixture.Session.ActiveLinePhaseReadmissionTicketForTesting);
            phase = "QueuedWorker";
            queued!();
            await WaitUntilAsync(() => fixture.Session.CurrentLinePhaseTokenForTesting is not null);
            var readmission = Assert.Single(probe.ReadmissionObservations);
            Assert.NotNull(readmission.TokenIdentity);
            Assert.Equal(0UL, readmission.ActiveTicket);
            Assert.False(readmission.Scheduled);
            var pre = Assert.Single(probe.Timeline, item => item.Phase == "QueuedPre");
            var post = Assert.Single(probe.Timeline, item => item.Phase == "QueuedPost");
            Assert.Equal(ulong.MaxValue, pre.ActiveTicket);
            Assert.True(pre.Scheduled);
            Assert.Equal(ulong.MaxValue, pre.Counter);
            Assert.Equal(0UL, post.ActiveTicket);
            Assert.False(post.Scheduled);
            Assert.Equal(ulong.MaxValue, post.Counter);
            Assert.Equal(ulong.MaxValue, fixture.Session.LinePhaseReadmissionTicketCounterForTesting);
            Assert.Equal(0UL, fixture.Session.ActiveLinePhaseReadmissionTicketForTesting);

            var admitted = Assert.IsType<LinePhasePresentationToken>(
                fixture.Session.CurrentLinePhaseTokenForTesting);
            Assert.True(admitted.TryAcquireBuildAttempt(out currentOwner, out _));
            fixture.Session.PromoteLinePhaseTokenForTesting(317);
            Assert.Null(fixture.Session.CurrentLinePhaseTokenForTesting);
            fixture.Session.BeforeLinePhaseReadmissionForTesting = () =>
            {
                readmissionEntered.Set();
                try
                {
                    if (releaseReadmission.Wait(TimeSpan.FromSeconds(5)))
                    {
                        Interlocked.Exchange(ref barrierReleased, 1);
                    }
                }
                finally
                {
                    readmissionCallbackCompleted.TrySetResult();
                }
            };
            phase = "ExhaustedDrain";
            Interlocked.Exchange(ref exhaustedDrainStarted, 1);
            owners[1].Dispose();
            Assert.True(
                readmissionEntered.Wait(TimeSpan.FromSeconds(5)),
                $"Iteration {iteration}: the exhausted-ticket drain callback did not enter.");
            tryAcquireWinner = fixture.Session.TryAcquireFrame();
            Assert.NotNull(tryAcquireWinner);
            Assert.Single(probe.ReadmissionObservations);
            releaseReadmission.Set();
            await readmissionCallbackCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, Volatile.Read(ref barrierReleased));
            await WaitUntilAsync(() => fixture.Session.CurrentLinePhaseTokenForTesting is not null);
            Assert.Single(probe.ReadmissionObservations);
            Assert.Equal(ulong.MaxValue, fixture.Session.LinePhaseReadmissionTicketCounterForTesting);
            Assert.False(fixture.Session.LinePhaseReadmissionScheduledForTesting);
            Assert.Equal(0UL, fixture.Session.ActiveLinePhaseReadmissionTicketForTesting);
            Assert.Equal(0, probe.ScopeDepth);
            Assert.Equal(0, probe.ActiveWrappers);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Max-readmission scenario iteration {iteration} failed. "
                + (fixture is null ? string.Empty : "See readmission probe observations in the inner assertion."),
                exception);
        }
        finally
        {
            releaseReadmission.Set();
            if (Volatile.Read(ref exhaustedDrainStarted) != 0)
            {
                // The drain continuation may have captured the seam but not entered it yet.
                // Wait for its callback finally before clearing seams or disposing its events.
                await readmissionCallbackCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            if (fixture is not null)
            {
                fixture.Session.BeforeLinePhaseReadmissionForTesting = null;
                fixture.Session.LinePhaseReadmissionQueueForTesting = null;
            }

            tryAcquireWinner?.Dispose();
            currentOwner?.Dispose();
            foreach (var owner in owners) owner.Dispose();
            ready?.Dispose();

            if (fixture is not null)
            {
                await fixture.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, fixture.Session.RetainedLinePhaseTokenCountForTesting);
                Assert.False(fixture.Session.LinePhaseReadmissionScheduledForTesting);
                Assert.Equal(0UL, fixture.Session.ActiveLinePhaseReadmissionTicketForTesting);
                Assert.Null(fixture.Session.BeforeLinePhaseReadmissionForTesting);
                Assert.Null(fixture.Session.LinePhaseReadmissionQueueForTesting);
            }
        }
    }

    [Fact]
    public void S8c2_A9_ReadmissionProbeSeparatesTotalNestedAndReadmissionObservations()
    {
        var probe = new ReadmissionInvalidationProbe();
        for (var index = 0; index < 5; index++) probe.Observe(ReadmissionProbeInput.Fake("Outside", index));
        probe.ExecuteQueued(
            () => probe.Observe(ReadmissionProbeInput.Fake("Inside", 6)),
            phase => ReadmissionProbeInput.Fake(phase, 60));
        Assert.Equal(6, probe.EventObservations.Count);
        Assert.Single(probe.ReadmissionObservations);

        var nested = new ReadmissionInvalidationProbe();
        nested.ExecuteQueued(
            () =>
            {
                nested.Observe(ReadmissionProbeInput.Fake("Depth1", 6));
                nested.ExecuteQueued(
                    () => nested.Observe(ReadmissionProbeInput.Fake("Depth2", 7)),
                    phase => ReadmissionProbeInput.Fake(phase, 70));
            },
            phase => ReadmissionProbeInput.Fake(phase, 60));

        Assert.Equal(new[] { 1, 2 }, nested.ReadmissionObservations.Select(static item => item.ScopeDepth));
        Assert.Equal(0, probe.ScopeDepth);
        Assert.Equal(0, probe.ActiveWrappers);
        Assert.Equal(0, nested.ScopeDepth);
        Assert.Equal(0, nested.ActiveWrappers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void S8c2_A9_ReadmissionProbeRestoresScopeAfterWorkerThrow(bool cancellation)
    {
        var probe = new ReadmissionInvalidationProbe();
        Assert.ThrowsAny<Exception>(() => probe.ExecuteQueued(
            () =>
            {
                if (cancellation) throw new OperationCanceledException("probe");
                throw new InvalidOperationException("probe");
            },
            phase => ReadmissionProbeInput.Fake(phase, 1)));
        probe.Observe(ReadmissionProbeInput.Fake("After", 2));
        Assert.Empty(probe.ReadmissionObservations);
        Assert.Equal(0, probe.ScopeDepth);
        Assert.Equal(0, probe.ActiveWrappers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void S8c2_A9_ReadmissionProbeRestoresScopeAndPreservesExceptionPriorityWhenPostThrows(
        bool workerThrows)
    {
        var probe = new ReadmissionInvalidationProbe();
        var workerException = new InvalidOperationException("worker failure");
        var postException = new ApplicationException("post failure");
        var exception = Assert.ThrowsAny<Exception>(() => probe.ExecuteQueued(
            () =>
            {
                probe.Observe(ReadmissionProbeInput.Fake("Inside", 1));
                if (workerThrows) throw workerException;
            },
            phase => phase == "QueuedPost"
                ? throw postException
                : ReadmissionProbeInput.Fake(phase, 2)));

        Assert.Same(workerThrows ? workerException : postException, exception);
        Assert.Equal(0, probe.ScopeDepth);
        Assert.Equal(0, probe.ActiveWrappers);
        probe.Observe(ReadmissionProbeInput.Fake("After", 3));
        Assert.Single(probe.ReadmissionObservations);
        if (workerThrows)
        {
            var secondary = Assert.Single(probe.FailureObservations);
            Assert.Equal("QueuedPost", secondary.Phase);
            Assert.Same(postException, secondary.Exception);
            Assert.Equal(typeof(ApplicationException).FullName, secondary.ExceptionType);
            Assert.Equal("post failure", secondary.Message);
        }
        else
        {
            Assert.Empty(probe.FailureObservations);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S8c2_A9_ReadmissionProbeDoesNotClassifyConcurrentOutsideTask()
    {
        var probe = new ReadmissionInvalidationProbe();
        using var ready = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var outsideObserved = new ManualResetEventSlim();
        var outside = Task.Run(() =>
        {
            ready.Set();
            release.Wait();
            probe.Observe(ReadmissionProbeInput.Fake("Outside", 1));
            outsideObserved.Set();
        });
        Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
        probe.ExecuteQueued(
            () =>
            {
                release.Set();
                Assert.True(outsideObserved.Wait(TimeSpan.FromSeconds(5)));
                probe.Observe(ReadmissionProbeInput.Fake("Inside", 2));
            },
            phase => ReadmissionProbeInput.Fake(phase, 3));
        await outside.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(probe.ReadmissionObservations);
        Assert.Equal("Inside", probe.ReadmissionObservations[0].Phase);
    }

    [Fact]
    public void S8c2_A9_ReadmissionProbePreservesExactImmutableMetadata()
    {
        var probe = new ReadmissionInvalidationProbe(initialSequence: 9);
        probe.ExecuteQueued(
            () => probe.Observe(new ReadmissionProbeInput(0, 102, "QueuedHandler", 202, 302, 402, 502, 0, false, ulong.MaxValue)),
            phase => phase == "QueuedPre"
                ? new ReadmissionProbeInput(0, 101, phase, 201, 301, 401, 501, ulong.MaxValue, true, ulong.MaxValue)
                : new ReadmissionProbeInput(0, 103, phase, 203, 303, 403, 503, 0, false, ulong.MaxValue));
        var snapshot = probe.Timeline;
        probe.Observe(ReadmissionProbeInput.Fake("Mutation", 999));

        Assert.Equal(3, snapshot.Count);
        Assert.Equal(new long[] { 10, 11, 12 }, snapshot.Select(static item => item.Sequence));
        Assert.Equal(new[] { "QueuedPre", "QueuedHandler", "QueuedPost" }, snapshot.Select(static item => item.Phase));
        Assert.Equal(new[] { 101, 102, 103 }, snapshot.Select(static item => item.ThreadId));
        Assert.Equal(new long?[] { 201, 202, 203 }, snapshot.Select(static item => item.SubmissionRevision));
        Assert.Equal(new long[] { 301, 302, 303 }, snapshot.Select(static item => item.PresentationRevision));
        Assert.Equal(new ulong?[] { 401, 402, 403 }, snapshot.Select(static item => item.TokenIdentity));
        Assert.Equal(new long?[] { 501, 502, 503 }, snapshot.Select(static item => item.TokenRevision));
        Assert.Equal(new ulong[] { ulong.MaxValue, 0, 0 }, snapshot.Select(static item => item.ActiveTicket));
        Assert.Equal(new[] { true, false, false }, snapshot.Select(static item => item.Scheduled));
        Assert.All(snapshot, static item => Assert.Equal(ulong.MaxValue, item.Counter));
        Assert.All(snapshot, static item => Assert.Equal(1, item.ScopeDepth));
    }

    private sealed class ReadmissionInvalidationProbe
    {
        private const int MaxFailureObservations = 8;
        private readonly AsyncLocal<int> _scopeDepth = new();
        private readonly object _gate = new();
        private readonly List<ReadmissionProbeObservation> _events = [];
        private readonly List<ReadmissionProbeObservation> _readmission = [];
        private readonly List<ReadmissionProbeObservation> _timeline = [];
        private readonly List<ReadmissionProbeFailureObservation> _failures = [];
        private long _sequence;
        private long _failureSequence;
        private int _activeWrappers;

        internal ReadmissionInvalidationProbe(long initialSequence = 0) => _sequence = initialSequence;
        internal int ScopeDepth => _scopeDepth.Value;
        internal int ActiveWrappers => Volatile.Read(ref _activeWrappers);
        internal IReadOnlyList<ReadmissionProbeObservation> EventObservations { get { lock (_gate) return _events.ToArray(); } }
        internal IReadOnlyList<ReadmissionProbeObservation> ReadmissionObservations { get { lock (_gate) return _readmission.ToArray(); } }
        internal IReadOnlyList<ReadmissionProbeObservation> Timeline { get { lock (_gate) return _timeline.ToArray(); } }
        internal IReadOnlyList<ReadmissionProbeFailureObservation> FailureObservations { get { lock (_gate) return _failures.ToArray(); } }

        internal void ExecuteQueued(Action worker, Func<string, ReadmissionProbeInput> capture)
        {
            var previous = _scopeDepth.Value;
            _scopeDepth.Value = previous + 1;
            Interlocked.Increment(ref _activeWrappers);
            Exception? workerFailure = null;
            try
            {
                Record(capture("QueuedPre"), isEvent: false);
                worker();
            }
            catch (Exception exception)
            {
                workerFailure = exception;
            }

            Exception? postFailure = null;
            try
            {
                Record(capture("QueuedPost"), isEvent: false);
            }
            catch (Exception exception)
            {
                postFailure = exception;
            }
            finally
            {
                Interlocked.Decrement(ref _activeWrappers);
                _scopeDepth.Value = previous;
            }

            if (workerFailure is not null)
            {
                if (postFailure is not null) RecordFailure("QueuedPost", postFailure);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(workerFailure).Throw();
            }
            if (postFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(postFailure).Throw();
        }

        internal void Observe(ReadmissionProbeInput input) => Record(input, isEvent: true);

        private void Record(ReadmissionProbeInput input, bool isEvent)
        {
            var observation = new ReadmissionProbeObservation(
                Interlocked.Increment(ref _sequence), input.Iteration, input.Phase, input.ThreadId,
                input.SubmissionRevision, input.PresentationRevision, input.TokenIdentity,
                input.TokenRevision, input.ActiveTicket, input.Scheduled, input.Counter, _scopeDepth.Value);
            lock (_gate)
            {
                _timeline.Add(observation);
                if (!isEvent) return;
                _events.Add(observation);
                if (observation.ScopeDepth > 0) _readmission.Add(observation);
            }
        }

        private void RecordFailure(string phase, Exception exception)
        {
            var observation = new ReadmissionProbeFailureObservation(
                Interlocked.Increment(ref _failureSequence),
                phase,
                exception,
                exception.GetType().FullName ?? exception.GetType().Name,
                exception.Message);
            lock (_gate)
            {
                if (_failures.Count < MaxFailureObservations) _failures.Add(observation);
            }
        }
    }

    private readonly record struct ReadmissionProbeInput(
        int Iteration, int ThreadId, string Phase, long? SubmissionRevision, long PresentationRevision,
        ulong? TokenIdentity, long? TokenRevision, ulong ActiveTicket, bool Scheduled, ulong Counter)
    {
        internal static ReadmissionProbeInput Capture(int iteration, string phase, MapSession session, long? submission = null)
        {
            var token = session.CurrentLinePhaseTokenForTesting;
            return new ReadmissionProbeInput(
                iteration, Environment.CurrentManagedThreadId, phase, submission,
                session.PresentationRevisionForTesting, token?.Identity, token?.PromotionGeneration,
                session.ActiveLinePhaseReadmissionTicketForTesting,
                session.LinePhaseReadmissionScheduledForTesting,
                session.LinePhaseReadmissionTicketCounterForTesting);
        }

        internal static ReadmissionProbeInput Fake(string phase, int seed) =>
            new(0, 100 + seed, phase, 200 + seed, 300 + seed, (ulong)(400 + seed), 500 + seed, 0, false, 600UL + (ulong)seed);
    }

    private readonly record struct ReadmissionProbeObservation(
        long Sequence, int Iteration, string Phase, int ThreadId, long? SubmissionRevision, long PresentationRevision,
        ulong? TokenIdentity, long? TokenRevision, ulong ActiveTicket, bool Scheduled, ulong Counter, int ScopeDepth);

    private sealed record ReadmissionProbeFailureObservation(
        long Sequence, string Phase, Exception Exception, string ExceptionType, string Message);

    [Trait("Category", "E2E")]
    [Fact]
    public async Task S8c2_A6_AllNoDataPromotionCommitsEmptyPhaseWithoutFrameOrPermitLeak()
    {
        const string json =
            "{\"version\":8,\"glyphs\":\"glyph-root\",\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"labels\",\"type\":\"symbol\",\"source\":\"source\",\"source-layer\":\"labels\",\"layout\":{\"symbol-placement\":\"line\",\"symbol-spacing\":250,\"text-field\":\"A\",\"text-font\":[\"A\"],\"text-size\":12}}]}";
        var context = StyleDocumentContext.Load(
            System.Text.Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation("no-data-phase"));
        await using var session = new MapSession(Viewport());
        var bridge = (IMapSessionDiagnosticsBridge)session;
        bridge.SetRuntimeFactory((runtimeBinding, invalidate) =>
            new SymbolPreparationRuntime(
                runtimeBinding.Context,
                runtimeBinding.AssetResolver,
                GlyphBitmapLayout.Create(0, 0),
                invalidate));
        session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
        session.SetSource(new NoDataSource());
        session.Start();
        var runtime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);

        await WaitUntilAsync(() =>
            bridge.PresentationSnapshot.TargetPlacements.Count > 0
            && bridge.PresentationSnapshot.DrawablePlacements.Count == 0);
        await WaitUntilAsync(() =>
            session.CurrentLinePhaseTokenForTesting is not null
            || session.RetainedLinePhaseTokenCountForTesting > 0);
        Assert.Equal(0, session.RetainedLinePhaseTokenCountForTesting);
        Assert.NotNull(session.CurrentLinePhaseTokenForTesting);
        await WaitUntilAsync(() =>
            Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject)
                .LineRepeatPhaseRegistry.CommitEpoch == 1);
        runtime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);

        Assert.Null(session.TryAcquireFrame());
        await WaitUntilAsync(() => runtime.LineRepeatPhaseRegistry.ActiveFrameKeyCount == 0);
        Assert.Equal(0, runtime.LineRepeatPhaseRegistry.ActiveFrameKeyCount);
        Assert.Equal(1, runtime.LineRepeatPhaseRegistry.InactiveReplayCount);
        Assert.NotNull(session.CurrentLinePhaseTokenForTesting);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (condition()) return;
            await Task.Delay(10);
        }

        throw new TimeoutException("The expected line-phase state was not reached.");
    }

    private static List<LinePhaseBuildPermitOwner> FillRetainedLinePhaseCapacity(
        PermitGateFixture fixture,
        long firstRevision)
    {
        var owners = new List<LinePhaseBuildPermitOwner>();
        for (var offset = 0; offset < 16; offset++)
        {
            fixture.Session.PromoteLinePhaseTokenForTesting(firstRevision + offset);
            var token = Assert.IsType<LinePhasePresentationToken>(
                fixture.Session.CurrentLinePhaseTokenForTesting);
            Assert.True(token.TryAcquireBuildAttempt(out var owner, out _));
            owners.Add(Assert.IsType<LinePhaseBuildPermitOwner>(owner));
        }

        fixture.Session.PromoteLinePhaseTokenForTesting(firstRevision + 16);
        Assert.Null(fixture.Session.CurrentLinePhaseTokenForTesting);
        return owners;
    }

    private sealed class PermitGateFixture : IAsyncDisposable
    {
        private PermitGateFixture(
            MapSession session,
            SymbolPreparationRuntime runtime,
            SymbolGateSource source,
            GateCounters counters,
            TileLoadCoordinator<SkiaPreparedTile> coordinator)
        {
            Session = session;
            Runtime = runtime;
            Source = source;
            Counters = counters;
            Coordinator = coordinator;
        }

        internal MapSession Session { get; }
        internal SymbolPreparationRuntime Runtime { get; }
        internal SymbolGateSource Source { get; }
        internal GateCounters Counters { get; }
        internal TileLoadCoordinator<SkiaPreparedTile> Coordinator { get; }
        internal long LastAcquirePermitDelta { get; private set; }

        internal static Task<PermitGateFixture> CreateAsync(int featureCount, bool holdVisibleTile = false)
        {
            const string json =
                "{\"version\":8,\"glyphs\":\"glyph-root\",\"sprite\":\"sprite-root\",\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"labels\",\"type\":\"symbol\",\"source\":\"source\",\"source-layer\":\"labels\",\"layout\":{\"symbol-placement\":\"point\",\"text-field\":\"{name}\",\"text-font\":[\"A\"],\"text-size\":12,\"text-allow-overlap\":true,\"text-optional\":true,\"text-padding\":0,\"icon-image\":\"{icon}\",\"icon-size\":1,\"icon-allow-overlap\":true,\"icon-optional\":true,\"icon-padding\":0},\"paint\":{\"text-color\":\"#000000\",\"text-opacity\":1,\"icon-opacity\":1}}]}";
            var context = StyleDocumentContext.Load(
                System.Text.Encoding.UTF8.GetBytes(json),
                new StyleBaseLocation("permit-gate"));
            var counters = new GateCounters();
            var source = new SymbolGateSource(featureCount, holdVisibleTile);
            var session = new MapSession(Viewport());
            var bridge = (IMapSessionDiagnosticsBridge)session;
            bridge.SetRuntimeFactory((runtimeBinding, invalidate) =>
                new SymbolPreparationRuntime(
                    runtimeBinding.Context,
                    runtimeBinding.AssetResolver,
                    GlyphBitmapLayout.Create(runtimeBinding.GlyphPaddingX, runtimeBinding.GlyphPaddingY),
                    invalidate,
                    testHooks: new SymbolPreparationRuntimeTestHooks
                    {
                        EnsureRangeRequested = (_, _) =>
                        {
                            Interlocked.Increment(ref counters.GlyphEnsureCalls);
                            return GlyphEnsureResult.Accepted;
                        },
                        TryGetGlyph = (_, codePoint) =>
                        {
                            Interlocked.Increment(ref counters.GlyphCalls);
                            return new GlyphRecord(
                                (uint)codePoint,
                                Enumerable.Repeat((byte)255, 64).ToArray(),
                                8,
                                8,
                                8,
                                8,
                                0,
                                8,
                                8);
                        },
                        EnsureAtlasRequested = ratio =>
                        {
                            Interlocked.Increment(ref counters.SpriteEnsureCalls);
                            return SpriteEnsureResult.Accepted(new SpriteAtlasIdentity(
                                runtimeBinding.AssetResolver,
                                runtimeBinding.Context.Base,
                                runtimeBinding.Context.Style.Sprite!,
                                ratio));
                        },
                        TryGetSprite = (ratio, name) =>
                        {
                            Interlocked.Increment(ref counters.SpriteCalls);
                            return ratio == SpritePixelRatio.OneX
                                ? new SpriteImageSlice(
                                    name,
                                    ratio,
                                    1,
                                    4,
                                    4,
                                    Enumerable.Repeat((byte)255, 64).ToArray(),
                                    false)
                                : new SpriteImageSlice(
                                    name,
                                    ratio,
                                    2,
                                    8,
                                    8,
                                    Enumerable.Repeat((byte)255, 256).ToArray(),
                                    false);
                        },
                    }));
            session.SetRuntimeBinding(new StyleRuntimeBinding(context, new NoopResolver()));
            session.SetSource(source);
            session.Start();
            var runtime = Assert.IsType<SymbolPreparationRuntime>(bridge.RuntimeObject);
            var coordinator = Assert.IsType<TileLoadCoordinator<SkiaPreparedTile>>(bridge.CoordinatorObject);
            return Task.FromResult(new PermitGateFixture(session, runtime, source, counters, coordinator));
        }

        internal async Task WaitForOtherTilesAsync()
        {
            var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(Session.CurrentHandleForTesting);
            foreach (var tile in Session.PlacementsForTesting.Select(placement => placement.Tile).Distinct())
            {
                if (tile == Source.HeldTile) continue;
                var outcome = await handle.WaitForOutcomeAsync(tile).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind);
            }
        }

        internal async Task<MapFrame> AcquireFrameAsync()
        {
            var handle = Assert.IsType<TileSnapshotHandle<SkiaPreparedTile>>(Session.CurrentHandleForTesting);
            var outcomes = await Task.WhenAll(Session.PlacementsForTesting
                    .Select(placement => placement.Tile).Distinct()
                    .Select(tile => handle.WaitForOutcomeAsync(tile).AsTask()))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(outcomes, outcome => Assert.Equal(TileLoadOutcomeKind.Ready, outcome.Kind));
            for (var attempt = 0; attempt < 500; attempt++)
            {
                var before = Runtime.FramePermitGateAcquireCount;
                var frame = Session.TryAcquireFrame();
                var after = Runtime.FramePermitGateAcquireCount;
                if (frame is not null)
                {
                    LastAcquirePermitDelta = after - before;
                    return frame;
                }
                await Task.Delay(10);
            }

            throw new TimeoutException("The permit-gate fixture did not produce a ready frame.");
        }

        internal int PreparedLabelCountForFirstTile()
        {
            var handle = Session.CurrentHandleForTesting;
            Assert.NotNull(handle);
            var placements = Session.PlacementsForTesting;
            Assert.NotEmpty(placements);
            var placement = placements[0];
            var acquired = handle!.TryAcquire(placement.Tile);
            Assert.True(acquired.IsReady);
            Assert.NotNull(acquired.Lease);
            using (acquired.Lease)
            using (var pin = acquired.Lease!.AcquireDrawPin())
            {
                return Assert.IsType<PreparedSymbolTileData>(pin.Raw.PreparedSymbols).Labels.Count;
            }
        }

        public ValueTask DisposeAsync() => Session.DisposeAsync();
    }

    private sealed class SymbolGateSource : IMvtTileSource
    {
        private readonly byte[] _payload;
        private readonly bool _holdVisibleTile;
        private readonly TaskCompletionSource _releaseVisibleTile = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TileId HeldTile { get; } = new(3, 7, 3);
        internal void ReleaseVisibleTile() => _releaseVisibleTile.TrySetResult();

        internal SymbolGateSource(int featureCount, bool holdVisibleTile = false)
        {
            FeatureCount = featureCount;
            _holdVisibleTile = holdVisibleTile;
            _payload = BuildTile(featureCount);
        }

        internal int FeatureCount { get; }
        internal int FetchCount;

        public MvtTileSourceDescriptor Descriptor { get; } =
            new("source", new TilePyramidSpec(0, 4, wrapX: true));

        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref FetchCount);
            if (_holdVisibleTile && tile == HeldTile)
                await _releaseVisibleTile.Task.WaitAsync(cancellationToken);
            return MvtFetchResult.FromData(tile, _payload);
        }

        private static byte[] BuildTile(int featureCount)
        {
            var layer = new List<byte>();
            Tag(layer, 1, 2);
            Bytes(layer, System.Text.Encoding.UTF8.GetBytes("labels"));

            var values = new List<byte[]>();
            for (var index = 0; index < featureCount; index++)
            {
                var feature = new List<byte>();
                var tags = new List<byte>();
                Varint(tags, 0);
                Varint(tags, (ulong)(index * 2));
                Varint(tags, 1);
                Varint(tags, (ulong)(index * 2 + 1));
                Tag(feature, 2, 2);
                Bytes(feature, tags.ToArray());
                Tag(feature, 3, 0);
                Varint(feature, 1);
                var geometry = new List<byte>();
                Varint(geometry, 9);
                Varint(geometry, ZigZag(32 + (index * 17 % 900)));
                Varint(geometry, ZigZag(32 + (index * 31 % 900)));
                Tag(feature, 4, 2);
                Bytes(feature, geometry.ToArray());
                Tag(layer, 2, 2);
                Bytes(layer, feature.ToArray());

                values.Add(StringValue($"label-{index:D3}"));
                values.Add(StringValue($"icon-{index:D3}"));
            }

            Tag(layer, 3, 2);
            Bytes(layer, System.Text.Encoding.UTF8.GetBytes("name"));
            Tag(layer, 3, 2);
            Bytes(layer, System.Text.Encoding.UTF8.GetBytes("icon"));
            foreach (var value in values)
            {
                Tag(layer, 4, 2);
                Bytes(layer, value);
            }

            Tag(layer, 5, 0);
            Varint(layer, 1024);
            Tag(layer, 15, 0);
            Varint(layer, 2);
            var tile = new List<byte>();
            Tag(tile, 3, 2);
            Bytes(tile, layer.ToArray());
            return tile.ToArray();
        }

        private static byte[] StringValue(string value)
        {
            var encoded = new List<byte>();
            Tag(encoded, 1, 2);
            Bytes(encoded, System.Text.Encoding.UTF8.GetBytes(value));
            return encoded.ToArray();
        }

        private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

        private static void Tag(List<byte> output, int field, int wireType) =>
            Varint(output, (ulong)((field << 3) | wireType));

        private static void Bytes(List<byte> output, byte[] value)
        {
            Varint(output, (ulong)value.Length);
            output.AddRange(value);
        }

        private static void Varint(List<byte> output, ulong value)
        {
            while (value >= 0x80)
            {
                output.Add((byte)(value | 0x80));
                value >>= 7;
            }

            output.Add((byte)value);
        }
    }

    private sealed class NoDataSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new("source", new TilePyramidSpec(0, 4, wrapX: true));

        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromNoData(tile, NoDataReason.Empty));
    }

    private sealed class GateCounters
    {
        internal int GlyphEnsureCalls;
        internal int GlyphCalls;
        internal int SpriteEnsureCalls;
        internal int SpriteCalls;

        internal GateCounterSnapshot Snapshot(int fetchCount) => new(
            fetchCount,
            GlyphEnsureCalls,
            GlyphCalls,
            SpriteEnsureCalls,
            SpriteCalls);
    }

    private readonly record struct GateCounterSnapshot(
        int FetchCount,
        int GlyphEnsureCalls,
        int GlyphCalls,
        int SpriteEnsureCalls,
        int SpriteCalls);

    private static byte[] MvtTile(string layerName, uint extent, params byte[][] features)
    {
        var layer = new List<byte>();
        Tag(layer, 1, 2);
        Bytes(layer, System.Text.Encoding.UTF8.GetBytes(layerName));
        foreach (var feature in features)
        {
            Tag(layer, 2, 2);
            Bytes(layer, feature);
        }

        Tag(layer, 5, 0);
        Varint(layer, extent);
        Tag(layer, 15, 0);
        Varint(layer, 2);
        var tile = new List<byte>();
        Tag(tile, 3, 2);
        Bytes(tile, layer.ToArray());
        return tile.ToArray();
    }

    private static byte[] MvtFeature(uint geometryType, uint[] geometry)
    {
        var feature = new List<byte>();
        Tag(feature, 3, 0);
        Varint(feature, geometryType);
        Tag(feature, 4, 2);
        var packed = new List<byte>();
        foreach (var value in geometry) Varint(packed, value);
        Bytes(feature, packed.ToArray());
        return feature.ToArray();
    }

    private static uint MoveTo(uint count) => (count << 3) | 1;
    private static uint LineTo(uint count) => (count << 3) | 2;
    private static uint ClosePath() => (1u << 3) | 7;
    private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

    private static void Tag(List<byte> output, int field, int wireType) =>
        Varint(output, (uint)((field << 3) | wireType));

    private static void Bytes(List<byte> output, byte[] value)
    {
        Varint(output, (uint)value.Length);
        output.AddRange(value);
    }

    private static void Varint(List<byte> output, uint value)
    {
        while (value >= 0x80)
        {
            output.Add((byte)(value | 0x80));
            value >>= 7;
        }

        output.Add((byte)value);
    }

}
