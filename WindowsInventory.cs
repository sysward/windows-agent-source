using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Newtonsoft.Json;

namespace SysWard;

internal sealed class WindowsInventory
{
    [JsonProperty("display_version")] public string? DisplayVersion { get; private set; }
    [JsonProperty("edition")] public string? Edition { get; private set; }
    [JsonProperty("product_type")] public string? ProductType { get; private set; }
    [JsonProperty("installation_type")] public string? InstallationType { get; private set; }
    [JsonProperty("architecture")] public string Architecture { get; } =
        RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
    [JsonProperty("build")] public int? Build { get; private set; }
    [JsonProperty("ubr")] public int? Ubr { get; private set; }
    [JsonProperty("reboot_required")] public bool? RebootRequired { get; set; }
    [JsonProperty("installed_scan")] public string InstalledScan { get; set; } = "failed";
    [JsonProperty("offered_scan")] public string OfferedScan { get; set; } = "failed";
    [JsonProperty("installed_updates")] public IReadOnlyList<WindowsUpdateIdentity> InstalledUpdates { get; set; } = [];
    [JsonProperty("offered_updates")] public IReadOnlyList<WindowsUpdateIdentity> OfferedUpdates { get; set; } = [];

    public static WindowsInventory ReadIdentity()
    {
        var inventory = new WindowsInventory();
        try
        {
            using var localMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var current = localMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            inventory.DisplayVersion = current?.GetValue("DisplayVersion") as string;
            inventory.Edition = current?.GetValue("EditionID") as string;
            inventory.InstallationType = current?.GetValue("InstallationType") as string;
            var build = current?.GetValue("CurrentBuildNumber") as string;
            if (int.TryParse(build, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0)
                inventory.Build = number;
            if (current?.GetValue("UBR") is int revision && revision >= 0)
                inventory.Ubr = revision;

            using var product = localMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\ProductOptions");
            inventory.ProductType = product?.GetValue("ProductType") as string;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Serilog.Log.Warning(ex, "Windows version metadata is unavailable");
        }
        return inventory;
    }
}

internal sealed record WindowsUpdateIdentity(
    [property: JsonProperty("title")] string Title,
    [property: JsonProperty("update_id")] string UpdateId,
    [property: JsonProperty("revision")] int Revision,
    [property: JsonProperty("kbs")] IReadOnlyList<string> Kbs,
    [property: JsonProperty("supersedes")] IReadOnlyList<string> Supersedes);

internal sealed record InstalledWindowsUpdates(
    IReadOnlyList<string> Kbs, IReadOnlyList<WindowsUpdateIdentity> Updates, string Scan);
