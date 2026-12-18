using System.Text;
using Mosaica.Style.Http;

namespace Mosaica.Style.Http.Tests;

public sealed class TileJsonRedirectLifecycleTests
{
    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task RedirectStatuses_FollowRelativeLocationAndDisposeBothResponses(int status)
    {
        var calls = 0;
        var disposals = 0;
        var transport = new TestTransport((uri, _) =>
        {
            calls++;
            return ValueTask.FromResult(calls == 1
                ? Response(status, uri, string.Empty, new Uri("next.json", UriKind.Relative), () => disposals++)
                : Response(200, uri, "{\"tiles\":[]}", dispose: () => disposals++));
        });
        await using var loader = new TileJsonLoader(transport);
        var document = await loader.LoadAsync(new Uri("https://example.test/path/start.json"));
        Assert.Equal(new Uri("https://example.test/path/next.json"), document.FinalUri);
        Assert.Equal(2, calls);
        Assert.Equal(2, disposals);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(304)]
    [InlineData(305)]
    [InlineData(306)]
    [InlineData(400)]
    [InlineData(500)]
    public async Task NonSuccessNonRedirectStatuses_AreHttpFaultsAndDisposeResponse(int status)
    {
        var disposals = 0;
        await using var loader = new TileJsonLoader(new TestTransport((uri, _) =>
            ValueTask.FromResult(Response(status, uri, string.Empty, dispose: () => disposals++))));
        await Assert.ThrowsAsync<HttpRequestException>(() => loader.LoadAsync(Request()).AsTask());
        Assert.Equal(1, disposals);
    }

    [Fact]
    public async Task RedirectLocation_IsRequiredAndCannotDowngradeOrAddFragment()
    {
        foreach (var location in new Uri?[]
                 {
                     null,
                     new Uri("http://example.test/down"),
                     new Uri("https://example.test/next#fragment"),
                 })
        {
            var disposals = 0;
            await using var loader = new TileJsonLoader(new TestTransport((uri, _) =>
                ValueTask.FromResult(Response(302, uri, string.Empty, location, () => disposals++))));
            await Assert.ThrowsAsync<HttpRequestException>(() => loader.LoadAsync(Request()).AsTask());
            Assert.Equal(1, disposals);
        }
    }

    [Fact]
    public async Task ParseAndStreamedOversizeFaults_DisposeResponseExactlyOnce()
    {
        var parseDisposals = 0;
        await using (var parseLoader = new TileJsonLoader(new TestTransport((uri, _) =>
            ValueTask.FromResult(Response(200, uri, "{", dispose: () => parseDisposals++)))))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => parseLoader.LoadAsync(Request()).AsTask());
            Assert.Equal(1, parseDisposals);
        }

        var oversizeDisposals = 0;
        var bytes = Encoding.UTF8.GetBytes("{}");
        await using (var oversizeLoader = new TileJsonLoader(
            new TestTransport((uri, _) => ValueTask.FromResult(new TileJsonTransportResponse(
                200,
                uri,
                null,
                null,
                null,
                new MemoryStream(bytes),
                () =>
                {
                    oversizeDisposals++;
                    return ValueTask.CompletedTask;
                }))),
            new TileJsonLoaderOptions(maxResponseBytes: 1)))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => oversizeLoader.LoadAsync(Request()).AsTask());
            Assert.Equal(1, oversizeDisposals);
        }
    }

    [Fact]
    public async Task RedirectLoopFault_DisposesEveryHopExactlyOnce()
    {
        var calls = 0;
        var disposals = 0;
        await using var loader = new TileJsonLoader(new TestTransport((uri, _) =>
        {
            calls++;
            var location = calls == 1 ? new Uri("https://example.test/next") : Request();
            return ValueTask.FromResult(Response(302, uri, string.Empty, location, () => disposals++));
        }));

        await Assert.ThrowsAsync<HttpRequestException>(() => loader.LoadAsync(Request()).AsTask());
        Assert.Equal(2, calls);
        Assert.Equal(2, disposals);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task WholeLoadDeadline_IsNotResetAtRedirectBoundary()
    {
        var calls = 0;
        var firstDisposed = 0;
        CancellationToken firstHopToken = default;
        var transport = new TestTransport((uri, token) =>
        {
            calls++;
            if (calls == 1)
            {
                firstHopToken = token;
                return ValueTask.FromResult(Response(
                    302,
                    uri,
                    string.Empty,
                    new Uri("https://example.test/final"),
                    () => firstDisposed++));
            }

            Assert.Equal(firstHopToken, token);
            return ValueTask.FromResult(new TileJsonTransportResponse(
                200,
                uri,
                null,
                null,
                null,
                new CancellationBlockingStream()));
        });
        await using var loader = new TileJsonLoader(
            transport, new TileJsonLoaderOptions(requestTimeout: TimeSpan.FromMilliseconds(100)));
        await Assert.ThrowsAsync<TimeoutException>(() => loader.LoadAsync(Request()).AsTask());
        Assert.Equal(2, calls);
        Assert.Equal(1, firstDisposed);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task TwoActiveLoadsAndConcurrentDispose_DrainResponsesThenDisposeTransportExactlyOnce()
    {
        var calls = 0;
        var responseDisposals = 0;
        var transport = new TestTransport((uri, _) =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult(new TileJsonTransportResponse(
                200, uri, null, null, null, new CancellationBlockingStream(), () =>
                {
                    Interlocked.Increment(ref responseDisposals);
                    return ValueTask.CompletedTask;
                }));
        }) { ResponsesDisposed = () => Volatile.Read(ref responseDisposals) == 2 };
        var loader = new TileJsonLoader(transport);
        var first = loader.LoadAsync(new Uri("https://example.test/1")).AsTask();
        var second = loader.LoadAsync(new Uri("https://example.test/2")).AsTask();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 2, TimeSpan.FromSeconds(5)));
        var dispose1 = loader.DisposeAsync().AsTask();
        var dispose2 = loader.DisposeAsync().AsTask();
        Assert.Same(dispose1, dispose2);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => second);
        await Task.WhenAll(dispose1, dispose2);
        Assert.Equal(2, responseDisposals);
        Assert.Equal(1, transport.DisposeCount);
        Assert.True(transport.AllResponsesDisposedWhenTransportDisposed);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CallerCancelAndTimeout_DisposeAcceptedResponseExactlyOnce()
    {
        var callerDisposals = 0;
        await using (var callerLoader = new TileJsonLoader(new TestTransport((uri, _) =>
            ValueTask.FromResult(new TileJsonTransportResponse(200, uri, null, null, null,
                new CancellationBlockingStream(), () =>
                {
                    callerDisposals++;
                    return ValueTask.CompletedTask;
                })))))
        {
            using var cancellation = new CancellationTokenSource();
            var load = callerLoader.LoadAsync(Request(), cancellation.Token).AsTask();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load);
            Assert.Equal(1, callerDisposals);
        }

        var timeoutDisposals = 0;
        await using (var timeoutLoader = new TileJsonLoader(new TestTransport((uri, _) =>
            ValueTask.FromResult(new TileJsonTransportResponse(200, uri, null, null, null,
                new CancellationBlockingStream(), () =>
                {
                    timeoutDisposals++;
                    return ValueTask.CompletedTask;
                }))), new TileJsonLoaderOptions(requestTimeout: TimeSpan.FromMilliseconds(20))))
        {
            await Assert.ThrowsAsync<TimeoutException>(() => timeoutLoader.LoadAsync(Request()).AsTask());
            Assert.Equal(1, timeoutDisposals);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ResponseDisposeCallback_CanSynchronouslyReenterDisposeWithoutDeadlock()
    {
        TileJsonLoader? loader = null;
        var callbackReturned = 0;
        var transport = new TestTransport(async (uri, _) =>
        {
            await Task.Delay(1).ConfigureAwait(false);
            var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"tiles\":[]}"));
            return new TileJsonTransportResponse(200, uri, null, null, stream.Length, stream, () =>
            {
                loader!.DisposeAsync().AsTask().GetAwaiter().GetResult();
                Interlocked.Exchange(ref callbackReturned, 1);
                stream.Dispose();
                return ValueTask.CompletedTask;
            });
        });
        loader = new TileJsonLoader(transport);
        var load = loader.LoadAsync(Request()).AsTask();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => load).WaitAsync(TimeSpan.FromSeconds(5));
        await loader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, callbackReturned);
        Assert.Equal(1, transport.DisposeCount);
    }

    private static Uri Request() => new("https://example.test/start");

    private static TileJsonTransportResponse Response(
        int status,
        Uri uri,
        string body,
        Uri? location = null,
        Action? dispose = null)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return new TileJsonTransportResponse(status, uri, location, null, stream.Length, stream, () =>
        {
            dispose?.Invoke();
            stream.Dispose();
            return ValueTask.CompletedTask;
        });
    }

    private sealed class TestTransport(
        Func<Uri, CancellationToken, ValueTask<TileJsonTransportResponse>> send) : ITileJsonTransport
    {
        private int _disposeCount;
        internal int DisposeCount => Volatile.Read(ref _disposeCount);
        internal bool AllResponsesDisposedWhenTransportDisposed { get; private set; }
        internal Func<bool>? ResponsesDisposed { get; init; }

        public ValueTask<TileJsonTransportResponse> SendAsync(Uri requestUri, CancellationToken cancellationToken) =>
            send(requestUri, cancellationToken);

        public ValueTask DisposeAsync()
        {
            AllResponsesDisposedWhenTransportDisposed = ResponsesDisposed?.Invoke() ?? true;
            Interlocked.Increment(ref _disposeCount);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CancellationBlockingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }
}
