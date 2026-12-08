# AI guide for Mosaica consumers

> The legacy recipes below are for repository maintainers; their internal composition types are not available to package consumers.

この文書はAIへMosaica利用コードを依頼するための正本です。Mosaica `0.1.0-preview.1`は.NET 10向けの
local-only release candidateで、NuGet.org公開済みでもgeneral releaseでもありません。公開APIのmember-idは
[Getting started](GETTING_STARTED.md)のregistryに対応します。唯一の完全なC# compositionは
[canonical Avalonia source example](samples/Mosaica.Demo.Avalonia/README.md)です。

## Prompt: avalonia-local

```text ai-prompt
recipe-id: avalonia-local
target: .NET 10 Avalonia Windows desktop
root-package: Mosaica.UI.Avalonia; add Mosaica.PmTiles.Io, Mosaica.PmTiles, and Mosaica.Control.PmTiles for local PMTiles
public-api-only: yes; do not add a repository ProjectReference, internal type, reflection, or test-only seam
caller-owned-inputs: accept raw Style JSON, StyleBaseLocation value, PMTiles path, archive id, styleSourceId, CancellationToken, initial MapCamera/MapViewport, IStyleAssetResolver, prepared IReadOnlyList<MapAssetBinding>, and prepared IReadOnlyList<AttributionDeclarationInput>; glyph/sprite and attribution data must already be represented by those prepared inputs; do not invent a provider URL, credential, or fixture
consumer-mapping: StyleBaseLocation value -> StyleBaseLocation; PMTiles path -> FileRandomAccessReader.Open; archive id and CancellationToken -> PmTilesTileSource.OpenAsync; styleSourceId and attributionInputs -> PmTilesMapSourceBinding.Create/MapStyleBinding.Create; resolver -> StyleRuntimeBinding; assetBindings -> MapContent; camera/viewport -> MapModel; CancellationToken -> MapModel.StartAsync
composition: load the raw Style JSON exactly once with caller StyleBaseLocation value via StyleBaseLocation [[api:local-base-location-ctor]] and StyleDocumentContext [[api:local-style-context-load]], then use that same context.Style [[api:local-style-context-style]] for MapStyleBinding [[api:local-style-binding-create]] and StyleRuntimeBinding [[api:local-runtime-binding-ctor]]; open FileRandomAccessReader [[api:local-reader-open]] with caller PMTiles path, open the exact three-argument PmTilesTileSource [[api:local-source-open]] with caller archive id and CancellationToken, and create the sole PMTiles source binding [[api:local-binding-create]] with source, context.Style, caller styleSourceId, and prepared attributionInputs; create MapControl [[api:local-control-ctor]], its adapter [[api:local-control-adapter]], MapContent [[api:local-content-ctor]] with prepared assetBindings, and MapModel [[api:local-model-ctor]] with caller initial MapCamera/MapViewport; set content [[api:local-model-content]] and start [[api:local-model-start]] with caller CancellationToken
attribution: required; preserve caller declarations and show required data/style/asset credit and links without hiding them
lifecycle: stop and dispose MapModel [[api:local-model-dispose]], dispose MapControl on the UI thread [[api:local-control-dispose]], dispose source [[api:local-source-dispose]], then dispose reader [[api:local-reader-dispose]]; never assume source owns reader
verification: build, test, and run; confirm map input, attribution, pan/zoom, diagnostics, and clean shutdown; re-check the canonical sample instead of guessing an API
unsupported: do not claim Avalonia macOS/Linux/iOS/Android, WPF public sample, browser, mobile, Unity, Kitty, CLI, or general release support
```

## Prompt: avalonia-remote

```text ai-prompt
recipe-id: avalonia-remote
target: .NET 10 Avalonia Windows desktop
root-package: Mosaica.UI.Avalonia; add Mosaica.Control.Http and only the Core/Style HTTP packages required by the caller transport
public-api-only: yes; do not add a repository ProjectReference, internal type, reflection, or test-only seam
caller-owned-inputs: accept an HTTPS TileJSON URI, the HttpClient used for binding, raw Style JSON, StyleBaseLocation value, styleSourceId, HttpMvtTileSourceOptions sourceOptions, LoadAsync CancellationToken, initial MapCamera/MapViewport, IStyleAssetResolver, prepared IReadOnlyList<MapAssetBinding>, and prepared IReadOnlyList<AttributionDeclarationInput>; glyph/sprite and attribution data must already be represented by those prepared inputs; do not invent credentials or a provider URL
consumer-mapping: StyleBaseLocation value -> StyleBaseLocation; LoadAsync CancellationToken -> TileJsonLoader.LoadAsync; styleSourceId, sourceOptions, HttpClient, and document -> TileJsonMapSourceBinding.Create; resolver -> StyleRuntimeBinding; assetBindings -> MapContent; attributionInputs -> MapStyleBinding.Create/TileJsonMapSourceBinding.Create; camera/viewport -> MapModel; LoadAsync CancellationToken -> MapModel.StartAsync
composition: load the raw Style JSON exactly once with caller StyleBaseLocation value via StyleBaseLocation [[api:remote-base-location-ctor]] and StyleDocumentContext [[api:remote-style-context-load]], then use that same context.Style [[api:remote-style-context-style]] for MapStyleBinding [[api:remote-style-binding-create]] and StyleRuntimeBinding [[api:remote-runtime-binding-ctor]]; create TileJsonLoader [[api:remote-tilejson-loader-ctor]], load the caller HTTPS TileJSON URI [[api:remote-tilejson-load]] with caller LoadAsync CancellationToken to obtain its document, then create the sole TileJSON source binding [[api:remote-binding-create]] with caller HttpClient, that document, context.Style, caller styleSourceId, sourceOptions, and prepared attributionInputs; read its public Binding property [[api:remote-bound-binding]] for MapContent; create MapContent [[api:remote-content-ctor]] with prepared assetBindings, MapControl [[api:remote-control-ctor]] and its adapter [[api:remote-control-adapter]], then MapModel [[api:remote-model-ctor]] with caller initial MapCamera/MapViewport, set content [[api:remote-model-content]] and start [[api:remote-model-start]]; keep the caller HttpClient as caller-owned and do not dispose TileJsonBoundSource.Source/HttpMvtTileSource
attribution: required; show the conditions supplied for every data/style/asset provider and never hide attribution
lifecycle: stop and dispose MapModel [[api:remote-model-dispose]] and MapControl [[api:remote-control-dispose]] in that order, then dispose the TileJsonLoader [[api:remote-tilejson-dispose]]; the caller owns and disposes its HttpClient separately, while TileJsonBoundSource.Source/HttpMvtTileSource is not disposable
verification: build, test, and run; confirm TileJSON identity, rendered data, attribution links, diagnostics, and clean shutdown; re-check source and sample if an API is uncertain
unsupported: this is not browser rendering, Blazor WASM/Hybrid, mobile, WPF public support, Unity, Kitty, CLI, or general release evidence
```

## Prompt: headless

```text ai-prompt
recipe-id: headless
target: .NET 10 Windows in-process headless image generation
root-package: Mosaica.Hosting.Skia
public-api-only: yes; do not add a repository ProjectReference, internal type, reflection, test-only seam, window, or MapControl
caller-owned-inputs: accept HeadlessAttributionOutput (not None), HeadlessFrameReadiness, positive timeout > 0 and <= 24 hours, optional HeadlessAttributionTextOptions (required when output includes BurnIntoImage; null allowed for AdjacentManifest-only), a running MapSnapshot with non-null Content and admitted attribution, and RenderAsync CancellationToken; the existing model/source/style/runtime are carried by that snapshot; do not invent a provider URL, credential, or fixture
consumer-mapping: HeadlessAttributionOutput, HeadlessFrameReadiness, timeout, and optional HeadlessAttributionTextOptions -> HeadlessRenderOptions constructor; MapSnapshot and HeadlessRenderOptions -> HeadlessMapRenderer.RenderAsync; CancellationToken -> RenderAsync
composition: construct HeadlessRenderOptions [[api:headless-options-ctor]] from caller HeadlessAttributionOutput (reject None), HeadlessFrameReadiness, positive timeout > 0 and <= 24 hours, and optional HeadlessAttributionTextOptions (required for BurnIntoImage and nullable for AdjacentManifest-only); construct HeadlessMapRenderer [[api:headless-renderer-ctor]], render only the running caller MapSnapshot with non-null Content and admitted attribution [[api:headless-render]] using those options and caller CancellationToken, then read ImageBytes [[api:headless-image-bytes]] and IsComplete [[api:headless-is-complete]]
attribution: required; HeadlessAttributionOutput.None is forbidden; timeout must be > 0 and <= 24 hours; BurnIntoImage requires non-null HeadlessAttributionTextOptions, while AdjacentManifest-only allows null; the running MapSnapshot must retain admitted attribution; burn attribution into the image or produce the adjacent manifest required by the caller
lifecycle: dispose HeadlessMapRenderer [[api:headless-renderer-dispose]] after rendering; the caller remains responsible for its already-running MapModel, source, runtime, and reader by their own public contracts; HeadlessRenderResult and its defensive-copy ImageBytes are managed results and must not be disposed
verification: build, test, and run; validate PNG bytes, dimensions, completion, attribution output, cancellation, and clean shutdown
unsupported: do not create or claim a CLI executable, server, Kitty transport, browser renderer, mobile adapter, or general release
```

## Prompt: overlay

```text ai-prompt
recipe-id: overlay
target: .NET 10 application using the current public Control surface
root-package: Mosaica.Control
public-api-only: yes; do not add a repository ProjectReference, internal type, reflection, or test-only seam
caller-owned-inputs: accept an existing running MapModel, MapMarker id/position coordinates/fillColor/diameter/anchor/isVisible/zIndex/optional strokeColor/strokeWidth, MapPolyline id/point coordinates/color/width/opacity/lineJoin/lineCap/isVisible/zIndex, MapPolygon id/exterior coordinates/holes/fillColor/fillOpacity/optional outlineColor/outlineWidth/outlineOpacity/outlineJoin/isVisible/zIndex, and a hit-test ScreenPoint/tolerance; overlay data and attribution remain caller-owned; do not invent a provider URL, credential, or fixture
consumer-mapping: MapMarker constructor -> MapOverlay; MapPolyline constructor -> MapOverlay; MapPolygon constructor -> MapOverlay; constructed overlays -> IReadOnlyList<MapOverlay> -> MapModel.ReplaceOverlays; running MapModel -> ReplaceOverlays/Snapshot/HitTest; ScreenPoint and tolerance -> MapSnapshot.HitTest
composition: use the caller-provided running MapModel; construct MapMarker [[api:overlay-marker-ctor]] from its caller id, position coordinates, fillColor, diameter, anchor, visibility, zIndex, optional strokeColor, and strokeWidth; construct MapPolyline [[api:overlay-polyline-ctor]] from its caller id, point coordinates, color, width, opacity, lineJoin, lineCap, visibility, and zIndex; construct MapPolygon [[api:overlay-polygon-ctor]] from its caller id, exterior coordinates, holes, fillColor, fillOpacity, optional outlineColor, outlineWidth, outlineOpacity, outlineJoin, visibility, and zIndex; assemble the constructed overlays as IReadOnlyList<MapOverlay>, replace overlays [[api:overlay-replace]], read Snapshot [[api:overlay-snapshot]], and hit test the caller ScreenPoint/tolerance [[api:overlay-hit-test]]
attribution: required; overlay content does not replace data/style/asset attribution and required credits remain visible
lifecycle: keep overlays caller-owned; the caller retains the running MapModel and disposes its hosting model/control/renderer and other resources in their documented order
verification: build, test, and run; confirm overlay order, hit-test result, attribution, update behavior, and clean shutdown
unsupported: do not claim 3D extrusion, platform-specific overlay adapters, WPF public sample, browser/mobile, Unity, Kitty, CLI, or general release
```

## Review checklist

- Package references match the selected recipe; there is no repository `ProjectReference`.
- Code uses public APIs only: no internal type, reflection, test seam, or invented member.
- Style, PMTiles/tile, glyph, sprite, font, credential, and attribution remain caller-owned inputs.
- No fixture name, local machine path, provider URL, or credential is hard-coded.
- Attribution is visible in UI or included with generated output.
- Model/control/renderer/source/runtime/reader shutdown order matches the chosen recipe.
- `HeadlessRenderResult` and `ImageBytes` are not disposed.
- Build, test, and run evidence is reported without promoting an unsupported platform.

## EpoxySample migration map

This is a responsibility map, not source/API compatibility, automatic migration, or a dependency on EpoxySample.

| EpoxySample implementation | Former responsibility | Mosaica consumer boundary |
|---|---|---|
| `AvaloniaApp1/Views/MainWindow.xaml` | Canvas, transforms, input behavior, view composition | place `Mosaica.UI.Avalonia.MapControl` and connect a `Mosaica.Control.MapModel` |
| `AvaloniaApp1/ViewModels/MainWindowViewModel.cs` | tile acquisition, camera, pan/zoom, generation and state coordination | compose `Mosaica.Control.MapModel`, `MapContent`, `MapCamera`, and `MapViewport` |
| `AvaloniaApp1/Views/Behaviors/MapRenderBehavior.cs` | draw tiles, roads, labels, and symbols as Avalonia shapes | presentation/rendering connection now sits behind `Mosaica.UI.Avalonia` and `Mosaica.Hosting.Skia`; applications do not call internal session/Skia types |
| `WpfApp1.Core/Models/MapDataService.cs` | decode tiles into drawing data | pass public source/style bindings into the Control/Hosting pipeline |
| `WpfApp1.Core/Models/MapRenderData.cs` | transfer drawing DTOs | consume `Mosaica.Control.MapSnapshot`; do not own internal render DTOs |
| `MapViewportMath` / `ZoomLevelPanMath` | coordinate, zoom, and pan math | use `MapCamera`, `MapViewport`, and MapControl input behavior |

WPF architecture proof exists, but a public WPF package/API/sample belongs to P10-1. Do not turn this mapping into a
claim that WPF, macOS, Linux, mobile, Blazor, Unity, Kitty, or CLI support is complete.
