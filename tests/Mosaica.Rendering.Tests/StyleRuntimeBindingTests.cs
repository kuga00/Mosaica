using System.Reflection;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed class StyleRuntimeBindingTests
{
    [Fact]
    public void BindingSnapshotsContextResolverPaddingAndSink()
    {
        var context = Context();
        var resolver = new NoopResolver();
        var sink = new NoopSink();

        var binding = new StyleRuntimeBinding(context, resolver, 3, 4, sink);

        Assert.Same(context, binding.Context);
        Assert.Same(resolver, binding.AssetResolver);
        Assert.Equal(3, binding.GlyphPaddingX);
        Assert.Equal(4, binding.GlyphPaddingY);
        Assert.Same(sink, binding.DiagnosticSink);
    }

    [Fact]
    public void BindingValidatesNullsAndPaddingBounds()
    {
        var context = Context();
        var resolver = new NoopResolver();

        Assert.Throws<ArgumentNullException>(() => new StyleRuntimeBinding(null!, resolver));
        Assert.Throws<ArgumentNullException>(() => new StyleRuntimeBinding(context, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StyleRuntimeBinding(context, resolver, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StyleRuntimeBinding(context, resolver, 65));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StyleRuntimeBinding(context, resolver, 0, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StyleRuntimeBinding(context, resolver, 0, 65));
        _ = new StyleRuntimeBinding(context, resolver, 0, 64);
    }

    [Fact]
    public void BindingCapturesResolverProviderAndExplicitProviderHasPriority()
    {
        var context = Context();
        var resolver = new ProviderResolver();
        var explicitProvider = new Provider();

        var legacy = new StyleRuntimeBinding(context, resolver);
        var explicitBinding = new StyleRuntimeBinding(context, resolver, 1, 2, null, explicitProvider);
        var nullExplicit = new StyleRuntimeBinding(context, resolver, 1, 2, null, null);

        Assert.Same(resolver, legacy.AssetAttributionProvider);
        Assert.Same(explicitProvider, explicitBinding.AssetAttributionProvider);
        Assert.Same(resolver, nullExplicit.AssetAttributionProvider);
        Assert.Null(new StyleRuntimeBinding(context, new NoopResolver()).AssetAttributionProvider);
    }

    [Fact]
    public void BindingIsSealedGetterOnlyAndHasExactlyTheApprovedConstructors()
    {
        var type = typeof(StyleRuntimeBinding);
        Assert.True(type.IsSealed);
        var constructors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .OrderBy(constructor => constructor.GetParameters().Length)
            .ToArray();
        Assert.Equal(2, constructors.Length);
        var parameters = constructors[0].GetParameters();
        Assert.Equal(
            [typeof(StyleDocumentContext), typeof(IStyleAssetResolver), typeof(int), typeof(int), typeof(IRuntimeDiagnosticSink)],
            parameters.Select(parameter => parameter.ParameterType));
        Assert.Equal(
            ["context", "assetResolver", "glyphPaddingX", "glyphPaddingY", "diagnosticSink"],
            parameters.Select(parameter => parameter.Name));
        Assert.False(parameters[0].IsOptional);
        Assert.False(parameters[1].IsOptional);
        Assert.True(parameters[2].IsOptional);
        Assert.True(parameters[3].IsOptional);
        Assert.True(parameters[4].IsOptional);
        Assert.Equal(0, parameters[2].DefaultValue);
        Assert.Equal(0, parameters[3].DefaultValue);
        Assert.Null(parameters[4].DefaultValue);
        var extended = constructors[1].GetParameters();
        Assert.Equal(
            [typeof(StyleDocumentContext), typeof(IStyleAssetResolver), typeof(int), typeof(int), typeof(IRuntimeDiagnosticSink), typeof(IStyleAssetAttributionProvider)],
            extended.Select(parameter => parameter.ParameterType));
        Assert.Equal(
            ["context", "assetResolver", "glyphPaddingX", "glyphPaddingY", "diagnosticSink", "assetAttributionProvider"],
            extended.Select(parameter => parameter.Name));
        Assert.All(extended, parameter => Assert.False(parameter.IsOptional));
        Assert.All(
            type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
            property => Assert.Null(property.SetMethod));
        Assert.Equal(
            ["AssetAttributionProvider", "AssetResolver", "Context", "DiagnosticSink", "GlyphPaddingX", "GlyphPaddingY"],
            type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(property => property.Name).Order(StringComparer.Ordinal));

        var nullability = new NullabilityInfoContext();
        Assert.Equal(NullabilityState.NotNull, nullability.Create(parameters[0]).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(parameters[1]).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(parameters[4]).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(extended[4]).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(extended[5]).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(type.GetProperty(nameof(StyleRuntimeBinding.Context))!).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(type.GetProperty(nameof(StyleRuntimeBinding.AssetResolver))!).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(type.GetProperty(nameof(StyleRuntimeBinding.DiagnosticSink))!).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(type.GetProperty(nameof(StyleRuntimeBinding.AssetAttributionProvider))!).ReadState);
    }

    private static StyleDocumentContext Context() => StyleDocumentContext.Load(
        "{\"version\":8,\"sources\":{},\"layers\":[]}"u8,
        new StyleBaseLocation("base"));

    private class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class ProviderResolver : NoopResolver, IStyleAssetAttributionProvider
    {
        public bool TryGetAttributionMetadata(
            StyleAssetResourceKind kind,
            string resourceId,
            out StyleAssetAttributionMetadata? metadata)
        {
            metadata = null;
            return false;
        }
    }

    private sealed class Provider : IStyleAssetAttributionProvider
    {
        public bool TryGetAttributionMetadata(
            StyleAssetResourceKind kind,
            string resourceId,
            out StyleAssetAttributionMetadata? metadata)
        {
            metadata = null;
            return false;
        }
    }

    private sealed class NoopSink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event)
        {
        }
    }
}
