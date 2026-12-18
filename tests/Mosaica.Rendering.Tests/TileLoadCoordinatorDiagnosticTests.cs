using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed class TileLoadCoordinatorDiagnosticTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_7a1_A1_CurrentReadyBoundTracksCanonicalCoverageAcrossGenerations()
    {
        var source = new CoordinatorFakeSource();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var style = CoordinatorTestSupport.Style();
        var a = new TileId(8, 2, 1);
        var b = new TileId(8, 3, 1);
        var c = new TileId(8, 4, 1);

        async Task<TileWorkDiagnosticSnapshot> SubmitAndCapture(
            IReadOnlyList<TileSnapshotItem> items,
            int distinct)
        {
            var handle = coordinator.SubmitSnapshot(items, style);
            foreach (var tile in items.Select(static item => item.Placement.Tile).Distinct())
            {
                Assert.Equal(TileLoadOutcomeKind.Ready, (await handle.WaitForOutcomeAsync(tile)).Kind);
            }

            var diagnostic = coordinator.CaptureWorkDiagnostics(handle);
            Assert.NotNull(diagnostic);
            Assert.Equal(distinct, diagnostic!.ReadyCurrentCount);
            Assert.Equal(0, diagnostic.RetiredProtectedCount);
            Assert.Equal(distinct, diagnostic.ReadyCount);
            return diagnostic;
        }

        await SubmitAndCapture(
            [
                new TileSnapshotItem(new TilePlacement(a, -1), 1),
                new TileSnapshotItem(new TilePlacement(a, 0), 2),
            ],
            distinct: 1);
        await SubmitAndCapture([new TileSnapshotItem(new TilePlacement(b, 0), 0)], distinct: 1);
        await SubmitAndCapture([new TileSnapshotItem(new TilePlacement(c, 0), 0)], distinct: 1);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_7a1_A2_DuplicateCanonicalInputNeverCreatesAdditionalResident()
    {
        var source = new CoordinatorFakeSource();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var style = CoordinatorTestSupport.Style();
        var tile = new TileId(8, 5, 2);
        var first = coordinator.SubmitSnapshot(
            [
                new TileSnapshotItem(new TilePlacement(tile, -2), 1),
                new TileSnapshotItem(new TilePlacement(tile, 0), 2),
                new TileSnapshotItem(new TilePlacement(tile, 3), 3),
            ],
            style);
        Assert.Equal(TileLoadOutcomeKind.Ready, (await first.WaitForOutcomeAsync(tile)).Kind);
        var second = coordinator.SubmitSnapshot(
            [
                new TileSnapshotItem(new TilePlacement(tile, 4), 4),
                new TileSnapshotItem(new TilePlacement(tile, 0), 5),
            ],
            style);
        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(tile)).Kind);
        var diagnostic = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(diagnostic);
        Assert.Equal(1, diagnostic!.ReadyCurrentCount);
        Assert.Equal(1, diagnostic.ReadyCount);
        Assert.Equal(0, diagnostic.RetiredProtectedCount);
        Assert.True(diagnostic.InputDuplicateCollapseCount >= 1);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_7a1_A3_LeaseAndPinEachProtectOneRetiredResidentUntilFinalOwnerRelease()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var firstStyle = CoordinatorTestSupport.Style();
        var secondStyle = CoordinatorTestSupport.Style();
        var thirdStyle = CoordinatorTestSupport.Style();
        var tile = new TileId(8, 6, 2);

        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], firstStyle);
        await CoordinatorTestSupport.AwaitReadyAsync(first, tile);
        var firstLease = first.TryAcquire(tile).Lease!;
        var firstPin = firstLease.AcquireDrawPin();
        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], secondStyle);
        await CoordinatorTestSupport.AwaitReadyAsync(second, tile);
        var protectedAfterSwitch = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(protectedAfterSwitch);
        Assert.Equal(1, protectedAfterSwitch!.RetiredProtectedCount);
        Assert.Equal(2, protectedAfterSwitch.ReadyCount);

        firstLease.Dispose();
        var protectedByPin = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(protectedByPin);
        Assert.Equal(1, protectedByPin!.RetiredProtectedCount);
        firstPin.Dispose();
        var released = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(released);
        Assert.Equal(0, released!.RetiredProtectedCount);
        Assert.Equal(1, released.ReadyCount);

        var secondLease = second.TryAcquire(tile).Lease!;
        var secondPin = secondLease.AcquireDrawPin();
        var third = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], thirdStyle);
        await CoordinatorTestSupport.AwaitReadyAsync(third, tile);
        secondPin.Dispose();
        var protectedByLease = coordinator.CaptureWorkDiagnostics(third);
        Assert.NotNull(protectedByLease);
        Assert.Equal(1, protectedByLease!.RetiredProtectedCount);
        secondLease.Dispose();
        var releasedByLease = coordinator.CaptureWorkDiagnostics(third);
        Assert.NotNull(releasedByLease);
        Assert.Equal(0, releasedByLease!.RetiredProtectedCount);
        Assert.Equal(1, releasedByLease.ReadyCount);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(TileLoadOutcomeKind.TransientFailure)]
    [InlineData(TileLoadOutcomeKind.NoData)]
    public async Task P9_7a1_A4_TerminalOutcomeNeverBecomesReadyResident(object expectedValue)
    {
        var expected = (TileLoadOutcomeKind)expectedValue;
        var tile = new TileId(8, 7, expected == TileLoadOutcomeKind.NoData ? 0 : 1);
        var source = new CoordinatorFakeSource
        {
            FetchHandler = (requested, _) => new ValueTask<MvtFetchResult>(
                expected == TileLoadOutcomeKind.NoData
                    ? MvtFetchResult.FromNoData(requested, NoDataReason.NotFound)
                    : MvtFetchResult.FromTransientFailure(requested, new FailureInfo("transient"))),
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        Assert.Equal(expected, (await handle.WaitForOutcomeAsync(tile)).Kind);
        var diagnostic = coordinator.CaptureWorkDiagnostics(handle);
        Assert.NotNull(diagnostic);
        Assert.Equal(0, diagnostic!.ReadyCount);
        Assert.Equal(0, diagnostic.ReadyCurrentCount);
        Assert.Equal(0, diagnostic.SourceWorkCount);
        Assert.Equal(0, diagnostic.PrepareWorkCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A1_InputDuplicateCollapseIsDistinctFromWorkJoins()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source,
            preparer,
            CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(4, 3, 2);
        var handle = coordinator.SubmitSnapshot(
            [
                new TileSnapshotItem(new TilePlacement(tile, -1), 3),
                new TileSnapshotItem(new TilePlacement(tile, 0), 1),
                new TileSnapshotItem(new TilePlacement(tile, 1), 7),
            ],
            CoordinatorTestSupport.Style());

        Assert.Equal(TileLoadOutcomeKind.Ready, (await handle.WaitForOutcomeAsync(tile)).Kind);
        var diagnostic = coordinator.CaptureWorkDiagnostics(handle);
        Assert.NotNull(diagnostic);
        Assert.Equal(2, diagnostic.InputDuplicateCollapseCount);
        Assert.Equal(0, diagnostic.QueuedJoinCount);
        Assert.Equal(0, diagnostic.InFlightJoinCount);
        Assert.Equal(1, diagnostic.FetchStartCount);
        Assert.Equal(1, diagnostic.DecodeStartCount);
        Assert.Equal(1, diagnostic.PrepareStartCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A1_QueuedJoinIsCountedAtSubmitAndNotByWorkerReconcile()
    {
        var blocker = new TileId(3, 0, 0);
        var target = new TileId(3, 1, 0);
        var source = new CoordinatorFakeSource();
        var blockerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.FetchHandler = async (tile, cancellationToken) =>
        {
            if (tile == blocker)
            {
                blockerEntered.TrySetResult();
                await releaseBlocker.Task.WaitAsync(cancellationToken);
            }

            return MvtFetchResult.FromData(tile, [1]);
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source,
            new CoordinatorFakePreparer(),
            CoordinatorTestSupport.DecoderOptions(fetch: 1, cpu: 1, workers: 1));
        var style = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(blocker, -10), new TileSnapshotItem(target, 10)],
            style);
        await blockerEntered.Task;
        var before = coordinator.CaptureWorkDiagnostics(first);
        Assert.NotNull(before);
        await WaitForPhaseAsync(coordinator, first, target, TileWorkPhase.FetchQueued);
        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(target)], style);
        var after = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(after);

        Assert.Equal(before.QueuedJoinCount + 1, after.QueuedJoinCount);
        Assert.Equal(before.InFlightJoinCount, after.InFlightJoinCount);
        Assert.Equal(before.FetchStartCount, after.FetchStartCount);
        releaseBlocker.TrySetResult();
        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(target)).Kind);

        var completed = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(completed);
        Assert.Equal(after.QueuedJoinCount, completed.QueuedJoinCount);
        Assert.Equal(after.InFlightJoinCount, completed.InFlightJoinCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A1_FetchingJoinIsCountedOnceAndSharesFetch()
    {
        var tile = new TileId(3, 2, 0);
        var source = new CoordinatorFakeSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.FetchHandler = async (requested, cancellationToken) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return MvtFetchResult.FromData(requested, [1]);
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source,
            new CoordinatorFakePreparer(),
            CoordinatorTestSupport.DecoderOptions(fetch: 1, cpu: 1, workers: 1));
        var style = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        await entered.Task;
        var before = coordinator.CaptureWorkDiagnostics(first);
        Assert.NotNull(before);
        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        var joined = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(joined);
        Assert.Equal(before.InFlightJoinCount + 1, joined.InFlightJoinCount);
        Assert.Equal(before.FetchStartCount, joined.FetchStartCount);
        release.TrySetResult();
        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(tile)).Kind);
        Assert.Equal(1, source.FetchCount);
        var completed = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(completed);
        Assert.Equal(joined.InFlightJoinCount, completed.InFlightJoinCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A1_InFlightJoinCounterDoesNotCountUnrelatedReconcile()
    {
        var target = new TileId(3, 3, 0);
        var pulse = new TileId(3, 4, 0);
        var targetEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pulseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pulseReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTarget = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePulse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new CoordinatorFakeSource
        {
            FetchHandler = async (tile, cancellationToken) =>
            {
                if (tile == target)
                {
                    targetEntered.TrySetResult();
                    await releaseTarget.Task.WaitAsync(cancellationToken);
                }
                else if (tile == pulse)
                {
                    pulseEntered.TrySetResult();
                    await releasePulse.Task.WaitAsync(cancellationToken);
                    pulseReturned.TrySetResult();
                }

                return MvtFetchResult.FromData(tile, [1]);
            },
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source,
            new CoordinatorFakePreparer(),
            CoordinatorTestSupport.DecoderOptions(fetch: 2, cpu: 1, workers: 2));
        var style = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(target, -10), new TileSnapshotItem(pulse, 10)],
            style);
        await targetEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await pulseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var before = coordinator.CaptureWorkDiagnostics(first);
        Assert.NotNull(before);

        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(target)], style);
        var joined = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(joined);
        Assert.Equal(before!.InFlightJoinCount + 1, joined!.InFlightJoinCount);

        releasePulse.TrySetResult();
        await pulseReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (coordinator.SourceWorkCount != 1)
        {
            await Task.Delay(5, timeout.Token);
        }

        var afterUnrelatedCompletion = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(afterUnrelatedCompletion);
        Assert.Equal(joined.InFlightJoinCount, afterUnrelatedCompletion!.InFlightJoinCount);

        releaseTarget.TrySetResult();
        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(target)).Kind);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A1_DecodingJoinIsCountedOnceAndSharesDecodedContent()
    {
        var tile = new TileId(3, 2, 1);
        var decoderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDecoder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = CoordinatorTestSupport.DecoderOptions(fetch: 1, cpu: 1, workers: 1);
        options.Decoder = _ =>
        {
            decoderEntered.TrySetResult();
            releaseDecoder.Task.GetAwaiter().GetResult();
            return new DecodedVectorTile([]);
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            new CoordinatorFakeSource(),
            new CoordinatorFakePreparer(),
            options);
        var style = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        await decoderEntered.Task;
        var before = coordinator.CaptureWorkDiagnostics(first);
        Assert.NotNull(before);
        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        var joined = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(joined);
        Assert.Equal(before.InFlightJoinCount + 1, joined.InFlightJoinCount);
        Assert.Equal(1, joined.DecodeStartCount);
        releaseDecoder.TrySetResult();
        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(tile)).Kind);
        var completed = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(completed);
        Assert.Equal(joined.InFlightJoinCount, completed.InFlightJoinCount);
        Assert.Equal(1, completed.DecodeStartCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A1_PreparingJoinIsCountedOnceAndDoesNotRepeatPrepare()
    {
        var tile = new TileId(3, 2, 2);
        var prepareEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrepare = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparer = new CoordinatorFakePreparer();
        preparer.PrepareHandler = (sourceId, requested, _, style, revision) =>
        {
            prepareEntered.TrySetResult();
            releasePrepare.Task.GetAwaiter().GetResult();
            return new CoordinatorFakePreparedTile(new PreparedTileKey(
                sourceId, requested, revision, style.Revision, RenderBackendKind.Skia));
        };
        var source = new CoordinatorFakeSource();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source,
            preparer,
            CoordinatorTestSupport.DecoderOptions(fetch: 1, cpu: 1, workers: 1));
        var style = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        await prepareEntered.Task;
        var before = coordinator.CaptureWorkDiagnostics(first);
        Assert.NotNull(before);
        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        var joined = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(joined);
        Assert.Equal(before.InFlightJoinCount + 1, joined.InFlightJoinCount);
        Assert.Equal(1, joined.PrepareStartCount);
        releasePrepare.TrySetResult();
        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(tile)).Kind);
        Assert.Equal(1, preparer.PrepareCount);
        var completed = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(completed);
        Assert.Equal(joined.InFlightJoinCount, completed.InFlightJoinCount);
        Assert.Equal(1, completed.PrepareStartCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A2_ReadyCurrentInheritanceAvoidsAllWorkAndCountsReuse()
    {
        var tile = new TileId(4, 1, 0);
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var style = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        await CoordinatorTestSupport.AwaitReadyAsync(first, tile);
        var firstLease = first.TryAcquire(tile).Lease;
        Assert.NotNull(firstLease);
        var firstPin = firstLease!.AcquireDrawPin();
        var firstPrepared = firstPin.Raw;
        var before = coordinator.CaptureWorkDiagnostics(first);
        Assert.NotNull(before);
        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        var inherited = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(inherited);
        Assert.Equal(before.ReadyCurrentReuseCount + 1, inherited.ReadyCurrentReuseCount);
        Assert.Equal(before.FetchStartCount, inherited.FetchStartCount);
        Assert.Equal(before.DecodeStartCount, inherited.DecodeStartCount);
        Assert.Equal(before.PrepareStartCount, inherited.PrepareStartCount);
        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(tile)).Kind);
        var secondLease = second.TryAcquire(tile).Lease;
        Assert.NotNull(secondLease);
        var secondPin = secondLease!.AcquireDrawPin();
        Assert.Same(firstPrepared, secondPin.Raw);
        Assert.Equal(firstLease.Key, secondLease.Key);
        secondPin.Dispose();
        secondLease.Dispose();
        firstPin.Dispose();
        firstLease.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_StyleChangeDuringPrepareReusesDecodedAndStartsOnlyNewPrepare()
    {
        var tile = new TileId(5, 2, 1);
        var firstPrepareEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPrepare = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparer = new CoordinatorFakePreparer();
        var prepareCalls = 0;
        preparer.PrepareHandler = (sourceId, requested, _, style, revision) =>
        {
            if (Interlocked.Increment(ref prepareCalls) == 1)
            {
                firstPrepareEntered.TrySetResult();
                releaseFirstPrepare.Task.GetAwaiter().GetResult();
            }

            return new CoordinatorFakePreparedTile(new PreparedTileKey(
                sourceId, requested, revision, style.Revision, RenderBackendKind.Skia));
        };
        var source = new CoordinatorFakeSource();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source,
            preparer,
            CoordinatorTestSupport.DecoderOptions(fetch: 1, cpu: 2, workers: 2));
        var firstStyle = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], firstStyle);
        await firstPrepareEntered.Task;
        var firstCapture = coordinator.CaptureWorkDiagnostics(first);
        Assert.NotNull(firstCapture);

        var secondStyle = CoordinatorTestSupport.Style();
        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], secondStyle);
        releaseFirstPrepare.TrySetResult();
        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(tile)).Kind);

        var completed = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(completed);
        Assert.Equal(1, completed!.FetchStartCount);
        Assert.Equal(1, completed.DecodeStartCount);
        Assert.Equal(2, completed.PrepareStartCount);
        Assert.Equal(1, completed.DecodedReuseCount);
        Assert.Equal(1, source.FetchCount);
        Assert.Equal(2, preparer.PrepareCount);
        Assert.Equal(secondStyle.Revision, preparer.Keys[^1].StyleRevision);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_StyleChangeAfterReadyDoesNotReusePreparedIdentity()
    {
        var tile = new TileId(5, 2, 2);
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var first = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(tile)],
            CoordinatorTestSupport.Style());
        await CoordinatorTestSupport.AwaitReadyAsync(first, tile);
        var oldLease = first.TryAcquire(tile).Lease;
        Assert.NotNull(oldLease);
        var oldPin = oldLease!.AcquireDrawPin();
        var oldKey = oldLease.Key;
        var second = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(tile)],
            CoordinatorTestSupport.Style());
        await CoordinatorTestSupport.AwaitReadyAsync(second, tile);
        var newLease = second.TryAcquire(tile).Lease;
        Assert.NotNull(newLease);
        var newPin = newLease!.AcquireDrawPin();
        Assert.NotSame(oldPin.Raw, newPin.Raw);
        Assert.NotEqual(oldKey, newLease.Key);
        Assert.NotEqual(oldKey.StyleRevision, newLease.Key.StyleRevision);
        var diagnostic = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(diagnostic);
        Assert.Equal(2, diagnostic!.FetchStartCount);
        Assert.Equal(2, diagnostic.DecodeStartCount);
        Assert.Equal(2, diagnostic.PrepareStartCount);
        Assert.Equal(0, diagnostic.DecodedReuseCount);
        Assert.Equal(2, source.FetchCount);
        newPin.Dispose();
        newLease.Dispose();
        oldPin.Dispose();
        oldLease.Dispose();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_ContentRevisionChangeRetainsProtectedOldResidentUntilFinalPinRelease()
    {
        var tile = new TileId(5, 2, 3);
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var style = CoordinatorTestSupport.Style();

        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        await CoordinatorTestSupport.AwaitReadyAsync(first, tile);
        var oldLease = first.TryAcquire(tile).Lease;
        Assert.NotNull(oldLease);
        var oldPin = oldLease!.AcquireDrawPin();
        var oldKey = oldLease.Key;
        var oldPrepared = oldPin.Raw;

        _ = coordinator.SubmitSnapshot(Array.Empty<TileSnapshotItem>(), style);
        var replacement = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        await CoordinatorTestSupport.AwaitReadyAsync(replacement, tile);
        var newLease = replacement.TryAcquire(tile).Lease;
        Assert.NotNull(newLease);
        var newPin = newLease!.AcquireDrawPin();

        Assert.NotEqual(oldKey.ContentRevision, newLease.Key.ContentRevision);
        Assert.NotSame(oldPrepared, newPin.Raw);
        Assert.Equal(2, preparer.PrepareCount);
        Assert.Equal(0, oldPrepared.DisposeCount);

        newPin.Dispose();
        newLease.Dispose();
        Assert.Equal(0, oldPrepared.DisposeCount);
        oldPin.Dispose();
        oldLease.Dispose();
        Assert.Equal(1, oldPrepared.DisposeCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A4_RetiredResidentStaysAliveForPinAfterLeaseRelease()
    {
        var tile = new TileId(5, 3, 0);
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await CoordinatorTestSupport.AwaitReadyAsync(first, tile);
        var oldLease = first.TryAcquire(tile).Lease!;
        var oldPin = oldLease.AcquireDrawPin();
        var oldPrepared = preparer.Prepared.Single();

        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        await CoordinatorTestSupport.AwaitReadyAsync(second, tile);
        var protectedCapture = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(protectedCapture);
        Assert.Equal(1, protectedCapture!.RetiredProtectedCount);
        Assert.Equal(1, protectedCapture.ReadyCurrentCount);
        Assert.Equal(2, protectedCapture.ReadyCount);
        Assert.Equal(0, oldPrepared.DisposeCount);

        oldLease.Dispose();
        Assert.Equal(0, oldPrepared.DisposeCount);
        var afterLeaseRelease = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(afterLeaseRelease);
        Assert.Equal(1, afterLeaseRelease!.RetiredProtectedCount);

        oldPin.Dispose();
        Assert.Equal(1, oldPrepared.DisposeCount);
        var newLease = second.TryAcquire(tile).Lease;
        Assert.NotNull(newLease);
        newLease!.Dispose();
        Assert.Equal(1, coordinator.ReadyCurrentCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_TransientFailureClearsAllIndexesAndRetriesAsNewWork()
    {
        var source = new CoordinatorFakeSource();
        var attempts = 0;
        source.FetchHandler = (tile, _) =>
            new ValueTask<MvtFetchResult>(
                Interlocked.Increment(ref attempts) == 1
                    ? MvtFetchResult.FromTransientFailure(tile, new FailureInfo("transient"))
                    : MvtFetchResult.FromData(tile, [1]));
        var preparer = new CoordinatorFakePreparer();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(6, 0, 0);
        var style = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        Assert.Equal(TileLoadOutcomeKind.TransientFailure, (await first.WaitForOutcomeAsync(tile)).Kind);
        var failed = coordinator.CaptureWorkDiagnostics(first);
        Assert.NotNull(failed);
        Assert.Equal(0, failed!.SourceWorkCount);
        Assert.Equal(0, failed.PrepareWorkCount);
        Assert.Equal(0, failed.ReadyCount);
        Assert.Equal(0, failed.ReadyCurrentCount);

        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(tile)).Kind);
        var retried = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(retried);
        Assert.Equal(2, retried!.FetchStartCount);
        Assert.Equal(1, retried.DecodeStartCount);
        Assert.Equal(1, retried.PrepareStartCount);

        var retryKey = AcquireReadyKey(second, tile);
        Assert.Equal(source.Descriptor.Id, retryKey.SourceId);
        Assert.Equal(tile, retryKey.Tile);
        Assert.Equal(new TileContentRevision(1), retryKey.ContentRevision);
        Assert.Equal(style.Revision, retryKey.StyleRevision);
        Assert.Equal(RenderBackendKind.Skia, retryKey.BackendKind);
        Assert.Equal(retryKey, retried.Items[tile].PreparedKey);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_DecodeFailureClearsAllIndexesAndRetriesFetchDecode()
    {
        var source = new CoordinatorFakeSource();
        var decodeCalls = 0;
        var options = CoordinatorTestSupport.DecoderOptions();
        options.Decoder = _ =>
        {
            if (Interlocked.Increment(ref decodeCalls) == 1)
            {
                throw new MvtDecodeException(MvtDecodeStage.Wire, "decode failure");
            }

            return new DecodedVectorTile([]);
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), options);
        var tile = new TileId(6, 1, 0);
        var style = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        Assert.Equal(TileLoadOutcomeKind.DecodeFailure, (await first.WaitForOutcomeAsync(tile)).Kind);
        var failed = coordinator.CaptureWorkDiagnostics(first);
        Assert.NotNull(failed);
        Assert.Equal(0, failed!.SourceWorkCount);
        Assert.Equal(0, failed.PrepareWorkCount);
        Assert.Equal(0, failed.ReadyCount);
        Assert.Equal(0, failed.ReadyCurrentCount);

        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(tile)).Kind);
        var retried = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(retried);
        Assert.Equal(2, retried!.FetchStartCount);
        Assert.Equal(2, retried.DecodeStartCount);
        Assert.Equal(1, retried.PrepareStartCount);

        var retryKey = AcquireReadyKey(second, tile);
        Assert.Equal(source.Descriptor.Id, retryKey.SourceId);
        Assert.Equal(tile, retryKey.Tile);
        Assert.Equal(new TileContentRevision(2), retryKey.ContentRevision);
        Assert.Equal(style.Revision, retryKey.StyleRevision);
        Assert.Equal(RenderBackendKind.Skia, retryKey.BackendKind);
        Assert.Equal(retryKey, retried.Items[tile].PreparedKey);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A5_PrepareFailureClearsAllIndexesAndRetriesWholePipeline()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer();
        var prepareCalls = 0;
        var failedContentRevision = 0L;
        preparer.PrepareHandler = (sourceId, tile, _, style, revision) =>
        {
            if (Interlocked.Increment(ref prepareCalls) == 1)
            {
                failedContentRevision = revision.Value;
                throw new InvalidOperationException("prepare failure");
            }

            return new CoordinatorFakePreparedTile(new PreparedTileKey(
                sourceId, tile, revision, style.Revision, RenderBackendKind.Skia));
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(6, 2, 0);
        var style = CoordinatorTestSupport.Style();
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        Assert.Equal(TileLoadOutcomeKind.PrepareFailure, (await first.WaitForOutcomeAsync(tile)).Kind);
        var failed = coordinator.CaptureWorkDiagnostics(first);
        Assert.NotNull(failed);
        Assert.Equal(0, failed!.SourceWorkCount);
        Assert.Equal(0, failed.PrepareWorkCount);
        Assert.Equal(0, failed.ReadyCount);
        Assert.Equal(0, failed.ReadyCurrentCount);

        var second = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        Assert.Equal(TileLoadOutcomeKind.Ready, (await second.WaitForOutcomeAsync(tile)).Kind);
        var retried = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(retried);
        Assert.Equal(2, retried!.FetchStartCount);
        Assert.Equal(2, retried.DecodeStartCount);
        Assert.Equal(2, retried.PrepareStartCount);

        Assert.Equal(1, failedContentRevision);
        var retryKey = AcquireReadyKey(second, tile);
        Assert.Equal(source.Descriptor.Id, retryKey.SourceId);
        Assert.Equal(tile, retryKey.Tile);
        Assert.True(retryKey.ContentRevision.Value > failedContentRevision);
        Assert.Equal(new TileContentRevision(2), retryKey.ContentRevision);
        Assert.Equal(style.Revision, retryKey.StyleRevision);
        Assert.Equal(RenderBackendKind.Skia, retryKey.BackendKind);
        Assert.Equal(retryKey, retried.Items[tile].PreparedKey);
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A5_NoDataAndPermanentFailureNeverBecomeResidents(bool permanent)
    {
        var source = new CoordinatorFakeSource
        {
            FetchHandler = (tile, _) => new ValueTask<MvtFetchResult>(
                permanent
                    ? MvtFetchResult.FromPermanentFailure(tile, new FailureInfo("permanent"))
                    : MvtFetchResult.FromNoData(tile, NoDataReason.NotFound)),
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(6, 3, permanent ? 1 : 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
        var expected = permanent ? TileLoadOutcomeKind.PermanentFailure : TileLoadOutcomeKind.NoData;
        Assert.Equal(expected, (await handle.WaitForOutcomeAsync(tile)).Kind);
        var diagnostic = coordinator.CaptureWorkDiagnostics(handle);
        Assert.NotNull(diagnostic);
        Assert.Equal(0, diagnostic!.SourceWorkCount);
        Assert.Equal(0, diagnostic.PrepareWorkCount);
        Assert.Equal(0, diagnostic.ReadyCount);
        Assert.Equal(0, diagnostic.ReadyCurrentCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_7a1_A8_CoordinatorDisposeClearsAllOwners()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new CoordinatorFakeSource
        {
            FetchHandler = async (_, cancellationToken) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return MvtFetchResult.FromData(new TileId(1, 0, 0), [1]);
            },
        };
        var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        try
        {
            var tile = new TileId(6, 4, 0);
            _ = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());
            await entered.Task;
            await coordinator.DisposeAsync();
            Assert.Equal(0, coordinator.SourceWorkCount);
            Assert.Equal(0, coordinator.PrepareWorkCount);
            Assert.Equal(0, coordinator.ReadyCount);
            Assert.Equal(0, coordinator.ReadyCurrentCount);
        }
        finally
        {
            await coordinator.DisposeAsync();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_7a1_A8_DiagnosticCaptureDoesNotChangeOutcomeOrWorkLifecycle()
    {
        static async Task<DiagnosticRunResult>
            RunAsync(bool observe, CompiledStyle style)
        {
            var source = new CoordinatorFakeSource();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.FetchHandler = async (tile, cancellationToken) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
                return MvtFetchResult.FromData(tile, [1]);
            };
            var preparer = new CoordinatorFakePreparer();
            var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
                source, preparer, CoordinatorTestSupport.DecoderOptions());
            try
            {
                var tile = new TileId(7, 0, 0);
                var handle = coordinator.SubmitSnapshot(
                    [new TileSnapshotItem(tile)],
                    style);
                await entered.Task;
                if (observe)
                {
                    for (var i = 0; i < 8; i++)
                    {
                        var capture = coordinator.CaptureWorkDiagnostics(handle);
                        Assert.NotNull(capture);
                        await Task.Yield();
                    }
                }

                release.TrySetResult();
                var outcome = await handle.WaitForOutcomeAsync(tile);
                var completed = coordinator.CaptureWorkDiagnostics(handle);
                Assert.NotNull(completed);
                var prepared = Assert.Single(preparer.Prepared);
                var acquired = handle.TryAcquire(tile);
                Assert.True(acquired.IsReady);
                var readyLease = acquired.Lease!;
                var readyKey = readyLease.Key;
                var diagnosticKey = completed!.Items[tile].PreparedKey;
                Assert.Equal(readyKey, diagnosticKey);
                readyLease.Dispose();
                var result = new DiagnosticRunResult(
                    outcome.Kind,
                    completed.FetchStartCount,
                    completed.DecodeStartCount,
                    completed.PrepareStartCount,
                    completed.InputDuplicateCollapseCount,
                    completed.QueuedJoinCount,
                    completed.InFlightJoinCount,
                    completed.DecodedReuseCount,
                    completed.ReadyCurrentReuseCount,
                    completed.SourceWorkCount,
                    completed.PrepareWorkCount,
                    completed.ReadyCount,
                    completed.ReadyCurrentCount,
                    completed.LatestGeneration,
                    completed.CoordinatorState,
                    prepared.DisposeCount,
                    readyKey);
                await coordinator.DisposeAsync();
                return result with { Disposed = prepared.DisposeCount };
            }
            finally
            {
                await coordinator.DisposeAsync();
            }
        }

        var style = CoordinatorTestSupport.Style();
        var withoutCapture = await RunAsync(observe: false, style: style);
        var withCapture = await RunAsync(observe: true, style: style);
        Assert.Equal(withoutCapture, withCapture);
        Assert.Equal(TileLoadOutcomeKind.Ready, withCapture.Outcome);
        Assert.Equal(withoutCapture.ReadyKey, withCapture.ReadyKey);
        Assert.Equal(1, withCapture.Fetch);
        Assert.Equal(1, withCapture.Decode);
        Assert.Equal(1, withCapture.Prepare);
        Assert.Equal(1, withCapture.Disposed);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_7a1_A8_CancelTerminalClearsAllOwners()
    {
        var source = new CoordinatorFakeSource
        {
            FetchHandler = (_, _) => throw new OperationCanceledException("synthetic cancellation"),
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(7, 1, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());

        var outcome = await handle.WaitForOutcomeAsync(tile);
        Assert.Equal(TileLoadOutcomeKind.TransientFailure, outcome.Kind);
        var diagnostic = coordinator.CaptureWorkDiagnostics(handle);
        Assert.NotNull(diagnostic);
        Assert.Equal(0, diagnostic!.SourceWorkCount);
        Assert.Equal(0, diagnostic.PrepareWorkCount);
        Assert.Equal(0, diagnostic.ReadyCount);
        Assert.Equal(0, diagnostic.ReadyCurrentCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_7a1_A8_FaultTerminalClearsAllOwners()
    {
        var source = new CoordinatorFakeSource();
        var preparer = new CoordinatorFakePreparer
        {
            PrepareHandler = (sourceId, tile, _, style, revision) =>
                new CoordinatorFakePreparedTile(new PreparedTileKey(
                    "wrong", tile, revision, style.Revision, RenderBackendKind.Skia)),
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, preparer, CoordinatorTestSupport.DecoderOptions());
        var tile = new TileId(7, 2, 0);
        var handle = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], CoordinatorTestSupport.Style());

        var outcome = await handle.WaitForOutcomeAsync(tile);
        Assert.Equal(TileLoadOutcomeKind.Faulted, outcome.Kind);
        Assert.NotNull(outcome.Exception);
        var diagnostic = coordinator.CaptureWorkDiagnostics(handle);
        Assert.NotNull(diagnostic);
        Assert.Equal(0, diagnostic!.SourceWorkCount);
        Assert.Equal(0, diagnostic.PrepareWorkCount);
        Assert.Equal(0, diagnostic.ReadyCount);
        Assert.Equal(0, diagnostic.ReadyCurrentCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task P9_7a1_A8_SupersededTerminalClearsAllOwners()
    {
        var source = new CoordinatorFakeSource();
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source, new CoordinatorFakePreparer(), CoordinatorTestSupport.DecoderOptions());
        var style = CoordinatorTestSupport.Style();
        var tile = new TileId(7, 3, 0);
        var first = coordinator.SubmitSnapshot([new TileSnapshotItem(tile)], style);
        var second = coordinator.SubmitSnapshot(Array.Empty<TileSnapshotItem>(), style);

        Assert.Equal(TileLoadOutcomeKind.Superseded, (await first.WaitForOutcomeAsync(tile)).Kind);
        var diagnostic = coordinator.CaptureWorkDiagnostics(second);
        Assert.NotNull(diagnostic);
        Assert.Equal(0, diagnostic!.SourceWorkCount);
        Assert.Equal(0, diagnostic.PrepareWorkCount);
        Assert.Equal(0, diagnostic.ReadyCount);
        Assert.Equal(0, diagnostic.ReadyCurrentCount);
    }

    private readonly record struct DiagnosticRunResult(
        TileLoadOutcomeKind Outcome,
        long Fetch,
        long Decode,
        long Prepare,
        long InputDuplicates,
        long QueuedJoins,
        long InFlightJoins,
        long DecodedReuses,
        long ReadyCurrentReuses,
        int SourceWork,
        int PrepareWork,
        int Ready,
        int ReadyCurrent,
        long LatestGeneration,
        TileWorkCoordinatorState CoordinatorState,
        int Disposed,
        PreparedTileKey ReadyKey);

    private static PreparedTileKey AcquireReadyKey(
        TileSnapshotHandle<CoordinatorFakePreparedTile> handle,
        TileId tile)
    {
        var acquired = handle.TryAcquire(tile);
        Assert.True(acquired.IsReady);
        var lease = acquired.Lease!;
        try
        {
            return lease.Key;
        }
        finally
        {
            lease.Dispose();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CaptureCopiesPendingPhaseAndTerminalOutcomeAtOneHandleBoundary()
    {
        var source = new CoordinatorFakeSource();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.FetchHandler = async (tile, cancellationToken) =>
        {
            started.TrySetResult(true);
            await release.Task.WaitAsync(cancellationToken);
            return MvtFetchResult.FromData(tile, new byte[] { 1 });
        };
        await using var coordinator = new TileLoadCoordinator<CoordinatorFakePreparedTile>(
            source,
            new CoordinatorFakePreparer(),
            CoordinatorTestSupport.DecoderOptions(fetch: 1, cpu: 1, workers: 1));

        var tile = new TileId(1, 0, 0);
        var handle = coordinator.SubmitSnapshot(
            [new TileSnapshotItem(new TilePlacement(tile, 0), 0)],
            CoordinatorTestSupport.Style());
        await started.Task;

        var pending = coordinator.CaptureWorkDiagnostics(handle);
        Assert.NotNull(pending);
        var pendingItem = Assert.Single(pending!.Items).Value;
        Assert.Null(pendingItem.Outcome);
        Assert.NotNull(pendingItem.PendingPhase);

        release.TrySetResult(true);
        Assert.Equal(TileLoadOutcomeKind.Ready, (await handle.WaitForOutcomeAsync(tile)).Kind);

        var ready = coordinator.CaptureWorkDiagnostics(handle);
        Assert.NotNull(ready);
        var readyItem = Assert.Single(ready!.Items).Value;
        Assert.Equal(TileLoadOutcomeKind.Ready, readyItem.Outcome!.Kind);
        Assert.Null(readyItem.PendingPhase);

        var replacement = coordinator.SubmitSnapshot(
            Array.Empty<TileSnapshotItem>(),
            CoordinatorTestSupport.Style());
        Assert.Null(coordinator.CaptureWorkDiagnostics(handle));
        Assert.NotNull(coordinator.CaptureWorkDiagnostics(replacement));
    }

    private static async Task WaitForPhaseAsync(
        TileLoadCoordinator<CoordinatorFakePreparedTile> coordinator,
        TileSnapshotHandle<CoordinatorFakePreparedTile> handle,
        TileId tile,
        TileWorkPhase phase)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var capture = coordinator.CaptureWorkDiagnostics(handle);
            if (capture?.Items.TryGetValue(tile, out var item) == true
                && item.PendingPhase == phase)
            {
                return;
            }

            await Task.Delay(5, timeout.Token);
        }
    }
}
