using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;

namespace Mosaica.Rendering.Tests;

public sealed class TileLoadCoordinatorDiagnosticTests
{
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
}
