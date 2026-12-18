# Mosaica

Mosaica is a vector map control for Avalonia on .NET 10. It reads MapLibre
style JSON and draws vector tiles from HTTP servers or local PMTiles files.

Install `Mosaica.Avalonia` for the Avalonia control. It brings in `Mosaica`,
the core library.

```xml
<mosaica:MapControl xmlns:mosaica="using:Mosaica.UI.Avalonia" x:Name="Map" Zoom="12" />
```

```csharp
Map.Center = new Mosaica.Core.LngLat(139.767, 35.681);
Map.StyleUri = new Uri("https://tiles.openfreemap.org/styles/liberty");
```

Mosaica includes no map data. Use a style and data whose terms allow your use,
and keep the attribution of every provider visible.

This is a preview; the API may change before 1.0.

- [Getting started](https://github.com/kuga00/Mosaica/blob/main/GETTING_STARTED.md)
- [Source and documentation](https://github.com/kuga00/Mosaica)
- [Changelog](https://github.com/kuga00/Mosaica/blob/main/CHANGELOG.md)

MIT license. Third-party notices are included in the package.
