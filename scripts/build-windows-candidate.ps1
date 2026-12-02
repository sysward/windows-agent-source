param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')]
    [string]$Version,

    [Parameter(Mandatory)]
    [ValidatePattern('^[a-f0-9]{40}$')]
    [string]$Revision,

    [string]$SourceDirectory = (Split-Path -Parent $PSScriptRoot),

    [Parameter(Mandatory)]
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $SourceDirectory).Path
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $destination) {
    throw 'Use a new candidate output directory.'
}

$head = git -C $root rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -cne $Revision) {
    throw 'The source checkout does not match the requested revision.'
}
$changes = git -C $root status --porcelain --untracked-files=all
if ($LASTEXITCODE -ne 0 -or $changes) {
    throw 'Build from a clean source checkout.'
}

$temporary = Join-Path ([IO.Path]::GetTempPath()) ('sysward-candidate-' + [guid]::NewGuid().ToString('N'))
$published = Join-Path $temporary 'win-x64'
try {
    dotnet test (Join-Path $root 'SysWard.sln') -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Windows agent tests failed.' }

    dotnet publish (Join-Path $root 'SysWard.csproj') -c Release -r win-x64 --self-contained "-p:Version=$Version" -o $published --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Windows x64 publish failed.' }
    $actual = & (Join-Path $published 'SysWard.exe') --version
    if ($LASTEXITCODE -ne 0 -or $actual -cne $Version) {
        throw 'The published executable has the wrong version.'
    }

    $name = "sysward-$Version-win-x64.zip"
    $package = Join-Path $temporary $name
    Compress-Archive -Path (Join-Path $published '*') -DestinationPath $package
    $receipt = [ordered]@{
        revision = $Revision
        version = $Version
        runtime = 'win-x64'
        name = $name
        sha256 = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    $null = New-Item -ItemType Directory -Path $destination
    Move-Item -LiteralPath $package -Destination $destination
    $receipt | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $destination 'agent-candidate.json') -Encoding utf8
    $receipt | ConvertTo-Json -Compress
}
finally {
    if (Test-Path -LiteralPath $temporary) {
        Remove-Item -LiteralPath $temporary -Recurse -Force
    }
}
