using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Mosaica.PmTiles;

namespace Mosaica.PmTiles.Http;

/// <summary>
/// Reads an immutable HTTP resource through byte-range requests.
/// </summary>
/// <remarks>
/// <para>
/// The supplied <see cref="HttpClient"/> is borrowed and is never disposed by
/// this reader. Each operation creates and disposes its own request, response,
/// and response stream.
/// </para>
/// <para>
/// The client must not transparently decompress responses
/// (<c>AutomaticDecompression = None</c>); byte ranges are offsets into the
/// archive representation, so only an identity content encoding is valid.
/// </para>
/// <para>
/// In Blazor/WASM deployments, the server must expose the
/// <c>Content-Range</c> response header through
/// <c>Access-Control-Expose-Headers: Content-Range</c> so the reader can
/// validate range responses.
/// </para>
/// <para>
/// In Blazor/WASM, <c>Accept-Encoding</c> is a browser-managed forbidden
/// request header, so this reader cannot guarantee that it sends
/// <c>identity</c>. The serving endpoint must therefore return range
/// responses from the identity representation. Browser runtime validation
/// remains a Stage 6 item; Stage 4a targets desktop <see cref="HttpClient"/>
/// deployments.
/// </para>
/// <para>
/// The URL is assumed to identify an immutable archive. Validator pinning
/// (ETag, <c>If-Match</c>, and <c>Last-Modified</c>) is deliberately not
/// implemented in Stage 4a; only the resource length is checked between reads.
/// </para>
/// </remarks>
internal sealed class HttpRangeReader : IRandomAccessReader
{
    private const string ContentRangeHeader = "Content-Range";
    private const string ContentEncodingHeader = "Content-Encoding";

    private readonly HttpClient _client;
    private readonly Uri _resourceUri;
    private readonly object _lengthGate = new();
    private long? _length;

    /// <summary>
    /// Creates a range reader for an HTTP or HTTPS resource.
    /// </summary>
    /// <param name="client">The injected client. Ownership is not transferred.</param>
    /// <param name="resourceUri">The absolute archive URI.</param>
    public HttpRangeReader(HttpClient client, Uri resourceUri)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(resourceUri);

        if (!resourceUri.IsAbsoluteUri
            || (!resourceUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !resourceUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException(
                "The resource URI must be an absolute HTTP or HTTPS URI.",
                nameof(resourceUri));
        }

        _client = client;
        _resourceUri = resourceUri;
    }

    /// <summary>Creates a range reader from an absolute HTTP or HTTPS URI string.</summary>
    public HttpRangeReader(HttpClient client, string resourceUri)
        : this(client, CreateUri(resourceUri))
    {
    }

    /// <summary>The URI used for each range request.</summary>
    public Uri ResourceUri => _resourceUri;

    /// <inheritdoc />
    public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lengthGate)
        {
            return ValueTask.FromResult(_length);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> ReadAsync(
        long offset,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(offset),
                offset,
                "Offset must be non-negative.");
        }

        // Cancellation wins over the empty-buffer fast path by contract.
        cancellationToken.ThrowIfCancellationRequested();
        if (destination.Length == 0)
        {
            return ValueTask.FromResult(0);
        }

        long requestedEnd;
        try
        {
            requestedEnd = checked(offset + (long)destination.Length - 1);
        }
        catch (OverflowException ex)
        {
            throw new PmTilesTransportException(
                "The requested HTTP range overflows the resource offset.",
                isTransient: false,
                ex);
        }

        return ReadCoreAsync(offset, requestedEnd, destination, cancellationToken);
    }

    private async ValueTask<int> ReadCoreAsync(
        long offset,
        long requestedEnd,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _resourceUri);
        request.Headers.Range = new RangeHeaderValue(offset, requestedEnd);
        request.Headers.AcceptEncoding.Clear();
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));

        HttpResponseMessage response;
        try
        {
            response = await _client
                .SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new PmTilesTransportException(
                "The HTTP range request timed out.",
                isTransient: true,
                ex);
        }
        catch (Exception ex) when ((ex is HttpRequestException or IOException)
            && ex is not PmTilesTransportException)
        {
            // A caller cancellation can race with a transport exception. The
            // caller's token is authoritative and must be observed first.
            cancellationToken.ThrowIfCancellationRequested();
            throw new PmTilesTransportException(
                "The HTTP range request failed at the transport level.",
                isTransient: true,
                ex);
        }

        using (response)
        {
            return response.StatusCode == HttpStatusCode.PartialContent
                ? await ReadPartialContentAsync(
                    response,
                    offset,
                    requestedEnd,
                    destination,
                    cancellationToken).ConfigureAwait(false)
                : response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                    ? HandleRangeNotSatisfiable(response, offset)
                    : HandleNonPartialStatus(response);
        }
    }

    private async ValueTask<int> ReadPartialContentAsync(
        HttpResponseMessage response,
        long offset,
        long requestedEnd,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        if (HasNonIdentityEncoding(response))
        {
            throw Permanent("The HTTP range response uses a non-identity content encoding.");
        }

        if (!TryParseContentRange(response.Content.Headers, requireUnsatisfied: false, out var range))
        {
            throw Permanent("The HTTP range response has an invalid Content-Range header.");
        }

        var first = range.First!.Value;
        var last = range.Last!.Value;
        var total = range.Total;
        if (first != offset || last < first || last >= total || last > requestedEnd)
        {
            throw Permanent("The HTTP range response does not match the requested range.");
        }

        long rangeLength;
        try
        {
            rangeLength = checked(last - first + 1);
        }
        catch (OverflowException ex)
        {
            throw new PmTilesTransportException(
                "The HTTP Content-Range length overflows.",
                isTransient: false,
                ex);
        }

        if (rangeLength < destination.Length && last != total - 1)
        {
            throw Permanent("The HTTP range response is shorter than requested outside the resource end.");
        }

        var expected = checked((int)rangeLength);
        try
        {
            using var stream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);

            var totalRead = 0;
            while (totalRead < expected)
            {
                var read = await stream
                    .ReadAsync(destination[totalRead..expected], cancellationToken)
                    .ConfigureAwait(false);
                if (read <= 0)
                {
                    throw Permanent("The HTTP range response body ended before Content-Range.");
                }

                totalRead += read;
            }

            var probe = new byte[1];
            var extra = await stream.ReadAsync(probe, cancellationToken).ConfigureAwait(false);
            if (extra != 0)
            {
                throw Permanent("The HTTP range response body is longer than Content-Range.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new PmTilesTransportException(
                "The HTTP range response timed out while reading the body.",
                isTransient: true,
                ex);
        }
        catch (Exception ex) when ((ex is HttpRequestException or IOException)
            && ex is not PmTilesTransportException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new PmTilesTransportException(
                "The HTTP range response body failed at the transport level.",
                isTransient: true,
                ex);
        }

        if (!TryPinLength(total))
        {
            throw Permanent("The HTTP resource length changed between range responses.");
        }

        return expected;
    }

    private int HandleRangeNotSatisfiable(HttpResponseMessage response, long offset)
    {
        if (HasNonIdentityEncoding(response)
            || !TryParseContentRange(response.Content.Headers, requireUnsatisfied: true, out var range))
        {
            throw Permanent("The HTTP 416 response has an invalid Content-Range header.");
        }

        var total = range.Total;
        if (!IsLengthCompatible(total))
        {
            throw Permanent("The HTTP resource length changed between range responses.");
        }

        if (offset < total)
        {
            throw Permanent("The HTTP server rejected a range that is inside the resource.");
        }

        if (!TryPinLength(total))
        {
            throw Permanent("The HTTP resource length changed between range responses.");
        }

        return 0;
    }

    private int HandleNonPartialStatus(HttpResponseMessage response)
    {
        var statusCode = (int)response.StatusCode;
        var isTransient = HttpRangeStatusClassifier.Classify(statusCode) == HttpRangeOutcome.Transient;
        var message = isTransient
            ? $"The HTTP server returned status {statusCode}."
            : $"The HTTP server returned status {statusCode}; a 206 response is required.";
        throw new PmTilesTransportException(message, isTransient) { HttpStatusCode = statusCode };
    }

    private bool IsLengthCompatible(long candidate)
    {
        lock (_lengthGate)
        {
            return _length is not { } known || known == candidate;
        }
    }

    private bool TryPinLength(long candidate)
    {
        lock (_lengthGate)
        {
            if (_length is { } known)
            {
                return known == candidate;
            }

            _length = candidate;
            return true;
        }
    }

    private static bool HasNonIdentityEncoding(HttpResponseMessage response)
    {
        if (!response.Content.Headers.TryGetValues(ContentEncodingHeader, out var values))
        {
            return false;
        }

        return values.Any(value =>
            !value.Equals("identity", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryParseContentRange(
        HttpContentHeaders headers,
        bool requireUnsatisfied,
        out ParsedContentRange range)
    {
        range = default;
        if (!headers.TryGetValues(ContentRangeHeader, out var values))
        {
            return false;
        }

        var rawValues = values.ToArray();
        if (rawValues.Length != 1)
        {
            return false;
        }

        var raw = rawValues[0];

        var slash = raw.IndexOf('/');
        if (slash <= 6 || slash == raw.Length - 1)
        {
            return false;
        }

        var rangePart = raw[..slash].Trim();
        var totalPart = raw[(slash + 1)..].Trim();
        if (!rangePart.StartsWith("bytes ", StringComparison.OrdinalIgnoreCase)
            || !long.TryParse(
                totalPart,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var total)
            || total < 0)
        {
            return false;
        }

        var value = rangePart[6..].Trim();
        if (requireUnsatisfied)
        {
            if (value != "*")
            {
                return false;
            }

            range = new ParsedContentRange(null, null, total);
            return true;
        }

        var dash = value.IndexOf('-');
        if (dash <= 0 || dash == value.Length - 1)
        {
            return false;
        }

        if (!long.TryParse(
                value[..dash].Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var first)
            || !long.TryParse(
                value[(dash + 1)..].Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var last)
            || first < 0
            || last < 0)
        {
            return false;
        }

        range = new ParsedContentRange(first, last, total);
        return true;
    }

    private static PmTilesTransportException Permanent(string message) =>
        new(message, isTransient: false);

    private static Uri CreateUri(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("The resource URI must be absolute.", nameof(value));
        }

        return uri;
    }

    private readonly record struct ParsedContentRange(long? First, long? Last, long Total);
}
