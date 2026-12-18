using System.Reflection;
using Avalonia;
using Avalonia.Media.Imaging;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

public sealed partial class D1PresentationAdapterTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1d)]
    [InlineData(-1d)]
    public Task WheelAcquire_EquivalentZeroOverlayResendKeepsWorkerTarget(double direction) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            using var barrier = new WheelAcquisitionBarrier(f.Control);
            try
            {
                await f.Start();
                using var capture = new CompositionCapture(f.Control);
                await f.ApplyWheel(direction, new Point(91, 123));
                var request = f.Adapter.SnapshotForTesting!;
                var preview = f.Control.CompositionPacketForTesting!;
                Assert.Empty(preview.Overlay!.Overlays);
                Assert.True(preview.IsWheelPreview);
                Assert.Null(preview.WheelOverlay);
                barrier.Install();
                var sync = 0;
                f.Adapter.BeforeSynchronousFrameCandidateAcquisitionForTesting = () => sync++;

                using (var image = new RenderTargetBitmap(new PixelSize(320, 320)))
                using (var drawing = image.CreateDrawingContext())
                    f.Control.RenderRetainedAdapterFrame(drawing);
                capture.Submit();

                // Check the fallback before packet identity so removing the
                // narrow reuse branch fails for synchronous acquisition itself.
                Assert.Equal(0, sync);
                Assert.Same(preview, f.Control.CompositionPacketForTesting);
                await Eventually(() => barrier.Entered.Task.IsCompleted);
                Assert.NotEqual(Environment.CurrentManagedThreadId, barrier.Entered.Task.Result.Thread);

                barrier.Release();
                await Eventually(() =>
                {
                    capture.Submit();
                    return f.Control.AdapterAcceptedSnapshotForTesting?.Revision == request.Revision
                        && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                Assert.False(f.Control.CompositionPacketForTesting!.IsWheelPreview);
                using var feature = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(capture.Draw(feature));
            }
            finally { barrier.Release(); await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(1d)]
    [InlineData(-1d)]
    public Task WheelAcquire_DrawsRetainedImageThenAdoptsOnWorker(double direction) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            using var block = new WheelAcquisitionBarrier(f.Control);
            try
            {
                await f.Start();
                var before = f.Control.AdapterAcceptedSnapshotForTesting!;
                using var capture = new CompositionCapture(f.Control);
                block.Install();
                await f.ApplyWheel(direction, new Point(91, 123));
                var request = f.Adapter.SnapshotForTesting!;
                var retained = f.Control.CompositionPacketForTesting!;
                Assert.NotSame(f.InitialPacket, retained);
                await Eventually(() => { capture.Submit(); return block.Entered.Task.IsCompleted; });
                Assert.NotEqual(Environment.CurrentManagedThreadId, block.Entered.Task.Result.Thread);
                Assert.Same(before, f.Control.AdapterAcceptedSnapshotForTesting);
                Assert.Same(retained, capture.Submit());
                using var feature = new InjectedSkiaFeature(320, 320, 1);
                Assert.True(capture.Draw(feature));
                using var pixels = feature.Snapshot();
                Assert.Contains(pixels.Pixels, IsRed);

                block.Release();
                await Eventually(() =>
                {
                    capture.Submit();
                    return f.Control.AdapterAcceptedSnapshotForTesting?.Camera == request.Camera
                        && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true };
                });
                Assert.Equal(request.Revision, f.Control.AdapterAcceptedSnapshotForTesting!.Revision);
                Assert.True(f.Control.CompositionPacketForTesting!.Stamp.Revision > retained.Stamp.Revision);
                Assert.True(capture.Draw(feature));
            }
            finally { block.Release(); await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task WheelAcquire_AnEarlySendAfterEmptySelectionUsesOrdinaryWorker() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                using var capture = new CompositionCapture(f.Control);
                f.ForceEmptyWheelPath();
                var firstThread = 0;
                f.Adapter.AfterFrameAcquiredForTesting = () =>
                    Interlocked.CompareExchange(ref firstThread, Environment.CurrentManagedThreadId, 0);
                await f.ApplyWheel(1);
                // A transformed packet can exist even after the empty path.
                Assert.NotNull(f.Control.CompositionPacketForTesting);
                Assert.Null(ControlField("_wheelAcquisitionTarget").GetValue(f.Control));
                var latest = f.Adapter.SnapshotForTesting!;
                await Eventually(() => { capture.Submit(); return f.Control.AdapterAcceptedSnapshotForTesting == latest; });
                Assert.NotEqual(0, Volatile.Read(ref firstThread));
                Assert.NotEqual(Environment.CurrentManagedThreadId, Volatile.Read(ref firstThread));
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task WheelAcquire_ReentrantNewInputCannotLeaveTheOlderSendQualified() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                using var capture = new CompositionCapture(f.Control);
                var sink = f.Control.PresentationMessageSinkForTesting!;
                PresentationPacket? superseded = null;
                var initialZoom = f.InitialPacket.Position.Zoom;
                var syncOrWorkerThread = 0;
                var workerCandidates = 0;
                f.Control.WheelCandidateBuiltForTesting = _ => Interlocked.Increment(ref workerCandidates);
                f.Adapter.AfterFrameAcquiredForTesting = () =>
                    Interlocked.CompareExchange(ref syncOrWorkerThread, Environment.CurrentManagedThreadId, 0);
                f.Control.PresentationMessageSinkForTesting = message =>
                {
                    sink(message);
                    if (superseded is null && message.Packet is { } packet && packet.Position.Zoom > initialZoom)
                    {
                        superseded = packet; // reenter during the transformed send, not the input reselect
                        f.ForceEmptyWheelPath(); // the new input wins via the ordinary worker
                        f.ApplyWheel(1, new Point(104, 142)).GetAwaiter().GetResult();
                    }
                };
                try { await f.ApplyWheel(1, new Point(91, 123)); }
                finally { f.Control.PresentationMessageSinkForTesting = sink; }

                Assert.NotNull(superseded);
                var latest = f.Adapter.SnapshotForTesting!;
                var selected = f.Control.CompositionPacketForTesting!;
                Assert.True(selected.Stamp.Revision > superseded.Stamp.Revision);
                Assert.Equal(latest.Camera.Zoom, selected.Position.Zoom, 7);
                Assert.Null(ControlField("_wheelAcquisitionTarget").GetValue(f.Control));
                await Eventually(() =>
                {
                    capture.Submit();
                    return f.Control.AdapterAcceptedSnapshotForTesting?.Revision == latest.Revision;
                });
                Assert.NotEqual(0, Volatile.Read(ref syncOrWorkerThread));
                Assert.NotEqual(Environment.CurrentManagedThreadId, Volatile.Read(ref syncOrWorkerThread));
                Assert.Equal(0, Volatile.Read(ref workerCandidates));
            }
            finally { await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData("next-wheel")]
    [InlineData("noop-wheel")]
    [InlineData("resize")]
    [InlineData("dpi")]
    [InlineData("snapshot")]
    [InlineData("stop")]
    [InlineData("detach")]
    public Task WheelAcquire_InvalidationDiscardsCandidateBeforeReleasingSlot(string boundary) =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            using var block = new WheelAcquisitionBarrier(f.Control);
            try
            {
                await f.Start();
                using var capture = new CompositionCapture(f.Control);
                block.Install();
                await f.ApplyWheel(1);
                var previousRequest = f.Adapter.SnapshotForTesting!;
                await Eventually(() => { capture.Submit(); return block.Entered.Task.IsCompleted; });
                var job = Assert.IsType<object>(ControlField("_wheelFrameAcquisition").GetValue(f.Control), exactMatch: false);
                var candidate = block.Entered.Task.Result.Frame;
                Assert.Equal(0, candidate.DisposeCountForTesting);

                var overlap = 0;
                f.Adapter.AfterFrameAcquiredForTesting = () => Interlocked.Increment(ref overlap);
                switch (boundary)
                {
                    case "next-wheel":
                        var sink = f.Control.PresentationMessageSinkForTesting!;
                        f.Control.PresentationMessageSinkForTesting = message =>
                        {
                            if (message.Packet is not null) f.Render(); // reenter before returning from Send
                            sink(message);
                        };
                        try { await f.ApplyWheel(1, new Point(94, 170)); }
                        finally { f.Control.PresentationMessageSinkForTesting = sink; }
                        break;
                    case "noop-wheel":
                        var noOp = f.Adapter.RequestWheelSteps(new(new(1, 0.1), new(0, 0.5),
                            null, new ScreenPoint(94, 170))); // Unknown version picks the zero-step fallback.
                        Assert.NotNull(noOp);
                        Assert.False(noOp.Value.Changed);
                        f.DeliverLatestInputResult();
                        Assert.Same(previousRequest, f.Adapter.SnapshotForTesting);
                        break;
                    case "resize":
                        await f.ApplyVisibleMetrics(312, 1);
                        break;
                    case "dpi":
                        await f.ApplyVisibleMetrics(320, 1.5);
                        break;
                    case "snapshot":
                        await f.ApplyCameraWithoutOrigin(15.5);
                        break;
                    case "stop":
                        await f.Adapter.StopAsync(CancellationToken.None);
                        break;
                    case "detach":
                        f.Adapter.SetAttached(false);
                        break;
                }
                var after = f.Control.CompositionPacketForTesting;
                var next = f.Adapter.SnapshotForTesting!;
                if (boundary == "resize") Assert.Equal(312, next.Viewport.Width);
                if (boundary == "dpi") Assert.Equal(1.5, next.Viewport.DeviceScale);
                f.Render();
                Assert.Equal(0, Volatile.Read(ref overlap));
                Assert.Same(job, ControlField("_wheelFrameAcquisition").GetValue(f.Control));
                Assert.Same(after, f.Control.CompositionPacketForTesting);

                block.Release();
                // No Render is needed to clean up a cancelled job. Stop/Detach
                // must not wake a new acquisition from the completed worker.
                await Eventually(() => !ReferenceEquals(job, ControlField("_wheelFrameAcquisition").GetValue(f.Control)));
                Assert.Equal(1, candidate.DisposeCountForTesting);
                if (boundary != "noop-wheel")
                    Assert.NotEqual(previousRequest.Revision, f.Control.AdapterAcceptedSnapshotForTesting?.Revision);
                if (boundary is "stop" or "detach")
                {
                    f.Render();
                    Assert.Equal(0, Volatile.Read(ref overlap));
                    Assert.Null(f.Control.CompositionPacketForTesting);
                }
                else
                {
                    await Eventually(() =>
                    {
                        capture.Submit();
                        return f.Control.AdapterAcceptedSnapshotForTesting?.Revision == next.Revision
                            && f.Control.AdapterFrameIdentityForTesting is { IsComplete: true };
                    });
                    Assert.Same(next, f.Control.AdapterAcceptedSnapshotForTesting);
                    if (boundary is "resize" or "dpi")
                    {
                        var position = f.Control.CompositionPacketForTesting!.Position;
                        Assert.Equal(new SizeD(next.Viewport.Width, next.Viewport.Height), position.LogicalSize);
                        Assert.Equal(next.Viewport.DeviceScale, position.DeviceScale);
                        Assert.Equal(next.Viewport.DeviceScale,
                            f.Control.AdapterFrameLifetimeForTesting!.Frame.Viewport.Metrics.DeviceScale);
                        using var feature = new InjectedSkiaFeature(
                            (int)next.Viewport.Width, (int)next.Viewport.Height, next.Viewport.DeviceScale);
                        Assert.True(capture.Draw(feature));
                        using var pixels = feature.Snapshot();
                        Assert.Contains(pixels.Pixels, IsRed);
                    }
                }
            }
            finally { block.Release(); await f.Close(); }
        });

    [Trait("Category", "E2E")]
    [Fact]
    public Task WheelAcquire_RenewsAConsumedSequenceOnlyOnceForTheSameReceipt() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var f = new ZoomEarlyImageFixture();
            try
            {
                await f.Start();
                using var capture = new CompositionCapture(f.Control);
                using var first = new WheelAcquisitionBarrier(f.Control);
                first.Install();
                try
                {
                    await f.ApplyWheel(1);
                    var receipt = ControlField("_wheelAcquisitionTarget").GetValue(f.Control);
                    Assert.NotNull(receipt);
                    var firstSequence = await DiscardCompletedCandidate(first);
                    await Eventually(() =>
                    {
                        capture.Submit();
                        return f.Adapter.GetAcquisitionRequest()!.Value.Sequence > firstSequence;
                    });
                    await Eventually(() => !f.Adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting);
                    Assert.Same(receipt, ControlField("_wheelAcquisitionTarget").GetValue(f.Control));

                    using var second = new WheelAcquisitionBarrier(f.Control);
                    second.Install();
                    try
                    {
                        f.Adapter.AllowFrameCandidateAcquisitionForTesting = null;
                        var secondSequence = await DiscardCompletedCandidate(second);
                        Assert.True(secondSequence > firstSequence);
                        capture.Submit(); // Give any prohibited second renewal a render in which to run.
                        await Eventually(() => !f.Adapter.SessionForTesting.IsInvalidationDispatcherRunningForTesting);
                        Assert.Equal(secondSequence, f.Adapter.GetAcquisitionRequest()!.Value.Sequence);
                        Assert.Same(receipt, ControlField("_wheelAcquisitionTarget").GetValue(f.Control));
                    }
                    finally { second.Release(); }
                }
                finally { first.Release(); }

                async Task<long> DiscardCompletedCandidate(WheelAcquisitionBarrier barrier)
                {
                    await Eventually(() => { capture.Submit(); return barrier.Entered.Task.IsCompleted; });
                    var frame = barrier.Entered.Task.Result.Frame;
                    var job = ControlField("_wheelFrameAcquisition").GetValue(f.Control)!;
                    Assert.Equal(frame.InvalidationSequence, f.Adapter.GetAcquisitionRequest()!.Value.Sequence);
                    // Reject just this issued candidate. Invalidate through the
                    // actual work-item seam, preserving the same selected receipt.
                    job.GetType().GetMethod("Invalidate", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(job, [false]);
                    f.Adapter.AllowFrameCandidateAcquisitionForTesting = static () => false;
                    barrier.Release();
                    await Eventually(() => ControlField("_wheelFrameAcquisition").GetValue(f.Control) is null);
                    Assert.Equal(1, frame.DisposeCountForTesting);
                    return frame.InvalidationSequence;
                }
            }
            finally { await f.Close(); }
        });

    private sealed class WheelAcquisitionBarrier(MapControl control) : IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly int _uiThread = Environment.CurrentManagedThreadId;
        internal TaskCompletionSource<(MultiSourceMapFrame Frame, int Thread)> Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Install() => control.WheelCandidateBuiltForTesting = frame =>
        {
            var thread = Environment.CurrentManagedThreadId;
            if (Entered.TrySetResult((frame, thread)) && thread != _uiThread
                && !_release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Wheel acquisition barrier was not released.");
        };

        internal void Release() => _release.Set();
        public void Dispose()
        {
            control.WheelCandidateBuiltForTesting = null;
            _release.Dispose();
        }
    }
}
