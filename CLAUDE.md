# Claude向けの作業メモ

## 検証と配布物の生成

Windows上で、リポジトリのルートから実行します。BashからPowerShellスクリプトを呼ぶ場合は、`pwsh -File`を使います。

```bash
# 独自の検証プログラム。dotnet testでは実行されません。
dotnet run --project tests/ViewerChecks/ViewerChecks.csproj -c Release

# 関連付けの静的検証。レジストリは変更しません。
pwsh -NoProfile -File ./tests/ViewerChecks/CheckAssociations.ps1

# ランタイムを同梱したポータブル版を生成します。
pwsh -NoProfile -File ./release.ps1

# Inno Setup 6でインストーラーも生成します。
pwsh -NoProfile -File ./release.ps1 -BuildInstaller
```

`release.ps1`はローカルで配布物を生成します。バージョン更新、コミット、プッシュ、GitHubリリースの作成は行いません。インストーラーは`dist/ImageViewer-win-x64/`を取り込むため、通常のReleaseビルドだけでは生成できません。

## プロジェクト構成

ソースは`ImageViewer/`に置き、名前空間とアセンブリ名は`ImageViewer`を使用しています。ソリューションは`ImageViewer.sln`、プロジェクトは`ImageViewer/ImageViewer.csproj`です。起動画面は`ViewerWindow`です。

XAMLのpack URIには、名前空間ではなくアセンブリ名を使います。たとえばテーマの参照先は`pack://application:,,,/ImageViewer;component/Themes/ViewerTheme.xaml`です。

## WPFの画面と検証

`tests/ViewerChecks`は`App`を生成せずにウィンドウを作ります。テーマを`App.xaml`だけで読み込むと検証時にリソースを解決できないため、各ビューアウィンドウで読み込んでください。

倍率100%は、画像の1ピクセルを1 DIPで表示します。Windowsのディスプレイ拡大率によって、物理ピクセルとの比率は変わります。フルスクリーンには物理ピクセル単位のモニター全域を使うため、WPFのDIP座標やタスクバーを除いた作業領域と混同しないでください。

## 日本語パスと設定ファイル

OpenCVに日本語パスをそのまま渡すと、画像を読み込めない場合があります。`OpenCvWpfHelper.LoadImage`は8.3形式のショートパスで読み込み、失敗時は`File.ReadAllBytes`と`Cv2.ImDecode`を使います。アニメーションGIF/WebPの読み込みにはSkiaSharpを使用しています。

OpenCVは`ImreadModes.Unchanged`で読むとEXIFの向きを無視し、それ以外のモードではアルファチャンネルを読み込みません。そのため`OpenCvWpfHelper.GetReadMode`では、アルファチャンネルを持たないJPEGだけを、向きを適用するモードで読みます。

## フォルダー内の並び順

前後の画像の順は、同じフォルダーを表示しているエクスプローラーの窓から読みます（`ExplorerViewOrder`）。シェルの窓はSTAから扱う必要があるため専用のスレッドで読み、2秒で応答がなければファイル名の自然順に戻します。1万ファイルで約0.2秒かかり、フォルダーの列挙と並行して読みます。合成は`DirectoryImageCatalog.ApplyViewOrder`で行います。検索結果やライブラリのようにフォルダー以外を表示している窓は、開いたファイルをフルパスで照合し、選択しているときだけ使います。その場合はフォルダーの画像と合成せず、検索結果の画像だけを表示順に並べるため、一覧が複数のフォルダーにまたがります（`DirectoryImageCatalog.FromView`）。実際の窓で確かめたのは検索結果だけで、ライブラリやギャラリーは同じ規則で動く想定です。並び順の検証だけが`ViewerViewModel.ReadExplorerOrder`を差し替え、ほかの検証は一時フォルダーを表示する窓がないため自然順になります。

## 配布物から外すファイル

`Directory.Build.targets`で、`libSkiaSharp.pdb`と`opencv_videoio_ffmpeg*.dll`を出力から外しています。どちらも静止画の読み込みには使われません。検証プロジェクトも同じ構成で実行するよう、リポジトリ全体に適用しています。

ビューアの設定は`%LOCALAPPDATA%/ImageViewer/settings.json`に保存します。検証では一時フォルダーの設定ファイルを使い、通常のユーザー設定へ書き込まないでください。

## 文字認識（OCR）

ONNX RuntimeとDirectMLのネイティブDLL、PP-OCRv6 smallのモデルは配布物に含めず、利用者がダウンロードを選んだときだけ`Helpers/Ocr/OcrPackage.cs`で取得します。プロジェクトが参照するのは`Microsoft.ML.OnnxRuntime.Managed`だけです。`release.ps1`は、配布物に`onnxruntime*.dll`か`DirectML.dll`が入っていると中止します。

マネージド側のバージョンは、取得するネイティブDLLと同じ1.24.4に固定しています。DirectML版のネイティブDLLは1.24.4が最新です。構成を変えるときは、`OcrPackage.VersionName`、URL、取り出した後のファイルのSHA-256とサイズをまとめて更新してください。

System32にも古い`DirectML.dll`があります。`OcrNativeLibrary`は、ONNX RuntimeのAPIを使う前に、取得した`DirectML.dll`と`onnxruntime.dll`をフルパスで読み込みます。

前処理と後処理は、比較実験で使ったRapidOCR 3.9.2とPaddleOCR 3.7の既定値に合わせています。変更したときは、`artifacts/ocr-benchmark/`（Git管理外）の画像とPythonの結果で一致を確認してください。ただし行の並び順だけは意図的に変えています。縦書きが多い画像では、右の列から並べます（`PaddleOcrEngine.OrderVerticalLines`）。そのため`vertical_*`の5枚は、行の内容が同じでも順番が異なります。

画像の上での文字選択は、CTCで各文字が続いた時刻の中央を文字の位置として使います（`OcrTextLine.GlyphCenters`）。座標と文字列の位置の対応は`OcrTextLayout`にまとめています。ViewerChecksはネットワークに出ず、文字認識のファイルは設定ファイルと同じフォルダーの`ocr`に置きます。

## 回転の保存とごみ箱

表示中の向きは`ImageOrientation`で表し、先に左右反転してから時計回りに回転します。JPEGの保存は画素を再圧縮せず、EXIFのOrientationだけを書き換えます（`ImageFileOrientation`）。OpenCVもこの向きを適用して表示するため、保存後に開き直しても見た目は変わりません。PNGはWICで保存し直し、元のファイルの補助チャンクを引き継ぎます。TIFFはWICでメタデータを写し、読み直して構造以外の項目がすべて残っているかを確かめます（`FindMissingMetadata`）。GIFとAPNGは画素の値をそのまま並べ替え、LZWとPNGのフィルターは自前で処理します。WebPはSkiaSharpで保存し直し、アニメーションは1フレームずつ合成して書き出します。OpenCVはメタデータを書き出さず、JPEG 2000とEXRは書き出せません。

保存するかどうかは`OrientationSaveOptions`で決め、設定により保存しなかった場合は`OrientationSaveSkippedException`で理由を返します。形式ごとの保存は`tests/ViewerChecks/FileActionChecks.Formats.cs`で、アプリとは別に組み立てたファイルと比べて確認します。

`ViewerViewModel.ConfirmDeletion`と`MoveToRecycleBin`は、検証で必ず差し替えてください。差し替えないと確認のダイアログで止まるか、利用者のごみ箱にファイルが送られます。`ViewerWindow`のコンストラクターが確認のダイアログを設定し直すため、検証ではウィンドウを作った後に差し替えます。

## Windowsの画像関連付け

「プログラムから開く」の候補登録と、既定のアプリの変更は別の処理です。新しい関連付け保護が有効なWindowsでは、UserChoiceのハッシュ登録だけでは変更できず、Windows設定画面の自動操作を使います。

既定のアプリを変更するのは、インストーラーで明示的に選択した形式だけです。サイレントインストールでは変更しません。`CheckAssociations.ps1`は静的検証なので、実際のWindowsで既定のアプリが変わることまでは確認しません。
