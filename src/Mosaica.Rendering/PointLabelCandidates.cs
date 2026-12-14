using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering;

/// <summary>Frame capabilities which are deliberately deferred to later stages.</summary>
internal enum FrameCapability
{
    LinePlacementDeferredToS8 = 0,
    IconDeferredToS7 = 1,
    StraightOnePerFeatureSubset = 2,
    /// <summary>A line icon group is intentionally owned by the later icon stage.</summary>
    LineIconGroupDeferred = 3,
    /// <summary>A line geometry was evaluated with a non-line frame placement.</summary>
    LinePlacementMismatch = 4,
    /// <summary>A line label uses the S8c frame-local repeated subset.</summary>
    RepeatedPerPartSubset = 5,
}

internal static class CompositeLabelIdentityContext
{
    private static readonly AsyncLocal<State?> Current = new();
    internal static Action<PreparedLabelData>? LineInputObserverForTesting { get; set; }

    internal static IDisposable Enter(IReadOnlyList<VisiblePreparedSymbolTile> visible)
    {
        var prior = Current.Value;
        var identities = new Dictionary<Key, CompositeSourceIdentity>();
        foreach (var item in visible)
        {
            if (item.CompositeSource is not { } source) continue;
            foreach (var label in item.Labels)
            {
                if (!item.PointOnly && label.Geometry.IsLine)
                {
                    LineInputObserverForTesting?.Invoke(label);
                }
                identities[new Key(label.Identity, item.Placement)] = source;
            }
        }

        Current.Value = new State(identities);
        return new Scope(prior);
    }

    internal static CompositeLabelIdentity? Resolve(
        PreparedLabelIdentity prepared,
        TilePlacement placement)
    {
        if (Current.Value is not { } state) return null;
        var key = new Key(prepared, placement);
        if (state.Active is { } active
            && active.Placement == placement
            && active.Prepared.Contains(prepared))
        {
            return new CompositeLabelIdentity(active.Source, prepared);
        }
        return state.Identities.TryGetValue(key, out var source)
            ? new CompositeLabelIdentity(source, prepared)
            : null;
    }

    internal static IDisposable EnterItem(VisiblePreparedSymbolTile item)
    {
        var prior = Current.Value;
        if (prior is null || item.CompositeSource is not { } source) return new Scope(prior);
        if (!prior.PreparedIdentities.TryGetValue(item.Prepared, out var identities))
        {
            identities = item.Prepared.Labels.Concat(item.Prepared.UnmergedLineLabels)
                .Select(static label => label.Identity).ToHashSet();
            prior.PreparedIdentities.Add(item.Prepared, identities);
        }
        Current.Value = prior with
        {
            Active = new ActiveIdentity(
                identities,
                item.Placement,
                source),
        };
        return new Scope(prior);
    }

    private sealed record State(
        IReadOnlyDictionary<Key, CompositeSourceIdentity> Identities,
        ActiveIdentity? Active = null)
    {
        // Shared only by item scopes of this synchronous frame; each Enter owns a new cache.
        internal Dictionary<PreparedSymbolTileData, HashSet<PreparedLabelIdentity>> PreparedIdentities { get; } =
            new(ReferenceEqualityComparer.Instance);
    }
    private readonly record struct ActiveIdentity(
        IReadOnlySet<PreparedLabelIdentity> Prepared,
        TilePlacement Placement,
        CompositeSourceIdentity Source);
    private readonly record struct Key(PreparedLabelIdentity Prepared, TilePlacement Placement);

    private sealed class Scope(State? prior) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Current.Value = prior;
        }
    }
}

internal enum PointLabelOrderMode
{
    Source = 0,
    ExplicitSortKey,
    ViewportY,
}

/// <summary>A prepared tile and one of its visible world-copy placements.</summary>
internal sealed class VisiblePreparedSymbolTile
{
    internal VisiblePreparedSymbolTile(
        PreparedSymbolTileData prepared,
        TilePlacement placement,
        MapPresentationOrigin origin = MapPresentationOrigin.Target,
        CompositeSourceIdentity? compositeSource = null,
        bool pointOnly = false,
        int? sourceMaxZoom = null)
    {
        Prepared = prepared ?? throw new ArgumentNullException(nameof(prepared));
        Placement = placement;
        Origin = origin;
        CompositeSource = compositeSource;
        PointOnly = pointOnly;
        SourceMaxZoom = sourceMaxZoom;
    }

    internal PreparedSymbolTileData Prepared { get; }
    internal TilePlacement Placement { get; }
    internal MapPresentationOrigin Origin { get; }
    internal CompositeSourceIdentity? CompositeSource { get; }
    internal bool PointOnly { get; }
    internal int? SourceMaxZoom { get; }
    internal IReadOnlyList<PreparedLabelData>? FrameLabels { get; init; }
    internal IReadOnlyList<PreparedLabelData> Labels => FrameLabels ?? Prepared.Labels;
    internal bool IsLineSlice { get; init; }
}

/// <summary>Immutable result of one point-label frame preparation.</summary>
internal sealed class PointLabelFrameResult
{
    private LineRepeatPhaseFramePermit? _lineRepeatPhasePermit;

    internal PointLabelFrameResult(
        IReadOnlyList<PointTextCandidate> candidates,
        int retryAttempts,
        IReadOnlyList<PointIconCandidate>? iconCandidates = null,
        LineRepeatPhaseFramePermit? lineRepeatPhasePermit = null,
        LinePhaseAttemptResult linePhaseAttempt = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (retryAttempts < 0) throw new ArgumentOutOfRangeException(nameof(retryAttempts));
        var snapshot = candidates.ToArray();
        if (snapshot.Any(static candidate => candidate is null))
        {
            throw new ArgumentException("Candidates must not contain null entries.", nameof(candidates));
        }

        Candidates = Array.AsReadOnly(snapshot);
        var iconSnapshot = (iconCandidates ?? Array.Empty<PointIconCandidate>()).ToArray();
        if (iconSnapshot.Any(static candidate => candidate is null))
        {
            throw new ArgumentException("Icon candidates must not contain null entries.", nameof(iconCandidates));
        }

        IconCandidates = Array.AsReadOnly(iconSnapshot);
        RetryAttempts = retryAttempts;
        LinePhaseAttempt = linePhaseAttempt;
        _lineRepeatPhasePermit = lineRepeatPhasePermit;
    }

    internal IReadOnlyList<PointTextCandidate> Candidates { get; }
    internal IReadOnlyList<PointIconCandidate> IconCandidates { get; }
    internal IReadOnlyList<FrameLabelCandidate> AllCandidates =>
        Candidates.Select(static candidate => candidate.FrameCandidate)
            .Concat(IconCandidates.Select(static candidate => candidate.FrameCandidate))
            .ToArray();
    internal int RetryAttempts { get; }
    internal LinePhaseAttemptResult LinePhaseAttempt { get; }
    internal LineRepeatPhaseFramePermit? DetachLineRepeatPhasePermit() =>
        Interlocked.Exchange(ref _lineRepeatPhasePermit, null);
    internal void ReleaseLineRepeatPhasePermit() =>
        Interlocked.Exchange(ref _lineRepeatPhasePermit, null)?.Dispose();
}

internal enum LinePhaseAttemptOutcome
{
    NoDescriptors = 0,
    Committed = 1,
    Provisional = 2,
    ProvisionalStale = 3,
    Failed = 4,
}

internal readonly record struct LinePhaseAttemptResult(
    int DescriptorCount,
    LinePhaseAttemptOutcome Outcome)
{
    internal bool HasLineDescriptors => DescriptorCount != 0;

    internal static LinePhaseAttemptResult NoDescriptors { get; } =
        new(0, LinePhaseAttemptOutcome.NoDescriptors);
}

/// <summary>Text candidate and its immutable backend-neutral layout payload.</summary>
internal sealed class PointTextCandidate
{
    internal PointTextCandidate(
        FrameLabelCandidate candidate,
        PointTextLayout layout,
        MapPresentationOrigin origin = MapPresentationOrigin.Target)
    {
        if (!string.Equals(candidate.GroupId, layout?.GroupId, StringComparison.Ordinal))
        {
            throw new ArgumentException("Candidate and layout must share GroupId.", nameof(layout));
        }

        Candidate = candidate;
        Layout = layout ?? throw new ArgumentNullException(nameof(layout));
        Origin = origin;
    }

    internal FrameLabelCandidate Candidate { get; }
    internal FrameLabelCandidate FrameCandidate => Candidate;
    internal PointTextLayout Layout { get; }
    internal PointIconLayout? IconLayout { get; }
    internal MapPresentationOrigin Origin { get; }

    internal PointTextCandidate(
        FrameLabelCandidate candidate,
        PointTextLayout layout,
        PointIconLayout? iconLayout,
        MapPresentationOrigin origin = MapPresentationOrigin.Target)
        : this(candidate, layout, origin)
    {
        IconLayout = iconLayout;
    }
}

/// <summary>Icon candidate paired with the same group transaction as text.</summary>
internal sealed class PointIconCandidate
{
    internal PointIconCandidate(
        FrameLabelCandidate candidate,
        PointIconLayout layout,
        MapPresentationOrigin origin = MapPresentationOrigin.Target)
    {
        if (!string.Equals(candidate.GroupId, layout?.GroupId, StringComparison.Ordinal))
        {
            throw new ArgumentException("Candidate and layout must share GroupId.", nameof(layout));
        }

        Candidate = candidate;
        Layout = layout ?? throw new ArgumentNullException(nameof(layout));
        Origin = origin;
    }

    internal FrameLabelCandidate Candidate { get; }
    internal FrameLabelCandidate FrameCandidate => Candidate;
    internal PointIconLayout Layout { get; }
    internal MapPresentationOrigin Origin { get; }
}

/// <summary>Immutable first-wave horizontal text layout for one point candidate.</summary>
internal sealed class PointTextLayout
{
    internal PointTextLayout(
        PreparedLabelIdentity labelIdentity,
        TilePlacement placement,
        string groupId,
        string text,
        IReadOnlyList<string> fontStack,
        IReadOnlyList<PositionedGlyph> glyphs,
        double textSizeLogical,
        double rotationDegreesScreen,
        StyleColor color,
        StyleColor haloColor,
        double opacity,
        double haloWidth,
        double haloBlur,
        PointLabelOrderMode orderMode,
        double? viewportYDrawOrder,
        IReadOnlyList<double>? lineWidths = null,
        double lineAdvance = 0.0,
        CollisionBounds? unrotatedBounds = null,
        int repeatOrdinal = 0,
        object? sharedShapeTemplate = null,
        IReadOnlyList<CurvedGlyphLayout>? curvedGlyphs = null)
    {
        LabelIdentity = labelIdentity;
        Placement = placement;
        if (repeatOrdinal < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(repeatOrdinal));
        }

        RepeatOrdinal = repeatOrdinal;
        SharedShapeTemplate = sharedShapeTemplate;
        GroupId = string.IsNullOrWhiteSpace(groupId)
            ? throw new ArgumentException("GroupId must not be empty.", nameof(groupId))
            : groupId;
        Text = text ?? throw new ArgumentNullException(nameof(text));
        FontStack = Snapshot(fontStack);
        Glyphs = Snapshot(glyphs);
        RequireFinite(textSizeLogical, nameof(textSizeLogical));
        RequireFinite(rotationDegreesScreen, nameof(rotationDegreesScreen));
        RequireFinite(opacity, nameof(opacity));
        RequireFinite(haloWidth, nameof(haloWidth));
        RequireFinite(haloBlur, nameof(haloBlur));
        RequireFinite(lineAdvance, nameof(lineAdvance));
        TextSizeLogical = textSizeLogical;
        RotationDegreesScreen = rotationDegreesScreen;
        Color = color;
        HaloColor = haloColor;
        Opacity = opacity;
        HaloWidth = haloWidth;
        HaloBlur = haloBlur;
        if (!Enum.IsDefined(orderMode))
        {
            throw new ArgumentOutOfRangeException(nameof(orderMode), orderMode, "Unknown order mode.");
        }
        OrderMode = orderMode;
        if (viewportYDrawOrder is { } drawOrder && !double.IsFinite(drawOrder))
        {
            throw new ArgumentOutOfRangeException(nameof(viewportYDrawOrder));
        }
        ViewportYDrawOrder = viewportYDrawOrder;
        LineWidths = Snapshot(lineWidths ?? Array.Empty<double>());
        LineAdvance = lineAdvance;
        UnrotatedBounds = unrotatedBounds;
        CurvedGlyphs = curvedGlyphs is null ? null : Snapshot(curvedGlyphs);
    }

    internal PreparedLabelIdentity LabelIdentity { get; }
    internal TilePlacement Placement { get; }
    internal string GroupId { get; }
    internal string Text { get; }
    internal IReadOnlyList<string> FontStack { get; }
    internal IReadOnlyList<PositionedGlyph> Glyphs { get; }
    internal double TextSizeLogical { get; }
    internal double RotationDegreesScreen { get; }
    internal StyleColor Color { get; }
    internal StyleColor HaloColor { get; }
    internal double Opacity { get; }
    internal double HaloWidth { get; }
    internal double HaloBlur { get; }
    internal PointLabelOrderMode OrderMode { get; }
    internal double? ViewportYDrawOrder { get; }
    internal IReadOnlyList<double> LineWidths { get; }
    internal double LineAdvance { get; }
    internal CollisionBounds? UnrotatedBounds { get; }
    /// <summary>Frame-local repeated-line ordinal; zero is the S8b center.</summary>
    internal int RepeatOrdinal { get; }
    /// <summary>Shared immutable line shaping template for repeated instances.</summary>
    internal object? SharedShapeTemplate { get; }
    internal IReadOnlyList<CurvedGlyphLayout>? CurvedGlyphs { get; }

    internal PointTextLayout WithOrder(PointLabelOrderMode orderMode, double? viewportYDrawOrder) => new(
        LabelIdentity,
        Placement,
        GroupId,
        Text,
        FontStack,
        Glyphs,
        TextSizeLogical,
        RotationDegreesScreen,
        Color,
        HaloColor,
        Opacity,
        HaloWidth,
        HaloBlur,
        orderMode,
        viewportYDrawOrder,
        LineWidths,
        LineAdvance,
        UnrotatedBounds,
        RepeatOrdinal,
        SharedShapeTemplate,
        CurvedGlyphs);

    internal PointTextLayout WithGroupId(string groupId) => new(
        LabelIdentity,
        Placement,
        groupId,
        Text,
        FontStack,
        Glyphs,
        TextSizeLogical,
        RotationDegreesScreen,
        Color,
        HaloColor,
        Opacity,
        HaloWidth,
        HaloBlur,
        OrderMode,
        ViewportYDrawOrder,
        LineWidths,
        LineAdvance,
        UnrotatedBounds,
        RepeatOrdinal,
        SharedShapeTemplate,
        CurvedGlyphs);

    private static IReadOnlyList<T> Snapshot<T>(IReadOnlyList<T> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return Array.AsReadOnly(values.ToArray());
    }

    private static void RequireFinite(double value, string name)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(name, "Value must be finite.");
    }
}

/// <summary>One positioned glyph; the Glyph reference is the S5 ready-cache entry.</summary>
internal readonly record struct GlyphLogicalCell(double Left, double Top, double Right, double Bottom)
{
    internal void Validate()
    {
        if (!double.IsFinite(Left) || !double.IsFinite(Top)
            || !double.IsFinite(Right) || !double.IsFinite(Bottom)
            || Right < Left || Bottom < Top)
        {
            throw new ArgumentOutOfRangeException(nameof(GlyphLogicalCell));
        }
    }
}

internal sealed class PositionedGlyph
{
    internal PositionedGlyph(int codePoint, GlyphRecord glyph, double baselineX, double baselineY, int lineIndex)
        : this(
            codePoint,
            glyph,
            baselineX,
            baselineY,
            lineIndex,
            DefaultLogicalCell(glyph))
    {
    }

    internal PositionedGlyph(
        int codePoint,
        GlyphRecord glyph,
        double baselineX,
        double baselineY,
        int lineIndex,
        GlyphLogicalCell logicalCell)
    {
        if (codePoint < 0 || codePoint > 0x10FFFF
            || codePoint is >= 0xD800 and <= 0xDFFF)
        {
            throw new ArgumentOutOfRangeException(nameof(codePoint));
        }

        Glyph = glyph ?? throw new ArgumentNullException(nameof(glyph));
        if (!double.IsFinite(baselineX) || !double.IsFinite(baselineY))
        {
            throw new ArgumentOutOfRangeException(nameof(baselineX));
        }

        if (lineIndex < 0) throw new ArgumentOutOfRangeException(nameof(lineIndex));
        logicalCell.Validate();
        CodePoint = codePoint;
        BaselineX = baselineX;
        BaselineY = baselineY;
        LineIndex = lineIndex;
        LogicalCell = logicalCell;
    }

    internal int CodePoint { get; }
    internal GlyphRecord Glyph { get; }
    internal double BaselineX { get; }
    internal double BaselineY { get; }
    internal int LineIndex { get; }
    internal GlyphLogicalCell LogicalCell { get; }

    private static GlyphLogicalCell DefaultLogicalCell(GlyphRecord glyph)
    {
        ArgumentNullException.ThrowIfNull(glyph);
        return new GlyphLogicalCell(
            glyph.Left,
            -glyph.Top,
            glyph.Left + glyph.Width,
            -glyph.Top + glyph.Height);
    }
}

/// <summary>Optional deterministic seams used by the acceptance tests.</summary>
internal sealed class PointLabelCandidatePlannerTestHooks
{
    internal Action? PointBreakCompared { get; init; }
    internal Action? BeforeFrameStyleEvaluation { get; init; }
    internal Action? BeforeRetry { get; init; }
    internal Action<PreparedSymbolTileData>? BeforePreparedCandidateCommit { get; init; }
    internal Action<PreparedLabelData>? BeforeCandidateCommit { get; init; }
    internal Action? BeforeLineRepeatShapeTemplate { get; init; }
    internal Action? BeforeLineRepeatCandidateCommit { get; init; }
    internal Action? BeforeLineRepeatCapacityDiagnostic { get; init; }
    internal Action? BeforeLineRepeatFailureDiagnostic { get; init; }
    internal Action<PreparedDeferredSymbolData>? DeferredPlacementEvaluated { get; init; }
    internal Action<PreparedDeferredSymbolData, bool>? DeferredBranchEvaluated { get; init; }
    internal Action? BeforeLineRepeatCommit { get; init; }
    internal Action<int>? BeforeLineRepeatResolveAttempt { get; init; }
    internal Action<int, IReadOnlyList<LineRepeatPhaseDescriptor>, ulong>? LineRepeatAttemptSnapshotBuilt { get; init; }
    internal Action<int>? BeforeLineRepeatAttemptSnapshot { get; init; }
    internal Func<bool>? RejectLineRepeatCommitClaim { get; init; }
    internal Func<int, bool>? FailLineRepeatRebuild { get; init; }
    internal Func<bool, bool>? LinePhaseInputSettledOverride { get; init; }
    internal LineRepeatPlannerOptions? LineRepeatOptions { get; init; }
    internal double? LineRepeatSpacingOverride { get; init; }
}

/// <summary>Builds backend-neutral point text candidates from ready glyphs.</summary>
internal sealed partial class PointLabelCandidatePlanner
{
    private readonly SymbolPreparationRuntime _runtime;
    private readonly PointLabelCandidatePlannerTestHooks? _testHooks;
    private readonly object _capacityDiagnosticGate = new();
    // Capacity/failure exclusions belong to the prepared label and active
    // presentation lifecycles, never to a planner-global FIFO.  A weak frame
    // lease is supplied by LabelPathDiagnosticCollector.BeginPresentation and
    // is retired by Complete/Dispose; ConditionalWeakTable therefore retains
    // only live label/lease pairs and permits a later presentation to reuse the
    // same HostingFrameId without inheriting stale state.
    private readonly ConditionalWeakTable<PreparedLabelData, CapacityDiagnosticMarker>
        _capacityDiagnosticMarkers = new();
    private readonly LineRepeatPlannerOptions _lineRepeatOptions;
    private readonly ConditionalWeakTable<PreparedLabelData, LineRepeatCapacityMarker>
        _lineRepeatCapacityMarkers = new();
    private readonly ConditionalWeakTable<PreparedLabelData, LineRepeatFailureMarker>
        _lineRepeatFailureMarkers = new();

    internal PointLabelCandidatePlanner(
        SymbolPreparationRuntime runtime,
        PointLabelCandidatePlannerTestHooks? testHooks = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _testHooks = testHooks;
        _lineRepeatOptions = testHooks?.LineRepeatOptions ?? LineRepeatPlannerOptions.Default;
    }

    internal SymbolPreparationRuntime Runtime => _runtime;

    private enum TextWorkingSetAdmission
    {
        NotApplicable = 0,
        Selected = 1,
        KnownFailure = 2,
        CapacityExcluded = 3,
    }

    private readonly record struct TextBundleKey(
        PreparedSymbolTileData Prepared,
        PreparedLabelData Label,
        TilePlacement Placement);

    private sealed class CapacityDiagnosticMarker
    {
    }

    private sealed class LineRepeatCapacityMarker
    {
        private readonly ConditionalWeakTable<LabelPathPresentationLease, FrameMarker> _frames = new();

        internal bool TryMark(LabelPathPresentationLease lease)
        {
            if (_frames.TryGetValue(lease, out _)) return false;
            _frames.Add(lease, new FrameMarker());
            return true;
        }
    }

    private sealed class LineRepeatFailureMarker
    {
        internal ConditionalWeakTable<LabelPathPresentationLease, FrameMarker> EvaluationFailureFrames { get; } = new();
        internal ConditionalWeakTable<LabelPathPresentationLease, FrameMarker> LinePathTooShortFrames { get; } = new();
    }

    private sealed class FrameMarker
    {
    }

    private sealed class TextGlyphBundle
    {
        private string? _groupId;
        private readonly HashSet<PreparedGlyphRequest> _requestSet = [];
        private readonly List<VisibleGlyphDemand> _demands = [];
        private readonly List<PreparedGlyphRequest> _requests = [];

        internal TextGlyphBundle(
            TextBundleKey key,
            StableGroupOrderKey stableGroupOrderKey,
            double? sortKey)
        {
            Key = key;
            StableGroupOrderKey = stableGroupOrderKey;
            SortKey = sortKey;
        }

        internal TextBundleKey Key { get; }
        internal StableGroupOrderKey StableGroupOrderKey { get; }
        internal string GroupId => _groupId ??= GroupIdEncoder.Encode(Key.Label.Identity, Key.Placement);
        internal double? SortKey { get; }
        internal IReadOnlyList<PreparedGlyphRequest> Requests => _requests;
        internal IReadOnlyList<VisibleGlyphDemand> Demands => _demands;

        internal void Add(PreparedGlyphRequest request, int requestIndex)
        {
            if (!_requestSet.Add(request)) return;
            _requests.Add(request);
            _demands.Add(new VisibleGlyphDemand(Key.Prepared, request, requestIndex));
        }
    }

    private sealed class TextWorkingSetSelection
    {
        internal HashSet<TextBundleKey> Selected { get; } = [];
        internal Dictionary<TextBundleKey, TextWorkingSetAdmission> Admissions { get; } = [];
        internal List<VisibleGlyphDemand> Demands { get; } = [];
        internal List<PreparedLabelData> Labels { get; } = [];
        internal bool HasKnownGlyphFailure { get; set; }
    }

    private sealed class TextGlyphBundleComparer : IComparer<TextGlyphBundle>
    {
        internal static TextGlyphBundleComparer Instance { get; } = new();

        public int Compare(TextGlyphBundle? x, TextGlyphBundle? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            var result = y.Key.Label.Identity.DocumentLayerIndex.CompareTo(
                x.Key.Label.Identity.DocumentLayerIndex);
            if (result != 0) return result;

            result = CompareSortKey(x.SortKey, y.SortKey);
            if (result != 0) return result;

            result = x.StableGroupOrderKey.CompareTo(y.StableGroupOrderKey);
            return result != 0
                ? result
                : StringComparer.Ordinal.Compare(x.GroupId, y.GroupId);
        }

        private static int CompareSortKey(double? x, double? y)
        {
            if (x.HasValue != y.HasValue) return x.HasValue ? -1 : 1;
            return x.HasValue ? x.Value.CompareTo(y!.Value) : 0;
        }
    }

    internal PointLabelFrameResult PrepareFrame(
        IReadOnlyList<VisiblePreparedSymbolTile> visible,
        ViewportSnapshot viewport,
        int maxRetryAttempts = 32)
    {
        if (!_runtime.TryAcquireFrameBuildPermit(out var permit) || permit is null)
        {
            throw new ObjectDisposedException(nameof(SymbolPreparationRuntime));
        }

        using (permit)
        using (_runtime.EnterFrameBuildPermit(permit))
        {
            return PrepareFrameCoreUnscoped(visible, viewport, permit, maxRetryAttempts, null, null);
        }
    }

    internal PointLabelFrameResult PrepareFrame(
        IReadOnlyList<VisiblePreparedSymbolTile> visible,
        ViewportSnapshot viewport,
        HostingFrameId hostingFrame,
        int maxRetryAttempts = 32)
    {
        if (!_runtime.TryAcquireFrameBuildPermit(out var permit) || permit is null)
        {
            throw new ObjectDisposedException(nameof(SymbolPreparationRuntime));
        }

        using (permit)
        using (_runtime.EnterFrameBuildPermit(permit))
        {
            return PrepareFrameCore(visible, viewport, permit, maxRetryAttempts, hostingFrame, null);
        }
    }

    internal PointLabelFrameResult PrepareFrame(
        IReadOnlyList<VisiblePreparedSymbolTile> visible,
        ViewportSnapshot viewport,
        LabelPathPresentationLease? presentationLease,
        int maxRetryAttempts = 32)
    {
        if (!_runtime.TryAcquireFrameBuildPermit(out var permit) || permit is null)
        {
            throw new ObjectDisposedException(nameof(SymbolPreparationRuntime));
        }

        using (permit)
        using (_runtime.EnterFrameBuildPermit(permit))
        {
            return PrepareFrameCore(
                visible,
                viewport,
                permit,
                maxRetryAttempts,
                presentationLease?.Identity,
                presentationLease);
        }
    }

    internal PointLabelFrameResult PrepareFrame(
        IReadOnlyList<VisiblePreparedSymbolTile> visible,
        ViewportSnapshot viewport,
        FrameBuildPermit permit,
        int maxRetryAttempts = 32)
    {
        ArgumentNullException.ThrowIfNull(permit);
        if (!_runtime.ValidateFrameBuildPermit(permit))
        {
            throw new ObjectDisposedException(nameof(FrameBuildPermit));
        }

        using var scope = _runtime.EnterFrameBuildPermit(permit);
        return PrepareFrameCoreUnscoped(visible, viewport, permit, maxRetryAttempts, null, null);
    }

    internal PointLabelFrameResult PrepareFrame(
        IReadOnlyList<VisiblePreparedSymbolTile> visible,
        ViewportSnapshot viewport,
        HostingFrameId hostingFrame,
        FrameBuildPermit permit,
        int maxRetryAttempts = 32)
    {
        ArgumentNullException.ThrowIfNull(permit);
        if (!_runtime.ValidateFrameBuildPermit(permit))
        {
            throw new ObjectDisposedException(nameof(FrameBuildPermit));
        }

        using var scope = _runtime.EnterFrameBuildPermit(permit);
        return PrepareFrameCore(visible, viewport, permit, maxRetryAttempts, hostingFrame, null);
    }

    internal PointLabelFrameResult PrepareFrame(
        IReadOnlyList<VisiblePreparedSymbolTile> visible,
        ViewportSnapshot viewport,
        LabelPathPresentationLease? presentationLease,
        FrameBuildPermit permit,
        int maxRetryAttempts = 32)
    {
        ArgumentNullException.ThrowIfNull(permit);
        if (!_runtime.ValidateFrameBuildPermit(permit))
        {
            throw new ObjectDisposedException(nameof(FrameBuildPermit));
        }

        using var scope = _runtime.EnterFrameBuildPermit(permit);
        return PrepareFrameCore(
            visible,
            viewport,
            permit,
            maxRetryAttempts,
            presentationLease?.Identity,
            presentationLease);
    }

    internal PointLabelFrameResult PrepareFrameWithAssetReadiness(
        IReadOnlyList<VisiblePreparedSymbolTile> visible,
        ViewportSnapshot viewport,
        HostingFrameId? hostingFrame,
        LabelPathPresentationLease? presentationLease,
        FrameBuildPermit permit,
        Func<FrameAssetDemandReadiness, IDisposable?> afterAssetsPrepared)
    {
        if (!_runtime.ValidateFrameBuildPermit(permit)) throw new ObjectDisposedException(nameof(FrameBuildPermit));
        using var scope = _runtime.EnterFrameBuildPermit(permit);
        return PrepareFrameCoreUnscoped(visible, viewport, permit, 32, hostingFrame, presentationLease, afterAssetsPrepared);
    }

    private PointLabelFrameResult PrepareFrameCore(
        IReadOnlyList<VisiblePreparedSymbolTile> visible,
        ViewportSnapshot viewport,
        FrameBuildPermit? permit,
        int maxRetryAttempts,
        HostingFrameId? hostingFrame,
        LabelPathPresentationLease? presentationLease)
    {
        // The presentation lifetime is admitted by MapSession and transferred
        // to MapFrame.  The planner is record-only: it must never create or
        // terminate a standalone scope because that would split D5b-D8 from
        // the real frame and let cap/no-op frames escape their bound.
        return PrepareFrameCoreUnscoped(
            visible,
            viewport,
            permit,
            maxRetryAttempts,
            hostingFrame,
            presentationLease);
    }

    private PointLabelFrameResult PrepareFrameCoreUnscoped(
        IReadOnlyList<VisiblePreparedSymbolTile> visible,
        ViewportSnapshot viewport,
        FrameBuildPermit? permit,
        int maxRetryAttempts,
        HostingFrameId? hostingFrame,
        LabelPathPresentationLease? presentationLease,
        Func<FrameAssetDemandReadiness, IDisposable?>? afterAssetsPrepared = null)
    {
        ArgumentNullException.ThrowIfNull(visible);
        ArgumentNullException.ThrowIfNull(viewport);
        if (maxRetryAttempts is < 1 or > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetryAttempts), maxRetryAttempts, "Attempts must be in [1, 32].");
        }

        _runtime.FrameDiagnostics?.RecordCandidateFramePass();

        var pairs = new HashSet<PreparedPlacementKey>();
        var distinctLive = new List<PreparedSymbolTileData>();
        var distinctSet = new HashSet<PreparedSymbolTileData>(ReferenceComparer<PreparedSymbolTileData>.Instance);
        foreach (var item in visible)
        {
            ArgumentNullException.ThrowIfNull(item);
            if (!_runtime.IsOwnedPrepared(item.Prepared))
            {
                throw new ArgumentException("The prepared tile belongs to another runtime.", nameof(visible));
            }

            if (item.Prepared.Tile != item.Placement.Tile)
            {
                throw new ArgumentException("Placement must reference the prepared canonical tile.", nameof(visible));
            }

            if (!pairs.Add(new PreparedPlacementKey(item.Prepared, item.Placement)))
            {
                throw new ArgumentException("The same prepared/placement pair was supplied twice.", nameof(visible));
            }

            if (!item.Prepared.IsDisposed && distinctSet.Add(item.Prepared))
            {
                distinctLive.Add(item.Prepared);
            }
            else if (item.Prepared.IsDisposed)
            {
                ForgetCapacityDiagnostics(item.Prepared);
            }
        }

        _testHooks?.BeforeRetry?.Invoke();
        visible = FilterAtBucketZoom(visible, viewport);
        visible = ExpandLineLayoutTiles(visible, viewport);
        using var compositeIdentityScope = CompositeLabelIdentityContext.Enter(visible);
        var projector = new ScreenProjector(viewport);
        var frameStyles = new Dictionary<CompiledSymbolStyle, FrameSymbolStyle?>(
            ReferenceComparer<CompiledSymbolStyle>.Instance);
        Dictionary<SymbolFeatureValues, FrameSymbolStyle>? featureFrameStyles = null;
        var bucketZoom = Math.Floor(viewport.Camera.Zoom);
        FrameSymbolStyle? EvaluateSharedStyle(CompiledSymbolStyle symbol)
        {
            if (!frameStyles.TryGetValue(symbol, out var style))
            {
                style = TryEvaluateFrameStyle(symbol, viewport.Camera.Zoom, out var evaluated) ? evaluated : null;
                frameStyles.Add(symbol, style);
            }
            return style;
        }
        FrameSymbolStyle? EvaluateStyle(PreparedLabelData label)
        {
            var symbol = label.Layer.Symbol!;
            var style = EvaluateSharedStyle(symbol);
            if (style is null || label.FeatureValues is not { } values) return style;
            featureFrameStyles ??= new();
            if (featureFrameStyles.TryGetValue(values, out var featureStyle)) return featureStyle;
            featureStyle = style with
            {
                SortKey = EvaluateLayout(symbol.SortKey, values, bucketZoom, style.SortKey),
                TextAnchor = EvaluateLayout(symbol.TextAnchor, values, bucketZoom, style.TextAnchor),
                IconRotate = EvaluateLayout(symbol.IconRotate, values, bucketZoom, style.IconRotate),
                TextSize = EvaluateSymbolSize(symbol.TextSize, values, viewport.Camera.Zoom, bucketZoom, style.TextSize),
                ShapingTextSize = EvaluateLayout(symbol.TextSize, values, bucketZoom, style.ShapingTextSize ?? style.TextSize),
                IconSize = EvaluateSymbolSize(symbol.IconSize, values, viewport.Camera.Zoom, bucketZoom, style.IconSize),
                CollisionTextSize = EvaluateCollisionSize(symbol.TextSize, values, bucketZoom, style.CollisionTextSize),
                CollisionIconSize = EvaluateCollisionSize(symbol.IconSize, values, bucketZoom, style.CollisionIconSize),
                TextColor = EvaluateSymbolPaint(symbol.TextColor, values, viewport.Camera.Zoom, bucketZoom, style.TextColor, FeaturePaintValues.CompositeColor),
                TextHaloColor = EvaluateSymbolPaint(symbol.TextHaloColor, values, viewport.Camera.Zoom, bucketZoom, style.TextHaloColor, FeaturePaintValues.CompositeColor),
                IconOpacity = EvaluateSymbolPaint(symbol.IconOpacity, values, viewport.Camera.Zoom, bucketZoom, style.IconOpacity, StyleValueInterpolation.Number),
            };
            featureFrameStyles.Add(values, featureStyle);
            return featureStyle;
        }
        var textBundles = new List<TextGlyphBundle>();
        // A line path is frame-local.  Build and sample it exactly once for
        // each visible line label/placement, then reuse the immutable result
        // for both glyph working-set admission and candidate construction.
        var lineSelections = new Dictionary<TextBundleKey, LineFrameSelection?>();
        var visibleLabelIdentities = new Dictionary<PreparedSymbolTileData, HashSet<PreparedLabelIdentity>>(
            ReferenceComparer<PreparedSymbolTileData>.Instance);
        var frameIconIntents = new Dictionary<PreparedLabelData, FrameIconIntent>(
            ReferenceComparer<PreparedLabelData>.Instance);
        foreach (var item in visible)
        {
            using var itemIdentityScope = CompositeLabelIdentityContext.EnterItem(item);
            if (item.Prepared.IsDisposed)
            {
                ForgetCapacityDiagnostics(item.Prepared);
                continue;
            }
            foreach (var label in item.Labels)
            {
                if (item.PointOnly && !label.Geometry.IsPoint) continue;
                if (!label.Layer.IsVisibleAt(viewport.Camera.Zoom))
                {
                    if (hostingFrame is { } excludedFrame && _runtime.LabelPathCollector is not null)
                    {
                        RecordFrame(
                            presentationLease,
                            excludedFrame,
                            LabelDiagnosticOutcome.Terminal,
                            LabelDiagnosticReason.ExpectedZoomExclusion,
                            label: LabelTraceId.Create(
                                label.Identity,
                                item.Placement,
                                item.Origin,
                                LabelRole.Text),
                            detail: $"layer={label.Identity.DocumentLayerIndex};feature={label.Identity.FeatureStableOrdinal}");
                    }

                    continue;
                }

                if (!visibleLabelIdentities.TryGetValue(item.Prepared, out var identities))
                {
                    identities = [];
                    visibleLabelIdentities.Add(item.Prepared, identities);
                }

                identities.Add(label.Identity);
                var textKey = new TextBundleKey(item.Prepared, label, item.Placement);
                LineFrameSelection? lineSelection = null;
                if (label.Geometry.IsLine)
                {
                    FrameSymbolStyle? frameStyle = null;
                    if (label.Layer.Symbol is not null
                        && EvaluateStyle(label) is { } evaluatedStyle)
                    {
                        frameStyle = evaluatedStyle;
                    }

                    var linePlacementEligible = label.Geometry.IsPolygon
                        ? frameStyle?.Placement == SymbolPlacement.LineCenter
                        : frameStyle?.Placement is SymbolPlacement.Line or SymbolPlacement.LineCenter;
                    if (linePlacementEligible)
                    {
                        lineSelection = BuildLineSelection(
                            label,
                            item.Placement,
                            projector,
                            frameStyle!.Placement,
                            _testHooks?.LineRepeatSpacingOverride ?? frameStyle!.Spacing,
                            hostingFrame,
                            presentationLease,
                            item.Origin,
                            _lineRepeatOptions);
                        if (lineSelection is not null
                            && label.Text?.CodePoints.Contains(0x000A) == true)
                        {
                            RecordLineFrameDiagnostic(
                                hostingFrame,
                                presentationLease,
                                frameStyle!.TextRotationAlignment == SymbolRotationAlignment.Viewport
                                    ? LabelDiagnosticReason.MultilineLineText
                                    : LabelDiagnosticReason.CurvedTextMultipleLinesUnsupported,
                                label,
                                item.Placement,
                                item.Origin,
                                "multiline line text is outside the straight subset");
                            lineSelection = null;
                        }
                    }
                    else if (frameStyle is { Placement: SymbolPlacement.Point })
                    {
                        _runtime.RecordFrameCapabilityOnce(
                            item.Prepared,
                            label.Identity,
                            FrameCapability.LinePlacementMismatch);

                        if (hostingFrame is { } mismatchFrame)
                        {
                            RecordLineFrameDiagnostic(
                                mismatchFrame,
                                presentationLease,
                                LabelDiagnosticReason.LinePlacementMismatch,
                                label,
                                item.Placement,
                                item.Origin,
                                "LineString requires symbol-placement=line or line-center");
                        }
                    }

                    lineSelections[textKey] = lineSelection;
                }

                if (label.Text is not null)
                {
                    if (TryCreateTextGlyphBundle(
                            item.Prepared,
                            label,
                            item.Placement,
                            viewport,
                            projector,
                            lineSelection,
                            EvaluateStyle,
                            out var bundle))
                    {
                        textBundles.Add(bundle);
                    }
                }

                var symbol = label.Layer.Symbol;
                var cameraIconName = label.Icon.IsDeferredCamera && symbol is not null && IsCameraExpression(symbol.IconImage)
                    ? EvaluateSharedStyle(symbol)?.CameraIconName : null;
                var intent = ResolveFrameIconIntent(label, viewport.Camera.Zoom, cameraIconName);
                if (intent is not null)
                {
                    frameIconIntents.TryAdd(label, intent);
                    if (hostingFrame is { } intentFrame)
                    {
                        RecordFrame(
                            presentationLease,
                            intentFrame,
                            LabelDiagnosticOutcome.Reached,
                            label.Icon.IsDeferredCamera
                                ? LabelDiagnosticReason.DeferredCameraIcon
                                : LabelDiagnosticReason.None,
                            label: LabelTraceId.Create(
                                label.Identity,
                                item.Placement,
                                item.Origin,
                                LabelRole.Icon),
                            detail: $"icon={intent.Name}");
                    }
                }
            }
        }

        var textWorkingSet = SelectTextWorkingSet(textBundles);
        var retryAttempts = _runtime.EnsureVisibleGlyphDemands(textWorkingSet.Demands, maxRetryAttempts);
        foreach (var prepared in distinctLive)
        {
            if (visibleLabelIdentities.TryGetValue(prepared, out var identities))
            {
                _runtime.ObserveGlyphFailures(prepared, identities);
            }
        }

        var candidates = new List<PointTextCandidate>();
        var iconCandidates = new List<PointIconCandidate>();
        var candidateOwners = new List<PreparedSymbolTileData>();
        var iconCandidateOwners = new List<PreparedSymbolTileData>();
        var lineBatches = new List<LineRepeatCandidateBatch>();
        var tileRepeatIndex = new TileAnchorRepeatIndex();
        var linePhaseInputSettled = true;

        var frameIconIdentities = frameIconIntents.Values
            .Select(static intent => intent.Label.Identity)
            .ToHashSet();
        SpritePixelRatio? spriteRatio = null;
        if (frameIconIntents.Count > 0)
        {
            spriteRatio = SpriteAssetManager.SelectPixelRatio(viewport.Metrics.DeviceScale);
            if (_runtime.SpriteManager is not null)
            {
                _runtime.EnsureSpriteAtlasRequested(spriteRatio.Value);
                foreach (var prepared in distinctLive)
                {
                    _runtime.ObserveSpriteFailures(prepared, spriteRatio.Value, frameIconIdentities);
                }
            }
        }

        // The live locals are the frame-local selection snapshot. Keep the
        // same paths, demands, icon intents, draw pins and diagnostic scope.
        using var localScope = _runtime.EnterLocalFrame(textWorkingSet.Labels);
        using var assetPhaseScope = afterAssetsPrepared?.Invoke(
            _runtime.GetSelectedFrameAssetReadiness(textWorkingSet.Demands, spriteRatio, textWorkingSet.HasKnownGlyphFailure));

        foreach (var item in visible)
        {
            using var itemIdentityScope = CompositeLabelIdentityContext.EnterItem(item);
            if (item.Prepared.IsDisposed)
            {
                ForgetCapacityDiagnostics(item.Prepared);
                continue;
            }

            _testHooks?.BeforePreparedCandidateCommit?.Invoke(item.Prepared);
            if (item.Prepared.IsDisposed)
            {
                ForgetCapacityDiagnostics(item.Prepared);
                continue;
            }

            foreach (var deferred in item.Prepared.DeferredSymbols)
            {
                if (item.IsLineSlice) continue;
                if (item.PointOnly) continue;
                if (deferred.Layer.IsVisibleAt(viewport.Camera.Zoom))
                {
                    var placement = EvaluatePlacement(deferred.Layer, viewport.Camera.Zoom);
                    _testHooks?.DeferredPlacementEvaluated?.Invoke(deferred);
                    _testHooks?.DeferredBranchEvaluated?.Invoke(deferred, placement == SymbolPlacement.Point);
                    // S8b consumes the straight text-only line subset.  A
                    // deferred line icon group has its own bounded capability
                    // and is only observable when the frame placement remains
                    // line.  A point (or failed/default) placement is a
                    // placement mismatch and must not masquerade as an icon
                    // deferral.  Both records go through the runtime collector
                    // even when no hosting D5 frame is supplied.
                    var capability = deferred.Reason == DeferredSymbolReason.LineIconGroup
                        && placement is SymbolPlacement.Line or SymbolPlacement.LineCenter
                        ? FrameCapability.LineIconGroupDeferred
                        : FrameCapability.LinePlacementMismatch;
                    _runtime.RecordFrameCapabilityOnce(
                        item.Prepared,
                        deferred.Identity,
                        capability);
                }
            }

            foreach (var label in item.Labels)
            {
                if (item.Prepared.IsDisposed)
                {
                    ForgetCapacityDiagnostics(item.Prepared);
                    break;
                }
                if (item.PointOnly && !label.Geometry.IsPoint) continue;
                if (!label.Layer.IsVisibleAt(viewport.Camera.Zoom)) continue;

                _testHooks?.BeforeCandidateCommit?.Invoke(label);
                if (item.Prepared.IsDisposed)
                {
                    ForgetCapacityDiagnostics(item.Prepared);
                    break;
                }
                var candidateLineSelection = lineSelections.TryGetValue(
                        new TextBundleKey(item.Prepared, label, item.Placement),
                        out var selectedLineSelection)
                    ? selectedLineSelection
                    : null;
                var textAdmission = textWorkingSet.Admissions.TryGetValue(
                        new TextBundleKey(item.Prepared, label, item.Placement),
                        out var selectedTextAdmission)
                    ? selectedTextAdmission
                    : TextWorkingSetAdmission.NotApplicable;

                // Eligible line labels use one shared shape template and a
                // frame-capped set of repeat seeds.  The batches are merged
                // after all labels are visited so frame admission can use the
                // required label-level round-robin order.
                if (label.Geometry.IsLine && candidateLineSelection is { } repeatSelection)
                {
                    var repeatStyle = label.Layer.Symbol is not null ? EvaluateStyle(label) : null;
                    var repeatBatch = BuildLineRepeatCandidateBatch(
                        item.Prepared,
                        label,
                        item.Placement,
                        viewport,
                        projector,
                        repeatSelection,
                        textAdmission,
                        spriteRatio,
                        frameIconIntents.TryGetValue(label, out var lineIconIntent) ? lineIconIntent : null,
                        item.Origin,
                        hostingFrame,
                        presentationLease,
                        repeatStyle,
                        tileRepeatIndex,
                        out var labelPrerequisitesSettled);
                    linePhaseInputSettled &= labelPrerequisitesSettled;
                    if (repeatBatch is not null)
                    {
                        repeatBatch.Rebuild = CreateLineRepeatRebuild(
                            repeatBatch, viewport, projector, textAdmission, spriteRatio,
                            lineIconIntent, hostingFrame, presentationLease, repeatStyle);
                        lineBatches.Add(repeatBatch);
                    }

                    continue;
                }

                var primaryCandidate = BuildCandidate(
                    item.Prepared,
                    label,
                    item.Placement,
                    viewport,
                    projector,
                    candidateLineSelection,
                    spriteRatio,
                    frameIconIntents.TryGetValue(label, out var iconIntent) ? iconIntent : null,
                    textAdmission,
                    item.Origin,
                    hostingFrame,
                    presentationLease,
                    EvaluateStyle);
                foreach (var variant in ExpandPointVariants(primaryCandidate, label,
                             label.Layer.Symbol?.TextVariableAnchors.Count > 0 ? EvaluateStyle(label) : null,
                             item.Placement, viewport, projector))
                {
                    var candidate = AttachCompositeIdentity(variant, item.CompositeSource, label.Identity);
                    if (candidate is not null && hostingFrame is { } candidateFrame)
                    {
                        if (candidate.Text is not null)
                        {
                            RecordFrame(
                                presentationLease,
                                candidateFrame,
                                LabelDiagnosticOutcome.Reached,
                                LabelDiagnosticReason.CandidateBuilt,
                                count: 1,
                                groupId: candidate.Text.Candidate.GroupId,
                                label: LabelTraceId.Create(
                                    label.Identity,
                                    item.Placement,
                                    item.Origin,
                                    LabelRole.Text),
                                detail: $"layer={label.Identity.DocumentLayerIndex};feature={label.Identity.FeatureStableOrdinal};role=text");
                        }

                        if (candidate.Icon is not null)
                        {
                            RecordFrame(
                                presentationLease,
                                candidateFrame,
                                LabelDiagnosticOutcome.Reached,
                                LabelDiagnosticReason.CandidateBuilt,
                                count: 1,
                                groupId: candidate.Icon.Candidate.GroupId,
                                label: LabelTraceId.Create(
                                    label.Identity,
                                    item.Placement,
                                    item.Origin,
                                    LabelRole.Icon),
                                detail: $"layer={label.Identity.DocumentLayerIndex};feature={label.Identity.FeatureStableOrdinal};role=icon");
                        }
                    }
                    if (candidate?.Text is not null)
                    {
                        RecordCandidateMaterialization(candidate.Text.Candidate);
                        candidates.Add(candidate.Text);
                        candidateOwners.Add(item.Prepared);
                    }

                    if (candidate?.Icon is not null)
                    {
                        RecordCandidateMaterialization(candidate.Icon.Candidate);
                        iconCandidates.Add(candidate.Icon);
                        iconCandidateOwners.Add(item.Prepared);
                    }
                }
            }

            if (item.Prepared.IsDisposed)
            {
                ForgetCapacityDiagnostics(item.Prepared);
                for (var candidateIndex = candidates.Count - 1; candidateIndex >= 0; candidateIndex--)
                {
                    if (!ReferenceEquals(candidateOwners[candidateIndex], item.Prepared)) continue;
                    candidates.RemoveAt(candidateIndex);
                    candidateOwners.RemoveAt(candidateIndex);
                }

                for (var candidateIndex = iconCandidates.Count - 1; candidateIndex >= 0; candidateIndex--)
                {
                    if (!ReferenceEquals(iconCandidateOwners[candidateIndex], item.Prepared)) continue;
                    iconCandidates.RemoveAt(candidateIndex);
                    iconCandidateOwners.RemoveAt(candidateIndex);
                }
            }
        }

        _testHooks?.BeforeLineRepeatCommit?.Invoke();
        linePhaseInputSettled = _testHooks?.LinePhaseInputSettledOverride?.Invoke(linePhaseInputSettled)
            ?? linePhaseInputSettled;
        var lineRepeatPhasePermit = CommitLineRepeatBatches(
            lineBatches,
            candidates,
            candidateOwners,
            iconCandidates,
            iconCandidateOwners,
            hostingFrame,
            presentationLease,
            linePhaseInputSettled,
            out var linePhaseAttempt);

        var ordered = candidates
            .Where((candidate, index) => !candidateOwners[index].IsDisposed)
            .OrderBy(static candidate => candidate.Candidate.StableGroupOrderKey)
            .ThenBy(static candidate => candidate.Candidate.Role)
            .ThenBy(static candidate => candidate.Candidate.VariantId)
            .ThenBy(static candidate => candidate.Candidate.GroupId, StringComparer.Ordinal)
            .ToArray();
        var orderedIcons = iconCandidates
            .Where((candidate, index) => !iconCandidateOwners[index].IsDisposed)
            .OrderBy(static candidate => candidate.Candidate.StableGroupOrderKey)
            .ThenBy(static candidate => candidate.Candidate.Role)
            .ThenBy(static candidate => candidate.Candidate.VariantId)
            .ThenBy(static candidate => candidate.Candidate.GroupId, StringComparer.Ordinal)
            .ToArray();
        if (hostingFrame is { } completedFrame)
        {
            RecordFrame(
                presentationLease,
                completedFrame,
                LabelDiagnosticOutcome.Completed,
                LabelDiagnosticReason.CommandBuilt,
                count: ordered.Length + orderedIcons.Length,
                detail: "candidate frame complete");
        }

        return new PointLabelFrameResult(
            ordered,
            retryAttempts,
            orderedIcons,
            lineRepeatPhasePermit,
            linePhaseAttempt);
    }

    private FrameIconIntent? ResolveFrameIconIntent(
        PreparedLabelData label,
        double zoom,
        string? cameraIconName)
    {
        if (!label.IconRequested) return null;

        string? name;
        if (label.Icon.IsResolved)
        {
            name = label.Icon.Image;
        }
        else if (label.Icon.IsDeferredCamera)
        {
            var symbol = label.Layer.Symbol;
            if (symbol is null) return null;
            var context = new StyleEvaluationContext(zoom, label.Feature);
            var placement = symbol.Placement.Evaluate(context);
            if (!placement.IsSuccess
                || (label.Geometry.IsPolygon
                    ? placement.Value != SymbolPlacement.LineCenter
                    : label.Geometry.IsLine
                    ? placement.Value is not (SymbolPlacement.Line or SymbolPlacement.LineCenter)
                    : placement.Value != SymbolPlacement.Point))
            {
                return null;
            }

            if (IsCameraExpression(symbol.IconImage))
                name = cameraIconName;
            else if (label.FeatureValues is { } values && symbol.IconImage is ExpressionStyleValue<string>)
                name = values.IconName(Math.Floor(zoom));
            else
            {
                var evaluated = symbol.IconImage.Evaluate(context);
                if (!evaluated.IsSuccess) return null;
                name = evaluated.Value;
            }
        }
        else
        {
            return null;
        }

        var resolvedPlacement = label.Layer.Symbol?.Placement.Evaluate(
            new StyleEvaluationContext(zoom, label.Feature));
        if (resolvedPlacement is not { } placementResult
            || !placementResult.IsSuccess
            || (label.Geometry.IsPolygon
                ? placementResult.Value != SymbolPlacement.LineCenter
                : label.Geometry.IsLine
                ? placementResult.Value is not (SymbolPlacement.Line or SymbolPlacement.LineCenter)
                : placementResult.Value != SymbolPlacement.Point))
        {
            return null;
        }

        return string.IsNullOrEmpty(name) ? null : new FrameIconIntent(label, name);
    }

    private static IReadOnlyList<VisiblePreparedSymbolTile> FilterAtBucketZoom(
        IReadOnlyList<VisiblePreparedSymbolTile> visible, ViewportSnapshot viewport)
    {
        if (!visible.Any(item => item.Prepared.HasZoomDependentFilters))
            return visible;
        var bucketZoom = Math.Floor(viewport.Camera.Zoom);
        return visible.Select(item =>
        {
            var labels = new List<PreparedLabelData>();
            foreach (var group in item.Labels.GroupBy(label => label.Layer.DocumentLayerIndex))
            {
                var layer = group.First().Layer;
                var start = labels.Count;
                if (layer.Filter.Dependencies.HasFlag(StyleDependencies.Zoom))
                {
                    labels.AddRange(group.Where(label => layer.MatchesAtBucketZoom(label.Feature, bucketZoom)));
                    PreparedLineMerger.Merge(labels, start, (int)bucketZoom);
                }
                else labels.AddRange(group);
            }
            return new VisiblePreparedSymbolTile(item.Prepared, item.Placement, item.Origin, item.CompositeSource,
                item.PointOnly, item.SourceMaxZoom) { FrameLabels = labels, IsLineSlice = item.IsLineSlice };
        }).ToArray();
    }

    private static IReadOnlyList<VisiblePreparedSymbolTile> ExpandLineLayoutTiles(
        IReadOnlyList<VisiblePreparedSymbolTile> visible, ViewportSnapshot viewport)
    {
        var expanded = new List<VisiblePreparedSymbolTile>();
        // Frame-local only. Prepared reference contains content/style revision;
        // canonical child geometry is shared between wrap copies and retries.
        var cache = new Dictionary<(PreparedSymbolTileData Parent, TileId Child), IReadOnlyList<PreparedLabelData>>();
        var coverage = new Dictionary<int, IReadOnlyList<TilePlacement>>();
        foreach (var item in visible)
        {
            var parent = item.Prepared;
            if (item.PointOnly || parent.IsDisposed || item.SourceMaxZoom is not { } maxZoom
                || parent.Tile.Z != maxZoom
                || LineLabelTileSlice.LayoutZoom(viewport.Camera.Zoom, maxZoom) <= parent.Tile.Z)
            {
                expanded.Add(item);
                continue;
            }
            var z = LineLabelTileSlice.LayoutZoom(viewport.Camera.Zoom, maxZoom);
            bool IsLine(PreparedLabelData label) => label.Geometry.Kind == PreparedLabelGeometry.GeometryKind.Line
                && label.Layer.Symbol?.Placement.Evaluate(new StyleEvaluationContext(viewport.Camera.Zoom, label.Feature))
                    is { IsSuccess: true, Value: SymbolPlacement.Line };
            expanded.Add(new VisiblePreparedSymbolTile(parent, item.Placement, item.Origin, item.CompositeSource,
                item.PointOnly, maxZoom) { FrameLabels = item.Labels.Where(label => !IsLine(label)).ToArray() });
            if (!coverage.TryGetValue(z, out var children))
            {
                children = TileCoverage.ComputeNorthUp(viewport.Camera.CenterWorld, viewport.Camera.Zoom,
                    viewport.Metrics, new TilePyramidSpec(z, z, true));
                coverage.Add(z, children);
            }
            var factor = 1L << (z - parent.Tile.Z);
            foreach (var child in children.Where(child => child.Wrap == item.Placement.Wrap
                && child.Tile.X / factor == parent.Tile.X && child.Tile.Y / factor == parent.Tile.Y)
                .OrderByDescending(child => child.Tile.Y).ThenByDescending(child => child.Tile.X))
            {
                if (!cache.TryGetValue((parent, child.Tile), out var labels))
                {
                    var sliced = new List<PreparedLabelData>();
                    foreach (var label in parent.UnmergedLineLabels.Where(label => IsLine(label)
                        && (!label.Layer.Filter.Dependencies.HasFlag(StyleDependencies.Zoom)
                            || label.Layer.MatchesAtBucketZoom(label.Feature, Math.Floor(viewport.Camera.Zoom)))))
                    {
                        var parts = LineLabelTileSlice.Slice(label.Geometry.LineParts, label.Extent, parent.Tile, child.Tile);
                        if (parts.Count == 0) continue;
                        var normalized = parts.Select(part => (IReadOnlyList<TileLocalPoint>)part.Select(p =>
                            new TileLocalPoint(TileLineAnchors.Round(p.X * 8192 / label.Extent),
                                TileLineAnchors.Round(p.Y * 8192 / label.Extent))).ToArray()).ToArray();
                        sliced.Add(new PreparedLabelData(label.Identity, label.Layer, label.Feature,
                            PreparedLabelGeometry.MergedLine(normalized, 8192), label.Text, label.Icon, label.IconRequested, label.FeatureValues));
                    }
                    // Merge independently per layer, preserving original feature order.
                    var merged = new List<PreparedLabelData>();
                    foreach (var layer in sliced.GroupBy(label => label.Layer.DocumentLayerIndex))
                    {
                        var start = merged.Count;
                        merged.AddRange(layer);
                        PreparedLineMerger.Merge(merged, start, z);
                    }
                    labels = merged;
                    cache.Add((parent, child.Tile), labels);
                }
                var placed = labels.Select(label => new PreparedLabelData(label.Identity, label.Layer, label.Feature,
                    label.Geometry, label.Text, label.Icon, label.IconRequested, label.FeatureValues) { DataPlacement = item.Placement }).ToArray();
                expanded.Add(new VisiblePreparedSymbolTile(parent, child, item.Origin, item.CompositeSource,
                    false, maxZoom) { FrameLabels = placed, IsLineSlice = true });
            }
        }
        return expanded;
    }

    private LineFrameSelection? BuildLineSelection(
        PreparedLabelData label,
        TilePlacement placement,
        ScreenProjector projector,
        SymbolPlacement placementMode,
        double spacing,
        HostingFrameId? hostingFrame,
        LabelPathPresentationLease? presentationLease,
        MapPresentationOrigin origin,
        LineRepeatPlannerOptions repeatOptions)
    {
        if (!label.Geometry.IsLine
            || (label.Geometry.IsPolygon && placementMode != SymbolPlacement.LineCenter)) return null;

        try
        {
            var tileParts = placementMode == SymbolPlacement.Line
                ? TileLineAnchors.Clip(label.Geometry.LineParts, label.Geometry.Extent) : null;
            var geometry = new TileGeometryContext(placement, tileParts is null ? label.Geometry.Extent : 8192);
            var path = LineLabelPathBuilder.Build(tileParts ?? label.Geometry.LineParts, geometry, projector);
            if (path.Parts.Count == 0)
            {
                RecordLineFrameDiagnostic(
                    hostingFrame,
                    presentationLease,
                    placementMode == SymbolPlacement.LineCenter
                        ? LabelDiagnosticReason.LineCenterNoUsablePart
                        : LabelDiagnosticReason.DegenerateLinePath,
                    label,
                    placement,
                    origin,
                    "line path has no non-degenerate part");
                return null;
            }

            // Admission only needs a path/seed; actual line anchors require ready glyph widths.
            var repeatPlan = placementMode == SymbolPlacement.Line && (!double.IsFinite(spacing) || spacing < 1)
                ? new LineRepeatFramePlan([], [], hasRemainingRawInstances: false, invalidSpacing: true)
                : BuildLineCenterPlan(path);
            if (repeatPlan.InvalidSpacing)
            {
                RecordLineFrameDiagnostic(
                    hostingFrame,
                    presentationLease,
                    LabelDiagnosticReason.EvaluationFailure,
                    label,
                    placement,
                    origin,
                    "symbol-spacing must be finite and at least 1 logical pixel");
                return null;
            }

            if (repeatPlan.Instances.Count == 0)
            {
                RecordLineFrameDiagnostic(
                    hostingFrame,
                    presentationLease,
                    LabelDiagnosticReason.DegenerateLinePath,
                    label,
                    placement,
                    origin,
                    "line repeat lattice has no valid instances");
                return null;
            }

            var primary = repeatPlan.Instances[0];
            return new LineFrameSelection(
                primary.ScreenAnchor,
                primary.TangentDegreesScreen,
                repeatPlan.Parts.First(part => part.SourcePartOrdinal == primary.SourcePartOrdinal).TotalLengthLogical,
                primary.SourcePartOrdinal,
                repeatPlan,
                path,
                placementMode,
                primary.DistanceLogical,
                tileParts);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or OverflowException)
        {
            RecordLineFrameDiagnostic(
                hostingFrame,
                presentationLease,
                LabelDiagnosticReason.DegenerateLinePath,
                label,
                placement,
                origin,
                "line path projection failed");
            return null;
        }
    }

    private static LineRepeatFramePlan BuildLineCenterPlan(LineLabelScreenPath path)
    {
        var instances = path.Parts
            .OrderBy(static part => part.SourcePartOrdinal)
            .Select(part =>
            {
                var distance = part.TotalLengthLogical / 2.0;
                var sample = part.Sample(distance);
                return new LineRepeatInstance(
                    part.SourcePartOrdinal,
                    part.SourcePartOrdinal,
                    0,
                    distance,
                    sample.Position,
                    sample.TangentDegreesScreen);
            })
            .ToArray();
        var parts = path.Parts
            .OrderBy(static part => part.SourcePartOrdinal)
            .Select(part => new LineRepeatPartPlan(
                part.SourcePartOrdinal,
                part.TotalLengthLogical,
                instances.Where(instance => instance.SourcePartOrdinal == part.SourcePartOrdinal).ToArray()))
            .ToArray();
        return new LineRepeatFramePlan(parts, instances, hasRemainingRawInstances: false);
    }

    private LineRepeatCandidateBatch? BuildLineRepeatCandidateBatch(
        PreparedSymbolTileData prepared,
        PreparedLabelData label,
        TilePlacement placement,
        ViewportSnapshot viewport,
        ScreenProjector projector,
        LineFrameSelection lineSelection,
        TextWorkingSetAdmission textAdmission,
        SpritePixelRatio? spriteRatio,
        FrameIconIntent? iconIntent,
        MapPresentationOrigin origin,
        HostingFrameId? hostingFrame,
        LabelPathPresentationLease? presentationLease,
        FrameSymbolStyle? style,
        TileAnchorRepeatIndex repeatIndex,
        out bool prerequisitesSettled)
    {
        prerequisitesSettled = true;
        var compositeIdentity = CompositeLabelIdentityContext.Resolve(label.Identity, placement);
        var text = label.Text;
        var textRequested = text is { ResolvedText.Length: > 0 };
        var iconRequested = iconIntent is not null;
        if (!textRequested && !iconRequested)
        {
            return null;
        }

        if (textRequested && textAdmission == TextWorkingSetAdmission.CapacityExcluded)
        {
            if (hostingFrame is { } capacityFrame)
            {
                RecordTextCapacityExclusion(
                    label,
                    placement,
                    origin,
                    capacityFrame,
                    presentationLease);
            }

        }

        if (style is null
            || style.Placement is not (SymbolPlacement.Line or SymbolPlacement.LineCenter))
        {
            return null;
        }

        if (textRequested
            && textAdmission != TextWorkingSetAdmission.Selected
            && !style.TextOptional)
        {
            return null;
        }

        InvokeRepeatTestHook(_testHooks?.BeforeLineRepeatShapeTemplate);
        if (prepared.IsDisposed)
        {
            ForgetCapacityDiagnostics(prepared);
            return null;
        }

        LineTextShapeTemplate? shape = null;
        var prerequisiteSnapshotDigest = 14695981039346656037UL;
        var textPrerequisiteDigest = 0UL;
        int? missingCodePoint = null;
        int? missingVerticalCodePoint = null;
        LabelDiagnosticReason? lineFailureReason = null;
        if (textRequested && textAdmission == TextWorkingSetAdmission.Selected
            && !TryBuildLineTextShapeTemplate(
                prepared,
                label,
                style,
                out shape,
                out textPrerequisiteDigest,
                out missingCodePoint,
                out missingVerticalCodePoint,
                out lineFailureReason))
        {
            if (missingCodePoint is { } unresolvedCodePoint && lineFailureReason is null)
            {
                var range = GlyphAssetManager.GenerateRange(unresolvedCodePoint);
                var request = text!.GlyphRequests.FirstOrDefault(candidate =>
                    string.Equals(candidate.Range, range, StringComparison.Ordinal));
                if (!style.TextOptional)
                {
                    prerequisitesSettled = request is not null
                        && _runtime.MissingGlyphSettled(request, unresolvedCodePoint);
                }
            }

            if (lineFailureReason is { } failureReason)
            {
                RecordLineFrameDiagnostic(
                    hostingFrame,
                    presentationLease,
                    failureReason,
                    label,
                    placement,
                    origin,
                    failureReason == LabelDiagnosticReason.MultilineLineText
                        ? "multiline line text is outside the straight subset"
                        : "line text shaping failed");
            }
            else if (hostingFrame is { } missingFrame && missingCodePoint is { } codePoint)
            {
                RecordFrame(
                    presentationLease,
                    missingFrame,
                    LabelDiagnosticOutcome.Terminal,
                    LabelDiagnosticReason.MissingGlyph,
                    label: LabelTraceId.Create(label.Identity, placement, origin, LabelRole.Text),
                    detail: "line repeat text glyph is not ready",
                    assetRequest: FormatGlyphRequest(text!, codePoint),
                    missingCodePoint: codePoint);
            }

            if (!style.TextOptional) return null;
        }
        else if (shape is not null)
        {
            prerequisiteSnapshotDigest = HashUInt64(textPrerequisiteDigest, prerequisiteSnapshotDigest);
            if (missingVerticalCodePoint is { } codePoint && (hostingFrame is not null || presentationLease is not null))
            {
                RecordFrame(presentationLease, hostingFrame, LabelDiagnosticOutcome.Rejected,
                    LabelDiagnosticReason.MissingVerticalLineGlyph,
                    label: LabelTraceId.Create(label.Identity, placement, origin, LabelRole.Text),
                    detail: "vertical line glyph is unavailable in the label's horizontal glyph ranges",
                    assetRequest: FormatGlyphRequest(text!, codePoint), missingCodePoint: codePoint);
            }
        }

        LineIconShapeTemplate? iconShape = null;
        if (iconRequested)
        {
            if (spriteRatio is not { } ratio
                || !TryBuildLineIconShapeTemplate(
                    prepared,
                    label,
                    style,
                    ratio,
                    iconIntent!.Name,
                    out iconShape,
                    out var iconPrerequisiteDigest))
            {
                if (!style.IconOptional)
                {
                    prerequisitesSettled &= spriteRatio is { } unavailableRatio
                        && (_runtime.IsSpriteAtlasReady(unavailableRatio)
                            || _runtime.TryGetSpriteFailure(unavailableRatio, out _));
                }
                if (!style.IconOptional) return null;
            }
            else
            {
                prerequisiteSnapshotDigest = HashUInt64(iconPrerequisiteDigest, prerequisiteSnapshotDigest);
            }
        }

        if (shape is null && iconShape is null) return null;

        if (style.Placement == SymbolPlacement.Line)
        {
            var selection = BuildTileLineSelection(prepared, label, placement, viewport, projector,
                lineSelection, style, shape, iconShape, repeatIndex);
            if (selection is null) return null;
            lineSelection = selection.Value;
        }

        var (primarySortKey, _, _) = ResolveOrder(style, lineSelection.ScreenAnchor.Y);
        var partLengths = lineSelection.RepeatPlan.Parts.ToDictionary(
            static part => part.SourcePartOrdinal,
            static part => part.TotalLengthLogical);
        var screenParts = lineSelection.Path.Parts.ToDictionary(
            static part => part.SourcePartOrdinal);
        var batch = new LineRepeatCandidateBatch(
            prepared,
            label,
            placement,
            origin,
            new StableGroupOrderKey(
                new StableSourceLayerIdentity(
                    label.Identity.SourceId,
                    label.Identity.StyleLayerId),
                label.DataPlacement ?? placement,
                label.Identity.FeatureStableOrdinal,
                label.Identity.LabelInstanceOrdinal,
                compositeIdentity?.Source.BindingId ?? default,
                label.DataPlacement is null ? null : placement),
            primarySortKey);

        var scanned = 0;
        var fitSuccesses = 0;
        var maxScan = _lineRepeatOptions.MaxLineRepeatLatticeScansPerLabel;
        foreach (var instance in lineSelection.RepeatPlan.Instances)
        {
            if (scanned >= maxScan) break;
            scanned++;
            if (!partLengths.TryGetValue(instance.SourcePartOrdinal, out var partLength)) continue;
            if (!screenParts.TryGetValue(instance.SourcePartOrdinal, out var screenPart)) continue;

            var materialized = TryMaterializeLineRepeatCandidate(
                    prepared,
                    label,
                    placement,
                    viewport,
                    projector,
                    style,
                    shape,
                    iconShape,
                    instance,
                    screenPart,
                    partLength,
                    origin,
                    out var pair,
                    out var curveFailureReason);
            if (curveFailureReason is { } curvedReason)
            {
                RecordLineFrameDiagnostic(
                    hostingFrame,
                    presentationLease,
                    curvedReason,
                    label,
                    placement,
                    origin,
                    curvedReason == LabelDiagnosticReason.CurvedTextMaxAngleExceeded
                        ? "adjacent curved glyph tangents exceed text-max-angle"
                        : "curved text does not fit the selected path");
            }

            if (!materialized)
            {
                continue;
            }

            pair = AttachCompositeIdentity(
                pair,
                compositeIdentity?.Source,
                label.Identity)!;

            if (fitSuccesses < _lineRepeatOptions.MaxLineRepeatInstancesPerLabel)
            {
                InvokeRepeatTestHook(_testHooks?.BeforeLineRepeatCandidateCommit);
                if (prepared.IsDisposed)
                {
                    ForgetCapacityDiagnostics(prepared);
                    return null;
                }

                batch.Add(new LineRepeatCandidateEntry(
                    pair,
                    CreateLineRepeatPhaseDescriptor(
                        prepared,
                        label,
                        placement,
                        origin,
                        style,
                        projector,
                        instance,
                        prerequisiteSnapshotDigest,
                        textRequested,
                        iconRequested,
                        iconIntent?.Name ?? string.Empty)));
                fitSuccesses++;
                continue;
            }

            batch.LabelOverflow = true;
            break;
        }

        batch.ScannedCount = scanned;
        batch.ScanOverflow = !batch.LabelOverflow
            && scanned >= maxScan
            && lineSelection.RepeatPlan.HasRemainingRawInstances;

        if (batch.Pairs.Count == 0)
        {
            if (lineSelection.RepeatPlan.HasRemainingRawInstances)
            {
                // A scan cap is itself an excluded raw lattice suffix even
                // when every retained instance failed the logical fit.  Keep
                // the event bounded to the label/frame and do not invent a
                // LinePathTooShort terminal while unscanned raw instances
                // remain.
                batch.ScanOverflow = true;
                if (hostingFrame is { } scanFrame)
                {
                    RecordLineRepeatCapacityDiagnostic(batch, presentationLease);
                }
            }
            else
            {
                RecordLineFrameDiagnostic(
                    hostingFrame,
                    presentationLease,
                    LabelDiagnosticReason.LinePathTooShort,
                    label,
                    placement,
                    origin,
                    "no repeated line anchor fits the shaped text envelope");
            }

            // An empty batch must survive so a prerequisite retry rebuilds it too.
            return style.Placement == SymbolPlacement.Line ? batch : null;
        }

        if (style.Placement == SymbolPlacement.Line && hostingFrame is { } repeatedFrame)
        {
            if (presentationLease is not null)
            {
                _runtime.RecordRepeatedLineSubsetOnce(
                    prepared,
                    label.Identity,
                    placement,
                    origin,
                    presentationLease);
            }
            else
            {
                _runtime.RecordRepeatedLineSubsetOnce(
                    prepared,
                    label.Identity,
                    placement,
                    origin,
                    repeatedFrame);
            }
        }

        return batch;
    }

    // Create this closure outside PrepareFrame's scope so it cannot retain the
    // invocation-local style dictionary through a compiler-generated display class.
    private Func<TileAnchorRepeatIndex, LineRepeatCandidateBuildResult> CreateLineRepeatRebuild(
        LineRepeatCandidateBatch seed,
        ViewportSnapshot viewport,
        ScreenProjector projector,
        TextWorkingSetAdmission textAdmission,
        SpritePixelRatio? spriteRatio,
        FrameIconIntent? iconIntent,
        HostingFrameId? hostingFrame,
        LabelPathPresentationLease? presentationLease,
        FrameSymbolStyle? style) => repeatIndex =>
        {
            var rebuilt = RebuildLineRepeatCandidateBatch(
                seed, viewport, projector, textAdmission, spriteRatio, iconIntent,
                hostingFrame, presentationLease, style, repeatIndex, out var settled);
            return new LineRepeatCandidateBuildResult(rebuilt, settled);
        };

    private LineRepeatCandidateBatch? RebuildLineRepeatCandidateBatch(
        LineRepeatCandidateBatch seed,
        ViewportSnapshot viewport,
        ScreenProjector projector,
        TextWorkingSetAdmission textAdmission,
        SpritePixelRatio? spriteRatio,
        FrameIconIntent? iconIntent,
        HostingFrameId? hostingFrame,
        LabelPathPresentationLease? presentationLease,
        FrameSymbolStyle? style,
        TileAnchorRepeatIndex repeatIndex,
        out bool prerequisitesSettled)
    {
        prerequisitesSettled = true;
        if (seed.Prepared.IsDisposed
            || style is null
            || style.Placement != SymbolPlacement.Line)
        {
            return null;
        }

        var selection = BuildLineSelection(
            seed.Label,
            seed.Placement,
            projector,
            style.Placement,
            _testHooks?.LineRepeatSpacingOverride ?? style.Spacing,
            hostingFrame,
            presentationLease,
            seed.Origin,
            _lineRepeatOptions);
        if (selection is null) return null;

        var rebuilt = BuildLineRepeatCandidateBatch(
            seed.Prepared,
            seed.Label,
            seed.Placement,
            viewport,
            projector,
            selection.Value,
            textAdmission,
            spriteRatio,
            iconIntent,
            seed.Origin,
            hostingFrame,
            presentationLease,
            style,
            repeatIndex,
            out prerequisitesSettled);
        if (rebuilt is not null) rebuilt.Rebuild = seed.Rebuild;
        return rebuilt;
    }

    private sealed class TileAnchorRepeatIndex
    {
        private readonly Dictionary<(PreparedSymbolTileData, TilePlacement, int, string), List<TileLocalPoint>> _positions = [];
        internal bool Admit(PreparedSymbolTileData prepared, PreparedLabelData label, TilePlacement placement,
            TileLocalPoint point, double limit)
        {
            if (label.Text is not { ResolvedText.Length: > 0 } text) return true;
            var key = (prepared, placement, label.Layer.DocumentLayerIndex, text.ResolvedText);
            if (!_positions.TryGetValue(key, out var prior)) _positions[key] = prior = [];
            if (prior.Any(p => (p.X - point.X) * (p.X - point.X) + (p.Y - point.Y) * (p.Y - point.Y) < limit * limit)) return false;
            prior.Add(point);
            return true;
        }
    }

    private LineFrameSelection? BuildTileLineSelection(PreparedSymbolTileData prepared, PreparedLabelData label,
        TilePlacement placement, ViewportSnapshot viewport, ScreenProjector projector, LineFrameSelection seed,
        FrameSymbolStyle style, LineTextShapeTemplate? shape, LineIconShapeTemplate? icon,
        TileAnchorRepeatIndex repeatIndex)
    {
        var textSize = label.Layer.Symbol!.TextSize;
        var maxSize = label.FeatureValues is { } values && IsFeatureExpression(textSize)
            ? values.At(textSize, Math.Floor(viewport.Camera.Zoom), 18)
            : textSize.Evaluate(new StyleEvaluationContext(18, label.Feature)).Value;
        if (!double.IsFinite(maxSize) || maxSize <= 0) return null;
        var overscaling = Math.Pow(2, Math.Max(placement.Tile.Z, Math.Floor(viewport.Camera.Zoom)) - placement.Tile.Z);
        var ratio = 8192 / (512 * overscaling);
        var scale = 512 * Math.Pow(2, viewport.Camera.Zoom - placement.Tile.Z) / 8192;
        var width = Math.Max(shape is null ? 0 : (shape.Vertical?.AnchorWidth ?? shape.LineWidths.DefaultIfEmpty(0).Max()) * 24 / style.TextSize,
            icon is null ? 0 : icon.Slice.PixelWidth / icon.Slice.PixelRatio);
        var instances = new List<LineRepeatInstance>();
        var parts = new List<LineRepeatPartPlan>();
        var remaining = _lineRepeatOptions.MaxLineRepeatLatticeScansPerLabel;
        var more = false;
        var tileParts = seed.TileParts!;
        var ordinal = 0;
        foreach (var pathPart in seed.Path.Parts.OrderBy(p => p.SourcePartOrdinal))
        {
            if (remaining == 0) { more = true; break; }
            var anchors = TileLineAnchors.Build(tileParts[pathPart.SourcePartOrdinal], style.Spacing, width, maxSize,
                overscaling, shape is not null, style.TextMaxAngle, remaining);
            remaining -= anchors.Scanned;
            more |= anchors.HasMore;
            var partInstances = new List<LineRepeatInstance>();
            foreach (var anchor in anchors.Anchors)
            {
                if (!repeatIndex.Admit(prepared, label, placement, anchor.Point, ratio * style.Spacing / 2)) continue;
                var position = projector.Project(new RenderInputPoint.TileLocal(anchor.Point, new TileGeometryContext(placement, 8192)));
                var distance = anchor.Distance * scale;
                var tangent = pathPart.Sample(Math.Clamp(distance, 0, pathPart.TotalLengthLogical)).TangentDegreesScreen;
                var instance = new LineRepeatInstance(ordinal++, pathPart.SourcePartOrdinal, partInstances.Count,
                    distance, position, tangent);
                partInstances.Add(instance); instances.Add(instance);
            }
            parts.Add(new LineRepeatPartPlan(pathPart.SourcePartOrdinal, pathPart.TotalLengthLogical, partInstances));
        }
        var plan = new LineRepeatFramePlan(parts, instances, more);
        if (instances.Count == 0) return seed with { RepeatPlan = plan };
        var primary = instances[0];
        return seed with
        {
            RepeatPlan = plan,
            ScreenAnchor = primary.ScreenAnchor,
            TangentDegreesScreen = primary.TangentDegreesScreen,
            SourcePartOrdinal = primary.SourcePartOrdinal,
            DistanceLogical = primary.DistanceLogical,
            TotalLengthLogical = parts.First(p => p.SourcePartOrdinal == primary.SourcePartOrdinal).TotalLengthLogical
        };
    }

    private LineRepeatPhaseFramePermit? CommitLineRepeatBatches(
        IReadOnlyList<LineRepeatCandidateBatch> batches,
        List<PointTextCandidate> candidates,
        List<PreparedSymbolTileData> candidateOwners,
        List<PointIconCandidate> iconCandidates,
        List<PreparedSymbolTileData> iconCandidateOwners,
        HostingFrameId? hostingFrame,
        LabelPathPresentationLease? presentationLease,
        bool linePhaseInputSettled,
        out LinePhaseAttemptResult attemptResult)
    {
        attemptResult = LinePhaseAttemptResult.NoDescriptors;
        if (batches.Count == 0) return null;
        var attemptBatches = batches.ToArray();
        var attemptSnapshot = CreateLineRepeatAttemptSnapshot(
            attemptBatches,
            linePhaseInputSettled);
        if (attemptSnapshot is null) return null;
        attemptResult = new LinePhaseAttemptResult(
            attemptSnapshot.Descriptors.Length,
            LinePhaseAttemptOutcome.Failed);
        var buildContext = _runtime.CurrentLineRepeatPhaseBuildContext;
        LineRepeatPhaseResolveResult? phase = null;
        if (buildContext is null)
        {
            var frameKey = CreateLineRepeatPhaseFrameKey(
                hostingFrame,
                attemptSnapshot.InputDigest,
                LineRepeatPhaseInputState.Provisional);
            phase = ResolveLinePhase(frameKey, attemptSnapshot.Descriptors);
            attemptResult = new LinePhaseAttemptResult(
                attemptSnapshot.Descriptors.Length,
                LinePhaseAttemptOutcome.Provisional);
        }
        else
        {
            var buildOwner = buildContext.TakeBuildOwner();
            var buildAttemptSequence = buildContext.BuildAttemptSequence;
            var capturedPrerequisiteGeneration = buildContext.CapturedPrerequisiteGeneration;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (buildOwner is null) return null;
                var retry = false;
                try
                {
                    if (attempt > 0)
                    {
                        if (_testHooks?.FailLineRepeatRebuild?.Invoke(attempt + 1) == true)
                        {
                            return null;
                        }

                        LineRepeatCandidateBuildResult[] rebuilt;
                        var repeatIndex = new TileAnchorRepeatIndex();
                        try
                        {
                            rebuilt = attemptBatches
                                .Select(batch => batch.Rebuild?.Invoke(repeatIndex))
                                .Where(static result => result is not null)
                                .Select(static result => result!)
                                .ToArray();
                        }
                        catch (Exception exception) when (!IsProcessFatal(exception))
                        {
                            return null;
                        }

                        if (rebuilt.Length == 0 || rebuilt.Any(static result => result.Batch is null))
                        {
                            return null;
                        }

                        attemptBatches = rebuilt.Select(static result => result.Batch!).ToArray();
                        _testHooks?.BeforeLineRepeatAttemptSnapshot?.Invoke(attempt + 1);
                        attemptSnapshot = CreateLineRepeatAttemptSnapshot(
                            attemptBatches,
                            rebuilt.All(static result => result.PrerequisitesSettled));
                        if (attemptSnapshot is null) return null;
                    }

                    _testHooks?.LineRepeatAttemptSnapshotBuilt?.Invoke(
                        attempt + 1,
                        attemptSnapshot.Descriptors,
                        attemptSnapshot.InputDigest);

                    _testHooks?.BeforeLineRepeatResolveAttempt?.Invoke(attempt + 1);

                    if (capturedPrerequisiteGeneration != _runtime.LineLabelPrerequisiteRevision)
                    {
                        retry = true;
                    }
                    else if (attemptSnapshot.PrerequisitesSettled)
                    {
                        if (_testHooks?.RejectLineRepeatCommitClaim?.Invoke() == true
                            || !buildOwner.TryAcquireCommitClaim(out var claim)
                            || claim is null)
                        {
                            return null;
                        }

                        using (claim)
                        {
                            if (capturedPrerequisiteGeneration != _runtime.LineLabelPrerequisiteRevision)
                            {
                                retry = true;
                            }
                            else
                            {
                                var inputDigest = HashUInt64(
                                    buildContext.Token.PromotionInputDigest,
                                    attemptSnapshot.InputDigest);
                                inputDigest = HashUInt64(capturedPrerequisiteGeneration, inputDigest);
                                var frameKey = CreateLineRepeatPhaseFrameKey(
                                    hostingFrame,
                                    inputDigest,
                                    LineRepeatPhaseInputState.Committed);
                                phase = ResolveLinePhase(frameKey, attemptSnapshot.Descriptors);
                                attemptResult = new LinePhaseAttemptResult(
                                    attemptSnapshot.Descriptors.Length,
                                    LinePhaseAttemptOutcome.Committed);
                            }
                        }
                    }
                    else
                    {
                        var inputDigest = HashUInt64(
                            buildContext.Token.PromotionInputDigest,
                            attemptSnapshot.InputDigest);
                        inputDigest = HashUInt64(capturedPrerequisiteGeneration, inputDigest);
                        var frameKey = CreateLineRepeatPhaseFrameKey(
                            hostingFrame,
                            inputDigest,
                            LineRepeatPhaseInputState.Provisional);
                        phase = ResolveLinePhase(frameKey, attemptSnapshot.Descriptors);
                        attemptResult = new LinePhaseAttemptResult(
                            attemptSnapshot.Descriptors.Length,
                            LinePhaseAttemptOutcome.Provisional);
                    }

                    if (!retry || phase is not null) break;
                    if (attempt == 1)
                    {
                        phase = ResolveLinePhaseProvisionalStale(
                            attemptSnapshot.Descriptors,
                            buildContext.Token.Identity,
                            buildAttemptSequence,
                            capturedPrerequisiteGeneration);
                        attemptResult = new LinePhaseAttemptResult(
                            attemptSnapshot.Descriptors.Length,
                            LinePhaseAttemptOutcome.ProvisionalStale);
                        break;
                    }
                }
                finally
                {
                    buildOwner.Dispose();
                    buildOwner = null;
                }

                if (!buildContext.Token.TryAcquireBuildAttempt(
                        out buildOwner,
                        out buildAttemptSequence))
                {
                    return null;
                }
                capturedPrerequisiteGeneration = _runtime.LineLabelPrerequisiteRevision;
            }
        }

        if (phase is null) return null;

        var ordered = attemptSnapshot.Ordered;
        var indexed = attemptSnapshot.Indexed;

        using (phase)
        {
        var indexedByOrdinal = indexed.ToDictionary(static item => item.Descriptor.InputOrdinal);
        var resolvedByBatch = Enumerable.Range(0, ordered.Length)
            .Select(static _ => new List<(CandidatePair Pair, LineRepeatPhaseResolvedDescriptor Resolved)>())
            .ToArray();
        foreach (var resolved in phase.Descriptors)
        {
            if (!indexedByOrdinal.TryGetValue(resolved.Descriptor.InputOrdinal, out var source))
            {
                continue;
            }

            var groupId = resolved.DisplayIdentity.ToGroupId();
            PointTextCandidate? text = null;
            if (source.Entry.Pair.Text is { } originalText)
            {
                var candidate = MoveResolvedCandidate(originalText.Candidate, resolved, groupId);
                text = new PointTextCandidate(
                    candidate,
                    originalText.Layout.WithGroupId(groupId),
                    originalText.Origin);
            }
            PointIconCandidate? icon = null;
            if (source.Entry.Pair.Icon is { } originalIcon)
            {
                var candidate = MoveResolvedCandidate(originalIcon.Candidate, resolved, groupId);
                icon = new PointIconCandidate(
                    candidate,
                    originalIcon.Layout.WithGroupId(groupId),
                    originalIcon.Origin);
            }
            if (text is not null || icon is not null)
            {
                resolvedByBatch[source.BatchIndex].Add((new CandidatePair(text, icon), resolved));
            }
        }

        var selected = 0;
        var index = 0;
        var selectedPerBatch = new int[ordered.Length];
        var frameCap = _lineRepeatOptions.MaxLineRepeatInstancesPerFrame;
        while (selected < frameCap)
        {
            var addedAtRound = false;
            for (var batchIndex = 0; batchIndex < ordered.Length; batchIndex++)
            {
                var batch = ordered[batchIndex];
                if (index >= resolvedByBatch[batchIndex].Count || batch.Prepared.IsDisposed) continue;
                var selectedPair = resolvedByBatch[batchIndex][index];
                if (selectedPair.Pair.Text is { } textCandidate)
                {
                    RecordCandidateMaterialization(textCandidate.Candidate);
                    candidates.Add(textCandidate);
                    candidateOwners.Add(batch.Prepared);
                    RecordCandidateBuilt(
                        hostingFrame,
                        presentationLease,
                        textCandidate.Candidate,
                        batch.Label,
                        batch.Placement,
                        batch.Origin);
                }

                if (selectedPair.Pair.Icon is { } iconCandidate)
                {
                    RecordCandidateMaterialization(iconCandidate.Candidate);
                    iconCandidates.Add(iconCandidate);
                    iconCandidateOwners.Add(batch.Prepared);
                    RecordCandidateBuilt(
                        hostingFrame,
                        presentationLease,
                        iconCandidate.Candidate,
                        batch.Label,
                        batch.Placement,
                        batch.Origin);
                }

                selectedPerBatch[batchIndex]++;
                selected++;
                addedAtRound = true;

                if (selected >= frameCap) break;
            }

            if (!addedAtRound) break;
            index++;
        }

        for (var batchIndex = 0; batchIndex < ordered.Length; batchIndex++)
        {
            var batch = ordered[batchIndex];
            // Disposal races are handled by the owner cleanup path.  They are
            // not a capacity exclusion: only an unselected fit-success pair
            // in a live batch proves that the frame cap was reached.
            batch.FrameOverflow = !batch.Prepared.IsDisposed
                && selectedPerBatch[batchIndex] < resolvedByBatch[batchIndex].Count;
            if (hostingFrame is { } capacityFrame
                && (batch.LabelOverflow || batch.ScanOverflow || batch.FrameOverflow))
            {
                RecordLineRepeatCapacityDiagnostic(batch, presentationLease);
            }
        }

        return phase.DetachPermit();
        }
    }

    private LineRepeatPhaseResolveResult ResolveLinePhase(
        LineRepeatPhaseFrameKey frameKey,
        IReadOnlyList<LineRepeatPhaseDescriptor> descriptors)
    {
        _runtime.FrameDiagnostics?.RecordLinePhaseResolveAttempt();
        var result = _runtime.LineRepeatPhaseRegistry.Resolve(frameKey, descriptors);
        if (result.Replayed)
        {
            _runtime.FrameDiagnostics?.RecordLinePhaseReplay();
        }

        return result;
    }

    private LineRepeatPhaseResolveResult ResolveLinePhaseProvisionalStale(
        IReadOnlyList<LineRepeatPhaseDescriptor> descriptors,
        ulong presentationTokenIdentity,
        ulong buildAttemptSequence,
        ulong prerequisiteGeneration)
    {
        _runtime.FrameDiagnostics?.RecordLinePhaseResolveAttempt();
        var result = _runtime.LineRepeatPhaseRegistry.ResolveProvisionalStale(
            descriptors,
            presentationTokenIdentity,
            buildAttemptSequence,
            prerequisiteGeneration);
        return result;
    }

    private void RecordCandidateMaterialization(FrameLabelCandidate candidate)
    {
        if (candidate.LineRepeatDisplayIdentity is null)
        {
            _runtime.FrameDiagnostics?.RecordPointCandidateMaterialization();
        }
        else
        {
            _runtime.FrameDiagnostics?.RecordLineCandidateMaterialization();
        }
    }

    private static FrameLabelCandidate MoveResolvedCandidate(
        FrameLabelCandidate original,
        LineRepeatPhaseResolvedDescriptor resolved,
        string groupId)
    {
        var deltaX = resolved.ScreenAnchor.X - original.ScreenAnchor.X;
        var deltaY = resolved.ScreenAnchor.Y - original.ScreenAnchor.Y;
        var bounds = original.CollisionBounds;
        var footprint = TranslateResolvedFootprint(original, deltaX, deltaY);
        return original with
        {
            GroupId = groupId,
            AnchorWorld = resolved.CanonicalWorldAnchor,
            ScreenAnchor = resolved.ScreenAnchor,
            CollisionBounds = new CollisionBounds(
                bounds.Left + deltaX,
                bounds.Top + deltaY,
                bounds.Right + deltaX,
                bounds.Bottom + deltaY),
            CollisionFootprint = footprint,
            LineRepeatDisplayIdentity = resolved.DisplayIdentity,
        };
    }

    internal static CollisionFootprint? TranslateResolvedFootprint(
        FrameLabelCandidate candidate,
        double deltaX,
        double deltaY) => candidate.CollisionFootprint?.Translate(deltaX, deltaY);

    private LineRepeatAttemptSnapshot? CreateLineRepeatAttemptSnapshot(
        IReadOnlyList<LineRepeatCandidateBatch> batches,
        bool prerequisitesSettled)
    {
        var ordered = batches
            .Where(static batch => !batch.Prepared.IsDisposed && batch.Pairs.Count > 0)
            .OrderBy(static batch => batch.StableGroupOrderKey)
            .ThenBy(static batch => batch.Label.Identity.DocumentLayerIndex)
            .ThenBy(static batch => batch.Label.Identity.LabelInstanceOrdinal)
            .ToArray();
        if (ordered.Length == 0) return null;

        var admitted = new List<(int BatchIndex, LineRepeatCandidateEntry Entry)>();
        var scanRound = 0;
        var descriptorCap = _runtime.LineRepeatPhaseRegistry.MaxDescriptorsPerFrame;
        while (admitted.Count < descriptorCap)
        {
            var added = false;
            for (var batchIndex = 0; batchIndex < ordered.Length; batchIndex++)
            {
                var batch = ordered[batchIndex];
                if (scanRound >= batch.Pairs.Count || batch.Prepared.IsDisposed) continue;
                admitted.Add((batchIndex, batch.Pairs[scanRound]));
                added = true;
                if (admitted.Count >= descriptorCap) break;
            }

            if (!added) break;
            scanRound++;
        }

        var indexed = admitted
            .Select((item, index) => new IndexedLineRepeatEntry(
                item.BatchIndex,
                item.Entry,
                item.Entry.Descriptor with { InputOrdinal = index }))
            .ToArray();
        var descriptors = indexed.Select(static item => item.Descriptor).ToArray();
        return new LineRepeatAttemptSnapshot(
            ordered,
            indexed,
            descriptors,
            ComputeLineRepeatInputDigest(descriptors),
            prerequisitesSettled);
    }


    private void RecordCandidateBuilt(
        HostingFrameId? hostingFrame,
        LabelPathPresentationLease? presentationLease,
        FrameLabelCandidate candidate,
        PreparedLabelData label,
        TilePlacement placement,
        MapPresentationOrigin origin)
    {
        if (hostingFrame is not { } frame) return;
        RecordFrame(
            presentationLease,
            frame,
            LabelDiagnosticOutcome.Reached,
            LabelDiagnosticReason.CandidateBuilt,
            count: 1,
            groupId: candidate.GroupId,
            label: LabelTraceId.Create(label.Identity, placement, origin, candidate.Role),
            detail: $"layer={label.Identity.DocumentLayerIndex};feature={label.Identity.FeatureStableOrdinal};role=text;repeat={candidate.StableGroupOrderKey.LabelInstanceOrdinal}");
    }

    private static void InvokeRepeatTestHook(Action? callback)
    {
        if (callback is null) return;
        try
        {
            callback();
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            // Test callbacks model host/collector re-entry faults.  They must
            // not turn a bounded repeat diagnostic into a leaked owner or
            // partially committed candidate set.
        }
    }

    private void RecordFrame(
        LabelPathPresentationLease? presentationLease,
        HostingFrameId? hostingFrame,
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
        var collector = _runtime.LabelPathCollector;
        if (collector is null)
        {
            return;
        }

        if (presentationLease is not null)
        {
            collector.RecordFrame(
                presentationLease,
                outcome,
                reason,
                count,
                groupId,
                label,
                blockingLabel,
                detail,
                assetRequest,
                missingCodePoint,
                drawMetrics);
        }
        else if (hostingFrame is { } frame)
        {
            collector.RecordFrame(
                frame,
                outcome,
                reason,
                count,
                groupId,
                label,
                blockingLabel,
                detail,
                assetRequest,
                missingCodePoint,
                drawMetrics);
        }
    }

    private void RecordLineRepeatCapacityDiagnostic(
        LineRepeatCandidateBatch batch,
        LabelPathPresentationLease? presentationLease)
    {
        var collector = _runtime.LabelPathCollector;
        if (collector is null || presentationLease is null)
        {
            return;
        }

        var marker = _lineRepeatCapacityMarkers.GetValue(
            batch.Label,
            static _ => new LineRepeatCapacityMarker());
        lock (_capacityDiagnosticGate)
        {
            if (!marker.TryMark(presentationLease)) return;
        }
        InvokeRepeatTestHook(_testHooks?.BeforeLineRepeatCapacityDiagnostic);
        if (batch.Prepared.IsDisposed)
        {
            ForgetCapacityDiagnostics(batch.Prepared);
            return;
        }

        var priority = batch.LabelOverflow
            ? "label"
            : batch.ScanOverflow
                ? "scan"
                : "frame";
        var detail = string.Create(
            CultureInfo.InvariantCulture,
            $"label={(batch.LabelOverflow ? "overflow" : "ok")};scan={(batch.ScanOverflow ? "overflow" : "ok")};frame={(batch.FrameOverflow ? "overflow" : "ok")};priority={priority};scanned={batch.ScannedCount}");
        collector.RecordFrame(
            presentationLease,
            LabelDiagnosticOutcome.Reached,
            LabelDiagnosticReason.LineRepeatCapacityExcluded,
            label: LabelTraceId.Create(batch.Label.Identity, batch.Placement, batch.Origin, LabelRole.Text),
            detail: detail);
    }

    private void RecordLineFrameDiagnostic(
        HostingFrameId? hostingFrame,
        LabelPathPresentationLease? presentationLease,
        LabelDiagnosticReason reason,
        PreparedLabelData label,
        TilePlacement placement,
        MapPresentationOrigin origin,
        string detail)
    {
        if (hostingFrame is not { } frame && presentationLease is null) return;
        var collector = _runtime.LabelPathCollector;
        if (presentationLease is not null
            && reason is LabelDiagnosticReason.EvaluationFailure or LabelDiagnosticReason.LinePathTooShort)
        {
            if (collector is null)
            {
                return;
            }

            var marker = _lineRepeatFailureMarkers.GetValue(
                label,
                static _ => new LineRepeatFailureMarker());
            lock (_capacityDiagnosticGate)
            {
                if (reason == LabelDiagnosticReason.EvaluationFailure)
                {
                    if (marker.EvaluationFailureFrames.TryGetValue(presentationLease, out _)) return;
                    marker.EvaluationFailureFrames.Add(presentationLease, new FrameMarker());
                }
                else
                {
                    if (marker.LinePathTooShortFrames.TryGetValue(presentationLease, out _)) return;
                    marker.LinePathTooShortFrames.Add(presentationLease, new FrameMarker());
                }
            }

            InvokeRepeatTestHook(_testHooks?.BeforeLineRepeatFailureDiagnostic);
        }

        RecordFrame(
            presentationLease,
            hostingFrame,
            LabelDiagnosticOutcome.Terminal,
            reason,
            label: LabelTraceId.Create(label.Identity, placement, origin, LabelRole.Text),
            detail: detail);
    }

    private bool TryBuildLineTextShapeTemplate(
        PreparedSymbolTileData prepared,
        PreparedLabelData label,
        FrameSymbolStyle style,
        out LineTextShapeTemplate template,
        out ulong prerequisiteSnapshotDigest,
        out int? missingCodePoint,
        out int? missingVerticalCodePoint,
        out LabelDiagnosticReason? lineFailureReason)
    {
        template = null!;
        prerequisiteSnapshotDigest = 14695981039346656037UL;
        missingCodePoint = null;
        missingVerticalCodePoint = null;
        lineFailureReason = null;
        var text = label.Text!;
        if (!double.IsFinite(style.TextSize) || style.TextSize <= 0.0
            || !double.IsFinite(style.TextLineHeight) || style.TextLineHeight <= 0.0
            || !double.IsFinite(style.TextLetterSpacing)
            || !double.IsFinite(style.TextMaxWidth) || style.TextMaxWidth < 0.0
            || !double.IsFinite(style.TextPadding) || style.TextPadding < 0.0
            || !double.IsFinite(style.TextRotate))
        {
            lineFailureReason = LabelDiagnosticReason.EvaluationFailure;
            return false;
        }

        if (text.CodePoints.Contains(0x000A))
        {
            lineFailureReason = LabelDiagnosticReason.MultilineLineText;
            return false;
        }

        var scale = style.TextSize / 24.0;
        var lineAdvance = style.TextLineHeight * style.TextSize;
        var letterGap = style.TextLetterSpacing * style.TextSize;
        var drawable = new List<GlyphItem>();
        foreach (var codePoint in text.CodePoints)
        {
            if (!_runtime.TryGetGlyph(prepared, text.FontStack, codePoint, out var glyph))
            {
                missingCodePoint = codePoint;
                return false;
            }

            prerequisiteSnapshotDigest = HashUInt64(glyph.Id, prerequisiteSnapshotDigest);
            prerequisiteSnapshotDigest = HashUInt64(unchecked((ulong)glyph.BitmapWidth), prerequisiteSnapshotDigest);
            prerequisiteSnapshotDigest = HashUInt64(unchecked((ulong)glyph.BitmapHeight), prerequisiteSnapshotDigest);
            prerequisiteSnapshotDigest = HashUInt64(glyph.Width, prerequisiteSnapshotDigest);
            prerequisiteSnapshotDigest = HashUInt64(glyph.Height, prerequisiteSnapshotDigest);
            prerequisiteSnapshotDigest = HashUInt64(unchecked((ulong)glyph.Left), prerequisiteSnapshotDigest);
            prerequisiteSnapshotDigest = HashUInt64(unchecked((ulong)glyph.Top), prerequisiteSnapshotDigest);
            prerequisiteSnapshotDigest = HashUInt64(glyph.Advance, prerequisiteSnapshotDigest);
            if (glyph.LocalFace is not null)
                prerequisiteSnapshotDigest = HashUInt64((ulong)glyph.LocalRevision, prerequisiteSnapshotDigest);
            foreach (var value in glyph.Bitmap.Span)
            {
                prerequisiteSnapshotDigest ^= value;
                prerequisiteSnapshotDigest *= 1099511628211UL;
            }

            drawable.Add(new GlyphItem(codePoint, glyph, codePoint == 0x0020));
        }

        var shapingSize = style.ShapingTextSize ?? style.TextSize;
        var lines = WrapLines(drawable, style.TextMaxWidth * shapingSize, shapingSize / 24.0, style.TextLetterSpacing * shapingSize);
        if (lines.Count != 1 || lines[0].Count == 0)
        {
            lineFailureReason = lines.Count != 1
                ? LabelDiagnosticReason.MultilineLineText
                : LabelDiagnosticReason.LinePathTooShort;
            return false;
        }

        var glyphs = new List<PositionedGlyph>();
        var lineWidths = new double[lines.Count];
        var drawMinX = double.PositiveInfinity;
        var drawMinY = double.PositiveInfinity;
        var drawMaxX = double.NegativeInfinity;
        var drawMaxY = double.NegativeInfinity;
        var logicalMinX = double.PositiveInfinity;
        var logicalMinY = double.PositiveInfinity;
        var logicalMaxX = double.NegativeInfinity;
        var logicalMaxY = double.NegativeInfinity;
        var baselineRecords = new List<BaselineRecord>();

        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            var line = lines[lineIndex];
            var width = MeasureLine(line, scale, letterGap);
            lineWidths[lineIndex] = width;
            var startX = JustifyStart(style.TextJustify, style.TextAnchor, width);
            var top = lineIndex * lineAdvance;
            var baselineOffset = 0.5 * lineAdvance - 17 * scale;
            var baseline = top + baselineOffset;
            var logicalCell = new RectD(startX, top, startX + width, top + lineAdvance);
            AddRect(logicalCell, ref drawMinX, ref drawMinY, ref drawMaxX, ref drawMaxY);
            AddRect(logicalCell, ref logicalMinX, ref logicalMinY, ref logicalMaxX, ref logicalMaxY);

            var penX = startX;
            for (var glyphIndex = 0; glyphIndex < line.Count; glyphIndex++)
            {
                if (glyphIndex > 0) penX += letterGap;
                var item = line[glyphIndex];
                var x0 = penX + item.Glyph.Left * scale;
                var x1 = x0 + item.Glyph.Width * scale;
                var y0 = baseline - item.Glyph.Top * scale;
                var y1 = y0 + item.Glyph.Height * scale;
                AddRect(new RectD(x0, y0, x1, y1), ref drawMinX, ref drawMinY, ref drawMaxX, ref drawMaxY);
                var logicalLeft = glyphIndex == 0 ? 0.0 : -letterGap / 2.0;
                var logicalRight = item.Glyph.Advance * scale
                    + (glyphIndex == line.Count - 1 ? 0.0 : letterGap / 2.0);
                baselineRecords.Add(new BaselineRecord(
                    item.CodePoint,
                    item.Glyph,
                    penX,
                    baseline,
                    lineIndex,
                    new GlyphLogicalCell(logicalLeft, -baselineOffset, logicalRight, lineAdvance - baselineOffset)));
                penX += item.Glyph.Advance * scale;
            }
        }

        if (!double.IsFinite(drawMinX) || !double.IsFinite(drawMinY)
            || !double.IsFinite(logicalMinX) || !double.IsFinite(logicalMinY))
        {
            lineFailureReason = LabelDiagnosticReason.EvaluationFailure;
            return false;
        }

        var offsetX = style.TextOffset.Count > 0 ? style.TextOffset[0] * style.TextSize : 0.0;
        var offsetY = style.TextOffset.Count > 1 ? style.TextOffset[1] * style.TextSize : 0.0;
        var logicalWidthTotal = logicalMaxX - logicalMinX;
        var logicalHeightTotal = logicalMaxY - logicalMinY;
        var (logicalAnchorX, logicalAnchorY) = AnchorOffset(
            style.TextAnchor,
            logicalWidthTotal,
            logicalHeightTotal);

        foreach (var record in baselineRecords)
        {
            var x = record.X - logicalMinX + logicalAnchorX + offsetX;
            var y = record.Y - logicalMinY + logicalAnchorY + offsetY;
            glyphs.Add(new PositionedGlyph(
                record.CodePoint, record.Glyph, x, y, record.LineIndex, record.LogicalCell));
        }

        var vertical = label.Layer.Symbol!.VerticalLineText && VerticalPointText.HasUprightCharacter(text.CodePoints)
            ? BuildVerticalLineShape(prepared, text, drawable, scale, letterGap, out missingVerticalCodePoint)
            : null;
        if (vertical is not null)
        {
            prerequisiteSnapshotDigest = HashUInt64(1, prerequisiteSnapshotDigest);
            foreach (var item in vertical.Glyphs)
                prerequisiteSnapshotDigest = HashUInt64((ulong)item.Source.Glyph.LocalRevision, prerequisiteSnapshotDigest);
        }
        template = new LineTextShapeTemplate(
            text.ResolvedText,
            text.FontStack,
            glyphs,
            lineWidths,
            lineAdvance,
            drawMinX,
            drawMinY,
            drawMaxX,
            drawMaxY,
            logicalMinX,
            logicalMinY,
            logicalMaxX,
            logicalMaxY,
            logicalAnchorX,
            logicalAnchorY,
            offsetX,
            offsetY,
            new CollisionBounds(
                drawMinX - logicalMinX + logicalAnchorX + offsetX,
                drawMinY - logicalMinY + logicalAnchorY + offsetY,
                drawMaxX - logicalMinX + logicalAnchorX + offsetX,
                drawMaxY - logicalMinY + logicalAnchorY + offsetY),
            vertical);
        return true;
    }

    private VerticalLineText.Shape? BuildVerticalLineShape(PreparedSymbolTileData prepared, PreparedTextData text,
        IReadOnlyList<GlyphItem> horizontal, double scale, double letterGap, out int? missingCodePoint)
    {
        missingCodePoint = null;
        var characters = VerticalLineText.Analyze(text.CodePoints);
        var glyphs = new GlyphRecord[characters.Length];
        var resolved = new Dictionary<int, GlyphRecord>();
        foreach (var item in horizontal) resolved.TryAdd(item.CodePoint, item.Glyph);
        for (var i = 0; i < characters.Length; i++)
        {
            var codePoint = characters[i].CodePoint;
            if (!resolved.TryGetValue(codePoint, out var glyph))
            {
                var range = GlyphAssetManager.GenerateRange(codePoint);
                // Never let a ready range belonging to another label enlarge this label's requirements.
                if (!text.GlyphRequests.Any(request => string.Equals(request.Range, range, StringComparison.Ordinal))
                    || !_runtime.TryGetGlyph(prepared, text.FontStack, codePoint, out glyph))
                {
                    missingCodePoint = codePoint;
                    return null;
                }
                resolved.Add(codePoint, glyph);
            }
            glyphs[i] = glyph;
        }
        return VerticalLineText.Build(characters, glyphs, scale, letterGap);
    }

    private bool TryBuildLineIconShapeTemplate(
        PreparedSymbolTileData prepared,
        PreparedLabelData label,
        FrameSymbolStyle style,
        SpritePixelRatio ratio,
        string name,
        out LineIconShapeTemplate? template,
        out ulong prerequisiteSnapshotDigest)
    {
        template = null;
        prerequisiteSnapshotDigest = HashOrdinal(name);
        prerequisiteSnapshotDigest = HashUInt64((ulong)ratio, prerequisiteSnapshotDigest);
        if (string.IsNullOrEmpty(name)
            || !double.IsFinite(style.IconSize) || style.IconSize <= 0.0
            || !double.IsFinite(style.IconRotate)
            || !double.IsFinite(style.IconPadding) || style.IconPadding < 0.0
            || !double.IsFinite(style.IconOpacity) || style.IconOpacity is < 0.0 or > 1.0)
        {
            return false;
        }
        if (_runtime.SpriteManager is null)
        {
            _runtime.RecordIconCapabilityOnce(
                prepared, label.Identity, ratio, IconCapability.MissingSpriteRoot, name);
            return false;
        }
        if (!_runtime.TryGetSprite(prepared, ratio, name, out var slice))
        {
            if (_runtime.IsSpriteAtlasReady(ratio))
            {
                _runtime.RecordIconCapabilityOnce(
                    prepared, label.Identity, ratio, IconCapability.MissingName, name);
            }
            return false;
        }
        if (!string.Equals(slice.Name, name, StringComparison.Ordinal)
            || slice.RequestedRatio != ratio)
        {
            return false;
        }
        if (slice.IsSdf)
        {
            _runtime.RecordIconCapabilityOnce(
                prepared, label.Identity, ratio, IconCapability.UnsupportedSdf, name);
            return false;
        }

        var width = slice.PixelWidth / slice.PixelRatio * style.IconSize;
        var height = slice.PixelHeight / slice.PixelRatio * style.IconSize;
        if (!double.IsFinite(width) || width <= 0.0
            || !double.IsFinite(height) || height <= 0.0)
        {
            return false;
        }

        prerequisiteSnapshotDigest = HashUInt64(unchecked((ulong)slice.PixelWidth), prerequisiteSnapshotDigest);
        prerequisiteSnapshotDigest = HashUInt64(unchecked((ulong)slice.PixelHeight), prerequisiteSnapshotDigest);
        prerequisiteSnapshotDigest = HashUInt64(
            unchecked((ulong)BitConverter.DoubleToInt64Bits(slice.PixelRatio)),
            prerequisiteSnapshotDigest);
        template = new LineIconShapeTemplate(name, ratio, slice, width, height);
        return true;
    }

    private bool TryMaterializeLineRepeatCandidate(
        PreparedSymbolTileData prepared,
        PreparedLabelData label,
        TilePlacement placement,
        ViewportSnapshot viewport,
        ScreenProjector projector,
        FrameSymbolStyle style,
        LineTextShapeTemplate? shape,
        LineIconShapeTemplate? iconShape,
        LineRepeatInstance instance,
        LineLabelScreenPart screenPart,
        double partLength,
        MapPresentationOrigin origin,
        out CandidatePair pair,
        out LabelDiagnosticReason? curveFailureReason)
    {
        pair = null!;
        curveFailureReason = null;
        var tangentRadians = instance.TangentDegreesScreen * Math.PI / 180.0;
        var tangentX = Math.Cos(tangentRadians);
        var tangentY = Math.Sin(tangentRadians);
        var screenAnchor = instance.ScreenAnchor;
        var geometry = new TileGeometryContext(placement, label.Geometry.Extent);
        var (sortKey, orderMode, drawOrder) = ResolveOrder(style, screenAnchor.Y);
        var groupId = GroupIdEncoder.Encode(label.Identity, placement, instance.RepeatOrdinal);
        if (style.Placement == SymbolPlacement.LineCenter)
        {
            groupId += $":lc:{instance.SourcePartOrdinal.ToString(CultureInfo.InvariantCulture)}";
        }
        var stable = new StableGroupOrderKey(
            label.Identity.SourceId,
            label.Identity.StyleLayerId,
            label.DataPlacement ?? placement,
            label.Identity.FeatureStableOrdinal,
            instance.RepeatOrdinal);
        if (label.DataPlacement is not null) stable = stable with { LineLayoutPlacement = placement };
        var anchorWorld = projector.Unproject(screenAnchor);

        PointTextCandidate? textCandidate = null;
        if (shape is not null)
        {
            var curved = style.TextRotationAlignment != SymbolRotationAlignment.Viewport;
            IReadOnlyList<CurvedGlyphLayout>? curvedGlyphs = null;
            CollisionFootprint? textFootprint = null;
            var rigidTextBounds = default(CollisionBounds);
            var angle = ComputeLineRotation(
                style.TextRotationAlignment,
                instance.TangentDegreesScreen,
                style.TextRotate);
            var rigidFits = TryComputeLineComponentBounds(
                shape.LogicalMinX,
                shape.LogicalMinY,
                shape.LogicalMaxX,
                shape.LogicalMaxY,
                style.TextPadding,
                shape.LogicalMinX,
                shape.LogicalMinY,
                shape.LogicalAnchorX + shape.OffsetX,
                shape.LogicalAnchorY + shape.OffsetY,
                angle,
                tangentX,
                tangentY,
                instance.DistanceLogical,
                partLength,
                screenAnchor,
                out rigidTextBounds);
            var hasBounds = !curved
                ? rigidFits
                : rigidFits && TryBuildCurvedGlyphs(
                    shape.Glyphs,
                    screenPart,
                    instance.DistanceLogical,
                    screenAnchor,
                    style.TextSize,
                    style.TextRotate,
                    style.TextMaxAngle,
                    style.TextKeepUpright,
                    style.TextPadding,
                    out curvedGlyphs,
                    out textFootprint,
                    out curveFailureReason);
            var textBounds = curved
                ? textFootprint?.UnionBounds ?? default
                : rigidTextBounds;
            if (hasBounds && !curved)
                textBounds = ResizeCollisionBox(textBounds, screenAnchor, style.TextSize, style.CollisionTextSize, 0);
            if (!hasBounds
                || (style.AvoidEdges && !InsideTileEdges(textBounds, viewport, geometry, projector)))
            {
                if (!style.TextOptional) return false;
            }
            else
            {
                if (shape.Vertical is { } vertical)
                {
                    var scale = style.TextSize / 24;
                    if (!VerticalLineText.TryGetHorizontalDirection(shape.Glyphs, screenPart,
                            instance.DistanceLogical, scale, out var steep)
                        || (steep && !VerticalLineText.TryPlace(vertical, screenPart,
                            instance.DistanceLogical, screenAnchor, scale, out curvedGlyphs)))
                    {
                        curveFailureReason = LabelDiagnosticReason.CurvedTextPathTooShort;
                        return false;
                    }
                }
                var layout = new PointTextLayout(
                    label.Identity, placement, groupId, shape.Text, shape.FontStack, shape.Glyphs,
                    style.TextSize, angle, style.TextColor, style.TextHaloColor, style.TextOpacity,
                    style.TextHaloWidth, style.TextHaloBlur, orderMode, drawOrder,
                    shape.LineWidths, shape.LineAdvance, shape.UnrotatedBounds,
                    instance.RepeatOrdinal, shape, curvedGlyphs);
                var candidate = new FrameLabelCandidate(
                    groupId, 0, LabelRole.Text, anchorWorld, screenAnchor, textBounds, sortKey,
                    label.Identity.DocumentLayerIndex, stable, style.TextOptional,
                    style.TextAllowOverlap, style.TextIgnorePlacement,
                    CollisionFootprint: textFootprint,
                    ViewportYPlacement: style.ZOrder == SymbolZOrder.ViewportY);
                textCandidate = new PointTextCandidate(candidate, layout, origin);
            }
        }

        PointIconCandidate? iconCandidate = null;
        if (iconShape is not null)
        {
            var iconAngle = style.IconRotationAlignment == SymbolRotationAlignment.Viewport
                ? style.IconRotate
                : instance.TangentDegreesScreen + style.IconRotate;
            iconAngle = ApplyKeepUpright(iconAngle, style.IconKeepUpright, style.IconRotationAlignment);
            var iconBox = ComputeIconLocalBox(
                style.IconAnchor, style.IconOffset, style.IconSize,
                iconShape.WidthLogical, iconShape.HeightLogical);
            var iconLeft = iconBox.Left;
            var iconTop = iconBox.Top;
            if (!TryComputeLineComponentBounds(
                    iconLeft,
                    iconTop,
                    iconLeft + iconShape.WidthLogical,
                    iconTop + iconShape.HeightLogical,
                    style.IconPadding,
                    0.0,
                    0.0,
                    0.0,
                    0.0,
                    iconAngle,
                    tangentX,
                    tangentY,
                    instance.DistanceLogical,
                    partLength,
                    screenAnchor,
                    out var iconBounds)
                || (style.AvoidEdges && !InsideTileEdges(iconBounds, viewport, geometry, projector)))
            {
                if (!style.IconOptional) return false;
            }
            else
            {
                iconBounds = ResizeCollisionBox(iconBounds, screenAnchor, style.IconSize, style.CollisionIconSize, 0);
                var layout = new PointIconLayout(
                    label.Identity, placement, groupId, iconShape.Name, iconShape.PixelRatio,
                    iconShape.Slice, iconShape.WidthLogical, iconShape.HeightLogical, iconAngle,
                    style.IconOpacity, orderMode, drawOrder, iconLeft, iconTop);
                var candidate = new FrameLabelCandidate(
                    groupId, 0, LabelRole.Icon, anchorWorld, screenAnchor, iconBounds, sortKey,
                    label.Identity.DocumentLayerIndex, stable, style.IconOptional,
                    style.IconAllowOverlap, style.IconIgnorePlacement,
                    ViewportYPlacement: style.ZOrder == SymbolZOrder.ViewportY);
                iconCandidate = new PointIconCandidate(candidate, layout, origin);
            }
        }

        if (textCandidate is null && iconCandidate is null) return false;
        pair = new CandidatePair(textCandidate, iconCandidate);
        return true;
    }

    private static bool TryComputeLineComponentBounds(
        double fitMinX,
        double fitMinY,
        double fitMaxX,
        double fitMaxY,
        double collisionPadding,
        double collisionMinX,
        double collisionMinY,
        double localAnchorX,
        double localAnchorY,
        double angle,
        double tangentX,
        double tangentY,
        double distance,
        double partLength,
        ScreenPoint screenAnchor,
        out CollisionBounds bounds)
    {
        bounds = default;
        if (!double.IsFinite(angle)) return false;
        var radians = angle * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var minAlong = double.PositiveInfinity;
        var maxAlong = double.NegativeInfinity;
        foreach (var corner in BoxCorners(fitMinX, fitMinY, fitMaxX, fitMaxY))
        {
            var rotated = Rotate(
                corner.X - collisionMinX + localAnchorX,
                corner.Y - collisionMinY + localAnchorY,
                cos,
                sin);
            var along = rotated.X * tangentX + rotated.Y * tangentY;
            minAlong = Math.Min(minAlong, along);
            maxAlong = Math.Max(maxAlong, along);
        }
        if (!double.IsFinite(minAlong) || !double.IsFinite(maxAlong)
            || distance + minAlong < 0.0 || distance + maxAlong > partLength)
        {
            return false;
        }


        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        // Collision padding does not consume space along the source line.
        foreach (var corner in BoxCorners(
                     fitMinX - collisionPadding, fitMinY - collisionPadding,
                     fitMaxX + collisionPadding, fitMaxY + collisionPadding))
        {
            AddPoint(
                Rotate(
                    corner.X - collisionMinX + localAnchorX,
                    corner.Y - collisionMinY + localAnchorY,
                    cos,
                    sin),
                ref minX, ref minY, ref maxX, ref maxY);
        }
        bounds = new CollisionBounds(
            screenAnchor.X + minX,
            screenAnchor.Y + minY,
            screenAnchor.X + maxX,
            screenAnchor.Y + maxY);
        return true;
    }

    internal static bool TryBuildCurvedGlyphs(
        IReadOnlyList<PositionedGlyph> glyphs,
        LineLabelScreenPart path,
        double anchorDistance,
        ScreenPoint screenAnchor,
        double textSize,
        double textRotate,
        double maxAngle,
        bool keepUpright,
        double padding,
        out IReadOnlyList<CurvedGlyphLayout>? layouts,
        out CollisionFootprint? footprint)
        => TryBuildCurvedGlyphs(
            glyphs,
            path,
            anchorDistance,
            screenAnchor,
            textSize,
            textRotate,
            maxAngle,
            keepUpright,
            padding,
            out layouts,
            out footprint,
            out _);

    private static bool TryBuildCurvedGlyphs(
        IReadOnlyList<PositionedGlyph> glyphs,
        LineLabelScreenPart path,
        double anchorDistance,
        ScreenPoint screenAnchor,
        double textSize,
        double textRotate,
        double maxAngle,
        bool keepUpright,
        double padding,
        out IReadOnlyList<CurvedGlyphLayout>? layouts,
        out CollisionFootprint? footprint,
        out LabelDiagnosticReason? failureReason)
    {
        layouts = null;
        footprint = null;
        failureReason = null;
        if (!double.IsFinite(anchorDistance)
            || !double.IsFinite(textSize) || textSize <= 0.0
            || !double.IsFinite(textRotate)
            || !double.IsFinite(maxAngle)
            || !double.IsFinite(padding) || padding < 0.0)
        {
            return false;
        }

        if (glyphs.Count == 0)
        {
            failureReason = LabelDiagnosticReason.CurvedTextPathTooShort;
            return false;
        }

        var anchorSample = path.Sample(anchorDistance);
        var flip = keepUpright
            && NormalizeAngle(anchorSample.TangentDegreesScreen) is >= 90.0 or < -90.0;
        var direction = flip ? -1.0 : 1.0;
        var rotateRadians = textRotate * Math.PI / 180.0;
        var rotateCos = Math.Cos(rotateRadians);
        var rotateSin = Math.Sin(rotateRadians);
        var result = new List<CurvedGlyphLayout>(glyphs.Count);
        var components = new List<CollisionBounds>(glyphs.Count);
        double? previousTangent = null;

        for (var glyphIndex = 0; glyphIndex < glyphs.Count; glyphIndex++)
        {
            var glyph = glyphs[glyphIndex];
            var rotatedAlong = glyph.BaselineX * rotateCos - glyph.BaselineY * rotateSin;
            var rotatedNormal = glyph.BaselineX * rotateSin + glyph.BaselineY * rotateCos;
            var distance = anchorDistance + direction * rotatedAlong;
            if (!double.IsFinite(distance) || distance < 0.0 || distance > path.TotalLengthLogical)
            {
                failureReason = LabelDiagnosticReason.CurvedTextPathTooShort;
                return false;
            }

            var sample = path.Sample(distance);
            if (previousTangent is { } previous
                && Math.Abs(NormalizeAngle(sample.TangentDegreesScreen - previous)) > maxAngle)
            {
                failureReason = LabelDiagnosticReason.CurvedTextMaxAngleExceeded;
                return false;
            }
            previousTangent = sample.TangentDegreesScreen;

            var tangentAngle = sample.TangentDegreesScreen + (flip ? 180.0 : 0.0);
            var tangentRadians = tangentAngle * Math.PI / 180.0;
            var tangentX = Math.Cos(tangentRadians);
            var tangentY = Math.Sin(tangentRadians);
            var normalX = -tangentY;
            var normalY = tangentX;
            var baselineX = sample.Position.X - screenAnchor.X + normalX * rotatedNormal;
            var baselineY = sample.Position.Y - screenAnchor.Y + normalY * rotatedNormal;
            var glyphAngle = tangentAngle + textRotate;
            if (!double.IsFinite(baselineX) || !double.IsFinite(baselineY) || !double.IsFinite(glyphAngle))
            {
                return false;
            }

            result.Add(new CurvedGlyphLayout(glyph, baselineX, baselineY, glyphAngle));

            var left = glyph.LogicalCell.Left
                - (glyphIndex == 0 ? padding : 0.0);
            var top = glyph.LogicalCell.Top - padding;
            var right = glyph.LogicalCell.Right
                + (glyphIndex == glyphs.Count - 1 ? padding : 0.0);
            var bottom = glyph.LogicalCell.Bottom + padding;
            var cos = Math.Cos(glyphAngle * Math.PI / 180.0);
            var sin = Math.Sin(glyphAngle * Math.PI / 180.0);
            var minX = double.PositiveInfinity;
            var minY = double.PositiveInfinity;
            var maxX = double.NegativeInfinity;
            var maxY = double.NegativeInfinity;
            foreach (var corner in BoxCorners(left, top, right, bottom))
            {
                var rotated = Rotate(corner.X, corner.Y, cos, sin);
                var x = screenAnchor.X + baselineX + rotated.X;
                var y = screenAnchor.Y + baselineY + rotated.Y;
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
            }

            components.Add(new CollisionBounds(minX, minY, maxX, maxY));
        }

        layouts = Array.AsReadOnly(result.ToArray());
        footprint = new CollisionFootprint(components);
        return true;
    }

    private static LineRepeatPhaseDescriptor CreateLineRepeatPhaseDescriptor(
        PreparedSymbolTileData prepared,
        PreparedLabelData label,
        TilePlacement placement,
        MapPresentationOrigin origin,
        FrameSymbolStyle style,
        ScreenProjector projector,
        LineRepeatInstance instance,
        ulong prerequisiteSnapshotDigest,
        bool textRequested,
        bool iconRequested,
        string iconName)
    {
        var compositeIdentity = CompositeLabelIdentityContext.Resolve(label.Identity, placement);
        var text = label.Text;
        var requestedRoles = (textRequested ? LineSymbolRoleSet.Text : LineSymbolRoleSet.None)
            | (iconRequested ? LineSymbolRoleSet.Icon : LineSymbolRoleSet.None);
        var duplicateFeatureId = label.Feature.Id is { } id
            && prepared.Labels.Count(other =>
                other.Feature.Id == id
                && string.Equals(other.Identity.SourceLayer, label.Identity.SourceLayer, StringComparison.Ordinal)) > 1;
        var discriminator = label.Feature.Id is { } featureId && !duplicateFeatureId
            ? LineRepeatFeatureDiscriminator.FromFeatureId(featureId)
            : LineRepeatFeatureDiscriminator.FromEvaluatedSignature(
                $"{(int)label.Geometry.Kind}:{(int)requestedRoles}:{text?.ResolvedText.Length ?? 0}:{text?.ResolvedText ?? string.Empty}:{iconName}");
        var stable = new LineRepeatStableContentKey(
            label.Identity.SourceId,
            label.Identity.SourceLayer,
            label.Identity.StyleLayerId,
            label.Identity.DocumentLayerIndex,
            requestedRoles,
            textRequested ? text!.ResolvedText : string.Empty,
            textRequested ? text!.FontStack : Array.Empty<string>(),
            iconRequested ? iconName : string.Empty,
            discriminator,
            style.Placement,
            style.Placement == SymbolPlacement.LineCenter ? instance.SourcePartOrdinal : null,
            compositeIdentity?.Source.BindingId ?? default);
        var offsetX = style.TextOffset.Count > 0 ? style.TextOffset[0] : 0.0;
        var offsetY = style.TextOffset.Count > 1 ? style.TextOffset[1] : 0.0;
        var presentation = new LineRepeatPresentationKey(
            style.TextSize,
            style.TextLetterSpacing,
            offsetX,
            offsetY,
            (int)style.TextAnchor,
            style.TextRotate,
            style.TextPadding,
            style.TextAllowOverlap,
            style.TextIgnorePlacement,
            style.TextOptional,
            style.IconSize,
            style.IconRotate,
            style.IconPadding,
            style.IconRotationAlignment,
            style.IconAllowOverlap,
            style.IconIgnorePlacement,
            style.IconOptional,
            style.SortKey,
            style.Spacing,
            style.TextMaxAngle,
            style.TextKeepUpright,
            style.IconKeepUpright,
            (int)style.IconAnchor,
            style.IconOffset[0],
            style.IconOffset[1],
            style.TextRotationAlignment == SymbolRotationAlignment.Viewport ? 0 : 1);
        var anchorScreen = instance.ScreenAnchor;
        var supportRadius = Math.Min(style.Spacing / 2.0, 128.0);
        var tangentRadians = instance.TangentDegreesScreen * Math.PI / 180.0;
        var supportX = Math.Cos(tangentRadians) * supportRadius;
        var supportY = Math.Sin(tangentRadians) * supportRadius;
        var beforeScreen = new ScreenPoint(anchorScreen.X - supportX, anchorScreen.Y - supportY);
        var afterScreen = new ScreenPoint(anchorScreen.X + supportX, anchorScreen.Y + supportY);
        var anchorWorld = projector.Unproject(anchorScreen);
        var beforeWorld = projector.Unproject(beforeScreen);
        var afterWorld = projector.Unproject(afterScreen);
        var support = new LineSupportFingerprint(
            anchorWorld,
            beforeWorld,
            afterWorld,
            anchorScreen,
            beforeScreen,
            afterScreen,
            instance.TangentDegreesScreen,
            placement.Wrap);
        var context = new TileGeometryContext(placement, label.Geometry.Extent);
        var local = TileGrid.WorldToTileLocal(anchorWorld, context);
        var extent = (double)label.Geometry.Extent;
        var interiorDepth = Math.Min(
            Math.Min(local.X, extent - local.X),
            Math.Min(local.Y, extent - local.Y));
        var stableOrder = new StableGroupOrderKey(
            new StableSourceLayerIdentity(
                label.Identity.SourceId,
                label.Identity.StyleLayerId),
            placement,
            label.Identity.FeatureStableOrdinal,
            instance.RepeatOrdinal,
            compositeIdentity?.Source.BindingId ?? default);
        return new LineRepeatPhaseDescriptor(
            0,
            label.Identity,
            placement,
            origin,
            stable,
            presentation,
            support,
            interiorDepth,
            instance.SourcePartOrdinal,
            instance.RepeatOrdinal,
            stableOrder,
            prerequisiteSnapshotDigest,
            compositeIdentity);
    }

    private LineRepeatPhaseFrameKey CreateLineRepeatPhaseFrameKey(
        HostingFrameId? hostingFrame,
        ulong inputDigest,
        LineRepeatPhaseInputState state)
    {
        if (hostingFrame is not { } hosted)
        {
            return new LineRepeatPhaseFrameKey(
                _runtime.RuntimeGeneration,
                0,
                0,
                0,
                inputDigest,
                state,
                inputDigest);
        }

        var viewportDigest = HashOrdinal(hosted.CameraDigest, HashOrdinal(hosted.ViewportDigest));
        return new LineRepeatPhaseFrameKey(
            _runtime.RuntimeGeneration,
            hosted.SubmissionRevision,
            hosted.PresentationRevision,
            viewportDigest,
            _runtime.GetLineRepeatPhaseInputRevision(hosted, inputDigest),
            state,
            inputDigest);
    }

    private static ulong ComputeLineRepeatInputDigest(IEnumerable<LineRepeatPhaseDescriptor> descriptors)
    {
        var hash = 14695981039346656037UL;
        foreach (var descriptor in descriptors.OrderBy(static item => item.InputOrdinal))
        {
            hash = HashOrdinal(descriptor.StableContentKey.SourceId, hash);
            hash = HashOrdinal(descriptor.StableContentKey.SourceLayer, hash);
            hash = HashOrdinal(descriptor.StableContentKey.StyleLayerId, hash);
            hash = HashOrdinal(descriptor.StableContentKey.ResolvedText, hash);
            hash = HashUInt64((ulong)descriptor.StableContentKey.RequestedRoles, hash);
            hash = HashOrdinal(descriptor.StableContentKey.ResolvedIconName, hash);
            hash = HashGuid(descriptor.StableContentKey.BindingId, hash);
            foreach (var font in descriptor.StableContentKey.FontStack) hash = HashOrdinal(font, hash);
            hash = HashUInt64(unchecked((ulong)descriptor.Support.Wrap), hash);
            hash = HashUInt64(unchecked((ulong)BitConverter.DoubleToInt64Bits(descriptor.Support.AnchorWorld.X)), hash);
            hash = HashUInt64(unchecked((ulong)BitConverter.DoubleToInt64Bits(descriptor.Support.AnchorWorld.Y)), hash);
            hash = HashUInt64(unchecked((ulong)descriptor.RawRepeatOrdinal), hash);
            hash = HashUInt64(descriptor.PrerequisiteSnapshotDigest, hash);
        }

        return hash;
    }

    private static ulong HashGuid(Guid value, ulong hash)
    {
        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes);
        foreach (var item in bytes)
        {
            hash ^= item;
            hash *= 1099511628211UL;
        }
        return hash;
    }

    private static ulong HashOrdinal(string value, ulong hash = 14695981039346656037UL)
    {
        foreach (var character in value)
        {
            hash ^= character;
            hash *= 1099511628211UL;
        }

        hash ^= 0xFF;
        return hash * 1099511628211UL;
    }

    private static ulong HashUInt64(ulong value, ulong hash)
    {
        for (var shift = 0; shift < 64; shift += 8)
        {
            hash ^= (byte)(value >> shift);
            hash *= 1099511628211UL;
        }

        return hash;
    }

    private bool TryCreateTextGlyphBundle(
        PreparedSymbolTileData prepared,
        PreparedLabelData label,
        TilePlacement placement,
        ViewportSnapshot viewport,
        ScreenProjector projector,
        LineFrameSelection? lineSelection,
        Func<PreparedLabelData, FrameSymbolStyle?> evaluateStyle,
        out TextGlyphBundle bundle)
    {
        bundle = null!;
        var text = label.Text;
        if (text is null || text.ResolvedText.Length == 0) return false;
        // Multiline line text belongs to the later curved/multiline stage.  Do
        // not let it enter the straight-line glyph working set only to be
        // rejected after shaping.
        if (label.Geometry.IsLine && text.CodePoints.Contains(0x000A)) return false;

        var symbol = label.Layer.Symbol;
        if (symbol is null
            || evaluateStyle(label) is not { } style
            || (label.Geometry.IsPoint && style.Placement != SymbolPlacement.Point)
            || (label.Geometry.IsLine
                && ((label.Geometry.IsPolygon
                        ? style.Placement != SymbolPlacement.LineCenter
                        : style.Placement is not (SymbolPlacement.Line or SymbolPlacement.LineCenter))
                    || lineSelection is null)))
        {
            return false;
        }

        var geometry = new TileGeometryContext(placement, label.Geometry.Extent);
        var screenAnchor = label.Geometry.IsLine
            ? lineSelection!.Value.ScreenAnchor
            : projector.Project(new RenderInputPoint.TileLocal(label.Anchor, geometry));
        var (sortKey, _, _) = ResolveOrder(style, screenAnchor.Y);
        var key = new TextBundleKey(prepared, label, placement);
        var stableGroupOrderKey = new StableGroupOrderKey(
            label.Identity.SourceId,
            label.Identity.StyleLayerId,
            placement,
            label.Identity.FeatureStableOrdinal,
            label.Identity.LabelInstanceOrdinal);
        bundle = new TextGlyphBundle(
            key,
            stableGroupOrderKey,
            sortKey);

        foreach (var request in text.GlyphRequests)
        {
            if (prepared.TryCaptureRequest(request, out var requestIndex, out _))
            {
                bundle.Add(request, requestIndex);
            }
        }

        return true;
    }

    private TextWorkingSetSelection SelectTextWorkingSet(
        IReadOnlyList<TextGlyphBundle> bundles)
    {
        ArgumentNullException.ThrowIfNull(bundles);
        var selection = new TextWorkingSetSelection();
        if (bundles.Count == 0) return selection;

        var ordered = bundles
            .OrderBy(static bundle => bundle, TextGlyphBundleComparer.Instance)
            .ToArray();
        var failed = new Dictionary<PreparedGlyphRequest, GlyphFailureSnapshot>();
        foreach (var bundle in ordered)
        {
            foreach (var request in bundle.Requests)
            {
                if (_runtime.TryGetGlyphFailure(request, out var failure))
                {
                    failed[request] = failure;
                }
            }
        }

        var selectedIdentities = new HashSet<PreparedGlyphRequest>();
        var capacity = _runtime.GlyphReadyCapacity;
        foreach (var bundle in ordered)
        {
            var knownFailure = bundle.Requests.Any(request => failed.TryGetValue(request, out var failure) &&
                (!failure.IsNotFound || !_runtime.CanSupplement ||
                 bundle.Key.Label.Text!.CodePoints.Any(cp =>
                     (cp >> 8) == (request.RepresentativeCodePoint >> 8) && !LocalIdeographs.Includes(cp))));
            // An excluded label still depends on its negative answers. Keeping
            // those answers resident prevents alternating misses on a still map.
            var ranges = knownFailure
                ? bundle.Requests.Where(request => failed.TryGetValue(request, out var f) && f.IsNotFound).ToArray()
                : bundle.Requests;

            var additional = 0;
            foreach (var request in ranges)
            {
                if (!selectedIdentities.Contains(request)) additional++;
            }

            if (selectedIdentities.Count + additional > capacity)
            {
                selection.Admissions[bundle.Key] = TextWorkingSetAdmission.CapacityExcluded;
                continue;
            }

            selectedIdentities.UnionWith(ranges);
            if (knownFailure)
            {
                selection.HasKnownGlyphFailure = true;
                selection.Admissions[bundle.Key] = TextWorkingSetAdmission.KnownFailure;
                continue;
            }

            selection.Admissions[bundle.Key] = TextWorkingSetAdmission.Selected;
            selection.Selected.Add(bundle.Key);
            if (_runtime.CanSupplement) selection.Labels.Add(bundle.Key.Label);
            selection.Demands.AddRange(bundle.Demands);
        }

        // Do this before Ensure can publish another range and evict a retained miss.
        foreach (var (request, failure) in failed)
            if (failure.IsNotFound && selectedIdentities.Contains(request))
                _runtime.TouchNotFound(request, failure.FailureEpoch);
        return selection;
    }

    private void RecordTextCapacityExclusion(
        PreparedLabelData label,
        TilePlacement placement,
        MapPresentationOrigin origin,
        HostingFrameId hostingFrame,
        LabelPathPresentationLease? presentationLease)
    {
        lock (_capacityDiagnosticGate)
        {
            if (_capacityDiagnosticMarkers.TryGetValue(label, out _)) return;
            _capacityDiagnosticMarkers.Add(label, new CapacityDiagnosticMarker());
        }

        RecordFrame(
            presentationLease,
            hostingFrame,
            LabelDiagnosticOutcome.Terminal,
            LabelDiagnosticReason.TextWorkingSetCapacityExcluded,
            count: label.Text?.GlyphRequests.Count ?? 0,
            label: LabelTraceId.Create(
                label.Identity,
                placement,
                origin,
                LabelRole.Text),
            detail: $"ready-capacity={_runtime.GlyphReadyCapacity};ranges={label.Text?.GlyphRequests.Count ?? 0}");
    }

    private void ForgetCapacityDiagnostics(PreparedSymbolTileData prepared)
    {
        lock (_capacityDiagnosticGate)
        {
            foreach (var label in prepared.Labels)
            {
                _capacityDiagnosticMarkers.Remove(label);
            }

            // Remove line-repeat markers eagerly on dispose.  The weak tables
            // already bound marker retention to live labels; explicit removal
            // also makes owner cleanup observable immediately.
            foreach (var label in prepared.Labels)
            {
                _lineRepeatCapacityMarkers.Remove(label);
                _lineRepeatFailureMarkers.Remove(label);
            }
        }
    }

    private static CandidatePair? AttachCompositeIdentity(
        CandidatePair? pair,
        CompositeSourceIdentity? source,
        PreparedLabelIdentity prepared)
    {
        if (pair is null || source is not { } compositeSource) return pair;
        var identity = new CompositeLabelIdentity(compositeSource, prepared);
        PointTextCandidate? text = null;
        if (pair.Text is { } sourceText)
        {
            var frameCandidate = sourceText.FrameCandidate with
            {
                CompositeIdentity = identity,
                StableGroupOrderKey = sourceText.FrameCandidate.StableGroupOrderKey with
                {
                    BindingId = compositeSource.BindingId,
                },
            };
            text = new PointTextCandidate(
                frameCandidate,
                sourceText.Layout,
                sourceText.IconLayout,
                sourceText.Origin);
        }

        PointIconCandidate? icon = null;
        if (pair.Icon is { } sourceIcon)
        {
            var frameCandidate = sourceIcon.FrameCandidate with
            {
                CompositeIdentity = identity,
                StableGroupOrderKey = sourceIcon.FrameCandidate.StableGroupOrderKey with
                {
                    BindingId = compositeSource.BindingId,
                },
            };
            icon = new PointIconCandidate(frameCandidate, sourceIcon.Layout, sourceIcon.Origin);
        }
        return new CandidatePair(text, icon);
    }

    private CandidatePair? BuildCandidate(
        PreparedSymbolTileData prepared,
        PreparedLabelData label,
        TilePlacement placement,
        ViewportSnapshot viewport,
        ScreenProjector projector,
        LineFrameSelection? lineSelection,
        SpritePixelRatio? spriteRatio,
        FrameIconIntent? iconIntent,
        TextWorkingSetAdmission textAdmission,
        MapPresentationOrigin origin,
        HostingFrameId? hostingFrame,
        LabelPathPresentationLease? presentationLease,
        Func<PreparedLabelData, FrameSymbolStyle?> evaluateStyle)
    {
        var symbol = label.Layer.Symbol;
        if (symbol is null) return null;
        if (evaluateStyle(label) is not { } style)
        {
            if (hostingFrame is { } styleFrame)
            {
                RecordFrame(
                    presentationLease,
                    styleFrame,
                    LabelDiagnosticOutcome.Terminal,
                    LabelDiagnosticReason.EvaluationFailure,
                    label: LabelTraceId.Create(
                        label.Identity,
                        placement,
                        origin,
                        LabelRole.Text),
                    detail: "frame style evaluation failed");
            }

            return null;
        }

        if ((label.Geometry.IsPoint && style.Placement != SymbolPlacement.Point)
            || (label.Geometry.IsPolygon && style.Placement != SymbolPlacement.LineCenter)
            || (label.Geometry.IsLine && !label.Geometry.IsPolygon
                && style.Placement is not (SymbolPlacement.Line or SymbolPlacement.LineCenter)))
        {
            if (hostingFrame is { } placementFrame)
            {
                RecordFrame(
                    presentationLease,
                    placementFrame,
                    LabelDiagnosticOutcome.Terminal,
                    label.Geometry.IsLine
                        ? LabelDiagnosticReason.LinePlacementMismatch
                        : LabelDiagnosticReason.DeferredPlacement,
                    label: LabelTraceId.Create(
                        label.Identity,
                        placement,
                        origin,
                        LabelRole.Text),
                    detail: style.Placement.ToString());
            }

            if (label.Geometry.IsPoint)
            {
                _runtime.RecordFrameCapabilityOnce(prepared, label.Identity, FrameCapability.LinePlacementDeferredToS8);
            }
            else
            {
                _runtime.RecordFrameCapabilityOnce(prepared, label.Identity, FrameCapability.LinePlacementMismatch);
            }
            return null;
        }

        if (label.Geometry.IsLine && lineSelection is null)
        {
            return null;
        }
        var geometry = new TileGeometryContext(placement, label.Geometry.Extent);
        var screenAnchor = label.Geometry.IsLine
            ? lineSelection!.Value.ScreenAnchor
            : projector.Project(new RenderInputPoint.TileLocal(label.Anchor, geometry));
        var anchorWorld = label.Geometry.IsLine
            ? projector.Unproject(screenAnchor)
            : TileGrid.TileLocalToWorld(label.Anchor, geometry);
        var groupId = GroupIdEncoder.Encode(label.Identity, placement);
        var stable = new StableGroupOrderKey(
            label.Identity.SourceId,
            label.Identity.StyleLayerId,
            placement,
            label.Identity.FeatureStableOrdinal,
            label.Identity.LabelInstanceOrdinal);

        var textRequested = label.Text is not null && label.Text.ResolvedText.Length > 0;
        var textCapacityExcluded = textRequested
            && textAdmission == TextWorkingSetAdmission.CapacityExcluded;
        var textKnownFailure = textRequested
            && textAdmission == TextWorkingSetAdmission.KnownFailure;
        if (textCapacityExcluded && hostingFrame is { } capacityFrame)
        {
            RecordTextCapacityExclusion(
                label,
                placement,
                origin,
                capacityFrame,
                presentationLease);
        }

        PointTextLayout? layout = null;
        PointTextLayout builtLayout = null!;
        CollisionBounds textBounds = default;
        int? missingCodePoint = null;
        LabelDiagnosticReason? lineLayoutFailure = null;
        var textReady = textRequested
            && !textCapacityExcluded
            && !textKnownFailure
            && TryBuildTextLayout(
                prepared,
                label,
                style,
                groupId,
                placement,
                viewport,
                projector,
                lineSelection,
                out builtLayout,
                out textBounds,
                out missingCodePoint,
                out lineLayoutFailure);
        if (textReady)
        {
            layout = builtLayout;
        }
        else if (lineLayoutFailure is { } failureReason)
        {
            RecordLineFrameDiagnostic(
                hostingFrame,
                presentationLease,
                failureReason,
                label,
                placement,
                origin,
                failureReason == LabelDiagnosticReason.MultilineLineText
                    ? "multiline line text is outside the straight subset"
                    : "line text envelope does not fit the selected path");
        }

        if (label.Geometry.IsLine && textReady && hostingFrame is { } straightFrame)
        {
            if (presentationLease is not null)
            {
                _runtime.RecordStraightLineSubsetOnce(
                    prepared,
                    label.Identity,
                    placement,
                    origin,
                    presentationLease);
            }
            else
            {
                _runtime.RecordStraightLineSubsetOnce(
                    prepared,
                    label.Identity,
                    placement,
                    origin,
                    straightFrame);
            }
        }

        var (sortKey, orderMode, drawOrder) = ResolveOrder(style, screenAnchor.Y);
        PointIconLayout? iconLayout = null;
        var iconBounds = default(CollisionBounds);
        var iconReady = false;
        var iconNameMissing = false;
        if (iconIntent is not null && spriteRatio is { } ratio)
        {
            iconReady = TryBuildIconLayout(
                prepared,
                label,
                style,
                groupId,
                placement,
                viewport,
                projector,
                ratio,
                orderMode,
                drawOrder,
                iconIntent.Name,
                out iconLayout,
                out iconBounds,
                out iconNameMissing);
            if (iconReady)
            {
                // The icon and text are one transaction and must share the
                // projected anchor and all group-level ordering fields.
                if (textReady && iconBounds != textBounds)
                {
                    // Distinct role geometry is expected; only the anchor and
                    // group/order identity are shared. Keep the two bounds.
                }
            }
        }

        var iconRequested = iconIntent is not null && !iconNameMissing;
        if (!textRequested && !iconRequested) return null;
        if (!textReady && (!iconReady || !style.TextOptional))
        {
            if (textRequested && !textReady && iconReady && style.TextOptional)
            {
                // optional text can be omitted while the icon survives
            }
            else if (!textRequested && iconReady)
            {
                // icon-only labels have no text transaction requirement
            }
            else if (!textReady && !iconReady)
            {
                return null;
            }
        }

        if (!iconReady && iconRequested && textReady && !style.IconOptional)
        {
            return null;
        }

        if (hostingFrame is { } layoutFrame)
        {
            if (textRequested && !textReady && !textCapacityExcluded && !textKnownFailure)
            {
                RecordFrame(
                    presentationLease,
                    layoutFrame,
                    LabelDiagnosticOutcome.Terminal,
                    LabelDiagnosticReason.MissingGlyph,
                    label: LabelTraceId.Create(
                        label.Identity,
                        placement,
                        origin,
                        LabelRole.Text),
                    detail: "text layout not ready",
                    assetRequest: missingCodePoint is { } codePoint
                        ? FormatGlyphRequest(label.Text!, codePoint)
                        : null,
                    missingCodePoint: missingCodePoint);
            }

            if (iconRequested && !iconReady)
            {
                RecordFrame(
                    presentationLease,
                    layoutFrame,
                    LabelDiagnosticOutcome.Terminal,
                    LabelDiagnosticReason.MissingIcon,
                    label: LabelTraceId.Create(
                        label.Identity,
                        placement,
                        origin,
                        LabelRole.Icon),
                    detail: "icon layout not ready",
                    assetRequest: iconIntent?.Name);
            }
        }

        PointTextCandidate? textCandidate = null;
        if (textReady && layout is not null
            && (iconReady || !iconRequested || style.IconOptional))
        {
            var candidate = new FrameLabelCandidate(
                groupId,
                0,
                LabelRole.Text,
                anchorWorld,
                screenAnchor,
                textBounds,
                sortKey,
                label.Identity.DocumentLayerIndex,
                stable,
                style.TextOptional,
                style.TextAllowOverlap,
                style.TextIgnorePlacement,
                ViewportYPlacement: style.ZOrder == SymbolZOrder.ViewportY);
            textCandidate = new PointTextCandidate(
                candidate,
                layout.WithOrder(orderMode, drawOrder),
                origin);
        }

        PointIconCandidate? iconCandidate = null;
        if (iconReady && iconLayout is not null
            && (textReady || !textRequested || style.TextOptional))
        {
            var iconCandidateValue = new FrameLabelCandidate(
                groupId,
                0,
                LabelRole.Icon,
                anchorWorld,
                screenAnchor,
                iconBounds,
                sortKey,
                label.Identity.DocumentLayerIndex,
                stable,
                style.IconOptional,
                style.IconAllowOverlap,
                style.IconIgnorePlacement,
                ViewportYPlacement: style.ZOrder == SymbolZOrder.ViewportY);
            iconCandidate = new PointIconCandidate(iconCandidateValue, iconLayout, origin);
        }

        return textCandidate is null && iconCandidate is null
            ? null
            : new CandidatePair(textCandidate, iconCandidate);
    }

    private bool TryBuildIconLayout(
        PreparedSymbolTileData prepared,
        PreparedLabelData label,
        FrameSymbolStyle style,
        string groupId,
        TilePlacement placement,
        ViewportSnapshot viewport,
        ScreenProjector projector,
        SpritePixelRatio ratio,
        PointLabelOrderMode orderMode,
        double? viewportYDrawOrder,
        string name,
        out PointIconLayout? layout,
        out CollisionBounds bounds,
        out bool missingName)
    {
        layout = null;
        bounds = default;
        missingName = false;
        if (!double.IsFinite(style.IconSize) || style.IconSize <= 0.0
            || !double.IsFinite(style.IconRotate)
            || style.IconOffset.Count != 2
            || style.IconOffset.Any(static value => !double.IsFinite(value))
            || !double.IsFinite(style.IconPadding) || style.IconPadding < 0.0
            || !double.IsFinite(style.IconOpacity) || style.IconOpacity is < 0.0 or > 1.0)
        {
            return false;
        }

        if (string.IsNullOrEmpty(name)) return false;
        if (_runtime.SpriteManager is null)
        {
            _runtime.RecordIconCapabilityOnce(
                prepared,
                label.Identity,
                ratio,
                IconCapability.MissingSpriteRoot,
                name);
            return false;
        }

        var lookup = _runtime.LookupSprite(prepared, ratio, name, out var slice);
        if (lookup != SpriteLookupResult.Found)
        {
            if (lookup == SpriteLookupResult.MissingName)
            {
                missingName = true;
                _runtime.RecordIconCapabilityOnce(
                    prepared,
                    label.Identity,
                    ratio,
                    IconCapability.MissingName,
                    name,
                    DiagnosticDisposition.DefaultProperty);
            }

            return false;
        }
        if (!string.Equals(slice.Name, name, StringComparison.Ordinal)
            || slice.RequestedRatio != ratio)
        {
            return false;
        }
        if (slice.IsSdf)
        {
            _runtime.RecordIconCapabilityOnce(
                prepared,
                label.Identity,
                ratio,
                IconCapability.UnsupportedSdf,
                name);
            return false;
        }

        var intrinsicWidth = slice.PixelWidth / slice.PixelRatio;
        var intrinsicHeight = slice.PixelHeight / slice.PixelRatio;
        var width = intrinsicWidth * style.IconSize;
        var height = intrinsicHeight * style.IconSize;
        if (!double.IsFinite(width) || width <= 0.0
            || !double.IsFinite(height) || height <= 0.0)
        {
            return false;
        }

        var angle = style.IconRotationAlignment == SymbolRotationAlignment.Map
            ? style.IconRotate - viewport.Camera.BearingDegrees
            : style.IconRotate;
        if (!double.IsFinite(angle)) return false;
        var radians = angle * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var screenAnchor = projector.Project(new RenderInputPoint.TileLocal(
            label.Anchor,
            new TileGeometryContext(placement, label.Extent)));
        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        var iconBox = ComputeIconLocalBox(
            style.IconAnchor, style.IconOffset, style.IconSize, width, height);
        var iconLeft = iconBox.Left;
        var iconTop = iconBox.Top;
        foreach (var corner in BoxCorners(iconLeft, iconTop, iconLeft + width, iconTop + height))
        {
            AddPoint(Rotate(corner.X, corner.Y, cos, sin), ref minX, ref minY, ref maxX, ref maxY);
        }

        bounds = new CollisionBounds(
            screenAnchor.X + minX - style.IconPadding,
            screenAnchor.Y + minY - style.IconPadding,
            screenAnchor.X + maxX + style.IconPadding,
            screenAnchor.Y + maxY + style.IconPadding);
        bounds = ResizeCollisionBox(bounds, screenAnchor, style.IconSize, style.CollisionIconSize, style.IconPadding);
        if (style.AvoidEdges
            && !InsideTileEdges(
                bounds,
                viewport,
                new TileGeometryContext(placement, label.Extent),
                projector))
        {
            return false;
        }

        layout = new PointIconLayout(
            label.Identity,
            placement,
            groupId,
            name,
            ratio,
            slice,
            width,
            height,
            angle,
            style.IconOpacity,
            orderMode,
            viewportYDrawOrder,
            iconLeft,
            iconTop);
        return true;
    }

    private bool TryBuildTextLayout(
        PreparedSymbolTileData prepared,
        PreparedLabelData label,
        FrameSymbolStyle style,
        string groupId,
        TilePlacement placement,
        ViewportSnapshot viewport,
        ScreenProjector projector,
        LineFrameSelection? lineSelection,
        out PointTextLayout layout,
        out CollisionBounds bounds,
        out int? missingCodePoint,
        out LabelDiagnosticReason? lineFailureReason)
    {
        layout = null!;
        bounds = default;
        missingCodePoint = null;
        lineFailureReason = null;
        var text = label.Text!;
        if (!double.IsFinite(style.TextSize) || style.TextSize <= 0.0
            || !double.IsFinite(style.TextLineHeight) || style.TextLineHeight <= 0.0
            || !double.IsFinite(style.TextLetterSpacing)
            || !double.IsFinite(style.TextMaxWidth) || style.TextMaxWidth < 0.0
            || !double.IsFinite(style.TextPadding) || style.TextPadding < 0.0
            || !double.IsFinite(style.TextRotate))
        {
            return false;
        }

        var scale = style.TextSize / 24.0;
        var lineAdvance = style.TextLineHeight * style.TextSize;
        var letterGap = style.TextLetterSpacing * style.TextSize;
        var drawable = new List<GlyphItem>();
        foreach (var codePoint in text.CodePoints)
        {
            if (codePoint == 0x000A)
            {
                drawable.Add(GlyphItem.LineBreak);
                continue;
            }

            if (!_runtime.TryGetGlyph(prepared, text.FontStack, codePoint, out var glyph))
            {
                missingCodePoint = codePoint;
                return false;
            }
            drawable.Add(new GlyphItem(codePoint, glyph, codePoint == 0x0020));
        }

        var shapingSize = style.ShapingTextSize ?? style.TextSize;
        var lines = label.Geometry.IsLine
            ? WrapLines(drawable, style.TextMaxWidth * shapingSize, shapingSize / 24.0, style.TextLetterSpacing * shapingSize)
            : WrapPointText(text.ResolvedText, drawable, style.TextMaxWidth, style.TextLetterSpacing);
        if (lines.Count == 0) return false;
        if (text.Vertical)
            return TryBuildVerticalPointLayout(label, style, groupId, placement, viewport, projector,
                lines, scale, lineAdvance, letterGap, out layout, out bounds);
        if (lineSelection is not null && lines.Count != 1)
        {
            lineFailureReason = LabelDiagnosticReason.MultilineLineText;
            return false;
        }
        var glyphs = new List<PositionedGlyph>();
        var lineWidths = new double[lines.Count];
        // Ink bounds include overhangs; logical bounds alone determine anchoring.
        var drawMinX = double.PositiveInfinity;
        var drawMinY = double.PositiveInfinity;
        var drawMaxX = double.NegativeInfinity;
        var drawMaxY = double.NegativeInfinity;
        // Collision geometry is a separate logical shaping envelope. It is
        // made only from line cells (advance/spacing/line advance), never
        // from bitmap ink or SDF metrics.
        var logicalMinX = double.PositiveInfinity;
        var logicalMinY = double.PositiveInfinity;
        var logicalMaxX = double.NegativeInfinity;
        var logicalMaxY = double.NegativeInfinity;
        var baselineRecords = new List<BaselineRecord>();

        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            var line = lines[lineIndex];
            var width = MeasureLine(line, scale, letterGap);
            lineWidths[lineIndex] = width;
            var startX = JustifyStart(style.TextJustify, style.TextAnchor, width);
            var top = lineIndex * lineAdvance;
            var baselineOffset = 0.5 * lineAdvance - 17 * scale;
            var baseline = top + baselineOffset;
            var logicalCell = new RectD(startX, top, startX + width, top + lineAdvance);
            AddRect(logicalCell, ref drawMinX, ref drawMinY, ref drawMaxX, ref drawMaxY);
            AddRect(logicalCell, ref logicalMinX, ref logicalMinY, ref logicalMaxX, ref logicalMaxY);

            var penX = startX;
            for (var glyphIndex = 0; glyphIndex < line.Count; glyphIndex++)
            {
                if (glyphIndex > 0) penX += letterGap;
                var item = line[glyphIndex];
                var x0 = penX + item.Glyph.Left * scale;
                var x1 = x0 + item.Glyph.Width * scale;
                var y0 = baseline - item.Glyph.Top * scale;
                var y1 = y0 + item.Glyph.Height * scale;
                AddRect(new RectD(x0, y0, x1, y1), ref drawMinX, ref drawMinY, ref drawMaxX, ref drawMaxY);
                var logicalLeft = glyphIndex == 0 ? 0.0 : -letterGap / 2.0;
                var logicalRight = item.Glyph.Advance * scale
                    + (glyphIndex == line.Count - 1 ? 0.0 : letterGap / 2.0);
                // Tight tracking can consume the entire cell inside an unbroken word.
                // Preserve its center without moving the ink or changing the pen advance.
                if (!label.Geometry.IsLine && logicalRight < logicalLeft)
                    logicalLeft = logicalRight = (logicalLeft + logicalRight) / 2;
                baselineRecords.Add(new BaselineRecord(
                    item.CodePoint,
                    item.Glyph,
                    penX,
                    baseline,
                    lineIndex,
                    new GlyphLogicalCell(logicalLeft, -baselineOffset, logicalRight, lineAdvance - baselineOffset)));
                penX += item.Glyph.Advance * scale;
            }
        }

        if (!double.IsFinite(drawMinX) || !double.IsFinite(drawMinY)
            || !double.IsFinite(logicalMinX) || !double.IsFinite(logicalMinY)) return false;
        var offsetX = style.TextOffset.Count > 0 ? style.TextOffset[0] * style.TextSize : 0.0;
        var offsetY = style.TextOffset.Count > 1 ? style.TextOffset[1] * style.TextSize : 0.0;
        var angle = lineSelection is { } selectedLine
            ? ComputeLineRotation(style.TextRotationAlignment, selectedLine.TangentDegreesScreen, style.TextRotate)
            : style.TextRotationAlignment == SymbolRotationAlignment.Map
                ? style.TextRotate - viewport.Camera.BearingDegrees
                : style.TextRotate;
        if (!double.IsFinite(angle)) return false;
        var radians = angle * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var logicalWidthTotal = logicalMaxX - logicalMinX;
        var logicalHeightTotal = logicalMaxY - logicalMinY;
        var (logicalAnchorX, logicalAnchorY) = AnchorOffset(
            style.TextAnchor,
            logicalWidthTotal,
            logicalHeightTotal);
        var collisionMinX = double.PositiveInfinity;
        var collisionMinY = double.PositiveInfinity;
        var collisionMaxX = double.NegativeInfinity;
        var collisionMaxY = double.NegativeInfinity;
        foreach (var corner in BoxCorners(logicalMinX, logicalMinY, logicalMaxX, logicalMaxY))
        {
            var x = corner.X - logicalMinX + logicalAnchorX + offsetX;
            var y = corner.Y - logicalMinY + logicalAnchorY + offsetY;
            var rotated = Rotate(x, y, cos, sin);
            AddPoint(rotated, ref collisionMinX, ref collisionMinY, ref collisionMaxX, ref collisionMaxY);
        }

        if (lineSelection is { } lineFit)
        {
            var tangentRadians = lineFit.TangentDegreesScreen * Math.PI / 180.0;
            var tangentX = Math.Cos(tangentRadians);
            var tangentY = Math.Sin(tangentRadians);
            var fitMin = double.PositiveInfinity;
            var fitMax = double.NegativeInfinity;
            foreach (var corner in BoxCorners(
                         logicalMinX - style.TextPadding,
                         logicalMinY - style.TextPadding,
                         logicalMaxX + style.TextPadding,
                         logicalMaxY + style.TextPadding))
            {
                var x = corner.X - logicalMinX + logicalAnchorX + offsetX;
                var y = corner.Y - logicalMinY + logicalAnchorY + offsetY;
                var rotated = Rotate(x, y, cos, sin);
                var projection = rotated.X * tangentX + rotated.Y * tangentY;
                if (!double.IsFinite(projection)) return false;
                fitMin = Math.Min(fitMin, projection);
                fitMax = Math.Max(fitMax, projection);
            }

            var halfPathLength = lineFit.TotalLengthLogical / 2.0;
            if (!double.IsFinite(halfPathLength)
                || fitMin < -halfPathLength
                || fitMax > halfPathLength)
            {
                lineFailureReason = LabelDiagnosticReason.LinePathTooShort;
                return false;
            }
        }

        foreach (var record in baselineRecords)
        {
            var x = record.X - logicalMinX + logicalAnchorX + offsetX;
            var y = record.Y - logicalMinY + logicalAnchorY + offsetY;
            glyphs.Add(new PositionedGlyph(
                record.CodePoint, record.Glyph, x, y, record.LineIndex, record.LogicalCell));
        }

        var geometry = new TileGeometryContext(placement, label.Geometry.Extent);
        var screenAnchor = lineSelection is { } lineForAnchor
            ? lineForAnchor.ScreenAnchor
            : projector.Project(new RenderInputPoint.TileLocal(label.Anchor, geometry));
        bounds = new CollisionBounds(
            screenAnchor.X + collisionMinX - style.TextPadding,
            screenAnchor.Y + collisionMinY - style.TextPadding,
            screenAnchor.X + collisionMaxX + style.TextPadding,
            screenAnchor.Y + collisionMaxY + style.TextPadding);
        bounds = ResizeCollisionBox(bounds, screenAnchor, style.TextSize, style.CollisionTextSize, style.TextPadding);
        if (style.AvoidEdges && label.Layer.Symbol!.TextVariableAnchors.Count == 0
            && !InsideTileEdges(bounds, viewport, geometry, projector)) return false;

        layout = new PointTextLayout(
            label.Identity,
            placement,
            groupId,
            text.ResolvedText,
            text.FontStack,
            glyphs,
            style.TextSize,
            angle,
            style.TextColor,
            style.TextHaloColor,
            style.TextOpacity,
            style.TextHaloWidth,
            style.TextHaloBlur,
            PointLabelOrderMode.Source,
            null,
            lineWidths,
            lineAdvance,
            new CollisionBounds(
                drawMinX - logicalMinX + logicalAnchorX + offsetX,
                drawMinY - logicalMinY + logicalAnchorY + offsetY,
                drawMaxX - logicalMinX + logicalAnchorX + offsetX,
                drawMaxY - logicalMinY + logicalAnchorY + offsetY));
        return true;
    }

    private static bool TryBuildVerticalPointLayout(
        PreparedLabelData label,
        FrameSymbolStyle style,
        string groupId,
        TilePlacement placement,
        ViewportSnapshot viewport,
        ScreenProjector projector,
        IReadOnlyList<List<GlyphItem>> lines,
        double scale,
        double lineAdvance,
        double letterGap,
        out PointTextLayout layout,
        out CollisionBounds bounds)
    {
        layout = null!;
        bounds = default;
        var text = label.Text!;
        var widths = new double[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            widths[i] = line.Sum(item => Advance(item, scale))
                + Math.Max(0, line.Count - 1) * letterGap;
        }

        var width = widths.Max();
        var height = lines.Count * lineAdvance;
        if (!double.IsFinite(width) || !double.IsFinite(height)) return false;
        var (left, top) = AnchorOffset(style.TextAnchor, width, height);
        // Rotate the logical envelope clockwise around the anchor. Ink overhangs
        // and halo are separate from the collision envelope.
        var localBounds = new CollisionBounds(-(top + height), left, -top, left + width);
        var geometry = new TileGeometryContext(placement, label.Geometry.Extent);
        var anchor = projector.Project(new RenderInputPoint.TileLocal(label.Anchor, geometry));
        var padding = style.TextPadding;
        bounds = new CollisionBounds(
            anchor.X + localBounds.Left - padding, anchor.Y + localBounds.Top - padding,
            anchor.X + localBounds.Right + padding, anchor.Y + localBounds.Bottom + padding);
        bounds = ResizeCollisionBox(bounds, anchor, style.TextSize, style.CollisionTextSize, padding);
        if (style.AvoidEdges && !InsideTileEdges(bounds, viewport, geometry, projector)) return false;

        var glyphs = new List<PositionedGlyph>();
        var positioned = new List<CurvedGlyphLayout>();
        var drawMinX = localBounds.Left;
        var drawMinY = localBounds.Top;
        var drawMaxX = localBounds.Right;
        var drawMaxY = localBounds.Bottom;
        for (var i = 0; i < lines.Count; i++)
        {
            var columnCenter = top + (i + 0.5) * lineAdvance;
            var pen = left;
            foreach (var item in lines[i])
            {
                var upright = VerticalPointText.StaysUpright(item.CodePoint);
                var advance = Advance(item, scale);
                var halfAdvance = item.Glyph.Advance * scale / 2;
                // Bake both rotations into screen space. For upright glyphs the
                // quad's counter-rotation cancels the block rotation, but its
                // pivot and half-width correction still shift the baseline.
                // The reference 24-unit quad reduces to (-center-halfAdvance, pen-7).
                var x = upright ? -columnCenter - halfAdvance : -columnCenter + 17 * scale;
                var y = upright ? pen - 7 * scale : pen;
                var glyph = new PositionedGlyph(item.CodePoint, item.Glyph, x, y, i);
                glyphs.Add(glyph);
                positioned.Add(new CurvedGlyphLayout(glyph, x, y, upright ? 0 : 90));

                var inkLeft = item.Glyph.Left * scale;
                var inkTop = -item.Glyph.Top * scale;
                var inkRight = inkLeft + item.Glyph.Width * scale;
                var inkBottom = inkTop + item.Glyph.Height * scale;
                var ink = upright
                    ? new RectD(x + inkLeft, y + inkTop, x + inkRight, y + inkBottom)
                    : new RectD(x - inkBottom, y + inkLeft, x - inkTop, y + inkRight);
                AddRect(ink, ref drawMinX, ref drawMinY, ref drawMaxX, ref drawMaxY);
                pen += advance + letterGap;
            }
        }

        layout = new PointTextLayout(label.Identity, placement, groupId, text.ResolvedText, text.FontStack,
            glyphs, style.TextSize, 0, style.TextColor, style.TextHaloColor, style.TextOpacity, style.TextHaloWidth,
            style.TextHaloBlur, PointLabelOrderMode.Source, null, widths, lineAdvance,
            new CollisionBounds(drawMinX, drawMinY, drawMaxX, drawMaxY), curvedGlyphs: positioned);
        return true;

        static double Advance(GlyphItem item, double scale) =>
            (VerticalPointText.StaysUpright(item.CodePoint) ? 24 : item.Glyph.Advance) * scale;
    }

    private static double ComputeLineRotation(
        SymbolRotationAlignment alignment,
        double tangentDegreesScreen,
        double textRotate)
    {
        if (alignment == SymbolRotationAlignment.Viewport)
        {
            return textRotate;
        }

        var angle = tangentDegreesScreen + textRotate;
        if (!double.IsFinite(angle)) return double.NaN;
        angle %= 180.0;
        if (angle >= 90.0) angle -= 180.0;
        if (angle < -90.0) angle += 180.0;
        return angle;
    }

    private static double ApplyKeepUpright(
        double angle,
        bool keepUpright,
        SymbolRotationAlignment alignment)
    {
        if (!keepUpright || alignment == SymbolRotationAlignment.Viewport) return angle;
        var normalized = NormalizeAngle(angle);
        return normalized is >= 90.0 or < -90.0 ? angle + 180.0 : angle;
    }

    private static double NormalizeAngle(double angle)
    {
        var normalized = angle % 360.0;
        if (normalized < -180.0) normalized += 360.0;
        if (normalized >= 180.0) normalized -= 360.0;
        return normalized;
    }

    private static string? FormatGlyphRequest(PreparedTextData text, int codePoint)
    {
        var range = GlyphAssetManager.GenerateRange(codePoint);
        var request = text.GlyphRequests.FirstOrDefault(candidate =>
            string.Equals(candidate.Range, range, StringComparison.Ordinal));
        return request is null
            ? null
            : string.Join(",", request.FontStack) + "/" + request.Range;
    }

    private static bool InsideTileEdges(
        CollisionBounds bounds,
        ViewportSnapshot viewport,
        TileGeometryContext geometry,
        ScreenProjector projector)
    {
        foreach (var corner in new[]
        {
            new ScreenPoint(bounds.Left, bounds.Top),
            new ScreenPoint(bounds.Right, bounds.Top),
            new ScreenPoint(bounds.Right, bounds.Bottom),
            new ScreenPoint(bounds.Left, bounds.Bottom),
        })
        {
            var world = projector.Unproject(corner);
            var local = TileGrid.WorldToTileLocal(world, geometry);
            if (local.X < 0.0 || local.X > geometry.Extent || local.Y < 0.0 || local.Y > geometry.Extent)
            {
                return false;
            }
        }

        return true;
    }

    private static (double? SortKey, PointLabelOrderMode Mode, double? DrawOrder) ResolveOrder(
        FrameSymbolStyle style,
        double screenY)
    {
        var canOverlap = style.TextAllowOverlap
            || style.IconAllowOverlap
            || style.TextIgnorePlacement
            || style.IconIgnorePlacement;
        if (style.UseExpressionSortKey && style.SortKey is { } key && style.ZOrder != SymbolZOrder.ViewportY)
            return (key, PointLabelOrderMode.ExplicitSortKey, null);
        // Legacy constant sort keys do not reorder features.
        double? placementKey = style.ZOrder == SymbolZOrder.ViewportY ? -screenY : null;
        var drawByY = style.ZOrder != SymbolZOrder.Source && canOverlap;
        return (placementKey, drawByY ? PointLabelOrderMode.ViewportY : PointLabelOrderMode.Source,
            drawByY ? screenY : null);
    }

    private static SymbolPlacement EvaluatePlacement(CompiledLayer layer, double zoom)
    {
        var symbol = layer.Symbol ?? throw new InvalidOperationException("Symbol layer has no symbol model.");
        var result = symbol.Placement.Evaluate(new StyleEvaluationContext(zoom, null));
        return result.IsSuccess ? result.Value : SymbolPlacement.Point;
    }

    private static bool IsFeatureExpression<T>(StyleValue<T> value) =>
        SymbolFeatureValues.IsFeatureExpression(value);

    private static T EvaluateLayout<T>(StyleValue<T> value, SymbolFeatureValues values, double bucket, T shared) =>
        IsFeatureExpression(value) ? values.At(value, bucket, bucket) : shared;

    private static double? EvaluateCollisionSize(StyleValue<double> value, SymbolFeatureValues values, double bucket, double? shared) =>
        IsFeatureExpression(value) ? values.At(value, bucket, bucket + 1) : shared;

    private static IEnumerable<CandidatePair> ExpandPointVariants(
        CandidatePair? primary, PreparedLabelData label, FrameSymbolStyle? style,
        TilePlacement placement, ViewportSnapshot viewport, ScreenProjector projector)
    {
        static bool FiniteCoordinates(double a, double b, double c, double d) =>
            double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && double.IsFinite(d);

        if (primary is null) yield break;
        var symbol = label.Layer.Symbol!;
        if (primary.Text is not { } text || style is null || symbol.TextVariableAnchors.Count == 0)
        {
            yield return primary;
            yield break;
        }

        var source = text.Layout;
        var collisionSize = style.CollisionTextSize ?? style.TextSize;
        var layoutSize = collisionSize;
        var bounds = text.Candidate.CollisionBounds;
        var widthEm = (bounds.Right - bounds.Left - 2 * style.TextPadding) / collisionSize;
        var heightEm = (bounds.Bottom - bounds.Top - 2 * style.TextPadding) / collisionSize;
        var radial = Math.Max(0, symbol.TextRadialOffset);
        var width = source.LineWidths.Max();
        var height = source.LineAdvance * source.LineWidths.Count;
        var geometry = new TileGeometryContext(placement, label.Geometry.Extent);

        for (var variantId = 0; variantId < symbol.TextVariableAnchors.Count; variantId++)
        {
            var anchor = symbol.TextVariableAnchors[variantId];
            var (anchorX, anchorY) = AnchorOffset(anchor, 1, 1);
            var horizontal = 0.5 + anchorX;
            var vertical = 0.5 + anchorY;
            var diagonal = horizontal != 0 && vertical != 0;
            var distance = diagonal ? radial / Math.Sqrt(2) : radial;
            var offsetX = Math.Sign(horizontal) * distance;
            var offsetY = Math.Sign(vertical) * (distance - 7.0 / 24);
            var shiftXEm = horizontal * (widthEm + 2 * style.TextPadding / layoutSize) + offsetX;
            var shiftYEm = vertical * (heightEm + 2 * style.TextPadding / layoutSize) + offsetY;
            var dx = style.TextSize * shiftXEm;
            var dy = style.TextSize * shiftYEm;
            var left = bounds.Left + collisionSize * shiftXEm;
            var top = bounds.Top + collisionSize * shiftYEm;
            var right = bounds.Right + collisionSize * shiftXEm;
            var bottom = bounds.Bottom + collisionSize * shiftYEm;
            if (!FiniteCoordinates(shiftXEm, shiftYEm, dx, dy)
                || !FiniteCoordinates(left, top, right, bottom)) continue;
            var collisionBounds = new CollisionBounds(left, top, right, bottom);
            if (style.AvoidEdges && !InsideTileEdges(collisionBounds, viewport, geometry, projector)) continue;

            // Reuse the shaped lines and glyph assets. Only their baselines change;
            // line breaking and resource acquisition are independent of the anchor.
            var glyphs = new List<PositionedGlyph>(source.Glyphs.Count);
            var drawMinX = -width / 2 + dx;
            var drawMaxX = width / 2 + dx;
            var drawMinY = -height / 2 + dy;
            var drawMaxY = height / 2 + dy;
            var scale = style.TextSize / 24;
            var finiteGlyphs = true;
            foreach (var glyph in source.Glyphs)
            {
                var justifyShift = style.TextJustify == SymbolJustify.Auto
                    ? horizontal * (source.LineWidths[glyph.LineIndex] - width) : 0;
                var x = glyph.BaselineX + dx + justifyShift;
                var y = glyph.BaselineY + dy;
                if (!FiniteCoordinates(x, y, 0, 0))
                {
                    finiteGlyphs = false;
                    break;
                }
                glyphs.Add(new PositionedGlyph(glyph.CodePoint, glyph.Glyph, x, y, glyph.LineIndex, glyph.LogicalCell));
                drawMinX = Math.Min(drawMinX, x + glyph.Glyph.Left * scale);
                drawMaxX = Math.Max(drawMaxX, x + (glyph.Glyph.Left + glyph.Glyph.Width) * scale);
                drawMinY = Math.Min(drawMinY, y - glyph.Glyph.Top * scale);
                drawMaxY = Math.Max(drawMaxY, y + (glyph.Glyph.Height - glyph.Glyph.Top) * scale);
            }
            if (!finiteGlyphs || !FiniteCoordinates(drawMinX, drawMinY, drawMaxX, drawMaxY)) continue;
            var layout = new PointTextLayout(source.LabelIdentity, source.Placement, source.GroupId,
                source.Text, source.FontStack, glyphs, source.TextSizeLogical, source.RotationDegreesScreen,
                source.Color, source.HaloColor, source.Opacity, source.HaloWidth, source.HaloBlur,
                source.OrderMode, source.ViewportYDrawOrder, source.LineWidths, source.LineAdvance,
                new CollisionBounds(drawMinX, drawMinY, drawMaxX, drawMaxY));
            var candidate = text.Candidate with { VariantId = variantId, CollisionBounds = collisionBounds };
            var icon = primary.Icon is { } fixedIcon
                ? new PointIconCandidate(fixedIcon.Candidate with { VariantId = variantId }, fixedIcon.Layout, fixedIcon.Origin)
                : null;
            yield return new CandidatePair(new PointTextCandidate(candidate, layout, text.Origin), icon);
        }
    }

    private static CollisionBounds ResizeCollisionBox(CollisionBounds bounds, ScreenPoint anchor, double displaySize,
        double? collisionSize, double padding)
    {
        if (collisionSize is not { } size || size == displaySize || displaySize <= 0) return bounds;
        var scale = size / displaySize;
        return new(
            anchor.X + (bounds.Left + padding - anchor.X) * scale - padding,
            anchor.Y + (bounds.Top + padding - anchor.Y) * scale - padding,
            anchor.X + (bounds.Right - padding - anchor.X) * scale + padding,
            anchor.Y + (bounds.Bottom - padding - anchor.Y) * scale + padding);
    }

    private static T EvaluateSymbolPaint<T>(StyleValue<T> value, SymbolFeatureValues values, double zoom, double bucket,
        T shared, Func<T, T, double, T> interpolate)
    {
        if (value is not ExpressionStyleValue<T> || value.Class is ExpressionClass.Constant or ExpressionClass.Camera) return shared;
        var lower = values.At(value, bucket, bucket);
        if (value.Class == ExpressionClass.Data) return lower;
        var t = Math.Clamp(value.InterpolationFactor(zoom, bucket, bucket + 1), 0, 1);
        return double.IsFinite(t) ? interpolate(lower, values.At(value, bucket, bucket + 1), t) : lower;
    }

    private static double EvaluateSymbolSize(StyleValue<double> value, SymbolFeatureValues values, double zoom, double bucket, double shared)
    {
        if (!IsFeatureExpression(value)) return shared;
        if (value.Class == ExpressionClass.Data) return values.At(value, bucket, bucket);
        var stops = value.ZoomStops;
        var lower = 0;
        while (lower + 1 < stops.Count && stops[lower + 1] <= bucket) lower++;
        var upper = lower;
        while (upper + 1 < stops.Count && stops[upper] < bucket + 1) upper++;
        var lowerZoom = double.IsNegativeInfinity(stops[lower]) ? stops[lower + 1] - 1 : stops[lower];
        var a = values.At(value, bucket, lowerZoom);
        if (lower == upper) return a;
        var t = Math.Clamp(value.InterpolationFactor(zoom, lowerZoom, stops[upper]), 0, 1);
        return double.IsFinite(t) ? StyleValueInterpolation.Number(a, values.At(value, bucket, stops[upper]), t) : a;
    }

    private bool TryEvaluateFrameStyle(
        CompiledSymbolStyle symbol,
        double zoom,
        out FrameSymbolStyle style)
    {
        _testHooks?.BeforeFrameStyleEvaluation?.Invoke();
        var context = new StyleEvaluationContext(zoom, null);
        var bucket = Math.Floor(zoom);
        var bucketContext = new StyleEvaluationContext(bucket, null);
        bool TryLayout<T>(StyleValue<T> value, out T result) =>
            Try(value, IsCameraExpression(value) ? bucketContext : context, out result);
        if (!Try(symbol.Placement, context, out var placement)
            || !Try(symbol.Spacing, context, out var spacing)
            || !Try(symbol.AvoidEdges, context, out var avoidEdges)
            || !TryLayout(symbol.SortKey, out var sortKey)
            || !Try(symbol.ZOrder, context, out var zOrder)
            || !Try(symbol.TextSize, context, out var textSize)
            || !Try(symbol.TextMaxWidth, context, out var textMaxWidth)
            || !Try(symbol.TextLineHeight, context, out var textLineHeight)
            || !Try(symbol.TextLetterSpacing, context, out var textLetterSpacing)
            || !Try(symbol.TextJustify, context, out var textJustify)
            || !TryLayout(symbol.TextAnchor, out var textAnchor)
            || !Try(symbol.TextOffset, context, out var textOffset)
            || !Try(symbol.TextRotate, context, out var textRotate)
            || !Try(symbol.TextMaxAngle, context, out var textMaxAngle)
            || !Try(symbol.TextKeepUpright, context, out var textKeepUpright)
            || !TryLayout(symbol.TextPadding, out var textPadding)
            || !Try(symbol.TextRotationAlignment, context, out var textRotationAlignment)
            || !Try(symbol.TextAllowOverlap, context, out var textAllowOverlap)
            || !Try(symbol.TextIgnorePlacement, context, out var textIgnorePlacement)
            || !Try(symbol.TextOptional, context, out var textOptional)
            || !Try(symbol.IconSize, context, out var iconSize)
            || !TryLayout(symbol.IconRotate, out var iconRotate)
            || !Try(symbol.IconKeepUpright, context, out var iconKeepUpright)
            || !Try(symbol.IconAnchor, context, out var iconAnchor)
            || !Try(symbol.IconOffset, context, out var iconOffset)
            || !TryLayout(symbol.IconPadding, out var iconPadding)
            || !Try(symbol.IconRotationAlignment, context, out var iconRotationAlignment)
            || !Try(symbol.IconAllowOverlap, context, out var iconAllowOverlap)
            || !Try(symbol.IconIgnorePlacement, context, out var iconIgnorePlacement)
            || !Try(symbol.IconOptional, context, out var iconOptional)
            || !Try(symbol.TextColor, context, out var textColor)
            || !Try(symbol.TextOpacity, context, out var textOpacity)
            || !Try(symbol.TextHaloColor, context, out var textHaloColor)
            || !Try(symbol.TextHaloWidth, context, out var textHaloWidth)
            || !Try(symbol.TextHaloBlur, context, out var textHaloBlur)
            || !Try(symbol.IconOpacity, context, out var iconOpacity))
        {
            style = null!;
            return false;
        }

        double? CameraCollisionSize(StyleValue<double> value) => value is ExpressionStyleValue<double> && value.Class == ExpressionClass.Camera
            ? value.Evaluate(new(bucket + 1, null)).Value : null;
        var collisionTextSize = CameraCollisionSize(symbol.TextSize);
        var collisionIconSize = CameraCollisionSize(symbol.IconSize);
        style = new FrameSymbolStyle(
            placement, spacing, avoidEdges, sortKey, zOrder,
            Math.Min(textSize, collisionTextSize ?? textSize), textMaxWidth, textLineHeight, textLetterSpacing,
            textJustify, textAnchor, textOffset, textRotate, textMaxAngle, textKeepUpright, textPadding,
            textRotationAlignment, textAllowOverlap, textIgnorePlacement, textOptional,
            Math.Min(iconSize, collisionIconSize ?? iconSize), iconRotate, iconKeepUpright, iconAnchor, iconOffset, iconPadding, iconRotationAlignment,
            iconAllowOverlap, iconIgnorePlacement, iconOptional,
            textColor, textOpacity, textHaloColor, textHaloWidth, textHaloBlur, iconOpacity)
        { CollisionTextSize = collisionTextSize, CollisionIconSize = collisionIconSize,
            ShapingTextSize = collisionTextSize.HasValue ? symbol.TextSize.Evaluate(bucketContext).Value : null,
            CameraIconName = IsCameraExpression(symbol.IconImage) ? symbol.IconImage.Evaluate(bucketContext).Value : null,
            UseExpressionSortKey = symbol.SortKey is ExpressionStyleValue<double?> };
        return true;
    }

    private static bool Try<T>(StyleValue<T> value, StyleEvaluationContext context, out T result)
    {
        var evaluation = value.Evaluate(context);
        result = evaluation.Value;
        return evaluation.IsSuccess;
    }

    private static bool IsCameraExpression<T>(StyleValue<T> value) =>
        value is ExpressionStyleValue<T> && value.Class == ExpressionClass.Camera;

    private static List<List<GlyphItem>> WrapLines(
        IReadOnlyList<GlyphItem> values,
        double maxWidth,
        double scale,
        double letterGap)
    {
        var lines = new List<List<GlyphItem>>();
        var segment = new List<GlyphItem>();

        static IReadOnlyList<GlyphItem> TrimSpaces(IReadOnlyList<GlyphItem> source)
        {
            var first = 0;
            while (first < source.Count && source[first].IsSpace) first++;
            var last = source.Count - 1;
            while (last >= first && source[last].IsSpace) last--;
            return first > last
                ? Array.Empty<GlyphItem>()
                : source.Skip(first).Take(last - first + 1).ToArray();
        }

        void WrapSegment(IReadOnlyList<GlyphItem> source)
        {
            var trimmed = TrimSpaces(source);
            if (trimmed.Count == 0)
            {
                // Every explicit LF-delimited segment contributes one line,
                // including a segment containing only spaces.
                lines.Add(new List<GlyphItem>());
                return;
            }

            var current = new List<GlyphItem>();

            void Emit()
            {
                while (current.Count > 0 && current[^1].IsSpace) current.RemoveAt(current.Count - 1);
                lines.Add(current);
                current = new List<GlyphItem>();
            }

            foreach (var item in trimmed)
            {
                if (item.IsSpace && current.Count == 0) continue;

                // A space split can move a suffix which is itself too wide.
                // Keep applying the same scalar/break decision until the
                // suffix and the pending item are both in a valid line.
                while (maxWidth > 0.0 && current.Count > 0
                    && MeasureLine(current.Append(item).ToArray(), scale, letterGap) > maxWidth)
                {
                    var spaceIndex = current.FindLastIndex(static value => value.IsSpace);
                    if (spaceIndex >= 0)
                    {
                        var suffix = current.Skip(spaceIndex + 1).ToArray();
                        current.RemoveRange(spaceIndex, current.Count - spaceIndex);
                        Emit();
                        current.AddRange(suffix);
                    }
                    else
                    {
                        // No break opportunity: fold at a scalar boundary.
                        // A single scalar may exceed maxWidth by contract.
                        Emit();
                    }

                    if (item.IsSpace && current.Count == 0) break;
                }

                if (!item.IsSpace || current.Count > 0)
                {
                    current.Add(item);
                }
            }

            while (current.Count > 0 && current[^1].IsSpace) current.RemoveAt(current.Count - 1);
            if (current.Count > 0 || lines.Count == 0 || trimmed.Count > 0)
            {
                lines.Add(current);
            }
        }

        foreach (var value in values)
        {
            if (value.IsLineBreak)
            {
                WrapSegment(segment);
                segment.Clear();
            }
            else
            {
                segment.Add(value);
            }
        }

        WrapSegment(segment);
        if (lines.Count == 0) lines.Add(new List<GlyphItem>());
        return lines;
    }

    private static double MeasureLine(IReadOnlyList<GlyphItem> line, double scale, double letterGap)
    {
        var width = 0.0;
        for (var index = 0; index < line.Count; index++)
        {
            if (index > 0) width += letterGap;
            width += line[index].Glyph.Advance * scale;
        }

        return width;
    }

    private static double JustifyStart(SymbolJustify justify, SymbolAnchor anchor, double width)
    {
        if (justify == SymbolJustify.Auto)
        {
            justify = anchor switch
            {
                SymbolAnchor.Left or SymbolAnchor.TopLeft or SymbolAnchor.BottomLeft => SymbolJustify.Left,
                SymbolAnchor.Right or SymbolAnchor.TopRight or SymbolAnchor.BottomRight => SymbolJustify.Right,
                _ => SymbolJustify.Center,
            };
        }

        return justify switch
        {
            SymbolJustify.Left => 0.0,
            SymbolJustify.Right => -width,
            _ => -width / 2.0,
        };
    }

    private static (double X, double Y) AnchorOffset(SymbolAnchor anchor, double width, double height) => anchor switch
    {
        SymbolAnchor.Center => (-width / 2.0, -height / 2.0),
        SymbolAnchor.Top => (-width / 2.0, 0.0),
        SymbolAnchor.Bottom => (-width / 2.0, -height),
        SymbolAnchor.Left => (0.0, -height / 2.0),
        SymbolAnchor.Right => (-width, -height / 2.0),
        SymbolAnchor.TopLeft => (0.0, 0.0),
        SymbolAnchor.TopRight => (-width, 0.0),
        SymbolAnchor.BottomLeft => (0.0, -height),
        SymbolAnchor.BottomRight => (-width, -height),
        _ => (-width / 2.0, -height / 2.0),
    };

    internal static IconLocalBox ComputeIconLocalBox(
        SymbolAnchor anchor,
        IReadOnlyList<double> offset,
        double iconSize,
        double width,
        double height)
    {
        ArgumentNullException.ThrowIfNull(offset);
        if (offset.Count != 2
            || offset.Any(static value => !double.IsFinite(value))
            || !double.IsFinite(iconSize)
            || !double.IsFinite(width)
            || !double.IsFinite(height))
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        var (left, top) = AnchorOffset(anchor, width, height);
        left += offset[0] * iconSize;
        top += offset[1] * iconSize;
        return new IconLocalBox(left, top, left + width, top + height);
    }

    internal static IconLocalBox ComputeIconLocalBox(
        int anchor,
        IReadOnlyList<double> offset,
        double iconSize,
        double width,
        double height) =>
        ComputeIconLocalBox((SymbolAnchor)anchor, offset, iconSize, width, height);

    private static IEnumerable<PointD> BoxCorners(double left, double top, double right, double bottom)
    {
        yield return new PointD(left, top);
        yield return new PointD(right, top);
        yield return new PointD(right, bottom);
        yield return new PointD(left, bottom);
    }

    private static PointD Rotate(double x, double y, double cos, double sin) =>
        new(cos * x - sin * y, sin * x + cos * y);

    private static void AddRect(
        RectD rect,
        ref double minX,
        ref double minY,
        ref double maxX,
        ref double maxY)
    {
        minX = Math.Min(minX, rect.Left);
        minY = Math.Min(minY, rect.Top);
        maxX = Math.Max(maxX, rect.Right);
        maxY = Math.Max(maxY, rect.Bottom);
    }

    private static void AddPoint(
        PointD point,
        ref double minX,
        ref double minY,
        ref double maxX,
        ref double maxY)
    {
        minX = Math.Min(minX, point.X);
        minY = Math.Min(minY, point.Y);
        maxX = Math.Max(maxX, point.X);
        maxY = Math.Max(maxY, point.Y);
    }

    private sealed class LineTextShapeTemplate
    {
        internal LineTextShapeTemplate(
            string text,
            IReadOnlyList<string> fontStack,
            IReadOnlyList<PositionedGlyph> glyphs,
            IReadOnlyList<double> lineWidths,
            double lineAdvance,
            double drawMinX,
            double drawMinY,
            double drawMaxX,
            double drawMaxY,
            double logicalMinX,
            double logicalMinY,
            double logicalMaxX,
            double logicalMaxY,
            double logicalAnchorX,
            double logicalAnchorY,
            double offsetX,
            double offsetY,
            CollisionBounds unrotatedBounds,
            VerticalLineText.Shape? vertical)
        {
            Text = text ?? throw new ArgumentNullException(nameof(text));
            FontStack = Snapshot(fontStack);
            Glyphs = Snapshot(glyphs);
            LineWidths = Snapshot(lineWidths);
            if (!double.IsFinite(lineAdvance)
                || !double.IsFinite(drawMinX)
                || !double.IsFinite(drawMinY)
                || !double.IsFinite(drawMaxX)
                || !double.IsFinite(drawMaxY)
                || !double.IsFinite(logicalMinX)
                || !double.IsFinite(logicalMinY)
                || !double.IsFinite(logicalMaxX)
                || !double.IsFinite(logicalMaxY)
                || !double.IsFinite(logicalAnchorX)
                || !double.IsFinite(logicalAnchorY)
                || !double.IsFinite(offsetX)
                || !double.IsFinite(offsetY))
            {
                throw new ArgumentOutOfRangeException(nameof(lineAdvance));
            }

            LineAdvance = lineAdvance;
            DrawMinX = drawMinX;
            DrawMinY = drawMinY;
            DrawMaxX = drawMaxX;
            DrawMaxY = drawMaxY;
            LogicalMinX = logicalMinX;
            LogicalMinY = logicalMinY;
            LogicalMaxX = logicalMaxX;
            LogicalMaxY = logicalMaxY;
            LogicalAnchorX = logicalAnchorX;
            LogicalAnchorY = logicalAnchorY;
            OffsetX = offsetX;
            OffsetY = offsetY;
            UnrotatedBounds = unrotatedBounds;
            Vertical = vertical;
        }

        internal string Text { get; }
        internal IReadOnlyList<string> FontStack { get; }
        internal IReadOnlyList<PositionedGlyph> Glyphs { get; }
        internal IReadOnlyList<double> LineWidths { get; }
        internal double LineAdvance { get; }
        internal double DrawMinX { get; }
        internal double DrawMinY { get; }
        internal double DrawMaxX { get; }
        internal double DrawMaxY { get; }
        internal double LogicalMinX { get; }
        internal double LogicalMinY { get; }
        internal double LogicalMaxX { get; }
        internal double LogicalMaxY { get; }
        internal double LogicalAnchorX { get; }
        internal double LogicalAnchorY { get; }
        internal double OffsetX { get; }
        internal double OffsetY { get; }
        internal CollisionBounds UnrotatedBounds { get; }
        internal VerticalLineText.Shape? Vertical { get; }

        private static IReadOnlyList<T> Snapshot<T>(IReadOnlyList<T> values)
        {
            ArgumentNullException.ThrowIfNull(values);
            if (values.Any(static value => value is null))
            {
                throw new ArgumentException("Template collections must not contain null entries.", nameof(values));
            }

            return Array.AsReadOnly(values.ToArray());
        }
    }

    private sealed record LineIconShapeTemplate(
        string Name,
        SpritePixelRatio PixelRatio,
        SpriteImageSlice Slice,
        double WidthLogical,
        double HeightLogical);

    private sealed class LineRepeatCandidateBatch
    {
        internal LineRepeatCandidateBatch(
            PreparedSymbolTileData prepared,
            PreparedLabelData label,
            TilePlacement placement,
            MapPresentationOrigin origin,
            StableGroupOrderKey stableGroupOrderKey,
            double? sortKey)
        {
            Prepared = prepared;
            Label = label;
            Placement = placement;
            Origin = origin;
            StableGroupOrderKey = stableGroupOrderKey;
            SortKey = sortKey;
        }

        internal PreparedSymbolTileData Prepared { get; }
        internal PreparedLabelData Label { get; }
        internal TilePlacement Placement { get; }
        internal MapPresentationOrigin Origin { get; }
        internal StableGroupOrderKey StableGroupOrderKey { get; }
        internal double? SortKey { get; }
        internal List<LineRepeatCandidateEntry> Pairs { get; } = [];
        internal bool LabelOverflow { get; set; }
        internal bool ScanOverflow { get; set; }
        internal bool FrameOverflow { get; set; }
        internal int ScannedCount { get; set; }
        internal Func<TileAnchorRepeatIndex, LineRepeatCandidateBuildResult>? Rebuild { get; set; }

        internal void Add(LineRepeatCandidateEntry pair)
        {
            ArgumentNullException.ThrowIfNull(pair);
            Pairs.Add(pair);
        }
    }

    private sealed record LineRepeatCandidateEntry(
        CandidatePair Pair,
        LineRepeatPhaseDescriptor Descriptor);

    private sealed record LineRepeatCandidateBuildResult(
        LineRepeatCandidateBatch? Batch,
        bool PrerequisitesSettled);

    private sealed record IndexedLineRepeatEntry(
        int BatchIndex,
        LineRepeatCandidateEntry Entry,
        LineRepeatPhaseDescriptor Descriptor);

    private sealed record LineRepeatAttemptSnapshot(
        LineRepeatCandidateBatch[] Ordered,
        IndexedLineRepeatEntry[] Indexed,
        LineRepeatPhaseDescriptor[] Descriptors,
        ulong InputDigest,
        bool PrerequisitesSettled);

    private sealed record FrameSymbolStyle(
        SymbolPlacement Placement,
        double Spacing,
        bool AvoidEdges,
        double? SortKey,
        SymbolZOrder ZOrder,
        double TextSize,
        double TextMaxWidth,
        double TextLineHeight,
        double TextLetterSpacing,
        SymbolJustify TextJustify,
        SymbolAnchor TextAnchor,
        IReadOnlyList<double> TextOffset,
        double TextRotate,
        double TextMaxAngle,
        bool TextKeepUpright,
        double TextPadding,
        SymbolRotationAlignment TextRotationAlignment,
        bool TextAllowOverlap,
        bool TextIgnorePlacement,
        bool TextOptional,
        double IconSize,
        double IconRotate,
        bool IconKeepUpright,
        SymbolAnchor IconAnchor,
        IReadOnlyList<double> IconOffset,
        double IconPadding,
        SymbolRotationAlignment IconRotationAlignment,
        bool IconAllowOverlap,
        bool IconIgnorePlacement,
        bool IconOptional,
        StyleColor TextColor,
        double TextOpacity,
        StyleColor TextHaloColor,
        double TextHaloWidth,
        double TextHaloBlur,
        double IconOpacity)
    {
        internal double? CollisionTextSize { get; init; }
        internal double? CollisionIconSize { get; init; }
        internal double? ShapingTextSize { get; init; }
        internal string? CameraIconName { get; init; }
        internal bool UseExpressionSortKey { get; init; }
    }

    private sealed class GlyphItem
    {
        internal static GlyphItem LineBreak { get; } = new();

        private GlyphItem()
        {
            IsLineBreak = true;
        }

        internal GlyphItem(int codePoint, GlyphRecord glyph, bool isSpace)
        {
            CodePoint = codePoint;
            Glyph = glyph;
            IsSpace = isSpace;
        }

        internal int CodePoint { get; }
        internal GlyphRecord Glyph { get; } = null!;
        internal bool IsSpace { get; }
        internal bool IsLineBreak { get; }
    }

    private readonly record struct BaselineRecord(
        int CodePoint,
        GlyphRecord Glyph,
        double X,
        double Y,
        int LineIndex,
        GlyphLogicalCell LogicalCell);

    private readonly record struct RectD(double Left, double Top, double Right, double Bottom);
    private readonly record struct PointD(double X, double Y);
    private readonly record struct PreparedPlacementKey(PreparedSymbolTileData Prepared, TilePlacement Placement);
    private readonly record struct LineFrameSelection(
        ScreenPoint ScreenAnchor,
        double TangentDegreesScreen,
        double TotalLengthLogical,
        int SourcePartOrdinal,
        LineRepeatFramePlan RepeatPlan,
        LineLabelScreenPath Path,
        SymbolPlacement Placement,
        double DistanceLogical,
        IReadOnlyList<IReadOnlyList<TileLocalPoint>>? TileParts = null);

    private sealed record CandidatePair(PointTextCandidate? Text, PointIconCandidate? Icon);

    private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
    {
        internal static readonly ReferenceComparer<T> Instance = new();
        public bool Equals(T? x, T? y) => ReferenceEquals(x, y);
        public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
    }

    private static class GroupIdEncoder
    {
        internal static string Encode(PreparedLabelIdentity identity, TilePlacement placement)
            => Encode(identity, placement, 0);

        internal static string Encode(
            PreparedLabelIdentity identity,
            TilePlacement placement,
            int repeatOrdinal)
        {
            if (repeatOrdinal < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(repeatOrdinal));
            }

            var components = new[]
            {
                identity.SourceId,
                identity.Tile.Z.ToString(CultureInfo.InvariantCulture),
                identity.Tile.X.ToString(CultureInfo.InvariantCulture),
                identity.Tile.Y.ToString(CultureInfo.InvariantCulture),
                identity.ContentRevision.Value.ToString(CultureInfo.InvariantCulture),
                identity.StyleRevision.ToString(CultureInfo.InvariantCulture),
                identity.StyleLayerId,
                identity.DocumentLayerIndex.ToString(CultureInfo.InvariantCulture),
                identity.SourceLayer,
                identity.FeatureStableOrdinal.ToString(CultureInfo.InvariantCulture),
                identity.LabelInstanceOrdinal.ToString(CultureInfo.InvariantCulture),
                placement.Tile.Z.ToString(CultureInfo.InvariantCulture),
                placement.Tile.X.ToString(CultureInfo.InvariantCulture),
                placement.Tile.Y.ToString(CultureInfo.InvariantCulture),
                placement.Wrap.ToString(CultureInfo.InvariantCulture),
            };
            if (repeatOrdinal > 0)
            {
                components = components
                    .Append("repeat")
                    .Append(repeatOrdinal.ToString(CultureInfo.InvariantCulture))
                    .ToArray();
            }

            var builder = new StringBuilder();
            builder.Append(components.Length.ToString(CultureInfo.InvariantCulture)).Append(';');
            foreach (var component in components)
            {
                var value = component ?? string.Empty;
                builder.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture))
                    .Append(':')
                    .Append(value);
            }

            return builder.ToString();
        }
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or AppDomainUnloadedException;
}
