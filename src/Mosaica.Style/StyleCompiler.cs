using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Mosaica.Core.Sources;

namespace Mosaica.Style;

/// <summary>Compiles the validated minimal subset of MapLibre Style JSON into immutable IR.</summary>
internal static class StyleCompiler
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
            using var normalized = new StyleJsonNormalization(document.RootElement);
            return ParseRoot(normalized.Root, document.RootElement, normalized);
        }
    }

    private static CompiledStyle ParseRoot(JsonElement root, JsonElement originalRoot, StyleJsonNormalization normalized)
    {
        RequireKind(root, JsonValueKind.Object, "$");
        var properties = ReadObject(root, "$");

        var version = Required(properties, "version", "$");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var versionNumber) || versionNumber != 8)
        {
            throw new StyleCompileException(StyleErrorCode.Unsupported, "version", "Only style version 8 is supported.")
            {
                LoadIssue = version.ValueKind == JsonValueKind.Number
                    && version.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') < 0
                    ? StyleLoadIssue.UnsupportedVersion
                    : StyleLoadIssue.InvalidVersion,
            };
        }

        var sourcesElement = Required(properties, "sources", "$");
        var layersElement = Required(properties, "layers", "$");
        var diagnostics = new List<StyleDiagnostic>();
        string? glyphs = null;
        string? sprite = null;
        foreach (var property in root.EnumerateObject())
        {
            switch (property.Name)
            {
                case "glyphs":
                    glyphs = ParseRootDescriptor(property.Value, property.Name, diagnostics);
                    break;
                case "sprite":
                    sprite = ParseRootDescriptor(property.Value, property.Name, diagnostics);
                    break;
                case "center":
                case "zoom":
                case "bearing":
                case "pitch":
                case "light":
                    diagnostics.Add(new StyleDiagnostic(
                        StyleErrorCode.Unsupported,
                        property.Name,
                        $"Root property '{property.Name}' is ignored by this renderer.",
                        RecoveryScope.Root,
                        DiagnosticDisposition.IgnoreRoot));
                    break;
            }
        }

        var sourceStatuses = new Dictionary<string, StyleErrorCode?>(StringComparer.Ordinal);
        var sources = ParseSources(sourcesElement, originalRoot.GetProperty("sources"), diagnostics, sourceStatuses);
        var layers = ParseLayers(layersElement, sourceStatuses, diagnostics, out var backgrounds);

        return new CompiledStyle(
            ReadOnly(sources),
            ReadOnly(layers),
            ReadOnly(normalized.MergeDiagnostics(diagnostics)),
            glyphs,
            sprite,
            ReadOnly(backgrounds));
    }

    private static string? ParseRootDescriptor(
        JsonElement element,
        string path,
        List<StyleDiagnostic> diagnostics)
    {
        if (element.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(element.GetString()))
        {
            return element.GetString();
        }

        diagnostics.Add(new StyleDiagnostic(
            StyleErrorCode.InvalidValue,
            path,
            $"'{path}' must be a non-blank string.",
            RecoveryScope.Root,
            DiagnosticDisposition.IgnoreRoot));
        return null;
    }

    private static List<StyleSourceDeclaration> ParseSources(
        JsonElement element,
        JsonElement originalSources,
        List<StyleDiagnostic> diagnostics,
        Dictionary<string, StyleErrorCode?> sourceStatuses)
    {
        RequireKind(element, JsonValueKind.Object, "sources");
        var declarations = new List<StyleSourceDeclaration>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var originals = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in originalSources.EnumerateObject())
            originals[property.Name] = property.Value;

        foreach (var property in element.EnumerateObject())
        {
            var path = $"sources.{property.Name}";
            if (!ids.Add(property.Name))
            {
                throw Error(StyleErrorCode.DuplicateProperty, path, $"Duplicate source id '{property.Name}'.");
            }

            sourceStatuses.Add(property.Name, null);
            if (string.IsNullOrWhiteSpace(property.Name))
            {
                const StyleErrorCode blankSourceFailure = StyleErrorCode.InvalidValue;
                sourceStatuses[property.Name] = blankSourceFailure;
                diagnostics.Add(new StyleDiagnostic(
                    blankSourceFailure,
                    path,
                    "Source id must not be blank; the source was skipped.",
                    RecoveryScope.Source,
                    DiagnosticDisposition.SkipSource));
                continue;
            }

            var declaration = ParseSource(property.Name, property.Value, originals[property.Name],
                path, diagnostics, out var failureCode);
            sourceStatuses[property.Name] = failureCode;
            if (declaration is not null)
            {
                declarations.Add(declaration);
            }
        }

        return declarations;
    }

    private static StyleSourceDeclaration? ParseSource(
        string id,
        JsonElement element,
        JsonElement original,
        string path,
        List<StyleDiagnostic> diagnostics,
        out StyleErrorCode? failureCode)
    {
        try
        {
            RequireKind(element, JsonValueKind.Object, path);
            var properties = ReadObject(element, path);
            if (properties.TryGetValue("type", out var kind) && kind.ValueKind == JsonValueKind.String
                && kind.GetString() is "raster" or "raster-dem" or "geojson" or "image" or "video")
            {
                // Normalization keeps the last value. Do not treat a duplicate in this
                // declaration as harmless just because its source kind is unsupported.
                _ = ReadObject(original, path);
                failureCode = StyleErrorCode.Unsupported;
                diagnostics.Add(new StyleDiagnostic(StyleErrorCode.Unsupported, $"{path}.type",
                    "Only vector sources are supported.", RecoveryScope.Source, DiagnosticDisposition.SkipSource)
                    {
                        UnsupportedSourceId = id,
                        SkippedType = kind.GetString(),
                        SkipReason = StyleSkipReason.UnsupportedSourceType,
                    });
                return null;
            }

            // Keep the existing first-error order for malformed declarations.
            RejectUnknown(
                properties,
                path,
                ["type", "url", "tiles", "minzoom", "maxzoom", "bounds", "scheme", "encoding", "attribution"]);

            var type = RequiredString(properties, "type", path);
            if (!string.Equals(type, "vector", StringComparison.Ordinal))
            {
                throw new StyleCompileException(StyleErrorCode.Unsupported, $"{path}.type", "Only vector sources are supported.")
                {
                    SkipReason = StyleSkipReason.UnsupportedSourceType,
                };
            }

            var url = OptionalNonBlankString(properties, "url", path);
            var tiles = ParseTiles(properties, path);
            if (url is null && tiles.Count == 0)
            {
                throw new StyleCompileException(StyleErrorCode.InvalidValue, path, "A vector source must provide url, tiles, or both.")
                {
                    LoadIssue = StyleLoadIssue.MissingSourceReference,
                };
            }

            var hasExplicitMinZoom = properties.ContainsKey("minzoom");
            var hasExplicitMaxZoom = properties.ContainsKey("maxzoom");
            var hasExplicitBounds = properties.ContainsKey("bounds");
            var minZoom = OptionalSourceZoom(properties, "minzoom", path, 0.0);
            var maxZoom = OptionalSourceZoom(properties, "maxzoom", path, 22.0);
            if (minZoom > maxZoom)
            {
                throw Error(StyleErrorCode.InvalidValue, path, "Source minzoom must not exceed maxzoom.");
            }

            var bounds = ParseBounds(properties, path);
            ValidateExactString(properties, "scheme", path, "xyz");
            ValidateExactString(properties, "encoding", path, "mvt");

            string? attribution = null;
            if (properties.TryGetValue("attribution", out var attributionElement))
            {
                if (attributionElement.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(attributionElement.GetString()))
                {
                    attribution = attributionElement.GetString();
                }
                else
                {
                    diagnostics.Add(new StyleDiagnostic(
                        StyleErrorCode.InvalidValue,
                        $"{path}.attribution",
                        "Attribution must be a non-blank string; the source remains usable.",
                        RecoveryScope.Property,
                        DiagnosticDisposition.DefaultProperty));
                }
            }

            failureCode = null;
            return new StyleSourceDeclaration(
                id,
                new SourceReferenceDescriptor(url, ReadOnly(tiles)),
                minZoom,
                maxZoom,
                bounds,
                attribution,
                hasExplicitMinZoom,
                hasExplicitMaxZoom,
                hasExplicitBounds);
        }
        catch (StyleCompileException exception)
        {
            failureCode = exception.Code;
            diagnostics.Add(new StyleDiagnostic(
                exception.Code,
                exception.JsonPath,
                exception.Message,
                RecoveryScope.Source,
                DiagnosticDisposition.SkipSource)
            {
                LoadIssue = exception.LoadIssue,
                SkipReason = exception.SkipReason,
            });
            return null!;
        }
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
        IReadOnlyDictionary<string, StyleErrorCode?> sourceStatuses,
        List<StyleDiagnostic> diagnostics,
        out List<CompiledBackground> backgrounds)
    {
        RequireKind(element, JsonValueKind.Array, "layers");
        var layers = new List<CompiledLayer>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        backgrounds = new List<CompiledBackground>();
        var backgroundPrefix = true;

        foreach (var layerElement in element.EnumerateArray())
        {
            var path = $"layers[{index}]";
            var firstDiagnostic = diagnostics.Count;
            if (layerElement.ValueKind == JsonValueKind.Object
                && layerElement.TryGetProperty("type", out var layerType)
                && layerType.ValueKind == JsonValueKind.String && layerType.GetString() == "background")
            {
                var background = ParseBackground(layerElement, path, index, ids, backgroundPrefix, diagnostics);
                if (background is not null) backgrounds.Add(background);
            }
            else
            {
                backgroundPrefix = false; // Original document order, including skipped layers.
                var layer = ParseLayer(layerElement, path, index, ids, sourceStatuses, diagnostics);
                if (layer is not null) layers.Add(layer);
            }

            // Both parsers validate id and type before recovering from a layer error.
            // Attach the declaration here, including diagnostics from nested paint/layout parsers.
            string? skippedId = null;
            string? skippedType = null;
            for (var i = firstDiagnostic; i < diagnostics.Count; i++)
            {
                var d = diagnostics[i];
                if (d.Disposition != DiagnosticDisposition.SkipLayer) continue;
                diagnostics[i] = new StyleDiagnostic(d.Code, d.JsonPath, d.Message, d.Scope, d.Disposition)
                {
                    SkippedLayerId = skippedId ??= layerElement.GetProperty("id").GetString(),
                    LayerIndex = index,
                    UndefinedSourceId = d.UndefinedSourceId,
                    SkippedType = skippedType ??= layerElement.GetProperty("type").GetString(),
                    SkipReason = d.SkipReason != StyleSkipReason.Other ? d.SkipReason : d.Code switch
                    {
                        StyleErrorCode.Unsupported => StyleSkipReason.UnsupportedFeature,
                        StyleErrorCode.UndefinedSource => StyleSkipReason.UndefinedSource,
                        StyleErrorCode.Syntax or StyleErrorCode.InvalidValue or StyleErrorCode.MissingRequiredProperty
                            or StyleErrorCode.DuplicateProperty => StyleSkipReason.InvalidValue,
                        _ => StyleSkipReason.Other,
                    },
                };
            }
            index++;
        }

        return layers;
    }

    private static CompiledBackground? ParseBackground(JsonElement element, string path, int index,
        HashSet<string> ids, bool inPrefix, List<StyleDiagnostic> diagnostics)
    {
        var properties = ReadObject(element, path);
        var id = RequiredNonBlankString(properties, "id", path);
        if (!ids.Add(id)) throw Error(StyleErrorCode.DuplicateProperty, $"{path}.id", $"Duplicate layer id '{id}'.");
        try
        {
            if (!inPrefix) throw Error(StyleErrorCode.Unsupported, $"{path}.type", "Only leading background layers are supported.");
            var min = OptionalFiniteDouble(properties, "minzoom", path, 0);
            var max = OptionalFiniteDouble(properties, "maxzoom", path, 24);
            if (min < 0 || max > 24 || min > max)
                throw Error(StyleErrorCode.InvalidValue, path, "Invalid background zoom range.");
            // Keep the JSON range validation, but an omitted maximum does not hide the layer.
            if (!properties.ContainsKey("maxzoom")) max = double.PositiveInfinity;
            var visible = true;
            var color = StyleValue<StyleColor>.Constant(Black);
            var opacity = StyleValue<double>.Constant(1);
            foreach (var property in element.EnumerateObject())
            {
                var propertyPath = $"{path}.{property.Name}";
                switch (property.Name)
                {
                    case "id": case "type": case "metadata": case "minzoom": case "maxzoom": break;
                    case "layout":
                        RequireKind(property.Value, JsonValueKind.Object, propertyPath);
                        _ = ReadObject(property.Value, propertyPath);
                        foreach (var layout in property.Value.EnumerateObject())
                        {
                            var layoutPath = $"{propertyPath}.{layout.Name}";
                            if (layout.Name != "visibility") throw Error(StyleErrorCode.Unsupported, layoutPath, "Unsupported background layout.");
                            var value = RequiredStringValue(layout.Value, layoutPath);
                            if (value is not ("visible" or "none")) throw Error(StyleErrorCode.InvalidValue, layoutPath, "Invalid visibility.");
                            visible = value == "visible";
                        }
                        break;
                    case "paint":
                        RequireKind(property.Value, JsonValueKind.Object, propertyPath);
                        _ = ReadObject(property.Value, propertyPath);
                        foreach (var paint in property.Value.EnumerateObject())
                        {
                            var paintPath = $"{propertyPath}.{paint.Name}";
                            if (paint.Name == "background-color")
                            {
                                if (!TryParseColorValue(paint.Value, paintPath, out color, out var errorPath, out var code, out var message))
                                    throw Error(code, errorPath, message);
                            }
                            else if (paint.Name == "background-opacity")
                            {
                                if (!TryParseNumericValue(paint.Value, paintPath, 0, 1, out opacity, out var errorPath, out var code, out var message))
                                    throw Error(code, errorPath, message);
                            }
                            else throw Error(StyleErrorCode.Unsupported, paintPath, "Unsupported background paint.");
                        }
                        break;
                    default: throw Error(StyleErrorCode.Unsupported, propertyPath, "Unsupported background property.");
                }
            }
            return new CompiledBackground(id, index, min, max, visible, color, opacity);
        }
        catch (StyleCompileException error)
        {
            AddSkipLayerDiagnostic(diagnostics, error.Code, error.JsonPath, error.Message);
            return null;
        }
    }

    private static CompiledLayer? ParseLayer(
        JsonElement element,
        string path,
        int documentLayerIndex,
        HashSet<string> ids,
        IReadOnlyDictionary<string, StyleErrorCode?> sourceStatuses,
        List<StyleDiagnostic> diagnostics)
    {
        RequireKind(element, JsonValueKind.Object, path);
        var properties = ReadObject(element, path);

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
            "symbol" => StyleLayerType.Symbol,
            "fill-extrusion" => StyleLayerType.FillExtrusion,
            _ => (StyleLayerType?)null,
        };
        if (type is null)
        {
            diagnostics.Add(new StyleDiagnostic(
                StyleErrorCode.Unsupported,
                $"{path}.type",
                $"Layer type '{typeName}' is unsupported; the layer was skipped.",
                RecoveryScope.Layer,
                DiagnosticDisposition.SkipLayer) { SkipReason = StyleSkipReason.UnsupportedLayerType });
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Name is "id" or "type" or "source" or "source-layer" or "minzoom" or "maxzoom"
                or "filter" or "layout" or "paint" or "metadata")
            {
                continue;
            }

            diagnostics.Add(new StyleDiagnostic(
                StyleErrorCode.Unsupported,
                $"{path}.{property.Name}",
                $"Property '{property.Name}' is unsupported; the layer was skipped.",
                RecoveryScope.Layer,
                DiagnosticDisposition.SkipLayer));
            return null;
        }

        if (!properties.TryGetValue("source", out var sourceElement))
        {
            AddSkipLayerDiagnostic(
                diagnostics,
                StyleErrorCode.MissingRequiredProperty,
                $"{path}.source",
                "Required property 'source' is missing; the layer was skipped.");
            return null;
        }

        if (sourceElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(sourceElement.GetString()))
        {
            AddSkipLayerDiagnostic(
                diagnostics,
                StyleErrorCode.InvalidValue,
                $"{path}.source",
                "'source' must be a non-blank string; the layer was skipped.");
            return null;
        }

        var sourceId = sourceElement.GetString()!;
        if (!sourceStatuses.TryGetValue(sourceId, out var sourceFailure))
        {
            diagnostics.Add(new StyleDiagnostic(
                StyleErrorCode.UndefinedSource,
                $"{path}.source",
                $"Source '{sourceId}' is not defined.",
                RecoveryScope.Layer,
                DiagnosticDisposition.SkipLayer) { UndefinedSourceId = sourceId });
            return null;
        }

        if (sourceFailure is not null)
        {
            diagnostics.Add(new StyleDiagnostic(
                sourceFailure.Value,
                $"{path}.source",
                $"Source '{sourceId}' is defined but unusable; the layer was skipped.",
                RecoveryScope.Layer,
                DiagnosticDisposition.SkipLayer) { SkipReason = StyleSkipReason.SourceSkipped });
            return null;
        }

        if (!properties.TryGetValue("source-layer", out var sourceLayerElement))
        {
            AddSkipLayerDiagnostic(
                diagnostics,
                StyleErrorCode.MissingRequiredProperty,
                $"{path}.source-layer",
                "Required property 'source-layer' is missing; the layer was skipped.");
            return null;
        }

        if (sourceLayerElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(sourceLayerElement.GetString()))
        {
            AddSkipLayerDiagnostic(
                diagnostics,
                StyleErrorCode.InvalidValue,
                $"{path}.source-layer",
                "'source-layer' must be a non-blank string; the layer was skipped.");
            return null;
        }

        var sourceLayer = sourceLayerElement.GetString()!;
        var minZoom = OptionalFiniteDouble(properties, "minzoom", path, 0.0);
        var maxZoom = OptionalFiniteDouble(properties, "maxzoom", path, 24.0);
        if (minZoom < 0.0 || maxZoom > 24.0 || minZoom > maxZoom)
        {
            throw Error(StyleErrorCode.InvalidValue, path, "Layer zoom range must satisfy 0 <= minzoom <= maxzoom <= 24.");
        }

        if (!properties.ContainsKey("maxzoom")) maxZoom = double.PositiveInfinity;

        var visible = true;
        var skipLayer = false;
        var filter = CompiledFilter.AlwaysTrue;
        ParsedFillPaint? fillPaint = null;
        ParsedLinePaint? linePaint = null;
        ParsedFillExtrusionPaint? fillExtrusionPaint = null;
        var lineLayout = ParsedLineLayout.Default;
        var symbolLayout = type == StyleLayerType.Symbol ? ParsedSymbolLayout.CreateDefault() : null;
        var symbolPaint = type == StyleLayerType.Symbol ? ParsedSymbolPaint.CreateDefault() : null;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name == "filter")
            {
                try
                {
                    filter = new CompiledFilter(ParseFilter(property.Value, $"{path}.filter"));
                }
                catch (StyleCompileException exception)
                {
                    diagnostics.Add(new StyleDiagnostic(
                        exception.Code,
                        exception.JsonPath,
                        exception.Message,
                        RecoveryScope.Layer,
                        DiagnosticDisposition.SkipLayer));
                    skipLayer = true;
                }
            }
            else if (property.Name == "layout")
            {
                if (type == StyleLayerType.Symbol)
                {
                    ParseSymbolLayout(property.Value, $"{path}.layout", symbolLayout!, diagnostics, ref skipLayer);
                    visible = symbolLayout!.Visible;
                }
                else if (type == StyleLayerType.FillExtrusion)
                {
                    ParseFillExtrusionLayout(property.Value, $"{path}.layout", diagnostics, ref skipLayer, ref visible);
                }
                else
                {
                    lineLayout = ParseLayout(
                        property.Value,
                        $"{path}.layout",
                        diagnostics,
                        ref skipLayer,
                        type == StyleLayerType.Line);
                    visible = lineLayout.Visible;
                }
            }
            else if (property.Name == "paint")
            {
                if (type == StyleLayerType.Fill)
                {
                    fillPaint = ParseFillPaint(property.Value, $"{path}.paint", diagnostics, ref skipLayer);
                }
                else if (type == StyleLayerType.Line)
                {
                    linePaint = ParseLinePaint(property.Value, $"{path}.paint", diagnostics, ref skipLayer);
                }
                else if (type == StyleLayerType.FillExtrusion)
                {
                    fillExtrusionPaint = ParseFillExtrusionPaint(property.Value, $"{path}.paint", diagnostics, ref skipLayer);
                }
                else
                {
                    ParseSymbolPaint(property.Value, $"{path}.paint", symbolPaint!, diagnostics, ref skipLayer);
                }
            }
        }

        if (skipLayer)
        {
            return null;
        }

        if (type == StyleLayerType.Fill)
        {
            var parsed = fillPaint ?? ParsedFillPaint.Default;
            return CompiledLayer.CreateFill(
                id,
                sourceId,
                sourceLayer,
                minZoom,
                maxZoom,
                visible,
                filter,
                parsed.Color,
                parsed.Opacity,
                parsed.OutlineColor,
                documentLayerIndex,
                parsed.Pattern);
        }

        if (type == StyleLayerType.Symbol)
        {
            return CompiledLayer.CreateSymbol(
                id,
                sourceId,
                sourceLayer,
                minZoom,
                maxZoom,
                visible,
                filter,
                symbolLayout!.Create(symbolPaint!),
                documentLayerIndex);
        }

        if (type == StyleLayerType.FillExtrusion)
        {
            var parsed = fillExtrusionPaint ?? ParsedFillExtrusionPaint.Default;
            return CompiledLayer.CreateFillExtrusion(
                id,
                sourceId,
                sourceLayer,
                minZoom,
                maxZoom,
                visible,
                filter,
                parsed.ToCompiled(),
                documentLayerIndex);
        }

        var parsedLine = linePaint ?? ParsedLinePaint.Default;
        var hasDash = !parsedLine.DashArray.TryGetConstant(out var lineDashes) || lineDashes.Count > 0;
        var hasOffset = !parsedLine.Offset.TryGetConstant(out var lineOffset) || lineOffset != 0;
        var hasGap = !parsedLine.GapWidth.TryGetConstant(out var lineGap) || lineGap != 0;
        if ((hasOffset && hasDash) || (hasGap && lineLayout.Cap != LineCap.Butt))
        {
            var property = hasOffset && hasDash ? "line-offset" : "line-gap-width";
            AddSkipLayerDiagnostic(diagnostics, StyleErrorCode.Unsupported, $"{path}.paint.{property}",
                $"This combination of '{property}', caps, joins, or dashes is unsupported; the layer was skipped.");
            return null;
        }
        if (lineLayout.Join == LineJoin.Round && lineLayout.RoundLimit > 1.05
            && hasDash && lineLayout.Cap != LineCap.Butt)
        {
            AddSkipLayerDiagnostic(diagnostics, StyleErrorCode.Unsupported, $"{path}.layout.line-round-limit",
                "A round limit above 1.05 with round joins and dashes requires butt caps; the layer was skipped.");
            return null;
        }
        return CompiledLayer.CreateLine(
            id,
            sourceId,
            sourceLayer,
            minZoom,
            maxZoom,
            visible,
            filter,
            parsedLine.Color,
            parsedLine.Opacity,
            parsedLine.Width,
            lineLayout.Cap,
            lineLayout.Join,
            parsedLine.DashArray,
            documentLayerIndex,
            lineLayout.SortKey,
            lineLayout.RoundLimit,
            parsedLine.Offset,
            parsedLine.GapWidth);
    }

    private static ParsedLineLayout ParseLayout(
        JsonElement layout,
        string path,
        List<StyleDiagnostic> diagnostics,
        ref bool skipLayer,
        bool acceptLinePaint)
    {
        RequireKind(layout, JsonValueKind.Object, path);
        var values = ReadObject(layout, path);
        var visible = true;
        var cap = LineCap.Butt;
        var join = LineJoin.Miter;
        StyleValue<double>? sortKey = null;
        var roundLimit = 1.05;
        foreach (var property in layout.EnumerateObject())
        {
            switch (property.Name)
            {
                case "line-sort-key" when acceptLinePaint:
                case "line-round-limit" when acceptLinePaint:
                    try
                    {
                        var propertyPath = $"{path}.{property.Name}";
                        if (property.Name == "line-sort-key")
                        {
                            sortKey = ParseSymbolValue(property.Value, propertyPath, ExpressionType.Number, 0.0,
                                SymbolNumber, allowZoom: false);
                        }
                        else
                        {
                            var value = ParseConstantNumeric(property.Value, propertyPath, 0, double.MaxValue);
                            value.TryGetConstant(out roundLimit);
                        }
                    }
                    catch (StyleCompileException exception)
                    {
                        AddSkipLayerDiagnostic(diagnostics, exception.Code, exception.JsonPath, exception.Message);
                        skipLayer = true;
                    }
                    break;
                case "visibility":
                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        throw Error(StyleErrorCode.InvalidValue, $"{path}.visibility", "visibility must be a string.");
                    }

                    visible = property.Value.GetString() switch
                    {
                        "visible" => true,
                        "none" => false,
                        _ => throw Error(StyleErrorCode.InvalidValue, $"{path}.visibility", "visibility must be 'visible' or 'none'."),
                    };
                    break;
                case "line-cap":
                    if (!acceptLinePaint)
                    {
                        AddDefaultPropertyDiagnostic(diagnostics, property.Name, $"{path}.{property.Name}");
                    }
                    else if (TryParseLineCap(property.Value, $"{path}.{property.Name}", out var parsedCap, out var capCode, out var capMessage))
                    {
                        cap = parsedCap;
                    }
                    else
                    {
                        AddPropertyDefaultDiagnostic(diagnostics, capCode, property.Name, $"{path}.{property.Name}", capMessage);
                    }
                    break;
                case "line-join":
                    if (!acceptLinePaint)
                    {
                        AddDefaultPropertyDiagnostic(diagnostics, property.Name, $"{path}.{property.Name}");
                    }
                    else if (TryParseLineJoin(property.Value, $"{path}.{property.Name}", out var parsedJoin, out var joinCode, out var joinMessage))
                    {
                        join = parsedJoin;
                    }
                    else
                    {
                        AddPropertyDefaultDiagnostic(diagnostics, joinCode, property.Name, $"{path}.{property.Name}", joinMessage);
                    }
                    break;
                default:
                    AddSkipLayerDiagnostic(
                        diagnostics,
                        StyleErrorCode.Unsupported,
                        $"{path}.{property.Name}",
                        $"Layout property '{property.Name}' is unsupported; the layer was skipped.");
                    skipLayer = true;
                    return new ParsedLineLayout(visible, cap, join);
            }
        }

        return new ParsedLineLayout(visible, cap, join, sortKey, roundLimit);
    }

    private static void ParseFillExtrusionLayout(
        JsonElement layout,
        string path,
        List<StyleDiagnostic> diagnostics,
        ref bool skipLayer,
        ref bool visible)
    {
        try
        {
            RequireKind(layout, JsonValueKind.Object, path);
            _ = ReadObject(layout, path);
        }
        catch (StyleCompileException exception)
        {
            AddSkipLayerDiagnostic(diagnostics, exception.Code, exception.JsonPath, exception.Message);
            skipLayer = true;
            return;
        }

        foreach (var property in layout.EnumerateObject())
        {
            var propertyPath = $"{path}.{property.Name}";
            try
            {
                if (property.Name == "visibility")
                {
                    visible = ReadVisibility(property.Value, propertyPath);
                    continue;
                }

                throw Error(
                    StyleErrorCode.Unsupported,
                    propertyPath,
                    $"Layout property '{property.Name}' is unsupported; the layer was skipped.");
            }
            catch (StyleCompileException exception)
            {
                AddSkipLayerDiagnostic(diagnostics, exception.Code, exception.JsonPath, exception.Message);
                skipLayer = true;
            }
        }

    }

    private static ParsedFillExtrusionPaint ParseFillExtrusionPaint(
        JsonElement paint,
        string path,
        List<StyleDiagnostic> diagnostics,
        ref bool skipLayer)
    {
        var values = ParsedFillExtrusionPaint.Default;
        try
        {
            RequireKind(paint, JsonValueKind.Object, path);
            _ = ReadObject(paint, path);
        }
        catch (StyleCompileException exception)
        {
            AddSkipLayerDiagnostic(diagnostics, exception.Code, exception.JsonPath, exception.Message);
            skipLayer = true;
            return values;
        }

        var orderedDiagnostics = new List<(int Ordinal, StyleDiagnostic Diagnostic)>();
        var propertyIndex = 0;
        foreach (var property in paint.EnumerateObject())
        {
            var propertyPath = $"{path}.{property.Name}";
            try
            {
                switch (property.Name)
                {
                    case "fill-extrusion-color":
                        values.Color = NormalizeExtrusionColor(ParseConstantColor(property.Value, propertyPath));
                        break;
                    case "fill-extrusion-opacity":
                        values.Opacity = ParseConstantNumeric(property.Value, propertyPath, 0.0, 1.0);
                        break;
                    case "fill-extrusion-base":
                        values.SawBase = true;
                        values.BasePropertyOrdinal = propertyIndex;
                        values.Base = ParseFillExtrusionNumeric(property.Value, propertyPath);
                        values.HasBase = true;
                        break;
                    case "fill-extrusion-height":
                        values.SawHeight = true;
                        values.Height = ParseFillExtrusionNumeric(property.Value, propertyPath);
                        values.HasHeight = true;
                        break;
                    default:
                        throw Error(
                            StyleErrorCode.Unsupported,
                            propertyPath,
                            $"Paint property '{property.Name}' is unsupported; the layer was skipped.");
                }
            }
            catch (StyleCompileException exception)
            {
                orderedDiagnostics.Add((
                    propertyIndex,
                    new StyleDiagnostic(
                        exception.Code,
                        exception.JsonPath,
                        exception.Message,
                        RecoveryScope.Layer,
                        DiagnosticDisposition.SkipLayer)));
                skipLayer = true;
            }

            propertyIndex++;
        }

        if (values.SawBase && !values.SawHeight && values.HasBase)
        {
            orderedDiagnostics.Add((
                values.BasePropertyOrdinal,
                new StyleDiagnostic(
                    StyleErrorCode.InvalidValue,
                    $"{path}.fill-extrusion-base",
                    "'fill-extrusion-height' must be explicitly present when 'fill-extrusion-base' is present; the layer was skipped.",
                    RecoveryScope.Layer,
                    DiagnosticDisposition.SkipLayer)));
            skipLayer = true;
        }

        if (values.HasBase && values.HasHeight
            && values.Base.TryGetConstant(out var baseValue)
            && values.Height.TryGetConstant(out var heightValue)
            && baseValue > heightValue)
        {
            orderedDiagnostics.Add((
                values.BasePropertyOrdinal,
                new StyleDiagnostic(
                    StyleErrorCode.InvalidValue,
                    $"{path}.fill-extrusion-base",
                    "'fill-extrusion-base' must not exceed 'fill-extrusion-height'; the layer was skipped.",
                    RecoveryScope.Layer,
                    DiagnosticDisposition.SkipLayer)));
            skipLayer = true;
        }

        foreach (var (_, diagnostic) in orderedDiagnostics.OrderBy(static entry => entry.Ordinal))
        {
            diagnostics.Add(diagnostic);
        }

        return values;
    }

    private static StyleValue<StyleColor> NormalizeExtrusionColor(StyleValue<StyleColor> color)
    {
        if (!color.TryGetConstant(out var value))
        {
            return color;
        }

        return StyleValue<StyleColor>.Constant(new StyleColor(value.R, value.G, value.B, byte.MaxValue));
    }

    private static FillExtrusionNumericDescriptor ParseFillExtrusionNumeric(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() == 2
            && element[0].ValueKind == JsonValueKind.String && element[0].ValueEquals("get")
            && element[1].ValueKind == JsonValueKind.String)
        {
            var name = element[1].GetString()!;
            if (string.IsNullOrWhiteSpace(name))
                throw Error(StyleErrorCode.InvalidValue, $"{path}[1]", "Expected a non-blank property name.");
            return FillExtrusionNumericDescriptor.FromIdentity(name);
        }
        if (element.ValueKind == JsonValueKind.Object)
        {
            var properties = ReadObject(element, path);
            if (!properties.TryGetValue("type", out var typeElement))
            {
                throw Error(StyleErrorCode.MissingRequiredProperty, $"{path}.type", "Identity descriptor type is required.");
            }

            if (typeElement.ValueKind != JsonValueKind.String
                || !string.Equals(typeElement.GetString(), "identity", StringComparison.Ordinal))
            {
                throw Error(StyleErrorCode.Unsupported, $"{path}.type", "Only the 'identity' descriptor type is supported.");
            }

            if (!properties.TryGetValue("property", out var propertyElement))
            {
                throw Error(StyleErrorCode.MissingRequiredProperty, $"{path}.property", "Identity descriptor property is required.");
            }

            if (propertyElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(propertyElement.GetString()))
            {
                throw Error(StyleErrorCode.InvalidValue, $"{path}.property", "Identity descriptor property must be a non-blank string.");
            }

            foreach (var property in properties.Keys)
            {
                if (property is "type" or "property")
                {
                    continue;
                }

                throw Error(StyleErrorCode.Unsupported, $"{path}.{property}", "Identity descriptor contains an unsupported property.");
            }

            return FillExtrusionNumericDescriptor.FromIdentity(propertyElement.GetString()!);
        }

        if (element.ValueKind is JsonValueKind.Array)
        {
            ThrowUnsupportedExpression(element, path);
        }

        var value = ReadFiniteDouble(element, path);
        if (value < 0.0)
        {
            throw Error(StyleErrorCode.InvalidValue, path, "Fill-extrusion base and height must be non-negative.");
        }

        return FillExtrusionNumericDescriptor.FromConstant(value);
    }

    private static void ParseSymbolLayout(
        JsonElement layout,
        string path,
        ParsedSymbolLayout values,
        List<StyleDiagnostic> diagnostics,
        ref bool skipLayer)
    {
        try
        {
            RequireKind(layout, JsonValueKind.Object, path);
            _ = ReadObject(layout, path);
        }
        catch (StyleCompileException exception)
        {
            AddSkipLayerDiagnostic(diagnostics, exception.Code, exception.JsonPath, exception.Message);
            skipLayer = true;
            return;
        }

        int? verticalWritingOrdinal = null;
        var verticalOnly = false;
        int? variableAnchorOrdinal = null;
        var radialOffsetOrdinal = 0;
        double? radialOffset = null;
        var placementValid = true;
        var anchorInputsValid = true;
        var ordinal = 0;
        List<(int Ordinal, StyleDiagnostic Diagnostic)>? layoutDiagnostics = null;
        foreach (var property in layout.EnumerateObject())
        {
            ordinal++;
            var propertyPath = $"{path}.{property.Name}";
            try
            {
                switch (property.Name)
                {
                    case "visibility":
                        values.Visible = ReadVisibility(property.Value, propertyPath);
                        break;
                    case "symbol-placement":
                        values.Placement = ParseSymbolPlacement(property.Value, propertyPath);
                        break;
                    case "symbol-spacing":
                        values.Spacing = ParseConstantNumeric(property.Value, propertyPath, 1.0, double.MaxValue);
                        break;
                    case "symbol-avoid-edges":
                        values.AvoidEdges = StyleValue<bool>.Constant(ReadBoolean(property.Value, propertyPath));
                        break;
                    case "symbol-sort-key":
                        values.SortKey = property.Value.ValueKind == JsonValueKind.Array
                            ? ParseSymbolValue<double?>(property.Value, propertyPath, ExpressionType.Number, null,
                                v => SymbolNumber(v), allowInterpolation: false)
                            : ParseConstantNullableNumeric(property.Value, propertyPath);
                        break;
                    case "symbol-z-order":
                        values.ZOrder = ParseEnum(property.Value, propertyPath, new Dictionary<string, SymbolZOrder>(StringComparer.Ordinal)
                        {
                            ["auto"] = SymbolZOrder.Auto, ["viewport-y"] = SymbolZOrder.ViewportY, ["source"] = SymbolZOrder.Source,
                        });
                        break;
                    case "text-field":
                        values.TextField = property.Value.ValueKind == JsonValueKind.Array
                            ? ParseSymbolValue(property.Value, propertyPath, ExpressionType.Value, string.Empty, StyleExpression.StringValue, allowInterpolation: false, allowFormat: true)
                            : ParseTemplate(property.Value, propertyPath);
                        break;
                    case "text-font":
                        values.TextFont = IsFontExpression(property.Value)
                            ? ParseSymbolValue<IReadOnlyList<string>>(property.Value, propertyPath, ExpressionType.Array, values.TextFont.Evaluate(new(0, null)).Value, ConvertFontExpression, allowZoom: false)
                            : ParseFont(property.Value, propertyPath);
                        break;
                    case "text-size":
                        values.TextSize = property.Value.ValueKind == JsonValueKind.Array
                            ? ParseSymbolNumber(property.Value, propertyPath, 16, 0)
                            : ParseRequiredNumeric(property.Value, propertyPath, 0.0, double.MaxValue);
                        break;
                    case "text-max-width":
                        values.TextMaxWidth = ParseConstantNumeric(property.Value, propertyPath, 0.0, double.MaxValue);
                        break;
                    case "text-line-height":
                        values.TextLineHeight = ParseConstantNumeric(property.Value, propertyPath, 0.0, double.MaxValue);
                        break;
                    case "text-letter-spacing":
                        values.TextLetterSpacing = ParseConstantNumeric(property.Value, propertyPath, double.MinValue, double.MaxValue);
                        break;
                    case "text-justify":
                        values.TextJustify = ParseEnum(property.Value, propertyPath, new Dictionary<string, SymbolJustify>(StringComparer.Ordinal)
                        {
                            ["auto"] = SymbolJustify.Auto, ["left"] = SymbolJustify.Left, ["center"] = SymbolJustify.Center, ["right"] = SymbolJustify.Right,
                        });
                        break;
                    case "text-anchor":
                        values.TextAnchor = ParseTextAnchor(property.Value, propertyPath, new Dictionary<string, SymbolAnchor>(StringComparer.Ordinal)
                        {
                            ["center"] = SymbolAnchor.Center, ["top"] = SymbolAnchor.Top, ["bottom"] = SymbolAnchor.Bottom,
                            ["left"] = SymbolAnchor.Left, ["right"] = SymbolAnchor.Right, ["top-left"] = SymbolAnchor.TopLeft,
                            ["top-right"] = SymbolAnchor.TopRight, ["bottom-left"] = SymbolAnchor.BottomLeft, ["bottom-right"] = SymbolAnchor.BottomRight,
                        });
                        break;
                    case "text-pitch-alignment":
                        // Without camera pitch, all three alignments produce the same geometry.
                        if (property.Value.ValueKind != JsonValueKind.String
                            || property.Value.GetString() is not ("map" or "viewport" or "auto"))
                            throw Error(StyleErrorCode.InvalidValue, propertyPath,
                                "text-pitch-alignment must be the constant 'map', 'viewport', or 'auto'.");
                        break;
                    case "text-writing-mode":
                        ValidateSymbolLayoutStrings(property.Value, propertyPath, "text-writing-mode",
                            static mode => mode is "horizontal" or "vertical");
                        if (property.Value.EnumerateArray().Any(mode => mode.GetString() == "vertical"))
                        {
                            verticalWritingOrdinal = ordinal;
                            verticalOnly = property.Value.EnumerateArray().All(mode => mode.GetString() == "vertical");
                        }
                        break;
                    case "text-variable-anchor":
                        variableAnchorOrdinal = ordinal;
                        (values.TextVariableAnchors, values.AnchorStops) = ParseVariableAnchors(property.Value, propertyPath);
                        break;
                    case "text-radial-offset":
                        radialOffset = ReadFiniteDouble(property.Value, propertyPath);
                        radialOffsetOrdinal = ordinal;
                        break;
                    case "text-offset":
                        values.TextOffset = ParseOffset(property.Value, propertyPath);
                        break;
                    case "text-rotate":
                        values.TextRotate = ParseConstantNumeric(property.Value, propertyPath, double.MinValue, double.MaxValue);
                        break;
                    case "text-max-angle":
                        values.TextMaxAngle = ParseRequiredNumeric(property.Value, propertyPath, double.MinValue, double.MaxValue);
                        break;
                    case "text-keep-upright":
                        values.TextKeepUpright = ParseConstantBoolean(property.Value, propertyPath);
                        break;
                    case "text-padding":
                        values.TextPadding = ParseSymbolPadding(property.Value, propertyPath);
                        break;
                    case "text-rotation-alignment":
                        values.TextRotationAlignment = ParseEnum(property.Value, propertyPath, new Dictionary<string, SymbolRotationAlignment>(StringComparer.Ordinal)
                        {
                            ["auto"] = SymbolRotationAlignment.Auto, ["map"] = SymbolRotationAlignment.Map, ["viewport"] = SymbolRotationAlignment.Viewport,
                        });
                        break;
                    case "text-transform":
                        values.TextTransform = ParseEnum(property.Value, propertyPath, new Dictionary<string, SymbolTransform>(StringComparer.Ordinal)
                        {
                            ["none"] = SymbolTransform.None, ["uppercase"] = SymbolTransform.Uppercase, ["lowercase"] = SymbolTransform.Lowercase,
                        });
                        break;
                    case "text-allow-overlap":
                        values.TextAllowOverlap = StyleValue<bool>.Constant(ReadBoolean(property.Value, propertyPath));
                        break;
                    case "text-ignore-placement":
                        values.TextIgnorePlacement = StyleValue<bool>.Constant(ReadBoolean(property.Value, propertyPath));
                        break;
                    case "text-optional":
                        values.TextOptional = StyleValue<bool>.Constant(ReadBoolean(property.Value, propertyPath));
                        break;
                    case "icon-image":
                        values.IconImage = property.Value.ValueKind == JsonValueKind.Array
                            ? ParseSymbolValue(property.Value, propertyPath, ExpressionType.Value, string.Empty,
                                StyleExpression.StringValue, allowInterpolation: false)
                            : ParseIconImage(property.Value, propertyPath);
                        break;
                    case "icon-text-fit":
                        if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() != "none")
                            throw Error(StyleErrorCode.Unsupported, propertyPath, "Only icon-text-fit 'none' is supported.");
                        break;
                    case "icon-size":
                        values.IconSize = property.Value.ValueKind == JsonValueKind.Array
                            ? ParseSymbolNumber(property.Value, propertyPath, 1, 0)
                            : ParseRequiredNumeric(property.Value, propertyPath, 0.0, double.MaxValue);
                        break;
                    case "icon-rotate":
                        values.IconRotate = property.Value.ValueKind == JsonValueKind.Array
                            ? ParseSymbolNumber(property.Value, propertyPath, 0)
                            : ParseConstantNumeric(property.Value, propertyPath, double.MinValue, double.MaxValue);
                        break;
                    case "icon-keep-upright":
                        values.IconKeepUpright = ParseConstantBoolean(property.Value, propertyPath);
                        break;
                    case "icon-anchor":
                        if (property.Value.ValueKind != JsonValueKind.String)
                        {
                            ThrowUnsupportedExpression(property.Value, propertyPath);
                        }
                        values.IconAnchor = ParseEnum(property.Value, propertyPath, new Dictionary<string, SymbolAnchor>(StringComparer.Ordinal)
                        {
                            ["center"] = SymbolAnchor.Center, ["top"] = SymbolAnchor.Top, ["bottom"] = SymbolAnchor.Bottom,
                            ["left"] = SymbolAnchor.Left, ["right"] = SymbolAnchor.Right, ["top-left"] = SymbolAnchor.TopLeft,
                            ["top-right"] = SymbolAnchor.TopRight, ["bottom-left"] = SymbolAnchor.BottomLeft, ["bottom-right"] = SymbolAnchor.BottomRight,
                        });
                        break;
                    case "icon-offset":
                        values.IconOffset = ParseOffset(property.Value, propertyPath, "icon-offset");
                        break;
                    case "icon-padding":
                        values.IconPadding = ParseSymbolPadding(property.Value, propertyPath);
                        break;
                    case "icon-rotation-alignment":
                        values.IconRotationAlignment = ParseEnum(property.Value, propertyPath, new Dictionary<string, SymbolRotationAlignment>(StringComparer.Ordinal)
                        {
                            ["auto"] = SymbolRotationAlignment.Auto, ["map"] = SymbolRotationAlignment.Map, ["viewport"] = SymbolRotationAlignment.Viewport,
                        });
                        break;
                    case "icon-allow-overlap":
                        values.IconAllowOverlap = StyleValue<bool>.Constant(ReadBoolean(property.Value, propertyPath));
                        break;
                    case "icon-ignore-placement":
                        values.IconIgnorePlacement = StyleValue<bool>.Constant(ReadBoolean(property.Value, propertyPath));
                        break;
                    case "icon-optional":
                        values.IconOptional = StyleValue<bool>.Constant(ReadBoolean(property.Value, propertyPath));
                        break;
                    default:
                        throw Error(StyleErrorCode.Unsupported, propertyPath, $"Layout property '{property.Name}' is unsupported; the layer was skipped.");
                }
            }
            catch (StyleCompileException exception)
            {
                (layoutDiagnostics ??= []).Add((ordinal, new StyleDiagnostic(exception.Code,
                    exception.JsonPath, exception.Message, RecoveryScope.Layer, DiagnosticDisposition.SkipLayer)));
                if (property.Name == "symbol-placement") placementValid = false;
                if (property.Name is "text-variable-anchor" or "text-radial-offset" or "text-offset" or "text-rotation-alignment"
                    or "text-size" or "text-rotate" or "text-anchor" or "text-writing-mode" or "icon-text-fit"
                    or "text-allow-overlap" or "icon-allow-overlap" or "text-optional" or "icon-optional"
                    or "text-ignore-placement" or "icon-ignore-placement")
                    anchorInputsValid = false;
                skipLayer = true;
            }
        }

        if (placementValid && (verticalWritingOrdinal.HasValue || variableAnchorOrdinal.HasValue || radialOffset.HasValue))
        {
            var constantPlacement = values.Placement.TryGetConstant(out var placement);
            if (anchorInputsValid && (variableAnchorOrdinal.HasValue || radialOffset.HasValue))
            {
                var alongLine = constantPlacement && (placement is SymbolPlacement.Line or SymbolPlacement.LineCenter)
                    && values.TextRotationAlignment.TryGetConstant(out var alignment)
                    && (alignment is SymbolRotationAlignment.Map or SymbolRotationAlignment.Auto);
                var zeroTextOffset = values.TextOffset.TryGetConstant(out var offset) && offset[0] == 0 && offset[1] == 0;
                bool IsFalse(StyleValue<bool> value) => value.TryGetConstant(out var flag) && !flag;
                var pointVariable = constantPlacement && placement == SymbolPlacement.Point
                    && !verticalWritingOrdinal.HasValue && values.TextOffset.TryGetConstant(out _)
                    && variableAnchorOrdinal.HasValue != layout.TryGetProperty("text-anchor", out _)
                    && values.TextRotate.TryGetConstant(out var rotation) && rotation == 0
                    && values.TextRotationAlignment.TryGetConstant(out var pointAlignment)
                    && pointAlignment is SymbolRotationAlignment.Auto or SymbolRotationAlignment.Viewport
                    && IsFalse(values.TextAllowOverlap) && IsFalse(values.IconAllowOverlap)
                    && IsFalse(values.TextOptional) && IsFalse(values.IconOptional)
                    && IsFalse(values.TextIgnorePlacement) && IsFalse(values.IconIgnorePlacement);
                var legacySize = pointVariable && values.TextSize is CameraStopsStyleValue<double>;
                if (legacySize || (!pointVariable && (!alongLine || !zeroTextOffset || (!variableAnchorOrdinal.HasValue && radialOffset != 0))))
                {
                    var property = variableAnchorOrdinal.HasValue ? "text-variable-anchor" : "text-radial-offset";
                    (layoutDiagnostics ??= []).Add((variableAnchorOrdinal ?? radialOffsetOrdinal,
                        new StyleDiagnostic(StyleErrorCode.Unsupported, $"{path}.{property}",
                            legacySize
                                ? "text-variable-anchor with legacy stops text-size is unsupported because its collision size does not match MapLibre; the layer was skipped."
                                : $"This use of '{property}' can change label placement and is unsupported; the layer was skipped.",
                            RecoveryScope.Layer, DiagnosticDisposition.SkipLayer)));
                    skipLayer = true;
                }
                if (pointVariable && !legacySize)
                {
                    values.TextRadialOffset = radialOffset ?? 0;
                    values.HasRadialOffset = radialOffset.HasValue;
                }
                else
                {
                    values.TextVariableAnchors = [];
                    values.AnchorStops = [];
                }
            }

            // Nonconstant legacy placement may also place point labels.
            if (verticalWritingOrdinal is { } writingOrdinal && (!constantPlacement || placement == SymbolPlacement.Point))
            {
                values.VerticalPointText = constantPlacement && verticalOnly && !variableAnchorOrdinal.HasValue
                    && values.IconImage.TryGetConstant(out var icon) && icon.Length == 0
                    && values.TextOffset.TryGetConstant(out var offset) && offset[0] == 0 && offset[1] == 0
                    && values.TextRotate.TryGetConstant(out var rotation) && rotation == 0
                    && values.TextRotationAlignment.TryGetConstant(out var alignment)
                    && alignment is SymbolRotationAlignment.Auto or SymbolRotationAlignment.Viewport;
                if (!values.VerticalPointText)
                    (layoutDiagnostics ??= []).Add((writingOrdinal,
                        new StyleDiagnostic(StyleErrorCode.Unsupported, $"{path}.text-writing-mode",
                            "Vertical text is drawn horizontally.", RecoveryScope.Property, DiagnosticDisposition.DefaultProperty)));
            }
        }

        static bool IsLine(SymbolPlacement placement) => placement is SymbolPlacement.Line or SymbolPlacement.LineCenter;
        var constantLine = values.Placement.TryGetConstant(out var linePlacement) && IsLine(linePlacement);
        var placementStops = values.Placement as DiscreteStopsStyleValue<SymbolPlacement>;
        if (!skipLayer && (constantLine || placementStops is not null)
            && values.TextRotationAlignment.TryGetConstant(out var lineAlignment)
            && lineAlignment is SymbolRotationAlignment.Auto or SymbolRotationAlignment.Map
            && values.TextKeepUpright.TryGetConstant(out var keepLineUpright) && keepLineUpright
            && (!values.TextField.TryGetConstant(out var lineText) || lineText.Length != 0))
        {
            var compatibleGeometry = values.TextRotate.TryGetConstant(out var lineRotate) && lineRotate == 0
                && values.TextOffset.TryGetConstant(out var lineOffset) && lineOffset[0] == 0 && lineOffset[1] == 0
                && values.IconImage.TryGetConstant(out var lineIcon) && lineIcon.Length == 0;
            values.VerticalLineText = constantLine && compatibleGeometry
                && values.TextAnchor.TryGetConstant(out var lineAnchor) && lineAnchor == SymbolAnchor.Center;
            var lineFromStops = placementStops?.AnyReachableValue(IsLine) == true;
            if ((constantLine && !values.VerticalLineText) || lineFromStops)
                (layoutDiagnostics ??= []).Add((ordinal + 1,
                    new StyleDiagnostic(StyleErrorCode.Unsupported, path,
                        "Vertical line text is drawn horizontally.", RecoveryScope.Property, DiagnosticDisposition.DefaultProperty)));
        }

        if (layoutDiagnostics is not null)
            foreach (var (_, diagnostic) in layoutDiagnostics.OrderBy(static entry => entry.Ordinal))
                diagnostics.Add(diagnostic);
    }

    private static (IReadOnlyList<SymbolAnchor>, IReadOnlyList<(double Zoom, IReadOnlyList<SymbolAnchor> Anchors)>)
        ParseVariableAnchors(JsonElement expression, string propertyPath)
    {
        IReadOnlyList<SymbolAnchor> Names(JsonElement value)
        {
            ValidateSymbolLayoutStrings(value, propertyPath, "text-variable-anchor",
                static anchor => anchor is "center" or "left" or "right" or "top" or "bottom"
                    or "top-left" or "top-right" or "bottom-left" or "bottom-right");
            return value.EnumerateArray().Select(anchor => anchor.GetString() switch
            {
                "top" => SymbolAnchor.Top, "bottom" => SymbolAnchor.Bottom,
                "left" => SymbolAnchor.Left, "right" => SymbolAnchor.Right,
                "top-left" => SymbolAnchor.TopLeft, "top-right" => SymbolAnchor.TopRight,
                "bottom-left" => SymbolAnchor.BottomLeft, "bottom-right" => SymbolAnchor.BottomRight,
                _ => SymbolAnchor.Center,
            }).ToArray();
        }

        if (expression.ValueKind != JsonValueKind.Array || expression.GetArrayLength() == 0
            || expression[0].ValueKind != JsonValueKind.String || !expression[0].ValueEquals("step"))
            return (Names(expression), []);
        var length = expression.GetArrayLength();
        if (length < 5 || length % 2 == 0 || expression[1].ValueKind != JsonValueKind.Array
            || expression[1].GetArrayLength() != 1 || expression[1][0].ValueKind != JsonValueKind.String
            || !expression[1][0].ValueEquals("zoom"))
            throw Error(StyleErrorCode.Unsupported, propertyPath, "text-variable-anchor requires a zoom step.");

        IReadOnlyList<SymbolAnchor> Literal(JsonElement output)
        {
            if (output.ValueKind != JsonValueKind.Array || output.GetArrayLength() != 2
                || output[0].ValueKind != JsonValueKind.String || !output[0].ValueEquals("literal"))
                throw Error(StyleErrorCode.InvalidValue, propertyPath, "Expected literal anchor list.");
            return Names(output[1]);
        }

        var stops = new List<(double Zoom, IReadOnlyList<SymbolAnchor> Anchors)>();
        for (var i = 3; i < length; i += 2)
        {
            var zoom = ReadFiniteDouble(expression[i], propertyPath);
            if (stops.Count > 0 && zoom <= stops[^1].Zoom)
                throw Error(StyleErrorCode.InvalidValue, propertyPath, "Anchor stops must be strictly increasing.");
            stops.Add((zoom, Literal(expression[i + 1])));
        }
        return (Literal(expression[2]), stops);
    }

    private static void ValidateSymbolLayoutStrings(
        JsonElement value, string path, string property, Func<string?, bool> isAllowed)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0
            || value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || !isAllowed(item.GetString())))
            throw Error(StyleErrorCode.InvalidValue, path,
                $"'{property}' must be a non-empty constant array of supported names.");
    }

    private static void ParseSymbolPaint(
        JsonElement paint,
        string path,
        ParsedSymbolPaint values,
        List<StyleDiagnostic> diagnostics,
        ref bool skipLayer)
    {
        try
        {
            RequireKind(paint, JsonValueKind.Object, path);
            _ = ReadObject(paint, path);
        }
        catch (StyleCompileException exception)
        {
            AddSkipLayerDiagnostic(diagnostics, exception.Code, exception.JsonPath, exception.Message);
            skipLayer = true;
            return;
        }

        foreach (var property in paint.EnumerateObject())
        {
            var propertyPath = $"{path}.{property.Name}";
            try
            {
                switch (property.Name)
                {
                    case "icon-opacity":
                        values.IconOpacity = property.Value.ValueKind == JsonValueKind.Array
                            ? ParseSymbolNumber(property.Value, propertyPath, 1, 0, 1)
                            : ParseConstantNumeric(property.Value, propertyPath, 0.0, 1.0);
                        break;
                    case "text-opacity":
                        values.TextOpacity = ParseConstantNumeric(property.Value, propertyPath, 0.0, 1.0);
                        break;
                    case "text-color":
                        values.TextColor = property.Value.ValueKind == JsonValueKind.Array
                            ? ParseSymbolValue(property.Value, propertyPath, ExpressionType.Color, Black, v => ((ExpressionColor)v!).ToStyleColor())
                            : ParseConstantColor(property.Value, propertyPath);
                        break;
                    case "text-halo-color":
                        values.TextHaloColor = property.Value.ValueKind == JsonValueKind.Array
                            ? ParseSymbolValue(property.Value, propertyPath, ExpressionType.Color, new StyleColor(0, 0, 0, 0), v => ((ExpressionColor)v!).ToStyleColor())
                            : ParseConstantColor(property.Value, propertyPath);
                        break;
                    case "text-halo-width":
                        values.TextHaloWidth = ParseConstantNumeric(property.Value, propertyPath, 0.0, double.MaxValue);
                        break;
                    case "text-halo-blur":
                        values.TextHaloBlur = ParseConstantNumeric(property.Value, propertyPath, 0.0, double.MaxValue);
                        break;
                    default:
                        throw Error(StyleErrorCode.Unsupported, propertyPath, $"Paint property '{property.Name}' is unsupported; the layer was skipped.");
                }
            }
            catch (StyleCompileException exception)
            {
                AddSkipLayerDiagnostic(diagnostics, exception.Code, exception.JsonPath, exception.Message);
                skipLayer = true;
            }
        }
    }

    private static bool ReadVisibility(JsonElement element, string path)
    {
        var value = RequiredStringValue(element, path);
        return value switch
        {
            "visible" => true,
            "none" => false,
            _ => throw Error(StyleErrorCode.InvalidValue, path, "visibility must be 'visible' or 'none'."),
        };
    }

    private static bool ReadBoolean(JsonElement element, string path)
    {
        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return element.GetBoolean();
        }

        throw Error(StyleErrorCode.InvalidValue, path, "Expected a boolean.");
    }

    private static string RequiredStringValue(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw Error(StyleErrorCode.InvalidValue, path, "Expected a string.");
        }

        return element.GetString()!;
    }

    private static StyleValue<T> ParseEnum<T>(JsonElement element, string path, IReadOnlyDictionary<string, T> values)
    {
        var text = RequiredStringValue(element, path);
        if (!values.TryGetValue(text, out var value))
        {
            throw Error(StyleErrorCode.InvalidValue, path, $"Unknown enum value '{text}'.");
        }

        return StyleValue<T>.Constant(value);
    }

    private static StyleValue<double> ParseRequiredNumeric(JsonElement element, string path, double minimum, double maximum)
    {
        if (!TryParseNumericValue(element, path, minimum, maximum, out var value, out var errorPath, out var code, out var message))
        {
            throw Error(code, errorPath, message);
        }

        return value;
    }

    private static StyleValue<double> ParseConstantNumeric(JsonElement element, string path, double minimum, double maximum)
    {
        if (element.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
        {
            ThrowUnsupportedExpression(element, path);
        }

        return StyleValue<double>.Constant(ReadRangeValue(element, path, minimum, maximum));
    }

    private static StyleValue<StyleColor> ParseConstantColor(JsonElement element, string path)
    {
        if (element.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
        {
            ThrowUnsupportedExpression(element, path);
        }

        if (!TryParseColor(element, path, out var color, out var code, out var message))
        {
            throw Error(code, path, message);
        }

        return StyleValue<StyleColor>.Constant(color);
    }

    private static StyleValue<T> ParseSymbolValue<T>(JsonElement element, string path, ExpressionType type, T fallback, Func<object?, T> convert,
        bool allowZoom = true, bool allowInterpolation = true, bool allowFormat = false)
    {
        var expression = StyleExpression.Parse(element, path, type, allowFormat);
        if (!allowZoom && expression.Dependencies.HasFlag(StyleDependencies.Zoom))
            throw Error(StyleErrorCode.Unsupported, path, "Zoom-dependent expressions are unsupported for this property.");
        expression.ValidatePropertyZoom(path, allowInterpolation);
        return new ExpressionStyleValue<T>(expression, fallback, convert);
    }

    private static double SymbolNumber(object? value) => value is double number && double.IsFinite(number)
        ? number : throw new ExpressionEvaluationException();

    private static StyleValue<double> ParseSymbolNumber(JsonElement element, string path, double fallback,
        double min = double.MinValue, double max = double.MaxValue) =>
        ParseSymbolValue(element, path, ExpressionType.Number, fallback, value =>
        {
            var number = SymbolNumber(value);
            return number >= min && number <= max ? number : throw new ExpressionEvaluationException();
        });

    private static StyleValue<SymbolAnchor> ParseTextAnchor(JsonElement element, string path, IReadOnlyDictionary<string, SymbolAnchor> values) =>
        element.ValueKind == JsonValueKind.Array
            ? ParseSymbolValue(element, path, ExpressionType.String, SymbolAnchor.Center,
                value => value is string name && values.TryGetValue(name, out var anchor) ? anchor : throw new ExpressionEvaluationException(),
                allowInterpolation: false)
            : ParseEnum(element, path, values);

    private static bool IsFontExpression(JsonElement element) => element.ValueKind == JsonValueKind.Array
        && element.GetArrayLength() > 1 && element[0].ValueKind == JsonValueKind.String
        && element[0].GetString() is "match" or "case" or "let" or "step" or "literal" or "get";

    internal static IReadOnlyList<string> ConvertFontExpression(object? value)
    {
        if (value is not object?[] { Length: > 0 } names || names.Any(name => name is not string s || string.IsNullOrWhiteSpace(s)))
            throw new ExpressionEvaluationException();
        return Array.AsReadOnly(names.Cast<string>().ToArray());
    }

    private static StyleValue<string> ParseTemplate(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            if (element.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
            {
                ThrowUnsupportedExpression(element, path);
            }

            throw Error(StyleErrorCode.InvalidValue, path, "Expected a string.");
        }

        return FeatureTokenParser.ParseStringTemplate(element.GetString()!, path);
    }

    private static StyleValue<IReadOnlyList<string>> ParseFont(JsonElement element, string path)
    {
        var values = new List<string>();
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    throw Error(StyleErrorCode.InvalidValue, path, "text-font entries must be non-blank strings.");
                }

                values.Add(item.GetString()!);
            }

            if (values.Count == 0)
            {
                throw Error(StyleErrorCode.InvalidValue, path, "text-font must not be empty.");
            }
        }
        else
        {
            throw Error(StyleErrorCode.InvalidValue, path, "text-font must be a non-empty array of non-blank strings.");
        }

        return StyleValue<IReadOnlyList<string>>.Constant(Array.AsReadOnly(values.ToArray()));
    }

    private static StyleValue<IReadOnlyList<double>> ParseOffset(JsonElement element, string path, string propertyName = "text-offset")
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            ThrowUnsupportedExpression(element, path);
        }

        var items = element.EnumerateArray().ToArray();
        if (items.Length > 0 && items[0].ValueKind == JsonValueKind.String)
        {
            ThrowUnsupportedExpression(element, path);
        }
        if (items.Length != 2)
        {
            throw Error(StyleErrorCode.InvalidValue, path, $"{propertyName} must contain exactly two finite numbers.");
        }

        var result = new double[2];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = ReadFiniteDouble(items[i], $"{path}[{i}]");
        }

        return StyleValue<IReadOnlyList<double>>.Constant(Array.AsReadOnly(result));
    }

    private static StyleValue<double> ParseSymbolPadding(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Array)
            return ParseConstantNumeric(element, path, 0, double.MaxValue);
        if (element.GetArrayLength() == 0 || element[0].ValueKind != JsonValueKind.String
            || element[0].GetString() is not ("step" or "interpolate"))
            ThrowUnsupportedExpression(element, path);
        var padding = ParseSymbolNumber(element, path, 2, 0);
        if (padding.Dependencies != StyleDependencies.Zoom)
            throw Error(StyleErrorCode.Unsupported, path, "Padding requires a zoom-only curve.");
        return padding;
    }

    private static StyleValue<SymbolPlacement> ParseSymbolPlacement(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() >= 5
            && element.GetArrayLength() % 2 == 1 && element[0].ValueKind == JsonValueKind.String
            && element[0].ValueEquals("step") && element[1].ValueKind == JsonValueKind.Array
            && element[1].GetArrayLength() == 1 && element[1][0].ValueKind == JsonValueKind.String
            && element[1][0].ValueEquals("zoom"))
        {
            var steps = new List<CameraStop<SymbolPlacement>>();
            var threshold = double.NegativeInfinity;
            for (int i = 2; i < element.GetArrayLength(); i += 2)
            {
                if (i > 2)
                {
                    var next = ReadFiniteDouble(element[i - 1], $"{path}[{i - 1}]");
                    if (next <= threshold)
                        throw Error(StyleErrorCode.InvalidValue, path, "Placement step stops must strictly increase.");
                    threshold = next;
                }
                var placement = RequiredStringValue(element[i], $"{path}[{i}]") switch
                {
                    "point" => SymbolPlacement.Point,
                    "line" => SymbolPlacement.Line,
                    "line-center" => SymbolPlacement.LineCenter,
                    _ => throw Error(StyleErrorCode.InvalidValue, path, "Invalid placement step output.")
                };
                steps.Add(new(threshold, placement));
            }
            return StyleValue<SymbolPlacement>.DiscreteStops(steps);
        }
        if (element.ValueKind == JsonValueKind.String)
        {
            return ParseEnum(element, path, new Dictionary<string, SymbolPlacement>(StringComparer.Ordinal)
            {
                ["point"] = SymbolPlacement.Point, ["line"] = SymbolPlacement.Line, ["line-center"] = SymbolPlacement.LineCenter,
            });
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            ThrowUnsupportedExpression(element, path);
        }

        if (!TryReadStopsHeader(element, path, out var stopElements, out _, out var code, out var errorPath, out var message))
        {
            throw Error(code, errorPath, message);
        }

        var stops = new List<CameraStop<SymbolPlacement>>();
        var previous = double.NegativeInfinity;
        foreach (var stop in stopElements)
        {
            var stopPath = $"{path}.stops[{stops.Count}]";
            var tuple = stop.ValueKind == JsonValueKind.Array ? stop.EnumerateArray().ToArray() : [];
            if (tuple.Length != 2 || !TryReadFiniteStopNumber(tuple[0], out var zoom) || zoom < previous)
            {
                throw Error(StyleErrorCode.InvalidValue, stopPath, "symbol-placement stops must contain a finite, non-decreasing zoom and a value.");
            }

            var value = RequiredStringValue(tuple[1], $"{stopPath}[1]");
            if (value is not ("point" or "line" or "line-center"))
            {
                throw Error(StyleErrorCode.InvalidValue, $"{stopPath}[1]", "symbol-placement stop values must be 'point', 'line', or 'line-center'.");
            }

            stops.Add(new CameraStop<SymbolPlacement>(zoom, value switch
            {
                "point" => SymbolPlacement.Point,
                "line" => SymbolPlacement.Line,
                _ => SymbolPlacement.LineCenter,
            }));
            previous = zoom;
        }

        return StyleValue<SymbolPlacement>.DiscreteStops(stops.AsReadOnly());
    }

    private static StyleValue<bool> ParseConstantBoolean(JsonElement element, string path)
    {
        if (element.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            ThrowUnsupportedExpression(element, path);
        }

        return StyleValue<bool>.Constant(ReadBoolean(element, path));
    }

    private static StyleValue<string> ParseIconImage(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            return FeatureTokenParser.ParseStringTemplate(element.GetString()!, path);
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            ThrowUnsupportedExpression(element, path);
        }

        if (!TryReadStopsHeader(element, path, out var stopElements, out _, out var code, out var errorPath, out var message))
        {
            throw Error(code, errorPath, message);
        }

        var stops = new List<CameraStop<string>>();
        var previous = double.NegativeInfinity;
        foreach (var stop in stopElements)
        {
            var stopPath = $"{path}.stops[{stops.Count}]";
            var tuple = stop.ValueKind == JsonValueKind.Array ? stop.EnumerateArray().ToArray() : [];
            if (tuple.Length != 2 || !TryReadFiniteStopNumber(tuple[0], out var zoom) || zoom < previous)
            {
                throw Error(StyleErrorCode.InvalidValue, stopPath, "icon-image stops must contain a finite, non-decreasing zoom and a value.");
            }

            var value = RequiredStringValue(tuple[1], $"{stopPath}[1]");
            stops.Add(new CameraStop<string>(zoom, value));
            previous = zoom;
        }

        return StyleValue<string>.DiscreteStops(stops.AsReadOnly());
    }

    private static StyleValue<double?> ParseConstantNullableNumeric(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return StyleValue<double?>.Constant(null);
        }

        if (element.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
        {
            ThrowUnsupportedExpression(element, path);
        }

        return StyleValue<double?>.Constant(ReadFiniteDouble(element, path));
    }

    private static ParsedFillPaint ParseFillPaint(
        JsonElement paint,
        string path,
        List<StyleDiagnostic> diagnostics,
        ref bool skipLayer)
    {
        RequireKind(paint, JsonValueKind.Object, path);
        var values = ReadObject(paint, path);
        var color = StyleValue<StyleColor>.Constant(Black);
        var outline = StyleValue<StyleColor>.Constant(Black);
        var opacity = StyleValue<double>.Constant(1.0);
        string? pattern = null;
        var hasColor = false;
        foreach (var property in paint.EnumerateObject())
        {
            var propertyPath = $"{path}.{property.Name}";
            switch (property.Name)
            {
                case "fill-color":
                    if (TryParseColorValue(property.Value, propertyPath, out var fillColor, out var fillErrorPath, out var fillCode, out var fillMessage))
                    {
                        color = fillColor;
                        hasColor = true;
                    }
                    else
                    {
                        AddSkipLayerDiagnostic(diagnostics, fillCode, fillErrorPath, fillMessage);
                        skipLayer = true;
                    }
                    break;
                case "fill-outline-color":
                    if (TryParseColorValue(property.Value, propertyPath, out var outlineColor, out var outlineErrorPath, out var outlineCode, out var outlineMessage))
                    {
                        outline = outlineColor;
                    }
                    else
                    {
                        AddSkipLayerDiagnostic(diagnostics, outlineCode, outlineErrorPath, outlineMessage);
                        skipLayer = true;
                    }
                    break;
                case "fill-opacity":
                    if (TryParseNumericValue(property.Value, propertyPath, 0.0, 1.0, out var parsedOpacity, out var opacityErrorPath, out var opacityCode, out var opacityMessage))
                    {
                        opacity = parsedOpacity;
                    }
                    else
                    {
                        AddSkipLayerDiagnostic(diagnostics, opacityCode, opacityErrorPath, opacityMessage);
                        skipLayer = true;
                    }
                    break;
                case "fill-antialias":
                case "line-blur":
                    AddDefaultPropertyDiagnostic(diagnostics, property.Name, propertyPath);
                    break;
                case "fill-translate-anchor":
                    break;
                case "fill-translate":
                    AddSkipLayerDiagnostic(
                        diagnostics,
                        StyleErrorCode.Unsupported,
                        propertyPath,
                        $"Paint property '{property.Name}' is unsupported; the layer was skipped.");
                    skipLayer = true;
                    break;
                case "fill-pattern" when property.Value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(property.Value.GetString()):
                    pattern = property.Value.GetString();
                    break;
                case "fill-pattern":
                case "line-gap-width":
                    AddSkipLayerDiagnostic(
                        diagnostics,
                        StyleErrorCode.Unsupported,
                        propertyPath,
                        $"Paint property '{property.Name}' is unsupported; the layer was skipped.");
                    skipLayer = true;
                    return new ParsedFillPaint(color, opacity, outline);
                default:
                    AddSkipLayerDiagnostic(
                        diagnostics,
                        StyleErrorCode.Unsupported,
                        propertyPath,
                        $"Paint property '{property.Name}' is unsupported; the layer was skipped.");
                    skipLayer = true;
                    break;
            }
        }

        if (!hasColor)
        {
            outline = color;
        }

        if (!values.ContainsKey("fill-outline-color"))
        {
            outline = color;
        }

        return new ParsedFillPaint(color, opacity, outline, pattern);
    }

    private static ParsedLinePaint ParseLinePaint(
        JsonElement paint,
        string path,
        List<StyleDiagnostic> diagnostics,
        ref bool skipLayer)
    {
        RequireKind(paint, JsonValueKind.Object, path);
        var color = StyleValue<StyleColor>.Constant(Black);
        var opacity = StyleValue<double>.Constant(1.0);
        var width = StyleValue<double>.Constant(1.0);
        var dashArray = StyleValue<IReadOnlyList<double>>.Constant(Array.Empty<double>());
        var offset = StyleValue<double>.Constant(0);
        var gapWidth = StyleValue<double>.Constant(0);
        foreach (var property in paint.EnumerateObject())
        {
            var propertyPath = $"{path}.{property.Name}";
            switch (property.Name)
            {
                case "line-color":
                    if (TryParseColorValue(property.Value, propertyPath, out var lineColor, out var lineErrorPath, out var lineCode, out var lineMessage))
                    {
                        color = lineColor;
                    }
                    else
                    {
                        AddSkipLayerDiagnostic(diagnostics, lineCode, lineErrorPath, lineMessage);
                        skipLayer = true;
                    }
                    break;
                case "line-opacity":
                    if (TryParseNumericValue(property.Value, propertyPath, 0.0, 1.0, out var parsedOpacity, out var opacityErrorPath, out var opacityCode, out var opacityMessage))
                    {
                        opacity = parsedOpacity;
                    }
                    else
                    {
                        AddSkipLayerDiagnostic(diagnostics, opacityCode, opacityErrorPath, opacityMessage);
                        skipLayer = true;
                    }
                    break;
                case "line-width":
                    if (TryParseNumericValue(property.Value, propertyPath, 0.0, double.MaxValue, out var parsedWidth, out var widthErrorPath, out var widthCode, out var widthMessage))
                    {
                        width = parsedWidth;
                    }
                    else
                    {
                        AddSkipLayerDiagnostic(diagnostics, widthCode, widthErrorPath, widthMessage);
                        skipLayer = true;
                    }
                    break;
                case "line-cap":
                case "line-join":
                case "fill-antialias":
                case "line-blur":
                    AddDefaultPropertyDiagnostic(diagnostics, property.Name, propertyPath);
                    break;
                case "line-dasharray":
                    if (TryParseDashArray(property.Value, propertyPath, out var parsedDashArray, out var dashCode, out var dashMessage))
                    {
                        dashArray = parsedDashArray;
                    }
                    else
                    {
                        AddPropertyDefaultDiagnostic(diagnostics, dashCode, property.Name, propertyPath, dashMessage);
                    }
                    break;
                case "fill-translate-anchor":
                    break;
                case "line-offset":
                case "line-gap-width":
                    try
                    {
                        if (TryParseNumericValue(property.Value, propertyPath,
                            property.Name == "line-gap-width" ? 0 : double.MinValue, double.MaxValue,
                            out var distance, out var distancePath, out var distanceCode, out var distanceMessage, fallback: 0))
                        {
                            if (property.Name == "line-offset") offset = distance;
                            else gapWidth = distance;
                        }
                        else
                        {
                            AddSkipLayerDiagnostic(diagnostics, distanceCode, distancePath, distanceMessage);
                            skipLayer = true;
                        }
                    }
                    catch (StyleCompileException exception)
                    {
                        AddSkipLayerDiagnostic(diagnostics, exception.Code, exception.JsonPath, exception.Message);
                        skipLayer = true;
                    }
                    break;
                case "fill-pattern":
                    AddSkipLayerDiagnostic(
                        diagnostics,
                        StyleErrorCode.Unsupported,
                        propertyPath,
                        $"Paint property '{property.Name}' is unsupported; the layer was skipped.");
                    skipLayer = true;
                    return new ParsedLinePaint(color, opacity, width, dashArray, offset, gapWidth);
                case "fill-translate":
                    AddSkipLayerDiagnostic(
                        diagnostics,
                        StyleErrorCode.Unsupported,
                        propertyPath,
                        $"Paint property '{property.Name}' is unsupported; the layer was skipped.");
                    skipLayer = true;
                    break;
                default:
                    AddSkipLayerDiagnostic(
                        diagnostics,
                        StyleErrorCode.Unsupported,
                        propertyPath,
                        $"Paint property '{property.Name}' is unsupported; the layer was skipped.");
                    skipLayer = true;
                    break;
            }
        }

        return new ParsedLinePaint(color, opacity, width, dashArray, offset, gapWidth);
    }

    private static bool TryParseLineCap(
        JsonElement element,
        string path,
        out LineCap value,
        out StyleErrorCode code,
        out string message)
    {
        value = LineCap.Butt;
        if (element.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
        {
            code = StyleErrorCode.Unsupported;
            message = "Expressions and camera stops are unsupported for 'line-cap'; the default is used.";
            return false;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            code = StyleErrorCode.InvalidValue;
            message = "'line-cap' must be one of 'butt', 'round', or 'square'; the default is used.";
            return false;
        }

        switch (element.GetString())
        {
            case "butt":
                value = LineCap.Butt;
                code = default;
                message = string.Empty;
                return true;
            case "round":
                value = LineCap.Round;
                code = default;
                message = string.Empty;
                return true;
            case "square":
                value = LineCap.Square;
                code = default;
                message = string.Empty;
                return true;
            default:
                code = StyleErrorCode.InvalidValue;
                message = "'line-cap' must be one of 'butt', 'round', or 'square'; the default is used.";
                return false;
        }
    }

    private static bool TryParseLineJoin(
        JsonElement element,
        string path,
        out LineJoin value,
        out StyleErrorCode code,
        out string message)
    {
        value = LineJoin.Miter;
        if (element.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
        {
            code = StyleErrorCode.Unsupported;
            message = "Expressions and camera stops are unsupported for 'line-join'; the default is used.";
            return false;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            code = StyleErrorCode.InvalidValue;
            message = "'line-join' must be one of 'miter', 'bevel', or 'round'; the default is used.";
            return false;
        }

        switch (element.GetString())
        {
            case "miter":
                value = LineJoin.Miter;
                code = default;
                message = string.Empty;
                return true;
            case "bevel":
                value = LineJoin.Bevel;
                code = default;
                message = string.Empty;
                return true;
            case "round":
                value = LineJoin.Round;
                code = default;
                message = string.Empty;
                return true;
            default:
                code = StyleErrorCode.InvalidValue;
                message = "'line-join' must be one of 'miter', 'bevel', or 'round'; the default is used.";
                return false;
        }
    }

    private static bool TryParseDashArray(
        JsonElement element,
        string path,
        out StyleValue<IReadOnlyList<double>> value,
        out StyleErrorCode code,
        out string message)
    {
        value = StyleValue<IReadOnlyList<double>>.Constant(Array.Empty<double>());
        code = StyleErrorCode.InvalidValue;
        message = "'line-dasharray' must be a finite, non-negative numeric array; the default is used.";

        if (element.ValueKind == JsonValueKind.Object)
        {
            code = StyleErrorCode.Unsupported;
            message = "Camera-dependent 'line-dasharray' values are unsupported; the default is used.";
            return false;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var items = element.EnumerateArray().ToArray();
        if (items.Length == 0)
        {
            return false;
        }

        // Expression arrays begin with an operator string. Classify those
        // before validating the numeric-array shape.
        if (items[0].ValueKind == JsonValueKind.String)
        {
            if (items.Length == 2 && items[0].GetString() == "literal" && items[1].ValueKind == JsonValueKind.Array)
            {
                if (items[1].EnumerateArray().Any(item => item.ValueKind != JsonValueKind.Number)) return false;
                return TryParseDashArray(items[1], $"{path}[1]", out value, out code, out message);
            }
            code = StyleErrorCode.Unsupported;
            message = "Expression 'line-dasharray' values are unsupported; the default is used.";
            return false;
        }

        var numbers = new double[items.Length];
        var allZero = true;
        for (var index = 0; index < items.Length; index++)
        {
            if (!TryReadFiniteStopNumber(items[index], out var number) || number < 0.0)
            {
                code = StyleErrorCode.InvalidValue;
                message = "'line-dasharray' elements must be finite non-negative numbers; the default is used.";
                return false;
            }

            numbers[index] = number;
            allZero &= number == 0.0;
        }

        if (allZero)
        {
            message = "A zero-only 'line-dasharray' is not drawable; the default is used.";
            return false;
        }

        if ((numbers.Length & 1) != 0)
        {
            numbers = [.. numbers, .. numbers];
        }

        value = StyleValue<IReadOnlyList<double>>.Constant(Array.AsReadOnly(numbers));
        code = default;
        message = string.Empty;
        return true;
    }

    private static bool TryParseColorValue(
        JsonElement element,
        string path,
        out StyleValue<StyleColor> value,
        out string errorPath,
        out StyleErrorCode code,
        out string message)
    {
        value = StyleValue<StyleColor>.Constant(Black);
        errorPath = path;
        code = StyleErrorCode.InvalidValue;
        message = "Color is invalid; the layer was skipped.";

        if (element.ValueKind == JsonValueKind.Array)
        {
            value = ParsePaintExpression(element, path, ExpressionType.Color, Black,
                static result => result is ExpressionColor color ? color.ToStyleColor() : throw new ExpressionEvaluationException());
            return true;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            return TryParseColorStops(element, path, out value, out errorPath, out code, out message);
        }

        if (TryParseColor(element, path, out var color, out code, out message))
        {
            value = StyleValue<StyleColor>.Constant(color);
            return true;
        }

        return false;
    }

    private static bool TryParseNumericValue(
        JsonElement element,
        string path,
        double minimum,
        double maximum,
        out StyleValue<double> value,
        out string errorPath,
        out StyleErrorCode code,
        out string message,
        double fallback = 1)
    {
        value = StyleValue<double>.Constant(0.0);
        errorPath = path;
        code = StyleErrorCode.InvalidValue;
        message = "Numeric value is invalid; the layer was skipped.";

        if (element.ValueKind == JsonValueKind.Array)
        {
            value = ParsePaintExpression(element, path, ExpressionType.Number, fallback,
                static result => result is double number && double.IsFinite(number) ? number : throw new ExpressionEvaluationException());
            return true;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            return TryParseNumericStops(element, path, minimum, maximum, out value, out errorPath, out code, out message);
        }

        value = StyleValue<double>.Constant(ReadRangeValue(element, path, minimum, maximum));
        return true;
    }

    private static bool TryParseNumericStops(
        JsonElement expression,
        string path,
        double minimum,
        double maximum,
        out StyleValue<double> value,
        out string errorPath,
        out StyleErrorCode code,
        out string message)
    {
        value = StyleValue<double>.Constant(0.0);
        if (!TryReadStopsHeader(expression, path, out var stopElements, out var @base, out code, out errorPath, out message))
        {
            return false;
        }

        var stops = new List<CameraStop<double>>(stopElements.Length);
        var previousZoom = double.NegativeInfinity;
        for (var index = 0; index < stopElements.Length; index++)
        {
            var stop = stopElements[index];
            var stopPath = $"{path}.stops[{index}]";
            if (stop.ValueKind != JsonValueKind.Array)
            {
                errorPath = stopPath;
                code = StyleErrorCode.InvalidValue;
                message = "Each camera stop must be a two-element array; the layer was skipped.";
                return false;
            }

            var tuple = stop.EnumerateArray().ToArray();
            if (tuple.Length != 2)
            {
                errorPath = stopPath;
                code = StyleErrorCode.InvalidValue;
                message = "Each camera stop must contain exactly zoom and value; the layer was skipped.";
                return false;
            }

            if (!TryReadFiniteStopNumber(tuple[0], out var zoom)
                || (index > 0 && zoom <= previousZoom))
            {
                errorPath = $"{stopPath}[0]";
                code = StyleErrorCode.InvalidValue;
                message = "Camera stop zooms must be finite and strictly increasing; the layer was skipped.";
                return false;
            }

            if (!TryReadFiniteStopNumber(tuple[1], out var number)
                || number < minimum
                || number > maximum)
            {
                errorPath = $"{stopPath}[1]";
                code = StyleErrorCode.InvalidValue;
                message = $"Camera stop values must be finite numbers in [{minimum}, {maximum}]; the layer was skipped.";
                return false;
            }

            stops.Add(new CameraStop<double>(zoom, number));
            previousZoom = zoom;
        }

        value = StyleValue<double>.CameraStops(stops.AsReadOnly(), @base, StyleValueInterpolation.Number);
        return true;
    }

    private static bool TryParseColorStops(
        JsonElement expression,
        string path,
        out StyleValue<StyleColor> value,
        out string errorPath,
        out StyleErrorCode code,
        out string message)
    {
        value = StyleValue<StyleColor>.Constant(Black);
        if (!TryReadStopsHeader(expression, path, out var stopElements, out var @base, out code, out errorPath, out message))
        {
            return false;
        }

        var stops = new List<CameraStop<StyleColor>>(stopElements.Length);
        var previousZoom = double.NegativeInfinity;
        for (var index = 0; index < stopElements.Length; index++)
        {
            var stop = stopElements[index];
            var stopPath = $"{path}.stops[{index}]";
            if (stop.ValueKind != JsonValueKind.Array)
            {
                errorPath = stopPath;
                code = StyleErrorCode.InvalidValue;
                message = "Each camera stop must be a two-element array; the layer was skipped.";
                return false;
            }

            var tuple = stop.EnumerateArray().ToArray();
            if (tuple.Length != 2)
            {
                errorPath = stopPath;
                code = StyleErrorCode.InvalidValue;
                message = "Each camera stop must contain exactly zoom and value; the layer was skipped.";
                return false;
            }

            if (!TryReadFiniteStopNumber(tuple[0], out var zoom)
                || (index > 0 && zoom <= previousZoom))
            {
                errorPath = $"{stopPath}[0]";
                code = StyleErrorCode.InvalidValue;
                message = "Camera stop zooms must be finite and strictly increasing; the layer was skipped.";
                return false;
            }

            if (tuple[1].ValueKind != JsonValueKind.String
                || !TryParseColor(tuple[1], $"{stopPath}[1]", out var color, out _, out _))
            {
                errorPath = $"{stopPath}[1]";
                code = StyleErrorCode.InvalidValue;
                message = "Camera stop color values must be valid color strings; the layer was skipped.";
                return false;
            }

            stops.Add(new CameraStop<StyleColor>(zoom, color));
            previousZoom = zoom;
        }

        value = StyleValue<StyleColor>.CameraStops(stops.AsReadOnly(), @base, StyleValueInterpolation.Color);
        return true;
    }

    private static bool TryReadStopsHeader(
        JsonElement expression,
        string path,
        out JsonElement[] stopElements,
        out double @base,
        out StyleErrorCode code,
        out string errorPath,
        out string message)
    {
        stopElements = [];
        @base = 1.0;
        code = StyleErrorCode.InvalidValue;
        errorPath = $"{path}.stops";
        message = "Camera stops are invalid; the layer was skipped.";

        if (!expression.TryGetProperty("stops", out var stops))
        {
            code = StyleErrorCode.MissingRequiredProperty;
            message = "Required property 'stops' is missing; the layer was skipped.";
            return false;
        }

        if (stops.ValueKind != JsonValueKind.Array)
        {
            message = "'stops' must be a non-empty array; the layer was skipped.";
            return false;
        }

        stopElements = stops.EnumerateArray().ToArray();
        if (stopElements.Length == 0)
        {
            message = "'stops' must not be empty; the layer was skipped.";
            return false;
        }

        foreach (var property in expression.EnumerateObject())
        {
            if (property.Name is "stops" or "base")
            {
                continue;
            }

            code = StyleErrorCode.Unsupported;
            errorPath = $"{path}.{property.Name}";
            message = $"Camera stop property '{property.Name}' is unsupported; the layer was skipped.";
            return false;
        }

        if (expression.TryGetProperty("base", out var baseElement))
        {
            if (!TryReadFiniteStopNumber(baseElement, out @base) || @base <= 0.0)
            {
                code = StyleErrorCode.InvalidValue;
                errorPath = $"{path}.base";
                message = "Camera stop base must be a finite number greater than zero; the layer was skipped.";
                return false;
            }
        }

        return true;
    }

    private static bool TryReadFiniteStopNumber(JsonElement element, out double value)
    {
        value = 0.0;
        return element.ValueKind == JsonValueKind.Number
            && element.TryGetDouble(out value)
            && double.IsFinite(value);
    }

    private static double ReadRangeValue(
        JsonElement element,
        string path,
        double minimum,
        double maximum)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            ThrowUnsupportedExpression(element, path);
        }

        var value = ReadFiniteDouble(element, path);
        if (value < minimum || value > maximum)
        {
            throw Error(StyleErrorCode.InvalidValue, path, $"Value must be in [{minimum}, {maximum}].");
        }

        return value;
    }

    private static void AddDefaultPropertyDiagnostic(
        List<StyleDiagnostic> diagnostics,
        string propertyName,
        string path) =>
        AddPropertyDefaultDiagnostic(
            diagnostics,
            StyleErrorCode.Unsupported,
            propertyName,
            path,
            $"Property '{propertyName}' is unsupported; the default is used.");

    private static void AddPropertyDefaultDiagnostic(
        List<StyleDiagnostic> diagnostics,
        StyleErrorCode code,
        string propertyName,
        string path,
        string message) =>
        diagnostics.Add(new StyleDiagnostic(
            code,
            path,
            message,
            RecoveryScope.Property,
            DiagnosticDisposition.DefaultProperty));

    private static void AddSkipLayerDiagnostic(
        List<StyleDiagnostic> diagnostics,
        StyleErrorCode code,
        string path,
        string message) =>
        diagnostics.Add(new StyleDiagnostic(
            code,
            path,
            message,
            RecoveryScope.Layer,
            DiagnosticDisposition.SkipLayer));

    private static bool TryParseColor(
        JsonElement element,
        string path,
        out StyleColor color,
        out StyleErrorCode code,
        out string message)
    {
        color = Black;
        code = StyleErrorCode.InvalidValue;
        message = "Color is invalid.";

        if (element.ValueKind == JsonValueKind.Array)
        {
            ThrowUnsupportedExpression(element, path);
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.EnumerateObject().Any(property => property.Name is "stops"))
            {
                throw Error(StyleErrorCode.InvalidValue, path, "Color stops are not supported by this compiler.");
            }

            message = "Color must be a string; the layer was skipped.";
            return false;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            message = "Color must be a string; the layer was skipped.";
            return false;
        }

        var value = TrimAsciiWhitespace(element.GetString()!);
        if (value.StartsWith('#'))
        {
            if (TryParseHexColor(value, out color))
            {
                return true;
            }

            message = "Color contains an invalid hexadecimal form; the layer was skipped.";
            return false;
        }

        var open = value.IndexOf('(');
        if (open <= 0 || value.Length < open + 2 || value[^1] != ')')
        {
            code = StyleErrorCode.Unsupported;
            message = "Named or malformed colors are unsupported; the layer was skipped.";
            return false;
        }

        var function = TrimAsciiWhitespace(value[..open]);
        var body = value[(open + 1)..^1];
        if (body.Contains('(') || body.Contains(')') || !TrySplitColorArguments(body, out var parts))
        {
            message = "Color function syntax is invalid; the layer was skipped.";
            return false;
        }

        if (string.Equals(function, "rgb", StringComparison.OrdinalIgnoreCase)
            || string.Equals(function, "rgba", StringComparison.OrdinalIgnoreCase))
        {
            var hasAlpha = string.Equals(function, "rgba", StringComparison.OrdinalIgnoreCase);
            if (parts.Length != (hasAlpha ? 4 : 3)
                || !TryNumber(parts[0], out var red)
                || !TryNumber(parts[1], out var green)
                || !TryNumber(parts[2], out var blue)
                || !IsInRange(red, 0, 255)
                || !IsInRange(green, 0, 255)
                || !IsInRange(blue, 0, 255))
            {
                message = "RGB color components must be finite numbers in [0, 255]; the layer was skipped.";
                return false;
            }

            var alpha = 1.0;
            if (hasAlpha && (!TryNumber(parts[3], out alpha) || !IsInRange(alpha, 0, 1)))
            {
                message = "Alpha must be a finite number in [0, 1]; the layer was skipped.";
                return false;
            }

            color = new StyleColor(
                RoundByte(red),
                RoundByte(green),
                RoundByte(blue),
                RoundByte(alpha * 255.0));
            return true;
        }

        if (string.Equals(function, "hsl", StringComparison.OrdinalIgnoreCase)
            || string.Equals(function, "hsla", StringComparison.OrdinalIgnoreCase))
        {
            var hasAlpha = string.Equals(function, "hsla", StringComparison.OrdinalIgnoreCase);
            if (parts.Length != (hasAlpha ? 4 : 3)
                || !TryNumber(parts[0], out var hue)
                || !TryPercent(parts[1], out var saturation)
                || !TryPercent(parts[2], out var lightness)
                || !IsInRange(saturation, 0, 100)
                || !IsInRange(lightness, 0, 100))
            {
                message = "HSL components are invalid or outside their supported ranges; the layer was skipped.";
                return false;
            }

            var alpha = 1.0;
            if (hasAlpha && (!TryNumber(parts[3], out alpha) || !IsInRange(alpha, 0, 1)))
            {
                message = "Alpha must be a finite number in [0, 1]; the layer was skipped.";
                return false;
            }

            color = HslToColor(hue, saturation / 100.0, lightness / 100.0, alpha);
            return true;
        }

        code = StyleErrorCode.Unsupported;
        message = "This color function is unsupported; the layer was skipped.";
        return false;
    }

    private static bool TryParseHexColor(string value, out StyleColor color)
    {
        color = Black;
        if (value.Length is not (4 or 5 or 7 or 9))
        {
            return false;
        }

        var digits = value.AsSpan(1);
        if (value.Length is 4 or 5)
        {
            Span<byte> channels = stackalloc byte[4];
            var count = digits.Length;
            for (var index = 0; index < count; index++)
            {
                var nibble = HexValue(digits[index]);
                if (nibble < 0)
                {
                    return false;
                }

                channels[index] = (byte)(nibble * 17);
            }

            color = new StyleColor(
                channels[0],
                channels[1],
                channels[2],
                count == 4 ? channels[3] : byte.MaxValue);
            return true;
        }

        Span<byte> expanded = stackalloc byte[4];
        var channelCount = value.Length == 7 ? 3 : 4;
        for (var index = 0; index < channelCount; index++)
        {
            var high = HexValue(digits[index * 2]);
            var low = HexValue(digits[index * 2 + 1]);
            if (high < 0 || low < 0)
            {
                return false;
            }

            expanded[index] = (byte)((high << 4) | low);
        }

        color = new StyleColor(expanded[0], expanded[1], expanded[2], value.Length == 9 ? expanded[3] : byte.MaxValue);
        return true;
    }

    private static int HexValue(char value) =>
        value is >= '0' and <= '9' ? value - '0'
        : value is >= 'a' and <= 'f' ? value - 'a' + 10
        : value is >= 'A' and <= 'F' ? value - 'A' + 10
        : -1;

    private static bool TrySplitColorArguments(string body, out string[] parts)
    {
        var values = body.Split(',', StringSplitOptions.None)
            .Select(TrimAsciiWhitespace)
            .ToArray();
        if (values.Any(value => value.Length == 0))
        {
            parts = [];
            return false;
        }

        parts = values;
        return true;
    }

    private static string TrimAsciiWhitespace(string value)
    {
        var start = 0;
        var end = value.Length;
        while (start < end && (value[start] == ' ' || value[start] == '\t'))
        {
            start++;
        }

        while (end > start && (value[end - 1] == ' ' || value[end - 1] == '\t'))
        {
            end--;
        }

        return value[start..end];
    }

    private static bool TryNumber(string token, out double value)
    {
        value = 0;
        if (token.Any(char.IsWhiteSpace)
            || !double.TryParse(
                token,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                CultureInfo.InvariantCulture,
                out value))
        {
            return false;
        }

        return double.IsFinite(value);
    }

    private static bool TryPercent(string token, out double value)
    {
        value = 0;
        if (token.Length == 0 || token[^1] != '%')
        {
            return false;
        }

        return TryNumber(token[..^1], out value);
    }

    private static bool IsInRange(double value, double minimum, double maximum) =>
        double.IsFinite(value) && value >= minimum && value <= maximum;

    private static byte RoundByte(double value) =>
        (byte)Math.Round(value, MidpointRounding.AwayFromZero);

    private static StyleColor HslToColor(double hue, double saturation, double lightness, double alpha)
    {
        var normalizedHue = ((hue % 360.0) + 360.0) % 360.0 / 360.0;
        var chroma = (1.0 - Math.Abs(2.0 * lightness - 1.0)) * saturation;
        var x = chroma * (1.0 - Math.Abs((normalizedHue * 6.0 % 2.0) - 1.0));
        var match = lightness - chroma / 2.0;
        var (red, green, blue) = normalizedHue switch
        {
            < 1.0 / 6.0 => (chroma, x, 0.0),
            < 2.0 / 6.0 => (x, chroma, 0.0),
            < 3.0 / 6.0 => (0.0, chroma, x),
            < 4.0 / 6.0 => (0.0, x, chroma),
            < 5.0 / 6.0 => (x, 0.0, chroma),
            _ => (chroma, 0.0, x),
        };

        return new StyleColor(
            RoundByte((red + match) * 255.0),
            RoundByte((green + match) * 255.0),
            RoundByte((blue + match) * 255.0),
            RoundByte(alpha * 255.0));
    }

    private static FilterNode ParseFilter(JsonElement element, string path)
    {
        if (NeedsExpressionFilter(element))
        {
            try { return new ExpressionFilterNode(StyleExpression.Parse(element, path, ExpressionType.Boolean)); }
            catch (StyleCompileException exception) when (exception.Code == StyleErrorCode.InvalidValue)
            {
                // Keep the existing diagnostic category for forms that cannot
                // be used as boolean filters (e.g. bare zoom or boolean interpolate).
                throw Error(StyleErrorCode.Unsupported, exception.JsonPath, exception.Message);
            }
        }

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
            "none" => new NotFilterNode(ParseAggregate(false, items, path)),
            "!" => ParseNot(items, path),
            "has" => ParseHas(items, path),
            "!has" => new NotFilterNode(ParseHas(items, path)),
            "==" => ParseComparison(items, path, ComparisonOperator.Equal),
            "!=" => ParseComparison(items, path, ComparisonOperator.NotEqual),
            "<" => ParseComparison(items, path, ComparisonOperator.Less),
            "<=" => ParseComparison(items, path, ComparisonOperator.LessOrEqual),
            ">" => ParseComparison(items, path, ComparisonOperator.Greater),
            ">=" => ParseComparison(items, path, ComparisonOperator.GreaterOrEqual),
            "in" => ParseMembership(items, path, false),
            "!in" => ParseMembership(items, path, true),
            "interpolate" or "step" or "case" or "match"
                or "feature-state" or "global-state" or "zoom"
                => ThrowUnsupportedFilterExpression(element, path),
            "get" => throw Error(StyleErrorCode.Unsupported, path, "A bare get expression is not a boolean expression."),
            _ => throw Error(StyleErrorCode.Unsupported, path, $"Unknown filter operator '{operation}'."),
        };
    }

    private static bool NeedsExpressionFilter(JsonElement element) => ClassifyFilter(element) != FilterSyntax.Legacy;

    private enum FilterSyntax { Legacy, Neutral, Expression }

    // Mirrors style-spec 26.4.4 feature_filter/classifyFilter. Neutral nodes
    // (boolean and has) must not decide the syntax of an all/any tree.
    private static FilterSyntax ClassifyFilter(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False) return FilterSyntax.Neutral;
        if (element.ValueKind != JsonValueKind.Array) return FilterSyntax.Legacy;
        var items = element.EnumerateArray().ToArray();
        if (items.Length == 0 || items[0].ValueKind != JsonValueKind.String) return FilterSyntax.Legacy;
        switch (items[0].GetString())
        {
            case "has":
                if (items.Length < 2 || items[1].ValueKind == JsonValueKind.String && items[1].GetString() is "$id" or "$type")
                    return FilterSyntax.Legacy;
                return items.Length == 2 ? FilterSyntax.Neutral : FilterSyntax.Expression;
            case "in":
                return items.Length >= 3 && (items[1].ValueKind != JsonValueKind.String || items[2].ValueKind == JsonValueKind.Array)
                    ? FilterSyntax.Expression : FilterSyntax.Legacy;
            case "!in": case "!has": case "none": return FilterSyntax.Legacy;
            case "==": case "!=": case "<": case "<=": case ">": case ">=":
                return items.Length != 3 || items[1].ValueKind == JsonValueKind.Array || items[2].ValueKind == JsonValueKind.Array
                    ? FilterSyntax.Expression : FilterSyntax.Legacy;
            case "all": case "any":
                var sawLegacy = false;
                foreach (var child in items.Skip(1))
                {
                    var syntax = ClassifyFilter(child);
                    if (syntax == FilterSyntax.Expression) return syntax;
                    sawLegacy |= syntax == FilterSyntax.Legacy;
                }
                return sawLegacy ? FilterSyntax.Legacy : FilterSyntax.Neutral;
            default: return FilterSyntax.Expression;
        }
    }

    private static StyleValue<T> ParsePaintExpression<T>(JsonElement element, string path,
        ExpressionType type, T fallback, Func<object?, T> convert)
    {
        var expression = StyleExpression.Parse(element, path, type);
        expression.ValidatePropertyZoom(path);
        if ((expression.Dependencies & ~StyleDependencies.Zoom) != 0
            && path[(path.LastIndexOf('.') + 1)..] is not ("fill-color" or "fill-opacity" or "line-color" or "line-width" or "line-opacity"
                or "line-offset" or "line-gap-width"))
            throw Error(StyleErrorCode.Unsupported, path, "Feature-dependent expressions are unsupported for this property.");
        return new ExpressionStyleValue<T>(expression, fallback, convert);
    }

    internal static ExpressionColor? ParseExpressionColor(string text)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(text));
        if (!TryParseColor(json.RootElement, "$", out var color, out _, out _)) return null;
        var open = text.IndexOf('(');
        if (open > 0 && text.EndsWith(')') && TrySplitColorArguments(text[(open + 1)..^1], out var parts))
        {
            var function = text[..open].Trim();
            var alpha = parts.Length == 4 ? double.Parse(parts[3], CultureInfo.InvariantCulture) : 1;
            if (function.Equals("rgb", StringComparison.OrdinalIgnoreCase) || function.Equals("rgba", StringComparison.OrdinalIgnoreCase))
                return new ExpressionColor(double.Parse(parts[0], CultureInfo.InvariantCulture), double.Parse(parts[1], CultureInfo.InvariantCulture),
                    double.Parse(parts[2], CultureInfo.InvariantCulture), alpha * 255);
            if (function.Equals("hsl", StringComparison.OrdinalIgnoreCase) || function.Equals("hsla", StringComparison.OrdinalIgnoreCase))
            {
                var h = ((double.Parse(parts[0], CultureInfo.InvariantCulture) % 360) + 360) % 360 / 60;
                var s = double.Parse(parts[1][..^1], CultureInfo.InvariantCulture) / 100;
                var l = double.Parse(parts[2][..^1], CultureInfo.InvariantCulture) / 100;
                var chroma = (1 - Math.Abs(2 * l - 1)) * s;
                var x = chroma * (1 - Math.Abs(h % 2 - 1));
                var m = l - chroma / 2;
                var (r, g, b) = h switch { < 1 => (chroma, x, 0d), < 2 => (x, chroma, 0d), < 3 => (0d, chroma, x),
                    < 4 => (0d, x, chroma), < 5 => (x, 0d, chroma), _ => (chroma, 0d, x) };
                return new ExpressionColor((r + m) * 255, (g + m) * 255, (b + m) * 255, alpha * 255);
            }
        }
        return new ExpressionColor(color.R, color.G, color.B, color.A);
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

        var propertyName = items[1].GetString()!;
        if (string.Equals(propertyName, "$id", StringComparison.Ordinal))
        {
            throw Error(StyleErrorCode.Unsupported, $"{path}[1]", "$id filters are unsupported.");
        }

        return new HasFilterNode(propertyName);
    }

    private static FilterNode ParseComparison(
        JsonElement[] items,
        string path,
        ComparisonOperator operation)
    {
        RequireArity(items, 3, path);
        var leftIsArray = items[1].ValueKind == JsonValueKind.Array;
        var rightIsArray = items[2].ValueKind == JsonValueKind.Array;
        ComparableDataKind dataKind;
        string? propertyName;
        ComparableLiteral literal;
        var dataOnRight = false;

        if (leftIsArray || rightIsArray)
        {
            if (leftIsArray && rightIsArray)
            {
                throw Error(
                    StyleErrorCode.Unsupported,
                    $"{path}[2]",
                    "Comparison literal must not be a data expression.");
            }

            var dataIndex = leftIsArray ? 1 : 2;
            var literalIndex = leftIsArray ? 2 : 1;
            dataOnRight = dataIndex == 2;
            if (!TryParseComparableData(
                    items[dataIndex],
                    $"{path}[{dataIndex}]",
                    out dataKind,
                    out propertyName))
            {
                throw Error(StyleErrorCode.Unsupported, path, "Comparison must contain one data expression and one literal.");
            }

            if (!TryParseLiteral(items[literalIndex], $"{path}[{literalIndex}]", out literal))
            {
                throw Error(StyleErrorCode.InvalidValue, $"{path}[{literalIndex}]", "Comparison literal is invalid.");
            }
        }
        else
        {
            var leftString = items[1].ValueKind == JsonValueKind.String;
            var rightString = items[2].ValueKind == JsonValueKind.String;
            var dataIndex = leftString && rightString
                ? 1
                : leftString ? 1 : rightString ? 2 : -1;
            if (leftString && rightString
                && string.Equals(items[2].GetString(), "$type", StringComparison.Ordinal)
                && !string.Equals(items[1].GetString(), "$type", StringComparison.Ordinal))
            {
                dataIndex = 2;
            }

            if (dataIndex < 0
                || !TryParseComparableData(
                    items[dataIndex],
                    $"{path}[{dataIndex}]",
                    out dataKind,
                    out propertyName))
            {
                throw Error(StyleErrorCode.Unsupported, path, "Comparison must contain one data expression and one literal.");
            }

            dataOnRight = dataIndex == 2;

            var literalIndex = dataIndex == 1 ? 2 : 1;
            if (!TryParseLiteral(items[literalIndex], $"{path}[{literalIndex}]", out literal))
            {
                throw Error(StyleErrorCode.InvalidValue, $"{path}[{literalIndex}]", "Comparison literal is invalid.");
            }
        }

        var normalizedOperation = dataOnRight
            ? InvertComparison(operation)
            : operation;

        if (dataKind == ComparableDataKind.GeometryType && !literal.IsString)
        {
            throw Error(StyleErrorCode.Unsupported, path, "geometry-type can only be compared with a string.");
        }

        if (normalizedOperation is ComparisonOperator.Less
            or ComparisonOperator.LessOrEqual
            or ComparisonOperator.Greater
            or ComparisonOperator.GreaterOrEqual)
        {
            if (dataKind == ComparableDataKind.GeometryType
                || literal.Kind != ComparableLiteralKind.Number)
            {
                throw Error(StyleErrorCode.Unsupported, path, "Ordering comparisons require a numeric property and literal.");
            }
        }

        return new ComparisonFilterNode(dataKind, propertyName, literal, normalizedOperation);
    }

    private static ComparisonOperator InvertComparison(ComparisonOperator operation) => operation switch
    {
        ComparisonOperator.Less => ComparisonOperator.Greater,
        ComparisonOperator.LessOrEqual => ComparisonOperator.GreaterOrEqual,
        ComparisonOperator.Greater => ComparisonOperator.Less,
        ComparisonOperator.GreaterOrEqual => ComparisonOperator.LessOrEqual,
        _ => operation,
    };

    private static FilterNode ParseMembership(JsonElement[] items, string path, bool notIn)
    {
        if (items.Length < 3)
        {
            throw Error(StyleErrorCode.InvalidValue, path, "Membership requires a data expression and at least one literal.");
        }

        if (!TryParseComparableData(items[1], $"{path}[1]", out var dataKind, out var propertyName))
        {
            throw Error(StyleErrorCode.Unsupported, $"{path}[1]", "Membership requires a data expression.");
        }

        var literals = new List<ComparableLiteral>(items.Length - 2);
        for (var index = 2; index < items.Length; index++)
        {
            if (!TryParseLiteral(items[index], $"{path}[{index}]", out var literal))
            {
                throw Error(StyleErrorCode.InvalidValue, $"{path}[{index}]", "Membership literal is invalid.");
            }

            if (dataKind == ComparableDataKind.GeometryType && !literal.IsString)
            {
                throw Error(StyleErrorCode.Unsupported, $"{path}[{index}]", "geometry-type membership requires string literals.");
            }

            literals.Add(literal);
        }

        return new MembershipFilterNode(dataKind, propertyName, ReadOnly(literals), notIn);
    }

    private static bool TryParseComparableData(
        JsonElement element,
        string path,
        out ComparableDataKind kind,
        out string? propertyName)
    {
        kind = default;
        propertyName = null;
        if (element.ValueKind == JsonValueKind.String)
        {
            var name = element.GetString()!;
            if (string.Equals(name, "$id", StringComparison.Ordinal))
            {
                throw Error(StyleErrorCode.Unsupported, $"{path}", "$id filters are unsupported.");
            }

            if (string.Equals(name, "$type", StringComparison.Ordinal))
            {
                kind = ComparableDataKind.GeometryType;
                return true;
            }

            kind = ComparableDataKind.Property;
            propertyName = name;
            return true;
        }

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

                var name = items[1].GetString()!;
                kind = ComparableDataKind.Property;
                propertyName = name;
                return true;

            case "geometry-type":
                RequireArity(items, 1, path);
                kind = ComparableDataKind.GeometryType;
                return true;

            case "zoom":
            case "feature-state":
            case "global-state":
            case "id":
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
            literal = ComparableLiteral.FromString(element.GetString()!);
            return true;
        }

        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            literal = ComparableLiteral.FromBoolean(element.GetBoolean());
            return true;
        }

        if (element.ValueKind == JsonValueKind.Number)
        {
            if (NumericValue.TryParseJson(element, out var number))
            {
                literal = ComparableLiteral.FromNumber(number);
                return true;
            }

            literal = default;
            return false;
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

    private static double OptionalSourceZoom(
        IReadOnlyDictionary<string, JsonElement> properties,
        string name,
        string path,
        double fallback)
    {
        if (!properties.TryGetValue(name, out var element))
        {
            return fallback;
        }

        var value = ReadFiniteDouble(element, $"{path}.{name}");
        if (value < 0.0 || value > Mosaica.Core.TileId.MaxZoomLevel || value != Math.Truncate(value))
        {
            throw Error(
                StyleErrorCode.InvalidValue,
                $"{path}.{name}",
                $"'{name}' must be an integer in [0, {Mosaica.Core.TileId.MaxZoomLevel}].");
        }

        return value;
    }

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

    private sealed class ParsedSymbolLayout
    {
        internal bool Visible { get; set; } = true;
        internal StyleValue<SymbolPlacement> Placement { get; set; } = StyleValue<SymbolPlacement>.Constant(SymbolPlacement.Point);
        internal StyleValue<double> Spacing { get; set; } = StyleValue<double>.Constant(250.0);
        internal StyleValue<bool> AvoidEdges { get; set; } = StyleValue<bool>.Constant(false);
        internal StyleValue<double?> SortKey { get; set; } = StyleValue<double?>.Constant(null);
        internal StyleValue<SymbolZOrder> ZOrder { get; set; } = StyleValue<SymbolZOrder>.Constant(SymbolZOrder.Auto);
        internal StyleValue<string> TextField { get; set; } = StyleValue<string>.Constant(string.Empty);
        internal StyleValue<IReadOnlyList<string>> TextFont { get; set; } = StyleValue<IReadOnlyList<string>>.Constant(Array.AsReadOnly(new[] { "Open Sans Regular", "Arial Unicode MS Regular" }));
        internal StyleValue<double> TextSize { get; set; } = StyleValue<double>.Constant(16.0);
        internal StyleValue<double> TextMaxWidth { get; set; } = StyleValue<double>.Constant(10.0);
        internal StyleValue<double> TextLineHeight { get; set; } = StyleValue<double>.Constant(1.2);
        internal StyleValue<double> TextLetterSpacing { get; set; } = StyleValue<double>.Constant(0.0);
        internal StyleValue<SymbolJustify> TextJustify { get; set; } = StyleValue<SymbolJustify>.Constant(SymbolJustify.Center);
        internal StyleValue<SymbolAnchor> TextAnchor { get; set; } = StyleValue<SymbolAnchor>.Constant(SymbolAnchor.Center);
        internal IReadOnlyList<SymbolAnchor> TextVariableAnchors { get; set; } = [];
        internal double TextRadialOffset { get; set; }
        internal bool HasRadialOffset { get; set; }
        internal IReadOnlyList<(double Zoom, IReadOnlyList<SymbolAnchor> Anchors)> AnchorStops { get; set; } = [];
        internal bool VerticalPointText { get; set; }
        internal bool VerticalLineText { get; set; }
        internal StyleValue<IReadOnlyList<double>> TextOffset { get; set; } = StyleValue<IReadOnlyList<double>>.Constant(Array.AsReadOnly(new[] { 0.0, 0.0 }));
        internal StyleValue<double> TextRotate { get; set; } = StyleValue<double>.Constant(0.0);
        internal StyleValue<double> TextMaxAngle { get; set; } = StyleValue<double>.Constant(45.0);
        internal StyleValue<bool> TextKeepUpright { get; set; } = StyleValue<bool>.Constant(true);
        internal StyleValue<double> TextPadding { get; set; } = StyleValue<double>.Constant(2.0);
        internal StyleValue<SymbolRotationAlignment> TextRotationAlignment { get; set; } = StyleValue<SymbolRotationAlignment>.Constant(SymbolRotationAlignment.Auto);
        internal StyleValue<SymbolTransform> TextTransform { get; set; } = StyleValue<SymbolTransform>.Constant(SymbolTransform.None);
        internal StyleValue<bool> TextAllowOverlap { get; set; } = StyleValue<bool>.Constant(false);
        internal StyleValue<bool> TextIgnorePlacement { get; set; } = StyleValue<bool>.Constant(false);
        internal StyleValue<bool> TextOptional { get; set; } = StyleValue<bool>.Constant(false);
        internal StyleValue<string> IconImage { get; set; } = StyleValue<string>.Constant(string.Empty);
        internal StyleValue<double> IconSize { get; set; } = StyleValue<double>.Constant(1.0);
        internal StyleValue<double> IconRotate { get; set; } = StyleValue<double>.Constant(0.0);
        internal StyleValue<bool> IconKeepUpright { get; set; } = StyleValue<bool>.Constant(false);
        internal StyleValue<SymbolAnchor> IconAnchor { get; set; } = StyleValue<SymbolAnchor>.Constant(SymbolAnchor.Center);
        internal StyleValue<IReadOnlyList<double>> IconOffset { get; set; } = StyleValue<IReadOnlyList<double>>.Constant(Array.AsReadOnly(new[] { 0.0, 0.0 }));
        internal StyleValue<double> IconPadding { get; set; } = StyleValue<double>.Constant(2.0);
        internal StyleValue<SymbolRotationAlignment> IconRotationAlignment { get; set; } = StyleValue<SymbolRotationAlignment>.Constant(SymbolRotationAlignment.Auto);
        internal StyleValue<bool> IconAllowOverlap { get; set; } = StyleValue<bool>.Constant(false);
        internal StyleValue<bool> IconIgnorePlacement { get; set; } = StyleValue<bool>.Constant(false);
        internal StyleValue<bool> IconOptional { get; set; } = StyleValue<bool>.Constant(false);

        internal static ParsedSymbolLayout CreateDefault() => new();

        internal CompiledSymbolStyle Create(ParsedSymbolPaint paint) => new(
            Placement, Spacing, AvoidEdges, SortKey, ZOrder,
            TextField, TextFont, TextSize, TextMaxWidth, TextLineHeight, TextLetterSpacing,
            TextJustify, TextAnchor, TextOffset, TextRotate, TextMaxAngle, TextKeepUpright, TextPadding, TextRotationAlignment,
            TextTransform, TextAllowOverlap, TextIgnorePlacement, TextOptional,
            IconImage, IconSize, IconRotate, IconKeepUpright, IconAnchor, IconOffset, IconPadding, IconRotationAlignment,
            IconAllowOverlap, IconIgnorePlacement, IconOptional,
            paint.TextColor, paint.TextOpacity, paint.TextHaloColor, paint.TextHaloWidth, paint.TextHaloBlur, paint.IconOpacity,
            TextVariableAnchors, TextRadialOffset, VerticalPointText, VerticalLineText, HasRadialOffset, AnchorStops);
    }

    private sealed class ParsedSymbolPaint
    {
        internal StyleValue<StyleColor> TextColor { get; set; } = StyleValue<StyleColor>.Constant(Black);
        internal StyleValue<double> TextOpacity { get; set; } = StyleValue<double>.Constant(1.0);
        internal StyleValue<StyleColor> TextHaloColor { get; set; } = StyleValue<StyleColor>.Constant(new StyleColor(0, 0, 0, 0));
        internal StyleValue<double> TextHaloWidth { get; set; } = StyleValue<double>.Constant(0.0);
        internal StyleValue<double> TextHaloBlur { get; set; } = StyleValue<double>.Constant(0.0);
        internal StyleValue<double> IconOpacity { get; set; } = StyleValue<double>.Constant(1.0);

        internal static ParsedSymbolPaint CreateDefault() => new();
    }

    private readonly record struct ParsedFillPaint(
        StyleValue<StyleColor> Color,
        StyleValue<double> Opacity,
        StyleValue<StyleColor> OutlineColor,
        string? Pattern = null)
    {
        internal static ParsedFillPaint Default => new(
            StyleValue<StyleColor>.Constant(Black),
            StyleValue<double>.Constant(1.0),
            StyleValue<StyleColor>.Constant(Black));
    }

    private readonly record struct ParsedLinePaint(
        StyleValue<StyleColor> Color,
        StyleValue<double> Opacity,
        StyleValue<double> Width,
        StyleValue<IReadOnlyList<double>> DashArray,
        StyleValue<double> Offset,
        StyleValue<double> GapWidth)
    {
        internal static ParsedLinePaint Default => new(
            StyleValue<StyleColor>.Constant(Black),
            StyleValue<double>.Constant(1.0),
            StyleValue<double>.Constant(1.0),
            StyleValue<IReadOnlyList<double>>.Constant(Array.Empty<double>()),
            StyleValue<double>.Constant(0), StyleValue<double>.Constant(0));
    }

    private readonly record struct ParsedLineLayout(
        bool Visible,
        LineCap Cap,
        LineJoin Join,
        StyleValue<double>? SortKey = null,
        double RoundLimit = 1.05)
    {
        internal static ParsedLineLayout Default => new(true, LineCap.Butt, LineJoin.Miter);
    }

    private sealed class ParsedFillExtrusionPaint
    {
        internal StyleValue<StyleColor> Color { get; set; } = StyleValue<StyleColor>.Constant(Black);
        internal StyleValue<double> Opacity { get; set; } = StyleValue<double>.Constant(1.0);
        internal FillExtrusionNumericDescriptor Base { get; set; } = FillExtrusionNumericDescriptor.FromConstant(0.0);
        internal FillExtrusionNumericDescriptor Height { get; set; } = FillExtrusionNumericDescriptor.FromConstant(0.0);
        internal bool HasBase { get; set; }
        internal bool HasHeight { get; set; }
        internal bool SawBase { get; set; }
        internal bool SawHeight { get; set; }
        internal int BasePropertyOrdinal { get; set; } = int.MaxValue;

        internal static ParsedFillExtrusionPaint Default => new();

        internal CompiledFillExtrusionStyle ToCompiled() =>
            new(Color, Opacity, Base, Height);
    }

    private static StyleCompileException Error(
        StyleErrorCode code,
        string path,
        string message,
        Exception? inner = null) =>
        new(code, path, message, inner);
}
