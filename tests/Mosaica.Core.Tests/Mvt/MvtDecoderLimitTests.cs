using Mosaica.Core.Mvt;
using static Mosaica.Core.Tests.Mvt.MvtWireBuilder;

namespace Mosaica.Core.Tests.Mvt;

/// <summary>
/// Tests resource limit boundaries.
/// </summary>
/// <remarks>
/// Use small limits instead of huge fixtures to pair success exactly
/// at each limit with failure one unit above it.
/// <see cref="MvtDecoderOptionsTests"/> checks default limits separately.
/// </remarks>
public class MvtDecoderLimitTests
{
    private const int Point = 1;
    private const int LineString = 2;

    private static uint[] SinglePoint => [MoveTo(1), ZigZag(1), ZigZag(1)];

    private static byte[] PointFeature() => Feature(Point, SinglePoint);

    /// <summary>Creates a polyline with the specified point count.</summary>
    private static byte[] LineFeatureWithPoints(int points)
    {
        var words = new List<uint> { MoveTo(1), ZigZag(0), ZigZag(0) };
        words.Add(LineTo((uint)(points - 1)));

        for (var i = 1; i < points; i++)
        {
            words.Add(ZigZag(1));
            words.Add(ZigZag(0));
        }

        return Feature(LineString, words);
    }

    private static byte[] LayerWithFeatures(int count, string name = "test")
    {
        var features = new byte[count][];

        for (var i = 0; i < count; i++)
        {
            features[i] = PointFeature();
        }

        return Layer(name: name, features: features);
    }

    private static byte[] TileWithLayers(int count)
    {
        var layers = new byte[count][];

        for (var i = 0; i < count; i++)
        {
            layers[i] = LayerWithFeatures(1, $"layer{i}");
        }

        return Tile(layers);
    }

    /// <summary>Layer with the specified key and value counts.</summary>
    private static byte[] LayerWithTable(int keys, int values, string name = "test")
    {
        var keyNames = Enumerable.Range(0, keys).Select(i => $"k{i}");
        var valueList = Enumerable.Range(0, values).Select(i => StringValue($"v{i}"));

        return Layer(name: name, keys: keyNames, values: valueList, features: [PointFeature()]);
    }

    private static void AssertLimitExceeded(Func<DecodedVectorTile> decode)
    {
        var ex = Assert.Throws<MvtDecodeException>(() => decode());

        Assert.Equal(MvtDecodeStage.Limit, ex.Stage);
    }

    // ---- Input length ----

    [Fact]
    public void MaxTileBytes_AtLimit_Succeeds()
    {
        var tile = TileWithLayers(1);
        var options = new MvtDecoderOptions { MaxTileBytes = tile.Length };

        Assert.Single(MvtDecoder.Decode(tile, options).Layers);
    }

    [Fact]
    public void MaxTileBytes_OneOver_Throws()
    {
        var tile = TileWithLayers(1);
        var options = new MvtDecoderOptions { MaxTileBytes = tile.Length - 1 };

        AssertLimitExceeded(() => MvtDecoder.Decode(tile, options));
    }

    // ---- Layer count ----

    [Fact]
    public void MaxLayers_AtLimit_Succeeds()
    {
        var options = new MvtDecoderOptions { MaxLayers = 3 };

        Assert.Equal(3, MvtDecoder.Decode(TileWithLayers(3), options).Layers.Count);
    }

    [Fact]
    public void MaxLayers_OneOver_Throws()
    {
        var options = new MvtDecoderOptions { MaxLayers = 3 };

        AssertLimitExceeded(() => MvtDecoder.Decode(TileWithLayers(4), options));
    }

    // ---- Key and value tables ----

    [Fact]
    public void MaxKeysPerLayer_AtLimit_Succeeds()
    {
        var options = new MvtDecoderOptions { MaxKeysPerLayer = 3 };

        MvtDecoder.Decode(Tile(LayerWithTable(keys: 3, values: 1)), options);
    }

    [Fact]
    public void MaxKeysPerLayer_OneOver_Throws()
    {
        var options = new MvtDecoderOptions { MaxKeysPerLayer = 3 };

        AssertLimitExceeded(() => MvtDecoder.Decode(Tile(LayerWithTable(4, 1)), options));
    }

    [Fact]
    public void MaxValuesPerLayer_AtLimit_Succeeds()
    {
        var options = new MvtDecoderOptions { MaxValuesPerLayer = 3 };

        MvtDecoder.Decode(Tile(LayerWithTable(keys: 1, values: 3)), options);
    }

    [Fact]
    public void MaxValuesPerLayer_OneOver_Throws()
    {
        var options = new MvtDecoderOptions { MaxValuesPerLayer = 3 };

        AssertLimitExceeded(() => MvtDecoder.Decode(Tile(LayerWithTable(1, 4)), options));
    }

    [Fact]
    public void MaxTotalKeys_AtLimit_Succeeds()
    {
        // The total can exceed its limit even when every layer fits.
        var options = new MvtDecoderOptions { MaxKeysPerLayer = 2, MaxTotalKeys = 4 };
        var tile = Tile(LayerWithTable(2, 1, "a"), LayerWithTable(2, 1, "b"));

        MvtDecoder.Decode(tile, options);
    }

    [Fact]
    public void MaxTotalKeys_OneOver_Throws()
    {
        var options = new MvtDecoderOptions { MaxKeysPerLayer = 2, MaxTotalKeys = 3 };
        var tile = Tile(LayerWithTable(2, 1, "a"), LayerWithTable(2, 1, "b"));

        AssertLimitExceeded(() => MvtDecoder.Decode(tile, options));
    }

    [Fact]
    public void MaxTotalValues_AtLimit_Succeeds()
    {
        var options = new MvtDecoderOptions { MaxValuesPerLayer = 2, MaxTotalValues = 4 };
        var tile = Tile(LayerWithTable(1, 2, "a"), LayerWithTable(1, 2, "b"));

        MvtDecoder.Decode(tile, options);
    }

    [Fact]
    public void MaxTotalValues_OneOver_Throws()
    {
        var options = new MvtDecoderOptions { MaxValuesPerLayer = 2, MaxTotalValues = 3 };
        var tile = Tile(LayerWithTable(1, 2, "a"), LayerWithTable(1, 2, "b"));

        AssertLimitExceeded(() => MvtDecoder.Decode(tile, options));
    }

    // ---- Feature count ----

    [Fact]
    public void MaxFeaturesPerLayer_AtLimit_Succeeds()
    {
        var options = new MvtDecoderOptions { MaxFeaturesPerLayer = 3 };

        Assert.Equal(3, MvtDecoder.Decode(Tile(LayerWithFeatures(3)), options).Layers[0].Features.Count);
    }

    [Fact]
    public void MaxFeaturesPerLayer_OneOver_Throws()
    {
        var options = new MvtDecoderOptions { MaxFeaturesPerLayer = 3 };

        AssertLimitExceeded(() => MvtDecoder.Decode(Tile(LayerWithFeatures(4)), options));
    }

    [Fact]
    public void MaxTotalFeatures_AtLimit_Succeeds()
    {
        var options = new MvtDecoderOptions { MaxFeaturesPerLayer = 2, MaxTotalFeatures = 4 };
        var tile = Tile(LayerWithFeatures(2, "a"), LayerWithFeatures(2, "b"));

        MvtDecoder.Decode(tile, options);
    }

    [Fact]
    public void MaxTotalFeatures_OneOver_Throws()
    {
        // Aggregate limits prevent expansion across individually valid layers.
        var options = new MvtDecoderOptions { MaxFeaturesPerLayer = 2, MaxTotalFeatures = 3 };
        var tile = Tile(LayerWithFeatures(2, "a"), LayerWithFeatures(2, "b"));

        AssertLimitExceeded(() => MvtDecoder.Decode(tile, options));
    }

    // ---- Attributes ----

    [Fact]
    public void MaxTagsPerFeature_AtLimit_Succeeds()
    {
        var options = new MvtDecoderOptions { MaxTagsPerFeature = 4 };
        var tile = Tile(Layer(
            keys: ["a", "b"], values: [StringValue("x"), StringValue("y")],
            features: [Feature(Point, SinglePoint, tags: [0, 0, 1, 1])]));

        Assert.Equal(2, MvtDecoder.Decode(tile, options).Layers[0].Features[0].Properties.Count);
    }

    [Fact]
    public void MaxTagsPerFeature_OneOver_Throws()
    {
        var options = new MvtDecoderOptions { MaxTagsPerFeature = 3 };
        var tile = Tile(Layer(
            keys: ["a", "b"], values: [StringValue("x"), StringValue("y")],
            features: [Feature(Point, SinglePoint, tags: [0, 0, 1, 1])]));

        AssertLimitExceeded(() => MvtDecoder.Decode(tile, options));
    }

    private static byte[] TwoTaggedFeatures() => Tile(Layer(
        keys: ["a", "b"], values: [StringValue("x"), StringValue("y")],
        features:
        [
            Feature(Point, SinglePoint, tags: [0, 0]),
            Feature(Point, SinglePoint, tags: [1, 1]),
        ]));

    [Fact]
    public void MaxTotalPropertyPairs_AtLimit_Succeeds()
    {
        var options = new MvtDecoderOptions { MaxTotalPropertyPairs = 2 };

        MvtDecoder.Decode(TwoTaggedFeatures(), options);
    }

    [Fact]
    public void MaxTotalPropertyPairs_OneOver_Throws()
    {
        var options = new MvtDecoderOptions { MaxTotalPropertyPairs = 1 };

        AssertLimitExceeded(() => MvtDecoder.Decode(TwoTaggedFeatures(), options));
    }

    // ---- Geometry ----

    [Fact]
    public void MaxGeometryWordsPerFeature_AtLimit_Succeeds()
    {
        var options = new MvtDecoderOptions { MaxGeometryWordsPerFeature = 3 };

        MvtDecoder.Decode(Tile(Layer(features: [PointFeature()])), options);
    }

    [Fact]
    public void MaxGeometryWordsPerFeature_OneOver_Throws()
    {
        var options = new MvtDecoderOptions { MaxGeometryWordsPerFeature = 2 };

        AssertLimitExceeded(() => MvtDecoder.Decode(Tile(Layer(features: [PointFeature()])), options));
    }

    [Fact]
    public void MaxTotalGeometryWords_AtLimit_Succeeds()
    {
        // Each feature uses three words (MoveTo, dx, dy), six in total.
        var options = new MvtDecoderOptions { MaxTotalGeometryWords = 6 };
        var tile = Tile(Layer(features: [PointFeature(), PointFeature()]));

        MvtDecoder.Decode(tile, options);
    }

    [Fact]
    public void MaxTotalGeometryWords_OneOver_Throws()
    {
        var options = new MvtDecoderOptions { MaxTotalGeometryWords = 5 };
        var tile = Tile(Layer(features: [PointFeature(), PointFeature()]));

        AssertLimitExceeded(() => MvtDecoder.Decode(tile, options));
    }

    [Fact]
    public void MaxPointsPerFeature_AtLimit_Succeeds()
    {
        var options = new MvtDecoderOptions { MaxPointsPerFeature = 4 };

        MvtDecoder.Decode(Tile(Layer(features: [LineFeatureWithPoints(4)])), options);
    }

    [Fact]
    public void MaxPointsPerFeature_OneOver_Throws()
    {
        var options = new MvtDecoderOptions { MaxPointsPerFeature = 3 };

        AssertLimitExceeded(
            () => MvtDecoder.Decode(Tile(Layer(features: [LineFeatureWithPoints(4)])), options));
    }

    [Fact]
    public void MaxTotalDecodedPoints_AtLimit_Succeeds()
    {
        var options = new MvtDecoderOptions { MaxTotalDecodedPoints = 4 };
        var tile = Tile(Layer(features: [LineFeatureWithPoints(2), LineFeatureWithPoints(2)]));

        MvtDecoder.Decode(tile, options);
    }

    [Fact]
    public void MaxTotalDecodedPoints_OneOver_Throws()
    {
        var options = new MvtDecoderOptions { MaxTotalDecodedPoints = 3 };
        var tile = Tile(Layer(features: [LineFeatureWithPoints(2), LineFeatureWithPoints(2)]));

        AssertLimitExceeded(() => MvtDecoder.Decode(tile, options));
    }

    // ---- Nesting depth ----

    [Fact]
    public void MaxRecursionDepth_TooShallow_Throws()
    {
        // MVT requires three levels: Tile → Layer → Feature.
        var options = new MvtDecoderOptions { MaxRecursionDepth = 1 };

        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(TileWithLayers(1), options));

        Assert.Equal(MvtDecodeStage.Wire, ex.Stage);
    }

    [Fact]
    public void MaxRecursionDepth_Sufficient_Succeeds()
    {
        var options = new MvtDecoderOptions { MaxRecursionDepth = 4 };

        Assert.Single(MvtDecoder.Decode(TileWithLayers(1), options).Layers);
    }

    [Fact]
    public void MaxRecursionDepth_AtRequiredDepth_Succeeds()
    {
        // That structure requires recursion depth two
        // because the root Tile does not count.
        var options = new MvtDecoderOptions { MaxRecursionDepth = 2 };

        Assert.Single(MvtDecoder.Decode(TileWithLayers(1), options).Layers);
    }

    [Fact]
    public void MaxRecursionDepth_OneBelowRequired_Throws()
    {
        var options = new MvtDecoderOptions { MaxRecursionDepth = 1 };

        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(TileWithLayers(1), options));

        Assert.Equal(MvtDecodeStage.Wire, ex.Stage);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(16)]
    [InlineData(64)]
    public void NestedUnknownLengthDelimitedFields_DoNotConsumeRecursionBudget(int depth)
    {
        // Unknown length-prefixed fields are skipped without parsing,
        // so their nesting never consumes recursion depth.
        // Do not mistake this limit for protection against such nesting.
        var tile = WithNestedUnknownLengthDelimitedField(TileWithLayers(1), fieldNumber: 99, depth);
        var options = new MvtDecoderOptions { MaxRecursionDepth = 2 };

        Assert.Single(MvtDecoder.Decode(tile, options).Layers);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 4)]
    [InlineData(8, 8)]
    public void NestedUnknownGroups_AtLimit_Succeed(int limit, int depth)
    {
        // Unknown groups are parsed recursively and count toward the limit.
        // Exactly at the limit is valid.
        var tile = WithNestedUnknownGroup(TileWithLayers(1), fieldNumber: 99, depth);
        var options = new MvtDecoderOptions { MaxRecursionDepth = limit };

        Assert.Single(MvtDecoder.Decode(tile, options).Layers);
    }

    [Theory]
    [InlineData(2, 3)]
    [InlineData(4, 5)]
    [InlineData(8, 9)]
    public void NestedUnknownGroups_OneOver_Throw(int limit, int depth)
    {
        // One extra level must fail.
        var tile = WithNestedUnknownGroup(TileWithLayers(1), fieldNumber: 99, depth);
        var options = new MvtDecoderOptions { MaxRecursionDepth = limit };

        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(tile, options));

        Assert.Equal(MvtDecodeStage.Wire, ex.Stage);
    }

    // ---- No partial results ----

    [Fact]
    public void FailureInLaterLayer_YieldsNoResult()
    {
        // Failure in the second layer must not expose the first.
        var tile = Tile(
            LayerWithFeatures(1, "good"),
            Layer(name: "bad", features: [Feature(Point, [MoveTo(0)])]));

        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(tile));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
        Assert.Equal(1, ex.LayerIndex);
        Assert.Equal("bad", ex.LayerName);
    }

    [Fact]
    public void FailureInLaterFeature_ReportsItsPosition()
    {
        var tile = Tile(Layer(name: "layer", features:
        [
            PointFeature(),
            PointFeature(),
            Feature(Point, [MoveTo(5), ZigZag(1), ZigZag(1)]),
        ]));

        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(tile));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
        Assert.Equal(2, ex.FeatureIndex);
        Assert.Equal(0, ex.GeometryWordIndex);
    }

    [Fact]
    public void TagFailureInLaterFeature_ReportsItsPosition()
    {
        var tile = Tile(Layer(name: "layer",
            keys: ["a"], values: [StringValue("x")],
            features:
            [
                Feature(Point, SinglePoint, tags: [0, 0]),
                Feature(Point, SinglePoint, tags: [9, 0]),
            ]));

        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(tile));

        Assert.Equal(MvtDecodeStage.Tags, ex.Stage);
        Assert.Equal(1, ex.FeatureIndex);
        Assert.Equal("layer", ex.LayerName);
    }
}
