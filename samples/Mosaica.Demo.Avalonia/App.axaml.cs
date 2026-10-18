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
            var fixedLabelImage = Environment.GetEnvironmentVariable("MOSAICA_FIXED_LABEL_IMAGE");
            var onMapImage = Environment.GetEnvironmentVariable("MOSAICA_FIXED_LABEL_ON_MAP");
            if (!string.IsNullOrWhiteSpace(onMapImage))
            {
                if (!string.IsNullOrWhiteSpace(fixedLabelImage))
                    throw new InvalidOperationException("固定文字のみと地図上の固定文字は同時指定できません。");
                var options = _options ?? throw new InvalidOperationException(_usageError);
                var countText = Environment.GetEnvironmentVariable("MOSAICA_FIXED_LABEL_COUNT") ?? "1";
                if (!int.TryParse(countText, out var count) || count is < 0 or > 64)
                    throw new InvalidOperationException("MOSAICA_FIXED_LABEL_COUNTは0〜64の整数を指定してください。");
                var window = new MainWindow(options with { NoSymbols = true, ShowOverlays = false }, null);
                window.AddFixedLabelComparison(onMapImage, new Mosaica.Core.LngLat(options.Longitude, options.Latitude), count,
                    Environment.GetEnvironmentVariable("MOSAICA_FIXED_LABEL_DIFFERENT_TEXT") == "1",
                    Environment.GetEnvironmentVariable("MOSAICA_FIXED_LABEL_MANUAL_REPLACEMENT") == "1",
                    Environment.GetEnvironmentVariable("MOSAICA_FIXED_LABEL_FONT_DIRECTORY"));
                desktop.MainWindow = window;
            }
            else
            {
                desktop.MainWindow = string.IsNullOrWhiteSpace(fixedLabelImage)
                    ? new MainWindow(_options, _usageError)
                    : new FixedLabelPreviewWindow(fixedLabelImage);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
