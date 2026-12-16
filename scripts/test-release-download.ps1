$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'agent-lifecycle.ps1')

$repo = '/sysward/windows-agent-source'
$asset = 'manifest.json'
$latest = "https://github.com$repo/releases/latest/download/$asset"
$taggedPath = "$repo/releases/download/v1.2.3/$asset"
$tagged = Get-SysWardGitHubRedirect $latest $taggedPath $repo $asset
if ($tagged.AbsoluteUri -cne "https://github.com$taggedPath") {
    throw 'The latest release did not resolve to the expected tag.'
}
$cdn = 'https://release-assets.githubusercontent.com/github-production-release-asset/123/asset?token=example'
if ((Get-SysWardGitHubRedirect $tagged $cdn $repo $asset).AbsoluteUri -cne $cdn) {
    throw 'The versioned release did not resolve to the signed CDN URL.'
}

function Assert-RedirectRejected([uri]$Current, [uri]$Location) {
    try {
        $null = Get-SysWardGitHubRedirect $Current $Location $repo $asset
    } catch {
        return
    }
    throw "Unexpectedly accepted release redirect to $Location."
}

Assert-RedirectRejected $latest ("/other/project/releases/download/v1.2.3/$asset")
Assert-RedirectRejected $latest ("$repo/releases/download/v1.2.3/manifest.sig")
Assert-RedirectRejected $latest ("$repo/releases/download/v1.2.3-canary/$asset")
Assert-RedirectRejected $latest $cdn
Assert-RedirectRejected $tagged $taggedPath
Assert-RedirectRejected $tagged ($cdn -replace '^https:', 'http:')
Assert-RedirectRejected $tagged ($cdn -replace '\.com/', '.com:444/')
Assert-RedirectRejected $tagged ($cdn -replace '\.com/', '.com.example.org/')
Assert-RedirectRejected $tagged ($cdn -replace 'https://', 'https://user@')
Assert-RedirectRejected $tagged ($cdn -replace '/github-production-release-asset/', '/other/')
Assert-RedirectRejected $cdn 'https://example.org/'
Write-Output 'GitHub release redirect checks passed.'

$stable = [uri]"https://github.com$repo/releases/download/v1.2.3"
$canary = [uri]"https://github.com$repo/releases/download/v1.2.3-canary"
Assert-SysWardReleaseChannel $stable @{ version = '1.2.3'; channel = 'stable' }
Assert-SysWardReleaseChannel $canary @{ version = '1.2.3'; channel = 'canary' }
foreach ($manifest in @(
    @{ version = '1.2.3'; channel = 'canary' },
    @{ version = '1.2.3' },
    @{ version = '1.2.4'; channel = 'stable' }
)) {
    $rejected = $false
    try { Assert-SysWardReleaseChannel $stable $manifest } catch { $rejected = $true }
    if (!$rejected) { throw 'Accepted a release for the wrong channel or version.' }
}

$SysWardRoot = Join-Path ([IO.Path]::GetTempPath()) ('sysward-lock-test-' + [guid]::NewGuid())
$null = New-Item -ItemType Directory -Path $SysWardRoot
try {
    $lock = Enter-SysWardOperation 0
    try {
        $blocked = $false
        try {
            $duplicate = Enter-SysWardOperation 0
            $duplicate.Dispose()
        } catch [IO.IOException] { $blocked = $true }
        if (!$blocked) { throw 'A second updater opened the exclusive lock.' }
    } finally {
        $lock.Dispose()
    }
    $reacquired = Enter-SysWardOperation 0
    $reacquired.Dispose()
} finally {
    Remove-Item -LiteralPath $SysWardRoot -Recurse -Force
}
Write-Output 'Signed release channel and operation lock checks passed.'
