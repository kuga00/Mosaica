using Mosaica.Control;
using Mosaica.Rendering.Skia;

namespace Mosaica.Hosting.Skia;

internal enum HeadlessCoreFrameReadiness
{
    FirstMatchingFrame = 0,
    CompleteVisibleTiles = 1,
}

internal sealed class HeadlessCoreRenderOptions
{
    internal HeadlessCoreRenderOptions(
        HeadlessCoreFrameReadiness readiness,
        TimeSpan timeout,
        HeadlessAttributionRenderPlan? attributionPlan = null)
    {
        Readiness = readiness;
        Timeout = timeout;
        AttributionPlan = attributionPlan;
    }

    internal HeadlessCoreFrameReadiness Readiness { get; }
    internal TimeSpan Timeout { get; }
    internal HeadlessAttributionRenderPlan? AttributionPlan { get; }
}

internal sealed class HeadlessCoreRenderResult
{
    internal HeadlessCoreRenderResult(
        ReadOnlySpan<byte> imageBytes,
        int width,
        int height,
        ulong revision,
        AttributionSnapshot attribution,
        bool isComplete,
        string? adjacentManifest = null)
    {
        ImageBytes = imageBytes.ToArray();
        Width = width;
        Height = height;
        Revision = revision;
        Attribution = attribution ?? throw new ArgumentNullException(nameof(attribution));
        IsComplete = isComplete;
        AdjacentManifest = adjacentManifest;
    }

    internal ReadOnlyMemory<byte> ImageBytes { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal ulong Revision { get; }
    internal AttributionSnapshot Attribution { get; }
    internal bool IsComplete { get; }
    internal string? AdjacentManifest { get; }
}

internal sealed class HeadlessCoreTestHooks
{
    internal SkiaRenderSurfaceDiagnostics? SurfaceDiagnostics { get; set; }
    internal Func<TimeSpan>? MonotonicNow { get; set; }
    internal Action<long>? AfterQueueAdmission { get; set; }
    internal Action<long>? AfterDeadlineTimerInstalledBeforeArm { get; set; }
    internal Action<long, string>? CallResourceCleanupObserved { get; set; }
    internal Action? AfterWorkerStoppedDuringDispose { get; set; }
    internal Action<long, int, int>? RequestAdmitted { get; set; }
    internal Action<long>? BeforeCallStart { get; set; }
    internal Action<long>? BeforeSessionCreate { get; set; }
    internal Action<long>? AfterSurfaceCreate { get; set; }
    internal Action<long>? BeforeSnapshot { get; set; }
    internal Action<long>? BeforeEncode { get; set; }
    internal Action<long>? BeforeEncodedDataCopy { get; set; }
    internal Func<long, MultiSourceMapFrame, bool>? FrameAdmission { get; set; }
    internal Func<long, MultiSourceMapFrame, (long Generation, long Submission)>? FrameIdentity { get; set; }
    internal Action<long, MultiSourceMapFrame>? FrameRejected { get; set; }
    internal bool SignalAfterRejectedFrame { get; set; }
    internal Action<long, MultiSourceMapFrame>? FrameAccepted { get; set; }
    internal Action<long>? BeforeSuccessReservation { get; set; }
    internal Action<long>? BeforeCompletionPublication { get; set; }
    internal Action<long, string>? CleanupObserved { get; set; }
    internal Action<long>? AfterOwnedCleanup { get; set; }
    internal Func<long, CancellationToken, ValueTask<HeadlessCoreRenderResult>>? ExecuteOverride { get; set; }
}
