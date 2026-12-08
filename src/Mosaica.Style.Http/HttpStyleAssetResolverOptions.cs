namespace Mosaica.Style.Http;

/// <summary>Configures the per-use response limits of the HTTP asset resolver.</summary>
internal sealed class HttpStyleAssetResolverOptions
{
    public const int DefaultMaxGlyphBytes = 4 * 1024 * 1024;
    public const int DefaultMaxSpriteJsonBytes = 4 * 1024 * 1024;
    public const int DefaultMaxSpritePngBytes = 16 * 1024 * 1024;

    private static readonly HttpStyleAssetResolverOptions DefaultOptions = new();

    public HttpStyleAssetResolverOptions(
        int maxGlyphBytes = DefaultMaxGlyphBytes,
        int maxSpriteJsonBytes = DefaultMaxSpriteJsonBytes,
        int maxSpritePngBytes = DefaultMaxSpritePngBytes)
    {
        MaxGlyphBytes = Validate(maxGlyphBytes, nameof(maxGlyphBytes));
        MaxSpriteJsonBytes = Validate(maxSpriteJsonBytes, nameof(maxSpriteJsonBytes));
        MaxSpritePngBytes = Validate(maxSpritePngBytes, nameof(maxSpritePngBytes));
    }

    public int MaxGlyphBytes { get; }
    public int MaxSpriteJsonBytes { get; }
    public int MaxSpritePngBytes { get; }

    public static int MaxAllowedResponseBytes => Array.MaxLength - 1;

    public static HttpStyleAssetResolverOptions Default => DefaultOptions;

    private static int Validate(int value, string parameterName)
    {
        if (value < 1 || value > MaxAllowedResponseBytes)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                value,
                $"The response limit must be between 1 and {Array.MaxLength - 1}.");
        }

        return value;
    }
}
