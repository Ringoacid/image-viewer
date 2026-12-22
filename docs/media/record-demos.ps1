<#
.SYNOPSIS
  README のアニメーション WebP を、画面を録画せずに作り直します（コマンド 1 つ）。

.DESCRIPTION
  次の順に行います。
    1. サンプル画像を作ります（docs/media/make-recording-samples.py。作業フォルダーの samples に、なければ作ります）。
    2. tools/DemoRecorder で、アプリ本体のウィンドウを画面の外で動かし、中身をコマとして描き出して MP4 にします。
       デスクトップ、通知、ほかのウィンドウは映りません。設定は作業フォルダーのものを使うので、利用者の設定、
       クリップボード、ごみ箱には触れません。文字認識のモデルは、初回だけ作業フォルダーへ取得します（約 47 MB）。
    3. MP4 を、幅 960 px、15 fps のループするアニメーション WebP にして、docs/media に書きます（convert-to-webp.ps1）。

  アプリの画面を変えた版でも、同じコマンドで撮り直せます。録画は実時間で動くため、実行中に重い処理をするとコマが粗くなります。

.EXAMPLE
  powershell -NoProfile -File docs/media/record-demos.ps1
  # 全場面を撮り直します。

.EXAMPLE
  powershell -NoProfile -File docs/media/record-demos.ps1 -Scenes 1,4
  # 場面 1（アニメーション）と場面 4（文字認識）だけを撮り直します。
#>
[CmdletBinding()]
param(
    # 作業フォルダー（サンプル画像、設定、文字認識のモデル、コマ、MP4 を置く）。Git の管理外の artifacts\demo が既定です
    [string]$WorkDir,
    # 撮る場面の番号（省略すると全部）。1 アニメーション、2 大きな画像、3 フォルダー、4 文字認識、5 拡大と全画面
    [int[]]$Scenes,
    # ffmpeg.exe の場所。省略すると C:\ffmpeg-master-latest-win64-gpl-shared\bin、次に PATH を探します
    [string]$FfmpegPath,
    # サンプル画像を作り直す
    [switch]$RegenerateSamples,
    # MP4 まで作り、WebP への変換をしない
    [switch]$SkipConvert
)

$ErrorActionPreference = 'Stop'
$scriptDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent (Split-Path -Parent $scriptDirectory)
if (-not $WorkDir) { $WorkDir = Join-Path $repo 'artifacts\demo' }
$samples = Join-Path $WorkDir 'samples'
$recordings = Join-Path $WorkDir 'recordings'

function Invoke-Native {
    param([string]$FilePath, [string[]]$Arguments)
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$FilePath が失敗しました（終了コード $LASTEXITCODE）" }
}

# 1. サンプル画像
if ($RegenerateSamples -or -not (Test-Path -LiteralPath (Join-Path $samples 'large\large-8000x6000.jpg'))) {
    Write-Host '== サンプル画像を作ります'
    $python = (Get-Command python -ErrorAction SilentlyContinue)
    if (-not $python) { $python = (Get-Command py -ErrorAction SilentlyContinue) }
    if (-not $python) { throw 'Python が見つかりません。Python 3 と Pillow、NumPy を用意してください。' }
    $pythonArgs = @('-I', (Join-Path $scriptDirectory 'make-recording-samples.py'), $samples, '--jpg-only')
    if ($python.Name -eq 'py.exe') { $pythonArgs = @('-3') + $pythonArgs }
    Invoke-Native $python.Source $pythonArgs
}

# 2. デモ録画（MP4）
Write-Host '== アプリを画面の外で動かして録画します'
$recorderArgs = @('run', '--project', (Join-Path $repo 'tools\DemoRecorder\DemoRecorder.csproj'), '-c', 'Release', '--',
    '--samples', $samples, '--work', $WorkDir, '--out', $recordings)
if ($Scenes) { $recorderArgs += @('--scenes', ($Scenes -join ',')) }
if ($FfmpegPath) { $recorderArgs += @('--ffmpeg', $FfmpegPath) }
Invoke-Native 'dotnet' $recorderArgs

# 3. アニメーション WebP
if ($SkipConvert) { Write-Host "MP4 を書きました: $recordings"; return }
Write-Host '== アニメーション WebP に変換します'
$convert = Join-Path $scriptDirectory 'convert-to-webp.ps1'
$convertArgs = @{ OutputDir = $scriptDirectory; Force = $true }
if ($FfmpegPath) { $convertArgs.FfmpegPath = $FfmpegPath }
if ($Scenes) {
    foreach ($mp4 in (Get-ChildItem -LiteralPath $recordings -Filter '*.mp4' | Where-Object { $Scenes -contains [int]($_.Name.Substring(0, 2)) })) {
        & $convert -InputPath $mp4.FullName @convertArgs
    }
}
else {
    & $convert -InputPath $recordings @convertArgs
}
Write-Host "できた WebP は $scriptDirectory にあります。README のコメントを外すと表示されます。"
