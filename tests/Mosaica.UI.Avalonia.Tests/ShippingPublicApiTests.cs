using System.Globalization;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;
#if MOSAICA_PACKAGE_PROBE
using Assert = S7bProbe.ProbeAssert;
#endif

namespace Mosaica.UI.Avalonia.Tests;

public sealed class ShippingPublicApiTests
{
    // S7a blueprint C1–C9. The output is compared to this list, never used to generate it.
    private static readonly (string Assembly, string Types)[] Shipments =
    [
        ("Core", "LngLat"),
        ("Style", ""), ("Rendering", ""), ("Rendering.Skia", ""),
        ("Control", "MapModel MapCamera AttributionSnapshot AttributionEntry AttributionLink AttributionLinkKind AttributionSourceGap AttributionSourceGapReason MapOverlay MapMarker MapPolyline MapPolygon MapOverlayColor MapOverlayLineCap MapOverlayLineJoin MapMarkerAnchor MapMarkerIcon MapMarkerText MapClickedEventArgs MapLoadState MapLoadFailureKind MapLoadProblem MapLoadFailure MapLoadStateChangedEventArgs MapCameraChangedEventArgs"),
        ("PmTiles", ""), ("PmTiles.Io", ""), ("PmTiles.Http", ""),
        ("Core.Http", ""), ("Style.Http", ""), ("Control.Http", ""), ("Control.PmTiles", ""),
        ("Hosting.Skia", "MapStyle MapStyleSkippedSource MapStyleSkippedLayer MapStyleSkipReason MapStyleLoadOptions IMapResourceResolver MapRangeSource MapResourceKind MapCustomAttribution MapStyleLoadException"),
        ("UI.Avalonia", "MapControl AttributionDisplayMode"),
    ];

    private static string Record(string name) => $"Boolean Equals(Object obj);Int32 GetHashCode();String ToString();Boolean Equals({name} other);static Boolean op_Equality({name} left,{name} right);static Boolean op_Inequality({name} left,{name} right);";
    private static string Equatable(string name) => $"Boolean Equals(Object? obj);Int32 GetHashCode();Boolean Equals({name}? other);";

    private static readonly Dictionary<string, string> Members = new(StringComparer.Ordinal)
    {
        ["LngLat"] = ".ctor(Double Longitude,Double Latitude);Double Longitude {get;init};Double Latitude {get;init};Void Deconstruct(out Double Longitude,out Double Latitude);" + Record("LngLat"),
        ["MapCamera"] = ".ctor(LngLat center,Double zoom);LngLat Center {get};Double Zoom {get};" + Record("MapCamera"),
        ["MapModel"] = "MapCamera Camera {get};UInt64 SetCamera(MapCamera value);UInt64 AddOverlay(MapOverlay overlay);UInt64 UpdateOverlay(MapOverlay overlay);UInt64 RemoveOverlay(String id);UInt64 ReplaceOverlays(IReadOnlyList<MapOverlay> overlays);IReadOnlyList<MapOverlay> HitTest(Double x,Double y,Double tolerance=0);event EventHandler<MapClickedEventArgs>? Clicked;Nullable<MapLoadState> LoadState {get};IReadOnlyList<MapLoadFailure> LoadFailures {get};event EventHandler<MapLoadStateChangedEventArgs>? LoadStateChanged;event EventHandler<MapCameraChangedEventArgs>? CameraChanged",
        ["AttributionSnapshot"] = "UInt64 Revision {get};IReadOnlyList<AttributionEntry> Entries {get};AttributionEntry? SupplementalEntry {get};IReadOnlyList<AttributionSourceGap> SourceGaps {get}",
        ["AttributionEntry"] = ".ctor(String providerId,String displayText,IReadOnlyList<AttributionLink> links);String ProviderId {get};String DisplayText {get};IReadOnlyList<AttributionLink> Links {get};" + Equatable("AttributionEntry"),
        ["AttributionLink"] = ".ctor(AttributionLinkKind kind,String label,Uri uri);AttributionLinkKind Kind {get};String Label {get};Uri Uri {get};" + Equatable("AttributionLink"),
        ["AttributionLinkKind"] = EnumFields("Origin License Terms Provider"),
        ["AttributionSourceGap"] = "String SourceId {get};AttributionSourceGapReason Reason {get}",
        ["AttributionSourceGapReason"] = EnumFields("Missing Unreadable"),
        ["MapOverlay"] = "String Id {get};Boolean IsVisible {get};Int32 ZIndex {get}",
        ["MapMarker"] = ".ctor(String id,LngLat position,MapOverlayColor fillColor,Double diameter=16,MapMarkerAnchor anchor=Center,Boolean isVisible=True,Int32 zIndex=0,Nullable<MapOverlayColor> strokeColor=null,Double strokeWidth=0);.ctor(String id,LngLat position,MapOverlayColor fillColor,MapMarkerIcon? icon,MapMarkerText? text,Double diameter=16,MapMarkerAnchor anchor=Center,Boolean isVisible=True,Int32 zIndex=0,Nullable<MapOverlayColor> strokeColor=null,Double strokeWidth=0);LngLat Position {get};MapMarkerAnchor Anchor {get};MapOverlayColor FillColor {get};Nullable<MapOverlayColor> StrokeColor {get};Double StrokeWidth {get};Double Diameter {get};MapMarkerIcon? Icon {get};MapMarkerText? Text {get}",
        ["MapPolyline"] = ".ctor(String id,IReadOnlyList<LngLat> points,MapOverlayColor color,Double width,Double opacity=1,MapOverlayLineJoin lineJoin=Round,MapOverlayLineCap lineCap=Round,Boolean isVisible=True,Int32 zIndex=0);IReadOnlyList<LngLat> Points {get};MapOverlayColor Color {get};Double Width {get};Double Opacity {get};MapOverlayLineJoin LineJoin {get};MapOverlayLineCap LineCap {get}",
        ["MapPolygon"] = ".ctor(String id,IReadOnlyList<LngLat> exterior,IReadOnlyList<IReadOnlyList<LngLat>> holes,MapOverlayColor fillColor,Double fillOpacity=1,Nullable<MapOverlayColor> outlineColor=null,Double outlineWidth=0,Double outlineOpacity=1,MapOverlayLineJoin outlineJoin=Round,Boolean isVisible=True,Int32 zIndex=0);IReadOnlyList<LngLat> Exterior {get};IReadOnlyList<IReadOnlyList<LngLat>> Holes {get};MapOverlayColor FillColor {get};Double FillOpacity {get};Nullable<MapOverlayColor> OutlineColor {get};Double OutlineWidth {get};Double OutlineOpacity {get};MapOverlayLineJoin OutlineJoin {get}",
        ["MapOverlayColor"] = ".ctor(Byte Red,Byte Green,Byte Blue,Byte Alpha);Byte Red {get;init};Byte Green {get;init};Byte Blue {get;init};Byte Alpha {get;init};Void Deconstruct(out Byte Red,out Byte Green,out Byte Blue,out Byte Alpha);" + Record("MapOverlayColor"),
        ["MapOverlayLineCap"] = EnumFields("Butt Round Square"),
        ["MapOverlayLineJoin"] = EnumFields("Miter Round Bevel"),
        ["MapMarkerAnchor"] = EnumFields("Center Top TopRight Right BottomRight Bottom BottomLeft Left TopLeft"),
        ["MapMarkerIcon"] = ".ctor(ReadOnlySpan<Byte> png,Double width,Double height);Double Width {get};Double Height {get}",
        ["MapMarkerText"] = ".ctor(String value,MapOverlayColor color,Double fontSize=14);String Value {get};MapOverlayColor Color {get};Double FontSize {get}",
        ["MapClickedEventArgs"] = "LngLat Location {get};IReadOnlyList<MapOverlay> Overlays {get}",
        ["MapLoadState"] = EnumFields("Loading Loaded PartiallyLoaded Failed"),
        ["MapLoadFailureKind"] = EnumFields("Style Source PmTilesResolution Tile Glyph Sprite Rendering"),
        ["MapLoadProblem"] = EnumFields("Unspecified NotFound AccessDenied Unavailable InvalidContent InvalidStyle UnsupportedStyleVersion UnsupportedSourceType MultipleTileUrls InsecureTileJsonUrl UndefinedSource"),
        ["MapLoadFailure"] = "MapLoadFailureKind Kind {get};MapLoadProblem Problem {get};String? SourceId {get};String Reason {get}",
        ["MapLoadStateChangedEventArgs"] = "MapLoadState State {get};IReadOnlyList<MapLoadFailure> Failures {get}",
        ["MapCameraChangedEventArgs"] = "MapCamera Previous {get};MapCamera Current {get}",
        ["MapStyle"] = "IReadOnlyList<MapStyleSkippedSource> SkippedSources {get};IReadOnlyList<MapStyleSkippedLayer> SkippedLayers {get};static ValueTask<MapStyle> LoadAsync(Uri styleUri,MapStyleLoadOptions? options=null,CancellationToken cancellationToken=default);static ValueTask<MapStyle> LoadFileAsync(String absolutePath,MapStyleLoadOptions? options=null,CancellationToken cancellationToken=default);static MapStyle Parse(String json,Uri? baseUri=null,MapStyleLoadOptions? options=null)",
        ["MapStyleSkippedSource"] = "String SourceId {get};String SourceType {get};MapStyleSkipReason Reason {get};String JsonPath {get}",
        ["MapStyleSkippedLayer"] = "String LayerId {get};Int32 LayerIndex {get};String LayerType {get};MapStyleSkipReason Reason {get};String JsonPath {get}",
        ["MapStyleSkipReason"] = EnumFields("UnsupportedSourceType UnsupportedLayerType UnsupportedFeature InvalidValue UndefinedSource SourceSkipped Other"),
        ["MapStyleLoadOptions"] = ".ctor();MapCustomAttribution? CustomAttribution {get;init};IMapResourceResolver? ResourceResolver {get;init};HttpClient? HttpClient {get;init};Func<String,Uri?>? MapResourceUri {get;init}",
        ["IMapResourceResolver"] = "ValueTask<HttpResponseMessage?> FetchAsync(MapResourceKind kind,HttpRequestMessage request,CancellationToken cancellationToken);ValueTask<MapRangeSource?> OpenRangeAsync(MapResourceKind kind,Uri uri,CancellationToken cancellationToken)",
        ["MapRangeSource"] = ".ctor(Int64 length,Func<Int64,Memory<Byte>,CancellationToken,ValueTask<Int32>> readAsync,IAsyncDisposable? owner=null);Int64 Length {get};ValueTask<Int32> ReadAsync(Int64 offset,Memory<Byte> destination,CancellationToken cancellationToken=default);ValueTask DisposeAsync()",
        ["MapResourceKind"] = EnumFields("Style TileJson Tile PmTilesArchive Glyph Sprite"),
        ["MapCustomAttribution"] = ".ctor();String Text {get;set};Uri? Link {get;set}",
        ["MapStyleLoadException"] = "Uri? StyleUri {get};String? JsonPath {get};MapLoadProblem Problem {get}",
        ["AttributionDisplayMode"] = EnumFields("Default HostProvided"),
        ["MapControl"] = ".ctor();MapModel Map {get};MapStyle? AppliedMapStyle {get};Void SetMapStyle(MapStyle style);Uri? StyleUri {get;set};MapStyleLoadOptions? StyleLoadOptions {get;set};LngLat Center {get;set};Double Zoom {get;set};Double MinimumZoom {get;set};Double MaximumZoom {get;set};AttributionDisplayMode AttributionDisplayMode {get;set};AttributionSnapshot? CurrentAttribution {get};Void Render(DrawingContext context);ValueTask DisposeAsync();field static readonly StyledProperty<Uri?> StyleUriProperty;field static readonly StyledProperty<MapStyleLoadOptions?> StyleLoadOptionsProperty;field static readonly StyledProperty<LngLat> CenterProperty;field static readonly StyledProperty<Double> ZoomProperty;field static readonly StyledProperty<Double> MinimumZoomProperty;field static readonly StyledProperty<Double> MaximumZoomProperty;field static readonly StyledProperty<AttributionDisplayMode> AttributionDisplayModeProperty;field static readonly DirectProperty<MapControl,AttributionSnapshot?> CurrentAttributionProperty",
    };

    // Pin each readable alias to its CLR type (including assembly and namespace).
    private static readonly Dictionary<string, Type> SignatureTypes = new Type[]
    {
        typeof(bool), typeof(byte), typeof(int), typeof(long), typeof(ulong), typeof(double), typeof(void),
        typeof(object), typeof(string), typeof(Uri), typeof(CancellationToken), typeof(HttpClient),
        typeof(HttpRequestMessage), typeof(HttpResponseMessage), typeof(IAsyncDisposable), typeof(ValueTask),
        typeof(ValueTask<>), typeof(Nullable<>), typeof(IReadOnlyList<>), typeof(IEquatable<>),
        typeof(EventHandler<>), typeof(Func<,>), typeof(Func<,,,>), typeof(Memory<>), typeof(ReadOnlySpan<>),
        typeof(StyledProperty<>), typeof(DirectProperty<,>), typeof(DrawingContext),
        typeof(LngLat), typeof(AttributionDisplayMode), typeof(MapControl),
        typeof(MapModel), typeof(MapCamera), typeof(AttributionSnapshot), typeof(AttributionEntry),
        typeof(AttributionLink), typeof(AttributionLinkKind), typeof(AttributionSourceGap), typeof(AttributionSourceGapReason),
        typeof(MapOverlay), typeof(MapMarkerIcon), typeof(MapMarkerText), typeof(MapOverlayColor),
        typeof(MapMarkerAnchor), typeof(MapOverlayLineCap), typeof(MapOverlayLineJoin), typeof(MapClickedEventArgs),
        typeof(MapLoadState), typeof(MapLoadFailure), typeof(MapLoadFailureKind), typeof(MapLoadProblem), typeof(MapLoadStateChangedEventArgs),
        typeof(MapCameraChangedEventArgs), typeof(MapStyle), typeof(MapStyleLoadOptions), typeof(MapCustomAttribution),
        typeof(MapStyleSkippedSource), typeof(MapStyleSkippedLayer), typeof(MapStyleSkipReason),
        typeof(IMapResourceResolver), typeof(MapResourceKind), typeof(MapRangeSource),
    }.ToDictionary(type => type.Name, StringComparer.Ordinal);

    private static readonly NullabilityInfoContext Nullability = new();

#if !MOSAICA_PACKAGE_PROBE
    [Fact]
#endif
    public void ShippingAssembliesExposeOnlyApprovedTypes()
    {
        Assert.Equal(14, Shipments.Length);
        Assert.Equal(38, Shipments.Sum(s => s.Types.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length));
        foreach (var (suffix, types) in Shipments)
        {
            string assemblyName = "Mosaica." + suffix;
            var expected = types.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(n => assemblyName + "." + n);
            var assembly = Assembly.Load(assemblyName);
            AssertSet(assemblyName, expected, assembly.GetExportedTypes().Select(t => t.FullName!));
        }
    }

#if !MOSAICA_PACKAGE_PROBE
    [Fact]
#endif
    public void ShippingTypesExposeOnlyApprovedMembersAndSignatures()
    {
        Assert.Equal(38, Members.Count);
        var differences = new List<string>();
        foreach (var (suffix, types) in Shipments)
        {
            var assembly = Assembly.Load("Mosaica." + suffix);
            foreach (var name in types.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var type = assembly.GetType(assembly.GetName().Name + "." + name, throwOnError: true)!;
                var expected = Members[name]
                    .Replace("{get;set}", "{get,set}").Replace("{get;init}", "{get,init}")
                    .Split(';', StringSplitOptions.RemoveEmptyEntries);
                var actual = type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                    .Select(member => Describe(type, member)).OfType<string>();
                var difference = SetDifference(type.FullName!,
                    expected.Select(m => m.Replace("{get,set}", "{get;set}").Replace("{get,init}", "{get;init}")), actual);
                if (difference is not null) differences.Add(difference);

                var expectedBase = name switch
                {
                    "MapMarker" or "MapPolyline" or "MapPolygon" => typeof(MapOverlay),
                    "MapClickedEventArgs" or "MapLoadStateChangedEventArgs" or "MapCameraChangedEventArgs" => typeof(EventArgs),
                    "MapControl" => typeof(global::Avalonia.Controls.Control),
                    "MapStyleLoadException" => typeof(Exception),
                    "IMapResourceResolver" => null,
                    "LngLat" or "MapCamera" or "MapOverlayColor" => typeof(ValueType),
                    _ when type.IsEnum => typeof(Enum),
                    _ => typeof(object),
                };
                Assert.Equal(expectedBase, type.BaseType);
                var expectedInterfaces = name switch
                {
                    "MapControl" or "MapRangeSource" => new[] { "IAsyncDisposable" },
                    "LngLat" or "MapCamera" or "MapOverlayColor" or "AttributionEntry" or "AttributionLink" => new[] { $"IEquatable<{name}>" },
                    _ => Array.Empty<string>(),
                };
                var introduced = type.GetInterfaces().Except(type.BaseType?.GetInterfaces() ?? []);
                AssertSet(type.FullName + " interfaces", expectedInterfaces, introduced.Select(interfaceType => TypeName(interfaceType)));
            }
        }
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
    }

    private static string EnumFields(string names) => string.Join(';', names.Split(' ').Select((n, i) => n + "=" + i));
    private static void AssertSet(string scope, IEnumerable<string> expected, IEnumerable<string> actual)
    {
        var difference = SetDifference(scope, expected, actual);
        Assert.True(difference is null, difference);
    }

    private static string? SetDifference(string scope, IEnumerable<string> expected, IEnumerable<string> actual)
    {
        var e = expected.Order(StringComparer.Ordinal).ToArray();
        var a = actual.Order(StringComparer.Ordinal).ToArray();
        return e.SequenceEqual(a, StringComparer.Ordinal) ? null
            : $"{scope}: missing [{string.Join(", ", e.Except(a))}]; unexpected [{string.Join(", ", a.Except(e))}].";
    }

    private static string? Describe(Type owner, MemberInfo member)
    {
        bool Callable(MethodBase? accessor) => accessor is not null &&
            (accessor.IsPublic || !owner.IsSealed && (accessor.IsFamily || accessor.IsFamilyOrAssembly));

        return member switch
        {
            FieldInfo f when f.IsLiteral && owner.IsEnum => $"{f.Name}={f.GetRawConstantValue()}",
            FieldInfo f when f.Name != "value__" && (f.IsPublic || !owner.IsSealed && (f.IsFamily || f.IsFamilyOrAssembly)) =>
                $"field {Accessibility(f.IsFamilyOrAssembly, f.IsFamily)}{(f.IsStatic ? "static " : "")}{(f.IsInitOnly ? "readonly " : "")}{TypeName(f.FieldType, Nullability.Create(f))} {f.Name}",
            ConstructorInfo c when Callable(c) => $"{Accessibility(c)}.ctor({Parameters(c)})",
            MethodInfo m when Callable(m) && (!m.IsSpecialName || m.Name.StartsWith("op_", StringComparison.Ordinal)) =>
                $"{Accessibility(m)}{(m.IsStatic ? "static " : "")}{TypeName(m.ReturnType, Nullability.Create(m.ReturnParameter))} {m.Name}{(m.IsGenericMethodDefinition ? "`" + m.GetGenericArguments().Length : "")}({Parameters(m)})",
            PropertyInfo p when Callable(p.GetMethod) || Callable(p.SetMethod) =>
                $"{TypeName(p.PropertyType, Nullability.Create(p))} {p.Name} {{{(Callable(p.GetMethod) ? Accessibility(p.GetMethod!) + "get" : "")}{(Callable(p.SetMethod) ? (Callable(p.GetMethod) ? ";" : "") + Accessibility(p.SetMethod!) + (p.SetMethod!.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)) ? "init" : "set") : "")}}}",
            EventInfo e when Callable(e.AddMethod) || Callable(e.RemoveMethod) =>
                $"event {TypeName(e.EventHandlerType!, Nullability.Create(e))} {e.Name}" +
                (e.AddMethod!.IsPublic && e.RemoveMethod!.IsPublic ? "" : $" {{{Accessibility(e.AddMethod)}add,{Accessibility(e.RemoveMethod!)}remove}}"),
            _ => null,
        };
    }

    private static string Accessibility(MethodBase method) => Accessibility(method.IsFamilyOrAssembly, method.IsFamily);

    private static string Accessibility(bool familyOrAssembly, bool family) =>
        familyOrAssembly ? "protected internal " : family ? "protected " : "";

    private static string Parameters(MethodBase method) => string.Join(',', method.GetParameters().Select(parameter =>
    {
        var type = parameter.ParameterType;
        string modifier = "";
        if (type.IsByRef)
        {
            modifier = parameter.IsOut ? "out " : parameter.IsIn ? "in " : "ref ";
            type = type.GetElementType()!;
        }

        var optional = (parameter.IsOptional, parameter.HasDefaultValue) switch
        {
            (false, false) => "",
            (true, true) => "=" + FormatDefault(parameter, type),
            (true, false) => " [optional without default]",
            (false, true) => " [required with default=" + FormatDefault(parameter, type) + "]",
        };
        return $"{modifier}{TypeName(type, Nullability.Create(parameter))} {parameter.Name}{optional}";
    }));

    private static string FormatDefault(ParameterInfo parameter, Type type) => parameter.DefaultValue switch
    {
        null when type.IsValueType && Nullable.GetUnderlyingType(type) is null => "default",
        null => "null",
        IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
        object value => value.ToString()!,
    };

    private static string TypeName(Type type, NullabilityInfo? nullability = null)
    {
        string nullable = !type.IsValueType && nullability?.ReadState == NullabilityState.Nullable ? "?" : "";
        if (type.IsArray) return TypeName(type.GetElementType()!, nullability?.ElementType) + "[]" + nullable;
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        var identity = definition.AssemblyQualifiedName ?? definition.ToString();
        Assert.True(SignatureTypes.TryGetValue(definition.Name, out var expected) && expected == definition,
            $"Unexpected CLR signature type: {identity}.");
        if (!type.IsGenericType) return type.Name + nullable;
        var arguments = type.GetGenericArguments().Select((argument, index) =>
            TypeName(argument, nullability?.GenericTypeArguments.ElementAtOrDefault(index)));
        return type.Name.Split('`')[0] + "<" + string.Join(',', arguments) + ">" + nullable;
    }
}
