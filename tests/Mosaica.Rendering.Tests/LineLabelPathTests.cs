using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;

namespace Mosaica.Rendering.Tests;

public sealed class LineLabelPathTests
{
    [Fact]
    public void A1_HorizontalVerticalAndDiagonalLinesSampleWithScreenTangents()
    {
        var cases = new[]
        {
            (new[] { new TileLocalPoint(0, 4), new TileLocalPoint(10, 4) }, 0.0, new ScreenPoint(5, 4)),
            (new[] { new TileLocalPoint(3, 0), new TileLocalPoint(3, 10) }, 90.0, new ScreenPoint(3, 5)),
            (new[] { new TileLocalPoint(0, 0), new TileLocalPoint(3, 4) },
                Math.Atan2(4, 3) * 180.0 / Math.PI,
                new ScreenPoint(1.5, 2.0)),
        };

        foreach (var (line, expectedTangent, expectedMiddle) in cases)
        {
            var path = BuildWithIdentityProjector(line);
            var part = Assert.Single(path.Parts);
            var start = part.Sample(0);
            var middle = part.Sample(part.TotalLengthLogical / 2.0);
            var end = part.Sample(part.TotalLengthLogical);

            Assert.Equal(line[0].X, start.Position.X, precision: 12);
            Assert.Equal(line[0].Y, start.Position.Y, precision: 12);
            Assert.Equal(expectedTangent, start.TangentDegreesScreen, precision: 12);
            Assert.Equal(0, start.SourceSegmentOrdinal);
            Assert.Equal(0.0, start.SegmentFraction, precision: 12);
            Assert.Equal(expectedMiddle.X, middle.Position.X, precision: 12);
            Assert.Equal(expectedMiddle.Y, middle.Position.Y, precision: 12);
            Assert.Equal(expectedTangent, middle.TangentDegreesScreen, precision: 12);
            Assert.Equal(1.0, end.SegmentFraction, precision: 12);
            Assert.Equal(expectedTangent, end.TangentDegreesScreen, precision: 12);
            Assert.Equal(0, end.SourceSegmentOrdinal);
            Assert.True(part.TrySample(part.TotalLengthLogical / 2.0, out var viaTry));
            Assert.Equal(middle.Position, viaTry.Position);
        }

        var context = new TileGeometryContext(
            new TilePlacement(new TileId(2, 1, 2), 2),
            4096);
        var center = TileGrid.TileLocalToWorld(new TileLocalPoint(5, 5), context);
        var realProjector = new ScreenProjector(new ViewportSnapshot(
            new CameraState(center, 3.75, 27.0, new Insets(13, 29, 7, 19)),
            new ViewportMetrics(new SizeD(1200, 800), 1.5)));
        foreach (var line in cases.Select(static item => item.Item1))
        {
            var path = LineLabelPathBuilder.Build(
                new MvtLineGeometry(new[] { (IReadOnlyList<TileLocalPoint>)line }),
                context,
                realProjector);
            var part = Assert.Single(path.Parts);
            var expected = line
                .Select(point => realProjector.Project(new RenderInputPoint.TileLocal(point, context)))
                .ToArray();
            var deltaX = expected[1].X - expected[0].X;
            var deltaY = expected[1].Y - expected[0].Y;
            var expectedLength = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
            var expectedTangent = Math.Atan2(deltaY, deltaX) * 180.0 / Math.PI;
            var start = part.Sample(0.0);
            var middle = part.Sample(part.TotalLengthLogical / 2.0);
            var end = part.Sample(part.TotalLengthLogical);

            Assert.Equal(expected, part.Points);
            Assert.Equal(expectedLength, part.TotalLengthLogical, precision: 10);
            Assert.Equal(expected[0], start.Position);
            Assert.Equal(expected[0].X + (deltaX * 0.5), middle.Position.X, precision: 12);
            Assert.Equal(expected[0].Y + (deltaY * 0.5), middle.Position.Y, precision: 12);
            Assert.Equal(expected[^1], end.Position);
            Assert.Equal(expectedTangent, start.TangentDegreesScreen, precision: 12);
            Assert.Equal(expectedTangent, middle.TangentDegreesScreen, precision: 12);
            Assert.Equal(expectedTangent, end.TangentDegreesScreen, precision: 12);
            Assert.Equal(0, start.SourceSegmentOrdinal);
            Assert.Equal(0, middle.SourceSegmentOrdinal);
            Assert.Equal(0, end.SourceSegmentOrdinal);
            Assert.Equal(0.0, start.SegmentFraction, precision: 12);
            Assert.Equal(0.5, middle.SegmentFraction, precision: 12);
            Assert.Equal(1.0, end.SegmentFraction, precision: 12);
            Assert.True(part.TrySample(part.TotalLengthLogical / 2.0, out var viaTry));
            Assert.Equal(middle.Position, viaTry.Position);
        }
    }

    [Fact]
    public void A2_ArcLengthUsesEverySegmentAndExactVertexChoosesFollowingSegment()
    {
        var path = BuildWithIdentityProjector(
            new TileLocalPoint(0, 0),
            new TileLocalPoint(3, 0),
            new TileLocalPoint(3, 4));
        var part = Assert.Single(path.Parts);

        Assert.Equal(7.0, part.TotalLengthLogical, precision: 12);
        Assert.Equal(new[] { 3.0, 7.0 }, part.CumulativeLengths);

        var vertex = part.Sample(3.0);
        Assert.Equal(new ScreenPoint(3, 0), vertex.Position);
        Assert.Equal(90.0, vertex.TangentDegreesScreen, precision: 12);
        Assert.Equal(1, vertex.SourceSegmentOrdinal);
        Assert.Equal(0.0, vertex.SegmentFraction, precision: 12);

        var end = part.Sample(7.0);
        Assert.Equal(new ScreenPoint(3, 4), end.Position);
        Assert.Equal(90.0, end.TangentDegreesScreen, precision: 12);
        Assert.Equal(1, end.SourceSegmentOrdinal);
        Assert.Equal(1.0, end.SegmentFraction, precision: 12);
    }

    [Fact]
    public void A3_RealScreenProjectorOwnsZoomBearingPaddingAndWrapInterpretation()
    {
        var placement = new TilePlacement(new TileId(2, 1, 2), 2);
        var context = new TileGeometryContext(placement, 4096);
        var localPoints = new[]
        {
            new TileLocalPoint(400, 700),
            new TileLocalPoint(1200, 900),
            new TileLocalPoint(1900, 1400),
        };
        var center = TileGrid.TileLocalToWorld(localPoints[1], context);
        var viewport = new ViewportSnapshot(
            new CameraState(center, 3.75, 27.0, new Insets(13, 29, 7, 19)),
            new ViewportMetrics(new SizeD(1200, 800), 1.5));
        var projector = new ScreenProjector(viewport);
        var path = LineLabelPathBuilder.Build(
            new MvtLineGeometry(new[] { (IReadOnlyList<TileLocalPoint>)localPoints }),
            context,
            projector);
        var part = Assert.Single(path.Parts);

        var expected = localPoints
            .Select(point => projector.Project(new RenderInputPoint.TileLocal(point, context)))
            .ToArray();
        Assert.Equal(expected, part.Points);

        var wrappedContext = new TileGeometryContext(
            new TilePlacement(placement.Tile, placement.Wrap + 1),
            context.Extent);
        var wrappedPath = LineLabelPathBuilder.Build(
            new MvtLineGeometry(new[] { (IReadOnlyList<TileLocalPoint>)localPoints }),
            wrappedContext,
            projector);
        var wrappedExpected = localPoints
            .Select(point => projector.Project(new RenderInputPoint.TileLocal(point, wrappedContext)))
            .ToArray();
        Assert.Equal(wrappedExpected, Assert.Single(wrappedPath.Parts).Points);
        Assert.NotEqual(part.Points[0].X, wrappedExpected[0].X);
    }

    [Fact]
    public void A4_MultipartSourceOrderAndOrdinalsSurviveDegenerateParts()
    {
        var geometry = new MvtLineGeometry(new IReadOnlyList<TileLocalPoint>[]
        {
            new[] { new TileLocalPoint(0, 0), new TileLocalPoint(1, 0) },
            new[] { new TileLocalPoint(2, 2), new TileLocalPoint(2, 2) },
            new[] { new TileLocalPoint(10, 0), new TileLocalPoint(10, 4) },
        });
        var path = LineLabelPathBuilder.Build(geometry, Context(), new IdentityProjector());

        Assert.Equal(2, path.Parts.Count);
        Assert.Equal(0, path.Parts[0].SourcePartOrdinal);
        Assert.Equal(2, path.Parts[1].SourcePartOrdinal);

        var allDegenerate = LineLabelPathBuilder.Build(
            new MvtLineGeometry(new IReadOnlyList<TileLocalPoint>[]
            {
                new[] { new TileLocalPoint(5, 5), new TileLocalPoint(5, 5) },
                new[] { new TileLocalPoint(9, 9), new TileLocalPoint(9, 9), new TileLocalPoint(9, 9) },
            }),
            Context(),
            new IdentityProjector());
        Assert.Empty(allDegenerate.Parts);
    }

    [Fact]
    public void A5_DuplicateVerticesAreRemovedWithoutRenumberingSourceSegments()
    {
        var path = BuildWithIdentityProjector(
            new TileLocalPoint(0, 0),
            new TileLocalPoint(0, 0),
            new TileLocalPoint(3, 0),
            new TileLocalPoint(3, 0),
            new TileLocalPoint(3, 4));
        var part = Assert.Single(path.Parts);

        Assert.Equal(3, part.Points.Count);
        Assert.Equal(7.0, part.TotalLengthLogical, precision: 12);
        var first = part.Sample(0);
        var vertex = part.Sample(3);
        var end = part.Sample(7);
        Assert.Equal(1, first.SourceSegmentOrdinal);
        Assert.Equal(3, vertex.SourceSegmentOrdinal);
        Assert.Equal(0.0, vertex.SegmentFraction, precision: 12);
        Assert.Equal(3, end.SourceSegmentOrdinal);
        Assert.Equal(1.0, end.SegmentFraction, precision: 12);
    }

    [Fact]
    public void A6_BuildSnapshotsInputsAndExposesReadOnlyCollections()
    {
        var sourcePart = new[] { new TileLocalPoint(0, 0), new TileLocalPoint(4, 0) };
        var sourceLines = new IReadOnlyList<TileLocalPoint>[] { sourcePart };
        var geometry = new MvtLineGeometry(sourceLines);
        var path = LineLabelPathBuilder.Build(geometry, Context(), new IdentityProjector());
        sourcePart[0] = new TileLocalPoint(100, 100);
        sourceLines[0] = new[] { new TileLocalPoint(200, 200), new TileLocalPoint(300, 300) };

        var part = Assert.Single(path.Parts);
        Assert.Equal(new ScreenPoint(0, 0), part.Points[0]);
        Assert.Equal(new ScreenPoint(4, 0), part.Points[1]);
        Assert.Equal(4.0, part.CumulativeLengths[0], precision: 12);
        Assert.Throws<NotSupportedException>(() => ((IList<LineLabelScreenPart>)path.Parts).Add(part));
        Assert.Throws<NotSupportedException>(() => ((IList<ScreenPoint>)part.Points)[0] = new ScreenPoint(1, 1));
        Assert.Throws<NotSupportedException>(() => ((IList<double>)part.CumulativeLengths)[0] = 9);
    }

    [Fact]
    public void A7_InvalidDistancesAndNonFiniteProjectionOrOverflowFailAtTheContractBoundary()
    {
        var path = BuildWithIdentityProjector(
            new TileLocalPoint(0, 0),
            new TileLocalPoint(4, 0));
        var part = Assert.Single(path.Parts);
        foreach (var distance in new[] { -1.0, 5.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => part.Sample(distance));
            Assert.Throws<ArgumentOutOfRangeException>(() => part.TrySample(distance, out _));
        }

        Assert.Throws<InvalidOperationException>(() => LineLabelPathBuilder.Build(
            new MvtLineGeometry(new[]
            {
                (IReadOnlyList<TileLocalPoint>)new[] { new TileLocalPoint(0, 0), new TileLocalPoint(1, 0) },
            }),
            Context(),
            new ConstantProjector(new ScreenPoint(double.NaN, 0))));

        var hypotOverflow = Assert.Throws<InvalidOperationException>(() => LineLabelPathBuilder.Build(
            new MvtLineGeometry(new[]
            {
                (IReadOnlyList<TileLocalPoint>)new[] { new TileLocalPoint(0, 0), new TileLocalPoint(1, 0) },
            }),
            Context(),
            new HypotOverflowProjector()));
        Assert.Equal("Line-label segment length is not finite.", hypotOverflow.Message);

        var cumulativeOverflow = Assert.Throws<InvalidOperationException>(() => LineLabelPathBuilder.Build(
            new MvtLineGeometry(new[]
            {
                (IReadOnlyList<TileLocalPoint>)new[]
                {
                    new TileLocalPoint(0, 0),
                    new TileLocalPoint(1, 0),
                    new TileLocalPoint(2, 0),
                },
            }),
            Context(),
            new CumulativeOverflowProjector()));
        Assert.Equal("Line-label path length overflowed.", cumulativeOverflow.Message);

        var projectorException = new InvalidOperationException("projector failure");
        var exception = Assert.Throws<InvalidOperationException>(() => LineLabelPathBuilder.Build(
            new MvtLineGeometry(new[]
            {
                (IReadOnlyList<TileLocalPoint>)new[] { new TileLocalPoint(0, 0), new TileLocalPoint(1, 0) },
            }),
            Context(),
            new ThrowingProjector(projectorException)));
        Assert.Same(projectorException, exception);
    }

    [Fact]
    public void A8_LargeLineUsesIterativeLinearConstruction()
    {
        const int vertexCount = 100_000;
        var vertices = Enumerable.Range(0, vertexCount)
            .Select(index => new TileLocalPoint(index, index % 2))
            .ToArray();
        var projector = new IdentityProjector();

        var path = LineLabelPathBuilder.Build(
            new MvtLineGeometry(new[] { (IReadOnlyList<TileLocalPoint>)vertices }),
            Context(),
            projector);
        var part = Assert.Single(path.Parts);

        Assert.Equal(vertexCount, part.Points.Count);
        Assert.Equal(vertexCount, projector.CallCount);
        Assert.True(double.IsFinite(part.TotalLengthLogical));
        var end = part.Sample(part.TotalLengthLogical);
        Assert.Equal(vertexCount - 2, end.SourceSegmentOrdinal);
        Assert.Equal(1.0, end.SegmentFraction, precision: 12);
    }

    [Fact]
    public void A9_PathTypesRemainInternalAndHaveNoPublicMembers()
    {
        Assert.False(typeof(LineLabelPathBuilder).IsPublic);
        Assert.False(typeof(LineLabelScreenPath).IsPublic);
        Assert.False(typeof(LineLabelScreenPart).IsPublic);
        Assert.False(typeof(LineLabelSample).IsPublic);
        Assert.DoesNotContain(
            typeof(LineLabelScreenPath).GetMembers(
                System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Static
                | System.Reflection.BindingFlags.DeclaredOnly),
            member => member switch
        {
            System.Reflection.MethodBase method => method.IsPublic,
            System.Reflection.PropertyInfo property => property.GetMethod?.IsPublic == true,
            System.Reflection.FieldInfo field => field.IsPublic,
            _ => false,
        });
    }

    private static LineLabelScreenPath BuildWithIdentityProjector(params TileLocalPoint[] points) =>
        LineLabelPathBuilder.Build(
            new MvtLineGeometry(new[] { (IReadOnlyList<TileLocalPoint>)points }),
            Context(),
            new IdentityProjector());

    private static TileGeometryContext Context() =>
        new(new TilePlacement(new TileId(0, 0, 0), 0), 512);

    private sealed class IdentityProjector : IScreenProjector
    {
        public int CallCount { get; private set; }

        public ViewportSnapshot Viewport { get; } = new(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(512, 512), 1));

        public ScreenPoint Project(RenderInputPoint input)
        {
            CallCount++;
            var tile = Assert.IsType<RenderInputPoint.TileLocal>(input);
            return new ScreenPoint(tile.Point.X, tile.Point.Y);
        }

        public WorldXY Unproject(ScreenPoint screen) => new(screen.X, screen.Y);
    }

    private sealed class ConstantProjector(ScreenPoint value) : IScreenProjector
    {
        public ViewportSnapshot Viewport { get; } = new(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(512, 512), 1));

        public ScreenPoint Project(RenderInputPoint input) => value;

        public WorldXY Unproject(ScreenPoint screen) => new(screen.X, screen.Y);
    }

    private sealed class HypotOverflowProjector : IScreenProjector
    {
        public ViewportSnapshot Viewport { get; } = new(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(512, 512), 1));

        public ScreenPoint Project(RenderInputPoint input)
        {
            var tile = Assert.IsType<RenderInputPoint.TileLocal>(input);
            return tile.Point.X == 0
                ? new ScreenPoint(0, 0)
                : new ScreenPoint(double.MaxValue, double.MaxValue);
        }

        public WorldXY Unproject(ScreenPoint screen) => new(screen.X, screen.Y);
    }

    private sealed class CumulativeOverflowProjector : IScreenProjector
    {
        public ViewportSnapshot Viewport { get; } = new(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(512, 512), 1));

        public ScreenPoint Project(RenderInputPoint input)
        {
            var tile = Assert.IsType<RenderInputPoint.TileLocal>(input);
            return tile.Point.X switch
            {
                0 => new ScreenPoint(0, 0),
                1 => new ScreenPoint(1e308, 0),
                _ => new ScreenPoint(0, 0),
            };
        }

        public WorldXY Unproject(ScreenPoint screen) => new(screen.X, screen.Y);
    }

    private sealed class ThrowingProjector(Exception exception) : IScreenProjector
    {
        public ViewportSnapshot Viewport { get; } = new(
            new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
            new ViewportMetrics(new SizeD(512, 512), 1));

        public ScreenPoint Project(RenderInputPoint input) => throw exception;

        public WorldXY Unproject(ScreenPoint screen) => new(screen.X, screen.Y);
    }
}
