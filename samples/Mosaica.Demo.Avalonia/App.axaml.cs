using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Mosaica.Demo.Avalonia;

public sealed partial class App : Application
{
    private readonly SampleOptions? _options;
    private readonly string? _usageError;

    public App()
        : this(null, null)
    {
    }

    internal App(SampleOptions? options, string? usageError)
    {
        _options = options;
        _usageError = usageError;
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(_options, _usageError);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
