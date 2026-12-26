param([switch]$Test, [string]$Preview)

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'The Windows .NET Framework 4.x compiler was not found. Use 64-bit Windows 10 or 11 with .NET Framework 4.8 or later.'
}

$out = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$sources = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' |
    Sort-Object Name | ForEach-Object FullName)
$common = @('/nologo', '/codepage:65001', '/platform:x64', '/optimize+', '/warnaserror+',
    '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll')
$binary = Join-Path $out 'AquaButton.exe'

& $compiler @common /target:winexe "/out:$binary" @sources
if ($LASTEXITCODE -ne 0) { throw 'AquaButton compilation failed.' }

if ($Test -or $Preview) {
    $checks = Join-Path $out 'Checks.exe'
    $testSource = Join-Path $PSScriptRoot 'tests/Checks.cs'
    & $compiler @common /target:exe /main:Checks "/out:$checks" @sources $testSource
    if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed.' }
    if ($Preview) { & $checks $Preview } else { & $checks }
    if ($LASTEXITCODE -ne 0) { throw 'AquaButton checks failed.' }
}

Write-Output $binary
