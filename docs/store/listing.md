# Microsoft Store の掲載内容の下書き

Partner Center の「ストア登録情報」に貼る文の下書きです。アプリ名は仮に「Image Viewer」としています（名前は未定）。アプリの画面は日本語だけなので、英語の掲載文にもそのことを書いています。

- プライバシーポリシーの URL: リポジトリを公開した後の `https://github.com/Ringoacid/image-viewer/blob/main/docs/PRIVACY.md`
- サポートの URL: `https://github.com/Ringoacid/image-viewer/issues`
- スクリーンショット: [screenshots/](screenshots/)（1366×768。表示した画像は、すべて [make-sample-images.py](make-sample-images.py) で描いたもの）
- カテゴリー: 写真とビデオ（Photo & video）、サブカテゴリーなし
- 年齢区分（IARC）の質問: 利用者どうしのやり取り、位置情報の共有、アプリ内の購入、暴力などの表現はどれも「いいえ」

## 日本語

### 説明（Description）

Image Viewer は、Windows で画像をすばやく見るためのビューアです。

フォルダーの画像を、エクスプローラーで並べた順のまま ← → キーで切り替えられます。並べ替えやグループ化をしていても、見えている順に進みます。

画像の中の文字は、この PC の中だけで読み取ります（文字認識・OCR）。読み取った文字は、画像の上で直接ドラッグして選び、コピーできます。日本語と英語を含む多くの言語に対応し、GPU があれば GPU で、なければ CPU で動きます。文字認識のモデルはアプリに含めず、使うときにだけダウンロードします。

アニメーション GIF / WebP は再生のほか、一時停止して 1 コマずつ進めたり戻したりできます。

画像や読み取った文字を外部へ送ることはありません。広告や利用状況の収集もありません。

### 短い説明（Short description）

エクスプローラーの並び順で画像を切り替え、画像の中の文字をこの PC の中で読み取ってコピーできる画像ビューア。

### 機能（Product features、1 行 200 文字まで）

- JPEG、PNG、GIF、WebP、TIFF、BMP など 22 形式に対応
- エクスプローラーの並び順で前後の画像へ切り替え
- 画像の文字を PC の中で読み取り、画像の上で選んでコピー（日本語対応）
- GPU（DirectML / Vulkan）で速く認識。GPU がなければ CPU で実行
- アニメーション GIF / WebP の一時停止とコマ送り・コマ戻し
- フルスクリーン表示、拡大・縮小、ドラッグでの移動
- 回転・反転を画像に保存（JPEG は画質を落とさず向きだけ書き換え）
- ライト / ダークのテーマ
- 画像を外部へ送らず、広告も利用状況の収集もなし

### 検索キーワード（7 個まで）

画像ビューア, 文字認識, OCR, GIF, WebP, コマ送り, 写真

### スクリーンショットの説明

1. `01-view.png`: 画像をウィンドウに合わせて表示します
2. `02-ocr.png`: 画像の文字を読み取り、そのまま選んでコピーできます
3. `03-animation.png`: アニメーションを 1 コマずつ確かめられます
4. `04-folder-browsing.png`: フォルダーの画像を ← → で次々に切り替えます

### このバージョンの新機能（Store 版の最初の版）

Microsoft Store での最初の版です。

## English

### Description

Image Viewer is a fast image viewer for Windows. The app's interface is in Japanese.

Move through the images in a folder with the arrow keys, in the same order File Explorer shows them, even when the folder is sorted or grouped.

Read the text in an image on your own PC with on-device text recognition (OCR). Drag over the text right on the image to select and copy it. Many languages are supported, including Japanese and English. It uses your GPU when available and the CPU otherwise. The recognition models are not bundled; they are downloaded only when you choose to use them.

Play animated GIF and WebP files, or pause and step forward or back one frame at a time.

Your images and the recognized text never leave your PC. No ads and no usage tracking.

### Short description

An image viewer that follows File Explorer's order and reads text in images on your PC so you can copy it. Japanese interface.

### Product features

- Opens 22 formats, including JPEG, PNG, GIF, WebP, TIFF and BMP
- Previous / next image in File Explorer's order
- On-device text recognition; select and copy text right on the image
- Fast recognition on the GPU (DirectML / Vulkan), with a CPU fallback
- Pause animated GIF / WebP and step one frame at a time
- Full screen, zoom and pan
- Save rotation and flips (JPEG orientation is changed without re-encoding)
- Light and dark themes
- Images never leave your PC; no ads, no tracking

### Search terms

image viewer, OCR, text recognition, GIF, WebP, frame by frame, photo

### Screenshot captions

1. `01-view.png`: Fit the image to the window
2. `02-ocr.png`: Recognize the text in an image and copy it
3. `03-animation.png`: Step through animations frame by frame
4. `04-folder-browsing.png`: Flip through a folder with the arrow keys

### What's new in this version

First release on the Microsoft Store.
