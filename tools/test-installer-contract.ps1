param([string]$Root = (Split-Path $PSScriptRoot -Parent))

$ErrorActionPreference = 'Stop'
$setup = Get-Content -LiteralPath (Join-Path $Root 'packaging/QuickLook.Next.iss') -Raw
foreach ($setting in @('AppId={{D45BE135-F979-4357-ACBF-AD0E3E271483}', 'PrivilegesRequired=lowest',
    'DefaultDirName={localappdata}\Programs\QuickLook Next', 'DisableDirPage=no', 'UsePreviousAppDir=yes',
    'ShowLanguageDialog=yes', 'LanguageDetectionMethod=uilanguage', 'CloseApplications=force', 'RestartApplications=no',
    'Name: "en"; MessagesFile: "compiler:Default.isl"', 'Name: "zhCN"; MessagesFile: "languages\ChineseSimplified.isl"',
    'MinVersion=10.0.17763', 'ArchitecturesAllowed=x64compatible', 'OutputBaseFilename=QuickLook.Next-Setup-{#ReleaseVersion}-win-x64')) {
    if ($setup -notmatch ('(?m)^' + [regex]::Escape($setting) + '\r?$')) { throw "Setup lost an invariant: $setting" }
}
if ($setup -match '\[(?:Un)?InstallDelete\]|portable\.mode|\bStart\.(?:cmd|ps1)\b|\{userstartup\}|flag[s]?:[^\r\n]*runhidden') {
    throw 'Setup must not delete application data, deploy portable launchers, or enable auto-start.'
}
if ($setup -notmatch '(?m)^Filename: [^\r\n]+Flags: nowait skipifnotsilent runasoriginaluser; Check: IsAppUpdate\r?$' -or
    $setup -notmatch 'WizardSilent and \(UpdateProcessId > 0\)' -or
    $setup -notmatch 'PrepareToInstall[\s\S]*OpenUpdateProcess\(\$00100000, False, UpdateProcessId\)[\s\S]*WaitForUpdateProcess\(ProcessHandle, 20000\)') {
    throw 'App-initiated Setup must wait for app shutdown and only relaunch after an opted-in silent update.'
}
$pack = Get-Content -LiteralPath (Join-Path $Root 'tools/pack-installer.ps1') -Raw
if ($pack -notmatch 'manifest\.files[\s\S]*Copy-Item[\s\S]*Get-FileHash[\s\S]*InstalledAppHosts\.proj[\s\S]*& \$compiler[\s\S]*SHA256') {
    throw 'Installer must verify its runtime-inclusive payload, generate the launchers, and write a checksum.'
}
$appHosts = Get-Content -LiteralPath (Join-Path $Root 'packaging/InstalledAppHosts.proj') -Raw
if ($appHosts -notmatch 'DotNetSearchLocations="AppRelative"' -or
    ([regex]::Matches($appHosts, 'RuntimePath="(?:\.\./){1,2}Runtime"')).Count -ne 4) {
    throw 'Installed App and all three hosts must use the app-local .NET runtime.'
}
if ($appHosts -notmatch 'Microsoft\.NETCoreSdk\.BundledVersions\.props' -or
    $appHosts -notmatch 'InstallerAppHostPack\.AppHostPackVersion' -or
    $pack -match 'AppHostTemplate') {
    throw 'Installer apphosts must use the SDK pack version, independent of the bundled runtime patch.'
}
Write-Host 'Windows installer contract guard passed.' -ForegroundColor Green
