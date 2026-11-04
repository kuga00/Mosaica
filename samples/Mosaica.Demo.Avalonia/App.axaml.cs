using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Mosaica.Demo.Avalonia;

public sealed partial class App : Application
{
    private readonly SampleOptions? _options;
    private readonly string? _usageError;
    private readonly bool _retainedTileExperiment;

    public App()
        : this(null, null)
    {
    }

    internal App(SampleOptions? options, string? usageError, bool retainedTileExperiment = false)
    {
        _options = options;
        _usageError = usageError;
        _retainedTileExperiment = retainedTileExperiment;
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (_retainedTileExperiment)
            {
                desktop.MainWindow = new RetainedTileExperimentWindow();
                base.OnFrameworkInitializationCompleted();
                return;
            }
            desktop.MainWindow = new MainWindow(_options, _usageError);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
