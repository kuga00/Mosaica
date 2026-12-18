# Mosaica.Demo.Avalonia

The tool we use in this repository to measure and diagnose the renderer. It
builds the map from internal APIs that the packages do not expose, so do not
copy it into an app. For an example to copy, see
[Mosaica.Sample.Avalonia](../Mosaica.Sample.Avalonia/README.md).

## Run

```sh
dotnet run --project samples/Mosaica.Demo.Avalonia -- --style-entry https://tiles.openfreemap.org/styles/liberty
```

`--style-entry` takes an absolute style path or URI. Add
`--pmtiles-map <absolute archive path>` to read the style's PMTiles source from
a local file.

The Demo includes no map data. The style and the data it names come from you
or from the provider you choose; check their terms and keep their attribution
visible.
