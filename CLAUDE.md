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

`release.ps1`はローカルで配布物を生成します。バージョン更新、コミット、プッシュ、GitHubリリースの作成は行いません。インストーラーは`dist/ImageViewer-win-x64/`を取り込むため、通常のReleaseビルドだけでは生成できません。詳しい手順は[SKILL.md](SKILL.md)を参照してください。

## プロジェクト構成

ソースは`ImageViewer/`に置き、名前空間とアセンブリ名は`ImageViewer`を使用しています。ソリューションは`ImageViewer.sln`、プロジェクトは`ImageViewer/ImageViewer.csproj`です。起動画面は`ViewerWindow`です。

XAMLのpack URIには、名前空間ではなくアセンブリ名を使います。たとえばテーマの参照先は`pack://application:,,,/ImageViewer;component/Themes/ViewerTheme.xaml`です。

## WPFの画面と検証

`tests/ViewerChecks`は`App`を生成せずにウィンドウを作ります。テーマを`App.xaml`だけで読み込むと検証時にリソースを解決できないため、各ビューアウィンドウで読み込んでください。

倍率100%は、画像の1ピクセルを1 DIPで表示します。Windowsのディスプレイ拡大率によって、物理ピクセルとの比率は変わります。フルスクリーンには物理ピクセル単位のモニター全域を使うため、WPFのDIP座標やタスクバーを除いた作業領域と混同しないでください。

## 日本語パスと設定ファイル

OpenCVに日本語パスをそのまま渡すと、画像を読み込めない場合があります。`OpenCvWpfHelper.LoadImage`は8.3形式のショートパスで読み込み、失敗時は`File.ReadAllBytes`と`Cv2.ImDecode`を使います。アニメーションGIF/WebPの読み込みにはSkiaSharpを使用しています。

OpenCVは`ImreadModes.Unchanged`で読むとEXIFの向きを無視し、それ以外のモードではアルファチャンネルを読み込みません。そのため`OpenCvWpfHelper.GetReadMode`では、アルファチャンネルを持たないJPEGだけを、向きを適用するモードで読みます。

## 配布物から外すファイル

`Directory.Build.targets`で、`libSkiaSharp.pdb`と`opencv_videoio_ffmpeg*.dll`を出力から外しています。どちらも静止画の読み込みには使われません。検証プロジェクトも同じ構成で実行するよう、リポジトリ全体に適用しています。

ビューアの設定は`%LOCALAPPDATA%/ImageViewer/settings.json`に保存します。検証では一時フォルダーの設定ファイルを使い、通常のユーザー設定へ書き込まないでください。

## Windowsの画像関連付け

「プログラムから開く」の候補登録と、既定のアプリの変更は別の処理です。新しい関連付け保護が有効なWindowsでは、UserChoiceのハッシュ登録だけでは変更できず、Windows設定画面の自動操作を使います。

既定のアプリを変更するのは、インストーラーで明示的に選択した形式だけです。サイレントインストールでは変更しません。`CheckAssociations.ps1`は静的検証なので、実際のWindowsで既定のアプリが変わることまでは確認しません。
