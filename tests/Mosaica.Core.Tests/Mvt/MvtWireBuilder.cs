namespace Mosaica.Core.Tests.Mvt;

/// <summary>
/// Constructs MVT wire bytes manually for tests.
/// </summary>
/// <remarks>
/// A round trip through one generated serializer can pass when both
/// ends share the same misinterpretation. Building wire bytes directly
/// checks the decoder independently against the specification.
/// </remarks>
internal static class MvtWireBuilder
{
    // Field numbers from vector_tile.proto.
    private const int TileLayers = 3;
    private const int LayerName = 1;
    private const int LayerFeatures = 2;
    private const int LayerKeys = 3;
    private const int LayerValues = 4;
    private const int LayerExtent = 5;
    private const int LayerVersion = 15;
    private const int FeatureId = 1;
    private const int FeatureTags = 2;
    private const int FeatureType = 3;
    private const int FeatureGeometry = 4;
    private const int ValueString = 1;
    private const int ValueFloat = 2;
    private const int ValueDouble = 3;
    private const int ValueInt = 4;
    private const int ValueUint = 5;
    private const int ValueSint = 6;
    private const int ValueBool = 7;

    private const int WireVarint = 0;
    private const int WireFixed64 = 1;
    private const int WireLengthDelimited = 2;
    private const int WireStartGroup = 3;
    private const int WireEndGroup = 4;
    private const int WireFixed32 = 5;

    /// <summary>Packs the command and count into one word.</summary>
    public static uint Command(uint id, uint count) => (count << 3) | id;

    /// <summary>MoveTo command.</summary>
    public static uint MoveTo(uint count) => Command(1, count);

    /// <summary>LineTo command.</summary>
    public static uint LineTo(uint count) => Command(2, count);

    /// <summary>ClosePath command.</summary>
    public static uint ClosePath() => Command(7, 1);

    /// <summary>Zigzag-encodes a coordinate delta.</summary>
    public static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

    /// <summary>Builds a complete tile.</summary>
    public static byte[] Tile(params byte[][] layers)
    {
        var output = new List<byte>();

        foreach (var layer in layers)
        {
            WriteTag(output, TileLayers, WireLengthDelimited);
            WriteBytes(output, layer);
        }

        return [.. output];
    }

    /// <summary>Builds a layer.</summary>
    public static byte[] Layer(
        string? name = "test",
        uint? version = 2,
        uint? extent = null,
        IEnumerable<string>? keys = null,
        IEnumerable<byte[]>? values = null,
        IEnumerable<byte[]>? features = null)
    {
        var output = new List<byte>();

        if (name is not null)
        {
            WriteTag(output, LayerName, WireLengthDelimited);
            WriteBytes(output, System.Text.Encoding.UTF8.GetBytes(name));
        }

        foreach (var feature in features ?? [])
        {
            WriteTag(output, LayerFeatures, WireLengthDelimited);
            WriteBytes(output, feature);
        }

        foreach (var key in keys ?? [])
        {
            WriteTag(output, LayerKeys, WireLengthDelimited);
            WriteBytes(output, System.Text.Encoding.UTF8.GetBytes(key));
        }

        foreach (var value in values ?? [])
        {
            WriteTag(output, LayerValues, WireLengthDelimited);
            WriteBytes(output, value);
        }

        if (extent is { } e)
        {
            WriteTag(output, LayerExtent, WireVarint);
            WriteVarint(output, e);
        }

        if (version is { } v)
        {
            WriteTag(output, LayerVersion, WireVarint);
            WriteVarint(output, v);
        }

        return [.. output];
    }

    /// <summary>Builds a feature.</summary>
    public static byte[] Feature(
        int geomType,
        IEnumerable<uint>? geometry = null,
        IEnumerable<uint>? tags = null,
        ulong? id = null)
    {
        var output = new List<byte>();

        if (id is { } featureId)
        {
            WriteTag(output, FeatureId, WireVarint);
            WriteVarint(output, featureId);
        }

        var tagList = tags?.ToArray() ?? [];

        if (tagList.Length > 0)
        {
            WriteTag(output, FeatureTags, WireLengthDelimited);
            WritePackedVarints(output, tagList);
        }

        WriteTag(output, FeatureType, WireVarint);
        WriteVarint(output, (ulong)geomType);

        var geometryList = geometry?.ToArray() ?? [];

        if (geometryList.Length > 0)
        {
            WriteTag(output, FeatureGeometry, WireLengthDelimited);
            WritePackedVarints(output, geometryList);
        }

        return [.. output];
    }

    /// <summary>String value.</summary>
    public static byte[] StringValue(string text)
    {
        var output = new List<byte>();
        WriteTag(output, ValueString, WireLengthDelimited);
        WriteBytes(output, System.Text.Encoding.UTF8.GetBytes(text));

        return [.. output];
    }

    /// <summary>Single-precision value.</summary>
    public static byte[] FloatValue(float value)
    {
        var output = new List<byte>();
        WriteTag(output, ValueFloat, WireFixed32);
        output.AddRange(BitConverter.GetBytes(value));

        return [.. output];
    }

    /// <summary>Double-precision value.</summary>
    public static byte[] DoubleValue(double value)
    {
        var output = new List<byte>();
        WriteTag(output, ValueDouble, WireFixed64);
        output.AddRange(BitConverter.GetBytes(value));

        return [.. output];
    }

    /// <summary>Signed integer.</summary>
    public static byte[] IntValue(long value)
    {
        var output = new List<byte>();
        WriteTag(output, ValueInt, WireVarint);
        WriteVarint(output, unchecked((ulong)value));

        return [.. output];
    }

    /// <summary>Unsigned integer.</summary>
    public static byte[] UintValue(ulong value)
    {
        var output = new List<byte>();
        WriteTag(output, ValueUint, WireVarint);
        WriteVarint(output, value);

        return [.. output];
    }

    /// <summary>Zigzag-encoded integer.</summary>
    public static byte[] SintValue(long value)
    {
        var output = new List<byte>();
        WriteTag(output, ValueSint, WireVarint);
        WriteVarint(output, (ulong)((value << 1) ^ (value >> 63)));

        return [.. output];
    }

    /// <summary>Boolean value.</summary>
    public static byte[] BoolValue(bool value)
    {
        var output = new List<byte>();
        WriteTag(output, ValueBool, WireVarint);
        WriteVarint(output, value ? 1UL : 0UL);

        return [.. output];
    }

    /// <summary>Value with an unknown field the decoder should ignore.</summary>
    public static byte[] WithUnknownField(byte[] message, int fieldNumber, ulong value)
    {
        var output = new List<byte>(message);
        WriteTag(output, fieldNumber, WireVarint);
        WriteVarint(output, value);

        return [.. output];
    }

    /// <summary>
    /// Adds unknown length-prefixed fields nested to the specified depth.
    /// </summary>
    /// <remarks>
    /// Wire type 2 skips the payload regardless of depth without consuming
    /// recursion budget. Contrast <see cref="WithNestedUnknownGroup"/>.
    /// </remarks>
    public static byte[] WithNestedUnknownLengthDelimitedField(
        byte[] message, int fieldNumber, int depth)
    {
        // Wrap an empty innermost message from the inside out.
        var payload = Array.Empty<byte>();

        for (var i = 0; i < depth; i++)
        {
            var wrapped = new List<byte>();
            WriteTag(wrapped, fieldNumber, WireLengthDelimited);
            WriteBytes(wrapped, payload);
            payload = [.. wrapped];
        }

        return [.. message, .. payload];
    }

    /// <summary>
    /// Adds unknown groups nested to the specified depth.
    /// </summary>
    /// <remarks>
    /// Wire types 3 and 4 delimit groups. Unlike length-prefixed fields,
    /// the parser descends into them and consumes recursion budget.
    /// </remarks>
    public static byte[] WithNestedUnknownGroup(byte[] message, int fieldNumber, int depth)
    {
        var output = new List<byte>(message);

        for (var i = 0; i < depth; i++)
        {
            WriteTag(output, fieldNumber, WireStartGroup);
        }

        for (var i = 0; i < depth; i++)
        {
            WriteTag(output, fieldNumber, WireEndGroup);
        }

        return [.. output];
    }

    private static void WriteTag(List<byte> output, int fieldNumber, int wireType) =>
        WriteVarint(output, (ulong)((fieldNumber << 3) | wireType));

    private static void WriteBytes(List<byte> output, byte[] payload)
    {
        WriteVarint(output, (ulong)payload.Length);
        output.AddRange(payload);
    }

    private static void WritePackedVarints(List<byte> output, IReadOnlyList<uint> values)
    {
        var payload = new List<byte>();

        foreach (var value in values)
        {
            WriteVarint(payload, value);
        }

        WriteBytes(output, [.. payload]);
    }

    private static void WriteVarint(List<byte> output, ulong value)
    {
        while (value >= 0x80)
        {
            output.Add((byte)(value | 0x80));
            value >>= 7;
        }

        output.Add((byte)value);
    }
}
