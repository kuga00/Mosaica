using System.Collections;
using System.Reflection;
using System.Text;

namespace Mosaica.Style.Tests;

public sealed class StyleDocumentContextTests
{
    [Fact]
    public void A1_SourceReferencesPreserveUrlTilesAndCombination()
    {
        var urlOnly = StyleCompiler.Compile(
            StyleTestData.StyleWithSourceFields(",\"url\":\"map://url\""))
            .Sources[0].Reference;
        var tilesOnly = StyleCompiler.Compile(StyleTestData.Minimal).Sources[0].Reference;
        var both = StyleCompiler.Compile(
            StyleTestData.StyleWithSourceFields(
                ",\"url\":\"map://url\",\"tiles\":[\"one/{z}\",\"two/{z}\"]"))
            .Sources[0].Reference;

        Assert.Equal("map://url", urlOnly.SingleReference);
        Assert.Empty(urlOnly.TileTemplates);
        Assert.Null(tilesOnly.SingleReference);
        Assert.Equal(["https://example.test/{z}/{x}/{y}.pbf"], tilesOnly.TileTemplates);
        Assert.Equal("map://url", both.SingleReference);
        Assert.Equal(["one/{z}", "two/{z}"], both.TileTemplates);
        AssertReadOnly(both.TileTemplates);
    }

    [Fact]
    public void A2_TileTemplatesPreserveDocumentOrder()
    {
        var reference = StyleCompiler.Compile(
            StyleTestData.StyleWithSourceFields(
                ",\"tiles\":[\"first\",\"second\",\"third\"]"))
            .Sources[0].Reference;

        Assert.Equal(["first", "second", "third"], reference.TileTemplates);
    }

    [Fact]
    public void A3_BindingRequestRetainsSourceIdReferenceAndBase()
    {
        var baseLocation = new StyleBaseLocation("base://style.json");
        var context = Load(StyleTestData.Minimal, baseLocation);

        var request = context.CreateBindingRequest("source");

        Assert.Equal("source", request.SourceId);
        Assert.Same(context.Style.Sources[0].Reference, request.Reference);
        Assert.Same(baseLocation, request.Base);
    }

    [Fact]
    public void A4_LoadDiagnosticsMatchCompileInOrderAndFields()
    {
        var json = """
            {
              "version":8,
              "glyphs":42,
              "sources":{
                "bad":{"type":"raster","url":"x"},
                "empty":{"type":"vector"},
                "ok":{"type":"vector","url":"x"}
              },
              "layers":[
                {"id":"bad","type":"fill","source":"bad","source-layer":"x"},
                {"id":"missing","type":"fill","source":"missing","source-layer":"x"},
                {"id":"ok","type":"fill","source":"ok","source-layer":"x"}
              ]
            }
            """;
        var expected = StyleCompiler.Compile(json).Diagnostics;
        var actual = Load(json).Style.Diagnostics;

        Assert.Equal(expected.Count, actual.Count);
        for (var index = 0; index < expected.Count; index++)
        {
            Assert.Equal(expected[index].Code, actual[index].Code);
            Assert.Equal(expected[index].JsonPath, actual[index].JsonPath);
            Assert.Equal(expected[index].Message, actual[index].Message);
            Assert.Equal(expected[index].Scope, actual[index].Scope);
            Assert.Equal(expected[index].Disposition, actual[index].Disposition);
        }
    }

    [Fact]
    public void A6_CreateBindingRequestRejectsMissingUsableSources()
    {
        var valid = Load(StyleTestData.Minimal);
        Assert.Throws<ArgumentException>(() => valid.CreateBindingRequest("missing"));
        Assert.Throws<ArgumentException>(() => Load(
            """{"version":8,"sources":{"bad":{"type":"raster","url":"x"}},"layers":[]}""")
            .CreateBindingRequest("bad"));
        Assert.Throws<ArgumentException>(() => valid.CreateBindingRequest(" "));
        Assert.Throws<ArgumentException>(() => Load(
            """{"version":8,"sources":{"empty":{"type":"vector"}},"layers":[]}""")
            .CreateBindingRequest("empty"));
        Assert.Throws<ArgumentNullException>(() => valid.CreateBindingRequest(null!));
    }

    [Fact]
    public void A7_CompileWithoutBaseRemainsAvailable()
    {
        var style = StyleCompiler.Compile(StyleTestData.Minimal);

        Assert.Single(style.Sources);
        Assert.Single(style.Layers);
    }

    [Fact]
    public void A8_PublicShapeMatchesTheApprovedContextAndDescriptorContract()
    {
        var load = typeof(StyleDocumentContext)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method => method.Name == nameof(StyleDocumentContext.Load));
        Assert.True(load.IsStatic);
        Assert.Equal(typeof(StyleDocumentContext), load.ReturnType);
        Assert.Equal(
            [typeof(ReadOnlySpan<byte>), typeof(StyleBaseLocation)],
            load.GetParameters().Select(parameter => parameter.ParameterType));

        var create = typeof(StyleDocumentContext)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Single(method => method.Name == nameof(StyleDocumentContext.CreateBindingRequest));
        Assert.False(create.IsStatic);
        Assert.Equal(typeof(SourceBindingRequest), create.ReturnType);

        var propertyContracts = new[]
        {
            (typeof(SourceReferenceDescriptor), nameof(SourceReferenceDescriptor.SingleReference), typeof(string), NullabilityState.Nullable),
            (typeof(SourceReferenceDescriptor), nameof(SourceReferenceDescriptor.TileTemplates), typeof(IReadOnlyList<string>), NullabilityState.NotNull),
            (typeof(StyleBaseLocation), nameof(StyleBaseLocation.Value), typeof(string), NullabilityState.NotNull),
            (typeof(StyleSourceDeclaration), nameof(StyleSourceDeclaration.Reference), typeof(SourceReferenceDescriptor), NullabilityState.NotNull),
            (typeof(StyleDocumentContext), nameof(StyleDocumentContext.Style), typeof(CompiledStyle), NullabilityState.NotNull),
            (typeof(StyleDocumentContext), nameof(StyleDocumentContext.Base), typeof(StyleBaseLocation), NullabilityState.NotNull),
            (typeof(SourceBindingRequest), nameof(SourceBindingRequest.SourceId), typeof(string), NullabilityState.NotNull),
            (typeof(SourceBindingRequest), nameof(SourceBindingRequest.Reference), typeof(SourceReferenceDescriptor), NullabilityState.NotNull),
            (typeof(SourceBindingRequest), nameof(SourceBindingRequest.Base), typeof(StyleBaseLocation), NullabilityState.NotNull),
        };
        var nullability = new NullabilityInfoContext();
        foreach (var (type, name, propertyType, state) in propertyContracts)
        {
            var property = type.GetProperty(
                name,
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

            Assert.NotNull(property);
            Assert.Equal(propertyType, property!.PropertyType);
            Assert.NotNull(property.GetMethod);
            Assert.True(property.GetMethod!.IsPublic);
            Assert.Null(property.SetMethod);
            Assert.Equal(state, nullability.Create(property).ReadState);
        }

        var tileTemplates = typeof(SourceReferenceDescriptor).GetProperty(
            nameof(SourceReferenceDescriptor.TileTemplates))!;
        Assert.Equal(
            NullabilityState.NotNull,
            nullability.Create(tileTemplates).GenericTypeArguments[0].ReadState);

        Assert.Single(typeof(StyleBaseLocation).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(SourceReferenceDescriptor).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(StyleDocumentContext).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(SourceBindingRequest).GetConstructors(BindingFlags.Public | BindingFlags.Instance));

        Assert.Equal(NullabilityState.NotNull, nullability.Create(load.ReturnParameter).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(create.ReturnParameter).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(load.GetParameters()[1]).WriteState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(create.GetParameters()[0]).WriteState);
        var baseCtor = typeof(StyleBaseLocation).GetConstructors(BindingFlags.Public | BindingFlags.Instance).Single();
        Assert.Equal(NullabilityState.NotNull, nullability.Create(baseCtor.GetParameters()[0]).WriteState);
    }

    [Fact]
    public void A9_BaseLocationEnforcesNullContractAndPreservesEmptyValue()
    {
        Assert.Throws<ArgumentNullException>(() => new StyleBaseLocation(null!));

        var empty = new StyleBaseLocation(string.Empty);
        Assert.Equal(string.Empty, empty.Value);
        Assert.Equal("base", new StyleBaseLocation("base").Value);
        Assert.Throws<ArgumentNullException>(() => StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(StyleTestData.Minimal), null!));

        var context = StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(StyleTestData.Minimal), empty);
        Assert.Same(empty, context.Base);
        Assert.Equal(string.Empty, context.Base.Value);
    }

    [Fact]
    public void A10_SourceLookupIsOrdinalCaseSensitive()
    {
        var json = """
            {
              "version":8,
              "sources":{"Source":{"type":"vector","url":"x"}},
              "layers":[]
            }
            """;
        var context = Load(json);

        Assert.Equal("Source", context.CreateBindingRequest("Source").SourceId);
        Assert.Throws<ArgumentException>(() => context.CreateBindingRequest("source"));
    }

    private static StyleDocumentContext Load(string json, StyleBaseLocation? baseLocation = null) =>
        StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(json),
            baseLocation ?? new StyleBaseLocation("base"));

    private static void AssertReadOnly<T>(IReadOnlyList<T> values)
    {
        var list = Assert.IsAssignableFrom<IList>(values);
        Assert.True(list.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => list.Add(default(T)));
    }
}

[CollectionDefinition("StyleRevisionExclusive", DisableParallelization = true)]
public sealed class StyleRevisionExclusiveCollection
{
}

[Collection("StyleRevisionExclusive")]
public sealed class StyleDocumentContextRevisionTests
{
    [Fact]
    public void A5_LoadCompilesExactlyOncePerCall()
    {
        var bytes = Encoding.UTF8.GetBytes(StyleTestData.Minimal);
        var baseLocation = new StyleBaseLocation("base");

        var first = StyleDocumentContext.Load(bytes, baseLocation).Style.Revision;
        var second = StyleDocumentContext.Load(bytes, baseLocation).Style.Revision;

        Assert.Equal(first + 1, second);
    }
}
