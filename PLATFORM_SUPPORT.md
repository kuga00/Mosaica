# Platform support (pre-release)

> **Pre-release evidence only. No NuGet/package/general sample release is approved.**

Historical WPF baseline: `234d0b7f21285145325a16f31d0d70c3d19b4ca4`
Historical provenance timestamp (not this documentation update): `2026-09-14T14:56:26Z`

Verification provenance:
- Baseline tree and host evidence are retained in `platform-support.json`; this document is rendered from that canonical source.
- P8-5c release audit is local and audit-only while the worktree is dirty; Source Link/release-notes provenance is not promoted to a candidate.
- `preview`: runtime evidence exists on the named host; P8-5c release audit and public release gates remain.
- `compile-only`: compile/link/publish evidence exists; runtime/rendering support is not claimed.
- `not-tested`: no current supportable compatibility or release evidence; execution may be untested, failed, deferred, or from a non-current run.
- Status applies only to the named surface, not the whole platform. ProGPU is intentionally out of scope.

Earlier hosted Windows evidence:
- Run `40876423253`, source `7996b0f09c1e1ff608b513c60f12ac07532a1f4d`, completed `2026-10-29T12:54:05Z`.
- Windows `passed`, macOS `not-run`, Linux `not-run`, collector `passed`.
- Scope: existing package-only semantic gates passed; no camera visual-change or performance acceptance; trimming/nativeAot not-tested.

Latest hosted Windows/Linux evidence:
- Run `40905448122`, source `c5089013497e0488e2edb9e4051da3b8ffd22404`, completed `2026-10-29T15:54:03Z`.
- Windows `passed`, Linux `passed`, macOS `not-run`, collector `passed`.
- Scope: Ubuntu x64/Xvfb only for Linux; no other-distro, Wayland, manual interaction, camera visual-change or performance acceptance; trimming/nativeAot not-tested.
- Old reopen conditions: historical conditions for the old three-OS hold, not the current release target.
- Initial release target: Windows + Linux; macOS excluded. Candidate requires both OSes on the same final evidence commit, matching metadata, clean HEAD and existing package audits. Publication requires explicit authorization.

| Id | Platform | Surface | Status | Evidence | Limitations / next owner |
|---|---|---|---|---|---|
| control-dotnet10-windows | Windows .NET 10 | Mosaica.Control model/lifecycle | preview | tests/Mosaica.Control.Tests; public-control-runtime | local RC only; general release pending P8-5c |
| avalonia-windows | Windows desktop | interactive Avalonia adapter | preview | platform-support.json#verification.desktopEvidence | Windows/Linux run 40905448122 passed on c5089013497e0488e2edb9e4051da3b8ffd22404; earlier Windows run 40876423253 passed; historical run 34858001857 failed; no camera visual-change/performance acceptance or general release approval |
| headless-windows | Windows desktop/server process | in-process Skia PNG result | preview | tests/Mosaica.Hosting.Skia.Tests | managed in-process API only; no CLI/server/Kitty transport |
| wpf-windows | Windows net10.0-windows | internal WPF architecture proof | preview | tests/Mosaica.UI.Wpf.Tests; wpf-runtime-proof | architecture proof only; public WPF API/package/sample is P10-1 |
| avalonia-macos | macOS | interactive adapter | not-tested | tests/PlatformProbes/probe-results.json; platform-support.json#verification.desktopEvidence | run 34833692960 executed but macOS overlay presentation failed; deferred, so no support claim; next owner P10 |
| avalonia-linux | Linux | interactive adapter | preview | tests/PlatformProbes/probe-results.json; platform-support.json#verification.desktopEvidence | run 40905448122 passed on c5089013497e0488e2edb9e4051da3b8ffd22404 with Ubuntu x64/Xvfb only; no other-distro, Wayland or manual interaction guarantee; historical run 34833692960 passed and 34858001857 was not-run; no performance/camera visual-change acceptance or publication approval |
| avalonia-ios | iOS | interactive adapter | not-tested | platform-support.json#risks | Desktop adapter/package is not a mobile proof; next owner P10 |
| avalonia-android | Android | interactive adapter | not-tested | platform-support.json#risks | Desktop adapter/package is not a mobile proof; next owner P10 |
| blazor-wasm-control | browser WebAssembly | public Control only | not-tested | browser-control-compile; browser-control-trimmed-publish | does not include Skia rendering or DOM/canvas adapter; wasm prerequisites unavailable; next owner P10 |
| blazor-hybrid | native host + web UI | hybrid adapter/rendering | not-tested | no Hybrid runtime evidence | Control compile evidence is not Hybrid support; next owner P10 |
| unity-managed | Unity desktop/mobile | public Control graph | not-tested | platform-support.json#risks | current net10.0 assembly is not claimed consumable by Unity/IL2CPP; next owner P10 |
| kitty-terminal | Kitty-capable terminal | headless image transport | not-tested | src/Mosaica.Hosting.Skia/Headless | protocol transport, placement/update and throughput unimplemented; later Kitty plan |
| cli-static-image | command line | file-producing map image command | not-tested | src/Mosaica.Hosting.Skia/Headless | executable/options/path/exit-code contract unimplemented; later CLI plan |

## Portability risks

| Id | Scope | Current fact | Handoff |
|---|---|---|---|
| R-thread-worker | Control | Control uses Task.Run and a channel-backed worker; browser scheduling needs runtime proof | P10 Blazor/platform adapter |
| R-thread-static | Control | Control uses ThreadStatic plus AsyncLocal; IL2CPP/browser behavior is not inferred | P10 Unity/Blazor probe |
| R-transitive-rendering | Control graph | Rendering must remain Skia/Avalonia-free but is larger than DTO-only state | P8-4 and P10 facade decision |
| R-net10-unity | Unity | net10.0 is not declared Unity/IL2CPP-compatible | P10 Unity facade/source-package decision |
| R-avalonia-desktop | Avalonia | Desktop/Skia historical evidence: run 34833692960 had Windows/macOS failure and Linux success; run 34858001857 had Windows failure and macOS/Linux not-run; Windows-only run 40876423253 passed. New run 40905448122 passed Windows and Ubuntu x64/Xvfb on the same commit; macOS was not-run and is outside the initial release target | P10 Avalonia macOS/Linux/mobile |
| R-native-skia | Rendering | headless and UI rendering depend on Skia native assets outside Control | P10 per-runtime packaging |
| R-trimming-aot | Linker/AOT | reflection/dynamic/public graph scan alone does not prove linker/AOT behavior | browser probe when available, then P10 |
| R-no-cli-kitty | Transport | reusable image API exists but process/terminal transports do not | later CLI/P10 Kitty plan |
| R-p8-5c-windows-restore | P8-5c-2 Windows package-only probe | historical run 34858001857 failed because hosted SDK library-packs added an implicit source; Windows run 40876423253 passed after isolated consumer source handling was fixed without weakening the exact two-feed gate | P8-5c-3 hold remains for final evidence commit, candidate audits/freeze and publication approval |
| R-p8-5c-macos-overlay | P8-5c-2 macOS runtime probe | run 34833692960 did not observe the required overlay presentation; macOS remains deferred | P10 separate macOS rerun decision |
| R-p8-5c-hold | Release closure | P8-5c-3 remains a candidate-free hold; Windows/Linux evidence is available but final evidence/metadata alignment, candidate audits/freeze and publication approval remain; macOS is outside the initial target | No publication, candidate digest, or publish option |

The `0.1.0-preview.1` package set remains local preview material. P8-5c-3 remains a candidate-free hold: Windows/Linux run 40905448122 passed, historical Windows run 34858001857 failed, macOS is outside the initial target, and no candidate selection, NuGet publication or general desktop release is approved.
