using Mosaica.Style.Http;

namespace Mosaica.Style.Http.Tests;

public sealed class HttpAssetStatusClassifierTests
{
    [Theory]
    [InlineData(99, 3)]
    [InlineData(100, 3)]
    [InlineData(199, 3)]
    [InlineData(200, 0)]
    [InlineData(204, 1)]
    [InlineData(206, 0)]
    [InlineData(299, 0)]
    [InlineData(300, 3)]
    [InlineData(399, 3)]
    [InlineData(400, 3)]
    [InlineData(404, 1)]
    [InlineData(408, 2)]
    [InlineData(429, 2)]
    [InlineData(499, 3)]
    [InlineData(500, 2)]
    [InlineData(599, 2)]
    [InlineData(600, 3)]
    public void A4_StatusBoundariesMapToTheApprovedUnion(int status, int expected) =>
        Assert.Equal((HttpAssetStatusKind)expected, HttpAssetStatusClassifier.Classify(status));
}
