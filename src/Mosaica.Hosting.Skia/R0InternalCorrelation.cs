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
        HostingFrameId? hostingFrame = null)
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
            or R0InternalEventKind.DrawFault;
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

    internal static bool TryWriteIfEnabled(
        IR0InternalEventQueue? queue,
        R0InternalEventKind kind,
        R0RequestKey requestKey,
        long? generation = null,
        long? submissionRevision = null,
        long? presentationRevision = null,
        HostingFrameId? hostingFrame = null)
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
                hostingFrame);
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
