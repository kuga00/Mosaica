using System.Collections.Concurrent;
using System.Diagnostics;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
using Mosaica.Hosting.Skia.Tests;
using Mosaica.Rendering;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class R0InternalCorrelationTests
{
    [Fact]
    public void Null_collector_off_path_does_not_allocate_or_enqueue()
    {
        var key = CreateRequestKey();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var accepted = false;
        for (var index = 0; index < 10_000; index++)
        {
            accepted |= R0InternalEvent.TryWriteIfEnabled(
                null,
                R0InternalEventKind.CameraCommitted,
                key);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.False(accepted);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task Slow_sink_runs_on_reader_and_does_not_block_producer_writes()
    {
        using var sinkStarted = new ManualResetEventSlim();
        using var releaseSink = new ManualResetEventSlim();
        var received = new ConcurrentQueue<R0InternalEvent>();
        var sinkCalls = 0;
        await using var collector = new R0CorrelationCollector(value =>
        {
            received.Enqueue(value);
            if (Interlocked.Increment(ref sinkCalls) == 1)
            {
                sinkStarted.Set();
                releaseSink.Wait();
            }
        }, capacity: 2);

        var key = CreateRequestKey();
        var firstWrite = Task.Run(() => R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, key));
        Assert.True(await firstWrite.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.True(sinkStarted.Wait(TimeSpan.FromSeconds(1)));

        try
        {
            var secondWrite = Task.Run(() => R0InternalEvent.TryWriteIfEnabled(
                collector, R0InternalEventKind.CameraCommitted, key));
            Assert.True(await secondWrite.WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            releaseSink.Set();
        }

        await collector.DisposeAsync();

        Assert.Equal(2, received.Count);
        Assert.True(collector.Ledger.IsValid);
    }

    [Fact]
    public async Task Full_queue_returns_false_and_records_first_drop()
    {
        using var sinkStarted = new ManualResetEventSlim();
        using var releaseSink = new ManualResetEventSlim();
        await using var collector = new R0CorrelationCollector(value =>
        {
            sinkStarted.Set();
            releaseSink.Wait();
        }, capacity: 1);

        var firstKey = CreateRequestKey(1);
        var secondKey = CreateRequestKey(2);
        var thirdKey = CreateRequestKey(3);
        Assert.True(R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, firstKey));
        Assert.True(sinkStarted.Wait(TimeSpan.FromSeconds(1)));

        try
        {
            Assert.True(R0InternalEvent.TryWriteIfEnabled(
                collector, R0InternalEventKind.CameraCommitted, secondKey));
            Assert.False(R0InternalEvent.TryWriteIfEnabled(
                collector, R0InternalEventKind.CameraCommitted, thirdKey));
            Assert.Equal(1, collector.Ledger.DroppedEventCount);
            Assert.Equal(R0CorrelationDropReason.QueueFull, collector.Ledger.FirstDropReason);
        }
        finally
        {
            releaseSink.Set();
        }

        await collector.DisposeAsync();
        var afterCloseKey = CreateRequestKey(4);
        Assert.False(R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, afterCloseKey));
        Assert.Equal(2, collector.Ledger.DroppedEventCount);
        Assert.Equal(R0CorrelationDropReason.QueueFull, collector.Ledger.FirstDropReason);
        Assert.False(collector.Ledger.IsValid);
    }

    [Fact]
    public async Task Sink_exception_is_ledgered_and_reader_continues()
    {
        var calls = 0;
        await using var collector = new R0CorrelationCollector(_ =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("sink failed");
        }, capacity: 4);

        var key = CreateRequestKey();
        for (var index = 0; index < 3; index++)
        {
            Assert.True(R0InternalEvent.TryWriteIfEnabled(
                collector, R0InternalEventKind.CameraCommitted, key));
        }

        await collector.DisposeAsync();

        Assert.Equal(3, calls);
        Assert.Equal(3, collector.Ledger.SinkFailureCount);
        Assert.IsType<InvalidOperationException>(collector.Ledger.FirstSinkException);
        Assert.Null(collector.Ledger.ReaderException);
        Assert.False(collector.Ledger.IsValid);
    }

    [Fact]
    public async Task Drain_timeout_discards_queued_events_after_the_inflight_sink_returns()
    {
        using var sinkStarted = new ManualResetEventSlim();
        using var releaseSink = new ManualResetEventSlim();
        var calls = 0;
        await using var collector = new R0CorrelationCollector(_ =>
        {
            Interlocked.Increment(ref calls);
            sinkStarted.Set();
            releaseSink.Wait();
        }, capacity: 3, drainTimeout: TimeSpan.FromMilliseconds(50));

        var firstKey = CreateRequestKey(1);
        Assert.True(R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, firstKey));
        Assert.True(sinkStarted.Wait(TimeSpan.FromSeconds(1)));
        var secondKey = CreateRequestKey(2);
        var thirdKey = CreateRequestKey(3);
        Assert.True(R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, secondKey));
        Assert.True(R0InternalEvent.TryWriteIfEnabled(
            collector, R0InternalEventKind.CameraCommitted, thirdKey));

        try
        {
            var dispose = collector.DisposeAsync().AsTask();
            await dispose.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.True(collector.Ledger.DrainTimedOut);
            Assert.False(collector.Ledger.IsValid);
            Assert.Equal(1, calls);
        }
        finally
        {
            releaseSink.Set();
        }

        await collector.ReaderCompletion.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, calls);
        Assert.Equal(2, collector.Ledger.DroppedEventCount);
        Assert.Equal(R0CorrelationDropReason.DrainTimedOut, collector.Ledger.FirstDropReason);
    }

    [Theory]
    [InlineData((int)R0InternalEventKind.CameraCommitted, (int)R0EventKind.CameraCommitted, (int)R0ClockAcquisitionPoint.CameraCommitted, false, false, false)]
    [InlineData((int)R0InternalEventKind.SessionSubmitted, (int)R0EventKind.SessionSubmitted, (int)R0ClockAcquisitionPoint.SessionSubmitted, true, true, false)]
    [InlineData((int)R0InternalEventKind.FrameAcquired, (int)R0EventKind.FrameAcquired, (int)R0ClockAcquisitionPoint.FrameAcquired, true, true, false)]
    [InlineData((int)R0InternalEventKind.SkiaDrawStarted, (int)R0EventKind.SkiaDrawStarted, (int)R0ClockAcquisitionPoint.SkiaDrawStarted, true, true, true)]
    [InlineData((int)R0InternalEventKind.SkiaDrawCompleted, (int)R0EventKind.SkiaDrawCompleted, (int)R0ClockAcquisitionPoint.SkiaDrawCompleted, true, true, true)]
    [InlineData((int)R0InternalEventKind.AdapterAccepted, (int)R0EventKind.AdapterAccepted, (int)R0ClockAcquisitionPoint.AdapterAccepted, true, true, true)]
    public void Each_internal_event_kind_projects_to_valid_protocol_shape(
        int internalKindValue,
        int protocolKindValue,
        int acquisitionPointValue,
        bool hasGeneration,
        bool hasSubmissionRevision,
        bool hasPresentationRevision)
    {
        const string runId = "r0-b1-test";
        var internalKind = (R0InternalEventKind)internalKindValue;
        var protocolKind = (R0EventKind)protocolKindValue;
        var acquisitionPoint = (R0ClockAcquisitionPoint)acquisitionPointValue;
        var value = CreateInternalEvent(internalKind);

        var clockEvent = ToClockEvent(value, runId);
        clockEvent.Validate();
        var requestRecord = ToRequestRecord(value, runId);
        requestRecord.Validate();
        var batch = new R0CorrelationBatch(
            R0ProtocolSchema.CurrentVersion,
            runId,
            new[] { requestRecord },
            new[]
            {
                new R0AttemptRecord(
                    R0ProtocolSchema.CurrentVersion,
                    runId,
                    "attempt-1",
                    R0AttemptValidity.Invalid("B1 fixture has no external capture")),
            },
            new[] { clockEvent });
        batch.Validate();

        Assert.Equal("17", clockEvent.RequestId);
        Assert.Equal(protocolKind, clockEvent.Kind);
        Assert.Equal(acquisitionPoint, clockEvent.Clock.AcquisitionPoint);
        Assert.Equal(123_456, clockEvent.Clock.Timestamp);
        Assert.Equal(runId, clockEvent.Clock.Origin.RunId);
        Assert.Equal(hasGeneration, clockEvent.ObservedGeneration.HasValue);
        Assert.Equal(hasSubmissionRevision, clockEvent.ObservedSubmissionRevision.HasValue);
        Assert.Equal(hasPresentationRevision, clockEvent.ObservedPresentationRevision.HasValue);
        Assert.Equal(value.RequestKey.Sequence, requestRecord.Sequence);
        Assert.Equal("17", requestRecord.RequestId);
        Assert.Equal(CameraChecksum(value.RequestKey.Camera), requestRecord.ExpectedCameraChecksum);
        Assert.Equal(value.Generation, requestRecord.ExpectedGeneration);
        Assert.Equal(value.SubmissionRevision, requestRecord.ExpectedSubmissionRevision);
        Assert.Equal(value.PresentationRevision, requestRecord.ExpectedPresentationRevision);
        Assert.Equal(800, value.RequestKey.Viewport.Width);
        Assert.Equal(600, value.RequestKey.Viewport.Height);
        Assert.Equal(1, value.RequestKey.Viewport.DeviceScale);
        if (value.HostingFrame is { } hostingFrame)
        {
            Assert.Equal(hostingFrame.Generation, requestRecord.ExpectedGeneration);
            Assert.Equal(hostingFrame.SubmissionRevision, requestRecord.ExpectedSubmissionRevision);
            Assert.Equal(hostingFrame.PresentationRevision, requestRecord.ExpectedPresentationRevision);
        }
    }

    [Fact]
    public void Draw_fault_is_not_fabricated_as_a_clock_event()
    {
        var value = CreateInternalEvent(R0InternalEventKind.DrawFault);

        Assert.Throws<ArgumentOutOfRangeException>(() => ToClockEvent(value, "r0-b1-test"));
        Assert.Equal(5, value.HostingFrame?.PresentationRevision);
    }

    private static R0ClockEvent ToClockEvent(R0InternalEvent value, string runId)
    {
        var (kind, point, hasSubmission, hasPresentation) = value.Kind switch
        {
            R0InternalEventKind.CameraCommitted =>
                (R0EventKind.CameraCommitted, R0ClockAcquisitionPoint.CameraCommitted, false, false),
            R0InternalEventKind.SessionSubmitted =>
                (R0EventKind.SessionSubmitted, R0ClockAcquisitionPoint.SessionSubmitted, true, false),
            R0InternalEventKind.FrameAcquired =>
                (R0EventKind.FrameAcquired, R0ClockAcquisitionPoint.FrameAcquired, true, false),
            R0InternalEventKind.SkiaDrawStarted =>
                (R0EventKind.SkiaDrawStarted, R0ClockAcquisitionPoint.SkiaDrawStarted, true, true),
            R0InternalEventKind.SkiaDrawCompleted =>
                (R0EventKind.SkiaDrawCompleted, R0ClockAcquisitionPoint.SkiaDrawCompleted, true, true),
            R0InternalEventKind.AdapterAccepted =>
                (R0EventKind.AdapterAccepted, R0ClockAcquisitionPoint.AdapterAccepted, true, true),
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };
        var cameraChecksum = CameraChecksum(value.RequestKey.Camera);
        return new R0ClockEvent(
            R0ProtocolSchema.CurrentVersion,
            runId,
            value.RequestKey.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
            kind,
            R0ClockPoint.FromStopwatch(runId, point, value.StopwatchTicks, processId: "r0-b1-test"),
            cameraChecksum,
            hasSubmission ? value.Generation : null,
            hasSubmission ? value.SubmissionRevision : null,
            hasPresentation ? value.PresentationRevision : null);
    }

    private static R0RequestRecord ToRequestRecord(R0InternalEvent value, string runId) => new(
        R0ProtocolSchema.CurrentVersion,
        runId,
        value.RequestKey.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
        value.RequestKey.Sequence,
        R0InternalDisposition.Accepted(),
        R0VisibilityDisposition.Aborted("external capture is outside B1"),
        CameraChecksum(value.RequestKey.Camera),
        value.Generation,
        value.SubmissionRevision,
        value.PresentationRevision);

    private static R0InternalEvent CreateInternalEvent(R0InternalEventKind kind)
    {
        var key = CreateRequestKey(sequence: 17);
        return kind switch
        {
            R0InternalEventKind.CameraCommitted =>
                new R0InternalEvent(kind, 123_456, key),
            R0InternalEventKind.SessionSubmitted =>
                new R0InternalEvent(kind, 123_456, key, generation: 3, submissionRevision: 4),
            R0InternalEventKind.FrameAcquired
                or R0InternalEventKind.SkiaDrawStarted
                or R0InternalEventKind.SkiaDrawCompleted
                or R0InternalEventKind.AdapterAccepted
                or R0InternalEventKind.DrawFault =>
                new R0InternalEvent(
                    kind,
                    123_456,
                    key,
                    generation: 3,
                    submissionRevision: 4,
                    presentationRevision: 5,
                    hostingFrame: new HostingFrameId(3, 4, 5, new string('a', 64), new string('b', 64))),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private static string CameraChecksum(MapCamera camera) => R0ProtocolJson.Digest(new R0CameraSpec(
        camera.Center.Longitude,
        camera.Center.Latitude,
        camera.Zoom,
        Bearing: 0,
        Pitch: 0));

    private static R0RequestKey CreateRequestKey(long sequence = 1) => new(
        sequence,
        new MapCamera(new LngLat(139.7, 35.6), 12),
        new MapViewport(800, 600, 1));
}
