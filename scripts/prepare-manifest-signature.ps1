param([Parameter(Mandatory)][string]$ReleaseDirectory)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'agent-lifecycle.ps1')
$pin = Join-Path $PSScriptRoot 'manifest-key.txt'
$proof = Join-Path $ReleaseDirectory 'manifest.mldsa'
if (Test-Path -LiteralPath $proof) { throw 'Choose a fresh release directory.' }
if ([IO.File]::ReadAllText($pin) -cmatch '\Aunenrolled(\r?\n)?\z') {
    if ($env:WINDOWS_MANIFEST_SIGNATURE) { throw 'No active ML-DSA-65 trust key.' }
    return
}
if (!$env:WINDOWS_MANIFEST_SIGNATURE) { throw 'The enrolled channel requires an offline signature.' }
$workspace = Join-Path ([IO.Path]::GetTempPath()) ('sysward-verify-' + [Guid]::NewGuid())
$null = New-Item -ItemType Directory -Path $workspace
try {
    Copy-Item -LiteralPath $pin -Destination $workspace
    $tool = Join-Path $workspace 'verify-manifest.exe'
    Push-Location (Join-Path $PSScriptRoot 'manifest')
    try {
        & go build -trimpath -o $tool ./verify
        if ($LASTEXITCODE) { throw 'Could not build the Windows manifest verifier.' }
    } finally {
        Pop-Location
    }
    $signature = Join-Path $workspace 'manifest.mldsa'
    [IO.File]::WriteAllBytes($signature, [Convert]::FromBase64String($env:WINDOWS_MANIFEST_SIGNATURE))
    Assert-SysWardManifestSignature $workspace (Join-Path $ReleaseDirectory 'manifest.json') $signature
    [IO.File]::Copy($signature, $proof, $false)
} finally {
    Remove-Item -LiteralPath $workspace -Recurse -Force
}
