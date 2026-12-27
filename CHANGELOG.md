# Changelog

## 0.1.0-preview.2

### Added

- `MapLoadProblem` and the `Problem` properties on `MapLoadFailure` and
  `MapStyleLoadException` identify specific load problems.
- `MapControl.AppliedMapStyle` exposes the last applied style, including
  skipped sources and layers after loading with `StyleUri`.

### Changed

- A layer that refers to an undefined source produces an `UndefinedSource`
  load failure. A style that otherwise loads successfully reports
  `PartiallyLoaded`.

### Fixed

- Mosaica can be built from source on Apple Silicon Macs without Rosetta.
- Marker text can use the system fonts Hiragino Sans and Helvetica on macOS.
- Fixed an issue where a frame request rejected while a map change was being
  applied could leave the old frame visible until the next change.

## 0.1.0-preview.1

The first public preview.

### Added

- `MapControl` for Avalonia 12 on .NET 10: shows a map from a MapLibre style
  URL or file, with pan, zoom and inertia by mouse, wheel and touch.
- Vector tiles over HTTP and from local PMTiles archives.
- Fill, line and symbol layers with labels and icons; `fill-extrusion` drawn
  as flat footprints.
- Markers, polylines and polygons over the map, with click and hit testing.
- Load state and failure reports, and camera change events.
- Attribution display from the style and its sources, or by the app with
  `AttributionDisplayMode.HostProvided`.
- `MapStyle.LoadAsync`, `LoadFileAsync` and `Parse`, with
  `MapStyleLoadOptions` to map resource URLs, use your own `HttpClient` or
  resolver, and add a credit.

### Known limitations

- Raster, raster-dem, GeoJSON, image and video sources are skipped with their
  layers. A style that also has readable vector sources reports
  `PartiallyLoaded`; a style left with no readable vector source fails to
  load.
- Unsupported paint or layout properties either make the layer skipped or
  are ignored.
- No pitch, 3D, terrain, sky or globe view; those style settings are ignored.
- Tested on Windows. On Linux (Ubuntu), the library builds and the automated
  tests pass without a display; the interactive control has not been checked
  on a Linux desktop. macOS has not been tested.
