# Mosaica

[![CI](https://github.com/kuga00/Mosaica/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/kuga00/Mosaica/actions/workflows/ci.yml) [![NuGet](https://img.shields.io/nuget/vpre/Mosaica.Avalonia.svg)](https://www.nuget.org/packages/Mosaica.Avalonia) [![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

[English](README.md)

Mosaica は、C# で書いた Avalonia 用のベクトル地図のコントロールです。
[MapLibre のスタイル](https://maplibre.org/maplibre-style-spec/)の JSON を読み、
HTTP のサーバーや手元の PMTiles ファイルのベクトルタイル（MVT）を SkiaSharp で描きます。

https://github.com/user-attachments/assets/cccb6d1e-b6c4-40a3-8f61-008ee411d941

地図: [OpenFreeMap](https://openfreemap.org/) の liberty スタイル。
OpenFreeMap © OpenMapTiles Data from OpenStreetMap
（[著作権](https://www.openstreetmap.org/copyright)）。

> **プレビュー版です。** `0.1.0-preview.1` は最初の公開プレビューです。1.0 までに API が変わることがあります。
>
> このページは開発中の内容で、公開済みのパッケージにない API を含むことがあります。`0.1.0-preview.1` を使う場合は、[その版の文書](https://github.com/kuga00/Mosaica/blob/v0.1.0-preview.1/README.ja.md)を読んでください。

## できること

- MapLibre のスタイルの URL かファイルから地図を出し、マウス・ホイール・タッチで動かす・拡大縮小する（慣性つき）。
- HTTP と、手元の PMTiles ファイルからベクトルタイルを読む。
- 塗り・線・文字とアイコンの層を描く。`fill-extrusion` の層は平らな形で描く。
- 地図の上にマーカー・線・面を重ね、地図とそれらのクリックを知らせる。
- 読み込みの状態と、何が読めなかったかを知らせる。
- スタイルとソースが示す帰属（出典）を表示する。

## インストール

.NET 10 と Avalonia 12 で使います。

```sh
dotnet add package Mosaica.Avalonia --prerelease
```

`Mosaica.Avalonia` を入れると、本体の `Mosaica` も入ります。

## 窓に地図を出す

アプリの窓にコントロールを足します。

```xml
<Window xmlns="https://github.com/avaloniaui"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:mosaica="using:Mosaica.UI.Avalonia">
  <mosaica:MapControl x:Name="Map" Zoom="14" />
</Window>
```

`x:Class` など窓にもともとある属性は残してください。新しいのは `xmlns:mosaica` の行と `MapControl` の要素だけです。

```csharp
using System;
using Mosaica.Core;

Map.Center = new LngLat(139.767, 35.681); // 経度, 緯度
Map.StyleUri = new Uri("https://tiles.openfreemap.org/styles/liberty");
```

窓を閉じるときは、UI スレッドで `await Map.DisposeAsync()` を呼んで地図を片付けます。

[はじめ方](GETTING_STARTED.ja.md)では、空の Avalonia アプリから地図を出すところまでと、
手元の PMTiles ファイル、マーカー、クリック、読み込みの状態、帰属の扱いを説明します。

## 地図のデータと帰属

Mosaica は地図のデータを含みません。スタイル・タイル・文字・アイコンは、使う人が用意するか、
選んだ提供元のものを使います。提供元ごとに利用条件があります。

- どの提供元の帰属も、見える所に出し続けてください。`MapControl` は、スタイルとソースが示す帰属を表示します。
  `AttributionDisplayMode` を `HostProvided` にした場合は、`MapControl.CurrentAttribution` を使って、アプリが代わりに表示してください。
- 公開する前に、各提供元の利用条件を読んでください。画面写真や動画での使用、大量の利用について決めている提供元もあります。

## 制限

- ソースは `url` または `tiles` のどちらか一方で指定します。TileJSON の URL には HTTPS を使います。
  スタイルに直接書く場合も TileJSON の中に書く場合も、`tiles` にはタイル URL を 1 つだけ指定します。
- ラスタ・raster-dem・GeoJSON・画像・動画のソースは、その層ごと飛ばします。Mosaica が読めるベクトルのソースもあるスタイルなら
  読み込めて、状態は `PartiallyLoaded`（`Source` の失敗）になります。読めるベクトルのソースが 1 つも残らなければ、読み込みは失敗します。
  OpenFreeMap の liberty には地形の陰影のラスタが 1 つあるので、`PartiallyLoaded` になります。
- Mosaica が対応していない描き方の指定（paint・layout）は、その層ごと飛ばす（`MapStyle.SkippedLayers` で分かる）場合と、
  指定だけ無視して既定の描き方にする場合があります。
- 地図は平らな Web メルカトルです。`fill-extrusion` は平らに描き、傾き・3D・地形・空・霧・地球儀の投影・切り替えの
  アニメーション（transition）には対応しません。スタイルのこれらの指定は無視します。
- 何も飛ばさずに読み込めた地図でも、同じスタイルを MapLibre で見たときと違って見えることがあります。
- Windows では、地図を手で操作して確かめました。Linux（Ubuntu）と macOS（Apple Silicon）では、自動の試験と、
  ウィンドウを開いて小さな地図を描く確認が通っています。Linux で手で操作したのは WSLg だけで、ふつうのデスクトップでは
  試していません。macOS では手で操作しての確認をしていません。Intel の Mac は確かめていません。
- macOS の `0.1.0-preview.1` では、Noto Sans JP・Noto Sans CJK JP・Yu Gothic のどれかが入っていないと、マーカーの文字を
  描けません。次の版からは、macOS に入っている Hiragino Sans と Helvetica も使います。

## サンプル

- [Mosaica.Sample.Avalonia](samples/Mosaica.Sample.Avalonia/README.md): 公開の API だけを使う小さなアプリ。
  OpenFreeMap の liberty か、指定したスタイルと PMTiles ファイルを開きます。

## そのほかの文書

- [はじめ方](GETTING_STARTED.ja.md)
- [変更履歴](CHANGELOG.md)（英語）
- [第三者の告知](THIRD-PARTY-NOTICES.md)（英語）
- [問題の知らせ方と、作る人向けの手順](CONTRIBUTING.ja.md)

## ライセンス

MIT です。[LICENSE](LICENSE) を見てください。Mosaica が使っている NuGet パッケージと、
実装しているベクトルタイルの仕様は、[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) にまとめています。
