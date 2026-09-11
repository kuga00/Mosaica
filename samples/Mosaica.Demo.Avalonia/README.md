# Mosaica Avalonia source example

このディレクトリは canonical source example です。公開 API の組み立て方を読み取り、利用者の
アプリへコピーできます。sample executable は not packaged であり、not release-ready です。
NuGet、バイナリ、地図データ、Style、glyph、sprite の配布を宣言するものではありません。

## 前提

- .NET 10 SDK（`net10.0`）
- caller が所有する Style JSON と PMTiles
- Style が参照する glyph/sprite などの必要な asset
- 入力 artifact の利用条件を確認して作成した attribution manifest

Style、PMTiles、asset、resolver の所有権は caller にあります。README は特定の fixture、provider
URL、digest、local absolute path を固定しません。

## public-only composition

次の例は、UI スレッド上で作成した `MapControl`、caller が用意した tile source・asset resolver・
Glyphs/Sprite の `MapAssetBinding` collection・Style JSON・帰属リンクを受け取り、公開 API だけで
地図を構成します。`sourceId` は Style の source identifier と一致させてください。active な text/icon
layer に必要な binding を caller が渡さない場合、`RequireResolved` が fail closed になります。

```csharp public-composition
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Mosaica.Control;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.UI.Avalonia;

public static class PublicComposition
{
    public static async Task RunAsync(
        MapControl control,
        IMvtTileSource source,
        IStyleAssetResolver assetResolver,
        IReadOnlyList<MapAssetBinding> assetBindings,
        byte[] styleJson,
        string sourceId,
        Uri attributionUri)
    {
        var context = StyleDocumentContext.Load(
            styleJson,
            new StyleBaseLocation("caller-style"));
        var runtime = new StyleRuntimeBinding(context, assetResolver);
        var attribution = new AttributionDeclarationInput(
            AttributionInputKind.Caller,
            0,
            AttributionDeclaration.Declared(new[]
            {
                new AttributionEntry(
                    "caller-declared",
                    "Caller-declared data and style",
                    new[]
                    {
                        new AttributionLink(
                            AttributionLinkKind.License,
                            "Caller license",
                            attributionUri),
                    }),
            }));
        var sourceBinding = MapSourceBinding.CreateCaller(
            source,
            context.Style,
            sourceId,
            "caller-data",
            AttributionResourceOriginKind.Caller,
            new[] { attribution });
        var styleBinding = MapStyleBinding.Create(
            context.Style,
            new[] { attribution });
        var content = new MapContent(
            new[] { sourceBinding },
            styleBinding,
            runtime,
            assetBindings,
            AttributionPolicy.RequireResolved);

        var adapter = control.CreatePresentationAdapter();
        var model = new MapModel(
            adapter,
            new MapCamera(new LngLat(0, 0), 2),
            new MapViewport(800, 600, 1));
        try
        {
            model.SetContent(content);
            model.ReplaceOverlays(new MapOverlay[]
            {
                new MapMarker(
                    "marker",
                    new LngLat(0, 0),
                    new MapOverlayColor(220, 50, 50, 255)),
                new MapPolyline(
                    "route",
                    new[] { new LngLat(-1, 0), new LngLat(1, 0) },
                    new MapOverlayColor(40, 90, 220, 255),
                    4),
                new MapPolygon(
                    "area",
                    new[]
                    {
                        new LngLat(-1, -1),
                        new LngLat(1, -1),
                        new LngLat(0, 1),
                    },
                    Array.Empty<IReadOnlyList<LngLat>>(),
                    new MapOverlayColor(40, 180, 100, 180)),
            });
            await model.StartAsync();
            _ = model.Snapshot.HitTest(new ScreenPoint(400, 300));
        }
        finally
        {
            await model.DisposeAsync();
            await control.DisposeAsync();
        }
    }
}
```

## attribution manifest

Manifest は caller が resource bucket と entry を明示して作成します。Data、Style、Glyphs、Sprite
などの各 bucket は、実際に使う artifact の identity と適用範囲を持ち、entry の credit と HTTPS
license/terms link はその bucket へ結び付けます。Style が text/icon を使う場合は、対応する
Glyphs/Sprite `MapAssetBinding` とその caller declaration も同じ composition に渡します。
`AttributionPolicy.RequireResolved` により、active resource の宣言または binding が欠けた場合は fail
closed になります。`MapControl` の既定 attribution presentation
を常設し、sample 側で二重表示を作りません。

OSM を使う場合だけ caller が `© OpenStreetMap contributors` と適用される copyright/license link
を宣言します。GSI と custom data はそれぞれの利用条件・credit・license link を宣言し、OSM credit
を自動追加しません。Style metadata に含まれる宣言も、caller の manifest と同じ resource bucket
へ確認して適用します。

## 起動例

入力ファイルの場所と source id は利用者の環境に合わせて置き換えてください。attribution manifest
は Style、PMTiles、必要な asset の利用条件を確認したものを指定します。

### PowerShell

```powershell
dotnet run --project samples/Mosaica.Demo.Avalonia -- --style <absolute-path-to-style.json> --pmtiles <absolute-path-to-map.pmtiles> --attribution-manifest <absolute-path-to-attribution.json> --source-id <style-source-id> --longitude <longitude> --latitude <latitude> --zoom <zoom>
```

### Bash

```bash
dotnet run --project samples/Mosaica.Demo.Avalonia -- --style <absolute-path-to-style.json> --pmtiles <absolute-path-to-map.pmtiles> --attribution-manifest <absolute-path-to-attribution.json> --source-id <style-source-id> --longitude <longitude> --latitude <latitude> --zoom <zoom>
```

## UI で確認できること

`MapControl` に任せた pan、pointer-anchor を保つ fractional zoom、overzoom、Marker/Polyline/Polygon
の表示、`MapSnapshot.HitTest` による判定、常設 attribution の link、runtime status/diagnostic を
確認できます。診断値の変更通知を UI へ反映するときは、描画中の再入を避けて次の dispatcher turn
へ送ります。

## ownership と終了

caller が source、Style JSON、PMTiles reader、必要 asset、resolver、attribution manifest を所有します。
`MapContent` と `StyleRuntimeBinding` はそれらを参照する構成です。作成した `MapModel` を先に
`DisposeAsync` し、続けて `MapControl.DisposeAsync` を UI スレッド上で呼び出してください。library は
caller-owned input resource を破棄しません。

## unsupported / not claimed

この source example は package release や general release を承認しません。WPF、mobile、Blazor、
Unity、Kitty 対応済みとも宣言しません。3D extrusion、sample binary、package、media、archive、
download artifact、release artifact の提供も範囲外です。
