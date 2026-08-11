using Mosaica.Core.Mvt;
using static Mosaica.Core.Tests.Mvt.MvtWireBuilder;

namespace Mosaica.Core.Tests.Mvt;

public class MvtZeroAreaRingTests
{
    private const int Point = 1;
    private const int LineString = 2;
    private const int Polygon = 3;

    private readonly record struct PointOnTile(int X, int Y);

    [Fact]
    public void GeometryBuilderRejectsRingWithFewerThanThreePoints()
    {
        var options = MvtDecoderOptions.Default;
        var builder = new MvtGeometryBuilder(
            MvtGeometryKind.Polygon,
            MvtGeometryMode.Validate,
            options.MaxPointsPerFeature,
            new MvtBudget(options));
        var context = new MvtErrorContext(0, "test", 0);

        builder.AddPoint(0, 0, context, 0);
        builder.AddPoint(10, 0, context, 1);

        var exception = Assert.Throws<MvtDecodeException>(() => builder.CloseRing(context, 2));

        Assert.Equal(MvtDecodeStage.Geometry, exception.Stage);
        Assert.Contains("at least 3", exception.Message);
    }

    [Fact]
    public void ZeroAreaThenValidRingUsesValidRingAsExterior()
    {
        var geometry = DecodePolygon(
            ZeroAreaRing(0, 0),
            PositiveRing(30, 30));

        var polygon = Assert.Single(geometry.Polygons);
        Assert.Equal(3, polygon.Exterior.Count);
        Assert.Empty(polygon.Holes);
    }

    [Fact]
    public void ExteriorZeroOppositeSignBecomesHole()
    {
        var geometry = DecodePolygon(
            PositiveRing(0, 0),
            ZeroAreaRing(30, 30),
            NegativeRing(60, 60));

        var polygon = Assert.Single(geometry.Polygons);
        Assert.Equal(3, polygon.Exterior.Count);
        Assert.Single(polygon.Holes);
        Assert.Equal(3, polygon.Holes[0].Count);
    }

    [Fact]
    public void ExteriorZeroSameSignStartsNewExterior()
    {
        var geometry = DecodePolygon(
            PositiveRing(0, 0),
            ZeroAreaRing(30, 30),
            PositiveRing(60, 60));

        Assert.Equal(2, geometry.Polygons.Count);
        Assert.All(geometry.Polygons, polygon => Assert.Empty(polygon.Holes));
    }

    [Fact]
    public void AllZeroPolygonFeatureIsExcludedAndOtherFeaturesAndLayersRemain()
    {
        var tile = Tile(
            Layer(
                name: "land",
                features:
                [
                    Feature(Polygon, RingWords(ZeroAreaRing(0, 0)), id: 100),
                    Feature(Polygon, RingWords(PositiveRing(30, 30)), id: 101),
                    Feature(Point, [MoveTo(1), ZigZag(5), ZigZag(5)], id: 102),
                ]),
            Layer(
                name: "roads",
                features:
                [
                    Feature(
                        LineString,
                        [
                            MoveTo(1), ZigZag(0), ZigZag(0),
                            LineTo(1), ZigZag(10), ZigZag(0),
                        ],
                        id: 200),
                ]));

        var decoded = MvtDecoder.Decode(tile);

        var land = Assert.Single(decoded.Layers, layer => layer.Name == "land");
        Assert.Equal(2, land.Features.Count);
        Assert.DoesNotContain(land.Features, feature => feature.Id == 100);
        Assert.Contains(land.Features, feature => feature.Id == 101);
        Assert.Contains(land.Features, feature => feature.Id == 102);

        var polygon = Assert.IsType<MvtPolygonGeometry>(
            Assert.Single(land.Features, feature => feature.Id == 101).Geometry);
        Assert.Single(polygon.Polygons);
        Assert.DoesNotContain(land.Features, feature =>
            feature.Geometry is MvtPolygonGeometry empty && empty.Polygons.Count == 0);

        var roads = Assert.Single(decoded.Layers, layer => layer.Name == "roads");
        var line = Assert.IsType<MvtLineGeometry>(Assert.Single(roads.Features).Geometry);
        Assert.Single(line.Lines);
    }

    private static MvtPolygonGeometry DecodePolygon(params PointOnTile[][] rings)
    {
        var tile = MvtDecoder.Decode(
            Tile(Layer(features: [Feature(Polygon, RingWords(rings))])));

        return Assert.IsType<MvtPolygonGeometry>(tile.Layers[0].Features[0].Geometry);
    }

    private static uint[] RingWords(params PointOnTile[][] rings)
    {
        var words = new List<uint>();
        var cursorX = 0;
        var cursorY = 0;

        foreach (var ring in rings)
        {
            words.Add(MoveTo(1));
            words.Add(ZigZag(ring[0].X - cursorX));
            words.Add(ZigZag(ring[0].Y - cursorY));
            words.Add(LineTo((uint)(ring.Length - 1)));

            for (var i = 1; i < ring.Length; i++)
            {
                words.Add(ZigZag(ring[i].X - ring[i - 1].X));
                words.Add(ZigZag(ring[i].Y - ring[i - 1].Y));
            }

            words.Add(ClosePath());
            cursorX = ring[^1].X;
            cursorY = ring[^1].Y;
        }

        return [.. words];
    }

    private static PointOnTile[] ZeroAreaRing(int x, int y) =>
    [
        new(x, y),
        new(x + 10, y),
        new(x + 20, y),
    ];

    private static PointOnTile[] PositiveRing(int x, int y) =>
    [
        new(x, y),
        new(x + 10, y),
        new(x + 10, y + 10),
    ];

    private static PointOnTile[] NegativeRing(int x, int y) =>
    [
        new(x, y),
        new(x, y + 10),
        new(x + 10, y + 10),
    ];
}
