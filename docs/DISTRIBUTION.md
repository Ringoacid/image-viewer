# 配り方のメモ

2026-12-21 時点の比較と、手元で MSIX を作って確かめる手順です。

## 3 つの配り方の比較

| | (a) Microsoft Store（MSIX） | (b) GitHub Releases ＋ winget | (c) 両方 |
| --- | --- | --- | --- |
| 一般の人が警告なしに入れられるか | ◎ Microsoft が署名し直すので、SmartScreen の警告は出ない | △ 署名なしの exe をブラウザーで落とすと SmartScreen の確認が出る。winget から入れれば出にくい。SignPath Foundation の署名が通れば改善する | ◎ 一般の人には Store を案内できる |
| 手間（最初） | Partner Center の登録（個人は無料）、名前の予約、掲載文・スクリーンショット・プライバシーポリシー、審査（数日） | リポジトリを公開し、Release を作る（今の `release.ps1` のまま）。winget は microsoft/winget-pkgs に PR を出す | 両方 |
| 手間（更新のたび） | MSIX を作って Partner Center へ上げ、審査を待つ | Release を作り、winget のマニフェストを更新（wingetcreate などで半自動にできる） | 両方。ただし同じ版のビルドから作れる |
| 更新の届け方 | Store が自動で届ける | アプリの更新確認（GitHub Releases）と `winget upgrade` | それぞれの仕組みで届く |
| 機能 | 既定のアプリの自動変更と、アプリ内の更新確認を外す。サインイン時の自動起動も外す | すべて使える | GitHub 版はすべて、Store 版は一部を外す |

### Store 版で外す機能

`-p:Distribution=Store` でビルドすると `STORE_BUILD` が定義されます（`ImageViewer/AppEdition.cs`）。

| 機能 | GitHub 版 | Store 版 | 理由 |
| --- | --- | --- | --- |
| 既定のアプリの変更（UserChoice のハッシュ、設定画面の自動操作） | あり | ソースごと外す | Store の決まりに合わない。Store 版は MSIX のマニフェストで形式を登録し、利用者が Windows の設定で選ぶ |
| GitHub Releases を見る更新確認とインストール | あり | 外す（設定の「アプリの更新」も隠す） | 更新は Store が届ける。アプリが自分を書き換えるのは Store の決まりに合わない |
| サインイン時の自動起動（HKCU の Run） | あり | 外す（常駐そのものは使える） | MSIX ではレジストリへの書き込みが仮想化され、Run に書いても効かない。Store 版で入れるなら `windows.startupTask` を使う |
| 常駐の通信の名前 | `ImageViewer.Resident.*` | `ImageViewer.Store.Resident.*` | 両方を入れても、互いの常駐プロセスへ渡さない |

### Store に出す前に確かめること（未解決）

- **文字認識の DLL と実行ファイルをダウンロードして使う点**: Store 版も、ONNX Runtime・DirectML の DLL と llama.cpp の `llama-cli.exe` を、使うときにダウンロードします。Microsoft Store Policy 10.2.2 は、審査の後にコードを取り込んで機能を変えることを制限しています（条文の当てはまり方は未確認）。説明どおりの機能のための部品なので通る見込みはありますが、審査で指摘されたら、PP-OCRv6 用の DLL（約 40 MB）を MSIX に同梱し、PaddleOCR-VL は Store 版では外す、などの対応が要ります。
- **画面が日本語だけ**: 英語の掲載文には「画面は日本語」と書いています（[store/listing.md](store/listing.md)）。英語圏にも出すかどうかは、オーナーが決めます。

## おすすめ

**(c) 両方。一般の人には Store 版を案内し、GitHub 版（Releases ＋ winget）はすべての機能を使いたい人とソースを見たい人に向ける。**

- 一般の人が警告なしに入れられるのは、日本の個人では Store だけです（Azure Trusted Signing は使えず、OV 証明書は高くてすぐには警告が消えない）。
- GitHub 版は今の仕組み（`release.ps1`、インストーラー、アプリ内の更新確認）がそのまま使えます。リポジトリを公開すれば、アプリ内の更新確認も gh なしで動きます。
- 同じソースから `Distribution` を切り替えて作るので、二重の保守は小さく済みます。
- 進め方は、①リポジトリを公開して GitHub Releases に出す → ②winget に出す → ③Store に出す、の順が手堅いです。①が先なら、Store のプライバシーポリシーとサポートの URL に GitHub のページを使えます。SignPath Foundation への申し込みは、公開して GitHub Actions でビルドするようにした後にできます。

## 手元で MSIX を作って入れる

Windows SDK（`makeappx.exe`、`makepri.exe`、`signtool.exe`）が必要です。

```powershell
./packaging/msix/build-msix.ps1 -SignWithTestCertificate
```

`dist/msix/ImageViewer-store-x64.msix` と、仮の証明書 `dist/msix/ImageViewer-local-test.cer` ができます。仮の証明書は、現在のユーザーの「個人」ストアに `CN=ImageViewer Local Test` として作ります。

入れ方は 2 つあります。

1. **署名したパッケージを入れる**（管理者の権限が要る）: `.cer` を「ローカル コンピューター」の「信頼されたユーザー」（TrustedPeople）に入れてから、`Add-AppxPackage dist\msix\ImageViewer-store-x64.msix`。現在のユーザーのストアに入れただけでは、0x800B0109 で失敗します。
2. **開発者モードで登録する**（管理者の権限は要らない）: `Add-AppxPackage -Register dist\msix\layout\AppxManifest.xml`。中身は 1 と同じです。

外すときは `Get-AppxPackage ImageViewer.LocalTest | Remove-AppxPackage`。仮の証明書は `certmgr.msc` などで消してください。

Store に出すときは、Partner Center の「製品 ID」の画面にある値を渡して作り、署名はしません（Microsoft が署名します）。

```powershell
./packaging/msix/build-msix.ps1 -IdentityName '<Package/Identity/Name>' -Publisher 'CN=<Package/Identity/Publisher>' `
    -PublisherDisplayName '<Package/Properties/PublisherDisplayName>' -DisplayName '<予約したアプリ名>'
```

ロゴの PNG は `packaging/msix/Assets/` にあります。アイコン（`ImageViewer/Assets/app.svg`）を変えたら `python -I packaging/msix/render-assets.py` で作り直します（Microsoft Edge と Pillow を使います）。
