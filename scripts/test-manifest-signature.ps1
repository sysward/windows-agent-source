$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'agent-lifecycle.ps1')

function Assert-Rejected([scriptblock]$Operation) {
    try { & $Operation } catch { return }
    throw 'Unexpectedly accepted an invalid manifest or missing trust file.'
}

$workspace = Join-Path ([IO.Path]::GetTempPath()) ('sysward proof ' + [Guid]::NewGuid())
$null = New-Item -ItemType Directory -Path $workspace
try {
    $release = Join-Path $workspace 'release'
    $null = New-Item -ItemType Directory -Path $release
    $publish = Join-Path $workspace 'prepare-manifest-signature.ps1'
    $pin = Join-Path $workspace 'manifest-key.txt'
    $tool = Join-Path $workspace 'verify-manifest.exe'
    $manifest = Join-Path $release 'manifest.json'
    $proof = Join-Path $release 'manifest.mldsa'
    foreach ($file in 'manifest','prepare-manifest-signature.ps1','agent-lifecycle.ps1','update-agent.ps1',
                        'install.ps1','build-release-installer.ps1','installer-bootstrap.ps1','release-public-key.xml') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $workspace -Recurse
    }
    Assert-Rejected { Test-SysWardManifestEnrollment $workspace }
    [IO.File]::WriteAllText($pin, "unenrolled`n")
    if (Test-SysWardManifestEnrollment $workspace) { throw 'Unexpected enrollment.' }
    & $publish -ReleaseDirectory $release
    if (Test-Path $proof) { throw 'The original channel must not publish an offline signature.' }
    Push-Location (Join-Path $workspace 'manifest')
    try {
        & go test -count=1 . -args -fixture $workspace
        if ($LASTEXITCODE) { throw 'The fixture failed.' }
        & go build -trimpath -o $tool ./verify
        if ($LASTEXITCODE) { throw 'The verifier build failed.' }
    } finally {
        Pop-Location
    }
    if (!(Test-SysWardManifestEnrollment $workspace)) { throw 'The fixture is not enrolled.' }
    Move-Item -LiteralPath (Join-Path $workspace 'manifest.json') -Destination $manifest
    Assert-Rejected { & $publish -ReleaseDirectory $release }
    $sig = [IO.File]::ReadAllBytes((Join-Path $workspace 'manifest.mldsa'))
    $env:WINDOWS_MANIFEST_SIGNATURE = [Convert]::ToBase64String($sig)
    & $publish -ReleaseDirectory $release
    Assert-SysWardManifestSignature $workspace $manifest $proof
    $package = Join-Path $workspace 'sysward-1.2.3-win-x64.zip'
    [IO.File]::WriteAllText($package, 'test fixture')
    $installer = Join-Path $workspace 'installer.ps1'
    & (Join-Path $workspace 'build-release-installer.ps1') -PackagePath $package -OutputPath $installer
    $source = [IO.File]::ReadAllText($installer)
    if ($source -notmatch '(?s)\$payload = @''\r?\n([A-Za-z0-9+/=\r\n]+)\r?\n''@') {
        throw 'The enrolled installer has no embedded payload.'
    }
    $bundle = Join-Path $workspace 'bundle.zip'
    [IO.File]::WriteAllBytes($bundle, [Convert]::FromBase64String($Matches[1]))
    $installed = Join-Path $workspace 'installed'
    Expand-Archive -LiteralPath $bundle -DestinationPath $installed
    if (!(Test-SysWardManifestEnrollment $installed)) { throw 'The installer lost its trusted key.' }
    Assert-SysWardManifestSignature $installed $manifest $proof
    $sig[0] = $sig[0] -bxor 1
    [IO.File]::WriteAllBytes($proof, $sig)
    Assert-Rejected { Assert-SysWardManifestSignature $installed $manifest $proof }
    Remove-Item -LiteralPath $proof -Force
    Assert-Rejected { Assert-SysWardManifestSignature $installed $manifest $proof }
    $env:WINDOWS_MANIFEST_SIGNATURE = [Convert]::ToBase64String($sig)
    Assert-Rejected { & $publish -ReleaseDirectory $release }
    if (Test-Path $proof) { throw 'A failed review wrote a signature.' }
    Remove-Item -LiteralPath (Join-Path $installed 'verify-manifest.exe') -Force
    Assert-Rejected { Test-SysWardManifestEnrollment $installed }
    $updater = [IO.File]::ReadAllText((Join-Path $installed 'update-agent.ps1'))
    $steps = @('VerifyData(', 'Test-SysWardManifestEnrollment', 'Assert-SysWardManifestSignature',
               '$manifest = [Text.Encoding]', 'Install-SysWardPackage')
    $last = -1
    foreach ($step in $steps) {
        $offset = $updater.IndexOf($step, $last + 1, [StringComparison]::Ordinal)
        if ($offset -le $last) { throw "Missing or misplaced update step $step" }
        $last = $offset
    }
    if (!(Test-SysWardManifestEnrollment $workspace)) { throw 'The control key changed.' }
    Write-Output 'The enrolled and original Windows update paths passed.'
} finally {
    Remove-Item Env:WINDOWS_MANIFEST_SIGNATURE -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $workspace -Recurse -Force
}
