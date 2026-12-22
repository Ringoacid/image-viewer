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

アプリの表示名は「アニメーション画像ビューアー」（英語は「Animated Image Viewer」）で、`AppInfo`にまとめています。実行ファイル、設定の保存先、レジストリ、常駐の通信の名前などの識別子は、旧名の`ImageViewer`／`Image Viewer`のままです（理由と一覧は`docs/DISTRIBUTION.md`）。

XAMLのpack URIには、名前空間ではなくアセンブリ名を使います。たとえばテーマの参照先は`pack://application:,,,/ImageViewer;component/Themes/ViewerTheme.xaml`です。

## WPFの画面と検証

`tests/ViewerChecks`は`App`を生成せずにウィンドウを作ります。テーマを`App.xaml`だけで読み込むと検証時にリソースを解決できないため、各ビューアウィンドウで読み込んでください。

倍率100%は、画像の1ピクセルを1 DIPで表示します。Windowsのディスプレイ拡大率によって、物理ピクセルとの比率は変わります。フルスクリーンには物理ピクセル単位のモニター全域を使うため、WPFのDIP座標やタスクバーを除いた作業領域と混同しないでください。

## 日本語パスと設定ファイル

OpenCVに日本語パスをそのまま渡すと、画像を読み込めない場合があります。`OpenCvWpfHelper.LoadImage`は8.3形式のショートパスで読み込み、失敗時は`File.ReadAllBytes`と`Cv2.ImDecode`を使います。Windowsの文字コードにない文字がパスに残ると、OpenCvSharpは画像を開く前に`ArgumentException`を投げるため、これも失敗として扱います。アニメーションGIF/WebPの読み込みにはSkiaSharpを使用しています。

OpenCVは`ImreadModes.Unchanged`で読むとEXIFの向きを無視し、それ以外のモードではアルファチャンネルを読み込みません。そのため`OpenCvWpfHelper.GetReadMode`では、アルファチャンネルを持たないJPEGだけを、向きを適用するモードで読みます。JPEGかどうかは、拡張子ではなく先頭のデータで判断します。

## フォルダー内の並び順

前後の画像の順は、同じフォルダーを表示しているエクスプローラーの窓から読みます（`ExplorerViewOrder`）。シェルの窓はSTAから扱う必要があるため専用のスレッドで読み、2秒で応答がなければファイル名の自然順に戻します。1万ファイルで約0.2秒かかり、フォルダーの列挙と並行して読みます。合成は`DirectoryImageCatalog.ApplyViewOrder`で行います。検索結果やライブラリのようにフォルダー以外を表示している窓は、開いたファイルをフルパスで照合し、選択しているときだけ使います。その場合はフォルダーの画像と合成せず、検索結果の画像だけを表示順に並べるため、一覧が複数のフォルダーにまたがります（`DirectoryImageCatalog.FromView`）。実際の窓で確かめたのは検索結果だけで、ライブラリやギャラリーは同じ規則で動く想定です。並び順の検証だけが`ViewerViewModel.ReadExplorerOrder`を差し替え、ほかの検証は一時フォルダーを表示する窓がないため自然順になります。

## 配布物から外すファイル

`Directory.Build.targets`で、`libSkiaSharp.pdb`と`opencv_videoio_ffmpeg*.dll`を出力から外しています。どちらも静止画の読み込みには使われません。検証プロジェクトも同じ構成で実行するよう、リポジトリ全体に適用しています。

ビューアの設定は`%LOCALAPPDATA%/ImageViewer/settings.json`に保存します。検証では一時フォルダーの設定ファイルを使い、通常のユーザー設定へ書き込まないでください。

## 文字認識（OCR）

モデルはPP-OCRv6のsmall（既定）、tiny（日本語非対応）、mediumと、PaddleOCR-VL-1.6から選びます（`OcrModelKind`、`OcrModelOption`）。どのファイルも配布物に含めず、利用者がダウンロードを選んだときだけ`Helpers/Ocr/OcrPackage.cs`で、モデルごとのフォルダーへ取得します。プロジェクトが参照するのは`Microsoft.ML.OnnxRuntime.Managed`だけです。`release.ps1`は、配布物に`onnxruntime*.dll`か`DirectML.dll`が入っていると中止します。

マネージド側のバージョンは、取得するネイティブDLLと同じ1.24.4に固定しています。DirectML版のネイティブDLLは1.24.4が最新です。構成を変えるときは、`OcrPackage`のフォルダー名（`*VersionName`）、URL、取り出した後のファイルのSHA-256とサイズをまとめて更新してください。smallのファイル名は1.5以前と同じ`PP-OCRv6_*_small.onnx`で、既存の導入をそのまま使います。

System32にも古い`DirectML.dll`があります。`OcrNativeLibrary`は、ONNX RuntimeのAPIを使う前に、取得した`DirectML.dll`と`onnxruntime.dll`をフルパスで読み込みます。PP-OCRv6の各フォルダーには同じDLLが入っているため、モデルを切り替えても最初に読み込んだものを使い続けます。

PaddleOCR-VL-1.6は、コミュニティによるQ4_K_MのGGUFを、llama.cppのVulkan版（b12503）の`llama-cli.exe`で別プロセスとして実行します（`PaddleOcrVl16Engine`）。ZIPはSHA-256で照合し、`llama-cli`の実行に必要なファイルだけを取り出して、ZIP自体は残しません。GPUは起動時の`--list-devices`で調べ、Vulkanのデバイスがないときや、GPUでの実行に失敗したときはCPUで実行します。1枚の画像につき`OCR:`と`Spotting:`の2回を実行します（GPUでは並行、CPUでは順に実行）。`Spotting:`は文字列の後ろに、行の四隅の座標を0〜1000の特殊トークン（`<|LOC_123|>`）で出力するため、`--special`を付けます。Spottingの文字列は文字の抜けや字体の取り違えがOCRより多いので、行を文字列の近さで対応付け、文字列にはOCRの結果を使います（`PaddleOcrVl16Engine.MergeLines`）。行の中の文字の位置はモデルから得られないため、全角を1、半角を0.5の幅として割り振ります。縦書きの枠は、モデルの出力が下端で短めになることがあります。llama.cppの実行にはVisual C++ 再頒布可能パッケージ（x64）が必要です。

前処理と後処理は、比較実験で使ったRapidOCR 3.9.2とPaddleOCR 3.7の既定値に合わせています。変更したときは、`artifacts/ocr-benchmark/`（Git管理外）の画像とPythonの結果で一致を確認してください。ただし行の並び順だけは意図的に変えています。縦書きが多い画像では、右の列から並べます（`PaddleOcrEngine.OrderVerticalLines`）。そのため`vertical_*`の5枚は、行の内容が同じでも順番が異なります。

画像の上での文字選択は、CTCで各文字が続いた時刻の中央を文字の位置として使います（`OcrTextLine.GlyphCenters`）。座標と文字列の位置の対応は`OcrTextLayout`にまとめています。ViewerChecksはネットワークに出ず、文字認識のファイルは設定ファイルと同じフォルダーの`ocr`に置きます。

## 回転の保存とごみ箱

表示中の向きは`ImageOrientation`で表し、先に左右反転してから時計回りに回転します。JPEGの保存は画素を再圧縮せず、EXIFのOrientationだけを書き換えます（`ImageFileOrientation`）。OpenCVもこの向きを適用して表示するため、保存後に開き直しても見た目は変わりません。PNGはWICで保存し直し、元のファイルの補助チャンクを引き継ぎます。TIFFはWICでメタデータを写し、読み直して構造以外の項目がすべて残っているかを確かめます（`FindMissingMetadata`）。GIFとAPNGは画素の値をそのまま並べ替え、LZWとPNGのフィルターは自前で処理します。WebPはSkiaSharpで保存し直し、アニメーションは1フレームずつ合成して書き出します。OpenCVはメタデータを書き出しません。EXRは、配布されているOpenCvSharpでは読み書きが無効なので、対応形式に含めません。

保存するかどうかは`OrientationSaveOptions`で決め、設定により保存しなかった場合は`OrientationSaveSkippedException`で理由を返します。形式ごとの保存は`tests/ViewerChecks/FileActionChecks.Formats.cs`で、アプリとは別に組み立てたファイルと比べて確認します。

`ViewerViewModel.ConfirmDeletion`と`MoveToRecycleBin`は、検証で必ず差し替えてください。差し替えないと確認のダイアログで止まるか、利用者のごみ箱にファイルが送られます。保存中にウィンドウを閉じたときは、`PendingOrientationSaves`が背景で保存を続け、`App`の終了時に待ちます（常駐中のほかのウィンドウを止めないためです）。`App`を作らない検証では、これまでどおり閉じるときに待ちます。

`ViewerWindow`のコンストラクターが確認のダイアログを設定し直すため、検証ではウィンドウを作った後に差し替えます。

## 常駐（起動の高速化）

設定の`ResidentMode`をオンにすると、最後のウィンドウを閉じてもプロセスを残します（`Helpers/Resident/`）。既定はオフで、オフのときはこれまでどおり最後のウィンドウを閉じると終了します。入口は`Program.Main`で、`StartupObject`に指定しています。WPFの`App`を作る前に`ResidentProtocol.TryForward`で、常駐中のプロセスだけが持つ名前付きミューテックスの有無を確かめ、あれば名前付きパイプでフルパスを渡して終了します。常駐していなければミューテックスを調べるだけなので、通常の起動に待ち時間は加わりません。`--`で始まる引数（関連付けの変更など）は転送せず、通常の起動処理に任せます。転送しなかったときは、`StartupImageDecode`が渡された画像のデコードを背景で始め、WPFとウィンドウの準備と並行させます（常駐なしの起動で約0.25〜0.5秒短くなります）。最初に開く画像が同じで、ファイルが変わっていないときだけ使います。

常駐側は、要求のたびに`ViewerWindow`を新しく作ります（従来どおり、開くたびに別のウィンドウになります）。ウィンドウを閉じると画像もデコーダーも通常どおり解放され、すべて閉じて1.5秒たつと`ResidentService.TrimMemory`がGCとワーキングセットの縮小を行います。待機中にタイマーは動かしません。通知領域のアイコンは`Shell_NotifyIcon`を直接呼びます。受け口は非表示のトップレベルウィンドウで、メッセージ専用ウィンドウにはしません（`TaskbarCreated`や、インストーラーの再起動マネージャーからの`WM_ENDSESSION`が届かないためです）（Windows Formsを参照すると、ImplicitUsingsで型が衝突するためです）。サインイン時の自動起動は、設定画面で利用者が切り替えたときだけ、HKCUのRunに`ImageViewer.exe --resident`を登録または削除します。`dotnet run`など別の実行ファイルからは登録しません。

`KeepOcrModelLoaded`をオンにすると、PP-OCRのエンジン（ONNX Runtimeのセッション）を`OcrEngineCache`に預け、次のウィンドウが引き継ぎます。常駐の開始時と設定の変更時には、背景で先読みします。PaddleOCR-VLは別プロセスで実行するため対象外です。検証（`--resident`）は、通信の名前とレジストリのキーを検証専用に差し替えるので、実際に常駐しているアプリや利用者の設定には触れません。設定は`ViewerSettingsStore.Update`で読み直し、変えた項目だけを書き換えます。各ウィンドウが持つ値は読み込んだ時点の写しなので、全体を`Save`で書き戻さないでください。画像ファイルを上書き・削除する直前と設定画面を開くときは、`ViewerViewModel.RefreshSettings`でほかのウィンドウの変更を反映します。

## Windowsの画像関連付け

「プログラムから開く」の候補登録と、既定のアプリの変更は別の処理です。新しい関連付け保護が有効なWindowsでは、UserChoiceのハッシュ登録だけでは変更できず、Windows設定画面の自動操作を使います。

既定のアプリを変更するのは、インストーラーで明示的に選択した形式だけです。サイレントインストールでは変更しません。`CheckAssociations.ps1`は静的検証なので、実際のWindowsで既定のアプリが変わることまでは確認しません。

## アプリの更新のスクリプト

更新は、終了したアプリに代わって Windows PowerShell 5.1 のスクリプトが適用します（`Helpers/Update/AppUpdateService.Scripts.cs`）。スクリプトへ渡す文字列は、必ず`AppendScriptVariable`（Base64）で書いてください。検証は、値を変えても Base64 以外の部分が変わらないことを確かめます。

ポータブル版は、アプリのフォルダーの`.update`へ新しいファイルを写し終えてから入れ替えます。入れ替えの前に`journal.txt`（記録）、`restore.ps1`、「更新を元に戻す.cmd」を置き、終わると記録を最初に消します。記録が残っていれば途中で止まったと判断し、`Program.Main`が`InterruptedUpdate.TryRestore`で元に戻してから開き直します。記録には、新しいファイルと元のファイルの大きさと日時も書きます。止まった後に利用者がZIPを上書きで展開し、ファイルがすべて入れ直されていれば、元に戻さずに今のファイルを使います（`Test-Reinstalled`）。`.update/lock`を開いたままのプロセスがある間は、更新か復元の最中とみなします。スクリプトを単体で動かす検証では、`showMessages: false`を渡してください。渡さないと、確認のダイアログで止まることがあります。

## Microsoft Store 版（MSIX）

`-p:Distribution=Store`でビルドすると`STORE_BUILD`が定義され、`AppEdition.IsStore`が真になります。`Helpers/Associations/`はソースごと外し、GitHub Releasesの更新確認は`AppEdition`で止めます。常駐の通信の名前も`ImageViewer.Store.*`に変えます。サインイン時の常駐は、HKCUのRunの代わりにMSIXのスタートアップ タスク（`StoreStartupTask`）を使い、その起動では引数を`--resident`に置き換えます（`Program.Main`）。MSIXは`packaging/msix/build-msix.ps1`で作ります（`dist/msix/`）。ViewerChecksは通常の構成だけで実行します。違いと手順は`docs/DISTRIBUTION.md`にまとめています。

## README のアニメーション WebP

画面を録画せず、`tools/DemoRecorder`がアプリ本体の`ViewerWindow`を画面の外で動かし、中身を`RenderTargetBitmap`でコマにして作ります。`docs/media/record-demos.ps1`が、サンプル画像の作成、録画（MP4）、WebP への変換までを行います（手順と制限は`docs/media/README.md`）。`DemoRecorder`は`InternalsVisibleTo`で`ImageViewer`の内部に触れ、クリップボードへの書き込みは`ViewerViewModel.SetClipboardTextAction`で差し替えます。画面が変わったら、`record-demos.ps1`を実行して WebP を撮り直してください。
