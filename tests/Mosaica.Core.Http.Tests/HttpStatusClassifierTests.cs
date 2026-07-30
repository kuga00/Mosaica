namespace Mosaica.Core.Http.Tests;

/// <summary>
/// Exhaustive boundary tests for the pure status classifier.
/// </summary>
/// <remarks>
/// xUnit requires public test classes (xUnit1000), but the internal
/// <see cref="HttpFetchOutcome"/> cannot appear in a public signature.
/// Accept expected values as integers in InlineData and
/// convert back to the enum inside the test.
/// </remarks>
public class HttpStatusClassifierTests
{
    // The internal HttpFetchOutcome cannot be used directly in InlineData.
    // Raw numbers could silently change meaning if the enum were reordered.
    // Use named constants and pin them to enum values in ValuesMatchEnum.
    private const int DataCandidate = 0;
    private const int NoDataEmpty = 1;
    private const int NoDataNotFound = 2;
    private const int Transient = 3;
    private const int Permanent = 4;
    private const int Invalid = 5;

    // Check that these constants still match their enum values.
    // Otherwise the classification table would test different outcomes.
    [Fact]
    public void Constants_MatchEnumValues()
    {
        Assert.Equal((int)HttpFetchOutcome.DataCandidate, DataCandidate);
        Assert.Equal((int)HttpFetchOutcome.NoDataEmpty, NoDataEmpty);
        Assert.Equal((int)HttpFetchOutcome.NoDataNotFound, NoDataNotFound);
        Assert.Equal((int)HttpFetchOutcome.Transient, Transient);
        Assert.Equal((int)HttpFetchOutcome.Permanent, Permanent);
        Assert.Equal((int)HttpFetchOutcome.Invalid, Invalid);
        Assert.Equal(6, Enum.GetValues<HttpFetchOutcome>().Length);
    }

    [Theory]
    // 1xx exposed as a final response is a permanent failure.
    [InlineData(100, Permanent)]
    [InlineData(199, Permanent)]
    // 2xx
    [InlineData(200, DataCandidate)]
    [InlineData(203, DataCandidate)]
    [InlineData(204, NoDataEmpty)]
    [InlineData(205, DataCandidate)]
    [InlineData(299, DataCandidate)]
    // 3xx exposed after an unresolved redirect.
    [InlineData(300, Permanent)]
    [InlineData(307, Permanent)]
    [InlineData(399, Permanent)]
    // 4xx
    [InlineData(400, Permanent)]
    [InlineData(403, Permanent)]
    [InlineData(404, NoDataNotFound)]
    [InlineData(407, Permanent)]
    [InlineData(408, Transient)]
    [InlineData(428, Permanent)]
    [InlineData(429, Transient)]
    [InlineData(499, Permanent)]
    // 5xx
    [InlineData(500, Transient)]
    [InlineData(503, Transient)]
    [InlineData(599, Transient)]
    public void Classify_MatchesTable(int status, int expected)
    {
        Assert.Equal(expected, (int)HttpStatusClassifier.Classify(status));
    }

    // Values outside 100 through 599 are invalid HTTP statuses.
    // Unlike ordinary permanent failures, metadata cannot carry the status.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(99)]
    [InlineData(600)]
    [InlineData(999)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    public void Classify_RejectsStatusOutsideRange(int status)
    {
        Assert.Equal(HttpFetchOutcome.Invalid, HttpStatusClassifier.Classify(status));
    }

    // Detect shifts at classification boundaries.
    [Theory]
    [InlineData(99, Invalid)]
    [InlineData(100, Permanent)]
    [InlineData(599, Transient)]
    [InlineData(600, Invalid)]
    [InlineData(203, DataCandidate)]
    [InlineData(204, NoDataEmpty)]
    [InlineData(205, DataCandidate)]
    [InlineData(499, Permanent)]
    [InlineData(500, Transient)]
    public void Classify_Boundaries(int status, int expected)
    {
        Assert.Equal(expected, (int)HttpStatusClassifier.Classify(status));
    }

    // Only DataCandidate reads the body.
    [Theory]
    [InlineData(204)]
    [InlineData(404)]
    [InlineData(408)]
    [InlineData(500)]
    [InlineData(400)]
    [InlineData(600)]
    public void NonDataOutcomes_AreNotDataCandidates(int status)
    {
        Assert.NotEqual(HttpFetchOutcome.DataCandidate, HttpStatusClassifier.Classify(status));
    }
}
