using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Xml.Linq;
using Mosaica.Hosting.Skia;

namespace Mosaica.Hosting.Skia.Tests;

public sealed class PublicApiAllowlistTests
{
    [Fact]
    public void HostingFriendAssembliesIncludeOnlyTheApprovedInternalConsumers()
    {
        var friends = typeof(MapSession).Assembly
            .GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(attribute => attribute.AssemblyName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[] { "Mosaica.Hosting.Skia.Tests", "Mosaica.UI.Avalonia" },
            friends);
    }

    [Fact]
    public void E2HostingSurfaceAddsOnlyTheAtomicHeadlessContract()
    {
        var actual = typeof(MapSession).Assembly
            .GetExportedTypes()
            .Where(static type => type.Namespace == "Mosaica.Hosting.Skia")
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[]
            {
                typeof(HeadlessAttributionOutput),
                typeof(HeadlessAttributionTextOptions),
                typeof(HeadlessFrameReadiness),
                typeof(HeadlessMapRenderer),
                typeof(HeadlessRenderOptions),
                typeof(HeadlessRenderResult),
                typeof(MapFrame),
                typeof(MapFrameInvalidatedEventArgs),
                typeof(MapSession),
            }.OrderBy(static type => type.FullName, StringComparer.Ordinal),
            actual);
    }

    [Fact]
    public void E2PublicContractHasExactEnumsConstructorsMembersAndNoPlatformTypes()
    {
        Assert.Equal(new[] { "None", "BurnIntoImage", "AdjacentManifest" },
            Enum.GetNames<HeadlessAttributionOutput>());
        Assert.Equal(new[] { 0, 1, 2 }, Enum.GetValues<HeadlessAttributionOutput>().Select(static value => (int)value));
        Assert.True(typeof(HeadlessAttributionOutput).IsDefined(typeof(FlagsAttribute), false));
        Assert.Equal(new[] { "FirstMatchingFrame", "CompleteVisibleTiles" },
            Enum.GetNames<HeadlessFrameReadiness>());
        Assert.Equal(new[] { 0, 1 }, Enum.GetValues<HeadlessFrameReadiness>().Select(static value => (int)value));

        Assert.True(typeof(HeadlessAttributionTextOptions).IsSealed);
        Assert.True(typeof(HeadlessRenderOptions).IsSealed);
        Assert.True(typeof(HeadlessRenderResult).IsSealed);
        Assert.True(typeof(HeadlessMapRenderer).IsSealed);
        Assert.Single(typeof(HeadlessAttributionTextOptions).GetConstructors());
        Assert.Single(typeof(HeadlessRenderOptions).GetConstructors());
        Assert.Empty(typeof(HeadlessRenderResult).GetConstructors());
        Assert.Single(typeof(HeadlessMapRenderer).GetConstructors());
        Assert.True(typeof(IAsyncDisposable).IsAssignableFrom(typeof(HeadlessMapRenderer)));

        AssertPublicProperties<HeadlessAttributionTextOptions>("FontSize", "OpenTypeFontBytes");
        AssertPublicProperties<HeadlessRenderOptions>(
            "AttributionOutput", "Readiness", "TextOptions", "Timeout");
        AssertPublicProperties<HeadlessRenderResult>(
            "AdjacentManifest", "Attribution", "Height", "ImageBytes", "IsComplete", "MediaType", "Revision", "Width");
        Assert.Equal(new[] { "DisposeAsync", "RenderAsync" }, typeof(HeadlessMapRenderer)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(static method => method.Name).Order(StringComparer.Ordinal));

        var render = typeof(HeadlessMapRenderer).GetMethod(nameof(HeadlessMapRenderer.RenderAsync))!;
        Assert.Equal(typeof(ValueTask<HeadlessRenderResult>), render.ReturnType);
        Assert.Equal(new[] { typeof(Mosaica.Control.MapSnapshot), typeof(HeadlessRenderOptions), typeof(CancellationToken) },
            render.GetParameters().Select(static parameter => parameter.ParameterType));
        Assert.DoesNotContain(typeof(MapSession).Assembly.GetExportedTypes()
                .SelectMany(static type => type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)),
            static member => member.ToString()!.Contains("SkiaSharp", StringComparison.Ordinal)
                             || member.ToString()!.Contains("Avalonia", StringComparison.Ordinal));
    }

    [Fact]
    public void E2PublicContractNullabilityAndConstructorSignaturesAreExact()
    {
        var nullability = new NullabilityInfoContext();
        var textConstructor = Assert.Single(typeof(HeadlessAttributionTextOptions).GetConstructors());
        Assert.Equal(new[] { typeof(ReadOnlyMemory<byte>), typeof(float) },
            textConstructor.GetParameters().Select(static parameter => parameter.ParameterType));
        var optionsConstructor = Assert.Single(typeof(HeadlessRenderOptions).GetConstructors());
        Assert.Equal(new[]
        {
            typeof(HeadlessAttributionOutput), typeof(HeadlessFrameReadiness), typeof(TimeSpan),
            typeof(HeadlessAttributionTextOptions),
        }, optionsConstructor.GetParameters().Select(static parameter => parameter.ParameterType));
        Assert.Equal(NullabilityState.Nullable,
            nullability.Create(optionsConstructor.GetParameters()[3]).ReadState);
        Assert.True(optionsConstructor.GetParameters()[3].HasDefaultValue);
        Assert.Null(optionsConstructor.GetParameters()[3].DefaultValue);

        var render = typeof(HeadlessMapRenderer).GetMethod(nameof(HeadlessMapRenderer.RenderAsync))!;
        Assert.All(render.GetParameters().Take(2), parameter =>
            Assert.Equal(NullabilityState.NotNull, nullability.Create(parameter).ReadState));
        Assert.Equal(NullabilityState.NotNull,
            nullability.Create(render.ReturnParameter).GenericTypeArguments[0].ReadState);
        Assert.Equal(NullabilityState.Nullable,
            nullability.Create(typeof(HeadlessRenderResult).GetProperty(nameof(HeadlessRenderResult.AdjacentManifest))!).ReadState);
        Assert.Equal(NullabilityState.NotNull,
            nullability.Create(typeof(HeadlessRenderResult).GetProperty(nameof(HeadlessRenderResult.Attribution))!).ReadState);
    }

    [Fact]
    public void E1ProjectGraphAddsControlOnlyInTheHostingDirection()
    {
        var root = FindRepositoryRoot();
        static string[] References(string path) => XDocument.Load(path)
            .Descendants("ProjectReference")
            .Select(static element => Path.GetFileNameWithoutExtension((string)element.Attribute("Include")!))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[] { "Mosaica.Control", "Mosaica.Core", "Mosaica.Rendering", "Mosaica.Rendering.Skia", "Mosaica.Style" },
            References(Path.Combine(root, "src", "Mosaica.Hosting.Skia", "Mosaica.Hosting.Skia.csproj")));
        Assert.DoesNotContain("Mosaica.Hosting.Skia",
            References(Path.Combine(root, "src", "Mosaica.Control", "Mosaica.Control.csproj")));
    }

    [Fact]
    public void InvalidationPayloadContainsOnlyGenerationAndSubmissionRevision()
    {
        var properties = typeof(MapFrameInvalidatedEventArgs)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(static property => property.Name)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(new[] { "Generation", "SubmissionRevision" }, properties);
    }

    [Fact]
    public void ScopeManifestLeavesExistingWorldXyUserArtifactUntouched()
    {
        const string worldXyRelativePath = "src/Mosaica.Core/WorldXY.cs";
        const string expectedHash =
            "8f1b5cc5cef40c79fd71e32ac576fdc3aaee9d30229291f39a8a8bff4b445c75";
        var root = FindRepositoryRoot();
        var manifest = new[]
        {
            "src/Mosaica.Hosting.Skia/MapSession.cs",
            "tests/Mosaica.Hosting.Skia.Tests/PerformanceProtocolTests.cs",
        };

        Assert.DoesNotContain(worldXyRelativePath, manifest, StringComparer.Ordinal);
        var hash = Convert.ToHexString(SHA256.HashData(
                File.ReadAllBytes(Path.Combine(root, worldXyRelativePath))))
            .ToLowerInvariant();
        Assert.Equal(expectedHash, hash);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mosaica.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Mosaica repository root was not found.");
    }

    private static void AssertPublicProperties<T>(params string[] expected) =>
        Assert.Equal(expected.Order(StringComparer.Ordinal), typeof(T)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(static property => property.Name).Order(StringComparer.Ordinal));
}
