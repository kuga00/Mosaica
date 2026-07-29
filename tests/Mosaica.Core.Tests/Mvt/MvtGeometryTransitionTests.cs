using Mosaica.Core.Mvt;
using static Mosaica.Core.Tests.Mvt.MvtWireBuilder;

namespace Mosaica.Core.Tests.Mvt;

/// <summary>
/// Reject invalid command transitions.
/// </summary>
/// <remarks>
/// Valid sequences: Point=(MoveTo), Line=(MoveTo,LineTo)+, Polygon=(MoveTo,LineTo,ClosePath)+.
/// Skipping invalid input would silently omit features.
/// </remarks>
public class MvtGeometryTransitionTests
{
    private const int Point = 1;
    private const int LineString = 2;
    private const int Polygon = 3;

    private static byte[] TileWith(int geomType, IEnumerable<uint> geometry) =>
        Tile(Layer(features: [Feature(geomType, geometry)]));

    private static MvtDecodeException Reject(int geomType, params uint[] geometry) =>
        Assert.Throws<MvtDecodeException>(() => MvtDecoder.Decode(TileWith(geomType, geometry)));

    [Fact]
    public void Polygon_MoveToWhileRingUnclosed_Throws()
    {
        // This transition used to discard the preceding ring.
        // Never discard a malformed ring and return only the following valid one.
        var ex = Reject(Polygon,
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(2), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(10),
            // Start another ring without ClosePath.
            MoveTo(1), ZigZag(100), ZigZag(100),
            LineTo(2), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(10),
            ClosePath());

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
        Assert.Contains("unclosed", ex.Message);
        Assert.Equal(0, ex.LayerIndex);
        Assert.Equal(0, ex.FeatureIndex);
        Assert.Equal(8, ex.GeometryWordIndex);
    }

    [Fact]
    public void Polygon_MoveToImmediatelyAfterMoveTo_Throws()
    {
        var ex = Reject(Polygon,
            MoveTo(1), ZigZag(0), ZigZag(0),
            MoveTo(1), ZigZag(10), ZigZag(10));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Polygon_ClosePathImmediatelyAfterMoveTo_Throws()
    {
        var ex = Reject(Polygon,
            MoveTo(1), ZigZag(0), ZigZag(0),
            ClosePath());

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Polygon_SecondLineToWithinSameRing_Throws()
    {
        var ex = Reject(Polygon,
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(2), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(10),
            LineTo(2), ZigZag(-5), ZigZag(0), ZigZag(0), ZigZag(-5),
            ClosePath());

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
        Assert.Contains("LineTo", ex.Message);
    }

    [Fact]
    public void Polygon_ClosePathTwice_Throws()
    {
        var ex = Reject(Polygon,
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(2), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(10),
            ClosePath(),
            ClosePath());

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Polygon_EndsAfterLineToWithoutClose_Throws()
    {
        var ex = Reject(Polygon,
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(2), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(10));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
        Assert.Contains("unclosed", ex.Message);
    }

    [Fact]
    public void Line_MoveToImmediatelyAfterMoveTo_Throws()
    {
        var ex = Reject(LineString,
            MoveTo(1), ZigZag(0), ZigZag(0),
            MoveTo(1), ZigZag(10), ZigZag(10));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Line_SecondLineToWithinSameLine_Throws()
    {
        var ex = Reject(LineString,
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(1), ZigZag(10), ZigZag(0),
            LineTo(1), ZigZag(0), ZigZag(10));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
        Assert.Contains("LineTo", ex.Message);
    }

    [Fact]
    public void Line_EndsAfterMoveTo_Throws()
    {
        var ex = Reject(LineString, MoveTo(1), ZigZag(0), ZigZag(0));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Line_ClosePath_Throws()
    {
        var ex = Reject(LineString,
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(1), ZigZag(10), ZigZag(0),
            ClosePath());

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Point_ClosePath_Throws()
    {
        var ex = Reject(Point,
            MoveTo(1), ZigZag(0), ZigZag(0),
            ClosePath());

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
    }

    [Fact]
    public void Line_LineToWithZeroDelta_Throws()
    {
        // Specification: “For any pair of (dX, dY) the dX and dY MUST NOT both be 0.”
        // Segments cannot have zero length.
        var ex = Reject(LineString,
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(2), ZigZag(10), ZigZag(0), ZigZag(0), ZigZag(0));

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
        Assert.Contains("zero", ex.Message);
    }

    [Fact]
    public void Polygon_LineToWithZeroDelta_Throws()
    {
        // Keep the other points a valid triangle so zero area does not fail first.
        var ex = Reject(Polygon,
            MoveTo(1), ZigZag(0), ZigZag(0),
            LineTo(3),
            ZigZag(10), ZigZag(0),
            ZigZag(0), ZigZag(0),    // Zero-length segment.
            ZigZag(0), ZigZag(10),
            ClosePath());

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
        Assert.Contains("zero", ex.Message);
    }

    [Fact]
    public void MoveTo_WithZeroDelta_IsAllowed()
    {
        // MoveTo marks a boundary, not a segment, so it can stay in place.
        // For example, the second line can start where the first ended.
        var tile = MvtDecoder.Decode(TileWith(LineString,
        [
            MoveTo(1), ZigZag(5), ZigZag(5), LineTo(1), ZigZag(10), ZigZag(0),
            MoveTo(1), ZigZag(0), ZigZag(0), LineTo(1), ZigZag(0), ZigZag(10),
        ]));

        var geometry = Assert.IsType<MvtLineGeometry>(tile.Layers[0].Features[0].Geometry);

        Assert.Equal(2, geometry.Lines.Count);
        Assert.Equal(geometry.Lines[0][^1], geometry.Lines[1][0]);
    }

    [Theory]
    [InlineData(true)]   // X component.
    [InlineData(false)]  // Y component.
    public void Parameter_DecodingToIntMinValue_Throws(bool onX)
    {
        // Specification: “Parameter values greater than pow(2,31) - 1 or less than
        // -1 * (pow(2,31) - 1) are not supported.”
        // int.MinValue is one below the lower bound.
        const uint intMinZigZag = uint.MaxValue;  // zigzag(-2^31)

        var ex = Reject(Point,
            MoveTo(1),
            onX ? intMinZigZag : ZigZag(1),
            onX ? ZigZag(1) : intMinZigZag);

        Assert.Equal(MvtDecodeStage.Geometry, ex.Stage);
        Assert.Contains("does not support", ex.Message);
    }

    [Fact]
    public void Parameter_AtNegativeLimit_IsAllowed()
    {
        // -(2^31 - 1) is valid.
        const int limit = -(int.MaxValue);

        var tile = MvtDecoder.Decode(TileWith(Point, [MoveTo(1), ZigZag(limit), ZigZag(limit)]));

        var geometry = Assert.IsType<MvtPointGeometry>(tile.Layers[0].Features[0].Geometry);

        Assert.Equal(new Mosaica.Core.TileLocalPoint(limit, limit), geometry.Points[0]);
    }

    [Fact]
    public void Polygon_ValidSequenceOfTwoRings_Succeeds()
    {
        // Transition checks must not reject valid input.
        var tile = MvtDecoder.Decode(TileWith(Polygon,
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
    }

    [Fact]
    public void Line_ValidSequenceOfTwoLines_Succeeds()
    {
        var tile = MvtDecoder.Decode(TileWith(LineString,
        [
            MoveTo(1), ZigZag(0), ZigZag(0), LineTo(1), ZigZag(10), ZigZag(0),
            MoveTo(1), ZigZag(0), ZigZag(10), LineTo(1), ZigZag(10), ZigZag(0),
        ]));

        var geometry = Assert.IsType<MvtLineGeometry>(tile.Layers[0].Features[0].Geometry);
        Assert.Equal(2, geometry.Lines.Count);
    }
}
