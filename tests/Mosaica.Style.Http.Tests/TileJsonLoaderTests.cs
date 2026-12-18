using System.Reflection;
using System.Text;
using Mosaica.Style.Http;

namespace Mosaica.Style.Http.Tests;

public sealed class TileJsonLoaderTests
{
    [Fact]
    public void Options_ExactDefaultsAndRangesAreStable()
    {
        var value = new TileJsonLoaderOptions();
        Assert.Equal(1_048_576, value.MaxResponseBytes);
        Assert.Equal(32, value.MaxDepth);
        Assert.Equal(262_144, value.MaxStringLength);
        Assert.Equal(5, value.MaxRedirects);
        Assert.Equal(TimeSpan.FromSeconds(30), value.RequestTimeout);
        Assert.Same(TileJsonLoaderOptions.Default, TileJsonLoaderOptions.Default);
        _ = new TileJsonLoaderOptions(1, 1, 1, 0, TimeSpan.FromTicks(1));
        _ = new TileJsonLoaderOptions(16_777_216, 128, 1_048_576, 20, TimeSpan.FromMinutes(5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileJsonLoaderOptions(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileJsonLoaderOptions(maxResponseBytes: 16_777_217));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileJsonLoaderOptions(maxDepth: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileJsonLoaderOptions(maxStringLength: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileJsonLoaderOptions(maxRedirects: 21));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileJsonLoaderOptions(requestTimeout: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileJsonLoaderOptions(requestTimeout: TimeSpan.FromMinutes(5) + TimeSpan.FromTicks(1)));
    }

    [Fact]
    public void PublicApi_HasExactC3ShapeAndNullability()
    {
        Assert.Single(typeof(TileJsonLoader).GetConstructors());
        var load = typeof(TileJsonLoader).GetMethod(nameof(TileJsonLoader.LoadAsync))!;
        Assert.Equal(typeof(ValueTask<TileJsonDocument>), load.ReturnType);
        Assert.Equal([typeof(Uri), typeof(CancellationToken)], load.GetParameters().Select(p => p.ParameterType));
        Assert.Null(load.GetParameters()[1].DefaultValue);
        Assert.Empty(typeof(TileJsonDocument).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.All(typeof(TileJsonDocument).GetProperties(), property =>
        {
            Assert.NotNull(property.GetMethod);
            Assert.Null(property.SetMethod);
        });
    }

    [Fact]
    public async Task RedirectAndDocumentParsing_PreserveExactRawMetadataAndDisposeEveryHop()
    {
        var initial = new Uri("https://example.test/style.json");
        var final = new Uri("https://cdn.test/tilejson.json");
        var disposed = 0;
        var calls = 0;
        var transport = new TestTransport((uri, _) =>
        {
            calls++;
            if (calls == 1)
            {
                Assert.Equal(initial, uri);
                return ValueTask.FromResult(Response(
                    302, initial, Stream.Null, new Uri("https://cdn.test/tilejson.json"), () => disposed++));
            }

            Assert.Equal(final, uri);
            const string json = """
                {"tiles":["https://tiles.test/{z}/{x}/{y}.pbf"],"minzoom":2,"maxzoom":18,
                 "bounds":[-10,-20,30,40],"scheme":"xyz","attribution":"Raw credit",
                 "mosaica":{"attributionProfileId":"openstreetmap","isAttributionNotRequired":false},
                 "unknown":{"safe":[1,true,null]}}
                """;
            return ValueTask.FromResult(Response(200, final, Bytes(json), validator: "etag-v1", dispose: () => disposed++));
        });
        await using var loader = new TileJsonLoader(transport, instanceNonce: Guid.Parse("11111111-1111-1111-1111-111111111111"));

        var document = await loader.LoadAsync(initial);

        Assert.Equal(initial, document.RequestUri);
        Assert.Equal(final, document.FinalUri);
        Assert.Single(document.Tiles);
        Assert.Equal(2, document.MinZoom);
        Assert.Equal(18, document.MaxZoom);
        Assert.Equal("xyz", document.Scheme);
        Assert.Equal("Raw credit", document.Attribution);
        Assert.Equal("openstreetmap", document.AttributionProfileId);
        Assert.False(document.IsAttributionNotRequired);
        Assert.Equal(2, disposed);
        Assert.NotEmpty(document.ContentIdentity);
    }

    [Theory]
    [InlineData("http://example.test/tilejson.json")]
    [InlineData("https://example.test/tilejson.json#fragment")]
    public async Task InitialRequest_MustBeAbsoluteHttpsWithoutFragment(string value)
    {
        await using var loader = new TileJsonLoader(new TestTransport((_, _) => throw new InvalidOperationException()));
        await Assert.ThrowsAsync<ArgumentException>(() => loader.LoadAsync(new Uri(value)).AsTask());
    }

    [Theory]
    [InlineData("{\"tiles\":[],\"minzoom\":1.5}")]
    [InlineData("{\"tiles\":[],\"maxzoom\":31}")]
    [InlineData("{\"tiles\":[],\"scheme\":\"tms\"}")]
    [InlineData("{\"tiles\":[],\"mosaica\":null}")]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"other\":true}}")]
    [InlineData("{\"tiles\":[],\"attribution\":\"Raw\",\"mosaica\":{\"isAttributionNotRequired\":true}}")]
    [InlineData("{\"tiles\":[],\"tiles\":[]}")]
    public async Task StrictWire_RejectsInvalidAndDuplicateValues(string json)
    {
        await using var loader = LoaderForJson(json);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            loader.LoadAsync(new Uri("https://example.test/tilejson.json")).AsTask());
    }

    [Fact]
    public async Task RedirectLimitLoopAndStatus_AreRejectedAndResponsesDisposed()
    {
        var disposed = 0;
        var transport = new TestTransport((uri, _) => ValueTask.FromResult(Response(
            301, uri, Stream.Null, new Uri(uri.OriginalString), () => disposed++)));
        await using var loader = new TileJsonLoader(transport);
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            loader.LoadAsync(new Uri("https://example.test/a")).AsTask());
        Assert.Equal(1, disposed);

        await using var statusLoader = new TileJsonLoader(new TestTransport((uri, _) =>
            ValueTask.FromResult(Response(304, uri, Stream.Null))));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            statusLoader.LoadAsync(new Uri("https://example.test/b")).AsTask());
    }

    [Fact]
    public async Task RedirectLimit_CountsTheNumberActuallyFollowed()
    {
        static TestTransport Chain(Action disposed) => new((uri, _) =>
        {
            var step = int.Parse(uri.AbsolutePath.Trim('/'));
            return step < 2
                ? ValueTask.FromResult(Response(302, uri, Stream.Null, new Uri($"https://example.test/{step + 1}"), disposed))
                : ValueTask.FromResult(Response(200, uri, Bytes("{\"tiles\":[]}"), dispose: disposed));
        });

        var acceptedDisposals = 0;
        await using (var accepted = new TileJsonLoader(Chain(() => acceptedDisposals++),
            new TileJsonLoaderOptions(maxRedirects: 2)))
        {
            var document = await accepted.LoadAsync(new Uri("https://example.test/0"));
            Assert.Equal(new Uri("https://example.test/2"), document.FinalUri);
        }
        Assert.Equal(3, acceptedDisposals);

        var rejectedDisposals = 0;
        await using (var rejected = new TileJsonLoader(Chain(() => rejectedDisposals++),
            new TileJsonLoaderOptions(maxRedirects: 1)))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                rejected.LoadAsync(new Uri("https://example.test/0")).AsTask());
        }
        Assert.Equal(2, rejectedDisposals);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task ConcurrentLoads_AreIndependentAndHaveDistinctIdentity()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var transport = new TestTransport(async (uri, token) =>
        {
            if (Interlocked.Increment(ref count) == 2) entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Response(200, uri, Bytes("{\"tiles\":[]}"));
        });
        await using var loader = new TileJsonLoader(transport);
        var first = loader.LoadAsync(new Uri("https://example.test/same")).AsTask();
        var second = loader.LoadAsync(new Uri("https://example.test/same")).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        release.TrySetResult();
        var documents = await Task.WhenAll(first, second);
        Assert.NotEqual(documents[0].ContentIdentity, documents[1].ContentIdentity);
        Assert.Equal(2, count);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task CallerTimeoutAndDispose_HaveDistinctTerminalResults()
    {
        static TestTransport Blocking() => new(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Unreachable.");
        });

        await using (var callerLoader = new TileJsonLoader(Blocking()))
        {
            using var canceled = new CancellationTokenSource();
            var load = callerLoader.LoadAsync(new Uri("https://example.test/a"), canceled.Token).AsTask();
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load);
        }

        await using (var timeoutLoader = new TileJsonLoader(
            Blocking(), new TileJsonLoaderOptions(requestTimeout: TimeSpan.FromMilliseconds(20))))
        {
            await Assert.ThrowsAsync<TimeoutException>(() =>
                timeoutLoader.LoadAsync(new Uri("https://example.test/b")).AsTask());
        }

        var disposeLoader = new TileJsonLoader(Blocking());
        var disposedLoad = disposeLoader.LoadAsync(new Uri("https://example.test/c")).AsTask();
        await disposeLoader.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposedLoad);
        Assert.Throws<ObjectDisposedException>(() => disposeLoader.LoadAsync(new Uri("https://example.test/d")));
    }

    [Fact]
    public async Task SequenceExhaustion_DoesNotInvokeTransport()
    {
        var calls = 0;
        var loader = new TileJsonLoader(
            new TestTransport((uri, _) =>
            {
                calls++;
                return ValueTask.FromResult(Response(200, uri, Bytes("{\"tiles\":[]}")));
            }),
            initialSequence: ulong.MaxValue);
        Assert.Throws<InvalidOperationException>(() => loader.LoadAsync(new Uri("https://example.test/a")));
        Assert.Equal(0, calls);
        await loader.DisposeAsync();
    }

    private static TileJsonLoader LoaderForJson(string json) =>
        new(new TestTransport((uri, _) => ValueTask.FromResult(Response(200, uri, Bytes(json)))));

    private static MemoryStream Bytes(string value) => new(Encoding.UTF8.GetBytes(value));

    private static TileJsonTransportResponse Response(
        int status,
        Uri uri,
        Stream content,
        Uri? location = null,
        Action? dispose = null,
        string? validator = null) =>
        new(status, uri, location, validator, content.CanSeek ? content.Length : null, content, () =>
        {
            dispose?.Invoke();
            content.Dispose();
            return ValueTask.CompletedTask;
        });

    private sealed class TestTransport(
        Func<Uri, CancellationToken, ValueTask<TileJsonTransportResponse>> send) : ITileJsonTransport
    {
        public ValueTask<TileJsonTransportResponse> SendAsync(Uri requestUri, CancellationToken cancellationToken) =>
            send(requestUri, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
