#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$RuntimeRoot,
    [string]$InnoCompiler = $env:INNO_ISCC
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
$manifest = Get-Content -LiteralPath (Join-Path $package 'portable-manifest.json') -Raw | ConvertFrom-Json
$version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
if ($version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$' -or $manifest.version -cne $version -or
    $manifest.dotnetRuntime -notmatch '^10\.0\.[0-9]+$') {
    throw 'Installer payload version or runtime does not match the release contract.'
}
$commit = (git -C $root rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or $commit -cne $manifest.sourceCommit) { throw 'Installer payload is from a different source commit.' }
if (-not $InnoCompiler) {
    $InnoCompiler = (Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Path
}
if (-not $InnoCompiler) {
    $InnoCompiler = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe'
}
if (-not (Test-Path -LiteralPath $InnoCompiler -PathType Leaf)) {
    throw 'Inno Setup compiler is required for packaging. Install it or set INNO_ISCC to ISCC.exe.'
}
$compiler = (Resolve-Path -LiteralPath $InnoCompiler).Path
$template = Join-Path $RuntimeRoot "packs/Microsoft.NETCore.App.Host.win-x64/$($manifest.dotnetRuntime)/runtimes/win-x64/native/apphost.exe"
if (-not (Test-Path -LiteralPath $template -PathType Leaf)) { throw 'Pinned SDK apphost template is missing.' }

$output = Join-Path $root 'artifacts'
$installer = Join-Path $output "QuickLook.Next-Setup-$version-win-x64.exe"
if ((Test-Path -LiteralPath $installer) -or (Test-Path -LiteralPath "$installer.sha256")) {
    throw "Installer output already exists: $installer"
}
# Whitelist the installer layout; copy and check every staged file against the portable build manifest.
$stage = Join-Path $output ('setup-stage-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $stage
try {
    foreach ($file in $manifest.files.PSObject.Properties) {
        if ($file.Name -cnotmatch '^(?:App/|Runtime/|Licenses/|LICENSE$|ACKNOWLEDGEMENTS\.md$|THIRD-PARTY-NOTICES\.txt$)') { continue }
        if ($file.Name -match '[\\:]|(?:^|/)\.{1,2}(?:/|$)') { throw 'Invalid package manifest path.' }
        $source = Join-Path $package $file.Name
        $destination = Join-Path $stage $file.Name
        $null = New-Item -ItemType Directory -Path (Split-Path $destination -Parent) -Force
        Copy-Item -LiteralPath $source -Destination $destination
        if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -cne $file.Value) {
            throw "Installer payload hash mismatch: $($file.Name)"
        }
    }
    dotnet msbuild (Join-Path $root 'packaging/InstalledAppHosts.proj') -nologo -verbosity:minimal `
        "-p:AppHostTemplate=$template" "-p:PayloadDir=$stage" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Generating installed apphosts failed.' }
    & $compiler "/DReleaseVersion=$version" "/DPayloadDir=$stage" "/DOutputDir=$stage" (Join-Path $root 'packaging/QuickLook.Next.iss') | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }
    $name = [IO.Path]::GetFileName($installer)
    $compiled = Join-Path $stage $name
    $hash = (Get-FileHash -LiteralPath $compiled -Algorithm SHA256).Hash.ToLowerInvariant()
    Move-Item -LiteralPath $compiled -Destination $installer
    "$hash  $name" | Set-Content -LiteralPath "$installer.sha256" -Encoding ascii
    Write-Output $installer
}
finally {
    # The only recursive cleanup is the unique direct child we created under the artifact directory.
    if ((Split-Path (Resolve-Path -LiteralPath $stage).Path -Parent) -ceq $output) {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
