namespace Mosaica.Style.Http;

internal interface ITileJsonTransport : IAsyncDisposable
{
    ValueTask<TileJsonTransportResponse> SendAsync(Uri requestUri, CancellationToken cancellationToken);
}

internal sealed class TileJsonTransportResponse : IAsyncDisposable
{
    private readonly Func<ValueTask> _dispose;
    private int _disposed;

    internal TileJsonTransportResponse(
        int statusCode,
        Uri finalUri,
        Uri? location,
        string? validator,
        long? contentLength,
        Stream content,
        Func<ValueTask>? dispose = null)
    {
        StatusCode = statusCode;
        FinalUri = finalUri ?? throw new ArgumentNullException(nameof(finalUri));
        Location = location;
        Validator = validator;
        ContentLength = contentLength;
        Content = content ?? throw new ArgumentNullException(nameof(content));
        _dispose = dispose ?? (() => content.DisposeAsync());
    }

    internal int StatusCode { get; }
    internal Uri FinalUri { get; }
    internal Uri? Location { get; }
    internal string? Validator { get; }
    internal long? ContentLength { get; }
    internal Stream Content { get; }

    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _disposed, 1) == 0 ? _dispose() : ValueTask.CompletedTask;
}

internal sealed class HttpTileJsonTransport : ITileJsonTransport
{
    private readonly SocketsHttpHandler _handler;
    private readonly HttpClient _client;
    private int _disposed;

    internal HttpTileJsonTransport()
    {
        _handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        _client = new HttpClient(_handler, disposeHandler: false);
    }

    public async ValueTask<TileJsonTransportResponse> SendAsync(
        Uri requestUri,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        var response = await _client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var validator = response.Headers.ETag?.ToString()
                ?? response.Content.Headers.LastModified?.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            return new TileJsonTransportResponse(
                (int)response.StatusCode,
                response.RequestMessage?.RequestUri ?? requestUri,
                response.Headers.Location,
                validator,
                response.Content.Headers.ContentLength,
                stream,
                () =>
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

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _client.Dispose();
            _handler.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
