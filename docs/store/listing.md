# Microsoft Store の掲載内容の下書き

Partner Center の「ストア登録情報」に貼る文の下書きです。アプリ名は仮に「Image Viewer」としています（名前は未定）。アプリの画面は日本語だけなので、英語の掲載文にもそのことを書いています。

- プライバシーポリシーの URL: リポジトリを公開した後の `https://github.com/Ringoacid/image-viewer/blob/main/docs/PRIVACY.md`
- サポートの URL: `https://github.com/Ringoacid/image-viewer/issues`
- スクリーンショット: [screenshots/](screenshots/)（1366×768。表示した画像は、すべて [make-sample-images.py](make-sample-images.py) で描いたもの）
- カテゴリー: 写真とビデオ（Photo & video）、サブカテゴリーなし
- 速さの数字の出どころ: [../performance/README.md](../performance/README.md)（数字を変えるときは測り直す）
- 年齢区分（IARC）の質問: 利用者どうしのやり取り、位置情報の共有、アプリ内の購入、暴力などの表現はどれも「いいえ」

## 日本語

### 説明（Description）

Image Viewer は、軽くて速い Windows の画像ビューアです。

エクスプローラーで画像をダブルクリックすると、すぐに表示します。常駐をオンにしておけば、初めて開く 8000×6000 の JPEG でも約 0.5 秒で表示します（同じ PC で Windows のフォトは約 0.8 秒）。常駐して待っている間に RAM に置くのは数 MB だけです。高画質の大きな画像も、縮小せず元の解像度のまま開きます。

アニメーション GIF / WebP は、再生・一時停止に加えて、シークバーで好きな位置へ移り、1 コマずつ進めたり戻したりできます。いま何コマ目か、何秒目かも表示します。

フォルダーの画像は、エクスプローラーで並べた順のまま ← → キーで切り替えられます。画像の中の文字を、この PC の中で読み取ってコピーすることもできます。

画像を外部へ送ることはありません。広告や利用状況の収集もありません。

※ 速さは、Core i7-12700KF・メモリ 32 GB・SSD の PC で測った値です。

### 短い説明（Short description）

ダブルクリックしてすぐ表示する、軽くて速い画像ビューア。アニメーション GIF / WebP のシークとコマ送りにも対応。

### 機能（Product features、1 行 200 文字まで）

- ダブルクリックしてすぐ表示。常駐中は 8000×6000 の JPEG を約 0.5 秒で表示
- 常駐して待っている間の RAM は数 MB。高画質の大きな画像も元の解像度で表示
- アニメーション GIF / WebP の再生・一時停止、シークバー、コマ送り・コマ戻し
- 画像の中の文字を PC の中で読み取り、画像の上で選んでコピー（日本語対応）
- JPEG、PNG、GIF、WebP、TIFF、BMP など 22 形式に対応
- エクスプローラーの並び順で前後の画像へ切り替え
- フルスクリーン表示、拡大・縮小、ドラッグでの移動
- 回転・反転を画像に保存（JPEG は画質を落とさず向きだけ書き換え）
- ライト / ダークのテーマ
- 画像を外部へ送らず、広告も利用状況の収集もなし

### 検索キーワード（7 個まで）

画像ビューア, 軽い, 高速, GIF, WebP, コマ送り, 写真

### スクリーンショット（この順に並べる）

1. `01-view.png`: 大きな画像も、ダブルクリックしてすぐ表示
2. `03-animation.png`: アニメーション GIF / WebP をシークバーとコマ送りで確かめる
3. `04-folder-browsing.png`: フォルダーの画像を ← → で次々に切り替える
4. `02-ocr.png`: 画像の文字を読み取り、そのまま選んでコピー

### このバージョンの新機能（Store 版の最初の版）

Microsoft Store での最初の版です。

## English

### Description

Image Viewer is a light and fast image viewer for Windows. The app's interface is in Japanese.

Double-click an image in File Explorer and it appears right away. With the resident mode on, even an 8000×6000 JPEG you have not opened before appears in about 0.5 seconds (Windows Photos takes about 0.8 seconds on the same PC), and the app keeps only a few MB in RAM while it waits. Large high-resolution images open at full resolution, not a scaled-down preview.

Animated GIF and WebP files can be played and paused, scrubbed with a seek bar, and stepped one frame forward or back. The current frame number and time are always shown.

Move through a folder with the arrow keys in the same order File Explorer shows it. You can also read the text in an image on your own PC and copy it.

Your images never leave your PC. No ads and no usage tracking.

* Times were measured on a PC with a Core i7-12700KF, 32 GB of RAM and an SSD.

### Short description

A light, fast image viewer that opens images the moment you double-click them, with seek and frame stepping for animated GIF / WebP. Japanese interface.

### Product features

- Opens images the moment you double-click them; an 8000×6000 JPEG in about 0.5 s with the resident mode on
- Uses only a few MB of RAM while waiting in the background; shows large images at full resolution
- Animated GIF / WebP: play, pause, seek bar, step one frame forward or back
- On-device text recognition; select and copy text right on the image
- Opens 22 formats, including JPEG, PNG, GIF, WebP, TIFF and BMP
- Previous / next image in File Explorer's order
- Full screen, zoom and pan
- Save rotation and flips (JPEG orientation is changed without re-encoding)
- Light and dark themes
- Images never leave your PC; no ads, no tracking

### Search terms

image viewer, fast, lightweight, GIF, WebP, frame by frame, photo

### Screenshots (in this order)

1. `01-view.png`: Large images appear as soon as you double-click them
2. `03-animation.png`: Seek and step through animated GIF / WebP frame by frame
3. `04-folder-browsing.png`: Flip through a folder with the arrow keys
4. `02-ocr.png`: Recognize the text in an image and copy it

### What's new in this version

First release on the Microsoft Store.
