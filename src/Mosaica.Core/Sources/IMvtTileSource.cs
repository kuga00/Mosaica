namespace Mosaica.Core.Sources;

/// <summary>
/// Fetches raw vector tile bytes.
/// </summary>
/// <remarks>
/// <para>
/// Returns MVT bytes without decoding them.
/// MvtDecoder interprets the bytes separately so caching, retries
/// and cancellation stay in the fetch layer.
/// </para>
/// <para>
/// Implementations must observe these rules, which the interface cannot enforce:
/// </para>
/// <list type="number">
/// <item>
/// If <see cref="MvtTileSourceDescriptor.GetAvailability"/> returns
/// anything other than <see cref="TileAvailability.Available"/>, return
/// the corresponding <see cref="MvtFetchResult.NoData"/> without network access.
/// </item>
/// <item>
/// Propagate caller cancellation as <see cref="OperationCanceledException"/>,
/// never as <see cref="MvtFetchResult.TransientFailure"/>.
/// Cancellation is a requested outcome, not a failure.
/// </item>
/// <item>
/// Preserve the requested canonical XYZ in <see cref="MvtFetchResult.Tile"/>.
/// </item>
/// <item>
/// Do not retry internally. Expose Retry-After via
/// <see cref="MvtFetchMetadata.RetryAfter"/> and let the caller decide.
/// </item>
/// </list>
/// <para>
/// These rules are documented, not enforced by the type system.
/// Use the shared <see cref="MvtTileSourceDescriptor.GetAvailability"/>
/// to avoid inconsistent coverage checks.
/// Each implementation needs tests for behavior such as avoiding network
/// requests and propagating cancellation.
/// </para>
/// </remarks>
internal interface IMvtTileSource
{
    /// <summary>Descriptor for this source.</summary>
    MvtTileSourceDescriptor Descriptor { get; }

    /// <summary>
    /// Fetches the tile bytes.
    /// </summary>
    /// <param name="tile">Canonical XYZ tile identifier.</param>
    /// <param name="cancellationToken">
    /// Required cancellation token. No default prevents accidental omission.
    /// </param>
    /// <returns>
    /// Fetch result. Out-of-coverage requests return
    /// <see cref="MvtFetchResult.NoData"/> rather than throwing.
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled.
    /// </exception>
    ValueTask<MvtFetchResult> FetchAsync(TileId tile, CancellationToken cancellationToken);
}
