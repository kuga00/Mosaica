using System.Text;
using Mosaica.Style.Http;

namespace Mosaica.Style.Http.Tests;

public sealed class TileJsonContentIdentityTests
{
    [Fact]
    public async Task Identity_IsReproducibleAndEveryMaterialElementContributes()
    {
        var nonce = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var baseline = await Load("https://example.test/final", "etag", "{\"tiles\":[]}", nonce, 40);
        Assert.Equal(baseline, await Load("https://example.test/final", "etag", "{\"tiles\":[]}", nonce, 40));
        Assert.NotEqual(baseline, await Load("https://example.test/other", "etag", "{\"tiles\":[]}", nonce, 40));
        Assert.NotEqual(baseline, await Load("https://example.test/final", "etag-2", "{\"tiles\":[]}", nonce, 40));
        Assert.NotEqual(baseline, await Load("https://example.test/final", "etag", "{\"tiles\":[\"https://x/{z}/{x}/{y}\"]}", nonce, 40));
        Assert.NotEqual(baseline, await Load("https://example.test/final", "etag", "{\"tiles\":[]}", Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), 40));
        Assert.NotEqual(baseline, await Load("https://example.test/final", "etag", "{\"tiles\":[]}", nonce, 41));
    }

    [Fact]
    public async Task MaxValueSequence_IsConsumedOnceThenAdmissionFailsWithoutTransportCall()
    {
        var calls = 0;
        var transport = new TestTransport((uri, _) =>
        {
            calls++;
            return ValueTask.FromResult(Response(uri, "etag", "{\"tiles\":[]}"));
        });
        var loader = new TileJsonLoader(transport, instanceNonce: Guid.NewGuid(), initialSequence: ulong.MaxValue - 1);
        Assert.NotNull(await loader.LoadAsync(new Uri("https://example.test/request")));
        Assert.Equal(1, calls);
        Assert.Throws<InvalidOperationException>(() => loader.LoadAsync(new Uri("https://example.test/request")));
        Assert.Equal(1, calls);
        await loader.DisposeAsync();
    }

    private static async Task<string> Load(
        string finalUri,
        string validator,
        string body,
        Guid nonce,
        ulong initialSequence)
    {
        var transport = new TestTransport((_, _) => ValueTask.FromResult(
            Response(new Uri(finalUri), validator, body)));
        await using var loader = new TileJsonLoader(
            transport,
            instanceNonce: nonce,
            initialSequence: initialSequence);
        return (await loader.LoadAsync(new Uri("https://example.test/request"))).ContentIdentity;
    }

    private static TileJsonTransportResponse Response(Uri uri, string validator, string body)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return new TileJsonTransportResponse(200, uri, null, validator, stream.Length, stream);
    }

    private sealed class TestTransport(
        Func<Uri, CancellationToken, ValueTask<TileJsonTransportResponse>> send) : ITileJsonTransport
    {
        public ValueTask<TileJsonTransportResponse> SendAsync(Uri requestUri, CancellationToken cancellationToken) =>
            send(requestUri, cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
