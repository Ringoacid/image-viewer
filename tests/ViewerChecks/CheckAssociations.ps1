[CmdletBinding()]
param (
    [string]$RepositoryRoot = (Join-Path $PSScriptRoot '..\..')
)

# インストーラーの登録先を静的に検証します。レジストリと既定のアプリを変更しません。
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repositoryPath = (Resolve-Path -LiteralPath $RepositoryRoot).Path
$installerPath = Join-Path $repositoryPath 'installer\ImageViewerSetup.iss'
$catalogPath = Join-Path $repositoryPath 'ImageViewer\Helpers\DirectoryImageCatalog.cs'
$installer = Get-Content -LiteralPath $installerPath -Raw -Encoding UTF8
$catalog = Get-Content -LiteralPath $catalogPath -Raw -Encoding UTF8
# RegisteredApplications の値の名前（画面に出ない識別子）。表示名はインストール時の言語の {cm:AppDisplayName} です。
$applicationName = [regex]::Match($installer, '#define\s+RegisteredName\s+"([^"]+)"').Groups[1].Value
$extensions = @([regex]::Matches($catalog, '"(\.[a-z0-9]+)"') | ForEach-Object { $_.Groups[1].Value })
$script:checks = 0

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
    $script:checks++
}

function Get-InnoSection([string]$Name) {
    $section = [regex]::Match($installer, '(?ms)^\[' + [regex]::Escape($Name) + '\]\s*\r?\n(.*?)(?=^\[|\z)')
    if (-not $section.Success) { throw "Missing Inno Setup section: $Name" }
    return @($section.Groups[1].Value -split '\r?\n' | Where-Object { $_.Trim() -and -not $_.TrimStart().StartsWith(';') })
}

function ConvertFrom-InnoEntry([string]$Line) {
    $entry = @{}
    $pattern = '(?<name>\w+):\s*(?:"(?<quoted>(?:[^"]|"")*)"|(?<bare>[^;]+))\s*(?:;|$)'
    foreach ($match in [regex]::Matches($Line, $pattern)) {
        $value = if ($match.Groups['quoted'].Success) {
            $match.Groups['quoted'].Value.Replace('""', '"')
        } else { $match.Groups['bare'].Value.Trim() }
        $entry[$match.Groups['name'].Value] = $value.Replace('{#RegisteredName}', $applicationName)
    }
    return $entry
}

function Assert-ExtensionSet([object[]]$Actual, [string]$Context) {
    $expected = @($extensions | Sort-Object)
    $actualSorted = @($Actual | Sort-Object)
    Assert-True ($actualSorted.Count -eq $expected.Count) "$Context has a missing or duplicate extension."
    Assert-True ((@($expected) -join '|') -ceq (@($actualSorted) -join '|')) "$Context differs from DirectoryImageCatalog.Extensions."
}

$registry = @(Get-InnoSection 'Registry' | ForEach-Object { ConvertFrom-InnoEntry $_ })
Assert-True ($applicationName -eq 'Image Viewer') 'The registered application name must match the default-apps URI.'
Assert-True ($extensions.Count -gt 0) 'No supported extensions found.'
Assert-True (@($extensions | Sort-Object -Unique).Count -eq $extensions.Count) 'Duplicate supported extensions.'
Assert-True ($installer -match '(?m)^PrivilegesRequired=lowest\s*$') 'Installation must remain per-user without elevation.'
Assert-True ($installer -match '(?m)^ChangesAssociations=yes\s*$') 'Windows Shell must be notified when associations change.'
Assert-True ($installer -match '#define\s+MyAppVersion\s+"1\.9\.1\.0"') 'Installer version must be 1.9.1.0.'

$privateKeys = @(
    'Software\Classes\ImageViewer.Image',
    'Software\Classes\Applications\ImageViewer.exe',
    'Software\ImageViewer\Capabilities'
)
foreach ($entry in $registry) {
    Assert-True ($entry['Root'] -eq 'HKCU') 'Every association must be registered only for the current user.'
    Assert-True ($entry['Subkey'] -notmatch '(^|\\)UserChoice(\\|$)') 'The registry section must not change defaults without explicit extension selection.'
    $flags = if ($entry.ContainsKey('Flags')) { @($entry['Flags'] -split '\s+') } else { @() }
    Assert-True (-not ($flags -contains 'deletekey' -or $flags -contains 'deletevalue')) 'Installation must not delete pre-existing registry entries.'
    if ($flags -contains 'uninsdeletekey') {
        Assert-True ($privateKeys -contains $entry['Subkey']) 'Uninstall must only remove private application keys.'
    }
    if ($entry['Subkey'] -match '^Software\\Classes\\\.(?<extension>[^\\]+)(?:\\|$)') {
        Assert-True ($entry['Subkey'] -match '^Software\\Classes\\\.[^\\]+\\OpenWithProgids$') 'Extension default values must not be replaced.'
        Assert-True ($entry['ValueName'] -eq 'ImageViewer.Image') 'Only this application OpenWithProgids value may be written.'
        Assert-True ($flags -contains 'uninsdeletevalue') 'Uninstall must remove this application OpenWithProgids value.'
        Assert-True (-not ($flags -contains 'uninsdeletekey')) 'Uninstall must not remove a shared extension key.'
        Assert-True ($entry['ValueType'] -eq 'string' -and $entry['ValueData'] -eq '') 'OpenWithProgids must contain an empty REG_SZ value.'
    }
}

$openWith = @($registry | Where-Object { $_['Subkey'] -match '^Software\\Classes\\\.[^\\]+\\OpenWithProgids$' })
$openWithExtensions = @($openWith | ForEach-Object { $_['Subkey'] -replace '^Software\\Classes\\(\.[^\\]+)\\OpenWithProgids$', '$1' })
Assert-ExtensionSet $openWithExtensions 'OpenWithProgids'
$supportedTypes = @($registry | Where-Object { $_['Subkey'] -eq 'Software\Classes\Applications\ImageViewer.exe\SupportedTypes' })
Assert-ExtensionSet @($supportedTypes | ForEach-Object { $_['ValueName'] }) 'Applications SupportedTypes'
foreach ($entry in $supportedTypes) {
    Assert-True ($entry['ValueType'] -eq 'string' -and $entry['ValueData'] -eq '') 'SupportedTypes must contain empty REG_SZ values.'
}
$capabilities = @($registry | Where-Object { $_['Subkey'] -eq 'Software\ImageViewer\Capabilities\FileAssociations' })
Assert-ExtensionSet @($capabilities | ForEach-Object { $_['ValueName'] }) 'Capabilities FileAssociations'
foreach ($entry in $capabilities) {
    Assert-True ($entry['ValueType'] -eq 'string' -and $entry['ValueData'] -eq 'ImageViewer.Image') 'A capability must reference the application ProgID.'
}

foreach ($key in $privateKeys) {
    $rootEntries = @($registry | Where-Object { $_['Subkey'] -eq $key -and $_.ContainsKey('Flags') -and $_['Flags'] -match '\buninsdeletekey\b' })
    Assert-True ($rootEntries.Count -eq 1) "Private application key must have exactly one uninstall cleanup entry: $key"
}
$registered = @($registry | Where-Object { $_['Subkey'] -eq 'Software\RegisteredApplications' })
Assert-True ($registered.Count -eq 1) 'Exactly one RegisteredApplications entry is required.'
Assert-True ($registered[0]['ValueName'] -eq $applicationName -and $registered[0]['ValueData'] -eq 'Software\ImageViewer\Capabilities') 'RegisteredApplications must reference this application capabilities.'
Assert-True ($registered[0]['Flags'] -eq 'uninsdeletevalue') 'Uninstall must remove only this application named RegisteredApplications value.'

$commandKeys = @(
    'Software\Classes\ImageViewer.Image\shell\open\command',
    'Software\Classes\Applications\ImageViewer.exe\shell\open\command'
)
foreach ($key in $commandKeys) {
    $commands = @($registry | Where-Object { $_['Subkey'] -eq $key })
    Assert-True ($commands.Count -eq 1) "Missing or duplicate image open command: $key"
    Assert-True ($commands[0]['ValueData'] -ceq '"{app}\ImageViewer.exe" "%1"') 'The executable path and image path must both be quoted.'
    Assert-True ($commands[0]['ValueType'] -eq 'string' -and $commands[0]['ValueName'] -eq '') 'The open command must be the default REG_SZ value.'
}
$icons = @($registry | Where-Object { $_['Subkey'] -match '\\DefaultIcon$' })
Assert-True ($icons.Count -eq 2) 'ProgID and Applications must each have an icon.'
foreach ($entry in $icons) {
    Assert-True ($entry['ValueData'] -ceq '"{app}\ImageViewer.exe",0') 'The default icon must reference the installed executable.'
}
$capabilityName = @($registry | Where-Object { $_['Subkey'] -eq 'Software\ImageViewer\Capabilities' -and $_['ValueName'] -eq 'ApplicationName' })
Assert-True ($capabilityName.Count -eq 1 -and $capabilityName[0]['ValueData'] -eq '{cm:AppDisplayName}') 'Capabilities application name must be the localized display name.'
Assert-True ($installer -match '(?m)^japanese\.AppDisplayName=アニメーション画像ビューアー\s*$') 'Japanese display name must be set.'
Assert-True ($installer -match '(?m)^english\.AppDisplayName=Animated Image Viewer\s*$') 'English display name must be set.'
Assert-True ($installer -match '(?m)^Type: files; Name: "\{userprograms\}\\Image Viewer\\Image Viewer\.lnk"') 'The old Start menu shortcut must be removed on upgrade.'

$defaultAppsRun = @(Get-InnoSection 'Run' | ForEach-Object { ConvertFrom-InnoEntry $_ } | Where-Object { $_['Filename'] -eq '{code:GetDefaultAppsUri}' })
Assert-True ($defaultAppsRun.Count -eq 1) 'The installer must provide a default-apps settings link.'
$runFlags = @($defaultAppsRun[0]['Flags'] -split '\s+')
foreach ($flag in @('shellexec', 'postinstall', 'skipifsilent', 'unchecked')) {
    Assert-True ($runFlags -contains $flag) "Default-apps settings must be optional and shell-launched: $flag"
}
Assert-True ($installer.Contains('ms-settings:defaultapps?registeredAppUser=Image%20Viewer')) 'The Windows 11 default-apps link must use the URI-escaped HKCU registration name.'
Assert-True ($installer.Contains("Result := 'ms-settings:defaultapps';")) 'Older Windows must have a general default-apps settings fallback.'

$checklistExtensions = [regex]::Match($installer, "'(?<extensions>\.jpg\|[^']+)'", 'Singleline').Groups['extensions'].Value -split '\|'
Assert-ExtensionSet $checklistExtensions 'Installer extension checklist'
Assert-True ($installer.Contains('AssociationPage.Values[I] := False;')) 'Default selection must preserve existing defaults.'
Assert-True ($installer.Contains('SelectAllAssociations') -and $installer.Contains('ClearAllAssociations')) 'The checklist must have select-all and clear-all controls.'
Assert-True ($installer.Contains('if WizardSilent then Exit;')) 'Unattended installation must not change app defaults.'
Assert-True ($installer.Contains('--set-default-associations "') -and $installer.Contains('--association-report "')) 'Setup must quote the selected extensions and result path.'
Assert-True ($installer.Contains('--automate-settings')) 'Setup must request the approved Settings fallback.'
Assert-True ($installer.Contains('ewWaitUntilTerminated, ExitCode')) 'Setup must wait for association results.'
Assert-True ($installer.Contains('AssociationFailures := ExitCode <> 0;')) 'Setup must surface failures returned by the helper.'

Assert-True ($installer -match "RegDeleteValue\(HKCU, 'Software\\Classes\\\.exr\\OpenWithProgids', 'ImageViewer\.Image'\)") 'Upgrades must remove the unsupported .exr registration.'
Assert-True ($installer -notmatch 'RegDeleteKey') 'Setup must not remove shared registry keys.'

$trayIcon = Get-Content -LiteralPath (Join-Path $repositoryPath 'ImageViewer\Helpers\Resident\TrayIcon.cs') -Raw -Encoding UTF8
Assert-True ($trayIcon.Contains('new HwndSourceParameters(AppEdition.IsStore ? "ImageViewer.Store.Tray" : "ImageViewerTray")') -and $trayIcon.Contains('message == WM_CLOSE')) 'The resident window must close the app on WM_CLOSE.'
Assert-True ($installer.Contains("FindWindowByWindowName('ImageViewerTray')") -and $installer -match 'CurUninstallStep = usUninstall then CloseResidentApp') 'Uninstall must close the resident app before removing files.'
Assert-True ($installer.Contains("CompareText(GetWindowExecutable(Window), ExpandConstant('{app}\ImageViewer.exe')) <> 0 then Exit;")) 'Uninstall must not close a resident app in another folder.'

Write-Host "PASS: $script:checks association checks, $($extensions.Count) supported extensions. No registry changes were made."
