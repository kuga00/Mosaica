# はじめ方

[English](GETTING_STARTED.md)

> このページは開発中の内容で、公開済みのパッケージにない API を含むことがあります。`0.1.0-preview.1` を使う場合は、[その版の文書](https://github.com/kuga00/Mosaica/blob/v0.1.0-preview.1/GETTING_STARTED.ja.md)を読んでください。

空の Avalonia アプリに地図を出し、手元のファイル、図形、クリック、読み込みの状態、帰属の扱いを足していきます。
ここで使うのは、`Mosaica.Avalonia` パッケージの公開の API だけです。

.NET 10 の SDK が要ります。

## 1. 地図を出す

Avalonia のアプリを作り、パッケージを入れます。

```sh
dotnet new install Avalonia.Templates@12.1.1
dotnet new avalonia.app -o MyMap
cd MyMap
dotnet add package Mosaica.Avalonia --prerelease
```

`MainWindow.axaml` に `MapControl` を置きます。

```xml
<Window xmlns="https://github.com/avaloniaui"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:mosaica="using:Mosaica.UI.Avalonia"
        x:Class="MyMap.MainWindow"
        Title="MyMap" Width="900" Height="600">
  <mosaica:MapControl x:Name="Map" Zoom="12" />
</Window>
```

`MainWindow.axaml.cs` で場所とスタイルを決め、窓を閉じるときに地図を片付けます。

```csharp
using System;
using Avalonia.Controls;
using Mosaica.Core;

namespace MyMap;

public partial class MainWindow : Window
{
    private bool _closingStarted;

    public MainWindow()
    {
        InitializeComponent();
        Map.Center = new LngLat(139.767, 35.681); // 経度, 緯度
        Map.StyleUri = new Uri("https://tiles.openfreemap.org/styles/liberty");
        Closing += OnClosing;
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        e.Cancel = true;             // 地図を片付け終わるまで窓を閉じない
        if (_closingStarted) return; // 2 回目の閉じる操作は 1 回目を待つ
        _closingStarted = true;
        try { await Map.DisposeAsync(); }
        catch (Exception exception) { Console.Error.WriteLine(exception); }
        finally
        {
            Closing -= OnClosing;
            Close();
        }
    }
}
```

`dotnet run` で動かします。ドラッグで動かし、ホイール・ダブルクリック・ピンチで拡大縮小します。

`MapControl` の作成・変更・破棄は UI スレッドで行ってください。`DisposeAsync` は読み込みと描画を止め、コントロールが開いたものを片付けます。
使う人が作って渡したもの（`HttpClient` など）は破棄しません。

## 2. 地図のデータを選ぶ

スタイルは、地図の見た目と、タイル・文字・アイコンの取得先を決めます。提供元ごとに利用条件があるので、
公開する前に読んでください。スタイルの URL は、提供元が公開しているものを使ってください。作った URL やキーでは動きません。提供元の帰属は、地図の上の見える所に出し続けてください（6 を参照）。

ソースは `url` または `tiles` のどちらか一方で指定します。TileJSON の URL には HTTPS を使います。
スタイルに直接書く場合も TileJSON の中に書く場合も、`tiles` にはタイル URL を 1 つだけ指定します。

### OpenFreeMap

[OpenFreeMap](https://openfreemap.org/) は、スタイルとタイルを無料で提供しています。スタイルの URL を指定するだけです。

```csharp
Map.StyleUri = new Uri("https://tiles.openfreemap.org/styles/liberty");
```

- 帰属: `OpenFreeMap © OpenMapTiles Data from OpenStreetMap`。
- [利用条件](https://openfreemap.org/tos/)を読んでください。利用条件が認める限られたオフライン用の取得を除き、タイルを自動で集めることは禁じられています。
- liberty には地形の陰影のラスタの層があり、Mosaica はこれを飛ばします（5 を参照）。

### Protomaps

[Protomaps](https://docs.protomaps.com/) は、全世界を 1 つの PMTiles ファイルにして公開しています。
[ダウンロードのページ](https://docs.protomaps.com/basemaps/downloads)から取るか、そこで説明している
`pmtiles extract` で必要な範囲だけを切り出します。ダウンロード先に直接つながず、ファイルは自分で置いてください。

スタイルは [maps.protomaps.com](https://maps.protomaps.com/) の「Get style JSON」で出る JSON をファイルに保存するか、
[@protomaps/basemaps](https://docs.protomaps.com/basemaps/maplibre) で作ります。そのうえで、次のどちらかにします。

- PMTiles ファイルをスタイルのファイルの隣に置き、ソースを `"url": "pmtiles://world.pmtiles"` と書いて、
  `StyleUri` にスタイルのファイルを指定する。
- スタイルはそのままにして、`MapResourceUri` で PMTiles の URL を手元のファイルに置き換える（3 を参照）。

文字とアイコンは、スタイルに書かれた URL から読みます。

- 帰属: `Protomaps © OpenStreetMap`。OpenStreetMap の帰属は必ず要ります。

### OpenStreetMap Japan

[OpenStreetMap Japan](https://tile.openstreetmap.jp/) は、日本向けに調整したスタイルとベクトルタイルを提供しています。
スタイルの URL を指定します。

```csharp
Map.StyleUri = new Uri("https://tile.openstreetmap.jp/styles/osm-bright/style.json");
```

- 帰属: `© OpenMapTiles © OpenStreetMap contributors`（スタイルが表示します）。
- サイトにはタイルのサーバーの利用条件が書かれておらず、ライセンスのページでは地図の画像（CC BY-SA 2.0）と
  データ（ODbL）で違うライセンスが書かれています。大量に使う前や、画像・動画を公開する前に、運営者に問い合わせてください。

### 国土地理院 最適化ベクトルタイル

国土地理院は、[最適化ベクトルタイル](https://github.com/gsi-cyberjapan/optimal_bvmap)を PMTiles ファイルとして
サーバーに置き、すぐ使えるスタイルと一緒に公開しています。Mosaica はこのファイルを HTTP の範囲指定で読みます。

```csharp
Map.StyleUri = new Uri("https://gsi-cyberjapan.github.io/optimal_bvmap/style/std.json");
```

タイルを手元から読むには、スタイルに書かれた PMTiles ファイルを保存し、`MapResourceUri` でその
`pmtiles://` の URL を手元の写しに置き換えます（3 を参照）。スタイル・文字・アイコンは引き続きネットから読みます。
ネットにまったくつながずに使うには、それらも手元に写し、スタイルの中の URL を書き換えてください。

- 帰属: スタイルは `国土地理院最適化ベクトルタイル(標準地図風スタイル)` と表示します。国土地理院が求める出典の書き方は
  `国土地理院最適化ベクトルタイル` などです。データを加工したときは、加工したことも書いてください。
- 国土地理院の[利用規約](https://www.gsi.go.jp/kikakuchousei/kikakuchousei40182.html)を読んでください。
  このデータは検証中とされていて、URL が変わることがあります。地理院の地図を画像や動画で使う場合、
  測量法に基づく申請が要ることがあります。公開する前に国土地理院に確かめてください。

## 3. 手元の PMTiles ファイルを使う

スタイルは `pmtiles://` の URL で PMTiles のアーカイブを指せます。代わりに手元のファイルを使うには、
スタイルを自分で読み込み、その URL をファイルに置き換えます。次の例は PMTiles のアーカイブが 1 つだけのスタイル向けで、
`pmtiles://` の key をすべて同じファイルに向けます。`StyleUri` を設定する代わりに、窓の `Opened` イベントの処理など、
async のメソッドの中で実行します。

```csharp
using Mosaica.Hosting.Skia;

var archive = new Uri(@"C:\maps\japan.pmtiles");
var options = new MapStyleLoadOptions
{
    MapResourceUri = key => key.StartsWith("pmtiles://", StringComparison.OrdinalIgnoreCase)
        ? archive
        : null,
};
var style = await MapStyle.LoadAsync(new Uri(@"C:\maps\style.json"), options);
Map.SetMapStyle(style);
```

PMTiles のソースのとき、`MapResourceUri` に渡る key は、`pmtiles://` のあとに、スタイルの場所を基準に解決した
アーカイブの絶対 URL が続いたものです。末尾の `/{z}/{x}/{y}` は含みません。たとえば
`pmtiles://https://example.org/japan.pmtiles` です。代わりに読む `http`・`https`・`file` の URI を返すか、
元のままにするなら `null` を返します。スタイルが複数のアーカイブを使うときは、key 全体を比べて、それぞれに別のファイルを返してください。

スタイルの PMTiles の URL が `pmtiles://japan.pmtiles` のような相対の形で、ファイルがスタイルのファイルの隣にあるなら、
置き換えは要りません。`StyleUri` にスタイルのファイルを指定するだけです。

`MapStyle.LoadAsync` は `http`・`https`・`file` の URI からスタイルを読みます。`MapStyle.Parse` は、
手元にあるスタイルの JSON をそのまま受け取ります。どちらも、読めないスタイルには `MapStyleLoadException` を投げます。
そのときは、エラーを利用者に見せてください。

## 4. マーカー・線・面を足し、クリックを受ける

図形は、コントロールの `MapModel` である `Map.Map` に足します。`using` の行は `MainWindow.axaml.cs` の先頭に、
ほかはコンストラクターの `InitializeComponent()` のあとに書きます。5 章のコードも同じ場所に書きます。

```csharp
using System.Linq;
using Mosaica.Control;

var station = new LngLat(139.767, 35.681);
var model = Map.Map;

model.AddOverlay(new MapMarker("station", station,
    new MapOverlayColor(212, 50, 43, 255), diameter: 20,
    strokeColor: new MapOverlayColor(255, 255, 255, 255), strokeWidth: 2));

model.AddOverlay(new MapPolyline("route",
    [station, new LngLat(139.745, 35.659)],
    new MapOverlayColor(30, 90, 200, 255), width: 4));

model.AddOverlay(new MapPolygon("area",
    [new LngLat(139.76, 35.68), new LngLat(139.77, 35.68), new LngLat(139.77, 35.69)],
    [], new MapOverlayColor(30, 160, 90, 255), fillOpacity: 0.3));

model.Clicked += (_, e) =>
{
    var ids = string.Join(", ", e.Overlays.Select(o => o.Id));
    Title = $"{e.Location.Longitude:F5}, {e.Location.Latitude:F5} {ids}";
};
```

`Clicked` は、クリックした位置と、その下にある図形を上のものから順に渡します。
`MapControl` では、`Clicked`・`LoadStateChanged`・`CameraChanged` は UI スレッドで呼ばれるので、
処理の中で画面の部品をそのまま変えられます。
図形は `RemoveOverlay(id)` で消し、`ReplaceOverlays` でまとめて入れ替えます。

## 5. 読み込みの状態を見る

```csharp
model.LoadStateChanged += (_, e) =>
{
    var failures = string.Join(" / ", e.Failures.Select(f =>
        f.SourceId is { } id ? $"{f.Kind} ({id}): {f.Reason}" : $"{f.Kind}: {f.Reason}"));
    Title = $"{e.State} {failures}";
    // Problem は 0.1.0-preview.1 では使えません。
    if (e.Failures.Any(f => f.Problem == MapLoadProblem.AccessDenied))
        Title += " アプリの設定画面を開いて認証情報を更新してください。";
};
```

状態は `Loading`・`Loaded`・`PartiallyLoaded`・`Failed` のどれかです。`PartiallyLoaded` は、地図は出ているが
欠けているものがある、という意味です。失敗ごとに、何の種類の資源だったかと、分かればどのソース（`SourceId`）かが入っています。処理の分岐には `Problem`、英語の説明には `Reason` を使えます。
層が定義されていないソースを参照していて、ほかの内容を読み込めた場合は、`PartiallyLoaded` と
`Problem == MapLoadProblem.UndefinedSource` が通知されます。
すべての層が未定義のソースを参照し、ソースも背景もないスタイルは、同じ理由で `Failed` になります。
`0.1.0-preview.1` では、`Problem` とこの未定義ソースの通知は利用できません。

Mosaica は、ラスタ・raster-dem・GeoJSON・画像・動画のソースを描きません。それらと一緒に Mosaica が読めるベクトルの
ソースもあるスタイルは、未対応のソースとそれを使う層を除いて読み込み、`PartiallyLoaded`（`Source` の失敗）を知らせます。
未対応のソースを含み、読めるベクトルのソースが 1 つも残らないスタイルは、読み込みに失敗します。
ソースが無く背景だけのスタイルは読み込めます。何を飛ばしたかと理由は
`MapStyle.SkippedSources` と `MapStyle.SkippedLayers` で分かります。`StyleUri` で読み込んだ場合は、UI スレッドで
`map.AppliedMapStyle?.SkippedLayers` または `map.AppliedMapStyle?.SkippedSources` を読みます。
`AppliedMapStyle` は最後に適用したスタイルを保持し、層とソースの名前をスタイルに書かれたまま返します。
`AppliedMapStyle` は `0.1.0-preview.1` では利用できません。

Mosaica が対応していない描き方の指定
（paint・layout）は、その層ごと飛ばして `SkippedLayers` に入る場合と、指定だけ無視して既定の描き方にする場合があります。
どちらも読み込みの状態は変えません。地図に何も出ない場合は、層の `source-layer` 名も確かめてください。

`CameraChanged` は、動かしたり拡大縮小したりした前と後の、中心とズームを知らせます。

## 6. 帰属を表示する

`MapControl` は、既定ではスタイルとソースが示す帰属を地図の右下に表示します。隠さないでください。

アプリの別の場所に帰属を出したいときは、`AttributionDisplayMode="HostProvided"` にして、
`MapControl.CurrentAttribution` の文とリンクをアプリで表示してください。そのときは、見える所に出し続ける責任はアプリにあります。

ソースの帰属に自分の出典を書き足すには、スタイルを読み込むときに `MapStyleLoadOptions.CustomAttribution` を渡します。

## 7. 次に読むもの

- [Mosaica.Sample.Avalonia](samples/Mosaica.Sample.Avalonia/README.md) は、ここまでの部品を組み合わせ、
  コマンドの引数で好きなスタイルを開くアプリです。そのスタイルの PMTiles を手元のファイルに置き換えることもできます。
- 各メンバーの説明は、パッケージに入っている XML の文書にあります。
