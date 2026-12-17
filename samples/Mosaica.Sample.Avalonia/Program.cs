using System.Text;
using System.Text.Json;
using Avalonia;
using Mosaica.Hosting.Skia;

namespace Mosaica.Sample.Avalonia;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var inputs = SampleInputs.Parse(args);
            return AppBuilder.Configure(() => new App(inputs))
                .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(exception.Message);
            Console.Error.WriteLine(SampleInputs.Usage);
            return 2;
        }
    }
}

internal sealed record SampleInputs(Uri Style, Uri? Archive = null,
    double? MinimumZoom = null, double? MaximumZoom = null)
{
    internal static SampleInputs Default { get; } = new(new Uri("https://tiles.openfreemap.org/styles/liberty"));

    internal const string Usage =
        "Usage: Mosaica.Sample.Avalonia [--style <HTTPS URL or path>] [--pmtiles <path>] [--min-zoom <0-30>] [--max-zoom <0-30>]\n" +
        "  --style     Style JSON to show (default: OpenFreeMap liberty)\n" +
        "  --pmtiles   Local PMTiles file to use in place of the style's PMTiles source (needs --style)\n" +
        "  --min-zoom, --max-zoom   Zoom range of the map, 0 to 30";

    internal static SampleInputs Parse(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i += 2)
        {
            var option = args[i];
            if (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                option is not ("--style" or "--pmtiles" or "--min-zoom" or "--max-zoom") ||
                string.IsNullOrWhiteSpace(args[i + 1]) || !options.TryAdd(option, args[i + 1]))
                throw new ArgumentException($"Unknown, duplicate or incomplete option: {option}");
        }

        var style = ReadStyle("--style");
        Uri? archive = null;
        if (options.TryGetValue("--pmtiles", out var file))
        {
            if (style is null) throw new ArgumentException("--pmtiles needs --style: give the style whose PMTiles source the file replaces.");
            archive = ReadFile(file);
            using var check = File.OpenRead(archive.LocalPath);
        }
        return new(style ?? Default.Style, archive, ReadZoom("--min-zoom"), ReadZoom("--max-zoom"));

        double? ReadZoom(string option)
        {
            if (!options.TryGetValue(option, out var value)) return null;
            if (!double.TryParse(value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var zoom) || !double.IsFinite(zoom) || zoom < 0 || zoom > 30)
                throw new ArgumentException($"{option} requires a number from 0 to 30.");
            return zoom;
        }

        Uri? ReadStyle(string option)
        {
            if (!options.TryGetValue(option, out var value)) return null;
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && !uri.IsFile)
            {
                if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
                    throw new ArgumentException($"{option} requires a file or HTTPS URL without credentials or a fragment.");
                return uri;
            }
            return ReadFile(value);
        }
    }

    private static Uri ReadFile(string value)
    {
        var path = Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile
            ? uri.LocalPath : Path.GetFullPath(value);
        if (!File.Exists(path)) throw new ArgumentException($"File does not exist: {path}");
        return new Uri(path);
    }

    internal async Task<MapStyle> LoadMappedStyleAsync(CancellationToken token)
    {
        const int maxBytes = 16 * 1024 * 1024;
        var basis = Style;
        byte[] bytes;
        if (Style.IsFile)
        {
            await using var file = File.OpenRead(Style.LocalPath);
            var length = file.Length;
            if (length > maxBytes) throw new InvalidDataException("The style is larger than 16 MiB, the most this sample reads.");
            bytes = new byte[length];
            await file.ReadExactlyAsync(bytes, token);
        }
        else
        {
            // GetAsync buffers the response under this limit even without Content-Length.
            using var client = new HttpClient { MaxResponseContentBufferSize = maxBytes };
            using var response = await client.GetAsync(Style, token);
            response.EnsureSuccessStatusCode();
            basis = response.RequestMessage!.RequestUri!;
            bytes = await response.Content.ReadAsByteArrayAsync(token);
        }

        var json = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        var options = ArchiveOptions(json, Archive!);
        return MapStyle.Parse(json, basis, options);
    }

    internal static MapStyleLoadOptions ArchiveOptions(string json, Uri archive)
    {
        using var document = JsonDocument.Parse(json);
        var count = 0;
        if (document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in sources.EnumerateObject())
            {
                var source = property.Value;
                if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty("type", out var type) ||
                    type.ValueKind != JsonValueKind.String || !type.ValueEquals("vector")) continue;
                if (source.TryGetProperty("url", out var url) && IsArchive(url)) count++;
                if (source.TryGetProperty("tiles", out var tiles) && tiles.ValueKind == JsonValueKind.Array &&
                    tiles.GetArrayLength() == 1 && IsArchive(tiles[0])) count++;
            }
        }
        if (count != 1)
            throw new InvalidDataException($"--pmtiles needs exactly one PMTiles vector source in the style, but the style has {count}.");

        // The library resolves the archive path and removes the tile template before mapping.
        return new MapStyleLoadOptions { MapResourceUri = key => IsArchiveKey(key) ? archive : null };

        static bool IsArchive(JsonElement value) => value.ValueKind == JsonValueKind.String && IsArchiveKey(value.GetString()!);
        static bool IsArchiveKey(string key) => key.StartsWith("pmtiles://", StringComparison.OrdinalIgnoreCase);
    }
}
