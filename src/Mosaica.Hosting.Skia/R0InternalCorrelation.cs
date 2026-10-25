using System.Diagnostics;
using Mosaica.Control;
using Mosaica.Rendering;

namespace Mosaica.Hosting.Skia;

internal enum R0InternalEventKind
{
    CameraCommitted = 1,
    SessionSubmitted = 2,
    FrameAcquired = 3,
    SkiaDrawStarted = 4,
    SkiaDrawCompleted = 5,
    AdapterAccepted = 6,
    DrawFault = 7,
    SkiaDrawAborted = 8,
}

/// <summary>A request's run-local sequence and immutable camera/viewport at issue time.</summary>
internal readonly record struct R0RequestKey
{
    internal R0RequestKey(long sequence, MapCamera camera, MapViewport viewport)
    {
        if (sequence <= 0) throw new ArgumentOutOfRangeException(nameof(sequence));
        MapCamera.Validate(camera);
        MapViewport.Validate(viewport);
        Sequence = sequence;
        Camera = camera;
        Viewport = viewport;
    }

    internal long Sequence { get; }
    internal MapCamera Camera { get; }
    internal MapViewport Viewport { get; }
}

/// <summary>Scalar identity for the exact input-origin snapshot used by a submission.</summary>
internal readonly record struct R0SubmissionOrigin(ulong SnapshotRevision, ulong InputSequence);

/// <summary>Elapsed ticks within this Render only; null means the stage was not reached.</summary>
internal readonly record struct R0RenderTiming(
    long? BeginFrameTicks, long? GeometryTicks, long? LabelsTicks, long? TerminalTicks,
    long TotalTicks, int GeometrySliceCount, int LabelPlacementCount,
    bool IsComplete, bool? NoOp, bool Fault,
    bool GeometryTimingValid = true,
    long? GeometryPrepareTicks = null, long? GeometryDrawTicks = null, long? GeometryCleanupTicks = null,
    int GeometryPrepareCount = 0, int GeometryDrawCount = 0, int GeometryCleanupCount = 0);

/// <summary>Stack-only opt-in clock capture. Measurement failures never become render failures.</summary>
internal struct R0RenderClock(IR0InternalEventQueue? queue)
{
    internal static Func<long>? TimestampForTesting { get; set; }
    private bool _failed;

    internal long? Read()
    {
        if (queue is null || _failed) return null;
        try
        {
            var tick = TimestampForTesting?.Invoke() ?? Stopwatch.GetTimestamp();
            if (tick < 0) throw new InvalidOperationException("Negative render timestamp.");
            return tick;
        }
        catch (Exception exception)
        {
            _failed = true;
            R0InternalEvent.RecordProducerFailureNoThrow(queue, exception);
            return null;
        }
    }

    internal long? Elapsed(long? start)
    {
        if (start is null) return null;
        var end = Read();
        if (end is null) return null;
        if (end < start)
        {
            _failed = true;
            R0InternalEvent.RecordProducerFailureNoThrow(queue!,
                new InvalidOperationException("Reversed render timestamp."));
            return null;
        }
        return end - start;
    }
}

/// <summary>Opt-in correlation payload passed to one concrete submission attempt.</summary>
internal readonly record struct R0SubmissionCorrelation(
    R0RequestKey? RequestKey,
    IR0InternalEventQueue? EventQueue,
    R0SubmissionOrigin? Origin)
{
    internal bool TryCapture(long generation, long submissionRevision, out R0SubmissionCapture capture)
        => TryCapture(generation, submissionRevision, captureSessionSubmittedTick: false, out capture);

    internal bool TryCaptureSubmission(long generation, long submissionRevision, out R0SubmissionCapture capture)
        => TryCapture(generation, submissionRevision, captureSessionSubmittedTick: true, out capture);

    private bool TryCapture(
        long generation,
        long submissionRevision,
        bool captureSessionSubmittedTick,
        out R0SubmissionCapture capture)
    {
        if (RequestKey is { } key
            && EventQueue is { } queue
            && Origin is { } origin)
        {
            long? submittedTicks = null;
            Exception? captureFailure = null;
            if (captureSessionSubmittedTick)
            {
                try { submittedTicks = Stopwatch.GetTimestamp(); }
                catch (Exception exception) { captureFailure = exception; }
            }
            capture = new R0SubmissionCapture(
                key,
                queue,
                origin,
                generation,
                submissionRevision,
                submittedTicks,
                captureFailure);
            return true;
        }

        capture = default;
        return false;
    }
}

/// <summary>Immutable identity captured for one committed submission and its acquired frame.</summary>
internal readonly record struct R0SubmissionCapture(
    R0RequestKey RequestKey,
    IR0InternalEventQueue EventQueue,
    R0SubmissionOrigin Origin,
    long Generation,
    long SubmissionRevision,
    long? SessionSubmittedStopwatchTicks,
    Exception? SessionSubmittedCaptureFailure)
{
    internal bool TryWriteSessionSubmitted()
    {
        if (SessionSubmittedCaptureFailure is { } exception)
        {
            R0InternalEvent.RecordProducerFailureNoThrow(EventQueue, exception);
            return false;
        }

        return SessionSubmittedStopwatchTicks is { } stopwatchTicks
            && R0InternalEvent.TryWriteCaptured(
            EventQueue,
            stopwatchTicks,
            R0InternalEventKind.SessionSubmitted,
            RequestKey,
            Generation,
            SubmissionRevision);
    }

    internal bool TryWriteFrameAcquired(long presentationRevision, HostingFrameId hostingFrame) =>
        R0InternalEvent.TryWriteIfEnabled(
            EventQueue,
            R0InternalEventKind.FrameAcquired,
            RequestKey,
            Generation,
            SubmissionRevision,
            presentationRevision,
            hostingFrame);
}

/// <summary>An allocation-free value captured at an internal measurement boundary.</summary>
internal readonly record struct R0InternalEvent
{
    internal R0InternalEvent(
        R0InternalEventKind kind,
        long stopwatchTicks,
        R0RequestKey requestKey,
        long? generation = null,
        long? submissionRevision = null,
        long? presentationRevision = null,
        HostingFrameId? hostingFrame = null,
        R0RenderTiming? renderTiming = null)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (stopwatchTicks < 0) throw new ArgumentOutOfRangeException(nameof(stopwatchTicks));
        ValidateRevision(generation, nameof(generation));
        ValidateRevision(submissionRevision, nameof(submissionRevision));
        ValidateRevision(presentationRevision, nameof(presentationRevision));

        var hasSubmission = kind is not R0InternalEventKind.CameraCommitted;
        var hasPresentation = kind is R0InternalEventKind.FrameAcquired
            or R0InternalEventKind.SkiaDrawStarted
            or R0InternalEventKind.SkiaDrawCompleted
            or R0InternalEventKind.AdapterAccepted
            or R0InternalEventKind.DrawFault
            or R0InternalEventKind.SkiaDrawAborted;
        var hasFrame = hasPresentation;
        if (hasSubmission != (generation.HasValue && submissionRevision.HasValue)
            || generation.HasValue != submissionRevision.HasValue
            || hasPresentation != presentationRevision.HasValue
            || hasFrame != hostingFrame.HasValue)
            throw new ArgumentException("Event fields do not match the event kind.");

        if (hostingFrame is { } frame
            && (frame.Generation != generation
                || frame.SubmissionRevision != submissionRevision
                || frame.PresentationRevision != presentationRevision))
            throw new ArgumentException("Hosting frame identity must match event revisions.", nameof(hostingFrame));

        if (renderTiming is { } timing
            && (kind is not (R0InternalEventKind.SkiaDrawCompleted or R0InternalEventKind.DrawFault or R0InternalEventKind.SkiaDrawAborted)
                || timing.Fault != (kind == R0InternalEventKind.DrawFault)))
            throw new ArgumentException("Render timing belongs only to its terminal draw event.");
        RenderTiming = renderTiming;
        Kind = kind;
        StopwatchTicks = stopwatchTicks;
        RequestKey = requestKey;
        Generation = generation;
        SubmissionRevision = submissionRevision;
        PresentationRevision = presentationRevision;
        HostingFrame = hostingFrame;
    }

    internal R0InternalEventKind Kind { get; }
    internal long StopwatchTicks { get; }
    internal R0RequestKey RequestKey { get; }
    internal long? Generation { get; }
    internal long? SubmissionRevision { get; }
    internal long? PresentationRevision { get; }
    internal HostingFrameId? HostingFrame { get; }
    internal R0RenderTiming? RenderTiming { get; }

    internal static bool TryWriteIfEnabled(
        IR0InternalEventQueue? queue,
        R0InternalEventKind kind,
        R0RequestKey requestKey,
        long? generation = null,
        long? submissionRevision = null,
        long? presentationRevision = null,
        HostingFrameId? hostingFrame = null,
        R0RenderTiming? renderTiming = null)
    {
        if (queue is null) return false;
        try
        {
            var value = new R0InternalEvent(
                kind,
                Stopwatch.GetTimestamp(),
                requestKey,
                generation,
                submissionRevision,
                presentationRevision,
                hostingFrame,
                renderTiming);
            return queue.TryWrite(in value);
        }
        catch (Exception exception)
        {
            RecordProducerFailureNoThrow(queue, exception);
            return false;
        }
    }

    internal static bool TryWriteCaptured(
        IR0InternalEventQueue queue,
        long stopwatchTicks,
        R0InternalEventKind kind,
        R0RequestKey requestKey,
        long? generation = null,
        long? submissionRevision = null,
        long? presentationRevision = null,
        HostingFrameId? hostingFrame = null)
    {
        try
        {
            var value = new R0InternalEvent(
                kind,
                stopwatchTicks,
                requestKey,
                generation,
                submissionRevision,
                presentationRevision,
                hostingFrame);
            return queue.TryWrite(in value);
        }
        catch (Exception exception)
        {
            RecordProducerFailureNoThrow(queue, exception);
            return false;
        }
    }

    internal static void RecordProducerFailureNoThrow(IR0InternalEventQueue queue, Exception exception)
    {
        try { queue.RecordProducerFailure(exception); }
        catch (Exception) { }
    }

    internal static void RecordRequestCorrelationLossNoThrow(
        IR0InternalEventQueue queue,
        long count = 1)
    {
        if (count <= 0) return;
        try { queue.RecordRequestCorrelationLoss(count); }
        catch (Exception exception) { RecordProducerFailureNoThrow(queue, exception); }
    }

    private static void ValidateRevision(long? value, string name)
    {
        if (value < 0) throw new ArgumentOutOfRangeException(name);
    }
}

internal interface IR0InternalEventQueue
{
    bool TryWrite(in R0InternalEvent value);

    void RecordProducerFailure(Exception exception);

    void RecordRequestCorrelationLoss(long count);
}
