using System.Reflection;
using Avalonia.Media;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

public sealed class PublicApiAllowlistTests
{
    [Fact]
    public void ProductAssemblyExposesOnlyThePlannedMapControlSurface()
    {
        var assembly = typeof(MapControl).Assembly;
        var expectedTypes = new[]
        {
            typeof(MapCameraChangedEventArgs),
            typeof(MapControl),
            typeof(TileVisibilityEntry),
            typeof(TileVisibilitySnapshot),
            typeof(TileVisibilityState),
        };

        var actualTypes = assembly
            .GetExportedTypes()
            .Where(static type => type.Namespace == "Mosaica.UI.Avalonia")
            .OrderBy(static type => type.FullName)
            .ToArray();

        Assert.Equal(
            expectedTypes.OrderBy(static type => type.FullName),
            actualTypes);
        Assert.Contains(typeof(IAsyncDisposable), typeof(MapControl).GetInterfaces());

        Assert.Equal(
            new[]
            {
                "C:.ctor()",
                "E:CameraChanged",
                "F:CenterProperty",
                "F:IsTileVisibilityDiagnosticsEnabledProperty",
                "F:MaximumZoomProperty",
                "F:MinimumZoomProperty",
                "F:SourceProperty",
                "F:SourceStyleDiagnosticProperty",
                "F:StyleProperty",
                "F:StyleRuntimeBindingProperty",
                "F:TileVisibilitySnapshotProperty",
                "F:ZoomProperty",
                "M:DisposeAsync()",
                "M:Render(" + typeof(DrawingContext).FullName + ")",
                "P:Center",
                "P:IsTileVisibilityDiagnosticsEnabled",
                "P:MaximumZoom",
                "P:MinimumZoom",
                "P:Source",
                "P:SourceStyleDiagnostic",
                "P:Style",
                "P:StyleRuntimeBinding",
                "P:TileVisibilitySnapshot",
                "P:Zoom",
            },
            PublicMemberSignatures(typeof(MapControl)));

        Assert.Equal(
            new[]
            {
                "P:Detail",
                "P:FirstObservedAt",
                "P:Outcome",
                "P:Placement",
                "P:State",
            },
            PublicMemberSignatures(typeof(TileVisibilityEntry)));

        Assert.Equal(
            new[]
            {
                "P:CapturedAt",
                "P:CoverageCamera",
                "P:Entries",
                "P:HandleGeneration",
                "P:SnapshotId",
            },
            PublicMemberSignatures(typeof(TileVisibilitySnapshot)));

        Assert.Equal(
            new[]
            {
                "F:IncludedInDrawPlan",
                "F:Invariant",
                "F:PendingInFlight",
                "F:PendingNoWork",
                "F:ReadyAwaitingDrawPlan",
                "F:ReadyButExcludedFromDrawPlan",
                "F:UnavailableOutcome",
                "F:value__",
            },
            PublicMemberSignatures(typeof(TileVisibilityState)));

        Assert.Equal(
            new[]
            {
                "C:.ctor(" + typeof(Mosaica.Core.LngLat).FullName + ",System.Double," +
                typeof(Mosaica.Core.LngLat).FullName + ",System.Double)",
                "P:NewCenter",
                "P:NewZoom",
                "P:OldCenter",
                "P:OldZoom",
            },
            PublicMemberSignatures(typeof(MapCameraChangedEventArgs)));
    }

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
            .OrderBy(static signature => signature)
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
