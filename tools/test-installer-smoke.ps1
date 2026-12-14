#requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$InstallerPath,
    [switch]$ExerciseRunningUpgrade
)

$ErrorActionPreference = 'Stop'
$installer = (Resolve-Path -LiteralPath $InstallerPath).Path
# This test creates a real uninstall entry and shortcut. Do not touch an existing installation.
$registry = 'HKCU:/Software/Microsoft/Windows/CurrentVersion/Uninstall/{D45BE135-F979-4357-ACBF-AD0E3E271483}_is1'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'QuickLook Next.lnk'
if ((Test-Path -LiteralPath $registry) -or (Test-Path -LiteralPath $shortcut)) {
    throw 'Run the installer smoke under a disposable user profile without QuickLook Next installed.'
}
if ($ExerciseRunningUpgrade -and (-not [Environment]::UserInteractive -or
    (Get-Process -Name 'QuickLook.Next.App' -ErrorAction SilentlyContinue))) {
    throw 'The running upgrade test requires an interactive Windows session without another QuickLook Next instance.'
}
$evidence = Join-Path ([IO.Path]::GetTempPath()) ('qlnext-setup-smoke-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $evidence
$target = Join-Path $evidence 'Installed QuickLook Next'
$exe = Join-Path $target 'App/QuickLook.Next.App.exe'
$log = Join-Path $evidence 'setup.log'
$settings = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'QuickLook.Next/settings.json'

function Get-SettingsHash {
    if (Test-Path -LiteralPath $settings -PathType Leaf) {
        (Get-FileHash -LiteralPath $settings -Algorithm SHA256).Hash
    }
}
$settingsBefore = Get-SettingsHash

function Invoke-SmokeProcess([string]$File, [string[]]$Arguments, [hashtable]$Environment = @{}, [int]$ExpectedExit = 0) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardError = $true
    $info.WorkingDirectory = Split-Path $File -Parent
    foreach ($key in @($info.Environment.Keys)) {
        if ($key -match '^(DOTNET|COREHOST|COMPlus|CORECLR|MSBUILD|NUGET)_') { $null = $info.Environment.Remove($key) }
    }
    $info.Environment['PATH'] = "$env:SystemRoot\System32;$env:SystemRoot"
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    foreach ($key in $Environment.Keys) { $info.Environment[$key] = $Environment[$key] }
    $process = [Diagnostics.Process]::Start($info)
    $stderr = $process.StandardError.ReadToEndAsync()
    try {
        if (-not $process.WaitForExit(120000)) {
            $process.Kill($true)
            throw "Smoke process timed out: $File. Logs: $evidence"
        }
        if ($process.ExitCode -ne $ExpectedExit) {
            throw "Smoke process exited with $($process.ExitCode), expected $ExpectedExit`: $File. Logs: $evidence. $($stderr.GetAwaiter().GetResult())"
        }
    }
    finally { $process.Dispose() }
}

try {
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/DIR=$target")
    Invoke-SmokeProcess -File $installer -Arguments ($arguments + @('/LANG=en', "/LOG=$log"))
    if (-not (Test-Path -LiteralPath $exe) -or -not (Test-Path -LiteralPath $shortcut) -or
        -not (Test-Path -LiteralPath $registry)) { throw 'Setup did not register the installed app.' }
    if ((Get-ItemPropertyValue -LiteralPath $registry -Name 'Inno Setup: Language') -cne 'en') {
        throw 'Setup did not honor the English language selection.'
    }
    foreach ($name in @('portable.mode', 'Data', 'Start.cmd', 'Start.ps1')) {
        if (Test-Path -LiteralPath (Join-Path $target $name)) { throw "Setup included a portable-only entry: $name" }
    }
    # Exercise actual installed apphosts with a bogus global runtime path. The trace must select our runtime.
    $image = Join-Path $target 'App/Assets/StoreLogo.png'
    $broker = Join-Path $target 'App/QuickLook.Next.ShellBroker.exe'
    $trace = Join-Path $evidence 'dotnet-host.txt'
    $envOverrides = @{ DOTNET_ROOT = "$evidence/missing"; DOTNET_ROOT_X64 = "$evidence/missing";
        DOTNET_HOST_TRACE = '1'; DOTNET_HOST_TRACEFILE = $trace }
    Invoke-SmokeProcess -File $exe -Arguments @('--smoke-installed') -Environment $envOverrides
    Invoke-SmokeProcess -File $exe -Arguments @('--smoke-shell-broker', $broker, $image) -Environment $envOverrides
    if (-not ((Get-Content -LiteralPath $trace -Raw).Contains((Join-Path $target 'Runtime'), [StringComparison]::OrdinalIgnoreCase))) {
        throw 'Installed App did not use its bundled runtime.'
    }
    # Re-run setup after removing a known payload file to exercise in-place replacement.
    # An untracked file must survive both repair and uninstall; no wildcard cleanup is permitted.
    $sentinel = Join-Path $target 'user-owned.txt'
    Set-Content -LiteralPath $sentinel -Value 'preserve me'
    $upgradeArguments = $arguments + @('/LANG=zhCN', "/LOG=$evidence/upgrade.log")
    Remove-Item -LiteralPath $image
    if ($ExerciseRunningUpgrade) {
        # Redirect only the test app's data to the disposable install directory; do not
        # let a real tray startup read/update the user's settings or autostart entry.
        $marker = Join-Path $target 'portable.mode'
        $state = Join-Path $target 'Data/State'
        $appLog = Join-Path $target 'Data/Logs/app.log'
        $null = New-Item -ItemType Directory -Path $state -Force
        $null = New-Item -ItemType File -Path (Join-Path $state 'welcome-shown-v1')
        $null = New-Item -ItemType File -Path $marker
        $liveApp = $null
        try {
            $liveApp = Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe -Parent) -WindowStyle Hidden -PassThru
            $wait = [Diagnostics.Stopwatch]::StartNew()
            do {
                if ($liveApp.HasExited) { throw "Test app exited before upgrade: $($liveApp.ExitCode). Logs: $evidence" }
                if ($wait.Elapsed.TotalSeconds -ge 30) { throw "Test app or preview hosts did not start. Logs: $evidence" }
                Start-Sleep -Milliseconds 250
                $startupLog = Get-Content -LiteralPath $appLog -Raw -ErrorAction SilentlyContinue
            } until ($startupLog -match 'host recv HostReady' -and $startupLog -match 'ParserHost ready gen=')
            # Do not force close via a command-line override; test the shipped Setup default.
            Invoke-SmokeProcess -File $installer -Arguments $upgradeArguments
            if (-not $liveApp.WaitForExit(5000)) { throw "Setup did not stop the running app. Logs: $evidence" }
        }
        finally {
            if ($liveApp) {
                try {
                    if (-not $liveApp.HasExited) { $liveApp.Kill($true); $null = $liveApp.WaitForExit(5000) }
                }
                finally { $liveApp.Dispose() }
            }
            Remove-Item -LiteralPath $marker
        }
    }
    else { Invoke-SmokeProcess -File $installer -Arguments $upgradeArguments }
    if ((Get-ItemPropertyValue -LiteralPath $registry -Name 'Inno Setup: Language') -cne 'zhCN') {
        throw 'Setup did not honor the Simplified Chinese language selection on upgrade.'
    }
    if (-not (Test-Path -LiteralPath $image) -or (Get-Content -LiteralPath $sentinel) -cne 'preserve me') {
        throw 'In-place installation did not restore payload files and preserve unrelated files.'
    }
}
finally {
    $uninstaller = Join-Path $target 'unins000.exe'
    if (Test-Path -LiteralPath $uninstaller -PathType Leaf) {
        Invoke-SmokeProcess -File $uninstaller -Arguments @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=$evidence/uninstall.log")
    }
}
if ((Test-Path -LiteralPath $registry) -or (Test-Path -LiteralPath $shortcut) -or
    (Test-Path -LiteralPath $exe) -or (Get-Content -LiteralPath $sentinel) -cne 'preserve me') {
    throw 'Uninstall failed to remove its own files or touched unrelated data.'
}
if ((Get-SettingsHash) -cne $settingsBefore) { throw 'Setup or uninstall changed profile settings.' }
Write-Host "Installer smoke passed. Logs: $evidence"
