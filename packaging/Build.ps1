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
    dotnet publish src/FluentUartAssist/FluentUartAssist.csproj -c Release -r win-x64 --self-contained true --artifacts-path "$stage/build" -o $app -p:DebugType=None -p:DebugSymbols=false --nologo
    if ($LASTEXITCODE) { throw 'Publish failed' }
    foreach ($file in 'FluentUartAssist.exe','FluentUartAssist.pri','MainWindow.xbf','NetworkWindow.xbf','App.xbf','Assets/Logo.ico','Assets/Logo.png','coreclr.dll','Microsoft.UI.Xaml.dll','DWriteCore.dll','ExcelDataReader.dll','MQTTnet.dll') {
        if (!(Test-Path -LiteralPath "$app/$file")) { throw "Missing publish file $file" }
    }
    foreach ($file in 'onnxruntime.dll','DirectML.dll','Microsoft.Windows.Search.dll','Microsoft.Windows.Widgets.dll') {
        if (Test-Path -LiteralPath "$app/$file") { throw "Unexpected unused component in package: $file" }
    }
    $exe = Join-Path $app 'FluentUartAssist.exe'
    if ((Get-Item $exe).VersionInfo.ProductVersion.Split('+')[0] -ne $version) { throw 'App version mismatch' }
    Copy-Item -LiteralPath 'docs/回环示例.csv','docs/设备点表示例.csv','docs/验收-1.0.4.md','packaging/使用说明.txt' -Destination $app
    if (Test-Path -LiteralPath "docs/发布说明-$version.md") {
        Copy-Item -LiteralPath "docs/发布说明-$version.md" -Destination $app
    }
    $nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$HOME/.nuget/packages" }
    $deps = (Get-Content "$app/FluentUartAssist.deps.json" -Raw | ConvertFrom-Json -AsHashtable).libraries.Keys
    # Some native components contribute payloads through build targets only.
    $sdkComponents = ([xml](Get-Content src/FluentUartAssist/FluentUartAssist.csproj -Raw)).Project.ItemGroup.PackageReference |
        Where-Object { $_.Include -like 'Microsoft.WindowsAppSDK.*' } | ForEach-Object { "$($_.Include)/$($_.Version)" }
    $deps = @($deps) + @($sdkComponents) | Sort-Object -Unique
    $licenses = [IO.Directory]::CreateDirectory("$app/ThirdParty").FullName
    $deps | Set-Content "$licenses/Dependencies.txt"
    Copy-Item -LiteralPath 'packaging/ExcelDataReader-LICENSE.txt' -Destination $licenses
    foreach ($dep in $deps) {
        $path = Join-Path $nuget ($dep.ToLowerInvariant() -replace '^runtimepack\.','')
        if (!(Test-Path $path)) { continue }
        foreach ($item in Get-ChildItem $path -File -Include 'LICENSE*','NOTICE*','THIRD-PARTY-NOTICES*' -Recurse -Depth 0) {
            Copy-Item -LiteralPath $item.FullName -Destination (Join-Path $licenses (($dep -replace '/','-') + '-' + $item.Name))
        }
    }
    if (!(Test-Path "$licenses/MQTTnet-*-LICENSE*") -or !(Test-Path "$licenses/ExcelDataReader-LICENSE.txt")) { throw 'Missing debugger dependency licenses' }
    if (!(Test-Path "$licenses/runtimepack.Microsoft.NETCore.App.Runtime.win-x64-*-LICENSE*") -or !(Test-Path "$licenses/Microsoft.WindowsAppSDK.WinUI-*-NOTICE*")) { throw 'Missing dependency notices' }

    $params = @('/Q',"/DReleaseVersion=$version","/DFileVersion=$fileVersion","/DSourceFolder=$app","/DOutputFolder=$stage")
    if ($CertificateThumbprint) {
        if ($CertificateThumbprint -notmatch '^[0-9a-fA-F]{40}$') { throw 'Invalid signing certificate thumbprint' }
        $signer = (Get-Command $SignTool).Source
        $signArgs = @('sign','/sha1',$CertificateThumbprint,'/fd','SHA256','/tr','http://timestamp.digicert.com','/td','SHA256')
        & $signer @signArgs $exe
        if ($LASTEXITCODE) { throw 'Application signing failed' }
        $params += @('/DSignBuild',('/Srelease=$q' + $signer + '$q ' + ($signArgs -join ' ') + ' $f'))
    }
    & $Compiler @params "$PSScriptRoot/FluentUartAssist.iss"
    if ($LASTEXITCODE) { throw 'Installer build failed' }
    $installer = "$stage/$name-setup.exe"
    if ($CertificateThumbprint) {
        foreach ($file in $exe, $installer) {
            $sig = Get-AuthenticodeSignature $file
            if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Thumbprint -ne $CertificateThumbprint) { throw 'Authenticode verification failed' }
        }
    }
    $zip = "$stage/$name.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($app, $zip, 'SmallestSize', $true)
    $manifest = "$stage/SHA256SUMS"
    $lines = foreach ($file in $installer, $zip) {
        "$((Get-FileHash $file).Hash.ToLowerInvariant())  $(Split-Path $file -Leaf)"
    }
    [IO.File]::WriteAllText($manifest, ($lines -join [char]10) + [char]10)
    if ($SignManifest) { Write-ReleaseSignature $manifest }
    else { Write-Warning 'Test packages only. The updater requires a signed manifest.' }
    New-Item -ItemType Directory -Path $out | Out-Null
    Copy-Item -LiteralPath $installer,$zip,$manifest -Destination $out
    if ($SignManifest) { Copy-Item -LiteralPath "$manifest.sig" -Destination $out }
    Write-Output "Application: $app"
    Write-Output "Packages: $out"
    Get-Content $manifest
} finally { Pop-Location }
