using System.Text;
using System.Reflection;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

PublicGraphGuard.Verify([
    typeof(MapModel).Assembly,
    typeof(LngLat).Assembly,
    typeof(StyleDocumentContext).Assembly,
    typeof(StyleRuntimeBinding).Assembly,
]);
PublicGraphGuard.VerifyTypeShape(typeof(Dictionary<string, List<RecursiveConstraint<RecursiveNode>>>));

var adapter = new ProbeAdapter();
await using var model = new MapModel(adapter,
    new MapCamera(new LngLat(139.75, 35.68), 3.25), new MapViewport(320.5, 240.25, 1.5));
var callbacks = 0;
model.SnapshotChanged += (_, _) => callbacks++;
var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(
    "{\"version\":8,\"sources\":{\"a\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"l\",\"type\":\"line\",\"source\":\"a\",\"source-layer\":\"r\"}]}"), new StyleBaseLocation("probe"));
var notRequired = new AttributionDeclarationInput(AttributionInputKind.Caller, 0,
    AttributionDeclaration.NotRequired("public probe"));
var source = new ProbeSource();
var content = new MapContent([
        MapSourceBinding.CreateCaller(source, context.Style, "a", "public-probe",
            AttributionResourceOriginKind.Caller, [notRequired])],
    MapStyleBinding.Create(context.Style, [notRequired]),
    new StyleRuntimeBinding(context, new ProbeResolver()), Array.Empty<MapAssetBinding>(),
    AttributionPolicy.RequireResolved);
model.SetContent(content);
await model.StartAsync();
model.SetCamera(new MapCamera(new LngLat(140.125, 36.5), 4.75));
model.SetViewport(new MapViewport(640.25, 480.5, 1.25));
await model.StopAsync();
if (adapter.ApplyCount < 1 || adapter.StopCount != 1 || callbacks < 4 || model.Snapshot.Revision < 3
    || model.Snapshot.IsRunning || model.Snapshot.Content is null)
    throw new InvalidOperationException("Public lifecycle evidence was incomplete.");
var project = File.ReadAllText(Path.Combine(Environment.CurrentDirectory, "src", "Mosaica.Control", "Mosaica.Control.csproj"));
if (!project.Contains("<IsPackable>false</IsPackable>", StringComparison.Ordinal)
    || project.Split("<ProjectReference", StringSplitOptions.None).Length - 1 != 3)
    throw new InvalidOperationException("Control project boundary changed.");
Console.Write("PUBLIC_CONTROL_PROBE_OK schema=1\n");

sealed class ProbeAdapter : IMapPresentationAdapter
{
    public event EventHandler<MapFrameInvalidatedEventArgs>? FrameInvalidated { add { } remove { } }
    public event EventHandler<MapCameraRequestedEventArgs>? CameraRequested { add { } remove { } }
    public event EventHandler<MapViewportRequestedEventArgs>? ViewportRequested { add { } remove { } }
    public int ApplyCount { get; private set; }
    public int StopCount { get; private set; }
    public ValueTask ApplyAsync(MapSnapshot snapshot, CancellationToken cancellationToken) { ApplyCount++; return ValueTask.CompletedTask; }
    public ValueTask StopAsync(CancellationToken cancellationToken) { StopCount++; return ValueTask.CompletedTask; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class ProbeResolver : IStyleAssetResolver
{
    public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
}

sealed class ProbeSource : IMvtTileSource
{
    public MvtTileSourceDescriptor Descriptor { get; } = new("a", new TilePyramidSpec(0, 30, false));
    public ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken) =>
        ValueTask.FromResult<MvtFetchResult>(MvtFetchResult.FromData(tile, [1]));
}

class RecursiveConstraint<T> where T : RecursiveConstraint<T> { }
sealed class RecursiveNode : RecursiveConstraint<RecursiveNode> { }

static class PublicGraphGuard
{
    private static readonly string[] ProjectAssemblies =
        ["Mosaica.Control", "Mosaica.Core", "Mosaica.Style", "Mosaica.Rendering"];
    private static readonly string[] ForbiddenNamespaceRoots =
        ["Avalonia", "System.Windows", "SkiaSharp", "System.Reflection.Emit"];
    private static readonly string[] ForbiddenAssemblyRoots =
        ["Avalonia", "PresentationFramework", "PresentationCore", "WindowsBase", "SkiaSharp"];
    private static readonly HashSet<string> ForbiddenTypeNames = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.RequiresDynamicCodeAttribute",
        "System.Diagnostics.CodeAnalysis.DynamicDependencyAttribute",
        "System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembersAttribute",
        "System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute",
        "Avalonia.Threading.Dispatcher",
        "System.Windows.Threading.Dispatcher",
    };

    internal static void Verify(IEnumerable<Assembly> roots)
    {
        var scanner = new Scanner();
        foreach (var assembly in roots.Distinct())
        {
            scanner.VisitAssemblyReferences(assembly);
            foreach (var type in assembly.GetExportedTypes()) scanner.VisitType(type);
            scanner.VisitAttributes(assembly.GetCustomAttributesData());
        }
    }

    internal static void VerifyTypeShape(Type type) => new Scanner().VisitType(type);

    private sealed class Scanner
    {
        private readonly HashSet<Type> _types = [];
        private readonly HashSet<string> _assemblies = new(StringComparer.Ordinal);

        internal void VisitAssemblyReferences(Assembly assembly)
        {
            var identity = assembly.GetName().Name ?? throw new InvalidOperationException("Assembly identity is missing.");
            CheckAssembly(identity);
            if (!_assemblies.Add(assembly.FullName ?? identity)) return;
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                CheckAssembly(reference.Name ?? throw new InvalidOperationException("Referenced assembly identity is missing."));
                VisitAssemblyReferences(Assembly.Load(reference));
            }
        }

        internal void VisitType(Type? type)
        {
            if (type is null) return;
            if (!_types.Add(type)) return;
            CheckType(type);
            if (type.HasElementType) VisitType(type.GetElementType());
            foreach (var argument in type.GetGenericArguments())
            {
                VisitType(argument);
                if (argument.IsGenericParameter)
                    foreach (var constraint in argument.GetGenericParameterConstraints()) VisitType(constraint);
            }
            if (!ProjectAssemblies.Contains(type.Assembly.GetName().Name, StringComparer.Ordinal)) return;
            VisitType(type.BaseType);
            foreach (var item in type.GetInterfaces()) VisitType(item);
            VisitAttributes(type.GetCustomAttributesData());
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (var field in type.GetFields(flags))
            {
                VisitType(field.FieldType);
                VisitAttributes(field.GetCustomAttributesData());
            }
            foreach (var property in type.GetProperties(flags))
            {
                VisitType(property.PropertyType);
                foreach (var parameter in property.GetIndexParameters()) VisitParameter(parameter);
                VisitAttributes(property.GetCustomAttributesData());
            }
            foreach (var eventInfo in type.GetEvents(flags))
            {
                VisitType(eventInfo.EventHandlerType);
                VisitAttributes(eventInfo.GetCustomAttributesData());
            }
            foreach (var constructor in type.GetConstructors(flags)) VisitMethod(constructor);
            foreach (var method in type.GetMethods(flags)) VisitMethod(method);
        }

        private void VisitMethod(MethodBase method)
        {
            if (method is MethodInfo info)
            {
                VisitType(info.ReturnType);
                VisitParameter(info.ReturnParameter);
            }
            if (method is MethodInfo genericMethod && genericMethod.IsGenericMethod)
                foreach (var argument in genericMethod.GetGenericArguments())
                {
                    VisitType(argument);
                    if (argument.IsGenericParameter)
                        foreach (var constraint in argument.GetGenericParameterConstraints()) VisitType(constraint);
                    VisitAttributes(argument.GetCustomAttributesData());
                }
            foreach (var parameter in method.GetParameters()) VisitParameter(parameter);
            VisitAttributes(method.GetCustomAttributesData());
        }

        private void VisitParameter(ParameterInfo parameter)
        {
            VisitType(parameter.ParameterType);
            VisitAttributes(parameter.GetCustomAttributesData());
        }

        internal void VisitAttributes(IEnumerable<CustomAttributeData> attributes)
        {
            foreach (var attribute in attributes)
            {
                VisitAttributeType(attribute.AttributeType);
                foreach (var argument in attribute.ConstructorArguments) VisitAttributeArgument(argument);
                foreach (var argument in attribute.NamedArguments) VisitAttributeArgument(argument.TypedValue);
            }
        }

        private void VisitAttributeArgument(CustomAttributeTypedArgument argument)
        {
            VisitAttributeType(argument.ArgumentType);
            if (argument.Value is Type type) VisitType(type);
            if (argument.Value is IEnumerable<CustomAttributeTypedArgument> items)
                foreach (var item in items) VisitAttributeArgument(item);
        }

        private void VisitAttributeType(Type type)
        {
            VisitType(type);
        }

        private static void CheckAssembly(string identity)
        {
            if (ForbiddenAssemblyRoots.Any(root => identity.Equals(root, StringComparison.Ordinal)
                || identity.StartsWith(root + ".", StringComparison.Ordinal)))
                throw new InvalidOperationException("Forbidden assembly identity: " + identity);
        }

        private static void CheckType(Type type)
        {
            CheckAssembly(type.Assembly.GetName().Name ?? "");
            var fullName = type.FullName;
            if (type == typeof(IntPtr) || type == typeof(UIntPtr)
                || typeof(System.Runtime.InteropServices.SafeHandle).IsAssignableFrom(type))
                throw new InvalidOperationException("Forbidden native handle identity: " + (fullName ?? type.Name));
            if (fullName is not null && ForbiddenTypeNames.Contains(fullName))
                throw new InvalidOperationException("Forbidden type identity: " + fullName);
            var typeNamespace = type.Namespace;
            if (typeNamespace is not null && ForbiddenNamespaceRoots.Any(root =>
                typeNamespace.Equals(root, StringComparison.Ordinal) || typeNamespace.StartsWith(root + ".", StringComparison.Ordinal)))
                throw new InvalidOperationException("Forbidden namespace identity: " + typeNamespace);
            if (type.Name is "NativeHandle" or "Dispatcher")
                throw new InvalidOperationException("Forbidden type identity: " + (fullName ?? type.Name));
        }
    }
}
