using Mosaica.Core;
using Mosaica.Core.Mvt;
using static Mosaica.Core.Tests.Mvt.MvtWireBuilder;

namespace Mosaica.Core.Tests.Mvt;

public class MvtDecoderTests
{
    private const int Point = 1;
    private const int LineString = 2;
    private const int Polygon = 3;
    private const int Unknown = 0;

    /// <summary>Minimal geometry: move to (1,1) and emit one point.</summary>
    private static uint[] SinglePoint => [MoveTo(1), ZigZag(1), ZigZag(1)];

    private static byte[] TileWithFeature(int geomType, IEnumerable<uint> geometry, uint? extent = null) =>
        Tile(Layer(extent: extent, features: [Feature(geomType, geometry)]));

    [Fact]
    public void EmptyInput_DecodesToNoLayers()
    {
        var tile = MvtDecoder.Decode(ReadOnlySpan<byte>.Empty);

        Assert.Empty(tile.Layers);
    }

    [Fact]
    public void Layer_ExposesNameVersionAndFeatures()
    {
        var tile = MvtDecoder.Decode(
            Tile(Layer(name: "roads", features: [Feature(Point, SinglePoint)])));

        var layer = Assert.Single(tile.Layers);
        Assert.Equal("roads", layer.Name);
        Assert.Equal(2u, layer.Version);
        Assert.Single(layer.Features);
    }

    [Fact]
    public void Extent_DefaultsTo4096WhenAbsent()
    {
        var tile = MvtDecoder.Decode(TileWithFeature(Point, SinglePoint));

        Assert.Equal(4096u, Assert.Single(tile.Layers).Extent);
    }

    [Theory]
    [InlineData(256u)]
    [InlineData(2048u)]
    [InlineData(8192u)]
    [InlineData(uint.MaxValue)]
    public void Extent_IsNotFixedAt4096(uint extent)
    {
        var tile = MvtDecoder.Decode(TileWithFeature(Point, SinglePoint, extent));

        Assert.Equal(extent, Assert.Single(tile.Layers).Extent);
    }

    [Fact]
    public void Extent_Zero_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(TileWithFeature(Point, SinglePoint, extent: 0)));

        Assert.Equal(MvtDecodeStage.Layer, ex.Stage);
    }

    [Fact]
    public void Version_Missing_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(Tile(Layer(version: null, features: [Feature(Point, SinglePoint)]))));

        // Missing required fields can fail at the wire or layer stage.
        Assert.True(ex.Stage is MvtDecodeStage.Wire or MvtDecodeStage.Layer);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(3u)]
    public void Version_OtherThanTwo_Throws(uint version)
    {
        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(Tile(Layer(version: version, features: [Feature(Point, SinglePoint)]))));

        Assert.Equal(MvtDecodeStage.Layer, ex.Stage);
    }

    [Fact]
    public void Name_Missing_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(Tile(Layer(name: null, features: [Feature(Point, SinglePoint)]))));

        Assert.True(ex.Stage is MvtDecodeStage.Wire or MvtDecodeStage.Layer);
    }

    [Fact]
    public void Name_PresentButEmpty_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(Tile(Layer(name: string.Empty, features: [Feature(Point, SinglePoint)]))));

        Assert.Equal(MvtDecodeStage.Layer, ex.Stage);
    }

    [Fact]
    public void Id_AbsentAndZero_AreDistinguished()
    {
        var withoutId = MvtDecoder.Decode(
            Tile(Layer(features: [Feature(Point, SinglePoint)])));
        var withZeroId = MvtDecoder.Decode(
            Tile(Layer(features: [Feature(Point, SinglePoint, id: 0)])));

        var absent = withoutId.Layers[0].Features[0];
        var zero = withZeroId.Layers[0].Features[0];

        Assert.False(absent.HasId);
        Assert.Null(absent.Id);
        Assert.True(zero.HasId);
        Assert.Equal(0ul, zero.Id);
    }

    [Fact]
    public void UnknownGeometryType_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(TileWithFeature(Unknown, SinglePoint)));

        Assert.Equal(MvtDecodeStage.Feature, ex.Stage);
    }

    [Fact]
    public void UnknownProtobufField_IsIgnored()
    {
        // Accept unknown fields for forward compatibility.
        var feature = WithUnknownField(Feature(Point, SinglePoint), fieldNumber: 99, value: 1234);

        var tile = MvtDecoder.Decode(Tile(Layer(features: [feature])));

        Assert.Single(tile.Layers[0].Features);
    }

    // ---- Geometry ----

    [Fact]
    public void Point_SingleMoveTo_DecodesOnePoint()
    {
        var tile = MvtDecoder.Decode(TileWithFeature(Point, [MoveTo(1), ZigZag(25), ZigZag(17)]));

        var geometry = Assert.IsType<MvtPointGeometry>(tile.Layers[0].Features[0].Geometry);
        var point = Assert.Single(geometry.Points);

        Assert.Equal(25.0, point.X);
        Assert.Equal(17.0, point.Y);
    }

    [Fact]
    public void Point_MoveToWithCountAboveOne_DecodesMultiPoint()
    {
        // A MoveTo count of two or more denotes MultiPoint. Treating it as
        // LineTo would incorrectly connect separate points into a line.
        var tile = MvtDecoder.Decode(TileWithFeature(
            Point, [MoveTo(3), ZigZag(5), ZigZag(7), ZigZag(3), ZigZag(2), ZigZag(-1), ZigZag(-4)]));

        var geometry = Assert.IsType<MvtPointGeometry>(tile.Layers[0].Features[0].Geometry);

        Assert.Equal(3, geometry.Points.Count);
        Assert.Equal(new TileLocalPoint(5, 7), geometry.Points[0]);
        Assert.Equal(new TileLocalPoint(8, 9), geometry.Points[1]);   // Accumulate deltas.
        Assert.Equal(new TileLocalPoint(7, 5), geometry.Points[2]);
    }

    [Fact]
    public void Point_SecondMoveTo_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(TileWithFeature(
            Point, [MoveTo(1), ZigZag(1), ZigZag(1), MoveTo(1), ZigZag(1), ZigZag(1)])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Point_WithLineTo_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(TileWithFeature(
            Point, [MoveTo(1), ZigZag(1), ZigZag(1), LineTo(1), ZigZag(1), ZigZag(1)])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Line_SingleLine_DecodesPoints()
    {
        var tile = MvtDecoder.Decode(TileWithFeature(
            LineString, [MoveTo(1), ZigZag(2), ZigZag(2), LineTo(2), ZigZag(3), ZigZag(0), ZigZag(0), ZigZag(4)]));

        var geometry = Assert.IsType<MvtLineGeometry>(tile.Layers[0].Features[0].Geometry);
        var line = Assert.Single(geometry.Lines);

        Assert.Equal(3, line.Count);
        Assert.Equal(new TileLocalPoint(2, 2), line[0]);
        Assert.Equal(new TileLocalPoint(5, 2), line[1]);
        Assert.Equal(new TileLocalPoint(5, 6), line[2]);
    }

    [Fact]
    public void Line_MultipleLines_AreSeparated()
    {
        var tile = MvtDecoder.Decode(TileWithFeature(LineString,
        [
            MoveTo(1), ZigZag(0), ZigZag(0), LineTo(1), ZigZag(10), ZigZag(0),
            MoveTo(1), ZigZag(0), ZigZag(10), LineTo(1), ZigZag(10), ZigZag(0),
        ]));

        var geometry = Assert.IsType<MvtLineGeometry>(tile.Layers[0].Features[0].Geometry);

        Assert.Equal(2, geometry.Lines.Count);
        Assert.All(geometry.Lines, line => Assert.Equal(2, line.Count));

        // The cursor persists: the second line starts relative to the first line's end.
        Assert.Equal(new TileLocalPoint(10, 10), geometry.Lines[1][0]);
    }

    [Fact]
    public void Line_MoveToWithCountAboveOne_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(TileWithFeature(
            LineString, [MoveTo(2), ZigZag(1), ZigZag(1), ZigZag(1), ZigZag(1)])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Line_LineToWithoutMoveTo_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(TileWithFeature(
            LineString, [LineTo(1), ZigZag(1), ZigZag(1)])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    /// <summary>Clockwise triangle with positive screen area: an exterior ring.</summary>
    private static uint[] ClockwiseTriangle =>
    [
        MoveTo(1), ZigZag(0), ZigZag(0),
        LineTo(2), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(10),
        ClosePath(),
    ];

    [Fact]
    public void Polygon_SingleRing_HasExteriorAndNoHoles()
    {
        var tile = MvtDecoder.Decode(TileWithFeature(Polygon, ClockwiseTriangle));

        var geometry = Assert.IsType<MvtPolygonGeometry>(tile.Layers[0].Features[0].Geometry);
        var polygon = Assert.Single(geometry.Polygons);

        // Closure is implicit. Do not repeat the starting point.
        Assert.Equal(3, polygon.Exterior.Count);
        Assert.Empty(polygon.Holes);
    }

    [Fact]
    public void Polygon_CounterClockwiseRingAfterExterior_BecomesHole()
    {
        // A counterclockwise ring following a clockwise exterior forms a hole.
        // Do not flatten exterior rings and holes into a single list.
        var tile = MvtDecoder.Decode(TileWithFeature(Polygon,
        [
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(3), ZigZag(100), ZigZag(0), ZigZag(0), ZigZag(100), ZigZag(-100), ZigZag(0),
            ClosePath(),
            MoveTo(1), ZigZag(20), ZigZag(-80),
            LineTo(3), ZigZag(0), ZigZag(60), ZigZag(60), ZigZag(0), ZigZag(0), ZigZag(-60),
            ClosePath(),
        ]));

        var geometry = Assert.IsType<MvtPolygonGeometry>(tile.Layers[0].Features[0].Geometry);
        var polygon = Assert.Single(geometry.Polygons);

        Assert.Equal(4, polygon.Exterior.Count);
        Assert.Single(polygon.Holes);
        Assert.Equal(4, polygon.Holes[0].Count);
    }

    [Fact]
    public void Polygon_SecondExteriorRing_StartsNewPolygon()
    {
        var tile = MvtDecoder.Decode(TileWithFeature(Polygon,
        [
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(2), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(10),
            ClosePath(),
            MoveTo(1), ZigZag(100), ZigZag(100),
            LineTo(2), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(10),
            ClosePath(),
        ]));

        var geometry = Assert.IsType<MvtPolygonGeometry>(tile.Layers[0].Features[0].Geometry);

        Assert.Equal(2, geometry.Polygons.Count);
        Assert.All(geometry.Polygons, p => Assert.Empty(p.Holes));
    }

    [Fact]
    public void Polygon_HoleBeforeAnyExterior_Throws()
    {
        // Only a counterclockwise ring appears, so the hole has no exterior to belong to.
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(TileWithFeature(Polygon,
        [
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(2), ZigZag(0), ZigZag(10), ZigZag(10), ZigZag(0),
            ClosePath(),
        ])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
        Assert.Contains("interior ring", ex.Message);
    }

    [Fact]
    public void Polygon_UnclosedRing_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(TileWithFeature(Polygon,
        [
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(2), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(10),
        ])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Polygon_ZeroAreaRing_Throws()
    {
        // Three collinear points cannot define an exterior or a hole.
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(TileWithFeature(Polygon,
        [
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(2), ZigZag(10), ZigZag(0), ZigZag(10), ZigZag(0),
            ClosePath(),
        ])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
        Assert.Contains("zero area", ex.Message);
    }

    [Fact]
    public void Polygon_RingRepeatingFirstPoint_Throws()
    {
        // The specification forbids repeating the start just before closure.
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(TileWithFeature(Polygon,
        [
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(3), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(10), ZigZag(-10), ZigZag(-10),
            ClosePath(),
        ])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
        Assert.Contains("repeat", ex.Message);
    }

    [Fact]
    public void Polygon_LineToWithCountOne_Throws()
    {
        // A ring needs one MoveTo point and at least two LineTo points.
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(TileWithFeature(Polygon,
        [
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(1), ZigZag(10), ZigZag(0),
            ClosePath(),
        ])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Polygon_ClosePathDoesNotResetCursor()
    {
        // ClosePath leaves the cursor at the last explicit point for the next ring.
        var tile = MvtDecoder.Decode(TileWithFeature(Polygon,
        [
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(2), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(10),
            ClosePath(),
            // From (10,10), adding (5,5) reaches (15,15).
            MoveTo(1), ZigZag(5), ZigZag(5),
            LineTo(2), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(10),
            ClosePath(),
        ]));

        var geometry = Assert.IsType<MvtPolygonGeometry>(tile.Layers[0].Features[0].Geometry);

        Assert.Equal(2, geometry.Polygons.Count);
        Assert.Equal(new TileLocalPoint(15, 15), geometry.Polygons[1].Exterior[0]);
    }

    [Fact]
    public void Polygon_ExtremeCoordinates_ClassifyRingsCorrectly()
    {
        // Area terms can reach 2^62 and overflow a long when summed.
        // This octagon's signed area of 3.2e19 exceeds three times long.MaxValue (9.2e18).
        // Checked long arithmetic throws; unchecked overflow can reverse the sign
        // and swap exteriors with holes. Use Int128 for correct classification.
        //
        // Each edge delta fits in int (at most 2e9).
        const int m = 2_000_000_000;

        var tile = MvtDecoder.Decode(TileWithFeature(Polygon,
        [
            // Draw clockwise from (-m,-m) in screen coordinates with Y increasing down.
            MoveTo(1), ZigZag(-m), ZigZag(-m),
            LineTo(7),
            ZigZag(m), ZigZag(0),      // (0, -m)
            ZigZag(m), ZigZag(0),      // (m, -m)
            ZigZag(0), ZigZag(m),      // (m, 0)
            ZigZag(0), ZigZag(m),      // (m, m)
            ZigZag(-m), ZigZag(0),     // (0, m)
            ZigZag(-m), ZigZag(0),     // (-m, m)
            ZigZag(0), ZigZag(-m),     // (-m, 0)
            ClosePath(),
        ]));

        var geometry = Assert.IsType<MvtPolygonGeometry>(tile.Layers[0].Features[0].Geometry);
        var polygon = Assert.Single(geometry.Polygons);

        // The clockwise exterior must not turn into a hole.
        Assert.Equal(8, polygon.Exterior.Count);
        Assert.Empty(polygon.Holes);
        Assert.Equal(new TileLocalPoint(-m, -m), polygon.Exterior[0]);
    }

    [Fact]
    public void Geometry_BufferCoordinatesAreNotClamped()
    {
        // Buffered coordinates outside the tile are needed for seamless features.
        var tile = MvtDecoder.Decode(TileWithFeature(
            LineString,
            [MoveTo(1), ZigZag(-64), ZigZag(-64), LineTo(1), ZigZag(4224), ZigZag(4224)],
            extent: 4096));

        var geometry = Assert.IsType<MvtLineGeometry>(tile.Layers[0].Features[0].Geometry);
        var line = geometry.Lines[0];

        Assert.Equal(new TileLocalPoint(-64, -64), line[0]);
        Assert.Equal(new TileLocalPoint(4160, 4160), line[1]);
    }

    [Fact]
    public void Geometry_Empty_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(TileWithFeature(Point, [])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Geometry_UnknownCommand_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(TileWithFeature(Point, [Command(5, 1), ZigZag(1), ZigZag(1)])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Geometry_TruncatedParameters_Throws()
    {
        // Count is two but only one coordinate pair follows.
        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(TileWithFeature(Point, [MoveTo(2), ZigZag(1), ZigZag(1)])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Geometry_HugeCountWithFewCoordinates_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(TileWithFeature(Point, [MoveTo(1_000_000), ZigZag(1), ZigZag(1)])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Geometry_ZeroCount_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(TileWithFeature(Point, [MoveTo(0)])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Geometry_ClosePathWithCountAboveOne_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(TileWithFeature(Polygon,
        [
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(2), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(10),
            Command(7, 2),
        ])));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Geometry_CoordinateOverflow_Throws()
    {
        // Accumulate deltas beyond the int range.
        var words = new List<uint> { MoveTo(1), ZigZag(int.MaxValue), ZigZag(0) };
        words.AddRange([LineTo(1), ZigZag(int.MaxValue), ZigZag(0)]);

        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(TileWithFeature(LineString, words)));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    // ---- Attributes ----

    [Fact]
    public void Properties_AllScalarKinds_RoundTrip()
    {
        var tile = MvtDecoder.Decode(Tile(Layer(
            keys: ["s", "f", "d", "i", "u", "z", "b"],
            values:
            [
                StringValue("text"), FloatValue(1.5f), DoubleValue(2.25),
                IntValue(-7), UintValue(9), SintValue(-11), BoolValue(true),
            ],
            features: [Feature(Point, SinglePoint, tags: [0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6])])));

        var properties = tile.Layers[0].Features[0].Properties;

        Assert.Equal("text", properties["s"].StringValue);
        Assert.Equal(1.5f, properties["f"].FloatValue);
        Assert.Equal(2.25, properties["d"].DoubleValue);
        Assert.Equal(-7L, properties["i"].Int64Value);
        Assert.Equal(9ul, properties["u"].UInt64Value);
        Assert.Equal(-11L, properties["z"].SInt64Value);
        Assert.True(properties["b"].BoolValue);
    }

    [Fact]
    public void Properties_WrongAccessor_Throws()
    {
        var tile = MvtDecoder.Decode(Tile(Layer(
            keys: ["name"], values: [StringValue("x")],
            features: [Feature(Point, SinglePoint, tags: [0, 0])])));

        var value = tile.Layers[0].Features[0].Properties["name"];

        Assert.Throws<InvalidOperationException>(() => value.Int64Value);
    }

    [Fact]
    public void Properties_OddTagCount_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(Tile(Layer(
            keys: ["a"], values: [StringValue("x")],
            features: [Feature(Point, SinglePoint, tags: [0, 0, 1])]))));

        Assert.Equal(MvtDecodeStage.Tags, ex.Stage);
    }

    [Fact]
    public void Properties_KeyIndexOutOfRange_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(Tile(Layer(
            keys: ["a"], values: [StringValue("x")],
            features: [Feature(Point, SinglePoint, tags: [5, 0])]))));

        Assert.Equal(MvtDecodeStage.Tags, ex.Stage);
    }

    [Fact]
    public void Properties_ValueIndexOutOfRange_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(Tile(Layer(
            keys: ["a"], values: [StringValue("x")],
            features: [Feature(Point, SinglePoint, tags: [0, 9])]))));

        Assert.Equal(MvtDecodeStage.Tags, ex.Stage);
    }

    [Fact]
    public void Properties_RepeatedKeyIndex_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(Tile(Layer(
            keys: ["a"], values: [StringValue("x"), StringValue("y")],
            features: [Feature(Point, SinglePoint, tags: [0, 0, 0, 1])]))));

        Assert.Equal(MvtDecodeStage.Tags, ex.Stage);
    }

    [Fact]
    public void Layer_DuplicateKeyStrings_Throw()
    {
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(Tile(Layer(
            keys: ["name", "name"], values: [StringValue("x")],
            features: [Feature(Point, SinglePoint)]))));

        Assert.Equal(MvtDecodeStage.Layer, ex.Stage);
    }

    [Fact]
    public void Tile_DuplicateLayerNames_Throw()
    {
        // Specification: “A Vector Tile MUST NOT contain two or more layers whose
        // name values are byte-for-byte identical.”
        // Identical names would make source-layer references ambiguous.
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(Tile(
            Layer(name: "roads", features: [Feature(Point, SinglePoint)]),
            Layer(name: "roads", features: [Feature(Point, SinglePoint)]))));

        Assert.Equal(MvtDecodeStage.Layer, ex.Stage);
        Assert.Equal(1, ex.LayerIndex);
        Assert.Equal("roads", ex.LayerName);
    }

    [Fact]
    public void Tile_DistinctLayerNames_AreAllowed()
    {
        var tile = MvtDecoder.Decode(Tile(
            Layer(name: "roads", features: [Feature(Point, SinglePoint)]),
            Layer(name: "buildings", features: [Feature(Point, SinglePoint)])));

        Assert.Equal(2, tile.Layers.Count);
        Assert.Equal("roads", tile.Layers[0].Name);
        Assert.Equal("buildings", tile.Layers[1].Name);
    }

    [Fact]
    public void Layer_DuplicateValues_AreAllowed()
    {
        // Duplicate values affect compression, not meaning.
        var tile = MvtDecoder.Decode(Tile(Layer(
            keys: ["a", "b"], values: [StringValue("same"), StringValue("same")],
            features: [Feature(Point, SinglePoint, tags: [0, 0, 1, 1])])));

        var properties = tile.Layers[0].Features[0].Properties;

        Assert.Equal("same", properties["a"].StringValue);
        Assert.Equal("same", properties["b"].StringValue);
    }

    [Fact]
    public void Value_WithNoField_Throws()
    {
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(Tile(Layer(
            keys: ["a"], values: [[]],
            features: [Feature(Point, SinglePoint, tags: [0, 0])]))));

        Assert.Equal(MvtDecodeStage.Layer, ex.Stage);
    }

    [Fact]
    public void Value_WithMultipleFields_Throws()
    {
        var multi = StringValue("x").Concat(IntValue(5)).ToArray();

        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(Tile(Layer(
            keys: ["a"], values: [multi],
            features: [Feature(Point, SinglePoint, tags: [0, 0])]))));

        Assert.Equal(MvtDecodeStage.Layer, ex.Stage);
    }

    // ---- Diagnostics ----

    [Fact]
    public void Exception_CarriesLocation()
    {
        var ex = Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(Tile(
            Layer(name: "first", features: [Feature(Point, SinglePoint)]),
            Layer(name: "second", features:
            [
                Feature(Point, SinglePoint),
                Feature(Point, [MoveTo(0)]),
            ]))));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
        Assert.Equal(1, ex.LayerIndex);
        Assert.Equal("second", ex.LayerName);
        Assert.Equal(1, ex.FeatureIndex);
        Assert.NotNull(ex.GeometryWordIndex);
    }

    [Fact]
    public void Exception_WrapsProtobufFailure()
    {
        var ex = Assert.Throws<MvtDecodeException>(
            () => MvtDecoder.Decode(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }));

        Assert.Equal(MvtDecodeStage.Wire, ex.Stage);
        Assert.NotNull(ex.InnerException);
    }

    // ---- Read-only access ----

    [Fact]
    public void Result_CollectionsAreReadOnly()
    {
        var tile = MvtDecoder.Decode(Tile(Layer(
            keys: ["a"], values: [StringValue("x")],
            features: [Feature(Point, SinglePoint, tags: [0, 0])])));

        Assert.IsNotType<DecodedLayer[]>(tile.Layers);

        var layers = Assert.IsAssignableFrom<IList<DecodedLayer>>(tile.Layers);
        Assert.True(layers.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => layers.Add(null!));

        var features = Assert.IsAssignableFrom<IList<DecodedFeature>>(tile.Layers[0].Features);
        Assert.True(features.IsReadOnly);

        var properties = Assert.IsAssignableFrom<IDictionary<string, MvtValue>>(
            tile.Layers[0].Features[0].Properties);
        Assert.True(properties.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => properties["b"] = default);

        var points = Assert.IsAssignableFrom<IList<TileLocalPoint>>(
            ((MvtPointGeometry)tile.Layers[0].Features[0].Geometry).Points);
        Assert.True(points.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => points[0] = default);
    }

    [Fact]
    public void Options_NullOptions_Throws()
    {
        Assert.Throws<ArgumentNullException>(
            () => MvtDecoder.Decode(TileWithFeature(Point, SinglePoint), null!));
    }
}
