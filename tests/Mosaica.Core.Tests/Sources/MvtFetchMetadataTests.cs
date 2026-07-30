using Mosaica.Core.Sources;

namespace Mosaica.Core.Tests.Sources;

/// <summary>
/// Fetch metadata.
/// </summary>
public class MvtFetchMetadataTests
{
    [Fact]
    public void DefaultConstruction_LeavesEverythingAbsent()
    {
        var metadata = new MvtFetchMetadata();

        Assert.Null(metadata.HttpStatusCode);
        Assert.Null(metadata.ETag);
        Assert.Null(metadata.LastModified);
        Assert.Null(metadata.Expires);
        Assert.Null(metadata.RetryAfter);
        Assert.Null(metadata.FinalRequestUri);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(600)]
    [InlineData(0)]
    [InlineData(-1)]
    public void StatusOutsideRange_Throws(int status)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new MvtFetchMetadata(httpStatusCode: status));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(200)]
    [InlineData(599)]
    public void StatusInsideRange_IsAccepted(int status)
    {
        Assert.Equal(status, new MvtFetchMetadata(httpStatusCode: status).HttpStatusCode);
    }

    // Only null means no ETag. Do not silently convert empty strings.
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyETag_Throws(string eTag)
    {
        Assert.Throws<ArgumentException>(() => new MvtFetchMetadata(eTag: eTag));
    }

    [Fact]
    public void ETag_IsKept()
    {
        Assert.Equal("\"abc\"", new MvtFetchMetadata(eTag: "\"abc\"").ETag);
    }

    [Fact]
    public void RelativeFinalUri_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => new MvtFetchMetadata(finalRequestUri: new Uri("/tiles", UriKind.Relative)));
    }

    [Fact]
    public void AbsoluteFinalUri_IsAccepted()
    {
        var uri = new Uri("https://example.com/2/1/0.pbf");

        Assert.Equal(uri, new MvtFetchMetadata(finalRequestUri: uri).FinalRequestUri);
    }

    [Fact]
    public void NullRetryAfter_IsAccepted()
    {
        Assert.Null(new MvtFetchMetadata(retryAfter: null).RetryAfter);
    }

    [Fact]
    public void RetryAfter_IsKept()
    {
        var hint = RetryAfterHint.FromDelta(TimeSpan.FromSeconds(5));

        Assert.Same(hint, new MvtFetchMetadata(retryAfter: hint).RetryAfter);
    }

    // MvtFetchResult.Tile owns the tile identifier.
    // Storing it twice risks inconsistency.
    [Fact]
    public void HasNoTileProperty()
    {
        Assert.Null(typeof(MvtFetchMetadata).GetProperty("Tile"));
    }

    // The fetcher classifies HTTP statuses. Metadata should not recheck the outcome
    // because duplicated classification rules could diverge.
    [Fact]
    public void DoesNotValidateStatusAgainstResultKind()
    {
        var metadata = new MvtFetchMetadata(httpStatusCode: 404);

        var result = MvtFetchResult.FromData(new Core.TileId(0, 0, 0), [1], metadata);

        Assert.Equal(404, result.Metadata!.HttpStatusCode);
    }
}
