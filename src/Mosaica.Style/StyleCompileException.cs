namespace Mosaica.Style;

/// <summary>Reports a failure to compile the validated minimal subset of MapLibre Style JSON.</summary>
internal sealed class StyleCompileException : Exception
{
    internal StyleCompileException(
        StyleErrorCode code,
        string jsonPath,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        JsonPath = jsonPath;
    }

    internal StyleSkipReason SkipReason { get; init; }
    internal StyleLoadIssue LoadIssue { get; init; }

    /// <summary>Gets the category of failure.</summary>
    public StyleErrorCode Code { get; }

    /// <summary>
    /// Gets the structured location of the invalid JSON value.
    /// Child locations are root-relative and omit <c>$.</c>; the document root itself is <c>$</c>.
    /// </summary>
    public string JsonPath { get; }
}

internal enum StyleLoadIssue
{
    None,
    InvalidVersion,
    UnsupportedVersion,
    MissingSourceReference,
    MultipleTileUrls,
    InsecureTileJsonUrl,
}

/// <summary>Identifies categories of style compilation failure.</summary>
internal enum StyleErrorCode
{
    Syntax = 0,
    MissingRequiredProperty,
    InvalidValue,
    Unsupported,
    DuplicateProperty,
    UndefinedSource,
}
