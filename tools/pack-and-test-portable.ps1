#requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$RuntimeRoot
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'checked-invocation.ps1')
$root = Split-Path $PSScriptRoot -Parent
$vswhere = "${env:ProgramFiles(x86)}/Microsoft Visual Studio/Installer/vswhere.exe"
$installation = (& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
if ($LASTEXITCODE -ne 0 -or -not $installation) { throw 'Visual C++ build tools are missing.' }
$crt = Get-ChildItem -Path "$installation/VC/Redist/MSVC/*/x64/Microsoft.VC143.CRT" -Directory |
    Where-Object { $_.Parent.Parent.Name -match '^\d+\.\d+\.\d+$' } |
    Sort-Object { [version]$_.Parent.Parent.Name } -Descending | Select-Object -First 1
$notice = Get-ChildItem -Path "$installation/Licenses/*/Redist.txt" -File |
    Sort-Object FullName | Select-Object -First 1
if (-not $crt -or -not $notice) { throw 'Redistributable Visual C++ runtime or notice is missing.' }
Invoke-CheckedScript -Path (Join-Path $PSScriptRoot 'pack-portable.ps1') -Arguments @{
    RuntimeRoot = $RuntimeRoot
    VCRuntimeDirectory = $crt.FullName
    VCRedistributionNotice = $notice.FullName
} -FailureMessage 'Portable packaging failed'
$version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
Invoke-CheckedScript -Path (Join-Path $PSScriptRoot 'test-portable-package.ps1') -Arguments @{
    PackageDirectory = (Join-Path $root "artifacts/QuickLook.Next-$version-portable-win-x64")
} -FailureMessage 'Portable runtime and storage verification failed'
