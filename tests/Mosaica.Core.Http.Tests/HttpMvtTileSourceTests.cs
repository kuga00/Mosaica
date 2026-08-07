using System.Net;
using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.Core.Http.Tests;

/// <summary>
/// HTTP fetch tests use injected handlers, never the network.
/// </summary>
public class HttpMvtTileSourceTests
{
    private const string Template = "https://example.com/{z}/{x}/{y}.pbf";

    private static HttpTileEndpoint Endpoint(
        TileScheme scheme = TileScheme.Xyz,
        string template = Template) =>
        new(new TileUriTemplate(template), scheme);

    private static MvtTileSourceDescriptor Descriptor(
        TilePyramidSpec? pyramid = null,
        GeoBounds? bounds = null) =>
        new(
            "example",
            pyramid ?? new TilePyramidSpec(0, TileId.MaxZoomLevel, wrapX: true),
            bounds);

    private static (HttpMvtTileSource Source, HttpClient Client) Make(
        StubHandler handler,
        MvtTileSourceDescriptor? descriptor = null,
        HttpTileEndpoint? endpoint = null,
        int? maxBytes = null)
    {
        var client = new HttpClient(handler);
        var options = maxBytes is { } m
            ? new HttpMvtTileSourceOptions(m)
            : HttpMvtTileSourceOptions.Default;

        return (
            new HttpMvtTileSource(
                client,
                descriptor ?? Descriptor(),
                endpoint ?? Endpoint(),
                options),
            client);
    }

    // ---------- Construction ----------

    [Fact]
    public void NullClient_Throws()
    {
        Assert.Throws<ArgumentNullException>(
            () => new HttpMvtTileSource(null!, Descriptor(), Endpoint()));
    }

    [Fact]
    public void NullDescriptor_Throws()
    {
        using var client = new HttpClient(StubHandler.Returns(HttpStatusCode.OK));

        Assert.Throws<ArgumentNullException>(
            () => new HttpMvtTileSource(client, null!, Endpoint()));
    }

    // Distinguish omitted options from explicit null.
    [Fact]
    public void NullOptions_Throws()
    {
        using var client = new HttpClient(StubHandler.Returns(HttpStatusCode.OK));

        Assert.Throws<ArgumentNullException>(
            () => new HttpMvtTileSource(client, Descriptor(), Endpoint(), null!));
    }

    // The three-argument overload uses defaults.
    [Fact]
    public void ThreeArgumentConstructor_UsesDefaultOptions()
    {
        using var client = new HttpClient(StubHandler.Returns(HttpStatusCode.OK));

        var source = new HttpMvtTileSource(client, Descriptor(), Endpoint());

        Assert.NotNull(source);
        Assert.Equal(
            HttpMvtTileSourceOptions.DefaultMaxResponseBytes,
            HttpMvtTileSourceOptions.Default.MaxResponseBytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void NonPositiveMaxBytes_Throws(int maxBytes)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new HttpMvtTileSourceOptions(maxBytes));
    }

    [Fact]
    public void MaxBytesOfOne_IsAccepted()
    {
        Assert.Equal(1, new HttpMvtTileSourceOptions(1).MaxResponseBytes);
    }

    // A single byte array cannot hold more than Array.MaxLength bytes.
    // The reader probes one extra byte, so int.MaxValue would overflow.
    [Fact]
    public void MaxBytesAtAllowedCeiling_IsAccepted()
    {
        var options = new HttpMvtTileSourceOptions(
            HttpMvtTileSourceOptions.MaxAllowedResponseBytes);

        Assert.Equal(HttpMvtTileSourceOptions.MaxAllowedResponseBytes, options.MaxResponseBytes);
    }

    [Fact]
    public void MaxBytesAboveCeiling_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new HttpMvtTileSourceOptions(
                HttpMvtTileSourceOptions.MaxAllowedResponseBytes + 1));
    }

    [Fact]
    public void MaxBytesOfIntMaxValue_Throws()
    {
        // Adding one wraps negative and would break the reader.
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new HttpMvtTileSourceOptions(int.MaxValue));
    }

    [Fact]
    public void AllowedCeiling_LeavesRoomForOneExtraByte()
    {
        // The reader requires limit + 1 to fit in an int.
        Assert.True(
            (long)HttpMvtTileSourceOptions.MaxAllowedResponseBytes + 1 <= int.MaxValue);
        Assert.True(
            HttpMvtTileSourceOptions.MaxAllowedResponseBytes < Array.MaxLength);
    }

    // ---------- Pure capacity calculations without large allocations ----------

    [Fact]
    public void GrowCapacity_DoesNotOverflowNearIntMax()
    {
        var limit = HttpMvtTileSourceOptions.MaxAllowedResponseBytes;

        // Doubling this size in an int would wrap negative.
        foreach (var current in new[] { 1_073_741_825, 1_500_000_000, limit })
        {
            var grown = HttpMvtTileSource.GrowCapacity(current, limit);

            Assert.True(grown > 0, $"Capacity must stay positive, but was {grown}.");
            Assert.True(grown >= current, "Capacity must not shrink.");
            Assert.True(grown <= (long)limit + 1, "Capacity must not exceed the limit plus one.");
        }
    }

    [Fact]
    public void GrowCapacity_DoublesWhenRoomRemains()
    {
        Assert.Equal(200, HttpMvtTileSource.GrowCapacity(100, limit: 10_000));
    }

    [Fact]
    public void GrowCapacity_StopsAtLimitPlusOne()
    {
        Assert.Equal(101, HttpMvtTileSource.GrowCapacity(100, limit: 100));
    }

    [Fact]
    public void InitialCapacity_NeverExceedsLimitPlusOne()
    {
        foreach (var limit in new[]
                 { 1, 10, 65_536, 65_537, HttpMvtTileSourceOptions.MaxAllowedResponseBytes })
        {
            var initial = HttpMvtTileSource.InitialCapacity(limit);

            Assert.True(initial > 0);
            Assert.True(initial <= (long)limit + 1);
        }
    }

    [Fact]
    public void InitialCapacity_IsSmallForHugeLimits()
    {
        // A large limit must not trigger a large initial allocation.
        var initial = HttpMvtTileSource.InitialCapacity(
            HttpMvtTileSourceOptions.MaxAllowedResponseBytes);

        Assert.Equal((64 * 1024) + 1, initial);
    }

    [Fact]
    public void NullEndpoint_Throws()
    {
        using var client = new HttpClient(StubHandler.Returns(HttpStatusCode.OK));

        Assert.Throws<ArgumentNullException>(
            () => new HttpMvtTileSource(client, Descriptor(), null!));
    }

    // HttpTileEndpoint restricts the endpoint to HTTP or HTTPS.
    [Fact]
    public void NonHttpScheme_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => Endpoint(template: "file:///tiles/{z}/{x}/{y}.pbf"));
    }

    // Prefix matching can mishandle uppercase schemes. Check URI-based classification.
    [Fact]
    public void UppercaseScheme_IsAccepted()
    {
        using var client = new HttpClient(StubHandler.Returns(HttpStatusCode.OK));
        var endpoint = Endpoint(template: "HTTPS://example.com/{z}/{x}/{y}.pbf");

        var source = new HttpMvtTileSource(client, Descriptor(), endpoint);

        Assert.NotNull(source);
    }

    // The caller owns the injected HttpClient.
    [Fact]
    public void DoesNotImplementIDisposable()
    {
        Assert.False(typeof(IDisposable).IsAssignableFrom(typeof(HttpMvtTileSource)));
    }

    [Fact]
    public async Task DoesNotDisposeInjectedClient()
    {
        var handler = StubHandler.Returns(HttpStatusCode.OK, [1, 2, 3]);
        var (source, client) = Make(handler);

        await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        // The client remains usable after dropping the source, which has no Dispose method.
        var response = await client.GetAsync("https://example.com/1/0/0.pbf");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        client.Dispose();
    }

    // ---------- Cancellation versus coverage ----------

    // An already canceled token takes precedence over missing coverage.
    [Fact]
    public async Task PreCancelledToken_TakesPrecedenceOverAvailability()
    {
        var handler = StubHandler.Returns(HttpStatusCode.OK, [1]);
        var (source, client) = Make(handler, Descriptor(pyramid: new TilePyramidSpec(5, 10, false)));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // Zoom 2 is out of range. Expect cancellation, not NoData.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await source.FetchAsync(new TileId(2, 0, 0), cts.Token));

        Assert.Equal(0, handler.CallCount);
        client.Dispose();
    }

    [Fact]
    public async Task PreCancelledToken_ThrowsForInRangeTile()
    {
        var handler = StubHandler.Returns(HttpStatusCode.OK, [1]);
        var (source, client) = Make(handler);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await source.FetchAsync(new TileId(1, 0, 0), cts.Token));

        Assert.Equal(0, handler.CallCount);
        client.Dispose();
    }

    [Fact]
    public async Task ZoomOutOfRange_ReturnsNoDataWithoutRequest()
    {
        var handler = StubHandler.Returns(HttpStatusCode.OK, [1]);
        var (source, client) = Make(handler, Descriptor(pyramid: new TilePyramidSpec(5, 10, false)));

        var result = await source.FetchAsync(new TileId(2, 1, 1), CancellationToken.None);

        var noData = Assert.IsType<MvtFetchResult.NoData>(result);
        Assert.Equal(NoDataReason.OutOfZoomRange, noData.Reason);
        Assert.Equal(new TileId(2, 1, 1), noData.Tile);
        Assert.Null(noData.Metadata);
        Assert.Equal(0, handler.CallCount);
        client.Dispose();
    }

    [Fact]
    public async Task BoundsOutOfRange_ReturnsNoDataWithoutRequest()
    {
        var handler = StubHandler.Returns(HttpStatusCode.OK, [1]);
        var descriptor = Descriptor(bounds: new GeoBounds(100, 10, 170, 60));
        var (source, client) = Make(handler, descriptor);

        // Western hemisphere tile.
        var result = await source.FetchAsync(new TileId(2, 0, 1), CancellationToken.None);

        var noData = Assert.IsType<MvtFetchResult.NoData>(result);
        Assert.Equal(NoDataReason.OutOfBounds, noData.Reason);
        Assert.Null(noData.Metadata);
        Assert.Equal(0, handler.CallCount);
        client.Dispose();
    }

    // ---------- Request construction ----------

    [Fact]
    public async Task XyzRequest_UsesRowVerbatim()
    {
        var handler = StubHandler.Returns(HttpStatusCode.OK, [1]);
        var (source, client) = Make(handler);

        await source.FetchAsync(new TileId(2, 1, 0), CancellationToken.None);

        Assert.Equal(new Uri("https://example.com/2/1/0.pbf"), handler.LastRequestUri);
        Assert.Equal(HttpMethod.Get, handler.LastMethod);
        Assert.Equal(1, handler.CallCount);
        client.Dispose();
    }

    // Invert TMS Y only in the URI. Preserve XYZ in the result.
    [Fact]
    public async Task TmsRequest_FlipsRowButResultKeepsXyz()
    {
        var handler = StubHandler.Returns(HttpStatusCode.OK, [1]);
        var (source, client) = Make(handler, endpoint: Endpoint(TileScheme.Tms));

        var result = await source.FetchAsync(new TileId(2, 1, 0), CancellationToken.None);

        Assert.Equal(new Uri("https://example.com/2/1/3.pbf"), handler.LastRequestUri);
        Assert.Equal(0, result.Tile.Y);
        client.Dispose();
    }

    [Fact]
    public async Task Failure_IsNotRetried()
    {
        var handler = StubHandler.Returns(HttpStatusCode.InternalServerError);
        var (source, client) = Make(handler);

        await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.Equal(1, handler.CallCount);
        client.Dispose();
    }

    // ---------- Outcomes by status ----------

    [Theory]
    [InlineData(200, typeof(MvtFetchResult.Data))]
    [InlineData(204, typeof(MvtFetchResult.NoData))]
    [InlineData(404, typeof(MvtFetchResult.NoData))]
    [InlineData(408, typeof(MvtFetchResult.TransientFailure))]
    [InlineData(429, typeof(MvtFetchResult.TransientFailure))]
    [InlineData(503, typeof(MvtFetchResult.TransientFailure))]
    [InlineData(400, typeof(MvtFetchResult.PermanentFailure))]
    [InlineData(403, typeof(MvtFetchResult.PermanentFailure))]
    [InlineData(307, typeof(MvtFetchResult.PermanentFailure))]
    public async Task Status_MapsToResultKind(int status, Type expected)
    {
        var handler = StubHandler.Returns((HttpStatusCode)status, [1, 2, 3]);
        var (source, client) = Make(handler);

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType(expected, result);
        client.Dispose();
    }

    // Do not open a stream on paths that skip the body.
    [Theory]
    [InlineData(204)]
    [InlineData(404)]
    [InlineData(500)]
    [InlineData(403)]
    public async Task NonDataStatus_DoesNotReadBody(int status)
    {
        var stream = new TrackingStream([1, 2, 3]);
        var content = new TrackingContent(stream, declaredLength: 3);
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response));

        await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.False(content.StreamOpened);
        Assert.Equal(0, stream.ReadCount);
        Assert.True(content.IsDisposed);
        client.Dispose();
    }

    // ---------- Invalid status codes ----------

    [Theory]
    [InlineData(99)]
    [InlineData(600)]
    [InlineData(999)]
    public async Task InvalidStatus_IsPermanentFailureNotException(int status)
    {
        var stream = new TrackingStream([1, 2, 3]);
        var content = new TrackingContent(stream, declaredLength: 3);
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        var failure = Assert.IsType<MvtFetchResult.PermanentFailure>(result);

        // Preserve the numeric value here because metadata cannot carry it.
        Assert.Contains(status.ToString(), failure.Failure.Message, StringComparison.Ordinal);

        // Metadata accepts only 100 through 599. Omit just the status.
        Assert.NotNull(failure.Metadata);
        Assert.Null(failure.Metadata!.HttpStatusCode);

        Assert.False(content.StreamOpened);
        Assert.True(content.IsDisposed);
        client.Dispose();
    }

    // Keep other diagnostics even when omitting the status.
    [Fact]
    public async Task InvalidStatus_KeepsOtherMetadata()
    {
        var response = new HttpResponseMessage((HttpStatusCode)600)
        {
            Content = new ByteArrayContent([1]),
        };
        response.Headers.TryAddWithoutValidation("ETag", "\"abc\"");
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.NotNull(result.Metadata);
        Assert.Equal("\"abc\"", result.Metadata!.ETag);
        Assert.NotNull(result.Metadata.FinalRequestUri);
        client.Dispose();
    }

    // ---------- Body size limits ----------

    [Fact]
    public async Task NonEmptyBody_ReturnsData()
    {
        var handler = StubHandler.Returns(HttpStatusCode.OK, [1, 2, 3]);
        var (source, client) = Make(handler);

        var result = await source.FetchAsync(new TileId(2, 1, 0), CancellationToken.None);

        var data = Assert.IsType<MvtFetchResult.Data>(result);
        Assert.Equal(new byte[] { 1, 2, 3 }, data.Payload.ToArray());
        Assert.Equal(new TileId(2, 1, 0), data.Tile);
        client.Dispose();
    }

    [Fact]
    public async Task EmptyBody_ReturnsNoDataEmpty()
    {
        var handler = StubHandler.Returns(HttpStatusCode.OK, []);
        var (source, client) = Make(handler);

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        var noData = Assert.IsType<MvtFetchResult.NoData>(result);
        Assert.Equal(NoDataReason.Empty, noData.Reason);
        client.Dispose();
    }

    // Content-Length can claim zero despite a nonempty body.
    [Fact]
    public async Task ZeroContentLengthWithNonEmptyStream_ReturnsData()
    {
        var content = new TrackingContent(new TrackingStream([1, 2, 3]), declaredLength: 0);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        var data = Assert.IsType<MvtFetchResult.Data>(result);
        Assert.Equal(new byte[] { 1, 2, 3 }, data.Payload.ToArray());
        client.Dispose();
    }

    [Fact]
    public async Task DeclaredLengthAtLimit_ReturnsData()
    {
        var body = new byte[10];
        Array.Fill(body, (byte)7);
        var handler = StubHandler.Returns(HttpStatusCode.OK, body);
        var (source, client) = Make(handler, maxBytes: 10);

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        var data = Assert.IsType<MvtFetchResult.Data>(result);
        Assert.Equal(10, data.Payload.Length);
        client.Dispose();
    }

    // Do not open a stream when the declared size exceeds the cap.
    [Fact]
    public async Task DeclaredLengthOverLimit_DoesNotOpenStream()
    {
        var stream = new TrackingStream(new byte[11]);
        var content = new TrackingContent(stream, declaredLength: 11);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response), maxBytes: 10);

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.PermanentFailure>(result);
        Assert.False(content.StreamOpened);
        Assert.Equal(0, stream.ReadCount);
        Assert.True(content.IsDisposed);
        client.Dispose();
    }

    [Fact]
    public async Task UnknownLengthAtLimit_ReturnsData()
    {
        var content = new TrackingContent(new TrackingStream(new byte[10]), declaredLength: null);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response), maxBytes: 10);

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.Data>(result);
        client.Dispose();
    }

    [Fact]
    public async Task UnknownLengthOverLimit_ReturnsPermanentFailure()
    {
        var content = new TrackingContent(new TrackingStream(new byte[11]), declaredLength: null);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response), maxBytes: 10);

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.PermanentFailure>(result);
        client.Dispose();
    }

    // Simulate decompression: the declared size fits, but the actual bytes exceed the cap.
    [Fact]
    public async Task DeclaredWithinLimitButActualExceeds_ReturnsPermanentFailure()
    {
        var content = new TrackingContent(new TrackingStream(new byte[20]), declaredLength: 5);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response), maxBytes: 10);

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.PermanentFailure>(result);
        client.Dispose();
    }

    // Check cumulative size even when each read fits.
    [Fact]
    public async Task ChunkedReadExceedingLimit_ReturnsPermanentFailure()
    {
        var content = new TrackingContent(
            new TrackingStream(new byte[20], chunkSize: 3), declaredLength: null);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response), maxBytes: 10);

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.PermanentFailure>(result);
        client.Dispose();
    }

    // Fragmented reads must not leave trailing bytes in the payload.
    [Fact]
    public async Task ChunkedRead_PayloadLengthMatchesExactly()
    {
        var body = Enumerable.Range(0, 17).Select(i => (byte)i).ToArray();
        var content = new TrackingContent(
            new TrackingStream(body, chunkSize: 4), declaredLength: null);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response), maxBytes: 1024);

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        var data = Assert.IsType<MvtFetchResult.Data>(result);
        Assert.Equal(17, data.Payload.Length);
        Assert.Equal(body, data.Payload.ToArray());
        client.Dispose();
    }

    // ---------- Transport and cancellation ----------

    [Fact]
    public async Task SendHttpRequestException_ReturnsTransientFailure()
    {
        var cause = new HttpRequestException("connection reset");
        var (source, client) = Make(StubHandler.Throws(cause));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        var failure = Assert.IsType<MvtFetchResult.TransientFailure>(result);
        Assert.Same(cause, failure.Failure.Exception);
        client.Dispose();
    }

    // Report non-caller cancellation, such as a timeout, as transient.
    [Fact]
    public async Task SendNonCallerCancellation_ReturnsTransientFailureWrapped()
    {
        var (source, client) = Make(
            StubHandler.Throws(new TaskCanceledException("timeout", new TimeoutException())));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        var failure = Assert.IsType<MvtFetchResult.TransientFailure>(result);

        // FailureInfo rejects cancellation exceptions, so verify wrapping.
        Assert.IsType<TimeoutException>(failure.Failure.Exception);
        Assert.IsAssignableFrom<OperationCanceledException>(
            failure.Failure.Exception!.InnerException);
        client.Dispose();
    }

    [Fact]
    public async Task ReadIOException_ReturnsTransientFailure()
    {
        var content = new TrackingContent(
            new FailingStream(() => new IOException("disk")), declaredLength: null);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        var failure = Assert.IsType<MvtFetchResult.TransientFailure>(result);
        Assert.IsType<IOException>(failure.Failure.Exception);
        client.Dispose();
    }

    // Stream implementations can throw exceptions other than IOException.
    [Fact]
    public async Task ReadHttpRequestException_ReturnsTransientFailure()
    {
        var content = new TrackingContent(
            new FailingStream(() => new HttpRequestException("mid-stream")), declaredLength: null);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.TransientFailure>(result);
        client.Dispose();
    }

    [Fact]
    public async Task ReadNonCallerCancellation_ReturnsTransientFailure()
    {
        var content = new TrackingContent(
            new FailingStream(() => new TaskCanceledException("timeout", new TimeoutException())),
            declaredLength: null);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.TransientFailure>(result);
        client.Dispose();
    }

    // Propagate caller cancellation during send.
    [Fact]
    public async Task CallerCancelDuringSend_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(async (_, token) =>
        {
            await cts.CancelAsync();
            token.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var (source, client) = Make(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await source.FetchAsync(new TileId(1, 0, 0), cts.Token));

        client.Dispose();
    }

    // Honor cancellation even if a racing transport error arrives first.
    [Fact]
    public async Task CancelledTokenWithTransportException_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(async (_, _) =>
        {
            await cts.CancelAsync();
            throw new IOException("raced with cancellation");
        });
        var (source, client) = Make(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await source.FetchAsync(new TileId(1, 0, 0), cts.Token));

        client.Dispose();
    }

    [Fact]
    public async Task CancelledTokenWithReadException_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        var content = new TrackingContent(
            new FailingStream(() =>
            {
                cts.Cancel();
                return new HttpRequestException("raced with cancellation");
            }),
            declaredLength: null);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await source.FetchAsync(new TileId(1, 0, 0), cts.Token));

        client.Dispose();
    }

    // Do not convert programming errors into results.
    [Fact]
    public async Task ProgrammingError_Propagates()
    {
        var (source, client) = Make(
            StubHandler.Throws(new InvalidOperationException("bug")));

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None));

        client.Dispose();
    }

    // ---------- metadata ----------

    [Fact]
    public async Task SendFailure_MetadataHasNoStatusButKeepsUri()
    {
        var (source, client) = Make(StubHandler.Throws(new HttpRequestException("down")));

        var result = await source.FetchAsync(new TileId(2, 1, 0), CancellationToken.None);

        Assert.NotNull(result.Metadata);
        Assert.Null(result.Metadata!.HttpStatusCode);
        Assert.Equal(new Uri("https://example.com/2/1/0.pbf"), result.Metadata.FinalRequestUri);
        client.Dispose();
    }

    // Keep response metadata if reading the body fails.
    [Fact]
    public async Task ReadFailure_KeepsResponseMetadata()
    {
        var content = new TrackingContent(
            new FailingStream(() => new IOException("disk")), declaredLength: null);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        response.Headers.TryAddWithoutValidation("ETag", "\"v1\"");
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.NotNull(result.Metadata);
        Assert.Equal(200, result.Metadata!.HttpStatusCode);
        Assert.Equal("\"v1\"", result.Metadata.ETag);
        Assert.NotNull(result.Metadata.FinalRequestUri);
        client.Dispose();
    }

    [Fact]
    public async Task RetryAfterDelta_IsKeptUnresolved()
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.TryAddWithoutValidation("Retry-After", "120");
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        var hint = result.Metadata!.RetryAfter;
        Assert.NotNull(hint);
        Assert.Equal(TimeSpan.FromMinutes(2), hint!.Delta);
        Assert.Null(hint.Date);
        client.Dispose();
    }

    // Do not use the current time to convert a date into seconds.
    [Fact]
    public async Task RetryAfterDate_IsKeptUnresolved()
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.TryAddWithoutValidation("Retry-After", "Wed, 21 Oct 2026 07:28:00 GMT");
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        var hint = result.Metadata!.RetryAfter;
        Assert.NotNull(hint);
        Assert.Null(hint!.Delta);
        Assert.Equal(
            new DateTimeOffset(2026, 10, 21, 7, 28, 0, TimeSpan.Zero),
            hint.Date);
        client.Dispose();
    }

    // Malformed headers become null without changing the outcome.
    [Theory]
    [InlineData("abc")]
    [InlineData("-5")]
    public async Task InvalidRetryAfter_IsIgnored(string value)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.TryAddWithoutValidation("Retry-After", value);
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.TransientFailure>(result);
        Assert.Null(result.Metadata!.RetryAfter);
        client.Dispose();
    }

    [Fact]
    public async Task WeakETag_KeepsRawForm()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1]),
        };
        response.Headers.TryAddWithoutValidation("ETag", "W/\"abc\"");
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.Equal("W/\"abc\"", result.Metadata!.ETag);
        client.Dispose();
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("\"unterminated")]
    [InlineData("W/abc")]
    public async Task InvalidETag_IsIgnored(string value)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1]),
        };
        response.Headers.TryAddWithoutValidation("ETag", value);
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.Data>(result);
        Assert.Null(result.Metadata!.ETag);
        client.Dispose();
    }

    [Fact]
    public async Task LastModifiedAndExpires_AreKept()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1]),
        };
        response.Content.Headers.TryAddWithoutValidation(
            "Last-Modified", "Wed, 21 Oct 2026 07:28:00 GMT");
        response.Content.Headers.TryAddWithoutValidation(
            "Expires", "Thu, 22 Oct 2026 07:28:00 GMT");
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.Equal(
            new DateTimeOffset(2026, 10, 21, 7, 28, 0, TimeSpan.Zero),
            result.Metadata!.LastModified);
        Assert.Equal(
            new DateTimeOffset(2026, 10, 22, 7, 28, 0, TimeSpan.Zero),
            result.Metadata.Expires);
        client.Dispose();
    }

    [Fact]
    public async Task InvalidLastModified_IsIgnored()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1]),
        };
        response.Content.Headers.TryAddWithoutValidation("Last-Modified", "not-a-date");
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.Data>(result);
        Assert.Null(result.Metadata!.LastModified);
        client.Dispose();
    }

    // Expires alone parses to MinValue on failure. Passing that through
    // would report year 1 as an actual server-supplied date.
    [Theory]
    [InlineData("not-a-date")]
    [InlineData("0")]
    [InlineData("")]
    public async Task InvalidExpires_BecomesNullNotMinValue(string value)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1]),
        };
        response.Content.Headers.TryAddWithoutValidation("Expires", value);
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.Data>(result);
        Assert.Null(result.Metadata!.Expires);
        Assert.NotEqual(DateTimeOffset.MinValue, result.Metadata.Expires);
        client.Dispose();
    }

    // Report the final request URI after redirects.
    [Fact]
    public async Task FinalRequestUri_ReflectsRedirectedRequest()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1]),
            RequestMessage = new HttpRequestMessage(
                HttpMethod.Get, "https://cdn.example.com/2/1/0.pbf"),
        };
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(2, 1, 0), CancellationToken.None);

        Assert.Equal(
            new Uri("https://cdn.example.com/2/1/0.pbf"),
            result.Metadata!.FinalRequestUri);
        client.Dispose();
    }

    // ---------- Dispose ----------

    [Fact]
    public async Task Success_DisposesResponseAndStream()
    {
        var stream = new TrackingStream([1, 2, 3]);
        var content = new TrackingContent(stream, declaredLength: 3);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response));

        await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.True(content.IsDisposed);
        Assert.True(stream.IsDisposed);
        client.Dispose();
    }

    [Fact]
    public async Task OversizeActualRead_DisposesResponseAndStream()
    {
        var stream = new TrackingStream(new byte[20]);
        var content = new TrackingContent(stream, declaredLength: null);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response), maxBytes: 10);

        await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.True(content.IsDisposed);
        Assert.True(stream.IsDisposed);
        client.Dispose();
    }

    [Fact]
    public async Task ReadFailure_DisposesResponseAndStream()
    {
        var stream = new FailingStream(() => new IOException("disk"));
        var content = new TrackingContent(stream, declaredLength: null);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response));

        await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.True(content.IsDisposed);
        Assert.True(stream.IsDisposed);
        client.Dispose();
    }

    [Fact]
    public async Task EmptyBody_DisposesResponseAndStream()
    {
        var stream = new TrackingStream([]);
        var content = new TrackingContent(stream, declaredLength: 0);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        var (source, client) = Make(StubHandler.Returns(response));

        var result = await source.FetchAsync(new TileId(1, 0, 0), CancellationToken.None);

        Assert.IsType<MvtFetchResult.NoData>(result);
        Assert.True(content.IsDisposed);
        Assert.True(stream.IsDisposed);
        client.Dispose();
    }
}
