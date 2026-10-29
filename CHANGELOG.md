# Changelog

All notable changes to the Mosaica preview are documented here. This file is
the release-notes source for the local candidate and does not mean that a
package has been published.

## 0.1.0-preview.1

This preview is a local release candidate for review. It is not a NuGet.org
release, a general-availability release, or a promise of support for every
platform.

### Added

- Public `MapControl` and `MapModel` composition for Avalonia desktop hosts.
- Local, HTTP, and PMTiles source/style binding contracts.
- Fill, line, symbol, and building fallback rendering, including label, sprite,
  and glyph asset contracts.
- Attribution aggregation and presentation, overlay models, and in-process
  headless image output.
- Portable PDBs and commit-addressed Source Link metadata in the release
  candidate archives.

### Known limitations

- The P8-5c-2 package-only desktop evidence is not a release claim: the
  historical Windows-only run `34858001857` failed at the exact two-feed restore
  gate. New Windows run `40876423253` on
  `7996b0f09c1e1ff608b513c60f12ac07532a1f4d` passed the existing package-only
  gates, providing limited Windows runtime preview evidence, not performance
  acceptance or camera-dependent visual-change evidence. macOS/Linux were not
  run in that Windows-only run; macOS was deferred after an overlay-presentation failure, and
  Linux success belongs to earlier run `34833692960`.
- Subsequent run `40905448122` passed Windows and Linux on the same source
  `c5089013497e0488e2edb9e4051da3b8ffd22404`. Initial scope is Windows + Linux,
  with macOS excluded. Linux evidence is Ubuntu x64/Xvfb only, not all distros,
  Wayland or manual interaction quality. Final evidence/metadata alignment,
  candidate audits/freeze and publication approval remain pending: candidate-free hold.
- WPF is an internal architecture proof, not a public WPF package or sample.
- Mobile, browser rendering, Hybrid, Unity, Kitty, and CLI transports are not
  claimed as supported.
- Trimming and NativeAOT compatibility are not tested or claimed.
- Skia/Avalonia native assets remain OS/RID-dependent and are handled by the
  host application.
- Package publication, signing, and registry/account checks require a separate
  explicit user decision.

### Preview policy

The preview API and package graph may change before a stable release. Breaking
changes are possible while the preview contract is being evaluated.
