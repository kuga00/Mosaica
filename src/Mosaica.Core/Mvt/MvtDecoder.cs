using System.Collections.ObjectModel;
using Google.Protobuf;
using Mosaica.Core.Mvt.Wire;

namespace Mosaica.Core.Mvt;

/// <summary>
/// Converts vector tile bytes into the Mosaica model.
/// </summary>
/// <remarks>
/// <para>
/// Handles only decoding, not fetching, coordinate conversion or styling.
/// The result depends only on the input bytes and settings.
/// </para>
/// <para>
/// Strictly validates the wire format, layer and feature structure,
/// geometry commands, ring point counts, duplicate closing points and area.
/// Errors throw without partial results. Winding is relative to the first ring
/// of each feature, so consistently reversed winding is accepted.
/// Explicit failure avoids silently omitting parts of the map.
/// </para>
/// <para>
/// Geometric consistency checks are out of scope: self-intersection,
/// self-contact, hole containment and overlapping holes are not checked.
/// These checks can take quadratic time in the number of points
/// and are better handled by the renderer.
/// </para>
/// <para>
/// First check input length and parse protobuf.
/// Then validate structure and aggregate limits before building the model.
/// Only byte length is known before parsing reveals element counts.
/// </para>
/// </remarks>
internal static class MvtDecoder
{
    /// <summary>Supported MVT major version.</summary>
    public const uint SupportedVersion = 2;

    /// <summary>Decodes a tile using default limits.</summary>
    /// <exception cref="MvtDecodeException">The input violates the specification or exceeds a limit.</exception>
    public static DecodedVectorTile Decode(ReadOnlySpan<byte> tile) =>
        Decode(tile, MvtDecoderOptions.Default);

    /// <summary>Decodes a tile using the specified limits.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A limit in <paramref name="options"/> is zero or negative.
    /// Values are validated here.
    /// </exception>
    /// <exception cref="MvtDecodeException">The input violates the specification or exceeds a limit.</exception>
    public static DecodedVectorTile Decode(ReadOnlySpan<byte> tile, MvtDecoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        // First pass: the only reliable bound before parsing.
        if (tile.Length > options.MaxTileBytes)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Limit,
                $"The tile is {tile.Length} bytes, exceeding the limit of {options.MaxTileBytes}.");
        }

        var wire = ParseWire(tile, options);

        // Second pass: validate structure and totals before building the model.
        var budget = new MvtBudget(options);

        Preflight(wire, options, budget);

        return Build(wire, options, budget);
    }

    private static Tile ParseWire(ReadOnlySpan<byte> tile, MvtDecoderOptions options)
    {
        try
        {
            // Copy only after checking input length.
            using var stream = new MemoryStream(tile.ToArray(), writable: false);
            using var input = CodedInputStream.CreateWithLimits(
                stream, options.MaxTileBytes, options.MaxRecursionDepth);

            var parsed = new Tile();
            parsed.MergeFrom(input);

            return parsed;
        }
        catch (InvalidProtocolBufferException ex)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Wire, "The tile is not a valid vector tile.", innerException: ex);
        }
    }

    private static void Preflight(Tile wire, MvtDecoderOptions options, MvtBudget budget)
    {
        if (wire.Layers.Count > options.MaxLayers)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Limit,
                $"The tile has {wire.Layers.Count} layers, exceeding the limit of {options.MaxLayers}.");
        }

        // Duplicate layer names make source-layer references ambiguous.
        // The specification also forbids byte-identical names.
        var seenNames = new HashSet<string>(StringComparer.Ordinal);

        for (var layerIndex = 0; layerIndex < wire.Layers.Count; layerIndex++)
        {
            var layer = wire.Layers[layerIndex];

            PreflightLayer(layer, layerIndex, options, budget);

            if (!seenNames.Add(layer.Name))
            {
                throw new MvtDecodeException(
                    MvtDecodeStage.Layer,
                    $"The tile contains more than one layer named '{layer.Name}'.",
                    layerIndex, layer.Name);
            }
        }
    }

    private static void PreflightLayer(
        Tile.Types.Layer layer, int layerIndex, MvtDecoderOptions options, MvtBudget budget)
    {
        // Check required fields explicitly regardless of generated parser behavior.
        if (!layer.HasVersion)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Layer, "The layer has no version.", layerIndex);
        }

        if (layer.Version != SupportedVersion)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Layer,
                $"The layer declares version {layer.Version}; only version {SupportedVersion} is supported.",
                layerIndex);
        }

        if (!layer.HasName)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Layer, "The layer has no name.", layerIndex);
        }

        if (layer.Name.Length == 0)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Layer, "The layer name is empty.", layerIndex);
        }

        var name = layer.Name;

        // An omitted extent defaults to 4096. Zero cannot define a grid.
        if (layer.HasExtent && layer.Extent == 0)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Layer, "The layer extent is zero.", layerIndex, name);
        }

        RequireWithin(layer.Keys.Count, options.MaxKeysPerLayer, "keys", layerIndex, name);
        RequireWithin(layer.Values.Count, options.MaxValuesPerLayer, "values", layerIndex, name);
        RequireWithin(layer.Features.Count, options.MaxFeaturesPerLayer, "features", layerIndex, name);

        budget.ConsumeKeys(layer.Keys.Count, layerIndex, name);
        budget.ConsumeValues(layer.Values.Count, layerIndex, name);
        budget.ConsumeFeatures(layer.Features.Count, layerIndex, name);

        // Duplicate keys make attributes ambiguous.
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var key in layer.Keys)
        {
            if (!seenKeys.Add(key))
            {
                throw new MvtDecodeException(
                    MvtDecodeStage.Layer,
                    $"The layer key table repeats the key '{key}'.", layerIndex, name);
            }
        }

        for (var valueIndex = 0; valueIndex < layer.Values.Count; valueIndex++)
        {
            RequireSingleValueField(layer.Values[valueIndex], layerIndex, name, valueIndex);
        }

        for (var featureIndex = 0; featureIndex < layer.Features.Count; featureIndex++)
        {
            PreflightFeature(
                layer.Features[featureIndex], layer.Keys, layer.Values.Count,
                layerIndex, name, featureIndex, options, budget);
        }
    }

    private static void PreflightFeature(
        Tile.Types.Feature feature,
        IReadOnlyList<string> keys,
        int valueCount,
        int layerIndex,
        string layerName,
        int featureIndex,
        MvtDecoderOptions options,
        MvtBudget budget)
    {
        if (feature.Tags.Count > options.MaxTagsPerFeature)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Limit,
                $"The feature has {feature.Tags.Count} tag entries, exceeding the limit of {options.MaxTagsPerFeature}.",
                layerIndex, layerName, featureIndex);
        }

        if (feature.Geometry.Count > options.MaxGeometryWordsPerFeature)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Limit,
                $"The feature has {feature.Geometry.Count} geometry words, exceeding the limit of {options.MaxGeometryWordsPerFeature}.",
                layerIndex, layerName, featureIndex);
        }

        budget.ConsumePropertyPairs(feature.Tags.Count / 2, layerIndex, layerName, featureIndex);
        budget.ConsumeGeometryWords(feature.Geometry.Count, layerIndex, layerName, featureIndex);

        var kind = ResolveKind(feature.Type, layerIndex, layerName, featureIndex);

        // Use the same tag checks as construction, without building a dictionary.
        WalkTags(feature, keys, valueCount, layerIndex, layerName, featureIndex, null);

        // Walk geometry the same way without materializing it.
        var context = new MvtErrorContext(layerIndex, layerName, featureIndex);
        var validator = new MvtGeometryBuilder(
            kind, MvtGeometryMode.Validate, options.MaxPointsPerFeature, budget);

        MvtGeometryWalker.Walk(feature.Geometry, kind, validator, context);
    }

    private static MvtGeometryKind ResolveKind(
        Tile.Types.GeomType type, int layerIndex, string layerName, int featureIndex) => type switch
        {
            Tile.Types.GeomType.Point => MvtGeometryKind.Point,
            Tile.Types.GeomType.Linestring => MvtGeometryKind.LineString,
            Tile.Types.GeomType.Polygon => MvtGeometryKind.Polygon,

            // Reject both Unknown and unrecognized numeric values.
            _ => throw new MvtDecodeException(
                MvtDecodeStage.Feature,
                $"The feature declares an unsupported geometry type ({(int)type}).",
                layerIndex, layerName, featureIndex),
        };

    /// <summary>
    /// Validates tags and populates the dictionary if supplied.
    /// </summary>
    /// <remarks>
    /// Share one algorithm so validation and construction cannot diverge.
    /// </remarks>
    private static void WalkTags(
        Tile.Types.Feature feature,
        IReadOnlyList<string> keys,
        int valueCount,
        int layerIndex,
        string layerName,
        int featureIndex,
        Action<string, uint>? onPair)
    {
        if (feature.Tags.Count % 2 != 0)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Tags,
                $"The feature has {feature.Tags.Count} tag entries, which is not an even number.",
                layerIndex, layerName, featureIndex);
        }

        if (feature.Tags.Count == 0)
        {
            return;
        }

        var seenKeyIndices = new HashSet<uint>();
        var seenKeyNames = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < feature.Tags.Count; i += 2)
        {
            var keyIndex = feature.Tags[i];
            var valueIndex = feature.Tags[i + 1];

            if (keyIndex >= (uint)keys.Count)
            {
                throw new MvtDecodeException(
                    MvtDecodeStage.Tags,
                    $"The tag key index {keyIndex} is outside the layer's {keys.Count} keys.",
                    layerIndex, layerName, featureIndex);
            }

            if (valueIndex >= (uint)valueCount)
            {
                throw new MvtDecodeException(
                    MvtDecodeStage.Tags,
                    $"The tag value index {valueIndex} is outside the layer's {valueCount} values.",
                    layerIndex, layerName, featureIndex);
            }

            if (!seenKeyIndices.Add(keyIndex))
            {
                throw new MvtDecodeException(
                    MvtDecodeStage.Tags,
                    $"The feature repeats the key index {keyIndex}.",
                    layerIndex, layerName, featureIndex);
            }

            var key = keys[(int)keyIndex];

            // Distinct indices resolving to the same key also make attributes ambiguous.
            if (!seenKeyNames.Add(key))
            {
                throw new MvtDecodeException(
                    MvtDecodeStage.Tags,
                    $"The feature resolves more than one key index to the property name '{key}'.",
                    layerIndex, layerName, featureIndex);
            }

            onPair?.Invoke(key, valueIndex);
        }
    }

    private static void RequireSingleValueField(
        Tile.Types.Value value, int layerIndex, string layerName, int valueIndex)
    {
        var count =
            (value.HasStringValue ? 1 : 0) +
            (value.HasFloatValue ? 1 : 0) +
            (value.HasDoubleValue ? 1 : 0) +
            (value.HasIntValue ? 1 : 0) +
            (value.HasUintValue ? 1 : 0) +
            (value.HasSintValue ? 1 : 0) +
            (value.HasBoolValue ? 1 : 0);

        if (count != 1)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Layer,
                $"Value {valueIndex} sets {count} fields; exactly one is required.",
                layerIndex, layerName);
        }
    }

    private static DecodedVectorTile Build(Tile wire, MvtDecoderOptions options, MvtBudget budget)
    {
        var layers = new DecodedLayer[wire.Layers.Count];

        for (var layerIndex = 0; layerIndex < wire.Layers.Count; layerIndex++)
        {
            layers[layerIndex] = BuildLayer(wire.Layers[layerIndex], layerIndex, options, budget);
        }

        return new DecodedVectorTile(new ReadOnlyCollection<DecodedLayer>(layers));
    }

    private static DecodedLayer BuildLayer(
        Tile.Types.Layer layer, int layerIndex, MvtDecoderOptions options, MvtBudget budget)
    {
        var name = layer.Name;
        var extent = layer.HasExtent ? layer.Extent : 4096u;

        var values = new MvtValue[layer.Values.Count];

        for (var i = 0; i < layer.Values.Count; i++)
        {
            values[i] = ConvertValue(layer.Values[i]);
        }

        var features = new List<DecodedFeature>(layer.Features.Count);

        for (var featureIndex = 0; featureIndex < layer.Features.Count; featureIndex++)
        {
            var decodedFeature = BuildFeature(
                layer.Features[featureIndex], layer.Keys, values,
                layerIndex, name, featureIndex, options, budget);

            if (decodedFeature.Geometry is MvtPolygonGeometry polygon
                && polygon.Polygons.Count == 0)
            {
                continue;
            }

            features.Add(decodedFeature);
        }

        return new DecodedLayer(
            name, layer.Version, extent,
            new ReadOnlyCollection<DecodedFeature>(features));
    }

    private static DecodedFeature BuildFeature(
        Tile.Types.Feature feature,
        IReadOnlyList<string> keys,
        IReadOnlyList<MvtValue> values,
        int layerIndex,
        string layerName,
        int featureIndex,
        MvtDecoderOptions options,
        MvtBudget budget)
    {
        var context = new MvtErrorContext(layerIndex, layerName, featureIndex);
        var kind = ResolveKind(feature.Type, layerIndex, layerName, featureIndex);

        IReadOnlyDictionary<string, MvtValue> properties;

        if (feature.Tags.Count == 0)
        {
            properties = EmptyProperties;
        }
        else
        {
            var map = new Dictionary<string, MvtValue>(feature.Tags.Count / 2, StringComparer.Ordinal);

            // Repeat the validation traversal. Preflight has already established validity,
            // so only populate the values here.
            WalkTags(
                feature, keys, values.Count, layerIndex, layerName, featureIndex,
                (key, valueIndex) => map.Add(key, values[(int)valueIndex]));

            properties = new ReadOnlyDictionary<string, MvtValue>(map);
        }

        var builder = new MvtGeometryBuilder(
            kind, MvtGeometryMode.Materialize, options.MaxPointsPerFeature, budget);

        MvtGeometryWalker.Walk(feature.Geometry, kind, builder, context);

        return new DecodedFeature(
            feature.HasId ? feature.Id : null,
            builder.Build(),
            properties);
    }

    private static MvtValue ConvertValue(Tile.Types.Value value)
    {
        if (value.HasStringValue)
        {
            return MvtValue.FromString(value.StringValue);
        }

        if (value.HasFloatValue)
        {
            return MvtValue.FromFloat(value.FloatValue);
        }

        if (value.HasDoubleValue)
        {
            return MvtValue.FromDouble(value.DoubleValue);
        }

        if (value.HasIntValue)
        {
            return MvtValue.FromInt64(value.IntValue);
        }

        if (value.HasUintValue)
        {
            return MvtValue.FromUInt64(value.UintValue);
        }

        if (value.HasSintValue)
        {
            return MvtValue.FromSInt64(value.SintValue);
        }

        return MvtValue.FromBool(value.BoolValue);
    }

    private static void RequireWithin(int count, int limit, string what, int layerIndex, string layerName)
    {
        if (count > limit)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Limit,
                $"The layer has {count} {what}, exceeding the limit of {limit}.",
                layerIndex, layerName);
        }
    }

    private static readonly IReadOnlyDictionary<string, MvtValue> EmptyProperties =
        new ReadOnlyDictionary<string, MvtValue>(new Dictionary<string, MvtValue>(0));
}
