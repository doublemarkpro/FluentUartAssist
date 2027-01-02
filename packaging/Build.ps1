#Requires -Version 7.2
[CmdletBinding()]
param(
    [string]$Compiler = $env:ISCC,
    [string]$Destination,
    [string]$CertificateThumbprint,
    [string]$SignTool = 'signtool.exe',
    [switch]$SignManifest
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Signing.ps1"
. "$PSScriptRoot/Blocks.ps1"
$root = Split-Path $PSScriptRoot
Push-Location $root
try {
    $version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version
    if ($version -notmatch '^(\d+\.\d+\.\d+)(-rc\.\d+)?$') { throw "Unsupported release version $version" }
    $fileVersion = "$($Matches[1]).0"
    $name = "FluentUartAssist-$version-win-x64"
    if (!$Destination) { $Destination = "artifacts/releases/v$version" }
    $out = [IO.Path]::GetFullPath($Destination, $root)
    if (Test-Path $out) { throw "Output already exists. Specify a fresh -Destination: $out" }
    if (!$Compiler) {
        $Compiler = @('artifacts/tooling/nuget/tools/ISCC.exe', (Join-Path $env:LOCALAPPDATA 'Programs/Inno Setup 6/ISCC.exe'),
            (Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Inno Setup 6/ISCC.exe')) |
            Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if (!$Compiler) { throw 'Set -Compiler to the path of Inno Setup 6 ISCC.exe' }
    $Compiler = (Resolve-Path $Compiler).Path
    $stage = Join-Path $root "artifacts/work/$version-$([guid]::NewGuid().ToString('N').Substring(0,8))"
    $app = Join-Path $stage $name
    dotnet build FluentUartAssist.slnx -c Release --nologo -v:q
    if ($LASTEXITCODE) { throw 'Build failed' }
    dotnet test tests/FluentUartAssist.Tests -c Release --no-build --nologo
    if ($LASTEXITCODE) { throw 'Tests failed' }
    function Publish-Package([string]$app, [bool]$Standalone) {
        $mode = $Standalone.ToString().ToLowerInvariant()
        dotnet publish src/FluentUartAssist/FluentUartAssist.csproj -c Release -r win-x64 --self-contained $mode "-p:WindowsAppSDKSelfContained=$mode" --artifacts-path "$stage/build-$mode" -o $app -p:DebugType=None -p:DebugSymbols=false --nologo
        if ($LASTEXITCODE) { throw 'Publish failed' }
        foreach ($file in 'FluentUartAssist.exe','FetBridge.exe','CubeBridge.exe','FluentUartAssist.pri','MainWindow.xbf','NetworkWindow.xbf','BluetoothPanel.xbf','WorkspaceArt.xbf','App.xbf','Assets/Logo.ico','Assets/Logo.png','ExcelDataReader.dll','MQTTnet.dll') {
            if (!(Test-Path -LiteralPath "$app/$file")) { throw "Missing publish file $file" }
        }
        foreach ($file in 'onnxruntime.dll','DirectML.dll','Microsoft.Windows.Search.dll','Microsoft.Windows.Widgets.dll') {
            if (Test-Path -LiteralPath "$app/$file") { throw "Unexpected unused component in package: $file" }
        }
        $config = (Get-Content "$app/FluentUartAssist.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions
        foreach ($file in 'SkiaSharp.dll','libSkiaSharp.dll','Assets/USB-UART_RevB.zip') {
            if (!(Test-Path -LiteralPath "$app/$file")) { throw "Missing Gerber dependency: $file" }
        }
        if (Test-Path "$app/libSkiaSharp.pdb") { throw 'Unexpected native debug symbols' }
        foreach ($file in 'FluentUartAssist.Drawings','OriginalCircuit.Altium','OriginalCircuit.Altium.Rendering.Core','OriginalCircuit.Eda.Abstractions','OriginalCircuit.Eda.Rendering.Core','OriginalCircuit.Eda.Rendering.Raster','OpenMcdf','Clipper2Lib') {
            if (!(Test-Path -LiteralPath "$app/$file.dll")) { throw "Missing drawing dependency: $file" }
        }
        foreach ($dll in 'coreclr.dll','Microsoft.UI.Xaml.dll','DWriteCore.dll') {
            if ((Test-Path "$app/$dll") -ne $Standalone) { throw "Incorrect runtime payload: $dll" }
        }
        if (!$Standalone -and (!(Test-Path "$app/Microsoft.WindowsAppRuntime.Bootstrap.dll") -or
                $config.framework.name -ne 'Microsoft.NETCore.App' -or $config.framework.version -ne '10.0.0')) {
            throw 'Incorrect shared runtime configuration'
        }
        $exe = Join-Path $app 'FluentUartAssist.exe'
        if ((Get-Item $exe).VersionInfo.ProductVersion.Split('+')[0] -ne $version) { throw 'App version mismatch' }
        Get-ChildItem -LiteralPath docs -Filter 'LY-Link*.md' -File | Copy-Item -Destination $app
        Copy-Item -LiteralPath 'docs/回环示例.csv','docs/设备点表示例.csv','docs/验收-1.0.4.md','packaging/使用说明.txt' -Destination $app
        # The cumulative LY-Link guide links to each milestone, including previous releases.
        foreach ($noteVersion in (@('2.35.0','2.40.0','2.44.0','2.50.0','2.56.0',$version) | Select-Object -Unique)) {
            if (Test-Path -LiteralPath "docs/发布说明-$noteVersion.md") {
                Copy-Item -LiteralPath "docs/发布说明-$noteVersion.md" -Destination $app
            }
        }
        $nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$HOME/.nuget/packages" }
        $deps = (Get-Content "$app/FluentUartAssist.deps.json" -Raw | ConvertFrom-Json -AsHashtable).libraries.Keys
        # Some native components contribute payloads through build targets only.
        $sdkComponents = ([xml](Get-Content src/FluentUartAssist/FluentUartAssist.csproj -Raw)).Project.ItemGroup.PackageReference |
            Where-Object { $_.Include -like 'Microsoft.WindowsAppSDK.*' -and
                $_.Include -ne $(if ($Standalone) { 'Microsoft.WindowsAppSDK.Runtime' } else { 'Microsoft.WindowsAppSDK.DWrite' }) } | ForEach-Object { "$($_.Include)/$($_.Version)" }
        $deps = @($deps) + @($sdkComponents) | Sort-Object -Unique
        $licenses = [IO.Directory]::CreateDirectory("$app/ThirdParty").FullName
        $deps | Set-Content "$licenses/Dependencies.txt"
        Copy-Item -LiteralPath 'packaging/ExcelDataReader-LICENSE.txt' -Destination $licenses
        Copy-Item -LiteralPath 'packaging/N6705-LICENSE.txt' -Destination $licenses
        Copy-Item -LiteralPath 'packaging/OpenMcdf-LICENSE.txt' -Destination $licenses
        Copy-Item -LiteralPath 'src/ThirdParty/Altium/LICENSE.txt' -Destination "$licenses/AltiumSharp-LICENSE.txt"
        foreach ($dep in $deps) {
            $path = Join-Path $nuget ($dep.ToLowerInvariant() -replace '^runtimepack\.','')
            if (!(Test-Path $path)) { continue }
            foreach ($item in Get-ChildItem $path -File -Include 'LICENSE*','NOTICE*','THIRD-PARTY-NOTICES*' -Recurse -Depth 0) {
                Copy-Item -LiteralPath $item.FullName -Destination (Join-Path $licenses (($dep -replace '/','-') + '-' + $item.Name))
            }
        }
        if (!(Test-Path "$licenses/MQTTnet-*-LICENSE*") -or !(Test-Path "$licenses/ExcelDataReader-LICENSE.txt")) { throw 'Missing debugger dependency licenses' }
        if (!(Test-Path "$licenses/Clipper2-*-License*")) { throw 'Missing Clipper2 license' }
        if (($Standalone -and !(Test-Path "$licenses/runtimepack.Microsoft.NETCore.App.Runtime.win-x64-*-LICENSE*")) -or !(Test-Path "$licenses/Microsoft.WindowsAppSDK.WinUI-*-NOTICE*")) { throw 'Missing dependency notices' }
    }

    $light = Join-Path $stage 'installer'
    Publish-Package $app $true
    Publish-Package $light $false
    foreach ($payload in $app,$light) {
        $private = Get-ChildItem -LiteralPath $payload -File -Recurse | Where-Object {
            $_.Extension -in '.hex','.ihex','.a43','.bin','.out','.elf','.srec','.jflash','.ccxml','.ufsettings',
                '.fbflash','.fbproj','.fblog','.fbdata','.dat','.bak','.raw','.rec','.data','.fuaprotocol','.dsl','.dlog','.dpapi','.p8','.key' -or
            $_.Name -like '*.dlog.xz' -or $_.Name -in 'file-provider.json','MSP430.dll','MSP430-TI.dll','JFlash.exe','DSLite.exe','STM32_Programmer_CLI.exe'
        }
        if ($private) { throw 'Unexpected private data, firmware, or vendor tool in release payload' }
    }
    $exe = "$app/FluentUartAssist.exe"
    $lightExe = "$light/FluentUartAssist.exe"

    # Remove only known, unchanged runtime binaries left by self-contained installers.
    $legacy = foreach ($item in Get-ChildItem $app -Recurse -File) {
        $relative = [IO.Path]::GetRelativePath($app, $item.FullName)
        if ($relative -notmatch '^(?:[\w.\\-]+\.(dll|pri|winmd|mui)|RestartAgent\.exe|createdump\.exe)$' -or
                (Test-Path -LiteralPath "$light/$relative")) { continue }
        $hash = (Get-FileHash -LiteralPath $item.FullName).Hash
        "    RemoveOldRuntime('$relative', '$hash');"
    }
    $legacy | Set-Content "$stage/Legacy.iss"

    $params = @('/Q',"/DReleaseVersion=$version","/DFileVersion=$fileVersion","/DSourceFolder=$light","/DOutputFolder=$stage")
    if ($CertificateThumbprint) {
        if ($CertificateThumbprint -notmatch '^[0-9a-fA-F]{40}$') { throw 'Invalid signing certificate thumbprint' }
        $signer = (Get-Command $SignTool).Source
        $signArgs = @('sign','/sha1',$CertificateThumbprint,'/fd','SHA256','/tr','http://timestamp.digicert.com','/td','SHA256')
        & $signer @signArgs $exe $lightExe
        if ($LASTEXITCODE) { throw 'Application signing failed' }
        $params += @('/DSignBuild',('/Srelease=$q' + $signer + '$q ' + ($signArgs -join ' ') + ' $f'))
    }
    & $Compiler @params "$PSScriptRoot/FluentUartAssist.iss"
    if ($LASTEXITCODE) { throw 'Installer build failed' }
    $installer = "$stage/$name-setup.exe"
    if ($CertificateThumbprint) {
        foreach ($file in $exe, $lightExe, $installer) {
            $sig = Get-AuthenticodeSignature $file
            if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Thumbprint -ne $CertificateThumbprint) { throw 'Authenticode verification failed' }
        }
    }
    if ((Get-Item $installer).Length -ge 20000000) { throw 'Setup must stay under 20 MB' }
    $zip = "$stage/$name.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($app, $zip, 'SmallestSize', $true)
    $manifest = "$stage/SHA256SUMS"
    $lines = foreach ($file in $installer, $zip) {
        "$((Get-FileHash $file).Hash.ToLowerInvariant())  $(Split-Path $file -Leaf)"
    }
    $lines += foreach ($file in $installer, $zip) { Get-BlockRow $file }
    [IO.File]::WriteAllText($manifest, ($lines -join [char]10) + [char]10)
    if ((Get-Item $manifest).Length -gt 8192) { throw 'Manifest exceeds client limit' }
    if ($SignManifest) { Write-ReleaseSignature $manifest }
    else { Write-Warning 'Test packages only. The updater requires a signed manifest.' }
    New-Item -ItemType Directory -Path $out | Out-Null
    Copy-Item -LiteralPath $installer,$zip,$manifest -Destination $out
    if ($SignManifest) { Copy-Item -LiteralPath "$manifest.sig" -Destination $out }
    Write-Output "Application: $app"
    Write-Output "Packages: $out"
    $lines[0..1]
} finally { Pop-Location }
