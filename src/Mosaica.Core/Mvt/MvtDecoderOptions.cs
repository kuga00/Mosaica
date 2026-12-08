namespace Mosaica.Core.Mvt;

/// <summary>
/// Input limits for decoding.
/// </summary>
/// <remarks>
/// <para>
/// Tiles can come from untrusted sources. Length-prefixed protobuf
/// can declare enormous element counts. These bounds limit counts,
/// not memory usage.
/// The wire model, internal collections, strings, object headers and
/// copies of input consume additional memory not included in these counts.
/// The caller or scheduler must limit concurrent decodes.
/// </para>
/// <para>
/// Per-layer limits alone could still allow 256 layers of 100,000 features.
/// Aggregate limits prevent that expansion to 25.6 million features.
/// </para>
/// <para>
/// The settings are init-only and immutable after construction.
/// <see cref="MvtDecoder.Decode(ReadOnlySpan{byte}, MvtDecoderOptions)"/>
/// checks that all values are positive when called.
/// </para>
/// </remarks>
internal sealed class MvtDecoderOptions
{
    /// <summary>Default limits.</summary>
    public static MvtDecoderOptions Default { get; } = new();

    /// <summary>Creates options with default limits.</summary>
    public MvtDecoderOptions()
    {
    }

    /// <summary>Maximum input length in bytes. Defaults to 8 MiB.</summary>
    /// <remarks>
    /// The only pre-parse bound. Typical tiles span tens to hundreds of KB.
    /// </remarks>
    public int MaxTileBytes { get; init; } = 8 * 1024 * 1024;

    /// <summary>Maximum protobuf nesting depth.</summary>
    /// <remarks>
    /// <para>
    /// Standard MVT nesting (Tile → Layer → Feature/Value) requires depth 2.
    /// The default leaves some headroom.
    /// </para>
    /// <para>
    /// Unknown fields behave differently depending on wire type.
    /// The parser descends into unknown groups (wire types 3 and 4),
    /// so deeply nested groups hit this limit. Unknown length-prefixed
    /// fields (wire type 2) are skipped without inspecting their contents.
    /// <see cref="MaxTileBytes"/> bounds those fields instead.
    /// </para>
    /// </remarks>
    public int MaxRecursionDepth { get; init; } = 16;

    /// <summary>Maximum layers per tile.</summary>
    public int MaxLayers { get; init; } = 256;

    /// <summary>Maximum keys per layer.</summary>
    public int MaxKeysPerLayer { get; init; } = 100_000;

    /// <summary>Maximum values per layer.</summary>
    public int MaxValuesPerLayer { get; init; } = 100_000;

    /// <summary>Maximum features per layer.</summary>
    public int MaxFeaturesPerLayer { get; init; } = 100_000;

    /// <summary>Maximum tag elements per feature.</summary>
    public int MaxTagsPerFeature { get; init; } = 1_024;

    /// <summary>Maximum geometry command words per feature.</summary>
    public int MaxGeometryWordsPerFeature { get; init; } = 1_000_000;

    /// <summary>Maximum decoded points per feature.</summary>
    public int MaxPointsPerFeature { get; init; } = 1_000_000;

    /// <summary>Maximum total keys per tile.</summary>
    public int MaxTotalKeys { get; init; } = 200_000;

    /// <summary>Maximum total values per tile.</summary>
    public int MaxTotalValues { get; init; } = 200_000;

    /// <summary>Maximum total features per tile.</summary>
    public int MaxTotalFeatures { get; init; } = 200_000;

    /// <summary>Maximum total attribute pairs per tile.</summary>
    public int MaxTotalPropertyPairs { get; init; } = 1_000_000;

    /// <summary>Maximum total geometry words per tile.</summary>
    public int MaxTotalGeometryWords { get; init; } = 4_000_000;

    /// <summary>Maximum total decoded points per tile.</summary>
    public int MaxTotalDecodedPoints { get; init; } = 2_000_000;

    /// <summary>
    /// Checks that all limits are positive.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A limit is zero or negative.</exception>
    internal void Validate()
    {
        RequirePositive(MaxTileBytes, nameof(MaxTileBytes));
        RequirePositive(MaxRecursionDepth, nameof(MaxRecursionDepth));
        RequirePositive(MaxLayers, nameof(MaxLayers));
        RequirePositive(MaxKeysPerLayer, nameof(MaxKeysPerLayer));
        RequirePositive(MaxValuesPerLayer, nameof(MaxValuesPerLayer));
        RequirePositive(MaxFeaturesPerLayer, nameof(MaxFeaturesPerLayer));
        RequirePositive(MaxTagsPerFeature, nameof(MaxTagsPerFeature));
        RequirePositive(MaxGeometryWordsPerFeature, nameof(MaxGeometryWordsPerFeature));
        RequirePositive(MaxPointsPerFeature, nameof(MaxPointsPerFeature));
        RequirePositive(MaxTotalKeys, nameof(MaxTotalKeys));
        RequirePositive(MaxTotalValues, nameof(MaxTotalValues));
        RequirePositive(MaxTotalFeatures, nameof(MaxTotalFeatures));
        RequirePositive(MaxTotalPropertyPairs, nameof(MaxTotalPropertyPairs));
        RequirePositive(MaxTotalGeometryWords, nameof(MaxTotalGeometryWords));
        RequirePositive(MaxTotalDecodedPoints, nameof(MaxTotalDecodedPoints));
    }

    private static void RequirePositive(int value, string name)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(name, value, "The limit must be greater than zero.");
        }
    }
}
