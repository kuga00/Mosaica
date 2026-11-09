using System.Globalization;
using Mosaica.Core;

namespace Mosaica.Demo.Avalonia;

/// <summary>Validated command-line inputs for the desktop sample.</summary>
internal sealed record SampleOptions(
    string StylePath,
    string PmTilesPath,
    string SourceId,
    double Longitude,
    double Latitude,
    double Zoom,
    string? AttributionManifestPath = null,
    bool ShowOverlays = false,
    bool NoSymbols = false,
    string? RawCapturePath = null,
    bool RetainedTiles = false,
    bool RetainedTileOuterRing = false,
    bool VerifyPmTilesFull = false)
{
    internal const string StyleOption = "--style";
    internal const string PmTilesOption = "--pmtiles";
    internal const string AttributionManifestOption = "--attribution-manifest";
    internal const string SourceOption = "--source-id";
    internal const string LongitudeOption = "--longitude";
    internal const string LatitudeOption = "--latitude";
    internal const string ZoomOption = "--zoom";
    internal const string ShowOverlaysOption = "--show-overlays";
    internal const string NoSymbolsOption = "--no-symbols";
    internal const string RawCaptureOption = "--r0-raw";
    internal const string RetainedTilesOption = "--retained-tiles";
    internal const string OuterRingOption = "--retained-tiles-outer-ring";
    internal const string VerifyPmTilesFullOption = "--verify-pmtiles-full";

    internal static bool TryParse(
        IReadOnlyList<string> args,
        out SampleOptions? options,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        options = null;
        error = null;

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var showOverlays = false;
        var noSymbols = false;
        var retainedTiles = false;
        var outerRing = false;
        var verifyFull = false;
        for (var index = 0; index < args.Count; index++)
        {
            var name = args[index];
            if (name == VerifyPmTilesFullOption)
            {
                if (verifyFull) { error = $"Duplicate option '{name}'."; return false; }
                verifyFull = true;
                continue;
            }
            if (name == OuterRingOption)
            {
                if (outerRing) { error = $"Duplicate option '{name}'."; return false; }
                outerRing = true;
                continue;
            }
            if (name == RetainedTilesOption)
            {
                if (retainedTiles) { error = $"Duplicate option '{name}'."; return false; }
                retainedTiles = true;
                continue;
            }
            if (name == ShowOverlaysOption)
            {
                if (showOverlays)
                {
                    error = $"Duplicate option '{name}'.";
                    return false;
                }

                showOverlays = true;
                continue;
            }

            if (name == NoSymbolsOption)
            {
                if (noSymbols)
                {
                    error = $"Duplicate option '{name}'.";
                    return false;
                }

                noSymbols = true;
                continue;
            }

            if (name is not (StyleOption or PmTilesOption or AttributionManifestOption or SourceOption
                or LongitudeOption or LatitudeOption or ZoomOption or RawCaptureOption))
            {
                error = $"Unknown or positional argument '{name}'.";
                return false;
            }

            if (values.ContainsKey(name))
            {
                error = $"Duplicate option '{name}'.";
                return false;
            }

            if (++index >= args.Count || string.IsNullOrWhiteSpace(args[index]))
            {
                error = $"Option '{name}' requires one value.";
                return false;
            }

            var value = args[index];
            if (value.StartsWith("--", StringComparison.Ordinal))
            {
                error = $"Option '{name}' requires one value.";
                return false;
            }

            values.Add(name, value);
        }

        var required = new[]
        {
            StyleOption, PmTilesOption, AttributionManifestOption, SourceOption,
            LongitudeOption, LatitudeOption, ZoomOption,
        };
        foreach (var name in required)
        {
            if (!values.ContainsKey(name))
            {
                error = $"Required option '{name}' is missing.";
                return false;
            }
        }

        if (!TryRegularFile(values[StyleOption], out var stylePath, out error)
            || !TryRegularFile(values[PmTilesOption], out var pmTilesPath, out error)
            || !TryRegularFile(values[AttributionManifestOption], out var attributionManifestPath, out error))
        {
            return false;
        }

        var sourceId = values[SourceOption];
        if (string.IsNullOrWhiteSpace(sourceId) || sourceId != sourceId.Trim())
        {
            error = "--source-id must be a non-blank value without surrounding whitespace.";
            return false;
        }

        if (!TryFinite(values[LongitudeOption], out var longitude, out error)
            || !TryFinite(values[LatitudeOption], out var latitude, out error)
            || !TryFinite(values[ZoomOption], out var zoom, out error))
        {
            return false;
        }

        if (longitude is < -180 or > 180)
        {
            error = "--longitude must be in [-180, 180].";
            return false;
        }

        if (latitude is < -WebMercator.MaxLatitudeDegrees or > WebMercator.MaxLatitudeDegrees)
        {
            error = $"--latitude must be in [-{WebMercator.MaxLatitudeDegrees}, {WebMercator.MaxLatitudeDegrees}].";
            return false;
        }

        if (zoom is < 0 or > 30)
        {
            error = "--zoom must be in [0, 30].";
            return false;
        }

        string? rawCapturePath = null;
        if (values.TryGetValue(RawCaptureOption, out var rawCaptureArgument)
            && !TryLocalAbsoluteOutputPath(rawCaptureArgument, out rawCapturePath, out error))
        {
            return false;
        }

        options = new SampleOptions(
            stylePath,
            pmTilesPath,
            sourceId,
            longitude,
            latitude,
            zoom,
            attributionManifestPath,
            showOverlays,
            noSymbols,
            rawCapturePath,
            retainedTiles || outerRing,
            outerRing,
            verifyFull);
        return true;
    }

    internal static bool TryLocalAbsoluteOutputPath(
        string text,
        out string path,
        out string? error)
    {
        path = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(text)
            || text != text.Trim()
            || !Path.IsPathFullyQualified(text)
            || text.StartsWith("\\\\", StringComparison.Ordinal)
            || text.StartsWith("//", StringComparison.Ordinal))
        {
            error = "--r0-raw must be a local absolute output path (UNC paths are not allowed).";
            return false;
        }

        try
        {
            path = Path.GetFullPath(text);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = "--r0-raw is not a valid local output path.";
            return false;
        }
    }

    private static bool TryFinite(string text, out double value, out string? error)
    {
        value = default;
        error = null;
        if (text != text.Trim()
            || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            || !double.IsFinite(value))
        {
            error = $"'{text}' must be a finite invariant-culture number.";
            return false;
        }

        return true;
    }

    private static bool TryRegularFile(string text, out string path, out string? error)
    {
        path = string.Empty;
        error = null;
        if (!Path.IsPathFullyQualified(text))
        {
            error = "Style and PMTiles paths must be absolute regular files.";
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(text);
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || !File.Exists(fullPath))
            {
                error = $"'{text}' is not an existing regular file.";
                return false;
            }

            path = fullPath;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = $"Cannot inspect '{text}'.";
            return false;
        }
    }
}
