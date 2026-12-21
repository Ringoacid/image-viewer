# README のアニメーション WebP

README（日本語と英語）に置く、操作の様子のアニメーション WebP はコマンド 1 つで作り直せます。画面の録画はしません。アプリ本体のウィンドウを画面の外で動かし、その中身をコマとして描き出すので、デスクトップ、通知、ほかのウィンドウは映りません。画面を変えた版でも、同じコマンドで撮り直せます。

## 撮り直す

リポジトリのルートで実行します。Windows、.NET SDK、Python 3（Pillow と NumPy）、ffmpeg が必要です。ffmpeg は `C:\ffmpeg-master-latest-win64-gpl-shared\bin` か PATH から探します（`-FfmpegPath` で指定もできます）。

```powershell
powershell -NoProfile -File docs/media/record-demos.ps1
```

全場面で 3 分ほどかかります。できた WebP は `docs/media/` に書かれるので、README の表示を確かめて、変わったものをコミットします。一部の場面だけ撮り直すときは `-Scenes 1,4` のように番号を指定します。

初めて撮るときは文字認識のモデル（PP-OCRv6 small、約 47 MB）を `artifacts/demo/settings/ocr` に取得します（インターネットにつなぎます）。録画の中では認識の待ち時間を映しません。

## 場面

| ファイル | 場面 | README の置き場所 |
| --- | --- | --- |
| `01-animation.webp` | アニメーションの再生、一時停止、コマ送り・コマ戻し、シーク | いちばん上、「アニメーションGIF/WebP」の節 |
| `02-quick-open.webp` | 8000×6000 の画像を開き、元の解像度のまま拡大する | 「できること」の下 |
| `03-folder-browsing.webp` | ← → でフォルダーの画像を切り替える | 「画像を開く・切り替える」の節 |
| `04-ocr-select-copy.webp` | 文字を読み取り、選んでコピーする | 「文字認識（OCR）」の節 |
| `05-zoom-fullscreen.webp` | 拡大・移動、フルスクリーン、再生バーの出入り | 「フルスクリーン」の節 |

Microsoft Store の掲載用スクリーンショット（`docs/store/screenshots/`）は静止画しか使えないため、アニメーション WebP とは別にそのまま残します。

## しくみ

`record-demos.ps1` が、次の 3 つを順に行います。

1. `make-recording-samples.py`: 録画で開くサンプル画像を、作業フォルダー（`artifacts/demo/samples`）に作ります。どの画像も図形と文字から描いたもので、写真や他人の作品は使っていません。
2. `tools/DemoRecorder`: `ViewerWindow` を画面の外の位置に作り、決めた手順で操作します。ウィンドウの中身を 1280×720 のコマとして `RenderTargetBitmap` で描き出し、変わったコマだけを PNG にして、ffmpeg で MP4 にします（`artifacts/demo/recordings`）。
3. `convert-to-webp.ps1`: MP4 を、幅 960 px、15 fps、ループ再生のアニメーション WebP にします。1 本あたり 5 MB に収まるまで、画質、フレームレート、幅の順に下げて作り直します。

操作は、キー入力をウィンドウのキー処理に渡し、ほかはアプリのコマンドや画面の部品を呼んで行います。実際のマウスは動かさないので、カーソルとクリックの印と押したキーの表示は、描き出したコマの上に合成しています。時間は実時間で進み、アニメーションの再生もアプリ本体のタイマーのまま動きます。

設定は作業フォルダーのものを使い、テーマは明るいテーマに固定します。そのため、利用者の設定、クリップボード、ごみ箱には触れず、実行する PC のテーマにも左右されません。全画面の場面は全画面に切り替えた直後に、ウィンドウを画面の外の元の位置へ戻します（ウィンドウは、クリックを受けない状態にしています）。

## 映らないもの

- エクスプローラー: ダブルクリックして開く様子は映せないため、場面 2 は画像を開いた直後から映します。
- ほかのアプリ: 文字をコピーしたあとにメモ帳へ貼り付ける場面は撮りません。コピーしたことは、ステータスバーの「選択した文字をコピーしました。」で示します。
- Windows のタイトルバーとマウスの重ね合わせの表示（ボタンの上に乗せたときの色など）。

## 場面を変える

`tools/DemoRecorder/Scenes.cs` の `Scene.All` に場面を足し、手順を書きます。場面の番号とファイル名（`NN-名前`）が、そのまま WebP の名前になります。README の置きたい場所に画像を書き足してください。

## 個別に使うスクリプト

- `make-recording-samples.py`: サンプル画像だけを作ります（`python -I docs/media/make-recording-samples.py <出力先>`）。
- `convert-to-webp.ps1`: 任意の MP4 を WebP にします（`-InputPath`、`-OutputDir`、`-Fps`、`-Width`、`-MaxSizeMB`、`-StartSeconds`、`-DurationSeconds`、`-Force`）。画面を録画した MP4 を使うときにも使えます。

## GitHub Actions を使わない理由

Windows のランナーにはアプリの画面で使う日本語のフォント（游ゴシック UI）が入っている保証がなく、表示が崩れても気づけません。また `workflow_dispatch` のワークフローは既定のブランチに入れるまで手で動かせません。ローカルで撮り直せるため、今は使っていません。
