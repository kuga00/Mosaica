namespace Mosaica.Core.Sources;

/// <summary>
/// Reason no tile data was obtained.
/// </summary>
/// <remarks>
/// <para>
/// Distinguish requests outside configured coverage from missing server tiles
/// so diagnostics can separate configuration errors from missing data.
/// </para>
/// </remarks>
internal enum NoDataReason
{
    /// <summary>Zoom outside source coverage. No network request.</summary>
    OutOfZoomRange = 0,

    /// <summary>Location outside source coverage. No network request.</summary>
    OutOfBounds = 1,

    /// <summary>The server lacks this tile (for example, HTTP 404).</summary>
    NotFound = 2,

    /// <summary>The server explicitly reported empty content (for example, HTTP 204).</summary>
    Empty = 3,
}
