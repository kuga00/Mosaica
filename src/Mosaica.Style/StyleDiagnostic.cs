namespace Mosaica.Style;

internal enum StyleSkipReason
{
    Other,
    UnsupportedSourceType,
    UnsupportedLayerType,
    UnsupportedFeature,
    InvalidValue,
    UndefinedSource,
    SourceSkipped,
}

/// <summary>Identifies the part of a style or rendered feature affected by recovery.</summary>
internal enum RecoveryScope
{
    Root = 0,
    Source,
    Layer,
    Property,
    Feature,
}

/// <summary>Describes the recovery action taken after a style error.</summary>
internal enum DiagnosticDisposition
{
    SkipSource = 0,
    SkipLayer,
    SkipLabel,
    DefaultProperty,
    IgnoreRoot,
}

/// <summary>Describes a style error from which compilation or rendering recovered.</summary>
internal sealed class StyleDiagnostic
{
    public StyleDiagnostic(
        StyleErrorCode code,
        string jsonPath,
        string message,
        RecoveryScope scope,
        DiagnosticDisposition disposition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        Code = code;
        JsonPath = jsonPath;
        Message = message;
        Scope = scope;
        Disposition = disposition;
    }

    public StyleErrorCode Code { get; }
    public string JsonPath { get; }
    public string Message { get; }
    public RecoveryScope Scope { get; }
    public DiagnosticDisposition Disposition { get; }
    internal StyleLoadIssue LoadIssue { get; init; }
    internal string? UndefinedSourceId { get; init; }
    internal string? UnsupportedSourceId { get; init; }
    internal string? SkippedType { get; init; }
    internal string? SkippedLayerId { get; init; }
    internal int LayerIndex { get; init; }
    internal StyleSkipReason SkipReason { get; init; }
}
