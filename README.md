# Mosaica

MapLibre Style Spec を理解できる、C# ファーストなネイティブ地図コンポーネント。

ベクタータイル（MVT）と Style JSON のエコシステムを活かしつつ、API は .NET 開発者にとって自然な形にすることを目指す。設計の全体像は EpoxySample リポジトリの `DESIGN.md` にある。

## はじめに

- [Getting started](GETTING_STARTED.md): package選択、Avalonia/local/remote、headless、overlay、ownershipとDispose順
- [AI guide](AI_GUIDE.md): exact 4つのcopy-ready prompt、公開API registry、生成結果checklist、EpoxySample migration対応
- [配布パッケージだけで動く Avalonia サンプル](samples/Mosaica.Sample.Avalonia/README.md): 公開 API で地図の切り替え・重ねるもの・クリックを試す
- [Canonical Avalonia source example / 既存 Demo](samples/Mosaica.Demo.Avalonia/README.md): 既存の組み立ての参考資料と、リポジトリ内で計測・診断するためのアプリ
- [Platform support matrix](PLATFORM_SUPPORT.md): runtime/compile evidenceと未確認surface

現在のpackageは`0.1.0-preview.1`の未公開のローカルpreview用packageです。公開候補は未選定です。NuGet.org公開済みでもgeneral releaseでも
ありません。旧Windows run `34858001857`はexact two-feed restore gateで失敗しましたが、修正後の
run `40876423253`（対象`7996b0f09c1e1ff608b513c60f12ac07532a1f4d`）でWindows package-onlyの既存検査は成功しました。
Windows限定のruntime previewの根拠であり、一般公開・性能合格・カメラ操作の実画素変化の証明ではありません。
先行Windows単独試験ではmacOS/Linuxは未実行でした。macOSのoverlay失敗・延期とLinuxの旧run `34833692960`の成功は別の履歴です。
その後run `40905448122`（対象`c5089013497e0488e2edb9e4051da3b8ffd22404`）でWindowsとLinuxの既存package-only検査が同一commitで成功しました。
初回公開対象はWindows＋Linuxで、macOSは対象外です。Linuxの証拠はUbuntu x64/Xvfbに限定し、全distro・Wayland・手動操作感を保証しません。
リリース監査の正本は [`CHANGELOG.md`](CHANGELOG.md) と
[`RELEASE_CHECKLIST.md`](RELEASE_CHECKLIST.md) です。P8-5c-1では候補を保留し、外部公開・署名・registry操作を
行いません。両OS成功後も、最終証拠commitと資料・metadataの一致、候補監査・固定・公開判断は未了のためcandidate-free holdを維持し、候補digestやpublish
optionはありません。候補archiveのSource LinkはHEADへcommit-addressedで検査されますが、公開承認とは別です。

地図data、Style JSON、PMTiles/tile、glyph、spriteは利用者所有です。Mosaicaは第三者resourceのlicenseを
保証しません。applicationはdata/style/asset providerの条件を確認し、必要なattributionを隠さず表示します。

> **canonical source example**: [既存 Demo の構成資料](samples/Mosaica.Demo.Avalonia/README.md) と [公開 API の実行例](samples/Mosaica.Sample.Avalonia/README.md) は別です。どちらも `IsPackable=false` / `IsPublishable=false` で、not packaged・not release-ready です。NuGet やバイナリの配布を意味しません。

## ターゲットフレームワーク

**`net10.0` を正式採用する。.NET 8 互換は要件外とする。**

`DESIGN.md` §6.1.1 は「全プロジェクト `net8.0`」としているが、本リポジトリはこれを採らない。`net10.0` 単体とすることで、.NET 10 の API と言語機能を `#if` による分岐なしに使える。その代償として **.NET 8 アプリからこのライブラリは参照できない**。これは意図した判断である。

将来 `Mosaica.UI.Wpf` を追加する際は、そのプロジェクトのみ `net10.0-windows` へ個別に上書きする。共通設定を持つ `Directory.Build.props` は `TargetFramework` を固定せず、各 csproj からの上書きを許す形にしてある。

SDK は `global.json` で **10.0.302 を下限とし、.NET 10 系の最新へ追随する**（`rollForward: latestFeature`）。10.0.4xx 以降が入っていればそちらが使われる。

一方で **.NET 11 以降へは繰り上がらない**（`latestMajor` ではない）。メジャーが上がると `net10.0` ターゲットの前提が変わるため、SDK のメジャー更新は `global.json` を明示的に書き換えて行う。

> `LangVersion=latest` は SDK の更新で意味が変わりうる。.NET 10 系の範囲でこれを許容する方針であり、ビルドの完全な再現性より最新版への追随を優先している。

> **注**: `DESIGN.md` は EpoxySample 側の設計文書であり、Mosaica の実装における絶対的な現行仕様ではない。Mosaica で下した決定は本リポジトリに記録する。

## 構成

```
Mosaica/
├── src/                          ライブラリ本体（配布対象、MVVM ライブラリ非依存）
│   └── Mosaica.Core/             投影・タイルグリッド・MVT デコード・フェッチ調停
├── samples/                      Avalonia デスクトップサンプル（配布対象外）
└── tests/
    └── Mosaica.Core.Tests/       投影往復・MVT フィクスチャ・タイル被覆・スタイル評価
```

`src/` 配下は **いかなる MVVM ライブラリにも依存しない**（Epoxy / CommunityToolkit.Mvvm / ReactiveUI / Prism 等）。バインディングに必要な `INotifyPropertyChanged` / `INotifyCollectionChanged` はいずれも BCL のインターフェースであり、外部ライブラリを要さない。利用者に特定の MVVM フレームワークを強いることは、ライブラリが決めてよい範囲を超える。

`fill-extrusion` は Skia backend では検証済みの 2D footprint fallback として描画する。3D mesh、pitch/perspective、root `light` による陰影は対応しない。

`samples/` はライブラリの配布対象ではない。Avalonia sample は、公開 API の組み立て方を確認できる canonical source example として案内するが、sample 自体は not packaged・not release-ready である。入力データ、Style、asset、帰属表示は利用者が用意・確認する。

### Canonical Avalonia source example

[`samples/Mosaica.Demo.Avalonia/README.md`](samples/Mosaica.Demo.Avalonia/README.md) に、利用者所有の Style JSON・PMTiles・必要な asset と、caller が確認した attribution manifest を使う public-only composition を記載している。
実行例は任意の入力を前提にし、特定の fixture、provider URL、digest、local absolute path を固定しない。

`MapControl.DisposeAsync()` は UI スレッド上で呼び出す公開ライフタイム境界であり、
呼び出し元が所有する source/style/resolver を破棄しない。

### 構成と今後の追加予定

コアからAvaloniaサンプルまでの次のプロジェクトは実装済みで、空のプレースホルダーではない。

| プロジェクト | 役割 | 追加時期 |
|---|---|---|
| `src/Mosaica.Style` | style.json のパース／コンパイル、Sprite 索引 | 実装済み |
| `src/Mosaica.Rendering` | 抽象描画面、タイルスケジューラ、ラベル／アイコン衝突判定 | 実装済み |
| `src/Mosaica.Rendering.Skia` | SkiaSharp 実装 | 実装済み |
| `src/Mosaica.UI.Avalonia` | Avalonia アダプタ | 実装済み |
| `samples/Mosaica.Demo.Avalonia` | 動作確認アプリ | 実装済み |
| `src/Mosaica.Control` | 公開 API（Map / Markers / Shapes / Bind） | 実装済み |
| `src/Mosaica.Hosting.Skia` | Windows上のin-process headless image | 実装済み（CLI/Kitty transportではない） |
| `src/Mosaica.UI.Wpf` | Windows architecture proof | proofのみ。public package/API/sampleはP10-1 |

ステップ番号は `DESIGN.md` §6.1 の着手順に対応する。

## タイル可視性診断

タイルが画面に出ない理由を報告する仕組み。既定は無効で、有効にすると
`MapControl.TileVisibilitySnapshot` が更新される。

```csharp
mapControl.IsTileVisibilityDiagnosticsEnabled = true;   // 既定 off
```

### 通知は描画中に届くことがある

**購読するアプリ側で対処が要る。** 一部の観測は `MapControl.Render` の内側で行われ、
そこから publish された変更通知は **UI スレッド上で同期的に**配送される。

ハンドラから直接コントロールを書き換えると、描画パスの最中に visual を無効化することになり、
Avalonia が例外を投げる。

```
InvalidOperationException: Visual was invalidated during the render pass
```

更新を次のディスパッチャターンへ逃がせばよい。

```csharp
map.PropertyChanged += (_, e) =>
{
    if (e.Property != MapControl.TileVisibilitySnapshotProperty)
    {
        return;
    }

    // ここで直接 UI を触らない。
    Dispatcher.UIThread.Post(UpdateDiagnosticText, DispatcherPriority.Background);
};
```

ハンドラは**短く保ち、その場で地図の API を呼び返さない**こと。描画中に届いた通知は
地図の内部状態を更新している最中に配送されるため、ハンドラを長く占有したり地図を
呼び返したりすると、待たせるか再入することになる。値を控えて `Post` で抜けるのが安全。

### 表示が止まったときの切り分け

タイマーで定期的に読み、**その回数を画面に出しておく**とよい。

```csharp
DispatcherTimer.Run(
    () => { _tick++; UpdateDiagnosticText(); return true; },
    TimeSpan.FromSeconds(1),
    DispatcherPriority.Background);
```

表示が止まったとき、この回数が増えているかどうかで所在が分かれる。

| 観測 | 読み方 |
|---|---|
| 回数は増えるが中身が同じ | 表示側は生きている。診断値が変化していないだけで、**状態が安定していれば正常** |
| 回数も止まっている | 表示側の停止を疑う（タイマーがコールバックの例外で止まった、UI スレッドが詰まった等） |

スナップショットは状態が変わったときにだけ publish される。中身が同じことは、それ自体では
異常を意味しない。

`DispatcherTimer.Run` はコールバックが例外を投げると停止する。診断表示のコールバックでは
**例外を捕まえ、失敗した事実を画面に残したうえで `true` を返す**こと。黙って握り潰すのでは
なく、止めないために捕まえて見せる。表示が黙って止まると、診断が止まったのか表示が
止まったのか区別できなくなる。

## ビルド

**必要な SDK: .NET SDK 10.0.302 以降の .NET 10 系**（`global.json` で指定）

```bash
dotnet --info
dotnet build
dotnet test
```

SDK が見つからない場合は `dotnet --info` でインストール済みの SDK を確認する。

## ライセンス

MIT
