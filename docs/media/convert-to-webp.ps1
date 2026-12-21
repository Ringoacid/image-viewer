<#
.SYNOPSIS
  画面録画の MP4 を、README に置くアニメーション WebP に変換します。

.DESCRIPTION
  ffmpeg で、幅 960 px 前後、15〜20 fps、ループ再生のアニメーション WebP を作ります。
  1 本あたりの大きさが -MaxSizeMB（既定 5 MB）に収まるまで、画質、フレームレート、幅の順に下げて作り直します。
  最後の段階でも収まらないときは、いちばん小さかったものを残して警告します。
  音声は入れません。

  -InputPath にフォルダーを指定すると、その中の MP4 / MOV / MKV / WEBM をすべて変換します。
  出力のファイル名は、入力の名前の拡張子を .webp に替えたものです（01-animation.mp4 → 01-animation.webp）。

.EXAMPLE
  pwsh -NoProfile -File docs/media/convert-to-webp.ps1
  # 既定のフォルダー（ビデオ\animated-image-viewer-readme\recordings）の MP4 を、docs/media に変換します。

.EXAMPLE
  pwsh -NoProfile -File docs/media/convert-to-webp.ps1 -InputPath C:\path\to\01-animation.mp4 -StartSeconds 1.5 -DurationSeconds 10
  # 1.5 秒目から 10 秒だけを変換します。
#>
[CmdletBinding()]
param(
    # 変換する動画のファイルか、動画の入ったフォルダー
    [string]$InputPath = (Join-Path ([Environment]::GetFolderPath('MyVideos')) 'animated-image-viewer-readme\recordings'),
    # 出力先のフォルダー。既定はこのスクリプトと同じ docs/media
    [string]$OutputDir,
    # ffmpeg.exe の場所。省略すると C:\ffmpeg-master-latest-win64-gpl-shared\bin、次に PATH を探します
    [string]$FfmpegPath,
    # 出力の幅（px）。元の動画より大きくはしません
    [ValidateRange(320, 1920)][int]$Width = 960,
    # フレームレート（15〜20）
    [ValidateRange(15, 20)][int]$Fps = 15,
    # 1 本あたりの大きさの目安（MB）
    [ValidateRange(1, 100)][double]$MaxSizeMB = 5,
    # 先頭から切り落とす秒数
    [double]$StartSeconds = 0,
    # 変換する長さ（秒）。0 なら最後まで
    [double]$DurationSeconds = 0,
    # 同じ名前の WebP があっても上書きする
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
if (-not $OutputDir) { $OutputDir = Split-Path -Parent $MyInvocation.MyCommand.Path }

function Find-Ffmpeg {
    param([string]$Explicit)
    if ($Explicit) {
        if (-not (Test-Path -LiteralPath $Explicit)) { throw "ffmpeg が見つかりません: $Explicit" }
        return (Resolve-Path -LiteralPath $Explicit).Path
    }
    $default = 'C:\ffmpeg-master-latest-win64-gpl-shared\bin\ffmpeg.exe'
    if (Test-Path -LiteralPath $default) { return $default }
    $cmd = Get-Command ffmpeg -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw 'ffmpeg が見つかりません。-FfmpegPath で ffmpeg.exe の場所を指定してください。'
}

# 画質、フレームレート、幅の順に下げていく段階。先頭が、指定どおりの設定です
function Get-Ladder {
    param([int]$Fps, [int]$Width)
    $low = [Math]::Min($Fps, 15)
    $narrow = [Math]::Min($Width, 800)
    $steps = @(
        @{ Quality = 90; Fps = $Fps; Width = $Width },
        @{ Quality = 80; Fps = $Fps; Width = $Width },
        @{ Quality = 70; Fps = $Fps; Width = $Width },
        @{ Quality = 60; Fps = $Fps; Width = $Width },
        @{ Quality = 50; Fps = $Fps; Width = $Width },
        @{ Quality = 50; Fps = $low; Width = $Width },
        @{ Quality = 40; Fps = $low; Width = $Width },
        @{ Quality = 45; Fps = $low; Width = $narrow },
        @{ Quality = 35; Fps = $low; Width = $narrow }
    )
    # 設定が同じ段階は 1 回だけ試す
    $seen = @{}
    foreach ($step in $steps) {
        $key = "$($step.Quality)-$($step.Fps)-$($step.Width)"
        if (-not $seen.ContainsKey($key)) { $seen[$key] = $true; $step }
    }
}

function Convert-One {
    param([string]$Source, [string]$Destination, [string]$Ffmpeg)

    $limit = [long]($MaxSizeMB * 1MB)
    $temp = [IO.Path]::Combine([IO.Path]::GetTempPath(), 'aiv-webp-' + [Guid]::NewGuid().ToString('N') + '.webp')
    $best = $null
    try {
        foreach ($step in (Get-Ladder -Fps $Fps -Width $Width)) {
            $filter = "fps=$($step.Fps),scale='min($($step.Width),iw)':-2:flags=lanczos"
            $ffArgs = @('-hide_banner', '-loglevel', 'error', '-nostdin', '-y')
            if ($StartSeconds -gt 0) { $ffArgs += @('-ss', $StartSeconds.ToString([Globalization.CultureInfo]::InvariantCulture)) }
            $ffArgs += @('-i', $Source)
            if ($DurationSeconds -gt 0) { $ffArgs += @('-t', $DurationSeconds.ToString([Globalization.CultureInfo]::InvariantCulture)) }
            $ffArgs += @(
                '-an', '-vf', $filter,
                '-c:v', 'libwebp_anim', '-lossless', '0', '-quality', "$($step.Quality)",
                '-compression_level', '6', '-loop', '0',
                $temp
            )
            & $Ffmpeg @ffArgs
            if ($LASTEXITCODE -ne 0) { throw "ffmpeg が失敗しました（終了コード $LASTEXITCODE）: $Source" }

            $size = (Get-Item -LiteralPath $temp).Length
            Write-Host ("  quality {0,2}  {1,2} fps  幅 {2,4}  →  {3:N2} MB" -f $step.Quality, $step.Fps, $step.Width, ($size / 1MB))
            if ($null -eq $best -or $size -lt $best.Size) {
                $keep = $temp + '.best'
                Copy-Item -LiteralPath $temp -Destination $keep -Force
                $best = @{ Size = $size; Path = $keep; Step = $step }
            }
            if ($size -le $limit) { break }
        }
        Move-Item -LiteralPath $best.Path -Destination $Destination -Force
        $mb = $best.Size / 1MB
        if ($best.Size -gt $limit) {
            Write-Warning ("{0}: {1:N2} MB で、目安の {2} MB に収まりませんでした。録画を短くするか、-DurationSeconds で切り詰めてください。" -f $Destination, $mb, $MaxSizeMB)
        }
        else {
            Write-Host ("OK  {0}  ({1:N2} MB)" -f $Destination, $mb)
        }
    }
    finally {
        Remove-Item -LiteralPath $temp, ($temp + '.best') -Force -ErrorAction SilentlyContinue
    }
}

$ffmpeg = Find-Ffmpeg -Explicit $FfmpegPath
if (-not (Test-Path -LiteralPath $InputPath)) { throw "入力が見つかりません: $InputPath" }
$item = Get-Item -LiteralPath $InputPath
if ($item.PSIsContainer) {
    $sources = @(Get-ChildItem -LiteralPath $item.FullName -File | Where-Object { $_.Extension -match '^\.(mp4|mov|mkv|webm)$' } | Sort-Object Name)
    if ($sources.Count -eq 0) { throw "動画（mp4 / mov / mkv / webm）がありません: $($item.FullName)" }
}
else {
    $sources = @($item)
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
foreach ($source in $sources) {
    $destination = Join-Path $OutputDir ([IO.Path]::GetFileNameWithoutExtension($source.Name) + '.webp')
    if ((Test-Path -LiteralPath $destination) -and -not $Force) {
        Write-Warning "既にあるので飛ばします（上書きするには -Force）: $destination"
        continue
    }
    Write-Host "変換: $($source.Name)"
    Convert-One -Source $source.FullName -Destination $destination -Ffmpeg $ffmpeg
}
