namespace Mosaica.Core.Sources;

/// <summary>
/// Fetch metadata for cache validation and retry decisions.
/// </summary>
/// <remarks>
/// <para>
/// The API exposes no System.Net types. Store the status as
/// an <see cref="int"/> so file and embedded sources can also
/// produce metadata without depending on HttpStatusCode.
/// Do not expose the raw header collection either.
/// </para>
/// <para>
/// Keep the canonical XYZ identifier only in
/// <see cref="MvtFetchResult.Tile"/> to avoid inconsistent copies.
/// </para>
/// <para>
/// Do not cross-check status against result type here.
/// The HTTP fetcher owns status classification.
/// Duplicating its rules would invite divergence.
/// </para>
/// </remarks>
internal sealed class MvtFetchMetadata
{
    /// <summary>
    /// Creates metadata. All arguments are optional.
    /// </summary>
    /// <param name="httpStatusCode">
    /// HTTP status from 100 to 599, or null for non-HTTP sources.
    /// </param>
    /// <param name="eTag">
    /// ETag header value. Empty strings are invalid;
    /// only null represents an absent ETag.
    /// </param>
    /// <param name="lastModified">Last-Modified header value.</param>
    /// <param name="expires">Expires header value.</param>
    /// <param name="retryAfter">
    /// Unresolved Retry-After header value
    ///  (see <see cref="RetryAfterHint"/>), or null if absent.
    /// </param>
    /// <param name="finalRequestUri">
    /// Absolute request URI after redirects.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="httpStatusCode"/> is outside 100 through 599.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="eTag"/> is empty or whitespace only,
    /// or <paramref name="finalRequestUri"/> is relative.
    /// </exception>
    public MvtFetchMetadata(
        int? httpStatusCode = null,
        string? eTag = null,
        DateTimeOffset? lastModified = null,
        DateTimeOffset? expires = null,
        RetryAfterHint? retryAfter = null,
        Uri? finalRequestUri = null)
    {
        if (httpStatusCode is < 100 or > 599)
        {
            throw new ArgumentOutOfRangeException(
                nameof(httpStatusCode), httpStatusCode,
                "The HTTP status code must be in [100, 599].");
        }

        if (eTag is not null && string.IsNullOrWhiteSpace(eTag))
        {
            throw new ArgumentException(
                "The ETag must not be empty; use null to indicate absence.", nameof(eTag));
        }

        if (finalRequestUri is not null && !finalRequestUri.IsAbsoluteUri)
        {
            throw new ArgumentException(
                "The final request URI must be absolute.", nameof(finalRequestUri));
        }

        HttpStatusCode = httpStatusCode;
        ETag = eTag;
        LastModified = lastModified;
        Expires = expires;
        RetryAfter = retryAfter;
        FinalRequestUri = finalRequestUri;
    }

    /// <summary>HTTP status, or null for non-HTTP sources.</summary>
    public int? HttpStatusCode { get; }

    /// <summary>ETag, or null if absent.</summary>
    public string? ETag { get; }

    /// <summary><c>Last-Modified</c>。</summary>
    public DateTimeOffset? LastModified { get; }

    /// <summary><c>Expires</c>。</summary>
    public DateTimeOffset? Expires { get; }

    /// <summary>Unresolved Retry-After value.</summary>
    public RetryAfterHint? RetryAfter { get; }

    /// <summary>Final request URI after redirects.</summary>
    public Uri? FinalRequestUri { get; }
}
