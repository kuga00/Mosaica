using System.Globalization;
using System.Net;
using Mosaica.PmTiles;
using Mosaica.Rendering;
using Mosaica.Style.Http;

namespace Mosaica.Hosting.Skia;

internal sealed class MapResourceRouter(MapStyleLoadOptions options, TimeProvider? clock = null)
{
    internal MapRetry Retry { get; } = new(clock);
    private static readonly HttpClient OrdinaryClient = new();
    private static readonly HttpClient SingleHopClient =
        new(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None });

    internal Uri Map(Uri logical, string? key = null)
    {
        Uri physical = options.MapResourceUri?.Invoke(key ?? logical.AbsoluteUri) ?? logical;
        if (!IsFileOrHttp(physical) || !string.IsNullOrEmpty(physical.Fragment))
            throw new NotSupportedException("The mapped resource must be an absolute HTTP(S) or file URI without a fragment.");
        return physical;
    }

    internal static bool IsHttp(Uri uri) => uri.IsAbsoluteUri && uri.Scheme is "http" or "https";
    internal static bool IsFileOrHttp(Uri uri) => IsHttp(uri) || uri.IsAbsoluteUri && uri.IsFile;

    internal static Uri Resolve(string reference, Uri? basis)
    {
        // An initial slash in a style is URI-relative, not a platform filesystem path.
        if (reference.StartsWith('/'))
            return basis is not null ? new Uri(basis, reference)
                : throw new ArgumentException("A relative resource requires an absolute style document URI.");
        if (!Uri.TryCreate(reference, UriKind.RelativeOrAbsolute, out var parsed))
            throw new ArgumentException("The resource reference is not a valid URI.");
        if (parsed.IsAbsoluteUri) return parsed;
        return basis is not null ? new Uri(basis, parsed)
            : throw new ArgumentException("A relative resource requires an absolute style document URI.");
    }

    internal async ValueTask<HttpResponseMessage> FetchAsync(MapResourceKind kind, HttpRequestMessage logicalRequest,
        Uri physical, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var resolver = options.ResourceResolver;
        bool retryable = IsHttp(physical) && kind is MapResourceKind.Tile or MapResourceKind.Glyph or MapResourceKind.Sprite;
        if (resolver is not null)
        {
            using var customRequest = CopyGet(logicalRequest, physical);
            var response = retryable
                ? await Retry.SendAsync(physical, () => resolver.FetchAsync(kind, customRequest, token).AsTask()).ConfigureAwait(false)
                : await resolver.FetchAsync(kind, customRequest, token).ConfigureAwait(false);
            if (response is not null) return CheckCancellation(response, token);
        }
        if (kind is not (MapResourceKind.Style or MapResourceKind.TileJson or MapResourceKind.Tile
            or MapResourceKind.Glyph or MapResourceKind.Sprite))
            throw new NotSupportedException("Unknown resource kind for ordinary fetching.");

        if (physical.IsFile)
        {
            HttpResponseMessage response;
            try
            {
                var stream = new FileStream(physical.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
                response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                response = new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            // Set the actual file URI without holding a native resource on the request.
            response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, physical);
            response.RequestMessage.Dispose();
            return CheckCancellation(response, token);
        }
        if (!IsHttp(physical)) throw new NotSupportedException("Unsupported resource URI.");
        using var request = CopyGet(logicalRequest, physical);
        Task<HttpResponseMessage> Send() => (options.HttpClient ?? (kind == MapResourceKind.TileJson ? SingleHopClient : OrdinaryClient))
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        return CheckCancellation(await (retryable
            ? Retry.SendAsync(physical, Send) : Send()).ConfigureAwait(false), token);
    }

    internal HttpClient CreateClient(MapResourceKind kind) =>
        new(new RoutedHttpMessageHandler(this, kind)) { Timeout = Timeout.InfiniteTimeSpan };

    internal async ValueTask<MapRangeSource?> OpenRangeAsync(Uri physical, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = options.ResourceResolver is null ? null :
            await options.ResourceResolver.OpenRangeAsync(MapResourceKind.PmTilesArchive, physical, token).ConfigureAwait(false);
        if (token.IsCancellationRequested && source is not null) await source.DisposeAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return source;
    }

    internal HttpClient CreateRangeClient() => new(new RangeHandler(this, options.HttpClient ?? SingleHopClient))
        { Timeout = Timeout.InfiniteTimeSpan };

    private sealed class RangeHandler(MapResourceRouter router, HttpClient client) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var copy = CopyGet(request, request.RequestUri!);
            return await router.Retry.SendAsync(copy.RequestUri!,
                () => client.SendAsync(copy, HttpCompletionOption.ResponseHeadersRead, token)).ConfigureAwait(false);
        }
    }

    private static HttpRequestMessage CopyGet(HttpRequestMessage request, Uri uri)
    {
        var copy = new HttpRequestMessage(HttpMethod.Get, uri);
        foreach (var header in request.Headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return copy;
    }

    private static HttpResponseMessage CheckCancellation(HttpResponseMessage response, CancellationToken token)
    {
        if (token.IsCancellationRequested) response.Dispose();
        token.ThrowIfCancellationRequested();
        return response;
    }

    private sealed class RoutedHttpMessageHandler(MapResourceRouter router, MapResourceKind kind) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            router.FetchAsync(kind, request, router.Map(request.RequestUri!), token).AsTask();
    }
}

internal sealed class RoutedTileJsonTransport(MapResourceRouter router) : ITileJsonTransport
{
    public async ValueTask<TileJsonTransportResponse> SendAsync(Uri requestUri, CancellationToken cancellationToken)
    {
        var physical = router.Map(requestUri);
        if (physical.Scheme == "http") throw new HttpRequestException(HttpRequestError.InvalidResponse, "A TileJSON mapping cannot downgrade HTTPS to HTTP.");
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        var response = await router.FetchAsync(MapResourceKind.TileJson, request, physical, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var effective = response.RequestMessage?.RequestUri;
            if (effective is null || !physical.Equals(effective))
                throw new HttpRequestException(HttpRequestError.InvalidResponse, "The TileJSON transport did not report the expected physical hop.");
            var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new((int)response.StatusCode, requestUri, response.Headers.Location,
                response.Headers.ETag?.ToString() ?? response.Content.Headers.LastModified?.ToString("R", CultureInfo.InvariantCulture),
                response.Content.Headers.ContentLength, content, () =>
                {
                    response.Dispose();
                    return ValueTask.CompletedTask;
                });
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class RangeSourceReaderAdapter(MapRangeSource source) : IRandomAccessReader
{
    public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) =>
        source.ReadAsync(offset, destination, cancellationToken);

    public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<long?>(source.Length);
    }
}
