# プライバシーポリシー / Privacy Policy

最終更新日: 2026-12-21 / Last updated: December 21, 2026

[English follows the Japanese text.](#english)

## 日本語

アニメーション画像ビューアー（英語名 Animated Image Viewer。以下「このアプリ」）は、Windows の中で画像を表示し、文字を読み取るアプリです。このアプリは、利用者の画像や個人情報を作者やほかの誰かへ送りません。

### 集めない情報

- 表示した画像、読み取った文字、ファイル名やフォルダーの場所を、外部へ送りません。文字認識（OCR）は、すべてこの PC の中で実行します。
- 利用状況の統計、広告の識別子、クラッシュの報告を集めません。アカウントの登録もありません。

### インターネットにつなぐ場面

このアプリがインターネットにつなぐのは、次の場面だけです。

1. **文字認識のモデルのダウンロード**: 利用者が文字認識の「ダウンロード」を押したときだけ、モデルと実行に使う部品を次の配布元から取得します。押さない限り、文字認識のための通信はしません。
   - NuGet.org（ONNX Runtime と DirectML）
   - ModelScope（PP-OCRv6 のモデル）
   - Hugging Face（PaddleOCR-VL-1.6 のモデル）
   - GitHub（llama.cpp）
2. **更新の確認（GitHub 版だけ）**: GitHub Releases に新しい版があるかを確かめ、利用者が選んだときに更新ファイルをダウンロードします。初期設定では起動時に確かめます。設定の「起動時に更新を確認する」をオフにすると、利用者が「更新を確認」を押したときだけ確かめます。GitHub の公開 API で確かめられない場合は、PC にサインイン済みの GitHub CLI（gh）があれば、それを使います。Microsoft Store 版は、この機能を持たず、更新は Store が届けます。
3. **利用者がリンクを開いたとき**: 「リリースを開く」などのリンクは、既定のブラウザーで開きます。

これらの通信では、ほかのアプリと同じように、接続先のサーバーに IP アドレスと、アプリの名前と版（例: `ImageViewer/1.8.0`）が伝わります。接続先での情報の扱いは、それぞれの運営者のプライバシーポリシーに従います。

### この PC に保存する情報

設定（テーマ、文字認識のモデルの種類、最後に開いた画像の場所など）を `%LOCALAPPDATA%\ImageViewer\settings.json` に、ダウンロードしたモデルを `%LOCALAPPDATA%\ImageViewer\ocr` に保存します。どちらも PC の外へは送りません。Microsoft Store 版では、Windows がアプリ専用の場所へ振り分けて保存し、アンインストールすると削除されます。

### お問い合わせ

このポリシーについての質問は、GitHub のリポジトリの Issues で受け付けます: https://github.com/Ringoacid/image-viewer/issues

このポリシーを変えるときは、このページを更新し、最終更新日を書き換えます。

## English

Animated Image Viewer ("the app"; Japanese name: アニメーション画像ビューアー) is a Windows app for viewing images and recognizing text in them. The app does not send your images or personal information to the author or to anyone else.

### Information we do not collect

- The app does not send the images you view, the recognized text, or file and folder names anywhere. Text recognition (OCR) runs entirely on your PC.
- The app does not collect usage statistics, advertising identifiers, or crash reports. There is no account.

### When the app connects to the internet

The app connects to the internet only in the following cases.

1. **Downloading text recognition models**: Only when you click "Download" for text recognition, the app downloads the model and the runtime files from these sources. Without that, the app makes no network requests for text recognition.
   - NuGet.org (ONNX Runtime and DirectML)
   - ModelScope (PP-OCRv6 models)
   - Hugging Face (PaddleOCR-VL-1.6 model)
   - GitHub (llama.cpp)
2. **Checking for updates (GitHub edition only)**: The app checks GitHub Releases for a newer version and downloads the update when you choose to install it. By default it checks at startup. If you turn off "Check for updates at startup", it checks only when you click "Check for updates". If the public GitHub API cannot be reached, the app uses the GitHub CLI (gh) if it is installed and signed in on your PC. The Microsoft Store edition does not have this feature; the Store delivers its updates.
3. **When you open a link**: Links such as "Open release" open in your default browser.

As with any app, these connections reveal your IP address and the app name and version (for example, `ImageViewer/1.8.0`) to the server. Each server operator handles that information under its own privacy policy.

### Information stored on your PC

The app stores its settings (theme, OCR model choice, the location of the last image you opened, and so on) in `%LOCALAPPDATA%\ImageViewer\settings.json`, and downloaded models in `%LOCALAPPDATA%\ImageViewer\ocr`. Neither leaves your PC. In the Microsoft Store edition, Windows redirects these files to a location private to the app and removes them when you uninstall it.

### Contact

Please send questions about this policy through the Issues page of the GitHub repository: https://github.com/Ringoacid/image-viewer/issues

If this policy changes, this page will be updated together with the "Last updated" date.
