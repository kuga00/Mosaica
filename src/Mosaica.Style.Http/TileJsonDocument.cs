using System.Collections.ObjectModel;
using Mosaica.Core.Sources;

namespace Mosaica.Style.Http;

internal sealed class TileJsonDocument
{
    internal TileJsonDocument(
        Uri requestUri,
        Uri finalUri,
        string contentIdentity,
        IReadOnlyList<string> tiles,
        int? minZoom,
        int? maxZoom,
        GeoBounds? bounds,
        string scheme,
        string? attribution,
        string? attributionProfileId,
        bool isAttributionNotRequired)
    {
        RequestUri = requestUri ?? throw new ArgumentNullException(nameof(requestUri));
        FinalUri = finalUri ?? throw new ArgumentNullException(nameof(finalUri));
        ArgumentException.ThrowIfNullOrWhiteSpace(contentIdentity);
        ArgumentNullException.ThrowIfNull(tiles);
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        ContentIdentity = contentIdentity;
        Tiles = new ReadOnlyCollection<string>(tiles.ToArray());
        MinZoom = minZoom;
        MaxZoom = maxZoom;
        Bounds = bounds;
        Scheme = scheme;
        Attribution = attribution;
        AttributionProfileId = attributionProfileId;
        IsAttributionNotRequired = isAttributionNotRequired;
    }

    public Uri RequestUri { get; }
    public Uri FinalUri { get; }
    public string ContentIdentity { get; }
    public IReadOnlyList<string> Tiles { get; }
    public int? MinZoom { get; }
    public int? MaxZoom { get; }
    public GeoBounds? Bounds { get; }
    public string Scheme { get; }
    public string? Attribution { get; }
    public string? AttributionProfileId { get; }
    public bool IsAttributionNotRequired { get; }
}
