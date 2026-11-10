using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.Rendering;

/// <summary>
/// The ten observation boundaries used by the label-path diagnostic.  The
/// type is internal deliberately: diagnostics are an opt-in sample concern,
/// not part of the rendering contract.
/// </summary>
internal enum LabelDiagnosticStage
{
    D1Style = 1,
    D2SourceFeature = 2,
    D3Evaluation = 3,
    D4Prepared = 4,
    D5aAssetState = 5,
    D5bFrameAsset = 6,
    D6Candidate = 7,
    D7Collision = 8,
    D8Command = 9,
    D9Skia = 10,
    D10Ui = 11,
}

internal enum LabelDiagnosticOutcome
{
    Reached = 0,
    Accepted = 1,
    Rejected = 2,
    Terminal = 3,
    NotEvaluated = 4,
    Completed = 5,
    Aborted = 6,
    NoFrame = 7,
    ExternalOrUnknownRenderTrigger = 8,
    NoRenderBeforeRetire = 9,
    ExecutionStarted = 10,
    ExecutionCompleted = 11,
    ExecutionFailed = 12,
    DisposedBeforeExecution = 13,
}

internal enum LabelDiagnosticReason
{
    None = 0,
    SourceMismatch,
    SourceLayerAbsent,
    SourceLayerMatchedFeatureCountZero,
    FilterFalse,
    DeferredLinePlacement,
    DegenerateLinePath,
    LinePathTooShort,
    MultilineLineText,
    LinePlacementMismatch,
    StraightOnePerFeatureSubset,
    RepeatedPerPartSubset,
    LineRepeatCapacityExcluded,
    CurvedTextPathTooShort,
    CurvedTextMaxAngleExceeded,
    CurvedTextMultipleLinesUnsupported,
    LineCenterNoUsablePart,
    ViewportGlyphUnsupported,
    UnsupportedGeometry,
    EvaluationFailure,
    TextNotEvaluated,
    IconNotEvaluated,
    Prepared,
    PreparedTransactionFailure,
    Pending,
    Ready,
    NotFound,
    Failure,
    ExpectedZoomExclusion,
    DeferredCameraIcon,
    DeferredPlacement,
    MissingGlyph,
    TextWorkingSetCapacityExcluded,
    MissingIcon,
    CandidateBuilt,
    CollisionBlocked,
    CompleteVariant,
    PartialVariant,
    AllVariantsRejected,
    CommandBuilt,
    Drawn,
    ClipOutside,
    EmptyPayload,
    DrawException,
    AcceptedNotification,
    RejectedStaleEpoch,
    RejectedStaleHandle,
    RejectedStaleSource,
    RejectedStaleStyle,
    RejectedStaleRevision,
    RetiredByDetach,
    RetiredBySource,
    RetiredByStyle,
    RetiredByBinding,
    RetiredByDispose,
    RetiredByCollector,
    Coalesced,
    ExternalRender,
    FrameUnavailable,
    TransferFailed,
    NoRenderBeforeRetire,
    ObserverFault,
    InconclusiveTruncated,
    MissingVerticalLineGlyph,
}

/// <summary>Terminal state of one presentation lifetime, kept separate from stage events.</summary>
internal enum LabelPresentationTerminalReason
{
    None = 0,
    FrameBuildAborted,
    FrameUnavailable,
    ConstructorFailure,
    NoLabelPlan,
    NoLabelPlacements,
    NoOpSurface,
    FrameRenderAbortedBeforeLabels,
    LabelDrawFailed,
    RenderCompleted,
    DisposedBeforeExecution,
    CollectorRetired,
    DroppedPresentationScope,
}

internal readonly record struct PresentationControlRecord(
    LabelPresentationTerminalReason Reason,
    HostingFrameId? HostingFrame,
    long Count = 1);

/// <summary>Canonical lifecycle of one accepted UI invalidation.</summary>
internal enum UiCanonicalEntryState
{
    Accepted,
    Transferred,
    Retired,
    Dropped,
    Sealed,
}

/// <summary>Bounded, capacity-free UI control diagnostics exported with a revision.</summary>
internal sealed record UiControlStateSnapshot(
    long DroppedPendingAcceptedCount,
    long DroppedCompletedUiHistoryCount,
    long DroppedUiOperationCount,
    long UnjoinedUiEnvelopeCount,
    long RetiredByDetachCount,
    long RetiredBySourceCount,
    long RetiredByStyleCount,
    long RetiredByBindingCount,
    long RetiredByDisposeCount,
    long RetiredByCollectorCount,
    long LastRetiredEpoch,
    LabelDiagnosticReason LastRetirementReason,
    long RetiredPendingDropCount,
    long LastRetiredPendingDropCount,
    UiInvalidationTraceId? LastDroppedPendingAccepted,
    UiRenderAttemptId? LastDroppedUiOperation,
    LabelPresentationTerminalReason LastPresentationControlReason);

internal sealed record PresentationControlStateSnapshot(
    long FrameBuildAbortedCount,
    long FrameUnavailableCount,
    long ConstructorFailureCount,
    long DroppedPresentationScopeCount,
    long CollectorRetiredPresentationCount,
    HostingFrameId? LastFrameBuildAborted,
    HostingFrameId? LastFrameUnavailable,
    HostingFrameId? LastConstructorFailure,
    HostingFrameId? LastDroppedPresentationScope,
    HostingFrameId? LastCollectorRetiredPresentation);

/// <summary>Immutable export unit used by the sample writer and comparator.</summary>
internal sealed record PresentationFrameBundle(
    long ExportRevision,
    long SnapshotSequence,
    HostingFrameId HostingFrame,
    LabelPathDiagnosticSnapshot PresentationSnapshot,
    IReadOnlyList<LabelPathDiagnosticSnapshot> RelatedPreparationSnapshots,
    IReadOnlyList<LabelPathDiagnosticSnapshot> RelatedAssetSnapshots,
    bool InconclusiveTruncated,
    UiFrameEnvelopeId? AttachedUiFrameEnvelope = null,
    int DroppedPendingAccepted = 0);

/// <summary>Typed immutable collector export. UI/control records are never comparator input.</summary>
internal sealed record LabelPathDiagnosticExport(
    long ExportRevision,
    IReadOnlyList<PresentationFrameBundle> PresentationFrameBundles,
    IReadOnlyList<LabelPathDiagnosticSnapshot> CompletedUiLifecycleRecords,
    IReadOnlyList<LabelPathDiagnosticSnapshot> RetiredUiLifecycleRecords,
    IReadOnlyList<PresentationControlRecord> PresentationControls,
    UiControlStateSnapshot UiControlState,
    PresentationControlStateSnapshot PresentationControlState,
    bool InconclusiveTruncated);

/// <summary>Scope identity that exists before a hosting frame is submitted.</summary>
internal readonly record struct PreparationScopeId(
    string SourceId,
    TileId CanonicalTile,
    TileContentRevision ContentRevision,
    long StyleRevision);

internal readonly record struct LayerTraceId(
    PreparationScopeId Preparation,
    string StyleLayerId,
    int DocumentLayerIndex,
    string SourceLayer);

internal readonly record struct DecodedLayerTraceId(
    PreparationScopeId Preparation,
    int DecodedLayerOrdinal,
    string DecodedLayerName);

internal readonly record struct FeatureTraceId(
    LayerTraceId Layer,
    int FeatureStableOrdinal);

internal readonly record struct PreparedLabelId(
    FeatureTraceId Feature,
    int LabelInstanceOrdinal);

/// <summary>
/// The only identity allowed after a frame is captured.  It is immutable and
/// keeps the prepared identity separate from the visible world-copy.
/// </summary>
internal readonly record struct LabelTraceId(
    PreparedLabelIdentity Prepared,
    TilePlacement Placement,
    MapPresentationOrigin PresentationOrigin,
    LabelRole Role,
    CompositeLabelIdentity? CompositeIdentity = null)
{
    internal static LabelTraceId Create(
        PreparedLabelIdentity prepared,
        TilePlacement placement,
        MapPresentationOrigin presentationOrigin,
        LabelRole role) =>
        new(
            prepared,
            placement,
            presentationOrigin,
            role,
            CompositeLabelIdentityContext.Resolve(prepared, placement));
}

/// <summary>Identity of a real MapSession frame, captured under its gate.</summary>
internal readonly record struct HostingFrameId(
    long Generation,
    long SubmissionRevision,
    long PresentationRevision,
    string CameraDigest,
    string ViewportDigest)
{
    internal static HostingFrameId Create(
        long generation,
        long submissionRevision,
        long presentationRevision,
        ViewportSnapshot viewport)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        var camera = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{viewport.Camera.CenterWorld.X:R}|{viewport.Camera.CenterWorld.Y:R}|{viewport.Camera.Zoom:R}|{viewport.Camera.BearingDegrees:R}|{viewport.Camera.PaddingLogical.Left:R},{viewport.Camera.PaddingLogical.Top:R},{viewport.Camera.PaddingLogical.Right:R},{viewport.Camera.PaddingLogical.Bottom:R}");
        var metrics = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{viewport.Metrics.LogicalSize.Width:R}|{viewport.Metrics.LogicalSize.Height:R}|{viewport.Metrics.DeviceScale:R}");
        return new HostingFrameId(
            generation,
            submissionRevision,
            presentationRevision,
            Digest(camera),
            Digest(metrics));
    }

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

internal readonly record struct UiInvalidationTraceId(
    long ControllerInstanceId,
    long ApplyEpoch,
    long ReadyNotificationSequence,
    long NotificationEpoch,
    long HandleGeneration,
    long SessionGeneration,
    long SubmissionRevision);

internal readonly record struct UiRenderAttemptId(
    long ControllerEpoch,
    long RenderSequence,
    long? FirstInvalidateSequence,
    long? LastInvalidateSequence,
    int InvalidateCount,
    int DroppedPendingAcceptedSincePreviousRender = 0);

internal readonly record struct UiFrameEnvelopeId(
    UiRenderAttemptId RenderAttempt,
    HostingFrameId HostingFrame);

/// <summary>
/// State-only retirement capture. The canonical pending entry is removed and
/// marked retired under the combined controller/collector gate; the terminal
/// event is materialized only after that gate has been released.
/// </summary>
internal readonly record struct UiRetirementWork(
    UiInvalidationTraceId Identity,
    long? Sequence,
    LabelDiagnosticReason Reason,
    long EventSequence);

internal readonly record struct UiTransferWork(
    UiInvalidationTraceId Identity,
    long Sequence,
    long EventSequence);

/// <summary>Opaque canonical admission handle for one accepted UI notification.</summary>
internal sealed class UiInvalidationAdmissionToken
{
    internal UiInvalidationAdmissionToken(
        LabelPathDiagnosticCollector owner,
        UiInvalidationTraceId identity)
    {
        Owner = owner;
        Identity = identity;
    }

    internal LabelPathDiagnosticCollector Owner { get; }
    internal UiInvalidationTraceId Identity { get; }
    internal UiCanonicalEntryState State { get; set; } = UiCanonicalEntryState.Accepted;
    internal long? RequestSequence { get; set; }
    internal bool IsRetired
    {
        get => State is UiCanonicalEntryState.Retired
            or UiCanonicalEntryState.Dropped
            or UiCanonicalEntryState.Sealed;
        set
        {
            if (value && State == UiCanonicalEntryState.Accepted)
            {
                State = UiCanonicalEntryState.Retired;
            }
        }
    }
}

/// <summary>Backend-neutral metrics captured at a native label draw site.</summary>
internal readonly record struct LabelDrawMetrics(
    double Left,
    double Top,
    double Right,
    double Bottom,
    double AlphaWork);

/// <summary>
/// One bounded, immutable event.  Detail is intentionally a short diagnostic
/// label rather than an exception or arbitrary user payload.
/// </summary>
internal sealed class LabelPathDiagnosticEvent
{
    /// <summary>
    /// Test-only factory seam used by the diagnostics-off gate.  The callback
    /// is never installed in production; keeping it on the event constructor
    /// makes a regression that allocates an event before the collector/null
    /// guard observable without putting a sink on the rendering hot path.
    /// </summary>
    internal static Action? EventFactoryObserverForTesting { get; set; }

    internal LabelPathDiagnosticEvent(
        long sequence,
        LabelDiagnosticStage stage,
        LabelDiagnosticOutcome outcome,
        LabelDiagnosticReason reason,
        PreparationScopeId? preparation = null,
        LayerTraceId? layer = null,
        DecodedLayerTraceId? decodedLayer = null,
        FeatureTraceId? feature = null,
        PreparedLabelId? prepared = null,
        LabelTraceId? label = null,
        LabelTraceId? blockingLabel = null,
        HostingFrameId? hostingFrame = null,
        UiInvalidationTraceId? invalidation = null,
        UiRenderAttemptId? renderAttempt = null,
        UiFrameEnvelopeId? frameEnvelope = null,
        long? invalidateSequence = null,
        string? assetRequest = null,
        string? resolvedText = null,
        string? groupId = null,
        int? missingCodePoint = null,
        LabelDrawMetrics? drawMetrics = null,
        int count = 0,
        string? detail = null)
    {
        EventFactoryObserverForTesting?.Invoke();
        Sequence = sequence;
        Stage = stage;
        Outcome = outcome;
        Reason = reason;
        Preparation = preparation;
        Layer = layer;
        DecodedLayer = decodedLayer;
        Feature = feature;
        Prepared = prepared;
        Label = label;
        BlockingLabel = blockingLabel;
        HostingFrame = hostingFrame;
        Invalidation = invalidation;
        RenderAttempt = renderAttempt;
        FrameEnvelope = frameEnvelope;
        InvalidateSequence = invalidateSequence;
        AssetRequest = Trim(assetRequest, 256);
        ResolvedText = Trim(resolvedText, 256);
        GroupId = Trim(groupId, 256);
        MissingCodePoint = missingCodePoint;
        DrawMetrics = drawMetrics;
        Count = count;
        Detail = Trim(detail, 256);
    }

    internal long Sequence { get; }
    internal LabelDiagnosticStage Stage { get; }
    internal LabelDiagnosticOutcome Outcome { get; }
    internal LabelDiagnosticReason Reason { get; }
    internal PreparationScopeId? Preparation { get; }
    internal LayerTraceId? Layer { get; }
    internal DecodedLayerTraceId? DecodedLayer { get; }
    internal FeatureTraceId? Feature { get; }
    internal PreparedLabelId? Prepared { get; }
    internal LabelTraceId? Label { get; }
    internal LabelTraceId? BlockingLabel { get; }
    internal HostingFrameId? HostingFrame { get; }
    internal UiInvalidationTraceId? Invalidation { get; }
    internal UiRenderAttemptId? RenderAttempt { get; }
    internal UiFrameEnvelopeId? FrameEnvelope { get; }
    internal long? InvalidateSequence { get; }
    internal string? AssetRequest { get; }
    internal string? ResolvedText { get; }
    internal string? GroupId { get; }
    internal int? MissingCodePoint { get; }
    internal LabelDrawMetrics? DrawMetrics { get; }
    internal int Count { get; }
    internal string? Detail { get; }

    internal LabelPathDiagnosticEvent WithSequence(long sequence) => new(
        sequence,
        Stage,
        Outcome,
        Reason,
        Preparation,
        Layer,
        DecodedLayer,
        Feature,
        Prepared,
        Label,
        BlockingLabel,
        HostingFrame,
        Invalidation,
        RenderAttempt,
        FrameEnvelope,
        InvalidateSequence,
        AssetRequest,
        ResolvedText,
        GroupId,
        MissingCodePoint,
        DrawMetrics,
        Count,
        Detail);

    private static string? Trim(string? value, int maxBytes)
    {
        if (value is null) return null;
        if (value.Length == 0) return string.Empty;
        var builder = new StringBuilder(Math.Min(value.Length, maxBytes));
        var bytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var size = Encoding.UTF8.GetByteCount(rune.ToString());
            if (bytes + size > maxBytes) break;
            builder.Append(rune.ToString());
            bytes += size;
        }

        return builder.ToString();
    }
}

/// <summary>
/// Immutable exact-match filter used only by the opt-in sample label trace.
/// The filter deliberately has no relationship to rendering layer selection;
/// it only decides which diagnostic events the bounded collector retains.
/// </summary>
internal sealed class LabelPathDiagnosticFilter
{
    private readonly HashSet<string> _members;
    private readonly IReadOnlyList<string> _layerIds;

    private LabelPathDiagnosticFilter(IReadOnlyList<string> layerIds)
    {
        ArgumentNullException.ThrowIfNull(layerIds);
        if (layerIds.Count is < 1 or > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(layerIds), "At most 32 layer ids are supported.");
        }

        var snapshot = layerIds.ToArray();
        for (var index = 0; index < snapshot.Length; index++)
        {
            var value = snapshot[index];
            if (string.IsNullOrWhiteSpace(value) || value != value.Trim())
            {
                throw new ArgumentException(
                    "Layer ids must be non-blank values without surrounding whitespace.",
                    nameof(layerIds));
            }

            if (Encoding.UTF8.GetByteCount(value) > 256)
            {
                throw new ArgumentException("Layer ids may be at most 256 UTF-8 bytes.", nameof(layerIds));
            }
        }

        _members = new HashSet<string>(snapshot, StringComparer.Ordinal);
        if (_members.Count != snapshot.Length)
        {
            throw new ArgumentException("Layer ids must not contain duplicates.", nameof(layerIds));
        }

        _layerIds = Array.AsReadOnly(snapshot);
    }

    internal static LabelPathDiagnosticFilter? Create(IReadOnlyList<string>? layerIds)
    {
        if (layerIds is null || layerIds.Count == 0)
        {
            return null;
        }

        return new LabelPathDiagnosticFilter(layerIds);
    }

    internal IReadOnlyList<string> LayerIds => _layerIds;

    /// <summary>
    /// Returns whether the event should be retained and reports whether the
    /// event carried at least one style-layer identity.  An identity-less
    /// event is intentionally retained to preserve frame/asset/UI linkage.
    /// </summary>
    internal bool Matches(
        LabelPathDiagnosticEvent @event,
        out bool hasStyleLayerIdentity)
    {
        ArgumentNullException.ThrowIfNull(@event);
        hasStyleLayerIdentity = false;
        var matched = false;

        if (@event.Layer is { } layer)
        {
            hasStyleLayerIdentity = true;
            matched |= _members.Contains(layer.StyleLayerId);
        }

        if (@event.Feature is { } feature)
        {
            hasStyleLayerIdentity = true;
            matched |= _members.Contains(feature.Layer.StyleLayerId);
        }

        if (@event.Prepared is { } prepared)
        {
            hasStyleLayerIdentity = true;
            matched |= _members.Contains(prepared.Feature.Layer.StyleLayerId);
        }

        if (@event.Label is { } label)
        {
            hasStyleLayerIdentity = true;
            matched |= _members.Contains(label.Prepared.StyleLayerId);
        }

        if (@event.BlockingLabel is { } blockingLabel)
        {
            hasStyleLayerIdentity = true;
            matched |= _members.Contains(blockingLabel.Prepared.StyleLayerId);
        }

        return !hasStyleLayerIdentity || matched;
    }
}

internal sealed class LabelPathDiagnosticSnapshot
{
    internal LabelPathDiagnosticSnapshot(
        long sequence,
        IReadOnlyList<LabelPathDiagnosticEvent> events,
        IReadOnlyDictionary<LabelDiagnosticStage, long> truncated,
        long droppedIdentities,
        long droppedStringBytes,
        bool aborted,
        bool inconclusive,
        LabelPresentationTerminalReason terminalReason = LabelPresentationTerminalReason.None,
        UiFrameEnvelopeId? attachedUiFrameEnvelope = null,
        int attachedDropCount = 0)
    {
        Sequence = sequence;
        Events = new ReadOnlyCollection<LabelPathDiagnosticEvent>(events.ToArray());
        TruncatedEventCount = new ReadOnlyDictionary<LabelDiagnosticStage, long>(
            new Dictionary<LabelDiagnosticStage, long>(truncated));
        DroppedIdentityCount = droppedIdentities;
        DroppedStringBytes = droppedStringBytes;
        Aborted = aborted;
        InconclusiveTruncated = inconclusive;
        TerminalReason = terminalReason;
        AttachedUiFrameEnvelope = attachedUiFrameEnvelope;
        AttachedDropCount = attachedDropCount;
    }

    internal long Sequence { get; }
    internal IReadOnlyList<LabelPathDiagnosticEvent> Events { get; }
    internal IReadOnlyDictionary<LabelDiagnosticStage, long> TruncatedEventCount { get; }
    internal long DroppedIdentityCount { get; }
    internal long DroppedStringBytes { get; }
    internal bool Aborted { get; }
    internal bool InconclusiveTruncated { get; }
    internal LabelPresentationTerminalReason TerminalReason { get; }
    internal UiFrameEnvelopeId? AttachedUiFrameEnvelope { get; }
    internal int AttachedDropCount { get; }

    internal IEnumerable<LabelPathDiagnosticEvent> EventsFor(LabelDiagnosticStage stage) =>
        Events.Where(item => item.Stage == stage);
}

/// <summary>
/// Machine-readable comparison output for the A12 first-divergence gate.
/// Nullable fields are deliberate: a preparation-only snapshot has no
/// HostingFrameId and a truncated comparison is inconclusive rather than a
/// false "no difference" result.
/// </summary>
internal sealed record LabelPathDivergenceReport(
    HostingFrameId? BaselineHostingFrame,
    HostingFrameId? ComparisonHostingFrame,
    string? ComparisonCameraDigest,
    LabelDiagnosticStage? EarliestDivergentStage,
    string? ScopeIdentity,
    LabelTraceId? LabelIdentity,
    LabelDiagnosticOutcome? BaselineOutcome,
    LabelDiagnosticOutcome? ComparisonOutcome,
    LabelDiagnosticReason? ExpectedTerminalReason,
    bool UpstreamStagesEqual,
    bool InconclusiveTruncated,
    long BaselineDroppedIdentities,
    long ComparisonDroppedIdentities,
    long BaselineDroppedStringBytes,
    long ComparisonDroppedStringBytes,
    LabelDiagnosticReason? BaselineReason = null,
    LabelDiagnosticReason? ComparisonReason = null,
    int BaselineUnmatchedCount = 0,
    int ComparisonUnmatchedCount = 0,
    string? SelectedLocus = null,
    string? BaselineScopeIdentityKey = null,
    string? ComparisonScopeIdentityKey = null,
    string? BaselineLabelIdentityKey = null,
    string? ComparisonLabelIdentityKey = null,
    string? BaselineHostingFrameKey = null,
    string? ComparisonHostingFrameKey = null,
    string? ScopeIdentityKey = null,
    string? LabelIdentityKey = null);

/// <summary>Rendering-owned, deterministic first-divergence comparator.</summary>
internal static class LabelPathDivergenceComparer
{
    internal static string CanonicalIdentity(object? value) =>
        SemanticSignature.IdentityCanonical(value);

    internal static string ComparisonIdentityKeyForTesting(object? value) =>
        SemanticSignature.IdentityKey(value);

    /// <summary>
    /// Compares the two immutable presentation bundles.  The bundle frame is
    /// authoritative; event-local frame values are deliberately not used to
    /// manufacture a frame or to make revisions look like a camera change.
    /// </summary>
    internal static LabelPathDivergenceReport Compare(
        PresentationFrameBundle baseline,
        PresentationFrameBundle comparison)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(comparison);

        var baselineSnapshot = baseline.PresentationSnapshot;
        var comparisonSnapshot = comparison.PresentationSnapshot;
        var baselineFrame = baseline.HostingFrame;
        var comparisonFrame = comparison.HostingFrame;
        var inconclusive = IsTruncated(baseline, baselineSnapshot)
            || IsTruncated(comparison, comparisonSnapshot);

        var leftByStage = BuildStageMap(baseline, baselineSnapshot);
        var rightByStage = BuildStageMap(comparison, comparisonSnapshot);
        var stages = leftByStage.Keys
            .Concat(rightByStage.Keys)
            .Distinct()
            .OrderBy(static stage => stage)
            .ToArray();

        foreach (var stage in stages)
        {
            leftByStage.TryGetValue(stage, out var leftLoci);
            rightByStage.TryGetValue(stage, out var rightLoci);
            leftLoci ??= EmptyLocusMap;
            rightLoci ??= EmptyLocusMap;
            var loci = leftLoci.Keys
                .Concat(rightLoci.Keys)
                .Distinct()
                .OrderBy(static locus => locus, EventLocusKeyComparer.Instance)
                .ToArray();

            foreach (var locus in loci)
            {
                leftLoci.TryGetValue(locus, out var leftEvents);
                rightLoci.TryGetValue(locus, out var rightEvents);
                leftEvents ??= EmptyEvents;
                rightEvents ??= EmptyEvents;
                var unmatched = Subtract(leftEvents, rightEvents);
                var reverseUnmatched = Subtract(rightEvents, leftEvents);
                if (unmatched.Count == 0 && reverseUnmatched.Count == 0)
                {
                    continue;
                }

                var leftSelection = unmatched.Count == 0 ? null : unmatched[0];
                var rightSelection = reverseUnmatched.Count == 0 ? null : reverseUnmatched[0];
                return CreateReport(
                    baseline,
                    comparison,
                    stage,
                    locus,
                    leftSelection?.Event,
                    rightSelection?.Event,
                    unmatched.Count,
                    reverseUnmatched.Count,
                    inconclusive);
            }
        }

        return CreateReport(
            baseline,
            comparison,
            stage: null,
            locus: null,
            leftEvent: null,
            rightEvent: null,
            baselineUnmatched: 0,
            comparisonUnmatched: 0,
            inconclusive);
    }

    /// <summary>
    /// Compatibility seam for the original snapshot-only tests.  Production
    /// and the writer use the bundle overload above, but retaining this
    /// overload keeps old internal callers source-compatible.
    /// </summary>
    internal static LabelPathDivergenceReport Compare(
        LabelPathDiagnosticSnapshot baseline,
        LabelPathDiagnosticSnapshot comparison)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(comparison);

        var baselineFrame = FirstHostingFrame(baseline)
            ?? new HostingFrameId(0, 0, 0, string.Empty, string.Empty);
        var comparisonFrame = FirstHostingFrame(comparison)
            ?? new HostingFrameId(0, 0, 0, string.Empty, string.Empty);
        var baselineBundle = new PresentationFrameBundle(
            baseline.Sequence,
            baseline.Sequence,
            baselineFrame,
            baseline,
            Array.Empty<LabelPathDiagnosticSnapshot>(),
            Array.Empty<LabelPathDiagnosticSnapshot>(),
            baseline.InconclusiveTruncated);
        var comparisonBundle = new PresentationFrameBundle(
            comparison.Sequence,
            comparison.Sequence,
            comparisonFrame,
            comparison,
            Array.Empty<LabelPathDiagnosticSnapshot>(),
            Array.Empty<LabelPathDiagnosticSnapshot>(),
            comparison.InconclusiveTruncated);
        return Compare(baselineBundle, comparisonBundle);
    }

    private static readonly Dictionary<EventLocusKey, IReadOnlyList<ComparableEvent>> EmptyLocusMap =
        new Dictionary<EventLocusKey, IReadOnlyList<ComparableEvent>>();

    private static readonly IReadOnlyList<ComparableEvent> EmptyEvents =
        Array.Empty<ComparableEvent>();

    private static bool IsTruncated(
        PresentationFrameBundle bundle,
        LabelPathDiagnosticSnapshot snapshot) =>
        bundle.InconclusiveTruncated
        || bundle.DroppedPendingAccepted > 0
        || snapshot.InconclusiveTruncated
        || snapshot.DroppedIdentityCount > 0
        || snapshot.DroppedStringBytes > 0
        || snapshot.TruncatedEventCount.Values.Any(static count => count > 0);

    private static bool IsTruncated(LabelPathDiagnosticSnapshot snapshot) =>
        snapshot.InconclusiveTruncated
        || snapshot.DroppedIdentityCount > 0
        || snapshot.DroppedStringBytes > 0
        || snapshot.TruncatedEventCount.Values.Any(static count => count > 0);

    private static Dictionary<LabelDiagnosticStage, Dictionary<EventLocusKey, IReadOnlyList<ComparableEvent>>>
        BuildStageMap(
            PresentationFrameBundle bundle,
            LabelPathDiagnosticSnapshot snapshot)
    {
        var result = new Dictionary<LabelDiagnosticStage, Dictionary<EventLocusKey, IReadOnlyList<ComparableEvent>>>();
        foreach (var @event in snapshot.Events)
        {
            var comparable = new ComparableEvent(@event, SemanticSignature.From(@event));
            Add(result, comparable.Locus, comparable);
        }

        // Frame context is an implicit D5b singleton. It is intentionally
        // not appended to the snapshot, so the collector's immutable history
        // remains untouched by comparison.
        var frameLocus = EventLocusKey.FrameContext(
            LabelDiagnosticStage.D5bFrameAsset);
        Add(
            result,
            frameLocus,
            new ComparableEvent(
                null,
                SemanticSignature.FrameContext(
                    bundle.HostingFrame.CameraDigest,
                    bundle.HostingFrame.ViewportDigest)));
        return result;
    }

    private static void Add(
        Dictionary<LabelDiagnosticStage, Dictionary<EventLocusKey, IReadOnlyList<ComparableEvent>>> result,
        EventLocusKey locus,
        ComparableEvent item)
    {
        if (!result.TryGetValue(locus.Stage, out var byLocus))
        {
            byLocus = new Dictionary<EventLocusKey, IReadOnlyList<ComparableEvent>>();
            result.Add(locus.Stage, byLocus);
        }

        if (!byLocus.TryGetValue(locus, out var existing))
        {
            byLocus.Add(locus, new[] { item });
            return;
        }

        byLocus[locus] = existing.Concat(new[] { item }).ToArray();
    }

    private static List<ComparableEvent> Subtract(
        IReadOnlyList<ComparableEvent> baseline,
        IReadOnlyList<ComparableEvent> comparison)
    {
        var remaining = comparison
            .GroupBy(static item => item.Signature)
            .ToDictionary(static group => group.Key, static group => group.Count());
        var unmatched = new List<ComparableEvent>();
        foreach (var item in baseline.OrderBy(static value => value.Signature, SemanticSignatureComparer.Instance))
        {
            if (remaining.TryGetValue(item.Signature, out var count) && count > 0)
            {
                remaining[item.Signature] = count - 1;
            }
            else
            {
                unmatched.Add(item);
            }
        }

        unmatched.Sort(static (left, right) =>
        {
            var signature = SemanticSignatureComparer.Instance.Compare(left.Signature, right.Signature);
            return signature != 0
                ? signature
                : left.Event?.Sequence.CompareTo(right.Event?.Sequence ?? 0) ?? -1;
        });
        return unmatched;
    }

    private static LabelPathDivergenceReport CreateReport(
        PresentationFrameBundle baseline,
        PresentationFrameBundle comparison,
        LabelDiagnosticStage? stage,
        EventLocusKey? locus,
        LabelPathDiagnosticEvent? leftEvent,
        LabelPathDiagnosticEvent? rightEvent,
        int baselineUnmatched,
        int comparisonUnmatched,
        bool inconclusive,
        bool _ = false) =>
        new(
            baseline.HostingFrame,
            comparison.HostingFrame,
            comparison.HostingFrame.CameraDigest,
            stage,
            locus is { Kind: LocusKind.FrameContext }
                ? "FrameContext"
                : ScopeIdentity(leftEvent ?? rightEvent),
            locus is { Kind: LocusKind.FrameContext }
                ? null
                : rightEvent?.Label ?? leftEvent?.Label,
            leftEvent?.Outcome,
            rightEvent?.Outcome,
            ExpectedTerminalReason(leftEvent, rightEvent),
            true,
            inconclusive,
            baseline.PresentationSnapshot.DroppedIdentityCount,
            comparison.PresentationSnapshot.DroppedIdentityCount,
            baseline.PresentationSnapshot.DroppedStringBytes,
            comparison.PresentationSnapshot.DroppedStringBytes,
            leftEvent?.Reason,
            rightEvent?.Reason,
            baselineUnmatched,
            comparisonUnmatched,
            locus is { Kind: LocusKind.FrameContext }
                ? "FrameContext"
                : ScopeIdentity(leftEvent ?? rightEvent),
            locus is { Kind: LocusKind.FrameContext }
                ? null
                : IdentityKeyForScope(leftEvent),
            locus is { Kind: LocusKind.FrameContext }
                ? null
                : IdentityKeyForScope(rightEvent),
            IdentityKey(leftEvent?.Label),
            IdentityKey(rightEvent?.Label),
            SemanticSignature.IdentityKey(baseline.HostingFrame),
            SemanticSignature.IdentityKey(comparison.HostingFrame),
            locus is { Kind: LocusKind.FrameContext }
                ? null
                : IdentityKeyForScope(leftEvent ?? rightEvent),
            IdentityKey(leftEvent?.Label ?? rightEvent?.Label));

    private sealed class ComparableEvent(
        LabelPathDiagnosticEvent? @event,
        SemanticSignature signature)
    {
        internal LabelPathDiagnosticEvent? Event { get; } = @event;
        internal SemanticSignature Signature { get; } = signature;
        internal EventLocusKey Locus { get; } = EventLocusKey.For(@event, signature);
    }

    private enum LocusKind
    {
        Label = 0,
        Prepared = 1,
        Feature = 2,
        Layer = 3,
        DecodedLayer = 4,
        Preparation = 5,
        AssetRequest = 6,
        FrameContext = 7,
    }

    private readonly record struct EventLocusKey(
        LabelDiagnosticStage Stage,
        LocusKind Kind,
        PreparationScopeId? Preparation,
        LayerTraceId? Layer,
        DecodedLayerTraceId? DecodedLayer,
        FeatureTraceId? Feature,
        PreparedLabelId? Prepared,
        LabelTraceId? Label,
        string? AssetRequest)
    {
        internal static EventLocusKey For(
            LabelPathDiagnosticEvent? @event,
            SemanticSignature signature)
        {
            if (@event is null)
            {
                return FrameContext(
                    LabelDiagnosticStage.D5bFrameAsset);
            }

            if (@event.Label is { } label)
            {
                return new(@event.Stage, LocusKind.Label, null, null, null, null, null, label, null);
            }

            if (@event.Prepared is { } prepared)
            {
                return new(@event.Stage, LocusKind.Prepared, null, null, null, null, prepared, null, null);
            }

            if (@event.Feature is { } feature)
            {
                return new(@event.Stage, LocusKind.Feature, null, null, null, feature, null, null, null);
            }

            if (@event.Layer is { } layer)
            {
                return new(@event.Stage, LocusKind.Layer, null, layer, null, null, null, null, null);
            }

            if (@event.DecodedLayer is { } decoded)
            {
                return new(@event.Stage, LocusKind.DecodedLayer, null, null, decoded, null, null, null, null);
            }

            if (@event.Preparation is { } preparation)
            {
                return new(@event.Stage, LocusKind.Preparation, preparation, null, null, null, null, null, null);
            }

            if (@event.AssetRequest is { } asset)
            {
                return new(@event.Stage, LocusKind.AssetRequest, null, null, null, null, null, null, asset);
            }

            return new(@event.Stage, LocusKind.FrameContext, null, null, null, null, null, null, null);
        }

        internal static EventLocusKey FrameContext(
            LabelDiagnosticStage stage) =>
            new(stage, LocusKind.FrameContext, null, null, null, null, null, null, null);

        internal string SortKey =>
            SemanticSignature.ComposeKey(
                ((int)Stage).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ((int)Kind).ToString(System.Globalization.CultureInfo.InvariantCulture),
                Canonical(Preparation),
                Canonical(Layer),
                Canonical(DecodedLayer),
                Canonical(Feature),
                Canonical(Prepared),
                Canonical(Label),
                AssetRequest);

        private static string? Canonical<T>(T? value) where T : struct =>
            value is null ? null : SemanticSignature.IdentityKey(value.Value);
    }

    private sealed record SemanticSignature(string Key)
    {
        internal static SemanticSignature From(LabelPathDiagnosticEvent @event) =>
            new(BuildEventKey(@event));

        internal static SemanticSignature FrameContext(string cameraDigest, string viewportDigest) =>
            new(ComposeKey("FrameContext", cameraDigest, viewportDigest));

        private static string BuildEventKey(LabelPathDiagnosticEvent @event)
        {
            var builder = new StringBuilder();
            Add(builder, "stage", (int)@event.Stage);
            Add(builder, "outcome", (int)@event.Outcome);
            Add(builder, "reason", (int)@event.Reason);
            Add(builder, "preparation", @event.Preparation);
            Add(builder, "layer", @event.Layer);
            Add(builder, "decoded", @event.DecodedLayer);
            Add(builder, "feature", @event.Feature);
            Add(builder, "prepared", @event.Prepared);
            Add(builder, "label", @event.Label);
            Add(builder, "blocking", @event.BlockingLabel);
            // The bundle HostingFrame is the sole frame-context source. Do
            // not include event-local generation/revision values here.
            Add(builder, "assetRequest", @event.AssetRequest);
            Add(builder, "resolvedText", @event.ResolvedText);
            Add(builder, "groupId", @event.GroupId);
            Add(builder, "missingCodePoint", @event.MissingCodePoint);
            Add(builder, "drawMetrics", @event.DrawMetrics);
            Add(builder, "count", @event.Count);
            Add(builder, "detail", @event.Detail);
            return builder.ToString();
        }

        private static void Add(StringBuilder builder, string name, object? value)
        {
            AppendPart(builder, name);
            AppendPart(builder, IdentityKey(value));
        }

        internal static string ComposeKey(params string?[] parts)
        {
            var builder = new StringBuilder();
            foreach (var part in parts)
            {
                AppendPart(builder, part);
            }

            return builder.ToString();
        }

        private static void AppendPart(StringBuilder builder, string? value)
        {
            if (value is null)
            {
                builder.Append("-1:");
                return;
            }

            builder.Append(value.Length)
                .Append(':')
                .Append(value);
        }

        internal static string IdentityCanonical(object? value) => value switch
        {
            null => "<null>",
            PreparationScopeId preparation =>
                $"{Escape(preparation.SourceId)}/{preparation.CanonicalTile.Z}/{preparation.CanonicalTile.X}/{preparation.CanonicalTile.Y}/{preparation.ContentRevision.Value}/{preparation.StyleRevision}",
            LayerTraceId layer =>
                $"{Escape(IdentityCanonical(layer.Preparation))}/{Escape(layer.StyleLayerId)}/{layer.DocumentLayerIndex}/{Escape(layer.SourceLayer)}",
            DecodedLayerTraceId decoded =>
                $"{Escape(IdentityCanonical(decoded.Preparation))}/{decoded.DecodedLayerOrdinal}/{Escape(decoded.DecodedLayerName)}",
            FeatureTraceId feature =>
                $"{Escape(IdentityCanonical(feature.Layer))}/{feature.FeatureStableOrdinal}",
            PreparedLabelId prepared =>
                $"{Escape(IdentityCanonical(prepared.Feature))}/{prepared.LabelInstanceOrdinal}",
            CompositeSourceIdentity source =>
                $"{source.BindingId:D}/{Escape(source.SourceId)}",
            CompositeLabelIdentity composite =>
                $"{Escape(IdentityCanonical(composite.Source))}/{Escape(IdentityCanonical(composite.Prepared))}",
            LabelTraceId label =>
                $"{Escape(IdentityCanonical(label.CompositeIdentity))}/{Escape(IdentityCanonical(label.Prepared))}/{label.Placement.Tile.Z}/{label.Placement.Tile.X}/{label.Placement.Tile.Y}/{label.Placement.Wrap}/{(int)label.PresentationOrigin}/{(int)label.Role}",
            UiInvalidationTraceId invalidation =>
                $"{invalidation.ControllerInstanceId}/{invalidation.ApplyEpoch}/{invalidation.ReadyNotificationSequence}/{invalidation.NotificationEpoch}/{invalidation.HandleGeneration}/{invalidation.SessionGeneration}/{invalidation.SubmissionRevision}",
            UiRenderAttemptId attempt =>
                $"{attempt.ControllerEpoch}/{attempt.RenderSequence}/{attempt.FirstInvalidateSequence?.ToString() ?? "<null>"}/{attempt.LastInvalidateSequence?.ToString() ?? "<null>"}/{attempt.InvalidateCount}/{attempt.DroppedPendingAcceptedSincePreviousRender}",
            HostingFrameId frame =>
                $"{frame.Generation}/{frame.SubmissionRevision}/{frame.PresentationRevision}/{Escape(frame.CameraDigest)}/{Escape(frame.ViewportDigest)}",
            UiFrameEnvelopeId envelope =>
                $"{IdentityCanonical(envelope.RenderAttempt)}/{IdentityCanonical(envelope.HostingFrame)}",
            LabelDrawMetrics metrics =>
                FormattableString.Invariant($"{metrics.Left:R}/{metrics.Top:R}/{metrics.Right:R}/{metrics.Bottom:R}/{metrics.AlphaWork:R}"),
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
        };

        private static string Escape(string value) =>
            value.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace(";", "\\;", StringComparison.Ordinal)
                .Replace("=", "\\=", StringComparison.Ordinal);

        internal static string IdentityKey(object? value) => value switch
        {
            null => "<null>",
            PreparationScopeId preparation => ComposeKey(
                nameof(PreparationScopeId),
                preparation.SourceId,
                preparation.CanonicalTile.Z.ToString(System.Globalization.CultureInfo.InvariantCulture),
                preparation.CanonicalTile.X.ToString(System.Globalization.CultureInfo.InvariantCulture),
                preparation.CanonicalTile.Y.ToString(System.Globalization.CultureInfo.InvariantCulture),
                preparation.ContentRevision.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                preparation.StyleRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            LayerTraceId layer => ComposeKey(
                nameof(LayerTraceId),
                IdentityKey(layer.Preparation),
                layer.StyleLayerId,
                layer.DocumentLayerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                layer.SourceLayer),
            DecodedLayerTraceId decoded => ComposeKey(
                nameof(DecodedLayerTraceId),
                IdentityKey(decoded.Preparation),
                decoded.DecodedLayerOrdinal.ToString(System.Globalization.CultureInfo.InvariantCulture),
                decoded.DecodedLayerName),
            FeatureTraceId feature => ComposeKey(
                nameof(FeatureTraceId),
                IdentityKey(feature.Layer),
                feature.FeatureStableOrdinal.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            PreparedLabelId prepared => ComposeKey(
                nameof(PreparedLabelId),
                IdentityKey(prepared.Feature),
                prepared.LabelInstanceOrdinal.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            CompositeSourceIdentity source => ComposeKey(
                nameof(CompositeSourceIdentity),
                source.BindingId.ToString("D", System.Globalization.CultureInfo.InvariantCulture),
                source.SourceId),
            CompositeLabelIdentity composite => ComposeKey(
                nameof(CompositeLabelIdentity),
                IdentityKey(composite.Source),
                IdentityKey(composite.Prepared)),
            LabelTraceId label => ComposeKey(
                nameof(LabelTraceId),
                IdentityKey(label.CompositeIdentity),
                IdentityKey(label.Prepared),
                label.Placement.Tile.Z.ToString(System.Globalization.CultureInfo.InvariantCulture),
                label.Placement.Tile.X.ToString(System.Globalization.CultureInfo.InvariantCulture),
                label.Placement.Tile.Y.ToString(System.Globalization.CultureInfo.InvariantCulture),
                label.Placement.Wrap.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ((int)label.PresentationOrigin).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ((int)label.Role).ToString(System.Globalization.CultureInfo.InvariantCulture)),
            UiInvalidationTraceId invalidation => ComposeKey(
                nameof(UiInvalidationTraceId),
                invalidation.ControllerInstanceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                invalidation.ApplyEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture),
                invalidation.ReadyNotificationSequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
                invalidation.NotificationEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture),
                invalidation.HandleGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
                invalidation.SessionGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
                invalidation.SubmissionRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            UiRenderAttemptId attempt => ComposeKey(
                nameof(UiRenderAttemptId),
                attempt.ControllerEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture),
                attempt.RenderSequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
                attempt.FirstInvalidateSequence?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                attempt.LastInvalidateSequence?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                attempt.InvalidateCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                attempt.DroppedPendingAcceptedSincePreviousRender.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            HostingFrameId frame => ComposeKey(
                nameof(HostingFrameId),
                frame.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
                frame.SubmissionRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                frame.PresentationRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                frame.CameraDigest,
                frame.ViewportDigest),
            UiFrameEnvelopeId envelope => ComposeKey(
                nameof(UiFrameEnvelopeId),
                IdentityKey(envelope.RenderAttempt),
                IdentityKey(envelope.HostingFrame)),
            LabelDrawMetrics metrics => ComposeKey(
                nameof(LabelDrawMetrics),
                FormattableString.Invariant($"{metrics.Left:R}"),
                FormattableString.Invariant($"{metrics.Top:R}"),
                FormattableString.Invariant($"{metrics.Right:R}"),
                FormattableString.Invariant($"{metrics.Bottom:R}"),
                FormattableString.Invariant($"{metrics.AlphaWork:R}")),
            _ => ComposeKey(
                value.GetType().FullName,
                Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)),
        };
    }

    private sealed class SemanticSignatureComparer : IComparer<SemanticSignature>
    {
        internal static SemanticSignatureComparer Instance { get; } = new();
        public int Compare(SemanticSignature? x, SemanticSignature? y) =>
            StringComparer.Ordinal.Compare(x?.Key, y?.Key);
    }

    private sealed class EventLocusKeyComparer : IComparer<EventLocusKey>
    {
        internal static EventLocusKeyComparer Instance { get; } = new();
        public int Compare(EventLocusKey x, EventLocusKey y) =>
            StringComparer.Ordinal.Compare(x.SortKey, y.SortKey);
    }

    private static HostingFrameId? FirstHostingFrame(LabelPathDiagnosticSnapshot snapshot) =>
        snapshot.Events
            .Select(static item => item.HostingFrame)
            .FirstOrDefault(static frame => frame is not null);

    private static string? ScopeIdentity(LabelPathDiagnosticEvent? @event)
    {
        if (@event is null) return null;
        if (@event.HostingFrame is not null
            && @event.Label is null
            && @event.Prepared is null
            && @event.Feature is null
            && @event.Layer is null
            && @event.DecodedLayer is null
            && @event.Preparation is null
            && @event.AssetRequest is null
            && @event.Invalidation is null
            && @event.RenderAttempt is null)
        {
            return "Frame";
        }

        return SemanticSignature.IdentityCanonical(ScopeIdentityValue(@event));
    }

    private static string? IdentityKeyForScope(LabelPathDiagnosticEvent? @event) =>
        @event is null ? null : SemanticSignature.IdentityKey(ScopeIdentityValue(@event));

    private static object? ScopeIdentityValue(LabelPathDiagnosticEvent @event)
    {
        if (@event.Label is { } label) return label;
        if (@event.Prepared is { } prepared) return prepared;
        if (@event.Feature is { } feature) return feature;
        if (@event.Layer is { } layer) return layer;
        if (@event.DecodedLayer is { } decoded) return decoded;
        if (@event.Preparation is { } preparation) return preparation;
        if (@event.AssetRequest is { } asset) return asset;
        if (@event.HostingFrame is { } frame) return frame;
        if (@event.Invalidation is { } invalidation) return invalidation;
        if (@event.RenderAttempt is { } attempt) return attempt;
        return null;
    }

    private static string? IdentityKey<T>(T? value) where T : struct =>
        value is null ? null : SemanticSignature.IdentityKey(value.Value);

    private static LabelDiagnosticReason? ExpectedTerminalReason(
        LabelPathDiagnosticEvent? left,
        LabelPathDiagnosticEvent? right)
    {
        var candidate = right ?? left;
        if (candidate is null)
        {
            return null;
        }

        return candidate.Outcome is LabelDiagnosticOutcome.Terminal
            or LabelDiagnosticOutcome.NoFrame
            or LabelDiagnosticOutcome.NoRenderBeforeRetire
            or LabelDiagnosticOutcome.ExecutionFailed
            or LabelDiagnosticOutcome.DisposedBeforeExecution
            ? candidate.Reason
            : null;
    }

    private static string Signature(LabelPathDiagnosticEvent @event) =>
        string.Join(
            "|",
            (int)@event.Stage,
            (int)@event.Outcome,
            (int)@event.Reason,
            @event.Preparation,
            @event.Layer,
            @event.DecodedLayer,
            @event.Feature,
            @event.Prepared,
            @event.Label,
            @event.BlockingLabel,
            @event.HostingFrame is { } frame
                ? $"{frame.CameraDigest}|{frame.ViewportDigest}"
                : null,
            @event.Invalidation,
            @event.RenderAttempt,
            @event.FrameEnvelope,
            @event.InvalidateSequence,
            @event.AssetRequest,
            @event.ResolvedText,
            @event.GroupId,
            @event.MissingCodePoint,
            @event.DrawMetrics,
            @event.Count,
            @event.Detail);
}

/// <summary>Opaque token returned by the collector's bounded scope admission.</summary>
internal abstract class LabelPathScope : IDisposable
{
    private readonly LabelPathDiagnosticCollector? _owner;
    private int _completed;

    protected LabelPathScope(LabelPathDiagnosticCollector? owner, long id)
    {
        _owner = owner;
        Id = id;
    }

    internal long Id { get; }
    internal bool IsNoOp => _owner is null;

    internal void Record(LabelPathDiagnosticEvent @event)
    {
        if (Interlocked.CompareExchange(ref _completed, 0, 0) != 0) return;
        _owner?.TryRecord(this, @event);
    }

    internal void Complete() => Finish(abort: false);
    internal void Abort() => Finish(abort: true);

    internal void CompletePresentation(LabelPresentationTerminalReason reason) =>
        Finish(false, reason);

    internal void AbortPresentation(LabelPresentationTerminalReason reason) =>
        Finish(true, reason);

    private void Finish(bool abort, LabelPresentationTerminalReason reason = LabelPresentationTerminalReason.None)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        try
        {
            _owner?.Complete(this, abort, reason);
        }
        finally
        {
            OnFinished();
        }
    }

    protected virtual void OnFinished()
    {
    }

    public void Dispose() => Complete();
}

internal sealed class LabelPathPreparationScope : LabelPathScope
{
    internal LabelPathPreparationScope(LabelPathDiagnosticCollector? owner, long id, PreparationScopeId identity)
        : base(owner, id) => Identity = identity;

    internal PreparationScopeId Identity { get; }
}

internal sealed class LabelPathPresentationScope : LabelPathScope
{
    private LabelPathPresentationLease? _lease;

    internal LabelPathPresentationScope(
        LabelPathDiagnosticCollector? owner,
        long id,
        HostingFrameId identity,
        LabelPathPresentationLease? lease = null)
        : base(owner, id)
    {
        Identity = identity;
        _lease = lease;
    }

    internal HostingFrameId Identity { get; }
    internal LabelPathPresentationLease? Lease => Volatile.Read(ref _lease);

    protected override void OnFinished()
    {
        Interlocked.Exchange(ref _lease, null)?.Retire();
    }
}

/// <summary>
/// Lifetime token for one active presentation scope.  Repeat diagnostics use
/// this token as a weak marker key so a completed presentation releases all
/// frame-local state even when the same <see cref="HostingFrameId"/> is later
/// reused by a new presentation.
/// </summary>
internal sealed class LabelPathPresentationLease
{
    private int _active = 1;

    internal LabelPathPresentationLease(HostingFrameId identity) => Identity = identity;

    internal HostingFrameId Identity { get; }
    internal bool IsActive => Volatile.Read(ref _active) != 0;

    internal void Retire() => Interlocked.Exchange(ref _active, 0);
}

/// <summary>Record-only view passed to planner/backend code.</summary>
internal sealed class LabelPathPresentationRecordHandle
{
    private readonly LabelPathDiagnosticCollector? _collector;
    private readonly LabelPathPresentationLease? _lease;

    internal LabelPathPresentationRecordHandle(
        LabelPathDiagnosticCollector? collector,
        LabelPathPresentationLease? lease,
        HostingFrameId identity)
    {
        _collector = collector;
        _lease = lease;
        Identity = identity;
    }

    internal HostingFrameId Identity { get; }
    internal bool IsNoOp => _collector is null;

    internal void Record(
        LabelDiagnosticOutcome outcome,
        LabelDiagnosticReason reason,
        int count = 0,
        string? detail = null) =>
        RecordCore(outcome, reason, count, detail);

    private void RecordCore(
        LabelDiagnosticOutcome outcome,
        LabelDiagnosticReason reason,
        int count,
        string? detail)
    {
        if (_collector is not null && _lease is not null)
        {
            _collector.RecordFrame(_lease, outcome, reason, count: count, detail: detail);
        }
    }
}

/// <summary>
/// Terminal capability held by MapSession until MapFrame construction has
/// succeeded. Adoption is the single ownership move to the caller-owned frame.
/// </summary>
internal sealed class LabelPathPresentationTerminalCapability
{
    private readonly LabelPathPresentationScope _scope;
    private int _adopted;

    internal LabelPathPresentationTerminalCapability(LabelPathPresentationScope scope)
    {
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        RecordHandle = new LabelPathPresentationRecordHandle(null, scope.Lease, scope.Identity);
    }

    internal HostingFrameId Identity => _scope.Identity;
    internal LabelPathPresentationLease? Lease => _scope.Lease;
    internal LabelPathPresentationRecordHandle RecordHandle { get; }

    internal LabelPathPresentationTerminalCapability(
        LabelPathPresentationScope scope,
        LabelPathDiagnosticCollector? collector)
        : this(scope)
    {
        RecordHandle = new LabelPathPresentationRecordHandle(collector, scope.Lease, scope.Identity);
    }

    internal LabelPathPresentationScope? AdoptPresentationLifetime()
    {
        if (Interlocked.Exchange(ref _adopted, 1) != 0) return null;
        return _scope;
    }

    internal void Abort(LabelPresentationTerminalReason reason)
    {
        if (Volatile.Read(ref _adopted) == 0)
        {
            _scope.AbortPresentation(reason);
        }
    }
}

internal sealed class LabelPathUiScope : LabelPathScope
{
    internal LabelPathUiScope(LabelPathDiagnosticCollector? owner, long id, UiRenderAttemptId identity)
        : base(owner, id) => Identity = identity;

    internal UiRenderAttemptId Identity { get; }
}

/// <summary>
/// Rendering-owned bounded event collector.  It never invokes sample code
/// while a rendering gate is held; consumers dequeue immutable snapshots later.
/// </summary>
internal sealed class LabelPathDiagnosticCollector
{
    internal const int MaxEventsPerScope = 16_384;
    internal const int MaxDistinctIdentitiesPerScope = 4_096;
    internal const int MaxUtf8StringBytesPerScope = 1 * 1024 * 1024;
    internal const int MaxCompletedFrameSnapshots = 8;
    internal const int MaxPendingWriterSnapshots = 2;
    internal const int MaxActivePreparationScopes = 64;
    internal const int MaxRetainedPreparationScopes = 64;
    internal const int MaxRetainedAssetStates = 1_024;
    internal const int MaxActivePresentationScopes = 8;
    internal const int MaxRetainedUiInvalidations = 256;
    internal const int MaxCompletedUiLifecycleRecords = 256;
    private const int MaxPresentationControls = 256;
    internal const int MaxActiveUiOperations = 8;

    private readonly LabelPathDiagnosticFilter? _layerFilter;
    private readonly object _gate = new();
    private readonly Dictionary<long, MutableScope> _active = [];
    private readonly LinkedList<LabelPathDiagnosticSnapshot> _completed = [];
    private readonly LinkedList<LabelPathDiagnosticSnapshot> _completedPreparation = [];
    private readonly LinkedList<LabelPathDiagnosticSnapshot> _completedPresentation = [];
    private readonly LinkedList<LabelPathDiagnosticSnapshot> _completedUi = [];
    private readonly LinkedList<LabelPathDiagnosticSnapshot> _completedRetiredUi = [];
    private readonly LinkedList<LabelPathDiagnosticSnapshot> _completedAsset = [];
    private readonly Queue<LabelPathDiagnosticSnapshot> _writerQueue = [];
    private readonly Dictionary<LabelDiagnosticStage, long> _globalTruncated = [];
    private readonly Dictionary<LabelDiagnosticStage, long> _filteredEvents = [];
    private TaskCompletionSource _completedSignal =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _exportWakePending;
    private bool _exportWakeDispatchScheduled;
    private readonly LinkedList<LabelPathDiagnosticSnapshot> _retainedPreparation = [];
    private readonly LinkedList<LabelPathDiagnosticSnapshot> _retainedPresentation = [];
    private readonly LinkedList<LabelPathDiagnosticSnapshot> _retainedUiInvalidations = [];
    private readonly LinkedList<LabelPathDiagnosticSnapshot> _retainedRetiredUi = [];
    private readonly LinkedList<LabelPathDiagnosticSnapshot> _retainedAssetStates = [];
    private readonly List<PresentationFrameBundle> _presentationBundles = [];
    private readonly Queue<UiInvalidationTraceId> _pendingUiOrder = [];
    private bool _retired;
    private long _nextScopeId;
    private long _nextEventSequence;
    private long _nextSnapshotSequence;
    private long _droppedFrameCount;
    private long _droppedIdentityCount;
    private long _droppedStringBytes;
    private long _abortedFrameCount;
    private long _droppedPreparationScopeCount;
    private long _droppedPresentationScopeCount;
    private long _droppedUiOperationCount;
    private long _filteredPreparationScopeCount;
    private long _collectorRetiredPresentationCount;
    private readonly List<PresentationControlRecord> _presentationControls = [];
    private readonly Queue<UiRenderAttemptId> _noOpUiAttempts = [];
    private long _noOpUiHighWatermark;
    private readonly Dictionary<UiInvalidationTraceId, UiInvalidationAdmissionToken> _pendingUi = [];
    private long _droppedPendingUiCount;
    private long _droppedCompletedUiHistoryCount;
    private long _unjoinedUiEnvelopeCount;
    private long _retiredByDetachCount;
    private long _retiredBySourceCount;
    private long _retiredByStyleCount;
    private long _retiredByBindingCount;
    private long _retiredByDisposeCount;
    private long _retiredByCollectorCount;
    private long _lastRetiredEpoch;
    private LabelDiagnosticReason _lastRetirementReason;
    private long _retiredPendingDropCount;
    private long _lastRetiredPendingDropCount;
    private UiInvalidationTraceId? _lastDroppedPendingAccepted;
    private UiRenderAttemptId? _lastDroppedUiOperation;
    private LabelPresentationTerminalReason _lastPresentationControlReason;
    private long _exportRevision;

    internal LabelPathDiagnosticCollector(LabelPathDiagnosticFilter? layerFilter = null) =>
        _layerFilter = layerFilter;

    internal bool IsRetired { get { lock (_gate) return _retired; } }
    internal int ActiveScopeCount { get { lock (_gate) return _active.Count; } }
    internal int ActiveUiOperationCount
    {
        get
        {
            lock (_gate) return CountActiveLocked(LabelDiagnosticStage.D10Ui);
        }
    }
    internal int CompletedSnapshotCount { get { lock (_gate) return _completed.Count; } }
    internal int PendingWriterSnapshotCount { get { lock (_gate) return _writerQueue.Count; } }
    internal int RetainedPreparationScopeCount { get { lock (_gate) return _retainedPreparation.Count; } }
    internal int RetainedPresentationScopeCount { get { lock (_gate) return _retainedPresentation.Count; } }
    internal int RetainedUiInvalidationCount { get { lock (_gate) return _retainedUiInvalidations.Count; } }
    internal int RetainedAssetStateCount { get { lock (_gate) return _retainedAssetStates.Count; } }
    internal long DroppedFrameCount => Interlocked.Read(ref _droppedFrameCount);
    internal long AbortedFrameCount => Interlocked.Read(ref _abortedFrameCount);
    internal long DroppedPreparationScopeCount => Interlocked.Read(ref _droppedPreparationScopeCount);
    internal long DroppedPresentationScopeCount => Interlocked.Read(ref _droppedPresentationScopeCount);
    internal long DroppedUiOperationCount => Interlocked.Read(ref _droppedUiOperationCount);
    internal long FilteredPreparationScopeCount => Interlocked.Read(ref _filteredPreparationScopeCount);
    internal bool HasLayerFilter => _layerFilter is not null;
    internal IReadOnlyList<string> LayerFilterIds =>
        _layerFilter?.LayerIds ?? Array.Empty<string>();
    internal long CollectorRetiredPresentationCount => Interlocked.Read(ref _collectorRetiredPresentationCount);
    internal long DroppedPendingUiCount => Interlocked.Read(ref _droppedPendingUiCount);
    internal long DroppedCompletedUiHistoryCount => Interlocked.Read(ref _droppedCompletedUiHistoryCount);
    internal long UnjoinedUiEnvelopeCount => Interlocked.Read(ref _unjoinedUiEnvelopeCount);
    internal long ExportRevision { get { lock (_gate) return _exportRevision; } }
    internal int PendingUiEntryCount { get { lock (_gate) return _pendingUi.Count; } }
    internal int NoOpUiRetentionCount { get { lock (_gate) return _noOpUiAttempts.Count; } }
    internal IReadOnlyList<PresentationControlRecord> PresentationControls
    {
        get { lock (_gate) return _presentationControls.ToArray(); }
    }
    internal IReadOnlyDictionary<LabelDiagnosticStage, long> FilteredEventCounts
    {
        get { lock (_gate) return new Dictionary<LabelDiagnosticStage, long>(_filteredEvents); }
    }

    internal LabelPathDiagnosticExport GetExport()
    {
        lock (_gate)
        {
            var bundles = _presentationBundles.ToArray();
            var ui = _completedUi.ToArray();
            var retiredUi = _completedRetiredUi.ToArray();
            var presentationControls = _presentationControls.ToArray();
            var uiControl = new UiControlStateSnapshot(
                _droppedPendingUiCount,
                _droppedCompletedUiHistoryCount,
                _droppedUiOperationCount,
                _unjoinedUiEnvelopeCount,
                _retiredByDetachCount,
                _retiredBySourceCount,
                _retiredByStyleCount,
                _retiredByBindingCount,
                _retiredByDisposeCount,
                _retiredByCollectorCount,
                _lastRetiredEpoch,
                _lastRetirementReason,
                _retiredPendingDropCount,
                _lastRetiredPendingDropCount,
                _lastDroppedPendingAccepted,
                _lastDroppedUiOperation,
                _lastPresentationControlReason);
            var presentationControl = new PresentationControlStateSnapshot(
                SumPresentationControls(LabelPresentationTerminalReason.FrameBuildAborted),
                SumPresentationControls(LabelPresentationTerminalReason.FrameUnavailable),
                SumPresentationControls(LabelPresentationTerminalReason.ConstructorFailure),
                SumPresentationControls(LabelPresentationTerminalReason.DroppedPresentationScope),
                SumPresentationControls(LabelPresentationTerminalReason.CollectorRetired),
                LastPresentationControl(LabelPresentationTerminalReason.FrameBuildAborted),
                LastPresentationControl(LabelPresentationTerminalReason.FrameUnavailable),
                LastPresentationControl(LabelPresentationTerminalReason.ConstructorFailure),
                LastPresentationControl(LabelPresentationTerminalReason.DroppedPresentationScope),
                LastPresentationControl(LabelPresentationTerminalReason.CollectorRetired));
            var inconclusive = bundles.Any(static bundle => bundle.InconclusiveTruncated)
                || ui.Any(static snapshot => snapshot.InconclusiveTruncated)
                || retiredUi.Any(static snapshot => snapshot.InconclusiveTruncated)
                || _droppedPendingUiCount != 0
                || _droppedCompletedUiHistoryCount != 0
                || _droppedUiOperationCount != 0
                || _unjoinedUiEnvelopeCount != 0
                || _retiredPendingDropCount != 0;
            return new LabelPathDiagnosticExport(
                _exportRevision,
                bundles,
                ui,
                retiredUi,
                presentationControls,
                uiControl,
                presentationControl,
                inconclusive);
        }
    }

    private long SumPresentationControls(LabelPresentationTerminalReason reason) =>
        _presentationControls
            .Where(control => control.Reason == reason)
            .Sum(static control => control.Count);

    private HostingFrameId? LastPresentationControl(LabelPresentationTerminalReason reason) =>
        _presentationControls.LastOrDefault(control => control.Reason == reason).HostingFrame;

    internal LabelPathPreparationScope BeginPreparation(PreparationScopeId identity)
    {
        lock (_gate)
        {
            if (_retired)
                return new LabelPathPreparationScope(null, 0, identity);
            if (CountActiveLocked(LabelDiagnosticStage.D1Style) >= MaxActivePreparationScopes)
            {
                SaturatingIncrement(ref _droppedPreparationScopeCount);
                return new LabelPathPreparationScope(null, 0, identity);
            }
            var id = checked(++_nextScopeId);
            _active.Add(id, new MutableScope(id, ScopeKind.Preparation, identity, null, null));
            return new LabelPathPreparationScope(this, id, identity);
        }
    }

    internal LabelPathPresentationScope BeginPresentation(HostingFrameId identity)
    {
        lock (_gate)
        {
            if (_retired)
                return new LabelPathPresentationScope(null, 0, identity);
            if (CountActiveLocked(LabelDiagnosticStage.D5bFrameAsset) >= MaxActivePresentationScopes)
            {
                SaturatingIncrement(ref _droppedPresentationScopeCount);
                AddPresentationControlLocked(new PresentationControlRecord(
                    LabelPresentationTerminalReason.DroppedPresentationScope,
                    identity));
                return new LabelPathPresentationScope(null, 0, identity);
            }
            var id = checked(++_nextScopeId);
            var lease = new LabelPathPresentationLease(identity);
            _active.Add(
                id,
                new MutableScope(id, ScopeKind.Presentation, null, identity, null)
                {
                    PresentationLease = lease,
                });
            return new LabelPathPresentationScope(this, id, identity, lease);
        }
    }

    internal bool TryGetPresentationLease(
        HostingFrameId identity,
        out LabelPathPresentationLease? lease)
    {
        lock (_gate)
        {
            foreach (var scope in _active.Values)
            {
                if (scope.Kind != ScopeKind.Presentation
                    || scope.Presentation != identity
                    || scope.PresentationLease is not { IsActive: true } active)
                {
                    continue;
                }

                lease = active;
                return true;
            }
        }

        lease = null;
        return false;
    }

    internal LabelPathUiScope BeginUi(UiRenderAttemptId identity)
    {
        lock (_gate)
        {
            if (_retired)
                return new LabelPathUiScope(null, 0, identity);
            if (CountActiveLocked(LabelDiagnosticStage.D10Ui) >= MaxActiveUiOperations)
            {
                SaturatingIncrement(ref _droppedUiOperationCount);
                _lastDroppedUiOperation = identity;
                _noOpUiHighWatermark = Math.Max(_noOpUiHighWatermark, identity.RenderSequence);
                _noOpUiAttempts.Enqueue(identity);
                while (_noOpUiAttempts.Count > MaxActiveUiOperations)
                {
                    _noOpUiAttempts.Dequeue();
                }
                IncrementExportRevisionLocked();
                return new LabelPathUiScope(null, 0, identity);
            }
            var id = checked(++_nextScopeId);
            _active.Add(id, new MutableScope(id, ScopeKind.Ui, null, null, identity));
            return new LabelPathUiScope(this, id, identity);
        }
    }

    internal UiInvalidationAdmissionToken? AdmitUiInvalidation(UiInvalidationTraceId identity)
    {
        lock (_gate)
        {
            if (_retired || _pendingUi.ContainsKey(identity)) return null;
            if (_pendingUi.Count >= MaxRetainedUiInvalidations)
            {
                while (_pendingUiOrder.Count > 0)
                {
                    var oldest = _pendingUiOrder.Dequeue();
                    if (_pendingUi.Remove(oldest, out var dropped))
                    {
                        dropped.State = UiCanonicalEntryState.Dropped;
                        SaturatingIncrement(ref _droppedPendingUiCount);
                        _lastDroppedPendingAccepted = oldest;
                        IncrementExportRevisionLocked();
                        break;
                    }
                }
            }

            var token = new UiInvalidationAdmissionToken(this, identity);
            _pendingUi[identity] = token;
            _pendingUiOrder.Enqueue(identity);
            IncrementExportRevisionLocked();
            return token;
        }
    }

    internal bool CommitUiInvalidation(UiInvalidationAdmissionToken token, long sequence)
    {
        ArgumentNullException.ThrowIfNull(token);
        lock (_gate)
        {
            if (token.State != UiCanonicalEntryState.Accepted
                && !_retired
                )
            {
                return false;
            }

            if (_retired
                || !_pendingUi.TryGetValue(token.Identity, out var current)
                || !ReferenceEquals(current, token))
            {
                return false;
            }

            if (token.RequestSequence is not null)
            {
                return false;
            }

            token.RequestSequence = sequence;
            IncrementExportRevisionLocked();
            return true;
        }
    }

    internal void DropPendingUiInvalidation(UiInvalidationTraceId identity)
    {
        lock (_gate)
        {
            if (_pendingUi.Remove(identity, out var token))
            {
                token.State = UiCanonicalEntryState.Dropped;
                SaturatingIncrement(ref _droppedPendingUiCount);
                _lastDroppedPendingAccepted = identity;
                IncrementExportRevisionLocked();
            }
        }
    }

    internal void MovePendingUiToScope(
        LabelPathUiScope scope,
        IReadOnlyList<(UiInvalidationTraceId Identity, long Sequence)> entries)
    {
        var work = CapturePendingUiToScope(scope, entries);
        CompletePendingUiToScope(scope, work);
    }

    /// <summary>Moves canonical entries under the controller/collector gate only.</summary>
    internal IReadOnlyList<UiTransferWork> CapturePendingUiToScope(
        LabelPathUiScope scope,
        IReadOnlyList<(UiInvalidationTraceId Identity, long Sequence)> entries)
    {
        ArgumentNullException.ThrowIfNull(scope);
        lock (_gate)
        {
            if (_retired || scope.IsNoOp) return Array.Empty<UiTransferWork>();
            if (!_active.TryGetValue(scope.Id, out var mutable))
            {
                return Array.Empty<UiTransferWork>();
            }

            var work = new List<UiTransferWork>(entries.Count);
            foreach (var entry in entries)
            {
                if (!_pendingUi.Remove(entry.Identity, out var token) || token.IsRetired)
                {
                    continue;
                }

                token.State = UiCanonicalEntryState.Transferred;
                RemovePendingOrderLocked(entry.Identity);
                mutable.CanonicalTokens.Add(token);
                work.Add(new UiTransferWork(
                    entry.Identity,
                    entry.Sequence,
                    checked(++_nextEventSequence)));
            }
            IncrementExportRevisionLocked();
            return work.ToArray();
        }
    }

    /// <summary>Materializes transferred UI events after the combined gate.</summary>
    internal void CompletePendingUiToScope(
        LabelPathUiScope scope,
        IReadOnlyList<UiTransferWork> work)
    {
        if (scope.IsNoOp || work.Count == 0) return;
        var events = work.Select(static item => new LabelPathDiagnosticEvent(
            item.EventSequence,
            LabelDiagnosticStage.D10Ui,
            LabelDiagnosticOutcome.Accepted,
            LabelDiagnosticReason.AcceptedNotification,
            invalidation: item.Identity,
            invalidateSequence: item.Sequence == 0 ? null : item.Sequence,
            detail: item.Sequence == 0 ? "ready notification accepted" : "invalidate requested"))
            .ToArray();
        lock (_gate)
        {
            if (_retired || !_active.TryGetValue(scope.Id, out var mutable)) return;
            foreach (var @event in events)
            {
                TryRecordMutableLocked(mutable, @event);
            }
        }
    }

    internal void RetireUiInvalidation(
        UiInvalidationTraceId identity,
        long? sequence,
        LabelDiagnosticReason reason)
    {
        if (!CaptureUiInvalidationRetirement(identity, sequence, reason, out var work))
        {
            return;
        }

        CompleteUiInvalidationRetirement(work);
    }

    /// <summary>
    /// Performs only the canonical state transition. This method is used by
    /// MapController while its gate is held; it deliberately does not create
    /// an event, invoke a callback, or publish a writer signal.
    /// </summary>
    internal bool CaptureUiInvalidationRetirement(
        UiInvalidationTraceId identity,
        long? sequence,
        LabelDiagnosticReason reason,
        out UiRetirementWork work)
    {
        lock (_gate)
        {
            if (_retired || !_pendingUi.Remove(identity, out var token))
            {
                work = default;
                return false;
            }

            token.State = UiCanonicalEntryState.Retired;
            RemovePendingOrderLocked(identity);
            IncrementRetirementCounterLocked(reason, identity.ApplyEpoch, 0);
            work = new UiRetirementWork(
                identity,
                sequence,
                reason,
                checked(++_nextEventSequence));
            IncrementExportRevisionLocked();
            return true;
        }
    }

    /// <summary>Materializes one captured retirement after state linearization.</summary>
    internal void CompleteUiInvalidationRetirement(UiRetirementWork work)
    {
        var @event = new LabelPathDiagnosticEvent(
            work.EventSequence,
            LabelDiagnosticStage.D10Ui,
            LabelDiagnosticOutcome.NoRenderBeforeRetire,
            LabelDiagnosticReason.NoRenderBeforeRetire,
            invalidation: work.Identity,
            invalidateSequence: work.Sequence,
            detail: "accepted invalidation retired before render");
        lock (_gate)
        {
            if (_retired) return;
            var scope = new MutableScope(checked(++_nextScopeId), ScopeKind.RetiredUi, null, null, null);
            TryRecordMutableLocked(scope, @event);
            CompleteMutableLocked(scope, abort: false);
        }
    }

    /// <summary>
    /// Records the controller-side retirement capture after the controller
    /// gate has been released.  This is deliberately a state-only operation;
    /// no event or callback is materialized while the UI controller gate is
    /// held.
    /// </summary>
    internal void RecordUiRetirement(
        LabelDiagnosticReason reason,
        long epoch,
        int droppedPendingAccepted)
    {
        lock (_gate)
        {
            if (_retired) return;
            IncrementRetirementCounterLocked(
                reason,
                epoch,
                Math.Max(0, droppedPendingAccepted));
            IncrementExportRevisionLocked();
        }
    }

    internal void RecordAssetState(
        AssetRequestIdentity identity,
        LabelDiagnosticReason reason,
        LabelDiagnosticOutcome outcome,
        ulong? epoch = null,
        int count = 0)
    {
        ArgumentNullException.ThrowIfNull(identity);
        lock (_gate)
        {
            if (_retired) return;
            // Asset state is frame-independent. Keep only a bounded recent
            // record; it is joined to prepared snapshots by the request key.
            var state = new LabelPathDiagnosticEvent(
                checked(++_nextEventSequence),
                LabelDiagnosticStage.D5aAssetState,
                outcome,
                reason,
                assetRequest: FormatAssetRequest(identity),
                count: count,
                detail: epoch?.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var mutable = new MutableScope(
                checked(++_nextScopeId),
                ScopeKind.Asset,
                null,
                null,
                null);
            mutable.Events.Add(state);
            CompleteMutableLocked(mutable, abort: false);
        }
    }

    internal void RecordAssetControl(string kind, ulong sequence, long revision)
    {
        lock (_gate)
        {
            if (_retired) return;
            var scope = new MutableScope(checked(++_nextScopeId), ScopeKind.Asset, null, null, null);
            scope.Events.Add(new LabelPathDiagnosticEvent(
                checked(++_nextEventSequence),
                LabelDiagnosticStage.D5aAssetState,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.Failure,
                detail: $"control={kind};sequence={sequence};revision={revision}"));
            CompleteMutableLocked(scope, abort: false);
        }
    }

    internal bool TryDequeueCompleted(out LabelPathDiagnosticSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_writerQueue.Count == 0)
            {
                snapshot = null!;
                return false;
            }

            snapshot = _writerQueue.Dequeue();
            if (_writerQueue.Count == 0 && !_exportWakePending)
            {
                _completedSignal = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return true;
        }
    }

    /// <summary>
    /// Consumes one coalescible writer wake without exposing an immutable
    /// snapshot as the transport payload.  The writer reloads the current
    /// typed export after observing this revision signal.
    /// </summary>
    internal bool TryDequeueExportWake(out long revision)
    {
        lock (_gate)
        {
            if (!_exportWakePending && _writerQueue.Count == 0)
            {
                revision = 0;
                return false;
            }

            _exportWakePending = false;
            _writerQueue.Clear();
            revision = _exportRevision;
            if (!_exportWakePending && _writerQueue.Count == 0)
            {
                _completedSignal = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return true;
        }
    }

    internal IReadOnlyList<LabelPathDiagnosticSnapshot> GetSnapshot()
    {
        lock (_gate) return _completed.ToArray();
    }

    internal async ValueTask WaitForCompletedAsync(CancellationToken cancellationToken)
    {
        Task signal;
        lock (_gate) signal = _completedSignal.Task;
        await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal void Retire()
    {
        List<(MutableScope Scope, UiRenderAttemptId Identity, long EventSequence)>? activeUi = null;
        MutableScope? pendingScope = null;
        List<(UiInvalidationTraceId Identity, long EventSequence)>? pendingUi = null;
        lock (_gate)
        {
            if (_retired) return;
            _retired = true;
            foreach (var scope in _active.Values.ToArray())
            {
                if (scope.Kind == ScopeKind.Presentation)
                {
                    scope.PresentationLease?.Retire();
                    SaturatingIncrement(ref _collectorRetiredPresentationCount);
                    _retiredByCollectorCount = checked(_retiredByCollectorCount + 1);
                    _lastRetirementReason = LabelDiagnosticReason.RetiredByCollector;
                    _lastRetiredEpoch = scope.Presentation?.Generation ?? 0;
                    AddPresentationControlLocked(new PresentationControlRecord(
                        LabelPresentationTerminalReason.CollectorRetired,
                        scope.Presentation));
                }
                else if (scope.Kind == ScopeKind.Ui)
                {
                    scope.Aborted = true;
                    IncrementRetirementCounterLocked(
                        LabelDiagnosticReason.RetiredByCollector,
                        scope.Ui?.ControllerEpoch ?? 0,
                        0);
                    if (scope.Ui is { } identity)
                    {
                        (activeUi ??= []).Add((
                            scope,
                            identity,
                            checked(++_nextEventSequence)));
                    }
                }
                else
                {
                    scope.Aborted = true;
                    Interlocked.Increment(ref _abortedFrameCount);
                }
            }

            _active.Clear();
            if (_pendingUi.Count > 0)
            {
                pendingScope = new MutableScope(
                    checked(++_nextScopeId),
                    ScopeKind.RetiredUi,
                    null,
                    null,
                    null);
                foreach (var pair in _pendingUi.ToArray())
                {
                    pair.Value.State = UiCanonicalEntryState.Retired;
                    IncrementRetirementCounterLocked(
                        LabelDiagnosticReason.RetiredByCollector,
                        pair.Key.ApplyEpoch,
                        0);
                    (pendingUi ??= []).Add((
                        pair.Key,
                        checked(++_nextEventSequence)));
                }
            }
            _pendingUi.Clear();
            _pendingUiOrder.Clear();
            _noOpUiAttempts.Clear();
            _noOpUiHighWatermark = 0;
            // Retirement closes the producer side but deliberately leaves
            // queued immutable snapshots available to the single consumer.
            // The sample owner retires the collector first and then drains
            // the writer, so final records are not silently discarded.
        }

        // Event objects and immutable snapshots are materialized only after
        // the producer gate has released.  The gate above captures state and
        // sequence numbers; it never runs event construction or writer work.
        if (activeUi is not null)
        {
            foreach (var work in activeUi)
            {
                var @event = new LabelPathDiagnosticEvent(
                    work.EventSequence,
                    LabelDiagnosticStage.D10Ui,
                    LabelDiagnosticOutcome.NoRenderBeforeRetire,
                    LabelDiagnosticReason.NoRenderBeforeRetire,
                    renderAttempt: work.Identity,
                    detail: "active UI operation retired with collector");
                lock (_gate)
                {
                    TryRecordMutableLocked(work.Scope, @event);
                    CompleteMutableLocked(work.Scope, abort: true);
                }
            }
        }

        if (pendingScope is not null && pendingUi is not null)
        {
            var events = pendingUi.Select(static work => new LabelPathDiagnosticEvent(
                work.EventSequence,
                LabelDiagnosticStage.D10Ui,
                LabelDiagnosticOutcome.NoRenderBeforeRetire,
                LabelDiagnosticReason.NoRenderBeforeRetire,
                invalidation: work.Identity,
                detail: "accepted invalidation retired with collector")).ToArray();
            lock (_gate)
            {
                foreach (var @event in events)
                {
                    TryRecordMutableLocked(pendingScope, @event);
                }

                CompleteMutableLocked(pendingScope, abort: false);
            }
        }

        lock (_gate)
        {
            IncrementExportRevisionLocked();
        }
    }

    internal void TryRecord(LabelPathScope token, LabelPathDiagnosticEvent @event)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(@event);
        lock (_gate)
        {
            if (_retired || !_active.TryGetValue(token.Id, out var scope)) return;
            TryRecordMutableLocked(scope, @event);
        }
    }

    internal void Complete(
        LabelPathScope token,
        bool abort,
        LabelPresentationTerminalReason terminalReason = LabelPresentationTerminalReason.None)
    {
        lock (_gate)
        {
            if (!_active.Remove(token.Id, out var scope)) return;
            if (scope.Kind == ScopeKind.Presentation && terminalReason != LabelPresentationTerminalReason.None)
            {
                scope.TerminalReason = terminalReason;
                if (terminalReason is LabelPresentationTerminalReason.FrameBuildAborted
                    or LabelPresentationTerminalReason.FrameUnavailable
                    or LabelPresentationTerminalReason.ConstructorFailure)
                {
                    AddPresentationControlLocked(new PresentationControlRecord(
                        terminalReason,
                        scope.Presentation));
                    return;
                }
            }
            CompleteMutableLocked(scope, abort);
        }
    }

    internal void RecordUiInvalidation(
        UiInvalidationTraceId identity,
        LabelDiagnosticOutcome outcome,
        LabelDiagnosticReason reason,
        long? invalidateSequence = null,
        string? detail = null)
    {
        long sequence;
        lock (_gate)
        {
            if (_retired) return;
            sequence = checked(++_nextEventSequence);
        }

        var @event = new LabelPathDiagnosticEvent(
            sequence,
            LabelDiagnosticStage.D10Ui,
            outcome,
            reason,
            invalidation: identity,
            count: invalidateSequence is null ? 0 : 1,
            invalidateSequence: invalidateSequence,
            detail: detail);
        lock (_gate)
        {
            if (_retired) return;
            var scope = new MutableScope(checked(++_nextScopeId), ScopeKind.Ui, null, null, null);
            TryRecordMutableLocked(scope, @event);
            CompleteMutableLocked(scope, abort: false);
        }
    }

    internal void RecordUiRender(
        UiRenderAttemptId identity,
        LabelDiagnosticOutcome outcome,
        LabelDiagnosticReason reason,
        HostingFrameId? hostingFrame = null,
        string? detail = null)
    {
        long sequence;
        MutableScope? activeScope;
        lock (_gate)
        {
            if (_retired) return;
            if (RemoveNoOpUiAttemptLocked(identity)
                || identity.RenderSequence <= _noOpUiHighWatermark)
            {
                return;
            }

            activeScope = _active.Values.FirstOrDefault(item =>
                item.Kind == ScopeKind.Ui && item.Ui == identity);
            sequence = checked(++_nextEventSequence);
        }

        var @event = new LabelPathDiagnosticEvent(
            sequence,
            LabelDiagnosticStage.D10Ui,
            outcome,
            reason,
            hostingFrame: hostingFrame,
            renderAttempt: identity,
            frameEnvelope: hostingFrame is { } frame
                ? new UiFrameEnvelopeId(identity, frame)
                : null,
            detail: detail);
        lock (_gate)
        {
            if (_retired) return;
            var scope = activeScope is not null && _active.TryGetValue(activeScope.Id, out var current)
                ? current
                : null;
            if (scope is not null)
            {
                scope.InconclusiveTruncated |= hostingFrame is null
                    || identity.DroppedPendingAcceptedSincePreviousRender > 0;
                TryRecordMutableLocked(scope, @event);
                return;
            }

            if (identity.RenderSequence <= _noOpUiHighWatermark) return;
            var completed = new MutableScope(
                checked(++_nextScopeId),
                ScopeKind.Ui,
                null,
                null,
                identity)
            {
                InconclusiveTruncated = hostingFrame is null
                    || identity.DroppedPendingAcceptedSincePreviousRender > 0,
            };
            TryRecordMutableLocked(completed, @event);
            CompleteMutableLocked(completed, abort: false);
        }
    }

    /// <summary>
    /// Attaches the exact UI frame envelope to its presentation bundle.  The
    /// operation is idempotent and updates a retained immutable copy when the
    /// presentation terminal won the race first.
    /// </summary>
    internal void AttachUiFrameEnvelope(UiFrameEnvelopeId envelope, int capturedDropCount)
    {
        lock (_gate)
        {
            if (_retired)
            {
                SaturatingIncrement(ref _unjoinedUiEnvelopeCount);
                IncrementExportRevisionLocked();
                return;
            }

            var active = _active.Values.FirstOrDefault(scope =>
                scope.Kind == ScopeKind.Presentation
                && scope.Presentation == envelope.HostingFrame);
            if (active is not null)
            {
                active.AttachedUiFrameEnvelope = envelope;
                active.AttachedDropCount = Math.Max(0, capturedDropCount);
                active.InconclusiveTruncated |= capturedDropCount > 0;
                IncrementExportRevisionLocked();
                return;
            }

            for (var index = _presentationBundles.Count - 1; index >= 0; index--)
            {
                var bundle = _presentationBundles[index];
                if (bundle.HostingFrame != envelope.HostingFrame) continue;
                _presentationBundles[index] = bundle with
                {
                    ExportRevision = IncrementExportRevisionValueLocked(),
                    AttachedUiFrameEnvelope = envelope,
                    DroppedPendingAccepted = Math.Max(0, capturedDropCount),
                    InconclusiveTruncated = bundle.InconclusiveTruncated || capturedDropCount > 0,
                };
                return;
            }

            SaturatingIncrement(ref _unjoinedUiEnvelopeCount);
            IncrementExportRevisionLocked();
        }
    }

    internal void RecordFrame(
        HostingFrameId identity,
        LabelDiagnosticOutcome outcome,
        LabelDiagnosticReason reason,
        int count = 0,
        string? groupId = null,
        LabelTraceId? label = null,
        LabelTraceId? blockingLabel = null,
        string? detail = null,
        string? assetRequest = null,
        int? missingCodePoint = null,
        LabelDrawMetrics? drawMetrics = null)
    {
        long sequence;
        lock (_gate)
        {
            if (_retired) return;
            var scope = _active.Values.FirstOrDefault(item =>
                item.Kind == ScopeKind.Presentation && item.Presentation == identity);
            if (scope is null)
            {
                // A dropped/retired presentation handle is record-only and
                // must not allocate a standalone fallback event.
                return;
            }
            sequence = checked(++_nextEventSequence);
        }

        var @event = new LabelPathDiagnosticEvent(
                sequence,
                reason switch
                {
                    LabelDiagnosticReason.CandidateBuilt => LabelDiagnosticStage.D6Candidate,
                    LabelDiagnosticReason.CollisionBlocked or LabelDiagnosticReason.CompleteVariant
                        or LabelDiagnosticReason.PartialVariant or LabelDiagnosticReason.AllVariantsRejected
                        => LabelDiagnosticStage.D7Collision,
                    LabelDiagnosticReason.CommandBuilt => LabelDiagnosticStage.D8Command,
                    LabelDiagnosticReason.Drawn or LabelDiagnosticReason.ClipOutside
                        or LabelDiagnosticReason.EmptyPayload or LabelDiagnosticReason.DrawException
                        => LabelDiagnosticStage.D9Skia,
                    _ => LabelDiagnosticStage.D5bFrameAsset,
                },
                outcome,
                reason,
                hostingFrame: identity,
                groupId: groupId,
                label: label,
                blockingLabel: blockingLabel,
                assetRequest: assetRequest,
                missingCodePoint: missingCodePoint,
                drawMetrics: drawMetrics,
                count: count,
                detail: detail);
        lock (_gate)
        {
            if (_retired) return;
            var scope = _active.Values.FirstOrDefault(item =>
                item.Kind == ScopeKind.Presentation && item.Presentation == identity);
            if (scope is null) return;
            TryRecordMutableLocked(scope, @event);
        }
    }

    /// <summary>
    /// Records a frame event against the exact presentation lifetime that was
    /// captured by the caller.  The lease is checked both before sequence
    /// allocation and immediately before materialization so a presentation
    /// which retires while the caller is outside this gate cannot have its
    /// event rebound to a newer scope with the same <see cref="HostingFrameId"/>.
    /// </summary>
    internal void RecordFrame(
        LabelPathPresentationLease lease,
        LabelDiagnosticOutcome outcome,
        LabelDiagnosticReason reason,
        int count = 0,
        string? groupId = null,
        LabelTraceId? label = null,
        LabelTraceId? blockingLabel = null,
        string? detail = null,
        string? assetRequest = null,
        int? missingCodePoint = null,
        LabelDrawMetrics? drawMetrics = null)
    {
        ArgumentNullException.ThrowIfNull(lease);

        MutableScope? capturedScope;
        long sequence;
        lock (_gate)
        {
            if (_retired
                || !lease.IsActive
                || !TryGetActivePresentationLocked(lease, out capturedScope))
            {
                return;
            }

            sequence = checked(++_nextEventSequence);
        }

        var @event = new LabelPathDiagnosticEvent(
            sequence,
            reason switch
            {
                LabelDiagnosticReason.CandidateBuilt => LabelDiagnosticStage.D6Candidate,
                LabelDiagnosticReason.CollisionBlocked or LabelDiagnosticReason.CompleteVariant
                    or LabelDiagnosticReason.PartialVariant or LabelDiagnosticReason.AllVariantsRejected
                    => LabelDiagnosticStage.D7Collision,
                LabelDiagnosticReason.CommandBuilt => LabelDiagnosticStage.D8Command,
                LabelDiagnosticReason.Drawn or LabelDiagnosticReason.ClipOutside
                    or LabelDiagnosticReason.EmptyPayload or LabelDiagnosticReason.DrawException
                    => LabelDiagnosticStage.D9Skia,
                _ => LabelDiagnosticStage.D5bFrameAsset,
            },
            outcome,
            reason,
            hostingFrame: lease.Identity,
            groupId: groupId,
            label: label,
            blockingLabel: blockingLabel,
            assetRequest: assetRequest,
            missingCodePoint: missingCodePoint,
            drawMetrics: drawMetrics,
            count: count,
            detail: detail);

        lock (_gate)
        {
            if (_retired
                || !lease.IsActive
                || capturedScope is null
                || !_active.TryGetValue(capturedScope.Id, out var current)
                || !ReferenceEquals(current, capturedScope)
                || !ReferenceEquals(current.PresentationLease, lease))
            {
                return;
            }

            TryRecordMutableLocked(current, @event);
        }
    }

    private bool TryGetActivePresentationLocked(
        LabelPathPresentationLease lease,
        out MutableScope? scope)
    {
        foreach (var candidate in _active.Values)
        {
            if (candidate.Kind == ScopeKind.Presentation
                && ReferenceEquals(candidate.PresentationLease, lease)
                && candidate.Presentation == lease.Identity)
            {
                scope = candidate;
                return true;
            }
        }

        scope = null;
        return false;
    }

    private void TryRecordMutableLocked(MutableScope scope, LabelPathDiagnosticEvent @event)
    {
        if (_layerFilter is { } layerFilter)
        {
            var retain = layerFilter.Matches(@event, out var hasStyleLayerIdentity);
            if (!retain)
            {
                IncrementFilteredEventLocked(@event.Stage);
                return;
            }

            // TargetBearing is captured before any bounded admission check. A
            // target event which itself is rejected by an existing capacity
            // still keeps its preparation scope in the retained set as an
            // explicitly inconclusive target trace.
            if (hasStyleLayerIdentity)
            {
                scope.TargetBearing = true;
            }
        }

        if (@event.Sequence == 0)
        {
            @event = @event.WithSequence(checked(++_nextEventSequence));
        }

        if (scope.Events.Count >= MaxEventsPerScope)
        {
            IncrementCounterLocked(@event.Stage, 1);
            scope.InconclusiveTruncated = true;
            return;
        }

        var identityKey = IdentityKey(@event);
        var isNewIdentity = !scope.Identities.Contains(identityKey);
        if (isNewIdentity && scope.Identities.Count >= MaxDistinctIdentitiesPerScope)
        {
            SaturatingIncrement(ref _droppedIdentityCount);
            IncrementCounterLocked(@event.Stage, 1);
            scope.InconclusiveTruncated = true;
            return;
        }

        var bytes = CountStringBytes(@event);
        if (scope.StringBytes > MaxUtf8StringBytesPerScope - bytes)
        {
            SaturatingIncrement(ref _droppedStringBytes, bytes);
            IncrementCounterLocked(@event.Stage, 1);
            scope.InconclusiveTruncated = true;
            return;
        }

        scope.StringBytes += bytes;
        if (isNewIdentity)
        {
            scope.Identities.Add(identityKey);
        }
        scope.Events.Add(@event);
    }

    private void CompleteMutableLocked(MutableScope scope, bool abort)
    {
        scope.Aborted |= abort;
        if (scope.Aborted) SaturatingIncrement(ref _abortedFrameCount);
        if (scope.Kind == ScopeKind.Ui)
        {
            foreach (var token in scope.CanonicalTokens)
            {
                token.State = scope.Aborted
                    ? UiCanonicalEntryState.Retired
                    : UiCanonicalEntryState.Sealed;
            }
        }

        if (_layerFilter is not null
            && scope.Kind == ScopeKind.Preparation
            && !scope.TargetBearing)
        {
            // Intentional filter exclusion is not a bounded-capacity drop:
            // do not publish a snapshot, consume a retention slot, enqueue a
            // writer wake, or mark the trace inconclusive.
            SaturatingIncrement(ref _filteredPreparationScopeCount);
            return;
        }

        var snapshot = new LabelPathDiagnosticSnapshot(
            checked(++_nextSnapshotSequence),
            scope.Events,
            _globalTruncated,
            _droppedIdentityCount,
            _droppedStringBytes,
            scope.Aborted,
            scope.InconclusiveTruncated,
            scope.TerminalReason,
            scope.AttachedUiFrameEnvelope,
            scope.AttachedDropCount);
        AddRetainedLocked(scope.Kind, snapshot);
        _completed.AddLast(snapshot);
        AddCompletedKindLocked(scope.Kind, snapshot);

        IncrementExportRevisionLocked();
        if (scope.Kind == ScopeKind.Presentation && scope.Presentation is { } hostingFrame)
        {
            _presentationBundles.Add(BuildPresentationBundleLocked(snapshot, hostingFrame));
            while (_presentationBundles.Count > MaxCompletedFrameSnapshots)
            {
                _presentationBundles.RemoveAt(0);
            }
        }

        if (_writerQueue.Count >= MaxPendingWriterSnapshots)
        {
            // This queue is a coalescible ExportRevision wake signal. The
            // immutable records remain in the retained/export stores.
            _writerQueue.Dequeue();
            SaturatingIncrement(ref _droppedFrameCount);
        }

        _writerQueue.Enqueue(snapshot);
    }

    private void IncrementFilteredEventLocked(LabelDiagnosticStage stage)
    {
        _filteredEvents[stage] = _filteredEvents.TryGetValue(stage, out var current)
            ? current == long.MaxValue ? long.MaxValue : current + 1
            : 1;
    }

    private PresentationFrameBundle BuildPresentationBundleLocked(
        LabelPathDiagnosticSnapshot snapshot,
        HostingFrameId hostingFrame)
    {
        var preparations = snapshot.Events
            .Where(static @event => @event.Preparation is not null)
            .Select(static @event => @event.Preparation!.Value)
            .ToHashSet();
        foreach (var @event in snapshot.Events)
        {
            if (@event.Label is { } label)
            {
                preparations.Add(new PreparationScopeId(
                    label.Prepared.SourceId,
                    label.Prepared.Tile,
                    label.Prepared.ContentRevision,
                    label.Prepared.StyleRevision));
            }

            if (@event.Prepared is { } prepared)
            {
                preparations.Add(prepared.Feature.Layer.Preparation);
            }
        }
        var assets = snapshot.Events
            .Where(static @event => @event.AssetRequest is not null)
            .Select(static @event => @event.AssetRequest!)
            .ToHashSet(StringComparer.Ordinal);
        var relatedPreparation = _retainedPreparation
            .Where(item => item.Events.Any(@event => @event.Preparation is { } value
                && preparations.Contains(value)))
            .ToArray();
        var relatedAsset = _retainedAssetStates
            .Where(item => item.Events.Any(@event => @event.AssetRequest is { } value
                && assets.Contains(value)))
            .ToArray();
        var inconclusive = snapshot.InconclusiveTruncated
            || (preparations.Count > 0 && relatedPreparation.Length == 0)
            || (assets.Count > 0 && relatedAsset.Length == 0);
        return new PresentationFrameBundle(
            _exportRevision,
            snapshot.Sequence,
            hostingFrame,
            snapshot,
            relatedPreparation,
            relatedAsset,
            inconclusive,
            snapshot.AttachedUiFrameEnvelope,
            snapshot.AttachedDropCount);
    }

    private void AddRetainedLocked(ScopeKind kind, LabelPathDiagnosticSnapshot snapshot)
    {
        var retained = kind switch
        {
            ScopeKind.Preparation => _retainedPreparation,
            ScopeKind.Presentation => _retainedPresentation,
            ScopeKind.Ui => _retainedUiInvalidations,
            ScopeKind.RetiredUi => _retainedRetiredUi,
            ScopeKind.Asset => _retainedAssetStates,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
        retained.AddLast(snapshot);
        var limit = kind switch
        {
            ScopeKind.Preparation => MaxRetainedPreparationScopes,
            ScopeKind.Presentation => MaxCompletedFrameSnapshots,
            ScopeKind.Ui => MaxCompletedUiLifecycleRecords,
            ScopeKind.RetiredUi => MaxCompletedUiLifecycleRecords,
            ScopeKind.Asset => MaxRetainedAssetStates,
            _ => 0,
        };
        while (retained.Count > limit)
        {
            retained.RemoveFirst();
        }
    }

    private void AddCompletedKindLocked(
        ScopeKind kind,
        LabelPathDiagnosticSnapshot snapshot)
    {
        var completed = kind switch
        {
            ScopeKind.Preparation => _completedPreparation,
            ScopeKind.Presentation => _completedPresentation,
            ScopeKind.Ui => _completedUi,
            ScopeKind.RetiredUi => _completedRetiredUi,
            ScopeKind.Asset => _completedAsset,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
        var limit = kind switch
        {
            ScopeKind.Preparation => MaxRetainedPreparationScopes,
            ScopeKind.Presentation => MaxCompletedFrameSnapshots,
            ScopeKind.Ui => MaxCompletedUiLifecycleRecords,
            ScopeKind.RetiredUi => MaxCompletedUiLifecycleRecords,
            ScopeKind.Asset => MaxRetainedAssetStates,
            _ => 0,
        };
        completed.AddLast(snapshot);
        while (completed.Count > limit)
        {
            var oldest = completed.First!.Value;
            completed.RemoveFirst();
            _completed.Remove(oldest);
            if (kind == ScopeKind.Ui)
            {
                SaturatingIncrement(ref _droppedCompletedUiHistoryCount);
            }
        }
    }

    private void AddPresentationControlLocked(PresentationControlRecord record)
    {
        _lastPresentationControlReason = record.Reason;
        if (_presentationControls.Count > 0)
        {
            var lastIndex = _presentationControls.Count - 1;
            var last = _presentationControls[lastIndex];
            if (last.Reason == record.Reason && last.HostingFrame == record.HostingFrame)
            {
                _presentationControls[lastIndex] = last with
                {
                    Count = checked(last.Count + record.Count),
                };
                IncrementExportRevisionLocked();
                return;
            }
        }

        if (_presentationControls.Count >= MaxPresentationControls)
        {
            _presentationControls.RemoveAt(0);
        }

        _presentationControls.Add(record);
        IncrementExportRevisionLocked();
    }

    private void RemovePendingOrderLocked(UiInvalidationTraceId identity)
    {
        if (_pendingUiOrder.Count == 0) return;
        var retained = new Queue<UiInvalidationTraceId>(_pendingUiOrder.Count);
        while (_pendingUiOrder.Count > 0)
        {
            var current = _pendingUiOrder.Dequeue();
            if (!current.Equals(identity)) retained.Enqueue(current);
        }
        while (retained.Count > 0) _pendingUiOrder.Enqueue(retained.Dequeue());
    }

    private bool RemoveNoOpUiAttemptLocked(UiRenderAttemptId identity)
    {
        if (_noOpUiAttempts.Count == 0) return false;
        var found = false;
        var retained = new Queue<UiRenderAttemptId>(_noOpUiAttempts.Count);
        while (_noOpUiAttempts.Count > 0)
        {
            var current = _noOpUiAttempts.Dequeue();
            if (current.Equals(identity)) found = true;
            else retained.Enqueue(current);
        }
        while (retained.Count > 0) _noOpUiAttempts.Enqueue(retained.Dequeue());
        return found;
    }

    private long IncrementExportRevisionValueLocked() =>
        IncrementExportRevisionCoreLocked();

    private long IncrementExportRevisionCoreLocked()
    {
        _exportRevision = checked(_exportRevision + 1);
        _exportWakePending = true;
        if (!_exportWakeDispatchScheduled)
        {
            _exportWakeDispatchScheduled = true;
            ThreadPool.QueueUserWorkItem(
                static state => ((LabelPathDiagnosticCollector)state!).PublishExportWake(),
                this);
        }
        return _exportRevision;
    }

    private void IncrementExportRevisionLocked() => _ = IncrementExportRevisionValueLocked();

    private void PublishExportWake()
    {
        TaskCompletionSource signal;
        lock (_gate)
        {
            _exportWakeDispatchScheduled = false;
            if (!_exportWakePending && _writerQueue.Count == 0)
            {
                return;
            }

            signal = _completedSignal;
        }

        signal.TrySetResult();
    }

    private void IncrementRetirementCounterLocked(
        LabelDiagnosticReason reason,
        long epoch,
        long pendingCount)
    {
        _lastRetiredEpoch = epoch;
        _lastRetirementReason = reason;
        _retiredPendingDropCount = checked(_retiredPendingDropCount + pendingCount);
        _lastRetiredPendingDropCount = pendingCount;
        switch (reason)
        {
            case LabelDiagnosticReason.RetiredByDetach:
            case LabelDiagnosticReason.RejectedStaleEpoch:
                _retiredByDetachCount = checked(_retiredByDetachCount + 1);
                break;
            case LabelDiagnosticReason.RetiredBySource:
            case LabelDiagnosticReason.RejectedStaleSource:
                _retiredBySourceCount = checked(_retiredBySourceCount + 1);
                break;
            case LabelDiagnosticReason.RetiredByStyle:
            case LabelDiagnosticReason.RejectedStaleStyle:
                _retiredByStyleCount = checked(_retiredByStyleCount + 1);
                break;
            case LabelDiagnosticReason.RetiredByDispose:
                _retiredByDisposeCount = checked(_retiredByDisposeCount + 1);
                break;
            case LabelDiagnosticReason.RetiredByCollector:
                _retiredByCollectorCount = checked(_retiredByCollectorCount + 1);
                break;
            default:
                _retiredByBindingCount = checked(_retiredByBindingCount + 1);
                break;
        }
    }

    private int CountActiveLocked(LabelDiagnosticStage stage)
    {
        var kind = stage == LabelDiagnosticStage.D10Ui
            ? ScopeKind.Ui
            : stage >= LabelDiagnosticStage.D5bFrameAsset
                ? ScopeKind.Presentation
                : ScopeKind.Preparation;
        return _active.Values.Count(scope => scope.Kind == kind);
    }

    private void IncrementCounterLocked(LabelDiagnosticStage stage, long amount)
    {
        if (_globalTruncated.TryGetValue(stage, out var current))
        {
            _globalTruncated[stage] = SaturatingAdd(current, amount);
        }
        else
        {
            _globalTruncated[stage] = amount;
        }
    }

    private static int CountStringBytes(LabelPathDiagnosticEvent @event) =>
        (@event.AssetRequest is null ? 0 : Encoding.UTF8.GetByteCount(@event.AssetRequest))
        + (@event.ResolvedText is null ? 0 : Encoding.UTF8.GetByteCount(@event.ResolvedText))
        + (@event.GroupId is null ? 0 : Encoding.UTF8.GetByteCount(@event.GroupId))
        + (@event.Detail is null ? 0 : Encoding.UTF8.GetByteCount(@event.Detail));

    private static string FormatAssetRequest(AssetRequestIdentity identity) =>
        string.Join(",", identity.FontStack) + "/" + identity.Range;

    private static string IdentityKey(LabelPathDiagnosticEvent @event) =>
        $"{(int)@event.Stage}:{@event.Preparation}:{@event.Layer}:{@event.Feature}:{@event.Prepared}:{@event.Label}:{@event.HostingFrame}:{@event.Invalidation}:{@event.RenderAttempt}";

    private static long SaturatingAdd(long current, long amount) =>
        amount <= 0 ? current : current > long.MaxValue - amount ? long.MaxValue : current + amount;

    private static void SaturatingIncrement(ref long value, long amount = 1)
    {
        var result = Interlocked.Add(ref value, amount);
        if (result < 0)
        {
            Interlocked.Exchange(ref value, long.MaxValue);
        }
    }

    private enum ScopeKind
    {
        Preparation,
        Presentation,
        Ui,
        RetiredUi,
        Asset,
    }

    private sealed class MutableScope(
        long id,
        ScopeKind kind,
        PreparationScopeId? preparation,
        HostingFrameId? presentation,
        UiRenderAttemptId? ui)
    {
        internal long Id { get; } = id;
        internal ScopeKind Kind { get; } = kind;
        internal PreparationScopeId? Preparation { get; } = preparation;
        internal HostingFrameId? Presentation { get; } = presentation;
        internal LabelPathPresentationLease? PresentationLease { get; init; }
        internal UiRenderAttemptId? Ui { get; } = ui;
        internal List<LabelPathDiagnosticEvent> Events { get; } = [];
        internal HashSet<string> Identities { get; } = new(StringComparer.Ordinal);
        internal int StringBytes { get; set; }
        internal bool Aborted { get; set; }
        internal bool InconclusiveTruncated { get; set; }
        internal bool TargetBearing { get; set; }
        internal LabelPresentationTerminalReason TerminalReason { get; set; }
        internal UiFrameEnvelopeId? AttachedUiFrameEnvelope { get; set; }
        internal int AttachedDropCount { get; set; }
        internal List<UiInvalidationAdmissionToken> CanonicalTokens { get; } = [];
    }
}

/// <summary>Opaque owner token for a weak sink registration.</summary>
internal sealed class LabelPathDiagnosticRegistrationToken
{
    internal LabelPathDiagnosticRegistrationToken(
        object sink,
        LabelPathDiagnosticCollector collector,
        long generation)
    {
        Sink = new WeakReference<object>(sink);
        Collector = collector;
        Generation = generation;
    }

    internal WeakReference<object> Sink { get; }
    internal LabelPathDiagnosticCollector Collector { get; }
    internal long Generation { get; }
}

/// <summary>
/// Weak, reference-identity-only composition registry.  No user Equals,
/// GetHashCode, callback, or sample code runs while the registry gate is held.
/// </summary>
internal static class LabelPathDiagnosticRegistry
{
    private static readonly object Gate = new();
    private static readonly List<LabelPathDiagnosticRegistrationToken> Registrations = [];
    private static long _generation;

    internal static bool TryAttach(
        object sink,
        LabelPathDiagnosticCollector collector,
        out LabelPathDiagnosticRegistrationToken token)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(collector);
        lock (Gate)
        {
            PruneLocked();
            if (Registrations.Any(item => item.Sink.TryGetTarget(out var current)
                && ReferenceEquals(current, sink)))
            {
                token = null!;
                return false;
            }

            token = new LabelPathDiagnosticRegistrationToken(
                sink,
                collector,
                checked(++_generation));
            Registrations.Add(token);
            return true;
        }
    }

    internal static bool TryGet(object? sink, out LabelPathDiagnosticCollector? collector)
    {
        collector = null;
        if (sink is null) return false;
        lock (Gate)
        {
            PruneLocked();
            var registration = Registrations.FirstOrDefault(item =>
                item.Sink.TryGetTarget(out var current) && ReferenceEquals(current, sink));
            if (registration is null || registration.Collector.IsRetired) return false;
            collector = registration.Collector;
            return true;
        }
    }

    internal static bool Detach(LabelPathDiagnosticRegistrationToken? token)
    {
        if (token is null) return false;
        lock (Gate)
        {
            var index = Registrations.FindIndex(current =>
                current.Generation == token.Generation
                && ReferenceEquals(current.Collector, token.Collector)
                && current.Sink.TryGetTarget(out var left)
                && token.Sink.TryGetTarget(out var right)
                && ReferenceEquals(left, right));
            if (index < 0) return false;
            Registrations.RemoveAt(index);
            return true;
        }
    }

    internal static void ClearForTesting()
    {
        lock (Gate) Registrations.Clear();
    }

    private static void PruneLocked() => Registrations.RemoveAll(static item => !item.Sink.TryGetTarget(out _));
}
