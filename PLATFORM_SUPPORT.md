# Platform support (pre-release)

> **Pre-release evidence only. No NuGet/package/general sample release is approved.**

Baseline: `234d0b7f21285145325a16f31d0d70c3d19b4ca4`
Last documentation review: `2026-09-14T14:56:26Z`

Verification provenance:
- Baseline tree and host evidence are retained in `platform-support.json`; this document is rendered from that canonical source.
- P8-5c release audit is local and audit-only while the worktree is dirty; Source Link/release-notes provenance is not promoted to a candidate.
- `preview`: runtime evidence exists on the named host; P8-5c release audit and public release gates remain.
- `compile-only`: compile/link/publish evidence exists; runtime/rendering support is not claimed.
- `not-tested`: no current supportable compatibility or release evidence; execution may be untested, failed, deferred, or from a non-current run.
- Status applies only to the named surface, not the whole platform. ProGPU is intentionally out of scope.

| Id | Platform | Surface | Status | Evidence | Limitations / next owner |
|---|---|---|---|---|---|
| control-dotnet10-windows | Windows .NET 10 | Mosaica.Control model/lifecycle | preview | tests/Mosaica.Control.Tests; public-control-runtime | local RC only; general release pending P8-5c |
| avalonia-windows | Windows desktop | interactive Avalonia adapter | not-tested | platform-support.json#verification.desktopEvidence | P8-5c-2 Windows-only run 34858001857 failed at the exact two-feed restore gate; no general desktop release claim; next owner P10 |
| headless-windows | Windows desktop/server process | in-process Skia PNG result | preview | tests/Mosaica.Hosting.Skia.Tests | managed in-process API only; no CLI/server/Kitty transport |
| wpf-windows | Windows net10.0-windows | internal WPF architecture proof | preview | tests/Mosaica.UI.Wpf.Tests; wpf-runtime-proof | architecture proof only; public WPF API/package/sample is P10-1 |
| avalonia-macos | macOS | interactive adapter | not-tested | tests/PlatformProbes/probe-results.json; platform-support.json#verification.desktopEvidence | run 34833692960 executed but macOS overlay presentation failed; deferred, so no support claim; next owner P10 |
| avalonia-linux | Linux | interactive adapter | not-tested | tests/PlatformProbes/probe-results.json; platform-support.json#verification.desktopEvidence | run 34833692960 passed, but current run 34858001857 was not-run; not current all-pass evidence; next owner P10 |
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
| R-avalonia-desktop | Avalonia | Desktop/Skia evidence is split: run 34833692960 had Windows/macOS failure and Linux success; current run 34858001857 had Windows failure and macOS/Linux not-run | P10 Avalonia macOS/Linux/mobile |
| R-native-skia | Rendering | headless and UI rendering depend on Skia native assets outside Control | P10 per-runtime packaging |
| R-trimming-aot | Linker/AOT | reflection/dynamic/public graph scan alone does not prove linker/AOT behavior | browser probe when available, then P10 |
| R-no-cli-kitty | Transport | reusable image API exists but process/terminal transports do not | later CLI/P10 Kitty plan |
| R-p8-5c-windows-restore | P8-5c-2 Windows package-only probe | run 34858001857 failed because the hosted SDK library-packs source appeared in addition to the two generated feeds | P8-5c-3 hold; define safe source handling and rerun under P10 ownership |
| R-p8-5c-macos-overlay | P8-5c-2 macOS runtime probe | run 34833692960 did not observe the required overlay presentation; macOS remains deferred | P10 separate macOS rerun decision |
| R-p8-5c-hold | Release closure | P8-5c-3 is a candidate-free hold; the failed/not-run evidence is not a support claim | No publication, candidate digest, or publish option |

The `0.1.0-preview.1` package set remains local preview material. P8-5c-3 is a candidate-free hold: the Windows package-only run failed, macOS was deferred, and no NuGet publication or general desktop release claim is approved.
