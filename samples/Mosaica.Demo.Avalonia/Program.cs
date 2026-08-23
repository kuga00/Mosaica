using Avalonia;

namespace Mosaica.Demo.Avalonia;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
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
