using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.UI.Avalonia;
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class TileVisibilityDiagnosticTests
{
    [Fact]
    public void ReducerDistinguishesPendingNoWorkAndPendingInFlight()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var reducer = new TileVisibilityReducer();
        var first = DateTimeOffset.UtcNow;
        reducer.FreshInitialize(1, 7, new[] { placement }, first, coverageCamera: null);

        var noWork = reducer.ApplyCapture(
            new TileWorkDiagnosticSnapshot(
                7,
                new Dictionary<TileId, TileWorkDiagnosticItem>
                {
                    [placement.Tile] = new TileWorkDiagnosticItem(null, null),
                }),
            first.AddSeconds(1));

        Assert.NotNull(noWork);
        Assert.Equal(TileVisibilityState.PendingNoWork, noWork!.Entries[0].State);

        var inFlight = reducer.ApplyCapture(
            new TileWorkDiagnosticSnapshot(
                7,
                new Dictionary<TileId, TileWorkDiagnosticItem>
                {
                    [placement.Tile] = new TileWorkDiagnosticItem(
                        null,
                        TileWorkPhase.Fetching),
                }),
            first.AddSeconds(2));

        Assert.NotNull(inFlight);
        Assert.Equal(TileVisibilityState.PendingInFlight, inFlight!.Entries[0].State);
    }

    [Fact]
    public void ReducerCanReportEachOfTheSevenStatesIndependently()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var now = DateTimeOffset.UtcNow;

        Assert.Equal(
            TileVisibilityState.PendingInFlight,
            StateAfterCapture(placement, new TileWorkDiagnosticItem(null, TileWorkPhase.Fetching), now));
        Assert.Equal(
            TileVisibilityState.PendingNoWork,
            StateAfterCapture(placement, new TileWorkDiagnosticItem(null, null), now));
        Assert.Equal(
            TileVisibilityState.ReadyAwaitingDrawPlan,
            StateAfterCapture(placement, new TileWorkDiagnosticItem(TileLoadOutcome.Ready, null), now));

        var excludedReducer = NewReducer(placement, now);
        var excluded = excludedReducer.ApplyFrame(
            [new TileVisibilityFrameObservation(placement, TileLoadOutcome.Ready, false)],
            now.AddSeconds(1));
        Assert.Equal(TileVisibilityState.ReadyButExcludedFromDrawPlan, excluded!.Entries[0].State);

        var includedReducer = NewReducer(placement, now);
        var included = includedReducer.ApplyFrame(
            [new TileVisibilityFrameObservation(placement, TileLoadOutcome.Ready, true)],
            now.AddSeconds(1));
        Assert.Equal(TileVisibilityState.IncludedInDrawPlan, included!.Entries[0].State);

        var unavailableReducer = NewReducer(placement, now);
        var unavailable = unavailableReducer.ApplyOutcome(
            placement.Tile,
            TileLoadOutcome.NoData(NoDataReason.Empty),
            now.AddSeconds(1));
        Assert.Equal(TileVisibilityState.UnavailableOutcome, unavailable!.Entries[0].State);

        var invariantReducer = NewReducer(placement, now);
        var invariant = invariantReducer.ApplyCapture(
            new TileWorkDiagnosticSnapshot(
                1,
                new Dictionary<TileId, TileWorkDiagnosticItem>()),
            now.AddSeconds(1));
        Assert.Equal(TileVisibilityState.Invariant, invariant!.Entries[0].State);
    }

    [Fact]
    public void ReducerKeepsReadyOutcomeAndDetectsExcludedFrame()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var reducer = new TileVisibilityReducer();
        var first = DateTimeOffset.UtcNow;
        reducer.FreshInitialize(2, 8, new[] { placement }, first, coverageCamera: null);
        var ready = TileLoadOutcome.Ready;

        var awaiting = reducer.ApplyCapture(
            new TileWorkDiagnosticSnapshot(
                8,
                new Dictionary<TileId, TileWorkDiagnosticItem>
                {
                    [placement.Tile] = new TileWorkDiagnosticItem(ready, null),
                }),
            first.AddSeconds(1));

        Assert.NotNull(awaiting);
        Assert.Equal(TileVisibilityState.ReadyAwaitingDrawPlan, awaiting!.Entries[0].State);
        Assert.Same(ready, awaiting.Entries[0].Outcome);

        var excluded = reducer.ApplyFrame(
            new[]
            {
                new TileVisibilityFrameObservation(placement, ready, LeaseAcquired: false),
            },
            first.AddSeconds(2));

        Assert.NotNull(excluded);
        Assert.Equal(
            TileVisibilityState.ReadyButExcludedFromDrawPlan,
            excluded!.Entries[0].State);
        Assert.Same(ready, excluded.Entries[0].Outcome);
    }

    [Fact]
    public void ReducerAppliesTerminalAfterIncludedAndExcludedFrameStates()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var now = DateTimeOffset.UtcNow;
        var terminal = TileLoadOutcome.NoData(NoDataReason.Empty);

        var includedReducer = NewReducer(placement, now);
        Assert.NotNull(includedReducer.ApplyFrame(
            [new TileVisibilityFrameObservation(placement, TileLoadOutcome.Ready, true)],
            now.AddSeconds(1)));
        var includedTerminal = includedReducer.ApplyOutcome(
            placement.Tile,
            terminal,
            now.AddSeconds(2));
        Assert.NotNull(includedTerminal);
        Assert.Equal(TileVisibilityState.UnavailableOutcome, includedTerminal!.Entries[0].State);

        var excludedReducer = NewReducer(placement, now);
        Assert.NotNull(excludedReducer.ApplyFrame(
            [new TileVisibilityFrameObservation(placement, TileLoadOutcome.Ready, false)],
            now.AddSeconds(1)));
        var excludedTerminal = excludedReducer.ApplyOutcome(
            placement.Tile,
            terminal,
            now.AddSeconds(2));
        Assert.NotNull(excludedTerminal);
        Assert.Equal(TileVisibilityState.UnavailableOutcome, excludedTerminal!.Entries[0].State);
    }

    [Fact]
    public void ReducerDoesNotRollbackIncludedOnReadyCapture()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var now = DateTimeOffset.UtcNow;
        var reducer = NewReducer(placement, now);

        Assert.NotNull(reducer.ApplyFrame(
            [new TileVisibilityFrameObservation(placement, TileLoadOutcome.Ready, true)],
            now.AddSeconds(1)));
        Assert.Null(reducer.ApplyCapture(
            new TileWorkDiagnosticSnapshot(
                1,
                new Dictionary<TileId, TileWorkDiagnosticItem>
                {
                    [placement.Tile] = new TileWorkDiagnosticItem(TileLoadOutcome.Ready, null),
                }),
            now.AddSeconds(2)));
        Assert.Equal(TileVisibilityState.IncludedInDrawPlan, reducer.Snapshot!.Entries[0].State);
    }

    [Fact]
    public void ReducerDiscardsSupersededAndDisposedOutcomes()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var now = DateTimeOffset.UtcNow;
        var reducer = NewReducer(placement, now);

        Assert.Null(reducer.ApplyOutcome(
            placement.Tile,
            TileLoadOutcome.Superseded,
            now.AddSeconds(1)));
        Assert.Equal(TileVisibilityState.PendingInFlight, reducer.Snapshot!.Entries[0].State);

        Assert.Null(reducer.ApplyOutcome(
            placement.Tile,
            TileLoadOutcome.Disposed,
            now.AddSeconds(2)));
        Assert.Equal(TileVisibilityState.PendingInFlight, reducer.Snapshot!.Entries[0].State);
    }

    [Fact]
    public void ReducerReportsInvariantWhenCaptureOmitsDrawnEntries()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var now = DateTimeOffset.UtcNow;

        var includedReducer = NewReducer(placement, now);
        Assert.NotNull(includedReducer.ApplyFrame(
            [new TileVisibilityFrameObservation(placement, TileLoadOutcome.Ready, true)],
            now.AddSeconds(1)));
        var includedMissing = includedReducer.ApplyCapture(
            new TileWorkDiagnosticSnapshot(1, new Dictionary<TileId, TileWorkDiagnosticItem>()),
            now.AddSeconds(2));
        Assert.NotNull(includedMissing);
        Assert.Equal(TileVisibilityState.Invariant, includedMissing!.Entries[0].State);

        var excludedReducer = NewReducer(placement, now);
        Assert.NotNull(excludedReducer.ApplyFrame(
            [new TileVisibilityFrameObservation(placement, TileLoadOutcome.Ready, false)],
            now.AddSeconds(1)));
        var excludedMissing = excludedReducer.ApplyCapture(
            new TileWorkDiagnosticSnapshot(1, new Dictionary<TileId, TileWorkDiagnosticItem>()),
            now.AddSeconds(2));
        Assert.NotNull(excludedMissing);
        Assert.Equal(TileVisibilityState.Invariant, excludedMissing!.Entries[0].State);
    }

    [Fact]
    public void ReducerDoesNotRepublishTimestampOnlyChanges()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var reducer = new TileVisibilityReducer();
        var first = DateTimeOffset.UtcNow;
        reducer.FreshInitialize(4, 10, new[] { placement }, first, coverageCamera: null);
        var capture = new TileWorkDiagnosticSnapshot(
            10,
            new Dictionary<TileId, TileWorkDiagnosticItem>
            {
                [placement.Tile] = new TileWorkDiagnosticItem(null, null),
            });

        var firstCapture = reducer.ApplyCapture(capture, first.AddSeconds(1));
        Assert.NotNull(firstCapture);
        var observedAt = firstCapture!.Entries[0].FirstObservedAt;

        var unchanged = reducer.ApplyCapture(capture, first.AddSeconds(2));
        Assert.Null(unchanged);
        Assert.Equal(observedAt, reducer.Snapshot!.Entries[0].FirstObservedAt);
    }

    [Fact]
    public void ReducerPublishesWhenOnlyFaultExceptionFingerprintChanges()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var reducer = NewReducer(placement, DateTimeOffset.UtcNow);
        var first = DateTimeOffset.UtcNow.AddSeconds(1);
        var firstOutcome = TileLoadOutcome.Faulted(new InvalidOperationException("first"));
        var secondOutcome = TileLoadOutcome.Faulted(new InvalidOperationException("second"));

        var firstSnapshot = reducer.ApplyOutcome(placement.Tile, firstOutcome, first);
        Assert.NotNull(firstSnapshot);
        Assert.Equal("first", firstSnapshot!.Entries[0].Outcome!.Exception!.Message);

        Assert.Null(reducer.ApplyOutcome(
            placement.Tile,
            TileLoadOutcome.Faulted(new InvalidOperationException("first")),
            first.AddSeconds(1)));

        var changed = reducer.ApplyOutcome(placement.Tile, secondOutcome, first.AddSeconds(2));
        Assert.NotNull(changed);
        Assert.Equal("second", changed!.Entries[0].Outcome!.Exception!.Message);
    }

    [Fact]
    public void ReducerBatchesPreserveOtherPlacementsAndWrapIdentity()
    {
        var first = new TilePlacement(new TileId(0, 0, 0), -1);
        var second = new TilePlacement(new TileId(1, 0, 0), 1);
        var reducer = new TileVisibilityReducer();
        var now = DateTimeOffset.UtcNow;
        reducer.FreshInitialize(5, 11, new[] { first, second }, now, coverageCamera: null);

        var firstIncluded = reducer.ApplyFrame(
            [new TileVisibilityFrameObservation(first, TileLoadOutcome.Ready, true)],
            now.AddSeconds(1));
        Assert.NotNull(firstIncluded);
        Assert.Equal(TileVisibilityState.IncludedInDrawPlan, firstIncluded!.Entries[0].State);
        Assert.Equal(TileVisibilityState.PendingInFlight, firstIncluded.Entries[1].State);

        var secondUnavailable = reducer.ApplyOutcome(
            second.Tile,
            TileLoadOutcome.NoData(NoDataReason.Empty),
            now.AddSeconds(2));
        Assert.NotNull(secondUnavailable);
        Assert.Equal(TileVisibilityState.IncludedInDrawPlan, secondUnavailable!.Entries[0].State);
        Assert.Equal(TileVisibilityState.UnavailableOutcome, secondUnavailable.Entries[1].State);
    }

    [Fact]
    public void ReconcileRetainsPendingAndReadyAwaitingTimestamps()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var first = DateTimeOffset.UnixEpoch;
        var reducer = new TileVisibilityReducer();
        reducer.FreshInitialize(1, 1, new[] { placement }, first, coverageCamera: null);
        var initialObservedAt = reducer.Snapshot!.Entries[0].FirstObservedAt;

        reducer.ReconcileSameContext(
            2,
            2,
            new[] { placement },
            Capture(
                2,
                (placement.Tile, new TileWorkDiagnosticItem(null, TileWorkPhase.Fetching))),
            first.AddSeconds(1),
            coverageCamera: null);
        Assert.Equal(TileVisibilityState.PendingInFlight, reducer.Snapshot!.Entries[0].State);
        Assert.Equal(initialObservedAt, reducer.Snapshot.Entries[0].FirstObservedAt);

        reducer.ReconcileSameContext(
            3,
            3,
            new[] { placement },
            Capture(3, (placement.Tile, new TileWorkDiagnosticItem(TileLoadOutcome.Ready, null))),
            first.AddSeconds(2),
            coverageCamera: null);
        var awaiting = reducer.Snapshot!.Entries[0];
        Assert.Equal(TileVisibilityState.ReadyAwaitingDrawPlan, awaiting.State);
        var awaitingObservedAt = awaiting.FirstObservedAt;

        reducer.ReconcileSameContext(
            4,
            4,
            new[] { placement },
            Capture(4, (placement.Tile, new TileWorkDiagnosticItem(TileLoadOutcome.Ready, null))),
            first.AddSeconds(3),
            coverageCamera: null);
        Assert.Equal(TileVisibilityState.ReadyAwaitingDrawPlan, reducer.Snapshot!.Entries[0].State);
        Assert.Equal(awaitingObservedAt, reducer.Snapshot.Entries[0].FirstObservedAt);
    }

    [Fact]
    public void ReconcileCarriesIncludedReadyAndUpdatesWhenPendingOrTerminal()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var first = DateTimeOffset.UnixEpoch;
        var reducer = new TileVisibilityReducer();
        reducer.FreshInitialize(1, 1, new[] { placement }, first, coverageCamera: null);

        var included = reducer.ApplyFrame(
            [new TileVisibilityFrameObservation(placement, TileLoadOutcome.Ready, true)],
            first.AddSeconds(1));
        Assert.NotNull(included);
        var includedObservedAt = included!.Entries[0].FirstObservedAt;

        reducer.ReconcileSameContext(
            2,
            2,
            new[] { placement },
            Capture(2, (placement.Tile, new TileWorkDiagnosticItem(TileLoadOutcome.Ready, null))),
            first.AddSeconds(2),
            coverageCamera: null);
        Assert.Equal(TileVisibilityState.IncludedInDrawPlan, reducer.Snapshot!.Entries[0].State);
        Assert.Equal(includedObservedAt, reducer.Snapshot.Entries[0].FirstObservedAt);

        reducer.ReconcileSameContext(
            3,
            3,
            new[] { placement },
            Capture(
                3,
                (placement.Tile, new TileWorkDiagnosticItem(null, TileWorkPhase.Fetching))),
            first.AddSeconds(3),
            coverageCamera: null);
        Assert.Equal(TileVisibilityState.PendingInFlight, reducer.Snapshot!.Entries[0].State);
        Assert.Equal(first.AddSeconds(3), reducer.Snapshot.Entries[0].FirstObservedAt);

        reducer.ReconcileSameContext(
            4,
            4,
            new[] { placement },
            Capture(
                4,
                (placement.Tile, new TileWorkDiagnosticItem(
                    TileLoadOutcome.NoData(NoDataReason.Empty),
                    null))),
            first.AddSeconds(4),
            coverageCamera: null);
        Assert.Equal(TileVisibilityState.UnavailableOutcome, reducer.Snapshot!.Entries[0].State);
        Assert.Equal(first.AddSeconds(4), reducer.Snapshot.Entries[0].FirstObservedAt);
    }

    [Fact]
    public void ReconcileCarriesReadyButExcludedWhenNewCaptureIsReady()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var first = DateTimeOffset.UnixEpoch;
        var reducer = new TileVisibilityReducer();
        reducer.FreshInitialize(1, 1, new[] { placement }, first, coverageCamera: null);

        var ready = TileLoadOutcome.Ready;
        var excluded = reducer.ApplyFrame(
            [new TileVisibilityFrameObservation(placement, ready, LeaseAcquired: false)],
            first.AddSeconds(1));
        Assert.NotNull(excluded);
        var excludedEntry = excluded!.Entries[0];

        reducer.ReconcileSameContext(
            2,
            2,
            new[] { placement },
            Capture(2, (placement.Tile, new TileWorkDiagnosticItem(ready, null))),
            first.AddSeconds(2),
            coverageCamera: null);

        var reconciled = reducer.Snapshot!.Entries[0];
        Assert.Equal(TileVisibilityState.ReadyButExcludedFromDrawPlan, reconciled.State);
        Assert.Equal(excludedEntry.FirstObservedAt, reconciled.FirstObservedAt);
        Assert.Same(excludedEntry.Outcome, reconciled.Outcome);
    }

    [Fact]
    public void ReconcileAddsNewPlacementsAndRemovesCoverageOutsideEntries()
    {
        var firstPlacement = new TilePlacement(new TileId(0, 0, 0), 0);
        var secondPlacement = new TilePlacement(new TileId(1, 0, 0), 0);
        var first = DateTimeOffset.UnixEpoch;
        var reducer = new TileVisibilityReducer();
        reducer.FreshInitialize(1, 1, new[] { firstPlacement }, first, coverageCamera: null);
        var capture = Capture(
            2,
            (firstPlacement.Tile, new TileWorkDiagnosticItem(null, TileWorkPhase.Fetching)),
            (secondPlacement.Tile, new TileWorkDiagnosticItem(null, TileWorkPhase.Fetching)));

        reducer.ReconcileSameContext(
            2,
            2,
            new[] { firstPlacement, secondPlacement },
            capture,
            first.AddSeconds(2),
            coverageCamera: null);
        Assert.Equal(2, reducer.Snapshot!.Entries.Count);
        Assert.Equal(first, reducer.Snapshot.Entries[0].FirstObservedAt);
        Assert.Equal(first.AddSeconds(2), reducer.Snapshot.Entries[1].FirstObservedAt);

        reducer.ReconcileSameContext(
            3,
            3,
            new[] { firstPlacement },
            Capture(3, (firstPlacement.Tile, new TileWorkDiagnosticItem(null, TileWorkPhase.Fetching))),
            first.AddSeconds(3),
            coverageCamera: null);
        var remaining = Assert.Single(reducer.Snapshot!.Entries);
        Assert.Equal(firstPlacement, remaining.Placement);
        Assert.Equal(first, remaining.FirstObservedAt);
    }

    [Fact]
    public void ReconcileStructuralKeysPreserveOrResetFirstObservedAt()
    {
        var placement = new TilePlacement(new TileId(0, 0, 0), 0);
        var first = DateTimeOffset.UnixEpoch;
        var reducer = new TileVisibilityReducer();
        reducer.FreshInitialize(1, 1, new[] { placement }, first, coverageCamera: null);

        reducer.ReconcileSameContext(
            2,
            2,
            new[] { placement },
            Capture(2, (placement.Tile, new TileWorkDiagnosticItem(null, null))),
            first.AddSeconds(1),
            coverageCamera: null);
        var firstNoWork = reducer.Snapshot!.Entries[0].FirstObservedAt;

        reducer.ReconcileSameContext(
            3,
            3,
            new[] { placement },
            Capture(3, (placement.Tile, new TileWorkDiagnosticItem(null, null))),
            first.AddSeconds(2),
            coverageCamera: null);
        Assert.Equal(firstNoWork, reducer.Snapshot!.Entries[0].FirstObservedAt);

        reducer.ReconcileSameContext(
            4,
            4,
            new[] { placement },
            Capture(4, (placement.Tile, new TileWorkDiagnosticItem(TileLoadOutcome.Ready, null))),
            first.AddSeconds(3),
            coverageCamera: null);
        Assert.Equal(TileVisibilityState.ReadyAwaitingDrawPlan, reducer.Snapshot!.Entries[0].State);
        Assert.Equal(first.AddSeconds(3), reducer.Snapshot.Entries[0].FirstObservedAt);
    }

    [Fact]
    public void ReconcileRetainsTerminalAndInvariantKeysOrResetsOnChange()
    {
        var terminalPlacement = new TilePlacement(new TileId(0, 0, 0), 0);
        var invariantPlacement = new TilePlacement(new TileId(1, 0, 0), 0);
        var first = DateTimeOffset.UnixEpoch;
        var reducer = new TileVisibilityReducer();
        reducer.FreshInitialize(
            1,
            1,
            new[] { terminalPlacement, invariantPlacement },
            first,
            coverageCamera: null);

        var terminal = TileLoadOutcome.NoData(NoDataReason.Empty);
        reducer.ReconcileSameContext(
            2,
            2,
            new[] { terminalPlacement, invariantPlacement },
            Capture(2, (terminalPlacement.Tile, new TileWorkDiagnosticItem(terminal, null))),
            first.AddSeconds(1),
            coverageCamera: null);
        var firstSnapshot = reducer.Snapshot!;
        var firstTerminal = firstSnapshot.Entries.Single(entry => entry.Placement == terminalPlacement);
        var firstInvariant = firstSnapshot.Entries.Single(entry => entry.Placement == invariantPlacement);
        Assert.Equal(TileVisibilityState.UnavailableOutcome, firstTerminal.State);
        Assert.Equal(TileVisibilityState.Invariant, firstInvariant.State);

        reducer.ReconcileSameContext(
            3,
            3,
            new[] { terminalPlacement, invariantPlacement },
            Capture(3, (terminalPlacement.Tile, new TileWorkDiagnosticItem(
                TileLoadOutcome.NoData(NoDataReason.Empty),
                null))),
            first.AddSeconds(2),
            coverageCamera: null);
        var retainedSnapshot = reducer.Snapshot!;
        var retainedTerminal = retainedSnapshot.Entries.Single(entry => entry.Placement == terminalPlacement);
        var retainedInvariant = retainedSnapshot.Entries.Single(entry => entry.Placement == invariantPlacement);
        Assert.Equal(firstTerminal.FirstObservedAt, retainedTerminal.FirstObservedAt);
        Assert.Same(firstTerminal.Outcome, retainedTerminal.Outcome);
        Assert.Equal(firstInvariant.FirstObservedAt, retainedInvariant.FirstObservedAt);
        Assert.Equal(firstInvariant.Detail, retainedInvariant.Detail);

        reducer.ReconcileSameContext(
            4,
            4,
            new[] { terminalPlacement, invariantPlacement },
            Capture(
                4,
                (terminalPlacement.Tile, new TileWorkDiagnosticItem(
                    TileLoadOutcome.NoData(NoDataReason.NotFound),
                    null)),
                (invariantPlacement.Tile, new TileWorkDiagnosticItem(
                    TileLoadOutcome.NotRequested,
                    null))),
            first.AddSeconds(3),
            coverageCamera: null);
        var changedSnapshot = reducer.Snapshot!;
        var changedTerminal = changedSnapshot.Entries.Single(entry => entry.Placement == terminalPlacement);
        var changedInvariant = changedSnapshot.Entries.Single(entry => entry.Placement == invariantPlacement);
        Assert.Equal(first.AddSeconds(3), changedTerminal.FirstObservedAt);
        Assert.Equal(first.AddSeconds(3), changedInvariant.FirstObservedAt);
        Assert.Equal(NoDataReason.NotFound, changedTerminal.Outcome!.NoDataReason);
        Assert.Equal("The coordinator marked the tile as not requested.", changedInvariant.Detail);
    }

    [Fact]
    public async Task SnapshotIdRemainsUniqueAcrossCoordinatorRecreation()
    {
        var controller = new MapController(TestViewport(), renderer: null, new TileLoadCoordinatorOptions(1, 1, 1));
        controller.SetSource(new NoDataSource());
        controller.SetStyle(CreateStyle());
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        controller.Attach();
        var first = controller.TileVisibilitySnapshot;
        Assert.NotNull(first);

        controller.Detach();
        controller.Attach();
        var second = controller.TileVisibilitySnapshot;
        Assert.NotNull(second);
        Assert.NotEqual(first!.SnapshotId, second!.SnapshotId);
        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CoverageCameraTracksSubmissionsButNotCameraOnlyMoves()
    {
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            new TileLoadCoordinatorOptions(1, 1, 1));
        controller.SetSource(new NoDataSource());
        controller.SetStyle(CreateStyle());
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        controller.Attach();
        await controller.WaitForReadyMonitorQuiescenceForTesting();

        var first = controller.TileVisibilitySnapshot!;
        var firstCamera = controller.Viewport.Camera;
        Assert.Equal(firstCamera, first.CoverageCamera!.Value);
        Assert.Equal("CURRENT", ClassifyCoverage(first.CoverageCamera, firstCamera));

        var movedCamera = CameraMovedBy(firstCamera, centerDelta: 2, zoomDelta: 0.02);
        controller.SetCamera(movedCamera, refreshCoverage: false);
        Assert.Same(first, controller.TileVisibilitySnapshot);
        Assert.Equal(first.SnapshotId, controller.TileVisibilitySnapshot!.SnapshotId);
        Assert.Equal(firstCamera, controller.TileVisibilitySnapshot.CoverageCamera!.Value);
        Assert.Equal("STALE", ClassifyCoverage(first.CoverageCamera, movedCamera));

        controller.Refresh();
        var second = controller.TileVisibilitySnapshot!;
        Assert.NotSame(first, second);
        Assert.NotEqual(first.SnapshotId, second.SnapshotId);
        Assert.Equal(movedCamera, second.CoverageCamera!.Value);
        Assert.Equal("CURRENT", ClassifyCoverage(second.CoverageCamera, movedCamera));

        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LateOptInRetainsCoverageCameraUntilTheNextSubmission()
    {
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            new TileLoadCoordinatorOptions(1, 1, 1));
        controller.SetSource(new NoDataSource());
        controller.SetStyle(CreateStyle());
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        controller.Attach();
        await controller.WaitForReadyMonitorQuiescenceForTesting();

        var firstCamera = controller.TileVisibilitySnapshot!.CoverageCamera!.Value;
        var movedCamera = CameraMovedBy(firstCamera, centerDelta: 2, zoomDelta: 0.02);
        controller.SetTileVisibilityDiagnosticsEnabled(false);
        Assert.Null(controller.TileVisibilitySnapshot);

        controller.SetCamera(movedCamera, refreshCoverage: false);
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        var lateOptIn = controller.TileVisibilitySnapshot!;
        Assert.Equal(firstCamera, lateOptIn.CoverageCamera!.Value);
        Assert.Equal("STALE", ClassifyCoverage(lateOptIn.CoverageCamera, movedCamera));

        controller.Refresh();
        var refreshed = controller.TileVisibilitySnapshot!;
        Assert.Equal(movedCamera, refreshed.CoverageCamera!.Value);
        Assert.Equal("CURRENT", ClassifyCoverage(refreshed.CoverageCamera, movedCamera));

        await controller.DisposeAsync();
    }

    [Fact]
    public async Task EmptyCoveragePublishesNullCoverageCamera()
    {
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            new TileLoadCoordinatorOptions(1, 1, 1));
        controller.SetSource(new NoDataSource());
        controller.SetStyle(CreateStyle());
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        controller.Attach();
        Assert.NotNull(controller.TileVisibilitySnapshot!.CoverageCamera);

        controller.SetStyle(null);
        var empty = controller.TileVisibilitySnapshot!;
        Assert.Empty(empty.Entries);
        Assert.Null(empty.CoverageCamera);

        await controller.DisposeAsync();
    }

    [Fact]
    public async Task EmptyLogicalSizePublishesNullCoverageCamera()
    {
        var viewport = new ViewportSnapshot(
            new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(0, 0), 1));
        var controller = new MapController(
            viewport,
            renderer: null,
            new TileLoadCoordinatorOptions(1, 1, 1));
        controller.SetSource(new NoDataSource());
        controller.SetStyle(CreateStyle());
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        controller.Attach();

        var snapshot = controller.TileVisibilitySnapshot!;
        Assert.Empty(snapshot.Entries);
        Assert.Null(snapshot.CoverageCamera);

        await controller.DisposeAsync();
    }

    [Fact]
    public async Task NonWrapOutOfRangeCoveragePublishesNullCoverageCamera()
    {
        var outsideWorld = new WorldXY(
            2 * WebMercator.WorldExtentMeters,
            2 * WebMercator.WorldExtentMeters);
        var viewport = new ViewportSnapshot(
            new CameraState(outsideWorld, 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(100, 100), 1));
        var controller = new MapController(
            viewport,
            renderer: null,
            new TileLoadCoordinatorOptions(1, 1, 1));
        controller.SetSource(new NoDataSource());
        controller.SetStyle(CreateStyle());
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        controller.Attach();

        var snapshot = controller.TileVisibilitySnapshot!;
        Assert.Empty(snapshot.Entries);
        Assert.Null(snapshot.CoverageCamera);

        await controller.DisposeAsync();
    }

    [Fact]
    public async Task DiagnosticsOffUpdatesCoverageWithoutPublishingSnapshots()
    {
        var notifications = new ConcurrentQueue<TileVisibilityNotification>();
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            new TileLoadCoordinatorOptions(1, 1, 1),
            readyNotification: null,
            timeProvider: null,
            tileVisibilityNotification: notifications.Enqueue);
        controller.SetSource(new NoDataSource());
        controller.SetStyle(CreateStyle());
        controller.Attach();
        Assert.Null(controller.TileVisibilitySnapshot);
        Assert.Empty(notifications);

        var movedCamera = CameraMovedBy(controller.Viewport.Camera, centerDelta: 2, zoomDelta: 0.02);
        controller.SetCamera(movedCamera, refreshCoverage: true);
        Assert.Null(controller.TileVisibilitySnapshot);
        Assert.Empty(notifications);

        controller.SetTileVisibilityDiagnosticsEnabled(true);
        Assert.Equal(movedCamera, controller.TileVisibilitySnapshot!.CoverageCamera!.Value);
        Assert.NotEmpty(notifications);
        Assert.Equal(
            movedCamera,
            notifications.Last().Snapshot!.CoverageCamera!.Value);

        await controller.DisposeAsync();
    }

    [Fact]
    public void CoverageClassificationUsesTheDocumentedMeterAndZoomThresholds()
    {
        var coverage = new CameraState(new WorldXY(10, 20), 3, 0, Insets.Zero);
        Assert.Equal(
            "CURRENT",
            ClassifyCoverage(
                coverage,
                new CameraState(
                    new WorldXY(10 + 0.5e-6, 20 - 0.5e-6),
                    3 + 0.5e-9,
                    0,
                    Insets.Zero)));
        Assert.Equal(
            "STALE",
            ClassifyCoverage(
                coverage,
                new CameraState(
                    new WorldXY(10 + 2e-6, 20),
                    3,
                    0,
                    Insets.Zero)));
        Assert.Equal(
            "STALE",
            ClassifyCoverage(
                coverage,
                new CameraState(new WorldXY(10, 20), 3 + 2e-9, 0, Insets.Zero)));
        Assert.Equal("EMPTY", ClassifyCoverage(null, coverage));
    }

    [Fact]
    public void CoverageClassificationAcceptsWebMercatorCenterRoundTrip()
    {
        var coverageCenter = WebMercator.Project(new LngLat(12.345, 45.678));
        var mapControlCenter = WebMercator.Unproject(coverageCenter);
        var currentCenter = WebMercator.Project(mapControlCenter);
        var coverage = new CameraState(coverageCenter, 4, 0, Insets.Zero);
        var current = new CameraState(currentCenter, 4, 0, Insets.Zero);

        Assert.Equal("CURRENT", ClassifyCoverage(coverage, current));
    }

    [Fact]
    public void SnapshotEntriesAreDefensiveAndWrapsAreOrdered()
    {
        var placements = new[]
        {
            new TilePlacement(new TileId(0, 0, 0), 1),
            new TilePlacement(new TileId(0, 0, 0), -1),
        };
        var reducer = new TileVisibilityReducer();
        reducer.FreshInitialize(3, 9, placements, DateTimeOffset.UtcNow, coverageCamera: null);
        var snapshot = reducer.Snapshot!;

        Assert.Equal(-1, snapshot.Entries[0].Placement.Wrap);
        Assert.Equal(1, snapshot.Entries[1].Placement.Wrap);
        var list = Assert.IsAssignableFrom<IList<TileVisibilityEntry>>(snapshot.Entries);
        Assert.True(list.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => list.Clear());
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ControllerPublishesNoDataOutcomeAndClearsWhenDisabled()
    {
        var options = new TileLoadCoordinatorOptions(1, 1, 1);
        var controller = new MapController(TestViewport(), renderer: null, options);
        var source = new NoDataSource();
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.Attach();
        controller.SetTileVisibilityDiagnosticsEnabled(true);

        Assert.NotNull(controller.CurrentHandle);
        var handle = controller.CurrentHandle!;
        var tile = Assert.Single(controller.TileVisibilitySnapshot!.Entries).Placement.Tile;
        var outcome = await handle.WaitForOutcomeAsync(tile);
        Assert.Equal(TileLoadOutcomeKind.NoData, outcome.Kind);

        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (controller.TileVisibilitySnapshot?.Entries.Any(
                    static entry => entry.State == TileVisibilityState.UnavailableOutcome) == true)
            {
                break;
            }

            await Task.Delay(5);
        }

        Assert.NotNull(controller.TileVisibilitySnapshot);
        var snapshot = controller.TileVisibilitySnapshot!;
        var entry = Assert.Single(snapshot.Entries);
        Assert.Equal(TileVisibilityState.UnavailableOutcome, entry.State);
        Assert.Equal(TileLoadOutcomeKind.NoData, entry.Outcome!.Kind);

        controller.SetTileVisibilityDiagnosticsEnabled(false);
        Assert.Null(controller.TileVisibilitySnapshot);
        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReadyTransitionsThroughAwaitingDrawPlanToIncluded()
    {
        var options = new TileLoadCoordinatorOptions(1, 1, 1);
        options.Decoder = static _ => new DecodedVectorTile([]);
        var controller = new MapController(TestViewport(), renderer: null, options);
        controller.SetSource(new DataSource());
        controller.SetStyle(CreateStyle());
        controller.Attach();
        controller.SetTileVisibilityDiagnosticsEnabled(true);

        var handle = controller.CurrentHandle!;
        var tile = Assert.Single(controller.TileVisibilitySnapshot!.Entries).Placement.Tile;
        Assert.Equal(TileLoadOutcomeKind.Ready, (await handle.WaitForOutcomeAsync(tile)).Kind);

        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (controller.TileVisibilitySnapshot?.Entries.Any(
                    static entry => entry.State == TileVisibilityState.ReadyAwaitingDrawPlan) == true)
            {
                break;
            }

            await Task.Delay(5);
        }

        Assert.Equal(
            TileVisibilityState.ReadyAwaitingDrawPlan,
            Assert.Single(controller.TileVisibilitySnapshot!.Entries).State);

        var plan = controller.TryCreateFramePlan();
        Assert.NotNull(plan);
        try
        {
            Assert.Equal(
                TileVisibilityState.IncludedInDrawPlan,
                Assert.Single(controller.TileVisibilitySnapshot!.Entries).State);
        }
        finally
        {
            plan!.DisposeLeases();
        }

        await controller.DisposeAsync();
    }

    // On a real map the camera keeps moving, so a coverage submission lands
    // between frames. The diagnostic must still report what the frame drew,
    // rather than being reset back to "awaiting" forever.
    [Trait("Category", "E2E")]
    [Fact]
    public async Task IncludedSurvivesRepeatedSubmitAndFrameCycles()
    {
        var options = new TileLoadCoordinatorOptions(1, 1, 1);
        options.Decoder = static _ => new DecodedVectorTile([]);
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            options,
            readyNotification: null,
            timeProvider: time);
        controller.SetSource(new DataSource());
        controller.SetStyle(CreateStyle());
        controller.Attach();
        controller.SetTileVisibilityDiagnosticsEnabled(true);

        var states = new List<TileVisibilityState>();
        DateTimeOffset? firstObservedAt = null;
        long? previousSnapshotId = null;
        long? previousHandleGeneration = null;
        for (var cycle = 0; cycle < 5; cycle++)
        {
            var handle = controller.CurrentHandle!;
            var tile = controller.Placements[0].Tile;
            Assert.Equal(TileLoadOutcomeKind.Ready, (await handle.WaitForOutcomeAsync(tile)).Kind);
            await controller.WaitForReadyMonitorQuiescenceForTesting();

            var plan = controller.TryCreateFramePlan();
            Assert.NotNull(plan);
            try
            {
                var entry = Assert.Single(controller.TileVisibilitySnapshot!.Entries);
                states.Add(entry.State);
                Assert.Equal(TileVisibilityState.IncludedInDrawPlan, entry.State);
                if (previousSnapshotId is { } priorSnapshotId)
                {
                    Assert.True(controller.TileVisibilitySnapshot!.SnapshotId > priorSnapshotId);
                }

                if (previousHandleGeneration is { } priorHandleGeneration)
                {
                    Assert.True(controller.TileVisibilitySnapshot!.HandleGeneration > priorHandleGeneration);
                }

                previousSnapshotId = controller.TileVisibilitySnapshot!.SnapshotId;
                previousHandleGeneration = controller.TileVisibilitySnapshot!.HandleGeneration;
                firstObservedAt ??= entry.FirstObservedAt;
                Assert.Equal(firstObservedAt.Value, entry.FirstObservedAt);
                Assert.Equal(
                    TimeSpan.FromSeconds(cycle),
                    time.GetUtcNow() - firstObservedAt.Value);
            }
            finally
            {
                plan!.DisposeLeases();
            }

            // Re-submit the same coverage, exactly as an interactive camera
            // commit does between two frames.
            if (cycle < 4)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                controller.Refresh();
            }
        }

        Assert.Equal(
            Enumerable.Repeat(TileVisibilityState.IncludedInDrawPlan, 5).ToArray(),
            states.ToArray());

        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task FreshBoundariesDoNotCarryPreviousDrawObservation()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var options = new TileLoadCoordinatorOptions(1, 1, 1)
        {
            Decoder = static _ => new DecodedVectorTile([]),
        };
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            options,
            readyNotification: null,
            timeProvider: time);
        controller.SetSource(new DataSource());
        var initialStyle = CreateStyle();
        controller.SetStyle(initialStyle);
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        controller.Attach();

        var firstObservedAt = await IncludeCurrentTileAsync(controller);

        time.Advance(TimeSpan.FromSeconds(1));
        controller.SetStyle(CloneStyleWithRevision(initialStyle));
        AssertFreshSnapshot(controller, firstObservedAt, time.GetUtcNow());
        var afterStyle = await IncludeCurrentTileAsync(controller);

        time.Advance(TimeSpan.FromSeconds(1));
        controller.SetSource(new DataSource());
        AssertFreshSnapshot(controller, afterStyle, time.GetUtcNow());
        var afterSource = await IncludeCurrentTileAsync(controller);

        time.Advance(TimeSpan.FromSeconds(1));
        controller.Detach();
        Assert.Null(controller.TileVisibilitySnapshot);
        controller.Attach();
        AssertFreshSnapshot(controller, afterSource, time.GetUtcNow());
        var afterDetach = await IncludeCurrentTileAsync(controller);

        controller.SetTileVisibilityDiagnosticsEnabled(false);
        Assert.Null(controller.TileVisibilitySnapshot);
        time.Advance(TimeSpan.FromSeconds(1));
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        AssertFreshSnapshot(controller, afterDetach, time.GetUtcNow());

        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task SupersededPollCannotPublishIntoNewHandle()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var oldSource = new BlockingSource();
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            new TileLoadCoordinatorOptions(1, 1, 1),
            readyNotification: null,
            timeProvider: time);
        controller.SetSource(oldSource);
        controller.SetStyle(CreateStyle());
        controller.Attach();
        await oldSource.Started.Task;
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        await WaitUntilAsync(() => time.TimerCount == 1);

        var oldHandle = controller.CurrentHandle!;
        var oldSnapshot = controller.TileVisibilitySnapshot!;
        controller.SetSource(new NoDataSource());
        var currentHandle = controller.CurrentHandle!;
        Assert.NotSame(oldHandle, currentHandle);
        Assert.NotSame(oldSnapshot, controller.TileVisibilitySnapshot);

        var tile = Assert.Single(controller.TileVisibilitySnapshot!.Entries).Placement.Tile;
        Assert.Equal(TileLoadOutcomeKind.NoData, (await currentHandle.WaitForOutcomeAsync(tile)).Kind);
        await controller.WaitForReadyMonitorQuiescenceForTesting();
        var terminal = controller.TileVisibilitySnapshot!;
        Assert.Equal(TileVisibilityState.UnavailableOutcome, Assert.Single(terminal.Entries).State);

        oldSource.Release.TrySetResult(true);
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => controller.PendingShutdownCount == 0);
        Assert.Same(terminal, controller.TileVisibilitySnapshot);
        Assert.Equal(currentHandle.Generation, controller.TileVisibilitySnapshot!.HandleGeneration);

        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task SupersededReadyMonitorCannotPublishIntoNewHandle()
    {
        var oldSource = new BlockingSource();
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            new TileLoadCoordinatorOptions(1, 1, 1)
            {
                Decoder = static _ => new DecodedVectorTile([]),
            });
        controller.SetSource(oldSource);
        controller.SetStyle(CreateStyle());
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        controller.Attach();
        await oldSource.Started.Task;
        var oldHandle = controller.CurrentHandle!;

        controller.SetSource(new NoDataSource());
        var currentHandle = controller.CurrentHandle!;
        Assert.NotSame(oldHandle, currentHandle);
        var currentTarget = Assert.Single(controller.TileVisibilitySnapshot!.Entries).Placement.Tile;
        await currentHandle.WaitForOutcomeAsync(currentTarget);
        await controller.WaitForReadyMonitorQuiescenceForTesting();
        await WaitUntilAsync(() => controller.PendingShutdownCount == 0);

        var currentSnapshot = controller.TileVisibilitySnapshot!;
        Assert.Equal(currentHandle.Generation, currentSnapshot.HandleGeneration);
        Assert.Equal(TileVisibilityState.UnavailableOutcome, Assert.Single(currentSnapshot.Entries).State);

        oldSource.Release.TrySetResult(true);
        await Task.Yield();
        Assert.Same(currentSnapshot, controller.TileVisibilitySnapshot);
        Assert.Equal(currentHandle.Generation, controller.TileVisibilitySnapshot!.HandleGeneration);

        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ReadyWithoutFrameStopsFakeTimePoll()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var options = new TileLoadCoordinatorOptions(1, 1, 1)
        {
            Decoder = static _ => new DecodedVectorTile([]),
        };
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            options,
            readyNotification: null,
            timeProvider: time);
        controller.SetSource(new DataSource());
        controller.SetStyle(CreateStyle());
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        controller.Attach();

        await controller.WaitForReadyMonitorQuiescenceForTesting();
        Assert.Equal(
            TileVisibilityState.ReadyAwaitingDrawPlan,
            Assert.Single(controller.TileVisibilitySnapshot!.Entries).State);
        await WaitUntilAsync(() => controller.PendingTileVisibilityPollCount == 0);

        time.Advance(TimeSpan.FromSeconds(5));
        await Task.Yield();
        Assert.Equal(0, controller.PendingTileVisibilityPollCount);
        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task LateOptInCapturesExistingTerminalAndReadyOutcomes()
    {
        var terminalController = new MapController(TestViewport(), renderer: null, new TileLoadCoordinatorOptions(1, 1, 1));
        terminalController.SetSource(new NoDataSource());
        terminalController.SetStyle(CreateStyle());
        terminalController.Attach();
        var terminalHandle = terminalController.CurrentHandle!;
        var terminalTile = terminalController.Placements[0].Tile;
        await terminalHandle.WaitForOutcomeAsync(terminalTile);
        await terminalController.WaitForReadyMonitorQuiescenceForTesting();
        terminalController.SetTileVisibilityDiagnosticsEnabled(true);
        Assert.Equal(
            TileVisibilityState.UnavailableOutcome,
            Assert.Single(terminalController.TileVisibilitySnapshot!.Entries).State);
        await terminalController.DisposeAsync();

        var readyOptions = new TileLoadCoordinatorOptions(1, 1, 1)
        {
            Decoder = static _ => new DecodedVectorTile([]),
        };
        var readyController = new MapController(TestViewport(), renderer: null, readyOptions);
        readyController.SetSource(new DataSource());
        readyController.SetStyle(CreateStyle());
        readyController.Attach();
        var readyHandle = readyController.CurrentHandle!;
        var readyTile = readyController.Placements[0].Tile;
        await readyHandle.WaitForOutcomeAsync(readyTile);
        await readyController.WaitForReadyMonitorQuiescenceForTesting();
        readyController.SetTileVisibilityDiagnosticsEnabled(true);
        Assert.Equal(
            TileVisibilityState.ReadyAwaitingDrawPlan,
            Assert.Single(readyController.TileVisibilitySnapshot!.Entries).State);
        await readyController.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task PollUsesFakeTimeAndStopsAfterPendingDisappears()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var source = new BlockingSource();
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            new TileLoadCoordinatorOptions(1, 1, 1),
            readyNotification: null,
            timeProvider: time);
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.Attach();
        await source.Started.Task;
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        await WaitUntilAsync(() => time.TimerCount == 1);

        Assert.NotNull(controller.TileVisibilitySnapshot);
        var initial = controller.TileVisibilitySnapshot!;
        var initialCapturedAt = initial.CapturedAt;
        time.Advance(TimeSpan.FromMilliseconds(999));
        await Task.Yield();
        Assert.Same(initial, controller.TileVisibilitySnapshot);
        Assert.Equal(initialCapturedAt, controller.TileVisibilitySnapshot!.CapturedAt);

        var handle = controller.CurrentHandle!;
        var coordinator = handle.Owner;
        ClearCoordinatorWork(coordinator);
        time.Advance(TimeSpan.FromMilliseconds(1));
        await WaitUntilAsync(() =>
            controller.TileVisibilitySnapshot?.Entries.Any(
                static entry => entry.State == TileVisibilityState.PendingNoWork) == true);

        lock (GetCoordinatorGate(coordinator))
        {
            handle.State.Outcomes[handle.State.Desired.Single()] =
                TileLoadOutcome.NoData(NoDataReason.Empty);
        }

        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() =>
            controller.TileVisibilitySnapshot?.Entries.Any(
                static entry => entry.State == TileVisibilityState.UnavailableOutcome) == true);
        await WaitUntilAsync(() => controller.PendingTileVisibilityPollCount == 0);

        var afterStop = controller.TileVisibilitySnapshot;
        time.Advance(TimeSpan.FromSeconds(1));
        await Task.Yield();
        Assert.Same(afterStop, controller.TileVisibilitySnapshot);

        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task RepeatedVisibilityResetsReachPollQuiescence()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var source = new BlockingSource();
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            new TileLoadCoordinatorOptions(1, 1, 1),
            readyNotification: null,
            timeProvider: time);
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        controller.Attach();
        await source.Started.Task;
        await WaitUntilAsync(() => controller.PendingTileVisibilityPollCount == 1);

        for (var index = 0; index < 5; index++)
        {
            controller.SetViewportMetrics(
                new ViewportMetrics(new SizeD(100 + index + 1, 100), 1));
        }

        Assert.True(controller.PendingTileVisibilityPollCount >= 1);
        controller.SetTileVisibilityDiagnosticsEnabled(false);
        await WaitUntilAsync(() => controller.PendingTileVisibilityPollCount == 0);
        time.Advance(TimeSpan.FromSeconds(5));
        await Task.Yield();
        Assert.Equal(0, controller.PendingTileVisibilityPollCount);
        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DiagnosticsOffDoesNotCaptureOrPublish()
    {
        var notifications = new List<TileVisibilityNotification>();
        var monitorPaths = new List<bool>();
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            new TileLoadCoordinatorOptions(1, 1, 1),
            readyNotification: null,
            timeProvider: null,
            tileVisibilityNotification: notifications.Add,
            tileVisibilityMonitorPathObserver: monitorPaths.Add);
        controller.SetSource(new NoDataSource());
        controller.SetStyle(CreateStyle());
        controller.Attach();
        await controller.CurrentHandle!.WaitForOutcomeAsync(new TileId(0, 0, 0)).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await controller.WaitForReadyMonitorQuiescenceForTesting();
        Assert.Empty(notifications);
        Assert.Equal(new[] { false }, monitorPaths);
        Assert.Null(controller.TileVisibilitySnapshot);

        controller.SetTileVisibilityDiagnosticsEnabled(true);
        Assert.NotEmpty(notifications);
        controller.SetTileVisibilityDiagnosticsEnabled(false);
        Assert.Null(controller.TileVisibilitySnapshot);
        Assert.Null(notifications[^1].Snapshot);
        Assert.Equal(0, controller.PendingTileVisibilityPollCount);
        await controller.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task MapControlAppliesIncreasingRevisionsForTheCurrentHandle() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var source = new BlockingSource();
            var control = new MapControl
            {
                Source = source,
                Style = CreateStyle(),
            };

            try
            {
                control.IsTileVisibilityDiagnosticsEnabled = true;
                control.Controller.SetViewportMetrics(new ViewportMetrics(new SizeD(100, 100), 1));
                control.Controller.Attach();
                await source.Started.Task;

                var handle = control.Controller.CurrentHandle!;
                var epoch = control.Controller.Epoch;
                var nextRevision = GetTileVisibilityRevision(control.Controller) + 1;
                var first = SyntheticSnapshot(1001);
                var second = SyntheticSnapshot(1002);

                InvokeTileVisibilityNotification(
                    control,
                    new TileVisibilityNotification(epoch, nextRevision, handle, first));
                Assert.Same(first, control.TileVisibilitySnapshot);

                InvokeTileVisibilityNotification(
                    control,
                    new TileVisibilityNotification(epoch, nextRevision + 1, handle, second));
                Assert.Same(second, control.TileVisibilitySnapshot);

                InvokeTileVisibilityNotification(
                    control,
                    new TileVisibilityNotification(epoch, nextRevision, handle, first));
                Assert.Same(second, control.TileVisibilitySnapshot);
            }
            finally
            {
                await control.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task MapControlAppliesTheLatestNotificationAfterQueuedPublishes() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var source = new BlockingSource();
            var control = new MapControl
            {
                Source = source,
                Style = CreateStyle(),
            };

            try
            {
                control.IsTileVisibilityDiagnosticsEnabled = true;
                control.Controller.SetViewportMetrics(new ViewportMetrics(new SizeD(100, 100), 1));
                control.Controller.Attach();
                await source.Started.Task;

                var initial = control.TileVisibilitySnapshot;
                Assert.NotNull(initial);
                var handle = control.Controller.CurrentHandle!;
                var epoch = control.Controller.Epoch;
                var nextRevision = GetTileVisibilityRevision(control.Controller) + 1;
                var first = SyntheticSnapshot(2001);
                var latest = SyntheticSnapshot(2002);

                var queued = Task.Run(() =>
                {
                    InvokeTileVisibilityNotification(
                        control,
                        new TileVisibilityNotification(epoch, nextRevision, handle, first));
                    InvokeTileVisibilityNotification(
                        control,
                        new TileVisibilityNotification(epoch, nextRevision + 1, handle, latest));
                });
                queued.GetAwaiter().GetResult();

                await Dispatcher.UIThread.InvokeAsync(() => { });
                Assert.Same(latest, control.TileVisibilitySnapshot);
            }
            finally
            {
                await control.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ControllerFiltersTileVisibilityNotificationsByEpochHandleAndDispose()
    {
        var source = new BlockingSource();
        var controller = new MapController(
            TestViewport(),
            renderer: null,
            new TileLoadCoordinatorOptions(1, 1, 1),
            readyNotification: null,
            tileVisibilityNotification: null);
        controller.SetSource(source);
        controller.SetStyle(CreateStyle());
        controller.SetTileVisibilityDiagnosticsEnabled(true);
        controller.Attach();
        await source.Started.Task;

        var epoch = controller.Epoch;
        var handle = controller.CurrentHandle!;
        var snapshot = SyntheticSnapshot(3001);

        Assert.True(controller.IsCurrentTileVisibilityNotification(
            new TileVisibilityNotification(epoch, long.MaxValue, handle, snapshot)));
        Assert.False(controller.IsCurrentTileVisibilityNotification(
            new TileVisibilityNotification(epoch, long.MaxValue, null, snapshot)));
        Assert.False(controller.IsCurrentTileVisibilityNotification(
            new TileVisibilityNotification(epoch - 1, long.MaxValue, handle, snapshot)));

        Assert.False(controller.IsCurrentTileVisibilityNotification(
            new TileVisibilityNotification(epoch, long.MaxValue, handle, Snapshot: null)));
        Assert.True(controller.IsCurrentTileVisibilityNotification(
            new TileVisibilityNotification(epoch, long.MaxValue, Handle: null, Snapshot: null)));

        controller.Detach();
        var detachedEpoch = controller.Epoch;
        Assert.True(controller.IsCurrentTileVisibilityNotification(
            new TileVisibilityNotification(detachedEpoch, long.MaxValue, Handle: null, Snapshot: null)));
        Assert.False(controller.IsCurrentTileVisibilityNotification(
            new TileVisibilityNotification(detachedEpoch - 1, long.MaxValue, Handle: null, Snapshot: null)));

        await controller.DisposeAsync();
        var disposedEpoch = controller.Epoch;
        Assert.True(controller.IsCurrentTileVisibilityNotification(
            new TileVisibilityNotification(disposedEpoch, long.MaxValue, Handle: null, Snapshot: null)));
        Assert.False(controller.IsCurrentTileVisibilityNotification(
            new TileVisibilityNotification(disposedEpoch, long.MaxValue, handle, snapshot)));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task MapControlKeepsWatermarkAcrossDetachAndRejectsOldNullClear() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var source = new BlockingSource();
            var control = new MapControl
            {
                Source = source,
                Style = CreateStyle(),
            };
            var host = new Panel { Children = { control } };
            var window = new Window
            {
                Width = 100,
                Height = 100,
                Content = host,
            };

            try
            {
                control.IsTileVisibilityDiagnosticsEnabled = true;
                window.Show();
                Layout(window, 100, 100);
                await source.Started.Task;

                var beforeDetach = GetAppliedTileVisibilityRevision(control);
                Assert.True(beforeDetach >= 0);

                host.Children.Remove(control);
                var clearEpoch = control.Controller.Epoch;
                var clearRevision = GetTileVisibilityRevision(control.Controller);
                var afterDetach = GetAppliedTileVisibilityRevision(control);
                Assert.True(afterDetach >= beforeDetach);
                Assert.NotEqual(-1, afterDetach);

                host.Children.Add(control);
                Layout(window, 100, 100);
                var current = control.TileVisibilitySnapshot;
                Assert.NotNull(current);
                Assert.True(GetAppliedTileVisibilityRevision(control) > afterDetach);

                InvokeTileVisibilityNotification(
                    control,
                    new TileVisibilityNotification(
                        clearEpoch,
                        clearRevision,
                        Handle: null,
                        Snapshot: null));
                Assert.Same(current, control.TileVisibilitySnapshot);
            }
            finally
            {
                host.Children.Remove(control);
                window.Close();
                await control.DisposeAsync();
            }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task MapControlExposesDiagnosticSnapshotThroughAvaloniaProperties() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            try
            {
                control.Source = new NoDataSource();
                control.Style = CreateStyle();
                control.Controller.SetViewportMetrics(new ViewportMetrics(new SizeD(100, 100), 1));
                control.IsTileVisibilityDiagnosticsEnabled = true;
                control.Controller.Attach();

                for (var attempt = 0; attempt < 100; attempt++)
                {
                    if (control.TileVisibilitySnapshot is { Entries.Count: > 0 })
                    {
                        break;
                    }

                    await Task.Delay(5);
                }

                Assert.NotNull(control.TileVisibilitySnapshot);
                Assert.NotEmpty(control.TileVisibilitySnapshot!.Entries);
                control.IsTileVisibilityDiagnosticsEnabled = false;
                Assert.Null(control.TileVisibilitySnapshot);
            }
            finally
            {
                await control.DisposeAsync();
            }
        });

    // Publishing a diagnostic must not ask for a frame. A frame publishes another
    // diagnostic, so invalidating here would spin: the report would drive the very
    // rendering it exists to observe, and no tile would ever hold a stable state.
    [Trait("Category", "E2E")]
    [Fact]
    public Task DiagnosticPublishDoesNotRequestAFrame() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            try
            {
                control.Source = new NoDataSource();
                control.Style = CreateStyle();
                control.Controller.SetViewportMetrics(new ViewportMetrics(new SizeD(100, 100), 1));
                control.IsTileVisibilityDiagnosticsEnabled = true;
                control.Controller.Attach();

                for (var attempt = 0; attempt < 100; attempt++)
                {
                    if (control.TileVisibilitySnapshot is { Entries.Count: > 0 })
                    {
                        break;
                    }

                    await Task.Delay(5);
                }

                Assert.NotNull(control.TileVisibilitySnapshot);

                var invalidationsBefore = control.InvalidateRequestCount;
                var revisionBefore = GetTileVisibilityRevision(control.Controller);

                control.Controller.Refresh();
                await Task.Delay(50);

                // The refresh itself published at least one new diagnostic.
                Assert.True(GetTileVisibilityRevision(control.Controller) > revisionBefore);

                // Refresh invalidates once by design; the diagnostics that follow
                // must not add any of their own.
                Assert.True(
                    control.InvalidateRequestCount - invalidationsBefore <= 1,
                    $"diagnostic publishing requested {control.InvalidateRequestCount - invalidationsBefore} frames");
            }
            finally
            {
                await control.DisposeAsync();
            }
        });

    private static ViewportSnapshot TestViewport() => new(
        new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(100, 100), 1));

    private static CameraState CameraMovedBy(
        CameraState camera,
        double centerDelta,
        double zoomDelta) =>
        new(
            new WorldXY(
                camera.CenterWorld.X + centerDelta,
                camera.CenterWorld.Y),
            camera.Zoom + zoomDelta,
            camera.BearingDegrees,
            camera.PaddingLogical);

    private static string ClassifyCoverage(
        CameraState? coverageCamera,
        CameraState currentCamera)
    {
        if (coverageCamera is null)
        {
            return "EMPTY";
        }

        var coverage = coverageCamera.Value;
        var current = currentCamera.CenterWorld;
        var coverageCenter = coverage.CenterWorld;
        var isCurrent =
            Math.Abs(current.X - coverageCenter.X) <= 1e-6
            && Math.Abs(current.Y - coverageCenter.Y) <= 1e-6
            && Math.Abs(currentCamera.Zoom - coverage.Zoom) <= 1e-9;
        return isCurrent ? "CURRENT" : "STALE";
    }

    private static TileVisibilitySnapshot SyntheticSnapshot(long snapshotId) =>
        new(
            snapshotId,
            handleGeneration: 1,
            DateTimeOffset.UtcNow,
            coverageCamera: null,
            Array.Empty<TileVisibilityEntry>());

    private static long GetTileVisibilityRevision(MapController controller) =>
        (long)controller.GetType()
            .GetField("_tileVisibilityRevision", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(controller)!;

    private static long GetAppliedTileVisibilityRevision(MapControl control) =>
        (long)control.GetType()
            .GetField("_appliedTileVisibilityRevision", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(control)!;

    private static void InvokeTileVisibilityNotification(
        MapControl control,
        TileVisibilityNotification notification) =>
        control.GetType()
            .GetMethod("OnTileVisibilityNotification", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(control, new object[] { notification });

    private static void Layout(Window window, double width, double height)
    {
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
    }

    private static TileVisibilityReducer NewReducer(
        TilePlacement placement,
        DateTimeOffset now)
    {
        var reducer = new TileVisibilityReducer();
        reducer.FreshInitialize(1, 1, new[] { placement }, now, coverageCamera: null);
        return reducer;
    }

    private static async Task<DateTimeOffset> IncludeCurrentTileAsync(MapController controller)
    {
        var handle = controller.CurrentHandle!;
        var tile = controller.Placements[0].Tile;
        Assert.Equal(TileLoadOutcomeKind.Ready, (await handle.WaitForOutcomeAsync(tile)).Kind);
        await controller.WaitForReadyMonitorQuiescenceForTesting();

        var plan = controller.TryCreateFramePlan();
        Assert.NotNull(plan);
        try
        {
            var entry = Assert.Single(controller.TileVisibilitySnapshot!.Entries);
            Assert.Equal(TileVisibilityState.IncludedInDrawPlan, entry.State);
            return entry.FirstObservedAt;
        }
        finally
        {
            plan!.DisposeLeases();
        }
    }

    private static void AssertFreshSnapshot(
        MapController controller,
        DateTimeOffset previousObservedAt,
        DateTimeOffset expectedObservedAt)
    {
        var snapshot = controller.TileVisibilitySnapshot!;
        var entry = Assert.Single(snapshot.Entries);
        Assert.NotEqual(TileVisibilityState.IncludedInDrawPlan, entry.State);
        Assert.Equal(expectedObservedAt, entry.FirstObservedAt);
        Assert.NotEqual(previousObservedAt, entry.FirstObservedAt);
        Assert.Equal(controller.CurrentHandle!.Generation, snapshot.HandleGeneration);
    }

    private static TileVisibilityState StateAfterCapture(
        TilePlacement placement,
        TileWorkDiagnosticItem item,
        DateTimeOffset now)
    {
        var reducer = NewReducer(placement, now);
        if (item.PendingPhase is not null)
        {
            return reducer.Snapshot!.Entries[0].State;
        }

        var snapshot = reducer.ApplyCapture(
            new TileWorkDiagnosticSnapshot(
                1,
                new Dictionary<TileId, TileWorkDiagnosticItem>
                {
                    [placement.Tile] = item,
                }),
            now.AddSeconds(1));
        return snapshot!.Entries[0].State;
    }

    private static TileWorkDiagnosticSnapshot Capture(
        long handleGeneration,
        params (TileId Tile, TileWorkDiagnosticItem Item)[] items) =>
        new(
            handleGeneration,
            items.ToDictionary(static item => item.Tile, static item => item.Item));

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

    private static CompiledStyle CloneStyleWithRevision(CompiledStyle source)
    {
        // Keep the coordinator's style revision equal so a reconcile mutation
        // would inherit the resident Ready tile instead of being masked by a
        // genuinely new style revision.
        var clone = CreateStyle();
        typeof(CompiledStyle)
            .GetField("<Revision>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(clone, source.Revision);
        return clone;
    }

    private sealed class NoDataSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new("source", new TilePyramidSpec(0, 0, wrapX: false));

        public ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromNoData(tile, NoDataReason.Empty));
    }

    private sealed class DataSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new("source", new TilePyramidSpec(0, 0, wrapX: false));

        public ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromData(tile, new byte[] { 1 }));
    }

    private sealed class BlockingSource : IMvtTileSource
    {
        public MvtTileSourceDescriptor Descriptor { get; } =
            new("source", new TilePyramidSpec(0, 0, wrapX: false));

        public TaskCompletionSource<bool> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
            return MvtFetchResult.FromData(tile, new byte[] { 1 });
        }
    }

    private static object GetCoordinatorGate<TPrepared>(
        TileLoadCoordinator<TPrepared> coordinator)
        where TPrepared : IPreparedTile =>
        coordinator.GetType()
            .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(coordinator)!;

    private static void ClearCoordinatorWork<TPrepared>(
        TileLoadCoordinator<TPrepared> coordinator)
        where TPrepared : IPreparedTile
    {
        lock (GetCoordinatorGate(coordinator))
        {
            var field = coordinator.GetType()
                .GetField("_sourceWork", BindingFlags.Instance | BindingFlags.NonPublic)!;
            ((IDictionary)field.GetValue(coordinator)!).Clear();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(1);
        }

        Assert.True(condition(), "Condition did not become true within the test timeout.");
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _utcNow;

        internal ManualTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

        internal int TimerCount
        {
            get
            {
                lock (_gate)
                {
                    return _timers.Count(timer => !timer.IsDisposed);
                }
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _utcNow;
            }
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, dueTime, period);
            lock (_gate)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        internal void Advance(TimeSpan amount)
        {
            List<(TimerCallback Callback, object? State)> callbacks = [];
            lock (_gate)
            {
                _utcNow += amount;
                foreach (var timer in _timers)
                {
                    if (timer.IsDisposed || timer.DueAt is not { } due || due > _utcNow)
                    {
                        continue;
                    }

                    timer.AdvanceDue(_utcNow);
                    callbacks.Add((timer.Callback, timer.State));
                }
            }

            foreach (var (callback, state) in callbacks)
            {
                callback(state);
            }
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly ManualTimeProvider _owner;
            private TimeSpan _period;

            internal ManualTimer(
                ManualTimeProvider owner,
                TimerCallback callback,
                object? state,
                TimeSpan dueTime,
                TimeSpan period)
            {
                _owner = owner;
                Callback = callback;
                State = state;
                _period = period;
                DueAt = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : owner.GetUtcNow() + dueTime;
            }

            internal TimerCallback Callback { get; }
            internal object? State { get; }
            internal DateTimeOffset? DueAt { get; private set; }
            internal bool IsDisposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._gate)
                {
                    if (IsDisposed)
                    {
                        return false;
                    }

                    _period = period;
                    DueAt = dueTime == Timeout.InfiniteTimeSpan
                        ? null
                        : _owner._utcNow + dueTime;
                    return true;
                }
            }

            public void Dispose()
            {
                lock (_owner._gate)
                {
                    IsDisposed = true;
                    DueAt = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            internal void AdvanceDue(DateTimeOffset now)
            {
                DueAt = _period == Timeout.InfiniteTimeSpan
                    ? null
                    : now + _period;
            }
        }
    }
}
