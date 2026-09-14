# Mosaica 0.1.0-preview.1

This archive is a local release candidate for the Mosaica map component. It
is preview material and is not an external release or a declaration of stable
support. The package graph is intended for a .NET 10 Avalonia consumer.

## Choosing packages

Most Avalonia applications start with `Mosaica.UI.Avalonia` and add only the
source/style transport packages they use. The canonical public-only
composition is in
[`samples/Mosaica.Demo.Avalonia/README.md`](https://github.com/kuga00/Mosaica/blob/main/samples/Mosaica.Demo.Avalonia/README.md).
The sample source is a repository guide, not a package payload and not a
release-ready application.

Repository guidance (linked content is not claimed to be embedded in every
package archive):

- [Getting started](https://github.com/kuga00/Mosaica/blob/main/GETTING_STARTED.md)
- [AI guide](https://github.com/kuga00/Mosaica/blob/main/AI_GUIDE.md)
- [Canonical Avalonia source example](https://github.com/kuga00/Mosaica/blob/main/samples/Mosaica.Demo.Avalonia/README.md)
- [Platform support matrix](https://github.com/kuga00/Mosaica/blob/main/PLATFORM_SUPPORT.md)
- [Preview changelog](https://github.com/kuga00/Mosaica/blob/main/CHANGELOG.md)
- [Release-readiness checklist](https://github.com/kuga00/Mosaica/blob/main/RELEASE_CHECKLIST.md)

The local candidate has these package roots: `Mosaica.Core`,
`Mosaica.Core.Http`, `Mosaica.Style`, `Mosaica.Style.Http`,
`Mosaica.Rendering`, `Mosaica.Rendering.Skia`, `Mosaica.Hosting.Skia`,
`Mosaica.Control`, `Mosaica.Control.Http`, `Mosaica.Control.PmTiles`,
`Mosaica.PmTiles`, `Mosaica.PmTiles.Io`, `Mosaica.PmTiles.Http`, and
`Mosaica.UI.Avalonia`.

## Application responsibilities

Applications provide their own Style JSON, PMTiles, glyph, and sprite data.
Mosaica does not guarantee the license of arbitrary data. Applications must
show the attribution required by the data and style providers without hiding
it in their UI.

The minimal AI prompt for assembling a consumer is: “Use the Mosaica preview
packages, the public `MapControl` and `MapModel` APIs, caller-owned style and
PMTiles inputs, and explicit attribution. Do not use internal types or add a
repository `ProjectReference`.” Detailed API guidance and migration material
are in the linked AI guide and public API member registry.

WPF, mobile, WASM, Hybrid, Unity, Kitty, and general desktop release support
are not claimed by this preview. The P8-5c-2 Windows package-only probe failed
at the exact two-feed restore gate; macOS overlay evidence is deferred and the
Linux result is retained only as earlier raw evidence. Candidate symbol
archives carry commit-addressed Source Link metadata, but no public registry
release, candidate digest, or signing is claimed here. P8-5c-3 is a
candidate-free hold for run `34858001857`.

## Local-only command

The repository entry point is:

```powershell
eng/pack-local-release-candidate.ps1 -OutputDirectory C:\absolute\empty\directory
```

It writes packages and symbols only to the requested empty local directory.
It does not upload, push, create a tag, or read credentials.

MIT license. See the `LICENSE` entry in the archive.
