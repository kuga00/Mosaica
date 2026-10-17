# タイル画像保持の限定実験結果

2026-10-17。製品への組み込みではなく、方式の成立範囲を確認した試験成果。
対象: `tests/Mosaica.Rendering.Skia.Tests/TilePanReuseTests.cs`。

## 成立した範囲

- 実Skia rendererとprepared tileを使用。固定zoom 2、DPI 1、north-up、整数pan。
- 不透明単一fillの左右・上下・斜めで、不足タイルのみ生成し、復帰時は同一画像を再利用。
- 単一layerの既定輪郭・半透明の限定入力も直接描画と一致。
- 赤・青の半透明2layerは、輪郭透明・中間画像と出力の形式一致で左右・上下・斜めが全画素一致。
- 上下の素材数は4→4→6→6、斜めは8→8→14→14。各素材の生成1回と画像参照同一性を検査。
- 上下・斜めの最新試験は2/2成功。review #5636で限定成果承認可、P1/P2なし。reviewerは読み取り確認のみ。

## 不成立を保持した実験

完全一致しない実験を成功へ書き換えず、そのまま残している。
したがって、このファイル全体を通常の回帰試験として全件成功すると扱わない。

- 最小2矩形のレイヤー別画像: 中間RGBA8888、出力BGRA8888の今回環境では256画素、最大1階調の差。
  同じBGRA形式では差0。review #5630。
- 元タイルのレイヤー別画像: 形式不一致では各画面26,621画素、形式一致で3画素の差。最大1階調。
- タイル丸ごと2layerを平坦化: 形式不一致では各3画素、形式一致では各1,721画素の差。
  形式統一が全方式の一般解とは言えない。review #5632。
- 残3画素は矩形右下角の内側。輪郭のみ透明化すると3状態すべて差0。review #5634。
  輪郭処理内部の原因や一般strokeの解決は未確定。輪郭廃止を製品仕様にする判断ではない。

## 再実行

`global.json`はSDK 10.0.302。Windowsではuser-local hostを使用する。

```powershell
& 'C:\Users\alex\.dotnet\dotnet.exe' test tests/Mosaica.Rendering.Skia.Tests/Mosaica.Rendering.Skia.Tests.csproj -c Release --no-restore --filter 'FullyQualifiedName~TileLayerImagesWithoutOutlineMatchDocumentOrderedDirectRendering|FullyQualifiedName~OutlineFreeLayerImagesRemainEquivalentDuringVerticalAndDiagonalPan'
```

上記は今回区切った輪郭なし2layerの成功範囲（左右1件、上下・斜め2件）のみ。
不成立ケースを含むファイル全体の結果やsolution全体の成功へ拡張しない。

## 未確認と次の工程

製品コード、公開API、通常MapControlは変更していない。文字、自由zoom、DPI変更、
任意style、実機性能、一般的な境界/輪郭処理は保証しない。

次は、試験fixtureで成立した保持・不足分追加を共通ライブラリへどう切り出すか、
最小の製品工程を計画する。通常アプリへの一括組み込みや全プラットフォーム展開は行わない。
アプリへタイル管理を押し出さず、まず固定条件で共通Skia側の保持単位・所有権を決める。
計画reviewと利用者承認の前に製品実装へ進まない。
