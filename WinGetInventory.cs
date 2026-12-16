using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace SysWard;

internal sealed partial class WinGetInventory
{
    private const int ScanLimit = 1_000;
    private const string Module = "Microsoft.WinGet.Client";
    // Upgrades are offered from pre-indexed repositories only: the community
    // repository and mirrors of that type. The Microsoft Store and REST
    // sources need agreements or a sign-in that LocalSystem does not have.
    private const string UpgradeSourceType = "Microsoft.PreIndexed.Package";
    private const int UpgradeTimeoutMs = 960_000;
    private const int ProductCodeLimit = 8;
    // How long to wait for the end of a script's output after it has exited.
    private const int StreamDrainMs = 5_000;
    // The most characters kept of one stream of a WinGet script. A complete
    // inventory of a few thousand packages is well under a megabyte.
    internal const int MaxStreamChars = 8 * 1024 * 1024;

    [JsonProperty("provider_state")] public string ProviderState { get; private set; } = "not_installed";
    [JsonProperty("installed_scan")] public string InstalledScan { get; private set; } = "not_run";
    [JsonProperty("packages")] public List<WinGetPackage> Packages { get; } = [];
    private string? PowerShell { get; set; }
    private string? Manifest { get; set; }

    // upgradeId is the catalog ID an upgrade job names, or null for a check-in.
    public static WinGetInventory Read(WindowsApplicationInventory applications, string? upgradeId = null)
    {
        var report = new WinGetInventory();
        if (Environment.OSVersion.Version.Build < 22000)
        {
            report.ProviderState = "unsupported";
            return report;
        }
        try
        {
            report.ProviderState = FindRuntime(out var powerShell, out var manifest);
            if (powerShell == null || manifest == null)
                return report;

            report.InstalledScan = "failed";
            var scan = ReadPackages(powerShell, manifest, upgradeId);
            report.ProviderState = "available";
            report.PowerShell = powerShell;
            report.Manifest = manifest;
            if (applications.MachineScan != "complete" || scan.Count >= ScanLimit)
            {
                report.InstalledScan = "partial";
                return report;
            }

            report.Packages.AddRange(LinkPackages(scan.Packages, applications.Applications));
            report.InstalledScan = "complete";
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning("WinGet inventory failed ({FailureType})", ex.GetType().Name);
        }
        return report;
    }

    // Links the catalog packages of a scan to this machine's uninstall
    // registrations and returns the ones linked to exactly one. A package
    // carries a candidate version only when it can be offered as an upgrade.
    internal static List<WinGetPackage> LinkPackages(IEnumerable<CatalogPackage> rows, IEnumerable<WindowsApplication> applications)
    {
        var packages = new List<WinGetPackage>();
        // The module can also return packaged apps. Require a matching
        // machine uninstall registration before associating a catalog ID.
        var machineApplications = applications.Where(app => app.Scope == "machine" && app.Version != null).ToArray();
        var registrations = machineApplications.ToLookup(app => (app.Name.ToUpperInvariant(), app.Version!.ToUpperInvariant()));
        var seen = new HashSet<(string, string, string)>();
        foreach (var row in rows)
        {
            if (row.Id == null || !CatalogId().IsMatch(row.Id) || row.SourceId == null ||
                !SourceId().IsMatch(row.SourceId) || string.IsNullOrWhiteSpace(row.Name) ||
                string.IsNullOrWhiteSpace(row.Version) || row.Version.Length > 128)
                continue;
            var matches = registrations[(row.Name.ToUpperInvariant(), row.Version.ToUpperInvariant())];
            string catalogId = row.Id.ToUpperInvariant();
            if (!matches.Any() && (catalogId is "7ZIP.7ZIP" or "MOZILLA.FIREFOX"))
                matches = machineApplications.Where(app => MatchesKnownRegistration(catalogId, app, row.Version));
            if (!matches.Any())
                matches = MatchByProductCode(machineApplications, row.Codes, row.Version);
            var distinct = matches.DistinctBy(app => (app.RegistrationId.ToUpperInvariant(), app.Architecture)).Take(2).ToArray();
            if (distinct.Length != 1 || !seen.Add((row.Id.ToUpperInvariant(), row.SourceId, row.Version.ToUpperInvariant())))
                continue;
            var app = distinct[0];
            packages.Add(new WinGetPackage(row.Id, row.SourceId, app.Version!, app.RegistrationId,
                app.Architecture, row.HasUpdate)
            { CandidateVersion = SelectCandidate(row.HasUpdate, row.Candidate, row.Version) });
        }
        // An upgrade names a package by its catalog ID. Offer none for an
        // ID that is installed more than once.
        foreach (var group in packages.GroupBy(package => package.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() > 1)
                foreach (var package in group)
                    package.CandidateVersion = null;
        }
        return packages;
    }

    // Locates PowerShell 7 and the machine-wide WinGet module, and returns the
    // provider state. Both paths are null unless every file the agent would
    // execute is protected from non-administrators.
    private static string FindRuntime(out string? powerShell, out string? manifest)
    {
        powerShell = null;
        manifest = null;
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var executable = Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe");
        var machineModule = FindMachineModule(programFiles);
        if (machineModule == null)
            return "not_installed";
        if (!File.Exists(executable) || !WindowsInstallationTrust.HasProtectedAcl(new FileInfo(executable), false) ||
            !WindowsInstallationTrust.ProtectedDirectoryChain(Path.GetDirectoryName(executable)!, programFiles) ||
            !WindowsInstallationTrust.ProtectedDirectoryChain(machineModule.DirectoryName!, programFiles) ||
            !ProtectedModuleTree(machineModule.Directory!))
            return "unavailable";
        powerShell = executable;
        manifest = machineModule.FullName;
        return "unavailable";
    }

    private static FileInfo? FindMachineModule(string programFiles)
    {
        FileInfo? selected = null;
        Version? selectedVersion = null;
        foreach (string shell in new[] { "PowerShell", "WindowsPowerShell" })
        {
            var modules = new DirectoryInfo(Path.Combine(programFiles, shell, "Modules", Module));
            if (!modules.Exists || !WindowsInstallationTrust.ProtectedDirectoryChain(modules.FullName, programFiles))
                continue;
            foreach (var directory in modules.EnumerateDirectories())
            {
                if (!Version.TryParse(directory.Name, out var version) || version <= selectedVersion ||
                    !WindowsInstallationTrust.HasProtectedAcl(directory, false))
                    continue;
                var manifest = new FileInfo(Path.Combine(directory.FullName, Module + ".psd1"));
                if (!manifest.Exists)
                    continue;
                selected = manifest;
                selectedVersion = version;
            }
        }
        return selected;
    }

    private static bool ProtectedModuleTree(DirectoryInfo module)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(module);
        int count = 0;
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if (++count > 1_024 || !WindowsInstallationTrust.HasProtectedAcl(entry, false))
                    return false;
                if (entry is DirectoryInfo nested)
                    pending.Push(nested);
            }
        }
        return true;
    }

    private static CatalogScan ReadPackages(string powerShell, string manifest, string? upgradeId)
    {
        // All executable paths are determined from the protected machine install.
        // No caller, repository or package data is interpolated into the script.
        string command = $$"""
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            Import-Module -Name $env:SYSWARD_WINGET_MANIFEST -WarningAction Stop
            $sources = @{}
            $upgradeSources = @{}
            foreach ($source in Get-WinGetSource -WarningAction Stop) {
                $key = "$($source.Name.ToLowerInvariant())|$($source.Type)|$($source.Argument)"
                $sources[$source.Name] = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($key))).ToLowerInvariant()
                $upgradeSources[$source.Name] = $source.Type -eq '{{UpgradeSourceType}}'
            }
            # Names of the machine-wide uninstall registrations, to keep only the
            # product codes that are registered on this machine.
            $registered = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($view in 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall') {
                foreach ($key in @(Get-ChildItem -LiteralPath $view -ErrorAction SilentlyContinue)) { [void]$registered.Add($key.PSChildName) }
            }
            $installed = @(Get-WinGetPackage -Count {{ScanLimit}} -WarningAction Stop)
            $rows = @($installed | ForEach-Object {
                if ($_.Source -and $sources.ContainsKey($_.Source)) {
                    # The candidate is the newest catalog version, and only when
                    # WinGet itself reports an update and ranks that version above
                    # the installed one.
                    $candidate = $null
                    if ($_.IsUpdateAvailable -and $upgradeSources[$_.Source]) {
                        $newest = @($_.AvailableVersions)[0]
                        if ($newest -and "$($_.CompareToVersion($newest))" -eq 'Lesser') { $candidate = "$newest" }
                    }
                    # The catalog's product codes for this package are the names of
                    # the uninstall registrations its installers create. The catalog
                    # is asked for them only where the answer can matter: a package
                    # with an update, which can become an offer, and the package an
                    # upgrade job names, which has no update left once the job has
                    # run and must still be found if the job is delivered again.
                    $codes = @()
                    if ($_.IsUpdateAvailable -or ($env:SYSWARD_WINGET_ID -and $_.Id -eq $env:SYSWARD_WINGET_ID)) {
                        try { $codes = @($_.GetPackageVersionInfo($_.InstalledVersion).ProductCodes) } catch {
                            try { $codes = @($_.GetPackageVersionInfo(@($_.AvailableVersions)[0]).ProductCodes) } catch { $codes = @() }
                        }
                    }
                    [pscustomobject]@{ id=$_.Id; name=$_.Name; version=$_.InstalledVersion; sourceId=$sources[$_.Source]; hasUpdate=$_.IsUpdateAvailable; candidate=$candidate; codes=@($codes | Where-Object { $_ -and $registered.Contains($_) } | Select-Object -First {{ProductCodeLimit}}) }
                }
            })
            [pscustomobject]@{ count=$installed.Count; packages=$rows } | ConvertTo-Json -Depth 4 -Compress
            """;
        var environment = new Dictionary<string, string>();
        if (upgradeId != null && CatalogId().IsMatch(upgradeId))
            environment["SYSWARD_WINGET_ID"] = upgradeId;
        var result = RunScript(powerShell, manifest, command, 45_000, killOnTimeout: true, environment);
        if (result.TimedOut)
            throw new TimeoutException("WinGet inventory timed out");
        if (result.Overflowed || result.ExitCode != 0 || result.Diagnostics.Length != 0)
            throw new InvalidOperationException("WinGet inventory did not complete");
        return JsonConvert.DeserializeObject<CatalogScan>(result.Output)
            ?? throw new InvalidDataException("Empty WinGet response");
    }

    // Runs one of the agent's own constant scripts in PowerShell 7. Values the
    // script needs travel in environment variables: the script text never
    // contains caller, catalog or package data.
    private static ScriptResult RunScript(string powerShell, string manifest, string command, int timeoutMs,
        bool killOnTimeout, IReadOnlyDictionary<string, string> environment)
    {
        var workingDir = Path.GetDirectoryName(powerShell)!;
        var start = new ProcessStartInfo(powerShell)
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        start.Environment["SYSWARD_WINGET_MANIFEST"] = manifest;
        start.Environment["PSModulePath"] = Path.Combine(workingDir, "Modules");
        foreach (var (name, value) in environment)
            start.Environment[name] = value;
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) })
            start.ArgumentList.Add(arg);
        return RunProcess(start, timeoutMs, killOnTimeout, StreamDrainMs, MaxStreamChars);
    }

    // Starts the process and collects what it writes. Once it has exited, the
    // end of its output is waited for no longer than drainMs: a program it
    // started (an installer that stays running) inherits the pipes and keeps
    // them open for as long as it lives. What arrived by then is the output.
    //
    // No more than maxChars of each stream is kept. The rest is still read,
    // so the process never blocks on a full pipe, and thrown away. The result
    // then says so, and every caller refuses it: half an answer is no answer.
    internal static ScriptResult RunProcess(ProcessStartInfo start, int timeoutMs, bool killOnTimeout, int drainMs,
        int maxChars = MaxStreamChars)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start PowerShell");
        var output = new BoundedText(maxChars);
        var diagnostics = new BoundedText(maxChars);
        var readers = new[] { Collect(process.StandardOutput, output), Collect(process.StandardError, diagnostics) };
        if (!process.WaitForExit(timeoutMs))
        {
            // An inventory read is safe to stop. An upgrade is not: leave the
            // installer WinGet started to finish by itself.
            if (killOnTimeout)
                process.Kill(entireProcessTree: true);
            return new ScriptResult(true, -1, "", "");
        }
        Task.WaitAll(readers, drainMs);
        lock (output)
            lock (diagnostics)
                return new ScriptResult(false, process.ExitCode, output.Text.ToString(), diagnostics.Text.ToString(),
                    output.Overflowed || diagnostics.Overflowed);
    }

    // What is kept of one stream: at most limit characters, and whether more came.
    private sealed class BoundedText(int limit)
    {
        public readonly StringBuilder Text = new();
        public bool Overflowed;

        public void Append(char[] buffer, int count)
        {
            int room = limit - Text.Length;
            if (count > room)
                Overflowed = true;
            if (room > 0)
                Text.Append(buffer, 0, Math.Min(count, room));
        }
    }

    // Hands everything the reader yields to the sink until the stream ends or
    // is closed under it, so the writer is never left waiting. Never throws.
    private static async Task Collect(StreamReader reader, BoundedText sink)
    {
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                lock (sink)
                    sink.Append(buffer, read);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or OperationCanceledException or InvalidOperationException)
        {
            // The process object was disposed while a child still held the pipe.
        }
    }

    internal sealed record ScriptResult(bool TimedOut, int ExitCode, string Output, string Diagnostics, bool Overflowed = false);

    // The script both Compare and Upgrade start with: load the module and find
    // the name of the source whose fingerprint the inventory reported.
    private const string ResolveSource = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        Import-Module -Name $env:SYSWARD_WINGET_MANIFEST -WarningAction Stop
        $sourceName = $null
        foreach ($source in Get-WinGetSource -WarningAction Stop) {
            $key = "$($source.Name.ToLowerInvariant())|$($source.Type)|$($source.Argument)"
            $fingerprint = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($key))).ToLowerInvariant()
            if ($fingerprint -eq $env:SYSWARD_WINGET_SOURCE -and $source.Type -eq $env:SYSWARD_WINGET_SOURCE_TYPE) { $sourceName = $source.Name }
        }
        if (-not $sourceName) { [pscustomobject]@{ status='SourceGone' } | ConvertTo-Json -Compress; exit 0 }
        $installed = @(Get-WinGetPackage -Id $env:SYSWARD_WINGET_ID -MatchOption Equals -Source $sourceName -Count 2 -WarningAction Stop)
        if ($installed.Count -ne 1) { [pscustomobject]@{ status='NotInstalled' } | ConvertTo-Json -Compress; exit 0 }
        $compare = "$($installed[0].CompareToVersion($env:SYSWARD_WINGET_VERSION))"

        """;

    // Reports how the installed version compares with the requested one.
    private const string CompareScript = ResolveSource + """
        [pscustomobject]@{ status='Compared'; compare=$compare } | ConvertTo-Json -Compress
        """;

    // Installs exactly the requested version, silently and machine-wide. The
    // ID, version and source are parameter values read from the environment.
    private const string UpgradeScript = ResolveSource + """
        if ($compare -ne 'Lesser') { [pscustomobject]@{ status='Compared'; compare=$compare } | ConvertTo-Json -Compress; exit 0 }
        try {
            $result = Update-WinGetPackage -Id $env:SYSWARD_WINGET_ID -Version $env:SYSWARD_WINGET_VERSION -Source $sourceName `
                -MatchOption Equals -Mode Silent -Scope SystemOrUnknown -WarningAction SilentlyContinue
            [pscustomobject]@{ status="$($result.Status)"; installer=[long]$result.InstallerErrorCode } | ConvertTo-Json -Compress
        } catch {
            [pscustomobject]@{ status='Exception'; exception=$_.Exception.GetType().Name } | ConvertTo-Json -Compress
        }
        """;

    /// <summary>
    /// Upgrades one machine-scope WinGet package to exactly the given version.
    /// The package must be in a fresh inventory, linked to one machine
    /// registration, with that version as its candidate. A package already at
    /// the version is a success, so a job delivered twice does no harm.
    /// The job names the source the version was offered from, and the fresh
    /// inventory must name the same one: a source that came to offer the same
    /// ID and version since the job was approved is another source. A job
    /// that names no source was approved for none and is refused.
    /// The error is always one of this class's own fixed strings.
    /// </summary>
    public static bool Upgrade(string id, string version, string? source, out string? error)
    {
        error = null;
        try
        {
            if (!ValidIdentity(id, version))
                throw new UpgradeRefused("Invalid WinGet package ID or version");
            if (string.IsNullOrEmpty(source))
                throw new UpgradeRefused(MissingSource);
            if (!SourceId().IsMatch(source))
                throw new UpgradeRefused(InvalidSource);

            var inventory = WindowsApplicationInventory.Read(winGetUpgradeId: id).WinGet;
            if (inventory?.PowerShell == null || inventory.Manifest == null || inventory.InstalledScan != "complete")
                throw new UpgradeRefused("WinGet is unavailable on this host");
            var package = FindPackage(inventory.Packages, id, out string? missing);
            if (package == null)
                throw new UpgradeRefused(missing ?? UpgradeFailed);
            if (!SourceApproved(source, package.SourceId))
                throw new UpgradeRefused(NoLongerOffered);

            var environment = new Dictionary<string, string>
            {
                ["SYSWARD_WINGET_ID"] = package.Id,
                ["SYSWARD_WINGET_VERSION"] = version,
                ["SYSWARD_WINGET_SOURCE"] = package.SourceId,
                ["SYSWARD_WINGET_SOURCE_TYPE"] = UpgradeSourceType
            };
            var before = Run(inventory, CompareScript, upgrade: false, environment);
            if (before is { Status: "Compared", Compare: "Equal" })
                return true;
            if (before.Status != "Compared" || before.Compare != "Lesser" ||
                !string.Equals(package.CandidateVersion, version, StringComparison.Ordinal))
                throw new UpgradeRefused(NoLongerOffered);

            var upgrade = Run(inventory, UpgradeScript, upgrade: true, environment);
            string? failure = UpgradeFailure(upgrade);
            if (failure != null)
                throw new UpgradeRefused(failure);

            var after = Run(inventory, CompareScript, upgrade: false, environment);
            if (after is not { Status: "Compared", Compare: "Equal" })
                throw new UpgradeRefused("WinGet did not report the requested installed version");
            return true;
        }
        catch (Exception ex)
        {
            error = FailureMessage(ex);
            Serilog.Log.Warning("WinGet upgrade failed ({FailureType})", ex.GetType().Name);
            return false;
        }
    }

    internal const string NoLongerOffered = "The selected WinGet version is no longer offered";
    internal const string InvalidSource = "Invalid WinGet source";
    internal const string MissingSource = "The WinGet job names no source";
    internal const string TooMuchOutput = "WinGet wrote more output than the agent accepts";

    // True when the job names the source the fresh inventory found the
    // package in. A job that names none is approved for none.
    internal static bool SourceApproved(string? approved, string fresh) =>
        !string.IsNullOrEmpty(approved) && string.Equals(approved, fresh, StringComparison.Ordinal);
    internal const string UpgradeFailed = "WinGet upgrade failed";

    // A failure this class raises itself, with one of its own fixed messages.
    internal sealed class UpgradeRefused(string message) : Exception(message);

    // WinGet, installer and runtime errors can name private sources and
    // paths. Only this class's own messages leave the host: any other
    // exception, whatever its type, becomes one fixed string.
    internal static string FailureMessage(Exception ex) => ex is UpgradeRefused ? ex.Message : UpgradeFailed;

    private static UpgradeResult Run(WinGetInventory inventory, string script, bool upgrade, IReadOnlyDictionary<string, string> environment)
    {
        var result = RunScript(inventory.PowerShell!, inventory.Manifest!, script, upgrade ? UpgradeTimeoutMs : 45_000,
            killOnTimeout: !upgrade, environment);
        if (result.TimedOut)
            throw new UpgradeRefused(upgrade ? "WinGet upgrade timed out" : "WinGet did not answer in time");
        if (result.Overflowed)
            throw new UpgradeRefused(TooMuchOutput);
        if (result.ExitCode != 0)
            throw new UpgradeRefused(upgrade ? UpgradeFailed : "WinGet is unavailable on this host");
        return ParseResult(result.Output) ?? throw new UpgradeRefused(UpgradeFailed);
    }

    // The scripts print one JSON object as their last line.
    internal static UpgradeResult? ParseResult(string output)
    {
        string? line = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim()).LastOrDefault(item => item.StartsWith('{') && item.EndsWith('}'));
        if (line == null)
            return null;
        try
        {
            var result = JsonConvert.DeserializeObject<UpgradeResult>(line);
            return string.IsNullOrEmpty(result?.Status) ? null : result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Maps what the upgrade script reported to a fixed message, or null when
    // WinGet reported success. Nothing WinGet wrote is passed on.
    internal static string? UpgradeFailure(UpgradeResult result) => result.Status switch
    {
        "Ok" => null,
        "Compared" when result.Compare == "Equal" => null,
        "Compared" => NoLongerOffered,
        "SourceGone" => "The WinGet source of this package is no longer configured",
        "NotInstalled" => "WinGet package is no longer installed",
        "NoApplicableUpgrade" or "NoApplicableInstallers" => "WinGet found no applicable upgrade for the selected version",
        "InstallError" => $"The package installer failed (exit code {result.Installer})",
        "DownloadError" => "WinGet could not download the package",
        "BlockedByPolicy" => "WinGet upgrades are blocked by policy on this host",
        "PackageInUse" => "The application is in use",
        "PackageAgreementsNotAccepted" => "The package requires an agreement that cannot be accepted unattended",
        "Exception" when result.Exception is "InvalidVersionException" or "NoPackageFoundException" => NoLongerOffered,
        _ => UpgradeFailed
    };

    // Finds the one inventoried package with this catalog ID. The inventory
    // only holds packages linked to a single machine registration.
    internal static WinGetPackage? FindPackage(IReadOnlyCollection<WinGetPackage> packages, string id, out string? error)
    {
        var matches = packages.Where(package => string.Equals(package.Id, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        error = matches.Length switch
        {
            0 => "WinGet package is no longer installed",
            1 => null,
            _ => "WinGet package is installed more than once"
        };
        return matches.Length == 1 ? matches[0] : null;
    }

    // The candidate the inventory reports for a package, or null for none.
    internal static string? SelectCandidate(bool hasUpdate, string? candidate, string? installedVersion) =>
        hasUpdate && candidate != null && CatalogVersion().IsMatch(candidate) &&
        !string.Equals(candidate, installedVersion, StringComparison.OrdinalIgnoreCase) ? candidate : null;

    internal static bool ValidIdentity(string? id, string? version) =>
        id != null && version != null && CatalogId().IsMatch(id) && CatalogVersion().IsMatch(version);

    // Catalog IDs use letters, digits, ".", "-", "_" and "+" (Notepad++.Notepad++).
    // The patterns end in \z: "$" also matches before a final newline.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.+-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CatalogId();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CatalogVersion();

    [GeneratedRegex(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SourceId();

    internal static bool MatchesKnownRegistration(string catalogId, WindowsApplication app, string catalogVersion)
    {
        bool productMatches = catalogId switch
        {
            "7ZIP.7ZIP" => string.Equals(app.Publisher, "Igor Pavlov", StringComparison.OrdinalIgnoreCase) &&
                SevenZipProductName().IsMatch(app.Name),
            "MOZILLA.FIREFOX" => (string.Equals(app.Publisher, "Mozilla", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(app.Publisher, "Mozilla Corporation", StringComparison.OrdinalIgnoreCase)) &&
                FirefoxProductName().IsMatch(app.Name),
            _ => false
        };
        if (!productMatches || !Version.TryParse(app.Version, out var registered) ||
            !Version.TryParse(catalogVersion, out var catalog))
            return false;
        return registered.Major == catalog.Major && registered.Minor == catalog.Minor &&
            Math.Max(0, registered.Build) == Math.Max(0, catalog.Build) &&
            Math.Max(0, registered.Revision) == Math.Max(0, catalog.Revision);
    }

    // Links a catalog package to machine registrations by product code: the
    // registration's key name is one of the codes the catalog lists for the
    // package, and it records the version WinGet reports as installed. This is
    // how WinGet itself correlates an installation. The caller still requires
    // exactly one match.
    internal static IEnumerable<WindowsApplication> MatchByProductCode(IEnumerable<WindowsApplication> machineApplications,
        IReadOnlyCollection<string?>? codes, string installedVersion)
    {
        if (codes == null || codes.Count == 0)
            return [];
        var known = new HashSet<string>(codes.Where(code => !string.IsNullOrWhiteSpace(code))!, StringComparer.OrdinalIgnoreCase);
        return machineApplications.Where(app => app.Scope == "machine" && known.Contains(app.RegistrationId) &&
            string.Equals(app.Version, installedVersion, StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex(@"^7-Zip [0-9.]+ \(x(?:86|64) edition\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SevenZipProductName();

    [GeneratedRegex(@"^Mozilla Firefox(?: [0-9.]+)?(?: \(x(?:64|86)(?: [a-z-]+)?\))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FirefoxProductName();

    internal sealed record CatalogPackage(string? Id, string? Name, string? Version, string? SourceId, bool HasUpdate, string? Candidate,
        List<string?>? Codes);
    private sealed record CatalogScan(int Count, List<CatalogPackage> Packages);
}

internal sealed record WinGetPackage(
    [property: JsonProperty("id")] string Id,
    [property: JsonProperty("source_id")] string SourceId,
    [property: JsonProperty("version")] string Version,
    [property: JsonProperty("registration_id")] string RegistrationId,
    [property: JsonProperty("architecture")] string Architecture,
    [property: JsonProperty("has_update")] bool HasUpdate)
{
    // The version SysWard may ask this agent to install. Sent only for a
    // package the agent can upgrade, so the server offers nothing else.
    [JsonProperty("candidate_version", NullValueHandling = NullValueHandling.Ignore)]
    public string? CandidateVersion { get; set; }
}

internal sealed record UpgradeResult(
    [property: JsonProperty("status")] string? Status,
    [property: JsonProperty("compare")] string? Compare,
    [property: JsonProperty("installer")] long Installer,
    [property: JsonProperty("exception")] string? Exception);
