using System.Diagnostics;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace SysWard;

internal sealed partial class ChocolateyInventory
{
    [JsonProperty("provider_state")] public string ProviderState { get; private set; } = "not_installed";
    [JsonProperty("installed_scan")] public string InstalledScan { get; private set; } = "not_run";
    [JsonProperty("offered_scan")] public string OfferedScan { get; private set; } = "not_run";
    [JsonProperty("packages")] public List<ChocolateyPackage> Packages { get; } = [];
    private string? Executable { get; set; }

    public static ChocolateyInventory Read()
    {
        var report = new ChocolateyInventory();
        try
        {
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string? configured = Environment.GetEnvironmentVariable("ChocolateyInstall", EnvironmentVariableTarget.Machine);
            string root = Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(programData, "chocolatey")
                : configured);
            string path = Path.Combine(root, "bin", "choco.exe");
            if (!File.Exists(path))
                return report;
            report.ProviderState = "unavailable";
            if (!IsProtectedInstallation(root, path))
                return report;

            var version = Invoke(path, "--version").FirstOrDefault(line => PackageVersion().IsMatch(line));
            if (version == null || !int.TryParse(version.Split('.')[0], out int major) || major < 2)
            {
                report.ProviderState = "unsupported";
                return report;
            }

            report.ProviderState = "available";
            report.Executable = path;
            report.InstalledScan = "failed";
            var installed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in Columns(Invoke(path, "list", "--limit-output"), 2))
                installed[row[0]] = row[1];
            foreach (var (id, packageVersion) in installed)
                report.Packages.Add(new ChocolateyPackage(id, packageVersion));
            report.InstalledScan = "complete";

            report.OfferedScan = "failed";
            var pins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in Columns(Invoke(path, "pin", "list", "--limit-output"), 2))
                pins.Add(row[0]);
            foreach (var package in report.Packages)
                package.Pinned = pins.Contains(package.Id);

            // Pass no source arguments. Chocolatey uses the machine's
            // configured sources and their existing credentials and priorities.
            var sourceRows = Invoke(path, "source", "list", "--limit-output")
                .Select(line => line.Split('|')).Where(row => row.Length >= 3).ToList();
            var enabledSources = sourceRows.Count(row => bool.TryParse(row[2], out bool disabled) && !disabled);
            if (enabledSources == 0)
            {
                report.OfferedScan = "no_sources";
                return report;
            }
            var offered = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in Columns(Invoke(path, "outdated", "--limit-output"), 4))
            {
                if (PackageVersion().IsMatch(row[2]) && bool.TryParse(row[3], out _))
                    offered[row[0]] = row;
            }
            foreach (var package in report.Packages)
            {
                if (offered.TryGetValue(package.Id, out var row) &&
                    string.Equals(package.Version, row[1], StringComparison.OrdinalIgnoreCase))
                {
                    package.Pinned |= bool.Parse(row[3]);
                    if (!package.Pinned)
                        package.CandidateVersion = row[2];
                }
            }
            report.OfferedScan = "complete";
        }
        catch (Exception ex)
        {
            // Chocolatey output may include a customer's private feed URL.
            // Keep it off the service log and out of the check-in.
            Serilog.Log.Warning("Chocolatey inventory failed ({FailureType})", ex.GetType().Name);
        }
        return report;
    }

    public static bool Upgrade(string id, string version, out string? error)
    {
        error = null;
        try
        {
            if (!PackageName().IsMatch(id) || string.Equals(id, "all", StringComparison.OrdinalIgnoreCase) ||
                version.Length > 128 || !PackageVersion().IsMatch(version))
                throw new InvalidDataException("Invalid Chocolatey package ID or version");

            var inventory = Read();
            var executable = inventory.Executable;
            if (executable == null || inventory.InstalledScan != "complete")
                throw new InvalidOperationException("Chocolatey installation is unavailable");
            var package = inventory.Packages.SingleOrDefault(item =>
                string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
            if (package == null)
                throw new InvalidOperationException("Chocolatey package is no longer installed");
            if (string.Equals(package.Version, version, StringComparison.OrdinalIgnoreCase))
                return true;
            if (package.Pinned || inventory.OfferedScan != "complete" ||
                !string.Equals(package.CandidateVersion, version, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected Chocolatey version is no longer offered");

            // The configured Chocolatey sources and pin policy still apply.
            // Suppress the default behavior that installs a missing package.
            InvokeWithTimeout(executable, 960_000, true, "upgrade", id, "--version", version,
                "--yes", "--only-upgrade-installed", "--execution-timeout=900", "--no-progress", "--limit-output");
            var installed = Columns(Invoke(executable, "list", "--limit-output"), 2);
            if (!installed.Any(row => string.Equals(row[0], id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(row[1], version, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Chocolatey did not report the requested installed version");

            return true;
        }
        catch (Exception ex)
        {
            error = ex is InvalidDataException or InvalidOperationException or TimeoutException
                ? ex.Message : "Chocolatey upgrade failed";
            return false;
        }
    }

    private static IEnumerable<string[]> Columns(IEnumerable<string> lines, int length)
    {
        foreach (string line in lines)
        {
            if (!line.Contains('|'))
                continue;
            var columns = line.Split('|').Select(item => item.Trim()).ToArray();
            if (columns.Length != length || !PackageName().IsMatch(columns[0]) || !PackageVersion().IsMatch(columns[1]))
                throw new InvalidDataException("Invalid Chocolatey package data");
            yield return columns;
        }
    }

    private static IReadOnlyList<string> Invoke(string path, params string[] args) =>
        InvokeWithTimeout(path, 45_000, false, args);

    private static IReadOnlyList<string> InvokeWithTimeout(string path, int timeoutMs, bool upgrade, params string[] args)
    {
        var start = new ProcessStartInfo(path)
        {
            WorkingDirectory = Path.GetDirectoryName(path)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string argument in args)
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add("--no-color");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Chocolatey failed to start");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            // Inventory commands are read-only. For upgrades, let Chocolatey's
            // own timeout finish and leave any installer process alone.
            if (!upgrade)
                process.Kill(entireProcessTree: true);
            throw new TimeoutException(upgrade ? "Chocolatey upgrade timed out" : "Chocolatey inventory timed out");
        }
        if (process.ExitCode is not (0 or 2) && !(upgrade && process.ExitCode is 1641 or 3010))
            throw new InvalidOperationException($"Chocolatey command failed ({process.ExitCode})");
        errors.GetAwaiter().GetResult();
        return output.GetAwaiter().GetResult().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim()).ToArray();
    }

    // The agent runs as LocalSystem. Do not execute a Chocolatey installation
    // whose directory, dependencies or executable can be replaced by a user.
    private static bool IsProtectedInstallation(string root, string executable)
    {
        string? bin = Path.GetDirectoryName(executable);
        if (bin == null || !WindowsInstallationTrust.HasProtectedAcl(new FileInfo(executable), false))
            return false;
        for (DirectoryInfo? directory = new(bin); directory != null; directory = directory.Parent)
        {
            bool ancestor = !string.Equals(directory.FullName, bin, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(directory.FullName, root, StringComparison.OrdinalIgnoreCase);
            if (!WindowsInstallationTrust.HasProtectedAcl(directory, ancestor))
                return false;
        }
        return true;
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageName();

    [GeneratedRegex(@"^\d+(?:\.\d+){1,3}(?:-[A-Za-z0-9.-]+)?(?:\+[A-Za-z0-9.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageVersion();
}

internal sealed class ChocolateyPackage(string id, string version)
{
    [JsonProperty("id")] public string Id { get; } = id;
    [JsonProperty("version")] public string Version { get; } = version;
    [JsonProperty("candidate_version")] public string? CandidateVersion { get; set; }
    [JsonProperty("pinned")] public bool Pinned { get; set; }
}
