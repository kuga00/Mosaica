using Mosaica.Core.Mvt;
using static Mosaica.Core.Tests.Mvt.MvtWireBuilder;

namespace Mosaica.Core.Tests.Mvt;

public class MvtDecoderOptionsTests
{
    private const int Point = 1;

    private static byte[] MinimalTile() =>
        Tile(Layer(features: [Feature(Point, [MoveTo(1), ZigZag(1), ZigZag(1)])]));

    [Fact]
    public void Default_HasPositiveLimits()
    {
        var options = MvtDecoderOptions.Default;

        Assert.True(options.MaxTileBytes > 0);
        Assert.True(options.MaxRecursionDepth > 0);
        Assert.True(options.MaxLayers > 0);
        Assert.True(options.MaxKeysPerLayer > 0);
        Assert.True(options.MaxValuesPerLayer > 0);
        Assert.True(options.MaxFeaturesPerLayer > 0);
        Assert.True(options.MaxTagsPerFeature > 0);
        Assert.True(options.MaxGeometryWordsPerFeature > 0);
        Assert.True(options.MaxPointsPerFeature > 0);
        Assert.True(options.MaxTotalKeys > 0);
        Assert.True(options.MaxTotalValues > 0);
        Assert.True(options.MaxTotalFeatures > 0);
        Assert.True(options.MaxTotalPropertyPairs > 0);
        Assert.True(options.MaxTotalGeometryWords > 0);
        Assert.True(options.MaxTotalDecodedPoints > 0);
    }

    [Fact]
    public void Default_IsTheSameInstanceEveryTime()
    {
        // Disallow subsequent replacement.
        Assert.Same(MvtDecoderOptions.Default, MvtDecoderOptions.Default);
    }

    [Fact]
    public void Default_AccommodatesTypicalTiles()
    {
        // Defaults must accommodate realistic tiles.
        var options = MvtDecoderOptions.Default;

        Assert.True(options.MaxTileBytes >= 1024 * 1024, "A 1 MiB tile must be accepted.");
        Assert.True(options.MaxLayers >= 32, "Real styles use dozens of layers.");
        Assert.True(options.MaxFeaturesPerLayer >= 10_000, "Dense urban tiles must be accepted.");
    }

    [Fact]
    public void Default_CumulativeLimitsAreNotBelowPerItemLimits()
    {
        var options = MvtDecoderOptions.Default;

        // A total below the individual limit could reject a single valid layer.
        Assert.True(options.MaxTotalKeys >= options.MaxKeysPerLayer);
        Assert.True(options.MaxTotalValues >= options.MaxValuesPerLayer);
        Assert.True(options.MaxTotalFeatures >= options.MaxFeaturesPerLayer);
        Assert.True(options.MaxTotalGeometryWords >= options.MaxGeometryWordsPerFeature);
        Assert.True(options.MaxTotalDecodedPoints >= options.MaxPointsPerFeature);
    }

    public static TheoryData<object> InvalidOptions =>
    [
        new MvtDecoderOptions { MaxTileBytes = 0 },
        new MvtDecoderOptions { MaxTileBytes = -1 },
        new MvtDecoderOptions { MaxRecursionDepth = 0 },
        new MvtDecoderOptions { MaxLayers = 0 },
        new MvtDecoderOptions { MaxKeysPerLayer = 0 },
        new MvtDecoderOptions { MaxValuesPerLayer = 0 },
        new MvtDecoderOptions { MaxFeaturesPerLayer = 0 },
        new MvtDecoderOptions { MaxTagsPerFeature = 0 },
        new MvtDecoderOptions { MaxGeometryWordsPerFeature = 0 },
        new MvtDecoderOptions { MaxPointsPerFeature = 0 },
        new MvtDecoderOptions { MaxTotalKeys = 0 },
        new MvtDecoderOptions { MaxTotalValues = 0 },
        new MvtDecoderOptions { MaxTotalFeatures = 0 },
        new MvtDecoderOptions { MaxTotalPropertyPairs = 0 },
        new MvtDecoderOptions { MaxTotalGeometryWords = 0 },
        new MvtDecoderOptions { MaxTotalDecodedPoints = -5 },
    ];

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public void NonPositiveLimit_ThrowsAtDecodeTime(object optionsValue)
    {
        var options = (MvtDecoderOptions)optionsValue;
        // Validate on Decode, not on construction.
        Assert.Throws<ArgumentOutOfRangeException>(() => MvtDecoder.Decode(MinimalTile(), options));
    }

    [Fact]
    public void CustomOptions_AreHonoured()
    {
        var options = new MvtDecoderOptions { MaxLayers = 1 };

        Assert.Equal(1, options.MaxLayers);

        // Defaults stay unchanged.
        Assert.NotEqual(1, MvtDecoderOptions.Default.MaxLayers);
    }
}
