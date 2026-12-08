using System.Reflection;
using System.Runtime.CompilerServices;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;

namespace Mosaica.Style.Tests;

public sealed class PublicApiAllowlistTests
{
    [Fact]
    public void StyleAssemblyHasExactlyTheApprovedFriendAssemblies()
    {
        var friends = typeof(CompiledStyle).Assembly
            .GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(attribute => attribute.AssemblyName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(new[] { "Mosaica.Control", "Mosaica.Control.Http", "Mosaica.Control.Http.Tests", "Mosaica.Control.PmTiles", "Mosaica.Control.PmTiles.Tests", "Mosaica.Control.Tests", "Mosaica.Demo.Avalonia", "Mosaica.Demo.Avalonia.Tests", "Mosaica.Hosting.Skia", "Mosaica.Hosting.Skia.Tests", "Mosaica.Rendering", "Mosaica.Rendering.Skia", "Mosaica.Rendering.Skia.Tests", "Mosaica.Rendering.Tests", "Mosaica.Style.Http", "Mosaica.Style.Http.Tests", "Mosaica.Style.Tests", "Mosaica.UI.Avalonia", "Mosaica.UI.Avalonia.RuntimeHarness", "Mosaica.UI.Avalonia.Tests", "Mosaica.UI.Wpf.RuntimeHarness", "Mosaica.UI.Wpf.Tests" }, friends);
    }

    [Fact]
    public void InternalStyleTypesRetainTheirDeclaredContracts()
    {
        var expectedTypes = new[]
        {
            typeof(CompiledFilter),
            typeof(CompiledLayer),
            typeof(CompiledStyle),
            typeof(DiagnosticDisposition),
            typeof(EvaluationResult<>),
            typeof(ExpressionClass),
            typeof(FailureKind),
            typeof(FillPaint),
            typeof(GlyphAssetBindingRequest),
            typeof(IStyleAssetAttributionProvider),
            typeof(IStyleAssetResolver),
            typeof(LinePaint),
            typeof(RecoveryScope),
            typeof(SpriteArtifactKind),
            typeof(SpriteAssetBindingRequest),
            typeof(SpritePixelRatio),
            typeof(StyleColor),
            typeof(StyleCompileException),
            typeof(StyleCompiler),
            typeof(StyleDependencies),
            typeof(StyleDiagnostic),
            typeof(StyleAssetRetryDisposition),
            typeof(StyleAssetAttributionMetadata),
            typeof(StyleAssetResourceKind),
            typeof(StyleAssetResult),
            typeof(StyleAssetResult.Failure),
            typeof(StyleAssetResult.Found),
            typeof(StyleAssetResult.NotFound),
            typeof(StyleBaseLocation),
            typeof(StyleDocumentContext),
            typeof(StyleErrorCode),
            typeof(StyleEvaluationContext),
            typeof(StyleLayerType),
            typeof(SourceBindingRequest),
            typeof(SourceReferenceDescriptor),
            typeof(StyleSourceDeclaration),
            typeof(StyleSourceType),
        };

        Assert.All(expectedTypes, type => Assert.False(type.IsVisible));

        var approved = ApprovedMembers();
        Assert.Equal(
            expectedTypes.OrderBy(static type => type.FullName),
            approved.Keys.OrderBy(static type => type.FullName));
        foreach (var (type, signatures) in approved)
        {
            Assert.Equal(
                signatures.OrderBy(static signature => signature, StringComparer.Ordinal),
                PublicMemberSignatures(type));
        }
    }

    [Fact]
    public void EvaluationAndLayerPaintSurfaceHasTheApprovedShape()
    {
        Assert.Equal(
            typeof(StyleEvaluationContext),
            typeof(CompiledLayer).GetMethod(nameof(CompiledLayer.EvaluateFill))!.GetParameters()[0].ParameterType);
        Assert.Equal(typeof(DecodedFeature), typeof(StyleEvaluationContext).GetProperty(nameof(StyleEvaluationContext.Feature))!.PropertyType);
        Assert.Equal(typeof(double), typeof(StyleEvaluationContext).GetProperty(nameof(StyleEvaluationContext.Zoom))!.PropertyType);
        Assert.Equal(
            typeof(EvaluationResult<FillPaint>),
            typeof(CompiledLayer).GetMethod(nameof(CompiledLayer.EvaluateFill))!.ReturnType);
        Assert.Equal(
            typeof(EvaluationResult<LinePaint>),
            typeof(CompiledLayer).GetMethod(nameof(CompiledLayer.EvaluateLine))!.ReturnType);
    }

    private static IReadOnlyDictionary<Type, string[]> ApprovedMembers() =>
        new Dictionary<Type, string[]>
        {
            [typeof(CompiledFilter)] =
            [
                "M:Matches(" + typeof(DecodedFeature).FullName + ")",
                "P:AlwaysTrue",
                "P:Class",
                "P:Dependencies",
            ],
            [typeof(CompiledLayer)] =
            [
                "M:EvaluateFill(" + typeof(StyleEvaluationContext).FullName + ")",
                "M:EvaluateLine(" + typeof(StyleEvaluationContext).FullName + ")",
                "M:IsVisibleAt(System.Double)",
                "M:Matches(" + typeof(DecodedFeature).FullName + ")",
                "P:Fill",
                "P:Filter",
                "P:Id",
                "P:Line",
                "P:MaxZoom",
                "P:MinZoom",
                "P:PaintClass",
                "P:PaintDependencies",
                "P:SourceId",
                "P:SourceLayer",
                "P:Type",
                "P:Visible",
            ],
            [typeof(CompiledStyle)] =
            [
                "M:GetLayersFor(System.String,System.String,System.Double)",
                "P:Diagnostics",
                "P:Glyphs",
                "P:Layers",
                "P:Revision",
                "P:Sources",
                "P:Sprite",
            ],
            [typeof(DiagnosticDisposition)] =
            [
                "F:DefaultProperty", "F:IgnoreRoot", "F:SkipLabel", "F:SkipLayer", "F:SkipSource", "F:value__",
            ],
            [typeof(EvaluationResult<>)] = ["P:Failure", "P:IsSuccess", "P:Value"],
            [typeof(ExpressionClass)] = ["F:Camera", "F:Composite", "F:Constant", "F:Data", "F:value__"],
            [typeof(FailureKind)] = ["F:FeatureRequiredButNull", "F:PropertyMissing", "F:PropertyTypeMismatch", "F:value__"],
            [typeof(FillPaint)] = ["P:Color", "P:Opacity", "P:OutlineColor"],
            [typeof(GlyphAssetBindingRequest)] =
            [
                "P:Base", "P:FontStack", "P:OriginalReference", "P:Range",
            ],
            [typeof(IStyleAssetAttributionProvider)] =
            [
                "M:TryGetAttributionMetadata(" + typeof(StyleAssetResourceKind).FullName + ",System.String," + typeof(StyleAssetAttributionMetadata).MakeByRefType().FullName + ")",
            ],
            [typeof(IStyleAssetResolver)] =
            [
                "M:ResolveAsync(" + typeof(GlyphAssetBindingRequest).FullName + ",System.Threading.CancellationToken)",
                "M:ResolveAsync(" + typeof(SpriteAssetBindingRequest).FullName + ",System.Threading.CancellationToken)",
            ],
            [typeof(LinePaint)] = ["P:Color", "P:Opacity", "P:Width"],
            [typeof(RecoveryScope)] = ["F:Feature", "F:Layer", "F:Property", "F:Root", "F:Source", "F:value__"],
            [typeof(SpriteArtifactKind)] = ["F:Json", "F:Png", "F:value__"],
            [typeof(SpriteAssetBindingRequest)] =
            [
                "P:ArtifactKind", "P:Base", "P:OriginalReference", "P:PixelRatio",
            ],
            [typeof(SpritePixelRatio)] = ["F:OneX", "F:TwoX", "F:value__"],
            [typeof(StyleColor)] =
            [
                "M:Equals(" + typeof(StyleColor).FullName + ")",
                "M:Equals(System.Object)",
                "M:GetHashCode()",
                "P:A", "P:B", "P:G", "P:R",
            ],
            [typeof(StyleCompileException)] = ["P:Code", "P:JsonPath"],
            [typeof(StyleCompiler)] =
            [
                "M:Compile(System.String)",
                "M:Compile(" + typeof(ReadOnlySpan<byte>).FullName + ")",
            ],
            [typeof(StyleDependencies)] =
            [
                "F:FeatureId", "F:FeatureProperties", "F:FeatureState", "F:GeometryType",
                "F:GlobalState", "F:None", "F:value__", "F:Zoom",
            ],
            [typeof(StyleDiagnostic)] =
            [
                "C:.ctor(" + typeof(StyleErrorCode).FullName + ",System.String,System.String,"
                + typeof(RecoveryScope).FullName + "," + typeof(DiagnosticDisposition).FullName + ")",
                "P:Code", "P:Disposition", "P:JsonPath", "P:Message", "P:Scope",
            ],
            [typeof(StyleAssetRetryDisposition)] = ["F:Terminal", "F:Transient", "F:value__"],
            [typeof(StyleAssetAttributionMetadata)] =
            [
                "C:.ctor(" + typeof(StyleAssetResourceKind).FullName + ",System.String,System.String,System.String,System.String,System.Boolean)",
                "P:Attribution", "P:AttributionProfileId", "P:ContentIdentity", "P:IsAttributionNotRequired", "P:Kind", "P:ResourceId",
            ],
            [typeof(StyleAssetResourceKind)] = ["F:Glyphs", "F:Sprite", "F:value__"],
            [typeof(StyleAssetResult)] =
            [
                "M:FromFailure(" + typeof(FailureInfo).FullName + "," + typeof(StyleAssetRetryDisposition).FullName + ")",
                "M:FromFound(" + typeof(ReadOnlyMemory<byte>).FullName + ")",
                "M:FromNotFound()",
            ],
            [typeof(StyleAssetResult.Failure)] = ["P:Reason", "P:RetryDisposition"],
            [typeof(StyleAssetResult.Found)] = ["P:Bytes"],
            [typeof(StyleAssetResult.NotFound)] = [],
            [typeof(StyleBaseLocation)] =
            [
                "C:.ctor(System.String)",
                "P:Value",
            ],
            [typeof(StyleDocumentContext)] =
            [
                "M:CreateBindingRequest(System.String)",
                "M:CreateGlyphAssetBindingRequest(" + typeof(IReadOnlyList<string>).FullName + ",System.String)",
                "M:CreateSpriteAssetBindingRequest(" + typeof(SpriteArtifactKind).FullName + "," + typeof(SpritePixelRatio).FullName + ")",
                "M:Load(" + typeof(ReadOnlySpan<byte>).FullName + "," + typeof(StyleBaseLocation).FullName + ")",
                "P:Base", "P:Style",
            ],
            [typeof(StyleErrorCode)] =
            ["F:DuplicateProperty", "F:InvalidValue", "F:MissingRequiredProperty", "F:Syntax", "F:UndefinedSource", "F:Unsupported", "F:value__"],
            [typeof(StyleEvaluationContext)] =
            [
                "C:.ctor(System.Double," + typeof(DecodedFeature).FullName + ")",
                "P:Feature", "P:Zoom",
            ],
            [typeof(StyleLayerType)] = ["F:Fill", "F:Line", "F:Symbol", "F:FillExtrusion", "F:value__"],
            [typeof(SourceBindingRequest)] =
            ["P:Base", "P:Reference", "P:SourceId"],
            [typeof(SourceReferenceDescriptor)] =
            ["P:SingleReference", "P:TileTemplates"],
            [typeof(StyleSourceDeclaration)] =
            ["P:Attribution", "P:Bounds", "P:HasExplicitBounds", "P:HasExplicitMaxZoom", "P:HasExplicitMinZoom", "P:Id", "P:MaxZoom", "P:MinZoom", "P:Reference", "P:Type"],
            [typeof(StyleSourceType)] = ["F:value__", "F:Vector"],
        };

    private static string[] PublicMemberSignatures(Type type) =>
        type
            .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(static member => member switch
            {
                ConstructorInfo => true,
                FieldInfo field => field.IsPublic,
                PropertyInfo property => (property.GetMethod?.IsPublic ?? false) || (property.SetMethod?.IsPublic ?? false),
                EventInfo @event => (@event.AddMethod?.IsPublic ?? false) || (@event.RemoveMethod?.IsPublic ?? false),
                MethodInfo method => method.IsPublic && !method.IsSpecialName,
                _ => false,
            })
            .Select(Signature)
            .OrderBy(static signature => signature, StringComparer.Ordinal)
            .ToArray();

    private static string Signature(MemberInfo member) => member switch
    {
        ConstructorInfo constructor => $"C:{constructor.Name}({Parameters(constructor.GetParameters())})",
        FieldInfo field => $"F:{field.Name}",
        PropertyInfo property => $"P:{property.Name}",
        EventInfo @event => $"E:{@event.Name}",
        MethodInfo method => $"M:{method.Name}({Parameters(method.GetParameters())})",
        _ => throw new InvalidOperationException($"Unsupported member type: {member.MemberType}"),
    };

    private static string Parameters(ParameterInfo[] parameters) =>
        string.Join(',', parameters.Select(static parameter => parameter.ParameterType.FullName ?? parameter.ParameterType.Name));
}
