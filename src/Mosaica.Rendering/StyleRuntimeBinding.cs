using Mosaica.Style;

namespace Mosaica.Rendering;

/// <summary>
/// Immutable, non-owning inputs used to bind a style document to the
/// runtime asset and symbol-preparation pipeline.
/// </summary>
public sealed class StyleRuntimeBinding
{
    public StyleRuntimeBinding(
        StyleDocumentContext context,
        IStyleAssetResolver assetResolver,
        int glyphPaddingX = 0,
        int glyphPaddingY = 0,
        IRuntimeDiagnosticSink? diagnosticSink = null)
    {
        Context = context ?? throw new ArgumentNullException(nameof(context));
        AssetResolver = assetResolver ?? throw new ArgumentNullException(nameof(assetResolver));
        ValidatePadding(glyphPaddingX, nameof(glyphPaddingX));
        ValidatePadding(glyphPaddingY, nameof(glyphPaddingY));
        GlyphPaddingX = glyphPaddingX;
        GlyphPaddingY = glyphPaddingY;
        DiagnosticSink = diagnosticSink;
        LabelPathCollector = LabelPathDiagnosticRegistry.TryGet(
            diagnosticSink,
            out var collector)
            ? collector
            : null;
    }

    public StyleDocumentContext Context { get; }
    public IStyleAssetResolver AssetResolver { get; }
    public int GlyphPaddingX { get; }
    public int GlyphPaddingY { get; }
    public IRuntimeDiagnosticSink? DiagnosticSink { get; }

    /// <summary>
    /// Rendering-owned opt-in label-path collector.  This is intentionally
    /// internal; a binding captures only a registration that already existed
    /// at construction time and never acquires one later.
    /// </summary>
    internal LabelPathDiagnosticCollector? LabelPathCollector { get; }

    private static void ValidatePadding(int value, string parameterName)
    {
        if (value is < 0 or > 64)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                value,
                "Glyph padding must be between 0 and 64.");
        }
    }
}
