using Mosaica.Style;

namespace Mosaica.Rendering;

/// <summary>Receives a runtime diagnostic after it has been stored by the collector.</summary>
internal interface IRuntimeDiagnosticSink
{
    void Report(RuntimeDiagnosticEvent @event);
}

/// <summary>An immutable asset identity exposed in runtime diagnostic snapshots.</summary>
internal sealed class RuntimeAssetRequestIdentity : IEquatable<RuntimeAssetRequestIdentity>
{
    private readonly IReadOnlyList<string> _fontStack;

    internal RuntimeAssetRequestIdentity(IReadOnlyList<string> fontStack, string range)
    {
        ArgumentNullException.ThrowIfNull(fontStack);
        ArgumentException.ThrowIfNullOrWhiteSpace(range);

        if (fontStack.Count == 0 || fontStack.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("FontStack must contain non-blank names.", nameof(fontStack));
        }

        _fontStack = Array.AsReadOnly(fontStack.ToArray());
        Range = range;
    }

    public IReadOnlyList<string> FontStack => _fontStack;
    public string Range { get; }

    internal static RuntimeAssetRequestIdentity FromInternal(AssetRequestIdentity identity) =>
        new(identity.FontStack, identity.Range);

    public bool Equals(RuntimeAssetRequestIdentity? other)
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

    public override bool Equals(object? obj) => Equals(obj as RuntimeAssetRequestIdentity);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var font in FontStack)
        {
            hash.Add(font, StringComparer.Ordinal);
        }

        hash.Add(Range, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}

/// <summary>A runtime diagnostic delivered to an optional sink.</summary>
internal sealed class RuntimeDiagnosticEvent
{
    internal RuntimeDiagnosticEvent(StyleDiagnostic diagnostic, RuntimeAssetRequestIdentity? assetRequest)
    {
        Diagnostic = diagnostic ?? throw new ArgumentNullException(nameof(diagnostic));
        AssetRequest = assetRequest;
    }

    public StyleDiagnostic Diagnostic { get; }
    public RuntimeAssetRequestIdentity? AssetRequest { get; }
}

/// <summary>An immutable aggregate of repeated runtime diagnostic occurrences.</summary>
internal sealed class RuntimeDiagnosticEntry
{
    internal RuntimeDiagnosticEntry(
        StyleDiagnostic diagnostic,
        RuntimeAssetRequestIdentity? assetRequest,
        DateTimeOffset firstSeen,
        long occurrenceCount,
        long suppressedCount,
        long notificationCount)
    {
        Diagnostic = diagnostic ?? throw new ArgumentNullException(nameof(diagnostic));
        AssetRequest = assetRequest;
        FirstSeen = firstSeen;
        OccurrenceCount = occurrenceCount;
        SuppressedCount = suppressedCount;
        NotificationCount = notificationCount;
    }

    public StyleDiagnostic Diagnostic { get; }
    public RuntimeAssetRequestIdentity? AssetRequest { get; }
    public DateTimeOffset FirstSeen { get; }
    public long OccurrenceCount { get; }
    public long SuppressedCount { get; }
    public long NotificationCount { get; }
}

/// <summary>Collects revision-bound runtime diagnostics and provides immutable snapshots.</summary>
internal sealed class RuntimeDiagnosticCollector
{
    private readonly object _gate = new();
    private readonly CompiledStyle _style;
    private readonly IRuntimeDiagnosticSink? _sink;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<DiagnosticAggregateKey, MutableEntry> _entries = [];
    private readonly List<MutableEntry> _order = [];

    public RuntimeDiagnosticCollector(CompiledStyle style, IRuntimeDiagnosticSink? sink = null)
        : this(style, sink, TimeProvider.System)
    {
    }

    internal RuntimeDiagnosticCollector(
        CompiledStyle style,
        IRuntimeDiagnosticSink? sink,
        TimeProvider timeProvider)
    {
        _style = style ?? throw new ArgumentNullException(nameof(style));
        _sink = sink;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public long StyleRevision => _style.Revision;

    public IReadOnlyList<RuntimeDiagnosticEntry> GetSnapshot()
    {
        lock (_gate)
        {
            var snapshot = new RuntimeDiagnosticEntry[_order.Count];
            for (var index = 0; index < _order.Count; index++)
            {
                snapshot[index] = _order[index].ToSnapshot();
            }

            return Array.AsReadOnly(snapshot);
        }
    }

    internal IReadOnlyList<RuntimeDiagnosticOccurrenceSnapshot> GetOccurrenceSnapshot()
    {
        lock (_gate)
        {
            return Array.AsReadOnly(_order
                .Select(static entry => entry.ToOccurrenceSnapshot())
                .ToArray());
        }
    }

    internal void RecordOccurrence(RuntimeDiagnosticOccurrence occurrence)
    {
        ArgumentNullException.ThrowIfNull(occurrence);

        // TimeProvider is an injected callback. Read it outside the collector
        // gate so a test clock or a future host clock cannot re-enter the gate.
        var firstSeen = _timeProvider.GetUtcNow();
        RuntimeDiagnosticEvent? notification = null;
        IRuntimeDiagnosticSink? sink = null;
        MutableEntry? entry = null;

        lock (_gate)
        {
            var key = new DiagnosticAggregateKey(
                occurrence.Diagnostic,
                occurrence.AssetKey,
                occurrence.FeatureIdentity);
            if (_entries.TryGetValue(key, out entry))
            {
                if (entry.OccurrenceCount < long.MaxValue)
                {
                    entry.OccurrenceCount++;
                }

            }
            else
            {
                entry = new MutableEntry(occurrence, firstSeen);
                _entries.Add(key, entry);
                _order.Add(entry);

                if (_sink is not null)
                {
                    entry.NotificationAttempted = true;
                    notification = new RuntimeDiagnosticEvent(entry.Diagnostic, entry.AssetRequest);
                    sink = _sink;
                }
            }
        }

        if (sink is null || notification is null || entry is null)
        {
            return;
        }

        try
        {
            sink.Report(notification);
            lock (_gate)
            {
                entry.NotificationCount = 1;
            }
        }
        catch
        {
            // Sink failures are deliberately isolated from rendering and are
            // not recorded as a second diagnostic.
        }
    }

    internal void RecordOccurrence(StyleDiagnostic diagnostic, RuntimeAssetRequestIdentity? assetRequest = null) =>
        RecordOccurrence(RuntimeDiagnosticOccurrence.Create(diagnostic, assetRequest));

    private readonly record struct DiagnosticAggregateKey(
        StyleErrorCode Code,
        string JsonPath,
        RecoveryScope Scope,
        DiagnosticDisposition Disposition,
        RuntimeDiagnosticAssetKey AssetKey,
        PreparedLabelIdentity? FeatureIdentity)
    {
        internal DiagnosticAggregateKey(
            StyleDiagnostic diagnostic,
            RuntimeDiagnosticAssetKey assetKey,
            PreparedLabelIdentity? featureIdentity)
            : this(
                diagnostic.Code,
                diagnostic.JsonPath,
                diagnostic.Scope,
                diagnostic.Disposition,
                assetKey,
                featureIdentity)
        {
        }
    }

    private sealed class MutableEntry
    {
        internal MutableEntry(
            RuntimeDiagnosticOccurrence occurrence,
            DateTimeOffset firstSeen)
        {
            Occurrence = occurrence ?? throw new ArgumentNullException(nameof(occurrence));
            Diagnostic = occurrence.Diagnostic;
            AssetRequest = occurrence.AssetRequest;
            FirstSeen = firstSeen;
            OccurrenceCount = 1;
        }

        internal RuntimeDiagnosticOccurrence Occurrence { get; }
        internal StyleDiagnostic Diagnostic { get; }
        internal RuntimeAssetRequestIdentity? AssetRequest { get; }
        internal DateTimeOffset FirstSeen { get; }
        internal long OccurrenceCount { get; set; }
        internal long NotificationCount { get; set; }
        internal bool NotificationAttempted { get; set; }

        internal RuntimeDiagnosticEntry ToSnapshot()
        {
            var suppressed = OccurrenceCount == 0 ? 0 : OccurrenceCount - 1;
            return new RuntimeDiagnosticEntry(
                Diagnostic,
                AssetRequest,
                FirstSeen,
                OccurrenceCount,
                suppressed,
                NotificationCount);
        }

        internal RuntimeDiagnosticOccurrenceSnapshot ToOccurrenceSnapshot() =>
            new(
                Occurrence.AssetKey,
                Occurrence.SpriteIdentity,
                Occurrence.Failure,
                Occurrence.RetryDisposition,
                Occurrence.FailureEpoch,
                Occurrence.IsNotFound,
                Occurrence.FeatureIdentity,
                OccurrenceCount);
    }
}
