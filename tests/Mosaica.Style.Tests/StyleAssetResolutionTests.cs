using System.Reflection;
using System.Text;
using Mosaica.Core.Sources;

namespace Mosaica.Style.Tests;

public sealed class StyleAssetResolutionTests
{
    private const string GlyphReference = "opaque-glyph-root/{fontstack}/{range}.pbf?raw={opaque}";
    private const string SpriteReference = "opaque-sprite-root";

    [Fact]
    public void A1_GlyphBindingRetainsRawInputsAndDefensivelyCopiesFontStack()
    {
        var context = Load(AssetStyle());
        var fontStack = new List<string> { "Noto Sans", "Noto Emoji" };

        var request = context.CreateGlyphAssetBindingRequest(fontStack, " custom-range ");

        Assert.Equal(GlyphReference, request.OriginalReference);
        Assert.Same(context.Base, request.Base);
        Assert.Equal(new[] { "Noto Sans", "Noto Emoji" }, request.FontStack);
        Assert.Equal(" custom-range ", request.Range);

        var readOnly = Assert.IsAssignableFrom<IList<string>>(request.FontStack);
        Assert.True(readOnly.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => readOnly[0] = "changed");

        fontStack[0] = "changed";
        fontStack.Add("another");

        Assert.Equal(new[] { "Noto Sans", "Noto Emoji" }, request.FontStack);
    }

    [Fact]
    public void A2_SpriteBindingRetainsEveryArtifactAndRatioCombination()
    {
        var context = Load(AssetStyle());

        foreach (var artifactKind in new[] { SpriteArtifactKind.Json, SpriteArtifactKind.Png })
        {
            foreach (var pixelRatio in new[] { SpritePixelRatio.OneX, SpritePixelRatio.TwoX })
            {
                var request = context.CreateSpriteAssetBindingRequest(artifactKind, pixelRatio);

                Assert.Equal(SpriteReference, request.OriginalReference);
                Assert.Same(context.Base, request.Base);
                Assert.Equal(artifactKind, request.ArtifactKind);
                Assert.Equal(pixelRatio, request.PixelRatio);
            }
        }
    }

    [Fact]
    public void A3_MissingDescriptorsAreRejectedIndependently()
    {
        var withoutGlyphs = Load(AssetStyle(glyphs: null));
        Assert.Throws<InvalidOperationException>(() =>
            withoutGlyphs.CreateGlyphAssetBindingRequest(["Noto Sans"], "0-255"));
        Assert.NotNull(withoutGlyphs.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Json, SpritePixelRatio.OneX));

        var withoutSprite = Load(AssetStyle(sprite: null));
        Assert.Throws<InvalidOperationException>(() =>
            withoutSprite.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Json, SpritePixelRatio.OneX));
        Assert.NotNull(withoutSprite.CreateGlyphAssetBindingRequest(["Noto Sans"], "0-255"));
    }

    [Fact]
    public void A4_GlyphBindingRejectsInvalidInputsAndPreservesOpaqueRanges()
    {
        var context = Load(AssetStyle());
        var nullElement = new[] { (string)null! };

        Assert.Throws<ArgumentNullException>(() =>
            context.CreateGlyphAssetBindingRequest(null!, "0-255"));
        Assert.Throws<ArgumentException>(() =>
            context.CreateGlyphAssetBindingRequest([], "0-255"));
        Assert.Throws<ArgumentException>(() =>
            context.CreateGlyphAssetBindingRequest(nullElement, "0-255"));
        Assert.Throws<ArgumentException>(() =>
            context.CreateGlyphAssetBindingRequest(["   "], "0-255"));
        Assert.Throws<ArgumentNullException>(() =>
            context.CreateGlyphAssetBindingRequest(["Noto Sans"], null!));
        Assert.Throws<ArgumentException>(() =>
            context.CreateGlyphAssetBindingRequest(["Noto Sans"], ""));
        Assert.Throws<ArgumentException>(() =>
            context.CreateGlyphAssetBindingRequest(["Noto Sans"], "   "));

        foreach (var range in new[] { "0-255", "12288-12543", "custom-range", " custom-range " })
        {
            var request = context.CreateGlyphAssetBindingRequest(["Noto Sans"], range);
            Assert.Equal(range, request.Range);
        }
    }

    [Fact]
    public void A5_SpriteBindingAcceptsOnlyDefinedEnumValues()
    {
        var context = Load(AssetStyle());

        Assert.NotNull(context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Json, SpritePixelRatio.OneX));
        Assert.NotNull(context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Json, SpritePixelRatio.TwoX));
        Assert.NotNull(context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Png, SpritePixelRatio.OneX));
        Assert.NotNull(context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Png, SpritePixelRatio.TwoX));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            context.CreateSpriteAssetBindingRequest((SpriteArtifactKind)99, SpritePixelRatio.OneX));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Json, (SpritePixelRatio)99));
    }

    [Fact]
    public async Task A6_ResolverSignaturesKeepRequestsNonNullAndCancellationExplicit()
    {
        var methods = typeof(IStyleAssetResolver).GetMethods(BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(2, methods.Length);

        var nullability = new NullabilityInfoContext();
        foreach (var method in methods)
        {
            Assert.Equal(typeof(ValueTask<StyleAssetResult>), method.ReturnType);
            var parameters = method.GetParameters();
            Assert.Equal(2, parameters.Length);
            Assert.True(
                parameters[0].ParameterType == typeof(GlyphAssetBindingRequest)
                || parameters[0].ParameterType == typeof(SpriteAssetBindingRequest));
            Assert.Equal(NullabilityState.NotNull, nullability.Create(parameters[0]).ReadState);
            Assert.Equal(typeof(CancellationToken), parameters[1].ParameterType);
            Assert.False(parameters[1].HasDefaultValue);
            Assert.False(parameters[1].IsOptional);
        }

        var resolver = new TestResolver();
        var context = Load(AssetStyle());
        var glyphRequest = context.CreateGlyphAssetBindingRequest(["Noto Sans"], "0-255");
        var result = await resolver.ResolveAsync(glyphRequest, CancellationToken.None);

        Assert.IsType<StyleAssetResult.NotFound>(result);
    }

    [Fact]
    public void A7_ResolutionResultsFormAClosedUnionAndPreserveMemorySlices()
    {
        var backing = new byte[] { 10, 20, 30, 40, 50 };
        var slice = new ReadOnlyMemory<byte>(backing, 1, 3);
        var found = Assert.IsType<StyleAssetResult.Found>(StyleAssetResult.FromFound(slice));

        Assert.Equal(3, found.Bytes.Length);
        Assert.Equal(new byte[] { 20, 30, 40 }, found.Bytes.ToArray());
        Assert.Empty(Assert.IsType<StyleAssetResult.Found>(StyleAssetResult.FromFound(ReadOnlyMemory<byte>.Empty)).Bytes.ToArray());

        var notFound = Assert.IsType<StyleAssetResult.NotFound>(StyleAssetResult.FromNotFound());
        var reason = new FailureInfo("asset transport failed");
        var failure = Assert.IsType<StyleAssetResult.Failure>(
            StyleAssetResult.FromFailure(reason, StyleAssetRetryDisposition.Transient));

        Assert.Same(reason, failure.Reason);
        Assert.Equal(StyleAssetRetryDisposition.Transient, failure.RetryDisposition);
        Assert.NotSame(notFound, failure);
        Assert.Null(typeof(StyleAssetResult).GetProperty("Kind"));

        StyleAssetResult[] results = [found, notFound, failure];
        Assert.All(results, result => Assert.True(
            result is StyleAssetResult.Found
                or StyleAssetResult.NotFound
                or StyleAssetResult.Failure));
    }

    [Fact]
    public void A8_FailureRequiresReasonAndExplicitRetryDisposition()
    {
        Assert.Throws<ArgumentNullException>(() =>
            StyleAssetResult.FromFailure(null!, StyleAssetRetryDisposition.Terminal));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            StyleAssetResult.FromFailure(new FailureInfo("failed"), (StyleAssetRetryDisposition)99));

        var method = typeof(StyleAssetResult).GetMethod(
            nameof(StyleAssetResult.FromFailure),
            BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        Assert.False(method!.GetParameters()[1].HasDefaultValue);
        Assert.False(method.GetParameters()[1].IsOptional);

        Assert.Throws<ArgumentException>(() =>
            new FailureInfo("cancelled", new OperationCanceledException()));
        Assert.Throws<ArgumentException>(() =>
            new FailureInfo("cancelled", new TaskCanceledException()));
    }

    [Fact]
    public void A9_PublicApiHasTheSpecifiedShapeAndConstructionBoundaries()
    {
        Assert.True(typeof(GlyphAssetBindingRequest).IsSealed);
        Assert.True(typeof(SpriteAssetBindingRequest).IsSealed);
        Assert.True(typeof(IStyleAssetResolver).IsInterface);
        Assert.True(typeof(StyleAssetResult).IsAbstract);
        Assert.True(typeof(StyleAssetResult.Found).IsSealed);
        Assert.True(typeof(StyleAssetResult.NotFound).IsSealed);
        Assert.True(typeof(StyleAssetResult.Failure).IsSealed);
        Assert.Equal(0, (int)SpriteArtifactKind.Json);
        Assert.Equal(1, (int)SpriteArtifactKind.Png);
        Assert.Equal(1, (int)SpritePixelRatio.OneX);
        Assert.Equal(2, (int)SpritePixelRatio.TwoX);
        Assert.Equal(0, (int)StyleAssetRetryDisposition.Transient);
        Assert.Equal(1, (int)StyleAssetRetryDisposition.Terminal);

        var glyphFactory = typeof(StyleDocumentContext).GetMethod(
            nameof(StyleDocumentContext.CreateGlyphAssetBindingRequest),
            [typeof(IReadOnlyList<string>), typeof(string)]);
        Assert.NotNull(glyphFactory);
        Assert.False(glyphFactory!.IsStatic);
        Assert.Equal(typeof(GlyphAssetBindingRequest), glyphFactory.ReturnType);
        Assert.Equal(typeof(IReadOnlyList<string>), glyphFactory.GetParameters()[0].ParameterType);
        Assert.Equal(typeof(string), glyphFactory.GetParameters()[1].ParameterType);

        var spriteFactory = typeof(StyleDocumentContext).GetMethod(
            nameof(StyleDocumentContext.CreateSpriteAssetBindingRequest),
            [typeof(SpriteArtifactKind), typeof(SpritePixelRatio)]);
        Assert.NotNull(spriteFactory);
        Assert.False(spriteFactory!.IsStatic);
        Assert.Equal(typeof(SpriteAssetBindingRequest), spriteFactory.ReturnType);
        Assert.Equal(typeof(SpriteArtifactKind), spriteFactory.GetParameters()[0].ParameterType);
        Assert.Equal(typeof(SpritePixelRatio), spriteFactory.GetParameters()[1].ParameterType);

        var resolverMethods = typeof(IStyleAssetResolver).GetMethods();
        Assert.Equal(2, resolverMethods.Length);
        Assert.All(resolverMethods, method =>
        {
            Assert.False(method.IsStatic);
            Assert.Equal(typeof(ValueTask<StyleAssetResult>), method.ReturnType);
            Assert.DoesNotContain(
                method.GetParameters(),
                parameter => parameter.HasDefaultValue || parameter.IsOptional);
        });

        Assert.Equal(
            typeof(StyleAssetResult.Found),
            typeof(StyleAssetResult).GetMethod(nameof(StyleAssetResult.FromFound))!.ReturnType);
        var foundFactory = typeof(StyleAssetResult).GetMethod(nameof(StyleAssetResult.FromFound))!;
        Assert.Equal(typeof(ReadOnlyMemory<byte>), foundFactory.GetParameters()[0].ParameterType);
        Assert.Equal(
            typeof(StyleAssetResult.NotFound),
            typeof(StyleAssetResult).GetMethod(nameof(StyleAssetResult.FromNotFound))!.ReturnType);
        Assert.Equal(
            typeof(StyleAssetResult.Failure),
            typeof(StyleAssetResult).GetMethod(nameof(StyleAssetResult.FromFailure))!.ReturnType);
        var failureFactory = typeof(StyleAssetResult).GetMethod(nameof(StyleAssetResult.FromFailure))!;
        Assert.Equal(typeof(FailureInfo), failureFactory.GetParameters()[0].ParameterType);
        Assert.Equal(typeof(StyleAssetRetryDisposition), failureFactory.GetParameters()[1].ParameterType);

        var bindingTypes = new[] { typeof(GlyphAssetBindingRequest), typeof(SpriteAssetBindingRequest) };
        Assert.All(bindingTypes, type =>
        {
            Assert.Empty(type.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
            Assert.All(
                type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
                property => Assert.Null(property.SetMethod));
        });

        var resultTypes = new[]
        {
            typeof(StyleAssetResult.Found),
            typeof(StyleAssetResult.NotFound),
            typeof(StyleAssetResult.Failure),
        };
        Assert.All(resultTypes, type =>
        {
            Assert.Empty(type.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
            Assert.All(
                type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
                property => Assert.Null(property.SetMethod));
        });

        var baseConstructor = Assert.Single(
            typeof(StyleAssetResult).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.True(baseConstructor.IsFamilyAndAssembly);
        Assert.False(baseConstructor.IsPublic || baseConstructor.IsFamily);

        var nullability = new NullabilityInfoContext();
        Assert.Equal(NullabilityState.NotNull, nullability.Create(glyphFactory.GetParameters()[0]).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(glyphFactory.GetParameters()[1]).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(glyphFactory.ReturnParameter).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(spriteFactory.ReturnParameter).ReadState);

        Assert.All(resolverMethods, method =>
        {
            var returnInfo = nullability.Create(method.ReturnParameter);
            Assert.Equal(NullabilityState.NotNull, returnInfo.GenericTypeArguments[0].ReadState);
        });

        Assert.Equal(NullabilityState.NotNull, nullability.Create(failureFactory.GetParameters()[0]).ReadState);
        Assert.Equal(
            NullabilityState.NotNull,
            nullability.Create(foundFactory.ReturnParameter).ReadState);
        Assert.Equal(
            NullabilityState.NotNull,
            nullability.Create(typeof(StyleAssetResult).GetMethod(nameof(StyleAssetResult.FromNotFound))!.ReturnParameter).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(failureFactory.ReturnParameter).ReadState);

        Assert.Equal(
            NullabilityState.NotNull,
            nullability.Create(typeof(GlyphAssetBindingRequest).GetProperty(nameof(GlyphAssetBindingRequest.OriginalReference))!).ReadState);
        Assert.Equal(
            NullabilityState.NotNull,
            nullability.Create(typeof(GlyphAssetBindingRequest).GetProperty(nameof(GlyphAssetBindingRequest.Base))!).ReadState);
        var fontStackInfo = nullability.Create(
            typeof(GlyphAssetBindingRequest).GetProperty(nameof(GlyphAssetBindingRequest.FontStack))!);
        Assert.Equal(NullabilityState.NotNull, fontStackInfo.ReadState);
        Assert.Equal(NullabilityState.NotNull, fontStackInfo.GenericTypeArguments[0].ReadState);
        Assert.Equal(
            NullabilityState.NotNull,
            nullability.Create(typeof(GlyphAssetBindingRequest).GetProperty(nameof(GlyphAssetBindingRequest.Range))!).ReadState);
        Assert.Equal(
            NullabilityState.NotNull,
            nullability.Create(typeof(SpriteAssetBindingRequest).GetProperty(nameof(SpriteAssetBindingRequest.OriginalReference))!).ReadState);
        Assert.Equal(
            NullabilityState.NotNull,
            nullability.Create(typeof(SpriteAssetBindingRequest).GetProperty(nameof(SpriteAssetBindingRequest.Base))!).ReadState);
        Assert.Equal(
            NullabilityState.NotNull,
            nullability.Create(typeof(StyleAssetResult.Failure).GetProperty(nameof(StyleAssetResult.Failure.Reason))!).ReadState);

        Assert.Equal(typeof(string), typeof(GlyphAssetBindingRequest).GetProperty(nameof(GlyphAssetBindingRequest.OriginalReference))!.PropertyType);
        Assert.Equal(typeof(StyleBaseLocation), typeof(GlyphAssetBindingRequest).GetProperty(nameof(GlyphAssetBindingRequest.Base))!.PropertyType);
        Assert.Equal(typeof(IReadOnlyList<string>), typeof(GlyphAssetBindingRequest).GetProperty(nameof(GlyphAssetBindingRequest.FontStack))!.PropertyType);
        Assert.Equal(typeof(string), typeof(GlyphAssetBindingRequest).GetProperty(nameof(GlyphAssetBindingRequest.Range))!.PropertyType);
        Assert.Equal(typeof(string), typeof(SpriteAssetBindingRequest).GetProperty(nameof(SpriteAssetBindingRequest.OriginalReference))!.PropertyType);
        Assert.Equal(typeof(StyleBaseLocation), typeof(SpriteAssetBindingRequest).GetProperty(nameof(SpriteAssetBindingRequest.Base))!.PropertyType);
        Assert.Equal(typeof(SpriteArtifactKind), typeof(SpriteAssetBindingRequest).GetProperty(nameof(SpriteAssetBindingRequest.ArtifactKind))!.PropertyType);
        Assert.Equal(typeof(SpritePixelRatio), typeof(SpriteAssetBindingRequest).GetProperty(nameof(SpriteAssetBindingRequest.PixelRatio))!.PropertyType);
        Assert.Equal(typeof(ReadOnlyMemory<byte>), typeof(StyleAssetResult.Found).GetProperty(nameof(StyleAssetResult.Found.Bytes))!.PropertyType);
        Assert.Equal(typeof(FailureInfo), typeof(StyleAssetResult.Failure).GetProperty(nameof(StyleAssetResult.Failure.Reason))!.PropertyType);
        Assert.Equal(typeof(StyleAssetRetryDisposition), typeof(StyleAssetResult.Failure).GetProperty(nameof(StyleAssetResult.Failure.RetryDisposition))!.PropertyType);

        Assert.All(
            typeof(StyleAssetResult).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly),
            method => Assert.DoesNotContain(
                method.GetParameters(),
                parameter => parameter.HasDefaultValue || parameter.IsOptional));
    }

    [Fact]
    public void A10_S1cA_SourceBindingAndLoadRemainAvailable()
    {
        var context = Load(StyleTestData.Minimal);

        var request = context.CreateBindingRequest("source");

        Assert.Equal("source", request.SourceId);
        Assert.Same(context.Base, request.Base);
        Assert.Equal(
            "https://example.test/{z}/{x}/{y}.pbf",
            Assert.Single(request.Reference.TileTemplates));
        Assert.NotEqual(0, context.Style.Revision);
    }

    private static StyleDocumentContext Load(string json, string baseValue = "opaque-base") =>
        StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation(baseValue));

    private static string AssetStyle(string? glyphs = GlyphReference, string? sprite = SpriteReference)
    {
        var descriptors = string.Concat(
            glyphs is null ? string.Empty : $",\"glyphs\":\"{glyphs}\"",
            sprite is null ? string.Empty : $",\"sprite\":\"{sprite}\"");

        return "{\"version\":8,\"sources\":{\"source\":{\"type\":\"vector\",\"tiles\":[\"https://example.test/{z}/{x}/{y}.pbf\"]}},\"layers\":[]"
            + descriptors
            + "}";
    }

    private sealed class TestResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            new(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            new(StyleAssetResult.FromNotFound());
    }
}
