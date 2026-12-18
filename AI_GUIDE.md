# Mosaica guide for AI assistants

This page is for AI coding assistants that write code using Mosaica, and for
people who give such an assistant instructions. People who read on their own
should start with the [README](README.md) and [Getting started](GETTING_STARTED.md).
This page states the rules; Getting started shows the code.

## Package and platform

- Package: `Mosaica.Avalonia` (version `0.1.0-preview.1`, a preview). It
  brings in `Mosaica`. Do not reference project files from this repository.
- Target: .NET 10 (`net10.0`), Avalonia 12, desktop.
- Tested on Windows. Linux: builds and automated tests only. macOS: not tested.
  Do not claim support for browsers, mobile, Unity or other UI frameworks.

## Public API

Use only these types. Anything else in the assemblies is internal; do not
reach it through reflection or `InternalsVisibleTo`.

| Namespace | Types to use |
|---|---|
| `Mosaica.UI.Avalonia` | `MapControl`, `AttributionDisplayMode` |
| `Mosaica.Control` | `MapModel` (from `MapControl.Map`), `MapCamera`; shapes `MapOverlay`, `MapMarker`, `MapPolyline`, `MapPolygon`, `MapOverlayColor`, `MapMarkerAnchor`, `MapMarkerIcon`, `MapMarkerText`, `MapOverlayLineCap`, `MapOverlayLineJoin`; events `MapClickedEventArgs`, `MapLoadStateChangedEventArgs`, `MapCameraChangedEventArgs`; load state `MapLoadState`, `MapLoadFailure`, `MapLoadFailureKind`; attribution `AttributionSnapshot`, `AttributionEntry`, `AttributionLink`, `AttributionLinkKind`, `AttributionSourceGap`, `AttributionSourceGapReason` |
| `Mosaica.Hosting.Skia` | `MapStyle`, `MapStyleLoadOptions`, `MapStyleLoadException`, `MapStyleSkippedSource`, `MapStyleSkippedLayer`, `MapStyleSkipReason`, `MapCustomAttribution`, `IMapResourceResolver`, `MapRangeSource`, `MapResourceKind` |
| `Mosaica.Core` | `LngLat` (longitude first, then latitude) |

The other namespaces in the packages (`Mosaica.Style`, `Mosaica.Rendering`,
`Mosaica.PmTiles` and so on) have no public types for apps.

When unsure whether a member exists, read the XML documentation in the
package. Do not invent members.

## How to build a map

1. Put a `MapControl` in the window (`xmlns:mosaica="using:Mosaica.UI.Avalonia"`).
2. Set `Center`, `Zoom` and, if needed, `MinimumZoom` and `MaximumZoom`.
3. Give it a style in one of two ways:
   - `StyleUri` for an absolute `http`, `https` or `file` URI, with
     `StyleLoadOptions` if you need `MapStyleLoadOptions`; or
   - `MapStyle.LoadAsync`, `LoadFileAsync` or `Parse`, then
     `SetMapStyle(style)`. Use this to read the style yourself or to see
     `SkippedSources` and `SkippedLayers` before showing it.
4. Add shapes with `MapControl.Map.AddOverlay`; remove them with
   `RemoveOverlay` or replace them with `ReplaceOverlays`. Each shape needs a
   unique `id`.
5. Handle `Clicked`, `LoadStateChanged` and `CameraChanged` on
   `MapControl.Map`. On a `MapControl` they are raised on the UI thread.
6. When the window closes, call `await mapControl.DisposeAsync()` on the UI
   thread, after removing your event handlers.

Getting started has a complete example of each step.

## Local PMTiles files

- A relative PMTiles URL in a style file, such as `pmtiles://japan.pmtiles`,
  opens the file next to the style. No extra code is needed.
- Otherwise set `MapStyleLoadOptions.MapResourceUri`. For a PMTiles source the
  key is `pmtiles://` followed by the absolute archive URL, without a
  `/{z}/{x}/{y}` suffix. Compare the whole key, so that each archive maps to
  its own file. Return a `file` URI to read instead, or `null`.

## Rules

- **Attribution.** Mosaica includes no map data. Never hide or remove the
  attribution the map shows. If you set `AttributionDisplayMode` to
  `HostProvided`, show the text and links from `MapControl.CurrentAttribution`
  yourself, visibly.
- **Data and terms.** Do not invent tile, style or API key URLs. Use the URLs
  the user gives, or the ones in Getting started, and tell the user to read
  the provider's terms.
- **Ownership.** `DisposeAsync` does not dispose objects the caller created,
  such as an `HttpClient` or an `IMapResourceResolver`. Dispose them after the
  map.
- **Threads.** Create, change and dispose `MapControl` on the UI thread. You
  may load a `MapStyle` on another thread and pass it to `SetMapStyle` on the
  UI thread.
- **Errors.** `MapStyle.LoadAsync` and `Parse` throw `MapStyleLoadException`
  for a style they cannot read. Show the failure to the user; do not silently
  switch to another map.
- **Load state.** `PartiallyLoaded` is normal for styles that mix vector
  sources with raster, GeoJSON, image or video sources: Mosaica skips the
  latter. Do not treat it as a crash. A style whose only sources are such
  unsupported ones fails to load.

## Not supported

Raster and raster-dem sources, GeoJSON, image and video sources, pitch, 3D,
terrain, sky and globe views, rendering without a window, and UI frameworks
other than Avalonia. An unsupported paint or layout property either makes
the layer skipped or is ignored; `MapStyle.SkippedSources` and
`MapStyle.SkippedLayers` list what was skipped.
