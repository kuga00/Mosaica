using System.Reflection;
using System.Runtime.CompilerServices;
using Mosaica.Rendering;

namespace Mosaica.Rendering.Skia.Tests;

public sealed class PublicApiAllowlistTests
{
    [Fact]
    public void FriendAssembliesAreExact()
    {
        var friends = typeof(SkiaTileRenderer).Assembly
            .GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(attribute => attribute.AssemblyName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            [
                "Mosaica.Hosting.Skia",
                "Mosaica.Hosting.Skia.Tests",
                "Mosaica.Rendering.Skia.Tests",
                "Mosaica.UI.Avalonia",
            ],
            friends);
    }

    [Fact]
    public void SkiaAssemblyExposesOnlyTheApprovedTypesAndMembers()
    {
        var expectedTypes = new[]
        {
            typeof(SkiaExtentBatch),
            typeof(SkiaPaintDescriptor),
            typeof(SkiaPreparedDrawable),
            typeof(SkiaPreparedFeature),
            typeof(SkiaPreparedTile),
            typeof(SkiaRenderFrame),
            typeof(SkiaRenderSurface),
            typeof(SkiaTileRenderer),
        };

        var assembly = typeof(SkiaTileRenderer).Assembly;
        var actualTypes = assembly
            .GetExportedTypes()
            .Where(static type => type.Namespace == "Mosaica.Rendering.Skia")
            .OrderBy(static type => type.FullName)
            .ToArray();
        Assert.Equal(expectedTypes.OrderBy(static type => type.FullName), actualTypes);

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
    public void PreparedFeaturePaintAndOutlineAreNullablePerSlot()
    {
        Assert.Equal(
            typeof(SkiaPaintDescriptor?),
            typeof(SkiaPreparedFeature).GetProperty(nameof(SkiaPreparedFeature.Paint))!.PropertyType);
        Assert.Equal(
            typeof(SkiaPaintDescriptor?),
            typeof(SkiaPreparedFeature).GetProperty(nameof(SkiaPreparedFeature.Outline))!.PropertyType);
    }

    private static IReadOnlyDictionary<Type, string[]> ApprovedMembers() =>
        new Dictionary<Type, string[]>
        {
            [typeof(SkiaExtentBatch)] = ["P:Extent", "P:Features"],
            [typeof(SkiaPaintDescriptor)] =
            [
                "C:.ctor(" + typeof(Mosaica.Style.StyleColor).FullName + ",System.Double,System.Double)",
                "M:Deconstruct(" + typeof(Mosaica.Style.StyleColor).FullName + "&,System.Double&,System.Double&)",
                "M:Equals(System.Object)",
                "M:Equals(" + typeof(SkiaPaintDescriptor).FullName + ")",
                "M:GetHashCode()",
                "M:ToString()",
                "P:Color",
                "P:Opacity",
                "P:Width",
            ],
            [typeof(SkiaPreparedDrawable)] = ["P:Batches", "P:ExtentBatches", "P:Layer"],
            [typeof(SkiaPreparedFeature)] = ["P:Kind", "P:Outline", "P:Paint", "P:Paths"],
            [typeof(SkiaPreparedTile)] = ["M:Dispose()", "P:Drawables", "P:IsDisposed", "P:Key", "P:TypedDrawables"],
            [typeof(SkiaRenderFrame)] = ["M:Dispose()", "P:IsFaulted", "P:IsNoOp", "P:Viewport"],
            [typeof(SkiaRenderSurface)] =
            [
                "M:Borrow(SkiaSharp.SKCanvas," + typeof(Mosaica.Core.SizeD).FullName + "," + typeof(PhysicalPoint).FullName + ")",
                "M:Borrow(SkiaSharp.SKCanvas," + typeof(Mosaica.Core.SizeD).FullName + "," + typeof(PhysicalPoint).FullName + ",System.Boolean)",
                "P:BackingRect",
                "P:BackingSize",
                "P:Canvas",
                "M:CreateOwned(" + typeof(Mosaica.Core.ViewportMetrics).FullName + ")",
                "M:CreateOwned(" + typeof(Mosaica.Core.SizeD).FullName + ")",
                "M:CreateOwned(" + typeof(Mosaica.Core.SizeD).FullName + ",System.Double)",
                "M:CreateOwned(System.Int32,System.Int32)",
                "M:Dispose()",
                "P:FaultCause",
                "P:IsFaulted",
                "P:IsOwned",
                "P:OwnedSurface",
                "P:ViewportOriginPhysical",
            ],
            [typeof(SkiaTileRenderer)] =
            [
                "C:.ctor()",
                "P:BackendKind",
                "M:BeginFrame(" + typeof(SkiaRenderSurface).FullName + "," + typeof(Mosaica.Core.ViewportSnapshot).FullName + ")",
                "M:DrawLabels(" + typeof(SkiaRenderFrame).FullName + "," + typeof(ResolvedLabelFramePlan<SkiaPreparedTile>).FullName + ")",
                "M:DrawTile(" + typeof(SkiaRenderFrame).FullName + "," + typeof(SkiaPreparedTile).FullName + "," + typeof(Mosaica.Core.TilePlacement).FullName + ")",
                "M:DrawTile(" + typeof(SkiaRenderFrame).FullName + "," + typeof(PreparedTileLease<SkiaPreparedTile>).FullName + "," + typeof(Mosaica.Core.TilePlacement).FullName + ")",
                "M:PrepareTile(System.String," + typeof(Mosaica.Core.TileId).FullName + "," + typeof(Mosaica.Core.Mvt.DecodedVectorTile).FullName + "," + typeof(Mosaica.Style.CompiledStyle).FullName + "," + typeof(Mosaica.Core.TileContentRevision).FullName + ")",
            ],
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
