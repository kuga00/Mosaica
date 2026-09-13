# Platform support (pre-release)

> **Pre-release evidence only. No NuGet/package/general sample release is approved.**

Baseline: `db4b580e5268505df79a9650b219de63706cc93a`
Last documentation review: `2026-09-13`

Verification provenance:
- Baseline tree: `d451a05e466821a64fe6d8576183171b9169219b`; HEAD: `1ed2b3bcd7a3014d3d7caf81d33b69c931a40228`; host: `Microsoft Windows NT 10.0.26200.0`; .NET SDK: `10.0.302`.
- Worktree snapshot: staged=`false`; diff-check=`passed`; changed paths (28): Mosaica.slnx, PLATFORM_SUPPORT.md, platform-support.json, src/Mosaica.Hosting.Skia/Mosaica.Hosting.Skia.csproj, src/Mosaica.Hosting.Skia/SourceTileBranch.cs, src/Mosaica.UI.Wpf/Mosaica.UI.Wpf.csproj, src/Mosaica.UI.Wpf/WpfAttributionPresentation.cs, src/Mosaica.UI.Wpf/WpfInputEventBridge.cs, src/Mosaica.UI.Wpf/WpfInputReducer.cs, src/Mosaica.UI.Wpf/WpfMapControl.cs, src/Mosaica.UI.Wpf/WpfMapPresentationAdapter.cs, src/Mosaica.UI.Wpf/WpfSkiaBackBuffer.cs, tests/Mosaica.Control.Tests/ControlBoundaryTests.cs, tests/Mosaica.Control.Tests/PlatformArchitectureFreezeTests.cs, tests/Mosaica.Hosting.Skia.Tests/MultiSourceMapSessionTests.cs, tests/Mosaica.Hosting.Skia.Tests/PublicApiAllowlistTests.cs, tests/Mosaica.UI.Wpf.Tests/Mosaica.UI.Wpf.Tests.csproj, tests/Mosaica.UI.Wpf.Tests/WpfInputAndLifetimeTests.cs, tests/Mosaica.UI.Wpf.Tests/WpfMapPresentationTests.cs, tests/Mosaica.UI.Wpf.Tests/WpfSkiaBackBufferTests.cs, tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/App.xaml.cs, tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/MainWindow.xaml, tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/MainWindow.xaml.cs, tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/Mosaica.UI.Wpf.RuntimeHarness.csproj, tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/SyntheticMapContent.cs, tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/WpfHarnessRunPolicy.cs, tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/WpfHarnessSupervisor.cs, tests/PlatformProbes/probe-results.json.
- Commands: `dotnet build tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/Mosaica.UI.Wpf.RuntimeHarness.csproj --no-restore --nologo`; `dotnet run --project tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/Mosaica.UI.Wpf.RuntimeHarness.csproj --no-build -- --automated-smoke`; `dotnet run --project tests/PlatformProbes/Mosaica.UI.Wpf.RuntimeHarness/Mosaica.UI.Wpf.RuntimeHarness.csproj --no-build --no-restore`; `dotnet build Mosaica.slnx --no-restore --nologo -m:1`; `dotnet test Mosaica.slnx --no-build --no-restore -m:1 --logger console;verbosity=minimal`.
- WPF no-args interactive: ready signal `WPF architecture proof — not a public sample — interactive-ready`; visual elements map, marker, polyline, polygon, attribution; manual input not exercised; close `CloseMainWindow`; process exit `0`.

- `preview`: runtime evidence exists on the named host; public release gates remain.
- `compile-only`: compile/link/publish evidence exists; runtime/rendering support is not claimed.
- `not-tested`: no compatibility claim; the named runtime/toolchain was not executed.
- Status applies only to the named surface, not the whole platform.
- ProGPU is intentionally out of scope.

| Id | Platform | Surface | Status | Evidence | Limitations / next owner |
|---|---|---|---|---|---|
| control-dotnet10-windows | Windows .NET 10 | Mosaica.Control model/lifecycle | preview | tests/Mosaica.Control.Tests; public-control-runtime | local RC only; general release pending P8-5c |
| avalonia-windows | Windows desktop | interactive Avalonia adapter | preview | canonical source example; package-only compile evidence; tests/Mosaica.UI.Avalonia.Tests | Windows runtime only; general release pending P8-5c |
| headless-windows | Windows desktop/server process | in-process Skia PNG result | preview | tests/Mosaica.Hosting.Skia.Tests | managed in-process API only; no CLI/server/Kitty transport |
| wpf-windows | Windows net10.0-windows | internal WPF architecture proof | preview | tests/Mosaica.UI.Wpf.Tests; wpf-runtime-proof | architecture proof only; public WPF API/package/sample is P10-1 |
| avalonia-macos | macOS | interactive adapter | not-tested | tests/PlatformProbes/probe-results.json | no macOS execution evidence; next owner P10 |
| avalonia-linux | Linux | interactive adapter | not-tested | tests/PlatformProbes/probe-results.json | no Linux execution evidence; next owner P10 |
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
| R-avalonia-desktop | Avalonia | Desktop/Skia adapter has only Windows runtime evidence | P10 Avalonia macOS/Linux/mobile |
| R-native-skia | Rendering | headless and UI rendering depend on Skia native assets outside Control | P10 per-runtime packaging |
| R-trimming-aot | Linker/AOT | reflection/dynamic/public graph scan alone does not prove linker/AOT behavior | browser probe when available, then P10 |
| R-no-cli-kitty | Transport | reusable image API exists but process/terminal transports do not | later CLI/P10 Kitty plan |

The `0.1.0-preview.1` package set is a local release candidate only. NuGet publication and general sample release
remain blocked until P8-5c review and an explicit user decision.
