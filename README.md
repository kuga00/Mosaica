# Mosaica

[![CI](https://github.com/kuga00/Mosaica/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/kuga00/Mosaica/actions/workflows/ci.yml) [![NuGet](https://img.shields.io/nuget/vpre/Mosaica.Avalonia.svg)](https://www.nuget.org/packages/Mosaica.Avalonia) [![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

[日本語](README.ja.md)

Mosaica is a vector map control for Avalonia, written in C#. It reads
[MapLibre style](https://maplibre.org/maplibre-style-spec/) JSON and draws
vector tiles (MVT) from HTTP servers or local PMTiles files with SkiaSharp.

https://github.com/user-attachments/assets/cccb6d1e-b6c4-40a3-8f61-008ee411d941

Map shown: [OpenFreeMap](https://openfreemap.org/) liberty style.
OpenFreeMap © OpenMapTiles Data from OpenStreetMap
([copyright](https://www.openstreetmap.org/copyright)).

> **Preview.** `0.1.0-preview.1` is the first public preview. The API may
> change before 1.0.
>
> This page describes the development version and may include APIs that are not in the released package. If you use `0.1.0-preview.1`, read [the documentation for that version](https://github.com/kuga00/Mosaica/tree/v0.1.0-preview.1).

## What it does

- Shows a map from a MapLibre style URL or file, with pan, zoom and inertia by
  mouse, wheel and touch.
- Reads vector tiles over HTTP and from local PMTiles archives.
- Draws fill, line and symbol layers, including labels, icons and the
  `fill-extrusion` layers as flat footprints.
- Adds markers, polylines and polygons on top of the map and reports clicks on
  the map and on them.
- Reports the load state and what failed to load.
- Shows the attribution that the style and its sources declare.

## Install

Mosaica targets .NET 10 and Avalonia 12.

```sh
dotnet add package Mosaica.Avalonia --prerelease
```

`Mosaica.Avalonia` brings in `Mosaica`, the core library.

## A map in a window

Add the control to a window of your app:

```xml
<Window xmlns="https://github.com/avaloniaui"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:mosaica="using:Mosaica.UI.Avalonia">
  <mosaica:MapControl x:Name="Map" Zoom="14" />
</Window>
```

Keep your window's own attributes, such as `x:Class`; only the `xmlns:mosaica`
line and the `MapControl` element are new.

```csharp
using System;
using Mosaica.Core;

Map.Center = new LngLat(139.767, 35.681); // longitude, latitude
Map.StyleUri = new Uri("https://tiles.openfreemap.org/styles/liberty");
```

When the window closes, release the map on the UI thread with
`await Map.DisposeAsync()`.

[Getting started](GETTING_STARTED.md) goes from an empty Avalonia app to a
running map, then shows local PMTiles files, markers, clicks, load state and
attribution.

## Your map data and attribution

Mosaica includes no map data. The style, tiles, fonts and icons come from you
or from a provider you choose, and each provider has its own terms.

- Keep the attribution of every provider visible. `MapControl` shows the
  attribution declared by the style and its sources unless you set
  `AttributionDisplayMode` to `HostProvided`; then your app must show it,
  using `MapControl.CurrentAttribution`.
- Read the terms of each provider before you ship, including what they allow
  for screenshots, videos and heavy use.

## Limits

- Specify a source with either `url` or `tiles`. TileJSON URLs must use HTTPS.
  When you specify `tiles` in a style or in TileJSON, include exactly one tile URL.
- Raster and raster-dem sources, GeoJSON, image and video sources are skipped
  with their layers. If the style also has vector sources Mosaica can read, it
  still loads and the map reports `PartiallyLoaded` with a `Source` failure; if
  no readable vector source is left, loading fails. The OpenFreeMap liberty style has one raster
  layer (shaded relief), so it reports `PartiallyLoaded`.
- Paint and layout properties that Mosaica does not support either make it
  skip the layer, listed in `MapStyle.SkippedLayers`, or are ignored and drawn
  with a default.
- The map is a flat Web Mercator map. `fill-extrusion` is drawn flat, and
  pitch, 3D, terrain, sky, fog, globe projection and transitions are not
  supported; those style settings are ignored.
- A map that loads with nothing skipped can still look different from the
  same style in MapLibre.
- Tested by hand on Windows. On Linux (Ubuntu) and macOS (Apple Silicon), the
  automated tests pass, and so does a check that opens a window and draws a
  small map. On Linux, the control has been used by hand only under WSLg, not
  on a regular desktop. It has not been used by hand on macOS. Intel Macs have
  not been tested.
- On macOS, `0.1.0-preview.1` cannot draw marker text unless Noto Sans JP,
  Noto Sans CJK JP or Yu Gothic is installed. The next version can also use
  Hiragino Sans and Helvetica, which come with macOS.

## Samples

- [Mosaica.Sample.Avalonia](samples/Mosaica.Sample.Avalonia/README.md): a small
  app that uses only the public API. It opens OpenFreeMap liberty, or the style
  and PMTiles file you give it.

## More

- [Getting started](GETTING_STARTED.md)
- [Changelog](CHANGELOG.md)
- [Third-party notices](THIRD-PARTY-NOTICES.md)
- [Contributing](CONTRIBUTING.md)

## License

MIT. See [LICENSE](LICENSE). The NuGet packages Mosaica depends on, and the
vector tile specification it implements, are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
