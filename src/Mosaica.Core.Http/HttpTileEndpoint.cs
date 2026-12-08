using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.Core.Http;

/// <summary>
/// HTTP-specific URI expansion for a tile source.
/// </summary>
/// <remarks>
/// <see cref="TileUriTemplate"/> remains transport-agnostic. This endpoint
/// applies the selected tile scheme and validates that the expanded URI is
/// suitable for HTTP before a source is constructed.
/// </remarks>
internal sealed class HttpTileEndpoint
{
    /// <summary>
    /// Creates an HTTP endpoint from a transport-agnostic tile template.
    /// </summary>
    /// <param name="template">The tile URI template to expand.</param>
    /// <param name="scheme">The row ordering used by the endpoint.</param>
    /// <exception cref="ArgumentNullException">The template is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The scheme is not defined.</exception>
    /// <exception cref="ArgumentException">The expanded URI does not use HTTP or HTTPS.</exception>
    public HttpTileEndpoint(
        TileUriTemplate template,
        TileScheme scheme = TileScheme.Xyz)
    {
        ArgumentNullException.ThrowIfNull(template);

        if (!Enum.IsDefined(scheme))
        {
            throw new ArgumentOutOfRangeException(
                nameof(scheme),
                scheme,
                "The scheme is not a defined value.");
        }

        // Do not use a string prefix check here. Uri.Scheme is authoritative
        // and handles case normalization as well as values such as
        // "https+foo" correctly.
        var probe = template.Expand(new TileId(0, 0, 0), scheme);
        if (!probe.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !probe.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"The template scheme must be http or https, but was '{probe.Scheme}'.",
                nameof(template));
        }

        Template = template;
        Scheme = scheme;
    }

    /// <summary>The transport-agnostic template used by this endpoint.</summary>
    public TileUriTemplate Template { get; }

    /// <summary>The row ordering applied while expanding tile identifiers.</summary>
    public TileScheme Scheme { get; }

    /// <summary>Builds the HTTP URI for a canonical XYZ tile identifier.</summary>
    /// <param name="tile">The tile identifier to expand.</param>
    public Uri BuildUri(TileId tile) => Template.Expand(tile, Scheme);
}
