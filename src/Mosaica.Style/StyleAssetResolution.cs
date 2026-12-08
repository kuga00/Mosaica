using System.Collections.ObjectModel;
using Mosaica.Core.Sources;

namespace Mosaica.Style;

/// <summary>Describes a glyph asset binding retained from a style document.</summary>
internal sealed class GlyphAssetBindingRequest
{
    internal GlyphAssetBindingRequest(
        string originalReference,
        StyleBaseLocation baseLocation,
        IReadOnlyList<string> fontStack,
        string range)
    {
        ArgumentNullException.ThrowIfNull(originalReference);
        ArgumentNullException.ThrowIfNull(baseLocation);
        ArgumentNullException.ThrowIfNull(fontStack);
        ArgumentNullException.ThrowIfNull(range);

        OriginalReference = originalReference;
        Base = baseLocation;
        FontStack = new ReadOnlyCollection<string>(fontStack.ToArray());
        Range = range;
    }

    /// <summary>Gets the exact glyph reference from the style.</summary>
    public string OriginalReference { get; }

    /// <summary>Gets the opaque base location retained by the style context.</summary>
    public StyleBaseLocation Base { get; }

    /// <summary>Gets the ordered, read-only font stack used for this request.</summary>
    public IReadOnlyList<string> FontStack { get; }

    /// <summary>Gets the opaque glyph range supplied by the caller.</summary>
    public string Range { get; }
}

/// <summary>Identifies the artifact requested from a sprite reference.</summary>
internal enum SpriteArtifactKind
{
    Json = 0,
    Png = 1,
}

/// <summary>Identifies the pixel ratio requested from a sprite reference.</summary>
internal enum SpritePixelRatio
{
    OneX = 1,
    TwoX = 2,
}

/// <summary>Describes a sprite asset binding retained from a style document.</summary>
internal sealed class SpriteAssetBindingRequest
{
    internal SpriteAssetBindingRequest(
        string originalReference,
        StyleBaseLocation baseLocation,
        SpriteArtifactKind artifactKind,
        SpritePixelRatio pixelRatio)
    {
        ArgumentNullException.ThrowIfNull(originalReference);
        ArgumentNullException.ThrowIfNull(baseLocation);

        OriginalReference = originalReference;
        Base = baseLocation;
        ArtifactKind = artifactKind;
        PixelRatio = pixelRatio;
    }

    /// <summary>Gets the exact sprite reference from the style.</summary>
    public string OriginalReference { get; }

    /// <summary>Gets the opaque base location retained by the style context.</summary>
    public StyleBaseLocation Base { get; }

    /// <summary>Gets the requested sprite artifact kind.</summary>
    public SpriteArtifactKind ArtifactKind { get; }

    /// <summary>Gets the requested sprite pixel ratio.</summary>
    public SpritePixelRatio PixelRatio { get; }
}

/// <summary>
/// Resolves the raw asset bytes represented by a style binding request.
/// Implementations must let caller cancellation propagate as
/// <see cref="OperationCanceledException"/> rather than converting it to a
/// <see cref="StyleAssetResult"/>.
/// </summary>
internal interface IStyleAssetResolver
{
    /// <summary>Resolves one glyph request.</summary>
    /// <param name="request">The binding request to resolve.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>A raw asset resolution result.</returns>
    /// <exception cref="OperationCanceledException">
    /// The operation was canceled by <paramref name="cancellationToken"/>.
    /// </exception>
    ValueTask<StyleAssetResult> ResolveAsync(
        GlyphAssetBindingRequest request,
        CancellationToken cancellationToken);

    /// <summary>Resolves one sprite request.</summary>
    /// <param name="request">The binding request to resolve.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>A raw asset resolution result.</returns>
    /// <exception cref="OperationCanceledException">
    /// The operation was canceled by <paramref name="cancellationToken"/>.
    /// </exception>
    ValueTask<StyleAssetResult> ResolveAsync(
        SpriteAssetBindingRequest request,
        CancellationToken cancellationToken);
}

/// <summary>Indicates whether a failed asset resolution may be retried.</summary>
internal enum StyleAssetRetryDisposition
{
    Transient = 0,
    Terminal = 1,
}

/// <summary>Closed union of raw style asset resolution outcomes.</summary>
internal abstract class StyleAssetResult
{
    private protected StyleAssetResult()
    {
    }

    /// <summary>Creates a successful result containing the supplied byte sequence.</summary>
    public static Found FromFound(ReadOnlyMemory<byte> bytes) => new(bytes);

    /// <summary>Creates a result indicating that the asset does not exist.</summary>
    public static NotFound FromNotFound() => new();

    /// <summary>Creates a failed result with an explicit retry disposition.</summary>
    public static Failure FromFailure(
        FailureInfo failure,
        StyleAssetRetryDisposition retryDisposition)
    {
        ArgumentNullException.ThrowIfNull(failure);
        ValidateRetryDisposition(retryDisposition);
        return new Failure(failure, retryDisposition);
    }

    private static void ValidateRetryDisposition(StyleAssetRetryDisposition retryDisposition)
    {
        if (retryDisposition is not StyleAssetRetryDisposition.Transient
            and not StyleAssetRetryDisposition.Terminal)
        {
            throw new ArgumentOutOfRangeException(
                nameof(retryDisposition),
                retryDisposition,
                "The retry disposition is not defined.");
        }
    }

    /// <summary>Represents an asset whose raw bytes were found.</summary>
    internal sealed class Found : StyleAssetResult
    {
        internal Found(ReadOnlyMemory<byte> bytes)
        {
            Bytes = bytes;
        }

        /// <summary>Gets the exact byte sequence supplied to the factory.</summary>
        public ReadOnlyMemory<byte> Bytes { get; }
    }

    /// <summary>Represents an asset that could not be found.</summary>
    internal sealed class NotFound : StyleAssetResult
    {
        internal NotFound()
        {
        }
    }

    /// <summary>Represents an asset resolution failure.</summary>
    internal sealed class Failure : StyleAssetResult
    {
        internal Failure(FailureInfo reason, StyleAssetRetryDisposition retryDisposition)
        {
            Reason = reason;
            RetryDisposition = retryDisposition;
        }

        /// <summary>Gets the structured reason for the failure.</summary>
        public FailureInfo Reason { get; }

        /// <summary>Gets the required retry disposition.</summary>
        public StyleAssetRetryDisposition RetryDisposition { get; }
    }
}
