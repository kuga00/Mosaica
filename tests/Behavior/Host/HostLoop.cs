using System.Globalization;
using System.Text.Json;
using Mosaica.Control;
using Mosaica.Core;

namespace Mosaica.Behavior.Host;

/// <summary>What each UI framework supplies: a window with a public MapControl in the first of two tabs.</summary>
internal interface IMapWindow
{
    MapModel Map { get; }
    LngLat Center { get; set; }
    double Zoom { get; set; }
    Uri? StyleUri { get; set; }
    /// <summary>The map's rectangle in screen pixels: left, top, width, height.</summary>
    double[] MapBounds { get; }
    /// <summary>Whether the application, not the map, shows the credits.</summary>
    bool HostsCredits { set; }
    AttributionSnapshot? Credits { get; }
    void Resize(double width, double height);
    void SelectTab(int index);
    /// <summary>Runs an action on the UI thread, in order.</summary>
    void Post(Action action);
    /// <summary>Disposes the map and ends the application.</summary>
    void Close();
}

/// <summary>
/// Runs commands from standard input and writes replies and events to standard output, one per line.
/// A command is "number name arguments"; replies and events are JSON. It makes no decisions about the map.
/// </summary>
internal static class HostLoop
{
    private static readonly Lock OutputLock = new();

    /// <summary>Call once on the UI thread after the window opened.</summary>
    internal static void Start(IMapWindow window)
    {
        window.Map.Clicked += (_, e) => Write(new
        {
            @event = "click",
            lng = e.Location.Longitude,
            lat = e.Location.Latitude,
            overlays = e.Overlays.Select(overlay => overlay.Id).ToArray(),
        });
        window.Map.LoadStateChanged += (_, e) => Write(new
        {
            @event = "load",
            state = e.State.ToString(),
            failures = e.Failures.Select(failure => $"{failure.Kind} {failure.Problem}: {failure.Reason}").ToArray(),
        });
        new Thread(() =>
        {
            while (Console.ReadLine() is { } line) window.Post(() => Run(window, line.Split(' ')));
            window.Post(window.Close);
        }) { IsBackground = true }.Start();
        Write(new { @event = "ready" });
    }

    private static void Run(IMapWindow window, string[] words)
    {
        var number = int.Parse(words[0], CultureInfo.InvariantCulture);
        try
        {
            Execute(window, words[1], words[2..]);
            Write(new
            {
                reply = number,
                lng = window.Center.Longitude,
                lat = window.Center.Latitude,
                zoom = window.Zoom,
                bounds = window.MapBounds,
                credits = window.Credits?.Entries.Select(entry => entry.DisplayText).ToArray() ?? [],
            });
        }
        catch (Exception error)
        {
            Write(new { reply = number, error = error.ToString() });
        }
    }

    private static void Execute(IMapWindow window, string name, string[] arguments)
    {
        switch (name)
        {
            case "state": break;
            case "style": window.StyleUri = new Uri(arguments[0]); break;
            case "center": window.Center = new LngLat(Number(0), Number(1)); break;
            case "zoom": window.Zoom = Number(0); break;
            case "add-marker": window.Map.AddOverlay(Marker()); break;
            case "move-marker": window.Map.UpdateOverlay(Marker()); break;
            case "remove-marker": window.Map.RemoveOverlay(arguments[0]); break;
            case "add-line":
                window.Map.AddOverlay(new MapPolyline(arguments[0],
                    [new LngLat(Number(1), Number(2)), new LngLat(Number(3), Number(4))], new MapOverlayColor(0, 255, 255, 255), width: 8));
                break;
            case "app-credits": window.HostsCredits = true; break;
            case "tab": window.SelectTab((int)Number(0)); break;
            case "size": window.Resize(Number(0), Number(1)); break;
            default: throw new ArgumentException($"Unknown command: {name}");
        }

        double Number(int index) => double.Parse(arguments[index], CultureInfo.InvariantCulture);
        MapMarker Marker() => new(arguments[0], new LngLat(Number(1), Number(2)), new MapOverlayColor(255, 0, 255, 255),
            icon: null, text: arguments.Length > 3 ? new MapMarkerText(arguments[3], new MapOverlayColor(255, 0, 0, 255), fontSize: 24) : null, diameter: 24);
    }

    private static void Write(object message)
    {
        var line = JsonSerializer.Serialize(message);
        lock (OutputLock) Console.WriteLine(line);
    }
}
