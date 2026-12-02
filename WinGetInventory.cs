using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace SysWard;

internal sealed partial class WinGetInventory
{
    private const int ScanLimit = 1_000;
    private const string Module = "Microsoft.WinGet.Client";

    [JsonProperty("provider_state")] public string ProviderState { get; private set; } = "not_installed";
    [JsonProperty("installed_scan")] public string InstalledScan { get; private set; } = "not_run";
    [JsonProperty("packages")] public List<WinGetPackage> Packages { get; } = [];

    public static WinGetInventory Read(WindowsApplicationInventory applications)
    {
        var report = new WinGetInventory();
        if (Environment.OSVersion.Version.Build < 22000)
        {
            report.ProviderState = "unsupported";
            return report;
        }
        try
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var powerShell = Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe");
            var machineModule = FindMachineModule(programFiles);
            if (machineModule == null)
                return report;
            report.ProviderState = "unavailable";
            if (!File.Exists(powerShell) || !WindowsInstallationTrust.HasProtectedAcl(new FileInfo(powerShell), false) ||
                !WindowsInstallationTrust.ProtectedDirectoryChain(Path.GetDirectoryName(powerShell)!, programFiles) ||
                !WindowsInstallationTrust.ProtectedDirectoryChain(machineModule.DirectoryName!, programFiles) ||
                !ProtectedModuleTree(machineModule.Directory!))
                return report;

            report.InstalledScan = "failed";
            var scan = ReadPackages(powerShell, machineModule.FullName);
            report.ProviderState = "available";
            if (applications.MachineScan != "complete" || scan.Count >= ScanLimit)
            {
                report.InstalledScan = "partial";
                return report;
            }

            // The module can also return packaged apps. Require a matching
            // machine uninstall registration before associating a catalog ID.
            var machineApplications = applications.Applications.Where(app => app.Scope == "machine" && app.Version != null).ToArray();
            var registrations = machineApplications.ToLookup(app => (app.Name.ToUpperInvariant(), app.Version!.ToUpperInvariant()));
            var seen = new HashSet<(string, string, string)>();
            foreach (var row in scan.Packages)
            {
                if (row.Id == null || !CatalogId().IsMatch(row.Id) || row.SourceId == null ||
                    !SourceId().IsMatch(row.SourceId) || string.IsNullOrWhiteSpace(row.Name) ||
                    string.IsNullOrWhiteSpace(row.Version) || row.Version.Length > 128)
                    continue;
                var matches = registrations[(row.Name.ToUpperInvariant(), row.Version.ToUpperInvariant())];
                string catalogId = row.Id.ToUpperInvariant();
                if (!matches.Any() && (catalogId is "7ZIP.7ZIP" or "MOZILLA.FIREFOX"))
                    matches = machineApplications.Where(app => MatchesKnownRegistration(catalogId, app, row.Version));
                var distinct = matches.DistinctBy(app => (app.RegistrationId.ToUpperInvariant(), app.Architecture)).Take(2).ToArray();
                if (distinct.Length != 1 || !seen.Add((row.Id.ToUpperInvariant(), row.SourceId, row.Version.ToUpperInvariant())))
                    continue;
                var app = distinct[0];
                report.Packages.Add(new WinGetPackage(row.Id, row.SourceId, app.Version!, app.RegistrationId,
                    app.Architecture, row.HasUpdate));
            }
            report.InstalledScan = "complete";
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning("WinGet inventory failed ({FailureType})", ex.GetType().Name);
        }
        return report;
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

    private static CatalogScan ReadPackages(string powerShell, string manifest)
    {
        // All executable paths are determined from the protected machine install.
        // No caller, repository or package data is interpolated into the script.
        string command = $$"""
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            Import-Module -Name $env:SYSWARD_WINGET_MANIFEST -WarningAction Stop
            $sources = @{}
            foreach ($source in Get-WinGetSource -WarningAction Stop) {
                $key = "$($source.Name.ToLowerInvariant())|$($source.Type)|$($source.Argument)"
                $sources[$source.Name] = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($key))).ToLowerInvariant()
            }
            $installed = @(Get-WinGetPackage -Count {{ScanLimit}} -WarningAction Stop)
            $rows = @($installed | ForEach-Object {
                if ($_.Source -and $sources.ContainsKey($_.Source)) {
                    [pscustomobject]@{ id=$_.Id; name=$_.Name; version=$_.InstalledVersion; sourceId=$sources[$_.Source]; hasUpdate=$_.IsUpdateAvailable }
                }
            })
            [pscustomobject]@{ count=$installed.Count; packages=$rows } | ConvertTo-Json -Depth 4 -Compress
            """;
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
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start PowerShell");
        var output = process.StandardOutput.ReadToEndAsync();
        var diagnostics = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(45_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("WinGet inventory timed out");
        }
        if (process.ExitCode != 0 || diagnostics.GetAwaiter().GetResult().Length != 0)
            throw new InvalidOperationException("WinGet inventory did not complete");
        return JsonConvert.DeserializeObject<CatalogScan>(output.GetAwaiter().GetResult())
            ?? throw new InvalidDataException("Empty WinGet response");
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex CatalogId();

    [GeneratedRegex(@"^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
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

    [GeneratedRegex(@"^7-Zip [0-9.]+ \(x(?:86|64) edition\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SevenZipProductName();

    [GeneratedRegex(@"^Mozilla Firefox(?: [0-9.]+)?(?: \(x(?:64|86)(?: [a-z-]+)?\))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FirefoxProductName();

    private sealed record CatalogPackage(string? Id, string? Name, string? Version, string? SourceId, bool HasUpdate);
    private sealed record CatalogScan(int Count, List<CatalogPackage> Packages);
}

internal sealed record WinGetPackage(
    [property: JsonProperty("id")] string Id,
    [property: JsonProperty("source_id")] string SourceId,
    [property: JsonProperty("version")] string Version,
    [property: JsonProperty("registration_id")] string RegistrationId,
    [property: JsonProperty("architecture")] string Architecture,
    [property: JsonProperty("has_update")] bool HasUpdate);
