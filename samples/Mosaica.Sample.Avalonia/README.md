# Mosaica.Sample.Avalonia

A small Avalonia app that uses only the public API of the `Mosaica.Avalonia`
package. It shows a map with a marker at Tokyo Station, prints the load state
at the top and the clicked position at the bottom.

## Run

From the repository root:

```sh
dotnet run --project samples/Mosaica.Sample.Avalonia
```

With no arguments it opens the [OpenFreeMap](https://openfreemap.org/) liberty
style. Options:

| Option | Meaning |
|---|---|
| `--style <HTTPS URL or path>` | Style JSON to show. |
| `--pmtiles <path>` | Local PMTiles file to use in place of the style's PMTiles source. Needs `--style`, and the style must have exactly one PMTiles vector source. |
| `--min-zoom <0-30>`, `--max-zoom <0-30>` | Zoom range of the map. |

For example, to show a style that reads a PMTiles archive from a file on your
disk:

```powershell
dotnet run --project samples/Mosaica.Sample.Avalonia -- --style 'C:\maps\style.json' --pmtiles 'C:\maps\japan.pmtiles'
```

The sample includes no map data. The style and the data it names come from
you or from the provider you choose; check their terms and keep their
attribution visible. The sample keeps the map's attribution at the bottom
right.

## What to look at

- [MainWindow.axaml.cs](MainWindow.axaml.cs): the marker, the click and load
  state handlers, and closing the map with `DisposeAsync`.
- [Program.cs](Program.cs): reading the options, and mapping the style's
  `pmtiles://` source to a local file with `MapStyleLoadOptions.MapResourceUri`.

[Getting started](../../GETTING_STARTED.md) explains each of these steps.
