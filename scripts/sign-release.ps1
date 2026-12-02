param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][string]$PackagePath,
    [string]$OutputDirectory = '.'
)

$ErrorActionPreference = 'Stop'
if (!$env:SYSWARD_WINDOWS_SIGNING_KEY) {
    throw 'A Windows release signing key is required.'
}
$manifest = @{
    version = $Version
    sha256 = (Get-FileHash -LiteralPath $PackagePath -Algorithm SHA256).Hash
} | ConvertTo-Json -Compress
$bytes = [Text.Encoding]::UTF8.GetBytes($manifest)
$rsa = [Security.Cryptography.RSACng]::new()
try {
    try {
        $key = [xml]$env:SYSWARD_WINDOWS_SIGNING_KEY
        $parameters = New-Object Security.Cryptography.RSAParameters
        foreach ($name in 'Modulus', 'Exponent', 'D', 'P', 'Q', 'DP', 'DQ', 'InverseQ') {
            $parameters.$name = [Convert]::FromBase64String($key.RSAKeyValue.$name)
        }
        $rsa.ImportParameters($parameters)
    } catch {
        throw 'SYSWARD_WINDOWS_SIGNING_KEY must contain a valid RSA private key as XML.'
    }
    if ($rsa.KeySize -lt 2048) { throw 'The Windows release signing key is too small.' }
    $signature = $rsa.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    [IO.File]::WriteAllBytes((Join-Path $OutputDirectory 'manifest.json'), $bytes)
    [IO.File]::WriteAllBytes((Join-Path $OutputDirectory 'manifest.sig'), $signature)
    $public = $rsa.ExportParameters($false)
    $modulus = [Convert]::ToBase64String($public.Modulus)
    $exponent = [Convert]::ToBase64String($public.Exponent)
    $key = "<RSAKeyValue><Modulus>$modulus</Modulus><Exponent>$exponent</Exponent></RSAKeyValue>"
    [IO.File]::WriteAllText((Join-Path $OutputDirectory 'release-public-key.xml'), $key)
} finally {
    $rsa.Dispose()
}
