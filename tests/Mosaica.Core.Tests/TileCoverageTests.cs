using Mosaica.Core;

namespace Mosaica.Core.Tests;

public class TileCoverageTests
{
    private const double W = WebMercator.WorldExtentMeters;

    /// <summary>Similar to the Geospatial Information Authority of Japan's vector tiles.</summary>
    private static TilePyramidSpec Gsi => new(minZoom: 4, maxZoom: 16, wrapX: true);

    private static TilePyramidSpec Spec(int min, int max, bool wrapX = true) => new(min, max, wrapX);

    private static ViewportMetrics Metrics(double w = 800, double h = 600, double scale = 1.0) =>
        new(new SizeD(w, h), scale);

    private static double TileSpan(int z) => 2.0 * W / TileId.TileCount(z);

    [Fact]
    public void EmptyViewport_ReturnsEmpty()
    {
        var result = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 4.0, new ViewportMetrics(new SizeD(0, 0), 1.0), Gsi);

        Assert.Empty(result);
    }

    [Theory]
    [InlineData(800.0, 0.0)]
    [InlineData(0.0, 600.0)]
    public void ZeroSizeOnEitherAxis_ReturnsEmpty(double width, double height)
    {
        var result = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 4.0, new ViewportMetrics(new SizeD(width, height), 1.0), Gsi);

        Assert.Empty(result);
    }

    [Fact]
    public void WholeWorldAtMinZoom_CoversEveryTile()
    {
        // Fit the entire world at z=4 into 512 px.
        var spec = Spec(4, 16);
        var result = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 4.0, Metrics(512 * 16, 512 * 16), spec);

        Assert.Equal(TileId.TileCount(4) * TileId.TileCount(4), result.Count);
    }

    [Fact]
    public void ViewportSmallerThanTile_ReturnsSingleTile()
    {
        // Center a viewport smaller than one tile on that tile.
        var spec = Spec(0, 16);
        var z = 2;
        var span = TileSpan(z);
        var center = new WorldXY(-W + span * 1.5, W - span * 1.5);  // Center of tile (2,1,1).

        var result = TileCoverage.ComputeNorthUp(center, z, Metrics(256, 256), spec);

        Assert.Single(result);
        Assert.Equal(new TileId(z, 1, 1), result[0].Tile);
        Assert.Equal(0, result[0].Wrap);
    }

    [Fact]
    public void ViewportExactlyOneTile_ReturnsThatTileOnly()
    {
        // 512 logical pixels span one tile. Centering the viewport on the tile
        // aligns all four edges exactly. Half-open intervals exclude neighbors
        // that merely touch an edge.
        //
        // Normalizing via world meters would yield minXf =
        // 0.9999999999999998 and incorrectly include the left and top neighbors.
        var spec = Spec(0, 16);
        var z = 2;
        var span = TileSpan(z);
        var center = new WorldXY(-W + span * 1.5, W - span * 1.5);

        var result = TileCoverage.ComputeNorthUp(center, z, Metrics(512, 512), spec);

        Assert.Single(result);
        Assert.Equal(new TileId(z, 1, 1), result[0].Tile);
        Assert.Equal(0, result[0].Wrap);
    }

    [Theory]
    [InlineData(-1, 0)]  // One tile west.
    [InlineData(1, 0)]   // East.
    [InlineData(0, -1)]  // North.
    [InlineData(0, 1)]   // South.
    public void ViewportAlignedToAnyTile_ReturnsThatTileOnly(int dx, int dy)
    {
        // Check exact alignment on all four edges.
        var spec = Spec(0, 16);
        var z = 2;
        var span = TileSpan(z);
        var tileX = 1 + dx;
        var tileY = 1 + dy;
        var center = new WorldXY(-W + span * (tileX + 0.5), W - span * (tileY + 0.5));

        var result = TileCoverage.ComputeNorthUp(center, z, Metrics(512, 512), spec);

        Assert.Single(result);
        Assert.Equal(new TileId(z, tileX, tileY), result[0].Tile);
    }

    [Fact]
    public void ViewportSlightlyLargerThanTile_IncludesNeighbours()
    {
        // Crossing an edge must include the neighbor. Half-open intervals
        // must not always reduce coverage to a single tile.
        var spec = Spec(0, 16);
        var z = 2;
        var span = TileSpan(z);
        var center = new WorldXY(-W + span * 1.5, W - span * 1.5);

        var result = TileCoverage.ComputeNorthUp(center, z, Metrics(520, 520), spec);

        Assert.Equal(9, result.Count);  // 3x3
        Assert.Contains(result, p => p.Tile.X == 0);
        Assert.Contains(result, p => p.Tile.X == 2);
        Assert.Contains(result, p => p.Tile.Y == 0);
        Assert.Contains(result, p => p.Tile.Y == 2);
    }

    [Fact]
    public void ViewportShiftedOffBoundary_IncludesOnlyTheCrossedSide()
    {
        // A slight shift east adds only the eastern neighbor.
        var spec = Spec(0, 16);
        var z = 2;
        var span = TileSpan(z);
        var center = new WorldXY(-W + span * 1.5 + span * 0.01, W - span * 1.5);

        var result = TileCoverage.ComputeNorthUp(center, z, Metrics(512, 512), spec);

        Assert.Equal(2, result.Count);
        Assert.Contains(result, p => p.Tile.X == 1);
        Assert.Contains(result, p => p.Tile.X == 2);
        Assert.DoesNotContain(result, p => p.Tile.X == 0);
    }

    [Fact]
    public void Results_AreOrderedByYThenUnwrappedX()
    {
        var result = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 6.0, Metrics(2000, 1500), Spec(0, 16));

        Assert.True(result.Count > 1);

        for (var i = 1; i < result.Count; i++)
        {
            var previous = result[i - 1];
            var current = result[i];

            var inOrder =
                current.Tile.Y > previous.Tile.Y ||
                (current.Tile.Y == previous.Tile.Y && current.UnwrappedX > previous.UnwrappedX);

            Assert.True(inOrder, $"Item {i} ({current}) is not after {previous}.");
        }
    }

    [Fact]
    public void Result_IsReadOnly()
    {
        var result = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 4.0, Metrics(), Gsi);

        Assert.NotEmpty(result);

        // Do not expose the internal array.
        Assert.IsNotType<TilePlacement[]>(result);

        var asList = Assert.IsAssignableFrom<IList<TilePlacement>>(result);
        Assert.True(asList.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => asList[0] = default);
        Assert.Throws<NotSupportedException>(() => asList.Add(default));
    }

    [Fact]
    public void DeviceScale_DoesNotAffectResult()
    {
        // High DPI must not change which tiles are fetched.
        var atOne = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 8.0, Metrics(800, 600, 1.0), Gsi);
        var atThree = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 8.0, Metrics(800, 600, 3.0), Gsi);

        Assert.Equal(atOne, atThree);
    }

    [Fact]
    public void FractionalZoom_NarrowsCoverageAsItGrows()
    {
        // Zooming in at the same data zoom narrows the visible world extent.
        var lower = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 8.0, Metrics(1000, 1000), Spec(0, 16));
        var higher = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 8.9, Metrics(1000, 1000), Spec(0, 16));

        Assert.True(higher.Count <= lower.Count);
    }

    [Fact]
    public void Overzoom_DoesNotReturnExcessiveTiles()
    {
        // Above MaxZoom, magnify tiles from MaxZoom.
        // Ignoring scale would increase the tile count while zooming in.
        var spec = Spec(4, 10);

        // A large viewport covers a wide area at the exact data zoom.
        var atMax = TileCoverage.ComputeNorthUp(new WorldXY(0, 0), 10.0, Metrics(512 * 16, 512 * 16), spec);
        var beyondMax = TileCoverage.ComputeNorthUp(new WorldXY(0, 0), 14.0, Metrics(512 * 16, 512 * 16), spec);

        // Zooming in four levels reduces the visible span to 1/16 and uses fewer tiles.
        Assert.True(beyondMax.Count < atMax.Count,
            $"Overzoom returned {beyondMax.Count} tiles, not fewer than {atMax.Count}.");

        // Use tiles at the maximum data zoom.
        Assert.All(beyondMax, p => Assert.Equal(10, p.Tile.Z));
    }

    [Fact]
    public void Underzoom_DoesNotReturnExcessiveTiles()
    {
        // Below MinZoom, scale down tiles from MinZoom.
        var spec = Spec(6, 16);

        var atMin = TileCoverage.ComputeNorthUp(new WorldXY(0, 0), 6.0, Metrics(1024, 1024), spec);
        var belowMin = TileCoverage.ComputeNorthUp(new WorldXY(0, 0), 2.0, Metrics(1024, 1024), spec);

        // Scaling down increases both coverage and tile count.
        Assert.True(belowMin.Count > atMin.Count,
            $"Underzoom returned {belowMin.Count} tiles, not more than {atMin.Count}.");
        Assert.All(belowMin, p => Assert.Equal(6, p.Tile.Z));
    }

    [Fact]
    public void WrapX_AcrossAntimeridian_RepeatsSameTileWithDifferentWrap()
    {
        // A viewport wider than the world shows the same TileId at different Wrap values.
        var spec = Spec(0, 16, wrapX: true);

        var result = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 0.0, Metrics(512 * 3, 512), spec);

        var wraps = result.Select(p => p.Wrap).Distinct().OrderBy(v => v).ToList();
        Assert.True(wraps.Count > 1, "Expected more than one world copy.");

        // The TileId is the same, so one fetch suffices.
        var distinctTiles = result.Select(p => p.Tile).Distinct().Count();
        Assert.True(distinctTiles < result.Count);
    }

    [Fact]
    public void WrapX_False_ClipsToWorldBounds()
    {
        var spec = Spec(0, 16, wrapX: false);

        var result = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 0.0, Metrics(512 * 3, 512), spec);

        // Only one tile exists at z=0. Exclude out-of-range tiles.
        Assert.Single(result);
        Assert.Equal(0, result[0].Wrap);
        Assert.All(result, p => Assert.InRange(p.Tile.X, 0, TileId.TileCount(0) - 1));
    }

    [Fact]
    public void Y_IsClippedToWorldAndNeverWraps()
    {
        // The viewport extends beyond the top of the world.
        var spec = Spec(2, 16);
        var result = TileCoverage.ComputeNorthUp(
            new WorldXY(0, W), 2.0, Metrics(512, 512 * 2), spec);

        Assert.All(result, p => Assert.InRange(p.Tile.Y, 0, TileId.TileCount(2) - 1));
    }

    [Fact]
    public void ViewportCompletelyOutsideWorldVertically_ReturnsEmpty()
    {
        var spec = Spec(2, 16);

        var result = TileCoverage.ComputeNorthUp(
            new WorldXY(0, W * 10), 2.0, Metrics(512, 512), spec);

        Assert.Empty(result);
    }

    [Fact]
    public void TileCountExactlyAtLimit_Succeeds()
    {
        // At z=7 the world has 128x128 = 16384 tiles, exactly the limit.
        var spec = Spec(7, 16);

        var result = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 7.0, Metrics(512 * 128, 512 * 128), spec);

        Assert.Equal(TileCoverage.MaxTileCount, result.Count);
    }

    [Fact]
    public void TileCountJustBelowLimit_Succeeds()
    {
        // At z=6 there are 64x64 = 4096 tiles.
        var spec = Spec(6, 16);

        var result = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 6.0, Metrics(512 * 64, 512 * 64), spec);

        Assert.Equal(4096, result.Count);
    }

    [Fact]
    public void TileCountAboveLimit_Throws()
    {
        // At z=8 the world has 256x256 = 65536 tiles, exceeding the limit.
        var spec = Spec(8, 16);

        var exception = Assert.Throws<ArgumentException>(
            () => TileCoverage.ComputeNorthUp(
                new WorldXY(0, 0), 8.0, Metrics(512 * 256, 512 * 256), spec));

        // No single argument is responsible.
        Assert.Null(exception.ParamName);
        Assert.Contains(TileCoverage.MaxTileCount.ToString(), exception.Message);
    }

    [Fact]
    public void NullMetrics_Throws()
    {
        Assert.Throws<ArgumentNullException>(
            () => TileCoverage.ComputeNorthUp(new WorldXY(0, 0), 4.0, null!, Gsi));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void NonFiniteZoom_Throws(double cameraZoom)
    {
        Assert.Throws<ArgumentException>(
            () => TileCoverage.ComputeNorthUp(new WorldXY(0, 0), cameraZoom, Metrics(), Gsi));
    }

    [Theory]
    [InlineData(double.NaN, 0.0)]
    [InlineData(0.0, double.NaN)]
    [InlineData(double.PositiveInfinity, 0.0)]
    [InlineData(0.0, double.NegativeInfinity)]
    public void NonFiniteCenter_Throws(double x, double y)
    {
        Assert.Throws<ArgumentException>(
            () => TileCoverage.ComputeNorthUp(new WorldXY(x, y), 4.0, Metrics(), Gsi));
    }

    [Theory]
    [InlineData(-1200.0)]  // 2^(zoom-dataZ) underflows to zero.
    [InlineData(1200.0)]   // 2^(zoom-dataZ) becomes infinity.
    public void ExtremeFiniteZoom_ThrowsWithoutPartialResult(double cameraZoom)
    {
        // Finite inputs can yield an unrepresentable value. Never return partial results.
        Assert.ThrowsAny<ArgumentException>(
            () => TileCoverage.ComputeNorthUp(new WorldXY(0, 0), cameraZoom, Metrics(), Spec(0, 30)));
    }

    [Theory]
    [InlineData(1e300, 0.0, true)]
    [InlineData(-1e300, 0.0, true)]
    [InlineData(1e300, 0.0, false)]
    [InlineData(-1e300, 0.0, false)]
    [InlineData(0.0, 1e300, true)]
    [InlineData(0.0, -1e300, true)]
    public void ExtremeFiniteCenter_ThrowsBeforeEnumerating(double x, double y, bool wrapX)
    {
        // Even finite inputs can produce tile coordinates outside the 64-bit integer range.
        // Stop before clipping or wrapping; return no partial results.
        Assert.Throws<ArgumentOutOfRangeException>(
            () => TileCoverage.ComputeNorthUp(
                new WorldXY(x, y), 4.0, Metrics(), Spec(4, 16, wrapX)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TileIndexExactlyAtTwoPow63_Throws(bool wrapX)
    {
        // Choose a center that makes centerTileX exactly 2^63.
        //
        // Converting long.MaxValue to double rounds it up to 2^63,
        // so value > long.MaxValue is false at this upper bound.
        // The value would pass validation and saturate to long.MaxValue on conversion.
        //
        // With wrapX enabled the wrap count check catches this later. Otherwise,
        // clipping hides the saturation and silently returns an empty set.
        // Compare against 2^63 to reject this value instead.
        const double twoPow63 = 9223372036854775808.0;
        var tileSpan = TileSpan(0);
        var x = (twoPow63 - TileId.TileCount(0) / 2.0) * tileSpan;

        Assert.Throws<ArgumentOutOfRangeException>(
            () => TileCoverage.ComputeNorthUp(
                new WorldXY(x, 0), 0.0, Metrics(), Spec(0, 16, wrapX)));
    }

    [Theory]
    [InlineData(3.0)]
    [InlineData(-3.0)]
    public void CenterOutsideWorldButRepresentable_ClipsOrWraps(double worldMultiplier)
    {
        // Outside the world, but still representable in tile coordinates.
        var center = new WorldXY(0.0, W * worldMultiplier);

        // Y does not wrap, so positions outside the world give an empty set.
        var result = TileCoverage.ComputeNorthUp(center, 4.0, Metrics(), Spec(4, 16));

        Assert.Empty(result);
    }

    [Fact]
    public void CenterExactlyOnTileCorner_CoversFourTiles()
    {
        // At cameraZoom = 1053 and dataZ = 30 the half-width shrinks to 8.7e-309
        //  (subnormal), and centerTile ± half rounds to centerTile.
        //
        // A positive half-width still covers both sides of the center. The world origin
        // is a tile corner, so the viewport spans two tiles per axis, or four in total.
        // Do not treat rounding as zero width and return an empty set.
        var result = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 1053.0, Metrics(), Spec(0, 30));

        Assert.Equal(4, result.Count);
        Assert.All(result, p => Assert.Equal(30, p.Tile.Z));

        var half = TileId.TileCount(30) / 2;
        Assert.All(result, p => Assert.InRange(p.Tile.X, half - 1, half));
        Assert.All(result, p => Assert.InRange(p.Tile.Y, half - 1, half));
    }

    [Fact]
    public void ExtremeZoomInsideTile_ReturnsSingleTile()
    {
        // Inside a tile, expanding by one ULP on each side stays in the same tile.
        var span = TileSpan(30);
        var center = new WorldXY(-W + span * 100.5, W - span * 100.5);

        var result = TileCoverage.ComputeNorthUp(center, 1053.0, Metrics(), Spec(0, 30));

        Assert.Single(result);
        Assert.Equal(30, result[0].Tile.Z);
    }

    [Fact]
    public void ExtremeZoomWithOnlyXOnBoundary_CoversTwoTiles()
    {
        // Only X lies on a boundary. The viewport spans two tiles along X alone.
        var span = TileSpan(30);
        var center = new WorldXY(-W + span * 100.0, W - span * 100.5);

        var result = TileCoverage.ComputeNorthUp(center, 1053.0, Metrics(), Spec(0, 30));

        Assert.Equal(2, result.Count);
        Assert.Equal(2, result.Select(p => p.Tile.X).Distinct().Count());
        Assert.Single(result.Select(p => p.Tile.Y).Distinct());
    }

    [Fact]
    public void ExtremeZoomWithOnlyYOnBoundary_CoversTwoTiles()
    {
        // Only Y lies on a boundary; X is inside the tile.
        var span = TileSpan(30);
        var center = new WorldXY(-W + span * 100.5, W - span * 100.0);

        var result = TileCoverage.ComputeNorthUp(center, 1053.0, Metrics(), Spec(0, 30));

        Assert.Equal(2, result.Count);
        Assert.Single(result.Select(p => p.Tile.X).Distinct());
        Assert.Equal(2, result.Select(p => p.Tile.Y).Distinct().Count());
    }

    [Fact]
    public void ZoomWhereScaleUnderflows_Throws()
    {
        // Conversely, an extremely small zoom makes the scale zero.
        Assert.ThrowsAny<ArgumentException>(
            () => TileCoverage.ComputeNorthUp(
                new WorldXY(0, 0), -1100.0, Metrics(), Spec(0, 30)));
    }

    [Fact]
    public void ExtremeViewportSize_ThrowsRatherThanAllocating()
    {
        // Huge viewport at low zoom: stop before attempting allocation.
        Assert.ThrowsAny<ArgumentException>(
            () => TileCoverage.ComputeNorthUp(
                new WorldXY(0, 0), 20.0, Metrics(1e9, 1e9), Spec(0, 30)));
    }

    [Fact]
    public void AllReturnedTiles_UseSelectedDataZoom()
    {
        var spec = Spec(4, 16);
        var result = TileCoverage.ComputeNorthUp(new WorldXY(0, 0), 13.7, Metrics(1920, 1080), spec);

        var expected = spec.SelectDataZoom(13.7);
        Assert.All(result, p => Assert.Equal(expected, p.Tile.Z));
    }

    [Theory]
    // Test FHD, 4K and 8K at both integer and fractional zoom levels.
    [InlineData(1920, 1080, 13.0)]
    [InlineData(1920, 1080, 13.7)]
    [InlineData(3840, 2160, 10.0)]
    [InlineData(3840, 2160, 10.25)]
    [InlineData(7680, 4320, 8.0)]
    [InlineData(7680, 4320, 8.9)]
    public void NativeRange_TileCountDoesNotExceedGeometricUpperBound(
        double width, double height, double cameraZoom)
    {
        // Within the source zoom range, the camera zoom is not clamped.
        // Each tile spans 512 * scale logical pixels, with scale at least 1.
        // The count per axis therefore cannot exceed ceil(size / 512) + 1.
        // The extra tile accounts for misalignment with tile boundaries.
        //
        // This is a geometric invariant at native zoom, not the basis for MaxTileCount.
        // Underzoom breaks the bound because scale drops below 1. Test it separately.
        var spec = Spec(4, 16);
        Assert.InRange(cameraZoom, spec.MinZoom, spec.MaxZoom);

        var expectedMax =
            (Math.Ceiling(width / 512.0) + 1) * (Math.Ceiling(height / 512.0) + 1);

        var span = TileSpan(spec.SelectDataZoom(cameraZoom));

        // Check this bound at several center positions within a tile.
        foreach (var fx in new[] { 0.0, 0.25, 0.5, 0.75 })
        {
            foreach (var fy in new[] { 0.0, 0.5 })
            {
                var center = new WorldXY(-W + span * (100 + fx), W - span * (100 + fy));

                var result = TileCoverage.ComputeNorthUp(
                    center, cameraZoom, Metrics(width, height), spec);

                Assert.True(
                    result.Count <= expectedMax,
                    $"{width}x{height} at zoom {cameraZoom} offset ({fx},{fy}) " +
                    $"needed {result.Count} tiles, exceeding the bound {expectedMax}.");
                Assert.NotEmpty(result);
            }
        }
    }

    [Fact]
    public void Underzoom_ExceedsTheNativeRangeUpperBound()
    {
        // Underzoom violates the geometric bound above because scale is below 1.
        // Scaling down minimum-zoom tiles fits more tiles in the same viewport.
        var spec = Spec(6, 16);
        var nativeBound = (Math.Ceiling(1024 / 512.0) + 1) * (Math.Ceiling(1024 / 512.0) + 1);

        var underzoomed = TileCoverage.ComputeNorthUp(
            new WorldXY(0, 0), 2.0, Metrics(1024, 1024), spec);

        // At cameraZoom=2 and MinZoom=6, scale = 2^-4 = 0.0625.
        Assert.True(
            underzoomed.Count > nativeBound,
            $"Underzoom returned {underzoomed.Count} tiles, not more than {nativeBound}.");
    }
}
