[CmdletBinding()]
param (
    [switch]$BuildInstaller,
    [string]$IsccPath = 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
)

$ErrorActionPreference = 'Stop'
$projectPath = Join-Path $PSScriptRoot 'ImageViewer\ImageViewer.csproj'
$distributionPath = Join-Path $PSScriptRoot 'dist'
$publishPath = Join-Path $distributionPath 'ImageViewer-win-x64'
$archivePath = Join-Path $distributionPath 'ImageViewer-win-x64.zip'

# 前回の配布物に含まれていた不要なDLLや画像を残さないよう、出力先を作り直します。
$distributionRoot = [IO.Path]::GetFullPath($distributionPath)
$publishRoot = [IO.Path]::GetFullPath($publishPath)
if (-not $publishRoot.StartsWith($distributionRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Publish output must stay inside the distribution directory.'
}
if (Test-Path -LiteralPath $publishRoot) {
    Remove-Item -LiteralPath $publishRoot -Recurse -Force
}

# ランタイムを同梱し、展開するだけで起動できる配布物を生成します。
dotnet publish $projectPath -c Release -r win-x64 --self-contained true -o $publishPath
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

# 文字認識のネイティブ DLL は、利用者が選んだときだけ取得します。配布物に入っていたら中止します。
$ocrNativeFiles = Get-ChildItem -LiteralPath $publishPath -Recurse -File |
    Where-Object { $_.Name -like 'onnxruntime*.dll' -or $_.Name -eq 'DirectML.dll' }
if ($ocrNativeFiles) { throw "OCR native files must not be packaged: $($ocrNativeFiles.Name -join ', ')" }

Compress-Archive -LiteralPath $publishPath -DestinationPath $archivePath -Force
Write-Host "Portable package: $archivePath"

if ($BuildInstaller) {
    if (-not (Test-Path -LiteralPath $IsccPath)) { throw "Inno Setup not found: $IsccPath" }
    & $IsccPath (Join-Path $PSScriptRoot 'installer\ImageViewerSetup.iss')
    if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }
    Write-Host 'Installer: installer\output\ImageViewerSetup_1.3.1.0.exe'
}
