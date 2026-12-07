using Mosaica.Style;
using System.Text.RegularExpressions;

namespace Mosaica.Hosting.Skia;

public sealed class MapStyleLoadException : Exception
{
    internal Exception Cause { get; }
    internal MapStyleSourcePlanFailure? SourceFailure { get; }

    internal MapStyleLoadException(Uri? uri, bool reading, Exception cause)
        : base(reading ? "The map style could not be read." : "The map style is invalid or unsupported.")
    {
        SourceFailure = cause as MapStyleSourcePlanFailure;
        Cause = SourceFailure?.InnerException ?? cause;
        StyleUri = uri?.Scheme switch
        {
            "http" => new Uri("http://redacted.invalid/"),
            "https" => new Uri("https://redacted.invalid/"),
            "file" => new Uri("file:///"),
            _ => null,
        };
        if (Cause is StyleCompileException { JsonPath: { Length: <= 128 } path }
            && Regex.IsMatch(path, @"\A(?:\$|version|sources|glyphs|sprite|layers(?:\[[0-9]+\])?(?:\.(?:type|id|source|filter|paint|layout))?)\z",
                RegexOptions.CultureInvariant))
            JsonPath = path;
        // Never put the raw cause in InnerException, Data, or the message.
    }

    public Uri? StyleUri { get; }
    public string? JsonPath { get; }
}
