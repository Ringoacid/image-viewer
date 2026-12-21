[CmdletBinding()]
param (
    # Store に出すときは、Partner Center の「製品 ID」の画面にある値を指定します。既定値は手元の確認用です。
    [string]$IdentityName = 'ImageViewer.LocalTest',
    [string]$Publisher = 'CN=ImageViewer Local Test',
    [string]$PublisherDisplayName = 'Ringoacid',
    # 空のときは Strings/<言語>/Resources.resw の名前（アニメーション画像ビューアー / Animated Image Viewer）を使います。
    # 手元の確認で、インストール済みのほかのアプリと見分けたいときだけ指定します。
    [string]$DisplayName,
    # 手元の仮の証明書で署名します（Store に出すパッケージは署名しなくてよく、Microsoft が署名し直します）。
    [switch]$SignWithTestCertificate,
    [string]$SdkBinPath
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$projectPath = Join-Path $root 'ImageViewer\ImageViewer.csproj'
$outputRoot = Join-Path $root 'dist\msix'
$layoutPath = Join-Path $outputRoot 'layout'
$packagePath = Join-Path $outputRoot 'ImageViewer-store-x64.msix'

# Windows SDK の makeappx / makepri / signtool を探します。
if (-not $SdkBinPath) {
    $kits = 'C:\Program Files (x86)\Windows Kits\10\bin'
    $SdkBinPath = Get-ChildItem -LiteralPath $kits -Directory |
        Where-Object { $_.Name -match '^10\.' -and (Test-Path (Join-Path $_.FullName 'x64\makeappx.exe')) } |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 |
        ForEach-Object { Join-Path $_.FullName 'x64' }
    if (-not $SdkBinPath) { throw 'Windows SDK (makeappx.exe) not found.' }
}
$makeappx = Join-Path $SdkBinPath 'makeappx.exe'
$makepri = Join-Path $SdkBinPath 'makepri.exe'
$signtool = Join-Path $SdkBinPath 'signtool.exe'

# バージョンは csproj の FileVersion を使います。Store では 4 つ目の数字は 0 にする決まりです。
[xml]$project = Get-Content -LiteralPath $projectPath -Raw
$fileVersion = [version](@($project.Project.PropertyGroup.FileVersion) | Where-Object { $_ } | Select-Object -First 1)
$version = "$($fileVersion.Major).$($fileVersion.Minor).$($fileVersion.Build).0"

if (Test-Path -LiteralPath $outputRoot) { Remove-Item -LiteralPath $outputRoot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $layoutPath | Out-Null

# Store 版の構成（関連付けの自動変更と自前の更新確認を外したもの）で、ランタイムを同梱して発行します。
dotnet publish $projectPath -c Release -r win-x64 --self-contained true -p:Distribution=Store -o $layoutPath
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

$ocrNativeFiles = Get-ChildItem -LiteralPath $layoutPath -Recurse -File |
    Where-Object { $_.Name -like 'onnxruntime*.dll' -or $_.Name -eq 'DirectML.dll' }
if ($ocrNativeFiles) { throw "OCR native files must not be packaged: $($ocrNativeFiles.Name -join ', ')" }
if (Test-Path -LiteralPath (Join-Path $layoutPath 'ThirdPartySources\UserChoiceHash.cs')) {
    throw 'The Store package must not contain the association code.'
}

# 対応する拡張子は、アプリが一覧に使うものと同じにします。
$catalog = Get-Content -LiteralPath (Join-Path $root 'ImageViewer\Helpers\DirectoryImageCatalog.cs') -Raw
$block = [regex]::Match($catalog, 'Extensions\s*\{\s*get;\s*\}\s*=\s*Array\.AsReadOnly\(new\[\]\s*\{(?<list>[^}]*)\}')
if (-not $block.Success) { throw 'Could not read the extension list from DirectoryImageCatalog.cs.' }
$extensions = [regex]::Matches($block.Groups['list'].Value, '"(\.[a-z0-9]+)"') | ForEach-Object { $_.Groups[1].Value }
if ($extensions.Count -lt 10) { throw 'Unexpected extension list.' }
$fileTypes = ($extensions | ForEach-Object { "              <uap:FileType>$_</uap:FileType>" }) -join "`r`n"

function ConvertTo-XmlText([string]$value) { [Security.SecurityElement]::Escape($value) }
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'AppxManifest.template.xml') -Raw -Encoding utf8
$replacements = [ordered]@{
    '{{IdentityName}}' = ConvertTo-XmlText $IdentityName
    '{{Publisher}}' = ConvertTo-XmlText $Publisher
    '{{PublisherDisplayName}}' = ConvertTo-XmlText $PublisherDisplayName
    '{{DisplayName}}' = if ($DisplayName) { ConvertTo-XmlText $DisplayName } else { 'ms-resource:AppDisplayName' }
    '{{Description}}' = 'ms-resource:AppDescription'
    '{{StartupTaskDisplayName}}' = 'ms-resource:StartupTaskDisplayName'
    '{{Version}}' = $version
    '{{FileTypes}}' = $fileTypes
}
foreach ($key in $replacements.Keys) { $manifest = $manifest.Replace($key, $replacements[$key]) }
[IO.File]::WriteAllText((Join-Path $layoutPath 'AppxManifest.xml'), $manifest, [Text.UTF8Encoding]::new($false))

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Assets') -Destination (Join-Path $layoutPath 'Assets') -Recurse -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Strings') -Destination (Join-Path $layoutPath 'Strings') -Recurse -Force

# 拡大率ごとのロゴと、言語ごとの名前を選べるよう、resources.pri を作ります。
$priConfig = Join-Path $outputRoot 'priconfig.xml'
& $makepri createconfig /cf $priConfig /dq ja-JP_en-US /pv 10.0.0 /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'makepri createconfig failed.' }
& $makepri new /pr $layoutPath /cf $priConfig /mn (Join-Path $layoutPath 'AppxManifest.xml') /of (Join-Path $layoutPath 'resources.pri') /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'makepri new failed.' }
Remove-Item -LiteralPath $priConfig
# 文字列は resources.pri に入るので、元の .resw はパッケージに含めません。
Remove-Item -LiteralPath (Join-Path $layoutPath 'Strings') -Recurse -Force

& $makeappx pack /d $layoutPath /p $packagePath /o
if ($LASTEXITCODE -ne 0) { throw 'makeappx pack failed.' }

if ($SignWithTestCertificate) {
    # 手元の確認用の自己署名証明書です。現在のユーザーの「個人」ストアに作り、同じ発行者名なら使い回します。
    $cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $Publisher -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) } |
        Select-Object -First 1
    if (-not $cert) {
        $cert = New-SelfSignedCertificate -Type Custom -Subject $Publisher -KeyUsage DigitalSignature `
            -FriendlyName 'Animated Image Viewer MSIX local test' -CertStoreLocation Cert:\CurrentUser\My `
            -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}') -NotAfter (Get-Date).AddMonths(3)
    }
    & $signtool sign /fd SHA256 /sha1 $cert.Thumbprint /s My $packagePath
    if ($LASTEXITCODE -ne 0) { throw 'signtool sign failed.' }
    $cerPath = Join-Path $outputRoot 'ImageViewer-local-test.cer'
    Export-Certificate -Cert $cert -FilePath $cerPath | Out-Null
    Write-Host "Test certificate: $cerPath (thumbprint $($cert.Thumbprint))"
}

Write-Host "MSIX package: $packagePath (version $version)"
