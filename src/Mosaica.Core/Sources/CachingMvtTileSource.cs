namespace Mosaica.Core.Sources;

/// <summary>
/// Adds an LRU cache with expiration and per-key request coalescing to <see cref="IMvtTileSource"/>.
/// </summary>
/// <remarks>
/// Cache hits return the same <see cref="MvtFetchResult"/> instance. Mutating the
/// underlying data array via MemoryMarshal or similar APIs corrupts cached data.
/// </remarks>
internal sealed class CachingMvtTileSource : IMvtTileSource
{
    private readonly IMvtTileSource _inner;
    private readonly CachingMvtTileSourceOptions _options;
    private readonly object _gate = new();
    private readonly Dictionary<CacheKey, Entry> _entries = [];
    private readonly Dictionary<CacheKey, Flight> _inFlight = [];
    private readonly LinkedList<CacheKey> _lru = [];
    private long _payloadBytes;

    public CachingMvtTileSource(IMvtTileSource inner)
        : this(inner, CachingMvtTileSourceOptions.Default) { }

    public CachingMvtTileSource(IMvtTileSource inner, CachingMvtTileSourceOptions options)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        Descriptor = inner.Descriptor;
    }

    public MvtTileSourceDescriptor Descriptor { get; }

    public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = new CacheKey(Descriptor.Id, tile);
        Flight flight;
        bool owner;
        lock (_gate)
        {
            if (TryGetFresh(key, out var cached))
            {
                Touch(_entries[key]);
                return new ValueTask<MvtFetchResult>(cached);
            }

            if (_inFlight.TryGetValue(key, out var existing))
            {
                flight = existing;
                owner = false;
            }
            else
            {
                flight = new Flight();
                _inFlight.Add(key, flight);
                owner = true;
            }
        }

        if (owner) _ = RunFlightAsync(key, tile, flight);
        return AwaitAsync(flight.Completion.Task, cancellationToken);
    }

    private async Task RunFlightAsync(CacheKey key, TileId tile, Flight flight)
    {
        MvtFetchResult? result = null;
        Exception? error = null;
        try
        {
            try { result = await _inner.FetchAsync(tile, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { error = ex; }

            try
            {
                lock (_gate)
                {
                    if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                    {
                        _inFlight.Remove(key);
                    }
                    if (error is null && ShouldStore(result!)) Store(key, result!);
                }
            }
            catch (Exception ex) when (error is null) { error = ex; }
        }
        finally
        {
            if (error is null) flight.Completion.TrySetResult(result!);
            else if (error is OperationCanceledException canceled)
                flight.Completion.TrySetCanceled(canceled.CancellationToken);
            else flight.Completion.TrySetException(error);
        }
    }

    private bool TryGetFresh(CacheKey key, out MvtFetchResult result)
    {
        if (!_entries.TryGetValue(key, out var entry)) { result = null!; return false; }
        if (entry.Ttl != Timeout.InfiniteTimeSpan
            && _options.TimeProvider.GetElapsedTime(entry.Timestamp) >= entry.Ttl)
        {
            Remove(entry);
            result = null!;
            return false;
        }
        result = entry.Result;
        return true;
    }

    private static bool ShouldStore(MvtFetchResult result) => result switch
    {
        MvtFetchResult.Data => true,
        MvtFetchResult.NoData { Reason: NoDataReason.NotFound or NoDataReason.Empty } => true,
        _ => false,
    };

    private void Store(CacheKey key, MvtFetchResult result)
    {
        long payloadBytes = result is MvtFetchResult.Data data ? data.Payload.Length : 0;
        if (payloadBytes > _options.MaxPayloadBytes) return;
        if (_entries.TryGetValue(key, out var old)) Remove(old);
        var entry = new Entry(key, result, _options.TimeProvider.GetTimestamp(),
            result is MvtFetchResult.Data ? _options.DataTtl : _options.NoDataTtl, payloadBytes);
        entry.Node = _lru.AddLast(key);
        _entries.Add(key, entry);
        _payloadBytes += payloadBytes;
        while (_entries.Count > _options.MaxEntries || _payloadBytes > _options.MaxPayloadBytes)
            Remove(_entries[_lru.First!.Value]);
    }

    private void Touch(Entry entry)
    {
        _lru.Remove(entry.Node!);
        entry.Node = _lru.AddLast(entry.Key);
    }

    private void Remove(Entry entry)
    {
        _entries.Remove(entry.Key);
        _lru.Remove(entry.Node!);
        _payloadBytes -= entry.PayloadBytes;
    }

    private static async ValueTask<MvtFetchResult> AwaitAsync(
        Task<MvtFetchResult> task, CancellationToken cancellationToken) =>
        await task.WaitAsync(cancellationToken).ConfigureAwait(false);

    private readonly record struct CacheKey(string SourceId, TileId Tile);
    private sealed class Flight { internal TaskCompletionSource<MvtFetchResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously); }
    private sealed class Entry(CacheKey key, MvtFetchResult result, long timestamp, TimeSpan ttl, long payloadBytes)
    {
        internal CacheKey Key { get; } = key;
        internal MvtFetchResult Result { get; } = result;
        internal long Timestamp { get; } = timestamp;
        internal TimeSpan Ttl { get; } = ttl;
        internal long PayloadBytes { get; } = payloadBytes;
        internal LinkedListNode<CacheKey>? Node { get; set; }
    }
}
