# Third-party notices

Mosaica is released under the MIT License (see `LICENSE`). This file lists the
third-party software and material that Mosaica depends on or contains.

## NuGet dependencies

The Mosaica packages reference these packages as NuGet dependencies. NuGet
downloads them separately; the Mosaica packages do not contain their files.
Each package carries its own license, listed below as stated in its package
metadata.

| Package | Version | License | Copyright | Used by |
| --- | --- | --- | --- | --- |
| [Google.Protobuf](https://www.nuget.org/packages/Google.Protobuf/3.35.1) | 3.35.1 | [BSD-3-Clause](https://licenses.nuget.org/BSD-3-Clause) | Copyright 2015, Google Inc. | Mosaica |
| [SkiaSharp](https://www.nuget.org/packages/SkiaSharp/3.119.4) | 3.119.4 | [MIT](https://licenses.nuget.org/MIT) | © Microsoft Corporation. All rights reserved. | Mosaica |
| [Avalonia](https://www.nuget.org/packages/Avalonia/12.1.1) | 12.1.1 | [MIT](https://licenses.nuget.org/MIT) | Copyright 2013-2026 © The AvaloniaUI Project | Mosaica.Avalonia |
| [Avalonia.Desktop](https://www.nuget.org/packages/Avalonia.Desktop/12.1.1) | 12.1.1 | [MIT](https://licenses.nuget.org/MIT) | Copyright 2013-2026 © The AvaloniaUI Project | Mosaica.Avalonia |
| [Avalonia.Skia](https://www.nuget.org/packages/Avalonia.Skia/12.1.1) | 12.1.1 | [MIT](https://licenses.nuget.org/MIT) | Copyright 2013-2026 © The AvaloniaUI Project | Mosaica.Avalonia |

Mosaica.Avalonia also depends on the Mosaica package, so it uses SkiaSharp
3.119.4 through Mosaica as well as through Avalonia.Skia.

## Mapbox Vector Tile Specification 2.1

Mosaica reads Mapbox Vector Tiles with types generated from
[`vector_tile.proto`](https://github.com/mapbox/vector-tile-spec/blob/master/2.1/vector_tile.proto)
of the Mapbox Vector Tile Specification 2.1, by Mapbox. The generated types are
compiled into `Mosaica.Core.dll` in the Mosaica package.

The copy in this repository, `src/Mosaica.Core/Mvt/vector_tile.proto`, differs
from the upstream file only in these ways:

- an attribution header is added;
- `syntax = "proto2";` is stated explicitly (the upstream file relies on the
  proto2 default);
- the `csharp_namespace` option is set to `Mosaica.Core.Mvt.Wire`;
- trailing whitespace and blank lines are normalized.

The upstream repository describes its license in two places:

- The [README](https://github.com/mapbox/vector-tile-spec#license) says that the
  text of the specification is licensed under the
  [Creative Commons Attribution 3.0 United States License](https://creativecommons.org/licenses/by/3.0/us/),
  and adds: "However, the use of this spec in products and code is entirely
  free: there are no royalties, restrictions, or requirements."
- The [LICENSE file](https://github.com/mapbox/vector-tile-spec/blob/master/LICENSE)
  contains the text of Creative Commons Attribution 3.0 Unported.

## Build-time tools

[Grpc.Tools 2.86.0](https://www.nuget.org/packages/Grpc.Tools/2.86.0) generates
the C# types from `vector_tile.proto` when Mosaica is built. Its package
metadata lists [Apache-2.0](https://licenses.nuget.org/Apache-2.0). It is not
part of the Mosaica packages and is not a dependency of them.
