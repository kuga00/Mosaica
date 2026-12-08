namespace Mosaica.Style;

internal enum StyleAssetResourceKind
{
    Glyphs = 0,
    Sprite = 1,
}

internal sealed class StyleAssetAttributionMetadata
{
    public StyleAssetAttributionMetadata(
        StyleAssetResourceKind kind,
        string resourceId,
        string contentIdentity,
        string? attribution,
        string? attributionProfileId,
        bool isAttributionNotRequired)
    {
        Kind = ValidateKind(kind, nameof(kind));
        ResourceId = ValidateText(resourceId, nameof(resourceId));
        ContentIdentity = ValidateText(contentIdentity, nameof(contentIdentity));
        Attribution = ValidateOptionalText(attribution, nameof(attribution));
        AttributionProfileId = ValidateOptionalText(attributionProfileId, nameof(attributionProfileId));
        if (isAttributionNotRequired && (Attribution is not null || AttributionProfileId is not null))
            throw new ArgumentException(
                "Attribution metadata cannot combine NotRequired with raw attribution or a profile.",
                nameof(isAttributionNotRequired));
        IsAttributionNotRequired = isAttributionNotRequired;
    }

    public StyleAssetResourceKind Kind { get; }
    public string ResourceId { get; }
    public string ContentIdentity { get; }
    public string? Attribution { get; }
    public string? AttributionProfileId { get; }
    public bool IsAttributionNotRequired { get; }

    private static StyleAssetResourceKind ValidateKind(StyleAssetResourceKind value, string parameterName) => value switch
    {
        StyleAssetResourceKind.Glyphs or StyleAssetResourceKind.Sprite => value,
        _ => throw new ArgumentOutOfRangeException(parameterName, value, "Value is outside the closed enum."),
    };

    private static string ValidateText(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (string.IsNullOrWhiteSpace(value) || !string.Equals(value, value.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Value must be nonblank and have no leading or trailing whitespace.", parameterName);
        return value;
    }

    private static string? ValidateOptionalText(string? value, string parameterName) =>
        value is null ? null : ValidateText(value, parameterName);
}

internal interface IStyleAssetAttributionProvider
{
    bool TryGetAttributionMetadata(
        StyleAssetResourceKind kind,
        string resourceId,
        out StyleAssetAttributionMetadata? metadata);
}
