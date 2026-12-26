$SysWardRoot = Join-Path $env:ProgramFiles 'SysWard'
$SysWardService = 'SysWard'
$SysWardTask = 'SysWard Agent Update'
$SysWardConfig = Join-Path $SysWardRoot 'agent.json'
$SysWardSwap = Join-Path $SysWardRoot 'service-swap.json'

function Assert-SysWardEndpoint([uri]$Endpoint, [bool]$AllowHttp) {
    if (!$Endpoint.IsAbsoluteUri -or $Endpoint.UserInfo -or $Endpoint.Fragment -or $Endpoint.Query -or
        ($Endpoint.Scheme -ne 'https' -and !($AllowHttp -and $Endpoint.Scheme -eq 'http'))) {
        throw 'Use an absolute HTTPS URL for SysWard. HTTP requires the explicit lab option.'
    }
}


function Get-SysWardGitHubRedirect([uri]$Current, [uri]$Location, [string]$RepositoryPath, [string]$Asset) {
    if (!$Location) { throw 'GitHub release redirect is missing its destination.' }
    $next = [uri]::new($Current, $Location)
    if ($next.Scheme -ne 'https' -or !$next.IsDefaultPort -or $next.UserInfo -or $next.Fragment) {
        throw 'GitHub release redirect must use HTTPS on the default port.'
    }
    if ($Current.Host -eq 'github.com') {
        if ($Current.AbsolutePath -eq "$RepositoryPath/releases/latest/download/$Asset") {
            $tagged = '^{0}/releases/download/v[0-9]+\.[0-9]+\.[0-9]+/{1}$' -f
                [regex]::Escape($RepositoryPath), [regex]::Escape($Asset)
            if ($next.Host -eq 'github.com' -and !$next.Query -and $next.AbsolutePath -cmatch $tagged) {
                return $next
            }
        } elseif ($next.Host -eq 'release-assets.githubusercontent.com' -and
            $next.AbsolutePath.StartsWith('/github-production-release-asset/', [StringComparison]::Ordinal)) {
            return $next
        }
    }
    throw 'GitHub release redirect crossed an unexpected repository or asset host.'
}

function Receive-SysWardGitHubAsset([uri]$ReleaseBase, [string]$Asset, [string]$Destination, [int]$Timeout) {
    $pattern = '^(?<repo>/[A-Za-z0-9-]+/[A-Za-z0-9_.-]+)/releases/(latest/download|download/v[0-9]+\.[0-9]+\.[0-9]+(-canary)?)$'
    Assert-SysWardEndpoint $ReleaseBase $false
    if ($ReleaseBase.Host -ne 'github.com' -or !$ReleaseBase.IsDefaultPort -or $ReleaseBase.AbsolutePath -cnotmatch $pattern) {
        throw 'Use a GitHub Windows release asset URL for the update channel.'
    }
    $repositoryPath = $Matches.repo
    $current = [uri]("$($ReleaseBase.AbsoluteUri)/$Asset")
    $taggedBase = $ReleaseBase
    Add-Type -AssemblyName System.Net.Http
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $client = [Net.Http.HttpClient]::new($handler)
    $deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds($Timeout))
    try {
        for ($hop = 0; $hop -lt 3; $hop++) {
            $response = $client.GetAsync($current, [Net.Http.HttpCompletionOption]::ResponseHeadersRead,
                $deadline.Token).GetAwaiter().GetResult()
            try {
                if ([int]$response.StatusCode -in 301, 302, 303, 307, 308) {
                    $current = Get-SysWardGitHubRedirect $current $response.Headers.Location $repositoryPath $Asset
                    if ($current.Host -eq 'github.com') {
                        $taggedBase = [uri]::new($current, '.')
                        $taggedBase = [uri]($taggedBase.AbsoluteUri.TrimEnd('/'))
                    }
                    continue
                }
                if ([int]$response.StatusCode -ne 200) {
                    throw ('GitHub release asset {0} returned HTTP {1}.' -f $Asset, [int]$response.StatusCode)
                }
                if ($taggedBase.AbsolutePath.EndsWith('/latest/download', [StringComparison]::Ordinal)) {
                    throw 'GitHub did not resolve the latest release to a versioned tag.'
                }
                $body = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
                $file = [IO.File]::Open($Destination, [IO.FileMode]::CreateNew)
                try {
                    [void]$body.CopyToAsync($file, 81920, $deadline.Token).GetAwaiter().GetResult()
                } finally {
                    $file.Dispose()
                }
                return $taggedBase
            } finally {
                $response.Dispose()
            }
        }
        throw 'GitHub release download exceeded the redirect limit.'
    } finally {
        $deadline.Dispose()
        $client.Dispose()
    }
}

function Assert-SysWardReleaseChannel([uri]$ReleaseBase, [object]$Manifest) {
    $tag = $ReleaseBase.Segments[-1]
    $expected = if ($tag.EndsWith('-canary', [StringComparison]::Ordinal)) { 'canary' } else { 'stable' }
    $expectedTag = "v$($Manifest.version)"
    if ($expected -ceq 'canary') { $expectedTag += '-canary' }
    if ($Manifest.channel -cne $expected -or $tag -cne $expectedTag) {
        throw 'The signed release does not match the configured GitHub channel and release tag.'
    }
}

function Initialize-SysWardRoot {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run the SysWard installer as an administrator.'
    }

    $directory = New-Item -ItemType Directory -Force -Path $SysWardRoot
    if (($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw 'The SysWard installation directory must not be a reparse point.'
    }
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
        $account = [Security.Principal.SecurityIdentifier]::new($sid)
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $account, 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow'))
    }
    Set-Acl -LiteralPath $SysWardRoot -AclObject $acl
}

function Enter-SysWardOperation([int]$TimeoutSeconds = 30) {
    $directory = Get-Item -LiteralPath $SysWardRoot -Force
    if (!$directory.PSIsContainer -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The SysWard installation directory must be a regular directory.'
    }
    $path = Join-Path $SysWardRoot 'operation.lock'
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        try {
            return [IO.File]::Open($path, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        } catch [IO.IOException] {
            if ([DateTime]::UtcNow -ge $deadline) { throw }
            Start-Sleep -Milliseconds 250
        }
    } while ($true)
}

function Suspend-SysWardUpdater {
    $task = Get-ScheduledTask -TaskName $SysWardTask -ErrorAction SilentlyContinue
    if (!$task -or !$task.Settings.Enabled) { return }
    Disable-ScheduledTask -TaskName $SysWardTask | Out-Null
    try {
        $scheduler = New-Object -ComObject Schedule.Service
        $scheduler.Connect()
        $registered = $scheduler.GetFolder('\').GetTask($SysWardTask)
        $deadline = [DateTime]::UtcNow.AddMinutes(3)
        while ($registered.GetInstances(0).Count -gt 0) {
            if ([DateTime]::UtcNow -ge $deadline) { throw 'The previous SysWard updater is still running.' }
            Start-Sleep -Milliseconds 500
        }
    } catch {
        Enable-ScheduledTask -TaskName $SysWardTask | Out-Null
        throw
    }
    return $true
}

function Write-SysWardJson([string]$Path, [object]$Value) {
    $temp = "$Path.tmp"
    [IO.File]::WriteAllText($temp, ($Value | ConvertTo-Json -Depth 4 -Compress))
    if ([IO.File]::Exists($Path)) {
        [IO.File]::Replace($temp, $Path, "$Path.bak")
        Remove-Item -LiteralPath "$Path.bak"
    } else {
        [IO.File]::Move($temp, $Path)
    }
}

function Get-SysWardService {
    Get-CimInstance Win32_Service -Filter "Name='SysWard'"
}

function Stop-SysWardService {
    $service = Get-Service -Name $SysWardService -ErrorAction SilentlyContinue
    if ($service -and $service.Status -ne 'Stopped') {
        Stop-Service -InputObject $service -ErrorAction Stop
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(45))
    }
}

function Set-SysWardServicePath([string]$CommandLine) {
    $service = Get-SysWardService
    if (!$service) {
        New-Service -Name $SysWardService -DisplayName 'SysWard Agent' -BinaryPathName $CommandLine -StartupType Automatic |
            Out-Null
        & sc.exe failure $SysWardService reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null
        if ($LASTEXITCODE) { throw 'Could not configure SysWard service recovery.' }
        return
    }
    if ($service.StartName -ne 'LocalSystem') {
        throw 'The SysWard service must run as LocalSystem.'
    }
    $result = Invoke-CimMethod -InputObject $service -MethodName Change -Arguments @{
        PathName = $CommandLine
        StartMode = 'Automatic'
    }
    if ($result.ReturnValue -ne 0) {
        throw "Windows could not update the SysWard service path (return value $($result.ReturnValue))."
    }
}

function Wait-SysWardCheckIn([string]$Version) {
    $ready = Join-Path $SysWardRoot 'ready.json'
    $deadline = [DateTime]::UtcNow.AddMinutes(3)
    do {
        $service = Get-SysWardService
        if (!$service -or $service.State -eq 'Stopped') {
            throw 'The SysWard service stopped before its first check-in.'
        }
        if (Test-Path -LiteralPath $ready) {
            $checkIn = Get-Content -LiteralPath $ready -Raw | ConvertFrom-Json
            if ($checkIn.ProcessId -eq $service.ProcessId -and $checkIn.Version -eq $Version -and
                $service.State -eq 'Running') {
                return
            }
        }
        Start-Sleep -Seconds 2
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "SysWard $Version did not check in within three minutes."
}

function Restore-SysWardService {
    if (!(Test-Path -LiteralPath $SysWardSwap)) { return }
    $previous = Get-Content -LiteralPath $SysWardSwap -Raw | ConvertFrom-Json
    Stop-SysWardService
    if ($previous.CommandLine) {
        Set-SysWardServicePath $previous.CommandLine
        if ($previous.WasRunning) { Start-Service -Name $SysWardService }
    } elseif (Get-SysWardService) {
        & sc.exe delete $SysWardService | Out-Null
        if ($LASTEXITCODE) { throw 'Could not remove the failed service registration.' }
    }
    Remove-Item -LiteralPath $SysWardSwap
}

function Install-SysWardPackage([string]$Package) {
    $stage = Join-Path $SysWardRoot ('stage-' + [Guid]::NewGuid())
    try {
        Expand-Archive -LiteralPath $Package -DestinationPath $stage
        $exe = Join-Path $stage 'SysWard.exe'
        if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'The package has no SysWard.exe.' }
        $version = (& $exe --version | Select-Object -Last 1)
        if ($LASTEXITCODE -ne 0 -or $version -notmatch '^\d+\.\d+\.\d+$') {
            throw 'The package did not report a valid SysWard version.'
        }
        return @{ Directory = $stage; Exe = $exe; Version = $version }
    } catch {
        if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
        throw
    }
}

function Start-SysWardPackage([hashtable]$Package) {
    $existing = Get-SysWardService
    if ($existing -and $existing.StartName -ne 'LocalSystem') { throw 'The SysWard service must run as LocalSystem.' }
    Write-SysWardJson $SysWardSwap @{
        CommandLine = $existing.PathName
        WasRunning = ($existing.State -eq 'Running')
    }
    try {
        Stop-SysWardService
        $ready = Join-Path $SysWardRoot 'ready.json'
        if (Test-Path -LiteralPath $ready) { Remove-Item -LiteralPath $ready }
        Set-SysWardServicePath ('"{0}" --service' -f $Package.Exe)
        Start-Service -Name $SysWardService
        Wait-SysWardCheckIn $Package.Version
        Remove-Item -LiteralPath $SysWardSwap
    } catch {
        $installError = $_
        try { Restore-SysWardService }
        catch { throw "The new agent failed ($installError), and restoring the service failed ($_)." }
        throw $installError
    }
}

function Register-SysWardUpdater {
    $script = Join-Path $SysWardRoot 'update-agent.ps1'
    $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $argument = '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}"' -f $script
    $action = New-ScheduledTaskAction -Execute $powershell -Argument $argument
    $regular = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(5) -RepetitionInterval (New-TimeSpan -Minutes 30)
    $startup = New-ScheduledTaskTrigger -AtStartup
    $settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 15)
    Register-ScheduledTask -TaskName $SysWardTask -Action $action -Trigger @($regular, $startup) -Settings $settings -User 'SYSTEM' -RunLevel Highest -Force |
        Out-Null
}

function Test-SysWardManifestEnrollment([string]$Directory) {
    $path = Join-Path $Directory 'manifest-key.txt'
    $pin = [IO.File]::ReadAllText($path)
    if ($pin -cmatch '\Aunenrolled(\r?\n)?\z') { return $false }
    $tool = Join-Path $Directory 'verify-manifest.exe'
    $status = & $tool $path
    if ($LASTEXITCODE -ne 0 -or $status -cne 'ML-DSA-65 key') {
        throw 'The installed ML-DSA-65 trust file is invalid.'
    }
    return $true
}

function Assert-SysWardManifestSignature([string]$Directory, [string]$Manifest, [string]$Signature) {
    $tool = Join-Path $Directory 'verify-manifest.exe'
    $pin = Join-Path $Directory 'manifest-key.txt'
    $status = & $tool $pin $Manifest $Signature
    if ($LASTEXITCODE -ne 0 -or $status -cne 'ML-DSA-65 verified') {
        throw 'The ML-DSA-65 signature on the Windows manifest failed verification.'
    }
}
