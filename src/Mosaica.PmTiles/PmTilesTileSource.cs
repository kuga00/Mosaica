using Mosaica.Core;
using Mosaica.Core.Sources;
using System.Security.Cryptography;

namespace Mosaica.PmTiles;

/// <summary>
/// Reads MVT tiles from a PMTiles v3 archive through a transport-free reader.
/// </summary>
/// <remarks>
/// <para>
/// The reader is borrowed, not owned.  Callers must keep it alive until this
/// source has been disposed and must dispose the reader themselves afterwards.
/// </para>
/// <para>
/// Leaf directories use a bounded LRU and a lifetime-scoped single-flight. A
/// caller cancellation only detaches that caller from a shared flight; source
/// disposal cancels the lifetime token and waits for every registered I/O
/// operation and shared flight to settle.
/// </para>
/// </remarks>
internal sealed class PmTilesTileSource : IMvtTileSource, IAsyncDisposable
{
    private const int HeaderReadBytes = 16 * 1024;

    private readonly object _gate = new();
    private readonly IRandomAccessReader _reader;
    private readonly PmTilesHeader _header;
    private readonly PmTilesDirectory _rootDirectory;
    private readonly PmTilesTileSourceOptions _options;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<LeafKey, LeafCacheEntry> _leafCache = [];
    private readonly LinkedList<LeafKey> _leafLru = [];
    private readonly Dictionary<LeafKey, LeafFlight> _leafFlights = [];
    private readonly HashSet<Task> _activeOperations = [];
    private readonly TaskCompletionSource<object?> _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private LifecycleState _state = LifecycleState.Open;
    private long _cachedLeafBytes;

    private PmTilesTileSource(
        IRandomAccessReader reader,
        PmTilesHeader header,
        PmTilesDirectory rootDirectory,
        PmTilesTileSourceOptions options,
        string id,
        PmTilesMetadata metadata)
    {
        _reader = reader;
        _header = header;
        _rootDirectory = rootDirectory;
        _options = options;
        Metadata = metadata;
        Descriptor = new MvtTileSourceDescriptor(
            id,
            new TilePyramidSpec(header.MinZoom, header.MaxZoom, options.WrapX),
            header.Bounds);
    }

    /// <summary>
    /// Opens an archive using the default resource and cache limits.
    /// </summary>
    public static ValueTask<PmTilesTileSource> OpenAsync(
        IRandomAccessReader reader,
        string id,
        CancellationToken cancellationToken) =>
        OpenAsync(reader, id, PmTilesTileSourceOptions.Default, cancellationToken);

    /// <summary>Opens an archive using explicit resource and cache limits.</summary>
    public static ValueTask<PmTilesTileSource> OpenAsync(
        IRandomAccessReader reader,
        string id,
        PmTilesTileSourceOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("The source id must not be empty.", nameof(id));
        }

        if (id != id.Trim())
        {
            throw new ArgumentException(
                "The source id must not have leading or trailing whitespace.",
                nameof(id));
        }

        return OpenCoreAsync(reader, id, options, cancellationToken, null, null);
    }

    /// <inheritdoc />
    public MvtTileSourceDescriptor Descriptor { get; }

    /// <summary>Metadata captured atomically with this source-open instance.</summary>
    public PmTilesMetadata Metadata { get; }

    /// <inheritdoc />
    /// <remarks>
    /// This method intentionally is not marked <c>async</c>. Availability is
    /// checked synchronously and outside-range requests never touch the reader.
    /// </remarks>
    public ValueTask<MvtFetchResult> FetchAsync(
        TileId tile,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var availability = TileAvailability.Available;
        ActiveOperation? operation = null;

        lock (_gate)
        {
            ThrowIfNotOpen();
            availability = Descriptor.GetAvailability(tile);

            if (availability == TileAvailability.Available)
            {
                operation = new ActiveOperation();
                _activeOperations.Add(operation.Completion.Task);
            }
        }

        if (availability != TileAvailability.Available)
        {
            var reason = availability == TileAvailability.OutOfZoomRange
                ? NoDataReason.OutOfZoomRange
                : NoDataReason.OutOfBounds;
            return new ValueTask<MvtFetchResult>(MvtFetchResult.FromNoData(tile, reason));
        }

        return FetchWithOperationAsync(tile, cancellationToken, operation!);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Task[] operations;
        var startShutdown = false;

        lock (_gate)
        {
            if (_state == LifecycleState.Disposed)
            {
                return ValueTask.CompletedTask;
            }

            if (_state == LifecycleState.Disposing)
            {
                return new ValueTask(_disposeCompletion.Task);
            }

            // This transition is the linearization point. No later fetch or
            // leaf-flight registration can enter the active set.
            _state = LifecycleState.Disposing;
            operations = _activeOperations.ToArray();
            startShutdown = true;
        }

        if (startShutdown)
        {
            try
            {
                _lifetime.Cancel();
            }
            catch (Exception)
            {
                // A reader may register a throwing cancellation callback. It
                // must not prevent the source from waiting for other work.
            }

            _ = FinishDisposeAsync(operations);
        }

        return new ValueTask(_disposeCompletion.Task);
    }

    private static async ValueTask<PmTilesTileSource> OpenCoreAsync(
        IRandomAccessReader reader,
        string id,
        PmTilesTileSourceOptions options,
        CancellationToken cancellationToken,
        ReadOnlyMemory<byte>? identityNonce,
        PmTilesOpenTestHooks? testHooks)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var firstRead = new byte[HeaderReadBytes];
        var read = await reader
            .ReadAsync(0, firstRead, cancellationToken)
            .ConfigureAwait(false);

        if (read < 0 || read > firstRead.Length)
        {
            throw new PmTilesArchiveException(
                $"The reader returned an invalid byte count ({read}) for the PMTiles preamble.");
        }

        var headerBytes = firstRead.AsSpan(0, read);
        // Keep PmTilesHeader.Parse's Stage 2 contract intact while exposing a
        // more actionable exception from the source factory for zstd.
        if (headerBytes.Length >= PmTilesHeader.SerializedLength
            && (headerBytes[97] == (byte)PmTilesCompression.Zstd
                || headerBytes[98] == (byte)PmTilesCompression.Zstd))
        {
            throw new NotSupportedException("PMTiles zstd compression is not supported.");
        }

        var header = PmTilesHeader.Parse(headerBytes);
        var knownLength = await reader.GetLengthAsync(cancellationToken).ConfigureAwait(false);
        ValidateArchiveLength(header, knownLength);

        if (header.RootDirectoryLength > options.MaxCompressedBytes)
        {
            throw ResourceLoadExceptionInfo.Mark(
                new PmTilesArchiveException("The compressed root directory exceeds the configured size limit."),
                ResourceLoadIssue.Unspecified);
        }

        var rootEnd = checked(header.RootDirectoryOffset + header.RootDirectoryLength);
        if (rootEnd > read)
        {
            throw new PmTilesArchiveException(
                $"The resource ended after {read} bytes; the root directory ends at {rootEnd}.");
        }

        var rootStart = checked((int)header.RootDirectoryOffset);
        var rootLength = checked((int)header.RootDirectoryLength);
        var rootBytes = PmTilesDecompressor.Decompress(
            firstRead.AsSpan(rootStart, rootLength),
            header.InternalCompression,
            options.MaxDirectoryBytes,
            options.MaxCompressedBytes);
        var rootDirectory = PmTilesDirectory.Parse(
            rootBytes,
            options.MaxDirectoryEntries,
            options.MaxVarintBytes);

        byte[] compressedMetadata;
        if (header.JsonMetadataLength == 0)
        {
            compressedMetadata = [];
        }
        else
        {
            if (header.JsonMetadataLength > options.MaxCompressedBytes)
                throw ResourceLoadExceptionInfo.Mark(
                    new PmTilesArchiveException("The compressed metadata exceeds the configured size limit."),
                    ResourceLoadIssue.Unspecified);
            compressedMetadata = new byte[checked((int)header.JsonMetadataLength)];
            await reader.ReadExactAsync(
                    header.JsonMetadataOffset,
                    compressedMetadata,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        testHooks?.BeforeMetadataDecompress?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        var metadataBytes = compressedMetadata.Length == 0
            ? Array.Empty<byte>()
            : PmTilesDecompressor.Decompress(
                compressedMetadata,
                header.InternalCompression,
                options.MaxDirectoryBytes,
                options.MaxCompressedBytes);
        testHooks?.AfterMetadataDecompress?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        var parsedMetadata = PmTilesMetadataParser.Parse(
            metadataBytes,
            cancellationToken,
            testHooks?.MetadataParseStarted);
        testHooks?.AfterMetadataParse?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        var nonce = identityNonce ?? RandomNumberGenerator.GetBytes(16);
        var identity = CreateContentIdentity(
            firstRead.AsSpan(0, PmTilesHeader.SerializedLength),
            compressedMetadata,
            firstRead.AsSpan(rootStart, rootLength),
            nonce.Span);
        var metadata = new PmTilesMetadata(
            identity,
            parsedMetadata.Attribution,
            parsedMetadata.ProfileId,
            parsedMetadata.NotRequired);

        testHooks?.BeforeSourcePublish?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        return new PmTilesTileSource(reader, header, rootDirectory, options, id, metadata);
    }

    private static string CreateContentIdentity(
        ReadOnlySpan<byte> header,
        ReadOnlySpan<byte> metadata,
        ReadOnlySpan<byte> rootDirectory,
        ReadOnlySpan<byte> nonce)
    {
        if (nonce.IsEmpty)
            throw new ArgumentException("The identity nonce must not be empty.", nameof(nonce));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header);
        hash.AppendData(metadata);
        hash.AppendData(rootDirectory);
        return $"pmtiles:{Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()}:{Convert.ToHexString(nonce).ToLowerInvariant()}";
    }

    internal static ValueTask<PmTilesTileSource> OpenForTestsAsync(
        IRandomAccessReader reader,
        string id,
        PmTilesTileSourceOptions options,
        CancellationToken cancellationToken,
        ReadOnlyMemory<byte> identityNonce,
        PmTilesOpenTestHooks? testHooks = null) =>
        OpenCoreAsync(reader, id, options, cancellationToken, identityNonce, testHooks);

    internal static string CreateContentIdentityForTests(
        ReadOnlySpan<byte> header,
        ReadOnlySpan<byte> metadata,
        ReadOnlySpan<byte> rootDirectory,
        ReadOnlySpan<byte> nonce) =>
        CreateContentIdentity(header, metadata, rootDirectory, nonce);

    private async ValueTask<MvtFetchResult> FetchWithOperationAsync(
        TileId tile,
        CancellationToken callerToken,
        ActiveOperation operation)
    {
        try
        {
            return await FetchCoreAsync(tile, callerToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _activeOperations.Remove(operation.Completion.Task);
                operation.Completion.TrySetResult(null);
            }
        }
    }

    private async ValueTask<MvtFetchResult> FetchCoreAsync(
        TileId tile,
        CancellationToken callerToken)
    {
        try
        {
            callerToken.ThrowIfCancellationRequested();
            var tileId = PmTilesTileId.ToTileId(tile);
            var entry = _rootDirectory.Find(tileId);
            if (entry is null)
            {
                return MvtFetchResult.FromNoData(tile, NoDataReason.NotFound);
            }

            var leafDepth = 0;
            while (entry.Value.IsLeaf)
            {
                if (++leafDepth > _options.MaxLeafDepth)
                {
                    throw new PmTilesArchiveException(
                        "The PMTiles leaf-directory depth exceeds the configured limit.");
                }

                var pointer = entry.Value;
                var leaf = await GetLeafDirectoryAsync(
                        new LeafKey(pointer.Offset, pointer.Length),
                        callerToken)
                    .ConfigureAwait(false);
                callerToken.ThrowIfCancellationRequested();
                entry = leaf.Find(tileId);

                if (entry is null)
                {
                    return MvtFetchResult.FromNoData(tile, NoDataReason.NotFound);
                }
            }

            var tileEntry = entry.Value;
            var compressed = await ReadSectionAsync(
                    _header.TileDataOffset,
                    _header.TileDataLength,
                    tileEntry.Offset,
                    tileEntry.Length,
                    _options.MaxCompressedBytes,
                    "tile data",
                    callerToken)
                .ConfigureAwait(false);

            var payload = PmTilesDecompressor.Decompress(
                compressed,
                _header.TileCompression,
                _options.MaxTileBytes,
                _options.MaxCompressedBytes);
            callerToken.ThrowIfCancellationRequested();

            return payload.Length == 0
                ? MvtFetchResult.FromNoData(tile, NoDataReason.Empty)
                : MvtFetchResult.FromData(tile, payload);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (PmTilesArchiveException ex)
        {
            return MvtFetchResult.FromPermanentFailure(
                tile,
                new FailureInfo("The PMTiles archive is invalid.", ex));
        }
        catch (TimeoutException ex)
        {
            return MvtFetchResult.FromTransientFailure(
                tile,
                new FailureInfo("The PMTiles read timed out.", ex));
        }
        catch (PmTilesTransportException ex)
        {
            var failure = new FailureInfo(
                "The PMTiles read failed at the transport level.",
                ex);
            return ex.IsTransient
                ? MvtFetchResult.FromTransientFailure(tile, failure)
                : MvtFetchResult.FromPermanentFailure(tile, failure);
        }
        catch (IOException ex)
        {
            return MvtFetchResult.FromTransientFailure(
                tile,
                new FailureInfo("The PMTiles read failed at the transport level.", ex));
        }
    }

    private ValueTask<PmTilesDirectory> GetLeafDirectoryAsync(
        LeafKey key,
        CancellationToken callerToken)
    {
        LeafFlight flight;
        var owner = false;

        lock (_gate)
        {
            ThrowIfNotOpen();

            if (_leafCache.TryGetValue(key, out var cached))
            {
                TouchLeaf(cached);
                return new ValueTask<PmTilesDirectory>(cached.Directory);
            }

            if (_leafFlights.TryGetValue(key, out var existing))
            {
                flight = existing;
            }
            else
            {
                flight = new LeafFlight();
                _leafFlights.Add(key, flight);
                _activeOperations.Add(flight.Completion.Task);
                owner = true;
            }
        }

        if (owner)
        {
            _ = RunLeafFlightAsync(key, flight);
        }

        return AwaitSharedAsync(flight.Completion.Task, callerToken);
    }

    private async Task RunLeafFlightAsync(LeafKey key, LeafFlight flight)
    {
        try
        {
            var compressed = await ReadSectionAsync(
                    _header.LeafDirectoriesOffset,
                    _header.LeafDirectoriesLength,
                    key.Offset,
                    key.Length,
                    _options.MaxCompressedBytes,
                    "leaf directory",
                    _lifetime.Token)
                .ConfigureAwait(false);
            var bytes = PmTilesDecompressor.Decompress(
                compressed,
                _header.InternalCompression,
                _options.MaxDirectoryBytes,
                _options.MaxCompressedBytes);
            var directory = PmTilesDirectory.Parse(
                bytes,
                _options.MaxDirectoryEntries,
                _options.MaxVarintBytes);

            lock (_gate)
            {
                if (_state == LifecycleState.Open)
                {
                    StoreLeaf(key, directory, bytes.LongLength);
                }

                flight.Completion.TrySetResult(directory);
                RemoveFlight(key, flight);
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                // Failed flights are never cached and must be removed so a
                // later request can retry the read.
                flight.Completion.TrySetException(ex);
                RemoveFlight(key, flight);
            }
        }
    }

    private async ValueTask<byte[]> ReadSectionAsync(
        long sectionOffset,
        long sectionLength,
        long relativeOffset,
        long length,
        int maxCompressedBytes,
        string sectionName,
        CancellationToken callerToken)
    {
        ValidateSectionRange(sectionOffset, sectionLength, relativeOffset, length, sectionName);

        if (length > maxCompressedBytes)
        {
            throw new PmTilesArchiveException(
                $"The compressed {sectionName} exceeds the configured size limit.");
        }

        var count = checked((int)length);
        var buffer = new byte[count];
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            callerToken,
            _lifetime.Token);
        await _reader.ReadExactAsync(
                checked(sectionOffset + relativeOffset),
                buffer,
                linked.Token)
            .ConfigureAwait(false);
        return buffer;
    }

    private void StoreLeaf(LeafKey key, PmTilesDirectory directory, long byteCount)
    {
        if (byteCount > _options.MaxCachedLeafBytes)
        {
            return;
        }

        if (_leafCache.TryGetValue(key, out var old))
        {
            RemoveLeaf(old);
        }

        var entry = new LeafCacheEntry(key, directory, byteCount);
        entry.Node = _leafLru.AddLast(key);
        _leafCache.Add(key, entry);
        _cachedLeafBytes = checked(_cachedLeafBytes + byteCount);

        while (_leafCache.Count > _options.MaxCachedLeafEntries
            || _cachedLeafBytes > _options.MaxCachedLeafBytes)
        {
            var first = _leafLru.First
                ?? throw new InvalidOperationException("The leaf LRU is inconsistent.");
            RemoveLeaf(_leafCache[first.Value]);
        }
    }

    private void TouchLeaf(LeafCacheEntry entry)
    {
        _leafLru.Remove(entry.Node);
        entry.Node = _leafLru.AddLast(entry.Key);
    }

    private void RemoveLeaf(LeafCacheEntry entry)
    {
        _leafCache.Remove(entry.Key);
        _leafLru.Remove(entry.Node);
        _cachedLeafBytes -= entry.ByteCount;
    }

    private void RemoveFlight(LeafKey key, LeafFlight flight)
    {
        if (_leafFlights.TryGetValue(key, out var current)
            && ReferenceEquals(current, flight))
        {
            _leafFlights.Remove(key);
        }

        _activeOperations.Remove(flight.Completion.Task);
    }

    private async Task FinishDisposeAsync(Task[] operations)
    {
        try
        {
            await Task.WhenAll(operations).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Fetch failures are delivered to their callers. Disposal waits for
            // them but does not turn an I/O failure into a shutdown failure.
        }
        finally
        {
            lock (_gate)
            {
                _leafFlights.Clear();
                _activeOperations.Clear();
                _leafCache.Clear();
                _leafLru.Clear();
                _cachedLeafBytes = 0;
                _state = LifecycleState.Disposed;
            }

            _lifetime.Dispose();
            _disposeCompletion.TrySetResult(null);
        }
    }

    private static async ValueTask<T> AwaitSharedAsync<T>(
        Task<T> task,
        CancellationToken callerToken) =>
        await task.WaitAsync(callerToken).ConfigureAwait(false);

    private void ThrowIfNotOpen()
    {
        if (_state != LifecycleState.Open)
        {
            throw new ObjectDisposedException(nameof(PmTilesTileSource));
        }
    }

    private static void ValidateArchiveLength(PmTilesHeader header, long? length)
    {
        if (length is not { } knownLength)
        {
            return;
        }

        if (knownLength < 0)
        {
            throw new PmTilesArchiveException("The reader returned a negative resource length.");
        }

        ValidateAbsoluteSection(header.RootDirectoryOffset, header.RootDirectoryLength, knownLength, "root directory");
        ValidateAbsoluteSection(header.JsonMetadataOffset, header.JsonMetadataLength, knownLength, "metadata");
        ValidateAbsoluteSection(header.LeafDirectoriesOffset, header.LeafDirectoriesLength, knownLength, "leaf directory");
        ValidateAbsoluteSection(header.TileDataOffset, header.TileDataLength, knownLength, "tile data");
    }

    private static void ValidateAbsoluteSection(long offset, long length, long resourceLength, string name)
    {
        try
        {
            if (offset < 0 || length < 0 || checked(offset + length) > resourceLength)
            {
                throw new PmTilesArchiveException(
                    $"The {name} section is outside the resource length.");
            }
        }
        catch (OverflowException ex)
        {
            throw new PmTilesArchiveException($"The {name} section range overflows.", ex);
        }
    }

    private static void ValidateSectionRange(
        long sectionOffset,
        long sectionLength,
        long relativeOffset,
        long length,
        string sectionName)
    {
        try
        {
            if (sectionOffset < 0 || sectionLength < 0 || relativeOffset < 0 || length <= 0
                || relativeOffset > sectionLength
                || checked(relativeOffset + length) > sectionLength)
            {
                throw new PmTilesArchiveException(
                    $"The {sectionName} entry is outside its section.");
            }

            _ = checked(sectionOffset + relativeOffset);
        }
        catch (OverflowException ex)
        {
            throw new PmTilesArchiveException(
                $"The {sectionName} entry range overflows.", ex);
        }
    }

    private enum LifecycleState
    {
        Open,
        Disposing,
        Disposed,
    }

    private readonly record struct LeafKey(long Offset, long Length);

    private sealed class ActiveOperation
    {
        internal TaskCompletionSource<object?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class LeafFlight
    {
        internal TaskCompletionSource<PmTilesDirectory> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class LeafCacheEntry(LeafKey key, PmTilesDirectory directory, long byteCount)
    {
        internal LeafKey Key { get; } = key;
        internal PmTilesDirectory Directory { get; } = directory;
        internal long ByteCount { get; } = byteCount;
        internal LinkedListNode<LeafKey> Node { get; set; } = null!;
    }
}
