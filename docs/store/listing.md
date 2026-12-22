# Microsoft Store の掲載内容の下書き

Partner Center の「ストア登録情報」に貼る文の下書きです。アプリ名は日本語が「アニメーション画像ビューアー」、英語が「Animated Image Viewer」です（Partner Center で両方を予約し、言語ごとの掲載情報に使います）。アプリの画面は日本語だけなので、英語の掲載文にもそのことを書いています。

- プライバシーポリシーの URL: リポジトリを公開した後の `https://github.com/Ringoacid/image-viewer/blob/main/docs/PRIVACY.md`
- サポートの URL: `https://github.com/Ringoacid/image-viewer/issues`
- スクリーンショット: [screenshots/](screenshots/)（1366×768。表示した画像は、すべて [make-sample-images.py](make-sample-images.py) で描いたもの）
- カテゴリー: 写真とビデオ（Photo & video）、サブカテゴリーなし
- 速さの数字の出どころ: [../performance/README.md](../performance/README.md)（数字を変えるときは測り直す）
- 年齢区分（IARC）の質問: 利用者どうしのやり取り、位置情報の共有、アプリ内の購入、暴力などの表現はどれも「いいえ」

## 日本語

### 説明（Description）

アニメーション画像ビューアーは、アニメーション GIF / WebP をシークバーで好きな位置へ動かし、一時停止して 1 コマずつ進めたり戻したりできる画像ビューアです。いま何コマ目か、何秒目かも表示するので、気になる場面で止めて、じっくり確かめられます。GIF も WebP も同じ操作で扱えます。

軽くて速いのも特長です。エクスプローラーで画像をダブルクリックすると、すぐに表示します。常駐をオンにしておけば、初めて開く 8000×6000 の JPEG でも約 0.5 秒で表示します（同じ PC で Windows のフォトは約 0.9 秒）。常駐しなくても、約 100 MB の PNG を約 0.85 秒で表示します（フォトは約 1.3 秒）。常駐して待っている間に RAM に置くのは数 MB だけです。高画質の大きな画像も縮小せず元の解像度のまま開きます。

画像の中の文字を、この PC の中で読み取ってコピーすることもできます。フォルダーの画像はエクスプローラーで並べた順のまま ← → キーで切り替えられます。

画像を外部へ送ることはありません。広告や利用状況の収集もありません。

※ 速さは Core i7-12700KF・メモリ 32 GB・SSD の PC で測った値です。

### 短い説明（Short description）

アニメーション GIF / WebP をシークバーで動かし、一時停止してコマ送り・コマ戻しできる画像ビューア。軽くて速い。

### 機能（Product features、1 行 200 文字まで）

- アニメーション GIF / WebP の再生・一時停止と、シークバーで好きな位置へ移動
- 一時停止して 1 コマずつ進める・戻す。いま何コマ目か、何秒目かを表示
- ダブルクリックしてすぐ表示。常駐中は 8000×6000 の JPEG を約 0.5 秒で表示
- 常駐して待っている間の RAM は数 MB。高画質の大きな画像も元の解像度で表示
- 画像の中の文字を PC の中で読み取り、画像の上で選んでコピー（日本語対応）
- JPEG、PNG、GIF、WebP、TIFF、BMP など 21 形式に対応
- エクスプローラーの並び順で前後の画像へ切り替え
- フルスクリーン表示、拡大・縮小、ドラッグでの移動
- 回転・反転を画像に保存（JPEG は画質を落とさず向きだけ書き換え）
- 画像を外部へ送らず、広告も利用状況の収集もなし

### 検索キーワード（7 個まで）

GIF, WebP, アニメーション, コマ送り, 画像ビューア, 軽い, 高速

### スクリーンショット（この順に並べる）

1. `03-animation.png`: アニメーション GIF / WebP をシークバーで動かし、1 コマずつ確かめる
2. `01-view.png`: 大きな画像も、ダブルクリックしてすぐ表示
3. `02-ocr.png`: 画像の文字を読み取り、そのまま選んでコピー
4. `04-folder-browsing.png`: フォルダーの画像を ← → で次々に切り替える

### このバージョンの新機能（Store 版の最初のバージョン）

Microsoft Store での最初のバージョンです。

## English

### Description

Animated Image Viewer lets you scrub animated GIF and WebP files with a seek bar, pause them, and step one frame forward or back. The current frame number and time are always shown, so you can stop at exactly the moment you want to inspect. GIF and WebP work the same way. The app's interface is in Japanese.

It is also light and fast. Double-click an image in File Explorer and it appears right away. With the resident mode on, even an 8000×6000 JPEG you have not opened before appears in about 0.5 seconds (Windows Photos takes about 0.9 seconds on the same PC). Even without the resident mode, a 100 MB PNG appears in about 0.85 seconds (Photos: about 1.3 seconds). While it waits in the background, the app keeps only a few MB in RAM. Large high-resolution images open at full resolution, not a scaled-down preview.

You can also read the text in an image on your own PC and copy it, and move through a folder with the arrow keys in the same order File Explorer shows it.

Your images never leave your PC. No ads and no usage tracking.

* Times were measured on a PC with a Core i7-12700KF, 32 GB of RAM and an SSD.

### Short description

Scrub animated GIF / WebP with a seek bar, pause, and step frame by frame. A light, fast image viewer with a Japanese interface.

### Product features

- Animated GIF / WebP playback and pause, with a seek bar to jump anywhere
- Pause and step one frame forward or back; frame number and time are shown
- Opens images the moment you double-click them; an 8000×6000 JPEG in about 0.5 s with the resident mode on
- Uses only a few MB of RAM while waiting in the background; shows large images at full resolution
- On-device text recognition; select and copy text right on the image
- Opens 21 formats, including JPEG, PNG, GIF, WebP, TIFF and BMP
- Previous / next image in File Explorer's order
- Full screen, zoom and pan
- Save rotation and flips (JPEG orientation is changed without re-encoding)
- Images never leave your PC; no ads, no tracking

### Search terms

GIF, WebP, animation, frame by frame, image viewer, lightweight, fast

### Screenshots (in this order)

1. `03-animation.png`: Scrub and step through animated GIF / WebP frame by frame
2. `01-view.png`: Large images appear as soon as you double-click them
3. `02-ocr.png`: Recognize the text in an image and copy it
4. `04-folder-browsing.png`: Flip through a folder with the arrow keys

### What's new in this version

First release on the Microsoft Store.
