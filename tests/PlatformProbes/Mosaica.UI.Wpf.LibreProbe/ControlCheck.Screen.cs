using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Hosting.Skia;

namespace Mosaica.UI.Wpf.LibreProbe;

/// <summary>Checks that use the real mouse and tabs, and look only at the screen and public values.</summary>
internal sealed partial class ControlCheck
{
    private const uint LinkColor = 0x0050b3;
    private const uint MarkerColor = 0x1e46dc;
    private static readonly MapCamera Start = new(new LngLat(22.5, -21.943045533438177), 3);

    private async Task Links()
    {
        using var tiles = new HttpClient(new FixtureTiles(immediate: true));
        var map = new MapControl { Center = Start.Center, Zoom = Start.Zoom };
        var opened = new List<string>();
        var clicks = 0;
        map.InnerMap.OpenLink = uri => opened.Add(uri.AbsoluteUri);
        map.Map.Clicked += (_, _) => clicks++;
        window.Content = map;
        map.SetMapStyle(FixtureTiles.Style(tiles, attribution: "Data by <a href='https://example.test/data'>Fixture</a>",
            extra: new MapCustomAttribution { Text = "Extra credit", Link = new Uri("https://example.test/extra") }));
        await Until(() => map.Map.LoadState == MapLoadState.Loaded && LinkRows(map).Count > 0);

        var rows = LinkRows(map);
        await ClickLink(rows[^1]);
        await Until(() => opened.Count > 0);
        await ClickLink(rows[0]);
        await Until(() => opened.Count > 1);
        await Task.Delay(300, token);
        Require(opened.SequenceEqual(["https://example.test/extra", "https://example.test/data"]),
            $"The links opened {string.Join(", ", opened)}.");
        Require(clicks == 0 && map.Map.Camera == Start, "Pressing a link clicked or moved the map.");

        // The same mouse does click the map beside the credits.
        await MoveMouse(map, new Point(100, 100));
        await UseMouse("click", "1");
        await Until(() => clicks == 1);
        await map.DisposeAsync();

        async Task ClickLink((int Row, int Column) link)
        {
            await MoveMouse(map, new Point(link.Column, link.Row));
            await UseMouse("click", "1");
        }
    }

    private async Task Tabs()
    {
        var tiles = new FixtureTiles();
        var server = new CountingHandler(tiles);
        using var client = new HttpClient(server);
        var map = new MapControl { Center = Start.Center, Zoom = Start.Zoom };
        var tabs = ShowInTab(map);
        map.Map.AddOverlay(new MapMarker("place", Start.Center, new MapOverlayColor(0x1e, 0x46, 0xdc, 255)));
        map.SetMapStyle(FixtureTiles.Style(client));
        await Until(() => map.Map.LoadState == MapLoadState.Loaded && Center(map) == MarkerColor);
        await Task.Delay(300, token);
        var before = Picture(map);

        // Hold the new tiles back, so that only the last picture can be on the screen after the return.
        tiles.Pause();
        var requests = await Leave(tabs, server);
        await Task.Delay(500, token);
        Require(server.Requests == requests, "The map asked for tiles while it was away.");
        await Return(tabs, map);
        await Until(() => tiles.Waiting > 0);
        Require(Picture(map).SequenceEqual(before), "The last picture was not on the screen after the return.");
        tiles.Resume();
        await Until(() => map.Map.LoadState == MapLoadState.Loaded);
        Require(map.Map.Camera == Start && map.Center == Start.Center && Center(map) == MarkerColor,
            "The place or the marker changed.");

        // A drag ends when the map leaves, even while the button stays down.
        await MoveMouse(map, new Point(200, 120));
        await UseMouse("mousedown", "1");
        await MoveMouse(map, new Point(230, 120));
        await Until(() => map.Center != Start.Center);
        await Leave(tabs, server);
        var left = map.Map.Camera;
        await Return(tabs, map);
        await MoveMouse(map, new Point(260, 150));
        await UseMouse("mouseup", "1");
        await Until(() => map.Map.LoadState == MapLoadState.Loaded);
        await Task.Delay(300, token);
        Require(map.Map.Camera == left, "The drag went on after the return.");

        // So does a glide.
        await MoveMouse(map, new Point(150, 120));
        await UseMouse("mousedown", "1", "mousemove_relative", "15", "0", "sleep", "0.02", "mousemove_relative", "15", "0",
            "sleep", "0.02", "mousemove_relative", "15", "0", "sleep", "0.02", "mousemove_relative", "15", "0", "mouseup", "1");
        var released = map.Center;
        await Until(() => map.Center != released);
        await Leave(tabs, server);
        left = map.Map.Camera;
        await Return(tabs, map);
        await Until(() => map.Map.LoadState == MapLoadState.Loaded);
        await Task.Delay(300, token);
        Require(map.Map.Camera == left, "The glide went on after the return.");

        await UseMouse("click", "4");
        await Until(() => map.Zoom > Start.Zoom);
        await map.DisposeAsync();
    }

    private async Task ChangesWhileAway()
    {
        var server = new CountingHandler(new FixtureTiles());
        using var client = new HttpClient(server);
        var map = new MapControl { Center = Start.Center, Zoom = Start.Zoom };
        var tabs = ShowInTab(map);
        map.SetMapStyle(FixtureTiles.Style(client));
        await Until(() => map.Map.LoadState == MapLoadState.Loaded);

        var requests = await Leave(tabs, server);
        var place = new LngLat(-60, 10);
        map.Center = place;
        map.Zoom = 4;
        map.Map.AddOverlay(new MapMarker("place", place, new MapOverlayColor(0x1e, 0x46, 0xdc, 255)));
        map.SetMapStyle(FixtureTiles.Style(client, background: "#a05228", attribution: "changed"));
        window.Width += 80;
        await Task.Delay(500, token);
        Require(server.Requests == requests, "The map asked for tiles while it was away.");
        await Return(tabs, map);
        await Until(() => map.Map.LoadState == MapLoadState.Loaded && Center(map) == MarkerColor && Picture(map).Contains(0xa05228u));
        Require(map.Map.Camera == new MapCamera(place, 4) && map.Center == place && map.Zoom == 4
            && map.CurrentAttribution!.Entries.Single().DisplayText == "changed", "A change made while away was lost.");
        await map.DisposeAsync();
    }

    private async Task LeavesWhileLoading()
    {
        var styles = new StyleServer();
        using var styleClient = new HttpClient(styles);
        var map = new MapControl { StyleLoadOptions = new MapStyleLoadOptions { HttpClient = styleClient }, Zoom = Start.Zoom };
        var tabs = ShowInTab(map);
        var hold = styles.Hold();
        map.StyleUri = First;
        await Until(() => styles.Requests == 1);
        await Leave(tabs);
        Require(map.Map.LoadState is null, "A map that is away still reports loading.");
        hold.SetResult();
        await Task.Delay(300, token);
        Require(map.AppliedMapStyle is null && styles.Requests == 1, "Loading went on while the map was away.");
        await Return(tabs, map);
        await Until(() => map.Map.LoadState == MapLoadState.Loaded);
        Require(styles.Requests == 2, "The style was not asked for again.");

        var tiles = new FixtureTiles();
        using var tileClient = new HttpClient(tiles);
        tiles.Pause();
        map.SetMapStyle(FixtureTiles.Style(tileClient));
        await Until(() => tiles.Waiting > 0);
        await Leave(tabs);
        await Until(() => tiles.Waiting == 0);
        tiles.Resume();
        await Return(tabs, map);
        await Until(() => map.Map.LoadState == MapLoadState.Loaded);

        // Leave and return again before the map has finished stopping or starting.
        for (var i = 0; i < 20; i++)
        {
            tabs.SelectedIndex = 1 - tabs.SelectedIndex;
            if (i % 3 != 0) await Task.Delay(i, token);
        }
        await Return(tabs, map);
        await Until(() => map.Map.LoadState == MapLoadState.Loaded);
        map.SetMapStyle(FixtureTiles.Style(tileClient, background: "#a05228"));
        await Until(() => map.Map.LoadState == MapLoadState.Loaded && Picture(map).Contains(0xa05228u));
        await map.DisposeAsync();
    }

    private async Task DisposesWhileAway()
    {
        var map = new MapControl();
        var tabs = ShowInTab(map);
        map.SetMapStyle(Parse("#123456"));
        await Until(() => map.Map.LoadState == MapLoadState.Loaded);
        await Leave(tabs);
        await map.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), token);
        Throws<ObjectDisposedException>(() => _ = map.Map);
        await Return(tabs, map);
    }

    private TabControl ShowInTab(MapControl map)
    {
        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "Map", Content = map });
        tabs.Items.Add(new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } });
        window.Content = tabs;
        return tabs;
    }

    private async Task<int> Leave(TabControl tabs, CountingHandler? server = null)
    {
        var map = (MapControl)((TabItem)tabs.Items[0]!).Content;
        tabs.SelectedIndex = 1;
        await Until(() => !map.IsLoaded);
        await Idle(map);
        return server?.Requests ?? 0;
    }

    private async Task Return(TabControl tabs, MapControl map)
    {
        tabs.SelectedIndex = 0;
        await Until(() => map.IsLoaded);
        await Idle(map);
    }

    private static uint Center(MapControl map) => Row(map, (int)(map.ActualHeight / 2))[(int)(map.ActualWidth / 2)];

    private static uint[] Picture(MapControl map) =>
        [.. Enumerable.Range(1, 9).SelectMany(part => Row(map, (int)map.ActualHeight * part / 10))];

    // One place on each line of links, from top to bottom.
    private static List<(int Row, int Column)> LinkRows(MapControl map)
    {
        var found = new List<(int, int)>();
        var inLine = false;
        for (var row = 0; row < (int)map.ActualHeight; row++)
        {
            var column = Array.IndexOf(Row(map, row), LinkColor);
            if (column >= 0 && !inLine) found.Add((row, column));
            inLine = column >= 0;
        }
        return found;
    }

    private static uint[] Row(MapControl map, int row)
    {
        var start = map.PointToScreen(new Point(0, row));
        var pixels = new uint[(int)map.ActualWidth];
        TouchCheck.X11ReadRow((int)start.X, (int)start.Y, pixels);
        return pixels;
    }

    private async Task UseMouse(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("xdotool", arguments) { UseShellExecute = false })!;
        await process.WaitForExitAsync(token);
        Require(process.ExitCode == 0, "Mouse input failed.");
    }

    private sealed class CountingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private int _requests;
        internal int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
