using System.Reflection;
using Mosaica.Control.Http;
using Mosaica.Core.Http;
using Mosaica.Core.Sources;
using Mosaica.Style;
using Mosaica.Style.Http;

namespace Mosaica.Control.Http.Tests;

public sealed class TileJsonMapSourceBindingTests
{
    private const string Request = "https://example.test/source.json";

    [Fact]
    public void Create_BuildsActualSourceWithEndpointDescriptorIdentityAndCredits()
    {
        using var client = new HttpClient();
        var style = CompileSource(",\"minzoom\":3,\"bounds\":[-10,-20,30,40],\"attribution\":\"Style raw\"");
        var document = Document(
            minZoom: 1,
            maxZoom: 18,
            bounds: new GeoBounds(-50, -60, 70, 80),
            attribution: "Container raw",
            profile: "openstreetmap");

        var result = TileJsonMapSourceBinding.Create(
            client, document, style, "source", null, Array.Empty<AttributionDeclarationInput>());

        Assert.Same(result.Source, result.Binding.Source);
        Assert.Equal("source", result.Source.Descriptor.Id);
        Assert.Equal(3, result.Source.Descriptor.Pyramid.MinZoom);
        Assert.Equal(18, result.Source.Descriptor.Pyramid.MaxZoom);
        Assert.Equal(new GeoBounds(-10, -20, 30, 40), result.Source.Descriptor.Bounds);
        Assert.Equal(document.ContentIdentity, result.Binding.ResourceKey.ContentIdentity);
        Assert.Equal(AttributionResourceOriginKind.Uri, result.Binding.ResourceKey.OriginKind);
        Assert.Equal(
            [AttributionInputKind.StyleMetadata, AttributionInputKind.ContainerMetadata],
            result.Binding.Inputs.Select(input => input.InputKind).ToArray());
        Assert.Equal(new Uri("https://tiles.test/2/1/3.pbf"),
            result.Source.EndpointForTest().BuildUri(new Mosaica.Core.TileId(2, 1, 3)));
    }

    [Theory]
    [InlineData(",\"minzoom\":4", 4, 19)]
    [InlineData(",\"maxzoom\":17", 2, 17)]
    [InlineData(",\"minzoom\":4,\"maxzoom\":17", 4, 17)]
    [InlineData("", 2, 19)]
    public void Create_MergesEachZoomEndpointIndependently(string styleFields, int expectedMin, int expectedMax)
    {
        using var client = new HttpClient();
        var result = TileJsonMapSourceBinding.Create(
            client, Document(minZoom: 2, maxZoom: 19), CompileSource(styleFields), "source", null, []);
        Assert.Equal(expectedMin, result.Source.Descriptor.Pyramid.MinZoom);
        Assert.Equal(expectedMax, result.Source.Descriptor.Pyramid.MaxZoom);
    }

    [Fact]
    public void Create_RejectsInlineTilesUrlMismatchUnsupportedCardinalityAndMergedInversion()
    {
        using var client = new HttpClient();
        var inline = StyleCompiler.Compile("""
            {"version":8,"sources":{"source":{"type":"vector","url":"https://example.test/source.json","tiles":["https://inline.test/{z}/{x}/{y}"]}},"layers":[]}
            """);
        Assert.Throws<NotSupportedException>(() => TileJsonMapSourceBinding.Create(
            client, Document(), inline, "source", null, []));
        Assert.Throws<ArgumentException>(() => TileJsonMapSourceBinding.Create(
            client, Document(requestUri: new Uri("https://other.test/source.json")), CompileSource(""), "source", null, []));
        Assert.Throws<NotSupportedException>(() => TileJsonMapSourceBinding.Create(
            client, Document(tiles: []), CompileSource(""), "source", null, []));
        Assert.Throws<NotSupportedException>(() => TileJsonMapSourceBinding.Create(
            client, Document(tiles: ["https://a.test/{z}/{x}/{y}", "https://b.test/{z}/{x}/{y}"]), CompileSource(""), "source", null, []));
        Assert.Throws<ArgumentException>(() => TileJsonMapSourceBinding.Create(
            client, Document(minZoom: 10, maxZoom: 12), CompileSource(",\"maxzoom\":5"), "source", null, []));
        Assert.Throws<ArgumentException>(() => TileJsonMapSourceBinding.Create(
            client, Document(tiles: ["https://tiles.test/no-placeholders"]), CompileSource(""), "source", null, []));
        Assert.Throws<ArgumentException>(() => TileJsonMapSourceBinding.Create(
            client, Document(requestUri: new Uri("HTTPS://example.test/source.json")), CompileSource(""), "source", null, []));
    }

    [Fact]
    public void Create_BoundsAndOptionsUseExactPrecedenceAndNullDefault()
    {
        using var client = new HttpClient();
        var documentBounds = new GeoBounds(-50, -60, 70, 80);
        var explicitBounds = new GeoBounds(-10, -20, 30, 40);
        var styleExplicit = CompileSource(",\"bounds\":[-10,-20,30,40]");
        var styleDefault = CompileSource("");
        var explicitOptions = new HttpMvtTileSourceOptions(maxResponseBytes: 12345);

        var fromStyle = TileJsonMapSourceBinding.Create(
            client, Document(bounds: documentBounds), styleExplicit, "source", explicitOptions, []);
        Assert.Equal(explicitBounds, fromStyle.Source.Descriptor.Bounds);
        Assert.Same(explicitOptions, SourceOptions(fromStyle.Source));

        var fromDocument = TileJsonMapSourceBinding.Create(
            client, Document(bounds: documentBounds), styleDefault, "source", null, []);
        Assert.Equal(documentBounds, fromDocument.Source.Descriptor.Bounds);
        Assert.Same(HttpMvtTileSourceOptions.Default, SourceOptions(fromDocument.Source));

        var fromCompiler = TileJsonMapSourceBinding.Create(
            client, Document(bounds: null), styleDefault, "source", null, []);
        Assert.Equal(new GeoBounds(-180, -85.051129, 180, 85.051129), fromCompiler.Source.Descriptor.Bounds);
    }

    [Fact]
    public void Create_SnapshotsCallerAndPreservesStyleContainerCallerTrustOrder()
    {
        using var client = new HttpClient();
        var caller = new[]
        {
            new AttributionDeclarationInput(
                AttributionInputKind.Caller,
                7,
                AttributionDeclaration.NotRequired("caller")),
        };
        var result = TileJsonMapSourceBinding.Create(
            client,
            Document(attribution: "Container raw", profile: "openstreetmap"),
            CompileSource(",\"attribution\":\"Style raw\""),
            "source",
            null,
            caller);
        caller[0] = new AttributionDeclarationInput(
            AttributionInputKind.Caller, 99, AttributionDeclaration.Unknown("mutated"));

        Assert.Equal(
            [AttributionInputKind.StyleMetadata, AttributionInputKind.ContainerMetadata, AttributionInputKind.Caller],
            result.Binding.Inputs.Select(input => input.InputKind));
        Assert.Equal(
            ["Style raw", "Container raw", "© OpenStreetMap contributors"],
            result.Binding.Inputs.SelectMany(input => input.Declaration.Entries).Select(entry => entry.DisplayText));
        Assert.Equal(2, result.Binding.Inputs[1].Declaration.Entries.Count);
        Assert.Equal(7, result.Binding.Inputs[2].InputSequence);
        Assert.All(result.Binding.Inputs, input => Assert.Equal(result.Binding.ResourceKey, input.Key));
        Assert.Throws<ArgumentException>(() => TileJsonMapSourceBinding.Create(
            client, Document(), CompileSource(""), "source", null,
            [new AttributionDeclarationInput(
                AttributionInputKind.ContainerMetadata, 0, AttributionDeclaration.NotRequired("invalid"))]));
    }

    [Fact]
    public async Task BoundSourceAndSource_NeverOwnOrDisposeBorrowedHttpClient()
    {
        var handler = new DisposeTrackingHandler();
        var client = new HttpClient(handler);
        var bound = TileJsonMapSourceBinding.Create(
            client, Document(), CompileSource(""), "source", null, []);
        var source = bound.Source;

        bound = null!;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var result = await source.FetchAsync(new Mosaica.Core.TileId(0, 0, 0), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(1, handler.SendCount);
        Assert.Equal(0, handler.DisposeCount);
        client.Dispose();
        Assert.Equal(1, handler.DisposeCount);
    }

    [Fact]
    public void PublicSurface_IsExactAndGraphHasNoReverseReference()
    {
        var assembly = typeof(TileJsonBoundSource).Assembly;
        Assert.Equal(
            [typeof(TileJsonBoundSource), typeof(TileJsonMapSourceBinding)],
            assembly.GetExportedTypes().OrderBy(type => type.FullName, StringComparer.Ordinal));
        var boundType = typeof(TileJsonBoundSource);
        Assert.True(boundType.IsSealed);
        Assert.False(boundType.IsAbstract);
        Assert.Empty(boundType.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(boundType.GetFields(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static));
        Assert.Empty(boundType.GetEvents(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static));
        Assert.DoesNotContain(
            boundType.GetMethods(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static),
            method => !method.IsSpecialName);
        Assert.DoesNotContain(typeof(IDisposable), boundType.GetInterfaces());
        Assert.DoesNotContain(typeof(IAsyncDisposable), boundType.GetInterfaces());
        Assert.Equal([nameof(TileJsonBoundSource.Binding), nameof(TileJsonBoundSource.Source)],
            boundType.GetProperties(
                    BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static)
                .Select(property => property.Name).Order());
        Assert.All(
            boundType.GetProperties(
                BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static),
            property =>
            {
                Assert.False(property.GetMethod!.IsStatic);
                Assert.Null(property.SetMethod);
            });
        var factoryType = typeof(TileJsonMapSourceBinding);
        Assert.True(factoryType.IsAbstract && factoryType.IsSealed);
        Assert.Empty(factoryType.GetConstructors(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static));
        Assert.Empty(factoryType.GetFields(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static));
        Assert.Empty(factoryType.GetProperties(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static));
        Assert.Empty(factoryType.GetEvents(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static));
        var create = Assert.Single(factoryType.GetMethods(
            BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly));
        Assert.Equal(typeof(TileJsonBoundSource), create.ReturnType);
        Assert.Equal(
            [typeof(HttpClient), typeof(TileJsonDocument), typeof(CompiledStyle), typeof(string), typeof(HttpMvtTileSourceOptions), typeof(IReadOnlyList<AttributionDeclarationInput>)],
            create.GetParameters().Select(parameter => parameter.ParameterType));
        var styleHttpReferences = typeof(TileJsonDocument).Assembly.GetReferencedAssemblies().Select(name => name.Name);
        Assert.DoesNotContain("Mosaica.Control", styleHttpReferences);
        Assert.DoesNotContain("Mosaica.Control.Http", styleHttpReferences);
    }

    [Fact]
    public void PublicSurface_ParameterNamesOptionalityAndNullabilityAreExact()
    {
        var create = typeof(TileJsonMapSourceBinding).GetMethod(nameof(TileJsonMapSourceBinding.Create))!;
        var parameters = create.GetParameters();
        Assert.Equal(
            ["tileClient", "document", "style", "styleSourceId", "sourceOptions", "callerInputs"],
            parameters.Select(parameter => parameter.Name));
        Assert.All(parameters, parameter => Assert.False(parameter.IsOptional));
        var nullability = new NullabilityInfoContext();
        for (var index = 0; index < parameters.Length; index++)
        {
            Assert.Equal(
                index == 4 ? NullabilityState.Nullable : NullabilityState.NotNull,
                nullability.Create(parameters[index]).ReadState);
        }
        Assert.Equal(NullabilityState.NotNull, nullability.Create(create.ReturnParameter).ReadState);
        Assert.Equal(NullabilityState.NotNull,
            nullability.Create(typeof(TileJsonBoundSource).GetProperty(nameof(TileJsonBoundSource.Source))!).ReadState);
        Assert.Equal(NullabilityState.NotNull,
            nullability.Create(typeof(TileJsonBoundSource).GetProperty(nameof(TileJsonBoundSource.Binding))!).ReadState);
    }

    private static CompiledStyle CompileSource(string fields) => StyleCompiler.Compile(
        "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"url\":\""
        + Request + "\"" + fields + "}},\"layers\":[]}");

    private static TileJsonDocument Document(
        Uri? requestUri = null,
        IReadOnlyList<string>? tiles = null,
        int? minZoom = null,
        int? maxZoom = null,
        GeoBounds? bounds = null,
        string? attribution = null,
        string? profile = null,
        bool notRequired = false) =>
        (TileJsonDocument)typeof(TileJsonDocument)
            .GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
            .Invoke([
                requestUri ?? new Uri(Request),
                new Uri("https://cdn.test/final.json"),
                "content-identity",
                tiles ?? ["https://tiles.test/{z}/{x}/{y}.pbf"],
                minZoom,
                maxZoom,
                bounds,
                "xyz",
                attribution,
                profile,
                notRequired,
            ]);

    private static HttpMvtTileSourceOptions SourceOptions(HttpMvtTileSource source) =>
        (HttpMvtTileSourceOptions)typeof(HttpMvtTileSource)
            .GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(source)!;

    private sealed class DisposeTrackingHandler : HttpMessageHandler
    {
        private int _disposeCount;
        private int _sendCount;
        internal int DisposeCount => Volatile.Read(ref _disposeCount);
        internal int SendCount => Volatile.Read(ref _sendCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendCount);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Interlocked.Increment(ref _disposeCount);
            base.Dispose(disposing);
        }
    }
}

internal static class HttpMvtTileSourceTestExtensions
{
    internal static HttpTileEndpoint EndpointForTest(this HttpMvtTileSource source)
    {
        var field = typeof(HttpMvtTileSource).GetField("_endpoint", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (HttpTileEndpoint)field.GetValue(source)!;
    }
}
