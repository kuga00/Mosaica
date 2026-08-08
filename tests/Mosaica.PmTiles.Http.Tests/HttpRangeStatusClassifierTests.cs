using Mosaica.PmTiles.Http;

namespace Mosaica.PmTiles.Http.Tests;

public sealed class HttpRangeStatusClassifierTests
{
    [Theory]
    [InlineData(206, 0)]
    [InlineData(99, 2)]
    [InlineData(100, 2)]
    [InlineData(199, 2)]
    [InlineData(200, 2)]
    [InlineData(207, 2)]
    [InlineData(299, 2)]
    [InlineData(301, 2)]
    [InlineData(302, 2)]
    [InlineData(400, 2)]
    [InlineData(401, 2)]
    [InlineData(403, 2)]
    [InlineData(404, 2)]
    [InlineData(408, 1)]
    [InlineData(429, 1)]
    [InlineData(500, 1)]
    [InlineData(503, 1)]
    [InlineData(599, 1)]
    [InlineData(600, 2)]
    public void Status_boundaries_are_classified(int status, int expected)
    {
        Assert.Equal((HttpRangeOutcome)expected, HttpRangeStatusClassifier.Classify(status));
    }
}
