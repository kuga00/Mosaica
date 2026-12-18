using System.Collections.Concurrent;
using System.Text;
using Mosaica.Style.Http;

namespace Mosaica.Style.Http.Tests;

public sealed class TileJsonTerminalLinearizationTests
{
    [Trait("Category", "E2E")]
    [Theory]
    [InlineData((int)TileJsonLoadTerminalKind.Success)]
    [InlineData((int)TileJsonLoadTerminalKind.HttpFault)]
    [InlineData((int)TileJsonLoadTerminalKind.ParseFault)]
    [InlineData((int)TileJsonLoadTerminalKind.TransportFault)]
    public async Task DisposeFirst_OverridesLaterCoreTerminal(int coreKindValue)
    {
        var coreKind = (TileJsonLoadTerminalKind)coreKindValue;
        var before = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var hooks = new TileJsonLoaderTestHooks
        {
            BeforeTerminal = kind =>
            {
                if (kind != coreKind) return;
                before.TrySetResult();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
            },
        };
        var loader = Loader(coreKind, hooks);
        var load = loader.LoadAsync(Request()).AsTask();
        await before.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var dispose = loader.DisposeAsync().AsTask();
        release.Set();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => load);
        await dispose;
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData((int)TileJsonLoadTerminalKind.Success)]
    [InlineData((int)TileJsonLoadTerminalKind.HttpFault)]
    [InlineData((int)TileJsonLoadTerminalKind.ParseFault)]
    [InlineData((int)TileJsonLoadTerminalKind.TransportFault)]
    public async Task CoreTerminalFirst_IsNotOverwrittenByDispose(int coreKindValue)
    {
        var coreKind = (TileJsonLoadTerminalKind)coreKindValue;
        var after = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var hooks = new TileJsonLoaderTestHooks
        {
            AfterTerminal = kind =>
            {
                if (kind != coreKind) return;
                after.TrySetResult();
                Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
            },
        };
        var loader = Loader(coreKind, hooks);
        var load = loader.LoadAsync(Request()).AsTask();
        await after.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var dispose = loader.DisposeAsync().AsTask();
        release.Set();

        if (coreKind == TileJsonLoadTerminalKind.Success)
            Assert.NotNull(await load);
        else if (coreKind == TileJsonLoadTerminalKind.HttpFault)
            await Assert.ThrowsAsync<HttpRequestException>(() => load);
        else if (coreKind == TileJsonLoadTerminalKind.ParseFault)
            await Assert.ThrowsAsync<InvalidDataException>(() => load);
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => load);
        await dispose;
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CallerAndSuccess_FirstTerminalWinsInBothOrders()
    {
        var before = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseBefore = new ManualResetEventSlim();
        var beforeLoader = Loader(TileJsonLoadTerminalKind.Success, new TileJsonLoaderTestHooks
        {
            BeforeTerminal = kind =>
            {
                if (kind != TileJsonLoadTerminalKind.Success) return;
                before.TrySetResult();
                Assert.True(releaseBefore.Wait(TimeSpan.FromSeconds(5)));
            },
        });
        using var caller = new CancellationTokenSource();
        var canceledLoad = beforeLoader.LoadAsync(Request(), caller.Token).AsTask();
        await before.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        releaseBefore.Set();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledLoad);
        await beforeLoader.DisposeAsync();

        var after = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseAfter = new ManualResetEventSlim();
        var afterLoader = Loader(TileJsonLoadTerminalKind.Success, new TileJsonLoaderTestHooks
        {
            AfterTerminal = kind =>
            {
                if (kind != TileJsonLoadTerminalKind.Success) return;
                after.TrySetResult();
                Assert.True(releaseAfter.Wait(TimeSpan.FromSeconds(5)));
            },
        });
        using var lateCaller = new CancellationTokenSource();
        var successfulLoad = afterLoader.LoadAsync(Request(), lateCaller.Token).AsTask();
        await after.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lateCaller.Cancel();
        releaseAfter.Set();
        Assert.NotNull(await successfulLoad);
        await afterLoader.DisposeAsync();
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DeadlineAndSuccess_FirstTerminalWinsInBothOrders()
    {
        // Complete transport inline so scheduling a delayed response cannot decide the race.
        var transport = new TestTransport((uri, _) =>
            ValueTask.FromResult(Response(200, uri, "{\"tiles\":[]}")));
        var options = new TileJsonLoaderOptions(requestTimeout: TimeSpan.FromMilliseconds(500));
        var timeoutTerminals = new ConcurrentQueue<TileJsonLoadTerminalKind>();
        using var deadlineWon = new ManualResetEventSlim();
        var successWaitedForDeadline = false;
        await using var timeoutLoader = new TileJsonLoader(transport, options, testHooks: new TileJsonLoaderTestHooks
        {
            BeforeTerminal = kind =>
            {
                if (kind != TileJsonLoadTerminalKind.Success) return;
                successWaitedForDeadline = deadlineWon.Wait(TimeSpan.FromSeconds(5));
            },
            AfterTerminal = kind =>
            {
                timeoutTerminals.Enqueue(kind);
                if (kind == TileJsonLoadTerminalKind.Deadline) deadlineWon.Set();
            },
        });
        await Assert.ThrowsAsync<TimeoutException>(() => timeoutLoader.LoadAsync(Request()).AsTask());
        Assert.True(successWaitedForDeadline);
        Assert.Equal(TileJsonLoadTerminalKind.Deadline, Assert.Single(timeoutTerminals));

        // A losing deadline never reaches AfterTerminal. Observe its attempt instead.
        var successTerminals = new ConcurrentQueue<TileJsonLoadTerminalKind>();
        using var deadlineAttempted = new ManualResetEventSlim();
        var deadlineObservedAfterSuccess = false;
        await using var successLoader = new TileJsonLoader(transport, options, testHooks: new TileJsonLoaderTestHooks
        {
            BeforeTerminal = kind =>
            {
                if (kind == TileJsonLoadTerminalKind.Deadline) deadlineAttempted.Set();
            },
            AfterTerminal = kind =>
            {
                successTerminals.Enqueue(kind);
                if (kind == TileJsonLoadTerminalKind.Success)
                    deadlineObservedAfterSuccess = deadlineAttempted.Wait(TimeSpan.FromSeconds(5));
            },
        });
        Assert.NotNull(await successLoader.LoadAsync(Request()));
        Assert.True(deadlineObservedAfterSuccess);
        Assert.Equal(TileJsonLoadTerminalKind.Success, Assert.Single(successTerminals));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CallerAndDispose_FirstTerminalWinsInBothOrders()
    {
        var callerWon = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCaller = new ManualResetEventSlim();
        var callerLoader = BlockingLoader(new TileJsonLoaderTestHooks
        {
            AfterTerminal = kind =>
            {
                if (kind != TileJsonLoadTerminalKind.Caller) return;
                callerWon.TrySetResult();
                Assert.True(releaseCaller.Wait(TimeSpan.FromSeconds(5)));
            },
        });
        using var caller = new CancellationTokenSource();
        var callerLoad = callerLoader.LoadAsync(Request(), caller.Token).AsTask();
        var cancelTask = Task.Run(caller.Cancel);
        await callerWon.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var lateDispose = callerLoader.DisposeAsync().AsTask();
        releaseCaller.Set();
        await cancelTask;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callerLoad);
        await lateDispose;

        var disposeWon = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseDispose = new ManualResetEventSlim();
        var disposeLoader = BlockingLoader(new TileJsonLoaderTestHooks
        {
            AfterTerminal = kind =>
            {
                if (kind != TileJsonLoadTerminalKind.Dispose) return;
                disposeWon.TrySetResult();
                Assert.True(releaseDispose.Wait(TimeSpan.FromSeconds(5)));
            },
        });
        using var lateCaller = new CancellationTokenSource();
        var disposedLoad = disposeLoader.LoadAsync(Request(), lateCaller.Token).AsTask();
        var disposeTask = Task.Run(async () => await disposeLoader.DisposeAsync());
        await disposeWon.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lateCaller.Cancel();
        releaseDispose.Set();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposedLoad);
        await disposeTask;
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task DeadlineAndDispose_FirstTerminalWinsInBothOrders()
    {
        var deadlineAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeWon = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseDispose = new ManualResetEventSlim();
        var disposeLoader = BlockingLoader(new TileJsonLoaderTestHooks
        {
            BeforeTerminal = kind =>
            {
                if (kind == TileJsonLoadTerminalKind.Deadline) deadlineAttempted.TrySetResult();
            },
            AfterTerminal = kind =>
            {
                if (kind != TileJsonLoadTerminalKind.Dispose) return;
                disposeWon.TrySetResult();
                Assert.True(releaseDispose.Wait(TimeSpan.FromSeconds(5)));
            },
        }, TimeSpan.FromMilliseconds(80));
        var disposedLoad = disposeLoader.LoadAsync(Request()).AsTask();
        var disposeTask = Task.Run(async () => await disposeLoader.DisposeAsync());
        await disposeWon.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await deadlineAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseDispose.Set();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposedLoad);
        await disposeTask;

        var deadlineWon = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseDeadline = new ManualResetEventSlim();
        var deadlineLoader = BlockingLoader(new TileJsonLoaderTestHooks
        {
            AfterTerminal = kind =>
            {
                if (kind != TileJsonLoadTerminalKind.Deadline) return;
                deadlineWon.TrySetResult();
                Assert.True(releaseDeadline.Wait(TimeSpan.FromSeconds(5)));
            },
        }, TimeSpan.FromMilliseconds(80));
        var timeoutLoad = deadlineLoader.LoadAsync(Request()).AsTask();
        await deadlineWon.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var lateDeadlineDispose = deadlineLoader.DisposeAsync().AsTask();
        releaseDeadline.Set();
        await Assert.ThrowsAsync<TimeoutException>(() => timeoutLoad);
        await lateDeadlineDispose;
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CallerAndDeadline_FirstTerminalWinsInBothOrders()
    {
        var deadlineAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callerWon = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCaller = new ManualResetEventSlim();
        var callerLoader = BlockingLoader(new TileJsonLoaderTestHooks
        {
            BeforeTerminal = kind =>
            {
                if (kind == TileJsonLoadTerminalKind.Deadline) deadlineAttempted.TrySetResult();
            },
            AfterTerminal = kind =>
            {
                if (kind != TileJsonLoadTerminalKind.Caller) return;
                callerWon.TrySetResult();
                Assert.True(releaseCaller.Wait(TimeSpan.FromSeconds(5)));
            },
        }, TimeSpan.FromMilliseconds(80));
        using var caller = new CancellationTokenSource();
        var callerLoad = callerLoader.LoadAsync(Request(), caller.Token).AsTask();
        var cancelTask = Task.Run(caller.Cancel);
        await callerWon.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await deadlineAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseCaller.Set();
        await cancelTask;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callerLoad);
        await callerLoader.DisposeAsync();

        var callerAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineWon = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseDeadline = new ManualResetEventSlim();
        var deadlineLoader = BlockingLoader(new TileJsonLoaderTestHooks
        {
            BeforeTerminal = kind =>
            {
                if (kind == TileJsonLoadTerminalKind.Caller) callerAttempted.TrySetResult();
            },
            AfterTerminal = kind =>
            {
                if (kind != TileJsonLoadTerminalKind.Deadline) return;
                deadlineWon.TrySetResult();
                Assert.True(releaseDeadline.Wait(TimeSpan.FromSeconds(5)));
            },
        }, TimeSpan.FromMilliseconds(80));
        using var lateCaller = new CancellationTokenSource();
        var timeoutLoad = deadlineLoader.LoadAsync(Request(), lateCaller.Token).AsTask();
        await deadlineWon.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lateCaller.Cancel();
        await callerAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseDeadline.Set();
        await Assert.ThrowsAsync<TimeoutException>(() => timeoutLoad);
        await deadlineLoader.DisposeAsync();
    }

    private static TileJsonLoader BlockingLoader(TileJsonLoaderTestHooks hooks, TimeSpan? timeout = null)
    {
        var transport = new TestTransport((uri, _) => ValueTask.FromResult(
            new TileJsonTransportResponse(200, uri, null, null, null, new CancellationBlockingStream())));
        return new TileJsonLoader(
            transport,
            timeout is null ? null : new TileJsonLoaderOptions(requestTimeout: timeout.Value),
            testHooks: hooks);
    }

    private static TileJsonLoader Loader(
        TileJsonLoadTerminalKind terminal,
        TileJsonLoaderTestHooks hooks,
        TileJsonLoaderOptions? options = null)
    {
        var transport = new TestTransport(async (uri, _) =>
        {
            await Task.Delay(1).ConfigureAwait(false);
            return terminal switch
            {
                TileJsonLoadTerminalKind.Success => Response(200, uri, "{\"tiles\":[]}"),
                TileJsonLoadTerminalKind.HttpFault => Response(500, uri, string.Empty),
                TileJsonLoadTerminalKind.ParseFault => Response(200, uri, "{"),
                TileJsonLoadTerminalKind.TransportFault => throw new InvalidOperationException("transport fault"),
                _ => throw new ArgumentOutOfRangeException(nameof(terminal)),
            };
        });
        return new TileJsonLoader(transport, options, testHooks: hooks);
    }

    private static Uri Request() => new("https://example.test/tilejson.json");

    private static TileJsonTransportResponse Response(int status, Uri uri, string body)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return new TileJsonTransportResponse(status, uri, null, null, stream.Length, stream);
    }

    private sealed class TestTransport(
        Func<Uri, CancellationToken, ValueTask<TileJsonTransportResponse>> send) : ITileJsonTransport
    {
        public ValueTask<TileJsonTransportResponse> SendAsync(Uri requestUri, CancellationToken cancellationToken) =>
            send(requestUri, cancellationToken);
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
