using System.Reflection;
using System.Diagnostics.CodeAnalysis;
using Mosaica.Core;
using Mosaica.Rendering;
using Mosaica.Style;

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
        Assert.DoesNotContain("SpriteAssetManager", exportedNames);
        Assert.DoesNotContain("SpriteAtlas", exportedNames);
        Assert.DoesNotContain("SpriteImageSlice", exportedNames);
        Assert.DoesNotContain("SpriteIndexDecoder", exportedNames);
        Assert.DoesNotContain("SpritePngDecoder", exportedNames);
    }

    [Fact]
    public void SpriteAssetImplementationRemainsBackendAndCacheIndependent()
    {
        var assembly = typeof(ScreenProjector).Assembly;
        foreach (var name in new[] { "SpriteAssetManager", "SpriteAtlas", "SpriteImageSlice", "SpriteIndexDecoder", "SpritePngDecoder" })
        {
            var type = assembly.GetType($"Mosaica.Rendering.{name}", throwOnError: true)!;
            Assert.False(type.IsPublic);
            Assert.DoesNotContain(
                type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static),
                member => member.ToString()?.Contains("SkiaSharp", StringComparison.Ordinal) == true);
        }
        Assert.DoesNotContain(
            assembly.GetReferencedAssemblies(),
            reference => reference.Name is "SkiaSharp" or "SixLabors.ImageSharp" or "System.Drawing.Common");
    }

    [Fact]
    public void RenderingExportedTopLevelTypesMatchTheApprovedAllowlist()
    {
        var expected = new[]
        {
            typeof(PreparedTileLease<>),
            typeof(ITilePreparer<>),
            typeof(RenderBackendKind),
            typeof(PreparedTileKey),
            typeof(PhysicalPoint),
            typeof(PhysicalRect),
            typeof(ScreenPoint),
            typeof(IRenderSurface),
            typeof(IRenderFrame),
            typeof(IPreparedDrawable),
            typeof(IPreparedTile),
            typeof(ITileRenderer<,,>),
            typeof(RenderInputPoint),
            typeof(IScreenProjector),
            typeof(IRuntimeDiagnosticSink),
            typeof(RuntimeAssetRequestIdentity),
            typeof(RuntimeDiagnosticEvent),
            typeof(RuntimeDiagnosticEntry),
            typeof(RuntimeDiagnosticCollector),
            typeof(RenderMath),
            typeof(ScreenProjector),
            typeof(TileLoadOutcomeKind),
            typeof(TileLoadOutcome),
            typeof(TileAcquireResult<>),
            typeof(TileSnapshotItem),
            typeof(TileLoadRequest),
            typeof(TileLoadCoordinatorOptions),
            typeof(TileSnapshotHandle<>),
            typeof(TileLoadCoordinator<>),
            typeof(LabelFrameItem<>),
            typeof(ILabelFramePlanner<>),
            typeof(ResolvedLabelFramePlan<>),
            typeof(LabelPlacementResult),
            typeof(LabelGlyphDrawCommand),
            typeof(ILabelRenderer<,>),
            typeof(StyleRuntimeBinding),
        };
        var actual = typeof(ScreenProjector).Assembly
            .GetExportedTypes()
            .Where(type => !type.IsNested)
            .ToArray();

        Assert.Equal(
            expected.Select(type => type.FullName).OrderBy(name => name, StringComparer.Ordinal),
            actual.Select(type => type.FullName).OrderBy(name => name, StringComparer.Ordinal));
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
    public void RuntimeDiagnosticPublicTypesHaveTheApprovedShape()
    {
        AssertTypeDefinition(typeof(RuntimeDiagnosticCollector), isInterface: false, isSealed: true, baseType: typeof(object));
        AssertTypeDefinition(typeof(IRuntimeDiagnosticSink), isInterface: true, isSealed: false, baseType: null);
        AssertTypeDefinition(typeof(RuntimeDiagnosticEvent), isInterface: false, isSealed: true, baseType: typeof(object));
        AssertTypeDefinition(typeof(RuntimeDiagnosticEntry), isInterface: false, isSealed: true, baseType: typeof(object));
        AssertTypeDefinition(
            typeof(RuntimeAssetRequestIdentity),
            isInterface: false,
            isSealed: true,
            baseType: typeof(object),
            typeof(IEquatable<RuntimeAssetRequestIdentity>));

        var collectorConstructors = VisibleConstructors(typeof(RuntimeDiagnosticCollector));
        var collectorConstructor = Assert.Single(collectorConstructors);
        Assert.True(collectorConstructor.IsPublic);
        Assert.False(collectorConstructor.IsFamily);
        Assert.False(collectorConstructor.IsFamilyOrAssembly);
        Assert.Equal(
            [typeof(CompiledStyle), typeof(IRuntimeDiagnosticSink)],
            collectorConstructor.GetParameters().Select(parameter => parameter.ParameterType));
        Assert.Equal(["style", "sink"], collectorConstructor.GetParameters().Select(parameter => parameter.Name));
        Assert.False(collectorConstructor.GetParameters()[0].IsOptional);
        Assert.True(collectorConstructor.GetParameters()[1].IsOptional);
        Assert.Null(collectorConstructor.GetParameters()[1].DefaultValue);

        Assert.Empty(VisibleConstructors(typeof(IRuntimeDiagnosticSink)));
        Assert.Empty(VisibleConstructors(typeof(RuntimeDiagnosticEvent)));
        Assert.Empty(VisibleConstructors(typeof(RuntimeDiagnosticEntry)));
        Assert.Empty(VisibleConstructors(typeof(RuntimeAssetRequestIdentity)));

        AssertExactPublicMembers(
            typeof(RuntimeDiagnosticCollector),
            MethodShape(nameof(RuntimeDiagnosticCollector.GetSnapshot), typeof(IReadOnlyList<RuntimeDiagnosticEntry>)),
            PropertyShape(nameof(RuntimeDiagnosticCollector.StyleRevision), typeof(long)));
        AssertExactPublicMembers(
            typeof(IRuntimeDiagnosticSink),
            MethodShape(nameof(IRuntimeDiagnosticSink.Report), typeof(void), ("event", typeof(RuntimeDiagnosticEvent))));
        AssertExactPublicMembers(
            typeof(RuntimeDiagnosticEvent),
            PropertyShape(nameof(RuntimeDiagnosticEvent.AssetRequest), typeof(RuntimeAssetRequestIdentity)),
            PropertyShape(nameof(RuntimeDiagnosticEvent.Diagnostic), typeof(StyleDiagnostic)));
        AssertExactPublicMembers(
            typeof(RuntimeDiagnosticEntry),
            PropertyShape(nameof(RuntimeDiagnosticEntry.AssetRequest), typeof(RuntimeAssetRequestIdentity)),
            PropertyShape(nameof(RuntimeDiagnosticEntry.Diagnostic), typeof(StyleDiagnostic)),
            PropertyShape(nameof(RuntimeDiagnosticEntry.FirstSeen), typeof(DateTimeOffset)),
            PropertyShape(nameof(RuntimeDiagnosticEntry.NotificationCount), typeof(long)),
            PropertyShape(nameof(RuntimeDiagnosticEntry.OccurrenceCount), typeof(long)),
            PropertyShape(nameof(RuntimeDiagnosticEntry.SuppressedCount), typeof(long)));
        AssertExactPublicMembers(
            typeof(RuntimeAssetRequestIdentity),
            MethodShape(nameof(RuntimeAssetRequestIdentity.Equals), typeof(bool), ("other", typeof(RuntimeAssetRequestIdentity))),
            MethodShape(nameof(RuntimeAssetRequestIdentity.Equals), typeof(bool), ("obj", typeof(object))),
            MethodShape(nameof(RuntimeAssetRequestIdentity.GetHashCode), typeof(int)),
            PropertyShape(nameof(RuntimeAssetRequestIdentity.FontStack), typeof(IReadOnlyList<string>)),
            PropertyShape(nameof(RuntimeAssetRequestIdentity.Range), typeof(string)));

        foreach (var type in new[]
                 {
                     typeof(RuntimeDiagnosticCollector),
                     typeof(IRuntimeDiagnosticSink),
                     typeof(RuntimeDiagnosticEvent),
                     typeof(RuntimeDiagnosticEntry),
                     typeof(RuntimeAssetRequestIdentity),
                 })
        {
            var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            Assert.DoesNotContain(properties, property => property.SetMethod is not null);
            Assert.DoesNotContain(
                type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly),
                method => method.IsSpecialName && method.Name.StartsWith("op_", StringComparison.Ordinal));
            Assert.DoesNotContain(
                type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic),
                nested => nested.IsNestedPublic || nested.IsNestedFamily || nested.IsNestedFamORAssem);
        }
    }

    [Fact]
    public void RuntimeDiagnosticPublicNullabilityIsExplicitAndStable()
    {
        var nullability = new NullabilityInfoContext();
        var collectorConstructor = typeof(RuntimeDiagnosticCollector).GetConstructors(BindingFlags.Public | BindingFlags.Instance).Single();
        var collectorParameters = collectorConstructor.GetParameters();
        Assert.Equal(NullabilityState.NotNull, nullability.Create(collectorParameters[0]).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(collectorParameters[1]).ReadState);

        var snapshot = typeof(RuntimeDiagnosticCollector).GetMethod(nameof(RuntimeDiagnosticCollector.GetSnapshot))!;
        var snapshotNullability = nullability.Create(snapshot.ReturnParameter);
        Assert.Equal(NullabilityState.NotNull, snapshotNullability.ReadState);
        Assert.Equal(NullabilityState.NotNull, snapshotNullability.GenericTypeArguments[0].ReadState);

        var report = typeof(IRuntimeDiagnosticSink).GetMethod(nameof(IRuntimeDiagnosticSink.Report))!;
        Assert.Equal(NullabilityState.NotNull, nullability.Create(report.GetParameters()[0]).ReadState);

        var diagnostic = typeof(RuntimeDiagnosticEvent).GetProperty(nameof(RuntimeDiagnosticEvent.Diagnostic))!;
        var asset = typeof(RuntimeDiagnosticEvent).GetProperty(nameof(RuntimeDiagnosticEvent.AssetRequest))!;
        Assert.Equal(NullabilityState.NotNull, nullability.Create(diagnostic).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(asset).ReadState);

        var entryDiagnostic = typeof(RuntimeDiagnosticEntry).GetProperty(nameof(RuntimeDiagnosticEntry.Diagnostic))!;
        var entryAsset = typeof(RuntimeDiagnosticEntry).GetProperty(nameof(RuntimeDiagnosticEntry.AssetRequest))!;
        Assert.Equal(NullabilityState.NotNull, nullability.Create(entryDiagnostic).ReadState);
        Assert.Equal(NullabilityState.Nullable, nullability.Create(entryAsset).ReadState);

        var identity = typeof(RuntimeAssetRequestIdentity);
        var fontStack = identity.GetProperty(nameof(RuntimeAssetRequestIdentity.FontStack))!;
        var range = identity.GetProperty(nameof(RuntimeAssetRequestIdentity.Range))!;
        Assert.Equal(NullabilityState.NotNull, nullability.Create(fontStack).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(fontStack).GenericTypeArguments[0].ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(range).ReadState);
        var equals = identity.GetMethod(nameof(RuntimeAssetRequestIdentity.Equals), [typeof(RuntimeAssetRequestIdentity)])!;
        Assert.Equal(NullabilityState.Nullable, nullability.Create(equals.GetParameters()[0]).ReadState);
        var objectEquals = identity.GetMethod(nameof(RuntimeAssetRequestIdentity.Equals), [typeof(object)])!;
        Assert.Equal(NullabilityState.Nullable, nullability.Create(objectEquals.GetParameters()[0]).ReadState);
    }

    [Fact]
    public void RenderInputPointCannotBeExternallyDerived()
    {
        var constructor = typeof(RenderInputPoint).GetConstructors(
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Single();

        Assert.True(constructor.IsFamilyAndAssembly);
    }

    private static void AssertTypeDefinition(
        Type type,
        bool isInterface,
        bool isSealed,
        Type? baseType,
        params Type[] interfaces)
    {
        Assert.Equal(isInterface, type.IsInterface);
        Assert.Equal(!isInterface, type.IsClass);
        Assert.Equal(isSealed, type.IsSealed);
        Assert.Equal(baseType, type.BaseType);
        Assert.Equal(
            interfaces.OrderBy(interfaceType => interfaceType.FullName, StringComparer.Ordinal),
            type.GetInterfaces().OrderBy(interfaceType => interfaceType.FullName, StringComparer.Ordinal));
    }

    private static ConstructorInfo[] VisibleConstructors(Type type) =>
        type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(constructor => constructor.IsPublic || constructor.IsFamily || constructor.IsFamilyOrAssembly)
            .ToArray();

    private static void AssertExactPublicMembers(Type type, params string[] expected)
    {
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
        var propertyAccessors = properties
            .SelectMany(property => new[] { property.GetMethod, property.SetMethod })
            .Where(method => method is not null)
            .Cast<MethodInfo>()
            .ToHashSet();
        var events = type.GetEvents(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
        var eventAccessors = events
            .SelectMany(@event => new[] { @event.AddMethod, @event.RemoveMethod, @event.RaiseMethod })
            .Where(method => method is not null)
            .Cast<MethodInfo>()
            .ToHashSet();
        var actual = properties.Select(PropertyShape)
            .Concat(events.Select(EventShape))
            .Concat(type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(FieldShape))
            .Concat(type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(method => !propertyAccessors.Contains(method) && !eventAccessors.Contains(method))
                .Select(MethodShape))
            .OrderBy(member => member, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expected.OrderBy(member => member, StringComparer.Ordinal), actual);
    }

    private static string MethodShape(string name, Type returnType, params (string Name, Type Type)[] parameters) =>
        $"method:{name}({string.Join(',', parameters.Select(parameter => $"{parameter.Name}:{TypeDisplay(parameter.Type)}"))}):{TypeDisplay(returnType)}:static=false:generic=0";

    private static string MethodShape(MethodInfo method) =>
        $"method:{method.Name}({string.Join(',', method.GetParameters().Select(parameter => $"{parameter.Name}:{TypeDisplay(parameter.ParameterType)}"))}):{TypeDisplay(method.ReturnType)}:static={method.IsStatic.ToString().ToLowerInvariant()}:generic={method.GetGenericArguments().Length}";

    private static string PropertyShape(string name, Type propertyType) =>
        $"property:{name}:{TypeDisplay(propertyType)}:index=:static=false:get=true:set=false";

    private static string PropertyShape(PropertyInfo property) =>
        $"property:{property.Name}:{TypeDisplay(property.PropertyType)}:index={string.Join(',', property.GetIndexParameters().Select(parameter => $"{parameter.Name}:{TypeDisplay(parameter.ParameterType)}"))}:static={(property.GetMethod?.IsStatic == true).ToString().ToLowerInvariant()}:get={(property.GetMethod?.IsPublic == true).ToString().ToLowerInvariant()}:set={(property.SetMethod?.IsPublic == true).ToString().ToLowerInvariant()}";

    private static string FieldShape(FieldInfo field) =>
        $"field:{field.Name}:{TypeDisplay(field.FieldType)}:static={field.IsStatic.ToString().ToLowerInvariant()}";

    private static string EventShape(EventInfo @event) =>
        $"event:{@event.Name}:{TypeDisplay(@event.EventHandlerType!)}:static={(@event.AddMethod?.IsStatic == true).ToString().ToLowerInvariant()}:add={(@event.AddMethod?.IsPublic == true).ToString().ToLowerInvariant()}:remove={(@event.RemoveMethod?.IsPublic == true).ToString().ToLowerInvariant()}";

    private static string TypeDisplay(Type type)
    {
        if (type.IsArray)
        {
            return $"{TypeDisplay(type.GetElementType()!)}[]";
        }

        if (!type.IsGenericType)
        {
            return type.FullName ?? type.Name;
        }

        var name = type.GetGenericTypeDefinition().FullName ?? type.GetGenericTypeDefinition().Name;
        var tick = name.IndexOf('`');
        if (tick >= 0)
        {
            name = name[..tick];
        }

        return $"{name}<{string.Join(',', type.GetGenericArguments().Select(TypeDisplay))}>";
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

    [Fact]
    public void PreparedSymbolTypesRemainInternalAndViewportFree()
    {
        var assembly = typeof(ScreenProjector).Assembly;
        foreach (var name in new[]
                 {
                     "PreparedLabelIdentity", "PreparedLabelData", "PreparedTextData",
                     "PreparedGlyphRequest", "PreparedIconValue", "PreparedSymbolTileData",
                     "PreparedDeferredSymbolData", "DeferredGeometryKind",
                     "VisiblePreparedSymbolTile", "PointLabelFrameResult", "PointTextCandidate",
                     "PointTextLayout", "PositionedGlyph", "PointLabelCandidatePlanner",
                     "PointLabelCandidatePlannerTestHooks", "PointLabelOrderMode", "FrameCapability",
                     "SymbolPreparationRuntime", "PointTextLabelFramePlanner`1", "LabelFramePlannerTestHooks",
                 })
        {
            var type = assembly.GetType($"Mosaica.Rendering.{name}", throwOnError: true)!;
            Assert.False(type.IsPublic);
            Assert.DoesNotContain(type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static),
                property => property.PropertyType.FullName?.Contains("SkiaSharp", StringComparison.Ordinal) == true);
        }

        var label = assembly.GetType("Mosaica.Rendering.PreparedLabelData", throwOnError: true)!;
        Assert.DoesNotContain(label.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
            property => property.Name is "WorldXY" or "ScreenPoint" or "CollisionBounds" or "GlyphRecord"
                or "Bitmap" or "PixelSize" or "TextSize" or "Placement" or "SortKey");
    }

    [Fact]
    public void CompiledLayerRetainsOriginalDocumentLayerIndexAcrossSkippedLayers()
    {
        var style = StyleDocumentContext.Load(
            "{\"version\":8,\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"skip\",\"type\":\"unsupported\"},{\"id\":\"symbol\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\"}]}"u8,
            new StyleBaseLocation("base"));
        var layer = Assert.Single(style.Style.Layers);
        var property = typeof(CompiledLayer).GetProperty("DocumentLayerIndex", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(property);
        Assert.Equal(1, property!.GetValue(layer));
    }
}
