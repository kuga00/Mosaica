using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Mosaica.Core.Sources;

namespace Mosaica.Style;

/// <summary>Compiles the validated minimal subset of MapLibre Style JSON into immutable IR.</summary>
public static class StyleCompiler
{
    private static readonly StyleColor Black = new(0, 0, 0, 255);
    private static readonly GeoBounds DefaultBounds = new(-180, -85.051129, 180, 85.051129);

    public static CompiledStyle Compile(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Compile(Encoding.UTF8.GetBytes(json));
    }

    public static CompiledStyle Compile(ReadOnlySpan<byte> utf8Json)
    {
        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(utf8Json.ToArray());
        }
        catch (JsonException exception)
        {
            throw Error(
                StyleErrorCode.Syntax,
                exception.Path ?? "$",
                "The style is not valid JSON.",
                exception);
        }

        using (document)
        {
            return ParseRoot(document.RootElement);
        }
    }

    private static CompiledStyle ParseRoot(JsonElement root)
    {
        RequireKind(root, JsonValueKind.Object, "$");
        var properties = ReadObject(root, "$");
        RejectUnknown(
            properties,
            "$",
            ["version", "sources", "layers", "name", "metadata", "center", "zoom", "bearing", "pitch", "light"]);

        var version = Required(properties, "version", "$");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var versionNumber) || versionNumber != 8)
        {
            throw Error(StyleErrorCode.Unsupported, "version", "Only style version 8 is supported.");
        }

        var sourcesElement = Required(properties, "sources", "$");
        var layersElement = Required(properties, "layers", "$");
        var diagnostics = new List<StyleDiagnostic>();
        var sources = ParseSources(sourcesElement, diagnostics);
        var layers = ParseLayers(layersElement, sources, diagnostics);

        return new CompiledStyle(
            ReadOnly(sources),
            ReadOnly(layers),
            ReadOnly(diagnostics));
    }

    private static List<StyleSourceDeclaration> ParseSources(
        JsonElement element,
        List<StyleDiagnostic> diagnostics)
    {
        RequireKind(element, JsonValueKind.Object, "sources");
        var declarations = new List<StyleSourceDeclaration>();
        var ids = new HashSet<string>(StringComparer.Ordinal);

        foreach (var property in element.EnumerateObject())
        {
            var path = $"sources.{property.Name}";
            if (!ids.Add(property.Name))
            {
                throw Error(StyleErrorCode.DuplicateProperty, path, $"Duplicate source id '{property.Name}'.");
            }

            if (string.IsNullOrWhiteSpace(property.Name))
            {
                throw Error(StyleErrorCode.InvalidValue, path, "Source id must not be blank.");
            }

            declarations.Add(ParseSource(property.Name, property.Value, path, diagnostics));
        }

        return declarations;
    }

    private static StyleSourceDeclaration ParseSource(
        string id,
        JsonElement element,
        string path,
        List<StyleDiagnostic> diagnostics)
    {
        RequireKind(element, JsonValueKind.Object, path);
        var properties = ReadObject(element, path);
        RejectUnknown(
            properties,
            path,
            ["type", "url", "tiles", "minzoom", "maxzoom", "bounds", "scheme", "encoding"]);

        var type = RequiredString(properties, "type", path);
        if (!string.Equals(type, "vector", StringComparison.Ordinal))
        {
            throw Error(StyleErrorCode.Unsupported, $"{path}.type", "Only vector sources are supported.");
        }

        var url = OptionalNonBlankString(properties, "url", path);
        var tiles = ParseTiles(properties, path);
        if (url is null && tiles.Count == 0)
        {
            throw Error(
                StyleErrorCode.InvalidValue,
                path,
                "A vector source must provide url, tiles, or both.");
        }

        var minZoom = OptionalFiniteDouble(properties, "minzoom", path, 0.0);
        var maxZoom = OptionalFiniteDouble(properties, "maxzoom", path, 22.0);
        if (minZoom > maxZoom)
        {
            throw Error(StyleErrorCode.InvalidValue, path, "Source minzoom must not exceed maxzoom.");
        }

        var bounds = ParseBounds(properties, path);
        ValidateExactString(properties, "scheme", path, "xyz");
        ValidateExactString(properties, "encoding", path, "mvt");

        return new StyleSourceDeclaration(
            id,
            url,
            ReadOnly(tiles),
            minZoom,
            maxZoom,
            bounds);
    }

    private static List<string> ParseTiles(
        IReadOnlyDictionary<string, JsonElement> properties,
        string path)
    {
        if (!properties.TryGetValue("tiles", out var element))
        {
            return [];
        }

        RequireKind(element, JsonValueKind.Array, $"{path}.tiles");
        var tiles = new List<string>();
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw Error(
                    StyleErrorCode.InvalidValue,
                    $"{path}.tiles[{index}]",
                    "Tile templates must be non-blank strings.");
            }

            tiles.Add(item.GetString()!);
            index++;
        }

        if (tiles.Count == 0)
        {
            throw Error(StyleErrorCode.InvalidValue, $"{path}.tiles", "tiles must not be empty.");
        }

        return tiles;
    }

    private static GeoBounds ParseBounds(
        IReadOnlyDictionary<string, JsonElement> properties,
        string path)
    {
        if (!properties.TryGetValue("bounds", out var element))
        {
            return DefaultBounds;
        }

        RequireKind(element, JsonValueKind.Array, $"{path}.bounds");
        var values = element.EnumerateArray().ToArray();
        if (values.Length != 4)
        {
            throw Error(StyleErrorCode.InvalidValue, $"{path}.bounds", "bounds must contain four numbers.");
        }

        var numbers = new double[4];
        for (var index = 0; index < values.Length; index++)
        {
            numbers[index] = ReadFiniteDouble(values[index], $"{path}.bounds[{index}]");
        }

        try
        {
            return new GeoBounds(numbers[0], numbers[1], numbers[2], numbers[3]);
        }
        catch (ArgumentException exception)
        {
            throw Error(StyleErrorCode.InvalidValue, $"{path}.bounds", "bounds is outside the supported range.", exception);
        }
    }

    private static List<CompiledLayer> ParseLayers(
        JsonElement element,
        IReadOnlyCollection<StyleSourceDeclaration> sources,
        List<StyleDiagnostic> diagnostics)
    {
        RequireKind(element, JsonValueKind.Array, "layers");
        var layers = new List<CompiledLayer>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var sourceIds = sources.Select(source => source.Id).ToHashSet(StringComparer.Ordinal);
        var index = 0;

        foreach (var layerElement in element.EnumerateArray())
        {
            var path = $"layers[{index}]";
            var layer = ParseLayer(layerElement, path, ids, sourceIds, diagnostics);
            if (layer is not null)
            {
                layers.Add(layer);
            }

            index++;
        }

        return layers;
    }

    private static CompiledLayer? ParseLayer(
        JsonElement element,
        string path,
        HashSet<string> ids,
        HashSet<string> sourceIds,
        List<StyleDiagnostic> diagnostics)
    {
        RequireKind(element, JsonValueKind.Object, path);
        var properties = ReadObject(element, path);
        RejectUnknown(
            properties,
            path,
            ["id", "type", "source", "source-layer", "minzoom", "maxzoom", "filter", "layout", "paint", "metadata"]);

        var id = RequiredNonBlankString(properties, "id", path);
        if (!ids.Add(id))
        {
            throw Error(StyleErrorCode.DuplicateProperty, $"{path}.id", $"Duplicate layer id '{id}'.");
        }

        var typeName = RequiredString(properties, "type", path);
        var type = typeName switch
        {
            "fill" => StyleLayerType.Fill,
            "line" => StyleLayerType.Line,
            _ => throw Error(StyleErrorCode.Unsupported, $"{path}.type", $"Layer type '{typeName}' is unsupported."),
        };

        var sourceId = RequiredNonBlankString(properties, "source", path);
        if (!sourceIds.Contains(sourceId))
        {
            diagnostics.Add(new StyleDiagnostic(
                StyleErrorCode.UndefinedSource,
                $"{path}.source",
                $"Source '{sourceId}' is not defined.",
                RecoveryScope.Layer,
                DiagnosticDisposition.SkipLayer));
            return null;
        }

        var sourceLayer = RequiredNonBlankString(properties, "source-layer", path);
        var minZoom = OptionalFiniteDouble(properties, "minzoom", path, 0.0);
        var maxZoom = OptionalFiniteDouble(properties, "maxzoom", path, 24.0);
        if (minZoom < 0.0 || maxZoom > 24.0 || minZoom > maxZoom)
        {
            throw Error(StyleErrorCode.InvalidValue, path, "Layer zoom range must satisfy 0 <= minzoom <= maxzoom <= 24.");
        }

        var visible = ParseVisibility(properties, path);
        var filter = properties.TryGetValue("filter", out var filterElement)
            ? new CompiledFilter(ParseFilter(filterElement, $"{path}.filter"))
            : CompiledFilter.AlwaysTrue;

        return type == StyleLayerType.Fill
            ? CompiledLayer.CreateFill(
                id,
                sourceId,
                sourceLayer,
                minZoom,
                maxZoom,
                visible,
                filter,
                ParseFillPaint(properties, path))
            : CompiledLayer.CreateLine(
                id,
                sourceId,
                sourceLayer,
                minZoom,
                maxZoom,
                visible,
                filter,
                ParseLinePaint(properties, path));
    }

    private static bool ParseVisibility(
        IReadOnlyDictionary<string, JsonElement> properties,
        string path)
    {
        if (!properties.TryGetValue("layout", out var layout))
        {
            return true;
        }

        RequireKind(layout, JsonValueKind.Object, $"{path}.layout");
        var values = ReadObject(layout, $"{path}.layout");
        RejectUnknown(values, $"{path}.layout", ["visibility"]);
        if (!values.TryGetValue("visibility", out var visibility))
        {
            return true;
        }

        if (visibility.ValueKind != JsonValueKind.String)
        {
            throw Error(StyleErrorCode.InvalidValue, $"{path}.layout.visibility", "visibility must be a string.");
        }

        return visibility.GetString() switch
        {
            "visible" => true,
            "none" => false,
            _ => throw Error(StyleErrorCode.InvalidValue, $"{path}.layout.visibility", "visibility must be 'visible' or 'none'."),
        };
    }

    private static FillPaint ParseFillPaint(
        IReadOnlyDictionary<string, JsonElement> properties,
        string path)
    {
        var values = ParsePaintObject(properties, path);
        RejectUnknown(values, $"{path}.paint", ["fill-color", "fill-opacity", "fill-outline-color"]);

        var color = OptionalColor(values, "fill-color", $"{path}.paint", Black);
        var opacity = OptionalRange(values, "fill-opacity", $"{path}.paint", 1.0, 0.0, 1.0);
        var outline = OptionalColor(values, "fill-outline-color", $"{path}.paint", color);
        return new FillPaint(color, opacity, outline);
    }

    private static LinePaint ParseLinePaint(
        IReadOnlyDictionary<string, JsonElement> properties,
        string path)
    {
        var values = ParsePaintObject(properties, path);
        RejectUnknown(values, $"{path}.paint", ["line-color", "line-opacity", "line-width"]);

        var color = OptionalColor(values, "line-color", $"{path}.paint", Black);
        var opacity = OptionalRange(values, "line-opacity", $"{path}.paint", 1.0, 0.0, 1.0);
        var width = OptionalRange(values, "line-width", $"{path}.paint", 1.0, 0.0, double.MaxValue);
        return new LinePaint(color, opacity, width);
    }

    private static IReadOnlyDictionary<string, JsonElement> ParsePaintObject(
        IReadOnlyDictionary<string, JsonElement> properties,
        string path)
    {
        if (!properties.TryGetValue("paint", out var paint))
        {
            return new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        }

        RequireKind(paint, JsonValueKind.Object, $"{path}.paint");
        return ReadObject(paint, $"{path}.paint");
    }

    private static StyleColor OptionalColor(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name,
        string path,
        StyleColor fallback)
    {
        if (!properties.TryGetValue(name, out var element))
        {
            return fallback;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            ThrowUnsupportedExpression(element, $"{path}.{name}");
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw Error(StyleErrorCode.InvalidValue, $"{path}.{name}", "Color must be a string.");
        }

        var value = element.GetString()!;
        if (value.Length is not (7 or 9) || value[0] != '#')
        {
            throw Error(StyleErrorCode.Unsupported, $"{path}.{name}", "Only #RRGGBB and #RRGGBBAA colors are supported.");
        }

        if (!byte.TryParse(value.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
            || !byte.TryParse(value.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
            || !byte.TryParse(value.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b)
            || (value.Length == 9
                && !byte.TryParse(value.AsSpan(7, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)))
        {
            throw Error(StyleErrorCode.InvalidValue, $"{path}.{name}", "Color contains invalid hexadecimal digits.");
        }

        var a = value.Length == 9
            ? byte.Parse(value.AsSpan(7, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : byte.MaxValue;
        return new StyleColor(r, g, b, a);
    }

    private static double OptionalRange(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name,
        string path,
        double fallback,
        double minimum,
        double maximum)
    {
        if (!properties.TryGetValue(name, out var element))
        {
            return fallback;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            ThrowUnsupportedExpression(element, $"{path}.{name}");
        }

        var value = ReadFiniteDouble(element, $"{path}.{name}");
        if (value < minimum || value > maximum)
        {
            throw Error(StyleErrorCode.InvalidValue, $"{path}.{name}", $"Value must be in [{minimum}, {maximum}].");
        }

        return value;
    }

    private static FilterNode ParseFilter(JsonElement element, string path)
    {
        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return new ConstantFilterNode(element.GetBoolean());
        }

        RequireKind(element, JsonValueKind.Array, path);
        var items = element.EnumerateArray().ToArray();
        if (items.Length == 0 || items[0].ValueKind != JsonValueKind.String)
        {
            throw Error(StyleErrorCode.InvalidValue, path, "Filter must begin with an operator string.");
        }

        var operation = items[0].GetString()!;
        return operation switch
        {
            "all" => ParseAggregate(true, items, path),
            "any" => ParseAggregate(false, items, path),
            "!" => ParseNot(items, path),
            "has" => ParseHas(items, path),
            "==" => ParseComparison(items, path, false),
            "!=" => ParseComparison(items, path, true),
            "<" or "<=" or ">" or ">=" or "literal" or "!has"
                => throw Error(StyleErrorCode.Unsupported, path, $"Filter operator '{operation}' is unsupported."),
            "interpolate" or "step" or "case" or "match"
                or "feature-state" or "global-state" or "zoom"
                => ThrowUnsupportedFilterExpression(element, path),
            "get" => throw Error(StyleErrorCode.Unsupported, path, "A bare get expression is not a boolean expression."),
            _ => throw Error(StyleErrorCode.Unsupported, path, $"Unknown filter operator '{operation}'."),
        };
    }

    private static FilterNode ParseAggregate(bool all, JsonElement[] items, string path)
    {
        var nodes = new List<FilterNode>(Math.Max(0, items.Length - 1));
        var dependencies = StyleDependencies.None;
        for (var index = 1; index < items.Length; index++)
        {
            var node = ParseFilter(items[index], $"{path}[{index}]");
            nodes.Add(node);
            dependencies |= node.Dependencies;
        }

        return new AggregateFilterNode(all, ReadOnly(nodes), dependencies);
    }

    private static FilterNode ParseNot(JsonElement[] items, string path)
    {
        RequireArity(items, 2, path);
        return new NotFilterNode(ParseFilter(items[1], $"{path}[1]"));
    }

    private static FilterNode ParseHas(JsonElement[] items, string path)
    {
        RequireArity(items, 2, path);
        if (items[1].ValueKind != JsonValueKind.String)
        {
            throw Error(StyleErrorCode.InvalidValue, $"{path}[1]", "has requires a property-name string.");
        }

        return new HasFilterNode(items[1].GetString()!);
    }

    private static FilterNode ParseComparison(JsonElement[] items, string path, bool notEqual)
    {
        RequireArity(items, 3, path);
        var leftData = TryParseComparableData(items[1], $"{path}[1]", out var leftKind, out var leftName);
        var rightData = TryParseComparableData(items[2], $"{path}[2]", out var rightKind, out var rightName);
        var leftLiteral = TryParseLiteral(items[1], $"{path}[1]", out var leftValue);
        var rightLiteral = TryParseLiteral(items[2], $"{path}[2]", out var rightValue);

        if (leftData == rightData || leftLiteral == rightLiteral)
        {
            throw Error(
                StyleErrorCode.Unsupported,
                path,
                "Comparison must contain exactly one data expression and one string or boolean literal.");
        }

        var dataKind = leftData ? leftKind : rightKind;
        var propertyName = leftData ? leftName : rightName;
        var literal = leftLiteral ? leftValue : rightValue;
        if (dataKind == ComparableDataKind.GeometryType && !literal.IsString)
        {
            throw Error(StyleErrorCode.Unsupported, path, "geometry-type can only be compared with a string.");
        }

        return new ComparisonFilterNode(dataKind, propertyName, literal, notEqual);
    }

    private static bool TryParseComparableData(
        JsonElement element,
        string path,
        out ComparableDataKind kind,
        out string? propertyName)
    {
        kind = default;
        propertyName = null;
        if (element.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var items = element.EnumerateArray().ToArray();
        if (items.Length == 0 || items[0].ValueKind != JsonValueKind.String)
        {
            throw Error(StyleErrorCode.InvalidValue, path, "Data expression must begin with an operator.");
        }

        switch (items[0].GetString())
        {
            case "get":
                RequireArity(items, 2, path);
                if (items[1].ValueKind != JsonValueKind.String)
                {
                    throw Error(StyleErrorCode.InvalidValue, $"{path}[1]", "get requires a property-name string.");
                }

                kind = ComparableDataKind.Property;
                propertyName = items[1].GetString()!;
                return true;

            case "geometry-type":
                RequireArity(items, 1, path);
                kind = ComparableDataKind.GeometryType;
                return true;

            case "zoom":
            case "feature-state":
            case "global-state":
                throw Error(StyleErrorCode.Unsupported, path, $"Data operator '{items[0].GetString()}' is unsupported.");

            default:
                throw Error(StyleErrorCode.Unsupported, path, $"Data operator '{items[0].GetString()}' is unsupported.");
        }
    }

    private static bool TryParseLiteral(
        JsonElement element,
        string path,
        out ComparableLiteral literal)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            literal = new ComparableLiteral(element.GetString(), null);
            return true;
        }

        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            literal = new ComparableLiteral(null, element.GetBoolean());
            return true;
        }

        if (element.ValueKind == JsonValueKind.Number)
        {
            throw Error(StyleErrorCode.Unsupported, path, "Numeric filter comparisons are unsupported.");
        }

        literal = default;
        return false;
    }

    private static void ThrowUnsupportedExpression(JsonElement expression, string path)
    {
        var dependencies = AnalyzeDependencies(expression);
        var expressionClass = DependencyClassifier.Classify(dependencies);
        throw Error(
            StyleErrorCode.Unsupported,
            path,
            $"{expressionClass} paint expressions are unsupported.");
    }

    private static FilterNode ThrowUnsupportedFilterExpression(
        JsonElement expression,
        string path)
    {
        var dependencies = AnalyzeDependencies(expression);
        var expressionClass = DependencyClassifier.Classify(dependencies);
        throw Error(
            StyleErrorCode.Unsupported,
            path,
            $"{expressionClass} filter expressions with dependencies '{dependencies}' are unsupported.");
    }

    private static StyleDependencies AnalyzeDependencies(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return StyleDependencies.None;
        }

        var items = element.EnumerateArray().ToArray();
        var dependencies = StyleDependencies.None;
        if (items.Length > 0 && items[0].ValueKind == JsonValueKind.String)
        {
            dependencies |= items[0].GetString() switch
            {
                "zoom" => StyleDependencies.Zoom,
                "get" => StyleDependencies.FeatureProperties,
                "geometry-type" => StyleDependencies.GeometryType,
                "id" => StyleDependencies.FeatureId,
                "feature-state" => StyleDependencies.FeatureState,
                "global-state" => StyleDependencies.GlobalState,
                _ => StyleDependencies.None,
            };
        }

        foreach (var item in items.Skip(1))
        {
            dependencies |= AnalyzeDependencies(item);
        }

        return dependencies;
    }

    private static IReadOnlyDictionary<string, JsonElement> ReadObject(JsonElement element, string path)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!values.TryAdd(property.Name, property.Value))
            {
                throw Error(
                    StyleErrorCode.DuplicateProperty,
                    $"{path}.{property.Name}",
                    $"Duplicate property '{property.Name}'.");
            }
        }

        return values;
    }

    private static void RejectUnknown(
        IReadOnlyDictionary<string, JsonElement> properties,
        string path,
        IReadOnlyCollection<string> allowed)
    {
        foreach (var name in properties.Keys)
        {
            if (allowed.Contains(name, StringComparer.Ordinal))
            {
                continue;
            }

            throw Error(
                StyleErrorCode.Unsupported,
                $"{path}.{name}",
                $"Property '{name}' is unsupported.");
        }
    }

    private static JsonElement Required(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name,
        string path)
    {
        if (!properties.TryGetValue(name, out var element))
        {
            throw Error(
                StyleErrorCode.MissingRequiredProperty,
                $"{path}.{name}",
                $"Required property '{name}' is missing.");
        }

        return element;
    }

    private static string RequiredString(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name,
        string path)
    {
        var element = Required(properties, name, path);
        if (element.ValueKind != JsonValueKind.String)
        {
            throw Error(StyleErrorCode.InvalidValue, $"{path}.{name}", $"'{name}' must be a string.");
        }

        return element.GetString()!;
    }

    private static string RequiredNonBlankString(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name,
        string path)
    {
        var value = RequiredString(properties, name, path);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw Error(StyleErrorCode.InvalidValue, $"{path}.{name}", $"'{name}' must not be blank.");
        }

        return value;
    }

    private static string? OptionalNonBlankString(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name,
        string path)
    {
        if (!properties.TryGetValue(name, out var element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
        {
            throw Error(StyleErrorCode.InvalidValue, $"{path}.{name}", $"'{name}' must be a non-blank string.");
        }

        return element.GetString();
    }

    private static double OptionalFiniteDouble(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name,
        string path,
        double fallback) =>
        properties.TryGetValue(name, out var element)
            ? ReadFiniteDouble(element, $"{path}.{name}")
            : fallback;

    private static double ReadFiniteDouble(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Number
            || !element.TryGetDouble(out var value)
            || !double.IsFinite(value))
        {
            throw Error(StyleErrorCode.InvalidValue, path, "Expected a finite number.");
        }

        return value;
    }

    private static void ValidateExactString(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name,
        string path,
        string expected)
    {
        if (!properties.TryGetValue(name, out var element))
        {
            return;
        }

        if (element.ValueKind != JsonValueKind.String
            || !string.Equals(element.GetString(), expected, StringComparison.Ordinal))
        {
            throw Error(
                StyleErrorCode.Unsupported,
                $"{path}.{name}",
                $"Only '{expected}' is supported for '{name}'.");
        }
    }

    private static void RequireKind(JsonElement element, JsonValueKind expected, string path)
    {
        if (element.ValueKind != expected)
        {
            throw Error(StyleErrorCode.InvalidValue, path, $"Expected {expected}.");
        }
    }

    private static void RequireArity(JsonElement[] items, int expected, string path)
    {
        if (items.Length != expected)
        {
            throw Error(StyleErrorCode.InvalidValue, path, $"Expected {expected - 1} argument(s).");
        }
    }

    private static ReadOnlyCollection<T> ReadOnly<T>(IList<T> values) =>
        new(values);

    private static StyleCompileException Error(
        StyleErrorCode code,
        string path,
        string message,
        Exception? inner = null) =>
        new(code, path, message, inner);
}
