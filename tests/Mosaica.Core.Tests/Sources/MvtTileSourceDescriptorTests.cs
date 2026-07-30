using System.Reflection;
using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.Core.Tests.Sources;

/// <summary>
/// Source descriptors and coverage checks.
/// </summary>
public class MvtTileSourceDescriptorTests
{
    private static TileUriTemplate Template() =>
        new("https://example.com/{z}/{x}/{y}.pbf");

    private static MvtTileSourceDescriptor Descriptor(
        TilePyramidSpec? pyramid = null,
        GeoBounds? bounds = null,
        TileScheme scheme = TileScheme.Xyz) =>
        new(
            "example",
            Template(),
            scheme,
            pyramid ?? new TilePyramidSpec(0, TileId.MaxZoomLevel, wrapX: true),
            bounds);

    [Fact]
    public void ValidDescriptor_IsAccepted()
    {
        var descriptor = Descriptor();

        Assert.Equal("example", descriptor.Id);
        Assert.Equal(TileScheme.Xyz, descriptor.Scheme);
        Assert.Null(descriptor.Bounds);
    }

    [Fact]
    public void NullId_Throws()
    {
        Assert.Throws<ArgumentNullException>(
            () => new MvtTileSourceDescriptor(
                null!, Template(), TileScheme.Xyz, new TilePyramidSpec(0, 5, false)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyId_Throws(string id)
    {
        Assert.Throws<ArgumentException>(
            () => new MvtTileSourceDescriptor(
                id, Template(), TileScheme.Xyz, new TilePyramidSpec(0, 5, false)));
    }

    // Silent trimming would leave the caller with a different cache key.
    // Reject rather than normalize.
    [Theory]
    [InlineData(" example")]
    [InlineData("example ")]
    public void UntrimmedId_Throws(string id)
    {
        Assert.Throws<ArgumentException>(
            () => new MvtTileSourceDescriptor(
                id, Template(), TileScheme.Xyz, new TilePyramidSpec(0, 5, false)));
    }

    [Fact]
    public void NullTemplate_Throws()
    {
        Assert.Throws<ArgumentNullException>(
            () => new MvtTileSourceDescriptor(
                "example", null!, TileScheme.Xyz, new TilePyramidSpec(0, 5, false)));
    }

    [Fact]
    public void UndefinedScheme_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new MvtTileSourceDescriptor(
                "example", Template(), (TileScheme)99, new TilePyramidSpec(0, 5, false)));
    }

    // Only TilePyramidSpec stores WrapX. Avoid duplicate settings.
    [Fact]
    public void HasNoWrapXOfItsOwn()
    {
        Assert.Null(typeof(MvtTileSourceDescriptor).GetProperty("WrapX"));
    }

    [Fact]
    public void WrapX_IsReadFromPyramid()
    {
        var descriptor = Descriptor(new TilePyramidSpec(0, 5, wrapX: true));

        Assert.True(descriptor.Pyramid.WrapX);
    }

    // --- Availability ---

    // Report out-of-range zoom directly. SelectDataZoom would clamp it
    // and return Available for the wrong tile.
    [Theory]
    [InlineData(4)]   // MinZoom - 1
    [InlineData(11)]  // MaxZoom + 1
    [InlineData(0)]
    [InlineData(30)]
    public void ZoomOutsidePyramid_IsOutOfZoomRange(int z)
    {
        var descriptor = Descriptor(new TilePyramidSpec(5, 10, wrapX: false));

        Assert.Equal(
            TileAvailability.OutOfZoomRange,
            descriptor.GetAvailability(new TileId(z, 0, 0)));
    }

    [Theory]
    [InlineData(5)]   // MinZoom
    [InlineData(7)]
    [InlineData(10)]  // MaxZoom
    public void ZoomInsidePyramid_IsAvailable(int z)
    {
        var descriptor = Descriptor(new TilePyramidSpec(5, 10, wrapX: false));

        Assert.Equal(
            TileAvailability.Available,
            descriptor.GetAvailability(new TileId(z, 0, 0)));
    }

    // Demonstrate the distinction: clamping would mark zoom 20
    // as available by substituting zoom 10.
    [Fact]
    public void GetAvailability_DoesNotClampLikeSelectDataZoom()
    {
        var pyramid = new TilePyramidSpec(5, 10, wrapX: false);
        var descriptor = Descriptor(pyramid);

        // SelectDataZoom clamps to the source range.
        Assert.Equal(10, pyramid.SelectDataZoom(20));

        // GetAvailability reports the coverage miss instead.
        Assert.Equal(
            TileAvailability.OutOfZoomRange,
            descriptor.GetAvailability(new TileId(20, 0, 0)));
    }

    [Fact]
    public void NullBounds_MeansUnrestricted()
    {
        var descriptor = Descriptor(new TilePyramidSpec(0, 5, wrapX: false), bounds: null);

        for (var x = 0; x < 4; x++)
        {
            for (var y = 0; y < 4; y++)
            {
                Assert.Equal(
                    TileAvailability.Available,
                    descriptor.GetAvailability(new TileId(2, x, y)));
            }
        }
    }

    [Fact]
    public void TileOutsideBounds_IsOutOfBounds()
    {
        // Request a western tile from an eastern-only source.
        var descriptor = Descriptor(
            new TilePyramidSpec(0, 5, wrapX: false),
            new GeoBounds(100, 10, 170, 60));

        Assert.Equal(
            TileAvailability.OutOfBounds,
            descriptor.GetAvailability(new TileId(2, 0, 1)));
    }

    [Fact]
    public void TileInsideBounds_IsAvailable()
    {
        var descriptor = Descriptor(
            new TilePyramidSpec(0, 5, wrapX: false),
            new GeoBounds(100, 10, 170, 60));

        Assert.Equal(
            TileAvailability.Available,
            descriptor.GetAvailability(new TileId(2, 3, 1)));
    }

    // Pin the precedence when both bounds fail.
    [Fact]
    public void ZoomTakesPrecedenceOverBounds()
    {
        var descriptor = Descriptor(
            new TilePyramidSpec(5, 10, wrapX: false),
            new GeoBounds(100, 10, 170, 60));

        // Zoom 2 is out of range and X = 0 is outside the bounds.
        Assert.Equal(
            TileAvailability.OutOfZoomRange,
            descriptor.GetAvailability(new TileId(2, 0, 1)));
    }

    // WrapX only changes placement, never canonical tile availability.
    [Fact]
    public void WrapX_DoesNotAffectAvailability()
    {
        var bounds = new GeoBounds(100, 10, 170, 60);
        var tile = new TileId(2, 3, 1);

        var wrapping = Descriptor(new TilePyramidSpec(0, 5, wrapX: true), bounds);
        var notWrapping = Descriptor(new TilePyramidSpec(0, 5, wrapX: false), bounds);

        Assert.Equal(wrapping.GetAvailability(tile), notWrapping.GetAvailability(tile));
    }

    // --- Building URIs ---

    [Fact]
    public void BuildUri_AppliesScheme()
    {
        var xyz = Descriptor(scheme: TileScheme.Xyz);
        var tms = Descriptor(scheme: TileScheme.Tms);
        var tile = new TileId(2, 1, 0);

        Assert.Equal(new Uri("https://example.com/2/1/0.pbf"), xyz.BuildUri(tile));
        Assert.Equal(new Uri("https://example.com/2/1/3.pbf"), tms.BuildUri(tile));
    }

    // The TMS Y flip appears only in the URI. The requested tile does not change.
    [Fact]
    public void BuildUri_DoesNotMutateTile()
    {
        var tms = Descriptor(scheme: TileScheme.Tms);
        var tile = new TileId(2, 1, 0);

        tms.BuildUri(tile);

        Assert.Equal(0, tile.Y);
    }

    // --- Interface shape ---

    // A default token would let callers omit cancellation accidentally.
    [Fact]
    public void FetchAsync_CancellationTokenIsRequired()
    {
        var method = typeof(IMvtTileSource).GetMethod(nameof(IMvtTileSource.FetchAsync));

        Assert.NotNull(method);

        var parameter = method!.GetParameters()
            .Single(p => p.ParameterType == typeof(CancellationToken));

        Assert.False(parameter.IsOptional, "The cancellation token must not have a default value.");
    }
}
