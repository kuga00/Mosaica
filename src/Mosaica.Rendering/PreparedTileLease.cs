using System.Threading;

namespace Mosaica.Rendering;

/// <summary>
/// A non-owning view of a prepared tile. The raw prepared tile is deliberately
/// not exposed; renderers can only use it through the lease Draw overload.
/// </summary>
internal sealed class PreparedTileLease<TPrepared> : IDisposable
    where TPrepared : IPreparedTile
{
    private static readonly AsyncLocal<Action<PreparedTileKey>?> ReleaseObserver = new();
    private static readonly AsyncLocal<Action<PreparedTileKey, PreparedTileLeaseReleaseCategory>?> CategorizedReleaseObserver = new();
    private static readonly AsyncLocal<PreparedTileLeaseReleaseCategory> ReleaseCategory = new();
    private readonly LeaseState _state;
    private readonly AcquirePinDelegate _acquirePin;
    private readonly ReleaseLeaseDelegate _releaseLease;

    internal PreparedTileLease(
        PreparedTileKey key,
        AcquirePinDelegate acquirePin,
        ReleaseLeaseDelegate releaseLease)
    {
        Key = key;
        _state = new LeaseState();
        _acquirePin = acquirePin ?? throw new ArgumentNullException(nameof(acquirePin));
        _releaseLease = releaseLease ?? throw new ArgumentNullException(nameof(releaseLease));
    }

    public PreparedTileKey Key { get; }
    internal static Action<PreparedTileKey>? ReleasedForTesting
    {
        get => ReleaseObserver.Value;
        set => ReleaseObserver.Value = value;
    }
    internal static Action<PreparedTileKey, PreparedTileLeaseReleaseCategory>? CategorizedReleaseForTesting
    {
        get => CategorizedReleaseObserver.Value;
        set => CategorizedReleaseObserver.Value = value;
    }

    internal static IDisposable BeginReleaseCategoryForTesting(PreparedTileLeaseReleaseCategory category)
    {
        var previous = ReleaseCategory.Value;
        ReleaseCategory.Value = category;
        return new ReleaseCategoryScope(previous);
    }

    internal bool IsDisposed => Volatile.Read(ref _state.Disposed) != 0;

    internal LeaseDrawPin<TPrepared> AcquireDrawPin()
    {
        if (Volatile.Read(ref _state.Disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(PreparedTileLease<TPrepared>));
        }

        return _acquirePin(_state);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _state.Disposed, 1) == 0)
        {
            _releaseLease(_state);
            ReleasedForTesting?.Invoke(Key);
            CategorizedReleaseForTesting?.Invoke(Key, ReleaseCategory.Value);
        }
    }

    private sealed class ReleaseCategoryScope(PreparedTileLeaseReleaseCategory previous) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) ReleaseCategory.Value = previous;
        }
    }

    internal sealed class LeaseState
    {
        internal int Disposed;
    }

    internal delegate LeaseDrawPin<TPrepared> AcquirePinDelegate(LeaseState state);
    internal delegate void ReleaseLeaseDelegate(LeaseState state);
}

internal enum PreparedTileLeaseReleaseCategory
{
    Unspecified = 0,
    BranchProgressProbe,
    CaptureNoDrawable,
    CaptureFailureCleanup,
    StaleCaptureCleanup,
    FrameOwnership,
}

internal sealed class LeaseDrawPin<TPrepared> : IDisposable
    where TPrepared : IPreparedTile
{
    private readonly Action _release;
    private int _released;

    internal LeaseDrawPin(TPrepared raw, Action release)
    {
        Raw = raw;
        _release = release ?? throw new ArgumentNullException(nameof(release));
    }

    internal TPrepared Raw { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _release();
        }
    }
}

/// <summary>Prepare-only portion of a renderer, shared with the load coordinator.</summary>
internal interface ITilePreparer<TPrepared>
    where TPrepared : IPreparedTile
{
    RenderBackendKind BackendKind { get; }

    TPrepared PrepareTile(
        string sourceId,
        Mosaica.Core.TileId tile,
        Mosaica.Core.Mvt.DecodedVectorTile decoded,
        Mosaica.Style.CompiledStyle style,
        Mosaica.Core.TileContentRevision contentRevision);
}
