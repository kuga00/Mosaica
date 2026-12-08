using Mosaica.Control;

namespace Mosaica.Hosting.Skia;

[Flags]
internal enum HeadlessAttributionOutput
{
    None = 0,
    BurnIntoImage = 1,
    AdjacentManifest = 2,
}

internal enum HeadlessFrameReadiness
{
    FirstMatchingFrame = 0,
    CompleteVisibleTiles = 1,
}

internal sealed class HeadlessAttributionTextOptions
{
    private const int MaximumFontBytes = 16_777_216;
    private readonly byte[] _openTypeFontBytes;

    public HeadlessAttributionTextOptions(ReadOnlyMemory<byte> openTypeFontBytes, float fontSize)
    {
        if (openTypeFontBytes.Length is < 1 or > MaximumFontBytes)
            throw new ArgumentOutOfRangeException(nameof(openTypeFontBytes));
        if (!float.IsFinite(fontSize) || fontSize is < 12 or > 256)
            throw new ArgumentOutOfRangeException(nameof(fontSize));
        _openTypeFontBytes = openTypeFontBytes.ToArray();
        FontSize = fontSize;
    }

    public ReadOnlyMemory<byte> OpenTypeFontBytes => _openTypeFontBytes.ToArray();
    public float FontSize { get; }

    internal byte[] CopyFontBytes() => _openTypeFontBytes.ToArray();
}

internal sealed class HeadlessRenderOptions
{
    private const HeadlessAttributionOutput DefinedOutputs =
        HeadlessAttributionOutput.BurnIntoImage | HeadlessAttributionOutput.AdjacentManifest;
    private static readonly TimeSpan MaximumTimeout = TimeSpan.FromHours(24);

    public HeadlessRenderOptions(
        HeadlessAttributionOutput attributionOutput,
        HeadlessFrameReadiness readiness,
        TimeSpan timeout,
        HeadlessAttributionTextOptions? textOptions = null)
    {
        if (attributionOutput == HeadlessAttributionOutput.None
            || (attributionOutput & ~DefinedOutputs) != 0)
            throw new ArgumentOutOfRangeException(nameof(attributionOutput));
        if (!Enum.IsDefined(readiness))
            throw new ArgumentOutOfRangeException(nameof(readiness));
        if (timeout <= TimeSpan.Zero || timeout > MaximumTimeout)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if ((attributionOutput & HeadlessAttributionOutput.BurnIntoImage) != 0
            && textOptions is null)
            throw new ArgumentException("BurnIntoImage requires attribution text options.", nameof(textOptions));

        AttributionOutput = attributionOutput;
        Readiness = readiness;
        Timeout = timeout;
        TextOptions = textOptions;
    }

    public HeadlessAttributionOutput AttributionOutput { get; }
    public HeadlessFrameReadiness Readiness { get; }
    public TimeSpan Timeout { get; }
    public HeadlessAttributionTextOptions? TextOptions { get; }
}

internal sealed class HeadlessRenderResult
{
    private readonly byte[] _imageBytes;

    internal HeadlessRenderResult(
        ReadOnlySpan<byte> imageBytes,
        int width,
        int height,
        ulong revision,
        AttributionSnapshot attribution,
        string? adjacentManifest,
        bool isComplete)
    {
        _imageBytes = imageBytes.ToArray();
        Width = width;
        Height = height;
        Revision = revision;
        Attribution = attribution ?? throw new ArgumentNullException(nameof(attribution));
        AdjacentManifest = adjacentManifest;
        IsComplete = isComplete;
    }

    public ReadOnlyMemory<byte> ImageBytes => _imageBytes.ToArray();
    public string MediaType => "image/png";
    public int Width { get; }
    public int Height { get; }
    public ulong Revision { get; }
    public AttributionSnapshot Attribution { get; }
    public string? AdjacentManifest { get; }
    public bool IsComplete { get; }
}
