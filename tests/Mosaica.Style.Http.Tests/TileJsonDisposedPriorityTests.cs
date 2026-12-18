using System.Text;
using Mosaica.Style.Http;

namespace Mosaica.Style.Http.Tests;

public sealed class TileJsonDisposedPriorityTests
{
    [Fact]
    public async Task ActiveState_ValidatesArgumentsAndCancellationWithoutConsumingSequence()
    {
        var calls = 0;
        await using var loader = new TileJsonLoader(
            new TestTransport((uri, _) =>
            {
                calls++;
                return ValueTask.FromResult(Response(uri));
            }),
            initialSequence: ulong.MaxValue - 1);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        Assert.Throws<ArgumentNullException>(() => loader.LoadAsync(null!));
        Assert.Throws<ArgumentException>(() => loader.LoadAsync(new Uri("http://example.test/source.json")));
        Assert.Throws<OperationCanceledException>(() => loader.LoadAsync(Request(), canceled.Token));

        Assert.NotNull(await loader.LoadAsync(Request()));
        Assert.Equal(1, calls);
        Assert.Throws<InvalidOperationException>(() => loader.LoadAsync(Request()));
        Assert.Equal(1, calls);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DisposingAndDisposed_StateWinsOverEveryInputAndTokenShape()
    {
        using var disposeEntered = new ManualResetEventSlim();
        using var releaseDispose = new ManualResetEventSlim();
        var transport = new TestTransport((uri, _) => ValueTask.FromResult(
            new TileJsonTransportResponse(
                200,
                uri,
                null,
                null,
                null,
                new CancellationBlockingStream(),
                () =>
                {
                    disposeEntered.Set();
                    Assert.True(releaseDispose.Wait(TimeSpan.FromSeconds(5)));
                    return ValueTask.CompletedTask;
                })));
        var loader = new TileJsonLoader(transport);
        var active = loader.LoadAsync(Request()).AsTask();
        var disposing = loader.DisposeAsync().AsTask();
        Assert.True(disposeEntered.Wait(TimeSpan.FromSeconds(5)));

        AssertDisposedPriority(loader);

        releaseDispose.Set();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => active);
        await disposing;
        AssertDisposedPriority(loader);
        Assert.Equal(1, transport.SendCount);
    }

    private static void AssertDisposedPriority(TileJsonLoader loader)
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        foreach (var token in new[] { CancellationToken.None, canceled.Token })
        {
            Assert.Throws<ObjectDisposedException>(() => loader.LoadAsync(Request(), token));
            Assert.Throws<ObjectDisposedException>(() => loader.LoadAsync(new Uri("http://example.test/source.json"), token));
            Assert.Throws<ObjectDisposedException>(() => loader.LoadAsync(new Uri("relative.json", UriKind.Relative), token));
            Assert.Throws<ObjectDisposedException>(() => loader.LoadAsync(null!, token));
        }
    }

    private static Uri Request() => new("https://example.test/source.json");

    private static TileJsonTransportResponse Response(Uri uri)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"tiles\":[]}"));
        return new TileJsonTransportResponse(200, uri, null, null, stream.Length, stream);
    }

    private sealed class TestTransport(
        Func<Uri, CancellationToken, ValueTask<TileJsonTransportResponse>> send) : ITileJsonTransport
    {
        private int _sendCount;
        internal int SendCount => Volatile.Read(ref _sendCount);

        public ValueTask<TileJsonTransportResponse> SendAsync(Uri requestUri, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendCount);
            return send(requestUri, cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
