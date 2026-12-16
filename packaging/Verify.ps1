#Requires -Version 7.2
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Signing.ps1"
. "$PSScriptRoot/Blocks.ps1"
$directory = (Resolve-Path -LiteralPath $Directory).Path
$manifest = Join-Path $directory 'SHA256SUMS'
Test-ReleaseSignature $manifest
$lines = Get-Content -LiteralPath $manifest
if ($lines.Count -notin 2,4 -or (Get-Item $manifest).Length -gt 8192) { throw 'Expected exactly two artifacts' }
$names = foreach ($line in $lines[0..1]) {
    if ($line -cnotmatch '^([a-f0-9]{64})  (FluentUartAssist-(\d+\.\d+\.\d+(?:-rc\.\d+)?)-win-x64(?:-setup\.exe|\.zip))$') {
        throw "Unexpected manifest row: $line"
    }
    $fileName = $Matches[2]
    $expected = $Matches[1]
    if ((Get-FileHash -LiteralPath (Join-Path $directory $fileName) -Algorithm SHA256).Hash -ne $expected) { throw "Invalid SHA-256: $fileName" }
    $fileName
}
if ($names[0] -cnotlike '*-setup.exe' -or $names[1] -cne $names[0].Replace('-setup.exe','.zip')) { throw 'Inconsistent release versions' }
if ($lines.Count -eq 4) {
    for ($i = 0; $i -lt 2; $i++) {
        if ($lines[$i+2] -cne (Get-BlockRow (Join-Path $directory $names[$i]))) { throw 'Invalid block index' }
    }
}
Write-Host "Signature and SHA-256 verified: $names"
