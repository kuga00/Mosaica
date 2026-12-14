using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering;

internal sealed class GlyphRange
{
    internal GlyphRange(string fontstackName, string range, IReadOnlyDictionary<uint, GlyphRecord> glyphs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fontstackName);
        ArgumentException.ThrowIfNullOrWhiteSpace(range);
        ArgumentNullException.ThrowIfNull(glyphs);
        FontstackName = fontstackName;
        Range = range;
        Glyphs = new System.Collections.ObjectModel.ReadOnlyDictionary<uint, GlyphRecord>(
            new Dictionary<uint, GlyphRecord>(glyphs));
    }

    internal string FontstackName { get; }
    internal string Range { get; }
    internal IReadOnlyDictionary<uint, GlyphRecord> Glyphs { get; }
}

internal sealed class GlyphRecord
{
    internal GlyphRecord(
        uint id,
        ReadOnlyMemory<byte> bitmap,
        int bitmapWidth,
        int bitmapHeight,
        uint width,
        uint height,
        int left,
        int top,
        uint advance)
    {
        Id = id;
        Bitmap = bitmap;
        BitmapWidth = bitmapWidth;
        BitmapHeight = bitmapHeight;
        Width = width;
        Height = height;
        Left = left;
        Top = top;
        Advance = advance;
    }

    internal LocalGlyphFace? LocalFace { get; init; }
    internal long LocalRevision { get; init; }
    internal uint Id { get; }
    internal ReadOnlyMemory<byte> Bitmap { get; }
    internal int BitmapWidth { get; }
    internal int BitmapHeight { get; }
    internal uint Width { get; }
    internal uint Height { get; }
    internal int Left { get; }
    internal int Top { get; }
    internal uint Advance { get; }
}

internal sealed class AssetRequestIdentity : IEquatable<AssetRequestIdentity>
{
    private AssetRequestIdentity(IReadOnlyList<string> fontStack, string range)
    {
        FontStack = Array.AsReadOnly(fontStack.ToArray());
        Range = range;
    }

    internal IReadOnlyList<string> FontStack { get; }
    internal string Range { get; }

    internal static AssetRequestIdentity Create(IReadOnlyList<string> fontStack, string range) => new(fontStack, range);

    public bool Equals(AssetRequestIdentity? other)
    {
        if (other is null || !string.Equals(Range, other.Range, StringComparison.Ordinal)
            || FontStack.Count != other.FontStack.Count) return false;
        for (var index = 0; index < FontStack.Count; index++)
            if (!string.Equals(FontStack[index], other.FontStack[index], StringComparison.Ordinal)) return false;
        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as AssetRequestIdentity);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var font in FontStack) hash.Add(font, StringComparer.Ordinal);
        hash.Add(Range, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}

internal sealed record GlyphCallbackFault(string Message, Exception Exception);

internal sealed record GlyphFailureSnapshot(
    AssetRequestIdentity Identity,
    FailureInfo Failure,
    StyleAssetRetryDisposition RetryDisposition,
    ulong FailureEpoch,
    bool IsNotFound);

internal sealed record GlyphAssetDiagnostic(
    StyleDiagnostic Diagnostic,
    AssetRequestIdentity? Identity,
    FailureInfo? Failure,
    StyleAssetRetryDisposition? RetryDisposition);

internal interface IGlyphAssetDiagnosticSink
{
    void RecordState(GlyphAssetDiagnostic diagnostic);
}

internal sealed class NullGlyphAssetDiagnosticSink : IGlyphAssetDiagnosticSink
{
    internal static readonly NullGlyphAssetDiagnosticSink Instance = new();
    private NullGlyphAssetDiagnosticSink() { }
    public void RecordState(GlyphAssetDiagnostic diagnostic) { }
}

internal enum GlyphAssetManagerControlState
{
    Active = 0,
    EpochExhausted = 1,
    Disposed = 2,
}

internal enum GlyphAssetManagerControlEventKind
{
    EpochExhausted = 0,
    Disposed = 1,
}

internal sealed record GlyphAssetManagerControlEventEnvelope(
    GlyphAssetManagerControlEventKind Kind,
    ulong Sequence,
    long Revision);

internal enum GlyphEnsureResult
{
    Accepted = 0,
    AlreadyTracked,
    SuppressedQueuedInternally,
    SuppressedRetryRequired,
    EpochExhausted,
    Disposed,
}

internal enum GlyphLoadResultKind
{
    Ready = 0,
    NotFound,
    Failure,
    Canceled,
    SuppressedQueuedInternally,
    SuppressedRetryRequired,
    EpochExhausted,
    Disposed,
}

internal sealed class GlyphLoadResult
{
    private GlyphLoadResult(
        GlyphLoadResultKind kind,
        AssetRequestIdentity identity,
        GlyphRange? range = null,
        FailureInfo? failure = null,
        StyleAssetRetryDisposition? retryDisposition = null,
        ulong? failureEpoch = null)
    {
        Kind = kind;
        Identity = identity;
        Range = range;
        Failure = failure;
        RetryDisposition = retryDisposition;
        FailureEpoch = failureEpoch;
    }

    internal GlyphLoadResultKind Kind { get; }
    internal AssetRequestIdentity Identity { get; }
    internal GlyphRange? Range { get; }
    internal FailureInfo? Failure { get; }
    internal StyleAssetRetryDisposition? RetryDisposition { get; }
    internal ulong? FailureEpoch { get; }

    internal static GlyphLoadResult Ready(AssetRequestIdentity identity, GlyphRange range) =>
        new(GlyphLoadResultKind.Ready, identity, range: range);
    internal static GlyphLoadResult NotFound(AssetRequestIdentity identity, ulong epoch) =>
        new(GlyphLoadResultKind.NotFound, identity, failureEpoch: epoch);
    internal static GlyphLoadResult Failed(
        AssetRequestIdentity identity,
        FailureInfo failure,
        StyleAssetRetryDisposition disposition,
        ulong epoch) =>
        new(GlyphLoadResultKind.Failure, identity, failure: failure, retryDisposition: disposition, failureEpoch: epoch);
    internal static GlyphLoadResult Canceled(AssetRequestIdentity identity) =>
        new(GlyphLoadResultKind.Canceled, identity);
    internal static GlyphLoadResult SuppressedQueued(AssetRequestIdentity identity) =>
        new(GlyphLoadResultKind.SuppressedQueuedInternally, identity);
    internal static GlyphLoadResult SuppressedRetry(AssetRequestIdentity identity) =>
        new(GlyphLoadResultKind.SuppressedRetryRequired, identity);
    internal static GlyphLoadResult EpochExhausted(AssetRequestIdentity identity) =>
        new(GlyphLoadResultKind.EpochExhausted, identity);
    internal static GlyphLoadResult Disposed(AssetRequestIdentity identity) =>
        new(GlyphLoadResultKind.Disposed, identity);
}
