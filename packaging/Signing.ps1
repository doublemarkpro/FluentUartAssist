# PowerShell 7 on Windows. Never place the protected key in the project or publish folder.
$KeyFile = Join-Path $env:LOCALAPPDATA 'FluentUartAssist.Release\signing-key.p8.dpapi'
$PublicKey = Join-Path $PSScriptRoot '..\src\FluentUartAssist.Core\UpdateKey.pem'

function New-ReleaseSigningKey {
    if ((Test-Path $KeyFile) -or (Test-Path $PublicKey)) { throw 'Key already configured. Refusing to rotate it.' }
    $key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    try {
        $secret = $key.ExportPkcs8PrivateKey()
        $protected = [Security.Cryptography.ProtectedData]::Protect($secret, $null, 'CurrentUser')
        [IO.Directory]::CreateDirectory((Split-Path $KeyFile)) | Out-Null
        [IO.File]::WriteAllBytes($KeyFile, $protected)
        [IO.File]::WriteAllText($PublicKey, $key.ExportSubjectPublicKeyInfoPem() + [Environment]::NewLine)
    } finally {
        if ($secret) { [Array]::Clear($secret, 0, $secret.Length) }
        $key.Dispose()
    }
}

function Write-ReleaseSignature([string]$Manifest) {
    if (!(Test-Path $KeyFile)) { throw 'Missing release signing key for this Windows account.' }
    $key = [Security.Cryptography.ECDsa]::Create()
    try {
        $secret = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($KeyFile), $null, 'CurrentUser')
        $used = 0
        $key.ImportPkcs8PrivateKey($secret, [ref]$used)
        $data = [IO.File]::ReadAllBytes($Manifest)
        $signature = $key.SignData($data, [Security.Cryptography.HashAlgorithmName]::SHA256)
        [IO.File]::WriteAllText("$Manifest.sig", [Convert]::ToBase64String($signature))
        Test-ReleaseSignature $Manifest
    } finally {
        if ($secret) { [Array]::Clear($secret, 0, $secret.Length) }
        $key.Dispose()
    }
}

function Test-ReleaseSignature([string]$Manifest) {
    $verifier = [Security.Cryptography.ECDsa]::Create()
    try {
        $verifier.ImportFromPem([IO.File]::ReadAllText($PublicKey))
        $signature = [Convert]::FromBase64String([IO.File]::ReadAllText("$Manifest.sig"))
        if (!$verifier.VerifyData([IO.File]::ReadAllBytes($Manifest), $signature, [Security.Cryptography.HashAlgorithmName]::SHA256)) {
            throw 'Release signature mismatch'
        }
    } finally { $verifier.Dispose() }
}
