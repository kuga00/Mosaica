using System.Reflection;
using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Rendering.Tests;

public sealed class DependencyBoundaryTests
{
    [Fact]
    public void RenderingAssemblyDoesNotReferenceSkia()
    {
        var assembly = typeof(ScreenProjector).Assembly;

        Assert.DoesNotContain(
            assembly.GetReferencedAssemblies(),
            reference => string.Equals(reference.Name, "SkiaSharp", StringComparison.Ordinal));
    }

    [Fact]
    public void RenderingPublicSurfaceDoesNotExposeSkiaTypes()
    {
        var exported = typeof(ScreenProjector).Assembly.GetExportedTypes();
        var skiaTypes = exported
            .SelectMany(type => type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .SelectMany(member => member switch
            {
                MethodInfo method => new[] { method.ReturnType }
                    .Concat(method.GetParameters().Select(parameter => parameter.ParameterType)),
                PropertyInfo property => new[] { property.PropertyType },
                FieldInfo field => new[] { field.FieldType },
                _ => Array.Empty<Type>(),
            })
            .Where(type => type.FullName?.StartsWith("SkiaSharp.", StringComparison.Ordinal) == true)
            .ToArray();

        Assert.Empty(skiaTypes);
    }

    [Fact]
    public void GlyphAssetManagerImplementationRemainsInternal()
    {
        var exportedNames = typeof(ScreenProjector).Assembly.GetExportedTypes().Select(type => type.Name).ToArray();
        Assert.DoesNotContain("GlyphAssetManager", exportedNames);
        Assert.DoesNotContain("GlyphPbfDecoder", exportedNames);
        Assert.DoesNotContain("GlyphRange", exportedNames);
    }

    [Fact]
    public void CoreAndStyleDoNotReferenceRendering()
    {
        Assert.DoesNotContain(
            typeof(Mosaica.Core.TileId).Assembly.GetReferencedAssemblies(),
            reference => string.Equals(reference.Name, "Mosaica.Rendering", StringComparison.Ordinal));
        Assert.DoesNotContain(
            typeof(Mosaica.Style.CompiledStyle).Assembly.GetReferencedAssemblies(),
            reference => string.Equals(reference.Name, "Mosaica.Rendering", StringComparison.Ordinal));
    }

    [Fact]
    public void RenderInputPointCannotBeExternallyDerived()
    {
        var constructor = typeof(RenderInputPoint).GetConstructors(
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Single();

        Assert.True(constructor.IsFamilyAndAssembly);
    }

    [Fact]
    public void ScreenProjectorContractRetainsViewport()
    {
        var property = typeof(IScreenProjector).GetProperty(nameof(IScreenProjector.Viewport));

        Assert.NotNull(property);
        Assert.Equal(typeof(Mosaica.Core.ViewportSnapshot), property!.PropertyType);
    }

    [Fact]
    public void PreparedTileKeyEqualityTracksOnlyItsDeclaredComponents()
    {
        var tile = new Mosaica.Core.TileId(2, 1, 2);
        var key = new PreparedTileKey("s", tile, new TileContentRevision(1), 7, RenderBackendKind.Skia);

        Assert.Equal(key, new PreparedTileKey("s", tile, new TileContentRevision(1), 7, RenderBackendKind.Skia));
        Assert.NotEqual(key, key with { SourceId = "other" });
        Assert.NotEqual(key, key with { Tile = new Mosaica.Core.TileId(2, 1, 3) });
        Assert.NotEqual(key, key with { ContentRevision = new TileContentRevision(2) });
        Assert.NotEqual(key, key with { StyleRevision = 8 });
    }
}
