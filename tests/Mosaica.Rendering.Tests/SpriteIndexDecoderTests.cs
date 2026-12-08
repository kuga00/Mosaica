using System.Text;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed class SpriteIndexDecoderTests
{
    [Fact]
    public void A3_ParsesRequiredOptionalAndOrdinalMetadata()
    {
        var json = "{\"icon\":{\"x\":1,\"y\":2,\"width\":3,\"height\":4,\"pixelRatio\":1,\"sdf\":true,\"content\":[0,1,3,4],\"stretchX\":[[0,1],[2,3]],\"stretchY\":[[1,3]],\"textFitWidth\":\"stretchOnly\",\"textFitHeight\":\"proportional\",\"future\":{\"nested\":[1,2]}}}";
        var bytes = Encoding.UTF8.GetBytes(json);
        var model = new SpriteIndexDecoder().Decode(bytes, SpritePixelRatio.OneX);
        var entry = Assert.Single(model.Entries).Value;

        Assert.Equal("icon", entry.Name);
        Assert.Equal(1, entry.X);
        Assert.Equal(2, entry.Y);
        Assert.Equal(3, entry.Width);
        Assert.Equal(4, entry.Height);
        Assert.Equal(1d, entry.PixelRatio);
        Assert.True(entry.IsSdf);
        Assert.Equal(new SpriteContentRect(0, 1, 3, 4), entry.Content);
        Assert.Equal([new SpriteStretchSegment(0, 1), new SpriteStretchSegment(2, 3)], entry.StretchX);
        Assert.Equal([new SpriteStretchSegment(1, 3)], entry.StretchY);
        Assert.Equal(SpriteTextFit.StretchOnly, entry.TextFitWidth);
        Assert.Equal(SpriteTextFit.Proportional, entry.TextFitHeight);
        Assert.Equal(256L + 2 * "icon".Length + 64 * 3 + 16 + 24 + 1024 * 1024, model.MetadataChargeBytes);
    }

    [Fact]
    public void A3_OrdinalNamesAndDefaultsArePreserved()
    {
        var source = "{\"  icon  \":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1},\"é\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1}}";
        var model = new SpriteIndexDecoder().Decode(Encoding.UTF8.GetBytes(source), SpritePixelRatio.OneX);
        Assert.Contains("  icon  ", model.Entries.Keys);
        Assert.Contains("é", model.Entries.Keys);
        Assert.Equal(SpriteTextFit.StretchOrShrink, model.Entries["é"].TextFitWidth);
        Assert.False(model.Entries["é"].IsSdf);
    }

    [Theory]
    [InlineData("{\"a\":{\"x\":0,\"x\":1,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1}}")]
    [InlineData("{\"a\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1}}")]
    [InlineData("{\"a\":{\"x\":0,\"y\":0,\"width\":0,\"height\":1,\"pixelRatio\":1}}")]
    [InlineData("{\"a\":{\"x\":0,\"y\":0,\"width\":1.5,\"height\":1,\"pixelRatio\":1}}")]
    [InlineData("{\"a\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1,\"textFitWidth\":\"StretchOnly\"}}")]
    public void A4_StrictShapeRejectsInvalidAndDuplicateFields(string json) =>
        Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(Encoding.UTF8.GetBytes(json), SpritePixelRatio.OneX));

    [Theory]
    [InlineData(SpritePixelRatio.OneX, 2)]
    [InlineData(SpritePixelRatio.TwoX, 1)]
    public void Style04_ActualRatioIsIndependentOfRequestedRatio(object requestedValue, int actual)
    {
        var requested = (SpritePixelRatio)requestedValue;
        var json = Encoding.UTF8.GetBytes($"{{\"神社\":{{\"x\":0,\"y\":0,\"width\":64,\"height\":64,\"pixelRatio\":{actual},\"visible\":true}}}}");
        var entry = Assert.Single(new SpriteIndexDecoder().Decode(json, requested).Entries).Value;
        Assert.Equal(actual, entry.PixelRatio);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("3")]
    [InlineData("1e999")]
    public void Style04_InvalidActualRatioIsStillRejected(string actual)
    {
        var json = Encoding.UTF8.GetBytes($"{{\"神社\":{{\"x\":0,\"y\":0,\"width\":64,\"height\":64,\"pixelRatio\":{actual}}}}}");
        Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(json, SpritePixelRatio.TwoX));
    }

    [Theory]
    [InlineData("[[2,1]]")]
    [InlineData("[[0,2],[1,3]]")]
    [InlineData("[[0,4]]")]
    public void A4_StretchBoundsAndOrderingAreStrict(string stretch)
    {
        var json = $"{{\"a\":{{\"x\":0,\"y\":0,\"width\":3,\"height\":1,\"pixelRatio\":1,\"stretchX\":{stretch}}}}}";
        Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(Encoding.UTF8.GetBytes(json), SpritePixelRatio.OneX));
    }

    [Fact]
    public void A4_StretchExactAndPlusOneLimitsAreDetected()
    {
        var one = "[[0,1]]";
        var two = "[[0,1],[1,2]]";
        var oneOptions = SpriteIndexDecoderOptions.Create(maxStretchSegmentsPerAxis: 1, maxStretchSegmentsTotal: 1);
        Assert.NotNull(new SpriteIndexDecoder().Decode(Json(one), SpritePixelRatio.OneX, oneOptions));
        Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(Json(two), SpritePixelRatio.OneX, oneOptions));
    }

    [Fact]
    public void A4_EntryNameAndAggregateLimitsAreDetected()
    {
        var name = new string('a', 4);
        var json = Encoding.UTF8.GetBytes($"{{\"{name}\":{{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1}}}}");
        Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(
            json, SpritePixelRatio.OneX, SpriteIndexDecoderOptions.Create(maxNameBytes: 3)));
        Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(
            json, SpritePixelRatio.OneX, SpriteIndexDecoderOptions.Create(maxTotalNameBytes: 3)));
    }

    [Fact]
    public void A4_EntryAndNameCapsAcceptExactAndRejectPlusOne()
    {
        var one = Encoding.UTF8.GetBytes("{\"a\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1}}");
        var two = Encoding.UTF8.GetBytes("{\"a\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1},\"b\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1}}");
        Assert.Equal(1, new SpriteIndexDecoder().Decode(one, SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxEntries: 1)).Count);
        Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(two, SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxEntries: 1)));

        var name = new string('x', 4);
        var named = Encoding.UTF8.GetBytes($"{{\"{name}\":{{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1}}}}");
        Assert.NotNull(new SpriteIndexDecoder().Decode(named, SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxNameBytes: name.Length, maxTotalNameBytes: name.Length)));
        Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(named, SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxNameBytes: name.Length - 1)));
        Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(named, SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxTotalNameBytes: name.Length - 1)));

        var stretch = Json("[[0,1],[1,2]]");
        Assert.NotNull(new SpriteIndexDecoder().Decode(stretch, SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxStretchSegmentsPerAxis: 2, maxStretchSegmentsTotal: 2)));
        Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(stretch, SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxStretchSegmentsPerAxis: 2, maxStretchSegmentsTotal: 1)));
    }

    [Fact]
    public void A4_ContentAcceptsFullBoundaryAndRejectsNullStringFractionNegativeAndOverflow()
    {
        var valid = "{\"a\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1,\"content\":[0,0,1,1]}}";
        Assert.NotNull(new SpriteIndexDecoder().Decode(Encoding.UTF8.GetBytes(valid), SpritePixelRatio.OneX));
        foreach (var content in new[]
        {
            "null",
            "\"0\"",
            "[0,0.5,1,1]",
            "[-1,0,1,1]",
            "[0,0,2147483648,1]",
            "[0,0,2,1]",
        })
        {
            var json = $"{{\"a\":{{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1,\"content\":{content}}}}}";
            Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(
                Encoding.UTF8.GetBytes(json), SpritePixelRatio.OneX));
        }
    }

    [Fact]
    public void A4_FullCapsMetadataChargeArithmeticIsChecked()
    {
        var entries = Enumerable.Range(0, SpriteAssetManagerOptions.DefaultMaxEntries)
            .Select(index => new SpriteIndexEntry(
                new string((char)('a' + index % 26), 256), 0, 0, 2, 2, 1, false,
                new SpriteContentRect(0, 0, 2, 2),
                [new SpriteStretchSegment(0, 1), new SpriteStretchSegment(1, 2)],
                [new SpriteStretchSegment(0, 1), new SpriteStretchSegment(1, 2)],
                SpriteTextFit.StretchOrShrink, SpriteTextFit.StretchOrShrink))
            .ToArray();
        var charge = SpriteIndexDecoder.ComputeMetadataCharge(
            entries, totalNameCharCount: 1_048_576, totalStretchSegmentCount: 16_384);
        Assert.Equal(5_439_488L, charge);
    }

    [Fact]
    public void A4_JsonByteLimitAcceptsExactAndRejectsPlusOne()
    {
        var json = Encoding.UTF8.GetBytes("{}");
        Assert.NotNull(new SpriteIndexDecoder().Decode(json, SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxJsonBytes: json.Length)));
        Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(json, SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxJsonBytes: json.Length - 1)));
    }

    [Fact]
    public void DuplicateNamesUseTheLastEntryAndRetainOtherOrdinalNames()
    {
        var json = Encoding.UTF8.GetBytes(
            "{\"a\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1},\"A\":{\"x\":7,\"y\":8,\"width\":1,\"height\":1,\"pixelRatio\":1},\"a\":{\"x\":2,\"y\":3,\"width\":4,\"height\":5,\"pixelRatio\":1}}");
        var model = new SpriteIndexDecoder().Decode(json, SpritePixelRatio.OneX);
        Assert.Equal(2, model.Count);
        Assert.Equal(1, model.DuplicateNameCount);
        var entry = model.Entries["a"];
        Assert.Equal((2, 3, 4, 5), (entry.X, entry.Y, entry.Width, entry.Height));
        Assert.Equal(7, model.Entries["A"].X);
    }

    [Fact]
    public void DuplicateEntriesStillCountTowardInputAndAggregateLimits()
    {
        var json = Encoding.UTF8.GetBytes(
            "{\"é\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1,\"stretchX\":[[0,1]]},\"é\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1,\"stretchX\":[[0,1]]}}");
        var decoder = new SpriteIndexDecoder();
        Assert.Equal(1, decoder.Decode(json, SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxEntries: 2, maxTotalNameBytes: 4, maxStretchSegmentsTotal: 2)).Count);
        Assert.Throws<SpriteIndexDecodeException>(() => decoder.Decode(json, SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxEntries: 1)));
        Assert.Throws<SpriteIndexDecodeException>(() => decoder.Decode(json, SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxTotalNameBytes: 3)));
        Assert.Throws<SpriteIndexDecodeException>(() => decoder.Decode(json, SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxStretchSegmentsTotal: 1)));
    }

    [Fact]
    public void A4_NestingAndStrictTrailingDataAreRejected()
    {
        var nested = "{\"a\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1,\"unknown\":{\"x\":{\"y\":1}}}}";
        Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(
            Encoding.UTF8.GetBytes(nested), SpritePixelRatio.OneX,
            SpriteIndexDecoderOptions.Create(maxNestingDepth: 2)));
        Assert.Throws<SpriteIndexDecodeException>(() => new SpriteIndexDecoder().Decode(
            Encoding.UTF8.GetBytes("{} {}"), SpritePixelRatio.OneX));
    }

    private static byte[] Json(string stretch) => Encoding.UTF8.GetBytes(
        $"{{\"a\":{{\"x\":0,\"y\":0,\"width\":3,\"height\":1,\"pixelRatio\":1,\"stretchX\":{stretch}}}}}");
}
