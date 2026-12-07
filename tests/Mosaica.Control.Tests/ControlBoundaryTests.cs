using System.Reflection;
using System.Runtime.CompilerServices;

namespace Mosaica.Control.Tests;

public sealed class ControlBoundaryTests
{
    [Fact]
    public void A1_ExportedTypeSetIsTheExactUnitBSurface()
    {
        var assembly = typeof(AttributionAggregator).Assembly;
        var actual = assembly.GetExportedTypes().Select(type => type.FullName).Order(StringComparer.Ordinal);
        var expected = new[]
        {
            "Mosaica.Control.AttributionAggregator",
            "Mosaica.Control.AttributionComplianceState",
            "Mosaica.Control.AttributionContribution",
            "Mosaica.Control.AttributionDeclaration",
            "Mosaica.Control.AttributionDeclarationInput",
            "Mosaica.Control.AttributionDeclarationKind",
            "Mosaica.Control.AttributionEntry",
            "Mosaica.Control.AttributionInputKind",
            "Mosaica.Control.AttributionIssue",
            "Mosaica.Control.AttributionIssueKind",
            "Mosaica.Control.AttributionLink",
            "Mosaica.Control.AttributionLinkKind",
            "Mosaica.Control.AttributionPolicy",
            "Mosaica.Control.AttributionProfiles",
            "Mosaica.Control.AttributionRequirement",
            "Mosaica.Control.AttributionResolution",
            "Mosaica.Control.AttributionResourceKey",
            "Mosaica.Control.AttributionResourceKind",
            "Mosaica.Control.AttributionResourceOriginKind",
            "Mosaica.Control.AttributionSnapshot",
            "Mosaica.Control.AttributionSourceGap",
            "Mosaica.Control.AttributionSourceGapReason",
            "Mosaica.Control.IMapPresentationAdapter",
            "Mosaica.Control.IMapRelativeZoomInputAdapter",
            "Mosaica.Control.MapAssetBinding",
            "Mosaica.Control.MapCamera",
            "Mosaica.Control.MapCameraChangedEventArgs",
            "Mosaica.Control.MapCameraRequestedEventArgs",
            "Mosaica.Control.MapClickedEventArgs",
            "Mosaica.Control.MapContent",
            "Mosaica.Control.MapFrameInvalidatedEventArgs",
            "Mosaica.Control.MapLoadFailure",
            "Mosaica.Control.MapLoadFailureKind",
            "Mosaica.Control.MapLoadState",
            "Mosaica.Control.MapLoadStateChangedEventArgs",
            "Mosaica.Control.MapMarker",
            "Mosaica.Control.MapMarkerAnchor",
            "Mosaica.Control.MapMarkerIcon",
            "Mosaica.Control.MapMarkerText",
            "Mosaica.Control.MapModel",
            "Mosaica.Control.MapOverlay",
            "Mosaica.Control.MapOverlayColor",
            "Mosaica.Control.MapOverlayKind",
            "Mosaica.Control.MapOverlayLineCap",
            "Mosaica.Control.MapOverlayLineJoin",
            "Mosaica.Control.MapPolygon",
            "Mosaica.Control.MapPresentationFaultedEventArgs",
            "Mosaica.Control.MapPolyline",
            "Mosaica.Control.MapRelativeZoomRequestedEventArgs",
            "Mosaica.Control.MapSnapshot",
            "Mosaica.Control.MapSnapshotChangedEventArgs",
            "Mosaica.Control.MapSourceBinding",
            "Mosaica.Control.MapStyleBinding",
            "Mosaica.Control.MapViewport",
            "Mosaica.Control.MapViewportRequestedEventArgs",
        }.Order(StringComparer.Ordinal);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void A1_PublicMembersAndConstructorVisibilityMatchTheExactUnitAShape()
    {
        Assert.True(typeof(MapOverlay).IsAbstract);
        Assert.All(new[] { typeof(MapMarker), typeof(MapPolyline), typeof(MapPolygon) }, type => Assert.True(type.IsSealed));
        var overlayConstructor = Assert.Single(typeof(MapOverlay).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.True(overlayConstructor.IsFamilyAndAssembly);
        AssertMembers<AttributionResourceKey>(
            "Property:BindingId", "Property:ContentIdentity", "Method:Equals", "Method:Equals",
            "Method:GetHashCode", "Property:Kind", "Property:OriginKind", "Property:ResourceId");
        Assert.Empty(typeof(AttributionResourceKey).GetConstructors());
        AssertMembers<AttributionRequirement>("Constructor:.ctor", "Property:Key", "Property:Required");
        AssertMembers<AttributionLink>(
            "Constructor:.ctor", "Method:Equals", "Method:Equals", "Method:GetHashCode",
            "Property:Kind", "Property:Label", "Property:Uri");
        AssertMembers<AttributionEntry>(
            "Constructor:.ctor", "Property:DisplayText", "Method:Equals", "Method:Equals", "Method:GetHashCode",
            "Property:Links", "Property:ProviderId");
        AssertMembers<AttributionDeclaration>(
            "Method:Declared", "Property:Entries", "Property:Kind", "Method:NotRequired", "Property:Reason", "Method:Unknown");
        AssertMembers<AttributionDeclarationInput>(
            "Constructor:.ctor", "Property:Declaration", "Property:InputKind", "Property:InputSequence");
        AssertMembers<AttributionContribution>(
            "Property:Declaration", "Property:InputKind", "Property:InputSequence", "Property:Key");
        Assert.Empty(typeof(AttributionContribution).GetConstructors());
        AssertMembers<AttributionIssue>("Property:InputKinds", "Property:Key", "Property:Kind", "Property:Message");
        Assert.Empty(typeof(AttributionIssue).GetConstructors());
        AssertMembers<AttributionResolution>(
            "Property:ComplianceState", "Property:CoveredResources", "Property:Entries", "Property:Issues");
        Assert.Empty(typeof(AttributionResolution).GetConstructors());
        AssertMembers(typeof(AttributionAggregator), "Method:Resolve");
        AssertMembers(typeof(AttributionProfiles), "Method:OpenStreetMap");
        AssertMembers<MapCamera>("Constructor:.ctor", "Property:Center", "Method:Equals", "Method:Equals", "Method:GetHashCode", "Method:ToString", "Property:Zoom");
        AssertMembers<MapViewport>("Constructor:.ctor", "Property:DeviceScale", "Method:Equals", "Method:Equals", "Method:GetHashCode", "Property:Height", "Method:ToString", "Property:Width");
        AssertMembers<MapSourceBinding>("Method:CreateCaller", "Property:Inputs", "Property:ResourceKey", "Property:Source", "Property:StyleSourceId");
        AssertMembers<MapStyleBinding>("Method:Create", "Property:Inputs", "Property:ResourceKey", "Property:Style");
        AssertMembers<MapAssetBinding>("Method:CreateCaller", "Property:Inputs", "Property:Kind", "Property:ResourceKey");
        AssertMembers<MapContent>("Constructor:.ctor", "Property:Assets", "Property:AttributionPolicy", "Property:RuntimeBinding", "Property:Sources", "Property:Style");
        AssertMembers<MapOverlay>("Property:Id", "Property:IsVisible", "Property:Kind", "Property:ZIndex");
        Assert.Empty(typeof(MapOverlay).GetConstructors());
        AssertMembers<MapMarker>("Constructor:.ctor", "Constructor:.ctor", "Property:Anchor", "Property:Diameter", "Property:FillColor", "Property:Icon", "Property:Position", "Property:StrokeColor", "Property:StrokeWidth", "Property:Text");
        AssertMembers<MapMarkerIcon>("Constructor:.ctor", "Property:Width", "Property:Height");
        AssertMembers<MapMarkerText>("Constructor:.ctor", "Property:Value", "Property:Color", "Property:FontSize");
        AssertMembers<MapClickedEventArgs>("Property:Location", "Property:Overlays");
        AssertMembers<MapPolyline>("Constructor:.ctor", "Property:Color", "Property:LineCap", "Property:LineJoin", "Property:Opacity", "Property:Points", "Property:Width");
        AssertMembers<MapPolygon>("Constructor:.ctor", "Property:Exterior", "Property:FillColor", "Property:FillOpacity", "Property:Holes", "Property:OutlineColor", "Property:OutlineJoin", "Property:OutlineOpacity", "Property:OutlineWidth");
        AssertMembers<MapSnapshot>("Property:Attribution", "Property:Camera", "Property:Content", "Method:HitTest", "Property:IsRunning", "Property:Overlays", "Property:Revision", "Property:Viewport", "Property:VisibleSourceIds");
        AssertMembers<AttributionSnapshot>("Property:ComplianceState", "Property:CoveredResources", "Property:Entries", "Property:Issues",
            "Property:Revision", "Property:SourceGaps", "Property:SupplementalEntry");
        AssertMembers<AttributionSourceGap>("Property:Reason", "Property:SourceId");
        AssertMembers<MapCameraChangedEventArgs>("Property:Current", "Property:Previous");
        AssertMembers<MapLoadFailure>("Property:Kind", "Property:Reason", "Property:SourceId");
        AssertMembers<MapLoadStateChangedEventArgs>("Property:Failures", "Property:State");
        Assert.Equal(new[] { "Missing", "Unreadable" }, Enum.GetNames<AttributionSourceGapReason>());
        AssertMembers<MapSnapshotChangedEventArgs>("Property:Current", "Property:Previous");
        AssertMembers<MapFrameInvalidatedEventArgs>("Constructor:.ctor", "Property:Revision", "Property:Sequence");
        AssertMembers<MapPresentationFaultedEventArgs>("Property:Exception", "Property:Revision");
        AssertMembers<MapCameraRequestedEventArgs>("Constructor:.ctor", "Property:Camera", "Property:InputSequence");
        AssertMembers<MapRelativeZoomRequestedEventArgs>("Constructor:.ctor", "Property:Anchor", "Property:InputSequence", "Property:ZoomDelta");
        AssertMembers(typeof(IMapRelativeZoomInputAdapter), "Event:RelativeZoomRequested");
        AssertMembers<MapViewportRequestedEventArgs>("Constructor:.ctor", "Property:InputSequence", "Property:Viewport");
        AssertMembers<MapModel>("Method:AddOverlay", "Constructor:.ctor", "Event:Clicked", "Event:FrameInvalidated", "Event:PresentationFaulted", "Method:DisposeAsync", "Method:HitTest", "Method:RemoveOverlay", "Method:ReplaceOverlays", "Method:SetCamera", "Method:SetContent", "Method:SetViewport", "Property:Snapshot", "Event:SnapshotChanged", "Method:StartAsync", "Method:StopAsync", "Method:UpdateOverlay");
    }

    [Fact]
    public void A1_EnumMembersAreClosedAndExact()
    {
        Assert.Equal(new[] { "Declared", "NotRequired", "Unknown" }, Enum.GetNames<AttributionDeclarationKind>());
        Assert.Equal(new[] { "Data", "Style", "Glyphs", "Sprite" }, Enum.GetNames<AttributionResourceKind>());
        Assert.Equal(new[] { "Uri", "File", "Archive", "Caller", "Generated" }, Enum.GetNames<AttributionResourceOriginKind>());
        Assert.Equal(new[] { "ContainerMetadata", "StyleMetadata", "AssetMetadata", "Caller" }, Enum.GetNames<AttributionInputKind>());
        Assert.Equal(new[] { "Origin", "License", "Terms", "Provider" }, Enum.GetNames<AttributionLinkKind>());
        Assert.Equal(new[] { "RequireResolved", "AllowUnknown" }, Enum.GetNames<AttributionPolicy>());
        Assert.Equal(new[] { "Resolved", "HasUnknown", "Invalid" }, Enum.GetNames<AttributionComplianceState>());
        Assert.Equal(new[] { "Missing", "Unknown", "Invalid", "Conflict", "Extra", "BindingMismatch" }, Enum.GetNames<AttributionIssueKind>());
        Assert.Equal(new[] { "Marker", "Polyline", "Polygon" }, Enum.GetNames<MapOverlayKind>());
        Assert.Equal(new[] { "Center", "Top", "TopRight", "Right", "BottomRight", "Bottom", "BottomLeft", "Left", "TopLeft" }, Enum.GetNames<MapMarkerAnchor>());
        Assert.Equal(new[] { "Butt", "Round", "Square" }, Enum.GetNames<MapOverlayLineCap>());
        Assert.Equal(new[] { "Miter", "Round", "Bevel" }, Enum.GetNames<MapOverlayLineJoin>());
    }

    [Fact]
    public void A3_ProjectGraphPackageQuarantineAndFriendSetAreExact()
    {
        var assembly = typeof(AttributionAggregator).Assembly;
        var references = assembly.GetReferencedAssemblies().Select(name => name.Name).ToArray();
        Assert.DoesNotContain(references, name => name is not null && (
            name.Contains("Avalonia", StringComparison.Ordinal)
            || name.Contains("WPF", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Skia", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Mosaica.Hosting", StringComparison.Ordinal)));

        var friends = assembly.GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(attribute => attribute.AssemblyName)
            .Order(StringComparer.Ordinal);
        Assert.Equal(new[]
        {
            "Mosaica.Control.Http", "Mosaica.Control.PmTiles", "Mosaica.Control.Tests", "Mosaica.Hosting.Skia",
            "Mosaica.UI.Avalonia", "Mosaica.UI.Avalonia.Tests", "Mosaica.UI.Wpf", "Mosaica.UI.Wpf.Tests",
        }, friends);

        var project = File.ReadAllText(Repo("src/Mosaica.Control/Mosaica.Control.csproj"));
        Assert.Contains("<IsPackable>false</IsPackable>", project, StringComparison.Ordinal);
        Assert.DoesNotContain("<PackageReference", project, StringComparison.Ordinal);
        Assert.Equal(3, Count(project, "<ProjectReference"));
        Assert.Contains("Mosaica.Core", project, StringComparison.Ordinal);
        Assert.Contains("Mosaica.Style", project, StringComparison.Ordinal);
        Assert.Contains("Mosaica.Rendering", project, StringComparison.Ordinal);
        Assert.DoesNotContain("Mosaica.Rendering.Skia", project, StringComparison.Ordinal);
        Assert.DoesNotContain("<ProjectReference Include=\"..\\Mosaica.Hosting.Skia", project, StringComparison.Ordinal);

        var reverseReferences = Directory.GetFiles(Repo("src"), "*.csproj", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith("Mosaica.Control.csproj", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains(
                "<ProjectReference Include=\"..\\Mosaica.Control", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            new[]
            {
                "Mosaica.Control.Http.csproj",
                "Mosaica.Control.PmTiles.csproj",
                "Mosaica.Hosting.Skia.csproj",
                "Mosaica.UI.Avalonia.csproj",
                "Mosaica.UI.Wpf.csproj",
            },
            reverseReferences);
    }

    [Fact]
    public void A3_SymbolAssetInspectionUsesOnlyTheTypedStyleQuery()
    {
        var source = File.ReadAllText(Repo("src/Mosaica.Control/MapBindings.cs"));
        Assert.Contains("layer.ReferencesTextAsset", source, StringComparison.Ordinal);
        Assert.Contains("layer.ReferencesIconAsset", source, StringComparison.Ordinal);
        Assert.DoesNotContain("SymbolReferenceInspector", source, StringComparison.Ordinal);
        Assert.DoesNotContain("System.Reflection", source, StringComparison.Ordinal);
        Assert.DoesNotContain("BindingFlags", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DynamicDependency", source, StringComparison.Ordinal);
        Assert.DoesNotContain("dynamic", source, StringComparison.Ordinal);
    }

    [Fact]
    public void A1_PublicNullabilityAndStaticMethodSignaturesAreExact()
    {
        var nullability = new NullabilityInfoContext();
        var hitTest = typeof(MapSnapshot).GetMethod(nameof(MapSnapshot.HitTest))!;
        Assert.Equal(typeof(MapOverlay), hitTest.ReturnType);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(hitTest.ReturnParameter).ReadState);
        Assert.Equal(new[] { typeof(Mosaica.Rendering.ScreenPoint), typeof(double) }, hitTest.GetParameters().Select(p => p.ParameterType));
        Assert.Equal(0d, hitTest.GetParameters()[1].DefaultValue);

        foreach (var name in new[] { nameof(MapModel.AddOverlay), nameof(MapModel.UpdateOverlay), nameof(MapModel.RemoveOverlay), nameof(MapModel.ReplaceOverlays) })
        {
            var method = typeof(MapModel).GetMethod(name)!;
            Assert.Equal(typeof(ulong), method.ReturnType);
            Assert.Equal(NullabilityState.NotNull, nullability.Create(Assert.Single(method.GetParameters())).ReadState);
        }
        var resolve = typeof(AttributionAggregator).GetMethod(nameof(AttributionAggregator.Resolve))!;
        Assert.Equal(typeof(AttributionResolution), resolve.ReturnType);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(resolve.ReturnParameter).ReadState);
        Assert.Equal(
            new[] { typeof(IReadOnlyList<AttributionRequirement>), typeof(IReadOnlyList<AttributionContribution>), typeof(AttributionPolicy) },
            resolve.GetParameters().Select(parameter => parameter.ParameterType));
        Assert.All(resolve.GetParameters().Take(2), parameter =>
            Assert.Equal(NullabilityState.NotNull, nullability.Create(parameter).ReadState));

        var osm = typeof(AttributionProfiles).GetMethod(nameof(AttributionProfiles.OpenStreetMap))!;
        Assert.Equal(typeof(AttributionDeclarationInput), osm.ReturnType);
        Assert.Equal(typeof(long), Assert.Single(osm.GetParameters()).ParameterType);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(osm.ReturnParameter).ReadState);

        Assert.Equal(NullabilityState.Nullable, nullability.Create(
            typeof(AttributionDeclaration).GetProperty(nameof(AttributionDeclaration.Reason))!).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(
            typeof(AttributionSnapshot).GetProperty(nameof(AttributionSnapshot.SupplementalEntry))!).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(
            typeof(MapLoadFailure).GetProperty(nameof(MapLoadFailure.SourceId))!).ReadState);
        foreach (var type in typeof(AttributionAggregator).Assembly.GetExportedTypes().Where(type => !type.IsEnum))
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                     .Where(property => property.Name != nameof(AttributionDeclaration.Reason)
                         && property.Name != nameof(AttributionSnapshot.SupplementalEntry)
                         && !(property.DeclaringType == typeof(MapLoadFailure) && property.Name == nameof(MapLoadFailure.SourceId))
                         && !(property.DeclaringType == typeof(MapMarker) && property.Name is nameof(MapMarker.Icon) or nameof(MapMarker.Text))
                         && !(property.DeclaringType == typeof(MapSnapshot) && property.Name == nameof(MapSnapshot.Content))))
            if (!property.PropertyType.IsValueType)
                Assert.Equal(NullabilityState.NotNull, nullability.Create(property).ReadState);
    }

    [Fact]
    public void A1_AllPublicConstructorsAndStaticFactoriesHaveExactReferenceNullability()
    {
        var nullability = new NullabilityInfoContext();
        var assembly = typeof(AttributionAggregator).Assembly;
        var callables = assembly.GetExportedTypes()
            .SelectMany(type => type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .Cast<MethodBase>()
                .Concat(type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(method => !method.IsSpecialName)))
            .ToArray();
        var signatures = callables.Select(CallableSignature).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(
            new[]
            {
                "AttributionAggregator.Resolve(requirements,contributions,policy)",
                "AttributionDeclaration.Declared(entries)",
                "AttributionDeclaration.NotRequired(reason)",
                "AttributionDeclaration.Unknown(reason)",
                "AttributionDeclarationInput..ctor(inputKind,inputSequence,declaration)",
                "AttributionEntry..ctor(providerId,displayText,links)",
                "AttributionLink..ctor(kind,label,uri)",
                "AttributionProfiles.OpenStreetMap(inputSequence)",
                "AttributionRequirement..ctor(key,required)",
                "MapAssetBinding.CreateCaller(kind,resourceId,contentIdentity,originKind,inputs)",
                "MapCamera..ctor(center,zoom)",
                "MapCameraRequestedEventArgs..ctor(camera,inputSequence)",
                "MapContent..ctor(sources,style,runtimeBinding,assets,attributionPolicy)",
                "MapFrameInvalidatedEventArgs..ctor(revision,sequence)",
                "MapMarker..ctor(id,position,fillColor,diameter,anchor,isVisible,zIndex,strokeColor,strokeWidth)",
                "MapMarker..ctor(id,position,fillColor,icon,text,diameter,anchor,isVisible,zIndex,strokeColor,strokeWidth)",
                "MapMarkerIcon..ctor(png,width,height)",
                "MapMarkerText..ctor(value,color,fontSize)",
                "MapModel..ctor(adapter,camera,viewport)",
                "MapOverlayColor..ctor(Red,Green,Blue,Alpha)",
                "MapPolygon..ctor(id,exterior,holes,fillColor,fillOpacity,outlineColor,outlineWidth,outlineOpacity,outlineJoin,isVisible,zIndex)",
                "MapPolyline..ctor(id,points,color,width,opacity,lineJoin,lineCap,isVisible,zIndex)",
                "MapRelativeZoomRequestedEventArgs..ctor(zoomDelta,anchor,inputSequence)",
                "MapSourceBinding.CreateCaller(source,style,styleSourceId,contentIdentity,originKind,callerInputs)",
                "MapStyleBinding.Create(style,inputs)",
                "MapViewport..ctor(width,height,deviceScale)",
                "MapViewportRequestedEventArgs..ctor(viewport,inputSequence)",
            }.Order(StringComparer.Ordinal),
            signatures);

        foreach (var callable in callables)
        {
            foreach (var parameter in callable.GetParameters().Where(parameter => !parameter.ParameterType.IsValueType))
                Assert.Equal(callable.DeclaringType == typeof(MapMarker) && parameter.Name is "icon" or "text"
                    ? NullabilityState.Nullable : NullabilityState.NotNull, nullability.Create(parameter).ReadState);
            if (callable is MethodInfo { ReturnType.IsValueType: false } method)
                Assert.Equal(NullabilityState.NotNull, nullability.Create(method.ReturnParameter).ReadState);
        }
    }

    private static void AssertMembers<T>(params string[] expected)
        => AssertMembers(typeof(T), expected);

    private static void AssertMembers(Type type, params string[] expected)
    {
        var actual = type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(member => member.MemberType is MemberTypes.Constructor or MemberTypes.Method or MemberTypes.Property or MemberTypes.Event)
            .Where(member => member is not MethodInfo method || !method.IsSpecialName)
            .Select(member => $"{member.MemberType}:{member.Name}")
            .Order(StringComparer.Ordinal);
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual);
    }

    private static int Count(string value, string needle) =>
        (value.Length - value.Replace(needle, string.Empty, StringComparison.Ordinal).Length) / needle.Length;

    private static string Repo(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Mosaica.slnx")))
            directory = directory.Parent;
        return Path.Combine(directory?.FullName ?? throw new DirectoryNotFoundException(), relativePath);
    }

    private static string CallableSignature(MethodBase method) =>
        $"{method.DeclaringType!.Name}.{method.Name}({string.Join(',', method.GetParameters().Select(parameter => parameter.Name))})";
}
