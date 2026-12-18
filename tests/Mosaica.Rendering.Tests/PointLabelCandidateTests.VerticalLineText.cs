using System.Text;
using Google.Protobuf;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed partial class PointLabelCandidateTests
{
    [Theory]
    [InlineData("山JR谷", "山JR谷", "1111")]
    [InlineData("山A1谷", "山A1谷", "1111")]
    [InlineData("山ABCD谷", "山ABCD谷", "100001")]
    [InlineData("山Ab谷", "山Ab谷", "1001")]
    [InlineData("12号", "12号", "111")]
    [InlineData("山1-2谷", "山1-2谷", "11011")]
    [InlineData("山1.Ab谷", "山1.Ab谷", "100001")]
    [InlineData("山　谷", "山　谷", "101")]
    [InlineData("山ー・谷", "山ー・谷", "1011")]
    public void VerticalLineClassifiesRunsAndOnlyReplacesSurroundedPunctuation(string text, string expected, string upright)
    {
        var result = VerticalLineText.Analyze(text.EnumerateRunes().Select(rune => rune.Value).ToArray());
        Assert.Equal(expected.Select(c => (int)c), result.Select(c => c.CodePoint));
        Assert.Equal(upright.Select(c => c == '1'), result.Select(c => c.Upright));
    }

    [Fact]
    public async Task VerticalLineCenteringUsesActualLastAdvanceButRepeatAnchorsUseFullVerticalWidth()
    {
        var shape = MakeVerticalShape("山1");
        Assert.Equal(48, shape.AnchorWidth);
        Assert.Equal([-12d, 12d], shape.Glyphs.Select(glyph => glyph.Center).ToArray());
        var mixed = MakeVerticalShape("山Ab", letterGap: 2);
        Assert.Equal(56, mixed.AnchorWidth);
        Assert.Equal(26, mixed.Glyphs[1].Center - mixed.Glyphs[0].Center);
        Assert.Equal(16, mixed.Glyphs[2].Center - mixed.Glyphs[1].Center);

        TileLocalPoint[] line = [new(1024, 2048), new(3904, 2048)];
        var eligible = await ReadVerticalLine("山1", line, placement: "line");
        var horizontal = await ReadVerticalLine("山1", line, placement: "line", extra: """ "text-keep-upright":false """);
        Assert.Equal(200, eligible.Candidates[0].Candidate.ScreenAnchor.X, 8); // 128 + (48/2 + 48)
        Assert.Equal(190, horizontal.Candidates[0].Candidate.ScreenAnchor.X, 8); // 128 + (28/2 + 48)
    }

    [Theory]
    [InlineData(20, 21, true)]
    [InlineData(21, 20, false)]
    [InlineData(20, 20, false)]
    public void VerticalLineDirectionUsesStrictScreenSlope(double dx, double dy, bool expected)
    {
        var part = VerticalScreenPart(new(0, 0), new(dx * 4, dy * 4));
        Assert.True(VerticalLineText.TryGetHorizontalDirection(HorizontalGlyphs(14, 14), part,
            part.TotalLengthLogical / 2, 1, out var steep));
        Assert.Equal(expected, steep);
    }

    [Fact]
    public void VerticalLineDirectionUsesUnflippedGlyphCentersRatherThanTheAnchorTangentOrPen()
    {
        var centerNotPen = VerticalScreenPart(new(0, 0), new(37, 0), new(37, 43));
        Assert.True(VerticalLineText.TryGetHorizontalDirection(HorizontalGlyphs(14, 14, 14),
            centerNotPen, 40, 1, out var steep));
        Assert.True(steep); // Centers straddle 11 horizontal + 17 vertical; pens straddle 18 + 10.

        var unflipped = VerticalScreenPart(new(40, 0), new(2, 0), new(0, 0), new(0, 40));
        Assert.True(VerticalLineText.TryGetHorizontalDirection(HorizontalGlyphs(4, 10, 26),
            unflipped, 39, 1, out steep));
        Assert.False(steep); // Centers -18 and +7: 19 horizontal, 6 vertical. Reflecting them gives 8 and 17.

        var horizontalTangent = VerticalScreenPart(new(0, -40), new(0, 0), new(4, 0), new(4, 40));
        Assert.Equal(0, horizontalTangent.Sample(42).TangentDegreesScreen);
        Assert.True(VerticalLineText.TryGetHorizontalDirection(HorizontalGlyphs(14, 14, 14),
            horizontalTangent, 42, 1, out steep));
        Assert.True(steep);
    }

    [Fact]
    public void VerticalLineGlyphsUseTheirOwnSegmentTangents()
    {
        var part = VerticalScreenPart(new(0, -40), new(0, 0), new(20, 40));
        Assert.True(VerticalLineText.TryPlace(MakeVerticalShape("山a"), part, 40, new(0, 0), 1, out var glyphs));
        Assert.Equal(0, glyphs![0].RotationDegreesScreen, 8);
        Assert.Equal(63.4349488229, glyphs[1].RotationDegreesScreen, 8);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerticalLineReversesGlyphOrderOnUpwardPathsAndRetainsTheHorizontalCollision(bool reverse)
    {
        TileLocalPoint[] points = [new(2048, 1024), new(2048, 3072)];
        if (reverse) Array.Reverse(points);
        var vertical = Assert.Single((await ReadVerticalLine("山谷", points)).Candidates);
        var horizontal = Assert.Single((await ReadVerticalLine("AB", points)).Candidates);
        var glyphs = vertical.Layout.CurvedGlyphs!;
        Assert.Equal("山谷", new string(glyphs.Select(g => (char)g.Glyph.CodePoint).ToArray()));
        Assert.True(glyphs[0].BaselineY < glyphs[1].BaselineY);
        Assert.All(glyphs, g => Assert.Equal(0, Math.IEEERemainder(g.RotationDegreesScreen, 360), 8));
        Assert.Equal(horizontal.Candidate.CollisionBounds, vertical.Candidate.CollisionBounds);
        Assert.Equal(horizontal.Candidate.CollisionFootprint!.Components, vertical.Candidate.CollisionFootprint!.Components);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerticalLineOneGlyphUsesTheNextVertexForBothDirectionAndReversal(bool reverse)
    {
        TileLocalPoint[] points = [new(2048, 1024), new(2048, 3072)];
        if (reverse) Array.Reverse(points);
        var item = Assert.Single((await ReadVerticalLine("山", points)).Candidates);
        var glyph = Assert.Single(item.Layout.CurvedGlyphs!);
        Assert.Equal(0, Math.IEEERemainder(glyph.RotationDegreesScreen, 360), 8);
    }

    [Fact]
    public async Task VerticalLineDoesNotFallBackWhenTheSelectedShapeCannotFit()
    {
        TileLocalPoint[] points = [new(2048, 1856), new(2048, 2240)];
        Assert.Empty((await ReadVerticalLine("山山山山", points, advance: 2)).Candidates);
        Assert.Single((await ReadVerticalLine("山山山山", points, advance: 2,
            extra: """ "text-keep-upright":false """)).Candidates);
    }

    [Theory]
    [InlineData("123")]
    [InlineData("ABC")]
    public async Task VerticalLineDoesNotChangeHorizontalCandidatesWithoutAnAlternative(string text)
    {
        TileLocalPoint[] points = [new(2048, 3072), new(2048, 1024)];
        var actual = Assert.Single((await ReadVerticalLine(text, points)).Candidates);
        var control = Assert.Single((await ReadVerticalLine(text, points, extra: """ "text-keep-upright":false """)).Candidates);
        Assert.Equal(control.Candidate.CollisionBounds, actual.Candidate.CollisionBounds);
        Assert.Equal(control.Layout.CurvedGlyphs!.Select(g => (g.BaselineX, g.BaselineY, g.RotationDegreesScreen)),
            actual.Layout.CurvedGlyphs!.Select(g => (g.BaselineX, g.BaselineY, g.RotationDegreesScreen)));
    }

    [Theory]
    [InlineData("山（谷", true, false)]
    [InlineData("山（︶谷", false, false)]
    [InlineData("山（︶谷", true, true)]
    public async Task VerticalLineUsesOnlyAlreadyRequestedGlyphRanges(string text, bool replacementInPbf, bool vertical)
    {
        var demands = new List<string>();
        var lookups = new List<int>();
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntimeFromStyle(VerticalLineStyle(text, "line-center", ""),
                cp => { lookups.Add(cp); return cp == '︵' && !replacementInPbf ? null : LineTestGlyph(cp); },
                ensure: (_, cp) => { demands.Add(GlyphAssetManager.GenerateRange(cp)); return GlyphEnsureResult.Accepted; }, sink: sink);
            using var tile = Prepare(runtime, text, geometry: new MvtLineGeometry([[new(2048, 1024), new(2048, 3072)]]));
            var viewport = Viewport(0, new WorldXY(0, 0));
            var frame = HostingFrameId.Create(9, 1, 1, viewport);
            using var presentation = collector.BeginPresentation(frame);
            var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(tile, new TilePlacement(tile.Tile, 0))], viewport, frame);
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            var glyphs = Assert.Single(result.Candidates).Layout.CurvedGlyphs!;
            Assert.Equal(vertical, glyphs.Any(g => g.Glyph.CodePoint == '︵'));
            Assert.Equal(text.Select(c => GlyphAssetManager.GenerateRange(c)).Distinct().Order(StringComparer.Ordinal), demands);
            Assert.Equal(text.Contains('︶'), lookups.Contains('︵'));
            var events = collector.GetSnapshot().SelectMany(item => item.Events);
            Assert.Equal(!vertical, events.Any(e => e.Reason == LabelDiagnosticReason.MissingVerticalLineGlyph));
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerticalLineReadsTheReplacementFromTheReadyPbfWithoutRequestingAnotherRange(bool replacement)
    {
        const string text = "山（︶谷";
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(VerticalLineStyle(text, "line-center", "")),
            new StyleBaseLocation("base"));
        var resolver = new VerticalLinePbfResolver(text, replacement);
        await using var runtime = new SymbolPreparationRuntime(context, resolver, GlyphBitmapLayout.Create(0, 0), static () => { });
        using var tile = Prepare(runtime, text, geometry: new MvtLineGeometry([[new(2048, 1024), new(2048, 3072)]]));
        _ = BuildVerticalCandidates(runtime, tile);
        await WaitUntilAsync(() => text.All(cp => runtime.TryGetGlyph(tile, ["A"], cp, out _)));
        var candidate = Assert.Single(BuildVerticalCandidates(runtime, tile).Candidates);
        Assert.Equal(replacement, candidate.Layout.CurvedGlyphs!.Any(g => g.Glyph.CodePoint == '︵'));
        Assert.Equal(text.Select(c => GlyphAssetManager.GenerateRange(c)).Distinct().Order(StringComparer.Ordinal),
            resolver.Requested.Order(StringComparer.Ordinal));
    }

    private sealed class VerticalLinePbfResolver(string text, bool replacement) : IStyleAssetResolver
    {
        internal System.Collections.Concurrent.ConcurrentQueue<string> Requested { get; } = new();

        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
        {
            Requested.Enqueue(request.Range);
            var codePoints = (replacement ? text + "︵" : text).Distinct()
                .Where(cp => GlyphAssetManager.GenerateRange(cp) == request.Range);
            var stack = Encode(stream =>
            {
                stream.WriteTag(1, WireFormat.WireType.LengthDelimited);
                stream.WriteString("A");
                stream.WriteTag(2, WireFormat.WireType.LengthDelimited);
                stream.WriteString(request.Range);
                foreach (var cp in codePoints)
                {
                    stream.WriteTag(3, WireFormat.WireType.LengthDelimited);
                    stream.WriteBytes(Encode(glyph =>
                    {
                        glyph.WriteTag(1, WireFormat.WireType.Varint);
                        glyph.WriteUInt32(cp);
                        glyph.WriteTag(2, WireFormat.WireType.LengthDelimited);
                        glyph.WriteBytes(ByteString.CopyFrom([255]));
                        glyph.WriteTag(3, WireFormat.WireType.Varint);
                        glyph.WriteUInt32(1);
                        glyph.WriteTag(4, WireFormat.WireType.Varint);
                        glyph.WriteUInt32(1);
                        glyph.WriteTag(7, WireFormat.WireType.Varint);
                        glyph.WriteUInt32(14);
                    }));
                }
            });
            var payload = Encode(stream =>
            {
                stream.WriteTag(1, WireFormat.WireType.LengthDelimited);
                stream.WriteBytes(stack);
            });
            return ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(payload.ToByteArray()));
        }

        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        private static ByteString Encode(Action<CodedOutputStream> write)
        {
            using var bytes = new MemoryStream();
            using var output = new CodedOutputStream(bytes, leaveOpen: true);
            write(output);
            output.Flush();
            return ByteString.CopyFrom(bytes.ToArray());
        }
    }

    private static VerticalLineText.Shape MakeVerticalShape(string text, double letterGap = 0)
    {
        var characters = VerticalLineText.Analyze(text.Select(c => (int)c).ToArray());
        return VerticalLineText.Build(characters, characters.Select(c => LineTestGlyph(c.CodePoint)).ToArray(), 1, letterGap)!;
    }

    private static PositionedGlyph[] HorizontalGlyphs(params uint[] advances)
    {
        var pen = -advances.Sum(n => (double)n) / 2;
        return advances.Select(n =>
        {
            var glyph = new PositionedGlyph('山', LineTestGlyph('山', n), pen, 0, 0);
            pen += n;
            return glyph;
        }).ToArray();
    }

    private static LineLabelScreenPart VerticalScreenPart(params ScreenPoint[] points)
    {
        var segments = new List<LineLabelScreenSegment>();
        var ends = new List<double>();
        var distance = 0d;
        for (var i = 1; i < points.Length; i++)
        {
            var dx = points[i].X - points[i - 1].X;
            var dy = points[i].Y - points[i - 1].Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            segments.Add(new LineLabelScreenSegment(points[i - 1], points[i], i - 1, distance, length));
            ends.Add(distance += length);
        }
        return LineLabelScreenPart.Create(0, points, segments, ends, distance);
    }

    private static string VerticalLineStyle(string text, string placement, string extra) => StyleJson(text, "",
        $"\"symbol-placement\":\"{placement}\",\"text-padding\":0" + (extra.Length > 0 ? "," + extra : ""));

    private static GlyphRecord LineTestGlyph(int cp, uint advance = 14) =>
        new((uint)cp, new byte[14 * 24], 14, 24, 8, 18, 1, -4, advance);

    private static async Task<PointLabelFrameResult> ReadVerticalLine(string text, TileLocalPoint[] line,
        uint advance = 14, string placement = "line-center", string extra = "")
    {
        await using var runtime = CreateRuntimeFromStyle(VerticalLineStyle(text, placement, extra), cp => LineTestGlyph(cp, advance));
        using var tile = Prepare(runtime, text, geometry: new MvtLineGeometry([line]));
        return BuildVerticalCandidates(runtime, tile);
    }
}
