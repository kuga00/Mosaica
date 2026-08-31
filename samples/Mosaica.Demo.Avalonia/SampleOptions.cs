using System.Globalization;
using System.Text;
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
    string? LabelTracePath = null,
    IReadOnlyList<string>? LabelTraceLayerIds = null,
    string? AttributionManifestPath = null)
{
    internal const string StyleOption = "--style";
    internal const string PmTilesOption = "--pmtiles";
    internal const string AttributionManifestOption = "--attribution-manifest";
    internal const string SourceOption = "--source-id";
    internal const string LongitudeOption = "--longitude";
    internal const string LatitudeOption = "--latitude";
    internal const string ZoomOption = "--zoom";
    internal const string LabelTraceOption = "--label-trace";
    internal const string LabelTraceLayerOption = "--label-trace-layer";

    internal static bool TryParse(
        IReadOnlyList<string> args,
        out SampleOptions? options,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        options = null;
        error = null;

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var labelTraceLayerIds = new List<string>();
        for (var index = 0; index < args.Count; index++)
        {
            var name = args[index];
            if (name is not (StyleOption or PmTilesOption or AttributionManifestOption or SourceOption
                or LongitudeOption or LatitudeOption or ZoomOption or LabelTraceOption
                or LabelTraceLayerOption))
            {
                error = $"Unknown or positional argument '{name}'.";
                return false;
            }

            if (name == LabelTraceLayerOption)
            {
                if (++index >= args.Count || string.IsNullOrWhiteSpace(args[index]))
                {
                    error = $"Option '{name}' requires one value.";
                    return false;
                }

                var layerId = args[index];
                if (layerId.StartsWith("--", StringComparison.Ordinal))
                {
                    error = $"Option '{name}' requires one value.";
                    return false;
                }

                if (layerId != layerId.Trim())
                {
                    error = $"Option '{name}' must be an exact non-blank value without surrounding whitespace.";
                    return false;
                }

                if (Encoding.UTF8.GetByteCount(layerId) > 256)
                {
                    error = $"Option '{name}' must be at most 256 UTF-8 bytes.";
                    return false;
                }

                if (labelTraceLayerIds.Count >= 32)
                {
                    error = $"Option '{name}' may be specified at most 32 times.";
                    return false;
                }

                if (labelTraceLayerIds.Contains(layerId, StringComparer.Ordinal))
                {
                    error = $"Duplicate option value '{layerId}'.";
                    return false;
                }

                labelTraceLayerIds.Add(layerId);
                continue;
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

        string? labelTracePath = null;
        if (values.TryGetValue(LabelTraceOption, out var requestedTracePath))
        {
            if (!Path.IsPathFullyQualified(requestedTracePath))
            {
                error = "--label-trace must be an absolute output path.";
                return false;
            }

            try
            {
                labelTracePath = Path.GetFullPath(requestedTracePath);
                var directory = Path.GetDirectoryName(labelTracePath);
                if (string.IsNullOrWhiteSpace(directory))
                {
                    error = "--label-trace must resolve to a file path.";
                    return false;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                error = "Cannot inspect --label-trace output path.";
                return false;
            }
        }

        if (labelTraceLayerIds.Count > 0 && labelTracePath is null)
        {
            error = "--label-trace-layer requires --label-trace.";
            return false;
        }

        var layerSnapshot = labelTraceLayerIds.Count == 0
            ? null
            : Array.AsReadOnly(labelTraceLayerIds.ToArray());
        options = new SampleOptions(
            stylePath,
            pmTilesPath,
            sourceId,
            longitude,
            latitude,
            zoom,
            labelTracePath,
            layerSnapshot,
            attributionManifestPath);
        return true;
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
