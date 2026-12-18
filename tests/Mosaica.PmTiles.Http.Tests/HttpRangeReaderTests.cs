using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.PmTiles;
using Mosaica.PmTiles.Http;

namespace Mosaica.PmTiles.Http.Tests;

public sealed class HttpRangeReaderTests
{
    private static readonly Uri Uri = new("https://tiles.example.test/archive.pmtiles");

    [Fact]
    public void Constructor_requires_http_uri_and_borrows_client()
    {
        using var client = new HttpClient(new RecordingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));

        Assert.Throws<ArgumentNullException>(() => new HttpRangeReader(null!, Uri));
        Assert.Throws<ArgumentNullException>(() => new HttpRangeReader(client, (Uri)null!));
        Assert.Throws<ArgumentException>(() => new HttpRangeReader(client, new Uri("file:///tmp/a")));
        Assert.Throws<ArgumentException>(() => new HttpRangeReader(client, "relative/path"));

        var reader = new HttpRangeReader(client, Uri);
        Assert.Equal(Uri, reader.ResourceUri);
    }

    [Fact]
    public async Task Valid_206_reads_requested_bytes_and_sends_identity_range()
    {
        var handler = new RecordingHandler((request, _) =>
            Task.FromResult(Partial(10, 12, 100, [1, 2, 3])));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);
        var destination = new byte[3];

        var count = await reader.ReadAsync(10, destination, CancellationToken.None);

        Assert.Equal(3, count);
        Assert.Equal([1, 2, 3], destination);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("bytes=10-12", request.Range);
        Assert.Equal("identity", request.AcceptEncoding);
        Assert.Equal(100, await reader.GetLengthAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Chunked_body_is_filled_and_length_is_pinned_only_after_probe()
    {
        var stream = new TrackingStream([9, 8, 7], chunkSize: 1);
        var content = new TrackingContent(stream, declaredLength: 3);
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(Partial(0, 2, 3, content)));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);
        var destination = new byte[3];

        Assert.Null(await reader.GetLengthAsync(CancellationToken.None));
        Assert.Equal(3, await reader.ReadAsync(0, destination, CancellationToken.None));
        Assert.Equal([9, 8, 7], destination);
        Assert.Equal(3, await reader.GetLengthAsync(CancellationToken.None));
        Assert.True(content.IsDisposed);
        Assert.True(stream.IsDisposed);
        Assert.True(stream.ReadCount >= 2);
    }

    [Fact]
    public async Task Cancellation_during_fill_loop_propagates()
    {
        using var cancellation = new CancellationTokenSource();
        var stream = new TrackingStream(
            [1, 2, 3],
            chunkSize: 1,
            afterRead: cancellation.Cancel);
        var content = new TrackingContent(stream, declaredLength: null);
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(Partial(0, 2, 3, content)));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reader.ReadAsync(0, new byte[3], cancellation.Token).AsTask());
        Assert.Null(await reader.GetLengthAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Empty_destination_is_a_noop_but_pre_cancellation_wins()
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(Partial(0, 0, 1, [1])));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        Assert.Equal(0, await reader.ReadAsync(0, Memory<byte>.Empty, CancellationToken.None));
        Assert.Empty(handler.Requests);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reader.ReadAsync(0, Memory<byte>.Empty, cancelled.Token).AsTask());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Borrowed_client_remains_usable_after_success_and_failure()
    {
        var responses = new Queue<HttpResponseMessage>([
            Partial(0, 0, 1, [1]),
            Response(404),
            Response(200, content: new ByteArrayContent([9])),
        ]);
        using var client = new HttpClient(new RecordingHandler((_, _) =>
            Task.FromResult(responses.Dequeue())));
        var reader = new HttpRangeReader(client, Uri);
        Assert.Equal(1, await reader.ReadAsync(0, new byte[1], CancellationToken.None));
        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(0, new byte[1], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
        using var response = await client.GetAsync(Uri);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([9], await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Negative_offset_is_rejected_without_request()
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => reader.ReadAsync(-1, new byte[1], CancellationToken.None).AsTask());
        Assert.Equal("offset", exception.ParamName);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Offset_length_overflow_is_a_permanent_transport_failure()
    {
        using var client = new HttpClient(new RecordingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var reader = new HttpRangeReader(client, Uri);

        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(long.MaxValue, new byte[2], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(199, false)]
    [InlineData(200, false)]
    [InlineData(301, false)]
    [InlineData(400, false)]
    [InlineData(404, false)]
    [InlineData(408, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(599, true)]
    public async Task Non_206_statuses_are_classified_without_reading_content(
        int status,
        bool transient)
    {
        var content = new ThrowingContent();
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(Response(status, content: content)));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(0, new byte[1], CancellationToken.None).AsTask());
        Assert.Equal(transient, exception.IsTransient);
        Assert.False(content.WasRead);
        Assert.True(content.IsDisposed);
    }

    [Theory]
    [InlineData("bytes 1-3/10")]
    [InlineData("bytes 0-3/3")]
    [InlineData("bytes 0-3/2")]
    [InlineData("bytes */10")]
    [InlineData("items 0-2/3")]
    [InlineData("bytes 0-/10")]
    [InlineData("bytes -2/10")]
    [InlineData("bytes 0-2/-1")]
    [InlineData("bytes 0-2/not-a-number")]
    [InlineData("bytes 0-2/10, bytes 0-2/10")]
    public async Task Invalid_content_range_is_permanent_and_does_not_pin(string value)
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(PartialWithHeader(value, [1, 2, 3])));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(0, new byte[3], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
        Assert.Null(await reader.GetLengthAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Missing_content_range_is_permanent()
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent([1]),
            }));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(0, new byte[1], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
        Assert.Null(await reader.GetLengthAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Content_range_first_mismatch_is_permanent()
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(PartialWithHeader("bytes 1-1/2", [1])));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(0, new byte[2], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
        Assert.Null(await reader.GetLengthAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Content_range_last_at_or_beyond_total_is_permanent()
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(PartialWithHeader("bytes 0-2/2", [1, 2, 3])));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(0, new byte[3], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
        Assert.Null(await reader.GetLengthAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Content_range_last_beyond_requested_end_is_rejected_before_body_read()
    {
        var content = new ThrowingContent();
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(PartialWithHeader("bytes 0-3/10", content)));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(0, new byte[3], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
        Assert.False(content.WasRead);
    }

    [Fact]
    public async Task Short_206_is_valid_only_at_resource_end()
    {
        var eofHandler = new RecordingHandler((_, _) =>
            Task.FromResult(Partial(950, 999, 1000, new byte[50])));
        using var eofClient = new HttpClient(eofHandler);
        var eofReader = new HttpRangeReader(eofClient, Uri);
        Assert.Equal(50, await eofReader.ReadAsync(950, new byte[100], CancellationToken.None));
        Assert.Equal(1000, await eofReader.GetLengthAsync(CancellationToken.None));

        var shortHandler = new RecordingHandler((_, _) =>
            Task.FromResult(Partial(0, 49, 1000, new byte[50])));
        using var shortClient = new HttpClient(shortHandler);
        var shortReader = new HttpRangeReader(shortClient, Uri);
        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => shortReader.ReadAsync(0, new byte[100], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
        Assert.Null(await shortReader.GetLengthAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Body_shorter_than_declared_range_is_rejected()
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(Partial(0, 2, 3, new byte[2])));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(0, new byte[3], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
        Assert.Null(await reader.GetLengthAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Body_longer_than_declared_range_is_rejected()
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(Partial(0, 1, 4, new byte[3])));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(0, new byte[2], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
        Assert.Null(await reader.GetLengthAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("br")]
    [InlineData("deflate")]
    public async Task Non_identity_content_encoding_is_rejected(string encoding)
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(Partial(0, 0, 1, [1], encoding)));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(0, new byte[1], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
        Assert.Null(await reader.GetLengthAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Identity_content_encoding_is_allowed()
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(Partial(0, 0, 1, [42], "identity")));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);
        var destination = new byte[1];

        Assert.Equal(1, await reader.ReadAsync(0, destination, CancellationToken.None));
        Assert.Equal(42, destination[0]);
    }

    [Fact]
    public async Task Valid_416_at_or_after_end_returns_zero_and_pins_length()
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(Response(416, "bytes */10")));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        Assert.Equal(0, await reader.ReadAsync(10, new byte[1], CancellationToken.None));
        Assert.Equal(10, await reader.GetLengthAsync(CancellationToken.None));

        var beyondHandler = new RecordingHandler((_, _) =>
            Task.FromResult(Response(416, "bytes */10")));
        using var beyondClient = new HttpClient(beyondHandler);
        var beyondReader = new HttpRangeReader(beyondClient, Uri);
        Assert.Equal(0, await beyondReader.ReadAsync(11, new byte[1], CancellationToken.None));
        Assert.Equal(10, await beyondReader.GetLengthAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Range416_inside_resource_is_permanent_and_does_not_pin()
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(Response(416, "bytes */10")));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(9, new byte[1], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
        Assert.Null(await reader.GetLengthAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Range416_malformed_or_mismatched_length_is_permanent()
    {
        using var malformedClient = new HttpClient(new RecordingHandler((_, _) =>
            Task.FromResult(Response(416, "bytes 0-0/10"))));
        var malformedReader = new HttpRangeReader(malformedClient, Uri);
        var malformed = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => malformedReader.ReadAsync(10, new byte[1], CancellationToken.None).AsTask());
        Assert.False(malformed.IsTransient);
        Assert.Null(await malformedReader.GetLengthAsync(CancellationToken.None));

        var responses = new Queue<HttpResponseMessage>([
            Partial(0, 0, 10, [1]),
            Response(416, "bytes */11"),
        ]);
        using var mismatchClient = new HttpClient(new RecordingHandler((_, _) =>
            Task.FromResult(responses.Dequeue())));
        var mismatchReader = new HttpRangeReader(mismatchClient, Uri);
        await mismatchReader.ReadAsync(0, new byte[1], CancellationToken.None);
        var mismatch = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => mismatchReader.ReadAsync(10, new byte[1], CancellationToken.None).AsTask());
        Assert.False(mismatch.IsTransient);
        Assert.Equal(10, await mismatchReader.GetLengthAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Invalid_response_does_not_pin_then_valid_response_can_pin()
    {
        var responses = new Queue<HttpResponseMessage>([
            Partial(0, 0, 10, [1]),
            Partial(0, 0, 11, [2]),
        ]);
        // The first request asks for one byte, so both responses are valid
        // individually; the second total demonstrates the first successful
        // response pins the value and rejects a later change.
        var handler = new RecordingHandler((_, _) => Task.FromResult(responses.Dequeue()));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);
        Assert.Equal(1, await reader.ReadAsync(0, new byte[1], CancellationToken.None));
        Assert.Equal(10, await reader.GetLengthAsync(CancellationToken.None));
        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(0, new byte[1], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
    }

    [Fact]
    public async Task Failed_206_does_not_pin_and_following_valid_206_can_pin()
    {
        var responses = new Queue<HttpResponseMessage>([
            Partial(0, 2, 3, new byte[2]),
            Partial(0, 0, 3, [7]),
        ]);
        var handler = new RecordingHandler((_, _) => Task.FromResult(responses.Dequeue()));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        var failed = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(0, new byte[3], CancellationToken.None).AsTask());
        Assert.False(failed.IsTransient);
        Assert.Null(await reader.GetLengthAsync(CancellationToken.None));
        Assert.Equal(1, await reader.ReadAsync(0, new byte[1], CancellationToken.None));
        Assert.Equal(3, await reader.GetLengthAsync(CancellationToken.None));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Concurrent_first_responses_with_different_lengths_have_one_loser()
    {
        var entered = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var handler = new RecordingHandler(async (request, _) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                entered.TrySetResult(null);
            }

            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var first = request.Headers.Range!.Ranges.Single().From!.Value;
            var total = first == 0 ? 10 : 11;
            return Partial(first, first, total, [1]);
        });
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);
        var first = new byte[1];
        var second = new byte[1];

        var results = await Task.WhenAll(
            reader.ReadAsync(0, first, CancellationToken.None).AsTask()
                .ContinueWith(static task => (task.IsCompletedSuccessfully, task.Exception)),
            reader.ReadAsync(1, second, CancellationToken.None).AsTask()
                .ContinueWith(static task => (task.IsCompletedSuccessfully, task.Exception)));

        Assert.Equal(1, results.Count(static result => result.IsCompletedSuccessfully));
        Assert.Equal(1, results.Count(static result => result.Exception?.InnerException is PmTilesTransportException));
        var failed = Assert.Single(results, static result => !result.IsCompletedSuccessfully);
        var aggregate = Assert.IsType<AggregateException>(failed.Exception);
        var transport = Assert.IsType<PmTilesTransportException>(aggregate.InnerException);
        Assert.Contains("length", transport.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(await reader.GetLengthAsync(CancellationToken.None));
    }

    [Fact]
    public async Task HttpRequestException_and_IOException_from_send_are_transient()
    {
        foreach (var error in new Exception[] { new HttpRequestException("send"), new IOException("send") })
        {
            using var client = new HttpClient(new RecordingHandler((_, _) => Task.FromException<HttpResponseMessage>(error)));
            var reader = new HttpRangeReader(client, Uri);
            var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
                () => reader.ReadAsync(0, new byte[1], CancellationToken.None).AsTask());
            Assert.True(exception.IsTransient);
            Assert.Same(error, exception.InnerException);
        }
    }

    [Fact]
    public async Task HttpRequestException_and_IOException_from_body_are_transient()
    {
        foreach (var error in new Exception[] { new HttpRequestException("body"), new IOException("body") })
        {
            var stream = new TrackingStream(error);
            var content = new TrackingContent(stream, declaredLength: null);
            var handler = new RecordingHandler((_, _) =>
                Task.FromResult(Partial(0, 0, 1, content)));
            using var client = new HttpClient(handler);
            var reader = new HttpRangeReader(client, Uri);
            var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
                () => reader.ReadAsync(0, new byte[1], CancellationToken.None).AsTask());
            Assert.True(exception.IsTransient);
            Assert.Same(error, exception.InnerException);
            Assert.True(content.IsDisposed);
            Assert.True(stream.IsDisposed);
        }
    }

    [Fact]
    public async Task Timeout_cancellation_is_wrapped_but_caller_cancellation_propagates()
    {
        using var timeoutClient = new HttpClient(new RecordingHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new OperationCanceledException("timeout"))));
        var timeoutReader = new HttpRangeReader(timeoutClient, Uri);
        var timeout = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => timeoutReader.ReadAsync(0, new byte[1], CancellationToken.None).AsTask());
        Assert.True(timeout.IsTransient);

        using var caller = new CancellationTokenSource();
        caller.Cancel();
        using var callerClient = new HttpClient(new RecordingHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new IOException("race"))));
        var callerReader = new HttpRangeReader(callerClient, Uri);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => callerReader.ReadAsync(0, new byte[1], caller.Token).AsTask());
    }

    [Fact]
    public async Task Caller_cancellation_wins_transport_exception_race_at_send_and_body()
    {
        using var sendCancellation = new CancellationTokenSource();
        var sendHandler = new RecordingHandler((_, _) =>
        {
            sendCancellation.Cancel();
            return Task.FromException<HttpResponseMessage>(new IOException("send race"));
        });
        using var sendClient = new HttpClient(sendHandler);
        var sendReader = new HttpRangeReader(sendClient, Uri);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sendReader.ReadAsync(0, new byte[1], sendCancellation.Token).AsTask());

        using var bodyCancellation = new CancellationTokenSource();
        var bodyContent = new TrackingContent(
            new TrackingStream(new IOException("body race"), bodyCancellation.Cancel),
            declaredLength: null);
        var bodyHandler = new RecordingHandler((_, _) =>
            Task.FromResult(Partial(0, 0, 1, bodyContent)));
        using var bodyClient = new HttpClient(bodyHandler);
        var bodyReader = new HttpRangeReader(bodyClient, Uri);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => bodyReader.ReadAsync(0, new byte[1], bodyCancellation.Token).AsTask());
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task Body_timeout_is_wrapped_and_body_caller_cancellation_propagates()
    {
        var timeoutContent = new TrackingContent(new TrackingStream(new OperationCanceledException("body timeout")), null);
        using var timeoutClient = new HttpClient(new RecordingHandler((_, _) =>
            Task.FromResult(Partial(0, 0, 1, timeoutContent))));
        var timeoutReader = new HttpRangeReader(timeoutClient, Uri);
        var timeout = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => timeoutReader.ReadAsync(0, new byte[1], CancellationToken.None).AsTask());
        Assert.True(timeout.IsTransient);

        using var caller = new CancellationTokenSource();
        var cancelContent = new TrackingContent(new TrackingStream(caller.Token), null);
        using var callerClient = new HttpClient(new RecordingHandler((_, _) =>
            Task.FromResult(Partial(0, 0, 1, cancelContent))));
        var callerReader = new HttpRangeReader(callerClient, Uri);
        var pending = callerReader.ReadAsync(0, new byte[1], caller.Token).AsTask();
        await Task.Delay(20);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task Response_and_content_are_disposed_on_success_and_failure()
    {
        var successStream = new TrackingStream([1]);
        var successContent = new TrackingContent(successStream, null);
        var successResponse = Partial(0, 0, 1, successContent);
        var successHandler = new RecordingHandler((_, _) => Task.FromResult(successResponse));
        using var successClient = new HttpClient(successHandler);
        var successReader = new HttpRangeReader(successClient, Uri);
        await successReader.ReadAsync(0, new byte[1], CancellationToken.None);
        Assert.True(successContent.IsDisposed);
        Assert.True(successStream.IsDisposed);

        var failureContent = new ThrowingContent();
        var failureResponse = Response(404, content: failureContent);
        var failureHandler = new RecordingHandler((_, _) => Task.FromResult(failureResponse));
        using var failureClient = new HttpClient(failureHandler);
        var failureReader = new HttpRangeReader(failureClient, Uri);
        await Assert.ThrowsAsync<PmTilesTransportException>(
            () => failureReader.ReadAsync(0, new byte[1], CancellationToken.None).AsTask());
        Assert.True(failureContent.IsDisposed);
    }

    [Fact]
    public async Task Early_status_does_not_read_poison_content_ResponseHeadersRead_contract()
    {
        var content = new ThrowingContent();
        var handler = new RecordingHandler((_, _) => Task.FromResult(Response(404, content: content)));
        using var client = new HttpClient(handler);
        var reader = new HttpRangeReader(client, Uri);

        var exception = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => reader.ReadAsync(0, new byte[1], CancellationToken.None).AsTask());
        Assert.False(exception.IsTransient);
        Assert.False(content.WasRead);
    }

    [Fact]
    public void Reader_does_not_implement_disposable()
    {
        Assert.DoesNotContain(typeof(IDisposable), typeof(HttpRangeReader).GetInterfaces());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PmTilesTileSource_maps_typed_transport_failures(bool transient)
    {
        var archive = TinyArchive.Create();
        var reader = new FaultReader(archive, new PmTilesTransportException("tile", transient));
        await using var source = await PmTilesTileSource.OpenAsync(reader, "http", CancellationToken.None);

        var result = await source.FetchAsync(new TileId(0, 0, 0), CancellationToken.None);

        if (transient)
        {
            var failure = Assert.IsType<MvtFetchResult.TransientFailure>(result);
            Assert.IsType<PmTilesTransportException>(failure.Failure.Exception);
        }
        else
        {
            var failure = Assert.IsType<MvtFetchResult.PermanentFailure>(result);
            Assert.IsType<PmTilesTransportException>(failure.Failure.Exception);
        }
    }

    [Fact]
    public async Task Http_transport_failure_reaches_fetch_as_transient_failure()
    {
        var archive = TinyArchive.Create();
        var handler = new RecordingHandler((request, _) =>
        {
            var range = request.Headers.Range!.Ranges.Single();
            if (range.From == 0)
            {
                return Task.FromResult(Partial(0, archive.LongLength - 1, archive.LongLength, archive));
            }

            return Task.FromException<HttpResponseMessage>(new HttpRequestException("tile send"));
        });
        using var client = new HttpClient(handler);
        var httpReader = new HttpRangeReader(client, new Uri("https://tiles.example.test/archive"));
        await using var source = await PmTilesTileSource.OpenAsync(httpReader, "http", CancellationToken.None);

        var result = await source.FetchAsync(new TileId(0, 0, 0), CancellationToken.None);

        var failure = Assert.IsType<MvtFetchResult.TransientFailure>(result);
        var transport = Assert.IsType<PmTilesTransportException>(failure.Failure.Exception);
        Assert.IsType<HttpRequestException>(transport.InnerException);
    }

    [Fact]
    public async Task PmTilesTileSource_preserves_existing_io_transient_mapping()
    {
        var reader = new FaultReader(TinyArchive.Create(), new IOException("legacy"));
        await using var source = await PmTilesTileSource.OpenAsync(reader, "io", CancellationToken.None);

        var result = await source.FetchAsync(new TileId(0, 0, 0), CancellationToken.None);

        var failure = Assert.IsType<MvtFetchResult.TransientFailure>(result);
        Assert.IsType<IOException>(failure.Failure.Exception);
    }

    [Fact]
    public async Task PmTilesTileSource_open_transport_failure_is_thrown()
    {
        var exception = new PmTilesTransportException("open", isTransient: true);
        var reader = new FaultReader(TinyArchive.Create(), exception, failOffset: 0);

        var thrown = await Assert.ThrowsAsync<PmTilesTransportException>(
            () => PmTilesTileSource.OpenAsync(reader, "open", CancellationToken.None).AsTask());
        Assert.Same(exception, thrown);
    }

    private static HttpResponseMessage Partial(
        long first,
        long last,
        long total,
        byte[] body,
        string? contentEncoding = null) =>
        Partial(first, last, total, new ByteArrayContent(body), contentEncoding);

    private static HttpResponseMessage Partial(
        long first,
        long last,
        long total,
        HttpContent content,
        string? contentEncoding = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = content,
        };
        response.Content.Headers.TryAddWithoutValidation("Content-Range", $"bytes {first}-{last}/{total}");
        if (contentEncoding is not null)
        {
            response.Content.Headers.TryAddWithoutValidation("Content-Encoding", contentEncoding);
        }

        return response;
    }

    private static HttpResponseMessage PartialWithHeader(string value, byte[] body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(body),
        };
        response.Content.Headers.TryAddWithoutValidation("Content-Range", value);
        return response;
    }

    private static HttpResponseMessage PartialWithHeader(string value, HttpContent content)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = content,
        };
        response.Content.Headers.TryAddWithoutValidation("Content-Range", value);
        return response;
    }

    private static HttpResponseMessage Response(
        int status,
        string? contentRange = null,
        HttpContent? content = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = content ?? new ByteArrayContent([]),
        };
        if (contentRange is not null)
        {
            response.Content.Headers.TryAddWithoutValidation("Content-Range", contentRange);
        }

        return response;
    }
}

internal sealed class RecordingHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    : HttpMessageHandler
{
    private readonly ConcurrentQueue<RequestSnapshot> _requests = new();

    internal IReadOnlyCollection<RequestSnapshot> Requests => _requests.ToArray();

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        _requests.Enqueue(new RequestSnapshot(
            request.RequestUri!,
            request.Headers.Range?.ToString(),
            string.Join(",", request.Headers.AcceptEncoding.Select(static value => value.Value))));
        return responder(request, cancellationToken);
    }
}

internal sealed record RequestSnapshot(Uri Uri, string? Range, string AcceptEncoding);

internal sealed class TrackingContent : HttpContent
{
    private readonly Stream _stream;

    internal TrackingContent(Stream stream, long? declaredLength)
    {
        _stream = stream;
        if (declaredLength is { } length)
        {
            Headers.ContentLength = length;
        }
    }

    internal bool IsDisposed { get; private set; }

    protected override Task<Stream> CreateContentReadStreamAsync() =>
        Task.FromResult(_stream);

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        _stream.CopyToAsync(stream);

    protected override bool TryComputeLength(out long length)
    {
        if (Headers.ContentLength is { } declared)
        {
            length = declared;
            return true;
        }

        length = 0;
        return false;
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

internal sealed class ThrowingContent : HttpContent
{
    internal bool WasRead { get; private set; }
    internal bool IsDisposed { get; private set; }

    protected override Task<Stream> CreateContentReadStreamAsync()
    {
        WasRead = true;
        throw new IOException("The response body must not be read.");
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        WasRead = true;
        throw new IOException("The response body must not be read.");
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    protected override void Dispose(bool disposing)
    {
        IsDisposed = true;
        base.Dispose(disposing);
    }
}

internal sealed class TrackingStream : Stream
{
    private readonly byte[]? _data;
    private readonly Exception? _error;
    private readonly CancellationToken? _waitToken;
    private readonly Action? _afterRead;
    private int _position;

    internal TrackingStream(byte[] data, int chunkSize = int.MaxValue)
        : this(data, chunkSize, afterRead: null)
    {
    }

    internal TrackingStream(byte[] data, int chunkSize, Action? afterRead)
    {
        _data = data;
        ChunkSize = chunkSize;
        _afterRead = afterRead;
    }

    internal TrackingStream(Exception error)
        : this(error, beforeError: null)
    {
    }

    internal TrackingStream(Exception error, Action? beforeError)
    {
        _error = error;
        BeforeError = beforeError;
        ChunkSize = int.MaxValue;
    }

    internal TrackingStream(CancellationToken waitToken)
    {
        _waitToken = waitToken;
        ChunkSize = int.MaxValue;
    }

    internal int ChunkSize { get; }
    private Action? BeforeError { get; }
    internal bool IsDisposed { get; private set; }
    internal int ReadCount { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _data?.Length ?? 0;
    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ReadCount++;
        cancellationToken.ThrowIfCancellationRequested();
        if (_error is not null)
        {
            BeforeError?.Invoke();
            throw _error;
        }

        if (_waitToken is { } waitToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, waitToken);
            return 0;
        }

        var data = _data!;
        var count = Math.Min(Math.Min(buffer.Length, ChunkSize), data.Length - _position);
        if (count <= 0)
        {
            return 0;
        }

        data.AsMemory(_position, count).CopyTo(buffer);
        _position += count;
        _afterRead?.Invoke();
        return count;
    }

    protected override void Dispose(bool disposing)
    {
        IsDisposed = true;
        base.Dispose(disposing);
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal sealed class FaultReader(
    byte[] archive,
    Exception failure,
    long failOffset = TinyArchive.TileOffset) : IRandomAccessReader
{
    public ValueTask<long?> GetLengthAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<long?>(archive.LongLength);
    }

    public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (offset >= failOffset)
        {
            throw failure;
        }

        var count = Math.Min(destination.Length, archive.Length - (int)offset);
        archive.AsMemory((int)offset, count).CopyTo(destination);
        return ValueTask.FromResult(count);
    }
}

internal static class TinyArchive
{
    internal const int TileOffset = PmTilesHeader.SerializedLength + 5;

    internal static byte[] Create()
    {
        var archive = new byte[TileOffset + 1];
        "PMTiles"u8.CopyTo(archive);
        archive[7] = 3;
        Write(8, PmTilesHeader.SerializedLength);
        Write(16, 5);
        Write(24, TileOffset);
        Write(32, 0);
        Write(40, TileOffset);
        Write(48, 0);
        Write(56, TileOffset);
        Write(64, 1);
        Write(72, 1);
        Write(80, 1);
        Write(88, 1);
        archive[96] = 1;
        archive[97] = (byte)PmTilesCompression.None;
        archive[98] = (byte)PmTilesCompression.None;
        archive[99] = (byte)PmTilesTileType.Mvt;
        archive[100] = 0;
        archive[101] = 0;
        // Root directory: count=1, tile id delta=0, run=1, length=1, offset+1=1.
        new byte[] { 1, 0, 1, 1, 1 }.CopyTo(archive, PmTilesHeader.SerializedLength);
        archive[TileOffset] = 42;
        return archive;

        void Write(int offset, long value) =>
            BinaryPrimitives.WriteUInt64LittleEndian(archive.AsSpan(offset), (ulong)value);
    }
}
