[CmdletBinding(DefaultParameterSetName = 'Install')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Install')][uri]$ServerUrl,
    [Parameter(ParameterSetName = 'Install')][uri]$UpdateUrl =
        'https://github.com/sysward/windows-agent-source/releases/latest/download',
    [Parameter(ParameterSetName = 'Install')][switch]$AllowInsecureHttp,
    [Parameter(Mandatory, ParameterSetName = 'Uninstall')][switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if ((Get-AuthenticodeSignature -FilePath $PSCommandPath).Status -ne 'Valid') {
    throw 'Windows could not validate the SysWard installer signature.'
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run the SysWard installer as an administrator.'
}

$payload = @'
__SYSWARD_INSTALLER_PAYLOAD__
'@
$programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
$staging = Join-Path $programFiles ('SysWardSetup-' + [Guid]::NewGuid())
$null = New-Item -ItemType Directory -Path $staging
try {
    $archive = Join-Path $staging 'installer.zip'
    [IO.File]::WriteAllBytes($archive, [Convert]::FromBase64String($payload))
    Expand-Archive -LiteralPath $archive -DestinationPath $staging
    $installer = Join-Path $staging 'install.ps1'
    if ($Uninstall) {
        & $installer -Uninstall
        return
    }
    $package = @(Get-ChildItem -LiteralPath $staging -Filter 'sysward-*-win-x64.zip' -File)
    if ($package.Count -ne 1) { throw 'The installer must contain one Windows agent package.' }
    $installOptions = @{
        PackagePath = $package[0].FullName
        ServerUrl = $ServerUrl
        UpdateUrl = $UpdateUrl
        SigningKeyPath = Join-Path $staging 'release-public-key.xml'
        AllowInsecureHttp = [bool]$AllowInsecureHttp
    }
    & $installer @installOptions
} finally {
    Remove-Item -LiteralPath $staging -Recurse -Force
}
