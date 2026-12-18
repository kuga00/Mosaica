using System.Collections.Concurrent;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Rendering;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

public sealed class SampleRawCaptureBridgeTests
{
    [Fact]
    public void R0_C1_BridgePreservesEveryTerminalTimingScalar()
    {
        var key = new R0RequestKey(42, new MapCamera(new LngLat(1, 2), 3), new MapViewport(40, 30, 1));
        var frame = new HostingFrameId(3, 5, 8, "camera", "viewport");
        var timing = new R0RenderTiming(1, 2, null, 3, 9, 4, 5, false, false, true, true, 1, 0, 1, 2, 1, 2);
        var value = new R0InternalEvent(R0InternalEventKind.DrawFault, 100, key, 3, 5, 8, frame, timing);
        var result = SampleRawEvent.From(value);
        Assert.Equal(new SampleRenderTiming(1, 2, null, 3, 9, 4, 5, false, false, true, true, 1, 0, 1, 2, 1, 2), result.RenderTiming);
        Assert.Equal(frame.CameraDigest, result.FrameCameraDigest);
        Assert.Equal(42, result.RequestSequence);
        Assert.Throws<ArgumentException>(() => new R0InternalEvent(
            R0InternalEventKind.SkiaDrawStarted, 100, key, 3, 5, 8, frame, timing));
        Assert.Throws<ArgumentException>(() => new R0InternalEvent(
            R0InternalEventKind.SkiaDrawCompleted, 100, key, 3, 5, 8, frame, timing));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public Task SampleBridgeIsOptInAndProducesOnlyScalarEvents() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var control = new MapControl();
            var captured = new TaskCompletionSource<SampleRawEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.Null(control.R0CorrelationCollectorForTesting);
            Assert.False(control.IsR0CorrelationEnabled);

            SampleRawCaptureHandle? handle = null;
            try
            {
                handle = control.EnableSampleRawCapture(
                    value => captured.TrySetResult(value),
                    capacity: 8,
                    drainTimeout: TimeSpan.FromSeconds(1));
                Assert.True(control.IsR0CorrelationEnabled);
                Assert.IsType<R0CorrelationCollector>(control.R0CorrelationCollectorForTesting);

                control.SetCamera(new LngLat(12, 34), 5);
                var sampleEvent = await captured.Task.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(nameof(R0InternalEventKind.CameraCommitted), sampleEvent.Kind);
                Assert.Equal(1, sampleEvent.RequestSequence);
            }
            finally
            {
                await control.DisposeAsync();
            }

            Assert.NotNull(handle);
            await handle!.ReaderCompletion.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Null(handle.Ledger.FirstSinkExceptionType);
            Assert.Null(handle.Ledger.ReaderExceptionType);
            Assert.False(handle.Ledger.DrainTimedOut);
        });

    [Fact]
    public void ScalarBridgePreservesRequestAndFrameIdentityWithoutHostingPayload()
    {
        var camera = new MapCamera(new LngLat(135.5, 34.7), 7.25);
        var viewport = new MapViewport(1280, 720, 1.5);
        var key = new R0RequestKey(42, camera, viewport);
        var frame = new HostingFrameId(3, 5, 8, "camera-digest", "viewport-digest");
        var value = new R0InternalEvent(
            R0InternalEventKind.AdapterAccepted,
            987654,
            key,
            generation: 3,
            submissionRevision: 5,
            presentationRevision: 8,
            hostingFrame: frame);

        var projected = SampleRawEvent.From(value);

        Assert.Equal("AdapterAccepted", projected.Kind);
        Assert.Equal(987654, projected.Tick);
        Assert.Equal(42, projected.RequestSequence);
        Assert.Equal(camera.Center.Longitude, projected.Longitude);
        Assert.Equal(camera.Center.Latitude, projected.Latitude);
        Assert.Equal(camera.Zoom, projected.Zoom);
        Assert.Equal(viewport.Width, projected.ViewportWidth);
        Assert.Equal(viewport.Height, projected.ViewportHeight);
        Assert.Equal(viewport.DeviceScale, projected.DeviceScale);
        Assert.Equal(3, projected.Generation);
        Assert.Equal(5, projected.SubmissionRevision);
        Assert.Equal(8, projected.PresentationRevision);
        Assert.Equal("camera-digest", projected.FrameCameraDigest);
        Assert.Equal("viewport-digest", projected.FrameViewportDigest);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task HandleExposesSanitizedFullCollectorLedgerAfterDrain()
    {
        var sinkFailure = new InvalidOperationException("sink details must not be serialized");
        var producerFailure = new IOException("producer details must not be serialized");
        var collector = new R0CorrelationCollector(
            _ => throw sinkFailure,
            capacity: 4,
            drainTimeout: TimeSpan.FromSeconds(1));
        var handle = new SampleRawCaptureHandle(collector);
        var queue = (IR0InternalEventQueue)collector;
        queue.RecordProducerFailure(producerFailure);
        queue.RecordRequestCorrelationLoss(2);
        var key = new R0RequestKey(7, new MapCamera(new LngLat(1, 2), 3), new MapViewport(40, 30, 1));
        var value = new R0InternalEvent(R0InternalEventKind.CameraCommitted, 100, key);
        Assert.True(queue.TryWrite(in value));

        await collector.DisposeAsync();
        await handle.ReaderCompletion.WaitAsync(TimeSpan.FromSeconds(2));

        var ledger = handle.Ledger;
        Assert.Equal(0, ledger.DroppedEventCount);
        Assert.Null(ledger.FirstDropReason);
        Assert.Equal(1, ledger.SinkFailureCount);
        Assert.Equal(typeof(InvalidOperationException).FullName, ledger.FirstSinkExceptionType);
        Assert.Equal(1, ledger.ProducerFailureCount);
        Assert.Equal(typeof(IOException).FullName, ledger.FirstProducerExceptionType);
        Assert.Null(ledger.ReaderExceptionType);
        Assert.False(ledger.DrainTimedOut);
        Assert.Equal(2, ledger.RequestCorrelationLossCount);
        Assert.False(ledger.IsValid);
        Assert.DoesNotContain("details", ledger.FirstSinkExceptionType ?? string.Empty, StringComparison.Ordinal);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task BlockedReaderTimesOutAndCompletesOnlyAfterLateCallbackIsReleased()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var collector = new R0CorrelationCollector(
            _ =>
            {
                entered.TrySetResult();
                release.Wait();
            },
            capacity: 2,
            drainTimeout: TimeSpan.FromMilliseconds(50));
        var handle = new SampleRawCaptureHandle(collector);
        var key = new R0RequestKey(9, new MapCamera(new LngLat(2, 3), 4), new MapViewport(80, 60, 1));
        var value = new R0InternalEvent(R0InternalEventKind.CameraCommitted, 200, key);
        Assert.True(((IR0InternalEventQueue)collector).TryWrite(in value));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await collector.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(handle.Ledger.DrainTimedOut);
        Assert.False(handle.ReaderCompletion.IsCompleted);
        release.Set();
        await handle.ReaderCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(handle.Ledger.DrainTimedOut);
    }
}
