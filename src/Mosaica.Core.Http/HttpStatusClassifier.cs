namespace Mosaica.Core.Http;

/// <summary>
/// Fetch outcome inferred from the HTTP status.
/// </summary>
internal enum HttpFetchOutcome
{
    /// <summary>Read the body. This is provisional (see <see cref="HttpStatusClassifier"/>).</summary>
    DataCandidate,

    /// <summary>The server explicitly reported empty content. Skip the body.</summary>
    NoDataEmpty,

    /// <summary>The server has no such tile. Skip the body.</summary>
    NoDataNotFound,

    /// <summary>Retryable failure. Skip the body.</summary>
    Transient,

    /// <summary>Permanent failure. Skip the body.</summary>
    Permanent,

    /// <summary>
    /// Not a valid HTTP status. Treated like <see cref="Permanent"/>,
    /// except that metadata cannot include the status.
    /// </summary>
    Invalid,
}

/// <summary>
/// Maps an HTTP status to a fetch outcome.
/// </summary>
/// <remarks>
/// <para>
/// <b>Classification is a pure function.</b> Constructing responses to test
/// more than 15 boundary cases makes full coverage difficult. Passing integers
/// lets tests cover the entire table and detect shifted boundaries.
/// </para>
/// <para>
/// <b>Do not use <c>EnsureSuccessStatusCode</c>.</b> Exception-based control
/// flow would obscure the mapping from statuses to outcomes.
/// </para>
/// </remarks>
internal static class HttpStatusClassifier
{
    /// <summary>Lowest valid status code.</summary>
    internal const int MinValidStatus = 100;

    /// <summary>Highest valid status code.</summary>
    internal const int MaxValidStatus = 599;

    /// <summary>
    /// Classifies the response status.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b><see cref="HttpFetchOutcome.DataCandidate"/> is provisional.</b>
    /// Even a 2xx response means no data if the body contains zero bytes.
    /// Only the reader can make that decision, so keep this function pure
    /// and let the reader downgrade the result after reading.
    /// </para>
    /// </remarks>
    internal static HttpFetchOutcome Classify(int statusCode)
    {
        // Reject invalid codes first to preserve metadata invariants.
        if (statusCode is < MinValidStatus or > MaxValidStatus)
        {
            return HttpFetchOutcome.Invalid;
        }

        // Check 204 before other 2xx statuses because it has no body.
        if (statusCode == 204)
        {
            return HttpFetchOutcome.NoDataEmpty;
        }

        if (statusCode is >= 200 and <= 299)
        {
            return HttpFetchOutcome.DataCandidate;
        }

        if (statusCode == 404)
        {
            return HttpFetchOutcome.NoDataNotFound;
        }

        if (statusCode is 408 or 429 or (>= 500 and <= 599))
        {
            return HttpFetchOutcome.Transient;
        }

        // 1xx, 3xx and 4xx except 404, 408 and 429.
        return HttpFetchOutcome.Permanent;
    }
}
