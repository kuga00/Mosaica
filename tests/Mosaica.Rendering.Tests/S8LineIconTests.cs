using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

public sealed class S8LineIconTests
{
    [Theory]
    [InlineData(false, 1, 1)]
    [InlineData(false, 1.5, 1)]
    [InlineData(false, 2, 1)]
    [InlineData(false, 1.5, 2)]
    [InlineData(false, 2, 2)]
    [InlineData(true, 1, 1)]
    [InlineData(true, 1.5, 1)]
    [InlineData(true, 2, 1)]
    [InlineData(true, 1.5, 2)]
    [InlineData(true, 2, 2)]
    public async Task Style04_ActualRatioControlsPointAndLineSizeAndCollision(bool line, double dpi, int actual)
    {
        await using var runtime = Runtime("", "神社", iconSize: 1.25,
            extraLayout: "\"icon-padding\":0", placementJson: line ? "\"line\"" : "\"point\"",
            spriteLookup: (requested, name) => new SpriteImageSlice(name, requested, actual,
                64 * actual, 64 * actual, new byte[64 * actual * 64 * actual * 4], false));
        using var prepared = line ? Prepare(runtime, Horizontal()) : PreparePoint(runtime);
        var frame = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))], Viewport(0, dpi));
        Assert.NotEmpty(frame.IconCandidates);
        Assert.All(frame.IconCandidates, icon =>
        {
            Assert.Equal(SpriteAssetManager.SelectPixelRatio(dpi), icon.Layout.PixelRatio);
            Assert.Equal(actual, icon.Layout.Slice.PixelRatio);
            Assert.Equal(80, icon.Layout.WidthLogical, 8);
            Assert.Equal(80, icon.Layout.HeightLogical, 8);
            var bounds = icon.Candidate.CollisionBounds;
            Assert.Equal(80, bounds.Right - bounds.Left, 8);
            Assert.Equal(80, bounds.Bottom - bounds.Top, 8);
        });
    }

    [Theory]
    [InlineData(false, "map", -0.125, false)]
    [InlineData(false, "map", 0, true)]
    [InlineData(false, "map", 0.125, true)]
    [InlineData(false, "map", 7, true)]
    [InlineData(false, "viewport", -0.125, false)]
    [InlineData(false, "viewport", 0, true)]
    [InlineData(false, "viewport", 0.125, true)]
    [InlineData(false, "viewport", 7, true)]
    [InlineData(true, "map", -0.125, false)]
    [InlineData(true, "map", 0, true)]
    [InlineData(true, "map", 0.125, true)]
    [InlineData(true, "map", 7, true)]
    [InlineData(true, "viewport", -0.125, false)]
    [InlineData(true, "viewport", 0, true)]
    [InlineData(true, "viewport", 0.125, true)]
    [InlineData(true, "viewport", 7, true)]
    public async Task LineCenterFitExcludesPaddingButCollisionBoundsRetainIt(
        bool icon, string alignment, double extraLength, bool fits)
    {
        const double padding = 3;
        var width = icon ? 8 : 16; // The sprite is 8x4; two synthetic glyph advances are 8 each.
        var height = icon ? 4 : 24;
        var length = width + extraLength;
        await using var runtime = Runtime(
            text: icon ? "" : "AA", icon: icon ? "shield" : "", alignment: alignment,
            extraLayout: $"\"text-padding\":3,\"icon-padding\":3,\"text-rotation-alignment\":\"{alignment}\"",
            placementJson: "\"line-center\"");
        using var prepared = Prepare(runtime,
            Segment(2048 - length * 4, 2048, 2048 + length * 4, 2048));
        using var longPrepared = Prepare(runtime, Horizontal());
        var planner = new PointLabelCandidatePlanner(runtime);
        var viewport = Viewport(0, 1);
        var frame = planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))], viewport);
        if (!fits)
        {
            Assert.Empty(frame.Candidates);
            Assert.Empty(frame.IconCandidates);
            return;
        }

        var candidate = icon
            ? Assert.Single(frame.IconCandidates).Candidate
            : Assert.Single(frame.Candidates).Candidate;
        var baseline = planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(longPrepared, new TilePlacement(longPrepared.Tile, 0))], viewport);
        var baselineCandidate = icon
            ? Assert.Single(baseline.IconCandidates).Candidate
            : Assert.Single(baseline.Candidates).Candidate;
        Assert.Equal(baselineCandidate.ScreenAnchor, candidate.ScreenAnchor);
        Assert.Equal(baselineCandidate.CollisionBounds.Left, candidate.CollisionBounds.Left, 8);
        Assert.Equal(baselineCandidate.CollisionBounds.Top, candidate.CollisionBounds.Top, 8);
        Assert.Equal(baselineCandidate.CollisionBounds.Right, candidate.CollisionBounds.Right, 8);
        Assert.Equal(baselineCandidate.CollisionBounds.Bottom, candidate.CollisionBounds.Bottom, 8);
        var anchor = candidate.ScreenAnchor;
        var bounds = candidate.CollisionBounds;
        Assert.Equal(anchor.X - width / 2d - padding, bounds.Left, 8);
        Assert.Equal(anchor.X + width / 2d + padding, bounds.Right, 8);
        Assert.Equal(anchor.Y - height / 2d - padding, bounds.Top, 8);
        Assert.Equal(anchor.Y + height / 2d + padding, bounds.Bottom, 8);
    }

    [Fact]
    public async Task A1_A5_IconOnlyLineIsPreparedAndRepeatedWithoutBareDeferred()
    {
        await using var runtime = Runtime(text: "", icon: "oneway", iconRotate: 90);
        using var prepared = Prepare(runtime, Horizontal());

        var label = Assert.Single(prepared.Labels);
        Assert.True(label.Geometry.IsLine);
        Assert.Null(label.Text);
        Assert.True(label.IconRequested);
        Assert.Equal(LineSymbolRoleSet.Icon, label.RequestedRoleSet);
        Assert.Equal("oneway", label.Icon.Image);
        Assert.Empty(prepared.DeferredSymbols);
        Assert.Equal(0, prepared.RequestCount);

        var frame = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, 1));

        Assert.Empty(frame.Candidates);
        Assert.Equal(5, frame.IconCandidates.Count);
        Assert.All(frame.IconCandidates, icon =>
        {
            Assert.Equal(LineRepeatDisplayIdentityKind.FrameLocal,
                icon.Candidate.LineRepeatDisplayIdentity?.Kind);
            Assert.Equal(90, icon.Layout.RotationDegreesScreen, 6);
            Assert.Equal(SpritePixelRatio.OneX, icon.Layout.PixelRatio);
        });
    }

    [Fact]
    public async Task A2_A7_TextAndIconShareResolvedGroupIdentityAnchorAndOrder()
    {
        await using var runtime = Runtime(text: "A", icon: "shield");
        using var prepared = Prepare(runtime, Horizontal());
        Assert.Equal(LineSymbolRoleSet.Text | LineSymbolRoleSet.Icon,
            Assert.Single(prepared.Labels).RequestedRoleSet);
        var frame = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, 1));

        Assert.NotEmpty(frame.Candidates);
        var text = frame.Candidates.First();
        var icon = Assert.Single(frame.IconCandidates,
            candidate => candidate.Candidate.GroupId == text.Candidate.GroupId);
        Assert.Equal(text.Candidate.GroupId, icon.Layout.GroupId);
        Assert.Equal(text.Candidate.ScreenAnchor, icon.Candidate.ScreenAnchor);
        Assert.Equal(text.Candidate.AnchorWorld, icon.Candidate.AnchorWorld);
        Assert.Equal(text.Candidate.StableGroupOrderKey, icon.Candidate.StableGroupOrderKey);
        Assert.Equal(text.Candidate.LineRepeatDisplayIdentity, icon.Candidate.LineRepeatDisplayIdentity);
    }

    [Fact]
    public async Task A2_A6_CurvedFootprintUsesShapedLogicalCellsIncludingWhitespaceAndSpacing()
    {
        await using var runtime = Runtime(
            text: "A B",
            icon: "",
            extraLayout: "\"text-letter-spacing\":0.25,\"text-padding\":2",
            glyphLookup: codePoint => codePoint switch
            {
                65 => new GlyphRecord(65, new byte[20 * 8], 20, 8, 20, 8, -4, 7, 8),
                32 => new GlyphRecord(32, ReadOnlyMemory<byte>.Empty, 0, 0, 0, 0, 0, 0, 6),
                66 => new GlyphRecord(66, new byte[4 * 8], 4, 8, 4, 8, 0, 7, 10),
                _ => null,
            });
        using var prepared = Prepare(runtime, Horizontal());
        var frame = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, 1));

        var candidate = frame.Candidates.First();
        Assert.Equal(new[] { 65, 32, 66 }, candidate.Layout.Glyphs.Select(glyph => glyph.CodePoint));
        Assert.Equal(0u, candidate.Layout.Glyphs[1].Glyph.Width);
        Assert.Equal(6u, candidate.Layout.Glyphs[1].Glyph.Advance);
        var components = candidate.Candidate.CollisionFootprint!.Components;
        Assert.Equal(3, components.Count);
        Assert.Equal(13, components[0].Right - components[0].Left, 8);
        Assert.Equal(12, components[1].Right - components[1].Left, 8);
        Assert.Equal(15, components[2].Right - components[2].Left, 8);
        Assert.Equal(components[0].Right, components[1].Left, 8);
        Assert.Equal(components[1].Right, components[2].Left, 8);
        Assert.Equal(28, components[0].Bottom - components[0].Top, 8);
        Assert.Equal(28, components[1].Bottom - components[1].Top, 8);
        Assert.Equal(28, components[2].Bottom - components[2].Top, 8);
        Assert.True(candidate.Layout.Glyphs[0].Glyph.Width > candidate.Layout.Glyphs[0].Glyph.Advance);
        Assert.True(components[0].Right - components[0].Left < candidate.Layout.Glyphs[0].Glyph.Width + 4);
    }

    [Fact]
    public async Task A7_ClippedAdjacentTilesKeepDistinctTextIconGroups()
    {
        await using var runtime = Runtime("A", "shield");
        using var left = Prepare(runtime, new TileId(1, 0, 0), new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(3800, 2048), new TileLocalPoint(4300, 2048),
            },
        }));
        using var right = Prepare(runtime, new TileId(1, 1, 0), new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(-296, 2048), new TileLocalPoint(204, 2048),
            },
        }));
        var viewport = Viewport(1, 1);
        var hosting = HostingFrameId.Create(1, 1, 1, viewport);
        var planner = new PointLabelCandidatePlanner(runtime);
        var leftVisible = new VisiblePreparedSymbolTile(left, new TilePlacement(left.Tile, 0));
        var rightVisible = new VisiblePreparedSymbolTile(right, new TilePlacement(right.Tile, 0));
        var leftOnly = planner.PrepareFrame([leftVisible], viewport, hosting);
        var rightOnly = planner.PrepareFrame([rightVisible], viewport, hosting);
        var combined = planner.PrepareFrame([rightVisible, leftVisible], viewport, hosting);

        // Clipping removes the buffer alias. The left noncontinued segment
        // starts7600 with offset(8/2+48)*16=832 normalized units; its clipped
        // length592 cannot reach that offset, so middle retry296 is used.
        // The right continued start uses800 normalized units, beyond408.
        // Distinct surviving positions must not be merged by the seam registry.
        Assert.NotEmpty(leftOnly.Candidates);
        Assert.Equal(leftOnly.Candidates.Count + rightOnly.Candidates.Count, combined.Candidates.Count);
        Assert.Equal(combined.Candidates.Count, combined.IconCandidates.Count);
        Assert.Equal(
            combined.Candidates.Select(candidate => candidate.Candidate.GroupId).Order().ToArray(),
            combined.IconCandidates.Select(candidate => candidate.Candidate.GroupId).Order().ToArray());
    }

    [Theory]
    [InlineData("map", 37, 90, 53)]
    [InlineData("auto", 37, -90, -127)]
    [InlineData("viewport", 37, 90, 90)]
    public async Task A3_LineIconRotationUsesTangentForMapAutoButNotViewport(
        string alignment,
        double bearing,
        double rotate,
        double expected)
    {
        await using var runtime = Runtime("", "oneway", rotate, alignment);
        using var prepared = Prepare(runtime, Horizontal());
        var frame = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, 1, bearing));

        Assert.NotEmpty(frame.IconCandidates);
        var icon = frame.IconCandidates.First();
        Assert.Equal(expected, icon.Layout.RotationDegreesScreen, 6);
    }

    [Fact]
    public async Task A4_A8_DprChangesSliceAndLogicalSizeWithoutChangingContentIdentity()
    {
        await using var runtime = Runtime("", "oneway", iconSize: 2);
        using var prepared = Prepare(runtime, Horizontal());
        var planner = new PointLabelCandidatePlanner(runtime);
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };

        var one = planner.PrepareFrame(visible, Viewport(0, 1));
        var two = planner.PrepareFrame(visible, Viewport(0, 2));
        var oneIcon = one.IconCandidates.First();
        var twoIcon = two.IconCandidates.First();
        Assert.Equal(SpritePixelRatio.OneX, oneIcon.Layout.PixelRatio);
        Assert.Equal(SpritePixelRatio.TwoX, twoIcon.Layout.PixelRatio);
        Assert.Equal(oneIcon.Layout.WidthLogical, twoIcon.Layout.WidthLogical, 6);
        Assert.Equal(oneIcon.Layout.HeightLogical, twoIcon.Layout.HeightLogical, 6);
        Assert.Equal(oneIcon.Layout.Name, twoIcon.Layout.Name);
    }

    [Fact]
    public void A6_StableContentSeparatesRequestedRolesAndIconNameButNotDpr()
    {
        var feature = LineRepeatFeatureDiscriminator.FromFeatureId(1);
        var icon = new LineRepeatStableContentKey(
            "src", "roads", "line", 0, LineSymbolRoleSet.Icon,
            "", Array.Empty<string>(), "oneway", feature);
        var same = new LineRepeatStableContentKey(
            "src", "roads", "line", 0, LineSymbolRoleSet.Icon,
            "", Array.Empty<string>(), "oneway", feature);
        var otherName = new LineRepeatStableContentKey(
            "src", "roads", "line", 0, LineSymbolRoleSet.Icon,
            "", Array.Empty<string>(), "shield", feature);
        var both = new LineRepeatStableContentKey(
            "src", "roads", "line", 0, LineSymbolRoleSet.Text | LineSymbolRoleSet.Icon,
            "A", new[] { "A" }, "oneway", feature);

        Assert.Equal(icon, same);
        Assert.Equal(icon.GetHashCode(), same.GetHashCode());
        Assert.Equal(LineSymbolRoleSet.Icon, icon.RequestedRoles);
        Assert.Equal("oneway", icon.ResolvedIconName);
        Assert.Equal(LineSymbolRoleSet.Text | LineSymbolRoleSet.Icon, both.RequestedRoles);
        Assert.NotEqual(icon, otherName);
        Assert.NotEqual(icon, both);
    }

    [Fact]
    public void A6_IconPresentationFieldsAreIndependentIdentityInputs()
    {
        static LineRepeatPresentationKey Key(
            double size = 1, double rotate = 2, double padding = 3,
            string alignment = "Map",
            bool allowOverlap = false, bool ignorePlacement = false, bool optional = false,
            double textMaxAngle = 45, bool textKeepUpright = true,
            bool iconKeepUpright = false, int iconAnchor = 0,
            double iconOffsetX = 0, double iconOffsetY = 0, int curveStrategy = 0)
        {
            var constructor = typeof(LineRepeatPresentationKey).GetConstructors(
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Single(candidate => candidate.GetParameters().Length == 26);
            return (LineRepeatPresentationKey)constructor.Invoke(new object?[]
            {
                10d, 0d, 0d, 0d, 0, 0d, 0d, false, false, false,
                size, rotate, padding, Enum.Parse(constructor.GetParameters()[13].ParameterType, alignment),
                allowOverlap, ignorePlacement, optional, null, 100d,
                textMaxAngle, textKeepUpright, iconKeepUpright, iconAnchor,
                iconOffsetX, iconOffsetY, curveStrategy
            });
        }

        var baseline = Key();
        Assert.NotEqual(baseline, Key(size: 4));
        Assert.NotEqual(baseline, Key(rotate: 4));
        Assert.NotEqual(baseline, Key(padding: 4));
        Assert.NotEqual(baseline, Key(alignment: "Viewport"));
        Assert.NotEqual(baseline, Key(allowOverlap: true));
        Assert.NotEqual(baseline, Key(ignorePlacement: true));
        Assert.NotEqual(baseline, Key(optional: true));
        Assert.NotEqual(baseline, Key(textMaxAngle: 44));
        Assert.NotEqual(baseline, Key(textKeepUpright: false));
        Assert.NotEqual(baseline, Key(iconKeepUpright: true));
        Assert.NotEqual(baseline, Key(iconAnchor: 8));
        Assert.NotEqual(baseline, Key(iconOffsetX: 2));
        Assert.NotEqual(baseline, Key(iconOffsetY: -3));
        Assert.NotEqual(baseline, Key(curveStrategy: 1));
    }

    [Fact]
    public async Task A2_OptionalAssetMatrixKeepsOrRejectsTheGroupByRequiredRole()
    {
        await using var iconOptionalRuntime = Runtime(
            "A", "missing", extraLayout: "\"icon-optional\":true", missingSprite: true);
        using var iconOptionalPrepared = Prepare(iconOptionalRuntime, Horizontal());
        var iconOptional = new PointLabelCandidatePlanner(iconOptionalRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(iconOptionalPrepared, new TilePlacement(iconOptionalPrepared.Tile, 0))],
            Viewport(0, 1));
        Assert.NotEmpty(iconOptional.Candidates);
        Assert.Empty(iconOptional.IconCandidates);

        await using var independentFlagsRuntime = Runtime(
            "A", "shield", extraLayout: "\"icon-optional\":true");
        using var independentFlagsPrepared = Prepare(independentFlagsRuntime, Horizontal());
        var independentFlags = new PointLabelCandidatePlanner(independentFlagsRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(independentFlagsPrepared, new TilePlacement(independentFlagsPrepared.Tile, 0))],
            Viewport(0, 1));
        Assert.All(independentFlags.Candidates, candidate => Assert.False(candidate.Candidate.Optional));
        Assert.All(independentFlags.IconCandidates, candidate => Assert.True(candidate.Candidate.Optional));

        await using var iconRequiredRuntime = Runtime("A", "missing", missingSprite: true);
        using var iconRequiredPrepared = Prepare(iconRequiredRuntime, Horizontal());
        var iconRequired = new PointLabelCandidatePlanner(iconRequiredRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(iconRequiredPrepared, new TilePlacement(iconRequiredPrepared.Tile, 0))],
            Viewport(0, 1));
        Assert.Empty(iconRequired.Candidates);
        Assert.Empty(iconRequired.IconCandidates);

        await using var textOptionalRuntime = Runtime(
            "A", "shield", extraLayout: "\"text-optional\":true", missingGlyph: true);
        using var textOptionalPrepared = Prepare(textOptionalRuntime, Horizontal());
        var textOptional = new PointLabelCandidatePlanner(textOptionalRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(textOptionalPrepared, new TilePlacement(textOptionalPrepared.Tile, 0))],
            Viewport(0, 1));
        Assert.Empty(textOptional.Candidates);
        Assert.NotEmpty(textOptional.IconCandidates);
    }

    [Theory]
    [InlineData("path")]
    [InlineData("edge")]
    public async Task A2_OptionalFitAndEdgeFailureDropsOnlyTheFailedRoleWhileRequiredRejectsGroup(
        string failure)
    {
        var geometry = failure == "path"
            ? Segment(1536, 2048, 2560, 2048)
            : Segment(-960, 2048, 1088, 2048);
        var edge = failure == "edge" ? "\"symbol-avoid-edges\":true," : string.Empty;

        async Task<(PreparedLabelData Label, PointLabelFrameResult Frame)> Run(
            bool failText,
            bool optional)
        {
            var optionalJson = failText
                ? $"\"text-optional\":{optional.ToString().ToLowerInvariant()}"
                : $"\"icon-optional\":{optional.ToString().ToLowerInvariant()}";
            await using var runtime = Runtime(
                "A",
                "shield",
                iconSize: failText ? 1 : 20,
                textSize: 24,
                // Width8 makes the getAnchors envelope fit. On the128px
                // noncontinued path the anchor is52px from its start; +6em
                // moves only text144px beyond the end. On the clipped edge
                // path the continued anchor is50px; -5em crosses the edge.
                // icon-size20 affects the later icon fit, not getAnchors width.
                extraLayout: edge + optionalJson + (failText
                    ? (failure == "path" ? ",\"text-offset\":[6,0]" : ",\"text-offset\":[-5,0]")
                    : string.Empty));
            using var prepared = Prepare(runtime, geometry);
            var label = Assert.Single(prepared.Labels);
            var frame = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(0, 1));
            return (label, frame);
        }

        var optionalText = await Run(failText: true, optional: true);
        Assert.Equal(LineSymbolRoleSet.Text | LineSymbolRoleSet.Icon, optionalText.Label.RequestedRoleSet);
        Assert.DoesNotContain(optionalText.Frame.Candidates, static candidate => candidate.Layout.RepeatOrdinal == 0);
        var survivingIcon = Assert.Single(optionalText.Frame.IconCandidates,
            static candidate => candidate.Layout.LabelIdentity.LabelInstanceOrdinal == 0
                && candidate.Candidate.LineRepeatDisplayIdentity?.CanonicalOrdinal == 0);
        Assert.Equal(
            [LabelRole.Icon],
            LabelCandidateResolver.Resolve(
                    optionalText.Frame.AllCandidates.Where(candidate =>
                        candidate.GroupId == survivingIcon.Candidate.GroupId).ToArray(),
                    new LabelCollisionIndex())
                .Select(static survivor => survivor.Candidate.Role).ToArray());

        var requiredText = await Run(failText: true, optional: false);
        Assert.DoesNotContain(requiredText.Frame.AllCandidates,
            candidate => candidate.LineRepeatDisplayIdentity?.CanonicalOrdinal == 0);

        var optionalIcon = await Run(failText: false, optional: true);
        Assert.Equal(LineSymbolRoleSet.Text | LineSymbolRoleSet.Icon, optionalIcon.Label.RequestedRoleSet);
        var survivingText = Assert.Single(optionalIcon.Frame.Candidates,
            static candidate => candidate.Candidate.LineRepeatDisplayIdentity?.CanonicalOrdinal == 0);
        Assert.DoesNotContain(optionalIcon.Frame.IconCandidates, candidate =>
            candidate.Candidate.GroupId == survivingText.Candidate.GroupId);
        Assert.Equal(
            [LabelRole.Text],
            LabelCandidateResolver.Resolve(
                    optionalIcon.Frame.AllCandidates.Where(candidate =>
                        candidate.GroupId == survivingText.Candidate.GroupId).ToArray(),
                    new LabelCollisionIndex())
                .Select(static survivor => survivor.Candidate.Role).ToArray());

        var requiredIcon = await Run(failText: false, optional: false);
        Assert.DoesNotContain(requiredIcon.Frame.AllCandidates,
            candidate => candidate.LineRepeatDisplayIdentity?.CanonicalOrdinal == 0);
    }

    [Fact]
    public async Task A2_OptionalCollisionFailureKeepsOtherRoleAndRequiredFailureRejectsGroup()
    {
        async Task<(PointLabelFrameResult Frame, FrameLabelCandidate Text, FrameLabelCandidate Icon)> Build(
            string optionalJson)
        {
            await using var runtime = Runtime(
                "AAAAAAAA", "shield", textSize: 48, extraLayout: optionalJson);
            using var prepared = Prepare(runtime, Horizontal());
            var frame = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(0, 1));
            var text = frame.Candidates.First().Candidate;
            var icon = Assert.Single(frame.IconCandidates,
                candidate => candidate.Candidate.GroupId == text.GroupId).Candidate;
            return (frame, text, icon);
        }

        static CollisionBounds TextOnlyBlocker(FrameLabelCandidate text, FrameLabelCandidate icon) =>
            new(
                text.CollisionBounds.Left,
                text.CollisionBounds.Top,
                Math.Min(icon.CollisionBounds.Left, text.CollisionBounds.Right) - 0.01,
                text.CollisionBounds.Bottom);

        var optionalText = await Build("\"text-optional\":true");
        var textOptionalSurvivors = LabelCandidateResolver.Resolve(
            [optionalText.Text, optionalText.Icon],
            new LabelCollisionIndex([TextOnlyBlocker(optionalText.Text, optionalText.Icon)]));
        Assert.Equal([LabelRole.Icon], textOptionalSurvivors.Select(static item => item.Candidate.Role).ToArray());

        var requiredText = await Build(string.Empty);
        Assert.Empty(LabelCandidateResolver.Resolve(
            [requiredText.Text, requiredText.Icon],
            new LabelCollisionIndex([TextOnlyBlocker(requiredText.Text, requiredText.Icon)])));

        var optionalIcon = await Build("\"icon-optional\":true");
        var iconBlocker = new CollisionBounds(
            optionalIcon.Icon.CollisionBounds.Left,
            optionalIcon.Icon.CollisionBounds.Top,
            optionalIcon.Icon.CollisionBounds.Right,
            optionalIcon.Icon.CollisionBounds.Bottom);
        // Make text independent of the icon blocker for this direction.
        var shiftedText = optionalIcon.Text with
        {
            CollisionBounds = new CollisionBounds(
                optionalIcon.Text.CollisionBounds.Left,
                optionalIcon.Text.CollisionBounds.Top - 100,
                optionalIcon.Text.CollisionBounds.Right,
                optionalIcon.Text.CollisionBounds.Bottom - 100),
        };
        var iconOptionalSurvivors = LabelCandidateResolver.Resolve(
            [shiftedText, optionalIcon.Icon], new LabelCollisionIndex([iconBlocker]));
        Assert.Equal([LabelRole.Text], iconOptionalSurvivors.Select(static item => item.Candidate.Role).ToArray());

        var requiredIcon = await Build(string.Empty);
        var shiftedRequiredText = requiredIcon.Text with
        {
            CollisionBounds = new CollisionBounds(
                requiredIcon.Text.CollisionBounds.Left,
                requiredIcon.Text.CollisionBounds.Top - 100,
                requiredIcon.Text.CollisionBounds.Right,
                requiredIcon.Text.CollisionBounds.Bottom - 100),
        };
        Assert.Empty(LabelCandidateResolver.Resolve(
            [shiftedRequiredText, requiredIcon.Icon],
            new LabelCollisionIndex([requiredIcon.Icon.CollisionBounds])));
    }

    [Fact]
    public async Task A3_SourceReversalPreservesTheDirectionalTangent()
    {
        await using var forwardRuntime = Runtime("", "oneway");
        using var forwardPrepared = Prepare(forwardRuntime, Horizontal());
        var forward = new PointLabelCandidatePlanner(forwardRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(forwardPrepared, new TilePlacement(forwardPrepared.Tile, 0))],
            Viewport(0, 1));

        await using var reverseRuntime = Runtime("", "oneway");
        using var reversePrepared = Prepare(reverseRuntime, Horizontal(reverse: true));
        var reverse = new PointLabelCandidatePlanner(reverseRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(reversePrepared, new TilePlacement(reversePrepared.Tile, 0))],
            Viewport(0, 1));

        var delta = Math.Abs(forward.IconCandidates.First().Layout.RotationDegreesScreen
                             - reverse.IconCandidates.First().Layout.RotationDegreesScreen);
        Assert.Equal(180, delta, 6);
    }

    [Fact]
    public async Task A1_IconFitAndRepeatCapacityStayGroupBounded()
    {
        await using var longRuntime = Runtime("", "oneway");
        using var longPrepared = Prepare(longRuntime, Horizontal());
        var longFrame = new PointLabelCandidatePlanner(longRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(longPrepared, new TilePlacement(longPrepared.Tile, 0))],
            Viewport(0, 1));
        Assert.InRange(longFrame.IconCandidates.Count, 1, 64);

        await using var shortRuntime = Runtime("", "oneway", iconSize: 100);
        using var shortPrepared = Prepare(shortRuntime, new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(2040, 2048),
                new TileLocalPoint(2056, 2048),
            },
        }));
        var shortFrame = new PointLabelCandidatePlanner(shortRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(shortPrepared, new TilePlacement(shortPrepared.Tile, 0))],
            Viewport(0, 1));
        Assert.Empty(shortFrame.IconCandidates);

        await using var paddedRuntime = Runtime(
            "", "oneway", extraLayout: "\"icon-padding\":10");
        using var paddedPrepared = Prepare(paddedRuntime, new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(1968, 2048),
                new TileLocalPoint(2128, 2048),
            },
        }));
        var paddedFrame = new PointLabelCandidatePlanner(paddedRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(paddedPrepared, new TilePlacement(paddedPrepared.Tile, 0))],
            Viewport(0, 1));
        // The 8px icon fits the 20px line; its 10px collision padding does not consume line length.
        var paddedIcon = Assert.Single(paddedFrame.IconCandidates);
        Assert.Equal(28, paddedIcon.Candidate.CollisionBounds.Right - paddedIcon.Candidate.CollisionBounds.Left, 8);
    }

    [Fact]
    public async Task A8_CameraIconNameChangesSemanticContentAtExactStop()
    {
        var iconValue = "{\"stops\":[[0,\"low\"],[10,\"high\"]]}";
        await using var runtime = Runtime("", "unused", iconJson: iconValue);
        using var prepared = Prepare(runtime, Horizontal());
        var planner = new PointLabelCandidatePlanner(runtime);
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };

        var lowViewport = Viewport(9.99, 1);
        var highViewport = Viewport(10, 1);
        var low = planner.PrepareFrame(
            visible, lowViewport, HostingFrameId.Create(1, 1, 1, lowViewport));
        var high = planner.PrepareFrame(
            visible, highViewport, HostingFrameId.Create(1, 2, 2, highViewport));
        Assert.All(low.IconCandidates, candidate => Assert.Equal("low", candidate.Layout.Name));
        Assert.All(high.IconCandidates, candidate => Assert.Equal("high", candidate.Layout.Name));
        Assert.NotEqual(
            low.IconCandidates.First().Candidate.LineRepeatDisplayIdentity,
            high.IconCandidates.First().Candidate.LineRepeatDisplayIdentity);
    }

    [Fact]
    public async Task A8_EmptyCameraIconUsesCurrentFrameSemanticRolesWithoutAtlasDemand()
    {
        var ensures = 0;
        var iconValue = "{\"stops\":[[0,\"\"],[10,\"shield\"]]}";
        await using var runtime = Runtime(
            "A", "unused", iconJson: iconValue,
            spriteEnsureObserved: () => ensures++);
        using var prepared = Prepare(runtime, Horizontal());
        Assert.Equal(LineSymbolRoleSet.Text | LineSymbolRoleSet.Icon,
            Assert.Single(prepared.Labels).RequestedRoleSet);
        var planner = new PointLabelCandidatePlanner(runtime);
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var lowViewport = Viewport(9.99, 1);
        var highViewport = Viewport(10, 1);
        var low = planner.PrepareFrame(visible, lowViewport, HostingFrameId.Create(2, 1, 1, lowViewport));
        Assert.NotEmpty(low.Candidates);
        Assert.Empty(low.IconCandidates);
        Assert.Equal(0, ensures);

        var high = planner.PrepareFrame(visible, highViewport, HostingFrameId.Create(2, 2, 2, highViewport));
        Assert.NotEmpty(high.Candidates);
        Assert.NotEmpty(high.IconCandidates);
        Assert.Equal(1, ensures);
        Assert.NotEqual(low.Candidates[0].Candidate.GroupId, high.Candidates[0].Candidate.GroupId);
        Assert.Equal(
            high.Candidates.Select(static candidate => candidate.Candidate.GroupId).Order().ToArray(),
            high.IconCandidates.Select(static candidate => candidate.Candidate.GroupId).Order().ToArray());

        var iconOnlyEnsures = 0;
        await using var iconOnlyRuntime = Runtime(
            "", "unused", iconJson: iconValue,
            spriteEnsureObserved: () => iconOnlyEnsures++);
        using var iconOnlyPrepared = Prepare(iconOnlyRuntime, Horizontal());
        var iconOnly = new PointLabelCandidatePlanner(iconOnlyRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(iconOnlyPrepared, new TilePlacement(iconOnlyPrepared.Tile, 0))],
            lowViewport);
        Assert.Empty(iconOnly.Candidates);
        Assert.Empty(iconOnly.IconCandidates);
        Assert.Equal(0, iconOnlyEnsures);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(37)]
    public async Task A4_LineIconBoundsAreCenteredOnDrawQuadForNonSquarePaddedRotation(double angle)
    {
        await using var runtime = Runtime(
            "", "shield", iconRotate: angle, alignment: "viewport",
            extraLayout: "\"icon-padding\":3");
        using var prepared = Prepare(runtime, Horizontal());
        var icon = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, 1)).IconCandidates.First();
        var bounds = icon.Candidate.CollisionBounds;
        var anchor = icon.Candidate.ScreenAnchor;
        Assert.Equal(anchor.X, (bounds.Left + bounds.Right) / 2.0, 10);
        Assert.Equal(anchor.Y, (bounds.Top + bounds.Bottom) / 2.0, 10);

        var radians = angle * Math.PI / 180.0;
        var halfWidth = Math.Abs(Math.Cos(radians)) * 7.0 + Math.Abs(Math.Sin(radians)) * 5.0;
        var halfHeight = Math.Abs(Math.Sin(radians)) * 7.0 + Math.Abs(Math.Cos(radians)) * 5.0;
        Assert.Equal(anchor.X - halfWidth, bounds.Left, 10);
        Assert.Equal(anchor.X + halfWidth, bounds.Right, 10);
        Assert.Equal(anchor.Y - halfHeight, bounds.Top, 10);
        Assert.Equal(anchor.Y + halfHeight, bounds.Bottom, 10);
    }

    [Fact]
    public async Task A8_IconOffsetUsesIconLocalAxisBeforeRotation()
    {
        await using var runtime = Runtime(
            "", "shield", iconRotate: 90, alignment: "viewport",
            extraLayout: "\"icon-offset\":[3,0],\"icon-padding\":0");
        using var prepared = Prepare(runtime, Horizontal());
        var icon = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, 1)).IconCandidates.First();
        var bounds = icon.Candidate.CollisionBounds;
        var centerX = (bounds.Left + bounds.Right) / 2.0;
        var centerY = (bounds.Top + bounds.Bottom) / 2.0;
        Assert.Equal(icon.Candidate.ScreenAnchor.X, centerX, 8);
        Assert.Equal(icon.Candidate.ScreenAnchor.Y + 3, centerY, 8);
    }

    [Fact]
    public async Task A12_NumericFeatureTokenResolvesLineIconName()
    {
        await using var runtime = Runtime("", "unused", iconJson: "\"{ref}\"");
        using var prepared = Prepare(
            runtime,
            new TileId(0, 0, 0),
            Horizontal(),
            new Dictionary<string, MvtValue> { ["ref"] = MvtValue.FromInt64(12) });
        var label = Assert.Single(prepared.Labels);
        Assert.True(label.Geometry.IsLine);
        Assert.Equal("12", label.Icon.Image);
        Assert.Equal(LineSymbolRoleSet.Icon, label.RequestedRoleSet);
        Assert.Empty(prepared.DeferredSymbols);
        Assert.Equal(0, prepared.RequestCount);
    }

    [Fact]
    public async Task A11_GlyphAndSpriteDemandRemainIndependentWhenBothAreUnavailable()
    {
        var glyphEnsures = 0;
        var spriteEnsures = 0;
        await using var runtime = Runtime(
            "A", "shield",
            extraLayout: "\"text-optional\":true,\"icon-optional\":true",
            missingSprite: true,
            missingGlyph: true,
            glyphEnsureObserved: () => glyphEnsures++,
            spriteEnsureObserved: () => spriteEnsures++);
        using var prepared = Prepare(runtime, Horizontal());
        _ = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, 1));
        Assert.Equal(1, glyphEnsures);
        Assert.Equal(1, spriteEnsures);
    }

    [Fact]
    public async Task A2_A8_RequestedCandidateAndRenderRolesChangeIndependentlyAcrossOptionalSpriteReadiness()
    {
        var spriteReady = false;
        await using var runtime = Runtime(
            "A", "shield", extraLayout: "\"icon-optional\":true",
            spriteLookup: (ratio, name) => spriteReady ? Slice(name, ratio) : null);
        using var prepared = Prepare(runtime, Horizontal());
        Assert.Equal(LineSymbolRoleSet.Text | LineSymbolRoleSet.Icon,
            Assert.Single(prepared.Labels).RequestedRoleSet);
        var planner = new PointLabelCandidatePlanner(runtime);
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var viewport = Viewport(0, 1);

        PointLabelFrameResult PrepareCommitted(ulong tokenIdentity, long revision)
        {
            var token = new LinePhasePresentationToken(tokenIdentity, runtime.RuntimeGeneration, revision);
            Assert.True(token.TryAcquireBuildAttempt(out var owner, out var attempt));
            var context = new LineRepeatPhaseBuildContext(
                token, Assert.IsType<LinePhaseBuildPermitOwner>(owner), attempt,
                runtime.LineLabelPrerequisiteRevision);
            using var scope = runtime.EnterLineRepeatPhaseBuildContext(context);
            var result = planner.PrepareFrame(
                visible, viewport, HostingFrameId.Create(20, revision, revision, viewport));
            context.ReleaseUnconsumed();
            return result;
        }

        var pending = PrepareCommitted(51, 1);
        Assert.NotEmpty(pending.Candidates);
        Assert.Empty(pending.IconCandidates);
        var pendingGroup = pending.Candidates[0].Candidate.GroupId;
        Assert.All(
            LabelCandidateResolver.Resolve(pending.AllCandidates, new LabelCollisionIndex()),
            static survivor => Assert.Equal(LabelRole.Text, survivor.Candidate.Role));

        spriteReady = true;
        runtime.AdvanceLineLabelPrerequisiteRevisionForTesting();
        var ready = PrepareCommitted(52, 2);
        Assert.NotEmpty(ready.Candidates);
        Assert.NotEmpty(ready.IconCandidates);
        Assert.Equal(pendingGroup, ready.Candidates[0].Candidate.GroupId);
        Assert.Equal(
            new[] { LabelRole.Text, LabelRole.Icon }.Order().ToArray(),
            LabelCandidateResolver.Resolve(ready.AllCandidates, new LabelCollisionIndex())
                .Select(static survivor => survivor.Candidate.Role).Distinct().Order().ToArray());

        spriteReady = false;
        runtime.AdvanceLineLabelPrerequisiteRevisionForTesting();
        var invalidated = PrepareCommitted(53, 3);
        Assert.NotEmpty(invalidated.Candidates);
        Assert.Empty(invalidated.IconCandidates);
        Assert.Equal(pendingGroup, invalidated.Candidates[0].Candidate.GroupId);
    }

    [Fact]
    public async Task A8_OptionalGlyphPendingReadyInvalidateKeepsRequestedGroupIdentity()
    {
        var glyphReady = false;
        await using var runtime = Runtime(
            "A", "shield", extraLayout: "\"text-optional\":true",
            glyphLookup: codePoint => glyphReady ? Glyph(codePoint) : null);
        using var prepared = Prepare(runtime, Horizontal());
        var planner = new PointLabelCandidatePlanner(runtime);
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };
        var viewport = Viewport(0, 1);
        PointLabelFrameResult PrepareCommitted(ulong tokenIdentity, long revision)
        {
            var token = new LinePhasePresentationToken(tokenIdentity, runtime.RuntimeGeneration, revision);
            Assert.True(token.TryAcquireBuildAttempt(out var owner, out var attempt));
            var context = new LineRepeatPhaseBuildContext(
                token, Assert.IsType<LinePhaseBuildPermitOwner>(owner), attempt,
                runtime.LineLabelPrerequisiteRevision);
            using var scope = runtime.EnterLineRepeatPhaseBuildContext(context);
            var result = planner.PrepareFrame(
                visible, viewport, HostingFrameId.Create(21, revision, revision, viewport));
            context.ReleaseUnconsumed();
            return result;
        }

        var pending = PrepareCommitted(61, 1);
        Assert.Empty(pending.Candidates);
        Assert.NotEmpty(pending.IconCandidates);
        var group = pending.IconCandidates[0].Candidate.GroupId;
        glyphReady = true;
        runtime.AdvanceLineLabelPrerequisiteRevisionForTesting();
        var ready = PrepareCommitted(62, 2);
        Assert.NotEmpty(ready.Candidates);
        Assert.NotEmpty(ready.IconCandidates);
        Assert.Equal(group, ready.IconCandidates[0].Candidate.GroupId);
        Assert.Equal(group, ready.Candidates[0].Candidate.GroupId);
        glyphReady = false;
        runtime.AdvanceLineLabelPrerequisiteRevisionForTesting();
        var invalidated = PrepareCommitted(63, 3);
        Assert.Empty(invalidated.Candidates);
        Assert.NotEmpty(invalidated.IconCandidates);
        Assert.Equal(group, invalidated.IconCandidates[0].Candidate.GroupId);
    }

    [Fact]
    public async Task A8_A10_LineIconGenerationChangeRebuildsAtMostTwiceAndCommitsSettledSprite()
    {
        var spriteVersion = 1;
        SpriteImageSlice VersionedSlice(SpritePixelRatio ratio, string name)
        {
            var scale = ratio == SpritePixelRatio.OneX ? 1 : 2;
            var width = Volatile.Read(ref spriteVersion) == 1 ? 8 : 16;
            return new SpriteImageSlice(
                name, ratio, scale, width * scale, 4 * scale,
                Enumerable.Repeat((byte)255, width * scale * 4 * scale * 4).ToArray(), false);
        }

        await using var runtime = Runtime(
            "", "shield", spriteLookup: VersionedSlice);
        using var prepared = Prepare(runtime, Horizontal());
        var token = new LinePhasePresentationToken(41, runtime.RuntimeGeneration, 1);
        Assert.True(token.TryAcquireBuildAttempt(out var owner, out var attempt));
        var context = new LineRepeatPhaseBuildContext(
            token, Assert.IsType<LinePhaseBuildPermitOwner>(owner), attempt,
            runtime.LineLabelPrerequisiteRevision);
        using var scope = runtime.EnterLineRepeatPhaseBuildContext(context);
        var snapshots = new List<(int Attempt, ulong Digest)>();
        var changed = 0;
        var planner = new PointLabelCandidatePlanner(
            runtime,
            new PointLabelCandidatePlannerTestHooks
            {
                BeforeLineRepeatCommit = () =>
                {
                    if (Interlocked.Exchange(ref changed, 1) != 0) return;
                    Volatile.Write(ref spriteVersion, 2);
                    runtime.AdvanceLineLabelPrerequisiteRevisionForTesting();
                },
                LineRepeatAttemptSnapshotBuilt = (number, descriptors, _) =>
                    snapshots.Add((number, Assert.Single(descriptors.Take(1)).PrerequisiteSnapshotDigest)),
            });
        var viewport = Viewport(0, 1);
        var frame = planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            viewport,
            HostingFrameId.Create(41, 1, 1, viewport));

        Assert.Equal(2, snapshots.Count);
        Assert.NotEqual(snapshots[0].Digest, snapshots[1].Digest);
        Assert.NotEmpty(frame.IconCandidates);
        Assert.All(frame.IconCandidates, static icon => Assert.Equal(16, icon.Layout.WidthLogical));
        Assert.All(frame.IconCandidates, static icon => Assert.Equal(
            LineRepeatDisplayIdentityKind.Registered,
            icon.Candidate.LineRepeatDisplayIdentity?.Kind));
        Assert.Equal(0, token.BuildPermitCount);
        Assert.Equal(0, token.CommitClaimCount);
        context.ReleaseUnconsumed();
    }

    [Fact]
    public async Task A12_A14_CameraPlacementExactStopsSelectOnlyTheCurrentPointOrLinePath()
    {
        var placement = "{\"stops\":[[0,\"point\"],[10,\"line\"],[11,\"point\"]]}";
        await using var runtime = Runtime(
            "", "shield", placementJson: placement);
        using var prepared = Prepare(runtime, Horizontal());
        var planner = new PointLabelCandidatePlanner(runtime);
        var visible = new[] { new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0)) };

        var before = planner.PrepareFrame(visible, Viewport(9.99, 1));
        var exact = planner.PrepareFrame(visible, Viewport(10, 1));
        var interval = planner.PrepareFrame(visible, Viewport(10.5, 1));
        var next = planner.PrepareFrame(visible, Viewport(11, 1));
        Assert.Empty(before.IconCandidates);
        Assert.NotEmpty(exact.IconCandidates);
        Assert.NotEmpty(interval.IconCandidates);
        Assert.Empty(next.IconCandidates);
        Assert.All(exact.IconCandidates.Concat(interval.IconCandidates), icon =>
            Assert.Equal(LabelRole.Icon, icon.Candidate.Role));
    }

    [Fact]
    public async Task A11_DescriptorCapacityCountsGroupsNotExpandedRoles()
    {
        var options = new LineRepeatPhaseRegistryOptions(maxCrossTileRepeatDescriptorsPerFrame: 1);
        await using var runtime = Runtime("A", "shield", registryOptions: options);
        using var prepared = Prepare(runtime, Horizontal());
        var frame = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, 1));

        Assert.Single(frame.Candidates);
        Assert.Single(frame.IconCandidates);
        Assert.Equal(frame.Candidates[0].Candidate.GroupId, frame.IconCandidates[0].Candidate.GroupId);
    }

    [Fact]
    public async Task A11_GlyphCapacityAndSpriteReadinessAreOrderIndependentWithoutRequestRollback()
    {
        async Task<(string[] Winners, int GlyphEnsures, int SpriteEnsures)> Run(
            bool reverse,
            int capacity,
            bool spriteReady)
        {
            var glyphEnsures = 0;
            var spriteEnsures = 0;
            await using var runtime = Runtime(
                "{name}", "shield",
                extraLayout: "\"text-optional\":true,\"icon-optional\":true",
                glyphReadyCapacity: capacity,
                glyphEnsureObserved: () => glyphEnsures++,
                spriteEnsureObserved: () => spriteEnsures++,
                spriteLookup: (ratio, name) => spriteReady ? Slice(name, ratio) : null);
            using var first = Prepare(runtime, new TileId(1, 0, 0), Horizontal(),
                new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") });
            using var second = Prepare(runtime, new TileId(1, 1, 0), Horizontal(),
                new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("Ā") });
            var visible = new[]
            {
                new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0)),
                new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0)),
            };
            if (reverse) Array.Reverse(visible);
            var frame = new PointLabelCandidatePlanner(runtime).PrepareFrame(visible, Viewport(1, 1));
            return (
                frame.Candidates.Select(static candidate => candidate.Layout.Text)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                glyphEnsures,
                spriteEnsures);
        }

        var exactForward = await Run(reverse: false, capacity: 2, spriteReady: false);
        var exactReverse = await Run(reverse: true, capacity: 2, spriteReady: false);
        Assert.Equal(new[] { "A", "Ā" }, exactForward.Winners);
        Assert.Equal(exactForward.Winners, exactReverse.Winners);
        Assert.Equal(2, exactForward.GlyphEnsures);
        Assert.Equal(exactForward.GlyphEnsures, exactReverse.GlyphEnsures);
        Assert.Equal(1, exactForward.SpriteEnsures);
        Assert.Equal(exactForward.SpriteEnsures, exactReverse.SpriteEnsures);

        var plusOneForward = await Run(reverse: false, capacity: 1, spriteReady: true);
        var plusOneReverse = await Run(reverse: true, capacity: 1, spriteReady: true);
        Assert.Single(plusOneForward.Winners);
        Assert.Equal(plusOneForward.Winners, plusOneReverse.Winners);
        Assert.Equal(1, plusOneForward.GlyphEnsures);
        Assert.Equal(plusOneForward.GlyphEnsures, plusOneReverse.GlyphEnsures);
        Assert.Equal(1, plusOneForward.SpriteEnsures);
        Assert.Equal(plusOneForward.SpriteEnsures, plusOneReverse.SpriteEnsures);
    }

    [Fact]
    public async Task A11_RequiredSpritePendingAndFailureAreOrderIndependentDiagnosticBoundedAndFlightReusable()
    {
        async Task<(string[] Ready, int GlyphEnsures, SpriteEnsureResultKind[] Ensures,
            string[] Diagnostics, long[] Occurrences)> Run(bool reverse, bool failure)
        {
            var glyphEnsures = 0;
            var ready = false;
            var ensureKinds = new List<SpriteEnsureResultKind>();
            await using var runtime = Runtime(
                "{name}", "shield",
                glyphReadyCapacity: 2,
                glyphEnsureObserved: () => glyphEnsures++,
                spriteLookup: (ratio, name) => ready ? Slice(name, ratio) : null,
                spriteFailure: failure,
                trackSpriteFlightAcrossFrames: true,
                spriteEnsureResultObserved: ensureKinds.Add);
            using var first = Prepare(runtime, new TileId(1, 0, 0), Horizontal(),
                new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") });
            using var second = Prepare(runtime, new TileId(1, 1, 0), Horizontal(),
                new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("Ā") });
            var visible = new[]
            {
                new VisiblePreparedSymbolTile(first, new TilePlacement(first.Tile, 0)),
                new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0)),
            };
            if (reverse) Array.Reverse(visible);
            var planner = new PointLabelCandidatePlanner(runtime);
            var unavailable = planner.PrepareFrame(visible, Viewport(1, 1));
            Assert.Empty(unavailable.Candidates);
            Assert.Empty(unavailable.IconCandidates);

            var diagnostics = runtime.Collector.GetOccurrenceSnapshot()
                .Select(occurrence => occurrence.FeatureIdentity is { } identity
                    ? $"{identity.Tile}:{identity.StyleLayerId}:{occurrence.FailureEpoch}:{occurrence.RetryDisposition}"
                    : "missing")
                .Order(StringComparer.Ordinal).ToArray();
            var occurrences = runtime.Collector.GetSnapshot()
                .Select(static entry => entry.OccurrenceCount).Order().ToArray();
            if (failure)
            {
                Assert.Equal(2, diagnostics.Length);
                Assert.All(occurrences, static count => Assert.Equal(1, count));
            }
            else
            {
                Assert.Empty(diagnostics);
                Assert.Empty(occurrences);
            }

            // The shared atlas request was not rolled back by required-group
            // rejection: the next frame observes the same tracked identity
            // and can become ready without starting a second flight.
            ready = !failure;
            var next = planner.PrepareFrame(visible, Viewport(1, 1));
            var winners = next.Candidates.Select(static candidate => candidate.Layout.Text)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (failure) Assert.Empty(winners);
            else Assert.Equal(new[] { "A", "Ā" }, winners);
            var nextDiagnostics = runtime.Collector.GetOccurrenceSnapshot()
                .Select(occurrence => occurrence.FeatureIdentity is { } identity
                    ? $"{identity.Tile}:{identity.StyleLayerId}:{occurrence.FailureEpoch}:{occurrence.RetryDisposition}"
                    : "missing")
                .Order(StringComparer.Ordinal).ToArray();
            var nextOccurrences = runtime.Collector.GetSnapshot()
                .Select(static entry => entry.OccurrenceCount).Order().ToArray();
            Assert.Equal(diagnostics, nextDiagnostics);
            Assert.Equal(occurrences, nextOccurrences);
            if (failure)
            {
                Assert.Equal(2, nextDiagnostics.Length);
                Assert.All(nextDiagnostics, static diagnostic =>
                {
                    Assert.Contains(":41:", diagnostic, StringComparison.Ordinal);
                    Assert.EndsWith(StyleAssetRetryDisposition.Terminal.ToString(), diagnostic, StringComparison.Ordinal);
                });
                Assert.Equal(new long[] { 1, 1 }, nextOccurrences);
            }
            else
            {
                Assert.Empty(nextDiagnostics);
                Assert.Empty(nextOccurrences);
            }
            Assert.Equal(
                new[] { SpriteEnsureResultKind.Accepted, SpriteEnsureResultKind.AlreadyTracked },
                ensureKinds);
            Assert.Equal(4, glyphEnsures);
            return (winners, glyphEnsures, ensureKinds.ToArray(), diagnostics, occurrences);
        }

        var pendingForward = await Run(reverse: false, failure: false);
        var pendingReverse = await Run(reverse: true, failure: false);
        Assert.Equal(pendingForward.Ready, pendingReverse.Ready);
        Assert.Equal(pendingForward.GlyphEnsures, pendingReverse.GlyphEnsures);
        Assert.Equal(pendingForward.Ensures, pendingReverse.Ensures);
        Assert.Equal(pendingForward.Diagnostics, pendingReverse.Diagnostics);

        var failureForward = await Run(reverse: false, failure: true);
        var failureReverse = await Run(reverse: true, failure: true);
        Assert.Equal(failureForward.Ready, failureReverse.Ready);
        Assert.Equal(failureForward.GlyphEnsures, failureReverse.GlyphEnsures);
        Assert.Equal(failureForward.Ensures, failureReverse.Ensures);
        Assert.Equal(failureForward.Diagnostics, failureReverse.Diagnostics);
        Assert.Equal(failureForward.Occurrences, failureReverse.Occurrences);
    }

    [OptInEnvironmentFact("MOSAICA_STYLE_FIXTURE")]
    public async Task A12_A14_RealFixturePlacementStopsAndDuplicateAreExactAndGeometryExclusive()
    {
        var fixture = Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE");
        Assert.True(File.Exists(fixture), $"Fixture does not exist: {fixture}");

        var context = StyleDocumentContext.Load(File.ReadAllBytes(fixture), new StyleBaseLocation("fixture"));
        foreach (var id in new[] { "highway-shield", "highway-shield-us-other" })
        {
            var layer = context.Style.Layers.Single(candidate => candidate.Id == id);
            Assert.Equal("Point", EvaluatePlacement(layer, 9.999));
            Assert.Equal("Point", EvaluatePlacement(layer, 10));
            Assert.Equal("Point", EvaluatePlacement(layer, 10.5));
            Assert.Equal("Line", EvaluatePlacement(layer, 11));
        }

        var interstate = context.Style.Layers.Single(candidate => candidate.Id == "highway-shield-us-interstate");
        Assert.Equal("Point", EvaluatePlacement(interstate, 6.999));
        Assert.Equal("Line", EvaluatePlacement(interstate, 7));

        const string fixturePlacement = "{\"stops\":[[10,\"point\"],[11,\"line\"]]}";
        await using var runtime = Runtime("A", "shield", placementJson: fixturePlacement);
        using var linePrepared = Prepare(runtime, Horizontal());
        using var pointPrepared = PreparePoint(runtime);
        var planner = new PointLabelCandidatePlanner(runtime);
        var pointInterval = planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(pointPrepared, new TilePlacement(pointPrepared.Tile, 0))],
            Viewport(10.5, 1));
        Assert.NotEmpty(pointInterval.Candidates);
        Assert.NotEmpty(pointInterval.IconCandidates);
        Assert.Empty(linePrepared.DeferredSymbols);
        var lineDuringPoint = planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(linePrepared, new TilePlacement(linePrepared.Tile, 0))],
            Viewport(10.5, 1));
        Assert.Empty(lineDuringPoint.Candidates);
        Assert.Empty(lineDuringPoint.IconCandidates);

        var lineInterval = planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(linePrepared, new TilePlacement(linePrepared.Tile, 0))],
            Viewport(11, 1));
        Assert.NotEmpty(lineInterval.Candidates);
        Assert.NotEmpty(lineInterval.IconCandidates);
        var pointDuringLine = planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(pointPrepared, new TilePlacement(pointPrepared.Tile, 0))],
            Viewport(11, 1));
        Assert.Empty(pointDuringLine.Candidates);
        Assert.Empty(pointDuringLine.IconCandidates);
    }

    [Fact]
    public void A10_RegistryAndPreparedTilesDoNotRetainFrameSpriteOrSkiaObjects()
    {
        static Type PayloadType(System.Reflection.MemberInfo member) => member switch
        {
            System.Reflection.FieldInfo field => field.FieldType,
            System.Reflection.PropertyInfo property => property.PropertyType,
            _ => throw new InvalidOperationException(),
        };

        foreach (var owner in new[] { typeof(LineRepeatPhaseRegistry), typeof(PreparedLabelData) })
        {
            var members = owner.GetMembers(
                    System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic)
                .Where(member => member is System.Reflection.FieldInfo or System.Reflection.PropertyInfo);
            Assert.DoesNotContain(members, member =>
                PayloadType(member) == typeof(SpriteImageSlice)
                || PayloadType(member).FullName?.Contains("Skia", StringComparison.Ordinal) == true);
        }

        Assert.DoesNotContain(
            typeof(LineRepeatPhaseRegistry).Assembly.GetReferencedAssemblies(),
            reference => reference.Name?.Contains("Skia", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void A10_FramePermitReleaseIsIdempotentAndDrainsRegistryPin()
    {
        using var registry = new LineRepeatPhaseRegistry(1);
        var placement = new TilePlacement(new TileId(1, 0, 0), 0);
        var identity = new PreparedLabelIdentity(
            "src", placement.Tile, new TileContentRevision(1), 1,
            "line", 0, "roads", 0, 0);
        var stable = new LineRepeatStableContentKey(
            "src", "roads", "line", 0, LineSymbolRoleSet.Icon,
            "", Array.Empty<string>(), "shield",
            LineRepeatFeatureDiscriminator.FromFeatureId(1));
        var presentation = new LineRepeatPresentationKey(
            0, 0, 0, 0, 0, 0, 0, false, false, false, null, 100);
        var support = new LineSupportFingerprint(
            new WorldXY(0, 0), new WorldXY(-1, 0), new WorldXY(1, 0),
            new ScreenPoint(0, 0), new ScreenPoint(-1, 0), new ScreenPoint(1, 0), 0, 0);
        var descriptor = new LineRepeatPhaseDescriptor(
            0, identity, placement, MapPresentationOrigin.Target, stable, presentation,
            support, 1, 0, 0, new StableGroupOrderKey("src", "line", placement, 0, 0));
        using var resolved = registry.Resolve(
            new LineRepeatPhaseFrameKey(1, 1, 1, 1, 1, LineRepeatPhaseInputState.Committed, 1),
            [descriptor]);
        var frame = new PointLabelFrameResult(
            Array.Empty<PointTextCandidate>(), 0, Array.Empty<PointIconCandidate>(), resolved.DetachPermit());

        Assert.Equal(1, registry.ActiveFrameKeyCount);
        frame.ReleaseLineRepeatPhasePermit();
        frame.ReleaseLineRepeatPhasePermit();
        Assert.Equal(0, registry.ActiveFrameKeyCount);
    }


    private static SymbolPreparationRuntime Runtime(
        string text,
        string icon,
        double iconRotate = 0,
        string alignment = "map",
        double iconSize = 1,
        double textSize = 24,
        string extraLayout = "",
        bool missingSprite = false,
        bool missingGlyph = false,
        string? iconJson = null,
        LineRepeatPhaseRegistryOptions? registryOptions = null,
        Action? glyphEnsureObserved = null,
        Action? spriteEnsureObserved = null,
        Func<int, GlyphRecord?>? glyphLookup = null,
        Func<SpritePixelRatio, string, SpriteImageSlice?>? spriteLookup = null,
        int? glyphReadyCapacity = null,
        bool spriteFailure = false,
        bool trackSpriteFlightAcrossFrames = false,
        Action<SpriteEnsureResultKind>? spriteEnsureResultObserved = null,
        string placementJson = "\"line\"")
    {
        var layoutTail = string.IsNullOrEmpty(extraLayout) ? "" : "," + extraLayout;
        var iconSource = iconJson ?? System.Text.Json.JsonSerializer.Serialize(icon);
        var json = $"{{\"version\":8,\"glyphs\":\"glyphs\",\"sprite\":\"sprites\",\"sources\":{{\"src\":{{\"type\":\"vector\",\"tiles\":[\"x\"]}}}},\"layers\":[{{\"id\":\"line\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",\"layout\":{{\"symbol-placement\":{placementJson},\"symbol-spacing\":100,\"text-field\":\"{text}\",\"text-font\":[\"A\"],\"text-size\":{textSize.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"text-line-height\":1,\"text-max-width\":0,\"icon-image\":{iconSource},\"icon-size\":{iconSize.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"icon-rotate\":{iconRotate.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"icon-rotation-alignment\":\"{alignment}\"{layoutTail}}}}}]}}";
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var resolver = new NoopResolver();
        var spriteRequestCount = 0;
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) =>
            {
                glyphEnsureObserved?.Invoke();
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = (_, codePoint) => glyphLookup is null
                ? missingGlyph ? null : Glyph(codePoint)
                : glyphLookup(codePoint),
            EnsureAtlasRequested = ratio =>
            {
                spriteEnsureObserved?.Invoke();
                var identity = new SpriteAtlasIdentity(resolver, context.Base, context.Style.Sprite!, ratio);
                var result = trackSpriteFlightAcrossFrames && spriteRequestCount++ > 0
                    ? SpriteEnsureResult.AlreadyTracked(identity)
                    : SpriteEnsureResult.Accepted(identity);
                spriteEnsureResultObserved?.Invoke(result.Kind);
                return result;
            },
            TryGetSprite = (ratio, name) => spriteLookup is null
                ? missingSprite ? null : Slice(name, ratio)
                : spriteLookup(ratio, name),
            TryGetSpriteFailure = ratio => spriteFailure
                ? new SpriteFailureSnapshot(
                    new SpriteAssetIdentity(
                        new SpriteAtlasIdentity(resolver, context.Base, context.Style.Sprite!, ratio),
                        SpriteArtifactKind.Png),
                    new FailureInfo("sprite failure"),
                    StyleAssetRetryDisposition.Terminal,
                    false,
                    41)
                : null,
            LineRepeatPhaseRegistryOptions = registryOptions,
            GlyphReadyCapacity = glyphReadyCapacity,
        };
        return new SymbolPreparationRuntime(
            context, resolver, GlyphBitmapLayout.Create(0, 0), static () => { }, testHooks: hooks);
    }

    private static PreparedSymbolTileData Prepare(SymbolPreparationRuntime runtime, MvtLineGeometry geometry) =>
        Prepare(runtime, new TileId(0, 0, 0), geometry);

    private static PreparedSymbolTileData Prepare(
        SymbolPreparationRuntime runtime,
        TileId tile,
        MvtLineGeometry geometry,
        IReadOnlyDictionary<string, MvtValue>? properties = null) =>
        runtime.PrepareTile(
            "src", tile,
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[]
                {
                    new DecodedFeature(null, geometry, properties ?? new Dictionary<string, MvtValue>()),
                }),
            }),
            new TileContentRevision(1));

    private static PreparedSymbolTileData PreparePoint(SymbolPreparationRuntime runtime) =>
        runtime.PrepareTile(
            "src", new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[]
                {
                    new DecodedFeature(null,
                        new MvtPointGeometry(new[] { new TileLocalPoint(2048, 2048) }),
                        new Dictionary<string, MvtValue>()),
                }),
            }),
            new TileContentRevision(1));

    private static MvtLineGeometry Horizontal(bool reverse = false) => new(new[]
    {
        (IReadOnlyList<TileLocalPoint>)new[]
        {
            new TileLocalPoint(reverse ? 4096 : 0, 2048),
            new TileLocalPoint(reverse ? 0 : 4096, 2048),
        },
    });

    private static MvtLineGeometry Segment(double x1, double y1, double x2, double y2) => new(new[]
    {
        (IReadOnlyList<TileLocalPoint>)new[]
        {
            new TileLocalPoint(x1, y1), new TileLocalPoint(x2, y2),
        },
    });

    private static string EvaluatePlacement(CompiledLayer layer, double zoom)
    {
        var evaluate = typeof(CompiledLayer).GetMethod(
            "EvaluateSymbol",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var contextType = evaluate.GetParameters()[0].ParameterType;
        var context = Activator.CreateInstance(contextType, zoom, null)!;
        var evaluated = evaluate.Invoke(layer, [context])!;
        return evaluated.GetType().GetProperty(
                "Placement",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(evaluated)!.ToString()!;
    }

    private static ViewportSnapshot Viewport(double zoom, double scale, double bearing = 0) => new(
        new CameraState(new WorldXY(0, 0), zoom, bearing, Insets.Zero),
        new ViewportMetrics(new SizeD(512, 512), scale));

    private static GlyphRecord Glyph(int codePoint) => new(
        (uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8);

    private static SpriteImageSlice Slice(string name, SpritePixelRatio ratio)
    {
        var scale = ratio == SpritePixelRatio.OneX ? 1 : 2;
        return new SpriteImageSlice(
            name, ratio, scale, 8 * scale, 4 * scale,
            Enumerable.Repeat((byte)255, 8 * scale * 4 * scale * 4).ToArray(), false);
    }

    private sealed class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }
}
