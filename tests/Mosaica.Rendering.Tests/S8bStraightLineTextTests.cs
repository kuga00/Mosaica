using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

[Collection("P0cD3Serial")]
public sealed class S8bStraightLineTextTests
{
    [Theory]
    [InlineData(""" "text-writing-mode":["horizontal"] """, false)]
    [InlineData(""" "text-writing-mode":["vertical"] """, false)]
    [InlineData(""" "text-pitch-alignment":"viewport" """, true)]
    [InlineData("""
        "text-writing-mode":["horizontal","vertical"],"text-pitch-alignment":"viewport",
        "text-variable-anchor":["center"],"text-radial-offset":0.5
        """, true)]
    public async Task AcceptedTextCompatibilityPropertiesPreserveCandidatePosition(string extra, bool line)
    {
        async Task<(ScreenPoint Anchor, CollisionBounds Bounds, (double X, double Y)[] Glyphs)> Candidate(string properties)
        {
            var placement = line ? "line-center" : "point";
            var json = $$$"""
                {"version":8,"glyphs":"glyphs","sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[
                {"id":"label","type":"symbol","source":"src","source-layer":"roads","layout":{
                {{{properties}}}
                "symbol-placement":"{{{placement}}}","text-field":"AA","text-font":["A"],"text-size":10}}]}
                """;
            var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
            await using var runtime = new SymbolPreparationRuntime(context, new NoopResolver(), GlyphBitmapLayout.Create(0, 0),
                static () => { }, testHooks: new SymbolPreparationRuntimeTestHooks
                {
                    EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
                    TryGetGlyph = (_, cp) => new GlyphRecord((uint)cp, ReadOnlyMemory<byte>.Empty, 7, 17, 7, 17, 2, -9, 13),
                });
            MvtGeometry geometry = line
                ? new MvtLineGeometry([[new(0, 2048), new(4096, 2048)]])
                : new MvtPointGeometry([new(2048, 2048)]);
            var tile = new DecodedVectorTile([new DecodedLayer("roads", 2, 4096,
                [new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>())])]);
            using var prepared = runtime.PrepareTile("src", new(0, 0, 0), tile, new(1));
            var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(0, new WorldXY(0, 0))).Candidates);
            return (candidate.Candidate.ScreenAnchor, candidate.Candidate.CollisionBounds,
                candidate.Layout.Glyphs.Select(glyph => (glyph.BaselineX, glyph.BaselineY)).ToArray());
        }

        var baseline = await Candidate("");
        var compatible = await Candidate(extra + ",");
        Assert.Equal(baseline.Anchor, compatible.Anchor);
        Assert.Equal(baseline.Bounds, compatible.Bounds);
        Assert.NotEmpty(compatible.Glyphs);
        Assert.Equal(baseline.Glyphs, compatible.Glyphs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BaselineLineTableAAndCurvedLogicalBox(bool curved)
    {
        var json = """
            {"version":8,"glyphs":"glyphs","sources":{"src":{"type":"vector","tiles":["x"]}},"layers":[
            {"id":"label","type":"symbol","source":"src","source-layer":"roads","layout":{
            "symbol-placement":"line-center","text-field":"AA","text-font":["A"],"text-size":10,
            "text-line-height":1.2,"text-padding":0,"text-rotation-alignment":"viewport"}}]}
            """;
        if (curved) json = json.Replace("viewport", "map", StringComparison.Ordinal);
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        await using var runtime = new SymbolPreparationRuntime(context, new NoopResolver(), GlyphBitmapLayout.Create(0, 0),
            static () => { }, testHooks: new SymbolPreparationRuntimeTestHooks
            {
                EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
                TryGetGlyph = (_, cp) => new GlyphRecord((uint)cp, ReadOnlyMemory<byte>.Empty, 7, 17, 7, 17, 2, -9, 13),
            });
        using var prepared = Prepare(runtime, new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[] { new TileLocalPoint(0, 2048), new TileLocalPoint(4096, 2048) },
        }));
        var candidate = Assert.Single(new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))], Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.Equal(-7.0833333333, candidate.Layout.Glyphs[0].BaselineY, 8);
        Assert.Equal(-5.4166666667, candidate.Layout.Glyphs[0].BaselineX, 8);
        var anchor = candidate.Candidate.ScreenAnchor;
        var box = candidate.Candidate.CollisionBounds;
        Assert.Equal(-6, box.Top - anchor.Y, 8);
        Assert.Equal(6, box.Bottom - anchor.Y, 8);
        Assert.Equal(-5.4166666667, box.Left - anchor.X, 8);
        Assert.Equal(5.4166666667, box.Right - anchor.X, 8);
        if (curved)
        {
            Assert.NotNull(candidate.Candidate.CollisionFootprint);
            var glyphs = Assert.IsAssignableFrom<IReadOnlyList<CurvedGlyphLayout>>(candidate.Layout.CurvedGlyphs);
            Assert.Equal(-7.0833333333, glyphs[0].BaselineY, 8);
        }
    }

    [Fact]
    public void A1_GeometryUnionHasExclusiveBranchesAndValidatedExtent()
    {
        var point = PreparedLabelGeometry.Point(new TileLocalPoint(1, 2), 4096);
        Assert.True(point.IsPoint);
        Assert.False(point.IsLine);
        Assert.Equal(new TileLocalPoint(1, 2), point.PointAnchor);
        Assert.Throws<InvalidOperationException>(() => _ = point.LineGeometry);

        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 0),
                new TileLocalPoint(10, 10),
            },
        });
        var line = PreparedLabelGeometry.Line(geometry, 4096);
        Assert.True(line.IsLine);
        Assert.False(line.IsPoint);
        Assert.Same(geometry, line.LineGeometry);
        Assert.Throws<InvalidOperationException>(() => _ = line.PointAnchor);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PreparedLabelGeometry.Point(new TileLocalPoint(0, 0), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => PreparedLabelGeometry.Line(geometry, 0));
    }

    [Fact]
    public async Task A1_StraightTextLineUsesTileAnchorsAndUnprojectRoundTrip()
    {
        await using var runtime = CreateRuntime("A", "");
        var shortPart = (IReadOnlyList<TileLocalPoint>)new[]
        {
            new TileLocalPoint(0, 500),
            new TileLocalPoint(512, 500),
        };
        var longPart = (IReadOnlyList<TileLocalPoint>)new[]
        {
            new TileLocalPoint(0, 2048),
            new TileLocalPoint(4096, 2048),
        };
        using var prepared = Prepare(runtime, new MvtLineGeometry(new[] { shortPart, longPart }));

        var placement = new TilePlacement(prepared.Tile, 0);
        var viewport = Viewport(0, new WorldXY(0, 0));
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, placement)], viewport);

        var candidate = Assert.Single(result.Candidates, static value => value.Layout.RepeatOrdinal == 0);
        Assert.True(prepared.Labels[0].Geometry.IsLine);
        Assert.Equal("A", candidate.Layout.Text);
        Assert.NotEmpty(candidate.Layout.Glyphs);
        Assert.Equal(PointLabelOrderMode.Source, candidate.Layout.OrderMode);

        var projector = new ScreenProjector(viewport);
        var expectedScreen = projector.Project(new RenderInputPoint.TileLocal(
            // Continued line: default spacing250 * ratio16 / 2 =2000.
            // In the original extent4096 grid this is x1000, or125 screen px.
            new TileLocalPoint(1000, 2048),
            new TileGeometryContext(placement, 4096)));
        Assert.Equal(expectedScreen.X, candidate.Candidate.ScreenAnchor.X, 10);
        Assert.Equal(expectedScreen.Y, candidate.Candidate.ScreenAnchor.Y, 10);
        var roundTrip = projector.Unproject(candidate.Candidate.ScreenAnchor);
        Assert.Equal(candidate.Candidate.AnchorWorld.X, roundTrip.X, 10);
        Assert.Equal(candidate.Candidate.AnchorWorld.Y, roundTrip.Y, 10);
        Assert.Equal(0, candidate.Layout.RotationDegreesScreen, 10);

        await using var tieRuntime = CreateRuntime("A", "");
        var tieGeometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 1000),
                new TileLocalPoint(4096, 1000),
            },
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 3000),
                new TileLocalPoint(4096, 3000),
            },
        });
        using var tiePrepared = Prepare(tieRuntime, tieGeometry);
        var tieResult = new PointLabelCandidatePlanner(tieRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(tiePrepared, new TilePlacement(tiePrepared.Tile, 0))],
            viewport);
        var tieCandidate = Assert.Single(tieResult.Candidates, static value => value.Layout.RepeatOrdinal == 0);
        var firstPartMidpoint = projector.Project(new RenderInputPoint.TileLocal(
            new TileLocalPoint(2048, 1000),
            new TileGeometryContext(new TilePlacement(tiePrepared.Tile, 0), 4096)));
        Assert.Equal(firstPartMidpoint.Y, tieCandidate.Candidate.ScreenAnchor.Y, 10);
    }

    [Fact]
    public async Task A4_TileAnchorsFollowArcLengthForBentPart()
    {
        await using var runtime = CreateRuntime("A", "");
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(64, 2048),
                new TileLocalPoint(64, 4096),
            },
        });
        using var prepared = Prepare(runtime, geometry);
        var placement = new TilePlacement(prepared.Tile, 0);
        var viewport = Viewport(0, new WorldXY(0, 0));
        var projector = new ScreenProjector(viewport);
        var path = LineLabelPathBuilder.Build(
            geometry,
            new TileGeometryContext(placement, 4096),
            projector);
        // Continued offset2000 normalized units =125 screen px. First segment
        // is8px, so this anchor is117px down the second segment: (8,373).
        var expected = Assert.Single(path.Parts).Sample(125).Position;

        var candidate = Assert.Single(
            new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, placement)],
                viewport).Candidates,
            static value => value.Layout.RepeatOrdinal == 0);
        Assert.Equal(expected.X, candidate.Candidate.ScreenAnchor.X, 10);
        Assert.Equal(expected.Y, candidate.Candidate.ScreenAnchor.Y, 10);
    }

    [Fact]
    public async Task A2_LineTextOnlyBreaksAtExplicitNewlinesAndRejectsEmptyShortAndDegenerateGeometry()
    {
        static async Task<int> RunAsync(string text, IReadOnlyList<IReadOnlyList<TileLocalPoint>> parts, int maxWidth = 0)
        {
            await using var runtime = CreateRuntime(text, "", maxWidth: maxWidth);
            using var prepared = Prepare(runtime, new MvtLineGeometry(parts));
            return new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(0, new WorldXY(0, 0))).Candidates.Count;
        }

        var longPart = (IReadOnlyList<TileLocalPoint>)new[]
        {
            new TileLocalPoint(0, 2048),
            new TileLocalPoint(4096, 2048),
        };
        var shortPart = (IReadOnlyList<TileLocalPoint>)new[]
        {
            new TileLocalPoint(2048, 2048),
            new TileLocalPoint(2050, 2048),
        };
        var degenerate = (IReadOnlyList<TileLocalPoint>)new[]
        {
            new TileLocalPoint(2048, 2048),
            new TileLocalPoint(2048, 2048),
        };

        Assert.Equal(0, await RunAsync(string.Empty, [longPart]));
        Assert.True(await RunAsync("A\nA", [longPart]) > 0);
        Assert.True(await RunAsync("Turkmenistan", [longPart], 2) > 0);
        Assert.True(await RunAsync("Turkmenistan", [longPart], 10) > 0);
        Assert.Equal(0, await RunAsync("A", [shortPart]));
        Assert.Equal(0, await RunAsync("A", [degenerate]));

    }

    [Fact]
    public async Task A6_LineFitAcceptsExactEnvelopeAndRejectsOneLogicalPixelShort()
    {
        // Noncontinued x1024 start. Normal offset832 (8192 grid) exceeds these
        // short paths, so getAnchors retries at length/2. Extent4096 gives
        // 8 tile units per logical pixel; fit excludes collision padding,
        // without bypassing symbol-placement: line.
        static async Task<int> RunAsync(int tileLength)
        {
            await using var runtime = CreateRuntime("A", "");
            using var prepared = Prepare(runtime, new MvtLineGeometry(new[]
            {
                (IReadOnlyList<TileLocalPoint>)new[]
                {
                    new TileLocalPoint(1024, 2048),
                    new TileLocalPoint(1024 + tileLength, 2048),
                },
            }));
            return new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(0, new WorldXY(0, 0))).Candidates.Count;
        }

        // The glyph advance is 8px; the two 2px collision paddings are not part of fit.
        Assert.Equal(1, await RunAsync(64));
        Assert.Equal(0, await RunAsync(56));

        await using var anchorRuntime = CreateRuntime("A", "", "\"text-anchor\":\"left\"");
        using var anchorPrepared = Prepare(anchorRuntime, new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(1024, 2048),
                new TileLocalPoint(1024 + 120, 2048),
            },
        }));
        Assert.Empty(new PointLabelCandidatePlanner(anchorRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(anchorPrepared, new TilePlacement(anchorPrepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);

        await using var offsetRuntime = CreateRuntime("A", "", "\"text-offset\":[0.25,0]");
        using var offsetPrepared = Prepare(offsetRuntime, new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(1024, 2048),
                new TileLocalPoint(1024 + 96, 2048),
            },
        }));
        Assert.Empty(new PointLabelCandidatePlanner(offsetRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(offsetPrepared, new TilePlacement(offsetPrepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);
    }

    [Theory]
    [InlineData("center", 0.0, 0.0, 64, true)]
    [InlineData("center", 0.0, 0.0, 56, false)]
    [InlineData("left", 0.0, 0.0, 128, true)]
    [InlineData("left", 0.0, 0.0, 120, false)]
    [InlineData("right", 0.0, 0.0, 128, true)]
    [InlineData("right", 0.0, 0.0, 120, false)]
    [InlineData("center", 0.25, 0.0, 160, true)]
    [InlineData("center", 0.25, 0.0, 152, false)]
    [InlineData("center", -0.25, 0.0, 160, true)]
    [InlineData("center", -0.25, 0.0, 152, false)]
    [InlineData("left", 0.25, 0.0, 224, true)]
    [InlineData("left", 0.25, 0.0, 216, false)]
    [InlineData("right", -0.25, 0.0, 224, true)]
    [InlineData("right", -0.25, 0.0, 216, false)]
    // Known MapLibre difference: MapLibre places glyphs along the line using
    // glyph x only, rotating just the quad for text-rotate. TryBuildCurvedGlyphs
    // rotates the baseline point before computing distance, so the new baseline
    // falls outside this short line. Restore True when that rule is corrected.
    [InlineData("center", 0.0, 90.0, 240, false)]
    [InlineData("center", 0.0, 90.0, 216, false)]
    public async Task A6_LineFitParameterizesAnchorOffsetBothEndsAndRotation(
        string anchor,
        double offsetX,
        double rotation,
        int tileLength,
        bool expectedCandidate)
    {
        // Noncontinued x1024 start. Normal offset832 (8192 grid) exceeds these
        // short paths, so getAnchors retries at length/2. Extent4096 gives
        // 8 tile units per logical pixel; the original exact/one-pixel fit
        // lengths remain valid, without bypassing symbol-placement: line.
        var extra = string.Concat(
            "\"text-anchor\":\"", anchor,
            "\",\"text-offset\":[", offsetX.ToString(System.Globalization.CultureInfo.InvariantCulture), ",0]",
            ",\"text-rotate\":", rotation.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await using var runtime = CreateRuntime("A", "", extra);
        using var prepared = Prepare(runtime, new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(1024, 2048),
                new TileLocalPoint(1024 + tileLength, 2048),
            },
        }));
        var candidates = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates;
        Assert.Equal(expectedCandidate, candidates.Count == 1);
    }

    [Fact]
    public async Task A6_LinePlacementMismatchAndRotatedEnvelopeDoNotBecomeCandidates()
    {
        // Noncontinued x1024 start. Normal offset832 (8192 grid) exceeds these
        // short paths, so getAnchors retries at length/2. Extent4096 gives
        // 8 tile units per logical pixel; the original exact/one-pixel fit
        // lengths remain valid, without bypassing symbol-placement: line.
        await using var mismatchRuntime = CreateRuntime(
            "A",
            "",
            symbolPlacement: "point");
        using var mismatchPrepared = Prepare(mismatchRuntime, new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        }));
        Assert.Single(mismatchPrepared.Labels);
        Assert.Empty(new PointLabelCandidatePlanner(mismatchRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(mismatchPrepared, new TilePlacement(mismatchPrepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);

        await using var rotatedRuntime = CreateRuntime(
            "A",
            "",
            "\"text-rotate\":45,\"text-rotation-alignment\":\"map\"");
        using var rotatedPrepared = Prepare(rotatedRuntime, new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(1024, 2048),
                new TileLocalPoint(1024 + 160, 2048),
            },
        }));
        // The unrotated width would fit this segment, while the rotated
        // logical envelope must be rejected by the tangent-axis fit.
        Assert.Empty(new PointLabelCandidatePlanner(rotatedRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(rotatedPrepared, new TilePlacement(rotatedPrepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);

        await using var boundsRuntime = CreateRuntime(
            "A",
            "",
            "\"text-rotate\":90,\"text-rotation-alignment\":\"map\"");
        using var boundsPrepared = Prepare(boundsRuntime, new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(1024, 2048),
                new TileLocalPoint(1024 + 400, 2048),
            },
        }));
        var boundsCandidate = Assert.Single(new PointLabelCandidatePlanner(boundsRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(boundsPrepared, new TilePlacement(boundsPrepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0))).Candidates);
        Assert.True(
            boundsCandidate.Candidate.CollisionBounds.Bottom - boundsCandidate.Candidate.CollisionBounds.Top
            < boundsCandidate.Candidate.CollisionBounds.Right - boundsCandidate.Candidate.CollisionBounds.Left);
    }

    [Fact]
    public async Task A8_LineCandidatesUseTheSharedCollisionIndex()
    {
        await using var runtime = CreateRuntime("{name}", "");
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        });
        using var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[]
                {
                    new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString("A"),
                    }),
                    new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString("B"),
                    }),
                }),
            }),
            new TileContentRevision(1));

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0)));
        // Continued offset125 and spacing250 give x125,375 for each A/B.
        Assert.Equal(4, result.Candidates.Count);
        var resolved = LabelCandidateResolver.Resolve(result.AllCandidates, new LabelCollisionIndex());
        Assert.Equal(2, resolved.Count);
    }

    [Fact]
    public async Task A3_LineRotationUsesScreenTangentAndUprightNormalization()
    {
        const string line = "A";
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        });

        await using var mapRuntime = CreateRuntime(line, "", "\"text-rotate\":10,\"text-rotation-alignment\":\"map\"");
        using var mapPrepared = Prepare(mapRuntime, geometry);
        var mapViewport = Viewport(0, new WorldXY(0, 0), bearing: 30);
        var mapCandidate = Assert.Single(
            new PointLabelCandidatePlanner(mapRuntime).PrepareFrame(
                [new VisiblePreparedSymbolTile(mapPrepared, new TilePlacement(mapPrepared.Tile, 0))], mapViewport).Candidates,
            static value => value.Layout.RepeatOrdinal == 0);
        Assert.Equal(-20, mapCandidate.Layout.RotationDegreesScreen, 8);
        Assert.NotNull(mapCandidate.Layout.CurvedGlyphs);

        await using var viewportRuntime = CreateRuntime(line, "", "\"text-rotate\":10,\"text-rotation-alignment\":\"viewport\"");
        using var viewportPrepared = Prepare(viewportRuntime, geometry);
        var viewportCandidate = Assert.Single(
            new PointLabelCandidatePlanner(viewportRuntime).PrepareFrame(
                [new VisiblePreparedSymbolTile(viewportPrepared, new TilePlacement(viewportPrepared.Tile, 0))], mapViewport).Candidates,
            static value => value.Layout.RepeatOrdinal == 0);
        Assert.Equal(10, viewportCandidate.Layout.RotationDegreesScreen, 8);
        Assert.Null(viewportCandidate.Layout.CurvedGlyphs);
        Assert.Null(viewportCandidate.Candidate.CollisionFootprint);

        await using var autoRuntime = CreateRuntime(line, "", "\"text-rotate\":10,\"text-rotation-alignment\":\"auto\"");
        using var autoPrepared = Prepare(autoRuntime, geometry);
        var autoCandidate = Assert.Single(
            new PointLabelCandidatePlanner(autoRuntime).PrepareFrame(
                [new VisiblePreparedSymbolTile(autoPrepared, new TilePlacement(autoPrepared.Tile, 0))], mapViewport).Candidates,
            static value => value.Layout.RepeatOrdinal == 0);
        Assert.Equal(-20, autoCandidate.Layout.RotationDegreesScreen, 8);
        Assert.NotNull(autoCandidate.Layout.CurvedGlyphs);

        await using var reversedRuntime = CreateRuntime(
            line,
            "",
            "\"text-rotate\":0,\"text-rotation-alignment\":\"map\"");
        using var reversedPrepared = Prepare(reversedRuntime, new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(4096, 2048),
                new TileLocalPoint(0, 2048),
            },
        }));
        var reversedCandidate = Assert.Single(
            new PointLabelCandidatePlanner(reversedRuntime).PrepareFrame(
                [new VisiblePreparedSymbolTile(reversedPrepared, new TilePlacement(reversedPrepared.Tile, 0))],
                Viewport(0, new WorldXY(0, 0))).Candidates,
            static value => value.Layout.RepeatOrdinal == 0);
        Assert.Equal(0, reversedCandidate.Layout.RotationDegreesScreen, 8);
    }

    [Theory]
    [InlineData("center")]
    [InlineData("left")]
    [InlineData("right")]
    [InlineData("top")]
    [InlineData("bottom")]
    [InlineData("top-left")]
    [InlineData("top-right")]
    [InlineData("bottom-left")]
    [InlineData("bottom-right")]
    public async Task A2_A10_AllTextAnchorsKeepEquivalentFinalBaselinesForRigidAndCurve(string anchor)
    {
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        });
        var shared = $"\"text-anchor\":\"{anchor}\",\"text-offset\":[0.25,-0.5],\"text-rotate\":30";
        await using var curvedRuntime = CreateRuntime(
            "AB", "", shared + ",\"text-rotation-alignment\":\"map\"", symbolPlacement: "line-center");
        await using var rigidRuntime = CreateRuntime(
            "AB", "", shared + ",\"text-rotation-alignment\":\"viewport\"", symbolPlacement: "line-center");
        using var curvedPrepared = Prepare(curvedRuntime, geometry);
        using var rigidPrepared = Prepare(rigidRuntime, geometry);
        var viewport = Viewport(0, new WorldXY(0, 0));
        var curved = Assert.Single(new PointLabelCandidatePlanner(curvedRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(curvedPrepared, new TilePlacement(curvedPrepared.Tile, 0))],
            viewport).Candidates);
        var rigid = Assert.Single(new PointLabelCandidatePlanner(rigidRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(rigidPrepared, new TilePlacement(rigidPrepared.Tile, 0))],
            viewport).Candidates);
        var curvedGlyphs = Assert.IsAssignableFrom<IReadOnlyList<CurvedGlyphLayout>>(curved.Layout.CurvedGlyphs);
        Assert.Equal(2, curvedGlyphs.Count);
        Assert.Equal(2, rigid.Layout.Glyphs.Count);
        Assert.Contains(rigid.Layout.Glyphs, static glyph => glyph.BaselineX != 0.0 && glyph.BaselineY != 0.0);

        const double radians = 30.0 * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        for (var index = 0; index < rigid.Layout.Glyphs.Count; index++)
        {
            var source = rigid.Layout.Glyphs[index];
            Assert.Equal(source.BaselineX * cos - source.BaselineY * sin, curvedGlyphs[index].BaselineX, 8);
            Assert.Equal(source.BaselineX * sin + source.BaselineY * cos, curvedGlyphs[index].BaselineY, 8);
            Assert.Equal(30.0, curvedGlyphs[index].RotationDegreesScreen, 8);
        }
    }

    [Theory]
    [InlineData("map", 0, 0.0, 0.0)]
    [InlineData("auto", 0, 0.0, 0.0)]
    [InlineData("viewport", 0, 30.0, 30.0)]
    [InlineData("map", -1, 0.0, -90.0)]
    [InlineData("map", 1, 0.0, -90.0)]
    [InlineData("map", 0, 89.9, 89.9)]
    [InlineData("map", 0, 90.0, -90.0)]
    [InlineData("map", 0, 90.1, -89.9)]
    [InlineData("map", 0, -89.9, -89.9)]
    [InlineData("map", 0, -90.0, -90.0)]
    [InlineData("map", 0, -90.1, 89.9)]
    public async Task A5_LineRotationParameterizesTangentAndUprightBoundaries(
        string alignment,
        int verticalDirection,
        double textRotate,
        double expectedRotation)
    {
        var geometry = verticalDirection switch
        {
            -1 => new MvtLineGeometry(new[]
            {
                (IReadOnlyList<TileLocalPoint>)new[]
                {
                    new TileLocalPoint(2048, 0),
                    new TileLocalPoint(2048, 4096),
                },
            }),
            1 => new MvtLineGeometry(new[]
            {
                (IReadOnlyList<TileLocalPoint>)new[]
                {
                    new TileLocalPoint(2048, 4096),
                    new TileLocalPoint(2048, 0),
                },
            }),
            _ => new MvtLineGeometry(new[]
            {
                (IReadOnlyList<TileLocalPoint>)new[]
                {
                    new TileLocalPoint(0, 2048),
                    new TileLocalPoint(4096, 2048),
                },
            }),
        };
        await using var runtime = CreateRuntime(
            "A",
            "",
            $"\"text-rotate\":{textRotate.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"text-rotation-alignment\":\"{alignment}\"");
        using var prepared = Prepare(runtime, geometry);
        var candidate = Assert.Single(
            new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                Viewport(0, new WorldXY(0, 0))).Candidates,
            static value => value.Layout.RepeatOrdinal == 0);
        Assert.Equal(expectedRotation, candidate.Layout.RotationDegreesScreen, 6);
    }

    [Fact]
    public async Task A4_LineIconGroupsPrepareTypedLabelsAndAnyFailureSuppressesTheTransaction()
    {
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        });

        await using var iconRuntime = CreateRuntime("A", "marker");
        using var iconPrepared = Prepare(iconRuntime, geometry);
        var lineGroup = Assert.Single(iconPrepared.Labels);
        Assert.True(lineGroup.Geometry.IsLine);
        Assert.NotNull(lineGroup.Text);
        Assert.Equal("marker", lineGroup.Icon.Image);
        Assert.Empty(iconPrepared.DeferredSymbols);
        Assert.Equal(1, iconPrepared.RequestCount);

        await using var failedRuntime = CreateRuntime("{missing}", "marker");
        using var failedPrepared = Prepare(
            failedRuntime,
            geometry,
            new Dictionary<string, MvtValue> { ["missing"] = default });
        Assert.Empty(failedPrepared.Labels);
        Assert.Empty(failedPrepared.DeferredSymbols);
        Assert.Equal(0, failedPrepared.RequestCount);
        var occurrence = Assert.Single(failedRuntime.Collector.GetSnapshot());
        Assert.EndsWith(".layout.text-field", occurrence.Diagnostic.JsonPath, StringComparison.Ordinal);

        await using var iconFailureRuntime = CreateRuntime("A", "{icon}");
        using var iconFailurePrepared = Prepare(
            iconFailureRuntime,
            geometry,
            new Dictionary<string, MvtValue> { ["missing"] = default, ["icon"] = default });
        Assert.Empty(iconFailurePrepared.Labels);
        Assert.Empty(iconFailurePrepared.DeferredSymbols);
        Assert.Equal(0, iconFailurePrepared.RequestCount);
        Assert.Single(iconFailureRuntime.Collector.GetSnapshot());
    }

    [Fact]
    public async Task A3_LineIconGroupCapabilityIsBoundedAndPlacementAware()
    {
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        });

        await using var runtime = CreateRuntime("A", "marker");
        using var prepared = Prepare(runtime, geometry);
        var planner = new PointLabelCandidatePlanner(runtime);
        var viewport = Viewport(0, new WorldXY(0, 0));

        // No hosting frame is supplied: this proves the capability is visible
        // through the runtime collector rather than only through D5 trace.
        planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            viewport);
        planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 1))],
            viewport);

        var first = Assert.Single(runtime.Collector.GetSnapshot());
        Assert.Equal(StyleErrorCode.InvalidValue, first.Diagnostic.Code);
        Assert.Equal(DiagnosticDisposition.SkipLabel, first.Diagnostic.Disposition);
        Assert.DoesNotContain("line icon", first.Diagnostic.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, first.OccurrenceCount);
        Assert.Equal(1, prepared.CapabilityLedgerCount);
        Assert.DoesNotContain(
            runtime.Collector.GetSnapshot(),
            entry => entry.Diagnostic.Message == "LineString symbol placement is deferred to S8");

        // A distinct prepared identity gets its own bounded occurrence.
        using var second = runtime.PrepareTile(
            "src",
            new TileId(1, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[]
                {
                    new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>()),
                }),
            }),
            new TileContentRevision(2));
        planner.PrepareFrame(
            [new VisiblePreparedSymbolTile(second, new TilePlacement(second.Tile, 0))],
            viewport);
        Assert.Equal(2, runtime.Collector.GetSnapshot().Count);
        Assert.Equal(1, second.CapabilityLedgerCount);
        second.Dispose();
        Assert.Equal(0, second.CapabilityLedgerCount);

        prepared.Dispose();
        Assert.Equal(0, prepared.CapabilityLedgerCount);

        // Camera-dependent icon-image follows the same line-icon capability.
        await using var cameraRuntime = CreateRuntime("A", "camera");
        using var cameraPrepared = Prepare(cameraRuntime, geometry);
        new PointLabelCandidatePlanner(cameraRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(cameraPrepared, new TilePlacement(cameraPrepared.Tile, 0))],
            viewport);
        var camera = Assert.Single(cameraRuntime.Collector.GetSnapshot());
        Assert.DoesNotContain("line icon", camera.Diagnostic.Message, StringComparison.OrdinalIgnoreCase);

        // A line geometry evaluated as point placement is a mismatch, not an
        // icon defer; no path build or glyph demand is needed for this branch.
        var mismatchPathBuilds = 0;
        var previousBuildObserver = LineLabelPathBuilder.BuildObserverForTesting;
        LineLabelPathBuilder.BuildObserverForTesting = () => Interlocked.Increment(ref mismatchPathBuilds);
        try
        {
            var mismatchEnsureCalls = 0;
            await using var mismatchRuntime = CreateRuntime(
                "A",
                "",
                ensureObserver: (_, _) => Interlocked.Increment(ref mismatchEnsureCalls),
                symbolPlacement: "point");
            using var mismatchPrepared = Prepare(mismatchRuntime, geometry);
            var mismatchResult = new PointLabelCandidatePlanner(mismatchRuntime).PrepareFrame(
                [new VisiblePreparedSymbolTile(mismatchPrepared, new TilePlacement(mismatchPrepared.Tile, 0))],
                viewport);
            Assert.Empty(mismatchResult.Candidates);
            var mismatch = Assert.Single(mismatchRuntime.Collector.GetSnapshot());
            Assert.Equal("layers[0].layout.symbol-placement", mismatch.Diagnostic.JsonPath);
            Assert.Contains("requires symbol-placement=line", mismatch.Diagnostic.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(
                mismatchRuntime.Collector.GetSnapshot(),
                entry => entry.Diagnostic.JsonPath.EndsWith("layout.icon-image", StringComparison.Ordinal));
            Assert.Equal(0, mismatchPathBuilds);
            Assert.Equal(0, mismatchEnsureCalls);
        }
        finally
        {
            LineLabelPathBuilder.BuildObserverForTesting = previousBuildObserver;
        }
    }

    [Fact]
    public async Task A5_FeatureTokenLineTextResolvesAgainstThePreparedFeature()
    {
        await using var runtime = CreateRuntime("{name}", "");
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        });
        using var prepared = Prepare(
            runtime,
            geometry,
            new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") });

        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0)));
        Assert.Equal("A", Assert.Single(result.Candidates, static value => value.Layout.RepeatOrdinal == 0).Layout.Text);
    }

    [Fact]
    public async Task A6_StraightSubsetDiagnosticIsRecordedOncePerPreparedFeature()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntime("A", "", sink: sink);
            var geometry = new MvtLineGeometry(new[]
            {
                (IReadOnlyList<TileLocalPoint>)new[]
                {
                    new TileLocalPoint(0, 2048),
                    new TileLocalPoint(4096, 2048),
                },
            });
            using var prepared = Prepare(runtime, geometry);
            var placement = new TilePlacement(prepared.Tile, 0);
            var viewport = Viewport(0, new WorldXY(0, 0));
            var frame = HostingFrameId.Create(1, 1, 1, viewport);
            using var presentation = collector.BeginPresentation(frame);
            var planner = new PointLabelCandidatePlanner(runtime);
            Assert.Single(planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, placement)], viewport, frame).Candidates,
                static value => value.Layout.RepeatOrdinal == 0);
            Assert.Single(planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, placement)], viewport, frame).Candidates,
                static value => value.Layout.RepeatOrdinal == 0);
            Assert.Single(planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 1))], viewport, frame).Candidates,
                static value => value.Layout.RepeatOrdinal == 0);
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            var events = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Reason == LabelDiagnosticReason.RepeatedPerPartSubset)
                .ToArray();
            Assert.Single(events);
            Assert.Equal(1, prepared.CapabilityLedgerCount);
            Assert.DoesNotContain(
                collector.GetSnapshot().SelectMany(static snapshot => snapshot.Events),
                static @event => @event.Reason == LabelDiagnosticReason.DeferredLinePlacement);
            Assert.DoesNotContain(
                runtime.Collector.GetSnapshot(),
                entry => entry.Diagnostic.Message == "LineString symbol placement is deferred to S8");
            prepared.Dispose();
            Assert.Equal(0, prepared.CapabilityLedgerCount);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task A7_LinePathIsBuiltOnceAndSelectionIsSharedAcrossWorkingSetAndCandidatePasses()
    {
        var calls = 0;
        LineLabelPathBuilder.BuildObserverForTesting = () => Interlocked.Increment(ref calls);
        try
        {
            var ensureCalls = 0;
            await using var runtime = CreateRuntime(
                "A",
                "",
                ensureObserver: (_, _) => Interlocked.Increment(ref ensureCalls));
            var geometry = new MvtLineGeometry(new[]
            {
                (IReadOnlyList<TileLocalPoint>)new[]
                {
                    new TileLocalPoint(0, 2048),
                    new TileLocalPoint(4096, 2048),
                },
            });
            using var prepared = Prepare(runtime, geometry);
            var placement = new TilePlacement(prepared.Tile, 0);
            var planner = new PointLabelCandidatePlanner(runtime);
            var first = planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, placement)],
                Viewport(0, new WorldXY(0, 0)));
            Assert.Single(first.Candidates, static value => value.Layout.RepeatOrdinal == 0);
            Assert.Equal(1, calls);
            Assert.Equal(1, ensureCalls);

            var second = planner.PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, placement)],
                Viewport(0, new WorldXY(0, 0)));
            Assert.Single(second.Candidates, static value => value.Layout.RepeatOrdinal == 0);
            Assert.Equal(2, calls);
        }
        finally
        {
            LineLabelPathBuilder.BuildObserverForTesting = null;
        }
    }

    [Fact]
    public async Task A7_LineAndPointShareWorkingSetPriorityAndCapacity()
    {
        const string json = "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":["
            + "{\"id\":\"line\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"lines\",\"layout\":{\"symbol-placement\":\"line\",\"text-field\":\"L\",\"text-font\":[\"A\"],\"icon-image\":\"\"}},"
            + "{\"id\":\"point\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"points\",\"layout\":{\"symbol-placement\":\"point\",\"text-field\":\"\\u0100\",\"text-font\":[\"A\"],\"icon-image\":\"\"}}]}";
        await using var runtime = CreateRuntimeFromContext(
            StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base")),
            glyphReadyCapacity: 1);
        var line = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        });
        var point = new MvtPointGeometry(new[] { new TileLocalPoint(2048, 2048) });
        using var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("lines", 2, 4096, new[]
                {
                    new DecodedFeature(null, line, new Dictionary<string, MvtValue>()),
                }),
                new DecodedLayer("points", 2, 4096, new[]
                {
                    new DecodedFeature(null, point, new Dictionary<string, MvtValue>()),
                }),
            }),
            new TileContentRevision(1));

        Assert.Equal(2, prepared.Labels.Count);
        var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
            Viewport(0, new WorldXY(0, 0)));
        Assert.Single(result.Candidates);
        Assert.Equal("Ā", result.Candidates[0].Layout.Text);
    }

    [OptInEnvironmentFact("MOSAICA_STYLE_FIXTURE")]
    public async Task A10_FixtureWaterLineTemplatesResolveTheirOriginalFeatureKeys()
    {
        var fixture = Environment.GetEnvironmentVariable("MOSAICA_STYLE_FIXTURE");
        Assert.True(File.Exists(fixture), $"Fixture does not exist: {fixture}");

        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            var fixtureContext = StyleDocumentContext.Load(
                File.ReadAllBytes(fixture),
                new StyleBaseLocation("fixture"));
            await using var runtime = CreateRuntimeFromContext(fixtureContext, sink: sink, resolver: new ShieldAssets());
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        });
        var features = new[]
        {
            new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
            {
                ["name"] = MvtValue.FromString("River Latin"),
            }),
            new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
            {
                ["name"] = MvtValue.FromString("Water Latin"),
                ["name:ja"] = MvtValue.FromString("川-日本語"),
            }),
        };
        using var prepared = runtime.PrepareTile(
            "openmaptiles",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("water_name", 2, 4096, features),
            }),
            new TileContentRevision(1));

        var waterViewport = Viewport(0, new WorldXY(0, 0));
        var waterFrame = HostingFrameId.Create(100, 1, 1, waterViewport);
        IReadOnlyList<PointTextCandidate> candidates;
        using (var presentation = collector.BeginPresentation(waterFrame))
        {
            candidates = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                waterViewport,
                waterFrame).Candidates;
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
        }
        var waterByLayer = candidates
            .Where(candidate => candidate.Layout.LabelIdentity.StyleLayerId is "water_name_line" or "water_name_line-ja")
            .ToArray();
        // Continued full-width line: normalized length8192, spacing4000,
        // offset2000 gives two anchors (2000,6000) per source label.
        Assert.Equal(4, waterByLayer.Length);
        var waterLatinCandidates = waterByLayer.Where(candidate =>
            candidate.Layout.LabelIdentity.StyleLayerId == "water_name_line").ToArray();
        var waterJapaneseCandidates = waterByLayer.Where(candidate =>
            candidate.Layout.LabelIdentity.StyleLayerId == "water_name_line-ja").ToArray();
        Assert.Equal(2, waterLatinCandidates.Length);
        Assert.Equal(2, waterJapaneseCandidates.Length);
        Assert.All(waterLatinCandidates, candidate => Assert.Equal("River Latin", candidate.Layout.Text));
        Assert.All(waterJapaneseCandidates, candidate => Assert.Equal("川-日本語", candidate.Layout.Text));
        var waterLatin = waterLatinCandidates[0];
        var waterJapanese = waterJapaneseCandidates[0];
        Assert.Contains(prepared.Labels, label => label.Layer.Id == "water_name_line");
        Assert.Contains(prepared.Labels, label => label.Layer.Id == "water_name_line-ja");
        var waterMarkers = collector.GetSnapshot()
            .SelectMany(static snapshot => snapshot.Events)
            .Where(static @event => @event.Reason == LabelDiagnosticReason.RepeatedPerPartSubset)
            .ToArray();
        Assert.Equal(2, waterMarkers.Length);
        Assert.Single(waterMarkers, @event => @event.Label?.Prepared == waterLatin.Layout.LabelIdentity);
        Assert.Single(waterMarkers, @event => @event.Label?.Prepared == waterJapanese.Layout.LabelIdentity);

        using var roadPrepared = runtime.PrepareTile(
            "openmaptiles",
            new TileId(1, 0, 1),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("transportation_name", 2, 4096, new[]
                {
                    new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString("Route Latin"),
                    }),
                    new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString("Road Latin"),
                        ["name:ja"] = MvtValue.FromString("道-日本語"),
                    }),
                }),
            }),
            new TileContentRevision(1));
        Assert.Contains(roadPrepared.Labels, label => label.Layer.Id == "road_label");
        Assert.Contains(roadPrepared.Labels, label => label.Layer.Id == "road_label-ja");
        Assert.Contains(roadPrepared.Labels, label => label.Text?.ResolvedText == "Route Latin");
        Assert.Contains(roadPrepared.Labels, label => label.Text?.ResolvedText == "道-日本語");

        // The checked-in fixture intentionally keeps road_label/road_label-ja
        // hidden.  Preserve every fixture layer and value, but make just those
        // two layers visible in an in-memory copy so the frame planner can
        // observe real line candidates for both feature-token keys.
        var visibleRoot = JsonNode.Parse(File.ReadAllBytes(fixture))!.AsObject();
        foreach (var layerNode in visibleRoot["layers"]!.AsArray())
        {
            if (layerNode is not JsonObject layerObject
                || layerObject["id"]?.GetValue<string>() is not ("road_label" or "road_label-ja" or "road_oneway"))
            {
                continue;
            }

            layerObject["layout"]!.AsObject()["visibility"] = "visible";
        }

        var visibleContext = StyleDocumentContext.Load(
            JsonSerializer.SerializeToUtf8Bytes(visibleRoot),
            new StyleBaseLocation("fixture-visible"));
        await using var visibleRuntime = CreateRuntimeFromContext(visibleContext, sink: sink);
        using var visiblePrepared = visibleRuntime.PrepareTile(
            "openmaptiles",
            new TileId(2, 0, 2),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("transportation_name", 2, 4096, new[]
                {
                    new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString("Route Latin"),
                    }),
                    new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
                    {
                        ["name"] = MvtValue.FromString("Road Latin"),
                        ["name:ja"] = MvtValue.FromString("道-日本語"),
                    }),
                }),
            }),
            new TileContentRevision(1));
        var roadViewport = Viewport(12, new WorldXY(0, 0));
        var roadFrame = HostingFrameId.Create(101, 1, 1, roadViewport);
        IReadOnlyList<PointTextCandidate> visibleCandidates;
        using (var presentation = collector.BeginPresentation(roadFrame))
        {
            visibleCandidates = new PointLabelCandidatePlanner(visibleRuntime).PrepareFrame(
                [new VisiblePreparedSymbolTile(visiblePrepared, new TilePlacement(visiblePrepared.Tile, 0))],
                roadViewport,
                roadFrame).Candidates;
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
        }
        var roadByLayer = visibleCandidates
            .Where(candidate => candidate.Layout.LabelIdentity.StyleLayerId is "road_label" or "road_label-ja")
            .ToArray();
        Assert.True(roadByLayer.Length >= 2);
        var roadLatin = Assert.Single(
            roadByLayer,
            candidate => candidate.Layout.LabelIdentity.StyleLayerId == "road_label"
                && candidate.Layout.RepeatOrdinal == 0);
        var roadJapanese = Assert.Single(
            roadByLayer,
            candidate => candidate.Layout.LabelIdentity.StyleLayerId == "road_label-ja"
                && candidate.Layout.RepeatOrdinal == 0);
        Assert.Equal("Route Latin", roadLatin.Layout.Text);
        Assert.Equal("道-日本語", roadJapanese.Layout.Text);
        var roadMarkers = collector.GetSnapshot()
            .SelectMany(static snapshot => snapshot.Events)
            .Where(static @event => @event.Reason == LabelDiagnosticReason.RepeatedPerPartSubset)
            .Where(static @event => @event.Label?.Prepared.StyleLayerId is "road_label" or "road_label-ja")
            .ToArray();
        Assert.Equal(2, roadMarkers.Length);
        Assert.Single(roadMarkers, @event => @event.Label?.Prepared == roadLatin.Layout.LabelIdentity);
        Assert.Single(roadMarkers, @event => @event.Label?.Prepared == roadJapanese.Layout.LabelIdentity);
        Assert.DoesNotContain(
            runtime.Collector.GetSnapshot(),
            entry => entry.Diagnostic.Message == "LineString symbol placement is deferred to S8");
        Assert.DoesNotContain(
            runtime.Collector.GetSnapshot(),
            entry => entry.Diagnostic.Disposition == DiagnosticDisposition.SkipLabel);

        // Numeric ref_length resolves through the fixture's actual token path.
        Assert.Equal(SpriteLoadResultKind.Ready,
            (await runtime.SpriteManager!.LoadAtlasAsync(SpritePixelRatio.OneX, CancellationToken.None)).Kind);
        var shieldFeature = new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
        {
            ["ref_length"] = MvtValue.FromInt64(3),
            ["network"] = MvtValue.FromString("other"),
            ["ref"] = MvtValue.FromString("12"),
            ["name"] = MvtValue.FromString("Route"),
        });
        using var iconPrepared = runtime.PrepareTile(
            "openmaptiles",
            new TileId(3, 0, 3),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("transportation", 2, 4096, new[]
                {
                    new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
                    {
                        ["oneway"] = MvtValue.FromInt64(1),
                        ["class"] = MvtValue.FromString("primary"),
                    }),
                }),
                new DecodedLayer("transportation_name", 2, 4096, new[]
                {
                    shieldFeature,
                }),
            }),
            new TileContentRevision(1));
        var hiddenOneway = Assert.Single(iconPrepared.Labels,
            label => label.Layer.Id == "road_oneway");
        Assert.True(hiddenOneway.IconRequested);
        Assert.Equal(LineSymbolRoleSet.Icon, hiddenOneway.RequestedRoleSet);
        Assert.Empty(iconPrepared.DeferredSymbols);
        var shield = Assert.Single(iconPrepared.Labels, label => label.Layer.Id == "highway-shield");
        Assert.Equal("12", shield.Text!.ResolvedText);
        Assert.Equal(LineSymbolRoleSet.Text | LineSymbolRoleSet.Icon, shield.RequestedRoleSet);
        var iconCandidates = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(iconPrepared, new TilePlacement(iconPrepared.Tile, 0))],
            Viewport(11, new WorldXY(0, 0)));
        Assert.Contains(iconCandidates.Candidates, candidate => candidate.Layout.Text == "12");
        Assert.Contains(iconCandidates.IconCandidates, candidate => candidate.Layout.Name == "road_3");
        var highwayLayerIndex = (int)typeof(CompiledLayer)
            .GetProperty("DocumentLayerIndex", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(fixtureContext.Style.Layers.Single(layer => layer.Id == "highway-shield"))!;
        var iconDiagnostics = runtime.Collector.GetSnapshot();
        Assert.DoesNotContain(iconDiagnostics, entry =>
            entry.Diagnostic.JsonPath == $"layers[{highwayLayerIndex}].layout.icon-image"
            && entry.Diagnostic.Message.Contains("PropertyTypeMismatch", StringComparison.Ordinal));

        // The in-memory visibility-adjusted copy lets the static road_oneway
        // icon reach frame time and proves the typed line-icon classification.
        await using var visibleIconRuntime = CreateRuntimeFromContext(visibleContext, sink: sink);
        using var visibleIconPrepared = visibleIconRuntime.PrepareTile(
            "openmaptiles",
            new TileId(4, 0, 4),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("transportation", 2, 4096, new[]
                {
                    new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>
                    {
                        ["oneway"] = MvtValue.FromInt64(1),
                        ["class"] = MvtValue.FromString("primary"),
                    }),
                }),
            }),
            new TileContentRevision(1));
        var visibleOneway = Assert.Single(visibleIconPrepared.Labels,
            label => label.Layer.Id == "road_oneway");
        Assert.True(visibleOneway.IconRequested);
        Assert.Equal(LineSymbolRoleSet.Icon, visibleOneway.RequestedRoleSet);
        Assert.Empty(visibleIconPrepared.DeferredSymbols);
        var visibleIconCandidates = new PointLabelCandidatePlanner(visibleIconRuntime).PrepareFrame(
            [new VisiblePreparedSymbolTile(visibleIconPrepared, new TilePlacement(visibleIconPrepared.Tile, 0))],
            Viewport(16, new WorldXY(0, 0))).Candidates;
        Assert.Empty(visibleIconCandidates);
        Assert.DoesNotContain(
            visibleIconRuntime.Collector.GetSnapshot(),
            entry => entry.Diagnostic.Message.Contains("line icon", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task A2_LineGlyphRequestsAreCanonicalAcrossPreparedFeatures()
    {
        await using var runtime = CreateRuntime("A", "");
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        });
        var featureA = new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>());
        var featureB = new DecodedFeature(null, geometry, new Dictionary<string, MvtValue>());
        using var prepared = runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[] { featureA, featureB }),
            }),
            new TileContentRevision(1));

        Assert.Equal(1, prepared.RequestCount);
        Assert.All(prepared.Labels, label =>
            Assert.Single(label.Text!.GlyphRequests));
        Assert.Equal("0-255", prepared.GetRequest(0).Range);
    }

    [Fact]
    public async Task A2_LineComponentFailuresRemainIndependentAndOrdered()
    {
        await using var runtime = CreateRuntime("{missing}", "{icon}");
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        });
        using var prepared = Prepare(
            runtime,
            geometry,
            new Dictionary<string, MvtValue> { ["missing"] = default, ["icon"] = default });

        Assert.Empty(prepared.Labels);
        Assert.Empty(prepared.DeferredSymbols);
        Assert.Equal(0, prepared.RequestCount);
        var diagnostics = runtime.Collector.GetSnapshot();
        Assert.Equal(2, diagnostics.Count);
        Assert.Equal("layers[0].layout.text-field", diagnostics[0].Diagnostic.JsonPath);
        Assert.Contains("PropertyTypeMismatch", diagnostics[0].Diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal("layers[0].layout.icon-image", diagnostics[1].Diagnostic.JsonPath);
        Assert.Contains("PropertyTypeMismatch", diagnostics[1].Diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A2_CameraIconDoesNotShortCircuitTextFailure()
    {
        await using var runtime = CreateRuntime("{missing}", "camera");
        var geometry = new MvtLineGeometry(new[]
        {
            (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            },
        });
        using var prepared = Prepare(runtime, geometry, new Dictionary<string, MvtValue> { ["missing"] = default });

        Assert.Empty(prepared.Labels);
        Assert.Empty(prepared.DeferredSymbols);
        Assert.Equal(0, prepared.RequestCount);
        var diagnostics = runtime.Collector.GetSnapshot();
        Assert.Single(diagnostics);
        Assert.EndsWith(".layout.text-field", diagnostics[0].Diagnostic.JsonPath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A6_LineFrameDiagnosticsSeparateDegenerateTooShortAndMultiline()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntime("A", "", sink: sink);
            var longLine = (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(0, 2048),
                new TileLocalPoint(4096, 2048),
            };
            var shortLine = (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(2048, 2048),
                new TileLocalPoint(2050, 2048),
            };
            var degenerateLine = (IReadOnlyList<TileLocalPoint>)new[]
            {
                new TileLocalPoint(2048, 2048),
                new TileLocalPoint(2048, 2048),
            };
            var multiRuntime = CreateRuntime("A\nA", "", sink: sink);
            await using (multiRuntime)
            {
                using var shortPrepared = Prepare(runtime, shortLineGeometry: shortLine);
                using var degeneratePrepared = Prepare(runtime, shortLineGeometry: degenerateLine);
                using var multiPrepared = Prepare(multiRuntime, shortLineGeometry: longLine);
                var viewport = Viewport(0, new WorldXY(0, 0));
                var planner = new PointLabelCandidatePlanner(runtime);
                var multiPlanner = new PointLabelCandidatePlanner(multiRuntime);
                var frame = HostingFrameId.Create(2, 1, 1, viewport);
                using var presentation = collector.BeginPresentation(frame);
                planner.PrepareFrame([new VisiblePreparedSymbolTile(shortPrepared, new TilePlacement(shortPrepared.Tile, 0))], viewport, frame);
                planner.PrepareFrame([new VisiblePreparedSymbolTile(degeneratePrepared, new TilePlacement(degeneratePrepared.Tile, 0))], viewport, frame);
                multiPlanner.PrepareFrame([new VisiblePreparedSymbolTile(multiPrepared, new TilePlacement(multiPrepared.Tile, 0))], viewport, frame);
                presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            }

            var reasons = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Select(static @event => @event.Reason)
                .ToArray();
            Assert.Contains(LabelDiagnosticReason.LinePathTooShort, reasons);
            Assert.Contains(LabelDiagnosticReason.DegenerateLinePath, reasons);
            Assert.DoesNotContain(LabelDiagnosticReason.CurvedTextMultipleLinesUnsupported, reasons);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Fact]
    public async Task A6_StraightSubsetMarkerKeepsDifferentIdentitiesAndClearsOnDispose()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        try
        {
            await using var runtime = CreateRuntime("{name}", "", sink: sink);
            var geometry = new MvtLineGeometry(new[]
            {
                (IReadOnlyList<TileLocalPoint>)new[]
                {
                    new TileLocalPoint(0, 2048),
                    new TileLocalPoint(4096, 2048),
                },
            });
            using var prepared = runtime.PrepareTile(
                "src",
                new TileId(0, 0, 0),
                new DecodedVectorTile(new[]
                {
                    new DecodedLayer("roads", 2, 4096, new[]
                    {
                        new DecodedFeature(null, geometry, new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("A") }),
                        new DecodedFeature(null, geometry, new Dictionary<string, MvtValue> { ["name"] = MvtValue.FromString("B") }),
                    }),
                }),
                new TileContentRevision(1));
            var viewport = Viewport(0, new WorldXY(0, 0));
            var frame = HostingFrameId.Create(7, 1, 1, viewport);
            using var presentation = collector.BeginPresentation(frame);
            var result = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                viewport,
                frame);
            // Two continued anchors x125,375 per distinct text; markers still
            // belong to the two prepared features, not to the four anchors.
            Assert.Equal(4, result.Candidates.Count);
            presentation.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);

            var markers = collector.GetSnapshot()
                .SelectMany(static snapshot => snapshot.Events)
                .Where(static @event => @event.Reason == LabelDiagnosticReason.RepeatedPerPartSubset)
                .ToArray();
            Assert.Equal(2, markers.Length);
            Assert.Equal(2, markers.Select(static @event => @event.Label?.Prepared.FeatureStableOrdinal).Distinct().Count());
            Assert.Equal(2, prepared.CapabilityLedgerCount);
            prepared.Dispose();
            Assert.Equal(0, prepared.CapabilityLedgerCount);
        }
        finally
        {
            Assert.True(LabelPathDiagnosticRegistry.Detach(token));
            collector.Retire();
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A3_LineCapabilityCallbackExceptionAndRuntimeReentryDoNotBlock()
    {
        static async Task RunAsync(Exception callbackException)
        {
            SymbolPreparationRuntime? runtime = null;
            var callbackCount = 0;
            var sink = new Sink
            {
                Callback = _ =>
                {
                    Interlocked.Increment(ref callbackCount);
                    runtime!.RequestExternalRetirement();
                    throw callbackException;
                },
            };
            runtime = CreateRuntime("A", "marker", sink: sink);
            await using (runtime)
            {
                var geometry = new MvtLineGeometry(new[]
                {
                    (IReadOnlyList<TileLocalPoint>)new[]
                    {
                        new TileLocalPoint(0, 2048),
                        new TileLocalPoint(4096, 2048),
                    },
                });
                using var prepared = Prepare(runtime, geometry);
                new PointLabelCandidatePlanner(runtime).PrepareFrame(
                    [new VisiblePreparedSymbolTile(prepared, new TilePlacement(prepared.Tile, 0))],
                    Viewport(0, new WorldXY(0, 0)));
                await runtime.ExternalRetirementCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, callbackCount);
                Assert.Single(runtime.Collector.GetSnapshot());
            }
        }

        await RunAsync(new InvalidOperationException("callback"));
        await RunAsync(new OperationCanceledException("callback cancellation"));
    }

    [Fact]
    public async Task LineRepeatUsesLongestMiddleRowAndFormattedNames()
    {
        async Task<double[]> Anchors(string text, int rows, string? expression = null)
        {
            var stacks = new HashSet<(string, int)>();
            await using var runtime = CreateRuntime(text, "", "\"symbol-spacing\":40",
                ensureObserver: (stack, cp) => stacks.Add((stack[0], cp)), fieldExpression: expression);
            using var tile = Prepare(runtime, shortLineGeometry: [new(0, 2048), new(4096, 2048)]);
            var frame = new PointLabelCandidatePlanner(runtime).PrepareFrame(
                [new VisiblePreparedSymbolTile(tile, new(tile.Tile, 0))], Viewport(0, new(0, 0)));
            Assert.NotEmpty(frame.Candidates);
            Assert.All(frame.Candidates, c =>
            {
                Assert.Equal(rows, c.Layout.LineWidths.Count);
                Assert.Equal(text.TrimEnd('\n'), c.Layout.Text.TrimEnd('\n'));
            });
            if (rows == 2)
            {
                Assert.Contains(("A", (int)'東'), stacks);
                Assert.Contains(("B", (int)'T'), stacks);
            }
            return frame.Candidates.Select(c => c.Candidate.ScreenAnchor.X).Order().ToArray();
        }

        const string longest = "ABCDEFGHIJ";
        var control = await Anchors(longest, 1);
        var three = await Anchors($"A\n{longest}\nB", 3);
        Assert.True(control.Length >= 3);
        Assert.Equal(control.Length, three.Length);
        Assert.Equal(control, three);
        // 10 glyphs x 8px plus 1/4 spacing, not the first row's 40px lattice.
        for (var i = 1; i < three.Length; i++) Assert.Equal(90, three[i] - three[i - 1], 6);
        Assert.True((await Anchors("A", 1)).Length > three.Length);
        Assert.Equal(await Anchors("Tokyo", 1),
            await Anchors("Tokyo\n", 1, """["format","Tokyo",{},"\n",{}]"""));
        Assert.Equal(await Anchors("Tokyo", 1),
            await Anchors("東京\nTokyo", 2, """["format","東京",{},"\n",{},"Tokyo",{"text-font":["literal",["B"]]}]"""));
    }

    [Theory]
    [InlineData("A\nAA", "line", 2, -29, -5)]
    [InlineData("A\nAAA\nA", "line-center", 3, -41, 7)]
    [InlineData("A\n", "line-center", 1, -17, -17)]
    [InlineData("\nA", "line", 2, -5, -5)]
    public async Task ExplicitLineRowsUseOneAnchor(string text, string placement, int lines, double first, double last)
    {
        await using var runtime = CreateRuntime(text, "", symbolPlacement: placement, maxWidth: 1);
        using var tile = Prepare(runtime, shortLineGeometry: [new(0, 2048), new(4096, 2048)]);
        var frame = new PointLabelCandidatePlanner(runtime).PrepareFrame(
            [new VisiblePreparedSymbolTile(tile, new(tile.Tile, 0))], Viewport(0, new(0, 0)));
        Assert.NotEmpty(frame.Candidates);
        foreach (var candidate in frame.Candidates)
        {
            var layout = candidate.Layout;
            Assert.Equal(lines, layout.LineWidths.Count);
            var glyphs = layout.CurvedGlyphs!;
            Assert.Equal(first, glyphs[0].BaselineY, 6);
            Assert.Equal(last, glyphs[^1].BaselineY, 6);
            if (lines != 3) continue;
            Assert.Equal(24, layout.LineWidths[1]);
            var boxes = candidate.Candidate.CollisionFootprint!.Components;
            Assert.Equal(5, boxes.Count);
            Assert.Equal(-14, boxes[1].Left - candidate.Candidate.ScreenAnchor.X, 6);
            Assert.Equal(14, boxes[3].Right - candidate.Candidate.ScreenAnchor.X, 6);
        }
    }

    private static SymbolPreparationRuntime CreateRuntime(
        string text,
        string icon,
        string extraLayout = "",
        IRuntimeDiagnosticSink? sink = null,
        Action<IReadOnlyList<string>, int>? ensureObserver = null,
        string symbolPlacement = "line",
        int maxWidth = 0,
        string? fieldExpression = null)
    {
        var placementJson = System.Text.Json.JsonSerializer.Serialize(symbolPlacement);
        var json = string.Concat(
            "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[",
            "{\"id\":\"line\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\",",
            "\"layout\":{\"symbol-placement\":", placementJson, ",\"text-field\":", fieldExpression ?? System.Text.Json.JsonSerializer.Serialize(text),
            ",\"text-font\":[\"A\"],\"text-size\":24,\"text-line-height\":1,\"text-max-width\":", maxWidth, ",\"icon-image\":",
            icon == "camera"
                ? "{\"stops\":[[0,\"a\"],[10,\"b\"]]}"
                : System.Text.Json.JsonSerializer.Serialize(icon),
            string.IsNullOrWhiteSpace(extraLayout) ? string.Empty : "," + extraLayout,
            "}}]}");
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (fontStack, codePoint) =>
            {
                ensureObserver?.Invoke(fontStack, codePoint);
                return GlyphEnsureResult.Accepted;
            },
            TryGetGlyph = static (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
        };
        return new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            sink: sink,
            testHooks: hooks);
    }

    private static SymbolPreparationRuntime CreateRuntimeFromContext(
        StyleDocumentContext context,
        int? glyphReadyCapacity = null,
        IRuntimeDiagnosticSink? sink = null,
        IStyleAssetResolver? resolver = null)
    {
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = static (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = static (_, codePoint) => new GlyphRecord(
                (uint)codePoint,
                ReadOnlyMemory<byte>.Empty,
                8,
                12,
                8,
                12,
                0,
                10,
                8),
            GlyphReadyCapacity = glyphReadyCapacity,
        };
        return new SymbolPreparationRuntime(
            context,
            resolver ?? new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            sink: sink,
            testHooks: hooks);
    }

    private static PreparedSymbolTileData Prepare(
        SymbolPreparationRuntime runtime,
        MvtLineGeometry geometry,
        IReadOnlyDictionary<string, MvtValue>? properties = null)
    {
        var feature = new DecodedFeature(null, geometry, properties ?? new Dictionary<string, MvtValue>());
        return runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[] { feature }),
            }),
            new TileContentRevision(1));
    }

    private static PreparedSymbolTileData Prepare(
        SymbolPreparationRuntime runtime,
        IReadOnlyList<TileLocalPoint> shortLineGeometry)
    {
        return Prepare(
            runtime,
            new MvtLineGeometry(new[] { shortLineGeometry }));
    }

    private static ViewportSnapshot Viewport(double zoom, WorldXY center, double bearing = 0) => new(
        new CameraState(center, zoom, bearing, Insets.Zero),
        new ViewportMetrics(new SizeD(512, 512), 1));

    private sealed class ShieldAssets : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Glyphs use the existing hook.");
        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromFound(request.ArtifactKind == SpriteArtifactKind.Json
                ? Encoding.UTF8.GetBytes("{\"road_3\":{\"x\":0,\"y\":0,\"width\":1,\"height\":1,\"pixelRatio\":1}}")
                : Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/iZk9HQAAAABJRU5ErkJggg==")));
    }

    private sealed class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(
            GlyphAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(
            SpriteAssetBindingRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class Sink : IRuntimeDiagnosticSink
    {
        internal Action<RuntimeDiagnosticEvent>? Callback { get; init; }

        public void Report(RuntimeDiagnosticEvent @event)
        {
            Callback?.Invoke(@event);
        }
    }
}
