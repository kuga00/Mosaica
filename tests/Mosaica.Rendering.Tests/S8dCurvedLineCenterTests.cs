using Mosaica.Rendering;
using Mosaica.Core;

namespace Mosaica.Rendering.Tests;

public sealed class S8dCurvedLineCenterTests
{
    [Fact]
    public void ExplicitLineRowsResetTangentAndRotateRowDisplacement()
    {
        var path = Part((0, 0), (50, 0), (50, 50));
        var a = new PositionedGlyph(65, Glyph(), -5, -12, 0);
        var b = new PositionedGlyph(66, Glyph(), 5, 12, 1);
        Assert.True(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            [a, b], path, 50, new(50, 0), 24, 0, 30, false, 2, out var placed, out _));
        Assert.Equal(-12, placed![0].BaselineY, 6);
        Assert.Equal(-12, placed[1].BaselineX, 6);
        Assert.Equal(90, placed[1].RotationDegreesScreen, 6);
        Assert.False(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            [a, new PositionedGlyph(66, Glyph(), 5, 12, 0)], path, 50, new(50, 0), 24, 0, 30, false, 2, out _, out _));
    }
    [Fact]
    public void A2_FinalizedBaselinesMapAlongAndNormalExactlyOnce()
    {
        var path = Part((0, 0), (100, 0));
        var glyph = new PositionedGlyph(65, Glyph(), 10, 5, 0);

        var success = PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            [glyph], path, 50, new ScreenPoint(50, 0), 24, 0, 45, false, 0,
            out var layouts, out var footprint);

        Assert.True(success);
        var mapped = Assert.Single(layouts!);
        Assert.Same(glyph, mapped.Glyph);
        Assert.Equal(10, mapped.BaselineX, 8);
        Assert.Equal(5, mapped.BaselineY, 8);
        Assert.Equal(0, mapped.RotationDegreesScreen, 8);
        Assert.Single(footprint!.Components);
    }

    [Fact]
    public void A2_TextRotateRotatesFinalBaselineBeforeCurveMapping()
    {
        var glyph = new PositionedGlyph(65, Glyph(), 10, 5, 0);
        Assert.True(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            [glyph], Part((0, 0), (100, 0)), 50, new ScreenPoint(50, 0), 24, 90, 45, false, 0,
            out var layouts, out _));
        var mapped = Assert.Single(layouts!);
        Assert.Equal(-5, mapped.BaselineX, 8);
        Assert.Equal(10, mapped.BaselineY, 8);
        Assert.Equal(90, mapped.RotationDegreesScreen, 8);
    }

    [Fact]
    public void A2_CurvedGlyphsUseEachLocalTangentAndBothFinalBaselineAxes()
    {
        var glyphs = new[]
        {
            new PositionedGlyph(65, Glyph(), -10, 3, 0),
            new PositionedGlyph(66, Glyph(), 10, -4, 0),
        };
        var path = Part((0, 0), (50, 0), (50, 50));

        Assert.True(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            glyphs, path, 50, new ScreenPoint(50, 0), 24, 0, 90, false, 0,
            out var layouts, out _));

        Assert.Equal(2, layouts!.Count);
        Assert.Equal(-10, layouts[0].BaselineX, 8);
        Assert.Equal(3, layouts[0].BaselineY, 8);
        Assert.Equal(4, layouts[1].BaselineX, 8);
        Assert.Equal(10, layouts[1].BaselineY, 8);
        Assert.Equal(0, layouts[0].RotationDegreesScreen, 8);
        Assert.Equal(90, layouts[1].RotationDegreesScreen, 8);
    }

    [Fact]
    public void A2_MaxAngleExactBoundaryPassesAndSmallerValueFails()
    {
        var path = Part((0, 0), (50, 0), (50, 50));
        var glyphs = new[]
        {
            new PositionedGlyph(65, Glyph(), -5, 0, 0),
            new PositionedGlyph(66, Glyph(), 5, 0, 0),
        };
        Assert.True(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            glyphs, path, 50, new ScreenPoint(50, 0), 24, 0, 90, false, 0, out _, out _));
        Assert.False(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            glyphs, path, 50, new ScreenPoint(50, 0), 24, 0, 89.999, false, 0, out _, out _));
        Assert.True(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            [glyphs[0]], path, 50, new ScreenPoint(50, 0), 24, 0, -0.001, false, 0, out _, out _));
        Assert.False(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            glyphs, path, 50, new ScreenPoint(50, 0), 24, 0, -0.001, false, 0, out _, out _));
    }

    [Fact]
    public void A3_KeepUprightReversesDownstreamDirectionWithoutReorderingGlyphs()
    {
        var glyphs = new[]
        {
            new PositionedGlyph(65, Glyph(), -5, 0, 0),
            new PositionedGlyph(66, Glyph(), 5, 0, 0),
        };
        var path = Part((100, 0), (0, 0));
        Assert.True(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            glyphs, path, 50, new ScreenPoint(50, 0), 24, 0, 45, true, 0,
            out var layouts, out _));
        Assert.Equal(65, layouts![0].Glyph.CodePoint);
        Assert.Equal(66, layouts[1].Glyph.CodePoint);
        Assert.True(layouts[0].BaselineX < layouts[1].BaselineX);
        Assert.Equal(360, layouts[0].RotationDegreesScreen, 8);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(0, 180, 180)]
    [InlineData(-90, 0, -90)]
    [InlineData(-90, 120, 30)]
    [InlineData(90, 0, 270)]
    [InlineData(90, -180, 90)]
    [InlineData(180, 0, 360)]
    [InlineData(180, -120, 240)]
    public void A3_TextKeepUprightUsesOnlyAnchorTangentNotTextRotate(
        double tangent,
        double textRotate,
        double expectedRotation)
    {
        var radians = tangent * Math.PI / 180.0;
        var path = Part((0, 0), (Math.Cos(radians) * 100, Math.Sin(radians) * 100));
        var glyph = new PositionedGlyph(65, Glyph(), 0, 0, 0);

        Assert.True(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            [glyph], path, 50, path.Sample(50).Position, 24,
            textRotate, 45, true, 0, out var layouts, out _));
        Assert.Equal(expectedRotation, Assert.Single(layouts!).RotationDegreesScreen, 8);
    }

    [Fact]
    public void A6_ComponentNarrowPhaseAcceptsUnionGapAndRejectsGlyphOverlap()
    {
        var curved = new CollisionFootprint([
            new CollisionBounds(0, 0, 10, 10),
            new CollisionBounds(30, 0, 40, 10),
        ]);
        var gap = new CollisionFootprint([new CollisionBounds(15, 0, 25, 10)]);
        var overlap = new CollisionFootprint([new CollisionBounds(5, 0, 6, 10)]);
        var secondOverlap = new CollisionFootprint([new CollisionBounds(35, 0, 36, 10)]);
        Assert.False(curved.Intersects(gap));
        Assert.True(curved.Intersects(overlap));
        Assert.True(curved.Intersects(secondOverlap));

        var index = new LabelCollisionIndex([new CollisionBounds(15, 0, 25, 10)]);
        Assert.True(index.IsPlaceable(curved));

        var translated = curved.Translate(100, 20);
        Assert.Equal(new CollisionBounds(100, 20, 140, 30), translated.UnionBounds);
        Assert.Equal(new CollisionBounds(100, 20, 110, 30), translated.Components[0]);
        Assert.Equal(new CollisionBounds(130, 20, 140, 30), translated.Components[1]);

        var candidate = new FrameLabelCandidate(
            "g", 0, LabelRole.Text, new WorldXY(0, 0), new ScreenPoint(0, 0),
            curved.UnionBounds, null, 0,
            new StableGroupOrderKey("s", "l", new TilePlacement(new TileId(0, 0, 0), 0), 0, 0),
            CollisionFootprint: curved);
        var phaseMoved = PointLabelCandidatePlanner.TranslateResolvedFootprint(candidate, 100, 20);
        Assert.Equal(translated.UnionBounds, phaseMoved!.UnionBounds);
        Assert.Equal(translated.Components, phaseMoved.Components);

        var source = new[] { new CollisionBounds(1, 2, 3, 4) };
        var immutable = new CollisionFootprint(source);
        source[0] = new CollisionBounds(100, 100, 200, 200);
        Assert.Equal(new CollisionBounds(1, 2, 3, 4), immutable.UnionBounds);
        Assert.Single(CollisionFootprint.Rigid(immutable.UnionBounds).Components);

        var glyph = new PositionedGlyph(65, Glyph(), 0, 0, 0);
        Assert.True(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            [glyph], Part((0, 0), (100, 0)), 50, new ScreenPoint(50, 0), 24, 0, 45, false, 0,
            out _, out var noPadding));
        Assert.True(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            [glyph], Part((0, 0), (100, 0)), 50, new ScreenPoint(50, 0), 24, 0, 45, false, 2,
            out _, out var padded));
        Assert.Equal(noPadding!.Components[0].Left - 2, padded!.Components[0].Left, 8);
        Assert.Equal(noPadding.Components[0].Right + 2, padded.Components[0].Right, 8);
    }

    [Fact]
    public void A6_PaddingExpandsOnlyLogicalOuterAlongEdgesAndEveryNormalEdge()
    {
        var glyphs = new[]
        {
            new PositionedGlyph(65, Glyph(), -10, 0, 0),
            new PositionedGlyph(66, Glyph(), 0, 0, 0),
            new PositionedGlyph(67, Glyph(), 10, 0, 0),
        };

        Assert.True(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            glyphs, Part((0, 0), (100, 0)), 50, new ScreenPoint(50, 0),
            24, 0, 45, false, 2, out _, out var straight));
        Assert.Equal(new CollisionBounds(38, -6, 44, 2), straight!.Components[0]);
        Assert.Equal(new CollisionBounds(50, -6, 54, 2), straight.Components[1]);
        Assert.Equal(new CollisionBounds(60, -6, 66, 2), straight.Components[2]);
        Assert.Equal(6, straight.Components[1].Left - straight.Components[0].Right, 8);
        Assert.Equal(6, straight.Components[2].Left - straight.Components[1].Right, 8);

        Assert.True(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            glyphs, Part((100, 0), (0, 0)), 50, new ScreenPoint(50, 0),
            24, 0, 45, true, 2, out _, out var reversed));
        AssertBoundsEqual(straight.Components, reversed!.Components);

        Assert.True(PointLabelCandidatePlanner.TryBuildCurvedGlyphs(
            glyphs, Part((0, 0), (100, 0)), 50, new ScreenPoint(50, 0),
            24, 90, 45, false, 2, out _, out var rotated));
        AssertBoundsEqual(
            [
                new CollisionBounds(48, -12, 56, -6),
                new CollisionBounds(48, 0, 56, 4),
                new CollisionBounds(48, 10, 56, 16),
            ],
            rotated!.Components);
        Assert.Equal(6, rotated.Components[1].Top - rotated.Components[0].Bottom, 8);
        Assert.Equal(6, rotated.Components[2].Top - rotated.Components[1].Bottom, 8);

        static void AssertBoundsEqual(
            IReadOnlyList<CollisionBounds> expected,
            IReadOnlyList<CollisionBounds> actual)
        {
            Assert.Equal(expected.Count, actual.Count);
            for (var index = 0; index < expected.Count; index++)
            {
                Assert.Equal(expected[index].Left, actual[index].Left, 8);
                Assert.Equal(expected[index].Top, actual[index].Top, 8);
                Assert.Equal(expected[index].Right, actual[index].Right, 8);
                Assert.Equal(expected[index].Bottom, actual[index].Bottom, 8);
            }
        }
    }

    [Theory]
    [InlineData(0, -10, -5)]
    [InlineData(1, -10, 0)]
    [InlineData(2, -10, -10)]
    [InlineData(3, 0, -5)]
    [InlineData(4, -20, -5)]
    [InlineData(5, 0, 0)]
    [InlineData(6, -20, 0)]
    [InlineData(7, 0, -10)]
    [InlineData(8, -20, -10)]
    public void A8_IconAnchorNineValuesAndSizeScaledOffsetShareOneLocalBox(
        int anchor,
        double expectedLeft,
        double expectedTop)
    {
        var box = PointLabelCandidatePlanner.ComputeIconLocalBox(anchor, [3, -4], 2, 20, 10);
        Assert.Equal(expectedLeft + 6, box.Left, 8);
        Assert.Equal(expectedTop - 8, box.Top, 8);
        Assert.Equal(box.Left + 20, box.Right, 8);
        Assert.Equal(box.Top + 10, box.Bottom, 8);
    }

    [Fact]
    public void A5_LineCenterPlanUsesEveryNonDegenerateSourcePartOrdinal()
    {
        var path = new LineLabelScreenPath([
            Part(2, (0, 0), (10, 0)),
            Part(7, (0, 0), (0, 20)),
        ]);
        var method = typeof(PointLabelCandidatePlanner).GetMethod(
            "BuildLineCenterPlan",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var plan = Assert.IsType<LineRepeatFramePlan>(method.Invoke(null, [path]));
        Assert.Equal(new[] { 2, 7 }, plan.Instances.Select(value => value.SourcePartOrdinal));
        Assert.Equal(new[] { 2, 7 }, plan.Instances.Select(value => value.RepeatOrdinal));
        Assert.All(plan.Instances, value => Assert.Equal(0, value.CenterOutOrdinal));
        Assert.Equal(new[] { 5d, 10d }, plan.Instances.Select(value => value.DistanceLogical));
        Assert.Equal(new[] { new ScreenPoint(5, 0), new ScreenPoint(0, 10) },
            plan.Instances.Select(value => value.ScreenAnchor));
    }

    [Fact]
    public void A4_A5_LineAndLineCenterStableContentNeverJoin()
    {
        var feature = LineRepeatFeatureDiscriminator.FromFeatureId(7);
        var constructor = typeof(LineRepeatStableContentKey).GetConstructors(
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single(candidate => candidate.GetParameters().Length == 11);
        LineRepeatStableContentKey Create(int placement) =>
            (LineRepeatStableContentKey)constructor.Invoke([
                "source", "roads", "labels", 3, LineSymbolRoleSet.Text,
                "Main", new[] { "Font" }, "", feature,
                Enum.ToObject(constructor.GetParameters()[9].ParameterType, placement),
                placement == 2 ? 0 : null]);
        var line = Create(1);
        var center = Create(2);

        Assert.NotEqual(line, center);
        Assert.NotEqual(0, line.CompareTo(center));
    }

    [Fact]
    public void A4_A5_LineCenterSourcePartOrdinalPartitionsRegistryAndPersistsPerRing()
    {
        using var registry = new LineRepeatPhaseRegistry(1);
        var first = Resolve(1, 20, 20.0);
        Assert.Equal(2, first.Descriptors.Count);
        Assert.Equal(0, first.DuplicateCount);
        var firstIdentity = first.Descriptors.ToDictionary(
            item => item.Descriptor.SourcePartOrdinal,
            item => item.DisplayIdentity);
        first.Dispose();

        var next = Resolve(2, 20, 20.5);
        Assert.Equal(2, next.Descriptors.Count);
        Assert.Equal(0, next.DuplicateCount);
        Assert.Equal(firstIdentity[0], next.Descriptors.Single(
            item => item.Descriptor.SourcePartOrdinal == 0).DisplayIdentity);
        Assert.Equal(firstIdentity[1], next.Descriptors.Single(
            item => item.Descriptor.SourcePartOrdinal == 1).DisplayIdentity);
        next.Dispose();

        LineRepeatPhaseResolveResult Resolve(long revision, int firstX, double secondX)
        {
            var descriptors = new[]
            {
                Descriptor(0, firstX),
                Descriptor(1, secondX),
            };
            return registry.Resolve(
                new LineRepeatPhaseFrameKey(
                    1, revision, revision, 1, (ulong)revision,
                    LineRepeatPhaseInputState.Committed, (ulong)revision),
                descriptors);
        }

        static LineRepeatPhaseDescriptor Descriptor(int sourcePartOrdinal, double anchorX)
        {
            var placement = new TilePlacement(new TileId(1, 0, 0), 0);
            var constructor = typeof(LineRepeatStableContentKey).GetConstructors(
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Single(candidate => candidate.GetParameters().Length == 11);
            var stable = (LineRepeatStableContentKey)constructor.Invoke([
                "source", "rings", "polygon-label", 2, LineSymbolRoleSet.Text,
                "Park", new[] { "Font" }, string.Empty,
                LineRepeatFeatureDiscriminator.FromFeatureId(7),
                Enum.ToObject(constructor.GetParameters()[9].ParameterType, 2),
                sourcePartOrdinal]);
            var identity = new PreparedLabelIdentity(
                "source", placement.Tile, new TileContentRevision(1), 1,
                "polygon-label", 2, "rings", 7, 0);
            var support = new LineSupportFingerprint(
                new WorldXY(anchorX, 10), new WorldXY(anchorX - 1, 10), new WorldXY(anchorX + 1, 10),
                new ScreenPoint(anchorX, 10), new ScreenPoint(anchorX - 1, 10), new ScreenPoint(anchorX + 1, 10),
                0, 0);
            return new LineRepeatPhaseDescriptor(
                sourcePartOrdinal,
                identity,
                placement,
                MapPresentationOrigin.Target,
                stable,
                new LineRepeatPresentationKey(24, 0, 0, 0, 0, 0, 0, false, false, false, null, 100),
                support,
                10,
                sourcePartOrdinal,
                sourcePartOrdinal,
                new StableGroupOrderKey("source", "polygon-label", placement, 7, sourcePartOrdinal));
        }
    }

    [Fact]
    public void A5_PolygonRingsRemainLineCenterEligibleInSourceOrder()
    {
        var outer = new[]
        {
            new TileLocalPoint(0, 0), new TileLocalPoint(10, 0),
            new TileLocalPoint(10, 10), new TileLocalPoint(0, 0),
        };
        var inner = new[]
        {
            new TileLocalPoint(2, 2), new TileLocalPoint(4, 2),
            new TileLocalPoint(4, 4), new TileLocalPoint(2, 2),
        };
        var geometry = PreparedLabelGeometry.Polygon([outer, inner], 4096);

        Assert.True(geometry.IsPolygon);
        Assert.True(geometry.IsLine);
        Assert.Equal(2, geometry.LineParts.Count);
        Assert.Equal(outer, geometry.LineParts[0]);
        Assert.Equal(inner, geometry.LineParts[1]);
    }

    private static GlyphRecord Glyph() =>
        new(65, new byte[16], 4, 4, 4, 4, 0, 4, 4);

    private static LineLabelScreenPart Part(params (double X, double Y)[] points) => Part(0, points);

    private static LineLabelScreenPart Part(int ordinal, params (double X, double Y)[] points)
    {
        var screen = points.Select(value => new ScreenPoint(value.X, value.Y)).ToArray();
        var segments = new List<LineLabelScreenSegment>();
        var cumulative = new List<double>();
        var distance = 0d;
        for (var index = 1; index < screen.Length; index++)
        {
            var dx = screen[index].X - screen[index - 1].X;
            var dy = screen[index].Y - screen[index - 1].Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            segments.Add(new LineLabelScreenSegment(screen[index - 1], screen[index], index - 1, distance, length));
            distance += length;
            cumulative.Add(distance);
        }
        return LineLabelScreenPart.Create(ordinal, screen, segments, cumulative, distance);
    }
}
