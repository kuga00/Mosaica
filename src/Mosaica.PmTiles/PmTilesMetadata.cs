namespace Mosaica.PmTiles;

/// <summary>Attribution metadata captured while opening a PMTiles archive.</summary>
internal sealed class PmTilesMetadata
{
    internal PmTilesMetadata(
        string contentIdentity,
        string? attribution,
        string? attributionProfileId,
        bool isAttributionNotRequired)
    {
        ContentIdentity = contentIdentity;
        Attribution = attribution;
        AttributionProfileId = attributionProfileId;
        IsAttributionNotRequired = isAttributionNotRequired;
    }

    /// <summary>An opaque identity scoped to this source-open instance.</summary>
    public string ContentIdentity { get; }

    /// <summary>Raw attribution markup supplied by the archive, if any.</summary>
    public string? Attribution { get; }

    /// <summary>An explicitly selected attribution profile, if any.</summary>
    public string? AttributionProfileId { get; }

    /// <summary>Whether the archive explicitly declares that attribution is unnecessary.</summary>
    public bool IsAttributionNotRequired { get; }
}
