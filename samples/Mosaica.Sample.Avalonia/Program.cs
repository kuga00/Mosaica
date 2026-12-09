using Avalonia;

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
        catch (ArgumentException exception)
        {
            Console.Error.WriteLine(exception.Message);
            Console.Error.WriteLine(SampleInputs.Usage);
            return 2;
        }
    }
}

internal sealed record SampleInputs(Uri? GsiStyle, Uri? OsmStyle, string? GsiArchiveKey, Uri? GsiArchive)
{
    internal static SampleInputs Empty { get; } = new(null, null, null, null);

    internal const string Usage =
        "--gsi-style <HTTPS URL|path> --osm-style <HTTPS URL|path> " +
        "[--gsi-archive-key <pmtiles://https://…> --gsi-pmtiles <path>]";

    internal static SampleInputs Parse(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i += 2)
        {
            var option = args[i];
            if (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                option is not ("--gsi-style" or "--osm-style" or "--gsi-archive-key" or "--gsi-pmtiles") ||
                string.IsNullOrWhiteSpace(args[i + 1]) || !options.TryAdd(option, args[i + 1]))
                throw new ArgumentException($"Unknown, duplicate or incomplete option: {option}");
        }

        var gsi = ReadStyle("--gsi-style");
        var osm = ReadStyle("--osm-style");
        var key = options.GetValueOrDefault("--gsi-archive-key");
        var file = options.GetValueOrDefault("--gsi-pmtiles");
        if ((key is null) != (file is null) || (key is not null && gsi is null))
            throw new ArgumentException("The archive mapping requires both archive options and --gsi-style.");
        if (key is not null && (!key.StartsWith("pmtiles://https://", StringComparison.Ordinal) ||
            key.Contains('{') || key.Contains('}') || key.Contains('#')))
            throw new ArgumentException("Specify an exact HTTPS PMTiles archive key, without the tile template or fragment.");
        return new(gsi, osm, key, file is null ? null : ReadFile(file));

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
}
