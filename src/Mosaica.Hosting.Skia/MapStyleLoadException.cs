using Mosaica.Control;
using Mosaica.Style;
using System.Text.RegularExpressions;

namespace Mosaica.Hosting.Skia;

/// <summary>An error encountered while reading or parsing a style document.</summary>
public sealed class MapStyleLoadException : Exception
{
    internal Exception Cause { get; }
    internal MapStyleSourcePlanFailure? SourceFailure { get; }

    internal MapStyleLoadException(Uri? uri, bool reading, Exception cause)
        : this(uri, reading, cause, MapLoadProblemClassifier.Classify(cause))
    {
    }

    private MapStyleLoadException(Uri? uri, bool reading, Exception cause, MapLoadProblem problem)
        : base(MapLoadProblemMessages.Get(problem)
            ?? (reading ? "The map style could not be read." : "The map style is invalid or unsupported."))
    {
        Problem = problem;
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

    /// <summary>The reason the style could not be loaded, if known.</summary>
    public MapLoadProblem Problem { get; }

    /// <summary>A redacted URI retaining only the scheme, or null when unavailable.</summary>
    public Uri? StyleUri { get; }
    /// <summary>Location within the JSON document, if available.</summary>
    public string? JsonPath { get; }
}
