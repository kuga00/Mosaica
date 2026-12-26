using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using Mosaica.Control;
using Mosaica.Core.Sources;
using Mosaica.PmTiles;
using Mosaica.Style;

namespace Mosaica.Hosting.Skia;

internal static class MapLoadProblemClassifier
{
    internal static MapLoadProblem Classify(Exception? exception)
    {
        if (exception is not null && ResourceLoadExceptionInfo.GetIssue(exception) is { } issue)
            return issue == ResourceLoadIssue.MultipleTileUrls
                ? MapLoadProblem.MultipleTileUrls : MapLoadProblem.Unspecified;

        return exception switch
        {
            MapStyleLoadException load => load.Problem,
            MapStyleSourcePlanFailure plan => Classify(plan.InnerException),
            MapStylePreparationFailure preparation => Classify(preparation.InnerException),
            StyleCompileException { LoadIssue: StyleLoadIssue.MissingSourceReference } => MapLoadProblem.Unspecified,
            StyleCompileException { LoadIssue: StyleLoadIssue.UnsupportedVersion } => MapLoadProblem.UnsupportedStyleVersion,
            StyleCompileException { LoadIssue: StyleLoadIssue.InvalidVersion } => MapLoadProblem.InvalidStyle,
            StyleCompileException { LoadIssue: StyleLoadIssue.MultipleTileUrls } => MapLoadProblem.MultipleTileUrls,
            StyleCompileException { LoadIssue: StyleLoadIssue.InsecureTileJsonUrl } => MapLoadProblem.InsecureTileJsonUrl,
            StyleCompileException { SkipReason: StyleSkipReason.UnsupportedSourceType } => MapLoadProblem.UnsupportedSourceType,
            StyleCompileException { Code: StyleErrorCode.Syntax } => MapLoadProblem.InvalidContent,
            StyleCompileException { Code: StyleErrorCode.InvalidValue or StyleErrorCode.MissingRequiredProperty
                or StyleErrorCode.DuplicateProperty } => MapLoadProblem.InvalidStyle,
            FileNotFoundException or DirectoryNotFoundException => MapLoadProblem.NotFound,
            UnauthorizedAccessException => MapLoadProblem.AccessDenied,
            PmTilesTransportException { HttpStatusCode: int status } => ClassifyHttpStatus(status),
            PmTilesTransportException { IsTransient: true } => MapLoadProblem.Unavailable,
            HttpRequestException { StatusCode: { } status } => ClassifyHttpStatus((int)status),
            HttpRequestException { HttpRequestError: HttpRequestError.Unknown or HttpRequestError.ConnectionError
                or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded } => MapLoadProblem.Unavailable,
            HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded or HttpRequestError.ConnectionError }
                => MapLoadProblem.Unavailable,
            TimeoutException or SocketException or OperationCanceledException { InnerException: TimeoutException }
                => MapLoadProblem.Unavailable,
            PmTilesArchiveException or InvalidDataException or JsonException => MapLoadProblem.InvalidContent,
            _ => MapLoadProblem.Unspecified,
        };
    }

    internal static MapLoadProblem ClassifyHttpStatus(int status) => status switch
    {
        404 or 410 => MapLoadProblem.NotFound,
        401 or 403 => MapLoadProblem.AccessDenied,
        408 or 429 or >= 500 and <= 599 => MapLoadProblem.Unavailable,
        _ => MapLoadProblem.Unspecified,
    };
}
