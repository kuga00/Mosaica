using Avalonia;

namespace Mosaica.Demo.Avalonia;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--style-entry")
        {
            if (!StyleEntryOptions.TryParse(args, out var style))
            {
                Console.Error.WriteLine("--style-entry <absolute style path or URI> [--pmtiles-map <absolute archive path>]");
                Environment.ExitCode = 2;
                return;
            }
            AppBuilder.Configure(() => new App(null, null, styleEntry: style))
                .UsePlatformDetect().StartWithClassicDesktopLifetime(args);
            return;
        }
        if (args.Length == 1 && args[0] == "--retained-tiles-fixed")
        {
            AppBuilder.Configure(() => new App(null, null, retainedTileExperiment: true))
                .UsePlatformDetect().StartWithClassicDesktopLifetime(args);
            return;
        }
        SampleOptions.TryParse(args, out var options, out var error);
        BuildAvaloniaApp(options, error)
            .StartWithClassicDesktopLifetime(args);
    }

    private static AppBuilder BuildAvaloniaApp(
        SampleOptions? options,
        string? error) =>
        AppBuilder.Configure(() => new App(options, error))
            .UsePlatformDetect()
            .LogToTrace();
}
