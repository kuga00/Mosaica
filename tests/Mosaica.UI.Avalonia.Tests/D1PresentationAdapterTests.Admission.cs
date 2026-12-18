using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task AdmissionTraceKeepsReasonOrderAndOnlyChecksLiveCandidates() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var setting = Environment.GetEnvironmentVariable("MOSAICA_FRAME_TRACE");
            Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", "1");
            try
            {
                await using var control = new MapControl();
                var adapter = control.CreatePresentationAdapterForTesting();
                adapter.SetAttached(true);
                await using var model = new MapModel(adapter, new MapCamera(default, 1), new MapViewport(80, 80, 1));
                model.SetContent(CreateContent("s4-admission").Content);
                await model.StartAsync();
                await Eventually(() => adapter.IsInputEnabled);
                var initial = model.Snapshot;
                var partial = adapter.CreateFrameIdentityForTesting(false, 2, 1, 10);
                await using var notAdapter = new MapControl();
                await using var disposed = new MapControl();

                Check(notAdapter, partial, initial, FrameTraceReason.NotAdapter, FrameTraceReason.NotAdapter, 0);
                // During shutdown _disposed is already true, but the trace
                // collector hasn't been dumped and retired yet.
                var finishDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var priorDisposeObserver = MapControl.DisposeControllerForTesting;
                ValueTask shutdown = default;
                try
                {
                    MapControl.DisposeControllerForTesting = () => finishDispose.Task;
                    shutdown = disposed.DisposeAsync();
                    Check(disposed, partial, initial, FrameTraceReason.Disposed, FrameTraceReason.Disposed, 0);
                }
                finally
                {
                    MapControl.DisposeControllerForTesting = priorDisposeObserver;
                    finishDispose.SetResult();
                    await shutdown;
                }
                Check(control, partial with { SessionGeneration = partial.SessionGeneration - 1 },
                    initial, FrameTraceReason.Stale, FrameTraceReason.Stale, 1);
                Check(control, partial with { ItemCount = 0, LabelPlacementCount = 0 },
                    initial, FrameTraceReason.Current, FrameTraceReason.IncompleteEmpty, 1);
                Check(control, partial, initial, FrameTraceReason.Current, FrameTraceReason.Admitted, 1);
                Assert.True(control.AdmitAdapterFrameForTesting(partial, EmptyAdapterOperation()));

                var overlayOnly = MapSnapshot.Create(initial.Revision + 1, initial.IsRunning, initial.Camera,
                    initial.Viewport, initial.Content, initial.VisibleSourceIds, initial.Attribution, initial.Overlays);
                Check(control, partial with { SnapshotRevision = overlayOnly.Revision }, overlayOnly,
                    FrameTraceReason.NotCheckedOverlay, FrameTraceReason.OverlayOnly, 0);
                Check(control, partial, initial, FrameTraceReason.Current, FrameTraceReason.InvalidationNotNewer, 1);
                Check(control, partial with { InvalidationSequence = 11 }, initial,
                    FrameTraceReason.Current, FrameTraceReason.NotRicher, 1);
                var complete = partial with { IsComplete = true, InvalidationSequence = 11 };
                Check(control, complete, initial, FrameTraceReason.Current, FrameTraceReason.Admitted, 1);
                Assert.True(control.AdmitAdapterFrameForTesting(complete, EmptyAdapterOperation()));

                var revision = model.SetCamera(new MapCamera(new LngLat(12, 0), 1));
                await Eventually(() => adapter.AcceptedRevision == revision);
                var newer = adapter.CreateFrameIdentityForTesting(false, 3, 1, 12);
                Check(control, newer, model.Snapshot, FrameTraceReason.Current, FrameTraceReason.CompleteRetained, 1);
                Assert.True(control.AdmitAdapterFrameForTesting(newer, EmptyAdapterOperation()));
            }
            finally
            {
                Environment.SetEnvironmentVariable("MOSAICA_FRAME_TRACE", setting);
            }
        });

    private static void Check(MapControl control, AdapterFrameIdentity identity, MapSnapshot snapshot,
        FrameTraceReason current, FrameTraceReason admission, int checksPerDecision)
    {
        var checks = 0;
        var expected = admission == FrameTraceReason.Admitted;
        var context = new FrameTraceContext(1, long.MaxValue, FrameTraceKind.Accepted, identity.SnapshotRevision,
            identity.SessionGeneration, identity.SubmissionRevision, identity.InvalidationSequence,
            identity.ItemCount, identity.IsComplete);
        var before = control.FrameTraceRecordsForTesting.Length;
        control.BeforeAdmissionCurrentCheckForTesting = () => checks++;
        try
        {
            Assert.Equal(expected, control.CanAdmitAdapterFrameForTesting(identity, snapshot));
            Assert.Equal(checksPerDecision, checks);
            Assert.Equal(before, control.FrameTraceRecordsForTesting.Length);
            // Just like the two admission sites around a transfer callback,
            // decisions may produce two distinct pairs for one operation ID.
            for (var i = 0; i < 2; i++)
                Assert.Equal(expected, control.CanAdmitAdapterFrameForTesting(identity, snapshot, context));
            Assert.Equal(3 * checksPerDecision, checks);
            Assert.Equal(new[]
            {
                (FrameTraceStage.Current, current), (FrameTraceStage.Admission, admission),
                (FrameTraceStage.Current, current), (FrameTraceStage.Admission, admission),
            }, control.FrameTraceRecordsForTesting.Skip(before).Select(r => (r.Stage, r.Reason)));
        }
        finally { control.BeforeAdmissionCurrentCheckForTesting = null; }
    }
}
