# Mosaica への協力のしかた

## 問題を知らせる

GitHub の Issue で知らせてください。プルリクエストは受け付けていません。
送られたプルリクエストは、取り込まずに閉じます。直しは、知らせていただいた
問題をもとに、メンテナが AI のコーディングアシスタントを使って、この
repository の中で書きます。

書いてほしいこと:

- Mosaica の版、OS、.NET と Avalonia の版
- やったこと、期待した結果、実際に起きたこと
- 使った style と地図のデータ、またはその取得元
- 目に見える問題なら、画面の写し
- できれば、問題が起きる短いコード（ご自身のアプリの、Mosaica を呼ぶ側の
  コード）。歓迎します

書かないでほしいこと:

- Mosaica のソースを直すパッチ、差分（diff）、書き換えたソース。問題を直せる
  ものでも、読まず、使いません
- API キー、トークン、共有してはいけない地図のデータ

## この repository で作業する

ここから先は、メンテナと、この repository で作業する AI のアシスタント向け
です。要るのは Git と、`global.json` が指す版の .NET SDK（CI は 10.0.404）
です。下の手順は、Windows でも Linux でも、どのシェルでも同じに動き、ほかに
入れるものはありません。`eng/` のデスクトップの起動と描画の確かめだけは、
まだ PowerShell を使います。

### Issue の扱い

問題の説明と、問題を再現するコードだけを使います。Issue やそのコメントに
あるパッチ、差分、書き換えた Mosaica のソースは、読まず、写さず、当てません。

### 組み立てと試験

`.github/workflows/ci.yml` に並べた試験のプロジェクトは、`dotnet test` で
回ります。例:

```
dotnet test tests/Mosaica.Core.Tests -c Release
```

`Category=E2E` の印の付いた試験は、ほかのスレッドの仕事を待つので時間が
かかります。作業の途中は `--filter "Category!=E2E"` で外してかまいません。
commit の前には全部を回します。

いくつかの試験は、repository に入っていない地図のファイルを読みます。
`MOSAICA_STYLE_FIXTURE` などの環境変数でファイルを指し、変数が無いときは
skip になります。パッケージの試験はパッケージを作るので、次の節と同じ写しが
要ります。

### パッケージを作る

https://github.com/kuga00/Mosaica から取った写しが要ります。写しの `origin` は、
この repository のままにしてください。作るときに、シンボルが今の commit を
指しているかを確かめるためです。repository のいちばん上で、次を実行します。

```
dotnet run eng/pack.cs -- <空のフォルダの絶対パス>
```

フォルダは repository の外か、repository の `artifacts/` の下にしてください。

`Mosaica` と `Mosaica.Avalonia` のパッケージとシンボルのパッケージを、その
フォルダに作ります。最初に、Mosaica が依存するパッケージを取ってくることが
あります。そのあと、ネットにつながずに、作ったパッケージだけで
小さなアプリを組み立て、公開したときと同じに使えるかを確かめます。どこにも
送りません。`dotnet run eng/pack.cs -- --help` で使い方が出ます。

### 縦書きの表を作り直す

`src/Mosaica.Rendering/VerticalTextTables.g.cs` は Unicode のデータから作る
ファイルで、手で書き換えません。作り直すときは、repository のいちばん上で
次を実行します。

```
dotnet run eng/update-vertical-text-tables.cs
```

Unicode のデータのファイルを 3 つ取ってきて、道具に書いてある SHA-256 の値と
照らし合わせ、ファイルを書きます。新しい版の Unicode に移すときは、道具の中の
版とハッシュの値を書き換えます。
