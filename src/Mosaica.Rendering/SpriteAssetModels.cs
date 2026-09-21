using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering;


/// <summary>Text-fit metadata retained from a sprite index entry.</summary>
internal enum SpriteTextFit
{
    StretchOrShrink = 0,
    StretchOnly = 1,
    Proportional = 2,
}

/// <summary>Inclusive/exclusive stretch segment retained from a sprite index.</summary>
internal readonly record struct SpriteStretchSegment(int From, int To);

/// <summary>Optional content rectangle retained from a sprite index.</summary>
internal readonly record struct SpriteContentRect(int Left, int Top, int Right, int Bottom);

/// <summary>One immutable, premultiplied RGBA sprite slice.</summary>
internal sealed class SpriteImageSlice
{
    private readonly ReadOnlyMemory<byte> _premultipliedRgba;
    private readonly IReadOnlyList<SpriteStretchSegment> _stretchX;
    private readonly IReadOnlyList<SpriteStretchSegment> _stretchY;

    internal SpriteImageSlice(
        string name,
        SpritePixelRatio requestedRatio,
        double pixelRatio,
        int pixelWidth,
        int pixelHeight,
        ReadOnlyMemory<byte> premultipliedRgba,
        bool isSdf,
        SpriteContentRect? content = null,
        IReadOnlyList<SpriteStretchSegment>? stretchX = null,
        IReadOnlyList<SpriteStretchSegment>? stretchY = null,
        SpriteTextFit textFitWidth = SpriteTextFit.StretchOrShrink,
        SpriteTextFit textFitHeight = SpriteTextFit.StretchOrShrink)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!Enum.IsDefined(requestedRatio))
            throw new ArgumentOutOfRangeException(nameof(requestedRatio));
        if (!double.IsFinite(pixelRatio) || (pixelRatio != 1d && pixelRatio != 2d))
            throw new ArgumentOutOfRangeException(nameof(pixelRatio));
        if (pixelWidth <= 0 || pixelHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(pixelWidth));
        if (premultipliedRgba.Length != checked(pixelWidth * pixelHeight * 4))
            throw new ArgumentException("The RGBA slice has an unexpected length.", nameof(premultipliedRgba));
        if (!Enum.IsDefined(textFitWidth) || !Enum.IsDefined(textFitHeight))
            throw new ArgumentOutOfRangeException(nameof(textFitWidth));

        Name = name;
        RequestedRatio = requestedRatio;
        PixelRatio = pixelRatio;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        _premultipliedRgba = premultipliedRgba;
        IsSdf = isSdf;
        Content = content;
        _stretchX = Array.AsReadOnly((stretchX ?? Array.Empty<SpriteStretchSegment>()).ToArray());
        _stretchY = Array.AsReadOnly((stretchY ?? Array.Empty<SpriteStretchSegment>()).ToArray());
        TextFitWidth = textFitWidth;
        TextFitHeight = textFitHeight;
    }

    internal string Name { get; }
    internal SpritePixelRatio RequestedRatio { get; }
    internal double PixelRatio { get; }
    internal int PixelWidth { get; }
    internal int PixelHeight { get; }
    internal ReadOnlyMemory<byte> PremultipliedRgba => _premultipliedRgba;
    internal bool IsSdf { get; }
    internal SpriteContentRect? Content { get; }
    internal IReadOnlyList<SpriteStretchSegment> StretchX => _stretchX;
    internal IReadOnlyList<SpriteStretchSegment> StretchY => _stretchY;
    internal SpriteTextFit TextFitWidth { get; }
    internal SpriteTextFit TextFitHeight { get; }

    // Friendly aliases used by later rendering stages and tests.
    internal int Width => PixelWidth;
    internal int Height => PixelHeight;
    internal ReadOnlyMemory<byte> Rgba => PremultipliedRgba;
}

/// <summary>Immutable backend-neutral atlas for one requested pixel ratio.</summary>
internal sealed class SpriteAtlas
{
    internal SpriteAtlas(
        SpritePixelRatio pixelRatio,
        int pixelWidth,
        int pixelHeight,
        IReadOnlyDictionary<string, SpriteImageSlice> entries)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(pixelWidth));
        ArgumentNullException.ThrowIfNull(entries);
        if (!Enum.IsDefined(pixelRatio))
            throw new ArgumentOutOfRangeException(nameof(pixelRatio));
        PixelRatio = pixelRatio;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        Entries = new ReadOnlyDictionary<string, SpriteImageSlice>(
            new Dictionary<string, SpriteImageSlice>(entries, StringComparer.Ordinal));
    }

    internal SpritePixelRatio PixelRatio { get; }
    internal int PixelWidth { get; }
    internal int PixelHeight { get; }
    internal IReadOnlyDictionary<string, SpriteImageSlice> Entries { get; }

    internal bool TryGetSprite(string name, out SpriteImageSlice slice) =>
        Entries.TryGetValue(name, out slice!);
}

/// <summary>Logical identity of one style/resolver sprite atlas pair.</summary>
internal sealed class SpriteAtlasIdentity : IEquatable<SpriteAtlasIdentity>
{
    internal SpriteAtlasIdentity(
        object resolverIdentity,
        StyleBaseLocation @base,
        string originalReference,
        SpritePixelRatio pixelRatio)
    {
        ResolverIdentity = resolverIdentity ?? throw new ArgumentNullException(nameof(resolverIdentity));
        Base = @base ?? throw new ArgumentNullException(nameof(@base));
        OriginalReference = originalReference ?? throw new ArgumentNullException(nameof(originalReference));
        if (!Enum.IsDefined(pixelRatio)) throw new ArgumentOutOfRangeException(nameof(pixelRatio));
        PixelRatio = pixelRatio;
    }

    internal object ResolverIdentity { get; }
    internal StyleBaseLocation Base { get; }
    internal string OriginalReference { get; }
    internal SpritePixelRatio PixelRatio { get; }
    internal string BaseValue => Base.Value;
    internal StyleBaseLocation BaseLocation => Base;
    internal string Reference => OriginalReference;
    internal SpritePixelRatio RequestedRatio => PixelRatio;
    internal object Resolver => ResolverIdentity;
    internal static SpriteAtlasIdentity Create(object resolverIdentity, StyleBaseLocation @base, string originalReference, SpritePixelRatio pixelRatio) =>
        new(resolverIdentity, @base, originalReference, pixelRatio);

    public bool Equals(SpriteAtlasIdentity? other) =>
        other is not null
        && ReferenceEquals(ResolverIdentity, other.ResolverIdentity)
        && string.Equals(Base.Value, other.Base.Value, StringComparison.Ordinal)
        && string.Equals(OriginalReference, other.OriginalReference, StringComparison.Ordinal)
        && PixelRatio == other.PixelRatio;

    public override bool Equals(object? obj) => Equals(obj as SpriteAtlasIdentity);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(RuntimeHelpers.GetHashCode(ResolverIdentity));
        hash.Add(Base.Value, StringComparer.Ordinal);
        hash.Add(OriginalReference, StringComparer.Ordinal);
        hash.Add(PixelRatio);
        return hash.ToHashCode();
    }
}

/// <summary>Identity of the concrete JSON or PNG artifact in a pair.</summary>
internal sealed class SpriteAssetIdentity : IEquatable<SpriteAssetIdentity>
{
    internal SpriteAssetIdentity(SpriteAtlasIdentity atlasIdentity, SpriteArtifactKind artifactKind)
    {
        AtlasIdentity = atlasIdentity ?? throw new ArgumentNullException(nameof(atlasIdentity));
        if (artifactKind is not SpriteArtifactKind.Json and not SpriteArtifactKind.Png)
            throw new ArgumentOutOfRangeException(nameof(artifactKind));
        ArtifactKind = artifactKind;
    }

    internal SpriteAtlasIdentity AtlasIdentity { get; }
    internal SpriteArtifactKind ArtifactKind { get; }
    internal SpriteAtlasIdentity Atlas => AtlasIdentity;
    internal SpriteArtifactKind Kind => ArtifactKind;
    internal static SpriteAssetIdentity Create(SpriteAtlasIdentity atlasIdentity, SpriteArtifactKind artifactKind) =>
        new(atlasIdentity, artifactKind);

    public bool Equals(SpriteAssetIdentity? other) =>
        other is not null && ArtifactKind == other.ArtifactKind && AtlasIdentity.Equals(other.AtlasIdentity);
    public override bool Equals(object? obj) => Equals(obj as SpriteAssetIdentity);
    public override int GetHashCode() => HashCode.Combine(AtlasIdentity, ArtifactKind);
}

internal enum SpriteEnsureResultKind
{
    Accepted = 0,
    AlreadyTracked,
    EpochExhausted,
    Disposed,
}

internal sealed class SpriteEnsureResult
{
    private SpriteEnsureResult(SpriteEnsureResultKind kind, SpriteAtlasIdentity identity)
    {
        Kind = kind;
        AtlasIdentity = identity;
    }

    internal SpriteEnsureResultKind Kind { get; }
    internal SpriteAtlasIdentity AtlasIdentity { get; }
    internal static SpriteEnsureResult Accepted(SpriteAtlasIdentity i) => new(SpriteEnsureResultKind.Accepted, i);
    internal static SpriteEnsureResult AlreadyTracked(SpriteAtlasIdentity i) => new(SpriteEnsureResultKind.AlreadyTracked, i);
    internal static SpriteEnsureResult EpochExhausted(SpriteAtlasIdentity i) => new(SpriteEnsureResultKind.EpochExhausted, i);
    internal static SpriteEnsureResult Disposed(SpriteAtlasIdentity i) => new(SpriteEnsureResultKind.Disposed, i);
}

internal enum SpriteLoadResultKind
{
    Ready = 0,
    NotFound,
    Failure,
    Canceled,
    EpochExhausted,
    Disposed,
}

internal sealed class SpriteLoadResult
{
    private SpriteLoadResult(
        SpriteLoadResultKind kind,
        SpriteAtlasIdentity atlasIdentity,
        SpriteAtlas? atlas = null,
        SpriteAssetIdentity? assetIdentity = null,
        FailureInfo? failure = null,
        StyleAssetRetryDisposition? retryDisposition = null,
        ulong? failureEpoch = null)
    {
        Kind = kind;
        AtlasIdentity = atlasIdentity;
        Atlas = atlas;
        AssetIdentity = assetIdentity;
        Failure = failure;
        RetryDisposition = retryDisposition;
        FailureEpoch = failureEpoch;
    }

    internal SpriteLoadResultKind Kind { get; }
    internal SpriteAtlasIdentity AtlasIdentity { get; }
    internal SpriteAtlas? Atlas { get; }
    internal SpriteAssetIdentity? AssetIdentity { get; }
    internal FailureInfo? Failure { get; }
    internal StyleAssetRetryDisposition? RetryDisposition { get; }
    internal ulong? FailureEpoch { get; }
    internal SpriteAtlasIdentity Identity => AtlasIdentity;

    internal static SpriteLoadResult Ready(SpriteAtlasIdentity i, SpriteAtlas atlas) => new(SpriteLoadResultKind.Ready, i, atlas: atlas);
    internal static SpriteLoadResult NotFound(SpriteAssetIdentity i, ulong epoch) => new(SpriteLoadResultKind.NotFound, i.AtlasIdentity, assetIdentity: i, failureEpoch: epoch);
    internal static SpriteLoadResult Failed(SpriteAssetIdentity i, FailureInfo f, StyleAssetRetryDisposition d, ulong epoch) => new(SpriteLoadResultKind.Failure, i.AtlasIdentity, assetIdentity: i, failure: f, retryDisposition: d, failureEpoch: epoch);
    internal static SpriteLoadResult Canceled(SpriteAtlasIdentity i) => new(SpriteLoadResultKind.Canceled, i);
    internal static SpriteLoadResult EpochExhausted(SpriteAtlasIdentity i) => new(SpriteLoadResultKind.EpochExhausted, i);
    internal static SpriteLoadResult Disposed(SpriteAtlasIdentity i) => new(SpriteLoadResultKind.Disposed, i);
}

internal sealed record SpriteFailureSnapshot(
    SpriteAssetIdentity AssetIdentity,
    FailureInfo Failure,
    StyleAssetRetryDisposition RetryDisposition,
    bool IsNotFound,
    ulong FailureEpoch);

internal sealed record SpriteAssetDiagnostic(
    StyleDiagnostic Diagnostic,
    SpriteAssetIdentity? AssetIdentity,
    FailureInfo? Failure,
    StyleAssetRetryDisposition? RetryDisposition,
    ulong? FailureEpoch,
    bool IsNotFound = false);

internal interface ISpriteAssetDiagnosticSink
{
    void RecordState(SpriteAssetDiagnostic diagnostic);
}

internal sealed class NullSpriteAssetDiagnosticSink : ISpriteAssetDiagnosticSink
{
    internal static readonly NullSpriteAssetDiagnosticSink Instance = new();
    private NullSpriteAssetDiagnosticSink() { }
    public void RecordState(SpriteAssetDiagnostic diagnostic) { }
}

internal enum SpriteAssetManagerControlState
{
    Active = 0,
    EpochExhausted,
    Disposed,
}

internal enum SpriteAssetManagerControlEventKind
{
    EpochExhausted = 0,
    Disposed,
}

internal sealed record SpriteAssetManagerControlEventEnvelope(
    SpriteAssetManagerControlEventKind Kind,
    ulong Sequence,
    long Revision);

internal sealed record SpriteCallbackFault(string Message, Exception Exception);

internal enum SpriteAssetBuildPhase
{
    JsonResolver = 0,
    JsonParse,
    PngResolver,
    PngDecode,
    ReadyRetained,
    Cleanup,
}

internal sealed record SpriteAssetMemorySnapshot(
    SpriteAssetBuildPhase Phase,
    SpritePixelRatio PixelRatio,
    bool FoundReferenceRetained,
    long JsonFoundCharge,
    long MetadataCharge,
    long PngFoundCharge,
    long WorkingCharge,
    long RetainedCharge,
    long ManagerTotal,
    bool NextWaiterStarted);

internal sealed class SpriteAssetManagerOptions
{
    internal const int DefaultJsonBytes = 4 * 1024 * 1024;
    internal const int DefaultPngBytes = 16 * 1024 * 1024;
    internal const int DefaultMaxEntries = 4096;
    internal const int DefaultMaxNameBytes = 1024;
    internal const int DefaultMaxTotalNameBytes = 1024 * 1024;
    internal const int DefaultMaxNestingDepth = 16;
    internal const int DefaultMaxStretchSegmentsPerAxis = 256;
    internal const int DefaultMaxStretchSegmentsTotal = 16384;
    internal const long MaxLedgerBytes = 96L * 1024 * 1024;
    internal const long DefaultMaxMemoryLedgerBytes = MaxLedgerBytes;
    internal const long DefaultMaxRetainedBytesPerRatio = 24L * 1024 * 1024;

    internal int MaxJsonBytes { get; init; } = DefaultJsonBytes;
    internal int MaxPngBytes { get; init; } = DefaultPngBytes;
    internal int MaxEntries { get; init; } = DefaultMaxEntries;
    internal int MaxNameBytes { get; init; } = DefaultMaxNameBytes;
    internal int MaxTotalNameBytes { get; init; } = DefaultMaxTotalNameBytes;
    internal int MaxNestingDepth { get; init; } = DefaultMaxNestingDepth;
    internal int MaxStretchSegmentsPerAxis { get; init; } = DefaultMaxStretchSegmentsPerAxis;
    internal int MaxStretchSegmentsTotal { get; init; } = DefaultMaxStretchSegmentsTotal;
    internal ulong InitialFailureGeneration { get; init; }
    internal Action? BeforeFlightStart { get; set; }
    internal Action<SpriteAssetBuildPhase>? BeforePhaseReserve { get; set; }
    internal Action? JsonDecodeStarted { get; set; }
    internal Action? PngDecodeStarted { get; set; }
    internal Action<SpriteAssetMemorySnapshot>? MemoryObserver { get; set; }
    internal Action? InvalidateCallback { get; set; }
    internal Action<SpriteAssetManagerControlEventEnvelope>? ControlCallback { get; set; }
    internal ISpriteAssetDiagnosticSink? DiagnosticSink { get; set; }
    internal SpriteIndexDecoderOptions IndexOptions { get; set; } = SpriteIndexDecoderOptions.Default;
    internal SpritePngDecoderOptions PngOptions { get; set; } = SpritePngDecoderOptions.Default;

    internal static SpriteAssetManagerOptions Create(
        ulong initialFailureGeneration = 0,
        Action? beforeFlightStart = null,
        Action<SpriteAssetMemorySnapshot>? memoryObserver = null,
        Action? invalidate = null,
        Action<SpriteAssetManagerControlEventEnvelope>? control = null,
        ISpriteAssetDiagnosticSink? diagnosticSink = null,
        SpriteIndexDecoderOptions? indexOptions = null,
        SpritePngDecoderOptions? pngOptions = null,
        int? maxJsonBytes = null,
        int? maxPngBytes = null)
    {
        if (initialFailureGeneration == ulong.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(initialFailureGeneration));
        var selectedIndexOptions = indexOptions ?? (maxJsonBytes is null
            ? SpriteIndexDecoderOptions.Default
            : SpriteIndexDecoderOptions.Create(maxJsonBytes: maxJsonBytes.Value));
        var selectedPngOptions = pngOptions ?? (maxPngBytes is null
            ? SpritePngDecoderOptions.Default
            : SpritePngDecoderOptions.Create(maxEncodedBytes: maxPngBytes.Value));
        return new SpriteAssetManagerOptions
        {
            InitialFailureGeneration = initialFailureGeneration,
            BeforeFlightStart = beforeFlightStart,
            MemoryObserver = memoryObserver,
            InvalidateCallback = invalidate,
            ControlCallback = control,
            DiagnosticSink = diagnosticSink,
            MaxJsonBytes = maxJsonBytes ?? selectedIndexOptions.MaxJsonBytes,
            MaxPngBytes = maxPngBytes ?? selectedPngOptions.MaxEncodedBytes,
            IndexOptions = selectedIndexOptions,
            PngOptions = selectedPngOptions,
        };
    }
}

internal static class SpritePixelRatioSelector
{
    internal static SpritePixelRatio Select(double deviceScale) => SpriteAssetManager.SelectPixelRatio(deviceScale);
}
