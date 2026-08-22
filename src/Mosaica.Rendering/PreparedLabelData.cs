using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering;

/// <summary>Stable, canonical identity for one prepared symbol label occurrence.</summary>
internal readonly record struct PreparedLabelIdentity(
    string SourceId,
    TileId Tile,
    TileContentRevision ContentRevision,
    long StyleRevision,
    string StyleLayerId,
    int DocumentLayerIndex,
    string SourceLayer,
    int FeatureStableOrdinal,
    int LabelInstanceOrdinal);

/// <summary>One tile-wide immutable glyph asset identity and its representative scalar.</summary>
internal sealed class PreparedGlyphRequest : IEquatable<PreparedGlyphRequest>
{
    internal PreparedGlyphRequest(IReadOnlyList<string> fontStack, string range, int representativeCodePoint)
    {
        ArgumentNullException.ThrowIfNull(fontStack);
        ArgumentException.ThrowIfNullOrWhiteSpace(range);
        if (fontStack.Count == 0 || fontStack.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("FontStack must contain non-blank names.", nameof(fontStack));
        }

        if (representativeCodePoint < 0 || representativeCodePoint > 0x10FFFF
            || representativeCodePoint is >= 0xD800 and <= 0xDFFF)
        {
            throw new ArgumentOutOfRangeException(nameof(representativeCodePoint));
        }

        FontStack = Array.AsReadOnly(fontStack.ToArray());
        Range = range;
        RepresentativeCodePoint = representativeCodePoint;
    }

    internal IReadOnlyList<string> FontStack { get; }
    internal string Range { get; }
    internal int RepresentativeCodePoint { get; }

    internal AssetRequestIdentity Identity => AssetRequestIdentity.Create(FontStack, Range);

    public bool Equals(PreparedGlyphRequest? other)
    {
        if (other is null || !string.Equals(Range, other.Range, StringComparison.Ordinal)
            || FontStack.Count != other.FontStack.Count)
        {
            return false;
        }

        for (var index = 0; index < FontStack.Count; index++)
        {
            if (!string.Equals(FontStack[index], other.FontStack[index], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as PreparedGlyphRequest);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var name in FontStack) hash.Add(name, StringComparer.Ordinal);
        hash.Add(Range, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}

/// <summary>Immutable text data prepared from one feature.</summary>
internal sealed class PreparedTextData
{
    internal PreparedTextData(
        string resolvedText,
        IReadOnlyList<int> codePoints,
        IReadOnlyList<string> fontStack,
        IReadOnlyList<PreparedGlyphRequest> glyphRequests)
    {
        ArgumentNullException.ThrowIfNull(resolvedText);
        ArgumentNullException.ThrowIfNull(codePoints);
        ArgumentNullException.ThrowIfNull(fontStack);
        ArgumentNullException.ThrowIfNull(glyphRequests);
        ResolvedText = resolvedText;
        CodePoints = Snapshot(codePoints);
        FontStack = Snapshot(fontStack);
        GlyphRequests = Snapshot(glyphRequests);
    }

    internal string ResolvedText { get; }
    internal IReadOnlyList<int> CodePoints { get; }
    internal IReadOnlyList<string> FontStack { get; }
    internal IReadOnlyList<PreparedGlyphRequest> GlyphRequests { get; }

    private static IReadOnlyList<T> Snapshot<T>(IReadOnlyList<T> values) =>
        Array.AsReadOnly(values.ToArray());
}

/// <summary>Closed internal icon value union; camera values remain deferred.</summary>
internal abstract class PreparedIconValue
{
    internal enum ValueKind
    {
        None = 0,
        Resolved,
        DeferredCamera,
    }

    private PreparedIconValue(ValueKind kind, string? image)
    {
        Kind = kind;
        Image = image;
    }

    internal ValueKind Kind { get; }
    internal string? Image { get; }
    internal bool IsNone => Kind == ValueKind.None;
    internal bool IsResolved => Kind == ValueKind.Resolved;
    internal bool IsDeferredCamera => Kind == ValueKind.DeferredCamera;

    internal static PreparedIconValue None { get; } = new NoneValue();
    internal static PreparedIconValue DeferredCamera { get; } = new DeferredCameraValue();

    internal static PreparedIconValue Resolved(string image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Length == 0) return None;
        return new ResolvedValue(image);
    }

    private sealed class NoneValue() : PreparedIconValue(ValueKind.None, null);
    private sealed class ResolvedValue(string image) : PreparedIconValue(ValueKind.Resolved, image);
    private sealed class DeferredCameraValue() : PreparedIconValue(ValueKind.DeferredCamera, null);
}

/// <summary>Immutable one-point label data retained until frame preparation.</summary>
internal sealed class PreparedLabelData
{
    internal PreparedLabelData(
        PreparedLabelIdentity identity,
        CompiledLayer layer,
        DecodedFeature feature,
        TileLocalPoint anchor,
        uint extent,
        PreparedTextData? text,
        PreparedIconValue icon,
        bool iconRequested = false)
    {
        Identity = identity;
        Layer = layer ?? throw new ArgumentNullException(nameof(layer));
        Feature = feature ?? throw new ArgumentNullException(nameof(feature));
        if (extent == 0) throw new ArgumentOutOfRangeException(nameof(extent));
        Anchor = anchor;
        Extent = extent;
        Text = text;
        Icon = icon ?? throw new ArgumentNullException(nameof(icon));
        IconRequested = iconRequested
            || (icon.IsResolved && !string.IsNullOrEmpty(icon.Image))
            || icon.IsDeferredCamera;
        IconRequiresAtlas = IconRequested && (icon.IsResolved || icon.IsDeferredCamera);
    }

    internal PreparedLabelIdentity Identity { get; }
    internal CompiledLayer Layer { get; }
    internal DecodedFeature Feature { get; }
    internal TileLocalPoint Anchor { get; }
    internal uint Extent { get; }
    internal PreparedTextData? Text { get; }
    internal PreparedIconValue Icon { get; }
    internal bool IconRequested { get; }
    internal bool IconRequiresAtlas { get; }
}

/// <summary>Geometry kinds which can be deferred past the first point-label wave.</summary>
internal enum DeferredGeometryKind
{
    LineString = 0,
}

/// <summary>Immutable symbol geometry retained for a later placement stage.</summary>
internal sealed class PreparedDeferredSymbolData
{
    internal PreparedDeferredSymbolData(
        PreparedLabelIdentity identity,
        CompiledLayer layer,
        DecodedFeature feature,
        DeferredGeometryKind geometryKind)
    {
        Identity = identity;
        Layer = layer ?? throw new ArgumentNullException(nameof(layer));
        Feature = feature ?? throw new ArgumentNullException(nameof(feature));
        if (!Enum.IsDefined(geometryKind))
        {
            throw new ArgumentOutOfRangeException(nameof(geometryKind), geometryKind, "Unknown deferred geometry kind.");
        }

        GeometryKind = geometryKind;
    }

    internal PreparedLabelIdentity Identity { get; }
    internal CompiledLayer Layer { get; }
    internal DecodedFeature Feature { get; }
    internal DeferredGeometryKind GeometryKind { get; }
    internal DeferredGeometryKind DeferredGeometryKind => GeometryKind;
    internal DeferredGeometryKind DeferredGeometry => GeometryKind;
}

/// <summary>Immutable prepared labels plus private retry/ledger state for one tile.</summary>
internal sealed class PreparedSymbolTileData : IDisposable
{
    private readonly object _gate = new();
    private readonly PreparedGlyphRequest[] _requests;
    private readonly RequestState[] _requestStates;
    private readonly Action<PreparedSymbolTileData>? _onDispose;
    private readonly object? _ownerToken;
    private bool _disposed;
    private int _retryCursor;
    private ulong _retryGeneration;
    private ulong _retryRetirementGeneration;
    private readonly Dictionary<PreparedGlyphLedgerKey, ulong> _glyphLedger = [];
    private readonly Dictionary<PreparedSpriteLedgerKey, ulong> _spriteLedger = [];
    private readonly HashSet<PreparedCapabilityKey> _capabilityLedger = [];
    private readonly HashSet<PreparedIconCapabilityKey> _iconCapabilityLedger = [];
    private readonly int _capabilityLedgerLimit;
    private readonly int _iconCapabilityLedgerLimit;

    internal PreparedSymbolTileData(
        string sourceId,
        TileId tile,
        TileContentRevision contentRevision,
        long styleRevision,
        IReadOnlyList<PreparedLabelData> labels,
        IReadOnlyList<PreparedGlyphRequest> requests,
        object? ownerToken = null,
        Action<PreparedSymbolTileData>? onDispose = null,
        IReadOnlyList<PreparedDeferredSymbolData>? deferredSymbols = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(labels);
        ArgumentNullException.ThrowIfNull(requests);
        SourceId = sourceId;
        Tile = tile;
        ContentRevision = contentRevision;
        StyleRevision = styleRevision;
        var labelSnapshot = labels.ToArray();
        if (labelSnapshot.Any(static label => label is null))
        {
            throw new ArgumentException("Labels must not contain null entries.", nameof(labels));
        }

        var deferredSnapshot = (deferredSymbols ?? Array.Empty<PreparedDeferredSymbolData>()).ToArray();
        if (deferredSnapshot.Any(static deferred => deferred is null))
        {
            throw new ArgumentException("DeferredSymbols must not contain null entries.", nameof(deferredSymbols));
        }

        Labels = Array.AsReadOnly(labelSnapshot);
        DeferredSymbols = Array.AsReadOnly(deferredSnapshot);
        var capabilityOwners = checked((long)Labels.Count + DeferredSymbols.Count);
        var capabilityLimit = checked(capabilityOwners * 2L);
        var iconCapabilityLimit = checked((long)Labels.Count * 4L);
        if (capabilityLimit > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(labels), "Capability ledger limit is too large.");
        }

        _capabilityLedgerLimit = (int)capabilityLimit;
        if (iconCapabilityLimit > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(labels), "Icon capability ledger limit is too large.");
        }

        _iconCapabilityLedgerLimit = (int)iconCapabilityLimit;
        _requests = requests.ToArray();
        _requestStates = _requests.Select(static request => new RequestState(request)).ToArray();
        _ownerToken = ownerToken;
        _onDispose = onDispose;
    }

    internal string SourceId { get; }
    internal TileId Tile { get; }
    internal TileContentRevision ContentRevision { get; }
    internal long StyleRevision { get; }
    internal IReadOnlyList<PreparedLabelData> Labels { get; }
    internal IReadOnlyList<PreparedDeferredSymbolData> DeferredSymbols { get; }
    internal object? OwnerToken => _ownerToken;
    internal bool IsDisposed { get { lock (_gate) return _disposed; } }
    internal int RequestCount => _requests.Length;

    internal PreparedGlyphRequest GetRequest(int index) => _requests[index];

    internal bool TrySetRetryRequired(int index)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            _requestStates[index].RetryRequired = true;
            return true;
        }
    }

    internal bool TryAcquireRetryPermit(IReadOnlySet<int> excluded, out RetryPermit? permit)
    {
        ArgumentNullException.ThrowIfNull(excluded);
        lock (_gate)
        {
            permit = null;
            if (_disposed || _requests.Length == 0) return false;
            for (var offset = 0; offset < _requests.Length; offset++)
            {
                var candidate = (_retryCursor + offset) % _requests.Length;
                var state = _requestStates[candidate];
                if (!state.RetryRequired || state.RetryInFlight || excluded.Contains(candidate)) continue;
                _retryCursor = (candidate + 1) % _requests.Length;
                var generation = ++_retryGeneration;
                state.RetryInFlight = true;
                state.RetryGeneration = generation;
                permit = new RetryPermit(this, candidate, generation, _retryRetirementGeneration);
                return true;
            }
            return false;
        }
    }

    internal bool IsRetryRequired(int index)
    {
        lock (_gate) return !_disposed && _requestStates[index].RetryRequired;
    }

    internal IReadOnlyList<int> SnapshotRetryIndices()
    {
        lock (_gate)
        {
            if (_disposed || _requests.Length == 0) return Array.Empty<int>();
            var indices = new List<int>();
            for (var offset = 0; offset < _requests.Length; offset++)
            {
                var index = (_retryCursor + offset) % _requests.Length;
                if (_requestStates[index].RetryRequired && !_requestStates[index].RetryInFlight)
                    indices.Add(index);
            }

            if (indices.Count > 0)
            {
                _retryCursor = (indices[^1] + 1) % _requests.Length;
            }

            return Array.AsReadOnly(indices.ToArray());
        }
    }

    internal void RetireRetries()
    {
        lock (_gate)
        {
            _retryRetirementGeneration++;
            foreach (var state in _requestStates)
            {
                if (!state.RetryInFlight) state.RetryRequired = false;
            }
        }
    }

    internal bool TryGetLastGlyphEpoch(PreparedLabelIdentity label, PreparedGlyphRequest request, out ulong epoch)
    {
        lock (_gate) return _glyphLedger.TryGetValue(new PreparedGlyphLedgerKey(label, request), out epoch);
    }

    internal bool TryRecordGlyphEpoch(PreparedLabelIdentity label, PreparedGlyphRequest request, ulong epoch)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            var key = new PreparedGlyphLedgerKey(label, request);
            if (_glyphLedger.TryGetValue(key, out var previous) && previous == epoch) return false;
            _glyphLedger[key] = epoch;
            return true;
        }
    }

    internal int GlyphLedgerCount { get { lock (_gate) return _glyphLedger.Count; } }

    internal bool TryGetLastSpriteEpoch(
        PreparedLabelIdentity label,
        SpritePixelRatio ratio,
        out ulong epoch)
    {
        lock (_gate) return _spriteLedger.TryGetValue(new PreparedSpriteLedgerKey(label, ratio), out epoch);
    }

    internal bool TryRecordSpriteEpoch(
        PreparedLabelIdentity label,
        SpritePixelRatio ratio,
        ulong epoch)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            var key = new PreparedSpriteLedgerKey(label, ratio);
            if (_spriteLedger.TryGetValue(key, out var previous) && previous == epoch) return false;
            _spriteLedger[key] = epoch;
            return true;
        }
    }

    internal int SpriteLedgerCount { get { lock (_gate) return _spriteLedger.Count; } }

    internal int CapabilityLedgerCount
    {
        get
        {
            lock (_gate) return _capabilityLedger.Count + _iconCapabilityLedger.Count;
        }
    }

    internal bool TryRecordCapabilityOnce(PreparedLabelIdentity identity, FrameCapability capability)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            var key = new PreparedCapabilityKey(identity, capability);
            if (_capabilityLedger.Contains(key)) return false;
            if (_capabilityLedger.Count >= _capabilityLedgerLimit)
            {
                throw new InvalidOperationException("Prepared capability ledger limit exceeded.");
            }

            _capabilityLedger.Add(key);
            return true;
        }
    }

    internal bool TryRecordIconCapabilityOnce(
        PreparedLabelIdentity identity,
        SpritePixelRatio ratio,
        IconCapability capability)
    {
        if (!Enum.IsDefined(capability))
        {
            throw new ArgumentOutOfRangeException(nameof(capability), capability, "Unknown icon capability.");
        }

        lock (_gate)
        {
            if (_disposed) return false;
            var key = new PreparedIconCapabilityKey(identity, ratio, capability);
            if (_iconCapabilityLedger.Contains(key)) return false;
            if (_iconCapabilityLedger.Count >= _iconCapabilityLedgerLimit)
            {
                throw new InvalidOperationException("Prepared icon capability ledger limit exceeded.");
            }

            _iconCapabilityLedger.Add(key);
            return true;
        }
    }

    public void Dispose()
    {
        var notify = false;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _retryRetirementGeneration++;
            foreach (var state in _requestStates)
            {
                if (!state.RetryInFlight) state.RetryRequired = false;
            }
            _glyphLedger.Clear();
            _spriteLedger.Clear();
            _capabilityLedger.Clear();
            _iconCapabilityLedger.Clear();
            notify = true;
        }

        if (notify) _onDispose?.Invoke(this);
    }

    private sealed class RequestState(PreparedGlyphRequest request)
    {
        internal PreparedGlyphRequest Request { get; } = request;
        internal bool RetryRequired { get; set; }
        internal bool RetryInFlight { get; set; }
        internal ulong RetryGeneration { get; set; }
    }

    internal sealed class RetryPermit : IDisposable
    {
        private readonly PreparedSymbolTileData _owner;
        private readonly ulong _generation;
        private readonly ulong _retirementGeneration;
        private int _released;

        internal RetryPermit(
            PreparedSymbolTileData owner,
            int index,
            ulong generation,
            ulong retirementGeneration)
        {
            _owner = owner;
            Index = index;
            _generation = generation;
            _retirementGeneration = retirementGeneration;
        }

        internal int Index { get; }

        internal void Complete(GlyphEnsureResult result)
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            _owner.CompleteRetryPermit(Index, _generation, _retirementGeneration, result);
        }

        internal void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            _owner.ReleaseRetryPermit(Index, _generation);
        }

        public void Dispose() => Release();
    }

    private void CompleteRetryPermit(
        int index,
        ulong generation,
        ulong retirementGeneration,
        GlyphEnsureResult result)
    {
        lock (_gate)
        {
            var state = _requestStates[index];
            if (!state.RetryInFlight || state.RetryGeneration != generation) return;
            state.RetryInFlight = false;
            state.RetryRequired = !_disposed
                && retirementGeneration == _retryRetirementGeneration
                && result == GlyphEnsureResult.SuppressedRetryRequired;
        }
    }

    private void ReleaseRetryPermit(int index, ulong generation)
    {
        lock (_gate)
        {
            var state = _requestStates[index];
            if (!state.RetryInFlight || state.RetryGeneration != generation) return;
            state.RetryInFlight = false;
            if (_disposed) state.RetryRequired = false;
        }
    }

    private readonly record struct PreparedGlyphLedgerKey(
        PreparedLabelIdentity Label,
        PreparedGlyphRequest Request);

    private readonly record struct PreparedSpriteLedgerKey(
        PreparedLabelIdentity Label,
        SpritePixelRatio PixelRatio);

    private readonly record struct PreparedCapabilityKey(
        PreparedLabelIdentity Label,
        FrameCapability Capability);

    private readonly record struct PreparedIconCapabilityKey(
        PreparedLabelIdentity Label,
        SpritePixelRatio PixelRatio,
        IconCapability Capability);
}
