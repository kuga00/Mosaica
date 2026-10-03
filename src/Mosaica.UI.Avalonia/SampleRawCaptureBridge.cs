using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Avalonia;

/// <summary>Scalar-only sample projection of an internal R0 timestamp event.</summary>
internal readonly record struct SampleRawEvent(
    string Kind,
    long Tick,
    long RequestSequence,
    double Longitude,
    double Latitude,
    double Zoom,
    double ViewportWidth,
    double ViewportHeight,
    double DeviceScale,
    long? Generation,
    long? SubmissionRevision,
    long? PresentationRevision,
    string? FrameCameraDigest,
    string? FrameViewportDigest,
    SampleRenderTiming? RenderTiming = null)
{
    internal static SampleRawEvent From(R0InternalEvent value) => new(
        value.Kind.ToString(),
        value.StopwatchTicks,
        value.RequestKey.Sequence,
        value.RequestKey.Camera.Center.Longitude,
        value.RequestKey.Camera.Center.Latitude,
        value.RequestKey.Camera.Zoom,
        value.RequestKey.Viewport.Width,
        value.RequestKey.Viewport.Height,
        value.RequestKey.Viewport.DeviceScale,
        value.Generation,
        value.SubmissionRevision,
        value.PresentationRevision,
        value.HostingFrame?.CameraDigest,
        value.HostingFrame?.ViewportDigest,
        value.RenderTiming is { } timing ? new SampleRenderTiming(
            timing.BeginFrameTicks, timing.GeometryTicks, timing.LabelsTicks, timing.TerminalTicks,
            timing.TotalTicks, timing.GeometrySliceCount, timing.LabelPlacementCount,
            timing.IsComplete, timing.NoOp, timing.Fault,
            timing.GeometryTimingValid, timing.GeometryPrepareTicks, timing.GeometryDrawTicks,
            timing.GeometryCleanupTicks, timing.GeometryPrepareCount, timing.GeometryDrawCount,
            timing.GeometryCleanupCount) : null);
}

internal readonly record struct SampleRenderTiming(
    long? BeginFrameTicks, long? GeometryTicks, long? LabelsTicks, long? TerminalTicks,
    long TotalTicks, int GeometrySliceCount, int LabelPlacementCount,
    bool IsComplete, bool? NoOp, bool Fault,
    bool GeometryTimingValid = true,
    long? GeometryPrepareTicks = null, long? GeometryDrawTicks = null, long? GeometryCleanupTicks = null,
    int GeometryPrepareCount = 0, int GeometryDrawCount = 0, int GeometryCleanupCount = 0);

/// <summary>Read-only drain and sanitized ledger handle; the MapControl owns the collector.</summary>
internal sealed class SampleRawCaptureHandle
{
    private readonly R0CorrelationCollector _collector;

    internal SampleRawCaptureHandle(R0CorrelationCollector collector) =>
        _collector = collector ?? throw new ArgumentNullException(nameof(collector));

    internal Task ReaderCompletion => _collector.ReaderCompletion;

    internal SampleRawLedgerSnapshot Ledger
    {
        get
        {
            var value = _collector.Ledger;
            return new SampleRawLedgerSnapshot(
                value.DroppedEventCount,
                value.FirstDropReason?.ToString(),
                value.SinkFailureCount,
                ExceptionType(value.FirstSinkException),
                value.ProducerFailureCount,
                ExceptionType(value.FirstProducerException),
                ExceptionType(value.ReaderException),
                value.DrainTimedOut,
                value.RequestCorrelationLossCount);
        }
    }

    private static string? ExceptionType(Exception? exception) =>
        exception is null ? null : exception.GetType().FullName ?? exception.GetType().Name;
}

internal readonly record struct SampleRawLedgerSnapshot(
    long DroppedEventCount,
    string? FirstDropReason,
    long SinkFailureCount,
    string? FirstSinkExceptionType,
    long ProducerFailureCount,
    string? FirstProducerExceptionType,
    string? ReaderExceptionType,
    bool DrainTimedOut,
    long RequestCorrelationLossCount)
{
    internal bool IsValid => DroppedEventCount == 0
        && SinkFailureCount == 0
        && ProducerFailureCount == 0
        && ReaderExceptionType is null
        && !DrainTimedOut
        && RequestCorrelationLossCount == 0;
}
