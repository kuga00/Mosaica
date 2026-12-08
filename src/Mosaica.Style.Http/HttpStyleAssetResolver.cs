using System.Net;
using System.Net.Http;
using System.Text;
using Mosaica.Core.Sources;
using Mosaica.Style;

namespace Mosaica.Style.Http;

/// <summary>Resolves style glyph and sprite assets through a borrowed <see cref="HttpClient"/>.</summary>
internal sealed class HttpStyleAssetResolver : IStyleAssetResolver
{
    private const string InvalidReferenceMessage = "HTTP asset reference is invalid.";
    private const string StatusFailureMessage = "HTTP asset response returned an unsuccessful status.";
    private const string SizeFailureMessage = "HTTP asset response exceeded the byte limit.";
    private const string TransportFailureMessage = "HTTP asset request failed.";
    private const string TimeoutFailureMessage = "HTTP asset request timed out.";

    private readonly HttpClient _client;
    private readonly HttpStyleAssetResolverOptions _options;
    private readonly Func<Uri, HttpRequestMessage> _requestFactory;
    private readonly Func<string, string, Uri> _resolveUri;

    public HttpStyleAssetResolver(
        HttpClient client,
        HttpStyleAssetResolverOptions? options = null)
        : this(client, options, static uri => new HttpRequestMessage(HttpMethod.Get, uri))
    {
    }

    internal HttpStyleAssetResolver(
        HttpClient client,
        HttpStyleAssetResolverOptions? options,
        Func<Uri, HttpRequestMessage> requestFactory,
        Func<string, string, Uri>? resolveUri = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options ?? HttpStyleAssetResolverOptions.Default;
        _requestFactory = requestFactory ?? throw new ArgumentNullException(nameof(requestFactory));
        _resolveUri = resolveUri ?? ResolveHttpUri;
    }

    public ValueTask<StyleAssetResult> ResolveAsync(
        GlyphAssetBindingRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        return ResolveGlyphAsync(request, cancellationToken);
    }

    public ValueTask<StyleAssetResult> ResolveAsync(
        SpriteAssetBindingRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        return ResolveSpriteAsync(request, cancellationToken);
    }

    private async ValueTask<StyleAssetResult> ResolveGlyphAsync(
        GlyphAssetBindingRequest request,
        CancellationToken cancellationToken)
    {
        Uri uri;
        try
        {
            var expanded = ExpandGlyphTemplate(request.OriginalReference, request.FontStack, request.Range);
            uri = _resolveUri(expanded, request.Base.Value);
        }
        catch (Exception exception) when (IsLocalValidationException(exception))
        {
            return TerminalFailure(InvalidReferenceMessage);
        }

        return await ResolveHttpAsync(uri, _options.MaxGlyphBytes, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StyleAssetResult> ResolveSpriteAsync(
        SpriteAssetBindingRequest request,
        CancellationToken cancellationToken)
    {
        Uri uri;
        int limit;
        try
        {
            uri = _resolveUri(request.OriginalReference, request.Base.Value);
            var suffix = GetSpriteSuffix(request.ArtifactKind, request.PixelRatio);
            uri = AppendPathSuffix(uri, suffix);
            limit = request.ArtifactKind is SpriteArtifactKind.Json
                ? _options.MaxSpriteJsonBytes
                : _options.MaxSpritePngBytes;
        }
        catch (Exception exception) when (IsLocalValidationException(exception))
        {
            return TerminalFailure(InvalidReferenceMessage);
        }

        return await ResolveHttpAsync(uri, limit, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StyleAssetResult> ResolveHttpAsync(
        Uri uri,
        int limit,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = _requestFactory(uri);
            using var response = await _client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            var statusKind = HttpAssetStatusClassifier.Classify((int)response.StatusCode);
            switch (statusKind)
            {
                case HttpAssetStatusKind.NotFound:
                    return StyleAssetResult.FromNotFound();
                case HttpAssetStatusKind.TransientFailure:
                    return Failure(
                        TransportFailureMessage,
                        StyleAssetRetryDisposition.Transient);
                case HttpAssetStatusKind.TerminalFailure:
                    return TerminalFailure(StatusFailureMessage);
            }

            var content = response.Content;
            var contentLength = content.Headers.ContentLength;
            if (contentLength is > 0 && contentLength.Value > limit)
            {
                return TerminalFailure(SizeFailureMessage);
            }

            var read = await ReadBoundedAsync(content, limit, cancellationToken).ConfigureAwait(false);
            return read.ExceededLimit
                ? TerminalFailure(SizeFailureMessage)
                : StyleAssetResult.FromFound(read.Bytes);
        }
        catch (OperationCanceledException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(
                TimeoutFailureMessage,
                StyleAssetRetryDisposition.Transient,
                new TimeoutException(TimeoutFailureMessage, exception));
        }
        catch (HttpRequestException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(
                TransportFailureMessage,
                StyleAssetRetryDisposition.Transient,
                exception);
        }
        catch (IOException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(
                TransportFailureMessage,
                StyleAssetRetryDisposition.Transient,
                exception);
        }
    }

    private static async ValueTask<ReadResult> ReadBoundedAsync(
        HttpContent content,
        int limit,
        CancellationToken cancellationToken)
    {
        var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[Math.Min(81_920, limit + 1)];
        using var output = new MemoryStream(Math.Min(limit, 81_920));
        var total = 0;

        while (total <= limit)
        {
            var requested = Math.Min(buffer.Length, limit + 1 - total);
            if (requested == 0)
            {
                break;
            }

            var count = await stream.ReadAsync(
                buffer.AsMemory(0, requested),
                cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return new ReadResult(output.ToArray(), false);
            }

            if (count > limit - total)
            {
                return new ReadResult([], true);
            }

            output.Write(buffer, 0, count);
            total += count;
        }

        return new ReadResult([], true);
    }

    private static string ExpandGlyphTemplate(
        string template,
        IReadOnlyList<string> fontStack,
        string range)
    {
        var fontStackValue = Uri.EscapeDataString(string.Join(",", fontStack));
        var rangeValue = Uri.EscapeDataString(range);
        var builder = new StringBuilder(template.Length + fontStackValue.Length + rangeValue.Length);
        var fontSeen = false;
        var rangeSeen = false;

        for (var index = 0; index < template.Length; index++)
        {
            switch (template[index])
            {
                case '}':
                    throw new HttpAssetLocalException();
                case '{':
                {
                    var close = template.IndexOf('}', index + 1);
                    if (close < 0)
                    {
                        throw new HttpAssetLocalException();
                    }

                    var placeholder = template[(index + 1)..close];
                    if (placeholder == "fontstack")
                    {
                        if (fontSeen)
                        {
                            throw new HttpAssetLocalException();
                        }

                        fontSeen = true;
                        builder.Append(fontStackValue);
                    }
                    else if (placeholder == "range")
                    {
                        if (rangeSeen)
                        {
                            throw new HttpAssetLocalException();
                        }

                        rangeSeen = true;
                        builder.Append(rangeValue);
                    }
                    else
                    {
                        throw new HttpAssetLocalException();
                    }

                    index = close;
                    break;
                }
                default:
                    builder.Append(template[index]);
                    break;
            }
        }

        if (!fontSeen || !rangeSeen)
        {
            throw new HttpAssetLocalException();
        }

        return builder.ToString();
    }

    private static Uri ResolveHttpUri(string reference, string baseValue)
    {
        if (!Uri.TryCreate(reference, UriKind.RelativeOrAbsolute, out var parsed))
        {
            throw new HttpAssetLocalException();
        }

        Uri absolute;
        if (parsed.IsAbsoluteUri)
        {
            absolute = parsed;
        }
        else
        {
            if (!Uri.TryCreate(baseValue, UriKind.Absolute, out var baseUri))
            {
                throw new HttpAssetLocalException();
            }

            absolute = new Uri(baseUri, parsed);
        }

        if (!absolute.IsAbsoluteUri
            || (!string.Equals(absolute.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(absolute.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            throw new HttpAssetLocalException();
        }

        return absolute;
    }

    private static Uri AppendPathSuffix(Uri absolute, string suffix)
    {
        var escaped = absolute.GetComponents(UriComponents.AbsoluteUri, UriFormat.UriEscaped);
        var queryIndex = escaped.IndexOf('?');
        var fragmentIndex = escaped.IndexOf('#');
        var insertion = queryIndex >= 0 && fragmentIndex >= 0
            ? Math.Min(queryIndex, fragmentIndex)
            : Math.Max(queryIndex, fragmentIndex);
        if (insertion < 0)
        {
            insertion = escaped.Length;
        }

        return new Uri(escaped.Insert(insertion, suffix), UriKind.Absolute);
    }

    private static string GetSpriteSuffix(SpriteArtifactKind artifactKind, SpritePixelRatio pixelRatio) =>
        (artifactKind, pixelRatio) switch
        {
            (SpriteArtifactKind.Json, SpritePixelRatio.OneX) => ".json",
            (SpriteArtifactKind.Png, SpritePixelRatio.OneX) => ".png",
            (SpriteArtifactKind.Json, SpritePixelRatio.TwoX) => "@2x.json",
            (SpriteArtifactKind.Png, SpritePixelRatio.TwoX) => "@2x.png",
            _ => throw new HttpAssetLocalException(),
        };

    private static bool IsLocalValidationException(Exception exception) =>
        exception is HttpAssetLocalException or UriFormatException or ArgumentException;

    private static StyleAssetResult TerminalFailure(string message, Exception? exception = null) =>
        Failure(message, StyleAssetRetryDisposition.Terminal, exception);

    private static StyleAssetResult Failure(
        string message,
        StyleAssetRetryDisposition disposition,
        Exception? exception = null) =>
        StyleAssetResult.FromFailure(new FailureInfo(message, exception), disposition);

    private sealed class HttpAssetLocalException : Exception
    {
    }

    private readonly record struct ReadResult(byte[] Bytes, bool ExceededLimit);
}
