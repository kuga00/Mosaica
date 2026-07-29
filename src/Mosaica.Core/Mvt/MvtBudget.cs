namespace Mosaica.Core.Mvt;

/// <summary>
/// Tracks element consumption across the entire tile.
/// </summary>
/// <remarks>
/// Individual limits still allow 256 layers of 100,000 features each.
/// Enforce an aggregate budget to prevent expansion to 25.6 million features.
/// </remarks>
internal sealed class MvtBudget
{
    private readonly MvtDecoderOptions _options;

    private int _keys;
    private int _values;
    private int _features;
    private int _propertyPairs;
    private int _geometryWords;
    private int _decodedPoints;

    public MvtBudget(MvtDecoderOptions options)
    {
        _options = options;
    }

    public void ConsumeKeys(int count, int layerIndex, string layerName) =>
        Consume(ref _keys, count, _options.MaxTotalKeys, "keys", layerIndex, layerName, null);

    public void ConsumeValues(int count, int layerIndex, string layerName) =>
        Consume(ref _values, count, _options.MaxTotalValues, "values", layerIndex, layerName, null);

    public void ConsumeFeatures(int count, int layerIndex, string layerName) =>
        Consume(ref _features, count, _options.MaxTotalFeatures, "features", layerIndex, layerName, null);

    public void ConsumePropertyPairs(int count, int layerIndex, string layerName, int featureIndex) =>
        Consume(ref _propertyPairs, count, _options.MaxTotalPropertyPairs,
            "property pairs", layerIndex, layerName, featureIndex);

    public void ConsumeGeometryWords(int count, int layerIndex, string layerName, int featureIndex) =>
        Consume(ref _geometryWords, count, _options.MaxTotalGeometryWords,
            "geometry words", layerIndex, layerName, featureIndex);

    /// <summary>Counts one decoded point.</summary>
    public void ConsumeDecodedPoint(in MvtErrorContext context)
    {
        if (_decodedPoints == _options.MaxTotalDecodedPoints)
        {
            throw context.Limit(
                $"The tile exceeds the total limit of {_options.MaxTotalDecodedPoints} decoded points.");
        }

        _decodedPoints++;
    }

    private static void Consume(
        ref int running,
        int count,
        int limit,
        string what,
        int layerIndex,
        string layerName,
        int? featureIndex)
    {
        // Compare before adding: running + count could overflow.
        if (count > limit - running)
        {
            throw new MvtDecodeException(
                MvtDecodeStage.Limit,
                $"The tile exceeds the total limit of {limit} {what}.",
                layerIndex, layerName, featureIndex);
        }

        running += count;
    }
}
