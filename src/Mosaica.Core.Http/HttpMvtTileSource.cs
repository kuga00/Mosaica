using Mosaica.Core.Sources;

namespace Mosaica.Core.Http;

/// <summary>
/// Fetches vector tiles with <see cref="HttpClient"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>No decoding.</b> Returns raw MVT bytes.
/// </para>
/// <para>
/// <b>No retries.</b> Reports <c>Retry-After</c> via
/// <see cref="MvtFetchMetadata.RetryAfter"/> so callers decide when to retry.
/// Independent retries would interfere with the caller's congestion control.
/// </para>
/// <para>
/// <b>The caller owns the injected <see cref="HttpClient"/>.</b>
/// This type does not implement <see cref="IDisposable"/>.
/// </para>
/// </remarks>
public sealed class HttpMvtTileSource : IMvtTileSource
{
    private readonly HttpClient _client;
    private readonly HttpMvtTileSourceOptions _options;

    /// <summary>
    /// Creates a tile source.
    /// </summary>
    /// <param name="client">
    /// The <see cref="HttpClient"/> to use. The caller retains ownership and disposes it.
    /// </param>
    /// <param name="descriptor">The tile source descriptor.</param>
    /// <param name="options">Required settings. Cannot be <c>null</c> (use the two-argument overload for the defaults).</param>
    /// <remarks>
    /// <b>Limits the scheme to <c>http</c> or <c>https</c>.</b>
    /// <see cref="TileUriTemplate"/> deliberately allows other schemes
    /// (so the contract does not reject future file sources). The layer that knows
    /// how tiles are fetched is the one that limits it.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// Any argument is <c>null</c>. Passing <c>null</c> for <paramref name="options"/>
    /// is not the same as omitting the argument.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The template's scheme is not <c>http</c> or <c>https</c>.
    /// </exception>
    public HttpMvtTileSource(
        HttpClient client,
        MvtTileSourceDescriptor descriptor,
        HttpMvtTileSourceOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(options);

        // Do not judge the scheme by a prefix of the template string.
        // Case differences and forms such as "https+foo:" could be misjudged,
        // so look at the Scheme of the Uri actually built.
        var probe = descriptor.BuildUri(new TileId(0, 0, 0));

        if (!probe.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !probe.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"The template scheme must be http or https, but was '{probe.Scheme}'.",
                nameof(descriptor));
        }

        _client = client;
        Descriptor = descriptor;
        _options = options;
    }

    /// <summary>
    /// Creates a tile source with default settings.
    /// </summary>
    /// <param name="client">
    /// The <see cref="HttpClient"/> to use. The caller retains ownership.
    /// </param>
    /// <param name="descriptor">The tile source descriptor.</param>
    /// <exception cref="ArgumentNullException">
    /// Any argument is <c>null</c>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The template's scheme is not <c>http</c> or <c>https</c>.
    /// </exception>
    public HttpMvtTileSource(HttpClient client, MvtTileSourceDescriptor descriptor)
        : this(client, descriptor, HttpMvtTileSourceOptions.Default)
    {
    }

    /// <inheritdoc />
    public MvtTileSourceDescriptor Descriptor { get; }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// For tiles outside coverage, returns <see cref="MvtFetchResult.NoData"/>
    /// without a network request. Cancellation propagates as an exception.
    /// </para>
    /// <para>
    /// Avoid an async state machine for the out-of-coverage fast path.
    /// Delegate only when a network request is necessary.
    /// </para>
    /// </remarks>
    public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken)
    {
        // Check cancellation before coverage. An already canceled token must
        // trigger cancellation even when the tile lies outside coverage.
        cancellationToken.ThrowIfCancellationRequested();

        var availability = Descriptor.GetAvailability(tile);

        if (availability != TileAvailability.Available)
        {
            var reason = availability == TileAvailability.OutOfZoomRange
                ? NoDataReason.OutOfZoomRange
                : NoDataReason.OutOfBounds;

            // No request, so no metadata.
            return new ValueTask<MvtFetchResult>(
                MvtFetchResult.FromNoData(tile, reason));
        }

        return SendAndReadAsync(tile, cancellationToken);
    }

    private async ValueTask<MvtFetchResult> SendAndReadAsync(
        TileId tile,
        CancellationToken cancellationToken)
    {
        var uri = Descriptor.BuildUri(tile);

        // Dispose the request too; constructing it inline would leave it undisposed.
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);

        HttpResponseMessage response;

        try
        {
            // ResponseHeadersRead lets us classify the status before reading the body.
            response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Propagate caller cancellation rather than returning a result.
            throw;
        }
        catch (OperationCanceledException ex)
        {
            // Cancellation not requested by the caller may be an HttpClient timeout.
            // Wrap it in TimeoutException because FailureInfo rejects cancellation exceptions.
            return MvtFetchResult.FromTransientFailure(
                tile, TimeoutFailure(ex), MetadataWithoutResponse(uri));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // A transport error may win a race with cancellation.
            // If the caller canceled, report cancellation rather than failure.
            cancellationToken.ThrowIfCancellationRequested();

            return MvtFetchResult.FromTransientFailure(
                tile,
                new FailureInfo("The request failed at the transport level.", ex),
                MetadataWithoutResponse(uri));
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            var outcome = HttpStatusClassifier.Classify(status);

            // Metadata accepts only status codes from 100 to 599.
            // Omit an invalid status but retain the other diagnostics.
            var metadata = BuildMetadata(
                response, uri, includeStatus: outcome != HttpFetchOutcome.Invalid);

            if (outcome != HttpFetchOutcome.DataCandidate)
            {
                return NonDataResult(tile, outcome, status, metadata);
            }

            // Do not open the stream if the declared length exceeds the limit.
            // Retrying cannot fix a local limit violation, so report a permanent failure.
            var declared = response.Content.Headers.ContentLength;

            if (declared > _options.MaxResponseBytes)
            {
                return MvtFetchResult.FromPermanentFailure(
                    tile,
                    new FailureInfo(
                        $"The response declares {declared} bytes, "
                        + $"exceeding the limit of {_options.MaxResponseBytes}."),
                    metadata);
            }

            try
            {
                // Disposing the response disposes its content, which disposes the stream.
                // Tests therefore cannot distinguish this using statement from implicit cleanup.
                // Keep it to make the stream lifetime explicit at the call site.
                using var stream = await response.Content
                    .ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);

                var payload = await ReadWithLimitAsync(stream, cancellationToken)
                    .ConfigureAwait(false);

                if (payload is null)
                {
                    return MvtFetchResult.FromPermanentFailure(
                        tile,
                        new FailureInfo(
                            $"The response body exceeded the limit of "
                            + $"{_options.MaxResponseBytes} bytes."),
                        metadata);
                }

                // Content-Length can be zero even when a body follows.
                // Only an actual read of zero total bytes establishes an empty body.
                return payload.Length == 0
                    ? MvtFetchResult.FromNoData(tile, NoDataReason.Empty, metadata)
                    : MvtFetchResult.FromOwnedData(tile, payload, metadata);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // We received a response, so preserve its metadata.
                return MvtFetchResult.FromTransientFailure(tile, TimeoutFailure(ex), metadata);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                // Stream implementations can throw exceptions other than IOException.
                cancellationToken.ThrowIfCancellationRequested();

                return MvtFetchResult.FromTransientFailure(
                    tile,
                    new FailureInfo("Failed to read the response body.", ex),
                    metadata);
            }
        }
    }

    /// <summary>
    /// Reads up to the limit. Returns <c>null</c> on overflow.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The actual byte count is decisive.</b> With automatic decompression,
    /// <c>Content-Length</c> describes compressed bytes and cannot enforce this limit.
    /// </para>
    /// <para>
    /// Return an exact-sized array. <see cref="MvtFetchResult.Data.Payload"/>
    /// covers the entire array, so spare capacity would append garbage.
    /// </para>
    /// </remarks>
    private async ValueTask<byte[]?> ReadWithLimitAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var limit = _options.MaxResponseBytes;

        // Allow one extra byte to distinguish an exact fit from overflow.
        // Stopping at the limit would make the two cases indistinguishable.
        var buffer = new byte[InitialCapacity(limit)];
        var total = 0;

        while (true)
        {
            if (total == buffer.Length)
            {
                // Grow only. Check the limit in one place after reading.
                Array.Resize(ref buffer, GrowCapacity(buffer.Length, limit));
            }

            var read = await stream
                .ReadAsync(buffer.AsMemory(total), cancellationToken)
                .ConfigureAwait(false);

            if (read == 0)
            {
                break;
            }

            total += read;

            // Check the cumulative count here, including fragmented reads.
            // A second check could mask a broken first one.
            if (total > limit)
            {
                return null;
            }
        }

        // Trim to the exact length.
        if (total != buffer.Length)
        {
            Array.Resize(ref buffer, total);
        }

        return buffer;
    }

    /// <summary>
    /// Initial buffer capacity.
    /// </summary>
    /// <remarks>
    /// Start with 64 KiB plus one byte, capped at the limit plus one.
    /// Since <paramref name="limit"/> cannot exceed
    /// <see cref="HttpMvtTileSourceOptions.MaxAllowedResponseBytes"/>,
    /// <c>limit + 1</c> fits in an <see cref="int"/>.
    /// </remarks>
    internal static int InitialCapacity(int limit) =>
        (int)Math.Min((long)limit + 1, (64 * 1024) + 1);

    /// <summary>
    /// Grows capacity without exceeding the limit plus one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Doubling a buffer larger than 1 GiB in <see cref="int"/> can wrap negative.
    /// Compute <c>current * 2</c> in <see cref="long"/> before converting back.
    /// </para>
    /// <para>
    /// This pure function allocates nothing, so tests near the <see cref="int"/>
    /// limit do not require huge arrays.
    /// </para>
    /// </remarks>
    internal static int GrowCapacity(int current, int limit)
    {
        // Double in long to avoid int overflow before converting back.
        var doubled = (long)current * 2;
        var ceiling = (long)limit + 1;

        return (int)Math.Min(doubled, ceiling);
    }

    private static MvtFetchResult NonDataResult(
        TileId tile,
        HttpFetchOutcome outcome,
        int status,
        MvtFetchMetadata metadata) =>
        outcome switch
        {
            HttpFetchOutcome.NoDataEmpty =>
                MvtFetchResult.FromNoData(tile, NoDataReason.Empty, metadata),

            HttpFetchOutcome.NoDataNotFound =>
                MvtFetchResult.FromNoData(tile, NoDataReason.NotFound, metadata),

            HttpFetchOutcome.Transient =>
                MvtFetchResult.FromTransientFailure(
                    tile, new FailureInfo($"The server returned status {status}."), metadata),

            HttpFetchOutcome.Invalid =>
                MvtFetchResult.FromPermanentFailure(
                    tile,
                    // Preserve the numeric status here; metadata cannot record it elsewhere.
                    new FailureInfo($"The server returned invalid HTTP status {status}."),
                    metadata),

            _ =>
                MvtFetchResult.FromPermanentFailure(
                    tile, new FailureInfo($"The server returned status {status}."), metadata),
        };

    private static FailureInfo TimeoutFailure(OperationCanceledException cause) =>
        new(
            "The request timed out.",
            // FailureInfo rejects cancellation exceptions. Wrap and retain the cause.
            new TimeoutException("The request timed out.", cause));

    private static MvtFetchMetadata MetadataWithoutResponse(Uri uri) =>
        // No response means no status. Keep the request URI for diagnostics.
        new(finalRequestUri: uri);

    private static MvtFetchMetadata BuildMetadata(
        HttpResponseMessage response,
        Uri initialUri,
        bool includeStatus)
    {
        var eTag = response.Headers.ETag?.ToString();

        return new MvtFetchMetadata(
            httpStatusCode: includeStatus ? (int)response.StatusCode : null,

            // Malformed ETags parse as null. Drop empty strings forbidden by the contract.
            eTag: string.IsNullOrWhiteSpace(eTag) ? null : eTag,

            lastModified: response.Content.Headers.LastModified,
            expires: NormalizeExpires(response.Content.Headers.Expires),
            retryAfter: ReadRetryAfter(response),
            finalRequestUri: response.RequestMessage?.RequestUri ?? initialUri);
    }

    /// <summary>
    /// Maps an unparseable <c>Expires</c> header to <c>null</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unlike <c>ETag</c> and <c>Last-Modified</c>, the typed <c>Expires</c>
    /// returns <see cref="DateTimeOffset.MinValue"/> on parse failure.
    /// That value denotes a real date in year 1, so diagnostics could not
    /// distinguish a server-supplied date from a parse failure.
    /// </para>
    /// <para>
    /// This also maps the conventional <c>Expires: 0</c> (immediate expiry) to <c>null</c>.
    /// This layer makes no caching decisions, so that is harmless here.
    /// Revisit if a cache needs the raw value.
    /// </para>
    /// </remarks>
    private static DateTimeOffset? NormalizeExpires(DateTimeOffset? expires) =>
        expires == DateTimeOffset.MinValue ? null : expires;

    /// <summary>
    /// Reads <c>Retry-After</c> without resolving it.
    /// </summary>
    /// <remarks>
    /// The caller converts dates to seconds; this code never reads the clock.
    /// Return <c>null</c> for malformed headers rather than failing the fetch.
    /// </remarks>
    private static RetryAfterHint? ReadRetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;

        if (header is null)
        {
            return null;
        }

        // The contract rejects negative delays. Bad headers must not make a fetch throw.
        if (header.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? null : RetryAfterHint.FromDelta(delta);
        }

        return header.Date is { } date ? RetryAfterHint.FromDate(date) : null;
    }
}
