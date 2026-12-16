# Signed optional comments keep SHA256SUMS readable by clients before v1.4.5.
function Get-BlockRow([string]$File) {
    $bytes = [IO.File]::ReadAllBytes($File)
    if ($bytes.Length -gt 128MB) { throw "Package exceeds block index limit: $File" }
    $blockSize = if ($File.EndsWith('.zip')) { 1536KB } else { 256KB }
    while ($bytes.Length -gt 55 * $blockSize) { $blockSize *= 2 }
    $index = [IO.MemoryStream]::new()
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        for ($start = 0; $start -lt $bytes.Length; $start += $blockSize) {
            $length = [Math]::Min($blockSize, $bytes.Length - $start)
            $prefix = [byte[]]::new(16)
            [Array]::Copy($bytes, $start, $prefix, 0, [Math]::Min(16, $length))
            $index.Write($prefix, 0, 16)
            $index.Write($sha.ComputeHash($bytes, $start, $length), 0, 32)
        }
        return "# blocks-v1 $(Split-Path $File -Leaf) $($bytes.Length) $blockSize $([Convert]::ToBase64String($index.ToArray()))"
    } finally {
        $sha.Dispose()
        $index.Dispose()
    }
}
