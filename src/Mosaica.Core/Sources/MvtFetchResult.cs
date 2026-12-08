namespace Mosaica.Core.Sources;

/// <summary>
/// Result of fetching a tile.
/// </summary>
/// <remarks>
/// <para>
/// Four possible states: <see cref="Data"/> / <see cref="NoData"/> /
/// <see cref="TransientFailure"/> / <see cref="PermanentFailure"/>。
/// Use type patterns such as <c>result is MvtFetchResult.Data data</c>.
/// </para>
/// <para>
/// There is no separate enum discriminator: an enum and a runtime type
/// could otherwise disagree.
/// </para>
/// <para>
/// An abstract class avoids the invalid default of a tagged struct:
/// a result claiming to contain data but lacking a payload
/// could be created without calling a constructor.
/// Here the default is null, detectable with non-nullable references.
/// </para>
/// <para>
/// All four states retain <see cref="Tile"/> even when an out-of-coverage
/// request needs no network access.
/// </para>
/// </remarks>
internal abstract class MvtFetchResult
{
    // Prevent external derivation. New states require changing this file.
    private protected MvtFetchResult(TileId tile, MvtFetchMetadata? metadata)
    {
        Tile = tile;
        Metadata = metadata;
    }

    /// <summary>
    /// Requested tile in canonical XYZ coordinates,
    /// never with the TMS Y flip applied.
    /// </summary>
    public TileId Tile { get; }

    /// <summary>
    /// Metadata, or null if no request was sent, for example outside coverage.
    /// </summary>
    public MvtFetchMetadata? Metadata { get; }

    /// <summary>
    /// Creates a successful result with tile data.
    /// </summary>
    /// <param name="tile">Requested tile in canonical XYZ coordinates.</param>
    /// <param name="payload">
    /// Nonempty MVT bytes.
    /// The result copies the buffer, so later changes to the original are harmless.
    /// </param>
    /// <param name="metadata">Fetch metadata.</param>
    /// <remarks>
    /// Accepting <see cref="ReadOnlySpan{T}"/> forces a copy because
    /// the result cannot retain a span.
    /// A <see cref="ReadOnlyMemory{T}"/> parameter could accidentally be retained.
    /// </remarks>
    /// <exception cref="ArgumentException">The payload is empty.</exception>
    public static Data FromData(
        TileId tile,
        ReadOnlySpan<byte> payload,
        MvtFetchMetadata? metadata = null) =>
        // Copy to an array here because a span cannot be retained.
        // Data.Create validates input and is the sole route to the constructor.
        Data.Create(tile, payload.ToArray(), metadata);

    /// <summary>
    /// Creates a result without copying an owned buffer.
    /// </summary>
    /// <param name="tile">Requested tile in canonical XYZ coordinates.</param>
    /// <param name="payload">
    /// Nonempty MVT bytes.
    /// Ownership transfers to the result. The caller must not modify the array afterward.
    /// </param>
    /// <param name="metadata">Fetch metadata.</param>
    /// <remarks>
    /// <para>
    /// Avoid copying a buffer already filled by the fetcher.
    /// The result cannot enforce the caller's promise not to mutate the array.
    /// Keep this trust boundary inside the assembly rather than imposing it
    /// on public API consumers.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The payload is null.</exception>
    /// <exception cref="ArgumentException">The payload is empty.</exception>
    internal static Data FromOwnedData(
        TileId tile,
        byte[] payload,
        MvtFetchMetadata? metadata = null) =>
        Data.Create(tile, payload, metadata);

    /// <summary>
    /// Creates a no-data result, not a failure.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The reason is not a defined value.
    /// </exception>
    public static NoData FromNoData(
        TileId tile,
        NoDataReason reason,
        MvtFetchMetadata? metadata = null) =>
        NoData.Create(tile, reason, metadata);

    /// <summary>
    /// Creates a retryable failure.
    /// </summary>
    /// <exception cref="ArgumentNullException">The failure is null.</exception>
    public static TransientFailure FromTransientFailure(
        TileId tile,
        FailureInfo failure,
        MvtFetchMetadata? metadata = null) =>
        TransientFailure.Create(tile, failure, metadata);

    /// <summary>
    /// Creates a permanent failure.
    /// </summary>
    /// <exception cref="ArgumentNullException">The failure is null.</exception>
    public static PermanentFailure FromPermanentFailure(
        TileId tile,
        FailureInfo failure,
        MvtFetchMetadata? metadata = null) =>
        PermanentFailure.Create(tile, failure, metadata);

    /// <summary>
    /// Tile data was retrieved.
    /// </summary>
    /// <remarks>
    /// The result owns the bytes in <see cref="Payload"/>, independently
    /// of the lifetime of the HTTP response or stream.
    /// </remarks>
    internal sealed class Data : MvtFetchResult
    {
        // Only Create on this type can call its private constructor.
        // An internal constructor would let friend assemblies such as Mosaica.Core.Http
        // bypass validation and create empty payloads.
        //
        // Nested types can access private members of the enclosing type,
        // but not vice versa. Validation must therefore live here,
        // where the constructor is accessible.
        private Data(TileId tile, byte[] payload, MvtFetchMetadata? metadata)
            : base(tile, metadata) =>
            Payload = payload;

        /// <summary>Nonempty MVT bytes.</summary>
        public ReadOnlyMemory<byte> Payload { get; }

        /// <summary>Validates invariants and creates the result.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="payload"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"><paramref name="payload"/> is empty.</exception>
        internal static Data Create(TileId tile, byte[] payload, MvtFetchMetadata? metadata)
        {
            ArgumentNullException.ThrowIfNull(payload);

            if (payload.Length == 0)
            {
                throw new ArgumentException(
                    "A data result must have a non-empty payload.", nameof(payload));
            }

            return new Data(tile, payload, metadata);
        }
    }

    /// <summary>
    /// No data was available. This is not a failure.
    /// </summary>
    internal sealed class NoData : MvtFetchResult
    {
        private NoData(TileId tile, NoDataReason reason, MvtFetchMetadata? metadata)
            : base(tile, metadata) =>
            Reason = reason;

        /// <summary>Reason for the absence of data.</summary>
        public NoDataReason Reason { get; }

        /// <summary>Validates invariants and creates the result.</summary>
        /// <exception cref="ArgumentOutOfRangeException">
        /// The reason is not a defined value.
        /// </exception>
        internal static NoData Create(TileId tile, NoDataReason reason, MvtFetchMetadata? metadata)
        {
            if (!Enum.IsDefined(reason))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(reason), reason, "The reason is not a defined value.");
            }

            return new NoData(tile, reason, metadata);
        }
    }

    /// <summary>
    /// Transient failure worth retrying.
    /// </summary>
    internal sealed class TransientFailure : MvtFetchResult
    {
        private TransientFailure(TileId tile, FailureInfo failure, MvtFetchMetadata? metadata)
            : base(tile, metadata) =>
            Failure = failure;

        /// <summary>Failure details.</summary>
        public FailureInfo Failure { get; }

        /// <summary>Validates invariants and creates the result.</summary>
        /// <exception cref="ArgumentNullException">The failure is null.</exception>
        internal static TransientFailure Create(
            TileId tile, FailureInfo failure, MvtFetchMetadata? metadata)
        {
            ArgumentNullException.ThrowIfNull(failure);
            return new TransientFailure(tile, failure, metadata);
        }
    }

    /// <summary>
    /// Permanent failure. Retrying will not change the outcome.
    /// </summary>
    internal sealed class PermanentFailure : MvtFetchResult
    {
        private PermanentFailure(TileId tile, FailureInfo failure, MvtFetchMetadata? metadata)
            : base(tile, metadata) =>
            Failure = failure;

        /// <summary>Failure details.</summary>
        public FailureInfo Failure { get; }

        /// <summary>Validates invariants and creates the result.</summary>
        /// <exception cref="ArgumentNullException">The failure is null.</exception>
        internal static PermanentFailure Create(
            TileId tile, FailureInfo failure, MvtFetchMetadata? metadata)
        {
            ArgumentNullException.ThrowIfNull(failure);
            return new PermanentFailure(tile, failure, metadata);
        }
    }
}
