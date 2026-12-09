# Getting started with Mosaica

> Maintainer reference for the repository's legacy composition. The recipes and registries below describe internal project-to-project usage, not the S7 shipping API. To run an app against the local packages, use the [package-only Avalonia sample](samples/Mosaica.Sample.Avalonia/README.md).

Mosaica は .NET 10 向けのローカル release candidate (`0.1.0-preview.1`) です。現在の成果物は
NuGet.org へ公開済みではなく、general release でもありません。従来の組み立てや計測・診断の資料は
[canonical Avalonia source example / 既存 Demo](samples/Mosaica.Demo.Avalonia/README.md)、AIへ依頼する場合は
[AI guide](AI_GUIDE.md)、確認済み範囲は [platform support matrix](PLATFORM_SUPPORT.md) を参照してください。

Style JSON、tile/PMTiles、glyph、sprite、font、credential、attribution情報はcaller-owned inputです。
Mosaicaは第三者data/style/assetのlicenseを保証しません。利用条件を確認し、必要なattributionを
画面または生成物へ隠さず表示してください。

## Recipe: avalonia-local

Root packageは`Mosaica.UI.Avalonia`です。local PMTilesを使う場合は`Mosaica.PmTiles.Io`、
`Mosaica.PmTiles`、`Mosaica.Control.PmTiles`も選びます。まずraw Style JSONを
`Mosaica.Style.StyleBaseLocation`と`Mosaica.Style.StyleDocumentContext.Load`で一度だけ読み込み
[[api:local-base-location-ctor]] [[api:local-style-context-load]]、以後はその同じ
`context.Style` [[api:local-style-context-style]]を全てのbindingへ渡します。

caller-owned-inputs: accept raw Style JSON, StyleBaseLocation value, PMTiles path, archive id, styleSourceId, CancellationToken, initial MapCamera/MapViewport, IStyleAssetResolver, prepared IReadOnlyList<MapAssetBinding>, and prepared IReadOnlyList<AttributionDeclarationInput>; glyph/sprite and attribution data must already be represented by those prepared inputs; do not invent a provider URL, credential, or fixture
glyph/spriteやattribution情報は準備済みinputに含めます。
consumer-mapping: StyleBaseLocation value -> StyleBaseLocation; PMTiles path -> FileRandomAccessReader.Open; archive id and CancellationToken -> PmTilesTileSource.OpenAsync; styleSourceId and attributionInputs -> PmTilesMapSourceBinding.Create/MapStyleBinding.Create; resolver -> StyleRuntimeBinding; assetBindings -> MapContent; camera/viewport -> MapModel; CancellationToken -> MapModel.StartAsync

callerのPMTiles pathで`Mosaica.PmTiles.Io.FileRandomAccessReader`を開き [[api:local-reader-open]]、callerのarchive idと
CancellationTokenを使ってexact 3引数の`Mosaica.PmTiles.PmTilesTileSource.OpenAsync`でsourceを開きます
[[api:local-source-open]]。
`Mosaica.Control.PmTiles.PmTilesMapSourceBinding.Create`だけをPMTiles source bindingの経路として、
同じ`context.Style`、callerのstyleSourceId、準備済みattributionInputsからbindingを作ります
[[api:local-binding-create]]。続けて`Mosaica.Control.MapStyleBinding.Create`
[[api:local-style-binding-create]]、`Mosaica.Rendering.StyleRuntimeBinding`
[[api:local-runtime-binding-ctor]]を構成し、これらをMapContentへ渡します。

`Mosaica.UI.Avalonia.MapControl`をUI threadで作成し [[api:local-control-ctor]]、presentation adapterを
取得します [[api:local-control-adapter]]。`Mosaica.Control.MapContent`を構成し
[[api:local-content-ctor]]、`Mosaica.Control.MapCamera` [[api:local-camera-ctor]] と
`Mosaica.Control.MapViewport` [[api:local-viewport-ctor]] を使って`Mosaica.Control.MapModel`を作ります
[[api:local-model-ctor]]。prepared assetBindingsをMapContentへ渡し、contentを設定して
[[api:local-model-content]]、caller CancellationTokenで開始します [[api:local-model-start]]。
現在状態はsnapshotから取得できます [[api:local-model-snapshot]]。

入力は利用者所有のStyle JSON、PMTiles、準備済みasset/attribution inputです。停止時は
presentation/modelを先に停止・Disposeし [[api:local-model-dispose]]、その後UI threadでcontrolを
Disposeします [[api:local-control-dispose]]。caller-owned sourceをDisposeAsyncし
[[api:local-source-dispose]]、最後にreaderをDisposeします [[api:local-reader-dispose]]。sourceがreaderを
所有またはDisposeすると仮定してはいけません。確認はapplicationのbuild/test/runと、常設attribution、
pan/zoom、diagnosticを観察して行います。AvaloniaのmacOS/Linux/iOS/Androidは未確認です。

## Recipe: avalonia-remote

Root packageは`Mosaica.UI.Avalonia`です。TileJSONを使う場合は`Mosaica.Control.Http`と必要な
Core/Style HTTP packageだけを追加します。raw Style JSONは`Mosaica.Style.StyleBaseLocation`と
`Mosaica.Style.StyleDocumentContext.Load`で一度だけ読み込み [[api:remote-base-location-ctor]]
[[api:remote-style-context-load]]、その同じ`context.Style` [[api:remote-style-context-style]]を
`Mosaica.Control.MapStyleBinding.Create` [[api:remote-style-binding-create]]、
`Mosaica.Rendering.StyleRuntimeBinding` [[api:remote-runtime-binding-ctor]]、
およびTileJSON source bindingへ渡します。
caller-owned-inputs: accept an HTTPS TileJSON URI, the HttpClient used for binding, raw Style JSON, StyleBaseLocation value, styleSourceId, HttpMvtTileSourceOptions sourceOptions, LoadAsync CancellationToken, initial MapCamera/MapViewport, IStyleAssetResolver, prepared IReadOnlyList<MapAssetBinding>, and prepared IReadOnlyList<AttributionDeclarationInput>; glyph/sprite and attribution data must already be represented by those prepared inputs; do not invent credentials or a provider URL
TileJSON documentはcaller inputではなくLoaderがURIから取得します。
consumer-mapping: StyleBaseLocation value -> StyleBaseLocation; LoadAsync CancellationToken -> TileJsonLoader.LoadAsync; styleSourceId, sourceOptions, HttpClient, and document -> TileJsonMapSourceBinding.Create; resolver -> StyleRuntimeBinding; assetBindings -> MapContent; attributionInputs -> MapStyleBinding.Create/TileJsonMapSourceBinding.Create; camera/viewport -> MapModel; LoadAsync CancellationToken -> MapModel.StartAsync
glyph/spriteやattribution情報は準備済みinputに含めます。provider固有URL、credential、licenseを
既定値として発明しません。`Mosaica.Style.Http.TileJsonLoader`を作成して
[[api:remote-tilejson-loader-ctor]] callerのHTTPS TileJSON URIを読み込み
[[api:remote-tilejson-load]]、取得したdocument、callerのstyleSourceId/sourceOptions/HttpClient、準備済み
attributionInputsで`Mosaica.Control.Http.TileJsonMapSourceBinding` source bindingを作成して
[[api:remote-binding-create]]、返された`Mosaica.Control.Http.TileJsonBoundSource`のbindingを読み
[[api:remote-bound-binding]]、`Mosaica.Control.MapContent`へ渡します。
MapControlを作成し [[api:remote-control-ctor]]、adapterを取得 [[api:remote-control-adapter]]、
prepared assetBindingsをMapContent [[api:remote-content-ctor]]へ渡し、callerのinitial MapCamera/MapViewportで
MapModel [[api:remote-model-ctor]]を構成してcontentを設定し [[api:remote-model-content]]、callerのLoadAsync
CancellationTokenで開始します [[api:remote-model-start]]。
停止時はMapModel [[api:remote-model-dispose]]、MapControl [[api:remote-control-dispose]]の順に終了し、
その後`TileJsonLoader.DisposeAsync` [[api:remote-tilejson-dispose]]を呼びます。loaderは自身の内部transportを
終了しますが、binding作成に渡したcaller-owned `HttpClient`はownerが別途Disposeします。
`TileJsonBoundSource.Source` (`HttpMvtTileSource`)はHttpClientを所有せず、Dispose対象ではありません。
build/test/runとattribution表示を確認します。
browser renderer、Blazor WASM/Hybrid、mobileはこのrecipeの対応範囲ではありません。

## Recipe: headless

Root packageは`Mosaica.Hosting.Skia`です。window/controlやMapModelの組成をこのrecipeで行わず、callerが
用意したprepared/running `Mosaica.Control.MapSnapshot`を`Mosaica.Hosting.Skia.HeadlessMapRenderer`へ渡します。
caller-owned-inputs: accept HeadlessAttributionOutput (not None), HeadlessFrameReadiness, positive timeout > 0 and <= 24 hours, optional HeadlessAttributionTextOptions (required when output includes BurnIntoImage; null allowed for AdjacentManifest-only), a running MapSnapshot with non-null Content and admitted attribution, and RenderAsync CancellationToken; the existing model/source/style/runtime are carried by that snapshot; do not invent a provider URL, credential, or fixture
consumer-mapping: HeadlessAttributionOutput, HeadlessFrameReadiness, timeout, and optional HeadlessAttributionTextOptions -> HeadlessRenderOptions constructor; MapSnapshot and HeadlessRenderOptions -> HeadlessMapRenderer.RenderAsync; CancellationToken -> RenderAsync
attribution: required; HeadlessAttributionOutput.None is forbidden; timeout must be > 0 and <= 24 hours; BurnIntoImage requires non-null HeadlessAttributionTextOptions, while AdjacentManifest-only allows null; the running MapSnapshot must retain admitted attribution; burn attribution into the image or produce the adjacent manifest required by the caller
caller値から`Mosaica.Hosting.Skia.HeadlessRenderOptions`を構成します
[[api:headless-options-ctor]]（Noneは拒否し、timeoutは> 0かつ24時間以下、BurnIntoImage時はtext optionsを必須、AdjacentManifest-onlyではnull可）。続いてrendererを作り [[api:headless-renderer-ctor]]、callerの
running `MapSnapshot`（Content non-null、admitted attribution保持）をoptionsとCancellationTokenでimageへ変換します [[api:headless-render]]。結果の
`Mosaica.Hosting.Skia.HeadlessRenderResult.ImageBytes` [[api:headless-image-bytes]] と完了状態
[[api:headless-is-complete]] を確認します。

attributionは画像への焼込みまたは隣接manifestとして必ず扱います。終了時はrendererをDisposeし
[[api:headless-renderer-dispose]]ます。MapModel、source、Style runtime/reader等のcaller-owned resourceは
このrender boundaryの外側で、callerが各実型の契約に従って終了します。`HeadlessRenderResult`と防御copyされた
`ImageBytes`はmanaged resultでありDispose不要です。build/test/runでPNG signature、寸法、attribution、
completionを確認します。CLI executable、server、Kitty transportは未実装です。

## Recipe: overlay

Root packageは`Mosaica.Control`です。callerが既に起動している`Mosaica.Control.MapModel`と、各overlayの
意味的な値を受け取ります。
caller-owned-inputs: accept an existing running MapModel, MapMarker id/position coordinates/fillColor/diameter/anchor/isVisible/zIndex/optional strokeColor/strokeWidth, MapPolyline id/point coordinates/color/width/opacity/lineJoin/lineCap/isVisible/zIndex, MapPolygon id/exterior coordinates/holes/fillColor/fillOpacity/optional outlineColor/outlineWidth/outlineOpacity/outlineJoin/isVisible/zIndex, and a hit-test ScreenPoint/tolerance; overlay data and attribution remain caller-owned; do not invent a provider URL, credential, or fixture
consumer-mapping: MapMarker constructor -> MapOverlay; MapPolyline constructor -> MapOverlay; MapPolygon constructor -> MapOverlay; constructed overlays -> IReadOnlyList<MapOverlay> -> MapModel.ReplaceOverlays; running MapModel -> ReplaceOverlays/Snapshot/HitTest; ScreenPoint and tolerance -> MapSnapshot.HitTest
callerのid・geometry coordinates・color・z/order等からMapMarkerを作り [[api:overlay-marker-ctor]]、
polylineを作り [[api:overlay-polyline-ctor]]、polygonを作ります [[api:overlay-polygon-ctor]]。constructed overlaysを
`IReadOnlyList<MapOverlay>`にまとめ、MapModelへ置換します [[api:overlay-replace]]。snapshotを読み
[[api:overlay-snapshot]]、callerのScreenPoint/toleranceで`MapSnapshot.HitTest`を呼びます [[api:overlay-hit-test]]。
overlayとdata attributionは別責務であり、overlay追加後も
data/style/asset attributionを表示します。既存MapModelのlifecycleとDisposeはcallerの所有境界で扱います。
build/test/runで描画順、hit test、attributionを確認します。3D extrusionやplatform固有overlay adapterは
このrecipeの対象外です。

overlay操作は既存running MapModelに限定し、raw StyleからMapContentを組成する経路を要求しません。

## Public type registry

次のblockだけがrecipeで使うMosaica公開型の機械可読registryです。

```text mosaica-public-types
avalonia-local|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia.MapControl
avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel
avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapContent
avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapCamera
avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapViewport
avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapSnapshot
avalonia-local|Mosaica.Control.PmTiles|Mosaica.Control.PmTiles|Mosaica.Control.PmTiles.PmTilesMapSourceBinding
avalonia-local|Mosaica.Style|Mosaica.Style|Mosaica.Style.StyleDocumentContext
avalonia-local|Mosaica.Style|Mosaica.Style|Mosaica.Style.StyleBaseLocation
avalonia-local|Mosaica.Style|Mosaica.Style|Mosaica.Style.CompiledStyle
avalonia-local|Mosaica.Style|Mosaica.Style|Mosaica.Style.IStyleAssetResolver
avalonia-local|Mosaica.Rendering|Mosaica.Rendering|Mosaica.Rendering.StyleRuntimeBinding
avalonia-local|Mosaica.Rendering|Mosaica.Rendering|Mosaica.Rendering.IRuntimeDiagnosticSink
avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.IMapPresentationAdapter
avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.AttributionPolicy
avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapSourceBinding
avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapStyleBinding
avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapAssetBinding
avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.AttributionDeclarationInput
avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.AttributionResourceKind
avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.AttributionResourceOriginKind
avalonia-local|Mosaica.Core|Mosaica.Core|Mosaica.Core.LngLat
avalonia-local|Mosaica.PmTiles|Mosaica.PmTiles|Mosaica.PmTiles.PmTilesTileSource
avalonia-local|Mosaica.PmTiles|Mosaica.PmTiles|Mosaica.PmTiles.IRandomAccessReader
avalonia-local|Mosaica.PmTiles.Io|Mosaica.PmTiles.Io|Mosaica.PmTiles.Io.FileRandomAccessReader
avalonia-remote|Mosaica.Control.Http|Mosaica.Control.Http|Mosaica.Control.Http.TileJsonMapSourceBinding
avalonia-remote|Mosaica.Control.Http|Mosaica.Control.Http|Mosaica.Control.Http.TileJsonBoundSource
avalonia-remote|Mosaica.Style|Mosaica.Style|Mosaica.Style.StyleDocumentContext
avalonia-remote|Mosaica.Style|Mosaica.Style|Mosaica.Style.StyleBaseLocation
avalonia-remote|Mosaica.Style|Mosaica.Style|Mosaica.Style.CompiledStyle
avalonia-remote|Mosaica.Style|Mosaica.Style|Mosaica.Style.IStyleAssetResolver
avalonia-remote|Mosaica.Rendering|Mosaica.Rendering|Mosaica.Rendering.StyleRuntimeBinding
avalonia-remote|Mosaica.Rendering|Mosaica.Rendering|Mosaica.Rendering.IRuntimeDiagnosticSink
avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapStyleBinding
avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapAssetBinding
avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapSourceBinding
avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.IMapPresentationAdapter
avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.AttributionPolicy
avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.AttributionDeclarationInput
avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.AttributionResourceKind
avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.AttributionResourceOriginKind
avalonia-remote|Mosaica.Style.Http|Mosaica.Style.Http|Mosaica.Style.Http.TileJsonLoader
avalonia-remote|Mosaica.Style.Http|Mosaica.Style.Http|Mosaica.Style.Http.TileJsonLoaderOptions
avalonia-remote|Mosaica.Style.Http|Mosaica.Style.Http|Mosaica.Style.Http.TileJsonDocument
avalonia-remote|Mosaica.Core.Http|Mosaica.Core.Http|Mosaica.Core.Http.HttpMvtTileSourceOptions
avalonia-remote|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia.MapControl
avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel
avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapContent
avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapCamera
avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapViewport
avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapSnapshot
headless|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia.HeadlessMapRenderer
headless|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia.HeadlessRenderOptions
headless|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia.HeadlessRenderResult
headless|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapSnapshot
headless|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia.HeadlessAttributionOutput
headless|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia.HeadlessFrameReadiness
headless|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia.HeadlessAttributionTextOptions
overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel
overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapSnapshot
overlay|Mosaica.Rendering|Mosaica.Rendering|Mosaica.Rendering.ScreenPoint
overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapOverlay
overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapMarker
overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapPolyline
overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapPolygon
overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapMarkerAnchor
overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapOverlayColor
overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapOverlayLineJoin
overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapOverlayLineCap
overlay|Mosaica.Core|Mosaica.Core|Mosaica.Core.LngLat
```

## Public member registry

型名はreflection canonical表記です。parameter-types内の複数引数は`,`で区切ります。

```text mosaica-public-members
local-control-ctor|avalonia-local|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia.MapControl|instance|constructor|.ctor|-|-
local-control-adapter|avalonia-local|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia.MapControl|instance|method|CreatePresentationAdapter|Mosaica.Control.IMapPresentationAdapter|-
local-control-dispose|avalonia-local|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia.MapControl|instance|method|DisposeAsync|System.Threading.Tasks.ValueTask|-
local-model-ctor|avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel|instance|constructor|.ctor|-|Mosaica.Control.IMapPresentationAdapter,Mosaica.Control.MapCamera,Mosaica.Control.MapViewport
local-model-content|avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel|instance|method|SetContent|System.UInt64|Mosaica.Control.MapContent
local-model-start|avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel|instance|method|StartAsync|System.Threading.Tasks.ValueTask|System.Threading.CancellationToken
local-model-snapshot|avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel|instance|property-get|Snapshot|Mosaica.Control.MapSnapshot|-
local-model-dispose|avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel|instance|method|DisposeAsync|System.Threading.Tasks.ValueTask|-
local-content-ctor|avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapContent|instance|constructor|.ctor|-|System.Collections.Generic.IReadOnlyList<Mosaica.Control.MapSourceBinding>,Mosaica.Control.MapStyleBinding,Mosaica.Rendering.StyleRuntimeBinding,System.Collections.Generic.IReadOnlyList<Mosaica.Control.MapAssetBinding>,Mosaica.Control.AttributionPolicy
local-camera-ctor|avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapCamera|instance|constructor|.ctor|-|Mosaica.Core.LngLat,System.Double
local-viewport-ctor|avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapViewport|instance|constructor|.ctor|-|System.Double,System.Double,System.Double
local-reader-open|avalonia-local|Mosaica.PmTiles.Io|Mosaica.PmTiles.Io|Mosaica.PmTiles.Io.FileRandomAccessReader|static|method|Open|Mosaica.PmTiles.Io.FileRandomAccessReader|System.String
local-reader-dispose|avalonia-local|Mosaica.PmTiles.Io|Mosaica.PmTiles.Io|Mosaica.PmTiles.Io.FileRandomAccessReader|instance|method|Dispose|System.Void|-
local-source-open|avalonia-local|Mosaica.PmTiles|Mosaica.PmTiles|Mosaica.PmTiles.PmTilesTileSource|static|method|OpenAsync|System.Threading.Tasks.ValueTask<Mosaica.PmTiles.PmTilesTileSource>|Mosaica.PmTiles.IRandomAccessReader,System.String,System.Threading.CancellationToken
local-source-dispose|avalonia-local|Mosaica.PmTiles|Mosaica.PmTiles|Mosaica.PmTiles.PmTilesTileSource|instance|method|DisposeAsync|System.Threading.Tasks.ValueTask|-
local-binding-create|avalonia-local|Mosaica.Control.PmTiles|Mosaica.Control.PmTiles|Mosaica.Control.PmTiles.PmTilesMapSourceBinding|static|method|Create|Mosaica.Control.MapSourceBinding|Mosaica.PmTiles.PmTilesTileSource,Mosaica.Style.CompiledStyle,System.String,System.Collections.Generic.IReadOnlyList<Mosaica.Control.AttributionDeclarationInput>
local-base-location-ctor|avalonia-local|Mosaica.Style|Mosaica.Style|Mosaica.Style.StyleBaseLocation|instance|constructor|.ctor|-|System.String
local-style-context-load|avalonia-local|Mosaica.Style|Mosaica.Style|Mosaica.Style.StyleDocumentContext|static|method|Load|Mosaica.Style.StyleDocumentContext|System.ReadOnlySpan<System.Byte>,Mosaica.Style.StyleBaseLocation
local-style-context-style|avalonia-local|Mosaica.Style|Mosaica.Style|Mosaica.Style.StyleDocumentContext|instance|property-get|Style|Mosaica.Style.CompiledStyle|-
local-style-binding-create|avalonia-local|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapStyleBinding|static|method|Create|Mosaica.Control.MapStyleBinding|Mosaica.Style.CompiledStyle,System.Collections.Generic.IReadOnlyList<Mosaica.Control.AttributionDeclarationInput>
local-runtime-binding-ctor|avalonia-local|Mosaica.Rendering|Mosaica.Rendering|Mosaica.Rendering.StyleRuntimeBinding|instance|constructor|.ctor|-|Mosaica.Style.StyleDocumentContext,Mosaica.Style.IStyleAssetResolver,System.Int32,System.Int32,Mosaica.Rendering.IRuntimeDiagnosticSink
remote-binding-create|avalonia-remote|Mosaica.Control.Http|Mosaica.Control.Http|Mosaica.Control.Http.TileJsonMapSourceBinding|static|method|Create|Mosaica.Control.Http.TileJsonBoundSource|System.Net.Http.HttpClient,Mosaica.Style.Http.TileJsonDocument,Mosaica.Style.CompiledStyle,System.String,Mosaica.Core.Http.HttpMvtTileSourceOptions,System.Collections.Generic.IReadOnlyList<Mosaica.Control.AttributionDeclarationInput>
remote-bound-binding|avalonia-remote|Mosaica.Control.Http|Mosaica.Control.Http|Mosaica.Control.Http.TileJsonBoundSource|instance|property-get|Binding|Mosaica.Control.MapSourceBinding|-
remote-base-location-ctor|avalonia-remote|Mosaica.Style|Mosaica.Style|Mosaica.Style.StyleBaseLocation|instance|constructor|.ctor|-|System.String
remote-style-context-load|avalonia-remote|Mosaica.Style|Mosaica.Style|Mosaica.Style.StyleDocumentContext|static|method|Load|Mosaica.Style.StyleDocumentContext|System.ReadOnlySpan<System.Byte>,Mosaica.Style.StyleBaseLocation
remote-style-context-style|avalonia-remote|Mosaica.Style|Mosaica.Style|Mosaica.Style.StyleDocumentContext|instance|property-get|Style|Mosaica.Style.CompiledStyle|-
remote-tilejson-loader-ctor|avalonia-remote|Mosaica.Style.Http|Mosaica.Style.Http|Mosaica.Style.Http.TileJsonLoader|instance|constructor|.ctor|-|Mosaica.Style.Http.TileJsonLoaderOptions
remote-tilejson-load|avalonia-remote|Mosaica.Style.Http|Mosaica.Style.Http|Mosaica.Style.Http.TileJsonLoader|instance|method|LoadAsync|System.Threading.Tasks.ValueTask<Mosaica.Style.Http.TileJsonDocument>|System.Uri,System.Threading.CancellationToken
remote-tilejson-dispose|avalonia-remote|Mosaica.Style.Http|Mosaica.Style.Http|Mosaica.Style.Http.TileJsonLoader|instance|method|DisposeAsync|System.Threading.Tasks.ValueTask|-
remote-style-binding-create|avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapStyleBinding|static|method|Create|Mosaica.Control.MapStyleBinding|Mosaica.Style.CompiledStyle,System.Collections.Generic.IReadOnlyList<Mosaica.Control.AttributionDeclarationInput>
remote-runtime-binding-ctor|avalonia-remote|Mosaica.Rendering|Mosaica.Rendering|Mosaica.Rendering.StyleRuntimeBinding|instance|constructor|.ctor|-|Mosaica.Style.StyleDocumentContext,Mosaica.Style.IStyleAssetResolver,System.Int32,System.Int32,Mosaica.Rendering.IRuntimeDiagnosticSink
remote-control-ctor|avalonia-remote|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia.MapControl|instance|constructor|.ctor|-|-
remote-control-adapter|avalonia-remote|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia.MapControl|instance|method|CreatePresentationAdapter|Mosaica.Control.IMapPresentationAdapter|-
remote-control-dispose|avalonia-remote|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia|Mosaica.UI.Avalonia.MapControl|instance|method|DisposeAsync|System.Threading.Tasks.ValueTask|-
remote-model-ctor|avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel|instance|constructor|.ctor|-|Mosaica.Control.IMapPresentationAdapter,Mosaica.Control.MapCamera,Mosaica.Control.MapViewport
remote-model-content|avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel|instance|method|SetContent|System.UInt64|Mosaica.Control.MapContent
remote-model-start|avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel|instance|method|StartAsync|System.Threading.Tasks.ValueTask|System.Threading.CancellationToken
remote-model-dispose|avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel|instance|method|DisposeAsync|System.Threading.Tasks.ValueTask|-
remote-content-ctor|avalonia-remote|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapContent|instance|constructor|.ctor|-|System.Collections.Generic.IReadOnlyList<Mosaica.Control.MapSourceBinding>,Mosaica.Control.MapStyleBinding,Mosaica.Rendering.StyleRuntimeBinding,System.Collections.Generic.IReadOnlyList<Mosaica.Control.MapAssetBinding>,Mosaica.Control.AttributionPolicy
headless-options-ctor|headless|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia.HeadlessRenderOptions|instance|constructor|.ctor|-|Mosaica.Hosting.Skia.HeadlessAttributionOutput,Mosaica.Hosting.Skia.HeadlessFrameReadiness,System.TimeSpan,Mosaica.Hosting.Skia.HeadlessAttributionTextOptions
headless-renderer-ctor|headless|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia.HeadlessMapRenderer|instance|constructor|.ctor|-|-
headless-render|headless|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia.HeadlessMapRenderer|instance|method|RenderAsync|System.Threading.Tasks.ValueTask<Mosaica.Hosting.Skia.HeadlessRenderResult>|Mosaica.Control.MapSnapshot,Mosaica.Hosting.Skia.HeadlessRenderOptions,System.Threading.CancellationToken
headless-renderer-dispose|headless|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia.HeadlessMapRenderer|instance|method|DisposeAsync|System.Threading.Tasks.ValueTask|-
headless-image-bytes|headless|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia.HeadlessRenderResult|instance|property-get|ImageBytes|System.ReadOnlyMemory<System.Byte>|-
headless-is-complete|headless|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia|Mosaica.Hosting.Skia.HeadlessRenderResult|instance|property-get|IsComplete|System.Boolean|-
overlay-marker-ctor|overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapMarker|instance|constructor|.ctor|-|System.String,Mosaica.Core.LngLat,Mosaica.Control.MapOverlayColor,System.Double,Mosaica.Control.MapMarkerAnchor,System.Boolean,System.Int32,System.Nullable<Mosaica.Control.MapOverlayColor>,System.Double
overlay-polyline-ctor|overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapPolyline|instance|constructor|.ctor|-|System.String,System.Collections.Generic.IReadOnlyList<Mosaica.Core.LngLat>,Mosaica.Control.MapOverlayColor,System.Double,System.Double,Mosaica.Control.MapOverlayLineJoin,Mosaica.Control.MapOverlayLineCap,System.Boolean,System.Int32
overlay-polygon-ctor|overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapPolygon|instance|constructor|.ctor|-|System.String,System.Collections.Generic.IReadOnlyList<Mosaica.Core.LngLat>,System.Collections.Generic.IReadOnlyList<System.Collections.Generic.IReadOnlyList<Mosaica.Core.LngLat>>,Mosaica.Control.MapOverlayColor,System.Double,System.Nullable<Mosaica.Control.MapOverlayColor>,System.Double,System.Double,Mosaica.Control.MapOverlayLineJoin,System.Boolean,System.Int32
overlay-replace|overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel|instance|method|ReplaceOverlays|System.UInt64|System.Collections.Generic.IReadOnlyList<Mosaica.Control.MapOverlay>
overlay-snapshot|overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapModel|instance|property-get|Snapshot|Mosaica.Control.MapSnapshot|-
overlay-hit-test|overlay|Mosaica.Control|Mosaica.Control|Mosaica.Control.MapSnapshot|instance|method|HitTest|Mosaica.Control.MapOverlay|Mosaica.Rendering.ScreenPoint,System.Double
```

## Verification and boundaries

利用アプリではpackage referenceだけを使い、Mosaica repositoryへの`ProjectReference`、internal型、reflection、
test-only seamを組成に含めません。まずbuild/testを実行し、desktopまたはheadless runで入力、attribution、
lifecycleを確認してください。API名を推測せず、registryとcanonical sampleを確認します。local RCの範囲を超える
platformや一般公開を主張しないでください。
