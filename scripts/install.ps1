[CmdletBinding(DefaultParameterSetName = 'Install')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Install')][string]$PackagePath,
    [Parameter(Mandatory, ParameterSetName = 'Install')][uri]$ServerUrl,
    [Parameter(ParameterSetName = 'Install')][uri]$UpdateUrl,
    [Parameter(ParameterSetName = 'Install')][string]$SigningKeyPath,
    [Parameter(ParameterSetName = 'Install')][switch]$AllowInsecureHttp,
    [Parameter(Mandatory, ParameterSetName = 'Uninstall')][switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. (Join-Path $PSScriptRoot 'agent-lifecycle.ps1')
Initialize-SysWardRoot
$lock = Enter-SysWardOperation
$resumeUpdater = $false
try {
    $resumeUpdater = Suspend-SysWardUpdater
    Restore-SysWardService
    if ($Uninstall) {
        if (Get-ScheduledTask -TaskName $SysWardTask -ErrorAction SilentlyContinue) {
            Unregister-ScheduledTask -TaskName $SysWardTask -Confirm:$false
        }
        Stop-SysWardService
        if (Get-SysWardService) {
            & sc.exe delete $SysWardService | Out-Null
            if ($LASTEXITCODE) { throw 'Could not unregister the SysWard service.' }
        }
        Write-Output 'SysWard service and update task removed.'
        $resumeUpdater = $false
        return
    }

    Assert-SysWardEndpoint $ServerUrl $AllowInsecureHttp
    if ([bool]$UpdateUrl -ne [bool]$SigningKeyPath) {
        throw 'Automatic updates require both an update URL and a release signing public key.'
    }
    if ($UpdateUrl) { Assert-SysWardEndpoint $UpdateUrl $AllowInsecureHttp }

    $enrolled = Test-SysWardManifestEnrollment $PSScriptRoot
    $installedKey = Join-Path $SysWardRoot 'manifest-key.txt'
    if (!$enrolled -and (Test-Path -LiteralPath $installedKey) -and
        (Test-SysWardManifestEnrollment $SysWardRoot)) {
        throw 'This installer cannot remove an enrolled Windows update key.'
    }

    $oldConfig = if (Test-Path -LiteralPath $SysWardConfig) {
        Get-Content -LiteralPath $SysWardConfig -Raw
    }
    $oldSettings = if ($oldConfig) {
        try { $oldConfig | ConvertFrom-Json } catch { $null }
    }
    $apiKey = $env:SYSWARD_API_KEY
    $server = $ServerUrl.AbsoluteUri.TrimEnd('/')
    if (!$apiKey -and $oldSettings.ServerUrl -eq $server) {
        $apiKey = $oldSettings.ApiKey
    }
    if ([string]::IsNullOrWhiteSpace($apiKey)) { throw 'Set SYSWARD_API_KEY before running the installer.' }
    $signingKey = if ($SigningKeyPath) {
        [IO.File]::ReadAllText((Resolve-Path -LiteralPath $SigningKeyPath).Path).Trim()
    }
    $releaseUrl = if ($UpdateUrl) { $UpdateUrl.AbsoluteUri.TrimEnd('/') }
    $package = Install-SysWardPackage (Resolve-Path -LiteralPath $PackagePath).Path
    $settings = @{
        ServerUrl = $server
        ApiKey = $apiKey
        UpdateUrl = $releaseUrl
        SigningKey = $signingKey
        AllowInsecureHttp = [bool]$AllowInsecureHttp
    }
    if ($oldSettings.ServerUrl -eq $server -and $oldSettings.ApiKey -ceq $apiKey -and
        $oldSettings.PSObject.Properties.Name -contains 'NuGetArtifacts') {
        $settings.NuGetArtifacts = $oldSettings.NuGetArtifacts
    }
    try {
        Write-SysWardJson $SysWardConfig $settings
        Start-SysWardPackage $package
    } catch {
        if ($oldConfig) {
            Write-SysWardJson $SysWardConfig ($oldConfig | ConvertFrom-Json)
        } elseif (Test-Path -LiteralPath $SysWardConfig) {
            Remove-Item -LiteralPath $SysWardConfig
        }
        throw
    }
    $files = @('agent-lifecycle.ps1')
    if ($enrolled) { $files += 'verify-manifest.exe' }
    $files += @('manifest-key.txt', 'update-agent.ps1')
    foreach ($file in $files) {
        $source = Join-Path $PSScriptRoot $file
        $destination = Join-Path $SysWardRoot $file
        if ($source -ne $destination) { Copy-Item -LiteralPath $source -Destination $destination -Force }
    }
    if ($UpdateUrl) {
        Register-SysWardUpdater
    } elseif (Get-ScheduledTask -TaskName $SysWardTask -ErrorAction SilentlyContinue) {
        Unregister-ScheduledTask -TaskName $SysWardTask -Confirm:$false
    }
    $resumeUpdater = $false
    Write-Output "SysWard $($package.Version) is installed and checked in."
} finally {
    try {
        if ($resumeUpdater) { Enable-ScheduledTask -TaskName $SysWardTask | Out-Null }
    } finally {
        $lock.Dispose()
    }
}
