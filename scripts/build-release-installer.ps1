param(
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$package = Get-Item -LiteralPath $PackagePath
if ($package.PSIsContainer -or $package.Name -cnotmatch '^sysward-[0-9]+\.[0-9]+\.[0-9]+-win-x64\.zip$') {
    throw 'Select a versioned Windows x64 release ZIP.'
}
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
if (Test-Path -LiteralPath $destination) { throw 'Choose a new installer output file.' }

$staging = Join-Path ([IO.Path]::GetTempPath()) ('sysward-installer-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $staging
try {
    $payload = 'install.ps1', 'agent-lifecycle.ps1', 'update-agent.ps1', 'release-public-key.xml', 'manifest-key.txt' |
        ForEach-Object { Join-Path $PSScriptRoot $_ }
    $pin = Join-Path $PSScriptRoot 'manifest-key.txt'
    if ([IO.File]::ReadAllText($pin) -cnotmatch '\Aunenrolled(\r?\n)?\z') {
        $tool = Join-Path $staging 'verify-manifest.exe'
        Push-Location (Join-Path $PSScriptRoot 'manifest')
        try {
            & go build -trimpath -o $tool ./verify
            if ($LASTEXITCODE) { throw 'Could not build the Windows manifest verifier.' }
        } finally {
            Pop-Location
        }
        $status = & $tool $pin
        if ($LASTEXITCODE -ne 0 -or $status -cne 'ML-DSA-65 key') {
            throw 'Invalid Windows manifest key.'
        }
        $payload += $tool
    }
    $archive = Join-Path $staging 'installer.zip'
    Compress-Archive -LiteralPath ($payload + $package.FullName) -DestinationPath $archive -CompressionLevel NoCompression
    $encoded = [Convert]::ToBase64String([IO.File]::ReadAllBytes($archive), [Base64FormattingOptions]::InsertLineBreaks)
    $template = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'installer-bootstrap.ps1'))
    $source = $template.Replace('__SYSWARD_INSTALLER_PAYLOAD__', $encoded)
    # Windows PowerShell Authenticode uses the BOM to recognize UTF-8.
    [IO.File]::WriteAllText($destination, ($source -replace '\r?\n', "`r`n"), [Text.UTF8Encoding]::new($true))
} finally {
    Remove-Item -LiteralPath $staging -Recurse -Force
}
