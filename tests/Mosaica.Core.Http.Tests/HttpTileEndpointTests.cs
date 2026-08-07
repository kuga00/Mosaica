using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.Core.Http.Tests;

public sealed class HttpTileEndpointTests
{
    private static TileUriTemplate Template(string value = "https://example.com/{z}/{x}/{y}.pbf") =>
        new(value);

    [Fact]
    public void NullTemplate_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new HttpTileEndpoint(null!));
    }

    [Fact]
    public void UndefinedScheme_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new HttpTileEndpoint(Template(), (TileScheme)99));
    }

    [Fact]
    public void NonHttpScheme_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new HttpTileEndpoint(Template("file:///tiles/{z}/{x}/{y}.pbf")));
    }

    [Fact]
    public void UppercaseScheme_IsAccepted()
    {
        var endpoint = new HttpTileEndpoint(
            Template("HTTPS://example.com/{z}/{x}/{y}.pbf"));

        Assert.Equal("https", endpoint.BuildUri(new TileId(1, 0, 0)).Scheme);
    }

    [Fact]
    public void BuildUri_AppliesScheme()
    {
        var xyz = new HttpTileEndpoint(Template(), TileScheme.Xyz);
        var tms = new HttpTileEndpoint(Template(), TileScheme.Tms);
        var tile = new TileId(2, 1, 0);

        Assert.Equal(new Uri("https://example.com/2/1/0.pbf"), xyz.BuildUri(tile));
        Assert.Equal(new Uri("https://example.com/2/1/3.pbf"), tms.BuildUri(tile));
    }

    [Fact]
    public void BuildUri_DoesNotMutateTile()
    {
        var endpoint = new HttpTileEndpoint(Template(), TileScheme.Tms);
        var tile = new TileId(2, 1, 0);

        endpoint.BuildUri(tile);

        Assert.Equal(0, tile.Y);
    }
}
