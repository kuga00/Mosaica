using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Rendering.Tests;

public sealed partial class PointLabelCandidateTests
{
    [Theory]
    [InlineData("-0.5", 4, 4, 24)]
    [InlineData("-0.125", 1.5, 6.5, 42)]
    public async Task PointWordKeepsItsAdvanceWhenTheMiddleCellOverlaps(
        string spacing, double left, double right, double width)
    {
        const string text = "ABC";
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson(text, "", $"\"text-letter-spacing\":{spacing}", textMaxWidthJson: "0.875"),
            cp => new GlyphRecord((uint)cp, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10,
                cp == 'B' ? 8u : 20u));
        using var tile = Prepare(runtime, text);
        var layout = Assert.Single(BuildVerticalCandidates(runtime, tile).Candidates).Layout;
        Assert.Equal(width, Assert.Single(layout.LineWidths));
        Assert.Equal(3, layout.Glyphs.Count);
        Assert.All(layout.Glyphs, g => Assert.True(g.LogicalCell.Right >= g.LogicalCell.Left));
        Assert.Equal(left, layout.Glyphs[1].LogicalCell.Left);
        Assert.Equal(right, layout.Glyphs[1].LogicalCell.Right);
        Assert.Equal(width - 20, layout.Glyphs[2].BaselineX - layout.Glyphs[0].BaselineX, 8);
    }

    [Theory]
    [InlineData('漢', "-0.01", "4", 32)]
    [InlineData('漢', "-0.01", "200", 0)]
    [InlineData(' ', "0", "4", 4)]
    public async Task PointBreaksBoundComparisonsForForwardAndRepeatedPositions(
        char repeated, string spacing, string width, int comparisonsPerCharacter)
    {
        const int length = 512;
        var text = "A" + new string(repeated, length) + "B";
        await using var runtime = CreateRuntimeFromStyle(StyleJson(text, "",
            $"\"text-letter-spacing\":{spacing}", textMaxWidthJson: width));
        using var tile = Prepare(runtime, text);
        int comparisons = 0;
        var planner = new PointLabelCandidatePlanner(runtime, new PointLabelCandidatePlannerTestHooks
        {
            PointBreakCompared = () => comparisons++
        });
        var point = Assert.Single(planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(tile, new TilePlacement(tile.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.InRange(comparisons, comparisonsPerCharacter == 0 ? 0 : 1, length * comparisonsPerCharacter);
        Assert.Equal(text.Length, point.Layout.Glyphs.Count);
    }

    [Fact]
    public async Task PointBreaksKeepEarlierStartsWhenAdvancesGoBackwards()
    {
        // Advances -4,-4,8,8; target 4. Stopping at the backwards step would
        // incorrectly put the last glyph on a separate line. Vertical layout
        // uses these advances for wrapping, then positive upright cells for ink.
        const string text = "日日月月";
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson(text, "", VerticalPointLayout + ",\"text-letter-spacing\":-0.5", textMaxWidthJson: "0.25"),
            cp => new GlyphRecord((uint)cp, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10,
                cp == '日' ? 8u : 20u));
        using var tile = Prepare(runtime, text);
        var point = Assert.Single(BuildVerticalCandidates(runtime, tile).Candidates);
        Assert.Single(point.Layout.LineWidths);
        Assert.Equal(4, point.Layout.Glyphs.Count);
    }

    // MapLibre GL JS 37542913cb83e031a6a0273dc913b92037b5d7b3,
    // src/symbol/tagged_string.ts (determineLineBreaks and trim). Expected
    // boundaries calculated with 8-unit scalar advances, 24 units/em, no CR/LF glyph.
    [Theory]
    [InlineData("Philippine Sea", "2.7", "Philippine|Sea")]
    [InlineData("Turkmenistan", "3.7", "Turkmenistan")]
    [InlineData("Chidorigafuchi Moat", "2.4", "Chidorigafuchi|Moat")]
    [InlineData("abc(def)", "1.5", "abc|(def)")]
    [InlineData("abc(", "0", "abc(")]
    [InlineData("漢あカ字", "0", "漢|あ|カ|字")]
    [InlineData("𠮷野", "0", "𠮷|野")]
    [InlineData("日\u3099本", "0", "日\u3099|本")]
    [InlineData("A-\u0301B", "0", "A-\u0301|B")]
    [InlineData("A\u00A0B", "0", "A\u00A0B")]
    [InlineData("  A\u3000\r\n\u00A0B\rC  ", "10", "A|B|C")]
    [InlineData("\u3000A B\u00A0", "10", "A B")]
    // Target 36; at non-space positions 24, 40, 56 the best split is
    // 24 + 32, not the greedy 40 + 16.
    [InlineData("AAA BB CC", "2", "AAA|BB CC")]
    public async Task PointBreaksRespectClustersAndWordBoundaries(string text, string width, string expected)
    {
        await using var runtime = CreateRuntimeFromStyle(
            StyleJson(text, "", "\"text-padding\":0", textMaxWidthJson: width),
            cp => cp is '\r' or '\n' ? null : new GlyphRecord((uint)cp, ReadOnlyMemory<byte>.Empty,
                8, 12, 8, 12, 0, 10, 8));
        using var tile = Prepare(runtime, text);
        var prepared = Assert.Single(tile.Labels).Text!;
        Assert.DoesNotContain(13, prepared.CodePoints);
        var point = Assert.Single(BuildVerticalCandidates(runtime, tile).Candidates);
        var layout = point.Layout;
        var rows = Enumerable.Range(0, layout.LineWidths.Count)
            .Select(i => string.Concat(layout.Glyphs.Where(g => g.LineIndex == i)
                .Select(g => char.ConvertFromUtf32(g.CodePoint))));
        Assert.Equal(expected, string.Join("|", rows));
        Assert.Equal(layout.LineWidths.Count * 24,
            point.Candidate.CollisionBounds.Bottom - point.Candidate.CollisionBounds.Top, 8);
    }

    [Theory]
    [InlineData(' ')]
    [InlineData('&')]
    [InlineData(')')]
    [InlineData('+')]
    [InlineData('-')]
    [InlineData('/')]
    [InlineData('\u00AD')]
    [InlineData('\u00B7')]
    [InlineData('\u200B')]
    [InlineData('\u2010')]
    [InlineData('\u2013')]
    [InlineData('\u2027')]
    public async Task PointBreaksAfterSeparator(char separator)
    {
        var text = $"AB{separator}CD";
        await using var runtime = CreateRuntimeFromStyle(StyleJson(text, "", textMaxWidthJson: "1"));
        using var tile = Prepare(runtime, text);
        var layout = Assert.Single(BuildVerticalCandidates(runtime, tile).Candidates).Layout;
        Assert.Equal([separator == ' ' ? 16.0 : 24.0, 16.0], layout.LineWidths);
    }
}
