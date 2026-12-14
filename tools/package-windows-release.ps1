#requires -Version 7.0
param([string]$RuntimeRoot)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'checked-invocation.ps1')
$root = Split-Path $PSScriptRoot -Parent
if (-not $RuntimeRoot) {
    $RuntimeRoot = Split-Path (Get-Command dotnet -CommandType Application | Select-Object -First 1).Path -Parent
}
$version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
Invoke-CheckedScript -Path (Join-Path $PSScriptRoot 'pack-and-test-portable.ps1') -Arguments @{
    RuntimeRoot = $RuntimeRoot
} -FailureMessage 'Portable packaging and verification failed'
Invoke-CheckedScript -Path (Join-Path $PSScriptRoot 'pack-installer.ps1') -Arguments @{
    PackageDirectory = (Join-Path $root "artifacts/QuickLook.Next-$version-portable-win-x64")
    RuntimeRoot = $RuntimeRoot
} -FailureMessage 'Windows installer packaging failed'
