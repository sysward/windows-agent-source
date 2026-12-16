using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Newtonsoft.Json;

namespace SysWard;

internal sealed class WindowsApplicationInventory
{
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    [JsonProperty("machine_scan")] public string MachineScan { get; private set; } = "failed";
    [JsonProperty("user_scan")] public string UserScan { get; private set; } = "failed";
    [JsonProperty("user_scope")] public string UserScope => "loaded_profiles";
    [JsonProperty("chocolatey")] public ChocolateyInventory Chocolatey { get; } = ChocolateyInventory.Read();
    [JsonProperty("winget")] public WinGetInventory? WinGet { get; private set; }
    [JsonProperty("dotnet")] public DotNetInventory? DotNet { get; private set; }
    [JsonProperty("microsoft_security")] public MicrosoftSecurityInventory? MicrosoftSecurity { get; private set; }
    [JsonProperty("loaded_owners")] public HashSet<string> LoadedOwners { get; } = new(StringComparer.Ordinal);
    [JsonProperty("applications")] public List<WindowsApplication> Applications { get; } = [];

    // winGetUpgradeId is the catalog ID a WinGet upgrade job names, or null.
    public static WindowsApplicationInventory Read(string? winGetUpgradeId = null)
    {
        var report = new WindowsApplicationInventory();
        string osArch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        var views = Environment.Is64BitOperatingSystem
            ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
            : new[] { RegistryView.Registry32 };

        int machineSources = 0;
        int userSources = 0;
        foreach (RegistryView view in views)
        {
            string architecture = view == RegistryView.Registry32 ? "x86" : osArch;
            if (report.ReadMachine(view, architecture))
                machineSources++;
            if (report.ReadUsers(view, architecture))
                userSources++;
        }
        report.MachineScan = ScanState(machineSources, views.Length);
        report.UserScan = ScanState(userSources, views.Length);
        report.WinGet = WinGetInventory.Read(report, winGetUpgradeId);
        report.DotNet = DotNetInventory.Read(report);
        report.MicrosoftSecurity = MicrosoftSecurityInventory.Read(views);
        return report;
    }

    private static string ScanState(int successful, int attempted) =>
        successful == attempted ? "complete" : successful == 0 ? "failed" : "partial";

    private bool ReadMachine(RegistryView view, string architecture)
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            return ReadUninstall(machine, UninstallPath, "machine", "", architecture);
        }
        catch (Exception ex) when (IsRegistryError(ex))
        {
            Serilog.Log.Warning(ex, "Windows machine application inventory failed");
            return false;
        }
    }

    private bool ReadUsers(RegistryView view, string architecture)
    {
        try
        {
            using var users = RegistryKey.OpenBaseKey(RegistryHive.Users, view);
            bool complete = true;
            foreach (string sid in users.GetSubKeyNames())
            {
                if (!IsUserProfileSid(sid))
                    continue;
                string owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sid))).ToLowerInvariant();
                LoadedOwners.Add(owner);
                if (!ReadUninstall(users, sid + "\\" + UninstallPath, "user", owner, architecture))
                    complete = false;
            }
            return complete;
        }
        catch (Exception ex) when (IsRegistryError(ex))
        {
            Serilog.Log.Warning(ex, "Windows loaded-user application inventory failed");
            return false;
        }
    }

    private bool ReadUninstall(RegistryKey hive, string path, string scope, string owner, string architecture)
    {
        try
        {
            using var uninstall = hive.OpenSubKey(path);
            if (uninstall == null)
                return true;
            bool complete = true;
            foreach (string id in uninstall.GetSubKeyNames())
            {
                try
                {
                    using var entry = uninstall.OpenSubKey(id);
                    string? name = Text(entry, "DisplayName");
                    if (entry == null || string.IsNullOrWhiteSpace(name) || entry.GetValue("SystemComponent") is 1 ||
                        entry.GetValue("ParentKeyName") != null || entry.GetValue("ReleaseType") is "Hotfix" or "Security Update" or "Update Rollup")
                        continue;

                    string? msi = entry.GetValue("WindowsInstaller") is 1 && Guid.TryParse(id, out var product)
                        ? product.ToString("D") : null;
                    Applications.Add(new WindowsApplication(name, Text(entry, "Publisher"),
                        Text(entry, "DisplayVersion"), scope, owner, architecture, id, msi));
                }
                catch (Exception ex) when (IsRegistryError(ex))
                {
                    complete = false;
                }
            }
            return complete;
        }
        catch (Exception ex) when (IsRegistryError(ex))
        {
            Serilog.Log.Warning(ex, "Windows application registry view failed");
            return false;
        }
    }

    private static bool IsUserProfileSid(string sid) =>
        (sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || sid.StartsWith("S-1-12-1-", StringComparison.Ordinal)) &&
        !sid.EndsWith("_Classes", StringComparison.Ordinal);

    private static bool IsRegistryError(Exception error) =>
        error is UnauthorizedAccessException or SecurityException or IOException;

    private static string? Text(RegistryKey? key, string name)
    {
        string? value = (key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string)?.Trim();
        return value is { Length: > 0 and <= 512 } ? value : null;
    }
}

internal sealed record WindowsApplication(
    [property: JsonProperty("name")] string Name,
    [property: JsonProperty("publisher")] string? Publisher,
    [property: JsonProperty("version")] string? Version,
    [property: JsonProperty("scope")] string Scope,
    [property: JsonProperty("owner")] string Owner,
    [property: JsonProperty("architecture")] string Architecture,
    [property: JsonProperty("registration_id")] string RegistrationId,
    [property: JsonProperty("msi_product_code")] string? MsiProductCode);
