namespace Mosaica.Style.Http;

internal enum HttpAssetStatusKind
{
    Found,
    NotFound,
    TransientFailure,
    TerminalFailure,
}

internal static class HttpAssetStatusClassifier
{
    internal static HttpAssetStatusKind Classify(int statusCode) => statusCode switch
    {
        >= 200 and < 300 and not 204 => HttpAssetStatusKind.Found,
        204 or 404 => HttpAssetStatusKind.NotFound,
        408 or 429 or >= 500 and <= 599 => HttpAssetStatusKind.TransientFailure,
        _ => HttpAssetStatusKind.TerminalFailure,
    };
}
