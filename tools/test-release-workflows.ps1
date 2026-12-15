param([string]$Root = (Split-Path $PSScriptRoot -Parent))

$ErrorActionPreference = 'Stop'
$workflow = Get-Content -LiteralPath (Join-Path $Root '.github/workflows/release.yml') -Raw
$ci = Get-Content -LiteralPath (Join-Path $Root '.github/workflows/ci.yml') -Raw
$dependabot = Get-Content -LiteralPath (Join-Path $Root '.github/dependabot.yml') -Raw
$cargoUpdates = [regex]::Matches($dependabot,
    '(?ms)^\s{2}- package-ecosystem:\s*cargo\s*$.*?(?=^\s{2}- package-ecosystem:|\z)')
if ($cargoUpdates.Count -ne 1 -or
    $cargoUpdates[0].Value -notmatch '(?m)^\s{4}directory:\s*/native\s*$') {
    throw 'Dependabot Cargo updates must target the native workspace root.'
}
if ($ci -notmatch '(?ms)^on:\s*.*?push:\s*\r?\n\s+branches:\s*\[main\]' -or
    $ci -notmatch 'tools/test-nuget-vulnerabilities\.ps1' -or
    $ci -notmatch 'cargo install cargo-audit --version 0\.22\.2 --locked --force[\s\S]*cargo audit --file native/Cargo\.lock') {
    throw 'CI must verify main pushes and audit both NuGet and Cargo dependencies.'
}
if ($ci -match '(?i)npm|website|MICROSOFT_STORE_' -or $dependabot -match 'package-ecosystem:\s*npm') {
    throw 'CI and dependency updates must target only retained application components.'
}
foreach ($retired in @('.github/workflows/store-package.yml', '.github/workflows/pages.yml',
    'tools/pack-store-msix.ps1', 'tools/resolve-store-msix-version.ps1', 'website', 'plugins')) {
    if (Test-Path -LiteralPath (Join-Path $Root $retired)) { throw "Retired distribution/reference material: $retired" }
}
foreach ($rule in @(
    'workflow_dispatch:',
    'github\.ref == ''refs/heads/main''',
    'startsWith\(github\.event\.head_commit\.message, ''release:''\)',
    'concurrency:[\s\S]*?group: stable-release[\s\S]*?cancel-in-progress: false',
    'Bump VERSION before publishing',
    'test-nuget-vulnerabilities\.ps1[\s\S]*cargo install cargo-audit --version 0\.22\.2 --locked --force[\s\S]*cargo audit --file native/Cargo\.lock[\s\S]*tools/release\.ps1',
    'install-inno-compiler\.ps1[\s\S]*INNO_ISCC=',
    'tools/release\.ps1[\s\S]*test-installer-smoke\.ps1[\s\S]*new-portable-update-metadata\.ps1',
    'new-portable-update-metadata\.ps1[\s\S]*?-InstallerPath \$installer',
    'Get-FileHash[\s\S]*metadata\.installer\.sha256[\s\S]*metadata\.installer\.size[\s\S]*metadata\.installer\.downloadUrl[\s\S]*gh release create',
    'actions/upload-artifact@[a-f0-9]{40}[\s\S]*if-no-files-found: error',
    'actions/download-artifact@[a-f0-9]{40}[\s\S]*Get-FileHash[\s\S]*metadata\.sha256[\s\S]*gh release create',
    'gh release create[^\r\n]*update\.json[\s\S]*--draft[\s\S]*LASTEXITCODE[\s\S]*gh release edit[^\r\n]*--draft=false --latest'
)) {
    if ($workflow -notmatch $rule) { throw "Windows release workflow lost an invariant: $rule" }
}
foreach ($match in [regex]::Matches(($workflow + "`n" + $ci), '(?m)^\s*- uses:\s*(\S+)')) {
    if ($match.Groups[1].Value -notmatch '@[a-f0-9]{40}$') { throw "Unpinned release action: $match" }
}
if ($workflow -match 'QUICKLOOK_RELEASE_PFX|\.appinstaller|pack-msix|--clobber') {
    throw 'Release must use certificate-free EXE packaging and must not overwrite assets.'
}
foreach ($legacy in @('packaging/AppxManifest.xml', 'tools/pack-msix.ps1',
    '.github/workflows/portable-release.yml', '.github/workflows/beta-release.yml', '.github/actions/package-release/action.yml')) {
    if (Test-Path -LiteralPath (Join-Path $Root $legacy)) { throw "Obsolete release entry point: $legacy" }
}
Write-Host 'Windows release workflow guard passed.' -ForegroundColor Green
