using System.Collections.Concurrent;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class HostingInputOriginParticipantTests
{
    private static readonly MapViewport s_viewport = new(640, 480, 1.5);

    [Trait("Category", "E2E")]
    [Fact]
    public async Task MapModelOriginResultsAreCopiedToHostingValuesAndSnapshotProjection()
    {
        var releaseFirstApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new FakeParticipant { TrackingEnabled = true, BlockFirstApply = releaseFirstApply };
        await using var model = new MapModel(adapter, Camera(0, 0), s_viewport);
        await model.StartAsync();
        await adapter.FirstApplyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            Assert.False(HostingInputOriginParticipant.TryReadOrigin(model.Snapshot, out _));

            var firstCamera = Camera(3, 2);
            adapter.RequestCamera(firstCamera, 11);
            var firstSnapshot = model.Snapshot;
            Assert.True(HostingInputOriginParticipant.TryReadOrigin(firstSnapshot, out var snapshotOrigin));
            Assert.Equal(new HostingInputOriginResult(11, HostingInputOriginOutcome.Changed,
                firstSnapshot.Revision, firstCamera, s_viewport), snapshotOrigin);

            var secondCamera = Camera(7, 4);
            adapter.RequestCamera(secondCamera, 12);
            var secondSnapshot = model.Snapshot;
            Assert.True(HostingInputOriginParticipant.TryReadOrigin(secondSnapshot, out snapshotOrigin));
            Assert.Equal(new HostingInputOriginResult(12, HostingInputOriginOutcome.Changed,
                secondSnapshot.Revision, secondCamera, s_viewport), snapshotOrigin);

            adapter.RequestCamera(secondCamera, 13);
            adapter.RequestCamera(Camera(9, 5), 12);

            Assert.Equal(
                [
                    new HostingInputOriginResult(11, HostingInputOriginOutcome.Changed,
                        firstSnapshot.Revision, firstCamera, s_viewport),
                    new HostingInputOriginResult(11, HostingInputOriginOutcome.Superseded,
                        firstSnapshot.Revision, firstCamera, s_viewport),
                    new HostingInputOriginResult(12, HostingInputOriginOutcome.Changed,
                        secondSnapshot.Revision, secondCamera, s_viewport),
                    new HostingInputOriginResult(13, HostingInputOriginOutcome.NoOp, 0, default, default),
                    new HostingInputOriginResult(12, HostingInputOriginOutcome.Rejected, 0, default, default),
                ],
                adapter.Results.ToArray());
        }
        finally
        {
            releaseFirstApply.TrySetResult();
        }
    }

    [Fact]
    public async Task NotificationAndInvalidRecordingFailuresDoNotEscapeOrChangeModelOutcome()
    {
        var adapter = new FakeParticipant
        {
            TrackingEnabled = true,
            ThrowOnResult = true,
            ThrowOnCallbackFailure = true,
        };
        await using var model = new MapModel(adapter, Camera(0, 0), s_viewport);
        await model.StartAsync();

        var camera = Camera(5, 3);
        var exception = Record.Exception(() => adapter.RequestCamera(camera, 21));

        Assert.Null(exception);
        Assert.Equal(camera, model.Snapshot.Camera);
        Assert.True(HostingInputOriginParticipant.TryReadOrigin(model.Snapshot, out var origin));
        Assert.Equal(21UL, origin.InputSequence);
        Assert.Equal([21UL], adapter.FailureSequences.ToArray());
        Assert.Equal(1, adapter.ResultCalls);
    }

    [Fact]
    public async Task TrackingOffDoesNotProjectOrNotifyInputOrigin()
    {
        var adapter = new FakeParticipant { TrackingEnabled = false };
        await using var model = new MapModel(adapter, Camera(0, 0), s_viewport);
        await model.StartAsync();
        Assert.False(HostingInputOriginParticipant.TryReadOrigin(model.Snapshot, out _));

        var camera = Camera(6, 2);
        adapter.RequestCamera(camera, 31);

        Assert.Equal(camera, model.Snapshot.Camera);
        Assert.False(HostingInputOriginParticipant.TryReadOrigin(model.Snapshot, out _));
        Assert.Empty(adapter.Results);
        Assert.Empty(adapter.FailureSequences);
        Assert.Equal(0, adapter.ResultCalls);
        Assert.Equal(0, adapter.FailureCalls);
    }

    private static MapCamera Camera(double longitude, double zoom) =>
        new(new LngLat(longitude, 0), zoom);

    private sealed class FakeParticipant : HostingInputOriginParticipant, IMapPresentationAdapter
    {
        private int _trackingEnabled;

        public event EventHandler<Mosaica.Control.MapFrameInvalidatedEventArgs>? FrameInvalidated;
        public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested;
        public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested;
        public ConcurrentQueue<HostingInputOriginResult> Results { get; } = new();
        public ConcurrentQueue<ulong> FailureSequences { get; } = new();
        public TaskCompletionSource FirstApplyEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? BlockFirstApply { get; init; }
        public bool ThrowOnResult { get; init; }
        public bool ThrowOnCallbackFailure { get; init; }
        public int ResultCalls;
        public int FailureCalls;
        private int _applyCount;

        public bool TrackingEnabled
        {
            get => Volatile.Read(ref _trackingEnabled) != 0;
            init => Volatile.Write(ref _trackingEnabled, value ? 1 : 0);
        }

        protected override bool IsInputOriginTrackingEnabled => TrackingEnabled;

        protected override void OnHostingInputOriginResult(HostingInputOriginResult result)
        {
            Interlocked.Increment(ref ResultCalls);
            Results.Enqueue(result);
            if (ThrowOnResult) throw new InvalidOperationException("result notification failed");
        }

        protected override void OnHostingInputOriginCallbackFailure(ulong inputSequence)
        {
            Interlocked.Increment(ref FailureCalls);
            FailureSequences.Enqueue(inputSequence);
            if (ThrowOnCallbackFailure) throw new InvalidOperationException("invalid recording failed");
        }

        public async ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _applyCount) == 1)
            {
                FirstApplyEntered.TrySetResult();
                if (BlockFirstApply is not null)
                    await BlockFirstApply.Task.WaitAsync(cancellationToken);
            }
        }

        public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void RequestCamera(MapCamera camera, ulong sequence) =>
            CameraRequested?.Invoke(this, new MapCameraRequestedEventArgs(camera, sequence));

        public void RequestViewport(MapViewport viewport, ulong sequence) =>
            ViewportRequested?.Invoke(this, new MapViewportRequestedEventArgs(viewport, sequence));

        public void Invalidate(ulong revision, ulong sequence) =>
            FrameInvalidated?.Invoke(this, new Mosaica.Control.MapFrameInvalidatedEventArgs(revision, sequence));
    }
}
