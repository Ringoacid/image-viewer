# README のアニメーション WebP

README（日本語と英語）に置く、操作の様子のアニメーション WebP を作るためのスクリプトと、置き場所です。録画は画面を撮る人（リポジトリの持ち主）が行い、このフォルダーには変換した WebP だけを入れます。録画した MP4 はリポジトリに入れません。

## ファイル名と置き場所

README には次のファイル名で置く場所をコメントで用意しています。WebP を `docs/media/` に置いたら、対応するコメントの `<!--` と `-->` の行を消すと表示されます。

| ファイル | 場面 | README の置き場所 |
| --- | --- | --- |
| `01-animation.webp` | アニメーションの再生、一時停止、コマ送り・コマ戻し、シーク | いちばん上（静止画と差し替え）、「アニメーションGIF/WebP」の節 |
| `02-quick-open.webp` | エクスプローラーでダブルクリックして、大きな画像がすぐ開く | 「入れ方」の前 |
| `03-folder-browsing.webp` | ← → でフォルダーの画像を切り替える | 「画像を開く・切り替える」の節 |
| `04-ocr-select-copy.webp` | 文字を読み取り、選んでコピーする | 「文字認識（OCR）」の節 |
| `05-zoom-fullscreen.webp` | 拡大・移動、フルスクリーン、再生バーの出入り | 「フルスクリーン」の節 |
| `06-rotate-save.webp`（任意） | 回転して向きを保存する | 「回転・コピー・削除」の節 |

Microsoft Store の掲載用スクリーンショット（`docs/store/screenshots/`）は静止画しか使えないため、アニメーション WebP とは別にそのまま残します。

## 手順

1. 録画で開くサンプル画像を作ります。出力先を省くと `ビデオ\animated-image-viewer-readme\samples` に書きます。

   ```powershell
   python -I docs/media/make-recording-samples.py
   ```

2. 場面ごとに画面を録画して、`ビデオ\animated-image-viewer-readme\recordings` に `01-animation.mp4` のような名前で置きます。場面の手順は、`ビデオ\animated-image-viewer-readme` の「撮影リスト.md」にあります。

3. MP4 を WebP に変換します。幅 960 px、15 fps、ループ再生で、1 本あたり 5 MB 以下を目安にします。ffmpeg は `C:\ffmpeg-master-latest-win64-gpl-shared\bin` か PATH から探します。

   ```powershell
   powershell -NoProfile -File docs/media/convert-to-webp.ps1
   ```

   目安に収まらないときは、画質、フレームレート、幅の順に下げて作り直します。それでも収まらないときは警告を出すので、録画を短くするか、`-StartSeconds` と `-DurationSeconds` で切り詰めてください。そのほかの指定（`-Fps`、`-Width`、`-MaxSizeMB`、`-Force`）は、スクリプトの先頭の説明にあります。

4. できた WebP をブラウザーで開いて動きを確かめ、README のコメントを外します。
