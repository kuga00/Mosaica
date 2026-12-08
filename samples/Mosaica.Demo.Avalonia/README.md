# Mosaica Avalonia source example

> この Demo は既存の開発・診断用です。以下の内部組み立て手順は、配布パッケージから使える公開 API の例ではありません。

このディレクトリは canonical source example です。公開 API の組み立て方を読み取り、利用者の
アプリへコピーできます。sample executable は not packaged であり、not release-ready です。
NuGet、バイナリ、地図データ、Style、glyph、sprite の配布を宣言するものではありません。

目的別の導入は[Getting started](../../GETTING_STARTED.md)、AIへ依頼する場合は
[AI guide](../../AI_GUIDE.md)、確認済み範囲は[platform support matrix](../../PLATFORM_SUPPORT.md)へ戻ってください。

## 前提

- .NET 10 SDK（`net10.0`）
- caller が所有する Style JSON と PMTiles
- Style が参照する glyph/sprite などの必要な asset
- caller が利用条件を確認して準備した attribution declarations

Style、PMTiles、asset、resolver の所有権は caller にあります。README は特定の fixture、provider
URL、digest、local absolute path を固定しません。

## public-only composition

既存の `--style-entry` で開く窓では、`MapControl.Map` から同じ `MapModel` を取得でき、スタイル
読み込み前からマーカー・線・面を登録できます。クリックすると窓の題名に上から順の id が出ます。
地図と互換な合成描画を確認できないとき（初回未描画、一部の操作プレビュー、非合成の描画経路など）は、
`HitTest` は空を返し、`Clicked` は出ません。装飾の文字にはインストール済みの対応フォントが必要です。

次の例は、UI スレッド上で作成した `MapControl`、caller が用意した PMTiles tile source・asset resolver・
準備済み `MapAssetBinding` collection・準備済み `AttributionDeclarationInput` collection・Style JSON・
StyleBaseLocation value・styleSourceId・initial MapCamera/MapViewport・CancellationTokenを受け取り、公開 API だけで
地図を構成します。`styleSourceId` は Style の source identifier と一致させてください。active な text/icon
layer に必要な asset bindingの欠落またはresource identity不一致は、`MapContent` constructorの構造検証で
`ArgumentException`として先に拒否されます。source/style/asset bindingが構造的に揃っていても、attribution
declaration/contributionがmissing/unknown/mismatch等でResolvedにならない場合は、`AttributionPolicy.RequireResolved`
により`model.SetContent(content)`でfail closed（`InvalidOperationException`）になります。
prepared `MapOverlay` collectionとhit-test `ScreenPoint`/toleranceは、attributionとは無関係な独立caller inputです。
`source`はcallerがarchive idとCancellationTokenを指定して開いたPMTiles sourceです。
Style JSONのcompile経路は`StyleDocumentContext.Load`の一度だけとし、以後は同じ`context.Style`を
PMTiles source binding、style binding、その他のstyle入力へ渡します。source bindingは
`PmTilesMapSourceBinding.Create`だけを使います。

```csharp public-composition
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mosaica.Control;
using Mosaica.Control.PmTiles;
using Mosaica.Core;
using Mosaica.PmTiles;
using Mosaica.Rendering;
using Mosaica.Style;
using Mosaica.UI.Avalonia;

public static class PublicComposition
{
    public static async Task RunAsync(
        MapControl control,
        PmTilesTileSource source,
        IStyleAssetResolver assetResolver,
        IReadOnlyList<MapAssetBinding> assetBindings,
        IReadOnlyList<MapOverlay> overlays,
        byte[] styleJson,
        string styleSourceId,
        string styleBaseLocationValue,
        MapCamera initialCamera,
        MapViewport initialViewport,
        IReadOnlyList<AttributionDeclarationInput> attributionInputs,
        CancellationToken cancellationToken,
        ScreenPoint hitTestPoint,
        double hitTestTolerance)
    {
        var context = StyleDocumentContext.Load(
            styleJson,
            new StyleBaseLocation(styleBaseLocationValue));
        var runtime = new StyleRuntimeBinding(context, assetResolver);
        var sourceBinding = PmTilesMapSourceBinding.Create(
            source,
            context.Style,
            styleSourceId,
            attributionInputs);
        var styleBinding = MapStyleBinding.Create(
            context.Style,
            attributionInputs);
        var content = new MapContent(
            new[] { sourceBinding },
            styleBinding,
            runtime,
            assetBindings,
            AttributionPolicy.RequireResolved);

        var adapter = control.CreatePresentationAdapter();
        var model = new MapModel(
            adapter,
            initialCamera,
            initialViewport);
        try
        {
            model.SetContent(content);
            model.ReplaceOverlays(overlays);
            await model.StartAsync(cancellationToken);
            _ = model.Snapshot.HitTest(hitTestPoint, hitTestTolerance);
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
必要な bindingの構造とresource identityは`MapContent` constructorで先に検証され、欠落または不一致なら
`ArgumentException`になります。構造的bindingが存在するactive resourceでも、attribution declaration/contributionが
missing/unknown/mismatch等でResolvedにならない場合は、`AttributionPolicy.RequireResolved`が
`MapModel.SetContent`を拒否します。`MapControl` の既定 attribution presentation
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

### 短時間 raw capture（開発・個人確認専用）

通常起動ではcapture用collectorも出力fileも作成しません。明示的に有効にする場合だけ、ローカルの新しい絶対pathを
`--r0-raw <absolute-output-path>`として追加します。既存fileは上書きされず起動エラーになります。出力は有界なversion 1 JSONLで、
reader drain、footer書き込み、flush、closeが全て正常に完了したrunだけを最終pathへ衝突なしでpublishします。失敗やtimeout時は回収用の
`.incomplete` staging fileが残る場合がありますが、最終成果物として扱わないでください。終了時に`RawCapturePending: publish`と表示された場合は
publish開始が終了待機より先行しており、その処理が後から完了する可能性があります。出力先はrepositoryの外にし、capture fileをcommit・共有・自動送信しないでください。

この内部eventは地図上の描画完了時刻を表しません。とくに`AdapterAccepted`を画面可視時刻として解釈しないでください。
raw captureは短い実操作の記録だけを行い、区間集計や原因判定は行いません。cold/warm cache、source、操作回数、実行環境は
出力とは別のrun noteに記録してください。

## UI で確認できること

`MapControl` に任せた pan、pointer-anchor を保つ fractional zoom、overzoom、Marker/Polyline/Polygon
の表示、`MapSnapshot.HitTest` による判定、常設 attribution の link、runtime status/diagnostic を
確認できます。診断値の変更通知を UI へ反映するときは、描画中の再入を避けて次の dispatcher turn
へ送ります。

通常はサンプル専用の赤いマーカー・青い線・緑の面を表示しません。これらのoverlayとhit-testの例を
表示する場合だけ、起動引数の末尾に`--show-overlays`を追加してください。地図データ由来の図形や
Styleのlayerには影響しません。

文字・アイコンを除いた地図本体だけを確認するときは、起動引数の末尾に
`--no-symbols`を追加できます。元のStyleと出典マニフェストを検証した後、
サンプル内でsymbolレイヤーだけを一時的に除外します。入力ファイルは変更せず、
背景・fill・lineおよび常設の出典表示は維持します。通常起動では元のStyleを表示します。

## Local PMTiles verification cache

After a successful full SHA256 verification, the sample stores a small, versioned
cache at `%LOCALAPPDATA%\Mosaica\Demo\pmtiles-digests.json` (the local application
data directory on other systems). It contains the **full local file path**, byte
length, UTC creation and modification timestamps, and verified SHA256. Do not
commit or share this file with logs or test results. It holds at most 16 entries
and 64 KiB. Deleting it is safe; the next launch verifies the whole archive again.

Add `--verify-pmtiles-full` to bypass cached verification. Normal launches reuse
verification only when all recorded metadata and the manifest digest match.
Metadata matching can miss changes (for example, restored timestamps or a modified
cache); it is not cryptographic proof of the current file contents. Always use
`--verify-pmtiles-full` when strict re-verification is required. Missing, invalid,
or unwritable cache files do not prevent full verification and startup. The startup
message reports whether verification was reused or completed in full, without paths.

## ownership と終了

caller が source、Style JSON、PMTiles reader、必要 asset、resolver、attribution manifest を所有します。
`MapContent` と `StyleRuntimeBinding` はそれらを参照する構成です。作成した `MapModel` を先に
`DisposeAsync` し、続けて `MapControl.DisposeAsync` を UI スレッド上で呼び出してください。library は
caller-owned input resource を破棄しません。local PMTilesをこのcompositionへ渡した場合は、その後に
`PmTilesTileSource.DisposeAsync()`、最後に`FileRandomAccessReader.Dispose()`を呼びます。sourceがreaderを
所有すると仮定しません。

## unsupported / not claimed

この source example は package release や general release を承認しません。WPF、mobile、Blazor、
Unity、Kitty 対応済みとも宣言しません。3D extrusion、sample binary、package、media、archive、
download artifact、release artifact の提供も範囲外です。
