$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. (Join-Path $PSScriptRoot 'agent-lifecycle.ps1')

function Write-UpdateStatus([string]$State, [string]$Detail) {
    Write-SysWardJson (Join-Path $SysWardRoot 'update-status.json') @{
        CheckedAt = [DateTime]::UtcNow.ToString('o')
        State = $State
        Detail = $Detail
    }
}

$lock = Enter-SysWardOperation
try {
    Restore-SysWardService
    $config = Get-Content -LiteralPath $SysWardConfig -Raw | ConvertFrom-Json
    if (!$config.UpdateUrl -or !$config.SigningKey) { return }
    Assert-SysWardEndpoint $config.UpdateUrl $config.AllowInsecureHttp

    $service = Get-SysWardService
    if (!$service -or $service.PathName -notmatch '^"([^"]+)" --service$') {
        throw 'SysWard must be installed as a Windows service before it can update.'
    }
    $currentExe = $Matches[1]
    $currentVersion = & $currentExe --version
    if ($LASTEXITCODE -ne 0 -or $currentVersion -notmatch '^\d+\.\d+\.\d+$') {
        throw 'Could not determine the running agent version.'
    }

    $download = New-Item -ItemType Directory -Path (Join-Path $SysWardRoot ('download-' + [Guid]::NewGuid()))
    try {
        $manifestPath = Join-Path $download.FullName 'manifest.json'
        $signaturePath = Join-Path $download.FullName 'manifest.sig'
        $url = $config.UpdateUrl.TrimEnd('/')
        $github = ([uri]$url).Host -eq 'github.com'
        if ($github) {
            $releaseBase = Receive-SysWardGitHubAsset $url 'manifest.json' $manifestPath 30
            $null = Receive-SysWardGitHubAsset $releaseBase 'manifest.sig' $signaturePath 30
        } else {
            Invoke-WebRequest "$url/manifest.json" -UseBasicParsing -MaximumRedirection 0 -TimeoutSec 30 -OutFile $manifestPath
            Invoke-WebRequest "$url/manifest.sig" -UseBasicParsing -MaximumRedirection 0 -TimeoutSec 30 -OutFile $signaturePath
        }
        $manifestBytes = [IO.File]::ReadAllBytes($manifestPath)
        $signature = [IO.File]::ReadAllBytes($signaturePath)
        $rsa = [Security.Cryptography.RSACng]::new()
        try {
            try {
                if ($config.SigningKey -isnot [string]) { throw 'Expected a public-key string.' }
                $key = [xml]$config.SigningKey
                $parameters = New-Object Security.Cryptography.RSAParameters
                $parameters.Modulus = [Convert]::FromBase64String($key.RSAKeyValue.Modulus)
                $parameters.Exponent = [Convert]::FromBase64String($key.RSAKeyValue.Exponent)
                $rsa.ImportParameters($parameters)
            } catch {
                throw 'The configured release signing public key is invalid.'
            }
            if ($rsa.KeySize -lt 2048 -or !$rsa.VerifyData($manifestBytes, $signature,
                [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)) {
                throw 'Release manifest signature verification failed.'
            }
        } finally {
            $rsa.Dispose()
        }

        if (Test-SysWardManifestEnrollment $SysWardRoot) {
            $proof = Join-Path $download.FullName 'manifest.mldsa'
            if ($github) {
                $null = Receive-SysWardGitHubAsset $releaseBase 'manifest.mldsa' $proof 30
            } else {
                Invoke-WebRequest "$url/manifest.mldsa" -UseBasicParsing -MaximumRedirection 0 -TimeoutSec 30 -OutFile $proof
            }
            Assert-SysWardManifestSignature $SysWardRoot $manifestPath $proof
        }

        $manifest = [Text.Encoding]::UTF8.GetString($manifestBytes) | ConvertFrom-Json
        if ($manifest.version -notmatch '^\d+\.\d+\.\d+$' -or $manifest.sha256 -notmatch '^[a-fA-F0-9]{64}$') {
            throw 'The signed release manifest is invalid.'
        }
        if ($github) { Assert-SysWardReleaseChannel $releaseBase $manifest }
        if ([version]$manifest.version -le [version]$currentVersion) {
            Write-UpdateStatus 'current' $currentVersion
            return
        }

        $file = "sysward-$($manifest.version)-win-x64.zip"
        $zip = Join-Path $download.FullName $file
        if ($github) {
            $null = Receive-SysWardGitHubAsset $releaseBase $file $zip 240
        } else {
            Invoke-WebRequest "$url/$file" -UseBasicParsing -MaximumRedirection 0 -TimeoutSec 240 -OutFile $zip
        }
        if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $manifest.sha256) {
            throw 'The downloaded release does not match the signed SHA-256 hash.'
        }

        $package = Install-SysWardPackage $zip
        if ($package.Version -ne $manifest.version) {
            Remove-Item -LiteralPath $package.Directory -Recurse -Force
            throw 'The executable version does not match the signed release.'
        }
        Start-SysWardPackage $package
        Write-UpdateStatus 'updated' $package.Version
        Write-Output "SysWard updated from $currentVersion to $($package.Version)."
    } finally {
        Remove-Item -LiteralPath $download.FullName -Recurse -Force
    }
} catch {
    Write-UpdateStatus 'failed' $_.Exception.Message
    throw
} finally {
    $lock.Dispose()
}
