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
are not claimed by this preview. Historical Windows run `34858001857` failed
at the exact two-feed restore gate. After fixes, Windows run `40876423253`
on `7996b0f09c1e1ff608b513c60f12ac07532a1f4d` passed the existing package-only
gates. This establishes limited Windows runtime preview evidence, not general
release approval, performance acceptance, or camera-dependent visual changes.
macOS/Linux were not run in that earlier Windows-only run; macOS overlay failure/deferment and the
Linux success in earlier run `34833692960` remain separate history.
Subsequent run `40905448122` passed Windows and Linux on the same source
`c5089013497e0488e2edb9e4051da3b8ffd22404`. The initial release target is
Windows + Linux, excluding macOS. Linux evidence is Ubuntu x64/Xvfb only,
not all distributions, Wayland or manual interaction quality. Candidate symbol
archives carry commit-addressed Source Link metadata, but no public registry
release, candidate digest, or signing is claimed here. P8-5c-3 is a
candidate-free hold pending final evidence/metadata alignment, candidate audits/freeze, and publication approval.

## Local-only command

The repository entry point is:

```powershell
eng/pack-local-release-candidate.ps1 -OutputDirectory C:\absolute\empty\directory
```

It writes packages and symbols only to the requested empty local directory.
It does not upload, push, create a tag, or read credentials.

MIT license. See the `LICENSE` entry in the archive.
