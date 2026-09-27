using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mosaica.Hosting.Skia.Tests;

internal static class R0ProtocolSchema
{
    // Version 1 lacked request/event correlation and ordered source/visible-layer identities.
    // It is intentionally not upgraded implicitly because those values cannot be reconstructed.
    internal const int CurrentVersion = 2;
    internal const int MiB = 1024 * 1024;
}

internal sealed class R0ProtocolValidationException : FormatException
{
    internal R0ProtocolValidationException(string message) : base(message) { }
}

internal sealed record R0AssetIdentity(string LogicalId, long SizeBytes, string Sha256)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireLogicalId(LogicalId, nameof(LogicalId));
        if (SizeBytes < 0) throw new R0ProtocolValidationException("Asset size cannot be negative.");
        R0ProtocolValidation.RequireDigest(Sha256, nameof(Sha256));
    }
}

internal sealed record R0ViewportSpec(int Width, int Height, double DeviceScale)
{
    internal void Validate()
    {
        if (Width <= 0 || Height <= 0) throw new R0ProtocolValidationException("Viewport dimensions must be positive.");
        R0ProtocolValidation.RequireFinitePositive(DeviceScale, nameof(DeviceScale));
    }
}

internal sealed record R0CameraSpec(double Longitude, double Latitude, double Zoom, double Bearing, double Pitch)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireFinite(Longitude, nameof(Longitude));
        R0ProtocolValidation.RequireFinite(Latitude, nameof(Latitude));
        R0ProtocolValidation.RequireFinite(Zoom, nameof(Zoom));
        R0ProtocolValidation.RequireFinite(Bearing, nameof(Bearing));
        R0ProtocolValidation.RequireFinite(Pitch, nameof(Pitch));
    }
}

internal sealed record R0SourceIdentity(string SourceId, int MaxZoom)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireLogicalId(SourceId, nameof(SourceId));
        if (MaxZoom < 0) throw new R0ProtocolValidationException("Source maxzoom cannot be negative.");
    }
}

internal enum R0OverlayKind
{
    Unknown = 0,
    Marker = 1,
    Polyline = 2,
    Polygon = 3,
}

internal sealed record R0OverlayItem(string LogicalId, R0OverlayKind Kind, string ContentDigest)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireLogicalId(LogicalId, nameof(LogicalId));
        if (Kind == R0OverlayKind.Unknown) throw new R0ProtocolValidationException("Overlay kind is required.");
        R0ProtocolValidation.RequireDigest(ContentDigest, nameof(ContentDigest));
    }
}

internal sealed record R0OverlayWorkload(IReadOnlyList<R0OverlayItem> Items)
{
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Items);
        foreach (var item in Items) item.Validate();
        if (Items.Select(static item => item.LogicalId).Distinct(StringComparer.Ordinal).Count() != Items.Count)
            throw new R0ProtocolValidationException("Overlay logical ids must be unique.");
    }
}

internal sealed record R0ToolIdentity(string Version, string? Commit, string? ReferenceDigest)
{
    internal void Validate(string name)
    {
        R0ProtocolValidation.RequireText(Version, $"{name}.Version");
        if (Commit is not null) R0ProtocolValidation.RequireLogicalId(Commit, $"{name}.Commit");
        if (ReferenceDigest is not null) R0ProtocolValidation.RequireDigest(ReferenceDigest, $"{name}.ReferenceDigest");
    }
}

internal sealed record R0BrowserIdentity(string Name, string Version, string WebGlIdentity)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireText(Name, "Browser.Name");
        R0ProtocolValidation.RequireText(Version, "Browser.Version");
        R0ProtocolValidation.RequireText(WebGlIdentity, "Browser.WebGlIdentity");
    }
}

internal sealed record R0RuntimeIdentity(string Framework, string Sdk, string Architecture)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireText(Framework, "Runtime.Framework");
        R0ProtocolValidation.RequireText(Sdk, "Runtime.Sdk");
        R0ProtocolValidation.RequireText(Architecture, "Runtime.Architecture");
    }
}

internal sealed record R0MachineIdentity(
    string Os,
    string Cpu,
    string Ram,
    string Gpu,
    string Driver,
    string DisplayRefresh,
    string PowerMode)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireText(Os, "Machine.Os");
        R0ProtocolValidation.RequireText(Cpu, "Machine.Cpu");
        R0ProtocolValidation.RequireText(Ram, "Machine.Ram");
        R0ProtocolValidation.RequireText(Gpu, "Machine.Gpu");
        R0ProtocolValidation.RequireText(Driver, "Machine.Driver");
        R0ProtocolValidation.RequireText(DisplayRefresh, "Machine.DisplayRefresh");
        R0ProtocolValidation.RequireText(PowerMode, "Machine.PowerMode");
    }
}

internal sealed record R0RunManifest(
    int SchemaVersion,
    string RunId,
    IReadOnlyList<R0AssetIdentity> Assets,
    IReadOnlyList<R0SourceIdentity> OrderedSources,
    IReadOnlyList<string> OrderedStyleLayers,
    IReadOnlyList<string> VisibleStyleLayers,
    R0ViewportSpec Viewport,
    IReadOnlyList<R0CameraSpec> CameraTrace,
    int TraceSeed,
    R0OverlayWorkload Overlay,
    R0ToolIdentity Mosaica,
    R0ToolIdentity MapLibre,
    R0BrowserIdentity Browser,
    R0RuntimeIdentity Runtime,
    R0MachineIdentity Machine,
    DateTimeOffset CreatedAtUtc)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireSchema(SchemaVersion);
        R0ProtocolValidation.RequireLogicalId(RunId, nameof(RunId));
        ArgumentNullException.ThrowIfNull(Assets);
        if (Assets.Count == 0) throw new R0ProtocolValidationException("At least one asset is required.");
        foreach (var asset in Assets) asset.Validate();
        ArgumentNullException.ThrowIfNull(OrderedSources);
        if (OrderedSources.Count == 0) throw new R0ProtocolValidationException("At least one source is required.");
        foreach (var source in OrderedSources) source.Validate();
        if (OrderedSources.Select(static source => source.SourceId).Distinct(StringComparer.Ordinal).Count() != OrderedSources.Count)
            throw new R0ProtocolValidationException("Ordered source ids must be unique.");
        R0ProtocolValidation.ValidateOrderedNames(OrderedStyleLayers, nameof(OrderedStyleLayers));
        R0ProtocolValidation.ValidateOrderedSubset(VisibleStyleLayers, OrderedStyleLayers, nameof(VisibleStyleLayers));
        ArgumentNullException.ThrowIfNull(Viewport);
        Viewport.Validate();
        ArgumentNullException.ThrowIfNull(CameraTrace);
        if (CameraTrace.Count == 0) throw new R0ProtocolValidationException("Camera trace cannot be empty.");
        foreach (var camera in CameraTrace) camera.Validate();
        ArgumentNullException.ThrowIfNull(Overlay);
        Overlay.Validate();
        ArgumentNullException.ThrowIfNull(Mosaica);
        Mosaica.Validate(nameof(Mosaica));
        ArgumentNullException.ThrowIfNull(MapLibre);
        MapLibre.Validate(nameof(MapLibre));
        ArgumentNullException.ThrowIfNull(Browser);
        Browser.Validate();
        ArgumentNullException.ThrowIfNull(Runtime);
        Runtime.Validate();
        ArgumentNullException.ThrowIfNull(Machine);
        Machine.Validate();
        if (CreatedAtUtc.Offset != TimeSpan.Zero)
            throw new R0ProtocolValidationException("CreatedAtUtc must be UTC metadata.");
    }

    internal string ComputeDigest() => R0ProtocolJson.Digest(this);
}

internal enum R0ClockUnit
{
    Unknown = 0,
    StopwatchTicks = 1,
}

internal sealed record R0ClockOrigin(string MonotonicClockType, string ProcessId, string RunId)
{
    internal void Validate()
    {
        if (!string.Equals(MonotonicClockType, "System.Diagnostics.Stopwatch", StringComparison.Ordinal))
            throw new R0ProtocolValidationException("Clock origin must identify System.Diagnostics.Stopwatch.");
        R0ProtocolValidation.RequireText(ProcessId, nameof(ProcessId));
        R0ProtocolValidation.RequireLogicalId(RunId, nameof(RunId));
    }
}

internal enum R0ClockAcquisitionPoint
{
    Unknown = 0,
    InputIssued = 1,
    CameraCommitted = 2,
    SessionSubmitted = 3,
    FrameAcquired = 4,
    SkiaDrawStarted = 5,
    SkiaDrawCompleted = 6,
    AdapterAccepted = 7,
    CaptureFrameAcquired = 8,
    CaptureAnalysisCompleted = 9,
    InternalDisposition = 10,
    VisibilityDisposition = 11,
    AttemptValidity = 12,
    Generic = 13,
    EngineSettledAck = 14,
}

internal sealed record R0ClockPoint(
    string ClockDomainId,
    long Timestamp,
    long Frequency,
    R0ClockUnit Unit,
    R0ClockOrigin Origin,
    R0ClockAcquisitionPoint AcquisitionPoint)
{
    internal static R0ClockPoint FromStopwatch(
        string runId,
        R0ClockAcquisitionPoint acquisitionPoint,
        long? timestamp = null,
        string? processId = null)
    {
        R0ProtocolValidation.RequireLogicalId(runId, nameof(runId));
        var effectiveProcessId = processId
            ?? Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        var origin = new R0ClockOrigin("System.Diagnostics.Stopwatch", effectiveProcessId, runId);
        var domainId = $"stopwatch:{effectiveProcessId}";
        return new R0ClockPoint(
            domainId,
            timestamp ?? Stopwatch.GetTimestamp(),
            Stopwatch.Frequency,
            R0ClockUnit.StopwatchTicks,
            origin,
            acquisitionPoint);
    }

    internal void Validate()
    {
        R0ProtocolValidation.RequireLogicalId(ClockDomainId, nameof(ClockDomainId));
        if (Timestamp < 0) throw new R0ProtocolValidationException("Clock timestamp cannot be negative.");
        if (Frequency <= 0) throw new R0ProtocolValidationException("Clock frequency must be positive.");
        if (Unit != R0ClockUnit.StopwatchTicks)
            throw new R0ProtocolValidationException("Clock unit must be StopwatchTicks.");
        ArgumentNullException.ThrowIfNull(Origin);
        Origin.Validate();
        if (!string.Equals(ClockDomainId, $"stopwatch:{Origin.ProcessId}", StringComparison.Ordinal))
            throw new R0ProtocolValidationException("Clock domain must identify the Stopwatch process origin.");
        if (!Enum.IsDefined(AcquisitionPoint) || AcquisitionPoint == R0ClockAcquisitionPoint.Unknown)
            throw new R0ProtocolValidationException("Clock acquisition point is required.");
    }

    internal static double ElapsedMilliseconds(R0ClockPoint start, R0ClockPoint end)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);
        start.Validate();
        end.Validate();
        if (!string.Equals(start.ClockDomainId, end.ClockDomainId, StringComparison.Ordinal)
            || start.Frequency != end.Frequency
            || start.Unit != end.Unit
            || start.Origin != end.Origin)
        {
            throw new R0ProtocolValidationException(
                "Clock points from different domains, origins, frequencies, or units cannot be subtracted.");
        }
        if (end.Timestamp < start.Timestamp)
            throw new R0ProtocolValidationException("Monotonic clock points cannot be reversed.");
        return (end.Timestamp - start.Timestamp) * 1_000d / start.Frequency;
    }
}

internal enum R0EventKind
{
    Unknown = 0,
    InputIssued = 1,
    CameraCommitted = 2,
    SessionSubmitted = 3,
    FrameAcquired = 4,
    SkiaDrawStarted = 5,
    SkiaDrawCompleted = 6,
    AdapterAccepted = 7,
    ExternalVisible = 8,
    InternalDisposition = 9,
    VisibilityDisposition = 10,
    AttemptValidity = 11,
    CaptureAnalysisCompleted = 12,
}

internal sealed record R0ClockEvent(
    int SchemaVersion,
    string RunId,
    string RequestId,
    R0EventKind Kind,
    R0ClockPoint Clock,
    string? ObservedCameraChecksum = null,
    long? ObservedGeneration = null,
    long? ObservedSubmissionRevision = null,
    long? ObservedPresentationRevision = null)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireSchema(SchemaVersion);
        R0ProtocolValidation.RequireLogicalId(RunId, nameof(RunId));
        R0ProtocolValidation.RequireLogicalId(RequestId, nameof(RequestId));
        if (!Enum.IsDefined(Kind) || Kind == R0EventKind.Unknown)
            throw new R0ProtocolValidationException("Event kind is required.");
        ArgumentNullException.ThrowIfNull(Clock);
        Clock.Validate();
        if (!string.Equals(Clock.Origin.RunId, RunId, StringComparison.Ordinal))
            throw new R0ProtocolValidationException("Clock origin run id must match the event run id.");
        var expectedPoint = Kind switch
        {
            R0EventKind.InputIssued => R0ClockAcquisitionPoint.InputIssued,
            R0EventKind.CameraCommitted => R0ClockAcquisitionPoint.CameraCommitted,
            R0EventKind.SessionSubmitted => R0ClockAcquisitionPoint.SessionSubmitted,
            R0EventKind.FrameAcquired => R0ClockAcquisitionPoint.FrameAcquired,
            R0EventKind.SkiaDrawStarted => R0ClockAcquisitionPoint.SkiaDrawStarted,
            R0EventKind.SkiaDrawCompleted => R0ClockAcquisitionPoint.SkiaDrawCompleted,
            R0EventKind.AdapterAccepted => R0ClockAcquisitionPoint.AdapterAccepted,
            R0EventKind.ExternalVisible => R0ClockAcquisitionPoint.CaptureFrameAcquired,
            R0EventKind.CaptureAnalysisCompleted => R0ClockAcquisitionPoint.CaptureAnalysisCompleted,
            R0EventKind.InternalDisposition => R0ClockAcquisitionPoint.InternalDisposition,
            R0EventKind.VisibilityDisposition => R0ClockAcquisitionPoint.VisibilityDisposition,
            R0EventKind.AttemptValidity => R0ClockAcquisitionPoint.AttemptValidity,
            _ => throw new R0ProtocolValidationException("Event kind is unknown."),
        };
        if (Clock.AcquisitionPoint != expectedPoint)
        {
            throw new R0ProtocolValidationException(
                "Event timestamp must be sampled at its declared acquisition boundary.");
        }
        ValidateCorrelationFields();
    }

    private void ValidateCorrelationFields()
    {
        var (camera, generation, submission, presentation) = Kind switch
        {
            R0EventKind.InputIssued or R0EventKind.CameraCommitted => (true, false, false, false),
            R0EventKind.SessionSubmitted or R0EventKind.FrameAcquired => (true, true, true, false),
            R0EventKind.SkiaDrawStarted or R0EventKind.SkiaDrawCompleted
                or R0EventKind.AdapterAccepted or R0EventKind.ExternalVisible
                or R0EventKind.CaptureAnalysisCompleted => (true, true, true, true),
            R0EventKind.InternalDisposition or R0EventKind.VisibilityDisposition
                or R0EventKind.AttemptValidity => (false, false, false, false),
            _ => throw new R0ProtocolValidationException("Event correlation shape is unknown."),
        };

        if (camera != (ObservedCameraChecksum is not null)
            || generation != ObservedGeneration.HasValue
            || submission != ObservedSubmissionRevision.HasValue
            || presentation != ObservedPresentationRevision.HasValue)
            throw new R0ProtocolValidationException("Event correlation fields do not match the event kind.");
        if (ObservedCameraChecksum is not null)
            R0ProtocolValidation.RequireDigest(ObservedCameraChecksum, nameof(ObservedCameraChecksum));
        ValidateRevision(ObservedGeneration, nameof(ObservedGeneration));
        ValidateRevision(ObservedSubmissionRevision, nameof(ObservedSubmissionRevision));
        ValidateRevision(ObservedPresentationRevision, nameof(ObservedPresentationRevision));
    }

    private static void ValidateRevision(long? value, string name)
    {
        if (value < 0) throw new R0ProtocolValidationException($"{name} cannot be negative.");
    }
}

internal enum R0InternalDispositionKind
{
    Unknown = 0,
    Accepted = 1,
    CoalescedInto = 2,
    Dropped = 3,
    Failed = 4,
}

internal sealed record R0InternalDisposition(
    R0InternalDispositionKind Kind,
    string? TargetRequestId,
    string? Reason)
{
    internal const string EngineFailureReason = "EngineFailure";
    internal const string MeasurementDeadlineBeforeAcceptReason = "MeasurementDeadlineBeforeAccept";
    internal const string RunAbortedBeforeAcceptReason = "RunAbortedBeforeAccept";

    internal static R0InternalDisposition Accepted() => new(R0InternalDispositionKind.Accepted, null, null);
    internal static R0InternalDisposition CoalescedInto(string target) => new(R0InternalDispositionKind.CoalescedInto, target, null);
    internal static R0InternalDisposition Dropped(string reason) => new(R0InternalDispositionKind.Dropped, null, reason);
    internal static R0InternalDisposition Failed(string reason) => new(R0InternalDispositionKind.Failed, null, reason);
    internal static R0InternalDisposition EngineFailure() => Failed(EngineFailureReason);
    internal static R0InternalDisposition MeasurementDeadlineBeforeAccept() =>
        Failed(MeasurementDeadlineBeforeAcceptReason);
    internal static R0InternalDisposition RunAbortedBeforeAccept() => Failed(RunAbortedBeforeAcceptReason);
}

internal enum R0VisibilityDispositionKind
{
    Unknown = 0,
    Visible = 1,
    NotVisible = 2,
    TimedOut = 3,
    Aborted = 4,
}

internal sealed record R0VisibilityDisposition(R0VisibilityDispositionKind Kind, string? Reason)
{
    internal static R0VisibilityDisposition Visible() => new(R0VisibilityDispositionKind.Visible, null);
    internal static R0VisibilityDisposition NotVisible(string reason = "not visible") => new(R0VisibilityDispositionKind.NotVisible, reason);
    internal static R0VisibilityDisposition TimedOut(string reason = "timed out") => new(R0VisibilityDispositionKind.TimedOut, reason);
    internal static R0VisibilityDisposition Aborted(string reason = "aborted") => new(R0VisibilityDispositionKind.Aborted, reason);
}

internal enum R0AttemptValidityKind
{
    Unknown = 0,
    Valid = 1,
    Invalid = 2,
}

internal sealed record R0AttemptValidity(R0AttemptValidityKind Kind, string? Reason)
{
    internal static R0AttemptValidity Valid() => new(R0AttemptValidityKind.Valid, null);
    internal static R0AttemptValidity Invalid(string reason) => new(R0AttemptValidityKind.Invalid, reason);

    internal void Validate()
    {
        if (!Enum.IsDefined(Kind) || Kind == R0AttemptValidityKind.Unknown)
            throw new R0ProtocolValidationException("Attempt validity must be a known value.");
        if (Kind == R0AttemptValidityKind.Invalid && string.IsNullOrWhiteSpace(Reason))
            throw new R0ProtocolValidationException("Invalid attempt requires a reason.");
        if (Kind == R0AttemptValidityKind.Valid && Reason is not null)
            throw new R0ProtocolValidationException("Valid attempt cannot carry an invalid reason.");
    }
}

internal sealed record R0RequestRecord(
    int SchemaVersion,
    string RunId,
    string RequestId,
    long Sequence,
    R0InternalDisposition InternalDisposition,
    R0VisibilityDisposition VisibilityDisposition,
    string ExpectedCameraChecksum,
    long? ExpectedGeneration,
    long? ExpectedSubmissionRevision,
    long? ExpectedPresentationRevision)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireSchema(SchemaVersion);
        R0ProtocolValidation.RequireLogicalId(RunId, nameof(RunId));
        R0ProtocolValidation.RequireLogicalId(RequestId, nameof(RequestId));
        if (Sequence <= 0) throw new R0ProtocolValidationException("Request sequence must be positive.");
        R0ProtocolValidation.RequireDigest(ExpectedCameraChecksum, nameof(ExpectedCameraChecksum));
        if (ExpectedGeneration.HasValue != ExpectedSubmissionRevision.HasValue
            || ExpectedPresentationRevision.HasValue && !ExpectedSubmissionRevision.HasValue)
            throw new R0ProtocolValidationException("Request revisions require a complete generation/submission/presentation prefix.");
        ValidateRevision(ExpectedGeneration, nameof(ExpectedGeneration));
        ValidateRevision(ExpectedSubmissionRevision, nameof(ExpectedSubmissionRevision));
        ValidateRevision(ExpectedPresentationRevision, nameof(ExpectedPresentationRevision));
        if (VisibilityDisposition?.Kind == R0VisibilityDispositionKind.Visible
            && (!ExpectedGeneration.HasValue || !ExpectedSubmissionRevision.HasValue || !ExpectedPresentationRevision.HasValue))
            throw new R0ProtocolValidationException("Visible requests require generation and submission/presentation revisions.");
    }

    private static void ValidateRevision(long? value, string name)
    {
        if (value < 0) throw new R0ProtocolValidationException($"{name} cannot be negative.");
    }
}

internal sealed record R0AttemptRecord(
    int SchemaVersion,
    string RunId,
    string AttemptId,
    R0AttemptValidity Validity);

internal sealed record R0CorrelationBatch(
    int SchemaVersion,
    string RunId,
    IReadOnlyList<R0RequestRecord> Requests,
    IReadOnlyList<R0AttemptRecord> Attempts,
    IReadOnlyList<R0ClockEvent> ClockEvents)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireSchema(SchemaVersion);
        R0ProtocolValidation.RequireLogicalId(RunId, nameof(RunId));
        ArgumentNullException.ThrowIfNull(Requests);
        ArgumentNullException.ThrowIfNull(Attempts);
        ArgumentNullException.ThrowIfNull(ClockEvents);
        if (Requests.Count == 0) throw new R0ProtocolValidationException("Correlation batch requires a request.");
        if (Attempts.Count == 0) throw new R0ProtocolValidationException("Correlation batch requires an attempt validity record.");
        var byId = new Dictionary<string, R0RequestRecord>(StringComparer.Ordinal);
        foreach (var request in Requests)
        {
            ArgumentNullException.ThrowIfNull(request);
            request.Validate();
            if (!string.Equals(request.RunId, RunId, StringComparison.Ordinal))
                throw new R0ProtocolValidationException("Request belongs to a different run.");
            if (request.InternalDisposition is null || request.VisibilityDisposition is null)
                throw new R0ProtocolValidationException("Each request must have exactly one internal and visibility disposition.");
            if (!Enum.IsDefined(request.InternalDisposition.Kind)
                || request.InternalDisposition.Kind == R0InternalDispositionKind.Unknown)
                throw new R0ProtocolValidationException("Internal disposition is required.");
            if (!byId.TryAdd(request.RequestId, request))
                throw new R0ProtocolValidationException("Request id must be unique.");
            ValidateReason(request.InternalDisposition);
            ValidateVisibility(request.VisibilityDisposition);
        }

        if (Requests.Select(static request => request.Sequence).Distinct().Count() != Requests.Count)
            throw new R0ProtocolValidationException("Request sequences must be unique.");

        ValidateClockEvents(byId);

        foreach (var request in Requests)
        {
            var disposition = request.InternalDisposition;
            switch (disposition.Kind)
            {
                case R0InternalDispositionKind.CoalescedInto:
                    if (string.IsNullOrWhiteSpace(disposition.TargetRequestId)
                        || !byId.TryGetValue(disposition.TargetRequestId, out var target)
                        || target.Sequence <= request.Sequence)
                        throw new R0ProtocolValidationException("CoalescedInto must target a newer request in the same run.");
                    ValidateCoalesceChain(request, byId);
                    break;
                case R0InternalDispositionKind.Accepted:
                case R0InternalDispositionKind.Dropped:
                case R0InternalDispositionKind.Failed:
                    if (disposition.TargetRequestId is not null)
                        throw new R0ProtocolValidationException("Only CoalescedInto may carry a target request id.");
                    break;
                default:
                    throw new R0ProtocolValidationException("Internal disposition is required.");
            }

            var visibility = request.VisibilityDisposition.Kind;
            switch (request.InternalDisposition.Kind)
            {
                case R0InternalDispositionKind.Accepted:
                    if (visibility == R0VisibilityDispositionKind.NotVisible)
                        throw new R0ProtocolValidationException("Accepted requests need Visible, TimedOut, or Aborted visibility.");
                    break;
                case R0InternalDispositionKind.CoalescedInto:
                case R0InternalDispositionKind.Dropped:
                    if (visibility != R0VisibilityDispositionKind.NotVisible)
                        throw new R0ProtocolValidationException("Coalesced and Dropped requests must be NotVisible.");
                    break;
                case R0InternalDispositionKind.Failed:
                    var expectedFailureVisibility = request.InternalDisposition.Reason switch
                    {
                        R0InternalDisposition.EngineFailureReason => R0VisibilityDispositionKind.NotVisible,
                        R0InternalDisposition.MeasurementDeadlineBeforeAcceptReason => R0VisibilityDispositionKind.TimedOut,
                        R0InternalDisposition.RunAbortedBeforeAcceptReason => R0VisibilityDispositionKind.Aborted,
                        _ => throw new R0ProtocolValidationException("Failed request reason is not a recognized terminal cause."),
                    };
                    if (visibility != expectedFailureVisibility)
                        throw new R0ProtocolValidationException("Failed request visibility must match its terminal cause.");
                    break;
            }
        }

        var attemptIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attempt in Attempts)
        {
            R0ProtocolValidation.RequireSchema(attempt.SchemaVersion);
            if (!string.Equals(attempt.RunId, RunId, StringComparison.Ordinal))
                throw new R0ProtocolValidationException("Attempt belongs to a different run.");
            R0ProtocolValidation.RequireLogicalId(attempt.AttemptId, nameof(attempt.AttemptId));
            if (!attemptIds.Add(attempt.AttemptId)) throw new R0ProtocolValidationException("Attempt id is duplicated.");
            ArgumentNullException.ThrowIfNull(attempt.Validity);
            attempt.Validity.Validate();
        }
    }

    private void ValidateClockEvents(IReadOnlyDictionary<string, R0RequestRecord> requestsById)
    {
        foreach (var clockEvent in ClockEvents)
        {
            ArgumentNullException.ThrowIfNull(clockEvent);
            clockEvent.Validate();
            if (!string.Equals(clockEvent.RunId, RunId, StringComparison.Ordinal)
                || !requestsById.TryGetValue(clockEvent.RequestId, out var request))
                throw new R0ProtocolValidationException("Clock event must identify a request in the same run.");

            if (clockEvent.ObservedCameraChecksum is not null)
                RequireExpectedDigest(request.ExpectedCameraChecksum, clockEvent.ObservedCameraChecksum, "CameraChecksum");
            if (clockEvent.ObservedGeneration.HasValue)
                RequireExpectedRevision(request.ExpectedGeneration, clockEvent.ObservedGeneration, "Generation");
            if (clockEvent.ObservedSubmissionRevision.HasValue)
                RequireExpectedRevision(request.ExpectedSubmissionRevision, clockEvent.ObservedSubmissionRevision, "SubmissionRevision");
            if (clockEvent.ObservedPresentationRevision.HasValue)
                RequireExpectedRevision(request.ExpectedPresentationRevision, clockEvent.ObservedPresentationRevision, "PresentationRevision");
        }

        foreach (var request in Requests)
        {
            var requestEvents = ClockEvents.Where(clockEvent => clockEvent.RequestId == request.RequestId).ToArray();
            RequireConsistent(requestEvents.Select(static item => item.ObservedCameraChecksum), "camera checksum");
            RequireConsistent(requestEvents.Select(static item => item.ObservedGeneration), "generation");
            RequireConsistent(requestEvents.Select(static item => item.ObservedSubmissionRevision), "submission revision");
            RequireConsistent(requestEvents.Select(static item => item.ObservedPresentationRevision), "presentation revision");

            var externalVisibleEvents = requestEvents.Where(static item => item.Kind == R0EventKind.ExternalVisible).ToArray();
            if (request.VisibilityDisposition.Kind == R0VisibilityDispositionKind.Visible && externalVisibleEvents.Length != 1)
                throw new R0ProtocolValidationException("Visible requests require exactly one ExternalVisible event.");
            if (request.VisibilityDisposition.Kind != R0VisibilityDispositionKind.Visible && externalVisibleEvents.Length != 0)
                throw new R0ProtocolValidationException("Only Visible requests may have an ExternalVisible event.");
        }

        static void RequireExpectedRevision(long? expected, long? observed, string name)
        {
            if (expected.HasValue && expected != observed)
                throw new R0ProtocolValidationException($"Observed {name} does not match the request expectation.");
        }

        static void RequireExpectedDigest(string expected, string? observed, string name)
        {
            if (!string.Equals(expected, observed, StringComparison.Ordinal))
                throw new R0ProtocolValidationException($"Observed {name} does not match the request expectation.");
        }

        static void RequireConsistent<T>(IEnumerable<T?> values, string name)
        {
            var present = values.Where(static value => value is not null).ToArray();
            if (present.Length > 1 && present.Skip(1).Any(value => !EqualityComparer<T?>.Default.Equals(value, present[0])))
                throw new R0ProtocolValidationException($"Observed {name} changed within one request chain.");
        }
    }

    private static void ValidateCoalesceChain(
        R0RequestRecord source,
        IReadOnlyDictionary<string, R0RequestRecord> byId)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { source.RequestId };
        var current = source;
        while (current.InternalDisposition.Kind == R0InternalDispositionKind.CoalescedInto)
        {
            var targetId = current.InternalDisposition.TargetRequestId!;
            if (!seen.Add(targetId)) throw new R0ProtocolValidationException("CoalescedInto chain contains a cycle.");
            if (!byId.TryGetValue(targetId, out var next))
                throw new R0ProtocolValidationException("CoalescedInto chain contains an orphan target.");
            current = next;
        }

        if (current.InternalDisposition.Kind is not (R0InternalDispositionKind.Accepted
            or R0InternalDispositionKind.Failed or R0InternalDispositionKind.Dropped))
            throw new R0ProtocolValidationException("CoalescedInto chain must terminate at Accepted, Failed, or Dropped.");
    }

    private static void ValidateReason(R0InternalDisposition disposition)
    {
        if (disposition.Kind is R0InternalDispositionKind.Dropped or R0InternalDispositionKind.Failed)
        {
            if (string.IsNullOrWhiteSpace(disposition.Reason))
                throw new R0ProtocolValidationException("Dropped or Failed requires a reason.");
            if (disposition.Kind == R0InternalDispositionKind.Failed
                && disposition.Reason is not (R0InternalDisposition.EngineFailureReason
                    or R0InternalDisposition.MeasurementDeadlineBeforeAcceptReason
                    or R0InternalDisposition.RunAbortedBeforeAcceptReason))
                throw new R0ProtocolValidationException("Failed request reason is not a recognized terminal cause.");
        }
        else if (disposition.Reason is not null)
            throw new R0ProtocolValidationException("Accepted or CoalescedInto cannot carry a reason.");
    }

    private static void ValidateVisibility(R0VisibilityDisposition disposition)
    {
        if (!Enum.IsDefined(disposition.Kind) || disposition.Kind == R0VisibilityDispositionKind.Unknown)
            throw new R0ProtocolValidationException("Visibility disposition is required.");
        if (disposition.Kind == R0VisibilityDispositionKind.Visible && disposition.Reason is not null)
            throw new R0ProtocolValidationException("Visible cannot carry a reason.");
        if (disposition.Kind != R0VisibilityDispositionKind.Visible && string.IsNullOrWhiteSpace(disposition.Reason))
            throw new R0ProtocolValidationException("Non-visible disposition requires a reason.");
    }
}

internal static class R0CorrelationValidator
{
    internal static void Validate(R0CorrelationBatch batch) => batch.Validate();
}

internal sealed record R0Workload(
    string AssetDigest,
    string WorkloadDigest,
    IReadOnlyList<R0SourceIdentity> OrderedSources,
    IReadOnlyList<string> OrderedStyleLayers,
    IReadOnlyList<string> VisibleStyleLayers,
    R0ViewportSpec Viewport,
    IReadOnlyList<R0CameraSpec> CameraTrace,
    int TraceSeed,
    R0OverlayWorkload Overlay)
{
        internal static R0Workload FromManifest(R0RunManifest manifest)
    {
        manifest.Validate();
        var assetDigest = R0ProtocolJson.Digest(manifest.Assets);
        var workloadDigest = R0ProtocolJson.Digest(new R0WorkloadDigest(
            manifest.Assets,
            manifest.OrderedSources,
            manifest.OrderedStyleLayers,
            manifest.VisibleStyleLayers,
            manifest.Viewport,
            manifest.CameraTrace,
            manifest.TraceSeed,
            manifest.Overlay));
        return new R0Workload(
            assetDigest,
            workloadDigest,
            manifest.OrderedSources.ToArray(),
            manifest.OrderedStyleLayers.ToArray(),
            manifest.VisibleStyleLayers.ToArray(),
            manifest.Viewport,
            manifest.CameraTrace.ToArray(),
            manifest.TraceSeed,
            new R0OverlayWorkload(manifest.Overlay.Items.ToArray()));
    }
}

internal sealed record R0WorkloadDigest(
    IReadOnlyList<R0AssetIdentity> Assets,
    IReadOnlyList<R0SourceIdentity> OrderedSources,
    IReadOnlyList<string> OrderedStyleLayers,
    IReadOnlyList<string> VisibleStyleLayers,
    R0ViewportSpec Viewport,
    IReadOnlyList<R0CameraSpec> CameraTrace,
    int TraceSeed,
    R0OverlayWorkload Overlay);

internal sealed record R0WorkloadComparison(bool IsEqual, string? Difference)
{
    internal static R0WorkloadComparison Equal() => new(true, null);
    internal static R0WorkloadComparison Different(string difference) => new(false, difference);
}

internal static class R0WorkloadComparer
{
    internal static R0WorkloadComparison Compare(R0Workload left, R0Workload right)
    {
        if (!string.Equals(left.AssetDigest, right.AssetDigest, StringComparison.Ordinal)) return R0WorkloadComparison.Different("asset digest");
        if (!string.Equals(left.WorkloadDigest, right.WorkloadDigest, StringComparison.Ordinal)) return R0WorkloadComparison.Different("workload digest");
        if (!R0Protocol.SequenceEqual(left.OrderedSources, right.OrderedSources)) return R0WorkloadComparison.Different("ordered sources");
        if (!R0Protocol.SequenceEqual(left.OrderedStyleLayers, right.OrderedStyleLayers)) return R0WorkloadComparison.Different("ordered style layers");
        if (!R0Protocol.SequenceEqual(left.VisibleStyleLayers, right.VisibleStyleLayers)) return R0WorkloadComparison.Different("visible style layers");
        if (left.Viewport != right.Viewport) return R0WorkloadComparison.Different("viewport or scale");
        if (!R0Protocol.SequenceEqual(left.CameraTrace, right.CameraTrace)) return R0WorkloadComparison.Different("camera trace");
        if (left.TraceSeed != right.TraceSeed) return R0WorkloadComparison.Different("trace seed");
        if (!R0Protocol.SequenceEqual(left.Overlay.Items, right.Overlay.Items)) return R0WorkloadComparison.Different("overlay");
        return R0WorkloadComparison.Equal();
    }
}

internal sealed record R0TileRevision(string TileId, long Revision)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireLogicalId(TileId, nameof(TileId));
        if (Revision < 0) throw new R0ProtocolValidationException("Tile revision cannot be negative.");
    }
}

internal sealed record R0StableContentIdentity(
    string CameraChecksum,
    R0ViewportSpec Viewport,
    string SourceStyleRuntimeDigest,
    IReadOnlyList<R0TileRevision> OrderedTileRevisions,
    string LabelPlanDigest,
    string OverlayDigest)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireDigest(CameraChecksum, nameof(CameraChecksum));
        ArgumentNullException.ThrowIfNull(Viewport);
        Viewport.Validate();
        R0ProtocolValidation.RequireDigest(SourceStyleRuntimeDigest, nameof(SourceStyleRuntimeDigest));
        ArgumentNullException.ThrowIfNull(OrderedTileRevisions);
        foreach (var tile in OrderedTileRevisions) tile.Validate();
        R0ProtocolValidation.RequireDigest(LabelPlanDigest, nameof(LabelPlanDigest));
        R0ProtocolValidation.RequireDigest(OverlayDigest, nameof(OverlayDigest));
    }

    internal bool ContentEquals(R0StableContentIdentity other) =>
        string.Equals(CameraChecksum, other.CameraChecksum, StringComparison.Ordinal)
        && Viewport == other.Viewport
        && string.Equals(SourceStyleRuntimeDigest, other.SourceStyleRuntimeDigest, StringComparison.Ordinal)
        && R0Protocol.SequenceEqual(OrderedTileRevisions, other.OrderedTileRevisions)
        && string.Equals(LabelPlanDigest, other.LabelPlanDigest, StringComparison.Ordinal)
        && string.Equals(OverlayDigest, other.OverlayDigest, StringComparison.Ordinal);
}

internal sealed record R0DrawObservation(
    string RunId,
    long PresentationRevision,
    R0StableContentIdentity ContentIdentity,
    int SchemaVersion = R0ProtocolSchema.CurrentVersion)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireSchema(SchemaVersion);
        R0ProtocolValidation.RequireLogicalId(RunId, nameof(RunId));
        if (PresentationRevision < 0) throw new R0ProtocolValidationException("Presentation revision cannot be negative.");
        ArgumentNullException.ThrowIfNull(ContentIdentity);
        ContentIdentity.Validate();
    }
}

internal enum R0DrawClassification
{
    Duplicate = 1,
    DistinctContent = 2,
}

internal static class R0DuplicateClassifier
{
    internal static R0DrawClassification Classify(R0DrawObservation first, R0DrawObservation second)
    {
        first.Validate();
        second.Validate();
        return string.Equals(first.RunId, second.RunId, StringComparison.Ordinal)
            && first.ContentIdentity.ContentEquals(second.ContentIdentity)
            ? R0DrawClassification.Duplicate
            : R0DrawClassification.DistinctContent;
    }
}

internal enum R0WorkloadCase
{
    FreshProcess = 1,
    Cold = 2,
    Warm = 3,
    Latency = 4,
    ThroughputPan = 5,
    ThroughputZoom = 6,
    ThroughputPanZoom = 7,
    Overlay = 8,
}

internal enum R0PairOrder
{
    Unknown = 0,
    MosaicaThenMapLibre = 1,
    MapLibreThenMosaica = 2,
}

internal sealed record R0ImplementationRun(
    string RunId,
    string AttemptId,
    string WorkloadDigest,
    R0AttemptValidity Validity,
    IReadOnlyList<double> InputToVisibleMilliseconds,
    IReadOnlyList<double> VisibleGapMilliseconds,
    IReadOnlyList<double> CadenceFps,
    R0CorrelationBatch? Correlation = null)
{
    internal IReadOnlyList<R0PerformanceFailure> PerformanceFailures =>
        Correlation?.Requests.Where(R0PerformanceFailure.IsPerformanceFailure)
            .Select(R0PerformanceFailure.From).ToArray() ?? [];

    internal void Validate(R0WorkloadCase workload)
    {
        R0ProtocolValidation.RequireLogicalId(RunId, nameof(RunId));
        R0ProtocolValidation.RequireLogicalId(AttemptId, nameof(AttemptId));
        R0ProtocolValidation.RequireDigest(WorkloadDigest, nameof(WorkloadDigest));
        ArgumentNullException.ThrowIfNull(Validity);
        Validity.Validate();
        ValidateMeasurements(InputToVisibleMilliseconds, nameof(InputToVisibleMilliseconds));
        ValidateMeasurements(VisibleGapMilliseconds, nameof(VisibleGapMilliseconds));
        ValidateMeasurements(CadenceFps, nameof(CadenceFps));
        if (Correlation is not null)
        {
            Correlation.Validate();
            if (!string.Equals(Correlation.RunId, RunId, StringComparison.Ordinal)
                || Correlation.Attempts.Count != 1
                || Correlation.Attempts[0].AttemptId != AttemptId
                || Correlation.Attempts[0].Validity != Validity)
                throw new R0ProtocolValidationException("Run correlation must carry exactly its matching attempt validity.");
            var visibleCount = Correlation.Requests.Count(static request =>
                request.InternalDisposition.Kind == R0InternalDispositionKind.Accepted
                && request.VisibilityDisposition.Kind == R0VisibilityDispositionKind.Visible);
            if (InputToVisibleMilliseconds.Count != visibleCount)
                throw new R0ProtocolValidationException("Latency samples must correspond exactly to recorded Visible terminals.");
        }
        if (Validity.Kind == R0AttemptValidityKind.Valid)
        {
            if (workload == R0WorkloadCase.Latency && InputToVisibleMilliseconds.Count > 60)
                throw new R0ProtocolValidationException("Latency runs cannot contain more than 60 input-to-visible samples.");
            if (workload == R0WorkloadCase.Latency && InputToVisibleMilliseconds.Count != 60
                && !HasCorrelatedPerformanceFailure())
                throw new R0ProtocolValidationException("Valid latency runs require exactly 60 input-to-visible samples.");
            if (workload is (R0WorkloadCase.FreshProcess or R0WorkloadCase.Cold or R0WorkloadCase.Warm or R0WorkloadCase.Overlay)
                && InputToVisibleMilliseconds.Count > 1)
                throw new R0ProtocolValidationException("Single first-visible workloads cannot contain multiple visible samples.");
            if (workload is (R0WorkloadCase.FreshProcess or R0WorkloadCase.Cold or R0WorkloadCase.Warm or R0WorkloadCase.Overlay)
                && InputToVisibleMilliseconds.Count == 0 && !HasCorrelatedPerformanceFailure())
                throw new R0ProtocolValidationException("Valid single first-visible workloads require exactly one latency sample per implementation.");
            if (workload is (R0WorkloadCase.ThroughputPan or R0WorkloadCase.ThroughputZoom or R0WorkloadCase.ThroughputPanZoom)
                && ((InputToVisibleMilliseconds.Count == 0 && !HasCorrelatedPerformanceFailure())
                    || VisibleGapMilliseconds.Count == 0 || CadenceFps.Count == 0))
            {
                throw new R0ProtocolValidationException("Valid throughput runs require input samples unless correlated performance failures explain zero visibility, plus gap and cadence samples.");
            }
        }
    }

    private bool HasCorrelatedPerformanceFailure() => PerformanceFailures.Count > 0;

    private static void ValidateMeasurements(IReadOnlyList<double> values, string name)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var value in values) R0ProtocolValidation.RequireFiniteNonNegative(value, name);
    }
}

internal sealed record R0RawMeasurement(
    string PairId,
    int PairOrdinal,
    R0WorkloadCase Workload,
    R0PairOrder Order,
    R0ImplementationRun Mosaica,
    R0ImplementationRun MapLibre,
    double DurationSeconds,
    int AttemptOrdinal = 1,
    int SchemaVersion = R0ProtocolSchema.CurrentVersion)
{
    internal void Validate() => ValidateCore(null);

    internal void Validate(string expectedWorkloadDigest) => ValidateCore(expectedWorkloadDigest);

    private void ValidateCore(string? expectedWorkloadDigest)
    {
        R0ProtocolValidation.RequireSchema(SchemaVersion);
        R0ProtocolValidation.RequireLogicalId(PairId, nameof(PairId));
        if (PairOrdinal is < 1 or > 3) throw new R0ProtocolValidationException("Logical pair ordinal must be 1, 2, or 3.");
        if (AttemptOrdinal is < 1 or > 3) throw new R0ProtocolValidationException("Attempt ordinal must be 1, 2, or 3 (at most two retries).");
        if (!Enum.IsDefined(Workload)) throw new R0ProtocolValidationException("Unknown workload case.");
        var expectedOrder = PairOrdinal == 2 ? R0PairOrder.MapLibreThenMosaica : R0PairOrder.MosaicaThenMapLibre;
        if (Order != expectedOrder) throw new R0ProtocolValidationException("Pairs must follow AB/BA/AB order.");
        R0ProtocolValidation.RequireFiniteNonNegative(DurationSeconds, nameof(DurationSeconds));
        ArgumentNullException.ThrowIfNull(Mosaica);
        ArgumentNullException.ThrowIfNull(MapLibre);
        Mosaica.Validate(Workload);
        MapLibre.Validate(Workload);
        if (!string.Equals(Mosaica.WorkloadDigest, MapLibre.WorkloadDigest, StringComparison.Ordinal))
            throw new R0ProtocolValidationException("Both implementation runs in a pair must use the same workload digest.");
        if (expectedWorkloadDigest is not null)
        {
            R0ProtocolValidation.RequireDigest(expectedWorkloadDigest, nameof(expectedWorkloadDigest));
            if (!string.Equals(Mosaica.WorkloadDigest, expectedWorkloadDigest, StringComparison.Ordinal))
                throw new R0ProtocolValidationException("Implementation runs must match the externally expected workload digest.");
        }
        if (string.Equals(Mosaica.RunId, MapLibre.RunId, StringComparison.Ordinal)
            || string.Equals(Mosaica.AttemptId, MapLibre.AttemptId, StringComparison.Ordinal))
            throw new R0ProtocolValidationException("Paired implementations require distinct run and attempt identities.");
        if (Workload is R0WorkloadCase.ThroughputPan or R0WorkloadCase.ThroughputZoom or R0WorkloadCase.ThroughputPanZoom)
        {
            if (DurationSeconds != 10) throw new R0ProtocolValidationException("Throughput cases must be independent 10-second cases.");
            if (MapLibre.Validity.Kind == R0AttemptValidityKind.Valid
                && Median(MapLibre.CadenceFps) < R0SummaryLimits.MinimumCadenceFps)
            {
                throw new R0ProtocolValidationException("MapLibre cadence below 30 fps must invalidate its attempt.");
            }
        }
    }

    private static double Median(IReadOnlyList<double> values)
    {
        var ordered = values.Order().ToArray();
        var middle = ordered.Length / 2;
        return ordered.Length % 2 == 0 ? (ordered[middle - 1] + ordered[middle]) / 2 : ordered[middle];
    }
}

internal sealed record R0RawMeasurementBatch(IReadOnlyList<R0RawMeasurement> Attempts)
{
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Attempts);
        var pairIds = new HashSet<string>(StringComparer.Ordinal);
        var runIds = new HashSet<string>(StringComparer.Ordinal);
        var attemptIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attempt in Attempts)
        {
            ArgumentNullException.ThrowIfNull(attempt);
            attempt.Validate();
            if (!pairIds.Add(attempt.PairId)) throw new R0ProtocolValidationException("Raw pair-attempt ids must be unique.");
            if (!runIds.Add(attempt.Mosaica.RunId) || !runIds.Add(attempt.MapLibre.RunId))
                throw new R0ProtocolValidationException("A run id cannot be reused across raw attempts.");
            if (!attemptIds.Add(attempt.Mosaica.AttemptId) || !attemptIds.Add(attempt.MapLibre.AttemptId))
                throw new R0ProtocolValidationException("An implementation attempt id cannot be reused across raw attempts.");
        }

        foreach (var logicalPair in Attempts.GroupBy(static attempt => (attempt.Workload, attempt.PairOrdinal)))
        {
            var ordered = logicalPair.OrderBy(static attempt => attempt.AttemptOrdinal).ToArray();
            if (ordered.Length > 3)
                throw new R0ProtocolValidationException("Each logical pair permits at most two retries.");
            if (!R0Protocol.SequenceEqual(
                    ordered.Select(static attempt => attempt.AttemptOrdinal).ToArray(),
                    Enumerable.Range(1, ordered.Length).ToArray()))
                throw new R0ProtocolValidationException("Attempt ordinals must be unique and contiguous from one within each logical pair.");

            var completedWithValidAttempt = false;
            foreach (var attempt in ordered)
            {
                if (completedWithValidAttempt)
                    throw new R0ProtocolValidationException("A valid logical-pair attempt ends retries; later attempts are not allowed.");
                completedWithValidAttempt = attempt.Mosaica.Validity.Kind == R0AttemptValidityKind.Valid
                    && attempt.MapLibre.Validity.Kind == R0AttemptValidityKind.Valid;
            }
        }
    }
}

internal sealed record R0PerformanceFailure(
    string RequestId,
    R0InternalDispositionKind InternalDisposition,
    R0VisibilityDispositionKind VisibilityDisposition,
    string Reason)
{
    internal static bool IsPerformanceFailure(R0RequestRecord request) =>
        request.InternalDisposition.Kind is R0InternalDispositionKind.Dropped or R0InternalDispositionKind.Failed
        || request.InternalDisposition.Kind == R0InternalDispositionKind.Accepted
            && request.VisibilityDisposition.Kind is R0VisibilityDispositionKind.TimedOut or R0VisibilityDispositionKind.Aborted;

    internal static R0PerformanceFailure From(R0RequestRecord request) => new(
        request.RequestId,
        request.InternalDisposition.Kind,
        request.VisibilityDisposition.Kind,
        request.InternalDisposition.Reason ?? request.VisibilityDisposition.Reason ?? "non-visible terminal request");

    internal void Validate()
    {
        R0ProtocolValidation.RequireLogicalId(RequestId, nameof(RequestId));
        if (!Enum.IsDefined(InternalDisposition) || InternalDisposition == R0InternalDispositionKind.Unknown
            || !Enum.IsDefined(VisibilityDisposition) || VisibilityDisposition == R0VisibilityDispositionKind.Unknown)
            throw new R0ProtocolValidationException("Performance failure terminal dispositions must be known.");
        R0ProtocolValidation.RequireText(Reason, nameof(Reason));
    }
}

internal sealed record R0SummaryLimits(double RefreshFrameMilliseconds)
{
    internal const double RelativeFactor = 1.25;
    internal const double MinimumCadenceFps = 30;
    internal const double MapLibreCadenceRatio = 0.8;

    internal void Validate()
    {
        R0ProtocolValidation.RequireFinitePositive(RefreshFrameMilliseconds, nameof(RefreshFrameMilliseconds));
    }
}

internal sealed record R0SummaryMetric(
    R0WorkloadCase Workload,
    int PairCount,
    int ValidPairCount,
    int PassingPairCount,
    double? P50InputToVisibleMilliseconds,
    double? P95InputToVisibleMilliseconds,
    double MaxVisibleGapMilliseconds,
    double MedianCadenceFps,
    bool AbsoluteGatePassed,
    bool RelativeGatePassed,
    bool CadenceGatePassed,
    IReadOnlyList<R0PairGateResult> PairResults)
{
    internal bool Passed => PairCount == 3 && ValidPairCount == 3 && PassingPairCount == 3
        && AbsoluteGatePassed && RelativeGatePassed && CadenceGatePassed;
}

internal sealed record R0PairGateResult(
    string PairId,
    int PairOrdinal,
    int AttemptOrdinal,
    int AttemptCount,
    bool Valid,
    bool AbsoluteGatePassed,
    bool RelativeGatePassed,
    bool CadenceGatePassed,
    IReadOnlyList<R0PerformanceFailure> PerformanceFailures)
{
    internal bool Passed => Valid && AbsoluteGatePassed && RelativeGatePassed && CadenceGatePassed;
}

internal sealed record R0PerformanceSummary(
    IReadOnlyList<R0SummaryMetric> Metrics,
    int SchemaVersion = R0ProtocolSchema.CurrentVersion)
{
    internal R0SummaryMetric For(R0WorkloadCase workload) =>
        Metrics.Single(metric => metric.Workload == workload);

    internal void Validate()
    {
        R0ProtocolValidation.RequireSchema(SchemaVersion);
        ArgumentNullException.ThrowIfNull(Metrics);
        if (Metrics.Count == 0) throw new R0ProtocolValidationException("Summary requires every required workload.");
        var seen = new HashSet<R0WorkloadCase>();
        foreach (var metric in Metrics)
        {
            if (!Enum.IsDefined(metric.Workload) || !seen.Add(metric.Workload))
                throw new R0ProtocolValidationException("Summary workload entries must be unique and known.");
            if (metric.PairCount is < 0 or > 3 || metric.ValidPairCount < 0 || metric.PassingPairCount < 0
                || metric.P50InputToVisibleMilliseconds is { } p50 && !double.IsFinite(p50)
                || metric.P95InputToVisibleMilliseconds is { } p95 && !double.IsFinite(p95)
                || !double.IsFinite(metric.MaxVisibleGapMilliseconds)
                || !double.IsFinite(metric.MedianCadenceFps))
            {
                throw new R0ProtocolValidationException("Summary metric values must be finite and non-negative.");
            }
            if (metric.P50InputToVisibleMilliseconds < 0 || metric.P95InputToVisibleMilliseconds < 0
                || metric.MaxVisibleGapMilliseconds < 0 || metric.MedianCadenceFps < 0)
                throw new R0ProtocolValidationException("Summary metric values cannot be negative.");
            if (metric.PairCount < 3 && (metric.AbsoluteGatePassed || metric.RelativeGatePassed || metric.CadenceGatePassed || metric.Passed))
                throw new R0ProtocolValidationException("A missing workload cannot pass a gate.");
            ArgumentNullException.ThrowIfNull(metric.PairResults);
            if (metric.ValidPairCount > metric.PairCount || metric.PassingPairCount > metric.ValidPairCount)
                throw new R0ProtocolValidationException("Summary pair counts exceed their containing counts.");
            if (metric.PairResults.Count != metric.PairCount
                || metric.ValidPairCount != metric.PairResults.Count(static result => result.Valid)
                || metric.PassingPairCount != metric.PairResults.Count(static result => result.Passed))
                throw new R0ProtocolValidationException("Summary pair counts do not match pair results.");
            if (metric.PairResults.Select(static result => result.PairOrdinal).Distinct().Count() != metric.PairResults.Count)
                throw new R0ProtocolValidationException("Summary results must contain one selected attempt per logical pair.");
            foreach (var result in metric.PairResults)
            {
                if (result.PairOrdinal is < 1 or > 3 || result.AttemptOrdinal is < 1 or > 3
                    || result.AttemptCount is < 1 or > 3 || result.AttemptOrdinal > result.AttemptCount)
                    throw new R0ProtocolValidationException("Summary pair and selected-attempt ordinals are invalid.");
                ArgumentNullException.ThrowIfNull(result.PerformanceFailures);
                foreach (var failure in result.PerformanceFailures) failure.Validate();
                if (result.PerformanceFailures.Count != 0
                    && (result.AbsoluteGatePassed || result.RelativeGatePassed || result.CadenceGatePassed || result.Passed))
                    throw new R0ProtocolValidationException("A performance terminal failure cannot pass a summary gate.");
            }
        }
        if (seen.Count != Enum.GetValues<R0WorkloadCase>().Length)
            throw new R0ProtocolValidationException("Summary must include every required workload.");
    }
}

internal static class R0SummaryCalculator
{
    internal static R0PerformanceSummary Calculate(
        IReadOnlyList<R0RawMeasurement> samples,
        R0SummaryLimits limits,
        IReadOnlyDictionary<R0WorkloadCase, string> expectedWorkloadDigests)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(expectedWorkloadDigests);
        limits.Validate();
        new R0RawMeasurementBatch(samples).Validate();
        foreach (var workload in Enum.GetValues<R0WorkloadCase>())
        {
            if (!expectedWorkloadDigests.TryGetValue(workload, out var digest))
                throw new R0ProtocolValidationException($"Expected workload digest is missing for {workload}.");
            R0ProtocolValidation.RequireDigest(digest, $"ExpectedWorkloadDigests[{workload}]");
        }
        foreach (var sample in samples)
        {
            ArgumentNullException.ThrowIfNull(sample);
            if (!expectedWorkloadDigests.TryGetValue(sample.Workload, out var expectedDigest))
                throw new R0ProtocolValidationException("Expected workload digest is required before pair calculation.");
            sample.Validate(expectedDigest);
        }

        var required = Enum.GetValues<R0WorkloadCase>().OrderBy(static workload => workload).ToArray();
        var grouped = samples
            .GroupBy(static sample => sample.Workload)
            .ToDictionary(static group => group.Key, static group => group.ToArray());
        var metrics = required.Select(workload =>
        {
            var values = grouped.TryGetValue(workload, out var workloadAttempts) ? workloadAttempts : [];
            var logicalPairs = values.GroupBy(static attempt => attempt.PairOrdinal)
                .OrderBy(static attempts => attempts.Key)
                .Select(static attempts => attempts.OrderBy(static attempt => attempt.AttemptOrdinal).ToArray())
                .ToArray();
            if (logicalPairs.Length > 3) throw new R0ProtocolValidationException("Each workload may contain at most three logical pairs.");
            var selectedPairs = logicalPairs.Select(static attempts =>
                    attempts.FirstOrDefault(static attempt => attempt.Mosaica.Validity.Kind == R0AttemptValidityKind.Valid
                        && attempt.MapLibre.Validity.Kind == R0AttemptValidityKind.Valid)
                    ?? attempts[^1])
                .ToArray();
            var results = logicalPairs.Select((attempts, index) =>
                    EvaluatePair(selectedPairs[index], attempts.Length, limits))
                .ToArray();
            var validPairs = selectedPairs.Where(static pair => pair.Mosaica.Validity.Kind == R0AttemptValidityKind.Valid
                && pair.MapLibre.Validity.Kind == R0AttemptValidityKind.Valid).ToArray();
            var mosaicaLatency = validPairs.SelectMany(static pair => pair.Mosaica.InputToVisibleMilliseconds).ToArray();
            var gaps = validPairs.SelectMany(static pair => pair.Mosaica.VisibleGapMilliseconds).ToArray();
            var cadences = validPairs.SelectMany(static pair => pair.Mosaica.CadenceFps).ToArray();
            double? p50 = mosaicaLatency.Length == 0 ? null : Percentile(mosaicaLatency, 0.50);
            double? p95 = mosaicaLatency.Length == 0 ? null : Percentile(mosaicaLatency, 0.95);
            var maxGap = gaps.Length == 0 ? 0 : gaps.Max();
            var cadence = cadences.Length == 0 ? 0 : Percentile(cadences, 0.50);
            var allComplete = logicalPairs.Length == 3
                && logicalPairs.Select(static attempts => attempts[0].PairOrdinal).SequenceEqual([1, 2, 3]);
            var absolute = allComplete && results.All(static result => result.AbsoluteGatePassed);
            var relative = allComplete && results.All(static result => result.RelativeGatePassed);
            var cadenceGate = allComplete && results.All(static result => result.CadenceGatePassed);
            return new R0SummaryMetric(workload, logicalPairs.Length, validPairs.Length, results.Count(static result => result.Passed),
                p50, p95, maxGap, cadence, absolute, relative, cadenceGate, results);
        }).ToArray();
        var summary = new R0PerformanceSummary(metrics);
        summary.Validate();
        return summary;
    }

    private static R0PairGateResult EvaluatePair(R0RawMeasurement pair, int attemptCount, R0SummaryLimits limits)
    {
        var valid = pair.Mosaica.Validity.Kind == R0AttemptValidityKind.Valid
            && pair.MapLibre.Validity.Kind == R0AttemptValidityKind.Valid;
        var performanceFailures = pair.Mosaica.PerformanceFailures.Concat(pair.MapLibre.PerformanceFailures).ToArray();
        if (!valid) return new R0PairGateResult(pair.PairId, pair.PairOrdinal, pair.AttemptOrdinal, attemptCount,
            false, false, false, false, performanceFailures);
        if (performanceFailures.Length != 0)
            return new R0PairGateResult(pair.PairId, pair.PairOrdinal, pair.AttemptOrdinal, attemptCount,
                true, false, false, false, performanceFailures);
        var mosaicaP95 = Percentile(pair.Mosaica.InputToVisibleMilliseconds, 0.95);
        var absolute = pair.Workload switch
        {
            R0WorkloadCase.FreshProcess or R0WorkloadCase.Cold or R0WorkloadCase.Overlay => mosaicaP95 <= 5_000,
            R0WorkloadCase.Warm => mosaicaP95 <= 1_500,
            R0WorkloadCase.Latency => mosaicaP95 <= 100,
            R0WorkloadCase.ThroughputPan or R0WorkloadCase.ThroughputZoom or R0WorkloadCase.ThroughputPanZoom =>
                pair.Mosaica.VisibleGapMilliseconds.Max() <= 250
                    && Median(pair.Mosaica.CadenceFps) >= R0SummaryLimits.MinimumCadenceFps,
            _ => false,
        };
        var relative = pair.Workload switch
        {
            R0WorkloadCase.Cold or R0WorkloadCase.Warm or R0WorkloadCase.Latency =>
                RelativeWithin(mosaicaP95, Percentile(pair.MapLibre.InputToVisibleMilliseconds, 0.95), limits.RefreshFrameMilliseconds),
            R0WorkloadCase.ThroughputPan or R0WorkloadCase.ThroughputZoom or R0WorkloadCase.ThroughputPanZoom =>
                RelativeWithin(pair.Mosaica.VisibleGapMilliseconds.Max(), pair.MapLibre.VisibleGapMilliseconds.Max(), limits.RefreshFrameMilliseconds),
            _ => true,
        };
        var cadence = pair.Workload is not (R0WorkloadCase.ThroughputPan or R0WorkloadCase.ThroughputZoom or R0WorkloadCase.ThroughputPanZoom)
            || (Median(pair.MapLibre.CadenceFps) >= R0SummaryLimits.MinimumCadenceFps
                && Median(pair.Mosaica.CadenceFps) >= R0SummaryLimits.MinimumCadenceFps
                && Median(pair.Mosaica.CadenceFps) >= Median(pair.MapLibre.CadenceFps)
                    * R0SummaryLimits.MapLibreCadenceRatio);
        return new R0PairGateResult(pair.PairId, pair.PairOrdinal, pair.AttemptOrdinal, attemptCount,
            true, absolute, relative, cadence, performanceFailures);
    }

    private static bool RelativeWithin(double measured, double reference, double refreshFrameMilliseconds)
    {
        var bound = Math.Max(reference * R0SummaryLimits.RelativeFactor, reference + refreshFrameMilliseconds);
        return measured <= bound;
    }

    private static double Median(IReadOnlyList<double> values)
    {
        var ordered = values.Order().ToArray();
        var middle = ordered.Length / 2;
        return ordered.Length % 2 == 0 ? (ordered[middle - 1] + ordered[middle]) / 2 : ordered[middle];
    }

    private static double Percentile(IEnumerable<double> source, double percentile)
    {
        var sorted = source.OrderBy(static value => value).ToArray();
        if (sorted.Length == 0) throw new R0ProtocolValidationException("At least one valid raw sample is required.");
        var position = (sorted.Length - 1) * percentile;
        var lower = (int)Math.Floor(position);
        var upper = (int)Math.Ceiling(position);
        if (lower == upper) return sorted[lower];
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
    }
}

internal enum R0InstrumentationCondition
{
    Unknown = 0,
    C0 = 1,
    C1 = 2,
    C2 = 3,
    C3 = 4,
}

internal enum R0InstrumentationConditionOrder
{
    Unknown = 0,
    Forward = 1,
    Reverse = 2,
}

internal enum R0OverheadEngine
{
    Unknown = 0,
    Mosaica = 1,
    MapLibre = 2,
}

internal enum R0EngineSettledAckContract
{
    Unknown = 0,
    RequestedCameraCoverageReadyRenderIdle = 1,
}

internal sealed record R0OverheadStep(
    string RequestId,
    string CameraChecksum,
    R0ClockPoint InputIssued,
    R0ClockPoint EngineSettledAck)
{
    internal double ElapsedMilliseconds => R0ClockPoint.ElapsedMilliseconds(InputIssued, EngineSettledAck);

    internal void Validate(string runId)
    {
        R0ProtocolValidation.RequireLogicalId(RequestId, nameof(RequestId));
        R0ProtocolValidation.RequireDigest(CameraChecksum, nameof(CameraChecksum));
        ArgumentNullException.ThrowIfNull(InputIssued);
        ArgumentNullException.ThrowIfNull(EngineSettledAck);
        InputIssued.Validate();
        EngineSettledAck.Validate();
        if (InputIssued.Origin.RunId != runId || EngineSettledAck.Origin.RunId != runId)
            throw new R0ProtocolValidationException("Overhead clock origin must identify its run.");
        if (InputIssued.AcquisitionPoint != R0ClockAcquisitionPoint.InputIssued
            || EngineSettledAck.AcquisitionPoint != R0ClockAcquisitionPoint.EngineSettledAck)
            throw new R0ProtocolValidationException("Overhead must time InputIssued to the common engine-settled ack.");
        var elapsed = ElapsedMilliseconds;
        R0ProtocolValidation.RequireFiniteNonNegative(elapsed, nameof(ElapsedMilliseconds));
    }
}

internal sealed record R0OverheadConditionRun(
    int SchemaVersion,
    string RunId,
    R0OverheadEngine Engine,
    R0InstrumentationCondition Condition,
    string WorkloadDigest,
    string InitialCacheDigest,
    R0EngineSettledAckContract AckContract,
    IReadOnlyList<R0OverheadStep> Steps)
{
    internal void Validate()
    {
        R0ProtocolValidation.RequireSchema(SchemaVersion);
        R0ProtocolValidation.RequireLogicalId(RunId, nameof(RunId));
        if (!Enum.IsDefined(Engine) || Engine == R0OverheadEngine.Unknown)
            throw new R0ProtocolValidationException("Overhead engine is required.");
        if (!Enum.IsDefined(Condition) || Condition == R0InstrumentationCondition.Unknown)
            throw new R0ProtocolValidationException("Instrumentation condition is required.");
        R0ProtocolValidation.RequireDigest(WorkloadDigest, nameof(WorkloadDigest));
        R0ProtocolValidation.RequireDigest(InitialCacheDigest, nameof(InitialCacheDigest));
        if (AckContract != R0EngineSettledAckContract.RequestedCameraCoverageReadyRenderIdle)
            throw new R0ProtocolValidationException("Overhead requires the common camera/coverage/render-idle ack.");
        ArgumentNullException.ThrowIfNull(Steps);
        if (Steps.Count != 30)
            throw new R0ProtocolValidationException("Each overhead condition must contain the same 30-step short trace.");
        var requestIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in Steps)
        {
            ArgumentNullException.ThrowIfNull(step);
            step.Validate(RunId);
            if (!requestIds.Add(step.RequestId))
                throw new R0ProtocolValidationException("Overhead request ids must be unique within a condition.");
        }
    }
}

internal sealed record R0InstrumentationOverheadPair(
    int SchemaVersion,
    string PairId,
    int PairOrdinal,
    R0InstrumentationConditionOrder Order,
    IReadOnlyList<R0OverheadConditionRun> MosaicaRuns,
    IReadOnlyList<R0OverheadConditionRun> MapLibreRuns)
{
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(MosaicaRuns);
        if (MosaicaRuns.Count == 0)
            throw new R0ProtocolValidationException("Overhead pair requires Mosaica condition runs.");
        Validate(MosaicaRuns[0].WorkloadDigest);
    }

    internal static IReadOnlyList<R0InstrumentationCondition> ConditionsFor(
        R0InstrumentationConditionOrder order) => order switch
    {
        R0InstrumentationConditionOrder.Forward =>
            [R0InstrumentationCondition.C0, R0InstrumentationCondition.C1,
             R0InstrumentationCondition.C2, R0InstrumentationCondition.C3],
        R0InstrumentationConditionOrder.Reverse =>
            [R0InstrumentationCondition.C3, R0InstrumentationCondition.C2,
             R0InstrumentationCondition.C1, R0InstrumentationCondition.C0],
        _ => throw new R0ProtocolValidationException("Instrumentation condition order is required."),
    };

    internal void Validate(string expectedWorkloadDigest)
    {
        R0ProtocolValidation.RequireSchema(SchemaVersion);
        R0ProtocolValidation.RequireLogicalId(PairId, nameof(PairId));
        if (PairOrdinal is < 1 or > 5)
            throw new R0ProtocolValidationException("Overhead pair ordinal must be 1 through 5.");
        if (!Enum.IsDefined(Order) || Order == R0InstrumentationConditionOrder.Unknown)
            throw new R0ProtocolValidationException("Instrumentation condition order is required.");
        var expectedOrder = PairOrdinal % 2 == 0
            ? R0InstrumentationConditionOrder.Reverse
            : R0InstrumentationConditionOrder.Forward;
        if (Order != expectedOrder)
            throw new R0ProtocolValidationException("Overhead pairs must counterbalance forward/reverse condition order.");
        R0ProtocolValidation.RequireDigest(expectedWorkloadDigest, nameof(expectedWorkloadDigest));
        ValidateRuns(MosaicaRuns, R0OverheadEngine.Mosaica);
        ValidateRuns(MapLibreRuns, R0OverheadEngine.MapLibre);
        var allRuns = MosaicaRuns.Concat(MapLibreRuns).ToArray();
        if (allRuns.Select(static run => run.RunId).Distinct(StringComparer.Ordinal).Count() != allRuns.Length)
            throw new R0ProtocolValidationException("Every overhead condition needs a distinct run id.");
        if (allRuns.Any(run => !string.Equals(run.WorkloadDigest, expectedWorkloadDigest, StringComparison.Ordinal)))
            throw new R0ProtocolValidationException("Overhead conditions must use the expected identical workload.");
        if (allRuns.Select(static run => run.InitialCacheDigest).Distinct(StringComparer.Ordinal).Count() != 1)
            throw new R0ProtocolValidationException("Overhead conditions must begin from the same cache state.");
        if (allRuns.Select(static run => run.AckContract).Distinct().Count() != 1)
            throw new R0ProtocolValidationException("Overhead conditions must use one identical ack contract.");

        var clockPoints = allRuns.SelectMany(static run => run.Steps)
            .SelectMany(static step => new[] { step.InputIssued, step.EngineSettledAck }).ToArray();
        var referenceClock = clockPoints[0];
        if (clockPoints.Any(point => point.ClockDomainId != referenceClock.ClockDomainId
            || point.Frequency != referenceClock.Frequency
            || point.Unit != referenceClock.Unit
            || point.Origin.MonotonicClockType != referenceClock.Origin.MonotonicClockType
            || point.Origin.ProcessId != referenceClock.Origin.ProcessId))
            throw new R0ProtocolValidationException("Overhead pairs must use one host clock domain, frequency, unit, and process origin.");

        var referenceSteps = MosaicaRuns[0].Steps;
        foreach (var run in allRuns)
        {
            if (run.Steps.Count != referenceSteps.Count)
                throw new R0ProtocolValidationException("Overhead conditions must have matching step counts.");
            for (var index = 0; index < referenceSteps.Count; index++)
            {
                if (run.Steps[index].RequestId != referenceSteps[index].RequestId
                    || run.Steps[index].CameraChecksum != referenceSteps[index].CameraChecksum)
                    throw new R0ProtocolValidationException("Overhead conditions must acknowledge the same ordered request/camera trace.");
            }
        }

        void ValidateRuns(IReadOnlyList<R0OverheadConditionRun> runs, R0OverheadEngine engine)
        {
            ArgumentNullException.ThrowIfNull(runs);
            var expectedConditions = ConditionsFor(Order);
            if (runs.Count != expectedConditions.Count)
                throw new R0ProtocolValidationException("Each engine must include C0, C1, C2, and C3 exactly once.");
            for (var index = 0; index < runs.Count; index++)
            {
                var run = runs[index] ?? throw new R0ProtocolValidationException("Overhead condition run is required.");
                run.Validate();
                if (run.Engine != engine || run.Condition != expectedConditions[index])
                    throw new R0ProtocolValidationException("Overhead conditions must follow the pair's declared execution order.");
            }
            if (runs.Select(static run => run.Condition).Distinct().Count() != 4)
                throw new R0ProtocolValidationException("Each overhead condition must appear exactly once per engine.");
        }
    }
}

internal sealed record R0OverheadEngineMetrics(
    double C0MedianMilliseconds,
    double C1MedianMilliseconds,
    double C2MedianMilliseconds,
    double C3MedianMilliseconds,
    double? CollectorIncrease,
    double ProbeIncrease,
    double CaptureIncrease,
    double TotalIncrease)
{
    internal void Validate(bool collectorApplicable)
    {
        R0ProtocolValidation.RequireFinitePositive(C0MedianMilliseconds, nameof(C0MedianMilliseconds));
        R0ProtocolValidation.RequireFiniteNonNegative(C1MedianMilliseconds, nameof(C1MedianMilliseconds));
        R0ProtocolValidation.RequireFiniteNonNegative(C2MedianMilliseconds, nameof(C2MedianMilliseconds));
        R0ProtocolValidation.RequireFiniteNonNegative(C3MedianMilliseconds, nameof(C3MedianMilliseconds));
        if (collectorApplicable != (CollectorIncrease is not null))
            throw new R0ProtocolValidationException("Collector applicability must remain explicit.");
        if (CollectorIncrease is { } collector) R0ProtocolValidation.RequireFinite(collector, nameof(CollectorIncrease));
        R0ProtocolValidation.RequireFinite(ProbeIncrease, nameof(ProbeIncrease));
        R0ProtocolValidation.RequireFinite(CaptureIncrease, nameof(CaptureIncrease));
        R0ProtocolValidation.RequireFinite(TotalIncrease, nameof(TotalIncrease));
        if (!NearlyEqual(TotalIncrease, C3MedianMilliseconds / C0MedianMilliseconds - 1))
            throw new R0ProtocolValidationException("Total overhead must compare C3 directly with C0.");
        if (collectorApplicable && !NearlyEqual(CollectorIncrease!.Value, C1MedianMilliseconds / C0MedianMilliseconds - 1))
            throw new R0ProtocolValidationException("Collector overhead must compare C1 with C0.");
        if (!NearlyEqual(ProbeIncrease, C2MedianMilliseconds / C1MedianMilliseconds - 1))
            throw new R0ProtocolValidationException("Probe overhead must compare C2 with C1.");
        if (!NearlyEqual(CaptureIncrease, C3MedianMilliseconds / C2MedianMilliseconds - 1))
            throw new R0ProtocolValidationException("Capture overhead must compare C3 with C2.");
    }

    private static bool NearlyEqual(double left, double right) => Math.Abs(left - right) <= 1e-12;
}

internal sealed record R0OverheadPairResult(
    string PairId,
    int PairOrdinal,
    R0OverheadEngineMetrics Mosaica,
    R0OverheadEngineMetrics MapLibre);

internal sealed record R0InstrumentationOverheadSummary(
    IReadOnlyList<R0OverheadPairResult> PairResults,
    R0OverheadEngineMetrics Mosaica,
    R0OverheadEngineMetrics MapLibre,
    double MaximumTotalIncrease,
    IReadOnlyList<string> InvalidReasons,
    int SchemaVersion = R0ProtocolSchema.CurrentVersion)
{
    internal bool IsValid => InvalidReasons.Count == 0;

    internal void Validate()
    {
        R0ProtocolValidation.RequireSchema(SchemaVersion);
        ArgumentNullException.ThrowIfNull(PairResults);
        if (PairResults.Count != 5 || !R0Protocol.SequenceEqual(
                PairResults.Select(static pair => pair.PairOrdinal).ToArray(),
                new[] { 1, 2, 3, 4, 5 }))
            throw new R0ProtocolValidationException("Overhead summary requires five unique counterbalanced pairs.");
        foreach (var pair in PairResults)
        {
            R0ProtocolValidation.RequireLogicalId(pair.PairId, nameof(pair.PairId));
        }
        if (PairResults.Select(static pair => pair.PairId).Distinct(StringComparer.Ordinal).Count() != PairResults.Count)
            throw new R0ProtocolValidationException("Overhead pair ids must be unique.");
        Mosaica.Validate(collectorApplicable: true);
        MapLibre.Validate(collectorApplicable: false);
        if (MaximumTotalIncrease != R0InstrumentationOverheadCalculator.DefaultMaximumTotalIncrease)
            throw new R0ProtocolValidationException("The total overhead limit is fixed at five percent.");
        ArgumentNullException.ThrowIfNull(InvalidReasons);
        var expectedReasons = new List<string>();
        if (Mosaica.TotalIncrease > MaximumTotalIncrease) expectedReasons.Add("MosaicaTotalOverheadExceeded");
        if (MapLibre.TotalIncrease > MaximumTotalIncrease) expectedReasons.Add("MapLibreTotalOverheadExceeded");
        if (!R0Protocol.SequenceEqual(InvalidReasons, expectedReasons))
            throw new R0ProtocolValidationException("Overhead validity must be based on the direct C3/C0 total increase.");
        foreach (var pair in PairResults)
        {
            if (pair.Mosaica is null || pair.MapLibre is null)
                throw new R0ProtocolValidationException("Overhead pair results require both engines.");
            pair.Mosaica.Validate(collectorApplicable: true);
            pair.MapLibre.Validate(collectorApplicable: false);
        }
        if (!MatchesAggregate(Mosaica, Aggregate(PairResults.Select(static pair => pair.Mosaica).ToArray(), true))
            || !MatchesAggregate(MapLibre, Aggregate(PairResults.Select(static pair => pair.MapLibre).ToArray(), false)))
            throw new R0ProtocolValidationException("Overhead summary medians must be recalculable from the five pair results.");
    }

    private static R0OverheadEngineMetrics Aggregate(
        IReadOnlyList<R0OverheadEngineMetrics> values,
        bool collectorApplicable)
    {
        static double Median(IEnumerable<double> source)
        {
            var ordered = source.Order().ToArray();
            var middle = ordered.Length / 2;
            return ordered.Length % 2 == 0
                ? (ordered[middle - 1] + ordered[middle]) / 2
                : ordered[middle];
        }

        var c0 = Median(values.Select(static value => value.C0MedianMilliseconds));
        var c1 = Median(values.Select(static value => value.C1MedianMilliseconds));
        var c2 = Median(values.Select(static value => value.C2MedianMilliseconds));
        var c3 = Median(values.Select(static value => value.C3MedianMilliseconds));
        return new R0OverheadEngineMetrics(c0, c1, c2, c3,
            collectorApplicable ? c1 / c0 - 1 : null,
            c2 / c1 - 1,
            c3 / c2 - 1,
            c3 / c0 - 1);
    }

    private static bool MatchesAggregate(R0OverheadEngineMetrics actual, R0OverheadEngineMetrics expected)
    {
        static bool Same(double left, double right) => Math.Abs(left - right) <= 1e-12;
        return Same(actual.C0MedianMilliseconds, expected.C0MedianMilliseconds)
            && Same(actual.C1MedianMilliseconds, expected.C1MedianMilliseconds)
            && Same(actual.C2MedianMilliseconds, expected.C2MedianMilliseconds)
            && Same(actual.C3MedianMilliseconds, expected.C3MedianMilliseconds)
            && (actual.CollectorIncrease is null
                ? expected.CollectorIncrease is null
                : expected.CollectorIncrease is { } collector && Same(actual.CollectorIncrease.Value, collector))
            && Same(actual.ProbeIncrease, expected.ProbeIncrease)
            && Same(actual.CaptureIncrease, expected.CaptureIncrease)
            && Same(actual.TotalIncrease, expected.TotalIncrease);
    }
}

internal static class R0InstrumentationOverheadCalculator
{
    internal const double DefaultMaximumTotalIncrease = 0.05;

    internal static R0InstrumentationOverheadSummary Calculate(
        IReadOnlyList<R0InstrumentationOverheadPair> pairs,
        string expectedWorkloadDigest)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        R0ProtocolValidation.RequireDigest(expectedWorkloadDigest, nameof(expectedWorkloadDigest));
        if (pairs.Count != 5)
            throw new R0ProtocolValidationException("Instrumentation overhead requires five counterbalanced pairs.");
        for (var index = 0; index < pairs.Count; index++)
        {
            pairs[index].Validate(expectedWorkloadDigest);
            if (pairs[index].PairOrdinal != index + 1)
                throw new R0ProtocolValidationException("Overhead pairs must be ordered from ordinal 1 through 5.");
        }

        var pairResults = pairs.Select(pair => new R0OverheadPairResult(
            pair.PairId,
            pair.PairOrdinal,
            MetricsFor(pair.MosaicaRuns, collectorApplicable: true),
            MetricsFor(pair.MapLibreRuns, collectorApplicable: false))).ToArray();
        var mosaica = Aggregate(pairResults.Select(static pair => pair.Mosaica).ToArray(), collectorApplicable: true);
        var mapLibre = Aggregate(pairResults.Select(static pair => pair.MapLibre).ToArray(), collectorApplicable: false);
        var invalidReasons = new List<string>();
        if (mosaica.TotalIncrease > DefaultMaximumTotalIncrease) invalidReasons.Add("MosaicaTotalOverheadExceeded");
        if (mapLibre.TotalIncrease > DefaultMaximumTotalIncrease) invalidReasons.Add("MapLibreTotalOverheadExceeded");
        var summary = new R0InstrumentationOverheadSummary(
            pairResults, mosaica, mapLibre, DefaultMaximumTotalIncrease, invalidReasons);
        summary.Validate();
        return summary;
    }

    private static R0OverheadEngineMetrics MetricsFor(
        IReadOnlyList<R0OverheadConditionRun> runs,
        bool collectorApplicable)
    {
        double MedianFor(R0InstrumentationCondition condition) => Median(
            runs.Single(run => run.Condition == condition)
                .Steps.Select(static step => step.ElapsedMilliseconds).ToArray());

        var c0 = MedianFor(R0InstrumentationCondition.C0);
        var c1 = MedianFor(R0InstrumentationCondition.C1);
        var c2 = MedianFor(R0InstrumentationCondition.C2);
        var c3 = MedianFor(R0InstrumentationCondition.C3);
        var metrics = new R0OverheadEngineMetrics(
            c0, c1, c2, c3,
            collectorApplicable ? c1 / c0 - 1 : null,
            c2 / c1 - 1,
            c3 / c2 - 1,
            c3 / c0 - 1);
        metrics.Validate(collectorApplicable);
        return metrics;
    }

    private static R0OverheadEngineMetrics Aggregate(
        IReadOnlyList<R0OverheadEngineMetrics> pairMetrics,
        bool collectorApplicable)
    {
        double MedianFor(Func<R0OverheadEngineMetrics, double> select) => Median(pairMetrics.Select(select).ToArray());
        var c0 = MedianFor(static value => value.C0MedianMilliseconds);
        var c1 = MedianFor(static value => value.C1MedianMilliseconds);
        var c2 = MedianFor(static value => value.C2MedianMilliseconds);
        var c3 = MedianFor(static value => value.C3MedianMilliseconds);
        var metrics = new R0OverheadEngineMetrics(
            c0, c1, c2, c3,
            collectorApplicable ? c1 / c0 - 1 : null,
            c2 / c1 - 1,
            c3 / c2 - 1,
            c3 / c0 - 1);
        metrics.Validate(collectorApplicable);
        return metrics;
    }

    private static double Median(IReadOnlyList<double> values)
    {
        var ordered = values.Order().ToArray();
        var middle = ordered.Length / 2;
        return ordered.Length % 2 == 0 ? (ordered[middle - 1] + ordered[middle]) / 2 : ordered[middle];
    }
}

internal sealed record R0SteadyResourceSnapshot(
    int AdapterAcceptedOwners,
    int AdapterActiveTransactions,
    int SessionCurrentHandleCount,
    int SessionMonitorCaptureCount,
    int SessionPresentationSnapshotCount,
    int TileReadyCount,
    int TileReadyCurrentCount,
    int TileCoverageDistinctCoordinateCount,
    int TileRetiredProtectedCount,
    int PersistentSurfaceOwnerCount,
    int HeadlessActiveRentalCount,
    int HeadlessIdleSurfaceCount,
    int GlyphManagedEntries,
    long GlyphManagedBytes,
    long SpritePerRatioBytes,
    long SpriteManagerLedgerBytes,
    int GlyphNativeAtlasPages,
    long GlyphNativeAtlasPixels,
    long SpriteNativePixels,
    int FrameLocalNativeOwnerCount,
    int GlyphOwnerCount,
    long GlyphOwnerLedgerBytes,
    int SpriteOwnerCount,
    long SpriteOwnerLedgerBytes)
{
    internal void ValidateNonNegative()
    {
        var values = new long[]
        {
            AdapterAcceptedOwners, AdapterActiveTransactions, SessionCurrentHandleCount,
            SessionMonitorCaptureCount, SessionPresentationSnapshotCount, TileReadyCount,
            TileReadyCurrentCount, TileCoverageDistinctCoordinateCount, TileRetiredProtectedCount, PersistentSurfaceOwnerCount,
            HeadlessActiveRentalCount, HeadlessIdleSurfaceCount, GlyphManagedEntries,
            GlyphManagedBytes, SpritePerRatioBytes, SpriteManagerLedgerBytes, GlyphNativeAtlasPages,
            GlyphNativeAtlasPixels, SpriteNativePixels, FrameLocalNativeOwnerCount, GlyphOwnerCount,
            GlyphOwnerLedgerBytes, SpriteOwnerCount, SpriteOwnerLedgerBytes,
        };
        if (values.Any(static value => value < 0))
            throw new R0ProtocolValidationException("Steady resource counts cannot be negative.");
    }

    internal bool StableOwnerStateEquals(R0SteadyResourceSnapshot other) =>
        AdapterAcceptedOwners == other.AdapterAcceptedOwners
        && AdapterActiveTransactions == other.AdapterActiveTransactions
        && SessionCurrentHandleCount == other.SessionCurrentHandleCount
        && SessionMonitorCaptureCount == other.SessionMonitorCaptureCount
        && SessionPresentationSnapshotCount == other.SessionPresentationSnapshotCount
        && TileReadyCount == other.TileReadyCount
        && TileReadyCurrentCount == other.TileReadyCurrentCount
        && TileCoverageDistinctCoordinateCount == other.TileCoverageDistinctCoordinateCount
        && TileRetiredProtectedCount == other.TileRetiredProtectedCount
        && PersistentSurfaceOwnerCount == other.PersistentSurfaceOwnerCount
        && HeadlessActiveRentalCount == other.HeadlessActiveRentalCount
        && HeadlessIdleSurfaceCount == other.HeadlessIdleSurfaceCount
        && GlyphManagedEntries == other.GlyphManagedEntries
        && GlyphManagedBytes == other.GlyphManagedBytes
        && SpritePerRatioBytes == other.SpritePerRatioBytes
        && SpriteManagerLedgerBytes == other.SpriteManagerLedgerBytes
        && GlyphNativeAtlasPages == other.GlyphNativeAtlasPages
        && GlyphNativeAtlasPixels == other.GlyphNativeAtlasPixels
        && SpriteNativePixels == other.SpriteNativePixels
        && FrameLocalNativeOwnerCount == other.FrameLocalNativeOwnerCount
        && GlyphOwnerCount == other.GlyphOwnerCount
        && GlyphOwnerLedgerBytes == other.GlyphOwnerLedgerBytes
        && SpriteOwnerCount == other.SpriteOwnerCount
        && SpriteOwnerLedgerBytes == other.SpriteOwnerLedgerBytes;

    internal bool AllReleased() =>
        AdapterAcceptedOwners == 0
        && AdapterActiveTransactions == 0
        && SessionCurrentHandleCount == 0
        && SessionMonitorCaptureCount == 0
        && SessionPresentationSnapshotCount == 0
        && TileReadyCount == 0
        && TileReadyCurrentCount == 0
        && TileRetiredProtectedCount == 0
        && PersistentSurfaceOwnerCount == 0
        && HeadlessActiveRentalCount == 0
        && HeadlessIdleSurfaceCount == 0
        && GlyphManagedEntries == 0
        && GlyphManagedBytes == 0
        && SpritePerRatioBytes == 0
        && SpriteManagerLedgerBytes == 0
        && GlyphNativeAtlasPages == 0
        && GlyphNativeAtlasPixels == 0
        && SpriteNativePixels == 0
        && FrameLocalNativeOwnerCount == 0
        && GlyphOwnerCount == 0
        && GlyphOwnerLedgerBytes == 0
        && SpriteOwnerCount == 0
        && SpriteOwnerLedgerBytes == 0;
}

internal sealed record R0SteadyCycleExpectation(int CycleOrdinal, int ScheduledOffsetSeconds);

internal sealed record R0SteadyResourceObservation(
    int CycleOrdinal,
    long StopwatchTicks,
    R0SteadyResourceSnapshot Resources);

internal static class R0SteadyCheckpointEndReasons
{
    internal const string Quiescent = "QuiescentCheckpoint";
    internal const string DeadlineExceeded = "QuiescenceDeadlineExceeded";
}

internal sealed record R0SteadyCheckpoint(
    string Name,
    bool Quiescent,
    long StopwatchTicks,
    R0SteadyResourceSnapshot Resources,
    int CycleOrdinal = 1,
    string EndReason = R0SteadyCheckpointEndReasons.Quiescent);

internal sealed record R0RawTrendPoint(
    int SlotOrdinal,
    int ScheduledOffsetSeconds,
    long ObservedStopwatchTicks,
    long WorkingSetBytes,
    long Gen0Collections,
    double WorkingSetSlope)
{
    internal void Validate()
    {
        if (SlotOrdinal < 0 || ScheduledOffsetSeconds < 0 || ObservedStopwatchTicks < 0
            || WorkingSetBytes < 0 || Gen0Collections < 0)
            throw new R0ProtocolValidationException("Raw trend values cannot be negative.");
        R0ProtocolValidation.RequireFinite(WorkingSetSlope, nameof(WorkingSetSlope));
    }
}

internal sealed record R0DisposeObservation(double SecondsAfterDispose, R0SteadyResourceSnapshot Resources)
{
    internal IReadOnlyList<string> PerformanceFailureReasons
    {
        get
        {
            var failures = new List<string>();
            if (SecondsAfterDispose > 10) failures.Add("DisposeExceeded10Seconds");
            if (!Resources.AllReleased()) failures.Add("DisposeOwnersNotReleased");
            return failures;
        }
    }

    internal bool PerformanceGatePassed => PerformanceFailureReasons.Count == 0;

    internal void Validate()
    {
        R0ProtocolValidation.RequireFiniteNonNegative(SecondsAfterDispose, nameof(SecondsAfterDispose));
        ArgumentNullException.ThrowIfNull(Resources);
        Resources.ValidateNonNegative();
    }
}

internal sealed record R0SteadyRun(
    long StopwatchFrequency,
    long StartStopwatchTicks,
    long EndStopwatchTicks,
    long MeasurementWindowStartStopwatchTicks,
    long MeasurementWindowEndStopwatchTicks,
    double QuiescenceDeadlineSeconds,
    IReadOnlyList<R0SteadyCycleExpectation> ExpectedCycles,
    R0SteadyResourceSnapshot Start,
    IReadOnlyList<R0SteadyCheckpoint> Checkpoints,
    IReadOnlyList<R0SteadyResourceObservation> NonblockingObservations,
    R0SteadyResourceSnapshot End,
    R0DisposeObservation DisposeAfter10Seconds,
    IReadOnlyList<R0RawTrendPoint> RawTrend,
    int SchemaVersion = R0ProtocolSchema.CurrentVersion)
{
    internal IReadOnlyList<string> PerformanceFailureReasons
    {
        get
        {
            var failures = new List<string>();
            var checkpointsByCycle = Checkpoints.ToDictionary(static checkpoint => checkpoint.CycleOrdinal);
            foreach (var expected in ExpectedCycles)
            {
                if (!checkpointsByCycle.TryGetValue(expected.CycleOrdinal, out var checkpoint))
                {
                    failures.Add($"Cycle{expected.CycleOrdinal}:CheckpointMissing");
                    continue;
                }
                if (!checkpoint.Quiescent)
                {
                    failures.Add($"Cycle{expected.CycleOrdinal}:{R0SteadyCheckpointEndReasons.DeadlineExceeded}");
                    continue;
                }
                failures.AddRange(CheckpointFailures(checkpoint.Name, checkpoint));
            }

            var firstCycle = ExpectedCycles[0].CycleOrdinal;
            var lastCycle = ExpectedCycles[^1].CycleOrdinal;
            if (checkpointsByCycle.TryGetValue(firstCycle, out var measurementStart)
                && checkpointsByCycle.TryGetValue(lastCycle, out var measurementEnd)
                && measurementStart.Quiescent && measurementEnd.Quiescent
                && !measurementStart.Resources.StableOwnerStateEquals(measurementEnd.Resources))
                failures.Add("SteadyWindowEndpointStateMismatch");
            failures.AddRange(DisposeAfter10Seconds.PerformanceFailureReasons);
            return failures;
        }
    }

    internal bool PerformanceGatePassed => PerformanceFailureReasons.Count == 0;

    internal void Validate()
    {
        R0ProtocolValidation.RequireSchema(SchemaVersion);
        ValidateTimeline();
        ArgumentNullException.ThrowIfNull(Start);
        ArgumentNullException.ThrowIfNull(End);
        Start.ValidateNonNegative();
        End.ValidateNonNegative();
        ValidateWindowAndExpectedCycles();
        ArgumentNullException.ThrowIfNull(Checkpoints);
        var expectedByOrdinal = ExpectedCycles.ToDictionary(static cycle => cycle.CycleOrdinal);
        var seenCheckpointCycles = new HashSet<int>();
        var previousCheckpointTicks = -1L;
        foreach (var checkpoint in Checkpoints)
        {
            ArgumentNullException.ThrowIfNull(checkpoint);
            R0ProtocolValidation.RequireLogicalId(checkpoint.Name, nameof(checkpoint.Name));
            ArgumentNullException.ThrowIfNull(checkpoint.Resources);
            checkpoint.Resources.ValidateNonNegative();
            if (!expectedByOrdinal.TryGetValue(checkpoint.CycleOrdinal, out var expectedCycle)
                || !seenCheckpointCycles.Add(checkpoint.CycleOrdinal))
                throw new R0ProtocolValidationException("Steady checkpoint cycle ordinals must be expected and unique.");
            var scheduledTicks = CheckedAdd(MeasurementWindowStartStopwatchTicks,
                StopwatchFrequency * expectedCycle.ScheduledOffsetSeconds);
            var deadlineTicks = CheckedAdd(scheduledTicks, StopwatchFrequency * (long)QuiescenceDeadlineSeconds);
            if (checkpoint.StopwatchTicks < scheduledTicks || checkpoint.StopwatchTicks > deadlineTicks
                || checkpoint.StopwatchTicks > EndStopwatchTicks)
                throw new R0ProtocolValidationException("A steady cycle checkpoint must fall between its scheduled tick and five-second deadline.");
            var expectedEndReason = checkpoint.Quiescent
                ? R0SteadyCheckpointEndReasons.Quiescent
                : R0SteadyCheckpointEndReasons.DeadlineExceeded;
            if (!string.Equals(checkpoint.EndReason, expectedEndReason, StringComparison.Ordinal)
                || !checkpoint.Quiescent && checkpoint.StopwatchTicks != deadlineTicks)
                throw new R0ProtocolValidationException("Steady checkpoint outcome and end reason must match the recorded deadline.");
            if (previousCheckpointTicks >= 0 && checkpoint.StopwatchTicks <= previousCheckpointTicks)
                throw new R0ProtocolValidationException("Steady checkpoints must remain in Stopwatch order.");
            previousCheckpointTicks = checkpoint.StopwatchTicks;
            ValidateCheckpointStructure(checkpoint);
        }
        ArgumentNullException.ThrowIfNull(NonblockingObservations);
        var previousObservationTicks = -1L;
        foreach (var observation in NonblockingObservations)
        {
            ArgumentNullException.ThrowIfNull(observation);
            if (!expectedByOrdinal.TryGetValue(observation.CycleOrdinal, out var expectedCycle))
                throw new R0ProtocolValidationException("Steady resource observation must reference an expected cycle.");
            ArgumentNullException.ThrowIfNull(observation.Resources);
            observation.Resources.ValidateNonNegative();
            var scheduledTicks = CheckedAdd(MeasurementWindowStartStopwatchTicks,
                StopwatchFrequency * expectedCycle.ScheduledOffsetSeconds);
            var deadlineTicks = CheckedAdd(scheduledTicks, StopwatchFrequency * (long)QuiescenceDeadlineSeconds);
            if (observation.StopwatchTicks < scheduledTicks || observation.StopwatchTicks > deadlineTicks
                || observation.StopwatchTicks > EndStopwatchTicks
                || (previousObservationTicks >= 0 && observation.StopwatchTicks <= previousObservationTicks))
                throw new R0ProtocolValidationException("Nonblocking steady resource observations must remain within their cycle deadline and ordered.");
            previousObservationTicks = observation.StopwatchTicks;
            ValidateCheckpointStructure(new R0SteadyCheckpoint(
                $"observation-{observation.CycleOrdinal}", false, observation.StopwatchTicks, observation.Resources,
                observation.CycleOrdinal, R0SteadyCheckpointEndReasons.DeadlineExceeded));
        }
        ArgumentNullException.ThrowIfNull(DisposeAfter10Seconds);
        DisposeAfter10Seconds.Validate();
        ArgumentNullException.ThrowIfNull(RawTrend);
        var seenSlots = new HashSet<int>();
        var previousSlotOrdinal = -1;
        var previousObservedTicks = -1L;
        foreach (var trend in RawTrend)
        {
            ArgumentNullException.ThrowIfNull(trend);
            trend.Validate();
            if (trend.SlotOrdinal > 240 || trend.ScheduledOffsetSeconds != trend.SlotOrdinal
                || !seenSlots.Add(trend.SlotOrdinal) || trend.SlotOrdinal <= previousSlotOrdinal)
                throw new R0ProtocolValidationException("Steady raw trend slots must be unique and ordered within the scheduled 0-through-240 range.");
            var scheduledTick = CheckedAdd(MeasurementWindowStartStopwatchTicks, StopwatchFrequency * trend.ScheduledOffsetSeconds);
            if (trend.ObservedStopwatchTicks < scheduledTick
                || trend.ObservedStopwatchTicks > EndStopwatchTicks
                || (previousObservedTicks >= 0 && trend.ObservedStopwatchTicks <= previousObservedTicks))
                throw new R0ProtocolValidationException("Raw trend observations must not precede their scheduled slot, exceed the run, or reverse Stopwatch order.");
            previousSlotOrdinal = trend.SlotOrdinal;
            previousObservedTicks = trend.ObservedStopwatchTicks;
        }
    }

    private void ValidateTimeline()
    {
        if (StopwatchFrequency <= 0 || StopwatchFrequency > long.MaxValue / 300)
            throw new R0ProtocolValidationException("A valid Stopwatch frequency is required.");
        if (StartStopwatchTicks < 0 || EndStopwatchTicks < 0 || StartStopwatchTicks > EndStopwatchTicks)
            throw new R0ProtocolValidationException("Steady run Stopwatch timestamps must be non-negative and ordered.");
        var expectedWindowStart = CheckedAdd(StartStopwatchTicks, StopwatchFrequency * 60);
        if (MeasurementWindowStartStopwatchTicks != expectedWindowStart)
            throw new R0ProtocolValidationException("Steady measurement window must start exactly after the 60-second warm-up.");
        var expectedWindowEnd = CheckedAdd(MeasurementWindowStartStopwatchTicks, StopwatchFrequency * 240);
        if (MeasurementWindowEndStopwatchTicks != expectedWindowEnd || EndStopwatchTicks < expectedWindowEnd)
            throw new R0ProtocolValidationException("Steady measurement window must be exactly 240 seconds after warm-up and contained in the run.");
    }

    private void ValidateWindowAndExpectedCycles()
    {
        if (QuiescenceDeadlineSeconds != 5)
            throw new R0ProtocolValidationException("Steady cycle quiescence deadline is fixed at five seconds.");
        ArgumentNullException.ThrowIfNull(ExpectedCycles);
        if (ExpectedCycles.Count < 2)
            throw new R0ProtocolValidationException("Steady run must retain at least the expected window-start and window-end cycles.");
        for (var index = 0; index < ExpectedCycles.Count; index++)
        {
            var cycle = ExpectedCycles[index];
            ArgumentNullException.ThrowIfNull(cycle);
            if (cycle.CycleOrdinal != index + 1 || cycle.ScheduledOffsetSeconds is < 0 or > 240
                || index > 0 && cycle.ScheduledOffsetSeconds <= ExpectedCycles[index - 1].ScheduledOffsetSeconds)
                throw new R0ProtocolValidationException("Expected steady cycles must be uniquely ordered within the fixed observation window.");
        }
        if (ExpectedCycles[0].ScheduledOffsetSeconds != 0 || ExpectedCycles[^1].ScheduledOffsetSeconds != 240)
            throw new R0ProtocolValidationException("Expected steady cycles must include both exact observation-window boundaries.");
    }

    private static long CheckedAdd(long value, long delta)
    {
        if (value < 0 || delta < 0 || value > long.MaxValue - delta)
            throw new R0ProtocolValidationException("Stopwatch timestamp arithmetic overflowed.");
        return value + delta;
    }

    private static void ValidateCheckpointStructure(R0SteadyCheckpoint checkpoint)
    {
        var resources = checkpoint.Resources;
        if (resources.TileReadyCount != resources.TileReadyCurrentCount + resources.TileRetiredProtectedCount)
            throw new R0ProtocolValidationException("Tile resident accounting does not balance.");
    }

    private static IReadOnlyList<string> CheckpointFailures(string name, R0SteadyCheckpoint checkpoint)
    {
        var failures = new List<string>();
        if (!checkpoint.Quiescent) return failures;
        var resources = checkpoint.Resources;
        void AddIf(bool condition, string code)
        {
            if (condition) failures.Add($"{name}:{code}");
        }

        AddIf(resources.AdapterActiveTransactions > 1, "AdapterActiveTransactionsExceeded");
        var acceptedLimit = resources.AdapterActiveTransactions == 0 ? 1 : 2;
        AddIf(resources.AdapterAcceptedOwners > acceptedLimit, "AdapterAcceptedOwnersExceeded");
        AddIf(resources.TileReadyCurrentCount > resources.TileCoverageDistinctCoordinateCount,
            "CurrentReadyTilesExceedCoverage");
        AddIf(resources.SessionCurrentHandleCount > 1
            || resources.SessionMonitorCaptureCount > 1
            || resources.SessionPresentationSnapshotCount > 1, "SessionOwnerCountExceeded");
        AddIf(checkpoint.Quiescent && resources.TileRetiredProtectedCount != 0, "QuiescentRetiredTilesRemain");
        AddIf(resources.PersistentSurfaceOwnerCount != 0
            || resources.HeadlessActiveRentalCount > 1
            || resources.HeadlessIdleSurfaceCount > 1, "SurfaceOwnerLimitExceeded");
        AddIf(resources.GlyphManagedEntries > 64 || resources.GlyphManagedBytes > 64L * R0ProtocolSchema.MiB,
            "GlyphManagedLimitExceeded");
        AddIf(resources.SpritePerRatioBytes > 24L * R0ProtocolSchema.MiB
            || resources.SpriteManagerLedgerBytes > 96L * R0ProtocolSchema.MiB, "SpriteManagedLimitExceeded");
        AddIf(resources.GlyphNativeAtlasPages > 64 || resources.GlyphNativeAtlasPixels > 16 * R0ProtocolSchema.MiB,
            "GlyphNativeLimitExceeded");
        AddIf(resources.SpriteNativePixels > 6_291_456, "SpriteNativeLimitExceeded");
        AddIf(checkpoint.Quiescent && resources.FrameLocalNativeOwnerCount != 0, "QuiescentFrameLocalOwnersRemain");
        return failures;
    }
}

internal static class R0ProtocolJson
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    internal static string Serialize<T>(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Validate(value);
        return JsonSerializer.Serialize(value, Options);
    }

    internal static T Deserialize<T>(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new R0ProtocolValidationException("JSON is required.");
        try
        {
            var value = JsonSerializer.Deserialize<T>(json, Options)
                ?? throw new R0ProtocolValidationException("JSON value is null.");
            Validate(value);
            return value;
        }
        catch (JsonException exception)
        {
            throw new R0ProtocolValidationException($"Invalid protocol JSON: {exception.Message}");
        }
    }

    internal static string Digest<T>(T value)
    {
        var bytes = Encoding.UTF8.GetBytes(Serialize(value));
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static void Validate<T>(T value)
    {
        switch (value)
        {
            case R0RunManifest manifest: manifest.Validate(); break;
            case R0ClockEvent clockEvent: clockEvent.Validate(); break;
            case R0CorrelationBatch batch: batch.Validate(); break;
            case R0StableContentIdentity identity: identity.Validate(); break;
            case R0DrawObservation draw: draw.Validate(); break;
            case R0RawMeasurement measurement: measurement.Validate(); break;
            case R0RawMeasurementBatch batch: batch.Validate(); break;
            case R0SteadyRun steady: steady.Validate(); break;
            case R0PerformanceSummary summary: summary.Validate(); break;
            case R0InstrumentationOverheadPair overheadPair: overheadPair.Validate(); break;
            case R0InstrumentationOverheadSummary overheadSummary: overheadSummary.Validate(); break;
        }
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = null,
            WriteIndented = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };
        options.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
        return options;
    }
}

internal static class R0Protocol
{
    internal static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    internal static bool SequenceEqual<T>(IReadOnlyList<T> left, IReadOnlyList<T> right)
    {
        if (left.Count != right.Count) return false;
        for (var index = 0; index < left.Count; index++)
        {
            if (!EqualityComparer<T>.Default.Equals(left[index], right[index])) return false;
        }
        return true;
    }
}

internal static class R0ProtocolValidation
{
    internal static void RequireSchema(int version)
    {
        if (version != R0ProtocolSchema.CurrentVersion)
            throw new R0ProtocolValidationException($"Unknown schema version: {version}.");
    }

    internal static void RequireText(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new R0ProtocolValidationException($"{name} is required.");
        if (Path.IsPathRooted(value) || value.Contains(":\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal))
            throw new R0ProtocolValidationException($"{name} must be a logical value, not an absolute path.");
    }

    internal static void RequireLogicalId(string value, string name)
    {
        RequireText(value, name);
        if (value.Any(char.IsWhiteSpace)) throw new R0ProtocolValidationException($"{name} cannot contain whitespace.");
    }

    internal static void RequireDigest(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length != 64 || !value.All(Uri.IsHexDigit))
            throw new R0ProtocolValidationException($"{name} must be a SHA-256 digest.");
    }

    internal static void ValidateOrderedNames(IReadOnlyList<string> values, string name)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var value in values) RequireLogicalId(value, name);
        if (values.Distinct(StringComparer.Ordinal).Count() != values.Count)
            throw new R0ProtocolValidationException($"{name} must not contain duplicates.");
    }

    internal static void ValidateOrderedSubset(
        IReadOnlyList<string> subset,
        IReadOnlyList<string> orderedValues,
        string name)
    {
        ValidateOrderedNames(subset, name);
        var positions = orderedValues.Select((value, index) => (value, index))
            .ToDictionary(static item => item.value, static item => item.index, StringComparer.Ordinal);
        var previous = -1;
        foreach (var value in subset)
        {
            if (!positions.TryGetValue(value, out var current) || current <= previous)
                throw new R0ProtocolValidationException($"{name} must be an ordered subset of style layers.");
            previous = current;
        }
    }

    internal static void RequireFinite(double value, string name)
    {
        if (!double.IsFinite(value)) throw new R0ProtocolValidationException($"{name} must be finite.");
    }

    internal static void RequireFinitePositive(double value, string name)
    {
        RequireFinite(value, name);
        if (value <= 0) throw new R0ProtocolValidationException($"{name} must be positive.");
    }

    internal static void RequireFiniteNonNegative(double value, string name)
    {
        RequireFinite(value, name);
        if (value < 0) throw new R0ProtocolValidationException($"{name} cannot be negative.");
    }
}
