# Mosaica の公開 API で地図を動かす

地理院と OSM Japan のスタイルを切り替え、東京駅のマーカーをクリックして、結果を画面下に表示する Avalonia の実行例です。既存の計測・診断用 Demo とは別のアプリです。両方の案内は [リポジトリの README](../../README.md) にあります。

.NET 10 / ローカル preview 用です。サンプル自体は NuGet やバイナリとして配布しません。通常の `Mosaica.slnx` に含まれず、通常の開発にローカルフィードの用意は不要です。

## パッケージの復元と起動

S7bの [正規 pack スクリプト](../../eng/pack-local-release-candidate.ps1) で生成した `Mosaica.Avalonia` と `Mosaica` の `0.1.0-preview.1`、およびそれらの外部推移依存の `.nupkg` を、検証用のローカルフォルダに用意します。サンプルが直接参照するのは `Mosaica.Avalonia` だけです。

リポジトリの外に検証用 `NuGet.Config` を作り、`packageSources` は `<clear />` と上記フォルダだけ、`fallbackPackageFolders` と `auditSources` は `<clear />` のみにします。既存のユーザーキャッシュを使わないように、新しい空のパッケージフォルダを指定してください。以下はリポジトリのルートからの例です。

```powershell
$project = 'samples/Mosaica.Sample.Avalonia/Mosaica.Sample.Avalonia.csproj'
$config = '<検証用NuGet.Configのパス>'
$packages = '<空のパッケージフォルダのパス>'
dotnet restore $project --configfile $config --packages $packages --no-cache -p:NuGetAudit=false
dotnet build $project --no-restore
dotnet run --project $project --no-build --no-restore -- --gsi-style '<地理院のstyle>' --osm-style '<OSM Japanのstyle>'
```

- 各 `style` は、利用者が用意した HTTPS URL またはローカルの Style JSON です。指定しなかった地図のボタンは無効になり、両方未指定なら画面に起動引数の使い方が表示されます。アプリには地図、スタイル、認証情報、既定の配信先を同梱しません。
- OSM Japan のスタイルが相対の PMTiles 参照を使う場合は、指定された相対位置に対応するファイルを置きます。地理院スタイルの HTTPS PMTiles 参照を手元のファイルで使う場合は、起動コマンドの末尾に `--gsi-archive-key '<pmtiles://https://…pmtiles>' --gsi-pmtiles '<絶対または相対パス>'` を追加します。キーは style の `/{z}/{x}/{y}` を除いたアーカイブ参照そのものです。style を書き換えません。
- 復元はローカルフィードだけですが、実行時にはスタイルや素材が指定する接続先を使うことがあります。利用する素材と配信先の条件を確認してください。サンプルは地図の標準の帰属表示を隠しません。
- 画面上の「地理院」「OSM Japan」で切り替え、中央の赤いマーカーをクリックします。画面下の「クリック結果」に経度・緯度と `tokyo-station` が表示されます。マーカーの外は座標と「重ねるものなし」です。

## アプリの最小構成

外のオプションが要らないスタイルなら、XAML の `StyleUri` に入力を直接指定できます。サンプルでは切り替えのため、同じプロパティをボタンから設定しています。

```xml
<mosaica:MapControl xmlns:mosaica="using:Mosaica.UI.Avalonia"
                    StyleUri="{Binding StyleUri}" Zoom="14" />
```

マーカーは `MapControl.Map.AddOverlay` で追加し、`MapControl.Map.Clicked` の `Location` と `Overlays` を読みます。タイルの取得・準備・描画はサンプルで組み立てません。
