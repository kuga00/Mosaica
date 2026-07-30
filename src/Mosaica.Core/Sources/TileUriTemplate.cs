using System.Globalization;
using System.Text;

namespace Mosaica.Core.Sources;

/// <summary>
/// Tile URL template containing {z}, {x} and {y}.
/// </summary>
/// <remarks>
/// <para>
/// Successful construction guarantees an absolute URI for every <see cref="TileId"/>.
/// Validate immediately rather than waiting for a fetch.
/// The template is held by <see cref="MvtTileSourceDescriptor"/>,
/// so errors should surface when the source is created.
/// </para>
/// <para>
/// Placeholders are allowed only in the path and query.
/// Reject them in the scheme, authority (credentials, host or port) and fragment.
/// Authority substitution may parse for sample values but fail for another tile,
/// for example when :{x} exceeds the port range.
/// HTTP omits fragments, so tiles differing only there would send identical requests.
/// </para>
/// <para>
/// Do not restrict schemes here. The HTTP implementation knows the transport
/// and enforces HTTP or HTTPS. Restricting this type would prevent future
/// sources using schemes such as file://.
/// </para>
/// </remarks>
public sealed class TileUriTemplate
{
    private const string ZoomPlaceholder = "z";
    private const string ColumnPlaceholder = "x";
    private const string RowPlaceholder = "y";

    private readonly string _template;

    /// <summary>
    /// Validates and creates a template.
    /// </summary>
    /// <param name="template">
    /// URI template containing exactly one each of {z}, {x} and {y}.
    /// </param>
    /// <remarks>
    /// <para>
    /// Validation proceeds in order:
    /// </para>
    /// <list type="number">
    /// <item>Match braces and enumerate placeholders.</item>
    /// <item>Require exactly one each of {z}, {x} and {y}.</item>
    /// <item>Check that a sample expansion parses as an absolute URI.</item>
    /// </list>
    /// <para>
    /// Compare every placeholder against the exact set of known names.
    /// Checking only for required substrings could miss names such as {zoom}.
    /// Reject unknown names even if all three required names appear.
    /// </para>
    /// <para>
    /// Escaped braces ({{ and }}) are not supported.
    /// Literal braces would complicate validation without a current use case.
    /// Add them explicitly to the specification if needed.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The template is null.</exception>
    /// <exception cref="ArgumentException">
    /// The template is empty, contains unmatched braces, unknown or duplicate
    /// placeholders, or does not expand to an absolute URI.
    /// </exception>
    public TileUriTemplate(string template)
    {
        ArgumentNullException.ThrowIfNull(template);

        if (string.IsNullOrWhiteSpace(template))
        {
            throw new ArgumentException("The template must not be empty.", nameof(template));
        }

        ValidatePlaceholders(template, nameof(template));

        // Restrict placeholders to the path and query.
        // Otherwise a sample expansion would not guarantee all cases below.
        ValidatePlaceholderRegions(template, nameof(template));

        // Verify that a sample expansion yields an absolute URI.
        // Given the location restrictions, one check covers every TileId.
        var probe = Substitute(template, 0, 0, 0);

        if (!Uri.TryCreate(probe, UriKind.Absolute, out _))
        {
            throw new ArgumentException(
                $"The template does not expand to an absolute URI (probe: '{probe}').",
                nameof(template));
        }

        _template = template;
    }

    /// <summary>
    /// Builds a tile URI.
    /// </summary>
    /// <param name="tile">Canonical XYZ tile identifier.</param>
    /// <param name="scheme">
    /// Y ordering. Only <see cref="TileScheme.Tms"/> replaces Y with
    /// 2^z - 1 - Y during expansion.
    /// </param>
    /// <remarks>
    /// The original tile is unchanged. TMS Y is never stored;
    /// results, cache keys and diagnostics retain canonical XYZ.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The scheme is not a defined value.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Expansion did not produce an absolute URI. Constructor validation should
    /// prevent this, but fail explicitly if it happens.
    /// </exception>
    public Uri Expand(TileId tile, TileScheme scheme)
    {
        if (!Enum.IsDefined(scheme))
        {
            throw new ArgumentOutOfRangeException(
                nameof(scheme), scheme, "The scheme is not a defined value.");
        }

        var row = scheme == TileScheme.Tms
            ? TileId.TileCount(tile.Z) - 1 - tile.Y
            : tile.Y;

        var expanded = Substitute(_template, tile.Z, tile.X, row);

        if (!Uri.TryCreate(expanded, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException(
                $"The template expanded to '{expanded}', which is not an absolute URI.");
        }

        return uri;
    }

    /// <summary>Validated template string.</summary>
    public override string ToString() => _template;

    /// <summary>
    /// Enumerates placeholders and checks each against the known set.
    /// </summary>
    private static void ValidatePlaceholders(string template, string paramName)
    {
        var zoom = 0;
        var column = 0;
        var row = 0;

        for (var i = 0; i < template.Length; i++)
        {
            var c = template[i];

            // Catch a closing brace without a matching opening brace.
            // Searching only from an opening brace to the next closing brace misses stray closers.
            if (c == '}')
            {
                throw new ArgumentException(
                    $"The template has an unmatched '}}' at index {i}.", paramName);
            }

            if (c != '{')
            {
                continue;
            }

            var end = template.IndexOf('}', i + 1);

            if (end < 0)
            {
                throw new ArgumentException(
                    $"The template has an unterminated '{{' at index {i}.", paramName);
            }

            var name = template[(i + 1)..end];

            if (name.Length == 0)
            {
                throw new ArgumentException(
                    $"The template has an empty placeholder at index {i}.", paramName);
            }

            if (name.Contains('{'))
            {
                throw new ArgumentException(
                    $"The template has a nested '{{' at index {i}.", paramName);
            }

            switch (name)
            {
                case ZoomPlaceholder:
                    zoom++;
                    break;
                case ColumnPlaceholder:
                    column++;
                    break;
                case RowPlaceholder:
                    row++;
                    break;
                default:
                    throw new ArgumentException(
                        $"The template has an unsupported placeholder '{{{name}}}'. "
                        + "Only {z}, {x} and {y} are supported.",
                        paramName);
            }

            i = end;
        }

        RequireExactlyOne(zoom, ZoomPlaceholder, paramName);
        RequireExactlyOne(column, ColumnPlaceholder, paramName);
        RequireExactlyOne(row, RowPlaceholder, paramName);
    }

    /// <summary>
    /// Checks that placeholders occur only in the path or query.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A sample expansion alone is not sufficient.
    /// For example, http://example.com:{x}/{z}/{y} with x = 0
    /// is an absolute URI with port 0, but x = 70000 exceeds
    /// the port range. Allowing placeholders in the authority would break
    /// the guarantee that every tile can be expanded after construction.
    /// </para>
    /// <para>
    /// In the path and query, additional digits of a nonnegative decimal
    /// integer do not change the syntax, so one sample covers
    /// every <see cref="TileId"/>.
    /// </para>
    /// <para>
    /// Reject placeholders in fragments too. Although syntactically valid,
    /// fragments are omitted from HTTP requests and could hide tile differences.
    /// Reject these templates up front rather than silently fetching the wrong data.
    /// </para>
    /// </remarks>
    private static void ValidatePlaceholderRegions(string template, string paramName)
    {
        // Scan the raw template to locate the end of the authority.
        //
        // Do not use IndexOf on the sample URI's AbsolutePath to infer
        // the boundary in the raw template. A query-only template has an
        // implicit path of "/" that would match the first slash in "http://".
        // The prefix would be "http:", leaving authority placeholders unchecked.

        // RFC 3986 schemes contain letters, digits and +-. but never the colon separator.
        var schemeEnd = template.IndexOf(':', StringComparison.Ordinal);

        if (schemeEnd < 0)
        {
            throw new ArgumentException(
                "The template must start with a URI scheme.", paramName);
        }

        // After a leading "//", the first slash, question mark or hash ends the
        // authority. Without "//" there is no authority.
        var authorityEnd = schemeEnd + 1;

        if (template.AsSpan(authorityEnd).StartsWith("//"))
        {
            authorityEnd += 2;

            while (authorityEnd < template.Length
                && template[authorityEnd] is not ('/' or '?' or '#'))
            {
                authorityEnd++;
            }
        }

        // Forbid placeholders in the scheme and authority.
        // Sample values might parse where other tile numbers fail.
        if (template.AsSpan(0, authorityEnd).Contains('{'))
        {
            throw new ArgumentException(
                "The template must not use placeholders in the scheme or authority "
                + "(userinfo, host or port); only the path and query are allowed.",
                paramName);
        }

        // HTTP omits fragments, so substitutions there cannot distinguish requests.
        var hash = template.IndexOf('#', StringComparison.Ordinal);

        if (hash >= 0 && template.AsSpan(hash).Contains('{'))
        {
            throw new ArgumentException(
                "The template must not use placeholders in the fragment; "
                + "fragments are not sent with HTTP requests.",
                paramName);
        }
    }

    private static void RequireExactlyOne(int count, string name, string paramName)
    {
        if (count != 1)
        {
            throw new ArgumentException(
                $"The template must contain exactly one '{{{name}}}', but it had {count}.",
                paramName);
        }
    }

    /// <summary>
    /// Substitute unsigned decimal digits without padding.
    /// </summary>
    private static string Substitute(string template, int z, int x, int y)
    {
        var builder = new StringBuilder(template.Length + 16);

        for (var i = 0; i < template.Length; i++)
        {
            if (template[i] != '{')
            {
                builder.Append(template[i]);
                continue;
            }

            // Validation guarantees a matching closing brace.
            var end = template.IndexOf('}', i + 1);
            var name = template[(i + 1)..end];

            var value = name switch
            {
                ZoomPlaceholder => z,
                ColumnPlaceholder => x,
                RowPlaceholder => y,
                _ => throw new InvalidOperationException(
                    $"Unexpected placeholder '{{{name}}}' survived validation."),
            };

            // Use culture-independent decimal notation.
            builder.Append(value.ToString(CultureInfo.InvariantCulture));

            i = end;
        }

        return builder.ToString();
    }
}
