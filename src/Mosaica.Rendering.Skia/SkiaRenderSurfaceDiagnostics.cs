namespace Mosaica.Rendering.Skia;

/// <summary>
/// Scalar-only counters for an owned surface lifetime.  The type is internal so
/// that diagnostics cannot become part of the rendering public contract.
/// </summary>
internal sealed class SkiaRenderSurfaceDiagnostics
{
    private long _ownedSurfaceCreateCount;
    private long _surfaceRentCount;
    private long _idleReuseHitCount;
    private long _committedReturnCount;
    private long _retiredCount;
    private long _nativeSurfaceDisposeCount;
    private long _snapshotCount;
    private long _pngEncodeCount;
    private long _encodedDataCopyCount;

    internal long OwnedSurfaceCreateCount => Volatile.Read(ref _ownedSurfaceCreateCount);
    internal long SurfaceRentCount => Volatile.Read(ref _surfaceRentCount);
    internal long IdleReuseHitCount => Volatile.Read(ref _idleReuseHitCount);
    internal long CommittedReturnCount => Volatile.Read(ref _committedReturnCount);
    internal long RetiredCount => Volatile.Read(ref _retiredCount);
    internal long NativeSurfaceDisposeCount => Volatile.Read(ref _nativeSurfaceDisposeCount);
    internal long SnapshotCount => Volatile.Read(ref _snapshotCount);
    internal long PngEncodeCount => Volatile.Read(ref _pngEncodeCount);
    internal long EncodedDataCopyCount => Volatile.Read(ref _encodedDataCopyCount);

    // Short aliases make the scalar surface of this internal test seam easy to
    // consume without introducing another object graph or callback collection.
    internal long CreateCount => OwnedSurfaceCreateCount;
    internal long SurfaceCreateCount => OwnedSurfaceCreateCount;
    internal long RentCount => SurfaceRentCount;
    internal long ReuseHitCount => IdleReuseHitCount;
    internal long IdleHitCount => IdleReuseHitCount;
    internal long ReturnCount => CommittedReturnCount;
    internal long CommittedReturns => CommittedReturnCount;
    internal long RetireCount => RetiredCount;
    internal long RetirementCount => RetiredCount;
    internal long NativeDisposeCount => NativeSurfaceDisposeCount;
    internal long SurfaceDisposeCount => NativeSurfaceDisposeCount;
    internal long EncodeCount => PngEncodeCount;
    internal long EncodedCopyCount => EncodedDataCopyCount;

    internal SkiaRenderSurfaceDiagnosticsSnapshot Snapshot() => new(
        OwnedSurfaceCreateCount,
        SurfaceRentCount,
        IdleReuseHitCount,
        CommittedReturnCount,
        RetiredCount,
        NativeSurfaceDisposeCount,
        SnapshotCount,
        PngEncodeCount,
        EncodedDataCopyCount);

    internal void RecordOwnedSurfaceCreate() => Increment(ref _ownedSurfaceCreateCount);
    internal void RecordSurfaceRent() => Increment(ref _surfaceRentCount);
    internal void RecordIdleReuseHit() => Increment(ref _idleReuseHitCount);
    internal void RecordCommittedReturn() => Increment(ref _committedReturnCount);
    internal void RecordRetired() => Increment(ref _retiredCount);
    internal void RecordNativeSurfaceDispose() => Increment(ref _nativeSurfaceDisposeCount);
    internal void RecordSnapshot() => Increment(ref _snapshotCount);
    internal void RecordPngEncode() => Increment(ref _pngEncodeCount);
    internal void RecordEncodedDataCopy() => Increment(ref _encodedDataCopyCount);

    private static void Increment(ref long value)
    {
        while (true)
        {
            var current = Volatile.Read(ref value);
            if (current == long.MaxValue) return;
            if (Interlocked.CompareExchange(ref value, current + 1, current) == current) return;
        }
    }
}

internal readonly record struct SkiaRenderSurfaceDiagnosticsSnapshot(
    long OwnedSurfaceCreateCount,
    long SurfaceRentCount,
    long IdleReuseHitCount,
    long CommittedReturnCount,
    long RetiredCount,
    long NativeSurfaceDisposeCount,
    long SnapshotCount,
    long PngEncodeCount,
    long EncodedDataCopyCount);
