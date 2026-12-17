using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Mosaica.Sample.Avalonia;

public sealed partial class App : Application
{
    private readonly SampleInputs _inputs;

    public App() : this(SampleInputs.Default) { }

    internal App(SampleInputs inputs) => _inputs = inputs;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow(_inputs);
        base.OnFrameworkInitializationCompleted();
    }
}
