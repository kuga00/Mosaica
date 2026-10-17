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

## 生成1単位の共通Skia内部への抽出

利用者承認後、`SkiaTileLayerRaster.Create` を内部同期部品として追加。
renderer/prepared/placement/document layer indexと明示形式を受け、1枚の透明画像を返す。
zoom2/tileZ2/DPI1、north-up、512pxに限定。preparedは呼出中だけ借り、返す画像は呼出元所有。
frame/wrapper/native surfaceは成功・描画失敗とも関数内で解放し、形式fallbackはしない。

左右・上下・斜めの既存成功3件と、描画失敗時の解放・prepared再利用・対応外倍率/DPI拒否を
確認する新規1件が4/4成功。初回は透明背景のRGB込み期待を誤り、背景alpha0の検査へ修正。
review #5640で今回scope限定承認可、P1/P2なし。reviewerは読み取り確認のみ。
直接描画対照と既存不成立判定は維持。形式一致layer別ケースは部品経由へ変わるが、
既存不成立ケースは抽出後に再実行していない。全suite成功とは扱わない。

## 画像保持ownerの共通Skia内部への抽出

`SkiaTileLayerImages` を内部の短命・単一スレッドownerとして追加。
prepared参照同一性・unwrappedを含むplacement・document layer indexをキーにし、
成功した画像だけを保持する。camera変化はキーにせず、同入力なら同じ画像を借用で返す。
画像はownerが解放し、preparedは解放しない。形式・rendererはowner内で固定。

既存4件と新しい所有試験の計5/5成功。失敗未登録と再試行、hit時追加生成なし、
同TileIdの別prepared/別layer/別unwrappedの非混同、画像Handle解放、二重Dispose、
Dispose後取得拒否、preparedのowner終了後の実描画再利用を確認。
review #5644で今回scope限定承認可、P1/P2なし。reviewerは読み取り確認のみ。
通常画面には未接続。退役・eviction・長期利用の予算管理は未実装。

## 保持画像の位置・順序提示の共通Skia内部への抽出

`SkiaTileLayerPresentation.Draw` を内部同期関数として追加。呼出元が渡す項目順で
地理的原点を投影し、ownerから取得した画像を描く。canvas/owner/preparedは借用し、
clear・clip/transform変更・資源所有を行わない。zoom2/DPI1/north-up/padding0、
Skia float変換後の整数原点に限定。canvas形式一致・identity・clipは呼出契約。

既存5件と順序反転/借用canvas継続利用/対応外拒否の新規1件で6/6成功。
初回新規試験のplacementをwrap+1と誤記して白画素となり、入力のみcanonical0へ訂正。
review #5648で今回scope限定承認可、P1/P2なし。reviewerは読み取り確認のみ。
必要tileの選択と項目列の構築はまだfixture。通常地図接続や実機性能の成果ではない。

## 必要タイル・項目順選択の共通Skia内部への抽出

`SkiaTileLayerSelection.Select` を内部同期関数として追加。準備済みタイル辞書を借り、
既存coverage計算から指定layer外・placement内の項目列を返す。生成・描画・所有はしない。
固定条件のみ対応し、入力のsource混在/key不一致/退役、必要prepared不足、指定drawableなしは拒否。
画面外の入力も構造・寿命は検証するが選択しない。一般style世代混在や空layer一般は未対応。

既存6件と明示した期待項目列・画面外非選択・入力拒否・prepared非所有の新規1件で7/7成功。
review #5652で今回scope限定承認可、P1/P2なし。reviewerは読み取り確認のみ。
fixture側のprepare前倒しは画像生成回数とは別。直接描画対照は従来経路を維持する。

## 一部readyと後着素材の追加

`SelectAvailable` を追加し、提示可能項目と不足placementを分離した。
完全ready専用Selectの不足拒否は維持。ready辞書に存在しない必要tileだけを不足とし、
構造不正・退役・source混在・ready tileの指定drawable欠損は引き続き拒否する。

Aのみ→A/B→再提示の同期試験で、画像生成数2→4→4、A画像Same、不足B→空、
項目順と各状態の独立直接描画との全画素一致を確認。各状態を新しい出力へ一度ずつ描くため
半透明の重複加算を避けている。既存7件と合わせ8/8成功、review #5656で限定承認可・P1/P2なし。
reviewerは読み取り確認のみ。通信・非同期arrival/publish・通常画面空白対策の証明ではない。

## 移動先の後着素材追加と反転復帰

製品部品を変更せず、新規試験1件を追加。必要集合A/B→B/C→B/C→A/Bに対して
ready状態をA/B→A/B→A/B/C→A/B/Cと進めた。
不足列は空→C→空→空、画像生成数4→4→6→6、画面外を含む全保持画像Sameを確認。
移動後Bと復帰後A、C到着前後の同一world地点を独立座標で確認し、各状態の明示subsetを
直接描いた対照と全画素一致。既存8件と合わせ9/9成功、review #5660で限定承認可・P1/P2なし。
reviewerは読み取り確認のみ。非同期publish、通常画面の空白解消、実機性能は未確認。

## 同倍率の整数zoomでの画像生成

SkiaTileLayerRasterの倍率検査をtileZと同じcamera zoomへ広げた。DPI1と512px、
色型・所有・失敗時解放は維持。z14のtile(8192,8192)で独立式の中心を使う直接描画と
全262144画素一致し、内部2点の固定色と背景、寸法/形式も確認した。
既存z2の9件と合わせ10/10成功。review #5666で限定承認可、P1/P2なし。
reviewerは読み取り確認のみ。owner/presentation/selectionはまだz2限定。

## 倍率14での保持・整数pan・復帰

ownerの生成倍率をtileZへ合わせ、presentationで有限整数0..30と全item倍率一致を事前検査。
z14隣接2tile・輪郭透明2fillで初期→64px pan→復帰の全画素一致、画像4→4→4/Sameを確認。
後続item倍率不一致とcamera14.5は生成・描画前に拒否し、出力全画素不変を確認。
既存10件と合わせ11/11成功、review #5670で限定承認可・P1/P2なし。reviewerは読み取り確認のみ。
selectionはz2限定のまま。全倍率/連続zoom/DPI/通常接続/実機性能を認定しない。

## lease経由の同期画像生成

SkiaTileLayerRasterへ内部lease版overloadを追加。AcquireDrawPinのusing内で既存raw生成を呼ぶ。
成功・実draw例外のどちらでもpinを解放し、leaseは所有・破棄・保持しない。
模擬leaseと実draw hookでpin有効期間、例外同一性、frame/surface解放、再試行、
disposed leaseのsurface作成前拒否を確認。既存11件と合わせ12/12成功。
review #5674で限定承認可、P1/P2なし。reviewerは読み取り確認のみ。
coordinator退役競合やthread移送を証明したものではない。

## lease経由の画像保持owner取得

ownerへlease版GetOrCreateを追加。hit/missとも同期pinの範囲でraw取得へ委譲し、
lease/pinは保持しない。同prepared別leaseのSame、別prepared同tileの非混同、
失敗未登録と再試行、disposed lease cached-hit拒否、他有効leaseでの再利用、
owner終了時画像解放とlease非所有を確認。既存12件と合わせ13/13成功。
review #5678で限定承認可・P1/P2なし。reviewerは読み取り確認のみ。
模擬leaseによる同期境界の成果であり、coordinator退役競合や通常接続は未確認。

## lease付き項目の同期提示

lease・placement・document layer indexのみを持つ内部項目とpresentation overloadを追加。
viewport/全項目倍率の事前検査・原点投影をraw経路と共有し、ownerのlease取得を経て描画する。
同prepared別leaseの2回提示で画像生成2→2/Same、独立した直接DrawTileLayerSliceとの
全4096画素一致・固定色・背景、hit/missのpin取得解放、canvas状態と追加描画、
lease非所有、先頭disposed leaseの生成/描画前拒否を確認。新規1件と従前13件で14/14成功。
限定対象projectの依存build成功、git diff --check成功。通常frame接続・実機性能・
非同期publish・退役競合・後続例外のrollbackは今回の認定対象外。
review #5684で限定範囲承認可、P1/P2なし。reviewerは読み取り確認のみ。64f111eでcommit・push済み。

## lease入力の必要項目選択

内部Select/SelectAvailableのlease辞書overloadを追加。全入力leaseを同期pinして
既存raw選択へ委譲し、返却項目を元leaseへ写す。lease.Key/pin.Raw.Key全体を検査し、
finallyで逆順にpinを解放。raw/pinは返さずleaseは借用する。
A→A/Bの2layer入力で順序・不足B→空・lease Same、直接slice対照の全画素一致と固定色、
画像生成2→4とA画像Sameを確認。画面外の後続disposed、同tile別source key不整合、
drawable欠損、strict不足、辞書key不一致の例外でもpin逆順解放・lease非所有を確認した。
新規2件と従前14件で16/16成功、対象project依存build・diff-check成功。
review #5688で限定範囲承認可、P1/P2なし。reviewerは読み取り確認のみ。64f111eでcommit・push済み。
模擬leaseの同期境界のみ。通常画面接続・性能・非同期退役競合は未確認。

## 選択処理の同倍率整数zoom対応

SelectCoreのzoom2固定を有限整数0..30へ広げ、camera zoomと全辞書tileZの一致を要求。
coverageのmin/maxをその整数zoomへそろえた。raw/lease共通の選択処理だけを変更した。
z14の隣接2tile・半透明2layerで初期→64px pan→復帰を確認し、明示項目順・不足なし・
lease Same、独立中心world式と明示A/B直接slice対照の全画素一致・固定地物色/背景、
画像生成4→4→4/全画像Sameを確認。raw選択も同じ明示列に一致。
14.5/DPI2/範囲外zoom/後続異tileZの拒否と例外後pin全解放を確認した。
初回試験では追加したNaN入力がCameraState構築で拒否され、選択検査へ到達しなかった。
到達しない追加ケースを除き、新規1件と従前16件で17/17成功。依存build・diff-check成功。
review #5692で限定範囲承認可、P1/P2なし。reviewerは読み取り確認のみ。
通常画面・全倍率pixel同値・実性能・非同期退役競合は認定しない。2709450でcommit・push済み。

## 実コーディネーターleaseの保持提示

製品コードを変えず、実TileLoadCoordinator・固定decoder・通信なしsourceでz14の
1tile/半透明2layerをreadyにし、Ready outcomeと別々のlease取得を確認した。
ready待機は10秒timeout付き。ownerはawait後に生成し以後同期scopeで処理/終了する。
lease選択→提示を2回実行し、明示項目/元lease/不足なし、独立Prepareの直接slice対照と
全4096画素一致、固定地物色と背景、生成2→2/画像Sameを確認。
最初のleaseをcallerがdisposeした後も2つ目で提示でき、owner終了後も2つ目の実leaseで
直接slice描画が一致。新規1件と従前17件で18/18成功、依存build・diff-check成功。
正常readyの同期借用のみで、通常Hosting/UI・実機性能・非同期退役競合は認定しない。
review #5696で限定範囲承認可、P1/P2なし。reviewerは読み取り確認のみ。
未commit、コミット確認待ち。

## 保持画像ownerの容量上限

ownerへ内部予算（既定64MiB）と保持画素bytes台帳を追加。固定512×512×4の1MiB単位で
hitを先に再利用し、miss時残量不足ならsurface生成前に拒否する。成功登録後のみ加算、
生成失敗は未計上、Disposeで0。自動evictionは追加していない。
BGRA/RGBAの2枚予算で第3画像拒否、surface数/成功数/bytes不増、既存画像Same/画素不変、
拒否前後の提示全画素一致、lease拒否pin解放・非所有、0/負/端数予算、実draw失敗後の
同予算再試行とDispose時解放を確認。新規3caseと従前18件で21/21成功、依存build成功。
初回はRGBAにBGRAの合成固定色を要求して1階調差で失敗した。今回の契約に合わせ
同形式の容量拒否前後の全画素比較へ修正した。製品の色処理や既存試験は変更していない。
review #5700で限定範囲承認可、P1/P2なし。reviewerは読み取り確認のみ。
総メモリ保証・通常画面fallback・LRU・session本番寿命・実性能は認定しない。未commit、コミット確認待ち。

## 実Hostingフレーム項目の保持提示

製品変更なしで独立Hosting試験を追加。実MultiSourceMapSessionの完全ready・2項目を
通知/10秒timeoutで取得し、frame.Itemsを順序維持でlease提示項目へ写した。
coverage再選択なし、z14/1tile/64×64/輪郭なし半透明2fill、文字なし。
独立Prepare直接sliceとの全4096画素一致と固定地物色/背景、生成2→2/画像Same、
owner終了後のframe lease直接描画一致を確認。Hosting1/1・従前Skia21/21成功。
初回buildではCore内部モデルのconstructorとValueTask型指定で失敗。試験素材を
公開MVTデコーダー経由へ修正し、製品の可視性や参照は変更しなかった。
review #5704で限定範囲承認可、P1/P2なし。reviewerは読み取り確認のみ。
通常Render分岐・session長期保持・thread共有・性能改善は認定しない。未commit、コミット確認待ち。

## Render内の明示タイル提示比較

既定Renderをprivate coreへ委譲し、明示的な内部ForTesting入口だけで図形提示を
tile ownerへ替える経路を追加。ownerは保存/破棄せず、既定geometry分岐とlabel/終端は維持。
Hosting最小2/2成功。既定Render・試験Render2回・独立直接sliceの全4096画素一致、
生成2→2/Same、canvas状態復元、owner終了後の既定Render、0予算例外後のgate解放と
既定Render再実行を確認した。一般surfaceや通常有効化・性能は認定しない。
周辺Hosting9件は8成功・1失敗。既存R0_C1_StageTimingのDrawTileLayerSlice例外期待が失敗。
比較としてRender本体をHEAD同一処理へ戻し、試験コンパイル用未呼出shimのみ残した状態でも
同じ失敗（5件中4成功）。今回処理へ復元後最小2件は再成功。既存失敗の期待は変更していない。
Skia限定21/21成功。依存build・diff-check成功。
review #5708で今回差分は限定承認可、P1/P2なし。既存周辺1failの留保は維持する。
全体greenや公開品質達成とはしない。未commit、コミット確認待ち。

## 未確認と次の工程

共通Skia内部部品は追加したが通常MapControlには未接続。公開APIは変更していない。文字、自由zoom、DPI変更、
任意style、実機性能、一般的な境界/輪郭処理は保証しない。

通常接続候補は共通Hostingのgeometry分岐。実coordinator lease最小試験は限定承認済み、コミット確認待ち。
製品接続はthread/lease/容量等の条件を整理した別計画・承認後。
通常アプリへの一括組み込みや全プラットフォーム展開は行わない。
アプリへタイル管理を押し出さず、まず固定条件で共通Skia側の保持単位・所有権を決める。
個人用AGENTS.mdの通常工程に従い、計画review後に限定実装・検証・実装reviewを行う。
