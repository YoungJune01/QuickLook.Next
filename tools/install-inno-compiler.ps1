#requires -Version 7.0
param([Parameter(Mandatory)][string]$Destination)

$ErrorActionPreference = 'Stop'
$expectedHash = 'a549929319f9120716677c685535ca4671e4b937b5fdc87e2585f32d8eb30e8c'
$folder = [IO.Path]::GetFullPath($Destination)
if (Test-Path -LiteralPath $folder) { throw 'Use a new directory for the pinned compiler.' }
$null = New-Item -ItemType Directory -Path $folder
$setup = Join-Path $folder 'innosetup-6.7.4.exe'
$target = Join-Path $folder 'Compiler'
Invoke-WebRequest -Uri 'https://github.com/jrsoftware/issrc/releases/download/is-6_7_4/innosetup-6.7.4.exe' -OutFile $setup
if ((Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash -ine $expectedHash) {
    throw 'Inno Setup compiler distribution checksum mismatch.'
}
$process = Start-Process -FilePath $setup -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CURRENTUSER', "/DIR=`"$target`"") `
    -WindowStyle Hidden -Wait -PassThru
$compiler = Join-Path $target 'ISCC.exe'
if ($process.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw "Inno Setup compiler install failed (exit $($process.ExitCode))."
}
$compiler
