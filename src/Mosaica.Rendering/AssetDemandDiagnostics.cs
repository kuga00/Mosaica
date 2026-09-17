using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering;

/// <summary>
/// Optional, internal-only counters used to observe asset demand without
/// becoming a second cache owner.  The instance is normally null; callers that
/// do not opt in pay only the null check at each instrumentation point.
/// </summary>
internal sealed class AssetDemandDiagnostics
{
    private long _glyphDemandPassCount;
    private long _glyphInputDemandCount;
    private long _glyphDistinctIdentityCount;
    private long _glyphManagerAdmissionCount;
    private long _glyphAcceptedCount;
    private long _glyphAlreadyTrackedCount;
    private long _glyphSuppressedQueuedCount;
    private long _glyphSuppressedRetryCount;
    private long _glyphEpochExhaustedCount;
    private long _glyphDisposedCount;
    private long _glyphResolverFlightStartCount;
    private long _glyphPbfDecodeStartCount;
    private long _glyphReadyPublishCount;
    private long _glyphTerminalFailurePublishCount;
    private long _glyphTransientFailurePublishCount;
    private long _glyphNotFoundPublishCount;
    private long _glyphReadyEvictionCount;
    private long _glyphExplicitInvalidateCount;

    private long _spriteDemandPassCount;
    private long _spriteManagerAdmissionCount;
    private long _spriteAcceptedCount;
    private long _spriteAlreadyTrackedCount;
    private long _spriteEpochExhaustedCount;
    private long _spriteDisposedCount;
    private long _spriteJsonResolverStartCount;
    private long _spriteJsonParseStartCount;
    private long _spritePngResolverStartCount;
    private long _spritePngDecodeStartCount;
    private long _spriteAtlasBuildStartCount;
    private long _spriteAtlasReadyPublishCount;
    private long _spriteFailurePublishCount;
    private long _spriteRatioSpecificInvalidateCount;

    internal void RecordGlyphDemand(int inputCount, int distinctCount)
    {
        Increment(ref _glyphDemandPassCount);
        Add(ref _glyphInputDemandCount, inputCount);
        Add(ref _glyphDistinctIdentityCount, distinctCount);
    }

    internal void RecordGlyphDistinctIdentities(int distinctCount) =>
        Add(ref _glyphDistinctIdentityCount, distinctCount);

    internal void RecordGlyphAdmission(GlyphEnsureResult result)
    {
        Increment(ref _glyphManagerAdmissionCount);
        switch (result)
        {
            case GlyphEnsureResult.Accepted: Increment(ref _glyphAcceptedCount); break;
            case GlyphEnsureResult.AlreadyTracked: Increment(ref _glyphAlreadyTrackedCount); break;
            case GlyphEnsureResult.SuppressedQueuedInternally: Increment(ref _glyphSuppressedQueuedCount); break;
            case GlyphEnsureResult.SuppressedRetryRequired: Increment(ref _glyphSuppressedRetryCount); break;
            case GlyphEnsureResult.EpochExhausted: Increment(ref _glyphEpochExhaustedCount); break;
            case GlyphEnsureResult.Disposed: Increment(ref _glyphDisposedCount); break;
        }
    }

    internal void RecordGlyphResolverFlightStart() => Increment(ref _glyphResolverFlightStartCount);
    internal void RecordGlyphPbfDecodeStart() => Increment(ref _glyphPbfDecodeStartCount);
    internal void RecordGlyphReadyPublish() => Increment(ref _glyphReadyPublishCount);
    internal void RecordGlyphFailurePublish(StyleAssetRetryDisposition disposition, bool notFound)
    {
        if (notFound) Increment(ref _glyphNotFoundPublishCount);
        else if (disposition == StyleAssetRetryDisposition.Terminal) Increment(ref _glyphTerminalFailurePublishCount);
        else Increment(ref _glyphTransientFailurePublishCount);
    }

    internal void RecordGlyphReadyEviction() => Increment(ref _glyphReadyEvictionCount);
    internal void RecordGlyphExplicitInvalidate() => Increment(ref _glyphExplicitInvalidateCount);

    internal void RecordSpriteDemandPass() => Increment(ref _spriteDemandPassCount);

    internal void RecordSpriteAdmission(SpriteEnsureResultKind result)
    {
        Increment(ref _spriteManagerAdmissionCount);
        switch (result)
        {
            case SpriteEnsureResultKind.Accepted: Increment(ref _spriteAcceptedCount); break;
            case SpriteEnsureResultKind.AlreadyTracked: Increment(ref _spriteAlreadyTrackedCount); break;
            case SpriteEnsureResultKind.EpochExhausted: Increment(ref _spriteEpochExhaustedCount); break;
            case SpriteEnsureResultKind.Disposed: Increment(ref _spriteDisposedCount); break;
        }
    }

    internal void RecordSpriteJsonResolverStart() => Increment(ref _spriteJsonResolverStartCount);
    internal void RecordSpriteJsonParseStart() => Increment(ref _spriteJsonParseStartCount);
    internal void RecordSpritePngResolverStart() => Increment(ref _spritePngResolverStartCount);
    internal void RecordSpritePngDecodeStart() => Increment(ref _spritePngDecodeStartCount);
    internal void RecordSpriteAtlasBuildStart() => Increment(ref _spriteAtlasBuildStartCount);
    internal void RecordSpriteAtlasReadyPublish() => Increment(ref _spriteAtlasReadyPublishCount);
    internal void RecordSpriteFailurePublish() => Increment(ref _spriteFailurePublishCount);
    internal void RecordSpriteRatioSpecificInvalidate() => Increment(ref _spriteRatioSpecificInvalidateCount);

    internal AssetDemandDiagnosticsSnapshot GetSnapshot() => new(
        GlyphDemandPassCount: Read(ref _glyphDemandPassCount),
        GlyphInputDemandCount: Read(ref _glyphInputDemandCount),
        GlyphDistinctIdentityCount: Read(ref _glyphDistinctIdentityCount),
        GlyphManagerAdmissionCount: Read(ref _glyphManagerAdmissionCount),
        GlyphAcceptedCount: Read(ref _glyphAcceptedCount),
        GlyphAlreadyTrackedCount: Read(ref _glyphAlreadyTrackedCount),
        GlyphSuppressedQueuedCount: Read(ref _glyphSuppressedQueuedCount),
        GlyphSuppressedRetryCount: Read(ref _glyphSuppressedRetryCount),
        GlyphEpochExhaustedCount: Read(ref _glyphEpochExhaustedCount),
        GlyphDisposedCount: Read(ref _glyphDisposedCount),
        GlyphResolverFlightStartCount: Read(ref _glyphResolverFlightStartCount),
        GlyphPbfDecodeStartCount: Read(ref _glyphPbfDecodeStartCount),
        GlyphReadyPublishCount: Read(ref _glyphReadyPublishCount),
        GlyphTerminalFailurePublishCount: Read(ref _glyphTerminalFailurePublishCount),
        GlyphTransientFailurePublishCount: Read(ref _glyphTransientFailurePublishCount),
        GlyphNotFoundPublishCount: Read(ref _glyphNotFoundPublishCount),
        GlyphReadyEvictionCount: Read(ref _glyphReadyEvictionCount),
        GlyphExplicitInvalidateCount: Read(ref _glyphExplicitInvalidateCount),
        SpriteDemandPassCount: Read(ref _spriteDemandPassCount),
        SpriteManagerAdmissionCount: Read(ref _spriteManagerAdmissionCount),
        SpriteAcceptedCount: Read(ref _spriteAcceptedCount),
        SpriteAlreadyTrackedCount: Read(ref _spriteAlreadyTrackedCount),
        SpriteEpochExhaustedCount: Read(ref _spriteEpochExhaustedCount),
        SpriteDisposedCount: Read(ref _spriteDisposedCount),
        SpriteJsonResolverStartCount: Read(ref _spriteJsonResolverStartCount),
        SpriteJsonParseStartCount: Read(ref _spriteJsonParseStartCount),
        SpritePngResolverStartCount: Read(ref _spritePngResolverStartCount),
        SpritePngDecodeStartCount: Read(ref _spritePngDecodeStartCount),
        SpriteAtlasBuildStartCount: Read(ref _spriteAtlasBuildStartCount),
        SpriteAtlasReadyPublishCount: Read(ref _spriteAtlasReadyPublishCount),
        SpriteFailurePublishCount: Read(ref _spriteFailurePublishCount),
        SpriteRatioSpecificInvalidateCount: Read(ref _spriteRatioSpecificInvalidateCount));

    private static long Read(ref long location) => Interlocked.Read(ref location);

    private static void Increment(ref long location) => Add(ref location, 1);

    private static void Add(ref long location, long amount)
    {
        if (amount <= 0) return;
        while (true)
        {
            var current = Volatile.Read(ref location);
            if (current == long.MaxValue) return;
            var next = amount > long.MaxValue - current ? long.MaxValue : current + amount;
            if (Interlocked.CompareExchange(ref location, next, current) == current) return;
        }
    }
}

internal sealed record AssetDemandDiagnosticsSnapshot(
    long GlyphDemandPassCount,
    long GlyphInputDemandCount,
    long GlyphDistinctIdentityCount,
    long GlyphManagerAdmissionCount,
    long GlyphAcceptedCount,
    long GlyphAlreadyTrackedCount,
    long GlyphSuppressedQueuedCount,
    long GlyphSuppressedRetryCount,
    long GlyphEpochExhaustedCount,
    long GlyphDisposedCount,
    long GlyphResolverFlightStartCount,
    long GlyphPbfDecodeStartCount,
    long GlyphReadyPublishCount,
    long GlyphTerminalFailurePublishCount,
    long GlyphTransientFailurePublishCount,
    long GlyphNotFoundPublishCount,
    long GlyphReadyEvictionCount,
    long GlyphExplicitInvalidateCount,
    long SpriteDemandPassCount,
    long SpriteManagerAdmissionCount,
    long SpriteAcceptedCount,
    long SpriteAlreadyTrackedCount,
    long SpriteEpochExhaustedCount,
    long SpriteDisposedCount,
    long SpriteJsonResolverStartCount,
    long SpriteJsonParseStartCount,
    long SpritePngResolverStartCount,
    long SpritePngDecodeStartCount,
    long SpriteAtlasBuildStartCount,
    long SpriteAtlasReadyPublishCount,
    long SpriteFailurePublishCount,
    long SpriteRatioSpecificInvalidateCount);
