using System.Windows;
using System.Windows.Controls;
using Mosaica.Behavior.Host;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.UI.Wpf;

namespace Mosaica.Behavior.WpfHost;

internal static class Program
{
    [STAThread]
    private static int Main() => new Application().Run(new MapWindow());
}

internal sealed class MapWindow : Window, IMapWindow
{
    private readonly MapControl _map = new();
    private readonly TabControl _tabs = new();

    public MapWindow()
    {
        Title = "Mosaica behavior";
        WindowStartupLocation = WindowStartupLocation.Manual;
        (Left, Top, Width, Height) = (20, 20, 900, 640);
        _tabs.Items.Add(new TabItem { Header = "Map", Content = _map });
        _tabs.Items.Add(new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } });
        Content = _tabs;
        Loaded += (_, _) => HostLoop.Start(this);
    }

    public MapModel Map => _map.Map;
    public LngLat Center { get => _map.Center; set => _map.Center = value; }
    public double Zoom { get => _map.Zoom; set => _map.Zoom = value; }
    public Uri? StyleUri { get => _map.StyleUri; set => _map.StyleUri = value; }

    public double[] MapBounds
    {
        get
        {
            if (PresentationSource.FromVisual(_map) is null) return [];
            var (start, end) = (_map.PointToScreen(default), _map.PointToScreen(new Point(_map.ActualWidth, _map.ActualHeight)));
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
    public void Post(Action action) => Dispatcher.BeginInvoke(action);

    async void IMapWindow.Close()
    {
        await _map.DisposeAsync();
        Close();
    }
}
