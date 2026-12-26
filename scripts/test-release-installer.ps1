param([Parameter(Mandatory)][string]$PublishedDirectory)

$ErrorActionPreference = 'Stop'
$staging = Join-Path ([IO.Path]::GetTempPath()) ('sysward-authenticode-test-' + [guid]::NewGuid())
$null = New-Item -ItemType Directory -Path $staging
$certificate = $null
try {
    $package = Join-Path $staging 'sysward-1.2.3-win-x64.zip'
    Write-Output 'Packaging the published Windows agent.'
    Compress-Archive -Path (Join-Path $PublishedDirectory '*') -DestinationPath $package
    $installer = Join-Path $staging 'install-sysward.ps1'
    & (Join-Path $PSScriptRoot 'build-release-installer.ps1') -PackagePath $package -OutputPath $installer
    $certificateOptions = @{
        Subject = 'CN=SysWard CI Installer Test'
        Type = 'CodeSigningCert'
        CertStoreLocation = 'Cert:\CurrentUser\My'
        NotAfter = (Get-Date).AddHours(1)
    }
    $certificate = New-SelfSignedCertificate @certificateOptions
    $publicCert = Join-Path $staging 'ci.cer'
    Export-Certificate -Cert $certificate -FilePath $publicCert | Out-Null
    Write-Output 'Trusting the ephemeral test certificate on the Windows CI runner.'
    & certutil.exe -f -addstore Root $publicCert | Out-Null
    if ($LASTEXITCODE) { throw 'Could not trust the temporary CI certificate.' }
    Write-Output 'Signing and validating the installer with Windows Authenticode.'
    $null = Set-AuthenticodeSignature -FilePath $installer -Certificate $certificate -HashAlgorithm SHA256
    $signature = Get-AuthenticodeSignature -FilePath $installer
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) {
        throw ("Windows did not validate the signed installer: {0}" -f $signature.Status)
    }
    $source = [IO.File]::ReadAllText($installer)
    if ($source -notmatch '(?s)\$payload = @''\r?\n([A-Za-z0-9+/=\r\n]+)\r?\n''@') {
        throw 'The signed installer has no embedded payload.'
    }
    $bundle = Join-Path $staging 'bundle.zip'
    [IO.File]::WriteAllBytes($bundle, [Convert]::FromBase64String($Matches[1]))
    $payload = Join-Path $staging 'payload'
    Expand-Archive -LiteralPath $bundle -DestinationPath $payload
    foreach ($name in 'install.ps1', 'agent-lifecycle.ps1', 'update-agent.ps1', 'release-public-key.xml', 'manifest-key.txt') {
        if ((Get-FileHash (Join-Path $payload $name)).Hash -ne (Get-FileHash (Join-Path $PSScriptRoot $name)).Hash) {
            throw 'The signed installer asset has an unexpected script or public key.'
        }
    }
    if ((Get-FileHash (Join-Path $payload 'sysward-1.2.3-win-x64.zip')).Hash -ne (Get-FileHash $package).Hash) {
        throw 'The signed installer asset has an unexpected agent package.'
    }
    [IO.File]::WriteAllText($installer, $source.Replace('SysWard installer signature.', 'Changed installer signature.'),
        [Text.UTF8Encoding]::new($true))
    if ((Get-AuthenticodeSignature -FilePath $installer).Status -eq 'Valid') {
        throw 'Windows accepted a changed installer.'
    }
    Write-Output 'Windows verified the full-size Authenticode installer and rejected changes.'
} finally {
    if ($certificate) {
        Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($certificate.Thumbprint)" -DeleteKey -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath "Cert:\LocalMachine\Root\$($certificate.Thumbprint)" -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath $staging -Recurse -Force
}
