using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Mosaica.Behavior.Host;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.UI.Avalonia;

namespace Mosaica.Behavior.AvaloniaHost;

internal static class Program
{
    [STAThread]
    private static int Main() => AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime([]);
}

internal sealed class App : Application
{
    public override void OnFrameworkInitializationCompleted()
    {
        Styles.Add(new FluentTheme());
        ((IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!).MainWindow = new MapWindow();
        base.OnFrameworkInitializationCompleted();
    }
}

internal sealed class MapWindow : Window, IMapWindow
{
    private readonly MapControl _map = new();
    private readonly TabControl _tabs = new();

    public MapWindow()
    {
        Title = "Mosaica behavior";
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(20, 20);
        (Width, Height) = (900, 640);
        _tabs.Items.Add(new TabItem { Header = "Map", Content = _map });
        _tabs.Items.Add(new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } });
        Content = _tabs;
        Opened += (_, _) => HostLoop.Start(this);
    }

    public MapModel Map => _map.Map;
    public LngLat Center { get => _map.Center; set => _map.Center = value; }
    public double Zoom { get => _map.Zoom; set => _map.Zoom = value; }
    public Uri? StyleUri { get => _map.StyleUri; set => _map.StyleUri = value; }

    public double[] MapBounds
    {
        get
        {
            if (TopLevel.GetTopLevel(_map) is null) return [];
            var (start, end) = (_map.PointToScreen(default), _map.PointToScreen(new Point(_map.Bounds.Width, _map.Bounds.Height)));
            return [start.X, start.Y, end.X - start.X, end.Y - start.Y];
        }
    }

    public bool HostsCredits
    {
        set => _map.AttributionDisplayMode = value ? AttributionDisplayMode.HostProvided : AttributionDisplayMode.Default;
    }

    public AttributionSnapshot? Credits => _map.CurrentAttribution;

    public void Resize(double width, double height) => (Width, Height) = (width, height);
    public void SelectTab(int index) => _tabs.SelectedIndex = index;
    public void Post(Action action) => Dispatcher.UIThread.Post(action);

    async void IMapWindow.Close()
    {
        await _map.DisposeAsync();
        Close();
    }
}
