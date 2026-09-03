using System.Reflection;
using Mosaica.Core.Sources;
using Mosaica.Style.Http;

namespace Mosaica.Style.Http.Tests;

public sealed class C3PublicSurfaceTests
{
    [Fact]
    public void TileJsonDocument_PublicSurfaceIsExact()
    {
        var type = typeof(TileJsonDocument);
        Assert.True(type.IsSealed);
        Assert.False(type.IsAbstract);
        Assert.Empty(type.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(type.GetFields(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static));
        Assert.Empty(type.GetEvents(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static));
        Assert.Equal(0, type.GetMethods(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static)
            .Count(method => !method.IsSpecialName));
        var expected = new Dictionary<string, Type>(StringComparer.Ordinal)
        {
            ["Attribution"] = typeof(string),
            ["AttributionProfileId"] = typeof(string),
            ["Bounds"] = typeof(GeoBounds?),
            ["ContentIdentity"] = typeof(string),
            ["FinalUri"] = typeof(Uri),
            ["IsAttributionNotRequired"] = typeof(bool),
            ["MaxZoom"] = typeof(int?),
            ["MinZoom"] = typeof(int?),
            ["RequestUri"] = typeof(Uri),
            ["Scheme"] = typeof(string),
            ["Tiles"] = typeof(IReadOnlyList<string>),
        };
        var properties = type.GetProperties(
            BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static);
        Assert.Equal(expected.Keys.Order(), properties.Select(property => property.Name).Order());
        Assert.All(properties, property =>
        {
            Assert.Equal(expected[property.Name], property.PropertyType);
            Assert.NotNull(property.GetMethod);
            Assert.False(property.GetMethod!.IsStatic);
            Assert.Null(property.SetMethod);
        });
        var nullability = new NullabilityInfoContext();
        Assert.Equal(NullabilityState.Nullable, nullability.Create(type.GetProperty("Attribution")!).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(type.GetProperty("AttributionProfileId")!).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(type.GetProperty("ContentIdentity")!).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(type.GetProperty("Tiles")!).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(type.GetProperty("RequestUri")!).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(type.GetProperty("FinalUri")!).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(type.GetProperty("Scheme")!).ReadState);
    }

    [Fact]
    public void TileJsonLoader_PublicSurfaceIsExact()
    {
        var type = typeof(TileJsonLoader);
        Assert.True(type.IsSealed);
        Assert.False(type.IsAbstract);
        Assert.Equal([typeof(IAsyncDisposable)], type.GetInterfaces());
        Assert.Empty(type.GetFields(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static));
        Assert.Empty(type.GetProperties(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static));
        Assert.Empty(type.GetEvents(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static));
        var constructor = Assert.Single(type.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        var option = Assert.Single(constructor.GetParameters());
        Assert.Equal("options", option.Name);
        Assert.Equal(typeof(TileJsonLoaderOptions), option.ParameterType);
        Assert.True(option.IsOptional);
        Assert.Null(option.DefaultValue);

        var methods = type.GetMethods(
                BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static)
            .Where(method => !method.IsSpecialName).OrderBy(method => method.Name).ToArray();
        Assert.Equal(["DisposeAsync", "LoadAsync"], methods.Select(method => method.Name));
        Assert.Equal(typeof(ValueTask), methods[0].ReturnType);
        var load = methods[1];
        Assert.Equal(typeof(ValueTask<TileJsonDocument>), load.ReturnType);
        Assert.Equal(["requestUri", "cancellationToken"], load.GetParameters().Select(parameter => parameter.Name));
        Assert.Equal([typeof(Uri), typeof(CancellationToken)], load.GetParameters().Select(parameter => parameter.ParameterType));
        Assert.False(load.GetParameters()[0].IsOptional);
        Assert.True(load.GetParameters()[1].IsOptional);
        Assert.Null(load.GetParameters()[1].DefaultValue);

        var nullability = new NullabilityInfoContext();
        Assert.Equal(NullabilityState.Nullable, nullability.Create(option).WriteState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(load.GetParameters()[0]).ReadState);
        Assert.Equal(NullabilityState.NotNull,
            nullability.Create(load.ReturnParameter).GenericTypeArguments[0].ReadState);
    }

    [Fact]
    public void TileJsonLoaderOptions_PublicSurfaceAndBoundsAreExact()
    {
        var type = typeof(TileJsonLoaderOptions);
        Assert.True(type.IsSealed);
        Assert.False(type.IsAbstract);
        var constructor = Assert.Single(type.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Equal(
            ["maxResponseBytes", "maxDepth", "maxStringLength", "maxRedirects", "requestTimeout"],
            constructor.GetParameters().Select(parameter => parameter.Name));
        Assert.Equal(
            [typeof(int), typeof(int), typeof(int), typeof(int), typeof(TimeSpan?)],
            constructor.GetParameters().Select(parameter => parameter.ParameterType));
        Assert.All(constructor.GetParameters(), parameter => Assert.True(parameter.IsOptional));
        Assert.Equal([1_048_576, 32, 262_144, 5, null], constructor.GetParameters().Select(parameter => parameter.DefaultValue));
        var constructorNullability = new NullabilityInfoContext();
        Assert.All(constructor.GetParameters().Take(4), parameter =>
            Assert.Equal(NullabilityState.NotNull, constructorNullability.Create(parameter).ReadState));
        Assert.Equal(
            NullabilityState.Nullable,
            constructorNullability.Create(constructor.GetParameters()[4]).ReadState);

        var fields = type.GetFields(
            BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static);
        Assert.Equal(
            ["DefaultMaxDepth", "DefaultMaxRedirects", "DefaultMaxResponseBytes", "DefaultMaxStringLength"],
            fields.Select(field => field.Name).Order());
        Assert.All(fields, field => Assert.True(field.IsLiteral && field.IsInitOnly is false));
        Assert.All(fields, field => Assert.Equal(typeof(int), field.FieldType));
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(
            ["Default", "DefaultRequestTimeout", "MaxDepth", "MaxRedirects", "MaxResponseBytes", "MaxStringLength", "RequestTimeout"],
            properties.Select(property => property.Name).Order());
        Assert.All(properties, property => Assert.Null(property.SetMethod));
        Assert.Equal(typeof(TileJsonLoaderOptions), type.GetProperty("Default")!.PropertyType);
        Assert.Equal(typeof(TimeSpan), type.GetProperty("DefaultRequestTimeout")!.PropertyType);
        Assert.True(type.GetProperty("Default")!.GetMethod!.IsStatic);
        Assert.True(type.GetProperty("DefaultRequestTimeout")!.GetMethod!.IsStatic);
        Assert.All(properties.Where(property => property.Name is not ("Default" or "DefaultRequestTimeout")), property =>
        {
            Assert.False(property.GetMethod!.IsStatic);
            Assert.Equal(property.Name == "RequestTimeout" ? typeof(TimeSpan) : typeof(int), property.PropertyType);
        });
        Assert.Empty(type.GetEvents(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static));
        Assert.Equal(0, type.GetMethods(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static)
            .Count(method => !method.IsSpecialName));

        AssertAoor("maxResponseBytes", () => new TileJsonLoaderOptions(maxResponseBytes: 0));
        AssertAoor("maxResponseBytes", () => new TileJsonLoaderOptions(maxResponseBytes: 16_777_217));
        AssertAoor("maxDepth", () => new TileJsonLoaderOptions(maxDepth: 0));
        AssertAoor("maxDepth", () => new TileJsonLoaderOptions(maxDepth: 129));
        AssertAoor("maxStringLength", () => new TileJsonLoaderOptions(maxStringLength: 0));
        AssertAoor("maxStringLength", () => new TileJsonLoaderOptions(maxStringLength: 1_048_577));
        AssertAoor("maxRedirects", () => new TileJsonLoaderOptions(maxRedirects: -1));
        AssertAoor("maxRedirects", () => new TileJsonLoaderOptions(maxRedirects: 21));
        AssertAoor("requestTimeout", () => new TileJsonLoaderOptions(requestTimeout: TimeSpan.Zero));
        AssertAoor("requestTimeout", () => new TileJsonLoaderOptions(requestTimeout: TimeSpan.FromMinutes(5) + TimeSpan.FromTicks(1)));
    }

    private static void AssertAoor(string parameterName, Action action) =>
        Assert.Equal(parameterName, Assert.Throws<ArgumentOutOfRangeException>(action).ParamName);
}
