param(
    [string]$ExpectedVersion = "",
    [string]$VersionPrefix = "",
    [string]$VersionSuffix = "",
    [switch]$SkipSystemImageSmoke,
    [switch]$SkipPackage
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "checked-invocation.ps1")
$root = Split-Path $PSScriptRoot -Parent
$version = if ($VersionPrefix) { $VersionPrefix } else { (Get-Content -LiteralPath (Join-Path $root "VERSION") -Raw).Trim() }
if ($ExpectedVersion -and $ExpectedVersion.TrimStart("v") -ne $version) {
    throw "ExpectedVersion and VersionPrefix resolve to different releases."
}
Invoke-CheckedScript -Path (Join-Path $PSScriptRoot "test-release-version.ps1") `
    -Arguments @{ ExpectedVersion = $version } `
    -FailureMessage "Release version test failed"

Write-Host "== checking Rust formatting ==" -ForegroundColor Cyan
cargo fmt --all --manifest-path (Join-Path $root "native\Cargo.toml") -- --check
if ($LASTEXITCODE -ne 0) { throw "Rust formatting check failed." }

Write-Host "== restoring locked dependencies ==" -ForegroundColor Cyan
dotnet restore (Join-Path $root "QuickLook.Next.slnx") --locked-mode
if ($LASTEXITCODE -ne 0) { throw "Dependency restore failed." }

Write-Host "== checking .NET formatting ==" -ForegroundColor Cyan
dotnet format (Join-Path $root "QuickLook.Next.slnx") `
    --verify-no-changes --no-restore --verbosity minimal
if ($LASTEXITCODE -ne 0) { throw ".NET formatting check failed." }

Write-Host "== running Clippy ==" -ForegroundColor Cyan
cargo clippy --workspace --all-targets --all-features --locked `
    --manifest-path (Join-Path $root "native\Cargo.toml") -- -D warnings
if ($LASTEXITCODE -ne 0) { throw "Clippy check failed." }

Write-Host "== testing native library ==" -ForegroundColor Cyan
cargo test --workspace --locked --manifest-path (Join-Path $root "native\Cargo.toml")
if ($LASTEXITCODE -ne 0) { throw "Native tests failed." }

Write-Host "== building native release library ==" -ForegroundColor Cyan
dotnet msbuild (Join-Path $root "native\QuickLook.Next.Native.proj") `
    -target:Build -verbosity:minimal
if ($LASTEXITCODE -ne 0) { throw "Native release build failed." }

Write-Host "== building and testing solution ==" -ForegroundColor Cyan
$versionProperties = @("/p:VersionPrefix=$version")
if ($VersionSuffix) { $versionProperties += "/p:VersionSuffix=$VersionSuffix" }
dotnet build (Join-Path $root "QuickLook.Next.slnx") -c Release --no-restore @versionProperties
if ($LASTEXITCODE -ne 0) { throw "Solution build failed." }
dotnet test (Join-Path $root "QuickLook.Next.slnx") -c Release `
    --no-build --no-restore --maxcpucount:1 @versionProperties
if ($LASTEXITCODE -ne 0) { throw "Solution tests failed." }

Invoke-CheckedScript -Path (Join-Path $PSScriptRoot "write-tested-release-proof.ps1") `
    -Arguments @{
        Root = $root
        VersionPrefix = $version
        VersionSuffix = $VersionSuffix
    } `
    -FailureMessage "Writing the tested release proof failed" | Out-Null

Invoke-CheckedScript -Path (Join-Path $PSScriptRoot "guard-architecture.ps1") `
    -Arguments @{
        Root = $root
        SkipSystemImageSmoke = [bool]$SkipSystemImageSmoke
    } `
    -FailureMessage "Architecture guard failed"

if (-not $SkipPackage) {
    if ($VersionSuffix -or $version -cne (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()) {
        throw 'Windows release packaging requires the stable version in VERSION.'
    }
    Invoke-CheckedScript -Path (Join-Path $PSScriptRoot 'package-windows-release.ps1') `
        -FailureMessage 'Windows release packaging failed'
}

Write-Host "Release $version passed all checks." -ForegroundColor Green
