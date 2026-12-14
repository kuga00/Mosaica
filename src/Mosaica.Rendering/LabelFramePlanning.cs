using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering;

/// <summary>
/// Internal bridge used by UI adapters to observe a hosting-owned session
/// without exposing the hosting implementation or its coordinator ownership.
/// The bridge deliberately transports coordinator/runtime values as objects;
/// concrete hosts may inspect them only through their existing friend-bound
/// backend types.
/// </summary>
internal interface IMapSessionDiagnosticsBridge
{
    MapSessionPresentationSnapshot PresentationSnapshot { get; }
    object? CurrentHandleObject { get; }
    object? CoordinatorObject { get; }
    object? RuntimeObject { get; }
    IReadOnlyList<TilePlacement> Placements { get; }
    void SetSource(IMvtTileSource? source, bool refresh);
    void SetCamera(CameraState camera, bool refreshCoverage);
    bool IsRunning { get; }
    bool IsDisposed { get; }
    long Generation { get; }
    long SubmissionRevision { get; }
    IReadOnlyList<Task> ShutdownTasks { get; }
    void SetCoordinatorOptions(TileLoadCoordinatorOptions? options);
    void SetRuntimeFactory(Func<StyleRuntimeBinding, Action, object>? factory);
    void SetFrameObserver(Action<IReadOnlyList<MapSessionFrameObservation>>? observer);
}

internal enum MapPresentationOrigin
{
    StableFallback = 0,
    Target = 1,
}

internal readonly record struct MapPresentationPlacement(
    TilePlacement Placement,
    MapPresentationOrigin Origin);

internal readonly record struct CompositeSourceIdentity
{
    internal CompositeSourceIdentity(Guid bindingId, string sourceId)
    {
        if (bindingId == Guid.Empty) throw new ArgumentException("A binding identity is required.", nameof(bindingId));
        if (string.IsNullOrWhiteSpace(sourceId)) throw new ArgumentException("A source id is required.", nameof(sourceId));
        BindingId = bindingId;
        SourceId = sourceId;
    }

    internal Guid BindingId { get; }
    internal string SourceId { get; }
}

internal readonly record struct CompositePreparedTileKey(
    CompositeSourceIdentity Source,
    PreparedTileKey Prepared);

internal readonly record struct CompositeLabelIdentity
{
    internal CompositeLabelIdentity(
        CompositeSourceIdentity source,
        PreparedLabelIdentity prepared)
    {
        if (!string.Equals(source.SourceId, prepared.SourceId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Composite and prepared source ids must match ordinally.",
                nameof(prepared));
        }
        Source = source;
        Prepared = prepared;
    }

    internal CompositeSourceIdentity Source { get; }
    internal PreparedLabelIdentity Prepared { get; }
}

internal readonly record struct SourceLayerFrameItem<TPrepared>(
    CompositePreparedTileKey Key,
    int DocumentLayerIndex,
    TilePlacement Placement,
    PreparedTileLease<TPrepared> Lease,
    MapPresentationOrigin Origin = MapPresentationOrigin.Target)
    where TPrepared : IPreparedTile;

internal sealed class MapSessionPresentationSnapshot
{
    internal MapSessionPresentationSnapshot(
        long generation,
        long submissionRevision,
        long presentationRevision,
        object? submittedHandleObject,
        object? coordinatorObject,
        object? runtimeObject,
        IReadOnlyList<TilePlacement> targetPlacements,
        IReadOnlyList<MapPresentationPlacement> drawablePlacements)
    {
        Generation = generation;
        SubmissionRevision = submissionRevision;
        PresentationRevision = presentationRevision;
        SubmittedHandleObject = submittedHandleObject;
        CoordinatorObject = coordinatorObject;
        RuntimeObject = runtimeObject;
        TargetPlacements = Array.AsReadOnly(targetPlacements.ToArray());
        DrawablePlacements = Array.AsReadOnly(drawablePlacements.ToArray());
    }

    internal long Generation { get; }
    internal long SubmissionRevision { get; }
    internal long PresentationRevision { get; }
    internal object? SubmittedHandleObject { get; }
    internal object? CoordinatorObject { get; }
    internal object? RuntimeObject { get; }
    internal IReadOnlyList<TilePlacement> TargetPlacements { get; }
    internal IReadOnlyList<MapPresentationPlacement> DrawablePlacements { get; }
}

/// <summary>Backend-neutral frame observation for a UI diagnostic reducer.</summary>
internal readonly record struct MapSessionFrameObservation(
    TilePlacement Placement,
    TileLoadOutcome Outcome,
    bool Included);

/// <summary>One canonical tile lease and one visible world-copy placement.</summary>
internal readonly record struct LabelFrameItem<TPrepared>
    where TPrepared : IPreparedTile
{
    public LabelFrameItem(TilePlacement Placement, PreparedTileLease<TPrepared> Lease)
    {
        this.Placement = Placement;
        this.Lease = Lease;
        Origin = MapPresentationOrigin.Target;
    }

    internal LabelFrameItem(
        TilePlacement Placement,
        PreparedTileLease<TPrepared> Lease,
        MapPresentationOrigin origin,
        int? sourceMaxZoom = null)
        : this(Placement, Lease, origin, null, pointOnly: false, sourceMaxZoom)
    {
    }

    internal LabelFrameItem(
        TilePlacement Placement,
        PreparedTileLease<TPrepared> Lease,
        MapPresentationOrigin origin,
        CompositeSourceIdentity? compositeSource,
        bool pointOnly,
        int? sourceMaxZoom = null)
        : this(Placement, Lease)
    {
        Origin = origin;
        CompositeSource = compositeSource;
        PointOnly = pointOnly;
        SourceMaxZoom = sourceMaxZoom;
    }

    public TilePlacement Placement { get; }
    public PreparedTileLease<TPrepared> Lease { get; }
    internal MapPresentationOrigin Origin { get; }
    internal CompositeSourceIdentity? CompositeSource { get; }
    internal bool PointOnly { get; }
    internal int? SourceMaxZoom { get; }

    public void Deconstruct(
        out TilePlacement Placement,
        out PreparedTileLease<TPrepared> Lease)
    {
        Placement = this.Placement;
        Lease = this.Lease;
    }
}

/// <summary>Builds one backend-neutral label plan for a visible frame.</summary>
internal interface ILabelFramePlanner<TPrepared>
    where TPrepared : IPreparedTile
{
    ResolvedLabelFramePlan<TPrepared> PrepareFrame(
        IReadOnlyList<LabelFrameItem<TPrepared>> items,
        ViewportSnapshot viewport,
        CancellationToken cancellationToken);
}

/// <summary>Consumes a resolved backend-neutral label plan.</summary>
internal interface ILabelRenderer<TPrepared, TFrame>
    where TPrepared : IPreparedTile
    where TFrame : IRenderFrame
{
    void DrawLabels(TFrame frame, ResolvedLabelFramePlan<TPrepared> plan);
}

/// <summary>An immutable draw payload for one resolved label.</summary>
internal sealed class LabelPlacementResult
{
    internal LabelPlacementResult(
        string groupId,
        ScreenPoint screenPosition,
        double textSizeLogical,
        double rotationDegreesScreen,
        Mosaica.Style.StyleColor color,
        Mosaica.Style.StyleColor haloColor,
        double opacity,
        double haloWidth,
        double haloBlur,
        IReadOnlyList<LabelGlyphDrawCommand> glyphs,
        LabelIconDrawCommand? icon = null,
        IReadOnlyList<LabelTraceId>? diagnosticLabels = null,
        LineRepeatDisplayIdentity? lineRepeatDisplayIdentity = null,
        IReadOnlyList<double>? glyphRotations = null)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            throw new ArgumentException("GroupId must not be empty.", nameof(groupId));
        }

        RequireFinite(textSizeLogical, nameof(textSizeLogical));
        RequireFinite(rotationDegreesScreen, nameof(rotationDegreesScreen));
        RequireFinite(opacity, nameof(opacity));
        RequireFinite(haloWidth, nameof(haloWidth));
        RequireFinite(haloBlur, nameof(haloBlur));
        ArgumentNullException.ThrowIfNull(glyphs);
        var snapshot = glyphs.ToArray();
        if (snapshot.Any(static glyph => glyph is null))
        {
            throw new ArgumentException("Glyphs must not contain null entries.", nameof(glyphs));
        }

        GroupId = groupId;
        ScreenPosition = screenPosition;
        TextSizeLogical = textSizeLogical;
        RotationDegreesScreen = rotationDegreesScreen;
        Color = color;
        HaloColor = haloColor;
        Opacity = opacity;
        HaloWidth = haloWidth;
        HaloBlur = haloBlur;
        Glyphs = Array.AsReadOnly(snapshot);
        Icon = icon;
        DiagnosticLabels = diagnosticLabels is null
            ? Array.Empty<LabelTraceId>()
            : Array.AsReadOnly(diagnosticLabels.ToArray());
        LineRepeatDisplayIdentity = lineRepeatDisplayIdentity;
        GlyphRotations = glyphRotations is null
            ? Array.Empty<double>()
            : Array.AsReadOnly(glyphRotations.ToArray());
        if (GlyphRotations.Count != 0 && GlyphRotations.Count != Glyphs.Count)
        {
            throw new ArgumentException("Glyph rotations must align with glyph commands.", nameof(glyphRotations));
        }
        IsCurved = GlyphRotations.Count != 0;
    }

    public string GroupId { get; }
    public ScreenPoint ScreenPosition { get; }
    public double TextSizeLogical { get; }
    public double RotationDegreesScreen { get; }
    public Mosaica.Style.StyleColor Color { get; }
    public Mosaica.Style.StyleColor HaloColor { get; }
    public double Opacity { get; }
    public double HaloWidth { get; }
    public double HaloBlur { get; }
    public IReadOnlyList<LabelGlyphDrawCommand> Glyphs { get; }

    /// <summary>Internal raster icon payload; null for glyph-only labels.</summary>
    internal LabelIconDrawCommand? Icon { get; }

    /// <summary>
    /// Rendering-owned identities for this joined placement.  This remains
    /// internal so the public label payload is unchanged; Skia uses the role
    /// value to attach D9 events to the exact text/icon trace that was drawn.
    /// </summary>
    internal IReadOnlyList<LabelTraceId> DiagnosticLabels { get; }

    /// <summary>
    /// The exact registered, frame-local, or provisional-stale repeat identity
    /// selected for this placement. Null for labels outside the line-repeat path.
    /// </summary>
    internal LineRepeatDisplayIdentity? LineRepeatDisplayIdentity { get; }
    internal IReadOnlyList<double> GlyphRotations { get; }
    internal bool IsCurved { get; }

    private static void RequireFinite(double value, string name)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(name, "Value must be finite.");
        }
    }
}

/// <summary>An immutable draw payload for one glyph.</summary>
internal sealed class LabelGlyphDrawCommand
{
    internal LocalGlyphFace? LocalFace { get; init; }
    internal LabelGlyphDrawCommand(
        int codePoint,
        ReadOnlyMemory<byte> bitmap,
        int bitmapWidth,
        int bitmapHeight,
        uint width,
        uint height,
        int left,
        int top,
        uint advance,
        double baselineX,
        double baselineY,
        int lineIndex)
    {
        if (codePoint < 0 || codePoint > 0x10FFFF
            || codePoint is >= 0xD800 and <= 0xDFFF)
        {
            throw new ArgumentOutOfRangeException(nameof(codePoint));
        }

        if (bitmapWidth < 0 || bitmapHeight < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bitmapWidth));
        }

        if (!double.IsFinite(baselineX) || !double.IsFinite(baselineY))
        {
            throw new ArgumentOutOfRangeException(nameof(baselineX));
        }

        if (lineIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lineIndex));
        }

        CodePoint = codePoint;
        Bitmap = bitmap;
        BitmapWidth = bitmapWidth;
        BitmapHeight = bitmapHeight;
        Width = width;
        Height = height;
        Left = left;
        Top = top;
        Advance = advance;
        BaselineX = baselineX;
        BaselineY = baselineY;
        LineIndex = lineIndex;
    }

    public int CodePoint { get; }
    public ReadOnlyMemory<byte> Bitmap { get; }
    public int BitmapWidth { get; }
    public int BitmapHeight { get; }
    public uint Width { get; }
    public uint Height { get; }
    public int Left { get; }
    public int Top { get; }
    public uint Advance { get; }
    public double BaselineX { get; }
    public double BaselineY { get; }
    public int LineIndex { get; }
}

/// <summary>
/// An immutable frame result. Disposal releases only the draw pins; the value
/// snapshot remains readable for consumers that finish synchronously.
/// </summary>
/// <remarks>
/// The caller owns this frame plan and must invoke <see cref="Dispose"/> from a
/// <c>finally</c> block after drawing, including when drawing or submission fails.
/// </remarks>
internal sealed class ResolvedLabelFramePlan<TPrepared> : IDisposable
    where TPrepared : IPreparedTile
{
    private readonly LeaseDrawPin<TPrepared>[] _pins;
    private readonly IDisposable? _additionalLifetime;
    private int _disposed;
    private int _releasedPinsForTesting;

    internal ResolvedLabelFramePlan(
        IReadOnlyList<LabelPlacementResult> placements,
        IReadOnlyList<LeaseDrawPin<TPrepared>> pins,
        IDisposable? additionalLifetime = null,
        LinePhaseAttemptResult linePhaseAttempt = default)
    {
        ArgumentNullException.ThrowIfNull(placements);
        ArgumentNullException.ThrowIfNull(pins);
        var placementSnapshot = placements.ToArray();
        if (placementSnapshot.Any(static placement => placement is null))
        {
            throw new ArgumentException("Placements must not contain null entries.", nameof(placements));
        }

        _pins = pins.ToArray();
        if (_pins.Any(static pin => pin is null))
        {
            throw new ArgumentException("Pins must not contain null entries.", nameof(pins));
        }

        Placements = Array.AsReadOnly(placementSnapshot);
        _additionalLifetime = additionalLifetime;
        LinePhaseAttempt = linePhaseAttempt;
    }

    public IReadOnlyList<LabelPlacementResult> Placements { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    internal int PinCountForTesting => _pins.Length;
    internal int ReleasedPinCountForTesting => Volatile.Read(ref _releasedPinsForTesting);
    internal LinePhaseAttemptResult LinePhaseAttempt { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ExceptionDispatchInfo? firstFailure = null;
        try
        {
            _additionalLifetime?.Dispose();
        }
        catch (Exception exception) when (!IsProcessFatal(exception))
        {
            firstFailure = ExceptionDispatchInfo.Capture(exception);
            TryWriteCleanupDiagnostic(exception, "Label frame phase permit disposal failed");
        }

        for (var index = _pins.Length - 1; index >= 0; index--)
        {
            try
            {
                _pins[index].Dispose();
                Interlocked.Increment(ref _releasedPinsForTesting);
            }
            catch (Exception exception) when (!IsProcessFatal(exception))
            {
                firstFailure ??= ExceptionDispatchInfo.Capture(exception);
                TryWriteCleanupDiagnostic(exception, "Label frame pin disposal failed");
            }
        }

        firstFailure?.Throw();
    }

    private static void TryWriteCleanupDiagnostic(Exception exception, string prefix)
    {
        try
        {
            // Keep exception formatting inside the guarded region.  A custom
            // Exception.ToString override is user code and may itself throw.
            Debug.WriteLine($"{prefix}: {exception}");
        }
        catch (Exception)
        {
            // Debug/Trace listeners are external code.  Listener failures
            // must not interrupt cleanup or replace the primary exception.
        }
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or BadImageFormatException;
}

/// <summary>Internal seams used to exercise synchronous rollback boundaries.</summary>
internal sealed class LabelFramePlannerTestHooks
{
    internal Action<int>? AfterPinAcquired { get; init; }
    internal Action? BeforeCandidatePlanner { get; init; }
    internal Action? BeforeResolver { get; init; }
    internal Action<int>? BeforeCommand { get; init; }
    internal Func<IReadOnlyList<VisiblePreparedSymbolTile>, ViewportSnapshot, PointLabelFrameResult>? CandidateFrameFactory { get; set; }
    internal Func<IReadOnlyList<FrameLabelCandidate>, LabelCollisionIndex, IReadOnlyList<ResolvedLabelPlacement>>? Resolver { get; set; }
}

// Per runtime, retain only the last successfully resolved frame, not attempted variants.
// UI presentation may still discard the frame after placement.
internal sealed class VariableAnchorHistory
{
    private readonly object _gate = new();
    private long _next;
    private (long Generation, long Submission, long Presentation, long Sequence) _latest;
    private IReadOnlyDictionary<string, SymbolAnchor>? _positions;

    internal (long, long, long, long) Begin(HostingFrameId? frame) =>
        (frame?.Generation ?? 0, frame?.SubmissionRevision ?? 0, frame?.PresentationRevision ?? 0,
            Interlocked.Increment(ref _next));

    internal IReadOnlyDictionary<string, SymbolAnchor>? Snapshot()
    {
        lock (_gate) return _positions;
    }

    internal void Commit((long, long, long, long) version, IReadOnlyList<ResolvedLabelPlacement> winners)
    {
        Dictionary<string, SymbolAnchor>? next = null;
        foreach (var winner in winners)
            if (winner.Candidate.VariableAnchor is { } anchor)
                (next ??= new(StringComparer.Ordinal))[winner.Candidate.GroupId] = anchor;
        lock (_gate)
        {
            if (version.CompareTo(_latest) <= 0) return;
            _positions = next;
            _latest = version;
        }
    }
}

/// <summary>Builds a frame plan from prepared symbol data without backend dependencies.</summary>
internal sealed class PointTextLabelFramePlanner<TPrepared> : ILabelFramePlanner<TPrepared>
    where TPrepared : IPreparedTile
{
    private readonly PointLabelCandidatePlanner _candidatePlanner;
    private readonly Func<TPrepared, PreparedSymbolTileData?> _preparedSymbols;
    private readonly LabelFramePlannerTestHooks? _testHooks;

    internal PointTextLabelFramePlanner(
        PointLabelCandidatePlanner candidatePlanner,
        Func<TPrepared, PreparedSymbolTileData?> preparedSymbols,
        LabelFramePlannerTestHooks? testHooks = null)
    {
        _candidatePlanner = candidatePlanner ?? throw new ArgumentNullException(nameof(candidatePlanner));
        _preparedSymbols = preparedSymbols ?? throw new ArgumentNullException(nameof(preparedSymbols));
        _testHooks = testHooks;
    }

    public ResolvedLabelFramePlan<TPrepared> PrepareFrame(
        IReadOnlyList<LabelFrameItem<TPrepared>> items,
        ViewportSnapshot viewport,
        CancellationToken cancellationToken)
    {
        if (!_candidatePlanner.Runtime.TryAcquireFrameBuildPermit(out var permit) || permit is null)
        {
            throw new ObjectDisposedException(nameof(SymbolPreparationRuntime));
        }

        using (permit)
        using (_candidatePlanner.Runtime.EnterFrameBuildPermit(permit))
        {
            return PrepareFrameCore(items, viewport, cancellationToken, permit, null, null);
        }
    }

    internal ResolvedLabelFramePlan<TPrepared> PrepareFrame(
        IReadOnlyList<LabelFrameItem<TPrepared>> items,
        ViewportSnapshot viewport,
        FrameBuildPermit permit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(permit);
        if (!_candidatePlanner.Runtime.ValidateFrameBuildPermit(permit))
        {
            throw new ObjectDisposedException(nameof(FrameBuildPermit));
        }

        using var scope = _candidatePlanner.Runtime.EnterFrameBuildPermit(permit);
        return PrepareFrameCore(items, viewport, cancellationToken, permit, null, null);
    }

    internal ResolvedLabelFramePlan<TPrepared> PrepareFrame(
        IReadOnlyList<LabelFrameItem<TPrepared>> items,
        ViewportSnapshot viewport,
        HostingFrameId hostingFrame,
        FrameBuildPermit permit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(permit);
        if (!_candidatePlanner.Runtime.ValidateFrameBuildPermit(permit))
        {
            throw new ObjectDisposedException(nameof(FrameBuildPermit));
        }

        using var scope = _candidatePlanner.Runtime.EnterFrameBuildPermit(permit);
        return PrepareFrameCore(items, viewport, cancellationToken, permit, hostingFrame, null);
    }

    internal ResolvedLabelFramePlan<TPrepared> PrepareFrame(
        IReadOnlyList<LabelFrameItem<TPrepared>> items,
        ViewportSnapshot viewport,
        LabelPathPresentationLease? presentationLease,
        FrameBuildPermit permit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(permit);
        if (!_candidatePlanner.Runtime.ValidateFrameBuildPermit(permit))
        {
            throw new ObjectDisposedException(nameof(FrameBuildPermit));
        }

        using var scope = _candidatePlanner.Runtime.EnterFrameBuildPermit(permit);
        return PrepareFrameCore(
            items,
            viewport,
            cancellationToken,
            permit,
            presentationLease?.Identity,
            presentationLease);
    }

    internal ResolvedLabelFramePlan<TPrepared> PrepareFrameWithAssetReadiness(
        IReadOnlyList<LabelFrameItem<TPrepared>> items,
        ViewportSnapshot viewport,
        HostingFrameId hostingFrame,
        LabelPathPresentationLease? presentationLease,
        FrameBuildPermit permit,
        CancellationToken cancellationToken,
        Func<FrameAssetDemandReadiness, IDisposable?> afterAssetsPrepared)
    {
        if (!_candidatePlanner.Runtime.ValidateFrameBuildPermit(permit)) throw new ObjectDisposedException(nameof(FrameBuildPermit));
        using var scope = _candidatePlanner.Runtime.EnterFrameBuildPermit(permit);
        return PrepareFrameCore(items, viewport, cancellationToken, permit, hostingFrame, presentationLease, afterAssetsPrepared);
    }

    private ResolvedLabelFramePlan<TPrepared> PrepareFrameCore(
        IReadOnlyList<LabelFrameItem<TPrepared>> items,
        ViewportSnapshot viewport,
        CancellationToken cancellationToken,
        FrameBuildPermit? permit,
        HostingFrameId? hostingFrame,
        LabelPathPresentationLease? presentationLease,
        Func<FrameAssetDemandReadiness, IDisposable?>? afterAssetsPrepared = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(viewport);

        var anchors = _candidatePlanner.Runtime.AnchorHistory;
        var version = anchors.Begin(hostingFrame);
        var itemSnapshot = items.ToArray();
        var distinctLeases = new List<PreparedTileLease<TPrepared>>();
        var seenLeases = new HashSet<PreparedTileLease<TPrepared>>(ReferenceComparer<PreparedTileLease<TPrepared>>.Instance);
        var seenPlacements = new HashSet<ItemPlacementKey>();
        foreach (var item in itemSnapshot)
        {
            if (item.Lease is null)
            {
                throw new ArgumentException("Each frame item must have a lease.", nameof(items));
            }

            if (item.Placement.Tile != item.Lease.Key.Tile)
            {
                throw new ArgumentException(
                    "Placement.Tile must equal Lease.Key.Tile before pin acquisition.",
                    nameof(items));
            }

            if (!seenPlacements.Add(new ItemPlacementKey(item.Lease, item.Placement)))
            {
                throw new ArgumentException(
                    "The same lease/placement pair was supplied twice.",
                    nameof(items));
            }

            if (seenLeases.Add(item.Lease))
            {
                distinctLeases.Add(item.Lease);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (itemSnapshot.Length == 0)
        {
            using var assetScope = afterAssetsPrepared?.Invoke(new FrameAssetDemandReadiness(true, true, NotificationSettled: true));
            return new ResolvedLabelFramePlan<TPrepared>(
                Array.Empty<LabelPlacementResult>(),
                Array.Empty<LeaseDrawPin<TPrepared>>());
        }

        var pins = new List<LeaseDrawPin<TPrepared>>(distinctLeases.Count);
        PointLabelFrameResult? frameResult = null;
        try
        {
            var pinByLease = new Dictionary<PreparedTileLease<TPrepared>, LeaseDrawPin<TPrepared>>(
                ReferenceComparer<PreparedTileLease<TPrepared>>.Instance);
            foreach (var lease in distinctLeases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pin = lease.AcquireDrawPin();
                pins.Add(pin);
                pinByLease.Add(lease, pin);
                _testHooks?.AfterPinAcquired?.Invoke(pins.Count);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var preparedByLease = new Dictionary<PreparedTileLease<TPrepared>, PreparedSymbolTileData?>(
                ReferenceComparer<PreparedTileLease<TPrepared>>.Instance);
            foreach (var lease in distinctLeases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                preparedByLease.Add(lease, _preparedSymbols(pinByLease[lease].Raw));
            }

            var visible = new List<VisiblePreparedSymbolTile>(itemSnapshot.Length);
            foreach (var item in itemSnapshot)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (preparedByLease[item.Lease] is { } prepared)
                {
                    visible.Add(new VisiblePreparedSymbolTile(
                        prepared,
                        item.Placement,
                        item.Origin,
                        item.CompositeSource,
                        item.PointOnly,
                        item.SourceMaxZoom));
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (visible.Count == 0)
            {
                using var assetScope = afterAssetsPrepared?.Invoke(new FrameAssetDemandReadiness(true, true, NotificationSettled: true));
                // The plan still owns all acquired pins, but neither frame
                // stage has work to perform for an all-null extraction.
                return new ResolvedLabelFramePlan<TPrepared>(
                    Array.Empty<LabelPlacementResult>(),
                    pins);
            }

            _testHooks?.BeforeCandidatePlanner?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            var frame = frameResult = afterAssetsPrepared is not null
                ? _candidatePlanner.PrepareFrameWithAssetReadiness(visible, viewport, hostingFrame, presentationLease,
                    permit!, afterAssetsPrepared)
                : _testHooks?.CandidateFrameFactory?.Invoke(visible, viewport)
                ?? (permit is null
                    ? presentationLease is not null
                        ? _candidatePlanner.PrepareFrame(visible, viewport, presentationLease)
                        : hostingFrame is { } hosted
                        ? _candidatePlanner.PrepareFrame(visible, viewport, hosted)
                        : _candidatePlanner.PrepareFrame(visible, viewport)
                    : presentationLease is not null
                        ? _candidatePlanner.PrepareFrame(visible, viewport, presentationLease, permit)
                        : hostingFrame is { } hostedWithPermit
                        ? _candidatePlanner.PrepareFrame(visible, viewport, hostedWithPermit, permit)
                        : _candidatePlanner.PrepareFrame(visible, viewport, permit));

            cancellationToken.ThrowIfCancellationRequested();
            _testHooks?.BeforeResolver?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            var candidates = frame.Candidates;
            var iconCandidates = frame.IconCandidates;
            var allFrameCandidates = candidates
                .Select(static candidate => candidate.FrameCandidate)
                .Concat(iconCandidates.Select(static candidate => candidate.FrameCandidate))
                .ToArray();
            var labelCollector = _candidatePlanner.Runtime.LabelPathCollector;
            var diagnosticsEnabled = (presentationLease is not null || hostingFrame is not null)
                && labelCollector is not null;
            Dictionary<WinnerKey, LabelTraceId>? candidateTraces = diagnosticsEnabled
                ? new Dictionary<WinnerKey, LabelTraceId>()
                : null;
            if (candidateTraces is not null)
            {
                foreach (var candidate in candidates)
                {
                    candidateTraces[WinnerKey.Create(candidate.FrameCandidate)] = new LabelTraceId(
                        candidate.Layout.LabelIdentity,
                        candidate.Layout.Placement,
                        candidate.Origin,
                        LabelRole.Text,
                        candidate.FrameCandidate.CompositeIdentity);
                }

                foreach (var candidate in iconCandidates)
                {
                    candidateTraces[WinnerKey.Create(candidate.FrameCandidate)] = new LabelTraceId(
                        candidate.Layout.LabelIdentity,
                        candidate.Layout.Placement,
                        candidate.Origin,
                        LabelRole.Icon,
                        candidate.FrameCandidate.CompositeIdentity);
                }
            }

            var collisionIndex = new LabelCollisionIndex(trackOwners: diagnosticsEnabled);
            var resolved = _testHooks?.Resolver?.Invoke(
                    allFrameCandidates,
                    collisionIndex)
                ?? LabelCandidateResolver.Resolve(
                    allFrameCandidates,
                    collisionIndex,
                    diagnosticsEnabled
                        ? observation => RecordFrame(
                            presentationLease,
                            hostingFrame,
                            observation.Placeable
                                ? LabelDiagnosticOutcome.Reached
                                : LabelDiagnosticOutcome.Rejected,
                            observation.Placeable
                                ? LabelDiagnosticReason.None
                                : LabelDiagnosticReason.CollisionBlocked,
                            count: observation.OccupiedCount,
                            groupId: observation.GroupId,
                            label: candidateTraces is not null && candidateTraces.TryGetValue(
                                new WinnerKey(observation.GroupId, observation.VariantId, observation.Role),
                                out var candidateTrace)
                                ? candidateTrace
                                : null,
                            blockingLabel: observation.BlockingCandidate is { } blocking
                                && candidateTraces is not null
                                && candidateTraces.TryGetValue(
                                    new WinnerKey(blocking.GroupId, blocking.VariantId, blocking.Role),
                                    out var blockingTrace)
                                ? blockingTrace
                                : null,
                            detail: $"variant={observation.VariantId};role={observation.Role};optional={observation.Optional};allow={observation.AllowOverlap};ignore={observation.IgnorePlacement}")
                        : null,
                    _candidatePlanner.Runtime.FrameDiagnostics, anchors.Snapshot());

            if (diagnosticsEnabled)
            {
                RecordFrame(
                    presentationLease,
                    hostingFrame,
                    LabelDiagnosticOutcome.Completed,
                    LabelDiagnosticReason.CompleteVariant,
                    count: resolved.Count,
                    detail: "collision resolver completed");
            }

            var byKey = new Dictionary<WinnerKey, CandidatePayload>();
            foreach (var candidate in candidates)
            {
                var key = WinnerKey.Create(candidate.FrameCandidate);
                if (!byKey.TryAdd(
                        key,
                        CandidatePayload.ForText(
                            candidate,
                            candidateTraces is not null
                                && candidateTraces.TryGetValue(key, out var textTrace)
                                ? textTrace
                                : null)))
                {
                    throw new InvalidOperationException(
                        "Duplicate (GroupId, VariantId, Role) candidate cannot be joined.");
                }
            }

            foreach (var candidate in iconCandidates)
            {
                var key = WinnerKey.Create(candidate.FrameCandidate);
                if (!byKey.TryAdd(
                        key,
                        CandidatePayload.ForIcon(
                            candidate,
                            candidateTraces is not null
                                && candidateTraces.TryGetValue(key, out var iconTrace)
                                ? iconTrace
                                : null)))
                {
                    throw new InvalidOperationException(
                        "Duplicate (GroupId, VariantId, Role) candidate cannot be joined.");
                }
            }

            var winnerPayloads = new List<(ResolvedLabelPlacement Winner, CandidatePayload Payload)>(resolved.Count);
            var seenWinners = new HashSet<WinnerKey>();
            foreach (var winner in resolved)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (winner.ScreenPosition != winner.Candidate.ScreenAnchor)
                {
                    throw new InvalidOperationException(
                        "Resolver returned a winner with a foreign screen position.");
                }

                var key = WinnerKey.Create(winner.Candidate);
                if (!byKey.TryGetValue(key, out var payload)
                    || !payload.FrameCandidate.Equals(winner.Candidate))
                {
                    throw new InvalidOperationException("Resolver returned a foreign or missing winner.");
                }

                if (!seenWinners.Add(key))
                {
                    throw new InvalidOperationException("Resolver returned a duplicate winner.");
                }

                winnerPayloads.Add((Winner: winner, Payload: payload));
            }

            var joinedPayloads = new List<(ResolvedLabelPlacement Winner, CandidatePayload Payload)>();
            foreach (var group in winnerPayloads.GroupBy(
                static payload => (payload.Winner.Candidate.GroupId, payload.Winner.Candidate.VariantId)))
            {
                if (group.Count() < 2 || !group.Any(static payload => payload.Payload.IconLayout is not null))
                {
                    joinedPayloads.AddRange(group);
                    continue;
                }

                var first = group.First();
                var joined = CandidatePayload.Join(group.Select(static payload => payload.Payload).ToArray());
                foreach (var member in group.Skip(1))
                {
                    var left = first.Winner.Candidate;
                    var right = member.Winner.Candidate;
                    if (left.LayerIndex != right.LayerIndex
                        || left.SortKey != right.SortKey
                        || left.StableGroupOrderKey != right.StableGroupOrderKey
                        || left.ScreenAnchor != right.ScreenAnchor
                        || first.Winner.ScreenPosition != member.Winner.ScreenPosition)
                    {
                        throw new InvalidOperationException(
                            "Text and icon winners must share screen position and group ordering identity.");
                    }
                }

                joinedPayloads.Add((
                    new ResolvedLabelPlacement(joined.FrameCandidate, first.Winner.ScreenPosition),
                    joined));
            }

            foreach (var winnerPayload in joinedPayloads)
            {
                // Validate singleton payloads before OrderBy can bypass the
                // comparer and leave a mode key contract unchecked.
                DrawOrderComparer.ValidatePayload(winnerPayload);
            }

            var placements = new List<LabelPlacementResult>(joinedPayloads.Count);
            foreach (var winnerPayload in joinedPayloads.OrderBy(static payload => payload, DrawOrderComparer.Instance))
            {
                cancellationToken.ThrowIfCancellationRequested();
                _testHooks?.BeforeCommand?.Invoke(placements.Count);
                cancellationToken.ThrowIfCancellationRequested();
                placements.Add(CreatePlacement(winnerPayload.Winner, winnerPayload.Payload));
                if (presentationLease is not null || hostingFrame is not null)
                {
                    RecordFrame(
                        presentationLease,
                        hostingFrame,
                        LabelDiagnosticOutcome.Reached,
                        LabelDiagnosticReason.CommandBuilt,
                        count: 1,
                        groupId: winnerPayload.Winner.Candidate.GroupId,
                        label: candidateTraces is not null && candidateTraces.TryGetValue(
                            WinnerKey.Create(winnerPayload.Winner.Candidate),
                            out var commandTrace)
                            ? commandTrace
                            : null);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var plan = new ResolvedLabelFramePlan<TPrepared>(
                placements,
                pins,
                frame.DetachLineRepeatPhasePermit(),
                frame.LinePhaseAttempt);
            anchors.Commit(version, resolved);
            return plan;
        }
        catch (Exception primary) when (!IsProcessFatal(primary))
        {
            // Candidate preparation may have acquired a registry replay
            // permit before collision/command construction failed.
            // PointLabelFrameResult is intentionally local to this method;
            // all successful paths detach it into the returned plan.
            frameResult?.ReleaseLineRepeatPhasePermit();
            ReleasePinsForRollback(pins);
            ExceptionDispatchInfo.Capture(primary).Throw();
            throw;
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
        string? detail = null)
    {
        var collector = _candidatePlanner.Runtime.LabelPathCollector;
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
                detail);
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
                detail);
        }
    }

    private static LabelPlacementResult CreatePlacement(
        ResolvedLabelPlacement winner,
        CandidatePayload payload)
    {
        var layout = payload.TextLayout;
        var sourceGlyphs = layout?.CurvedGlyphs?.Select(static value => value.Glyph).ToArray()
            ?? layout?.Glyphs.ToArray();
        var glyphs = sourceGlyphs?
            .Select((glyph, index) => new LabelGlyphDrawCommand(
                glyph.CodePoint,
                glyph.Glyph.Bitmap,
                glyph.Glyph.BitmapWidth,
                glyph.Glyph.BitmapHeight,
                glyph.Glyph.Width,
                glyph.Glyph.Height,
                glyph.Glyph.Left,
                glyph.Glyph.Top,
                glyph.Glyph.Advance,
                layout?.CurvedGlyphs is { } curved ? curved[index].BaselineX : glyph.BaselineX,
                layout?.CurvedGlyphs is { } curvedY ? curvedY[index].BaselineY : glyph.BaselineY,
                glyph.LineIndex) { LocalFace = glyph.Glyph.LocalFace })
            .ToArray()
            ?? Array.Empty<LabelGlyphDrawCommand>();
        var icon = payload.IconLayout is null ? null : new LabelIconDrawCommand(payload.IconLayout);
        var textSize = layout?.TextSizeLogical ?? 1.0;
        var textRotation = layout?.RotationDegreesScreen
            ?? payload.IconLayout?.RotationDegreesScreen
            ?? 0.0;
        var color = layout?.Color ?? default;
        var haloColor = layout?.HaloColor ?? default;
        var opacity = layout?.Opacity ?? payload.IconLayout?.Opacity ?? 1.0;
        var haloWidth = layout?.HaloWidth ?? 0.0;
        var haloBlur = layout?.HaloBlur ?? 0.0;
        return new LabelPlacementResult(
            winner.Candidate.GroupId,
            winner.ScreenPosition,
            textSize,
            textRotation,
            color,
            haloColor,
            opacity,
            haloWidth,
            haloBlur,
            glyphs,
            icon,
            payload.DiagnosticLabels,
            winner.Candidate.LineRepeatDisplayIdentity,
            layout?.CurvedGlyphs?.Select(static value => value.RotationDegreesScreen).ToArray());
    }

    private sealed class CandidatePayload
    {
        private CandidatePayload(
            FrameLabelCandidate frameCandidate,
            PointTextLayout? textLayout,
            PointIconLayout? iconLayout,
            IReadOnlyList<LabelTraceId>? diagnosticLabels)
        {
            FrameCandidate = frameCandidate;
            TextLayout = textLayout;
            IconLayout = iconLayout;
            DiagnosticLabels = diagnosticLabels is null
                ? Array.Empty<LabelTraceId>()
                : Array.AsReadOnly(diagnosticLabels.ToArray());
        }

        internal FrameLabelCandidate FrameCandidate { get; }
        internal PointTextLayout? TextLayout { get; }
        internal PointIconLayout? IconLayout { get; }
        internal IReadOnlyList<LabelTraceId> DiagnosticLabels { get; }

        internal static CandidatePayload ForText(
            PointTextCandidate candidate,
            LabelTraceId? diagnosticLabel) =>
            new(
                candidate.FrameCandidate,
                candidate.Layout,
                null,
                diagnosticLabel is { } trace ? [trace] : null);

        internal static CandidatePayload ForIcon(
            PointIconCandidate candidate,
            LabelTraceId? diagnosticLabel) =>
            new(
                candidate.FrameCandidate,
                null,
                candidate.Layout,
                diagnosticLabel is { } trace ? [trace] : null);

        internal static CandidatePayload Join(IReadOnlyList<CandidatePayload> payloads)
        {
            ArgumentNullException.ThrowIfNull(payloads);
            if (payloads.Count == 0) throw new ArgumentException("At least one payload is required.", nameof(payloads));
            var first = payloads[0];
            var text = first.TextLayout;
            var icon = first.IconLayout;
            foreach (var payload in payloads.Skip(1))
            {
                EnsureCompatible(first, payload);
                if (payload.FrameCandidate.Role == LabelRole.Text)
                {
                    if (text is not null) throw new InvalidOperationException("Duplicate text winner in one group.");
                    text = payload.TextLayout;
                }
                else
                {
                    if (icon is not null) throw new InvalidOperationException("Duplicate icon winner in one group.");
                    icon = payload.IconLayout;
                }
            }

            var representative = text is not null
                ? payloads.First(payload => payload.FrameCandidate.Role == LabelRole.Text).FrameCandidate
                : payloads.First(payload => payload.FrameCandidate.Role == LabelRole.Icon).FrameCandidate;
            return new CandidatePayload(
                representative,
                text,
                icon,
                payloads.SelectMany(static payload => payload.DiagnosticLabels).ToArray());
        }

        private static void EnsureCompatible(CandidatePayload first, CandidatePayload other)
        {
            var left = first.FrameCandidate;
            var right = other.FrameCandidate;
            if (left.LayerIndex != right.LayerIndex
                || left.SortKey != right.SortKey
                || left.StableGroupOrderKey != right.StableGroupOrderKey
                || left.ScreenAnchor != right.ScreenAnchor
                || left.AnchorWorld != right.AnchorWorld)
            {
                throw new InvalidOperationException(
                    "Text and icon winners must share group, anchor, ordering, and role flags.");
            }

            if (first.TextLayout is { } firstText && other.IconLayout is { } otherIcon)
            {
                if (firstText.LabelIdentity != otherIcon.LabelIdentity
                    || firstText.Placement != otherIcon.Placement
                    || firstText.OrderMode != otherIcon.OrderMode
                    || firstText.ViewportYDrawOrder != otherIcon.ViewportYDrawOrder)
                {
                    throw new InvalidOperationException(
                        "Text and icon winners must share placement and draw-order mode.");
                }
            }

            if (first.IconLayout is { } firstIcon && other.TextLayout is { } otherText)
            {
                if (firstIcon.LabelIdentity != otherText.LabelIdentity
                    || firstIcon.Placement != otherText.Placement
                    || firstIcon.OrderMode != otherText.OrderMode
                    || firstIcon.ViewportYDrawOrder != otherText.ViewportYDrawOrder)
                {
                    throw new InvalidOperationException(
                        "Text and icon winners must share placement and draw-order mode.");
                }
            }
        }
    }

    private static void ReleasePinsForRollback<T>(IReadOnlyList<LeaseDrawPin<T>> pins)
        where T : IPreparedTile
    {
        for (var index = pins.Count - 1; index >= 0; index--)
        {
            try
            {
                pins[index].Dispose();
            }
            catch (Exception cleanup) when (!IsProcessFatal(cleanup))
            {
                TryWriteCleanupDiagnostic(cleanup, "Label frame rollback pin disposal failed");
            }
        }
    }

    private static void TryWriteCleanupDiagnostic(Exception exception, string prefix)
    {
        try
        {
            // Keep exception formatting inside the guarded region.  A custom
            // Exception.ToString override is user code and may itself throw.
            Debug.WriteLine($"{prefix}: {exception}");
        }
        catch (Exception)
        {
            // Listener failures are bounded diagnostics and must not alter
            // rollback or primary exception propagation.
        }
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or BadImageFormatException;

    private readonly record struct WinnerKey(string GroupId, int VariantId, LabelRole Role)
    {
        internal static WinnerKey Create(FrameLabelCandidate candidate) =>
            new(candidate.GroupId, candidate.VariantId, candidate.Role);
    }

    private readonly record struct ItemPlacementKey(
        PreparedTileLease<TPrepared> Lease,
        TilePlacement Placement);

    private sealed class DrawOrderComparer : IComparer<(ResolvedLabelPlacement Winner, CandidatePayload Payload)>
    {
        internal static readonly DrawOrderComparer Instance = new();

        internal static void ValidatePayload(
            (ResolvedLabelPlacement Winner, CandidatePayload Payload) payload)
        {
            var mode = payload.Payload.TextLayout?.OrderMode
                ?? payload.Payload.IconLayout?.OrderMode
                ?? throw new InvalidOperationException("Candidate payload has no layout.");
            var viewportOrder = payload.Payload.TextLayout?.ViewportYDrawOrder
                ?? payload.Payload.IconLayout?.ViewportYDrawOrder;
            ValidatePayload(payload.Winner.Candidate, mode, viewportOrder);
        }

        private static void ValidatePayload(
            FrameLabelCandidate candidate,
            PointLabelOrderMode orderMode,
            double? viewportYDrawOrder)
        {
            switch (orderMode)
            {
                case PointLabelOrderMode.Source:
                    if (candidate.SortKey is { } sourceKey && (!candidate.ViewportYPlacement || !double.IsFinite(sourceKey)))
                    {
                        throw new InvalidOperationException("Source drawing only permits a finite viewport-Y placement key.");
                    }

                    if (viewportYDrawOrder is not null)
                    {
                        throw new InvalidOperationException("Source order must not carry a viewport-Y key.");
                    }

                    break;
                case PointLabelOrderMode.ExplicitSortKey:
                    if (candidate.SortKey is not { } sortKey || !double.IsFinite(sortKey))
                    {
                        throw new InvalidOperationException("ExplicitSortKey must be finite and present.");
                    }

                    if (viewportYDrawOrder is not null)
                    {
                        throw new InvalidOperationException("ExplicitSortKey must not carry a viewport-Y key.");
                    }

                    break;
                case PointLabelOrderMode.ViewportY:
                    if (candidate.SortKey is { } collisionOrder && !double.IsFinite(collisionOrder))
                    {
                        throw new InvalidOperationException("Placement key must be finite when present.");
                    }

                    if (viewportYDrawOrder is not { } viewportY
                        || !double.IsFinite(viewportY))
                    {
                        throw new InvalidOperationException("ViewportYDrawOrder must be finite and present.");
                    }

                    break;
                default:
                    throw new InvalidOperationException("Unknown point label order mode.");
            }
        }

        public int Compare(
            (ResolvedLabelPlacement Winner, CandidatePayload Payload) x,
            (ResolvedLabelPlacement Winner, CandidatePayload Payload) y)
        {
            var left = x.Winner.Candidate;
            var right = y.Winner.Candidate;
            var result = left.LayerIndex.CompareTo(right.LayerIndex);
            if (result != 0) return result;

            var leftMode = x.Payload.TextLayout?.OrderMode
                ?? x.Payload.IconLayout?.OrderMode
                ?? throw new InvalidOperationException("Candidate payload has no layout.");
            var rightMode = y.Payload.TextLayout?.OrderMode
                ?? y.Payload.IconLayout?.OrderMode
                ?? throw new InvalidOperationException("Candidate payload has no layout.");
            result = ((int)leftMode).CompareTo((int)rightMode);
            if (result != 0) return result;

            result = CompareModeKey(left, x.Payload, right, y.Payload);
            if (result != 0) return result;

            result = leftMode == PointLabelOrderMode.ViewportY && rightMode == PointLabelOrderMode.ViewportY
                ? left.StableGroupOrderKey.CompareViewportYTie(right.StableGroupOrderKey, placement: false)
                : left.StableGroupOrderKey.CompareTo(right.StableGroupOrderKey);
            if (result != 0) return result;

            result = left.VariantId.CompareTo(right.VariantId);
            if (result != 0) return result;
            return left.Role.CompareTo(right.Role);
        }

        private static int CompareModeKey(
            FrameLabelCandidate left,
            CandidatePayload leftPayload,
            FrameLabelCandidate right,
            CandidatePayload rightPayload)
        {
            var leftMode = leftPayload.TextLayout?.OrderMode
                ?? leftPayload.IconLayout?.OrderMode
                ?? throw new InvalidOperationException("Candidate payload has no layout.");
            var rightMode = rightPayload.TextLayout?.OrderMode
                ?? rightPayload.IconLayout?.OrderMode
                ?? throw new InvalidOperationException("Candidate payload has no layout.");
            var leftViewportOrder = leftPayload.TextLayout?.ViewportYDrawOrder
                ?? leftPayload.IconLayout?.ViewportYDrawOrder;
            var rightViewportOrder = rightPayload.TextLayout?.ViewportYDrawOrder
                ?? rightPayload.IconLayout?.ViewportYDrawOrder;
            ValidatePayload(left, leftMode, leftViewportOrder);
            ValidatePayload(right, rightMode, rightViewportOrder);
            if (leftMode != rightMode)
            {
                return 0;
            }

            return leftMode switch
            {
                PointLabelOrderMode.Source => 0,
                PointLabelOrderMode.ExplicitSortKey => left.SortKey!.Value.CompareTo(right.SortKey!.Value),
                PointLabelOrderMode.ViewportY => leftViewportOrder!.Value.CompareTo(rightViewportOrder!.Value),
                _ => throw new InvalidOperationException("Unknown point label order mode."),
            };
        }
    }

    private sealed class ReferenceComparer<T> : IEqualityComparer<T>
        where T : class
    {
        internal static readonly ReferenceComparer<T> Instance = new();

        public bool Equals(T? x, T? y) => ReferenceEquals(x, y);

        public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
