# Getting started

[日本語](GETTING_STARTED.ja.md)

> This page describes the development version and may include APIs that are not in the released package. If you use `0.1.0-preview.1`, read [the documentation for that version](https://github.com/kuga00/Mosaica/blob/v0.1.0-preview.1/GETTING_STARTED.md).

This guide goes from an empty Avalonia app to a map, then adds local files,
shapes, clicks, load state and attribution. Everything here uses the public
API of the `Mosaica.Avalonia` package.

You need the .NET 10 SDK.

## 1. Show a map

Create an Avalonia app and add the package:

```sh
dotnet new install Avalonia.Templates@12.1.1
dotnet new avalonia.app -o MyMap
cd MyMap
dotnet add package Mosaica.Avalonia --prerelease
```

Put a `MapControl` in `MainWindow.axaml`:

```xml
<Window xmlns="https://github.com/avaloniaui"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:mosaica="using:Mosaica.UI.Avalonia"
        x:Class="MyMap.MainWindow"
        Title="MyMap" Width="900" Height="600">
  <mosaica:MapControl x:Name="Map" Zoom="12" />
</Window>
```

Set the place and the style in `MainWindow.axaml.cs`, and release the map when
the window closes:

```csharp
using System;
using Avalonia.Controls;
using Mosaica.Core;

namespace MyMap;

public partial class MainWindow : Window
{
    private bool _closingStarted;

    public MainWindow()
    {
        InitializeComponent();
        Map.Center = new LngLat(139.767, 35.681); // longitude, latitude
        Map.StyleUri = new Uri("https://tiles.openfreemap.org/styles/liberty");
        Closing += OnClosing;
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        e.Cancel = true;             // keep the window open until the map is released
        if (_closingStarted) return; // a second close request waits for the first
        _closingStarted = true;
        try { await Map.DisposeAsync(); }
        catch (Exception exception) { Console.Error.WriteLine(exception); }
        finally
        {
            Closing -= OnClosing;
            Close();
        }
    }
}
```

Run it with `dotnet run`. Drag to pan, and use the wheel, a double-click or a
pinch to zoom.

Create, change and dispose the `MapControl` on the UI thread. `DisposeAsync`
stops loading and drawing and releases what the control opened. It does not
dispose objects that you created and passed in, such as an `HttpClient`.

## 2. Choose your map data

A style decides what the map looks like and where its tiles, fonts and icons
come from. Use a style URL that the provider publishes; a made-up URL or key
does not work. Each provider has its own terms; read them before you ship. Keep
the provider's attribution visible on the map (see section 6).

Specify a source with either `url` or `tiles`. TileJSON URLs must use HTTPS.
When you specify `tiles` in a style or in TileJSON, include exactly one tile URL.

### OpenFreeMap

[OpenFreeMap](https://openfreemap.org/) serves styles and tiles for free.
Set the style URL and nothing else:

```csharp
Map.StyleUri = new Uri("https://tiles.openfreemap.org/styles/liberty");
```

- Attribution: `OpenFreeMap © OpenMapTiles Data from OpenStreetMap`.
- Read the [terms](https://openfreemap.org/tos/). Automated scraping of the
  tiles is not allowed, apart from the limited offline downloads the terms
  describe.
- The liberty style includes a shaded-relief raster layer, which Mosaica skips
  (see section 5).

### Protomaps

[Protomaps](https://docs.protomaps.com/) publishes the whole world as one
PMTiles file. Download a build from the
[downloads page](https://docs.protomaps.com/basemaps/downloads), or cut out
your area with the `pmtiles extract` command described there. Host or keep the
file yourself instead of linking to the download server.

Get a style from [maps.protomaps.com](https://maps.protomaps.com/) ("Get style
JSON" shows the JSON; save it as a file) or generate one with
[@protomaps/basemaps](https://docs.protomaps.com/basemaps/maplibre). Then
either:

- put the PMTiles file next to the style file, write its source as
  `"url": "pmtiles://world.pmtiles"`, and set `StyleUri` to the style file; or
- keep the style as it is and map its PMTiles URL to your file with
  `MapResourceUri` (section 3).

The style still loads fonts and icons from the URLs it names.

- Attribution: `Protomaps © OpenStreetMap`. The OpenStreetMap credit is
  required.

### OpenStreetMap Japan

[OpenStreetMap Japan](https://tile.openstreetmap.jp/) serves styles and vector
tiles tuned for Japan. Set the style URL:

```csharp
Map.StyleUri = new Uri("https://tile.openstreetmap.jp/styles/osm-bright/style.json");
```

- Attribution: `© OpenMapTiles © OpenStreetMap contributors`, shown by the
  style.
- The site states no terms for using its tile server, and its license page
  gives different licenses for the map images (CC BY-SA 2.0) and the data
  (ODbL). Ask the operators before heavy use or before publishing images or
  videos.

### GSI optimized vector tiles (Japan)

The Geospatial Information Authority of Japan publishes
[optimized vector tiles](https://github.com/gsi-cyberjapan/optimal_bvmap) as a
PMTiles file on its server, with ready-made styles. Mosaica reads the file over
HTTP range requests:

```csharp
Map.StyleUri = new Uri("https://gsi-cyberjapan.github.io/optimal_bvmap/style/std.json");
```

To read the tiles from your disk, download the PMTiles file named in the
style and map its `pmtiles://` URL to your copy with `MapResourceUri`
(section 3). The style, fonts and icons still come from the web; to work fully
offline, keep copies of those too and change the URLs in the style.

- Attribution: the style shows
  `国土地理院最適化ベクトルタイル(標準地図風スタイル)`. GSI asks for the
  source, such as `国土地理院最適化ベクトルタイル` (GSI optimized vector
  tiles). State that you changed the data if you did.
- Read the GSI [terms of use](https://www.gsi.go.jp/kikakuchousei/kikakuchousei40182.html).
  The data is marked as under evaluation and its URLs may change. Some uses of
  GSI maps in images or videos may need an application under the Survey Act;
  check with GSI before you publish them.

## 3. Use a local PMTiles file

A style can refer to a PMTiles archive with a `pmtiles://` URL. To use a file
on your disk instead, load the style yourself and map that URL to the file.
This example is for a style with one PMTiles archive; it sends every
`pmtiles://` key to the same file. Run it in an async method, such as a handler
of the window's `Opened` event, instead of setting `StyleUri`:

```csharp
using Mosaica.Hosting.Skia;

var archive = new Uri(@"C:\maps\japan.pmtiles");
var options = new MapStyleLoadOptions
{
    MapResourceUri = key => key.StartsWith("pmtiles://", StringComparison.OrdinalIgnoreCase)
        ? archive
        : null,
};
var style = await MapStyle.LoadAsync(new Uri(@"C:\maps\style.json"), options);
Map.SetMapStyle(style);
```

For a PMTiles source, the key passed to `MapResourceUri` is `pmtiles://`
followed by the absolute URL of the archive, resolved against the style's
location and without any `/{z}/{x}/{y}` suffix; for example
`pmtiles://https://example.org/japan.pmtiles`. Return an `http`, `https` or
`file` URI to read instead, or `null` to keep the original. If the style
uses several archives, compare the whole key and return a different file for
each.

If the style's PMTiles URL is relative, such as `pmtiles://japan.pmtiles`, and
the file is next to the style file, you need no mapping: set `StyleUri` to the
style file.

`MapStyle.LoadAsync` reads the style from an `http`, `https` or `file` URI;
`MapStyle.Parse` takes style JSON that you already have. Both throw
`MapStyleLoadException` for a style they cannot read; show the error to the
user.

## 4. Add markers, lines and shapes, and handle clicks

Shapes are added to `Map.Map`, the `MapModel` of the control. Put the `using`
lines at the top of `MainWindow.axaml.cs` and the rest in the constructor after
`InitializeComponent()`; the code in section 5 goes there too:

```csharp
using System.Linq;
using Mosaica.Control;

var station = new LngLat(139.767, 35.681);
var model = Map.Map;

model.AddOverlay(new MapMarker("station", station,
    new MapOverlayColor(212, 50, 43, 255), diameter: 20,
    strokeColor: new MapOverlayColor(255, 255, 255, 255), strokeWidth: 2));

model.AddOverlay(new MapPolyline("route",
    [station, new LngLat(139.745, 35.659)],
    new MapOverlayColor(30, 90, 200, 255), width: 4));

model.AddOverlay(new MapPolygon("area",
    [new LngLat(139.76, 35.68), new LngLat(139.77, 35.68), new LngLat(139.77, 35.69)],
    [], new MapOverlayColor(30, 160, 90, 255), fillOpacity: 0.3));

model.Clicked += (_, e) =>
{
    var ids = string.Join(", ", e.Overlays.Select(o => o.Id));
    Title = $"{e.Location.Longitude:F5}, {e.Location.Latitude:F5} {ids}";
};
```

`Clicked` gives the clicked position and the shapes under it, top first.
On a `MapControl`, `Clicked`, `LoadStateChanged` and `CameraChanged` are raised
on the UI thread, so the handlers can update controls directly.
`RemoveOverlay(id)` removes a shape, and `ReplaceOverlays` replaces them all.

## 5. Watch the load state

```csharp
model.LoadStateChanged += (_, e) =>
{
    var failures = string.Join(" / ", e.Failures.Select(f =>
        f.SourceId is { } id ? $"{f.Kind} ({id}): {f.Reason}" : $"{f.Kind}: {f.Reason}"));
    Title = $"{e.State} {failures}";
    // Problem is not available in 0.1.0-preview.1.
    if (e.Failures.Any(f => f.Problem == MapLoadProblem.AccessDenied))
        Title += " Open the app settings to update your credentials.";
};
```

The state is `Loading`, `Loaded`, `PartiallyLoaded` or `Failed`.
`PartiallyLoaded` means the map is shown but something is missing; each
failure says what kind of resource it was and, when known, which source
(`SourceId`). Use `Problem` for programmatic decisions and `Reason` for an
English explanation. When a layer names an undefined source, the map reports
`PartiallyLoaded` with `Problem == MapLoadProblem.UndefinedSource` if the other
content loads successfully. A style whose layers all refer to undefined sources
and that has no sources or background reports `Failed` with the same reason.
`Problem` and this reporting for undefined sources are unavailable in `0.1.0-preview.1`.

Mosaica does not draw raster, raster-dem, GeoJSON, image or video sources. A
style that has them and also has vector sources Mosaica can read loads
without those sources and their layers, and reports `PartiallyLoaded` with a
`Source` failure. A style that has unsupported sources and no readable vector
source left fails to load. A style with no sources at all, showing only a
background, is fine.
`MapStyle.SkippedSources` and `MapStyle.SkippedLayers` list what was skipped
and why. With `StyleUri`, read these lists on the UI thread through
`map.AppliedMapStyle?.SkippedLayers` and `map.AppliedMapStyle?.SkippedSources`.
`AppliedMapStyle` keeps the last applied style and exposes layer and source
names as written in the style. `AppliedMapStyle` is unavailable in `0.1.0-preview.1`.

A paint or layout property that Mosaica does not support either makes
it skip the layer, which then appears in `SkippedLayers`, or is ignored and
drawn with a default. Neither changes the load state.
If the map is blank, also check the layer's `source-layer` name.

`CameraChanged` reports the center and zoom before and after each pan or zoom.

## 6. Show attribution

By default, `MapControl` shows the attribution that the style and its sources
declare, at the bottom right of the map. Do not hide it.

If your app shows the credits in its own place, set
`AttributionDisplayMode="HostProvided"` and show the text and links from
`MapControl.CurrentAttribution` yourself. You are then responsible for keeping
them visible.

To add your own credit next to the sources' credits, pass
`MapStyleLoadOptions.CustomAttribution` when you load the style.

## 7. Next steps

- [Mosaica.Sample.Avalonia](samples/Mosaica.Sample.Avalonia/README.md) puts
  these pieces together and opens any style from the command line, with an
  optional local PMTiles file for that style.
- The XML documentation in the packages describes each member.
