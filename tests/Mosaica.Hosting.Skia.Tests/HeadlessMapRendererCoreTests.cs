using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using SkiaSharp;

namespace Mosaica.Hosting.Skia.Tests;

[Collection("MultiSourceMapSessionSerial")]
public sealed class HeadlessMapRendererCoreTests
{
    [Fact]
    public void A1_E1KeepsThePublicSurfaceAndAddsOnlyTheOneWayControlReference()
    {
        var assembly = typeof(MapSession).Assembly;
        Assert.Equal(
            new[] { typeof(MapFrame), typeof(MapFrameInvalidatedEventArgs), typeof(MapSession) }
                .OrderBy(static type => type.FullName, StringComparer.Ordinal),
            assembly.GetExportedTypes()
                .Where(static type => type.Namespace == "Mosaica.Hosting.Skia")
                .OrderBy(static type => type.FullName, StringComparer.Ordinal));
        Assert.Contains(assembly.GetReferencedAssemblies(), static name => name.Name == "Mosaica.Control");
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), static name => name.Name?.Contains("Avalonia", StringComparison.Ordinal) == true);
        Assert.True(typeof(HeadlessMapRendererCore).IsNotPublic);
    }

    [Fact]
    public async Task A2_A3_A4_TwoSourceSnapshotUsesD0AndReturnsOneAtomicPngCandidate()
    {
        var snapshot = await SnapshotAsync(Content("a", "b"), 73, 41);
        await using var renderer = new HeadlessMapRendererCore();

        var result = await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10)));

        Assert.Equal(73, result.Width);
        Assert.Equal(41, result.Height);
        Assert.Equal(snapshot.Revision, result.Revision);
        Assert.Same(snapshot.Attribution, result.Attribution);
        Assert.True(result.IsComplete);
        using var bitmap = SKBitmap.Decode(result.ImageBytes.ToArray());
        Assert.NotNull(bitmap);
        Assert.Equal(73, bitmap.Width);
        Assert.Equal(41, bitmap.Height);
        Assert.Contains(bitmap.Pixels, static pixel => pixel.Alpha != 0);
    }

    [Fact]
    public async Task A2_TwoSourcePointAndLineFrameKeepsDocumentOrderAndOneGlobalCollisionPlan()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = DiagnosticSink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var registration));
        var pointContext = TwoSourceLabelContext("point");
        var pointContent = Content(pointContext, FoundGlyphResolver(), sink,
            MixedGeometrySource("a"), MixedGeometrySource("b"));
        var pointSnapshot = await SnapshotAsync(pointContent, 320, 240, 1.5,
            new MapCamera(new LngLat(139.7, 35.6), 3));
        string[]? itemOrder = null;
        string[]? pointWinners = null;
        await using (var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameAdmission = (_, frame) => frame.IsComplete && frame.LabelPlanForTesting.Placements.Count != 0,
            FrameAccepted = (_, frame) =>
            {
                itemOrder = frame.Items.Select(static item => $"{item.DocumentLayerIndex}:{item.Key.Source.SourceId}").ToArray();
                pointWinners = frame.LabelPlanForTesting.Placements
                    .Where(static placement => placement.LineRepeatDisplayIdentity is null)
                    .SelectMany(static placement => placement.DiagnosticLabels)
                    .Select(static trace => Assert.IsType<CompositeLabelIdentity>(trace.CompositeIdentity).Source.SourceId)
                    .Distinct(StringComparer.Ordinal).ToArray();
            },
        }))
        try
        {
            var result = await renderer.RenderAsync(pointSnapshot,
                new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10)));
            Assert.True(result.IsComplete);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(registration));
            collector.Retire();
        }
        Assert.Equal(
            ["0:a", "0:a", "0:a", "0:a", "2:b", "2:b", "2:b", "2:b"],
            Assert.IsType<string[]>(itemOrder));
        Assert.Equal(new[] { "b" }, pointWinners);

        var lineContext = TwoSourceLabelContext("line");
        var lineCollector = new LabelPathDiagnosticCollector();
        var lineSink = DiagnosticSink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(lineSink, lineCollector, out var lineRegistration));
        var lineContent = Content(lineContext, FoundGlyphResolver(), lineSink,
            LineGeometrySource("a"), LineGeometrySource("b"));
        var lineSnapshot = await SnapshotAsync(lineContent, 320, 240, 1.5,
            new MapCamera(new LngLat(139.7, 35.6), 3));
        var lineInputs = new List<PreparedLabelData>();
        var priorLineObserver = CompositeLabelIdentityContext.LineInputObserverForTesting;
        CompositeLabelIdentityContext.LineInputObserverForTesting = identity => lineInputs.Add(identity);
        LinePhaseAttemptOutcome? lineOutcome = null;
        var lineDescriptorCount = 0;
        string[]? lineItemOrder = null;
        string[]? lineWinners = null;
        long[]? lineRuntimeGenerations = null;
        await using (var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameAdmission = (_, frame) => frame.IsComplete
                && frame.LabelPlanForTesting.LinePhaseAttempt.DescriptorCount > 1
                && frame.LabelPlanForTesting.LinePhaseAttempt.Outcome == LinePhaseAttemptOutcome.Committed,
            FrameAccepted = (_, frame) =>
            {
                lineOutcome = frame.LabelPlanForTesting.LinePhaseAttempt.Outcome;
                lineDescriptorCount = frame.LabelPlanForTesting.LinePhaseAttempt.DescriptorCount;
                lineItemOrder = frame.Items
                    .Select(static item => $"{item.DocumentLayerIndex}:{item.Key.Source.SourceId}").ToArray();
                lineWinners = frame.LabelPlanForTesting.Placements
                    .Where(static placement => placement.LineRepeatDisplayIdentity is not null)
                    .Select(static placement =>
                    {
                        var identity = placement.LineRepeatDisplayIdentity!.Value;
                        var composite = Assert.IsType<CompositeLabelIdentity>(
                            Assert.Single(placement.DiagnosticLabels).CompositeIdentity);
                        return $"{identity.Kind}:{identity.Sequence}:" +
                               $"{composite.Source.SourceId}:{composite.Prepared.StyleLayerId}";
                    }).ToArray();
                lineRuntimeGenerations = frame.LabelPlanForTesting.Placements
                    .Where(static placement => placement.LineRepeatDisplayIdentity is not null)
                    .Select(static placement => placement.LineRepeatDisplayIdentity!.Value.RuntimeGeneration)
                    .ToArray();
            },
        }))
        try
        {
            var result = await renderer.RenderAsync(lineSnapshot,
                new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(10)));
            Assert.True(result.IsComplete);
        }
        finally
        {
            CompositeLabelIdentityContext.LineInputObserverForTesting = priorLineObserver;
            Assert.True(LabelPathDiagnosticRegistry.Detach(lineRegistration));
            lineCollector.Retire();
        }
        Assert.Contains(lineInputs, static input => input.Identity.SourceId == "a" && input.Identity.StyleLayerId == "a-line");
        Assert.Contains(lineInputs, static input => input.Identity.SourceId == "b" && input.Identity.StyleLayerId == "b-line");
        Assert.True(lineDescriptorCount > 1);
        Assert.Equal(LinePhaseAttemptOutcome.Committed, lineOutcome);
        Assert.Equal(
            ["0:a", "0:a", "0:a", "0:a", "2:b", "2:b", "2:b", "2:b"],
            Assert.IsType<string[]>(lineItemOrder));
        Assert.Equal(
            [
                "Registered:2:b:b-line",
                "Registered:4:b:b-line",
                "Registered:6:b:b-line",
                "Registered:8:b:b-line",
            ],
            Assert.IsType<string[]>(lineWinners));
        var runtimeGenerations = Assert.IsType<long[]>(lineRuntimeGenerations);
        Assert.Single(runtimeGenerations.Distinct());
        Assert.All(runtimeGenerations, static generation => Assert.True(generation > 0));
    }

    [Fact]
    public async Task A3_OldGenerationAndOldSubmissionFramesAreDisposedAndCannotWin()
    {
        var snapshot = await SnapshotAsync(Content("a"), 24, 24);
        var identityObservation = 0;
        var rejected = new List<MultiSourceMapFrame>();
        MultiSourceMapFrame? accepted = null;
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameIdentity = (_, frame) => Interlocked.Increment(ref identityObservation) switch
            {
                1 => (frame.Generation - 1, frame.SubmissionRevision),
                2 => (frame.Generation, frame.SubmissionRevision - 1),
                _ => (frame.Generation, frame.SubmissionRevision),
            },
            FrameRejected = (_, frame) => rejected.Add(frame),
            SignalAfterRejectedFrame = true,
            FrameAccepted = (_, frame) => accepted = frame,
        });

        var result = await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles,
                TimeSpan.FromSeconds(5)));

        Assert.Equal(3, identityObservation);
        Assert.Equal(2, rejected.Count);
        Assert.All(rejected, static frame => Assert.Equal(1, frame.DisposeCountForTesting));
        Assert.Equal(1, Assert.IsType<MultiSourceMapFrame>(accepted).DisposeCountForTesting);
        Assert.Equal(snapshot.Revision, result.Revision);
        Assert.Same(snapshot.Attribution, result.Attribution);
    }

    [Fact]
    public async Task A4_FirstMatchingAcceptsPartialWhileCompleteWaitsForTerminalCoverage()
    {
        var firstSource = new BlockingSource("b");
        var firstSnapshot = await SnapshotAsync(Content(new Source("a", Tile()), firstSource), 32, 32);
        await using (var renderer = new HeadlessMapRendererCore())
        {
            var partial = await renderer.RenderAsync(firstSnapshot,
                new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(5)));
            Assert.False(partial.IsComplete);
        }
        firstSource.Release();

        var completeSource = new BlockingSource("b");
        var completeSnapshot = await SnapshotAsync(Content(new Source("a", Tile()), completeSource), 32, 32);
        await using (var renderer = new HeadlessMapRendererCore())
        {
            var pending = renderer.RenderAsync(completeSnapshot,
                new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(5))).AsTask();
            await completeSource.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(pending.IsCompleted);
            completeSource.Release();
            var complete = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(complete.IsComplete);
        }
    }

    [Fact]
    public async Task A4_CompleteEmptyCoverageReturnsARealCompleteTransparentPng()
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), 32, 24);
        var acceptedFrames = 0;
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameAccepted = (_, _) => Interlocked.Increment(ref acceptedFrames),
        });

        var result = await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(5)));

        Assert.True(result.IsComplete);
        Assert.Equal(1, acceptedFrames);
        using var bitmap = Assert.IsType<SKBitmap>(SKBitmap.Decode(result.ImageBytes.ToArray()));
        Assert.Equal(32, bitmap.Width);
        Assert.Equal(24, bitmap.Height);
        Assert.All(bitmap.Pixels, static pixel => Assert.Equal(0, pixel.Alpha));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(8192.1, 1)]
    [InlineData(1, 8192.1)]
    public async Task A5_InvalidDimensionsFailBeforeExecution(double width, double height)
    {
        var snapshot = await SnapshotAsync(Content("a"), width, height);
        var executions = 0;
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) =>
            {
                Interlocked.Increment(ref executions);
                throw new InvalidOperationException("must not execute");
            },
        });

        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(1))));
        Assert.Equal(0, executions);
    }

    [Fact]
    public async Task A5_PhysicalDimensionsUseCheckedCeiling()
    {
        var snapshot = await SnapshotAsync(Content("a"), 12.1, 9.1);
        await using var renderer = new HeadlessMapRendererCore();
        var result = await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(1)));
        Assert.Equal(13, result.Width);
        Assert.Equal(10, result.Height);
    }

    [Theory]
    [InlineData(1, 1, 1, 1)]
    [InlineData(8192, 8192, 8192, 8192)]
    public async Task A5_ExactPhysicalBoundariesValidateWithoutAllocatingHugeSurfaces(
        double width, double height, int expectedWidth, int expectedHeight)
    {
        var snapshot = await SnapshotAsync(Content("a"), width, height);
        (int Width, int Height)? admitted = null;
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            RequestAdmitted = (_, physicalWidth, physicalHeight) => admitted = (physicalWidth, physicalHeight),
            ExecuteOverride = (_, _) => ValueTask.FromResult(Result(snapshot)),
        });

        await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(5)));
        Assert.Equal((expectedWidth, expectedHeight), admitted);
    }

    [Theory]
    [InlineData(8192, 8192.0000001, 1)]
    [InlineData(1.7976931348623157E+308, 1, 1.7976931348623157E+308)]
    public async Task A5_TotalCapPlusOneAndFiniteProductOverflowFailBeforeAdmission(
        double width, double height, double scale)
    {
        var snapshot = await SnapshotAsync(Content("a"), width, height, scale);
        var admissions = 0;
        var executions = 0;
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            RequestAdmitted = (_, _, _) => Interlocked.Increment(ref admissions),
            ExecuteOverride = (_, _) =>
            {
                Interlocked.Increment(ref executions);
                return ValueTask.FromResult(Result(snapshot));
            },
        });

        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(5))));
        Assert.Equal(0, admissions);
        Assert.Equal(0, executions);
    }

    [Fact]
    public async Task A7_BorrowedSourceIsNotDisposedByTheRenderCall()
    {
        var source = new Source("a", Tile());
        var snapshot = await SnapshotAsync(Content(source), 24, 24);
        await using var renderer = new HeadlessMapRendererCore();
        await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles, TimeSpan.FromSeconds(5)));
        Assert.Equal(0, source.DisposeCalls);
        await source.DisposeAsync();
        Assert.Equal(1, source.DisposeCalls);
    }

    [Fact]
    public async Task A7_ActualSurfaceStageFaultCleansFrameSurfaceAndSessionExactlyOnce()
    {
        var snapshot = await SnapshotAsync(Content("a"), 24, 24);
        MultiSourceMapFrame? accepted = null;
        var cleanup = new List<string>();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameAccepted = (_, frame) => accepted = frame,
            AfterSurfaceCreate = _ => throw new InvalidOperationException("render-stage fault"),
            CleanupObserved = (_, item) => cleanup.Add(item),
        });

        var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles,
                TimeSpan.FromSeconds(5))).AsTask());
        Assert.Equal("render-stage fault", fault.Message);
        Assert.Equal(new[] { "handler", "frame", "surface", "session" }, cleanup);
        Assert.Equal(1, Assert.IsType<MultiSourceMapFrame>(accepted).DisposeCountForTesting);
    }

    [Fact]
    public async Task A7_CleanupFaultPreventsCandidateFromEscaping()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) => ValueTask.FromResult(Result(snapshot)),
            AfterOwnedCleanup = _ => throw new InvalidOperationException("cleanup fault"),
        });

        var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(5))).AsTask());
        Assert.Equal("cleanup fault", fault.Message);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A7_SuccessReservationAndCancellationKeepTheFirstWinner(
        bool successWins, bool deadline)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var barrierEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var hooks = new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) => ValueTask.FromResult(Result(snapshot)),
        };
        if (successWins)
        {
            hooks.BeforeCompletionPublication = _ =>
            {
                barrierEntered.TrySetResult();
                release.Wait();
            };
        }
        else
        {
            hooks.BeforeSuccessReservation = _ =>
            {
                barrierEntered.TrySetResult();
                release.Wait();
            };
        }
        await using var renderer = new HeadlessMapRendererCore(hooks);
        using var caller = new CancellationTokenSource();
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(5)), caller.Token).AsTask();
        await barrierEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (deadline) Assert.True(renderer.TimeoutCallForTesting(1));
        else caller.Cancel();
        release.Set();

        if (successWins)
            Assert.Equal(snapshot.Revision, (await call.WaitAsync(TimeSpan.FromSeconds(5))).Revision);
        else if (deadline)
            await Assert.ThrowsAsync<TimeoutException>(() => call);
        else
            Assert.Equal(caller.Token,
                (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call)).CancellationToken);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A7_WorkFaultAndCancellationKeepTheFirstWinner(
        bool faultWins, bool deadline)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var workEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWork = new ManualResetEventSlim();
        using var releasePublication = new ManualResetEventSlim();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) =>
            {
                workEntered.TrySetResult();
                releaseWork.Wait();
                throw new InvalidOperationException("work fault");
            },
            BeforeCompletionPublication = _ =>
            {
                publicationEntered.TrySetResult();
                releasePublication.Wait();
            },
        });
        using var caller = new CancellationTokenSource();
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(5)), caller.Token).AsTask();
        await workEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        if (faultWins)
        {
            releaseWork.Set();
            await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (deadline) Assert.True(renderer.TimeoutCallForTesting(1));
            else caller.Cancel();
            releasePublication.Set();
            Assert.Equal("work fault", (await Assert.ThrowsAsync<InvalidOperationException>(() => call)).Message);
        }
        else
        {
            if (deadline) Assert.True(renderer.TimeoutCallForTesting(1));
            else caller.Cancel();
            releaseWork.Set();
            await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releasePublication.Set();
            if (deadline)
                await Assert.ThrowsAsync<TimeoutException>(() => call);
            else
                Assert.Equal(caller.Token,
                    (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call)).CancellationToken);
        }
    }

    [Fact]
    public async Task A6_OneActivePlusSixtyFourQueuedAreBoundedAndPendingCancellationPhysicallyUnlinks()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<long>();
        var orderGate = new object();
        var completionObservedUnderGate = 0;
        HeadlessMapRendererCore? renderer = null;
        var hooks = new HeadlessCoreTestHooks
        {
            BeforeCompletionPublication = _ =>
            {
                if (renderer!.IsGateEnteredForTesting)
                    Interlocked.Exchange(ref completionObservedUnderGate, 1);
            },
            ExecuteOverride = async (id, token) =>
            {
                lock (orderGate) order.Add(id);
                if (id == 1)
                {
                    activeEntered.TrySetResult();
                    await releaseActive.Task.WaitAsync(token);
                }
                return Result(snapshot);
            },
        };
        await using var ownedRenderer = renderer = new HeadlessMapRendererCore(hooks);
        var options = new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var active = renderer.RenderAsync(snapshot, options).AsTask();
        await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        const int cancellationWaveCount = 8;
        const int timeoutWaveCount = 8;
        for (var wave = 0; wave < cancellationWaveCount; wave++)
        {
            var cancellations = Enumerable.Range(0, 64).Select(_ => new CancellationTokenSource()).ToArray();
            var pending = cancellations.Select(cts => renderer.RenderAsync(snapshot, options, cts.Token).AsTask()).ToArray();
            AssertQueueCounts(renderer, 64);
            AssertWakeState(renderer, true, 1);
            Assert.Throws<InvalidOperationException>(() => renderer.RenderAsync(snapshot, options));
            for (var index = 0; index < cancellations.Length; index++)
            {
                cancellations[index].Cancel();
                AssertQueueCounts(renderer, 63 - index);
                AssertWakeState(renderer, true, 1);
            }
            for (var index = 0; index < pending.Length; index++)
            {
                var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending[index]);
                Assert.Equal(cancellations[index].Token, cancellation.CancellationToken);
                cancellations[index].Dispose();
            }
        }

        var timeoutOptions = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        for (var wave = 0; wave < timeoutWaveCount; wave++)
        {
            var timedOut = Enumerable.Range(0, 64)
                .Select(_ => renderer.RenderAsync(snapshot, timeoutOptions).AsTask()).ToArray();
            AssertQueueCounts(renderer, 64);
            AssertWakeState(renderer, true, 1);
            var firstCallId = 2 + (cancellationWaveCount * 64L) + (wave * 64L);
            for (var index = 0; index < timedOut.Length; index++)
            {
                Assert.True(renderer.TimeoutCallForTesting(firstCallId + index));
                AssertQueueCounts(renderer, 63 - index);
                AssertWakeState(renderer, true, 1);
            }
            foreach (var task in timedOut)
                await Assert.ThrowsAsync<TimeoutException>(() => task);
            AssertQueueCounts(renderer, 0);
        }

        var survivors = Enumerable.Range(0, 3).Select(_ => renderer.RenderAsync(snapshot, options).AsTask()).ToArray();
        releaseActive.TrySetResult();
        await active;
        await Task.WhenAll(survivors);
        lock (orderGate) Assert.Equal(new long[] { 1, 1026, 1027, 1028 }, order);
        AssertWakeState(renderer, false, 0);
        Assert.Equal(0, completionObservedUnderGate);
    }

    [Fact]
    public async Task A6_TimeoutStartsAtAdmissionAndCanExpireBeforeRegistrationsAreInstalled()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var timeout = TimeSpan.FromSeconds(5);
        long nowTicks = 0;
        using var admitted = new ManualResetEventSlim();
        using var releaseAdmission = new ManualResetEventSlim();
        var executions = 0;
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            MonotonicNow = () => TimeSpan.FromTicks(Interlocked.Read(ref nowTicks)),
            AfterQueueAdmission = id =>
            {
                if (id != 1) return;
                admitted.Set();
                releaseAdmission.Wait();
            },
            ExecuteOverride = (_, _) =>
            {
                Interlocked.Increment(ref executions);
                return ValueTask.FromResult(Result(snapshot));
            },
        });
        var options = new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, timeout);

        var expired = Task.Run(async () => await renderer.RenderAsync(snapshot, options));
        Assert.True(admitted.Wait(TimeSpan.FromSeconds(5)));
        Interlocked.Exchange(ref nowTicks, timeout.Ticks);
        releaseAdmission.Set();

        await Assert.ThrowsAsync<TimeoutException>(() => expired.WaitAsync(TimeSpan.FromSeconds(5)));
        AssertQueueCounts(renderer, 0);
        Assert.Equal(0, executions);

        var recovered = await renderer.RenderAsync(snapshot, options);
        Assert.Equal(snapshot.Revision, recovered.Revision);
        Assert.Equal(1, executions);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A6_A8_DeadlineTimerInstallArmRacePreservesTheFirstTerminal(
        bool deadlineFirst,
        bool disposeContender)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var timeout = TimeSpan.FromSeconds(5);
        long nowTicks = 0;
        using var installed = new ManualResetEventSlim();
        using var releaseArm = new ManualResetEventSlim();
        var cleanup = new ConcurrentQueue<string>();
        var cleanupDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            MonotonicNow = () => TimeSpan.FromTicks(Interlocked.Read(ref nowTicks)),
            AfterDeadlineTimerInstalledBeforeArm = id =>
            {
                if (id != 1) return;
                installed.Set();
                releaseArm.Wait();
            },
            CallResourceCleanupObserved = (id, resource) =>
            {
                if (id != 1) return;
                cleanup.Enqueue(resource);
                if (cleanup.Count == 3) cleanupDone.TrySetResult();
            },
            ExecuteOverride = (_, _) =>
            {
                Interlocked.Increment(ref executions);
                return ValueTask.FromResult(Result(snapshot));
            },
        });
        using var caller = new CancellationTokenSource();
        var options = new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, timeout);
        var invocation = Task.Run(async () => await renderer.RenderAsync(snapshot, options, caller.Token));
        Assert.True(installed.Wait(TimeSpan.FromSeconds(5)));

        if (deadlineFirst)
        {
            Interlocked.Exchange(ref nowTicks, timeout.Ticks);
            releaseArm.Set();
            await Assert.ThrowsAsync<TimeoutException>(() => invocation.WaitAsync(TimeSpan.FromSeconds(5)));
            if (disposeContender) await renderer.DisposeAsync();
            else caller.Cancel();
        }
        else
        {
            if (disposeContender) await renderer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            else caller.Cancel();
            await cleanupDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Interlocked.Exchange(ref nowTicks, timeout.Ticks);
            releaseArm.Set();
            if (disposeContender)
            {
                var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(
                    () => invocation.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal("HeadlessMapRenderer", disposed.ObjectName);
            }
            else
            {
                var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => invocation.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(caller.Token, canceled.CancellationToken);
            }
        }

        if (deadlineFirst) await cleanupDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(
            new[] { "caller-registration", "deadline-timer", "work-cancellation" },
            cleanup.ToArray());
        AssertQueueCounts(renderer, 0);
        Assert.Equal(0, executions);
        if (!disposeContender)
        {
            var recovered = await renderer.RenderAsync(snapshot, options);
            Assert.Equal(snapshot.Revision, recovered.Revision);
            Assert.Equal(1, executions);
            await renderer.DisposeAsync();
        }
    }

    [Fact]
    public async Task A6_A8_PreArmTimeoutPublicationIsJoinedByDisposeAndCleansResourcesExactlyOnce()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var timeout = TimeSpan.FromSeconds(5);
        long nowTicks = 0;
        var publicationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePublication = new ManualResetEventSlim();
        var cleanup = new ConcurrentQueue<string>();
        var executions = 0;
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            MonotonicNow = () => TimeSpan.FromTicks(Interlocked.Read(ref nowTicks)),
            AfterDeadlineTimerInstalledBeforeArm = id =>
            {
                if (id == 1) Interlocked.Exchange(ref nowTicks, timeout.Ticks);
            },
            BeforeCompletionPublication = id =>
            {
                if (id != 1) return;
                publicationEntered.TrySetResult();
                releasePublication.Wait();
            },
            CallResourceCleanupObserved = (id, resource) =>
            {
                if (id == 1) cleanup.Enqueue(resource);
            },
            ExecuteOverride = (_, _) =>
            {
                Interlocked.Increment(ref executions);
                return ValueTask.FromResult(Result(snapshot));
            },
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, timeout);

        var call = Task.Run(async () => await renderer.RenderAsync(snapshot, options));
        await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var dispose = renderer.DisposeAsync().AsTask();

        await Assert.ThrowsAsync<TimeoutException>(
            () => dispose.WaitAsync(TimeSpan.FromMilliseconds(100)));
        Assert.False(call.IsCompleted);
        releasePublication.Set();

        await Assert.ThrowsAsync<TimeoutException>(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(
            new[] { "caller-registration", "deadline-timer", "work-cancellation" },
            cleanup.ToArray());
        AssertQueueCounts(renderer, 0);
        AssertWakeState(renderer, false, 0);
        Assert.Equal(0, executions);
    }

    [Fact]
    public async Task A6_A7_FirstTerminalReservationWinsAndLaterCallsRecover()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (_, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return Result(snapshot);
            },
        });
        using var caller = new CancellationTokenSource();
        var task = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20)),
            caller.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        release.TrySetResult();
        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(caller.Token, cancellation.CancellationToken);

        var recovered = await renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20)));
        Assert.Equal(snapshot.Revision, recovered.Revision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A6_CallerCancellationAndDeadlineKeepTheFirstExactMarker(bool callerWins)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCleanup = new ManualResetEventSlim();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            AfterOwnedCleanup = id =>
            {
                if (id != 1) return;
                cleanupEntered.TrySetResult();
                releaseCleanup.Wait();
            },
            ExecuteOverride = async (id, token) =>
            {
                if (id == 1)
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                return Result(snapshot);
            },
        });
        using var caller = new CancellationTokenSource();
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var call = renderer.RenderAsync(snapshot, options, caller.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        if (callerWins)
        {
            caller.Cancel();
            await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(renderer.TimeoutCallForTesting(1));
            releaseCleanup.Set();
            var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            Assert.Equal(caller.Token, cancellation.CancellationToken);
        }
        else
        {
            Assert.True(renderer.TimeoutCallForTesting(1));
            await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            caller.Cancel();
            releaseCleanup.Set();
            await Assert.ThrowsAsync<TimeoutException>(() => call);
        }

        var recovered = await renderer.RenderAsync(snapshot, options);
        Assert.Equal(snapshot.Revision, recovered.Revision);
    }

    [Fact]
    public async Task A6_QueuedCallerCancellationDoesNotCancelTheActiveCallOrReorderRecovery()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<long>();
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (id, token) =>
            {
                order.Add(id);
                if (id == 1)
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                }
                return Result(snapshot);
            },
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var active = renderer.RenderAsync(snapshot, options).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var queuedCaller = new CancellationTokenSource();
        var queued = renderer.RenderAsync(snapshot, options, queuedCaller.Token).AsTask();
        queuedCaller.Cancel();
        Assert.True(renderer.TimeoutCallForTesting(2));
        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(queuedCaller.Token, cancellation.CancellationToken);
        Assert.False(active.IsCompleted);
        var survivor = renderer.RenderAsync(snapshot, options).AsTask();
        release.TrySetResult();
        await Task.WhenAll(active, survivor);
        Assert.Equal(new long[] { 1, 3 }, order);
    }

    [Fact]
    public async Task A6_A7_DeadlineAndUnexpectedInternalCancellationHaveDistinctResults()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        await using (var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Result(snapshot);
            },
        }))
        {
            await Assert.ThrowsAsync<TimeoutException>(() => renderer.RenderAsync(snapshot,
                new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                    TimeSpan.FromMilliseconds(50))).AsTask());
        }

        await using (var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) => throw new OperationCanceledException("internal"),
        }))
        {
            var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(snapshot,
                new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                    TimeSpan.FromSeconds(5))).AsTask());
            Assert.IsType<OperationCanceledException>(fault.InnerException);
        }
    }

    [Fact]
    public async Task A8_DisposeWinsActiveAndQueuedCallsAndAllDisposersShareCompletion()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (_, token) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Result(snapshot);
            },
        });
        var options = new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var active = renderer.RenderAsync(snapshot, options).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = renderer.RenderAsync(snapshot, options).AsTask();
        var firstDispose = renderer.DisposeAsync().AsTask();
        var secondDispose = renderer.DisposeAsync().AsTask();
        await Task.WhenAll(firstDispose, secondDispose).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => active);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
        Assert.Throws<ObjectDisposedException>(() => renderer.RenderAsync(snapshot, options));
        Assert.Equal(0, renderer.PhysicalQueuedNodeCountForTesting);
    }

    [Fact]
    public async Task A8_WorkCancellationCallbackCanSynchronouslyReenterDisposeWithoutDeadlock()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reentered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HeadlessMapRendererCore? renderer = null;
        renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (_, token) =>
            {
                using var registration = token.Register(() =>
                {
                    renderer!.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    reentered.TrySetResult();
                });
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Result(snapshot);
            },
        });

        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20))).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await renderer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await reentered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
        await renderer.DisposeAsync();
    }

    [Theory]
    [InlineData("caller", false)]
    [InlineData("caller", true)]
    [InlineData("timeout", false)]
    [InlineData("timeout", true)]
    [InlineData("dispose", false)]
    [InlineData("dispose", true)]
    public async Task A6_A8_AllWorkCancellationOriginsAllowSyncDisposeReentryAcrossThreadHandoff(
        string origin,
        bool handoff)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reentered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HeadlessMapRendererCore? renderer = null;
        renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = async (_, token) =>
            {
                using var registration = token.Register(() =>
                {
                    if (handoff)
                    {
                        Task.Run(() => renderer!.DisposeAsync().AsTask().GetAwaiter().GetResult())
                            .GetAwaiter().GetResult();
                    }
                    else
                    {
                        renderer!.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    }
                    reentered.TrySetResult();
                });
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Result(snapshot);
            },
        });
        using var caller = new CancellationTokenSource();
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(20)), caller.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        if (origin == "caller")
        {
            await Task.Run(caller.Cancel).WaitAsync(TimeSpan.FromSeconds(5));
        }
        else if (origin == "timeout")
        {
            await Task.Run(() => Assert.True(renderer.TimeoutCallForTesting(1)))
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        else
        {
            await Task.Run(async () => await renderer.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(5));
        }

        await reentered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (origin == "caller")
        {
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            Assert.Equal(caller.Token, canceled.CancellationToken);
        }
        else if (origin == "timeout")
        {
            await Assert.ThrowsAsync<TimeoutException>(() => call);
        }
        else
        {
            var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
            Assert.Equal("HeadlessMapRenderer", disposed.ObjectName);
        }
        await renderer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A8_DisposeWaitsForEveryQueuedPublicationAndCallResourceCleanup()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePublication = new ManualResetEventSlim();
        var cleanup = new ConcurrentQueue<(long CallId, string Resource)>();
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            BeforeCompletionPublication = id =>
            {
                if (id != 2) return;
                publicationBlocked.TrySetResult();
                releasePublication.Wait();
            },
            AfterWorkerStoppedDuringDispose = () => workerStopped.TrySetResult(),
            CallResourceCleanupObserved = (id, resource) => cleanup.Enqueue((id, resource)),
            ExecuteOverride = async (id, token) =>
            {
                if (id == 1)
                {
                    activeEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                return Result(snapshot);
            },
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));
        var active = renderer.RenderAsync(snapshot, options).AsTask();
        await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = Enumerable.Range(0, 8)
            .Select(_ => renderer.RenderAsync(snapshot, options).AsTask()).ToArray();

        var dispose = renderer.DisposeAsync().AsTask();
        await publicationBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await workerStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<TimeoutException>(
            () => dispose.WaitAsync(TimeSpan.FromMilliseconds(100)));
        Assert.False(queued[0].IsCompleted);
        releasePublication.Set();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<ObjectDisposedException>(() => active);
        foreach (var task in queued)
        {
            Assert.True(task.IsCompleted);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => task);
        }
        foreach (var callId in Enumerable.Range(1, 9).Select(static value => (long)value))
        {
            Assert.Equal(
                ["caller-registration", "deadline-timer", "work-cancellation"],
                cleanup.Where(item => item.CallId == callId).Select(static item => item.Resource).ToArray());
        }
        AssertQueueCounts(renderer, 0);
        AssertWakeState(renderer, false, 0);
    }

    [Fact]
    public async Task A8_DisposeBetweenAdmissionAndSignalReturnsOnlyTheReservedObjectDisposedTerminal()
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        using var admitted = new ManualResetEventSlim();
        using var releaseAdmission = new ManualResetEventSlim();
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            AfterQueueAdmission = _ =>
            {
                admitted.Set();
                releaseAdmission.Wait();
            },
            ExecuteOverride = (_, _) => ValueTask.FromResult(Result(snapshot)),
        });
        var options = new HeadlessCoreRenderOptions(
            HeadlessCoreFrameReadiness.FirstMatchingFrame, TimeSpan.FromSeconds(20));

        var invocation = Task.Run(async () => await renderer.RenderAsync(snapshot, options));
        Assert.True(admitted.Wait(TimeSpan.FromSeconds(5)));
        await renderer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        releaseAdmission.Set();

        var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(
            () => invocation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("HeadlessMapRenderer", disposed.ObjectName);
        Assert.Equal(0, renderer.PhysicalQueuedNodeCountForTesting);
        Assert.Equal(0, renderer.LivePendingCountForTesting);
        Assert.Equal(0, renderer.QueuedCapacityCountForTesting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A8_DisposeCannotReplaceAnAlreadyReservedSuccessOrFault(bool successReserved)
    {
        var snapshot = await SnapshotAsync(Content("a"), 16, 16);
        var publicationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePublication = new ManualResetEventSlim();
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            ExecuteOverride = (_, _) => successReserved
                ? ValueTask.FromResult(Result(snapshot))
                : throw new InvalidOperationException("reserved fault"),
            BeforeCompletionPublication = _ =>
            {
                publicationEntered.TrySetResult();
                releasePublication.Wait();
            },
        });
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(5))).AsTask();
        await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var dispose = renderer.DisposeAsync().AsTask();
        Assert.False(dispose.IsCompleted);
        releasePublication.Set();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        if (successReserved)
            Assert.Equal(snapshot.Revision, (await call).Revision);
        else
            Assert.Equal("reserved fault", (await Assert.ThrowsAsync<InvalidOperationException>(() => call)).Message);
        Assert.Throws<ObjectDisposedException>(() => renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.FirstMatchingFrame,
                TimeSpan.FromSeconds(5))));
    }

    [Fact]
    public async Task A8_DisposeWhileWaitingForARealFrameDetachesHandlerAndDisposesSessionOnce()
    {
        var blocked = new BlockingSource("b");
        var snapshot = await SnapshotAsync(Content(new Source("a", Tile()), blocked), 32, 32);
        var cleanup = new List<string>();
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            CleanupObserved = (_, resource) => cleanup.Add(resource),
        });
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles,
                TimeSpan.FromSeconds(20))).AsTask();
        await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await renderer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
        Assert.Equal("HeadlessMapRenderer", disposed.ObjectName);
        Assert.Equal(new[] { "handler", "session" }, cleanup);
    }

    [Fact]
    public async Task A8_DisposeAfterRealSurfaceCreationDiscardsWorkAndCleansEveryOwnedResourceOnce()
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), 32, 24);
        var surfaceCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseSurface = new ManualResetEventSlim();
        var cleanup = new List<string>();
        MultiSourceMapFrame? accepted = null;
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameAccepted = (_, frame) => accepted = frame,
            AfterSurfaceCreate = _ =>
            {
                surfaceCreated.TrySetResult();
                releaseSurface.Wait();
            },
            CleanupObserved = (_, resource) => cleanup.Add(resource),
        });
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles,
                TimeSpan.FromSeconds(20))).AsTask();
        await surfaceCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var dispose = renderer.DisposeAsync().AsTask();
        releaseSurface.Set();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
        Assert.Equal("HeadlessMapRenderer", disposed.ObjectName);
        Assert.Equal(new[] { "handler", "frame", "surface", "session" }, cleanup);
        Assert.Equal(1, Assert.IsType<MultiSourceMapFrame>(accepted).DisposeCountForTesting);
    }

    [Fact]
    public async Task A8_DisposeAfterPngCandidateBeforeSuccessReservationDiscardsTheCandidate()
    {
        var snapshot = await SnapshotAsync(Content(NoDataSource("a")), 32, 24);
        var candidateReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseReservation = new ManualResetEventSlim();
        var cleanup = new List<string>();
        MultiSourceMapFrame? accepted = null;
        var renderer = new HeadlessMapRendererCore(new HeadlessCoreTestHooks
        {
            FrameAccepted = (_, frame) => accepted = frame,
            CleanupObserved = (_, resource) => cleanup.Add(resource),
            BeforeSuccessReservation = _ =>
            {
                candidateReady.TrySetResult();
                releaseReservation.Wait();
            },
        });
        var call = renderer.RenderAsync(snapshot,
            new HeadlessCoreRenderOptions(HeadlessCoreFrameReadiness.CompleteVisibleTiles,
                TimeSpan.FromSeconds(20))).AsTask();
        await candidateReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var dispose = renderer.DisposeAsync().AsTask();
        releaseReservation.Set();
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        var disposed = await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
        Assert.Equal("HeadlessMapRenderer", disposed.ObjectName);
        Assert.Equal(new[] { "handler", "frame", "surface", "session" }, cleanup);
        Assert.Equal(1, Assert.IsType<MultiSourceMapFrame>(accepted).DisposeCountForTesting);
    }

    private static HeadlessCoreRenderResult Result(MapSnapshot snapshot) =>
        new([137, 80, 78, 71], 16, 16, snapshot.Revision, snapshot.Attribution, true);

    private static async Task<MapSnapshot> SnapshotAsync(
        MapContent content,
        double width,
        double height,
        double deviceScale = 1,
        MapCamera? camera = null)
    {
        await using var adapter = new SnapshotAdapter();
        await using var model = new MapModel(adapter,
            camera ?? new MapCamera(new LngLat(0, 0), 0), new MapViewport(width, height, deviceScale));
        model.SetContent(content);
        await model.StartAsync();
        return model.Snapshot;
    }

    private static MapContent Content(params string[] ids)
    {
        var sourcesJson = string.Join(',', ids.Select(static id => $"\"{id}\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}"));
        var layersJson = string.Join(',', ids.Select((id, index) =>
            $"{{\"id\":\"l{index}\",\"type\":\"line\",\"source\":\"{id}\",\"source-layer\":\"r\",\"paint\":{{\"line-color\":\"#ff0000\",\"line-width\":4}}}}"));
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(
            $"{{\"version\":8,\"sources\":{{{sourcesJson}}},\"layers\":[{layersJson}]}}"), new StyleBaseLocation("base"));
        var runtime = new StyleRuntimeBinding(context, new Resolver());
        var payload = Tile();
        var sources = ids.Select(id => new Source(id, payload)).ToArray();
        var bindings = sources.Select(source => MapSourceBinding.CreateCaller(source, context.Style,
            source.Descriptor.Id, "content-" + source.Descriptor.Id,
            AttributionResourceOriginKind.Caller, Inputs())).ToArray();
        return new MapContent(bindings, MapStyleBinding.Create(context.Style, Inputs()), runtime,
            Array.Empty<MapAssetBinding>(), AttributionPolicy.RequireResolved);
    }

    private static MapContent Content(params IMvtTileSource[] sources)
    {
        var ids = sources.Select(static source => source.Descriptor.Id).ToArray();
        var sourcesJson = string.Join(',', ids.Select(static id => $"\"{id}\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}"));
        var layersJson = string.Join(',', ids.Select((id, index) =>
            $"{{\"id\":\"l{index}\",\"type\":\"line\",\"source\":\"{id}\",\"source-layer\":\"r\"}}"));
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(
            $"{{\"version\":8,\"sources\":{{{sourcesJson}}},\"layers\":[{layersJson}]}}"), new StyleBaseLocation("base"));
        var bindings = sources.Select(source => MapSourceBinding.CreateCaller(source, context.Style,
            source.Descriptor.Id, "content-" + source.Descriptor.Id,
            AttributionResourceOriginKind.Caller, Inputs())).ToArray();
        return new MapContent(bindings, MapStyleBinding.Create(context.Style, Inputs()),
            new StyleRuntimeBinding(context, new Resolver()), Array.Empty<MapAssetBinding>(),
            AttributionPolicy.RequireResolved);
    }

    private static MapContent Content(
        StyleDocumentContext context,
        IStyleAssetResolver resolver,
        IRuntimeDiagnosticSink diagnosticSink,
        params IMvtTileSource[] sources)
    {
        var bindings = sources.Select(source => MapSourceBinding.CreateCaller(source, context.Style,
            source.Descriptor.Id, "content-" + source.Descriptor.Id,
            AttributionResourceOriginKind.Caller, Inputs())).ToArray();
        var assets = context.Style.Glyphs is { } glyphs
            ? new[] { MapAssetBinding.CreateCaller(AttributionResourceKind.Glyphs, glyphs, glyphs,
                AttributionResourceOriginKind.Caller, Inputs()) }
            : Array.Empty<MapAssetBinding>();
        return new MapContent(bindings, MapStyleBinding.Create(context.Style, Inputs()),
            new StyleRuntimeBinding(context, resolver, diagnosticSink: diagnosticSink), assets,
            AttributionPolicy.RequireResolved);
    }

    private static StyleDocumentContext TwoSourceLabelContext(string placement)
    {
        var layout = placement == "point"
            ? "\"symbol-placement\":\"point\""
            : "\"symbol-placement\":\"line\",\"symbol-spacing\":250";
        var json = $"{{\"version\":8,\"glyphs\":\"opaque/{{fontstack}}/{{range}}.pbf\",\"sources\":{{\"a\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"b\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}}},\"layers\":["
            + $"{{\"id\":\"a-fill\",\"type\":\"fill\",\"source\":\"a\",\"source-layer\":\"land\"}},{{\"id\":\"a-{placement}\",\"type\":\"symbol\",\"source\":\"a\",\"source-layer\":\"land\",\"layout\":{{{layout},\"text-field\":\"A\",\"text-font\":[\"Test\"],\"text-size\":24}}}},"
            + $"{{\"id\":\"b-fill\",\"type\":\"fill\",\"source\":\"b\",\"source-layer\":\"land\"}},{{\"id\":\"b-{placement}\",\"type\":\"symbol\",\"source\":\"b\",\"source-layer\":\"land\",\"layout\":{{{layout},\"text-field\":\"B\",\"text-font\":[\"Test\"],\"text-size\":24}}}}]}}";
        return StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
    }

    private static IMvtTileSource MixedGeometrySource(string id) =>
        (IMvtTileSource)CreateMultiSourceFixture("MixedGeometrySource", id);

    private static IMvtTileSource LineGeometrySource(string id) =>
        (IMvtTileSource)CreateMultiSourceFixture("LineGeometrySource", id);

    private static IMvtTileSource NoDataSource(string id) =>
        (IMvtTileSource)CreateMultiSourceFixture("NoDataSource", id);

    private static IStyleAssetResolver FoundGlyphResolver() =>
        (IStyleAssetResolver)CreateMultiSourceFixture("FoundGlyphResolver");

    private static IRuntimeDiagnosticSink DiagnosticSink() =>
        (IRuntimeDiagnosticSink)CreateMultiSourceFixture("Sink");

    private static object CreateMultiSourceFixture(string nestedType, params object[] arguments)
    {
        var type = typeof(MultiSourceMapSessionTests).GetNestedType(nestedType, BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing D0 fixture {nestedType}.");
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                   binder: null, args: arguments, culture: null)
               ?? throw new InvalidOperationException($"Could not create D0 fixture {nestedType}.");
    }

    private static IReadOnlyList<AttributionDeclarationInput> Inputs() =>
        [new(AttributionInputKind.Caller, 0, AttributionDeclaration.NotRequired("test"))];

    private static byte[] Tile()
    {
        var feature = new List<byte>();
        Tag(feature, 3, 0); Varint(feature, 2);
        Tag(feature, 4, 2);
        var geometry = new List<byte>();
        foreach (var value in new uint[] { 9, 20, 512, 10, 984, 0 }) Varint(geometry, value);
        Bytes(feature, geometry.ToArray());
        var layer = new List<byte>();
        Tag(layer, 1, 2); Bytes(layer, Encoding.UTF8.GetBytes("r"));
        Tag(layer, 2, 2); Bytes(layer, feature.ToArray());
        Tag(layer, 5, 0); Varint(layer, 512);
        Tag(layer, 15, 0); Varint(layer, 2);
        var tile = new List<byte>(); Tag(tile, 3, 2); Bytes(tile, layer.ToArray());
        return tile.ToArray();
    }

    private static void Tag(List<byte> output, int field, int wire) => Varint(output, (ulong)((field << 3) | wire));
    private static void Bytes(List<byte> output, byte[] value) { Varint(output, (ulong)value.Length); output.AddRange(value); }
    private static void Varint(List<byte> output, ulong value)
    {
        while (value >= 0x80) { output.Add((byte)(value | 0x80)); value >>= 7; }
        output.Add((byte)value);
    }

    private static async Task Eventually(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate()) await Task.Delay(10, timeout.Token);
    }

    private static void AssertQueueCounts(HeadlessMapRendererCore renderer, int expected)
    {
        Assert.Equal(expected, renderer.PhysicalQueuedNodeCountForTesting);
        Assert.Equal(expected, renderer.LivePendingCountForTesting);
        Assert.Equal(expected, renderer.QueuedCapacityCountForTesting);
        Assert.InRange(renderer.PhysicalQueuedNodeCountForTesting, 0, 64);
    }

    private static void AssertWakeState(
        HeadlessMapRendererCore renderer,
        bool expectedScheduled,
        int expectedSignalCount)
    {
        Assert.Equal(expectedScheduled, renderer.WorkerWakeScheduledForTesting);
        Assert.Equal(expectedSignalCount, renderer.WorkerSignalCountForTesting);
        Assert.InRange(renderer.WorkerSignalCountForTesting, 0, 1);
    }

    private sealed class SnapshotAdapter : IMapPresentationAdapter
    {
        public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
        public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Source(string id, byte[] payload) : IMvtTileSource, IAsyncDisposable
    {
        internal int DisposeCalls;
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 4, true));
        public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, payload));
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCalls);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingSource(string id) : IMvtTileSource
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MvtTileSourceDescriptor Descriptor { get; } = new(id, new TilePyramidSpec(0, 4, true));
        public async ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return MvtFetchResult.FromNoData(tile, NoDataReason.NotFound);
        }
        internal void Release() => _release.TrySetResult();
    }

    private sealed class Resolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
