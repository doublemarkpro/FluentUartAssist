# Recreate the local AltiumSharp package from reviewed source. No sample boards or native files.
# Run with PowerShell 7. The normal application build uses the prebuilt package.
param([string]$Source)
$ErrorActionPreference='Stop'
$commit='974dadb93d01f645e077080039206b84c2a4e434'
$work=[IO.Directory]::CreateTempSubdirectory('FluentBench-reader-').FullName
if (!$Source) {
    $Source=Join-Path $work 'AltiumSharp'
    git clone --filter=blob:none --no-checkout https://github.com/issus/AltiumSharp.git $Source
    if ($LASTEXITCODE) { throw 'Clone failed' }
    git -C $Source checkout --detach $commit
    if ($LASTEXITCODE) { throw 'Checkout failed' }
    git -C $Source submodule update --init -- shared/OriginalCircuit.Eda.Abstractions shared/OriginalCircuit.Eda.Rendering
    if ($LASTEXITCODE) { throw 'Missing EDA projects' }
}
$Source=(Resolve-Path -LiteralPath $Source).Path
if ((git -C $Source rev-parse HEAD) -ne $commit -or (git -C $Source status --porcelain)) { throw 'Expected a clean pinned checkout' }
$project=Join-Path $Source 'src/OriginalCircuit.Altium.Rendering.Raster'
dotnet build $project -c Release --no-incremental -p:DebugType=None -p:DebugSymbols=false "-p:PathMap=$Source=/_/AltiumSharp"
if ($LASTEXITCODE) { throw 'Reader build failed' }
foreach ($dll in 'OriginalCircuit.Altium','OriginalCircuit.Altium.Rendering.Core','OriginalCircuit.Eda.Abstractions','OriginalCircuit.Eda.Rendering.Core','OriginalCircuit.Eda.Rendering.Raster') {
    Copy-Item -LiteralPath "$project/bin/Release/net10.0/$dll.dll" -Destination $work
}
Copy-Item -LiteralPath "$PSScriptRoot/LICENSE.txt" -Destination $work
Copy-Item -LiteralPath "$PSScriptRoot/Reader.nuspec" -Destination $work
dotnet pack "$work/Reader.nuspec" -o $PSScriptRoot
if ($LASTEXITCODE) { throw 'Reader packaging failed' }
