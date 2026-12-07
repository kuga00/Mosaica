using System.Reflection;
using Avalonia.Media;
using Mosaica.Control;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

public sealed class PublicApiAllowlistTests
{
    [Fact]
    public void D1AttributionPublicDeltaHasExactValuesAccessorsTypesAndNullability()
    {
        Assert.Equal(0, (int)AttributionDisplayMode.Default);
        Assert.Equal(1, (int)AttributionDisplayMode.HostProvided);
        Assert.Equal(new[] { "Default", "HostProvided" }, Enum.GetNames<AttributionDisplayMode>());

        var mode = typeof(MapControl).GetProperty(nameof(MapControl.AttributionDisplayMode))!;
        Assert.Equal(typeof(AttributionDisplayMode), mode.PropertyType);
        Assert.True(mode.GetMethod!.IsPublic);
        Assert.True(mode.SetMethod!.IsPublic);

        var current = typeof(MapControl).GetProperty(nameof(MapControl.CurrentAttribution))!;
        Assert.Equal(typeof(AttributionSnapshot), current.PropertyType);
        Assert.True(current.GetMethod!.IsPublic);
        Assert.Null(current.SetMethod);

        var changed = typeof(MapControl).GetEvent(nameof(MapControl.AttributionSnapshotChanged))!;
        Assert.Equal(typeof(EventHandler<AttributionSnapshotChangedEventArgs>), changed.EventHandlerType);
        Assert.True(changed.AddMethod!.IsPublic);
        Assert.True(changed.RemoveMethod!.IsPublic);

        var factory = typeof(MapControl).GetMethod(nameof(MapControl.CreatePresentationAdapter), Type.EmptyTypes)!;
        Assert.False(factory.IsStatic);
        Assert.True(factory.IsPublic);
        Assert.Equal(typeof(IMapPresentationAdapter), factory.ReturnType);

        var argsType = typeof(AttributionSnapshotChangedEventArgs);
        Assert.True(argsType.IsSealed);
        Assert.Empty(argsType.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        var argsCurrent = argsType.GetProperty(nameof(AttributionSnapshotChangedEventArgs.Current))!;
        Assert.Equal(typeof(AttributionSnapshot), argsCurrent.PropertyType);
        Assert.True(argsCurrent.GetMethod!.IsPublic);
        Assert.Null(argsCurrent.SetMethod);

        var nullability = new NullabilityInfoContext();
        Assert.Equal(NullabilityState.Nullable, nullability.Create(current).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(argsCurrent).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(factory.ReturnParameter).ReadState);
    }

    [Fact]
    public void ProductAssemblyExposesOnlyThePlannedMapControlSurface()
    {
        var assembly = typeof(MapControl).Assembly;
        var expectedTypes = new[]
        {
            typeof(AttributionDisplayMode),
            typeof(AttributionSnapshotChangedEventArgs),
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
                "E:AttributionSnapshotChanged",
                "E:CameraChanged",
                "E:LoadStateChanged",
                "F:AttributionDisplayModeProperty",
                "F:CenterProperty",
                "F:CurrentAttributionProperty",
                "F:IsTileVisibilityDiagnosticsEnabledProperty",
                "F:MaximumZoomProperty",
                "F:MinimumZoomProperty",
                "F:SourceProperty",
                "F:SourceStyleDiagnosticProperty",
                "F:StyleLoadOptionsProperty",
                "F:StyleProperty",
                "F:StyleRuntimeBindingProperty",
                "F:StyleUriProperty",
                "F:TileVisibilitySnapshotProperty",
                "F:ZoomProperty",
                "M:CreatePresentationAdapter()",
                "M:DisposeAsync()",
                "M:Render(" + typeof(DrawingContext).FullName + ")",
                "M:SetMapStyle(" + typeof(Mosaica.Hosting.Skia.MapStyle).FullName + ")",
                "P:AttributionDisplayMode",
                "P:Center",
                "P:CurrentAttribution",
                "P:IsTileVisibilityDiagnosticsEnabled",
                "P:LoadFailures",
                "P:LoadState",
                "P:Map",
                "P:MaximumZoom",
                "P:MinimumZoom",
                "P:Source",
                "P:SourceStyleDiagnostic",
                "P:Style",
                "P:StyleLoadOptions",
                "P:StyleRuntimeBinding",
                "P:StyleUri",
                "P:TileVisibilitySnapshot",
                "P:Zoom",
            },
            PublicMemberSignatures(typeof(MapControl)));

        Assert.Equal(
            new[] { "F:Default", "F:HostProvided", "F:value__" },
            PublicMemberSignatures(typeof(AttributionDisplayMode)));
        Assert.Equal(
            new[] { "P:Current" },
            PublicMemberSignatures(typeof(AttributionSnapshotChangedEventArgs)));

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

        Assert.False(typeof(LegacyMapCameraChangedEventArgs).IsPublic);
        Assert.Null(typeof(MapControl).GetEvent(nameof(MapControl.LegacyCameraChanged)));
        Assert.Equal(typeof(EventHandler<MapCameraChangedEventArgs>), typeof(MapControl).GetEvent(nameof(MapControl.CameraChanged))!.EventHandlerType);
        Assert.Equal(typeof(EventHandler<MapLoadStateChangedEventArgs>), typeof(MapControl).GetEvent(nameof(MapControl.LoadStateChanged))!.EventHandlerType);
        Assert.Equal(typeof(MapLoadState?), typeof(MapControl).GetProperty(nameof(MapControl.LoadState))!.PropertyType);
        Assert.Equal(typeof(IReadOnlyList<MapLoadFailure>), typeof(MapControl).GetProperty(nameof(MapControl.LoadFailures))!.PropertyType);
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
