using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Mosaica.Style.Http;

namespace Mosaica.Style.Http.Tests;

public sealed class DependencyBoundaryTests
{
    [Fact]
    public void A9_PublicSurfaceContainsOnlyTheApprovedResolverAndOptionsTypes()
    {
        var assembly = typeof(HttpStyleAssetResolver).Assembly;
        var exported = assembly.GetExportedTypes()
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            [
                typeof(HttpStyleAssetResolver),
                typeof(HttpStyleAssetResolverOptions),
                typeof(TileJsonDocument),
                typeof(TileJsonLoader),
                typeof(TileJsonLoaderOptions),
            ],
            exported);
    }

    [Fact]
    public void A9_ProductionReferencesOnlyCoreAndStyle()
    {
        var references = typeof(HttpStyleAssetResolver).Assembly
            .GetReferencedAssemblies()
            .Select(assembly => assembly.Name)
            .Where(static name => name is not null)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("Mosaica.Core", references);
        Assert.Contains("Mosaica.Style", references);
        Assert.DoesNotContain("Mosaica.Rendering", references);
        Assert.DoesNotContain("Mosaica.Rendering.Skia", references);
        Assert.DoesNotContain("Mosaica.UI.Avalonia", references);
        Assert.DoesNotContain("Mosaica.Core.Http", references);
        Assert.DoesNotContain("Mosaica.PmTiles", references);
    }

    [Fact]
    public void A9_OptionsBoundariesAndNullabilityAreFixed()
    {
        Assert.Equal(4 * 1024 * 1024, HttpStyleAssetResolverOptions.DefaultMaxGlyphBytes);
        Assert.Equal(4 * 1024 * 1024, HttpStyleAssetResolverOptions.DefaultMaxSpriteJsonBytes);
        Assert.Equal(16 * 1024 * 1024, HttpStyleAssetResolverOptions.DefaultMaxSpritePngBytes);
        Assert.Equal(Array.MaxLength - 1, HttpStyleAssetResolverOptions.MaxAllowedResponseBytes);
        Assert.Equal(HttpStyleAssetResolverOptions.DefaultMaxGlyphBytes, HttpStyleAssetResolverOptions.Default.MaxGlyphBytes);
        var maximum = new HttpStyleAssetResolverOptions(
            HttpStyleAssetResolverOptions.MaxAllowedResponseBytes,
            HttpStyleAssetResolverOptions.MaxAllowedResponseBytes,
            HttpStyleAssetResolverOptions.MaxAllowedResponseBytes);
        Assert.Equal(HttpStyleAssetResolverOptions.MaxAllowedResponseBytes, maximum.MaxGlyphBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => new HttpStyleAssetResolverOptions(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HttpStyleAssetResolverOptions(HttpStyleAssetResolverOptions.MaxAllowedResponseBytes + 1));

        var nullability = new NullabilityInfoContext();
        var constructor = typeof(HttpStyleAssetResolver).GetConstructors(BindingFlags.Public | BindingFlags.Instance).Single();
        Assert.Equal(NullabilityState.NotNull, nullability.Create(constructor.GetParameters()[0]).WriteState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(constructor.GetParameters()[1]).WriteState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(typeof(HttpStyleAssetResolver).GetMethod(nameof(HttpStyleAssetResolver.ResolveAsync), [typeof(GlyphAssetBindingRequest), typeof(CancellationToken)])!.ReturnParameter).GenericTypeArguments[0].ReadState);
    }

    [Fact]
    public void P2_PublicMembersNullabilityAndProjectGraphAreExact()
    {
        var resolverType = typeof(HttpStyleAssetResolver);
        Assert.True(resolverType.IsSealed);
        var resolverConstructor = Assert.Single(
            resolverType.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Equal(
            [typeof(HttpClient), typeof(HttpStyleAssetResolverOptions)],
            resolverConstructor.GetParameters().Select(static parameter => parameter.ParameterType));
        Assert.Equal(
            ["client", "options"],
            resolverConstructor.GetParameters().Select(static parameter => parameter.Name));
        Assert.False(resolverConstructor.GetParameters()[0].IsOptional);
        Assert.True(resolverConstructor.GetParameters()[1].IsOptional);
        Assert.Null(resolverConstructor.GetParameters()[1].DefaultValue);
        Assert.Empty(resolverType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly));
        Assert.Empty(resolverType.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly));
        Assert.Empty(resolverType.GetEvents(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly));

        var resolveMethods = resolverType
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(static method => !method.IsSpecialName)
            .OrderBy(static method => method.GetParameters()[0].ParameterType.FullName, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(2, resolveMethods.Length);
        Assert.All(resolveMethods, method => Assert.Equal(nameof(HttpStyleAssetResolver.ResolveAsync), method.Name));
        Assert.Equal(
            [typeof(GlyphAssetBindingRequest), typeof(SpriteAssetBindingRequest)],
            resolveMethods.Select(static method => method.GetParameters()[0].ParameterType));
        Assert.All(resolveMethods, method =>
        {
            Assert.Equal(typeof(CancellationToken), method.GetParameters()[1].ParameterType);
            Assert.Equal(typeof(ValueTask<StyleAssetResult>), method.ReturnType);
            Assert.Equal(2, method.GetParameters().Length);
            Assert.Equal("request", method.GetParameters()[0].Name);
            Assert.Equal("cancellationToken", method.GetParameters()[1].Name);
            Assert.All(method.GetParameters(), parameter =>
            {
                Assert.False(parameter.IsOptional);
                Assert.False(parameter.HasDefaultValue);
            });
        });

        var optionsType = typeof(HttpStyleAssetResolverOptions);
        Assert.True(optionsType.IsSealed);
        var optionsConstructor = Assert.Single(
            optionsType.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Equal(3, optionsConstructor.GetParameters().Length);
        Assert.Equal(
            ["maxGlyphBytes", "maxSpriteJsonBytes", "maxSpritePngBytes"],
            optionsConstructor.GetParameters().Select(static parameter => parameter.Name));
        Assert.All(optionsConstructor.GetParameters(), parameter =>
        {
            Assert.Equal(typeof(int), parameter.ParameterType);
            Assert.True(parameter.IsOptional);
            Assert.True(parameter.HasDefaultValue);
        });
        Assert.Equal(
            [4 * 1024 * 1024, 4 * 1024 * 1024, 16 * 1024 * 1024],
            optionsConstructor.GetParameters().Select(static parameter => parameter.DefaultValue));
        Assert.Equal(
            ["Default", "MaxAllowedResponseBytes", "MaxGlyphBytes", "MaxSpriteJsonBytes", "MaxSpritePngBytes"],
            optionsType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Select(static property => property.Name)
                .OrderBy(static name => name, StringComparer.Ordinal));
        Assert.Equal(
            ["DefaultMaxGlyphBytes", "DefaultMaxSpriteJsonBytes", "DefaultMaxSpritePngBytes"],
            optionsType.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Select(static field => field.Name)
                .OrderBy(static name => name, StringComparer.Ordinal));
        var optionFields = optionsType.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Assert.All(optionFields, field =>
        {
            Assert.Equal(typeof(int), field.FieldType);
            Assert.True(field.IsLiteral);
            Assert.True(field.IsStatic);
            Assert.False(field.IsInitOnly);
        });
        var optionProperties = optionsType.GetProperties(
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Assert.All(optionProperties, property =>
        {
            Assert.Equal(
                property.Name == "Default" ? optionsType : typeof(int),
                property.PropertyType);
            Assert.NotNull(property.GetMethod);
            Assert.True(property.GetMethod!.IsPublic);
            Assert.Null(property.SetMethod);
            Assert.Equal(
                property.Name is "Default" or "MaxAllowedResponseBytes",
                property.GetMethod!.IsStatic);
        });
        Assert.Empty(optionsType.GetEvents(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly));
        Assert.DoesNotContain(
            optionsType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly),
            static method => !method.IsSpecialName);

        var nullability = new NullabilityInfoContext();
        Assert.Equal(NullabilityState.NotNull, nullability.Create(resolverConstructor.GetParameters()[0]).WriteState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(resolverConstructor.GetParameters()[1]).WriteState);
        Assert.All(resolveMethods, method =>
        {
            Assert.Equal(NullabilityState.NotNull, nullability.Create(method.GetParameters()[0]).ReadState);
            Assert.Equal(
                NullabilityState.NotNull,
                nullability.Create(method.ReturnParameter).GenericTypeArguments[0].ReadState);
        });
        Assert.Equal(
            NullabilityState.NotNull,
            nullability.Create(optionsType.GetProperty(nameof(HttpStyleAssetResolverOptions.Default))!).ReadState);

        var root = FindRepositoryRoot();
        var productionProject = Path.Combine(root, "src", "Mosaica.Style.Http", "Mosaica.Style.Http.csproj");
        var references = XDocument.Load(productionProject)
            .Descendants("ProjectReference")
            .Select(element => (string?)element.Attribute("Include"))
            .Where(static include => include is not null)
            .Select(static include => include!)
            .ToArray();
        Assert.Equal(
            [@"..\Mosaica.Core\Mosaica.Core.csproj", @"..\Mosaica.Style\Mosaica.Style.csproj"],
            references);

        var productionRoot = Path.Combine(root, "src");
        foreach (var project in Directory.EnumerateFiles(productionRoot, "*.csproj", SearchOption.AllDirectories))
        {
            if (string.Equals(project, productionProject, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (project.EndsWith(
                Path.Combine("Mosaica.Control.Http", "Mosaica.Control.Http.csproj"),
                StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var reverseReferences = XDocument.Load(project)
                .Descendants("ProjectReference")
                .Select(element => (string?)element.Attribute("Include"))
                .Where(static include => include is not null);
            Assert.DoesNotContain(
                reverseReferences,
                include => include!.Contains("Mosaica.Style.Http", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Mosaica.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("Mosaica repository root was not found.");
        }

        return directory.FullName;
    }
}
