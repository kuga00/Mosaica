# Platform support (pre-release)

> **Pre-release evidence only. No NuGet/package/general sample release is approved.**

Baseline: `33b19e415a1070a489b4daa7e42d7bc5d1d736b7`
Last verified UTC: `2026-09-04T21:46:35.9460647Z`

- `preview`: runtime evidence exists on the named host; public release gates remain.
- `compile-only`: compile/link/publish evidence exists; runtime/rendering support is not claimed.
- `not-tested`: no compatibility claim; the named runtime/toolchain was not executed.
- Status applies only to the named surface, not the whole platform.
- ProGPU is intentionally out of scope.

| Id | Platform | Surface | Status | Evidence | Limitations / next owner |
|---|---|---|---|---|---|
| control-dotnet10-windows | Windows .NET 10 | Mosaica.Control model/lifecycle | preview | tests/Mosaica.Control.Tests; public-control-runtime | not packable; release pending P8-2..P8-5 |
| avalonia-windows | Windows desktop | interactive Avalonia adapter | preview | tests/Mosaica.UI.Avalonia.Tests | only Windows runtime verified; current sample non-canonical |
| headless-windows | Windows desktop/server process | in-process Skia PNG result | preview | tests/Mosaica.Hosting.Skia.Tests | no CLI/server/Kitty transport |
| wpf-windows | Windows net10.0-windows | public Control consumption | compile-only | wpf-control-build | no WPF adapter/render/input runtime |
| avalonia-macos | macOS | interactive adapter | not-tested | tests/PlatformProbes/probe-results.json | no macOS execution evidence; next owner P10 |
| avalonia-linux | Linux | interactive adapter | not-tested | tests/PlatformProbes/probe-results.json | no Linux execution evidence; next owner P10 |
| avalonia-ios | iOS | interactive adapter | not-tested | platform-support.json#risks | Desktop adapter/package is not a mobile proof; next owner P10 |
| avalonia-android | Android | interactive adapter | not-tested | platform-support.json#risks | Desktop adapter/package is not a mobile proof; next owner P10 |
| blazor-wasm-control | browser WebAssembly | public Control only | not-tested | browser-control-compile; browser-control-trimmed-publish | does not include Skia rendering or DOM/canvas adapter; wasm prerequisites unavailable; next owner P10 |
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
| R-avalonia-desktop | Avalonia | Desktop/Skia adapter has only Windows runtime evidence | P10 Avalonia macOS/Linux/mobile |
| R-native-skia | Rendering | headless and UI rendering depend on Skia native assets outside Control | P10 per-runtime packaging |
| R-trimming-aot | Linker/AOT | reflection/dynamic/public graph scan alone does not prove linker/AOT behavior | browser probe when available, then P10 |
| R-no-cli-kitty | Transport | reusable image API exists but process/terminal transports do not | later CLI/P10 Kitty plan |

Package release and general sample publication remain blocked through P8-5.
