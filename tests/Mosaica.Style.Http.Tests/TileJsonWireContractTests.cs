using System.Text;
using Mosaica.Core;
using Mosaica.Style.Http;

namespace Mosaica.Style.Http.Tests;

public sealed class TileJsonWireContractTests
{
    [Theory]
    [InlineData("{/*comment*/\"tiles\":[]}")]
    [InlineData("{\"tiles\":[],}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"tiles\":")]
    public async Task JsonSyntax_IsStrict(string json) => await AssertInvalid(Encoding.UTF8.GetBytes(json));

    [Fact]
    public async Task Utf8_IsStrict()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"tiles\":[\"").Concat([byte.MaxValue]).Concat(Encoding.UTF8.GetBytes("\"]}")).ToArray();
        await AssertInvalid(bytes);
    }

    [Fact]
    public async Task DeclaredAndStreamedByteLimits_HaveExactBoundary()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"tiles\":[]}");
        await using (var exact = Loader(bytes, new TileJsonLoaderOptions(maxResponseBytes: bytes.Length)))
            Assert.NotNull(await exact.LoadAsync(Request()));
        await using (var declaredOver = Loader(bytes, new TileJsonLoaderOptions(maxResponseBytes: bytes.Length - 1)))
            await Assert.ThrowsAsync<InvalidDataException>(() => declaredOver.LoadAsync(Request()).AsTask());
        await using (var streamedOver = Loader(bytes, new TileJsonLoaderOptions(maxResponseBytes: bytes.Length - 1), contentLength: null))
            await Assert.ThrowsAsync<InvalidDataException>(() => streamedOver.LoadAsync(Request()).AsTask());
    }

    [Fact]
    public async Task DepthAndUtf16StringLimits_HaveExactBoundary()
    {
        var nested = Encoding.UTF8.GetBytes("{\"unknown\":{\"nested\":{\"value\":1}}}");
        await using (var tooDeep = Loader(nested, new TileJsonLoaderOptions(maxDepth: 2)))
            await Assert.ThrowsAsync<InvalidDataException>(() => tooDeep.LoadAsync(Request()).AsTask());
        await using (var enoughDepth = Loader(nested, new TileJsonLoaderOptions(maxDepth: 4)))
            Assert.NotNull(await enoughDepth.LoadAsync(Request()));

        await using (var exact = Loader(Encoding.UTF8.GetBytes("{\"tiles\":[\"1234567890\"]}"),
            new TileJsonLoaderOptions(maxStringLength: 10)))
            Assert.NotNull(await exact.LoadAsync(Request()));
        await using (var over = Loader(Encoding.UTF8.GetBytes("{\"tiles\":[\"12345678901\"]}"),
            new TileJsonLoaderOptions(maxStringLength: 10)))
            await Assert.ThrowsAsync<InvalidDataException>(() => over.LoadAsync(Request()).AsTask());
    }

    [Theory]
    [InlineData("{\"tiles\":[]}", null, null)]
    [InlineData("{\"tiles\":[],\"minzoom\":0,\"maxzoom\":30}", 0, 30)]
    [InlineData("{\"tiles\":[],\"minzoom\":30,\"maxzoom\":30}", 30, 30)]
    public async Task Zoom_ValidBoundaries(string json, int? min, int? max)
    {
        await using var loader = Json(json);
        var document = await loader.LoadAsync(Request());
        Assert.Equal(min, document.MinZoom);
        Assert.Equal(max, document.MaxZoom);
    }

    [Theory]
    [InlineData("{\"tiles\":[],\"minzoom\":-1}")]
    [InlineData("{\"tiles\":[],\"maxzoom\":31}")]
    [InlineData("{\"tiles\":[],\"minzoom\":1.5}")]
    [InlineData("{\"tiles\":[],\"minzoom\":\"1\"}")]
    [InlineData("{\"tiles\":[],\"minzoom\":null}")]
    [InlineData("{\"tiles\":[],\"minzoom\":2,\"maxzoom\":1}")]
    public async Task Zoom_InvalidKindsRangesAndOrder(string json) => await AssertInvalid(Encoding.UTF8.GetBytes(json));

    [Theory]
    [InlineData("{\"tiles\":[],\"bounds\":[-180,-90,180,90]}", true)]
    [InlineData("{\"tiles\":[],\"bounds\":[1,2,3]}", false)]
    [InlineData("{\"tiles\":[],\"bounds\":[1,\"2\",3,4]}", false)]
    [InlineData("{\"tiles\":[],\"bounds\":[1,1e400,3,4]}", false)]
    [InlineData("{\"tiles\":[],\"bounds\":[-181,-1,1,1]}", false)]
    [InlineData("{\"tiles\":[],\"bounds\":[-1,10,1,-10]}", false)]
    public async Task Bounds_ValidateArityKindFiniteRangeAndOrder(string json, bool valid)
    {
        await using var loader = Json(json);
        if (valid) Assert.NotNull((await loader.LoadAsync(Request())).Bounds);
        else await Assert.ThrowsAsync<InvalidDataException>(() => loader.LoadAsync(Request()).AsTask());
    }

    [Theory]
    [InlineData("{\"tiles\":[]}", true)]
    [InlineData("{\"tiles\":[],\"scheme\":\"xyz\"}", true)]
    [InlineData("{\"tiles\":[],\"scheme\":\"XYZ\"}", false)]
    [InlineData("{\"tiles\":[],\"scheme\":\"tms\"}", false)]
    [InlineData("{\"tiles\":[],\"scheme\":null}", false)]
    [InlineData("{\"tiles\":[],\"scheme\":1}", false)]
    public async Task Scheme_IsAbsentOrExactXyz(string json, bool valid)
    {
        await using var loader = Json(json);
        if (valid) Assert.Equal("xyz", (await loader.LoadAsync(Request())).Scheme);
        else await Assert.ThrowsAsync<InvalidDataException>(() => loader.LoadAsync(Request()).AsTask());
    }

    [Theory]
    [InlineData("{\"tiles\":[]}", true)]
    [InlineData("{\"tiles\":[],\"attribution\":null}", true)]
    [InlineData("{\"tiles\":[],\"attribution\":\"Raw\"}", true)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"attributionProfileId\":\"openstreetmap\"}}", true)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"isAttributionNotRequired\":false}}", true)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"isAttributionNotRequired\":true}}", true)]
    [InlineData("{\"tiles\":[],\"attribution\":\"\"}", false)]
    [InlineData("{\"tiles\":[],\"attribution\":\" Raw\"}", false)]
    [InlineData("{\"tiles\":[],\"attribution\":1}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":null}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"attributionProfileId\":null}}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"attributionProfileId\":\"\"}}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"attributionProfileId\":\" openstreetmap\"}}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"attributionProfileId\":\"openstreetmap \"}}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"attributionProfileId\":1}}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"attributionProfileId\":\"OpenStreetMap\"}}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"isAttributionNotRequired\":null}}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"isAttributionNotRequired\":\"false\"}}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"isAttributionNotRequired\":0}}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"attributionProfileId\":\"openstreetmap\",\"attributionProfileId\":\"openstreetmap\"}}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"unknown\":true}}", false)]
    [InlineData("{\"tiles\":[],\"attribution\":\"Raw\",\"mosaica\":{\"isAttributionNotRequired\":true}}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"attributionProfileId\":\"openstreetmap\",\"isAttributionNotRequired\":true}}", false)]
    [InlineData("{\"tiles\":[],\"mosaica\":{\"isAttributionNotRequired\":false,\"isAttributionNotRequired\":false}}", false)]
    public async Task CreditWire_MatchesTrustedSchema(string json, bool valid)
    {
        await using var loader = Json(json);
        if (valid) Assert.NotNull(await loader.LoadAsync(Request()));
        else await Assert.ThrowsAsync<InvalidDataException>(() => loader.LoadAsync(Request()).AsTask());
    }

    [Fact]
    public async Task CreditWire_RawAndProfileArePreservedLosslesslyInDocument()
    {
        const string raw = "© Example — exact raw markup";
        await using var loader = Json(
            "{\"tiles\":[],\"attribution\":\"" + raw +
            "\",\"mosaica\":{\"attributionProfileId\":\"openstreetmap\",\"isAttributionNotRequired\":false}}");

        var document = await loader.LoadAsync(Request());

        Assert.Equal(raw, document.Attribution);
        Assert.Equal("openstreetmap", document.AttributionProfileId);
        Assert.False(document.IsAttributionNotRequired);
    }

    [Theory]
    [InlineData("{\"tiles\":{}}")]
    [InlineData("{\"tiles\":[1]}")]
    [InlineData("{\"tiles\":[\"\"]}")]
    [InlineData("{\"tiles\":[\" edge\"]}")]
    public async Task Tiles_RejectInvalidKindsAndStrings(string json) => await AssertInvalid(Encoding.UTF8.GetBytes(json));

    [Fact]
    public async Task UnknownTopLevel_IsBoundedSkippedAndCannotAffectCredit()
    {
        await using var loader = Json("{\"tiles\":[],\"unknown\":{\"attribution\":\"spoof\",\"mosaica\":{\"isAttributionNotRequired\":true}}}");
        var document = await loader.LoadAsync(Request());
        Assert.Null(document.Attribution);
        Assert.Null(document.AttributionProfileId);
        Assert.False(document.IsAttributionNotRequired);
    }

    private static async Task AssertInvalid(byte[] bytes)
    {
        await using var loader = Loader(bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => loader.LoadAsync(Request()).AsTask());
    }

    private static TileJsonLoader Json(string json) => Loader(Encoding.UTF8.GetBytes(json));

    private static TileJsonLoader Loader(
        byte[] bytes,
        TileJsonLoaderOptions? options = null,
        long? contentLength = long.MinValue)
    {
        var transport = new TestTransport((uri, _) =>
        {
            var stream = new MemoryStream(bytes);
            var declared = contentLength == long.MinValue ? bytes.Length : contentLength;
            return ValueTask.FromResult(new TileJsonTransportResponse(200, uri, null, null, declared, stream));
        });
        return new TileJsonLoader(transport, options);
    }

    private static Uri Request() => new("https://example.test/tilejson.json");

    private sealed class TestTransport(
        Func<Uri, CancellationToken, ValueTask<TileJsonTransportResponse>> send) : ITileJsonTransport
    {
        public ValueTask<TileJsonTransportResponse> SendAsync(Uri requestUri, CancellationToken cancellationToken) =>
            send(requestUri, cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
