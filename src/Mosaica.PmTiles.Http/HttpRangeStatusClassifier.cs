namespace Mosaica.PmTiles.Http;

/// <summary>Classification of an HTTP response before its body is read.</summary>
internal enum HttpRangeOutcome
{
    Data,
    Transient,
    Permanent,
}

/// <summary>Maps HTTP status codes to the range-reader transport outcome.</summary>
internal static class HttpRangeStatusClassifier
{
    internal static HttpRangeOutcome Classify(int statusCode) =>
        statusCode switch
        {
            206 => HttpRangeOutcome.Data,
            408 or 429 => HttpRangeOutcome.Transient,
            >= 500 and <= 599 => HttpRangeOutcome.Transient,
            _ => HttpRangeOutcome.Permanent,
        };
}
