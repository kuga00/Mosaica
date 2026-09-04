using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Mosaica.Control;
using SkiaSharp;

namespace Mosaica.Hosting.Skia;

internal static class HeadlessAttributionRenderer
{
    private const int MaximumPixels = 67_108_864;
    private const int ImageInset = 8;
    private const int BoxPadding = 6;

    internal static (int Width, int Height) CheckedDimensions(MapSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var width = CheckedDimension(snapshot.Viewport.Width, snapshot.Viewport.DeviceScale, nameof(snapshot));
        var height = CheckedDimension(snapshot.Viewport.Height, snapshot.Viewport.DeviceScale, nameof(snapshot));
        if (checked((long)width * height) > MaximumPixels)
            throw new ArgumentOutOfRangeException(nameof(snapshot), "The headless surface exceeds the pixel limit.");
        return (width, height);
    }

    internal static HeadlessAttributionRenderPlan Prepare(
        AttributionSnapshot attribution,
        int imageWidth,
        int imageHeight,
        HeadlessAttributionOutput output,
        HeadlessAttributionTextOptions? textOptions,
        HeadlessAttributionTestHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(attribution);
        var manifest = (output & HeadlessAttributionOutput.AdjacentManifest) != 0
            ? CreateManifest(attribution)
            : null;
        if ((output & HeadlessAttributionOutput.BurnIntoImage) == 0)
            return new HeadlessAttributionRenderPlan(manifest, null, null, hooks);

        if (textOptions is null)
            throw new ArgumentException("BurnIntoImage requires attribution text options.", nameof(textOptions));
        var fontBytes = textOptions.CopyFontBytes();
        var paragraphs = CreateParagraphs(attribution);
        var layout = CreateLayout(fontBytes, textOptions.FontSize, imageWidth, imageHeight, paragraphs, hooks);
        if (layout is not null) hooks?.LayoutObserved?.Invoke(layout);
        return new HeadlessAttributionRenderPlan(manifest, fontBytes, layout, hooks);
    }

    internal static string CreateManifest(AttributionSnapshot attribution)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = false,
            SkipValidation = false,
            Encoder = JavaScriptEncoder.Default,
        }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("revision", attribution.Revision);
            writer.WriteString("complianceState", attribution.ComplianceState.ToString());
            writer.WritePropertyName("entries");
            writer.WriteStartArray();
            foreach (var entry in attribution.Entries)
            {
                writer.WriteStartObject();
                writer.WriteString("providerId", entry.ProviderId);
                writer.WriteString("displayText", entry.DisplayText);
                writer.WritePropertyName("links");
                writer.WriteStartArray();
                foreach (var link in entry.Links)
                {
                    writer.WriteStartObject();
                    writer.WriteString("kind", link.Kind.ToString());
                    writer.WriteString("label", link.Label);
                    writer.WriteString("uri", link.Uri.OriginalString);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WritePropertyName("issues");
            writer.WriteStartArray();
            foreach (var issue in attribution.Issues)
            {
                writer.WriteStartObject();
                writer.WriteString("kind", issue.Kind.ToString());
                writer.WritePropertyName("key");
                WriteResourceKey(writer, issue.Key);
                writer.WriteString("message", issue.Message);
                writer.WritePropertyName("inputKinds");
                writer.WriteStartArray();
                foreach (var kind in issue.InputKinds) writer.WriteStringValue(kind.ToString());
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WritePropertyName("coveredResources");
            writer.WriteStartArray();
            foreach (var key in attribution.CoveredResources) WriteResourceKey(writer, key);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return new UTF8Encoding(false, true).GetString(stream.ToArray());
    }

    private static void WriteResourceKey(Utf8JsonWriter writer, AttributionResourceKey key)
    {
        writer.WriteStartObject();
        writer.WriteString("kind", key.Kind.ToString());
        writer.WriteString("resourceId", key.ResourceId);
        writer.WriteString("contentIdentity", key.ContentIdentity);
        writer.WriteString("originKind", key.OriginKind.ToString());
        writer.WriteString("bindingId", key.BindingId.ToString("D").ToLowerInvariant());
        writer.WriteEndObject();
    }

    private static string[] CreateParagraphs(AttributionSnapshot attribution) =>
        attribution.Entries.SelectMany(static entry =>
            new[] { entry.DisplayText }.Concat(entry.Links.Select(static link =>
                string.Concat(link.Label, ": ", link.Uri.OriginalString))))
            .ToArray();

    private static HeadlessBurnLayout? CreateLayout(
        byte[] fontBytes,
        float fontSize,
        int imageWidth,
        int imageHeight,
        IReadOnlyList<string> paragraphs,
        HeadlessAttributionTestHooks? hooks)
    {
        var wrapBudget = checked(imageWidth - (2 * ImageInset) - (2 * BoxPadding));
        if (wrapBudget < 1) throw new InvalidOperationException("Attribution block has no horizontal space.");

        SKData? data = null;
        SKTypeface? typeface = null;
        SKFont? font = null;
        SKPaint? paint = null;
        try
        {
            if (hooks?.ValidateFont is null)
            {
                try
                {
                    data = SKData.CreateCopy(fontBytes);
                    typeface = SKTypeface.FromData(data)
                        ?? throw new ArgumentException("The supplied OpenType font is invalid.", nameof(fontBytes));
                }
                catch (Exception exception) when (!IsProcessFatal(exception) && exception is not ArgumentException)
                {
                    throw new ArgumentException("The supplied OpenType font is invalid.", nameof(fontBytes), exception);
                }
                font = new SKFont(typeface, fontSize);
                paint = new SKPaint { IsAntialias = true };
            }
            else if (!hooks.ValidateFont(fontBytes))
            {
                throw new ArgumentException("The supplied OpenType font is invalid.", nameof(fontBytes));
            }

            if (paragraphs.Count == 0) return null;

            foreach (var paragraph in paragraphs)
            {
                foreach (var scalar in Scalars(paragraph))
                {
                    var covered = hooks?.HasGlyph?.Invoke(scalar.Value)
                        ?? typeface!.GetGlyph(scalar.Value) != 0;
                    if (!covered)
                        throw new ArgumentException("The supplied font does not cover all attribution text.", nameof(fontBytes));
                }
            }

            var metrics = hooks?.Metrics ?? ReadMetrics(font!);
            ValidateMetrics(metrics);
            var lineAdvance = CheckedCeiling(metrics.Spacing, "Font spacing is invalid.");
            var paragraphGap = CheckedCeiling(fontSize * 0.25f, "Paragraph gap is invalid.");
            var lines = new List<MutableLine>();
            for (var paragraphIndex = 0; paragraphIndex < paragraphs.Count; paragraphIndex++)
            {
                var paragraph = paragraphs[paragraphIndex];
                var boundaries = ScalarBoundaries(paragraph);
                var startBoundary = 0;
                while (startBoundary < boundaries.Count - 1)
                {
                    MeasuredCandidate? lastFit = null;
                    MeasuredCandidate? lastSpaceFit = null;
                    for (var endBoundary = startBoundary + 1; endBoundary < boundaries.Count; endBoundary++)
                    {
                        var start = boundaries[startBoundary];
                        var end = boundaries[endBoundary];
                        var text = paragraph[start..end];
                        var measurement = hooks?.Measure?.Invoke(text) ?? Measure(font!, paint!, typeface!, text);
                        ValidateMeasurement(measurement);
                        var left = CheckedFloor(Math.Min(0f, measurement.Bounds.Left), "Text bounds are invalid.");
                        var right = CheckedCeiling(Math.Max(measurement.Advance, measurement.Bounds.Right),
                            "Text bounds are invalid.");
                        var width = checked(right - left);
                        if (width > wrapBudget) break;
                        lastFit = new MeasuredCandidate(endBoundary, text, measurement, left, right, width);
                        var runeStart = boundaries[endBoundary - 1];
                        if (Rune.TryGetRuneAt(paragraph, runeStart, out var rune) && rune.Value == 0x20)
                            lastSpaceFit = lastFit;
                    }
                    var chosen = lastFit?.EndBoundary == boundaries.Count - 1
                        ? lastFit
                        : lastSpaceFit ?? lastFit;
                    chosen = chosen
                        ?? throw new InvalidOperationException("A single attribution scalar does not fit the image.");
                    lines.Add(new MutableLine(chosen.Text, paragraphIndex, chosen.Measurement.Bounds,
                        chosen.Left, chosen.Right, chosen.Width));
                    startBoundary = chosen.EndBoundary;
                }
            }

            var relativeBaseline = 0;
            for (var i = 0; i < lines.Count; i++)
            {
                if (i != 0)
                {
                    relativeBaseline = checked(relativeBaseline + lineAdvance);
                    if (lines[i].ParagraphIndex != lines[i - 1].ParagraphIndex)
                        relativeBaseline = checked(relativeBaseline + paragraphGap);
                }
                lines[i].RelativeBaseline = relativeBaseline;
            }

            var top = lines.Min(line => line.RelativeBaseline + Math.Min(metrics.Ascent, line.Bounds.Top));
            var bottom = lines.Max(line => line.RelativeBaseline + Math.Max(metrics.Descent, line.Bounds.Bottom));
            var pixelTop = CheckedFloor(top, "Attribution vertical bounds are invalid.");
            var pixelBottom = CheckedCeiling(bottom, "Attribution vertical bounds are invalid.");
            var contentHeight = checked(pixelBottom - pixelTop);
            var boxHeight = checked(BoxPadding + contentHeight + BoxPadding);
            var boxBottom = checked(imageHeight - ImageInset);
            var boxTop = checked(boxBottom - boxHeight);
            if (contentHeight <= 0 || boxHeight <= 0 || boxTop < ImageInset)
                throw new InvalidOperationException("Attribution block does not fit vertically.");

            var contentWidth = lines.Max(static line => line.Width);
            var boxWidth = checked(BoxPadding + contentWidth + BoxPadding);
            var boxRight = checked(imageWidth - ImageInset);
            var boxLeft = checked(boxRight - boxWidth);
            if (contentWidth <= 0 || boxWidth <= 0 || boxLeft < ImageInset)
                throw new InvalidOperationException("Attribution block does not fit horizontally.");

            var firstBaseline = checked(boxTop + BoxPadding - pixelTop);
            var finalLines = lines.Select(line => new HeadlessBurnLine(
                line.Text,
                checked(boxLeft + BoxPadding - line.Left),
                checked(firstBaseline + line.RelativeBaseline),
                line.Left,
                line.Right,
                line.Bounds,
                line.ParagraphIndex)).ToArray();
            return new HeadlessBurnLayout(boxLeft, boxTop, boxRight, boxBottom,
                lineAdvance, paragraphGap, finalLines) { FontSize = fontSize };
        }
        catch (OverflowException exception)
        {
            throw new InvalidOperationException("Attribution layout overflowed.", exception);
        }
        finally
        {
            paint?.Dispose();
            font?.Dispose();
            typeface?.Dispose();
            data?.Dispose();
        }
    }

    private static HeadlessFontMetrics ReadMetrics(SKFont font)
    {
        var spacing = font.GetFontMetrics(out var value);
        return new HeadlessFontMetrics(value.Ascent, value.Descent, spacing);
    }

    private static HeadlessTextMeasurement Measure(SKFont font, SKPaint paint, SKTypeface typeface, string text)
    {
        var glyphs = typeface.GetGlyphs(text);
        var advance = font.MeasureText(glyphs, out var bounds, paint);
        return new HeadlessTextMeasurement(advance, bounds);
    }

    private static IEnumerable<Rune> Scalars(string text)
    {
        for (var index = 0; index < text.Length;)
        {
            if (!Rune.TryGetRuneAt(text, index, out var rune))
                throw new ArgumentException("Attribution text contains invalid UTF-16.", nameof(text));
            yield return rune;
            index += rune.Utf16SequenceLength;
        }
    }

    private static List<int> ScalarBoundaries(string text)
    {
        var result = new List<int> { 0 };
        var index = 0;
        foreach (var rune in Scalars(text))
        {
            index += rune.Utf16SequenceLength;
            result.Add(index);
        }
        return result;
    }

    private static void ValidateMetrics(HeadlessFontMetrics metrics)
    {
        if (!float.IsFinite(metrics.Ascent) || !float.IsFinite(metrics.Descent)
            || !float.IsFinite(metrics.Spacing) || metrics.Ascent > 0
            || metrics.Descent < 0 || metrics.Spacing <= 0)
            throw new InvalidOperationException("The supplied font has invalid metrics.");
    }

    private static void ValidateMeasurement(HeadlessTextMeasurement measurement)
    {
        var bounds = measurement.Bounds;
        if (!float.IsFinite(measurement.Advance) || !float.IsFinite(bounds.Left)
            || !float.IsFinite(bounds.Top) || !float.IsFinite(bounds.Right)
            || !float.IsFinite(bounds.Bottom))
            throw new InvalidOperationException("The supplied font produced invalid text bounds.");
    }

    private static int CheckedDimension(double logical, double scale, string parameterName)
    {
        var physical = logical * scale;
        if (!double.IsFinite(physical) || physical <= 0 || physical > 8192)
            throw new ArgumentOutOfRangeException(parameterName, "The physical headless dimension is outside 1..8192.");
        var value = checked((int)Math.Ceiling(physical));
        return value is >= 1 and <= 8192
            ? value
            : throw new ArgumentOutOfRangeException(parameterName,
                "The physical headless dimension is outside 1..8192.");
    }

    private static int CheckedFloor(float value, string message)
    {
        if (!float.IsFinite(value) || value < int.MinValue || value > int.MaxValue)
            throw new InvalidOperationException(message);
        return checked((int)MathF.Floor(value));
    }

    private static int CheckedCeiling(float value, string message)
    {
        if (!float.IsFinite(value) || value < int.MinValue || value > int.MaxValue)
            throw new InvalidOperationException(message);
        return checked((int)MathF.Ceiling(value));
    }

    private static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException or StackOverflowException or AccessViolationException or BadImageFormatException;

    private sealed record MeasuredCandidate(
        int EndBoundary, string Text, HeadlessTextMeasurement Measurement,
        int Left, int Right, int Width);

    private sealed class MutableLine(
        string text, int paragraphIndex, SKRect bounds, int left, int right, int width)
    {
        internal string Text { get; } = text;
        internal int ParagraphIndex { get; } = paragraphIndex;
        internal SKRect Bounds { get; } = bounds;
        internal int Left { get; } = left;
        internal int Right { get; } = right;
        internal int Width { get; } = width;
        internal int RelativeBaseline { get; set; }
    }
}

internal sealed class HeadlessAttributionRenderPlan(
    string? adjacentManifest,
    byte[]? fontBytes,
    HeadlessBurnLayout? layout,
    HeadlessAttributionTestHooks? hooks)
{
    internal string? AdjacentManifest { get; } = adjacentManifest;

    internal void Burn(SKCanvas canvas)
    {
        if (layout is null || fontBytes is null) return;
        if (hooks?.DrawOverride is { } drawOverride)
        {
            drawOverride(canvas, layout);
            return;
        }
        using var data = SKData.CreateCopy(fontBytes);
        using var typeface = SKTypeface.FromData(data)
            ?? throw new InvalidOperationException("The preflighted font could not be reopened.");
        using var font = new SKFont(typeface, hooks?.FontSizeOverride ?? InferFontSize(layout));
        using var background = new SKPaint { Color = new SKColor(0xB3000000), Style = SKPaintStyle.Fill };
        using var foreground = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = SKPaintStyle.Fill };
        canvas.DrawRect(layout.BoxLeft, layout.BoxTop,
            layout.BoxRightExclusive - layout.BoxLeft,
            layout.BoxBottomExclusive - layout.BoxTop, background);
        foreach (var line in layout.Lines)
            canvas.DrawText(line.Text, line.OriginX, line.BaselineY, font, foreground);
    }

    private static float InferFontSize(HeadlessBurnLayout layout) =>
        layout.FontSize;
}

internal sealed class HeadlessAttributionTestHooks
{
    internal Func<byte[], bool>? ValidateFont { get; set; }
    internal Func<int, bool>? HasGlyph { get; set; }
    internal Func<string, HeadlessTextMeasurement>? Measure { get; set; }
    internal HeadlessFontMetrics? Metrics { get; set; }
    internal Action<HeadlessBurnLayout>? LayoutObserved { get; set; }
    internal Action<SKCanvas, HeadlessBurnLayout>? DrawOverride { get; set; }
    internal float? FontSizeOverride { get; set; }
}

internal readonly record struct HeadlessFontMetrics(float Ascent, float Descent, float Spacing);
internal readonly record struct HeadlessTextMeasurement(float Advance, SKRect Bounds);

internal sealed class HeadlessBurnLayout(
    int boxLeft,
    int boxTop,
    int boxRightExclusive,
    int boxBottomExclusive,
    int lineAdvance,
    int paragraphGap,
    IReadOnlyList<HeadlessBurnLine> lines)
{
    internal int BoxLeft { get; } = boxLeft;
    internal int BoxTop { get; } = boxTop;
    internal int BoxRightExclusive { get; } = boxRightExclusive;
    internal int BoxBottomExclusive { get; } = boxBottomExclusive;
    internal int LineAdvance { get; } = lineAdvance;
    internal int ParagraphGap { get; } = paragraphGap;
    internal IReadOnlyList<HeadlessBurnLine> Lines { get; } = lines;
    internal float FontSize { get; init; }
}

internal sealed record HeadlessBurnLine(
    string Text,
    int OriginX,
    int BaselineY,
    int PixelLeft,
    int PixelRight,
    SKRect Bounds,
    int ParagraphIndex);
