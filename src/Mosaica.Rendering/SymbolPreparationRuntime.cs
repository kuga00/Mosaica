using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Style;
using System.Runtime.CompilerServices;

namespace Mosaica.Rendering;

/// <summary>Internal deterministic seams used by the S6b-3 acceptance tests.</summary>
internal sealed class SymbolPreparationRuntimeTestHooks
{
    internal long? RuntimeGeneration { get; init; }
    internal LineRepeatPhaseRegistryOptions? LineRepeatPhaseRegistryOptions { get; init; }
    internal Action? BeforeCommitPermit { get; init; }
    internal Action<int>? BeforeEnsureCommit { get; init; }
    internal Action? BeforeVisibleGlyphStateCapture { get; init; }
    internal Action? BeforeRegistration { get; init; }
    internal Action<PreparedSymbolTileData>? AfterRegistration { get; init; }
    internal Action<PreparedSymbolTileData>? AfterPreparedDisposed { get; init; }
    internal Action<PreparedSymbolTileData.RetryPermit>? AfterRetryPermitAcquired { get; init; }
    internal Func<IReadOnlyList<string>, int, GlyphEnsureResult>? EnsureRangeRequested { get; init; }
    internal Func<IReadOnlyList<string>, int, GlyphRecord?>? TryGetGlyph { get; init; }
    internal Func<IReadOnlyList<string>, int, GlyphFailureSnapshot?>? TryGetGlyphFailure { get; init; }
    internal int? GlyphReadyCapacity { get; init; }
    internal Func<SpritePixelRatio, SpriteEnsureResult>? EnsureAtlasRequested { get; init; }
    internal Func<SpritePixelRatio, string, SpriteImageSlice?>? TryGetSprite { get; init; }
    internal Func<SpritePixelRatio, SpriteFailureSnapshot?>? TryGetSpriteFailure { get; init; }
    internal AssetDemandDiagnostics? DemandDiagnostics { get; init; }
    internal SymbolPreparationDiagnostics? PreparationDiagnostics { get; init; }
    internal LabelFrameDiagnostics? FrameDiagnostics { get; init; }
}

/// <summary>
/// Runtime-owned admission token for one synchronous frame build.  The token
/// is intentionally internal: hosts must obtain it from the runtime and pass
/// it through the concrete planner; it is never part of the public planner
/// contract.
/// </summary>
internal sealed class FrameBuildPermit : IDisposable
{
    private int _disposed;

    internal FrameBuildPermit(SymbolPreparationRuntime owner, long id, int ownerThreadId)
    {
        Owner = owner;
        Id = id;
        OwnerThreadId = ownerThreadId;
    }

    internal SymbolPreparationRuntime Owner { get; }
    internal long Id { get; }
    internal int OwnerThreadId { get; }
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Owner.ReleaseFrameBuildPermit(this);
        }
    }
}

/// <summary>
/// One request reference captured from a label that passed the current frame's
/// visibility test.  The request/index pair is only a frame-local snapshot;
/// the runtime revalidates it against the prepared tile before ensuring.
/// </summary>
internal readonly record struct VisibleGlyphDemand(
    PreparedSymbolTileData Prepared,
    PreparedGlyphRequest Request,
    int RequestIndex);

internal readonly record struct FrameAssetDemandReadiness(
    bool GlyphsResolved,
    bool SpritesResolved,
    bool GlyphFailed = false,
    bool SpriteFailed = false,
    bool NotificationSettled = false)
{
    internal bool IsResolved => GlyphsResolved && SpritesResolved;
}

/// <summary>Runtime owner for viewport-independent symbol preparation.</summary>
internal sealed class SymbolPreparationRuntime : IAsyncDisposable
{
    private static long s_nextLineRepeatRuntimeGeneration;
    private readonly object _gate = new();
    private readonly StyleDocumentContext _context;
    private readonly IStyleAssetResolver _resolver;
    private readonly RuntimeDiagnosticCollector _collector;
    private readonly Action _invalidate;
    private readonly LabelPathDiagnosticCollector? _labelPathCollector;
    private readonly GlyphAssetManager _glyphManager;
    private readonly LineRepeatPhaseRegistry _lineRepeatPhaseRegistry;
    private readonly SpriteAssetManager? _spriteManager;
    private readonly AssetDemandDiagnostics? _demandDiagnostics;
    private readonly SymbolPreparationDiagnostics? _preparationDiagnostics;
    private readonly LabelFrameDiagnostics? _frameDiagnostics;
    private readonly SymbolPreparationRuntimeTestHooks? _testHooks;
    private readonly Func<IReadOnlyList<string>, int, GlyphEnsureResult> _ensureRangeRequested;
    private readonly Func<IReadOnlyList<string>, int, GlyphRecord?> _tryGetGlyph;
    private readonly Func<IReadOnlyList<string>, int, GlyphFailureSnapshot?> _tryGetGlyphFailure;
    private readonly int _glyphReadyCapacity;
    private readonly Func<SpritePixelRatio, SpriteEnsureResult>? _ensureAtlasRequested;
    private readonly Func<SpritePixelRatio, string, SpriteImageSlice?>? _tryGetSprite;
    private readonly Func<SpritePixelRatio, string, SpriteImageSlice?>? _spriteLookupOverride;
    private readonly Func<SpritePixelRatio, SpriteFailureSnapshot?>? _tryGetSpriteFailure;
    private readonly object _ownerToken = new();
    private readonly HashSet<PreparedSymbolTileData> _live =
        new(ReferenceComparer<PreparedSymbolTileData>.Instance);
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _externalRetirementCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RuntimeState _state = RuntimeState.Active;
    private int _activeOperations;
    private bool _managerDisposeStarted;
    private bool _forceReleaseAfterExternal;
    private int _retryTileCursor;
    private int _visibleRetryCursor;
    private long _nextFramePermitId;
    private readonly HashSet<long> _activeFramePermits = [];
    private readonly AsyncLocal<FrameBuildPermit?> _framePermitScope = new();
    private readonly AsyncLocal<LineRepeatPhaseBuildContext?> _lineRepeatPhaseBuildScope = new();
    private readonly Dictionary<PreparedGlyphRequest, long> _activeIdentityClaims = [];
    private long _nextIdentityClaimId;
    private long _framePermitGateAcquires;
    private long _framePermitGateReleases;
    private ulong _lineLabelPrerequisiteRevision;
    private HostingFrameId? _lastLineRepeatPhaseHostingFrame;
    private ulong _lastLineRepeatPhaseInputDigest;
    private ulong _lineRepeatPhaseInputRevision;

    internal SymbolPreparationRuntime(
        StyleDocumentContext context,
        IStyleAssetResolver resolver,
        GlyphBitmapLayout layout,
        Action invalidate,
        IRuntimeDiagnosticSink? sink = null,
        GlyphAssetManagerOptions? options = null,
        SymbolPreparationRuntimeTestHooks? testHooks = null,
        SpriteAssetManagerOptions? spriteOptions = null,
        ILocalGlyphResolver? localGlyphResolver = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(invalidate);
        _invalidate = invalidate;
        _collector = new RuntimeDiagnosticCollector(context.Style, sink);
        _labelPathCollector = LabelPathDiagnosticRegistry.TryGet(sink, out var labelCollector)
            ? labelCollector
            : null;
        _demandDiagnostics = testHooks?.DemandDiagnostics;
        _preparationDiagnostics = testHooks?.PreparationDiagnostics;
        _frameDiagnostics = testHooks?.FrameDiagnostics;
        var runtimeGeneration = testHooks?.RuntimeGeneration
            ?? Interlocked.Increment(ref s_nextLineRepeatRuntimeGeneration);
        if (runtimeGeneration <= 0)
        {
            throw new InvalidOperationException("Line repeat runtime generation was exhausted.");
        }

        RuntimeGeneration = runtimeGeneration;
        _lineRepeatPhaseRegistry = new LineRepeatPhaseRegistry(
            runtimeGeneration,
            testHooks?.LineRepeatPhaseRegistryOptions);
        _glyphManager = new GlyphAssetManager(
            context,
            resolver,
            layout,
            InvalidateLineLabelPrerequisites,
            new RuntimeGlyphAssetDiagnosticSink(_labelPathCollector),
            OnControlEvent,
            options,
            _demandDiagnostics);
        if (context.Style.Sprite is not null)
        {
            _spriteManager = new SpriteAssetManager(
                context,
                resolver,
                InvalidateLineLabelPrerequisites,
                new RuntimeSpriteAssetDiagnosticSink(_collector),
                OnSpriteControlEvent,
                spriteOptions,
                _demandDiagnostics);
        }
        _testHooks = testHooks;
        _ensureRangeRequested = testHooks?.EnsureRangeRequested
            ?? ((fontStack, codePoint) => _glyphManager.EnsureRangeRequested(fontStack, codePoint));
        _tryGetGlyph = testHooks?.TryGetGlyph
            ?? ((fontStack, codePoint) => _glyphManager.TryGetGlyph(fontStack, codePoint, out var glyph) ? glyph : null);
        _tryGetGlyphFailure = testHooks?.TryGetGlyphFailure
            ?? ((fontStack, codePoint) => _glyphManager.TryGetFailure(fontStack, codePoint, out var failure) ? failure : null);
        _glyphReadyCapacity = testHooks?.GlyphReadyCapacity ?? _glyphManager.ReadyCapacity;
        if (localGlyphResolver is not null)
            _localCache = new(_glyphManager, localGlyphResolver, InvalidateLineLabelPrerequisites);
        _ensureAtlasRequested = _spriteManager is null
            ? null
            : testHooks?.EnsureAtlasRequested ?? (ratio => _spriteManager.EnsureAtlasRequested(ratio));
        _tryGetSprite = _spriteManager is null
            ? null
            : testHooks?.TryGetSprite ?? ((ratio, name) => _spriteManager.TryGetSprite(ratio, name, out var slice) ? slice : null);
        _spriteLookupOverride = testHooks?.TryGetSprite;
        _tryGetSpriteFailure = _spriteManager is null
            ? null
            : testHooks?.TryGetSpriteFailure ?? (ratio => _spriteManager.TryGetFailure(ratio, out var failure) ? failure : null);
    }

    internal StyleDocumentContext Context => _context;
    internal long RuntimeGeneration { get; }
    internal LineRepeatPhaseRegistry LineRepeatPhaseRegistry => _lineRepeatPhaseRegistry;
    internal VariableAnchorHistory AnchorHistory { get; } = new();
    internal ulong LineLabelPrerequisiteRevision
    {
        get { lock (_gate) return _lineLabelPrerequisiteRevision; }
    }

    internal void AdvanceLineLabelPrerequisiteRevisionForTesting() =>
        InvalidateLineLabelPrerequisites();

    internal ulong GetLineRepeatPhaseInputRevision(HostingFrameId hostingFrame, ulong inputDigest)
    {
        lock (_gate)
        {
            if (_lastLineRepeatPhaseHostingFrame == hostingFrame
                && _lastLineRepeatPhaseInputDigest == inputDigest)
            {
                return _lineRepeatPhaseInputRevision;
            }

            if (_lineRepeatPhaseInputRevision == ulong.MaxValue)
            {
                return ulong.MaxValue;
            }

            _lastLineRepeatPhaseHostingFrame = hostingFrame;
            _lastLineRepeatPhaseInputDigest = inputDigest;
            _lineRepeatPhaseInputRevision++;
            return _lineRepeatPhaseInputRevision;
        }
    }

    internal LineRepeatPhaseBuildContext? CurrentLineRepeatPhaseBuildContext =>
        _lineRepeatPhaseBuildScope.Value;

    internal IDisposable EnterLineRepeatPhaseBuildContext(LineRepeatPhaseBuildContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var previous = _lineRepeatPhaseBuildScope.Value;
        _lineRepeatPhaseBuildScope.Value = context;
        return new LineRepeatPhaseContextScope(this, previous);
    }

    private sealed class LineRepeatPhaseContextScope : IDisposable
    {
        private readonly SymbolPreparationRuntime _owner;
        private readonly LineRepeatPhaseBuildContext? _previous;
        private int _disposed;

        internal LineRepeatPhaseContextScope(
            SymbolPreparationRuntime owner,
            LineRepeatPhaseBuildContext? previous)
        {
            _owner = owner;
            _previous = previous;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner._lineRepeatPhaseBuildScope.Value = _previous;
            }
        }
    }
    internal CompiledStyle Style => _context.Style;
    internal RuntimeDiagnosticCollector Collector => _collector;
    internal LabelPathDiagnosticCollector? LabelPathCollector => _labelPathCollector;
    internal SpriteAssetManager? SpriteManager => _spriteManager;

    internal void InheritRetries(SymbolPreparationRuntime previous)
    {
        _glyphManager.InheritRetries(previous._glyphManager);
        if (previous._spriteManager is not null) _spriteManager?.InheritRetries(previous._spriteManager);
    }
    internal AssetDemandDiagnostics? DemandDiagnostics => _demandDiagnostics;
    internal SymbolPreparationDiagnostics? PreparationDiagnostics => _preparationDiagnostics;
    internal LabelFrameDiagnostics? FrameDiagnostics => _frameDiagnostics;
    internal int GlyphReadyCapacity => _glyphReadyCapacity;
    internal void TouchNotFound(PreparedGlyphRequest request, ulong epoch) =>
        _glyphManager.TouchNotFound(request, epoch);
    private readonly LocalGlyphCache? _localCache;
    private readonly AsyncLocal<LocalGlyphFrame?> _localFrame = new();
    internal bool CanReuseAfterJump => ActiveFramePermitCount == 0 && _localCache?.Busy != true
        && _glyphManager.CanReuseAfterJump && (_spriteManager?.CanReuseAfterJump ?? true);

    internal bool CanSupplement => _localCache is not null;
    internal bool HasAssetWorkInFlight =>
        _glyphManager.HasPendingWork || (_spriteManager?.HasPendingWork ?? false) || _localCache?.Busy == true;

    internal IDisposable? EnterLocalFrame(IEnumerable<PreparedLabelData> labels)
    {
        if (_localCache is null) return null;
        var scope = new LocalScope(_localFrame, _localFrame.Value);
        _localFrame.Value = _localCache.Prepare(labels);
        return scope;
    }

    private sealed class LocalScope(AsyncLocal<LocalGlyphFrame?> current, LocalGlyphFrame? previous) : IDisposable
    {
        public void Dispose() => current.Value = previous;
    }

    internal bool MissingGlyphSettled(PreparedGlyphRequest request, int cp)
    {
        if (_localFrame.Value is { } frame && _glyphManager.MissingGeneration(request.FontStack, cp) is { } generation &&
            LocalIdeographs.Includes(cp))
            return frame.Records.ContainsKey(new(generation, cp));
        return TryGetGlyphFailure(request, out _);
    }
    internal void InvalidateGlyphDemandForTesting(IReadOnlyList<string> fontStack, int codePoint)
    {
        _glyphManager.Invalidate(fontStack, codePoint);
        InvalidateLineLabelPrerequisites();
    }
    internal void InvalidateSpriteDemandForTesting(SpritePixelRatio ratio) =>
        _spriteManager?.Invalidate(ratio);

    internal FrameAssetDemandReadiness EnsureFrameAssetDemands(
        IReadOnlyList<PreparedSymbolTileData> preparedTiles,
        double deviceScale)
    {
        ArgumentNullException.ThrowIfNull(preparedTiles);
        var demands = new List<VisibleGlyphDemand>();
        var requiresSprite = false;
        foreach (var prepared in preparedTiles.Distinct(ReferenceComparer<PreparedSymbolTileData>.Instance))
        {
            ValidateOwnedPrepared(prepared);
            if (prepared.IsDisposed) continue;
            for (var index = 0; index < prepared.RequestCount; index++)
            {
                demands.Add(new VisibleGlyphDemand(prepared, prepared.GetRequest(index), index));
            }
            requiresSprite |= prepared.Labels.Any(static label => label.IconRequiresAtlas);
        }

        EnsureVisibleGlyphDemands(demands);
        var glyphsResolved = true;
        foreach (var demand in demands)
        {
            if (!_glyphManager.IsDemandResolved(demand.Request.FontStack, demand.Request.RepresentativeCodePoint))
            {
                glyphsResolved = false;
                break;
            }
        }
        var spritesResolved = true;
        if (requiresSprite && _spriteManager is not null)
        {
            var ratio = SpriteAssetManager.SelectPixelRatio(deviceScale);
            EnsureSpriteAtlasRequested(ratio);
            spritesResolved = _spriteManager.IsDemandResolved(ratio);
        }
        return new FrameAssetDemandReadiness(glyphsResolved, spritesResolved);
    }

    // This reads only the frame's already-selected demands. It must not seed
    // work from all prepared requests or perform a second working-set selection.
    internal FrameAssetDemandReadiness GetSelectedFrameAssetReadiness(
        IReadOnlyList<VisibleGlyphDemand> selectedDemands,
        SpritePixelRatio? spriteRatio, bool hasKnownGlyphFailure)
    {
        var glyphsResolved = selectedDemands.All(demand => _glyphManager.IsDemandResolved(
            demand.Request.FontStack, demand.Request.RepresentativeCodePoint));
        var local = _localFrame.Value;
        glyphsResolved &= local?.Pending != true;
        var spritesResolved = spriteRatio is null || _spriteManager is null
            || _spriteManager.IsDemandResolved(spriteRatio.Value);
        if (!_observeFrameAssetFailures) return new FrameAssetDemandReadiness(glyphsResolved, spritesResolved);

        // Known failures excluded a visible bundle from selectedDemands before
        // Ensure, so the absence of a selected fetch is not evidence of success.
        bool glyphFailed = hasKnownGlyphFailure || local?.Failed == true;
        bool glyphSettled = local?.Pending != true;
        foreach (var demand in selectedDemands)
        {
            var request = demand.Request;
            if (_glyphManager.TryGetFailure(request.FontStack, request.RepresentativeCodePoint, out var failure))
                glyphFailed |= !failure.IsNotFound || local?.Covered.Contains(request) != true;
            else if (!_glyphManager.IsDemandResolved(request.FontStack, request.RepresentativeCodePoint))
                glyphSettled = false;
        }
        bool spriteFailed = spriteRatio is { } ratio && _spriteManager?.TryGetFailure(ratio, out _) == true;
        return new FrameAssetDemandReadiness(glyphsResolved, spritesResolved, glyphFailed, spriteFailed,
            glyphSettled && (spritesResolved || spriteFailed));
    }

    private bool _observeFrameAssetFailures;
    internal void ObserveFrameAssetFailures() => _observeFrameAssetFailures = true;

    private void InvalidateLineLabelPrerequisites()
    {
        lock (_gate)
        {
            if (_lineLabelPrerequisiteRevision != ulong.MaxValue)
            {
                _lineLabelPrerequisiteRevision++;
            }
        }

        _invalidate();
    }
    internal Task DisposeCompletion => _disposeCompletion.Task;
    internal Task ExternalRetirementCompletion => _externalRetirementCompletion.Task;
    internal bool IsExternalRetiring
    {
        get
        {
            lock (_gate) return _state == RuntimeState.ExternalRetiring;
        }
    }
    internal int LiveRegistrationCount
    {
        get
        {
            lock (_gate) return _live.Count;
        }
    }

    internal bool TryAcquireFrameBuildPermit(out FrameBuildPermit? permit)
    {
        lock (_gate)
        {
            if (_state is not RuntimeState.Active)
            {
                permit = null;
                return false;
            }

            var id = checked(++_nextFramePermitId);
            permit = new FrameBuildPermit(this, id, Environment.CurrentManagedThreadId);
            _activeFramePermits.Add(id);
            _activeOperations++;
            _framePermitGateAcquires++;
            return true;
        }
    }

    internal long FramePermitGateAcquireCount => Interlocked.Read(ref _framePermitGateAcquires);
    internal long FramePermitGateReleaseCount => Interlocked.Read(ref _framePermitGateReleases);
    internal int ActiveFramePermitCount
    {
        get { lock (_gate) return _activeFramePermits.Count; }
    }

    internal IDisposable EnterFrameBuildPermit(FrameBuildPermit permit)
    {
        ArgumentNullException.ThrowIfNull(permit);
        ValidateFrameBuildPermit(permit);
        var previous = _framePermitScope.Value;
        _framePermitScope.Value = permit;
        return new PermitScope(this, previous);
    }

    internal bool ValidateFrameBuildPermit(FrameBuildPermit permit)
    {
        ArgumentNullException.ThrowIfNull(permit);
        if (permit.Owner != this
            || permit.IsDisposed
            || permit.OwnerThreadId != Environment.CurrentManagedThreadId)
        {
            return false;
        }

        lock (_gate)
        {
            var stateAllows = _state is RuntimeState.Active
                or RuntimeState.ExternalRetiring
                or RuntimeState.Disposing;
            return stateAllows && _activeFramePermits.Contains(permit.Id);
        }
    }

    private bool HasCurrentFramePermitLocked()
    {
        var permit = _framePermitScope.Value;
        return permit is not null
            && !permit.IsDisposed
            && permit.Owner == this
            && permit.OwnerThreadId == Environment.CurrentManagedThreadId
            && _activeFramePermits.Contains(permit.Id);
    }

    internal void ReleaseFrameBuildPermit(FrameBuildPermit permit)
    {
        var start = false;
        lock (_gate)
        {
            if (!_activeFramePermits.Remove(permit.Id))
            {
                return;
            }

            _activeOperations--;
            _framePermitGateReleases++;
            if (_activeOperations == 0
                && (_state is RuntimeState.ExternalRetiring or RuntimeState.Disposing)
                && !_managerDisposeStarted)
            {
                _managerDisposeStarted = true;
                start = true;
            }
        }

        if (!start) return;
        if (IsExternalRetiring)
        {
            StartExternalManagerDispose();
        }
        else
        {
            StartManagerDispose();
        }
    }

    private sealed class PermitScope : IDisposable
    {
        private readonly SymbolPreparationRuntime _owner;
        private readonly FrameBuildPermit? _previous;
        private int _disposed;

        internal PermitScope(SymbolPreparationRuntime owner, FrameBuildPermit? previous)
        {
            _owner = owner;
            _previous = previous;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner._framePermitScope.Value = _previous;
            }
        }
    }

    internal PreparedSymbolTileData PrepareTile(
        string sourceId,
        TileId tile,
        DecodedVectorTile decoded,
        TileContentRevision contentRevision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(decoded);
        _preparationDiagnostics?.RecordPrepareTileBuildStart();

        // Keep the diagnostics-off path byte-for-byte equivalent in behavior
        // to the established preparation pipeline.  In particular, do not
        // allocate path identities or add callback timing to the hot path.
        if (_labelPathCollector is null)
        {
            return PrepareTileWithoutDiagnostics(sourceId, tile, decoded, contentRevision);
        }

        var preparationIdentity = new PreparationScopeId(
            sourceId,
            tile,
            contentRevision,
            _context.Style.Revision);
        var pathScope = _labelPathCollector?.BeginPreparation(preparationIdentity);
        try
        {
            // All input work is deliberately local. No collector, manager, or live
            // registration is touched until the operation permit below succeeds.
            var build = BuildPrepared(sourceId, tile, decoded, contentRevision, pathScope);
            _testHooks?.BeforeCommitPermit?.Invoke();
            if (!TryEnterPrepareOperation())
            {
                throw new ObjectDisposedException(nameof(SymbolPreparationRuntime));
            }

            var prepared = new PreparedSymbolTileData(
                sourceId,
                tile,
                contentRevision,
                _context.Style.Revision,
                build.Labels,
                build.Requests,
                _ownerToken,
                OnPreparedDisposed,
                build.DeferredSymbols,
                build.UnmergedLineLabels);
            var registered = false;
            try
            {
                // External callbacks (collector sinks, manager callbacks and
                // invalidate) are all outside this runtime's gate.  Glyph
                // demand is deliberately deferred to PrepareFrame, where the
                // viewport can select only visible labels.
                foreach (var occurrence in build.SymbolOccurrences)
                {
                    _collector.RecordOccurrence(occurrence);
                }
                _testHooks?.BeforeRegistration?.Invoke();
                lock (_gate)
                {
                    // The permit linearizes before a concurrent RequestDispose;
                    // therefore this registration is completed even when disposal
                    // is now waiting for this operation to leave.
                    _live.Add(prepared);
                    _preparationDiagnostics?.RecordPreparedDataPublish();
                    registered = true;
                }

                _testHooks?.AfterRegistration?.Invoke(prepared);

                return prepared;
            }
            finally
            {
                if (!registered)
                {
                    prepared.Dispose();
                }

                LeaveOperation();
            }
        }
        catch
        {
            pathScope?.Abort();
            throw;
        }
        finally
        {
            pathScope?.Complete();
        }
    }

    private PreparedSymbolTileData PrepareTileWithoutDiagnostics(
        string sourceId,
        TileId tile,
        DecodedVectorTile decoded,
        TileContentRevision contentRevision)
    {
        // All input work is deliberately local. No collector, manager, or live
        // registration is touched until the operation permit below succeeds.
        var build = BuildPreparedWithoutDiagnostics(sourceId, tile, decoded, contentRevision);
        _testHooks?.BeforeCommitPermit?.Invoke();
        if (!TryEnterPrepareOperation())
        {
            throw new ObjectDisposedException(nameof(SymbolPreparationRuntime));
        }

        var prepared = new PreparedSymbolTileData(
            sourceId,
            tile,
            contentRevision,
            _context.Style.Revision,
            build.Labels,
            build.Requests,
            _ownerToken,
            OnPreparedDisposed,
            build.DeferredSymbols,
            build.UnmergedLineLabels);
        var registered = false;
        try
        {
            foreach (var occurrence in build.SymbolOccurrences)
            {
                _collector.RecordOccurrence(occurrence);
            }
            _testHooks?.BeforeRegistration?.Invoke();
            lock (_gate)
            {
                _live.Add(prepared);
                _preparationDiagnostics?.RecordPreparedDataPublish();
                registered = true;
            }

            _testHooks?.AfterRegistration?.Invoke(prepared);
            return prepared;
        }
        finally
        {
            if (!registered)
            {
                prepared.Dispose();
            }

            LeaveOperation();
        }
    }

    internal void ObserveGlyphFailures(PreparedSymbolTileData prepared)
        => ObserveGlyphFailures(prepared, null);

    internal void ObserveGlyphFailures(
        PreparedSymbolTileData prepared,
        IReadOnlySet<PreparedLabelIdentity>? visibleLabelIdentities, double? bucketZoom = null)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ValidateOwnedPrepared(prepared);
        if (prepared.IsDisposed || !TryEnterOperation()) return;

        var occurrences = new List<RuntimeDiagnosticOccurrence>();
        try
        {
            foreach (var label in prepared.Labels)
            {
                if (prepared.IsDisposed) break;
                if (bucketZoom.HasValue && !label.MatchesTextStep(bucketZoom.Value)) continue;
                if (visibleLabelIdentities is not null
                    && !visibleLabelIdentities.Contains(label.Identity)) continue;
                if (label.Text is null) continue;
                foreach (var request in label.Text.GlyphRequests)
                {
                    for (var index = 0; index < label.Text.CodePoints.Count; index++)
                    {
                        var codePoint = label.Text.CodePoints[index];
                        if (codePoint == 10 || !label.Text.Matches(request, index, codePoint)) continue;
                        var failure = _tryGetGlyphFailure(request.FontStack, codePoint);
                        if (failure is null)
                        {
                            break;
                        }

                        if (!prepared.TryRecordGlyphEpoch(label.Identity, request, failure.FailureEpoch))
                        {
                            break;
                        }

                        occurrences.Add(GlyphRuntimeDiagnosticFactory.Create(failure));
                        break;
                    }
                }
            }

            foreach (var occurrence in occurrences)
            {
                _collector.RecordOccurrence(occurrence);
            }
        }
        finally
        {
            LeaveOperation();
        }
    }

    internal bool TryGetGlyph(
        PreparedSymbolTileData prepared,
        IReadOnlyList<string> fontStack,
        int codePoint,
        out GlyphRecord glyph)
    {
        glyph = null!;
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(fontStack);
        if (!IsOwnedPrepared(prepared) || prepared.IsDisposed || !TryEnterOperation()) return false;

        try
        {
            if (prepared.IsDisposed || !IsOperational()) return false;
            var result = _tryGetGlyph(fontStack, codePoint);
            if (result is null && _localFrame.Value is { } frame &&
                _glyphManager.MissingGeneration(fontStack, codePoint) is { } generation)
                frame.Records.TryGetValue(new(generation, codePoint), out result);
            if (prepared.IsDisposed || result is null) return false;
            glyph = result;
            return true;
        }
        finally
        {
            LeaveOperation();
        }
    }

    /// <summary>
    /// Reads the manager's current terminal/transient failure snapshot for a
    /// canonical prepared request without awaiting or mutating manager state.
    /// This is used by frame-local working-set admission before any Ensure
    /// call is issued.
    /// </summary>
    internal bool TryGetGlyphFailure(
        PreparedGlyphRequest request,
        out GlyphFailureSnapshot failure)
    {
        ArgumentNullException.ThrowIfNull(request);
        failure = null!;
        if (!IsOperational()) return false;
        if (_testHooks?.TryGetGlyphFailure is null)
            return _glyphManager.TryGetFailure(request.FontStack, request.RepresentativeCodePoint, out failure, visible: true);
        var snapshot = _tryGetGlyphFailure(
            request.FontStack,
            request.RepresentativeCodePoint);
        if (snapshot is null) return false;
        failure = snapshot;
        return true;
    }

    internal SpriteEnsureResult? EnsureSpriteAtlasRequested(SpritePixelRatio ratio)
    {
        if (_spriteManager is null || !Enum.IsDefined(ratio)) return null;
        if (!TryEnterOperation())
        {
            return _spriteManager.GetControlState() == SpriteAssetManagerControlState.Disposed
                ? SpriteEnsureResult.Disposed(new SpriteAtlasIdentity(_resolver, _context.Base, _context.Style.Sprite!, ratio))
                : null;
        }

        try
        {
            if (!IsActive()) return SpriteEnsureResult.Disposed(
                new SpriteAtlasIdentity(_resolver, _context.Base, _context.Style.Sprite!, ratio));
            _demandDiagnostics?.RecordSpriteDemandPass();
            var result = _ensureAtlasRequested!(ratio);
            _demandDiagnostics?.RecordSpriteAdmission(result.Kind);
            return result;
        }
        finally
        {
            LeaveOperation();
        }
    }

    internal bool TryGetSprite(
        PreparedSymbolTileData prepared,
        SpritePixelRatio ratio,
        string name,
        out SpriteImageSlice slice)
    {
        slice = null!;
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(name);
        if (_spriteManager is null || !IsOwnedPrepared(prepared) || prepared.IsDisposed || !TryEnterOperation())
        {
            return false;
        }

        try
        {
            if (prepared.IsDisposed || !IsOperational()) return false;
            var result = _tryGetSprite!(ratio, name);
            if (prepared.IsDisposed || result is null) return false;
            slice = result;
            return true;
        }
        finally
        {
            LeaveOperation();
        }
    }

    internal bool IsSpriteAtlasReady(SpritePixelRatio ratio) =>
        _spriteManager is not null && _spriteManager.TryGetAtlasForTesting(ratio) is not null;

    internal SpriteLookupResult LookupSprite(PreparedSymbolTileData prepared, SpritePixelRatio ratio,
        string name, out SpriteImageSlice slice)
    {
        slice = null!;
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(name);
        if (_spriteManager is null || !IsOwnedPrepared(prepared) || prepared.IsDisposed || !TryEnterOperation())
            return SpriteLookupResult.Unavailable;
        try
        {
            if (prepared.IsDisposed || !IsOperational()) return SpriteLookupResult.Unavailable;
            var result = SpriteLookupResult.Unavailable;
            if (_spriteLookupOverride is { } lookup)
            {
                slice = lookup(ratio, name)!;
                if (slice is not null) result = SpriteLookupResult.Found;
            }
            else result = _spriteManager.LookupSprite(ratio, name, out slice);
            if (prepared.IsDisposed || !IsOperational())
            {
                slice = null!;
                return SpriteLookupResult.Unavailable;
            }
            return result;
        }
        finally { LeaveOperation(); }
    }

    internal bool TryGetSpriteFailure(SpritePixelRatio ratio, out SpriteFailureSnapshot failure)
    {
        failure = null!;
        if (_spriteManager is null || !Enum.IsDefined(ratio) || !TryEnterOperation()) return false;
        try
        {
            if (!IsOperational()) return false;
            var result = _tryGetSpriteFailure!(ratio);
            if (result is null) return false;
            failure = result;
            return true;
        }
        finally
        {
            LeaveOperation();
        }
    }

    internal void ObserveSpriteFailures(
        PreparedSymbolTileData prepared,
        SpritePixelRatio ratio,
        IReadOnlySet<PreparedLabelIdentity> frameIconIdentities)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(frameIconIdentities);
        ValidateOwnedPrepared(prepared);
        if (_spriteManager is null || prepared.IsDisposed || !TryEnterOperation()) return;

        try
        {
            var failure = _tryGetSpriteFailure!(ratio);
            if (failure is null) return;
            foreach (var label in prepared.Labels)
            {
                if (prepared.IsDisposed || !frameIconIdentities.Contains(label.Identity)) continue;
                if (!prepared.TryRecordSpriteEpoch(label.Identity, ratio, failure.FailureEpoch)) continue;
                _collector.RecordOccurrence(SpriteRuntimeDiagnosticFactory.Create(
                    failure,
                    path: $"layers[{label.Identity.DocumentLayerIndex}].layout.icon-image",
                    featureIdentity: label.Identity));
            }
        }
        finally
        {
            LeaveOperation();
        }
    }

    internal bool RecordIconCapabilityOnce(
        PreparedSymbolTileData prepared,
        PreparedLabelIdentity identity,
        SpritePixelRatio ratio,
        IconCapability capability,
        string? detail = null,
        DiagnosticDisposition disposition = DiagnosticDisposition.SkipLabel)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (!Enum.IsDefined(ratio))
        {
            throw new ArgumentOutOfRangeException(nameof(ratio), ratio, "Unknown sprite pixel ratio.");
        }

        if (!Enum.IsDefined(capability)
            || !IsOwnedPrepared(prepared)
            || prepared.IsDisposed
            || !TryEnterOperation()) return false;

        bool recorded;
        try
        {
            recorded = !prepared.IsDisposed
                && prepared.TryRecordIconCapabilityOnce(identity, ratio, capability);
        }
        finally
        {
            LeaveOperation();
        }

        if (!recorded || prepared.IsDisposed) return false;
        var message = capability switch
        {
            IconCapability.MissingSpriteRoot => "The style does not define a sprite descriptor.",
            IconCapability.MissingName => detail is null
                ? "The requested sprite image was not found."
                : $"The requested sprite image '{detail}' was not found.",
            IconCapability.UnsupportedSdf => detail is null
                ? "SDF sprite images are unsupported for raster icon drawing."
                : $"SDF sprite image '{detail}' is unsupported for raster icon drawing.",
            _ => throw new ArgumentOutOfRangeException(nameof(capability), (object)capability, "Unknown icon capability."),
        };
        _collector.RecordOccurrence(RuntimeDiagnosticOccurrence.Feature(
            new StyleDiagnostic(
                capability == IconCapability.UnsupportedSdf ? StyleErrorCode.Unsupported : StyleErrorCode.InvalidValue,
                $"layers[{identity.DocumentLayerIndex}].layout.icon-image",
                message,
                RecoveryScope.Feature,
                disposition),
            identity));
        return true;
    }

    internal bool RecordFrameCapabilityOnce(
        PreparedSymbolTileData prepared,
        PreparedLabelIdentity labelIdentity,
        FrameCapability capability)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (!Enum.IsDefined(capability))
        {
            throw new ArgumentOutOfRangeException(nameof(capability), capability, "Unknown frame capability.");
        }
        if (!IsOwnedPrepared(prepared) || prepared.IsDisposed || !TryEnterOperation()) return false;

        bool recorded;
        try
        {
            recorded = !prepared.IsDisposed && prepared.TryRecordCapabilityOnce(labelIdentity, capability);
        }
        finally
        {
            LeaveOperation();
        }

        if (!recorded || prepared.IsDisposed) return false;
        _collector.RecordOccurrence(CreateCapabilityOccurrence(labelIdentity, capability));
        return true;
    }

    /// <summary>
    /// Records the non-fatal S8b one-per-feature subset marker in the
    /// frame-local D5 trace.  Unlike a capability deferral this deliberately
    /// does not create an Unsupported/SkipLabel collector occurrence.
    /// </summary>
    internal bool RecordStraightLineSubsetOnce(
        PreparedSymbolTileData prepared,
        PreparedLabelIdentity labelIdentity,
        TilePlacement placement,
        MapPresentationOrigin origin,
        HostingFrameId hostingFrame)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (!IsOwnedPrepared(prepared) || prepared.IsDisposed || !TryEnterOperation()) return false;

        bool recorded;
        try
        {
            recorded = !prepared.IsDisposed
                && prepared.TryRecordCapabilityOnce(labelIdentity, FrameCapability.StraightOnePerFeatureSubset);
        }
        finally
        {
            LeaveOperation();
        }

        if (!recorded || prepared.IsDisposed) return false;
        LabelPathCollector?.RecordFrame(
            hostingFrame,
            LabelDiagnosticOutcome.Reached,
            LabelDiagnosticReason.StraightOnePerFeatureSubset,
            label: new LabelTraceId(labelIdentity, placement, origin, LabelRole.Text),
            detail: "one straight text label per feature; spacing/curved/line-center deferred");
        return true;
    }

    internal bool RecordStraightLineSubsetOnce(
        PreparedSymbolTileData prepared,
        PreparedLabelIdentity labelIdentity,
        TilePlacement placement,
        MapPresentationOrigin origin,
        LabelPathPresentationLease presentationLease)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(presentationLease);
        if (!IsOwnedPrepared(prepared) || prepared.IsDisposed || !TryEnterOperation()) return false;

        bool recorded;
        try
        {
            recorded = !prepared.IsDisposed
                && prepared.TryRecordCapabilityOnce(labelIdentity, FrameCapability.StraightOnePerFeatureSubset);
        }
        finally
        {
            LeaveOperation();
        }

        if (!recorded || prepared.IsDisposed) return false;
        LabelPathCollector?.RecordFrame(
            presentationLease,
            LabelDiagnosticOutcome.Reached,
            LabelDiagnosticReason.StraightOnePerFeatureSubset,
            label: new LabelTraceId(labelIdentity, placement, origin, LabelRole.Text),
            detail: "one straight text label per feature; spacing/curved/line-center deferred");
        return true;
    }

    /// <summary>
    /// Records the non-fatal S8c-1 repeated-per-part subset marker in the
    /// frame-local D5 trace.  It is deliberately separate from runtime
    /// Unsupported/SkipLabel occurrences.  The exact-lease overload uses a
    /// weak, bounded prepared-owned marker keyed by label identity and lease;
    /// the legacy frame-id overload retains its established prepared-lifetime
    /// behavior for compatibility callers.
    /// </summary>
    internal bool RecordRepeatedLineSubsetOnce(
        PreparedSymbolTileData prepared,
        PreparedLabelIdentity labelIdentity,
        TilePlacement placement,
        MapPresentationOrigin origin,
        HostingFrameId hostingFrame)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (!IsOwnedPrepared(prepared) || prepared.IsDisposed || !TryEnterOperation()) return false;

        bool recorded;
        try
        {
            recorded = !prepared.IsDisposed
                && prepared.TryRecordCapabilityOnce(labelIdentity, FrameCapability.RepeatedPerPartSubset);
        }
        finally
        {
            LeaveOperation();
        }

        if (!recorded || prepared.IsDisposed) return false;
        LabelPathCollector?.RecordFrame(
            hostingFrame,
            LabelDiagnosticOutcome.Reached,
            LabelDiagnosticReason.RepeatedPerPartSubset,
            label: new LabelTraceId(labelIdentity, placement, origin, LabelRole.Text),
            detail: "repeated straight text per source part; tile/wrap cross-frame phase is S8c-2");
        return true;
    }

    internal bool RecordRepeatedLineSubsetOnce(
        PreparedSymbolTileData prepared,
        PreparedLabelIdentity labelIdentity,
        TilePlacement placement,
        MapPresentationOrigin origin,
        LabelPathPresentationLease presentationLease)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(presentationLease);
        if (!IsOwnedPrepared(prepared) || prepared.IsDisposed || !TryEnterOperation()) return false;

        bool recorded;
        try
        {
            recorded = !prepared.IsDisposed
                && prepared.TryRecordRepeatedLineSubsetOnce(labelIdentity, presentationLease);
        }
        finally
        {
            LeaveOperation();
        }

        if (!recorded || prepared.IsDisposed) return false;
        LabelPathCollector?.RecordFrame(
            presentationLease,
            LabelDiagnosticOutcome.Reached,
            LabelDiagnosticReason.RepeatedPerPartSubset,
            label: new LabelTraceId(labelIdentity, placement, origin, LabelRole.Text),
            detail: "repeated straight text per source part; tile/wrap cross-frame phase is S8c-2");
        return true;
    }

    internal bool IsOwnedPrepared(PreparedSymbolTileData prepared) =>
        prepared is not null && ReferenceEquals(prepared.OwnerToken, _ownerToken);

    /// <summary>
    /// Schedules the frame's visible glyph demand as one identity-wide pass.
    /// Prepared tiles are only read/captured here; resolver work, callbacks and
    /// manager invalidation all remain outside the runtime gate owned by S5.
    /// </summary>
    internal int EnsureVisibleGlyphDemands(
        IReadOnlyList<VisibleGlyphDemand> demands,
        int maxRetryAttempts = 32)
    {
        ArgumentNullException.ThrowIfNull(demands);
        if (maxRetryAttempts is < 1 or > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetryAttempts), maxRetryAttempts, "Attempts must be in [1, 32].");
        }

        _glyphManager.FinishVisiblePass();
        if (demands.Count == 0 || !TryEnterOperation()) return 0;

        try
        {
            _demandDiagnostics?.RecordGlyphDemand(demands.Count, 0);
            var groups = new Dictionary<PreparedGlyphRequest, VisibleDemandGroup>();
            foreach (var demand in demands)
            {
                ArgumentNullException.ThrowIfNull(demand.Prepared);
                ArgumentNullException.ThrowIfNull(demand.Request);
                if (!IsOwnedPrepared(demand.Prepared))
                {
                    throw new ArgumentException("Prepared data belongs to another runtime.", nameof(demands));
                }

                var capturedIndex = demand.RequestIndex;
                if (groups.TryGetValue(demand.Request, out var group)
                    && group.ContainsOwner(demand.Prepared, capturedIndex))
                {
                    // Add already keeps the first successful state for this
                    // owner. Do not recapture state which it would discard.
                    continue;
                }
                _testHooks?.BeforeVisibleGlyphStateCapture?.Invoke();
                if (!demand.Prepared.TryCaptureRequestStateAtIndex(
                        demand.Request,
                        capturedIndex,
                        out var retryState))
                {
                    continue;
                }

                if (group is null)
                {
                    group = new VisibleDemandGroup(demand.Request);
                    groups.Add(demand.Request, group);
                }

                group.Add(demand.Prepared, capturedIndex, retryState);
            }

            _demandDiagnostics?.RecordGlyphDistinctIdentities(groups.Count);
            if (groups.Count == 0) return 0;

            var ordered = groups.Values
                .OrderBy(static group => group.StableKey, StringComparer.Ordinal)
                .ToArray();
            var retryGroups = ordered
                .Where(static group => group.HasRetryOwner)
                .ToArray();
            var selectedRetry = SelectVisibleRetryGroups(retryGroups, maxRetryAttempts);
            var selected = new List<VisibleDemandGroup>(selectedRetry.Length + ordered.Length);
            selected.AddRange(selectedRetry);
            // A retry identity is exclusive to the retry pass.  New demand is
            // appended in the same stable order and is therefore never able to
            // bypass the frame-wide retry cap.
            foreach (var group in ordered)
            {
                if (!group.HasRetryOwner) selected.Add(group);
            }

            var retryAttempts = 0;
            foreach (var group in selected)
            {
                if (!TryAcquireIdentityClaim(group.Request, out var identityClaim)
                    || identityClaim is null)
                {
                    // Another frame owns this identity's retry/new wave.  It
                    // remains Retry (when applicable) and is never admitted
                    // through the New pass by this frame.
                    continue;
                }

                var permits = new List<PreparedSymbolTileData.RetryPermit>();
                try
                {
                    try
                    {
                        // A request owned by another frame is still Retry,
                        // never New.  Leave it for the owner holding the
                        // in-flight permit and keep this frame non-duplicating.
                        if (group.HasRetryInFlightOwner) continue;

                        foreach (var owner in group.Owners)
                        {
                            if (owner.RetryState != PreparedRequestRetryState.RetryAvailable) continue;
                            if (owner.Prepared.TryAcquireRetryPermit(owner.RequestIndex, out var permit)
                                && permit is not null)
                            {
                                owner.Permit = permit;
                                permits.Add(permit);
                            }
                        }

                        // A retry identity with no live permit belongs to another
                        // concurrent frame (or was disposed).  It must not be
                        // silently reclassified as New.
                        if (group.HasRetryOwner && permits.Count == 0) continue;

                        var result = _ensureRangeRequested(
                            group.Request.FontStack,
                            group.Request.RepresentativeCodePoint);
                        _demandDiagnostics?.RecordGlyphAdmission(result);
                        if (group.HasRetryOwner) retryAttempts++;
                        RecordVisibleEnsureState(group.Request, result);

                        foreach (var owner in group.Owners)
                        {
                            if (owner.Permit is not null)
                            {
                                owner.Permit.Complete(result);
                            }
                            else if (result == GlyphEnsureResult.SuppressedRetryRequired)
                            {
                                // Only visible owners captured in this frame may
                                // receive a new external retry flag.
                                owner.Prepared.TrySetRetryRequired(owner.RequestIndex);
                            }
                        }

                        if (result is GlyphEnsureResult.EpochExhausted or GlyphEnsureResult.Disposed)
                        {
                            RetireAllRetries();
                            break;
                        }

                        if (result is not GlyphEnsureResult.Accepted
                            and not GlyphEnsureResult.AlreadyTracked
                            and not GlyphEnsureResult.SuppressedQueuedInternally
                            and not GlyphEnsureResult.SuppressedRetryRequired)
                        {
                            throw new InvalidOperationException("Unknown glyph ensure result.");
                        }
                    }
                    finally
                    {
                        foreach (var permit in permits) permit.Release();
                    }
                }
                finally
                {
                    identityClaim.Release();
                }
            }

            return retryAttempts;
        }
        finally
        {
            LeaveOperation();
        }
    }

    private VisibleDemandGroup[] SelectVisibleRetryGroups(
        VisibleDemandGroup[] retryGroups,
        int maxRetryAttempts)
    {
        if (retryGroups.Length == 0) return Array.Empty<VisibleDemandGroup>();

        var count = Math.Min(maxRetryAttempts, retryGroups.Length);
        int start;
        lock (_gate)
        {
            start = _visibleRetryCursor % retryGroups.Length;
            _visibleRetryCursor = (start + count) % retryGroups.Length;
        }

        var selected = new VisibleDemandGroup[count];
        for (var index = 0; index < count; index++)
        {
            selected[index] = retryGroups[(start + index) % retryGroups.Length];
        }

        return selected;
    }

    private void RecordVisibleEnsureState(
        PreparedGlyphRequest request,
        GlyphEnsureResult result)
    {
        _labelPathCollector?.RecordAssetState(
            request.Identity,
            result switch
            {
                GlyphEnsureResult.SuppressedRetryRequired => LabelDiagnosticReason.Pending,
                GlyphEnsureResult.EpochExhausted or GlyphEnsureResult.Disposed => LabelDiagnosticReason.Failure,
                _ => LabelDiagnosticReason.Pending,
            },
            result switch
            {
                GlyphEnsureResult.Accepted
                    or GlyphEnsureResult.AlreadyTracked
                    or GlyphEnsureResult.SuppressedQueuedInternally
                    => LabelDiagnosticOutcome.Accepted,
                _ => LabelDiagnosticOutcome.Reached,
            });
    }

    private bool TryAcquireIdentityClaim(
        PreparedGlyphRequest request,
        out IdentityEnsureClaim? claim)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            claim = null;
            if (_state == RuntimeState.Disposed
                || _activeIdentityClaims.ContainsKey(request)) return false;

            var claimId = checked(++_nextIdentityClaimId);
            _activeIdentityClaims.Add(request, claimId);
            claim = new IdentityEnsureClaim(this, request, claimId);
            return true;
        }
    }

    private void ReleaseIdentityClaim(
        PreparedGlyphRequest request,
        long claimId)
    {
        lock (_gate)
        {
            if (_activeIdentityClaims.TryGetValue(request, out var activeId)
                && activeId == claimId)
            {
                _activeIdentityClaims.Remove(request);
            }
        }
    }

    private sealed class IdentityEnsureClaim(
        SymbolPreparationRuntime owner,
        PreparedGlyphRequest request,
        long claimId) : IDisposable
    {
        private int _released;

        internal void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            owner.ReleaseIdentityClaim(request, claimId);
        }

        public void Dispose() => Release();
    }

    private sealed class VisibleDemandGroup(PreparedGlyphRequest request)
    {
        private readonly List<VisibleDemandOwner> _owners = [];
        private readonly HashSet<PreparedGlyphRequestOwnerKey> _ownerKeys = [];

        internal PreparedGlyphRequest Request { get; } = request;
        internal string StableKey
        {
            get
            {
                var builder = new System.Text.StringBuilder();
                builder.Append(Request.FontStack.Count).Append(';');
                foreach (var name in Request.FontStack)
                {
                    builder.Append(name.Length).Append(':').Append(name);
                }

                builder.Append(Request.Range.Length).Append(':').Append(Request.Range);
                return builder.ToString();
            }
        }
        internal IReadOnlyList<VisibleDemandOwner> Owners => _owners;
        internal bool HasRetryOwner => _owners.Any(static owner => owner.RetryState != PreparedRequestRetryState.None);
        internal bool HasRetryInFlightOwner => _owners.Any(static owner =>
            owner.RetryState == PreparedRequestRetryState.RetryInFlight);

        internal bool ContainsOwner(PreparedSymbolTileData prepared, int requestIndex) =>
            _ownerKeys.Contains(new PreparedGlyphRequestOwnerKey(prepared, requestIndex));

        internal void Add(
            PreparedSymbolTileData prepared,
            int requestIndex,
            PreparedRequestRetryState retryState)
        {
            var key = new PreparedGlyphRequestOwnerKey(prepared, requestIndex);
            if (!_ownerKeys.Add(key)) return;
            _owners.Add(new VisibleDemandOwner(prepared, requestIndex, retryState));
        }
    }

    private sealed class VisibleDemandOwner(
        PreparedSymbolTileData prepared,
        int requestIndex,
        PreparedRequestRetryState retryState)
    {
        internal PreparedSymbolTileData Prepared { get; } = prepared;
        internal int RequestIndex { get; } = requestIndex;
        internal PreparedRequestRetryState RetryState { get; } = retryState;
        internal PreparedSymbolTileData.RetryPermit? Permit { get; set; }
    }

    private readonly record struct PreparedGlyphRequestOwnerKey(
        PreparedSymbolTileData Prepared,
        int RequestIndex);

    /// <summary>Retries at most 32 prepared, externally suppressed requests.</summary>
    internal int RetrySuppressedRanges(
        IReadOnlyList<PreparedSymbolTileData> visiblePreparedTiles,
        int maxAttempts = 32)
    {
        ArgumentNullException.ThrowIfNull(visiblePreparedTiles);
        if (maxAttempts is < 1 or > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), maxAttempts, "Attempts must be in [1, 32].");
        }

        ValidateVisiblePrepared(visiblePreparedTiles);
        if (visiblePreparedTiles.Count == 0 || !TryEnterOperation()) return 0;

        try
        {
            var attempts = 0;
            if (_glyphManager.GetControlState() is not GlyphAssetManagerControlState.Active)
            {
                RetireAllRetries();
                return 0;
            }

            var tileCount = visiblePreparedTiles.Count;
            var start = _retryTileCursor % tileCount;
            var attemptedByTile = new Dictionary<PreparedSymbolTileData, HashSet<int>>(
                ReferenceComparer<PreparedSymbolTileData>.Instance);
            while (attempts < maxAttempts)
            {
                (PreparedSymbolTileData Tile, PreparedSymbolTileData.RetryPermit Permit)? candidate = null;
                var found = false;
                for (var offset = 0; offset < tileCount && !found; offset++)
                {
                    var tile = visiblePreparedTiles[(start + offset) % tileCount];
                    if (!attemptedByTile.TryGetValue(tile, out var excluded))
                    {
                        excluded = [];
                        attemptedByTile.Add(tile, excluded);
                    }

                    if (!tile.TryAcquireRetryPermit(excluded, out var permit) || permit is null) continue;
                    excluded.Add(permit.Index);
                    candidate = (tile, permit);
                    found = true;
                    _retryTileCursor = (start + offset + 1) % tileCount;
                    start = _retryTileCursor;
                }

                if (!found) break;
                var selected = candidate!.Value;
                var request = selected.Tile.GetRequest(selected.Permit.Index);
                if (!TryAcquireIdentityClaim(request, out var identityClaim)
                    || identityClaim is null)
                {
                    selected.Permit.Release();
                    continue;
                }

                try
                {
                    attempts++;
                    _testHooks?.AfterRetryPermitAcquired?.Invoke(selected.Permit);
                    var result = _ensureRangeRequested(
                        request.FontStack,
                        request.RepresentativeCodePoint);
                    _demandDiagnostics?.RecordGlyphAdmission(result);
                    selected.Permit.Complete(result);
                    if (result is GlyphEnsureResult.EpochExhausted or GlyphEnsureResult.Disposed)
                    {
                        RetireAllRetries();
                        return attempts;
                    }

                    if (result is not GlyphEnsureResult.Accepted
                        and not GlyphEnsureResult.AlreadyTracked
                        and not GlyphEnsureResult.SuppressedQueuedInternally
                        and not GlyphEnsureResult.SuppressedRetryRequired)
                    {
                        throw new InvalidOperationException("Unknown glyph ensure result.");
                    }
                }
                finally
                {
                    identityClaim.Release();
                    selected.Permit.Release();
                }
            }

            return attempts;
        }
        finally
        {
            LeaveOperation();
        }
    }

    /// <summary>Synchronously requests disposal; it never waits for cleanup.</summary>
    internal void RequestDispose()
    {
        var start = false;
        PreparedSymbolTileData[]? forceRelease = null;
        lock (_gate)
        {
            if (_state == RuntimeState.Disposed)
            {
                if (_live.Count > 0)
                {
                    forceRelease = _live.ToArray();
                    _live.Clear();
                }
            }
            else if (_state == RuntimeState.Disposing)
            {
                return;
            }
            else
            {
                if (_state == RuntimeState.ExternalRetiring)
                {
                    _forceReleaseAfterExternal = true;
                }
                _state = RuntimeState.Disposing;
                if (_activeOperations == 0 && !_managerDisposeStarted)
                {
                    _managerDisposeStarted = true;
                    start = true;
                }
            }
        }

        if (forceRelease is not null)
        {
            _preparationDiagnostics?.RecordPreparedDataRetirement(forceRelease.Length);
            foreach (var prepared in forceRelease)
            {
                try { prepared.Dispose(); }
                catch (Exception exception) when (!IsProcessFatal(exception)) { }
            }
        }

        if (start) StartManagerDispose();
    }

    /// <summary>
    /// Retires this runtime as an externally-owned binding generation. Unlike
    /// the final <see cref="DisposeAsync"/> path it does not force-dispose
    /// prepared payloads; the tile/cache owner remains responsible for them.
    /// </summary>
    internal void RequestExternalRetirement()
    {
        var start = false;
        lock (_gate)
        {
            if (_state is RuntimeState.ExternalRetiring or RuntimeState.Disposing or RuntimeState.Disposed)
            {
                return;
            }

            _state = RuntimeState.ExternalRetiring;
            if (_activeOperations == 0 && !_managerDisposeStarted)
            {
                _managerDisposeStarted = true;
                start = true;
            }
        }

        if (start) StartExternalManagerDispose();
    }

    public ValueTask DisposeAsync()
    {
        RequestDispose();
        return new ValueTask(_disposeCompletion.Task);
    }

    private PreparedBuild BuildPrepared(
        string sourceId,
        TileId tile,
        DecodedVectorTile decoded,
        TileContentRevision contentRevision,
        LabelPathPreparationScope? pathScope)
    {
        if (pathScope is null)
        {
            return BuildPreparedWithoutDiagnostics(sourceId, tile, decoded, contentRevision);
        }

        var labels = new List<PreparedLabelData>();
        var unmergedLineLabels = new List<PreparedLabelData>();
        var requests = new List<PreparedGlyphRequest>();
        var deferredSymbols = new List<PreparedDeferredSymbolData>();
        var requestMap = new Dictionary<PreparedGlyphRequest, PreparedGlyphRequest>();
        var requestIndex = new Dictionary<PreparedGlyphRequest, int>();
        var occurrences = new List<RuntimeDiagnosticOccurrence>();

        foreach (var layer in _context.Style.Layers)
        {
            if (layer.Type != StyleLayerType.Symbol) continue;

            var layerTrace = new LayerTraceId(
                pathScope?.Identity ?? new PreparationScopeId(sourceId, tile, contentRevision, _context.Style.Revision),
                layer.Id,
                layer.DocumentLayerIndex,
                layer.SourceLayer);
            pathScope?.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D1Style,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.None,
                preparation: layerTrace.Preparation,
                layer: layerTrace,
                detail: $"type={layer.Type};source={layer.SourceId};source-layer={layer.SourceLayer}"));

            if (!string.Equals(layer.SourceId, sourceId, StringComparison.Ordinal))
            {
                pathScope?.Record(new LabelPathDiagnosticEvent(
                    0,
                    LabelDiagnosticStage.D2SourceFeature,
                    LabelDiagnosticOutcome.Terminal,
                    LabelDiagnosticReason.SourceMismatch,
                    preparation: layerTrace.Preparation,
                    layer: layerTrace));
                continue;
            }

            var matchedSourceLayer = false;
            for (var decodedOrdinal = 0; decodedOrdinal < decoded.Layers.Count; decodedOrdinal++)
            {
                var decodedLayer = decoded.Layers[decodedOrdinal];
                var decodedTrace = new DecodedLayerTraceId(
                    layerTrace.Preparation,
                    decodedOrdinal,
                    decodedLayer.Name);
                pathScope?.Record(new LabelPathDiagnosticEvent(
                    0,
                    LabelDiagnosticStage.D2SourceFeature,
                    LabelDiagnosticOutcome.Reached,
                    LabelDiagnosticReason.None,
                    preparation: layerTrace.Preparation,
                    layer: layerTrace,
                    decodedLayer: decodedTrace));
                if (!string.Equals(decodedLayer.Name, layer.SourceLayer, StringComparison.Ordinal)) continue;
                matchedSourceLayer = true;
                if (decodedLayer.Features.Count == 0)
                {
                    pathScope?.Record(new LabelPathDiagnosticEvent(
                        0,
                        LabelDiagnosticStage.D2SourceFeature,
                        LabelDiagnosticOutcome.Terminal,
                        LabelDiagnosticReason.SourceLayerMatchedFeatureCountZero,
                        preparation: layerTrace.Preparation,
                        layer: layerTrace,
                        decodedLayer: decodedTrace));
                }
                var labelStart = labels.Count;
                for (var featureOrdinal = 0; featureOrdinal < decodedLayer.Features.Count; featureOrdinal++)
                {
                    var feature = decodedLayer.Features[featureOrdinal];
                    var featureTrace = new FeatureTraceId(layerTrace, featureOrdinal);
                    if (!layer.MatchesForPreparation(feature))
                    {
                        pathScope?.Record(new LabelPathDiagnosticEvent(
                            0,
                            LabelDiagnosticStage.D2SourceFeature,
                            LabelDiagnosticOutcome.Terminal,
                            LabelDiagnosticReason.FilterFalse,
                            preparation: layerTrace.Preparation,
                            layer: layerTrace,
                            decodedLayer: decodedTrace,
                            feature: featureTrace));
                        continue;
                    }

                    if (TryGetLineGeometry(feature.Geometry, out var lineGeometry, out var polygonRings))
                    {
                        var stops = layer.Symbol!.TextField.ZoomStops;
                        for (int step = 0; step < Math.Max(1, stops.Count); step++)
                        {
                            var line = PrepareLine(
                                stops.Count == 0 ? 0 : stops[step],
                                layer,
                                feature,
                                lineGeometry,
                                polygonRings,
                                decodedLayer.Extent,
                                featureOrdinal,
                                sourceId,
                                tile,
                                contentRevision,
                                requestMap,
                                requestIndex,
                                requests,
                                pathScope,
                                layerTrace,
                                decodedTrace,
                                featureTrace);
                            occurrences.AddRange(line.Occurrences);
                            if (line.Label is not null)
                            {
                                line.Label.TextStep = step;
                                labels.Add(line.Label);
                            }
                            if (line.Deferred is not null) deferredSymbols.Add(line.Deferred);
                        }
                        continue;
                    }

                    if (feature.Geometry is not MvtPointGeometry points)
                    {
                        pathScope?.Record(new LabelPathDiagnosticEvent(
                            0,
                            LabelDiagnosticStage.D2SourceFeature,
                            LabelDiagnosticOutcome.Terminal,
                            LabelDiagnosticReason.UnsupportedGeometry,
                            preparation: layerTrace.Preparation,
                            layer: layerTrace,
                            decodedLayer: decodedTrace,
                            feature: featureTrace));
                        continue;
                    }

                    for (var pointOrdinal = 0; pointOrdinal < points.Points.Count; pointOrdinal++)
                    {
                        var stops = layer.Symbol!.TextField.ZoomStops;
                        for (int step = 0; step < Math.Max(1, stops.Count); step++)
                        {
                            var candidate = PreparePoint(
                                stops.Count == 0 ? 0 : stops[step],
                                layer,
                                feature,
                                points.Points[pointOrdinal],
                                decodedLayer.Extent,
                                featureOrdinal,
                                pointOrdinal,
                                sourceId,
                                tile,
                                contentRevision,
                                requestMap,
                                requestIndex,
                                requests,
                                pathScope,
                                decodedTrace,
                                featureTrace);
                            if (candidate is null) continue;
                            occurrences.AddRange(candidate.Occurrences);
                            if (candidate.Label is not null)
                            {
                                candidate.Label.TextStep = step;
                                labels.Add(candidate.Label);
                            }
                        }
                    }
                }
                unmergedLineLabels.AddRange(labels.Skip(labelStart).Where(static label =>
                    label.Geometry.Kind == PreparedLabelGeometry.GeometryKind.Line));
                if (!layer.Filter.Dependencies.HasFlag(StyleDependencies.Zoom) && layer.Symbol!.TextField.ZoomStops.Count == 0)
                    PreparedLineMerger.Merge(labels, labelStart, tile.Z);
            }

            if (!matchedSourceLayer)
            {
                pathScope?.Record(new LabelPathDiagnosticEvent(
                    0,
                    LabelDiagnosticStage.D2SourceFeature,
                    LabelDiagnosticOutcome.Terminal,
                    LabelDiagnosticReason.SourceLayerAbsent,
                    preparation: layerTrace.Preparation,
                    layer: layerTrace));
            }
        }

        if (requests.Count > 0 && _context.Style.Glyphs is null)
        {
            throw new InvalidOperationException("The style does not define a glyphs descriptor.");
        }

        return new PreparedBuild(labels, requests, requestIndex, occurrences, deferredSymbols, unmergedLineLabels);
    }

    private PreparedBuild BuildPreparedWithoutDiagnostics(
        string sourceId,
        TileId tile,
        DecodedVectorTile decoded,
        TileContentRevision contentRevision)
    {
        var labels = new List<PreparedLabelData>();
        var unmergedLineLabels = new List<PreparedLabelData>();
        var requests = new List<PreparedGlyphRequest>();
        var deferredSymbols = new List<PreparedDeferredSymbolData>();
        var requestMap = new Dictionary<PreparedGlyphRequest, PreparedGlyphRequest>();
        var requestIndex = new Dictionary<PreparedGlyphRequest, int>();
        var occurrences = new List<RuntimeDiagnosticOccurrence>();

        foreach (var layer in _context.Style.Layers)
        {
            if (layer.Type != StyleLayerType.Symbol
                || !string.Equals(layer.SourceId, sourceId, StringComparison.Ordinal)) continue;

            foreach (var decodedLayer in decoded.Layers)
            {
                if (!string.Equals(decodedLayer.Name, layer.SourceLayer, StringComparison.Ordinal)) continue;
                var labelStart = labels.Count;
                for (var featureOrdinal = 0; featureOrdinal < decodedLayer.Features.Count; featureOrdinal++)
                {
                    var feature = decodedLayer.Features[featureOrdinal];
                    if (!layer.MatchesForPreparation(feature)) continue;

                    if (TryGetLineGeometry(feature.Geometry, out var lineGeometry, out var polygonRings))
                    {
                        var stops = layer.Symbol!.TextField.ZoomStops;
                        for (int step = 0; step < Math.Max(1, stops.Count); step++)
                        {
                            var line = PrepareLine(
                                stops.Count == 0 ? 0 : stops[step],
                                layer,
                                feature,
                                lineGeometry,
                                polygonRings,
                                decodedLayer.Extent,
                                featureOrdinal,
                                sourceId,
                                tile,
                                contentRevision,
                                requestMap,
                                requestIndex,
                                requests,
                                pathScope: null,
                                layerTrace: null,
                                decodedTrace: null,
                                featureTrace: null);
                            occurrences.AddRange(line.Occurrences);
                            if (line.Label is not null)
                            {
                                line.Label.TextStep = step;
                                labels.Add(line.Label);
                            }
                            if (line.Deferred is not null) deferredSymbols.Add(line.Deferred);
                        }
                        continue;
                    }

                    if (feature.Geometry is not MvtPointGeometry points) continue;

                    for (var pointOrdinal = 0; pointOrdinal < points.Points.Count; pointOrdinal++)
                    {
                        var stops = layer.Symbol!.TextField.ZoomStops;
                        for (int step = 0; step < Math.Max(1, stops.Count); step++)
                        {
                            var candidate = PreparePointWithoutDiagnostics(
                                stops.Count == 0 ? 0 : stops[step],
                                layer,
                                feature,
                                points.Points[pointOrdinal],
                                decodedLayer.Extent,
                                featureOrdinal,
                                pointOrdinal,
                                sourceId,
                                tile,
                                contentRevision,
                                requestMap,
                                requestIndex,
                                requests);
                            if (candidate is null) continue;
                            occurrences.AddRange(candidate.Occurrences);
                            if (candidate.Label is not null)
                            {
                                candidate.Label.TextStep = step;
                                labels.Add(candidate.Label);
                            }
                        }
                    }
                }
                unmergedLineLabels.AddRange(labels.Skip(labelStart).Where(static label =>
                    label.Geometry.Kind == PreparedLabelGeometry.GeometryKind.Line));
                if (!layer.Filter.Dependencies.HasFlag(StyleDependencies.Zoom) && layer.Symbol!.TextField.ZoomStops.Count == 0)
                    PreparedLineMerger.Merge(labels, labelStart, tile.Z);
            }
        }

        if (requests.Count > 0 && _context.Style.Glyphs is null)
        {
            throw new InvalidOperationException("The style does not define a glyphs descriptor.");
        }

        return new PreparedBuild(labels, requests, requestIndex, occurrences, deferredSymbols, unmergedLineLabels);
    }

    private static bool TryGetLineGeometry(
        MvtGeometry geometry,
        out IReadOnlyList<IReadOnlyList<TileLocalPoint>> lineGeometry,
        out bool polygonRings)
    {
        if (geometry is MvtLineGeometry line)
        {
            lineGeometry = line.Lines;
            polygonRings = false;
            return true;
        }

        if (geometry is MvtPolygonGeometry polygon)
        {
            var rings = new List<IReadOnlyList<TileLocalPoint>>();
            foreach (var item in polygon.Polygons)
            {
                rings.Add(CloseRing(item.Exterior));
                foreach (var hole in item.Holes) rings.Add(CloseRing(hole));
            }

            lineGeometry = rings.AsReadOnly();
            polygonRings = true;
            return true;
        }

        lineGeometry = null!;
        polygonRings = false;
        return false;

        static IReadOnlyList<TileLocalPoint> CloseRing(IReadOnlyList<TileLocalPoint> ring)
        {
            var closed = new TileLocalPoint[ring.Count + 1];
            for (var index = 0; index < ring.Count; index++) closed[index] = ring[index];
            closed[^1] = ring[0];
            return Array.AsReadOnly(closed);
        }
    }

    private PointBuild? PreparePoint(
        double textZoom,
        CompiledLayer layer,
        DecodedFeature feature,
        TileLocalPoint anchor,
        uint extent,
        int featureOrdinal,
        int pointOrdinal,
        string sourceId,
        TileId tile,
        TileContentRevision contentRevision,
        Dictionary<PreparedGlyphRequest, PreparedGlyphRequest> requestMap,
        Dictionary<PreparedGlyphRequest, int> requestIndex,
        List<PreparedGlyphRequest> requests,
        LabelPathPreparationScope? pathScope,
        DecodedLayerTraceId decodedTrace,
        FeatureTraceId featureTrace)
    {
        _preparationDiagnostics?.RecordPointPreparationInvocation();
        var symbol = layer.Symbol ?? throw new InvalidOperationException("Symbol layer has no symbol model.");
        var context = new StyleEvaluationContext(double.IsNegativeInfinity(textZoom) ? double.MinValue : textZoom, feature);
        var failures = new List<RuntimeDiagnosticOccurrence>();
        PreparedTextData? text = null;

        var textField = EvaluateText(symbol.TextField, context, out var formatted);
        pathScope?.Record(new LabelPathDiagnosticEvent(
            0,
            LabelDiagnosticStage.D3Evaluation,
            textField.IsSuccess ? LabelDiagnosticOutcome.Reached : LabelDiagnosticOutcome.Terminal,
            textField.IsSuccess ? LabelDiagnosticReason.None : LabelDiagnosticReason.EvaluationFailure,
            preparation: featureTrace.Layer.Preparation,
            layer: featureTrace.Layer,
            decodedLayer: decodedTrace,
            feature: featureTrace,
            detail: $"role=text;failure={textField.Failure}"));
        if (textField.IsSuccess)
        {
            var font = EvaluateFeatureOnly(symbol.TextFont, context);
            var transform = EvaluateFeatureOnly(symbol.TextTransform, context);
            pathScope?.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D3Evaluation,
                font.IsSuccess && transform.IsSuccess
                    ? LabelDiagnosticOutcome.Reached
                    : LabelDiagnosticOutcome.Terminal,
                font.IsSuccess && transform.IsSuccess
                    ? LabelDiagnosticReason.None
                    : LabelDiagnosticReason.EvaluationFailure,
                preparation: featureTrace.Layer.Preparation,
                layer: featureTrace.Layer,
                decodedLayer: decodedTrace,
                feature: featureTrace,
                detail: "role=text-style"));
            if (!font.IsSuccess)
            {
                failures.Add(SymbolRuntimeDiagnosticFactory.Create(
                    layer.DocumentLayerIndex, SymbolDiagnosticRole.Text, font.Failure));
            }
            else if (!transform.IsSuccess)
            {
                failures.Add(SymbolRuntimeDiagnosticFactory.Create(
                    layer.DocumentLayerIndex, SymbolDiagnosticRole.Text, transform.Failure));
            }
            else
            {
                var resolved = ResolveText(textField.Value, formatted, transform.Value, font.Value, out var fonts);
                pathScope?.Record(new LabelPathDiagnosticEvent(
                    0,
                    LabelDiagnosticStage.D3Evaluation,
                    LabelDiagnosticOutcome.Reached,
                    LabelDiagnosticReason.None,
                    preparation: featureTrace.Layer.Preparation,
                    layer: featureTrace.Layer,
                    decodedLayer: decodedTrace,
                    feature: featureTrace,
                    resolvedText: resolved));
                var codePoints = EnumerateScalars(resolved);
                var vertical = symbol.VerticalPointText && VerticalPointText.HasUprightCharacter(codePoints);
                if (vertical) codePoints = VerticalPointText.ReplacePunctuation(codePoints);
                var labelRequests = new List<PreparedGlyphRequest>();
                var seen = new HashSet<PreparedGlyphRequest>();
                for (int index = 0; index < codePoints.Count; index++)
                {
                    var codePoint = codePoints[index];
                    if (codePoint == 0x000A) continue;
                    var request = new PreparedGlyphRequest(
                        fonts?[index] ?? font.Value,
                        GlyphAssetManager.GenerateRange(codePoint),
                        codePoint);
                    if (!seen.Add(request)) continue;
                    if (!requestMap.TryGetValue(request, out var canonical))
                    {
                        canonical = request;
                        requestMap.Add(request, canonical);
                        requestIndex.Add(canonical, requests.Count);
                        requests.Add(canonical);
                    }
                    labelRequests.Add(canonical);
                }

                text = new PreparedTextData(resolved, codePoints, font.Value, labelRequests, vertical, fonts);
            }
        }
        else
        {
            failures.Add(SymbolRuntimeDiagnosticFactory.Create(
                layer.DocumentLayerIndex, SymbolDiagnosticRole.Text, textField.Failure));
        }

        PreparedIconValue icon;
        var iconRequested = false;
        if ((symbol.IconImage.Dependencies & StyleDependencies.Zoom) != 0)
        {
            icon = PreparedIconValue.DeferredCamera;
            iconRequested = true;
            pathScope?.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D3Evaluation,
                LabelDiagnosticOutcome.Reached,
                LabelDiagnosticReason.DeferredCameraIcon,
                preparation: featureTrace.Layer.Preparation,
                layer: featureTrace.Layer,
                decodedLayer: decodedTrace,
                feature: featureTrace,
                detail: "role=icon;camera-deferred"));
        }
        else
        {
            var image = symbol.IconImage.Evaluate(context);
            pathScope?.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D3Evaluation,
                image.IsSuccess ? LabelDiagnosticOutcome.Reached : LabelDiagnosticOutcome.Terminal,
                image.IsSuccess ? LabelDiagnosticReason.None : LabelDiagnosticReason.EvaluationFailure,
                preparation: featureTrace.Layer.Preparation,
                layer: featureTrace.Layer,
                decodedLayer: decodedTrace,
                feature: featureTrace,
                detail: "role=icon"));
            if (!image.IsSuccess)
            {
                failures.Add(SymbolRuntimeDiagnosticFactory.Create(
                    layer.DocumentLayerIndex, SymbolDiagnosticRole.Icon, image.Failure));
                icon = PreparedIconValue.None;
                iconRequested = true;
            }
            else
            {
                icon = PreparedIconValue.Resolved(image.Value);
                iconRequested = image.Value.Length > 0;
            }
        }

        if (text is null && !iconRequested)
        {
            pathScope?.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D4Prepared,
                LabelDiagnosticOutcome.Terminal,
                LabelDiagnosticReason.PreparedTransactionFailure,
                preparation: featureTrace.Layer.Preparation,
                layer: featureTrace.Layer,
                decodedLayer: decodedTrace,
                feature: featureTrace,
                detail: "text absent and icon not requested"));
            return new PointBuild(null, failures);
        }
        if (text is null && icon.IsNone)
        {
            pathScope?.Record(new LabelPathDiagnosticEvent(
                0,
                LabelDiagnosticStage.D4Prepared,
                LabelDiagnosticOutcome.Terminal,
                LabelDiagnosticReason.PreparedTransactionFailure,
                preparation: featureTrace.Layer.Preparation,
                layer: featureTrace.Layer,
                decodedLayer: decodedTrace,
                feature: featureTrace,
                detail: "text absent and icon is none"));
            return new PointBuild(null, failures);
        }
        var identity = new PreparedLabelIdentity(
            sourceId,
            tile,
            contentRevision,
            _context.Style.Revision,
            layer.Id,
            layer.DocumentLayerIndex,
            layer.SourceLayer,
            featureOrdinal,
            pointOrdinal);
        var label = new PreparedLabelData(identity, layer, feature, anchor, extent, text, icon, iconRequested);
        pathScope?.Record(new LabelPathDiagnosticEvent(
            0,
            LabelDiagnosticStage.D4Prepared,
            LabelDiagnosticOutcome.Accepted,
            LabelDiagnosticReason.Prepared,
            preparation: featureTrace.Layer.Preparation,
            layer: featureTrace.Layer,
            decodedLayer: decodedTrace,
            feature: featureTrace,
            prepared: new PreparedLabelId(featureTrace, pointOrdinal),
            resolvedText: text?.ResolvedText,
            count: label.Text?.GlyphRequests.Count ?? 0,
            detail: $"icon={icon.Kind};requests={label.Text?.GlyphRequests.Count ?? 0}"));
        return new PointBuild(label, failures);
    }

    private LineBuild PrepareLine(
        double textZoom,
        CompiledLayer layer,
        DecodedFeature feature,
        IReadOnlyList<IReadOnlyList<TileLocalPoint>> lineGeometry,
        bool polygonRings,
        uint extent,
        int featureOrdinal,
        string sourceId,
        TileId tile,
        TileContentRevision contentRevision,
        Dictionary<PreparedGlyphRequest, PreparedGlyphRequest> requestMap,
        Dictionary<PreparedGlyphRequest, int> requestIndex,
        List<PreparedGlyphRequest> requests,
        LabelPathPreparationScope? pathScope,
        LayerTraceId? layerTrace,
        DecodedLayerTraceId? decodedTrace,
        FeatureTraceId? featureTrace)
    {
        _preparationDiagnostics?.RecordLinePreparationInvocation();
        var symbol = layer.Symbol ?? throw new InvalidOperationException("Symbol layer has no symbol model.");
        var context = new StyleEvaluationContext(double.IsNegativeInfinity(textZoom) ? double.MinValue : textZoom, feature);
        var failures = new List<RuntimeDiagnosticOccurrence>();

        // Line labels deliberately evaluate each feature-dependent text slot
        // independently.  This preserves the document/property order of
        // failures instead of allowing a missing text-field to hide a bad
        // font or transform value.
        var textField = EvaluateText(symbol.TextField, context, out var formatted);
        var textFont = EvaluateFeatureOnly(symbol.TextFont, context);
        var textTransform = EvaluateFeatureOnly(symbol.TextTransform, context);
        RecordLineEvaluation(pathScope, layerTrace, decodedTrace, featureTrace,
            "text-field", textField);
        RecordLineEvaluation(pathScope, layerTrace, decodedTrace, featureTrace,
            "text-font", textFont);
        RecordLineEvaluation(pathScope, layerTrace, decodedTrace, featureTrace,
            "text-transform", textTransform);

        if (!textField.IsSuccess)
        {
            failures.Add(CreateLineFailure(
                layer.DocumentLayerIndex, "text-field", textField.Failure));
        }

        if (!textFont.IsSuccess)
        {
            failures.Add(CreateLineFailure(
                layer.DocumentLayerIndex, "text-font", textFont.Failure));
        }

        if (!textTransform.IsSuccess)
        {
            failures.Add(CreateLineFailure(
                layer.DocumentLayerIndex, "text-transform", textTransform.Failure));
        }

        string? resolvedText = null;
        IReadOnlyList<int>? codePoints = null;
        IReadOnlyList<string>? fontStack = null;
        IReadOnlyList<IReadOnlyList<string>>? fonts = null;
        if (textField.IsSuccess && textFont.IsSuccess && textTransform.IsSuccess)
        {
            resolvedText = ResolveText(textField.Value, formatted, textTransform.Value, textFont.Value, out fonts);
            codePoints = EnumerateScalars(resolvedText);
            fontStack = textFont.Value;
            RecordLineResolvedText(pathScope, layerTrace, decodedTrace, featureTrace, resolvedText);
        }

        PreparedIconValue icon;
        var iconRequested = false;
        if ((symbol.IconImage.Dependencies & StyleDependencies.Zoom) != 0)
        {
            icon = PreparedIconValue.DeferredCamera;
            iconRequested = true;
            RecordLineEvaluation(pathScope, layerTrace, decodedTrace, featureTrace,
                "icon-image", EvaluationResult<string>.Success(string.Empty), "camera-deferred",
                LabelDiagnosticReason.DeferredCameraIcon);
        }
        else
        {
            var image = symbol.IconImage.Evaluate(context);
            RecordLineEvaluation(pathScope, layerTrace, decodedTrace, featureTrace,
                "icon-image", image);
            if (!image.IsSuccess)
            {
                failures.Add(CreateLineFailure(
                    layer.DocumentLayerIndex, "icon-image", image.Failure));
                icon = PreparedIconValue.None;
                iconRequested = true;
            }
            else
            {
                icon = PreparedIconValue.Resolved(image.Value);
                iconRequested = image.Value.Length > 0;
            }
        }

        // A failure in any independently evaluated slot suppresses the whole
        // line transaction.  In particular, no glyph request is canonicalized
        // before this point.
        if (failures.Count > 0)
        {
            return new LineBuild(null, null, failures);
        }

        var identity = new PreparedLabelIdentity(
            sourceId,
            tile,
            contentRevision,
            _context.Style.Revision,
            layer.Id,
            layer.DocumentLayerIndex,
            layer.SourceLayer,
            featureOrdinal,
            0);

        var hasText = !string.IsNullOrEmpty(resolvedText)
            && codePoints is not null
            && fontStack is not null;
        if (!hasText && !iconRequested)
        {
            return new LineBuild(null, null, failures);
        }

        var labelRequests = new List<PreparedGlyphRequest>();
        var seen = new HashSet<PreparedGlyphRequest>();
        for (int index = 0; index < (codePoints?.Count ?? 0); index++)
        {
            var codePoint = codePoints![index];
            if (codePoint == 0x000A) continue;
            var request = new PreparedGlyphRequest(
                fonts?[index] ?? fontStack!,
                GlyphAssetManager.GenerateRange(codePoint),
                codePoint);
            if (!seen.Add(request)) continue;
            if (!requestMap.TryGetValue(request, out var canonical))
            {
                canonical = request;
                requestMap.Add(request, canonical);
                requestIndex.Add(canonical, requests.Count);
                requests.Add(canonical);
            }

            labelRequests.Add(canonical);
        }

        var text = hasText
            ? new PreparedTextData(resolvedText!, codePoints!, fontStack!, labelRequests, fonts: fonts)
            : null;
        var label = new PreparedLabelData(
            identity,
            layer,
            feature,
            polygonRings
                ? PreparedLabelGeometry.Polygon(lineGeometry, extent)
                : PreparedLabelGeometry.Line(
                    feature.Geometry as MvtLineGeometry
                    ?? throw new InvalidOperationException("Line geometry is unavailable."),
                    extent),
            text,
            icon,
            iconRequested);
        RecordLinePrepared(pathScope, layerTrace, decodedTrace, featureTrace, label, text);
        return new LineBuild(label, null, failures);
    }

    private static RuntimeDiagnosticOccurrence CreateLineFailure(
        int layerIndex,
        string property,
        FailureKind failureKind)
    {
        if (layerIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(layerIndex), layerIndex, "Layer index must be non-negative.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(property);
        if (!Enum.IsDefined(failureKind))
        {
            throw new ArgumentOutOfRangeException(nameof(failureKind), failureKind, "Unknown feature failure kind.");
        }

        return RuntimeDiagnosticOccurrence.Symbol(
            new StyleDiagnostic(
                StyleErrorCode.InvalidValue,
                $"layers[{layerIndex}].layout.{property}",
                $"{property} evaluation failed: {failureKind}",
                RecoveryScope.Feature,
                DiagnosticDisposition.SkipLabel),
            failureKind);
    }

    private static void RecordLineEvaluation<T>(
        LabelPathPreparationScope? pathScope,
        LayerTraceId? layerTrace,
        DecodedLayerTraceId? decodedTrace,
        FeatureTraceId? featureTrace,
        string property,
        EvaluationResult<T> result,
        string? detail = null,
        LabelDiagnosticReason? successReason = null)
    {
        if (pathScope is null || layerTrace is not { } layer || decodedTrace is not { } decoded
            || featureTrace is not { } feature)
        {
            return;
        }

        pathScope.Record(new LabelPathDiagnosticEvent(
            0,
            LabelDiagnosticStage.D3Evaluation,
            result.IsSuccess ? LabelDiagnosticOutcome.Reached : LabelDiagnosticOutcome.Terminal,
            result.IsSuccess ? successReason ?? LabelDiagnosticReason.None : LabelDiagnosticReason.EvaluationFailure,
            preparation: layer.Preparation,
            layer: layer,
            decodedLayer: decoded,
            feature: feature,
            detail: detail is null ? $"property={property};failure={result.Failure}" :
                $"property={property};{detail};failure={result.Failure}"));
    }

    private static void RecordLineResolvedText(
        LabelPathPreparationScope? pathScope,
        LayerTraceId? layerTrace,
        DecodedLayerTraceId? decodedTrace,
        FeatureTraceId? featureTrace,
        string resolvedText)
    {
        if (pathScope is null || layerTrace is not { } layer || decodedTrace is not { } decoded
            || featureTrace is not { } feature)
        {
            return;
        }

        pathScope.Record(new LabelPathDiagnosticEvent(
            0,
            LabelDiagnosticStage.D3Evaluation,
            LabelDiagnosticOutcome.Reached,
            LabelDiagnosticReason.None,
            preparation: layer.Preparation,
            layer: layer,
            decodedLayer: decoded,
            feature: feature,
            resolvedText: resolvedText,
            detail: "property=text-field;resolved"));
    }

    private static void RecordLinePrepared(
        LabelPathPreparationScope? pathScope,
        LayerTraceId? layerTrace,
        DecodedLayerTraceId? decodedTrace,
        FeatureTraceId? featureTrace,
        PreparedLabelData label,
        PreparedTextData? text)
    {
        if (pathScope is null || layerTrace is not { } layer || decodedTrace is not { } decoded
            || featureTrace is not { } feature)
        {
            return;
        }

        pathScope.Record(new LabelPathDiagnosticEvent(
            0,
            LabelDiagnosticStage.D4Prepared,
            LabelDiagnosticOutcome.Accepted,
            LabelDiagnosticReason.Prepared,
            preparation: layer.Preparation,
            layer: layer,
            decodedLayer: decoded,
            feature: feature,
            prepared: new PreparedLabelId(feature, 0),
            resolvedText: text?.ResolvedText,
            count: label.Text?.GlyphRequests.Count ?? 0,
            detail: $"geometry=line;icon={label.Icon.Kind}"));
    }

    private PointBuild? PreparePointWithoutDiagnostics(
        double textZoom,
        CompiledLayer layer,
        DecodedFeature feature,
        TileLocalPoint anchor,
        uint extent,
        int featureOrdinal,
        int pointOrdinal,
        string sourceId,
        TileId tile,
        TileContentRevision contentRevision,
        Dictionary<PreparedGlyphRequest, PreparedGlyphRequest> requestMap,
        Dictionary<PreparedGlyphRequest, int> requestIndex,
        List<PreparedGlyphRequest> requests)
    {
        _preparationDiagnostics?.RecordPointPreparationInvocation();
        var symbol = layer.Symbol ?? throw new InvalidOperationException("Symbol layer has no symbol model.");
        var context = new StyleEvaluationContext(double.IsNegativeInfinity(textZoom) ? double.MinValue : textZoom, feature);
        var failures = new List<RuntimeDiagnosticOccurrence>();
        PreparedTextData? text = null;

        var textField = EvaluateText(symbol.TextField, context, out var formatted);
        if (textField.IsSuccess)
        {
            var font = EvaluateFeatureOnly(symbol.TextFont, context);
            var transform = EvaluateFeatureOnly(symbol.TextTransform, context);
            if (!font.IsSuccess)
            {
                failures.Add(SymbolRuntimeDiagnosticFactory.Create(
                    layer.DocumentLayerIndex, SymbolDiagnosticRole.Text, font.Failure));
            }
            else if (!transform.IsSuccess)
            {
                failures.Add(SymbolRuntimeDiagnosticFactory.Create(
                    layer.DocumentLayerIndex, SymbolDiagnosticRole.Text, transform.Failure));
            }
            else
            {
                var resolved = ResolveText(textField.Value, formatted, transform.Value, font.Value, out var fonts);
                var codePoints = EnumerateScalars(resolved);
                var vertical = symbol.VerticalPointText && VerticalPointText.HasUprightCharacter(codePoints);
                if (vertical) codePoints = VerticalPointText.ReplacePunctuation(codePoints);
                var labelRequests = new List<PreparedGlyphRequest>();
                var seen = new HashSet<PreparedGlyphRequest>();
                for (int index = 0; index < codePoints.Count; index++)
                {
                    var codePoint = codePoints[index];
                    if (codePoint == 0x000A) continue;
                    var request = new PreparedGlyphRequest(
                        fonts?[index] ?? font.Value,
                        GlyphAssetManager.GenerateRange(codePoint),
                        codePoint);
                    if (!seen.Add(request)) continue;
                    if (!requestMap.TryGetValue(request, out var canonical))
                    {
                        canonical = request;
                        requestMap.Add(request, canonical);
                        requestIndex.Add(canonical, requests.Count);
                        requests.Add(canonical);
                    }

                    labelRequests.Add(canonical);
                }

                text = new PreparedTextData(resolved, codePoints, font.Value, labelRequests, vertical, fonts);
            }
        }
        else
        {
            failures.Add(SymbolRuntimeDiagnosticFactory.Create(
                layer.DocumentLayerIndex, SymbolDiagnosticRole.Text, textField.Failure));
        }

        PreparedIconValue icon;
        var iconRequested = false;
        if ((symbol.IconImage.Dependencies & StyleDependencies.Zoom) != 0)
        {
            icon = PreparedIconValue.DeferredCamera;
            iconRequested = true;
        }
        else
        {
            var image = symbol.IconImage.Evaluate(context);
            if (!image.IsSuccess)
            {
                failures.Add(SymbolRuntimeDiagnosticFactory.Create(
                    layer.DocumentLayerIndex, SymbolDiagnosticRole.Icon, image.Failure));
                icon = PreparedIconValue.None;
                iconRequested = true;
            }
            else
            {
                icon = PreparedIconValue.Resolved(image.Value);
                iconRequested = image.Value.Length > 0;
            }
        }

        if (text is null && !iconRequested)
        {
            return new PointBuild(null, failures);
        }

        if (text is null && icon.IsNone)
        {
            return new PointBuild(null, failures);
        }

        var identity = new PreparedLabelIdentity(
            sourceId,
            tile,
            contentRevision,
            _context.Style.Revision,
            layer.Id,
            layer.DocumentLayerIndex,
            layer.SourceLayer,
            featureOrdinal,
            pointOrdinal);
        var label = new PreparedLabelData(identity, layer, feature, anchor, extent, text, icon, iconRequested);
        return new PointBuild(label, failures);
    }

    private static EvaluationResult<T> EvaluateFeatureOnly<T>(
        StyleValue<T> value,
        StyleEvaluationContext context)
    {
        if ((value.Dependencies & StyleDependencies.Zoom) != 0)
        {
            return EvaluationResult<T>.Failed(FailureKind.FeatureRequiredButNull);
        }

        return value.Evaluate(context);
    }

    private static EvaluationResult<string> EvaluateText(StyleValue<string> field, StyleEvaluationContext context,
        out FormattedText? formatted)
    {
        formatted = null;
        return field is ExpressionStyleValue<string> expression
            ? expression.Evaluate(context, out formatted)
            : EvaluateFeatureOnly(field, context);
    }

    private static string ResolveText(string value, FormattedText? formatted, SymbolTransform transform,
        IReadOnlyList<string> fallback, out IReadOnlyList<IReadOnlyList<string>>? fonts)
    {
        fonts = null;
        if (formatted is null || formatted.Sections.All(section => section.Font is null))
        {
            var text = ApplyTransform(value, transform);
            return text.Contains('\r') ? text.Replace("\r\n", "\n").Replace('\r', '\n') : text;
        }

        var result = new System.Text.StringBuilder();
        var stacks = new List<IReadOnlyList<string>>();
        var afterCr = false;
        foreach (var section in formatted.Sections)
        {
            foreach (var rune in ApplyTransform(section.Text, transform).EnumerateRunes())
            {
                if (!(afterCr && rune.Value == '\n'))
                {
                    result.Append(rune.Value == '\r' ? "\n" : rune.ToString());
                    stacks.Add(section.Font ?? fallback);
                }
                afterCr = rune.Value == '\r';
            }
        }
        fonts = stacks;
        return result.ToString();
    }

    private static string ApplyTransform(string value, SymbolTransform transform) => transform switch
    {
        SymbolTransform.None => value,
        SymbolTransform.Uppercase => value.ToUpperInvariant(),
        SymbolTransform.Lowercase => value.ToLowerInvariant(),
        _ => throw new InvalidOperationException("Unknown symbol text transform."),
    };

    private static IReadOnlyList<int> EnumerateScalars(string value)
    {
        var scalars = new List<int>(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var current = value[index];
            if (char.IsHighSurrogate(current))
            {
                if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1]))
                    throw new ArgumentException("Text contains an unpaired high surrogate.", nameof(value));
                scalars.Add(char.ConvertToUtf32(current, value[++index]));
            }
            else if (char.IsLowSurrogate(current))
            {
                throw new ArgumentException("Text contains an unpaired low surrogate.", nameof(value));
            }
            else
            {
                scalars.Add(current);
            }
        }

        return Array.AsReadOnly(scalars.ToArray());
    }

    private bool TryEnterOperation()
    {
        lock (_gate)
        {
            if (_state == RuntimeState.Disposed) return false;
            if ((_state is RuntimeState.ExternalRetiring or RuntimeState.Disposing)
                && !HasCurrentFramePermitLocked())
            {
                return false;
            }

            _activeOperations++;
            return true;
        }
    }

    private bool TryEnterPrepareOperation()
    {
        lock (_gate)
        {
            if (_state != RuntimeState.Active
                && !((_state is RuntimeState.ExternalRetiring or RuntimeState.Disposing)
                    && HasCurrentFramePermitLocked()))
            {
                return false;
            }

            _activeOperations++;
            return true;
        }
    }

    private bool IsOperational()
    {
        lock (_gate)
        {
            return _state is RuntimeState.Active or RuntimeState.ExternalRetiring
                || (_state == RuntimeState.Disposing && HasCurrentFramePermitLocked());
        }
    }

    private bool IsActive()
    {
        lock (_gate) return _state == RuntimeState.Active
            || ((_state is RuntimeState.ExternalRetiring or RuntimeState.Disposing)
                && HasCurrentFramePermitLocked());
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException
            or StackOverflowException
            or AccessViolationException
            or BadImageFormatException;

    private void LeaveOperation()
    {
        var start = false;
        var external = false;
        lock (_gate)
        {
            if (_activeOperations <= 0) throw new InvalidOperationException("Operation permit underflow.");
            _activeOperations--;
            if (_state == RuntimeState.Disposing && _activeOperations == 0 && !_managerDisposeStarted)
            {
                _managerDisposeStarted = true;
                start = true;
            }
            else if (_state == RuntimeState.ExternalRetiring
                && _activeOperations == 0
                && !_managerDisposeStarted)
            {
                _managerDisposeStarted = true;
                start = true;
                external = true;
            }
        }

        if (start)
        {
            if (external) StartExternalManagerDispose();
            else StartManagerDispose();
        }
    }

    private void StartManagerDispose()
    {
        _ = CompleteDisposeAsync();
    }

    private async Task CompleteDisposeAsync()
    {
        // Start both managers before observing either result so one manager's
        // disposal fault cannot prevent the other manager from beginning.
        var localWorker = _localCache?.Stop() ?? Task.CompletedTask;
        var glyphDispose = DisposeManagerAsync(_glyphManager);
        var spriteDispose = _spriteManager is null
            ? Task.CompletedTask
            : DisposeManagerAsync(_spriteManager);
        var failures = new List<Exception>();
        try
        {
            try { await localWorker.ConfigureAwait(false); }
            catch (Exception exception) { failures.Add(exception); }
            try { await glyphDispose.ConfigureAwait(false); }
            catch (Exception exception) { failures.Add(exception); }
            try { await spriteDispose.ConfigureAwait(false); }
            catch (Exception exception) { failures.Add(exception); }
        }
        finally
        {
            PreparedSymbolTileData[] retired;
            lock (_gate)
            {
                retired = _live.ToArray();
                _live.Clear();
                _state = RuntimeState.Disposed;
            }

            _preparationDiagnostics?.RecordPreparedDataRetirement(retired.Length);

            _lineRepeatPhaseRegistry.Dispose();

            foreach (var prepared in retired)
            {
                try
                {
                    prepared.Dispose();
                }
                catch (Exception exception) when (!IsProcessFatal(exception))
                {
                    failures.Add(exception);
                }
            }
            CompleteRuntimeCompletions(failures);
        }
    }

    private void StartExternalManagerDispose()
    {
        _ = CompleteExternalRetirementAsync();
    }

    private async Task CompleteExternalRetirementAsync()
    {
        var localWorker = _localCache?.Stop() ?? Task.CompletedTask;
        var glyphDispose = DisposeManagerAsync(_glyphManager);
        var spriteDispose = _spriteManager is null
            ? Task.CompletedTask
            : DisposeManagerAsync(_spriteManager);
        var failures = new List<Exception>();
        try
        {
            try { await localWorker.ConfigureAwait(false); }
            catch (Exception exception) { failures.Add(exception); }
            try { await glyphDispose.ConfigureAwait(false); }
            catch (Exception exception) { failures.Add(exception); }
            try { await spriteDispose.ConfigureAwait(false); }
            catch (Exception exception) { failures.Add(exception); }
        }
        finally
        {
            PreparedSymbolTileData[]? retired = null;
            lock (_gate)
            {
                if (_forceReleaseAfterExternal && _live.Count > 0)
                {
                    retired = _live.ToArray();
                    _live.Clear();
                }

                _state = RuntimeState.Disposed;
            }

            if (retired is not null)
            {
                _preparationDiagnostics?.RecordPreparedDataRetirement(retired.Length);
            }

            _lineRepeatPhaseRegistry.Dispose();

            if (retired is not null)
            {
                foreach (var prepared in retired)
                {
                    try { prepared.Dispose(); }
                    catch (Exception exception) when (!IsProcessFatal(exception)) { failures.Add(exception); }
                }
            }

            // External retirement is a complete terminal disposal of the
            // manager, even though it deliberately leaves tile-owned payloads
            // alone. A later standalone DisposeAsync must therefore be an
            // already-completed no-op rather than waiting on the standalone
            // completion source forever.
            CompleteRuntimeCompletions(failures);
        }
    }

    private void CompleteRuntimeCompletions(IReadOnlyList<Exception> failures)
    {
        if (failures.Count == 0)
        {
            _disposeCompletion.TrySetResult();
            _externalRetirementCompletion.TrySetResult();
            return;
        }

        var error = failures.Count == 1
            ? failures[0]
            : new AggregateException(failures);
        _disposeCompletion.TrySetException(error);
        _externalRetirementCompletion.TrySetException(error);
    }

    private void OnPreparedDisposed(PreparedSymbolTileData prepared)
    {
        var start = false;
        var external = false;
        var removed = false;
        lock (_gate)
        {
            removed = _live.Remove(prepared);
            if (_state == RuntimeState.Disposing && _activeOperations == 0
                && _live.Count == 0 && !_managerDisposeStarted)
            {
                _managerDisposeStarted = true;
                start = true;
            }
            else if (_state == RuntimeState.ExternalRetiring && _activeOperations == 0
                && !_managerDisposeStarted)
            {
                _managerDisposeStarted = true;
                start = true;
                external = true;
            }

        }

        if (removed)
        {
            _preparationDiagnostics?.RecordPreparedDataRetirement();
        }

        _testHooks?.AfterPreparedDisposed?.Invoke(prepared);

        if (start)
        {
            if (external) StartExternalManagerDispose();
            else StartManagerDispose();
        }
    }

    private void OnControlEvent(GlyphAssetManagerControlEventEnvelope envelope)
    {
        _labelPathCollector?.RecordAssetControl(
            envelope.Kind.ToString(),
            envelope.Sequence,
            envelope.Revision);
        if (envelope.Kind is GlyphAssetManagerControlEventKind.EpochExhausted
            or GlyphAssetManagerControlEventKind.Disposed)
        {
            RetireAllRetries();
        }
    }

    /// <summary>
    /// Bridges manager-owned failure transitions into the frame-independent
    /// label-path D5a stream.  The manager invokes this adapter once for each
    /// failure state transition, carrying the canonical identity and epoch;
    /// frame observation remains responsible only for per-label occurrences.
    /// </summary>
    private sealed class RuntimeGlyphAssetDiagnosticSink(
        LabelPathDiagnosticCollector? collector) : IGlyphAssetFailureDiagnosticSink
    {
        public void RecordState(GlyphAssetDiagnostic diagnostic)
        {
            // Runtime consumes the structured failure through the epoch-aware
            // callback below.  The base sink method is retained for the
            // manager's diagnostic-sink contract and intentionally emits no
            // duplicate state event.
        }

        public void RecordState(
            GlyphAssetDiagnostic diagnostic,
            ulong failureEpoch,
            bool isNotFound)
        {
            if (collector is null || diagnostic.Identity is null) return;
            collector.RecordAssetState(
                diagnostic.Identity,
                isNotFound ? LabelDiagnosticReason.NotFound : LabelDiagnosticReason.Failure,
                LabelDiagnosticOutcome.Terminal,
                failureEpoch);
        }
    }

    private sealed class RuntimeSpriteAssetDiagnosticSink(RuntimeDiagnosticCollector collector) : ISpriteAssetDiagnosticSink
    {
        public void RecordState(SpriteAssetDiagnostic diagnostic)
        {
            // Failure snapshots still use the existing per-feature, epoch-aware path.
            if (diagnostic.Diagnostic.Disposition != DiagnosticDisposition.DefaultProperty
                || diagnostic.AssetIdentity is not { } identity || diagnostic.Failure is not null) return;
            collector.RecordOccurrence(RuntimeDiagnosticOccurrence.Sprite(
                diagnostic.Diagnostic, identity, null, null, null, false));
        }
    }

    private void OnSpriteControlEvent(SpriteAssetManagerControlEventEnvelope envelope)
    {
        _labelPathCollector?.RecordAssetControl(
            envelope.Kind.ToString(),
            envelope.Sequence,
            envelope.Revision);
        if (envelope.Kind is SpriteAssetManagerControlEventKind.EpochExhausted
            or SpriteAssetManagerControlEventKind.Disposed)
        {
            RetireAllRetries();
        }
    }

    private static async Task DisposeManagerAsync(IAsyncDisposable manager)
    {
        await manager.DisposeAsync().ConfigureAwait(false);
    }

    private static RuntimeDiagnosticOccurrence CreateCapabilityOccurrence(
        PreparedLabelIdentity identity,
        FrameCapability capability)
    {
        var (path, message) = capability switch
        {
            FrameCapability.LinePlacementDeferredToS8 =>
                ($"layers[{identity.DocumentLayerIndex}].layout.symbol-placement",
                    "LineString symbol placement is deferred to S8"),
            FrameCapability.IconDeferredToS7 =>
                ($"layers[{identity.DocumentLayerIndex}].layout.icon-image",
                    "Icon placement is deferred to S7"),
            FrameCapability.LineIconGroupDeferred =>
                ($"layers[{identity.DocumentLayerIndex}].layout.icon-image",
                    "Line icon group is deferred to the later line-icon stage"),
            FrameCapability.LinePlacementMismatch =>
                ($"layers[{identity.DocumentLayerIndex}].layout.symbol-placement",
                    "LineString geometry requires symbol-placement=line"),
            _ => throw new ArgumentOutOfRangeException(nameof(capability), capability, "Unknown frame capability."),
        };
        return RuntimeDiagnosticOccurrence.Feature(
            new StyleDiagnostic(
                StyleErrorCode.Unsupported,
                path,
                message,
                RecoveryScope.Feature,
                DiagnosticDisposition.SkipLabel),
            identity);
    }

    private void RetireAllRetries()
    {
        PreparedSymbolTileData[] live;
        lock (_gate) live = _live.ToArray();
        foreach (var prepared in live) prepared.RetireRetries();
    }

    private void ValidateOwnedPrepared(PreparedSymbolTileData prepared)
    {
        if (!ReferenceEquals(prepared.OwnerToken, _ownerToken))
            throw new ArgumentException("Prepared data belongs to another runtime.", nameof(prepared));
    }

    private void ValidateVisiblePrepared(IReadOnlyList<PreparedSymbolTileData> preparedTiles)
    {
        var seen = new HashSet<PreparedSymbolTileData>(ReferenceComparer<PreparedSymbolTileData>.Instance);
        foreach (var prepared in preparedTiles)
        {
            ArgumentNullException.ThrowIfNull(prepared);
            ValidateOwnedPrepared(prepared);
            if (!seen.Add(prepared))
                throw new ArgumentException("Visible prepared tiles must be unique.", nameof(preparedTiles));
        }
    }

    private enum RuntimeState
    {
        Active = 0,
        ExternalRetiring,
        Disposing,
        Disposed,
    }

    private sealed record PreparedBuild(
        IReadOnlyList<PreparedLabelData> Labels,
        IReadOnlyList<PreparedGlyphRequest> Requests,
        IReadOnlyDictionary<PreparedGlyphRequest, int> RequestIndex,
        IReadOnlyList<RuntimeDiagnosticOccurrence> SymbolOccurrences,
        IReadOnlyList<PreparedDeferredSymbolData> DeferredSymbols,
        IReadOnlyList<PreparedLabelData> UnmergedLineLabels);

    private sealed record PointBuild(
        PreparedLabelData? Label,
        IReadOnlyList<RuntimeDiagnosticOccurrence> Occurrences);

    private sealed record LineBuild(
        PreparedLabelData? Label,
        PreparedDeferredSymbolData? Deferred,
        IReadOnlyList<RuntimeDiagnosticOccurrence> Occurrences);

    private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
    {
        internal static readonly ReferenceComparer<T> Instance = new();
        public bool Equals(T? x, T? y) => ReferenceEquals(x, y);
        public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
