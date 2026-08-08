using Mosaica.Core.Mvt;
using static Mosaica.Core.Tests.Mvt.MvtWireBuilder;

namespace Mosaica.Core.Tests.Mvt;

/// <summary>
/// MVT polygon rings are classified relative to the first ring in each feature.
/// </summary>
public class MvtPolygonWindingTests
{
    private const int Polygon = 3;

    private readonly record struct Point(int X, int Y);

    [Fact]
    public void T1_SingleNegativeRing_IsAnExterior()
    {
        var geometry = DecodePolygon(NegativeRing(0, 0));

        var polygon = Assert.Single(geometry.Polygons);
        Assert.Empty(polygon.Holes);
    }

    [Fact]
    public void T2_SinglePositiveRing_IsAnExterior()
    {
        var geometry = DecodePolygon(PositiveRing(0, 0));

        var polygon = Assert.Single(geometry.Polygons);
        Assert.Empty(polygon.Holes);
    }

    [Fact]
    public void T3_PositiveThenNegative_HasOnePolygonAndOneHole()
    {
        var geometry = DecodePolygon(PositiveRing(0, 0), NegativeRing(20, 20));

        var polygon = Assert.Single(geometry.Polygons);
        Assert.Single(polygon.Holes);
    }

    [Fact]
    public void T4_NegativeThenPositive_HasOnePolygonAndOneHole()
    {
        var geometry = DecodePolygon(NegativeRing(0, 0), PositiveRing(20, 20));

        var polygon = Assert.Single(geometry.Polygons);
        Assert.Single(polygon.Holes);
    }

    [Fact]
    public void T5_TwoNegativeRings_AreTwoExteriors()
    {
        var geometry = DecodePolygon(NegativeRing(0, 0), NegativeRing(20, 20));

        Assert.Equal(2, geometry.Polygons.Count);
        Assert.All(geometry.Polygons, polygon => Assert.Empty(polygon.Holes));
    }

    [Fact]
    public void T6_TwoPositiveRings_AreTwoExteriors()
    {
        var geometry = DecodePolygon(PositiveRing(0, 0), PositiveRing(20, 20));

        Assert.Equal(2, geometry.Polygons.Count);
        Assert.All(geometry.Polygons, polygon => Assert.Empty(polygon.Holes));
    }

    [Fact]
    public void T7_NegativePositiveNegative_StartsSecondPolygonAfterFirstHole()
    {
        var geometry = DecodePolygon(
            NegativeRing(0, 0),
            PositiveRing(20, 20),
            NegativeRing(40, 40));

        Assert.Equal(2, geometry.Polygons.Count);
        Assert.Single(geometry.Polygons[0].Holes);
        Assert.Empty(geometry.Polygons[1].Holes);
    }

    [Fact]
    public void T8_ZeroAreaRing_ThrowsGeometryError()
    {
        var exception = Assert.Throws<MvtDecodeException>(() => DecodePolygon(
            [new Point(0, 0), new Point(10, 0), new Point(20, 0)]));

        Assert.Equal(MvtDecodeStage.Geometry, exception.Stage);
        Assert.Contains("zero area", exception.Message);
    }

    [Fact]
    public void T9_RingWithFewerThanThreePoints_ThrowsGeometryError()
    {
        var exception = Assert.Throws<MvtDecodeException>(() => DecodePolygon(
            [new Point(0, 0), new Point(10, 0)]));

        Assert.Equal(MvtDecodeStage.Geometry, exception.Stage);
    }

    [Fact]
    public void T10_NegativeNegativePositive_AttachesHoleToSecondExterior()
    {
        var geometry = DecodePolygon(
            NegativeRing(0, 0),
            NegativeRing(20, 20),
            PositiveRing(40, 40));

        Assert.Equal(2, geometry.Polygons.Count);
        Assert.Empty(geometry.Polygons[0].Holes);
        Assert.Single(geometry.Polygons[1].Holes);
    }

    [Fact]
    public void T11_PositivePositiveNegative_AttachesHoleToSecondExterior()
    {
        var geometry = DecodePolygon(
            PositiveRing(0, 0),
            PositiveRing(20, 20),
            NegativeRing(40, 40));

        Assert.Equal(2, geometry.Polygons.Count);
        Assert.Empty(geometry.Polygons[0].Holes);
        Assert.Single(geometry.Polygons[1].Holes);
    }

    [Fact]
    public void BaselineIsIndependentForEachFeature()
    {
        var tile = Tile(Layer(features:
        [
            Feature(Polygon, RingWords(NegativeRing(0, 0))),
            Feature(Polygon, RingWords(PositiveRing(0, 0))),
        ]));

        var features = Assert.Single(MvtDecoder.Decode(tile).Layers).Features;
        Assert.Equal(2, features.Count);

        Assert.Empty(Assert.IsType<MvtPolygonGeometry>(features[0].Geometry).Polygons[0].Holes);
        Assert.Empty(Assert.IsType<MvtPolygonGeometry>(features[1].Geometry).Polygons[0].Holes);
    }

    private static MvtPolygonGeometry DecodePolygon(params Point[][] rings)
    {
        var tile = MvtDecoder.Decode(
            Tile(Layer(features: [Feature(Polygon, RingWords(rings))])));

        return Assert.IsType<MvtPolygonGeometry>(tile.Layers[0].Features[0].Geometry);
    }

    private static uint[] RingWords(params Point[][] rings)
    {
        var words = new List<uint>();
        var cursorX = 0;
        var cursorY = 0;

        foreach (var ring in rings)
        {
            if (ring.Length < 3)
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

                return [.. words];
            }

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

    private static Point[] PositiveRing(int x, int y) =>
    [
        new(x, y),
        new(x + 10, y),
        new(x + 10, y + 10),
    ];

    private static Point[] NegativeRing(int x, int y) =>
    [
        new(x, y),
        new(x, y + 10),
        new(x + 10, y + 10),
    ];
}
