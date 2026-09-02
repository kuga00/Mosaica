using System.Reflection;

namespace Mosaica.Style.Tests;

public sealed class StyleAssetAttributionTests
{
    [Fact]
    public void PublicContractHasExactEnumValuesMembersAndNullability()
    {
        Assert.Equal(0, (int)StyleAssetResourceKind.Glyphs);
        Assert.Equal(1, (int)StyleAssetResourceKind.Sprite);
        Assert.Equal(["Glyphs", "Sprite"], Enum.GetNames<StyleAssetResourceKind>());

        var type = typeof(StyleAssetAttributionMetadata);
        Assert.True(type.IsSealed);
        var constructor = Assert.Single(type.GetConstructors());
        Assert.Equal(
            [typeof(StyleAssetResourceKind), typeof(string), typeof(string), typeof(string), typeof(string), typeof(bool)],
            constructor.GetParameters().Select(parameter => parameter.ParameterType));
        Assert.Equal(
            ["kind", "resourceId", "contentIdentity", "attribution", "attributionProfileId", "isAttributionNotRequired"],
            constructor.GetParameters().Select(parameter => parameter.Name));
        Assert.All(constructor.GetParameters(), parameter => Assert.False(parameter.IsOptional));
        Assert.All(type.GetProperties(), property => Assert.Null(property.SetMethod));

        var nullability = new NullabilityInfoContext();
        Assert.Equal(NullabilityState.NotNull, nullability.Create(constructor.GetParameters()[1]).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(constructor.GetParameters()[2]).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(constructor.GetParameters()[3]).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(constructor.GetParameters()[4]).ReadState);

        var method = typeof(IStyleAssetAttributionProvider).GetMethod(nameof(IStyleAssetAttributionProvider.TryGetAttributionMetadata))!;
        Assert.Equal(typeof(bool), method.ReturnType);
        Assert.Equal(["kind", "resourceId", "metadata"], method.GetParameters().Select(parameter => parameter.Name));
        Assert.Equal(NullabilityState.NotNull, nullability.Create(method.GetParameters()[1]).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(method.GetParameters()[2]).ReadState);
    }

    [Fact]
    public void MetadataValidatesClosedKindTextAndIllegalNotRequiredCombinations()
    {
        var metadata = new StyleAssetAttributionMetadata(
            StyleAssetResourceKind.Glyphs,
            "opaque/{fontstack}/{range}.pbf",
            "opaque/{fontstack}/{range}.pbf",
            "raw credit",
            "openstreetmap",
            false);
        Assert.Equal(StyleAssetResourceKind.Glyphs, metadata.Kind);
        Assert.Equal("opaque/{fontstack}/{range}.pbf", metadata.ResourceId);
        Assert.Equal("raw credit", metadata.Attribution);
        Assert.Equal("openstreetmap", metadata.AttributionProfileId);

        Assert.Throws<ArgumentOutOfRangeException>(() => new StyleAssetAttributionMetadata(
            (StyleAssetResourceKind)2, "id", "identity", null, null, false));
        foreach (var invalid in new[] { "", " ", " leading", "trailing " })
        {
            Assert.Throws<ArgumentException>(() => new StyleAssetAttributionMetadata(
                StyleAssetResourceKind.Glyphs, invalid, "identity", null, null, false));
            Assert.Throws<ArgumentException>(() => new StyleAssetAttributionMetadata(
                StyleAssetResourceKind.Glyphs, "id", invalid, null, null, false));
            Assert.Throws<ArgumentException>(() => new StyleAssetAttributionMetadata(
                StyleAssetResourceKind.Glyphs, "id", "identity", invalid, null, false));
            Assert.Throws<ArgumentException>(() => new StyleAssetAttributionMetadata(
                StyleAssetResourceKind.Glyphs, "id", "identity", null, invalid, false));
        }
        Assert.Throws<ArgumentNullException>(() => new StyleAssetAttributionMetadata(
            StyleAssetResourceKind.Glyphs, null!, "identity", null, null, false));
        Assert.Throws<ArgumentNullException>(() => new StyleAssetAttributionMetadata(
            StyleAssetResourceKind.Glyphs, "id", null!, null, null, false));
        Assert.Throws<ArgumentException>(() => new StyleAssetAttributionMetadata(
            StyleAssetResourceKind.Glyphs, "id", "identity", "raw", null, true));
        Assert.Throws<ArgumentException>(() => new StyleAssetAttributionMetadata(
            StyleAssetResourceKind.Glyphs, "id", "identity", null, "openstreetmap", true));
        _ = new StyleAssetAttributionMetadata(
            StyleAssetResourceKind.Sprite, "sprite", "sprite", null, null, true);
    }
}
