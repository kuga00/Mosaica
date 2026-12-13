using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Rendering.Tests;

public sealed partial class PointLabelCandidateTests
{
    private const string VerticalPointLayout = """ "text-writing-mode":["vertical"],"text-padding":0 """;

    [Theory]
    // Unicode 17.0 VerticalOrientation.txt: use U and Tu, not Tr or R.
    [InlineData(0x00A9, true)]  // U
    [InlineData(0x2619, true)]  // U
    [InlineData(0x261A, false)] // R
    [InlineData(0x261F, false)] // R
    [InlineData(0x2620, true)]  // U
    [InlineData(0x3001, true)]  // Tu
    [InlineData(0x3007, true)]  // U
    [InlineData(0x3008, false)] // Tr
    [InlineData(0x3012, true)]  // U
    [InlineData(0x30A0, false)] // Tr
    [InlineData(0x30FC, false)] // Tr
    [InlineData(0xFF00, false)] // default R
    [InlineData(0xFF07, true)]  // U
    [InlineData(0xFF08, false)] // Tr
    [InlineData(0xFFF0, true)]  // U (reserved)
    public void VerticalPointUprightClassificationUsesUnicodeBoundaries(int codePoint, bool upright)
    {
        Assert.Equal(upright, VerticalPointText.HasUprightCharacter([codePoint]));
    }

    [Theory]
    [InlineData(0x00A9, true)]  // U; no separate neighbor class.
    [InlineData(0x3001, true)]  // Tu.
    [InlineData(0x30FC, false)] // Tr, no replacement.
    [InlineData(0x0061, false)] // R, no replacement.
    [InlineData(0xFF08, true)]  // Tr, but has a replacement.
    public void VerticalPointPunctuationUsesUprightOrReplaceableNeighbors(int neighbor, bool replaces)
    {
        Assert.Equal(replaces ? 0xFE11 : 0x3001, VerticalPointText.ReplacePunctuation([0x65E5, 0x3001, neighbor])[1]);
        Assert.Equal(replaces ? 0xFE11 : 0x3001, VerticalPointText.ReplacePunctuation([neighbor, 0x3001, 0x65E5])[1]);
    }

    [Theory]
    [InlineData(0x3001, 0xFE11)]
    [InlineData(0xFF08, 0xFE35)]
    [InlineData(0xFF64, 0xFE11)]
    [InlineData(0x002E, 0x002E)]
    [InlineData(0x2025, 0xFE30)]
    [InlineData(0x005F, 0xFE33)]
    public void VerticalPointPunctuationUsesUnicodeCompatibilityForms(int input, int expected)
    {
        // A punctuation mark at the edge has only one neighbor to check.
        Assert.Equal(expected, VerticalPointText.ReplacePunctuation([0x65E5, input])[1]);
    }

    [Fact]
    public void VerticalTextGeneratedRangesAreSortedDisjointAndMerged()
    {
        AssertMerged(VerticalTextTables.Upright);
        AssertMerged(VerticalTextTables.Arabic);

        static void AssertMerged(ReadOnlySpan<(int Start, int End)> ranges)
        {
            Assert.False(ranges.IsEmpty);
            for (var i = 0; i < ranges.Length; i++)
            {
                Assert.InRange(ranges[i].Start, 0, ranges[i].End);
                Assert.InRange(ranges[i].End, 0, 0x10FFFF);
                if (i > 0) Assert.True(ranges[i - 1].End + 1 < ranges[i].Start);
            }
        }
    }

    [Theory]
    [InlineData("日本語", true)]
    [InlineData("日A9", true)]
    [InlineData("A19", false)]
    [InlineData("ー", false)]
    [InlineData("「」", false)]
    [InlineData("𠮷野", true)]
    public async Task VerticalPointOrientationIsChosenBeforeRequestingGlyphs(string text, bool vertical)
    {
        await using var runtime = CreateRuntimeFromStyle(StyleJson(text, "", VerticalPointLayout, textMaxWidthJson: "10"), VerticalGlyph);
        using var tile = Prepare(runtime, text);
        var preparedText = Assert.Single(tile.Labels).Text!;
        Assert.Equal(vertical, preparedText.Vertical);
        var candidate = Assert.Single(BuildVerticalCandidates(runtime, tile).Candidates);
        Assert.Equal(vertical, candidate.Layout.CurvedGlyphs is not null);
        if (candidate.Layout.CurvedGlyphs is { } glyphs)
        {
            Assert.All(glyphs, glyph => Assert.Equal(0, glyph.RotationDegreesScreen));
            for (var i = 1; i < glyphs.Count; i++)
                Assert.Equal(24, glyphs[i].BaselineY - glyphs[i - 1].BaselineY, 8);
        }
    }

    [Fact]
    public async Task VerticalPointWrapUsesHorizontalMetricsThenAdvancesSidewaysGlyphsByTheirOwnWidth()
    {
        const string text = "日A\u00A0B語";
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson(text, "", VerticalPointLayout, textMaxWidthJson: "1.7"), VerticalGlyph);
        using var tile = Prepare(runtime, text);
        var layout = Assert.Single(BuildVerticalCandidates(runtime, tile).Candidates).Layout;
        var glyphs = layout.CurvedGlyphs!;
        // The only interior break is after 日; NBSP stays inside the second column.
        Assert.Equal([0, 1, 1, 1, 1], glyphs.Select(glyph => glyph.Glyph.LineIndex).ToArray());
        Assert.Equal([0.0, 0.0, 90.0, 0.0, 0.0], glyphs.Select(glyph => glyph.RotationDegreesScreen).ToArray());
        Assert.Equal([24.0, 80.0], layout.LineWidths);
        Assert.Equal(24, glyphs[0].BaselineX - glyphs[4].BaselineX, 8);
    }

    [Theory]
    [InlineData("日、語", "日︑語", true)]
    [InlineData("（日本）", "︵日本︶", true)]
    [InlineData("日.語", "日.語", true)]
    [InlineData("日.A", "日.A", true)]
    [InlineData("日ー・語", "日ー・語", true)]
    [InlineData("A.9", "A.9", false)]
    [InlineData("「」", "「」", false)]
    [InlineData("日.☚", "日.☚", true)]
    public async Task VerticalPointRequestsExactlyTheCharactersThatWillBeDrawn(string text, string drawn, bool vertical)
    {
        var demands = new List<int>();
        await using var runtime = CreateRuntimeFromStyle(StyleJson(text, "", VerticalPointLayout), VerticalGlyph,
            ensure: (_, codePoint) => { demands.Add(codePoint); return GlyphEnsureResult.Accepted; });
        using var tile = Prepare(runtime, text);
        var prepared = Assert.Single(tile.Labels).Text!;
        Assert.Equal(vertical, prepared.Vertical);
        Assert.Equal(drawn.Select(character => (int)character), prepared.CodePoints);
        Assert.Equal(drawn.DistinctBy(character => GlyphAssetManager.GenerateRange(character)).Select(character => (int)character),
            prepared.GlyphRequests.Select(request => request.RepresentativeCodePoint));
        var layout = Assert.Single(BuildVerticalCandidates(runtime, tile).Candidates).Layout;
        Assert.Equal(drawn.Select(character => (int)character), layout.Glyphs.Select(glyph => glyph.CodePoint));
        Assert.Equal(drawn.Select(character => GlyphAssetManager.GenerateRange(character)).Distinct().Order(),
            demands.Select(GlyphAssetManager.GenerateRange).Distinct().Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerticalPointDoesNotRequireOriginalPunctuationOrFallBackWhenReplacementIsMissing(bool missing)
    {
        const string text = "日、";
        await using var runtime = CreateRuntimeFromStyle(StyleJson(text, "", VerticalPointLayout),
            codePoint => (missing && codePoint == '︑') || codePoint == '、' ? null : VerticalGlyph(codePoint),
            ensure: (_, codePoint) => codePoint == '、' ? GlyphEnsureResult.Disposed : GlyphEnsureResult.Accepted);
        using var tile = Prepare(runtime, text);
        Assert.Equal(2, tile.RequestCount);
        Assert.DoesNotContain(Enumerable.Range(0, tile.RequestCount).Select(tile.GetRequest),
            request => request.Range == GlyphAssetManager.GenerateRange('、'));
        var candidates = BuildVerticalCandidates(runtime, tile).Candidates;
        if (missing) Assert.Empty(candidates);
        else Assert.Equal('︑', Assert.Single(candidates).Layout.Glyphs[1].CodePoint);
    }

    [Theory]
    [InlineData("top-left", 0, 0)]
    [InlineData("top", 0.5, 0)]
    [InlineData("top-right", 1, 0)]
    [InlineData("left", 0, 0.5)]
    [InlineData("center", 0.5, 0.5)]
    [InlineData("right", 1, 0.5)]
    [InlineData("bottom-left", 0, 1)]
    [InlineData("bottom", 0.5, 1)]
    [InlineData("bottom-right", 1, 1)]
    public async Task VerticalPointAnchorRotatesTheNonSquareEnvelopeWithoutChangingTheAnchor(string anchor, double ax, double ay)
    {
        const string text = "日本語\n字";
        var style = StyleJson(text, "", VerticalPointLayout + $",\"text-anchor\":\"{anchor}\"", textMaxWidthJson: "10");
        await using var runtime = CreateRuntimeFromStyle(style, VerticalGlyph);
        using var tile = Prepare(runtime, text);
        var point = Assert.Single(BuildVerticalCandidates(runtime, tile).Candidates);
        var origin = point.Candidate.ScreenAnchor;
        var bounds = point.Candidate.CollisionBounds;
        Assert.Equal(-(1 - ay) * 48, bounds.Left - origin.X, 8);
        Assert.Equal(ay * 48, bounds.Right - origin.X, 8);
        Assert.Equal(-ax * 72, bounds.Top - origin.Y, 8);
        Assert.Equal((1 - ax) * 72, bounds.Bottom - origin.Y, 8);
        Assert.Equal([72.0, 24.0], point.Layout.LineWidths);
        Assert.Equal(24, point.Layout.CurvedGlyphs![0].BaselineX - point.Layout.CurvedGlyphs[3].BaselineX, 8);
        Assert.Equal(point.Layout.CurvedGlyphs[0].BaselineY, point.Layout.CurvedGlyphs[3].BaselineY, 8);
    }

    [Fact]
    public async Task VerticalPointCollisionUsesOnlyTheVerticalCandidate()
    {
        const string text = "日本語";
        var style = StyleJson(text, "", VerticalPointLayout + """, "text-anchor":"top-left","symbol-sort-key":1""", textMaxWidthJson: "10");
        await using var runtime = CreateRuntimeFromStyle(style, VerticalGlyph);
        using var tile = Prepare(runtime, text);
        var candidates = BuildVerticalCandidates(runtime, tile).Candidates.Select(item => item.Candidate).ToArray();
        Assert.NotEmpty(candidates);
        var candidate = candidates[0];
        var anchor = candidate.ScreenAnchor;
        FrameLabelCandidate Block(double x, double y) => candidate with
        {
            GroupId = "blocker",
            SortKey = 0,
            StableGroupOrderKey = candidate.StableGroupOrderKey with { FeatureStableOrdinal = 1 },
            CollisionBounds = new CollisionBounds(anchor.X + x, anchor.Y + y, anchor.X + x + 6, anchor.Y + y + 6),
        };
        var beside = LabelCandidateResolver.Resolve([Block(10, 10), .. candidates], new LabelCollisionIndex());
        Assert.Equal(2, beside.Count);
        var below = LabelCandidateResolver.Resolve([Block(-12, 40), .. candidates], new LabelCollisionIndex());
        Assert.Equal("blocker", Assert.Single(below).Candidate.GroupId);
    }

    private static GlyphRecord VerticalGlyph(int codePoint) => new(
        (uint)codePoint, new byte[96], 8, 12, 8, 12, 3, -2,
        (uint)(codePoint is 'A' or 'B' or '9' or '\u00A0' ? 8 : 24));

    private static PointLabelFrameResult BuildVerticalCandidates(
        SymbolPreparationRuntime runtime, PreparedSymbolTileData tile) =>
        new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(tile, new TilePlacement(tile.Tile, 0))],
            Viewport(0, new WorldXY(0, 0)));
}
