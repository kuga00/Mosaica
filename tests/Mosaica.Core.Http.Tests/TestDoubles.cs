using System.Net;

namespace Mosaica.Core.Http.Tests;

/// <summary>
/// Stub handler that never contacts the network.
/// </summary>
/// <remarks>
/// Count invocations to verify that out-of-coverage tiles cause no request
/// and that the source does not retry.
/// </remarks>
internal sealed class StubHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    : HttpMessageHandler
{
    private int _callCount;

    /// <summary>Number of SendAsync calls.</summary>
    internal int CallCount => Volatile.Read(ref _callCount);

    /// <summary>Last request URI received.</summary>
    internal Uri? LastRequestUri { get; private set; }

    /// <summary>Last HTTP method received.</summary>
    internal HttpMethod? LastMethod { get; private set; }

    /// <summary>
    /// Returns a prepared response exactly once.
    /// </summary>
    /// <remarks>
    /// The fetcher disposes the response and content, so reusing either
    /// would cause <see cref="ObjectDisposedException"/> on the next call.
    /// Fail explicitly if a second call violates the test setup.
    /// </remarks>
    internal static StubHandler Returns(HttpResponseMessage response)
    {
        var handed = false;

        return new StubHandler((_, _) =>
        {
            if (handed)
            {
                throw new InvalidOperationException(
                    "The stub response was requested twice; provide a factory instead.");
            }

            handed = true;
            return Task.FromResult(response);
        });
    }

    /// <summary>
    /// Creates a fresh response with the specified status and body per request.
    /// </summary>
    internal static StubHandler Returns(HttpStatusCode status, byte[]? body = null) =>
        new((_, _) =>
        {
            var response = new HttpResponseMessage(status);

            if (body is not null)
            {
                // Create each time to avoid reusing disposed content.
                response.Content = new ByteArrayContent(body);
            }

            return Task.FromResult(response);
        });

    /// <summary>Throws when sending a request.</summary>
    internal static StubHandler Throws(Exception exception) =>
        new((_, _) => throw exception);

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _callCount);
        LastRequestUri = request.RequestUri;
        LastMethod = request.Method;

        return respond(request, cancellationToken);
    }
}

/// <summary>
/// Stream that tracks reads and disposal.
/// </summary>
/// <remarks>
/// <para>
/// HttpResponseMessage does not publicly expose disposal state,
/// so observe disposal through this wrapper.
/// </para>
/// <para>
/// A zero <see cref="ReadCount"/> means the body was never read.
/// Use this to verify that 204 skips the body.
/// </para>
/// </remarks>
internal sealed class TrackingStream(byte[] data, int chunkSize = int.MaxValue) : Stream
{
    private readonly MemoryStream _inner = new(data);

    /// <summary>Whether the stream was disposed.</summary>
    internal bool IsDisposed { get; private set; }

    /// <summary>Read calls. Zero means unread.</summary>
    internal int ReadCount { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ReadCount++;

        // Simulate fragmented delivery to check the cumulative size limit.
        return _inner.Read(buffer, offset, Math.Min(count, chunkSize));
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ReadCount++;

        var slice = buffer.Length > chunkSize ? buffer[..chunkSize] : buffer;

        return _inner.ReadAsync(slice, cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        IsDisposed = true;
        _inner.Dispose();
        base.Dispose(disposing);
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}

/// <summary>
/// Stream that throws on read.
/// </summary>
internal sealed class FailingStream(Func<Exception> makeException) : Stream
{
    /// <summary>Whether the stream was disposed.</summary>
    internal bool IsDisposed { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => 0;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => throw makeException();

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default) =>
        throw makeException();

    protected override void Dispose(bool disposing)
    {
        IsDisposed = true;
        base.Dispose(disposing);
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}

/// <summary>
/// Content that tracks whether the stream was opened.
/// </summary>
/// <remarks>
/// Use this to verify that excessive Content-Length prevents opening the stream.
/// <see cref="StreamOpened"/> must remain false.
/// </remarks>
internal sealed class TrackingContent : HttpContent
{
    private readonly Stream _stream;

    internal TrackingContent(Stream stream, long? declaredLength)
    {
        _stream = stream;

        // The declared length may differ from the actual body length.
        // Verify that Content-Length is not treated as authoritative.
        Headers.ContentLength = declaredLength;
    }

    /// <summary>Whether the stream was opened.</summary>
    internal bool StreamOpened { get; private set; }

    /// <summary>Whether the content was disposed.</summary>
    internal bool IsDisposed { get; private set; }

    protected override Task<Stream> CreateContentReadStreamAsync()
    {
        StreamOpened = true;
        return Task.FromResult(_stream);
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        StreamOpened = true;
        return _stream.CopyToAsync(stream);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = Headers.ContentLength ?? 0;
        return Headers.ContentLength.HasValue;
    }

    protected override void Dispose(bool disposing)
    {
        IsDisposed = true;

        if (disposing)
        {
            _stream.Dispose();
        }

        base.Dispose(disposing);
    }
}
