using System.Management;
using System.Net;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using Newtonsoft.Json;

namespace SysWard;

/// <summary>
/// Placeholder for future API client functionality.
/// </summary>
internal class API { }

/// <summary>
/// Represents a network interface with name, IPs, and MAC address.
/// </summary>
internal class Interface
{
    [JsonProperty("name")]
    public string Name { get; set; } = "";

    [JsonProperty("ips")]
    public string[] IPs { get; set; } = Array.Empty<string>();

    [JsonProperty("mac")]
    public string MAC { get; set; } = "";
}

/// <summary>
/// Collects and represents operating system information.
/// </summary>
internal class OperatingSystem
{
    public OperatingSystem()
    {
        // CPU Information
        CPUInformation = new Dictionary<string, object>
        {
            ["count"] = Environment.ProcessorCount,
            ["name"] = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "Unknown"
        };

        // Memory Information
        MemoryInformation = new Dictionary<string, string>();
        if (GetPhysicallyInstalledSystemMemory(out var totalMem))
        {
            MemoryInformation["total"] = $"{totalMem} kB";
        }

        Version = GetOsVersion();
        UID = GetSerial();

        // Network Interfaces
        LoadInterfaces();
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out long TotalMemoryInKilobytes);

    /// <summary>
    /// Gets the OS version string using WMI for accuracy.
    /// </summary>
    private static string GetOsVersion()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Version FROM Win32_OperatingSystem");
            foreach (ManagementObject mo in searcher.Get())
            {
                var version = mo["Version"]?.ToString();
                if (!string.IsNullOrEmpty(version))
                {
                    return version;
                }
            }
        }
        catch
        {
            // Fall back to Environment.OSVersion
        }

        var osVer = Environment.OSVersion.Version;
        return $"{osVer.Major}.{osVer.Minor}.{osVer.Build}";
    }

    /// <summary>
    /// Loads network interface information via WMI.
    /// </summary>
    private void LoadInterfaces()
    {
        var interfaces = new List<Interface>();
        try
        {
            using var mc = new ManagementClass("Win32_NetworkAdapterConfiguration");
            using var moc = mc.GetInstances();

            foreach (ManagementObject mo in moc)
            {
                try
                {
                    if (mo["IPEnabled"] is bool ipEnabled && ipEnabled)
                    {
                        var ips = mo["IPAddress"] as string[] ?? Array.Empty<string>();
                        var mac = mo["MACAddress"]?.ToString() ?? "";
                        var name = mo["Description"]?.ToString() ?? "Unknown";

                        interfaces.Add(new Interface
                        {
                            Name = name,
                            IPs = ips,
                            MAC = mac
                        });
                    }
                }
                catch
                {
                    // Skip interfaces that fail to enumerate
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Warning: Failed to enumerate network interfaces: {ex.Message}");
        }

        Interfaces = interfaces;
    }

    /// <summary>
    /// Gets the OS friendly name via WMI.
    /// </summary>
    private static string GetOsName()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Caption FROM Win32_OperatingSystem");
            foreach (ManagementObject mo in searcher.Get())
            {
                var caption = mo["Caption"]?.ToString();
                if (!string.IsNullOrEmpty(caption))
                {
                    return caption;
                }
            }
        }
        catch
        {
            // Fall back
        }

        return "Windows";
    }

    /// <summary>
    /// Gets a stable identifier for this Windows installation.
    /// </summary>
    public static string GetSerial()
    {
        // System product UUID distinguishes otherwise identical VM disk serials.
        using var searcher = new ManagementObjectSearcher("SELECT UUID FROM Win32_ComputerSystemProduct");
        using var systems = searcher.Get();
        foreach (ManagementObject system in systems)
        {
            using (system)
            {
                var value = system["UUID"]?.ToString();
                if (Guid.TryParse(value, out var id) && id != Guid.Empty &&
                    id != Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"))
                    return id.ToString("D");
            }
        }

        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        if (Guid.TryParse(key?.GetValue("MachineGuid")?.ToString(), out var machineId))
            return machineId.ToString("D");
        throw new InvalidOperationException("Windows did not provide a machine identifier.");
    }

    [JsonProperty("id")]
    public string Id => "windows";

    [JsonProperty("uid")]
    public string UID { get; }

    [JsonProperty("hostname")]
    public string Hostname => Dns.GetHostName();

    [JsonProperty("name")]
    public string Name => GetOsName();

    [JsonProperty("version")]
    public string Version { get; }

    [JsonProperty("interfaces")]
    public List<Interface> Interfaces { get; set; } = new();

    [JsonProperty("cpu_information")]
    public Dictionary<string, object> CPUInformation { get; }

    [JsonProperty("memory_information")]
    public Dictionary<string, string> MemoryInformation { get; }
}

/// <summary>
/// Data payload sent to the SysWard server on check-in.
/// </summary>
/// <summary>
/// Update counts for security and regular updates.
/// </summary>
internal class SystemUpdates
{
    [JsonProperty("security")]
    public int Security { get; set; }

    [JsonProperty("regular")]
    public int Regular { get; set; }
}

internal class AgentData
{
    [JsonProperty("crypto_inventory", NullValueHandling = NullValueHandling.Ignore)]
    public CryptoInventory? Crypto { get; } = CryptoInventory.Read();

    [JsonProperty("checkin_kind", NullValueHandling = NullValueHandling.Ignore)]
    public string? CheckinKind { get; init; }

    [JsonProperty("operating_system")]
    public OperatingSystem OperatingSystem { get; }

    [JsonProperty("packages")]
    public List<OsPackage> Packages { get; set; }

    [JsonProperty("system_updates")]
    public SystemUpdates SystemUpdates { get; set; }

    [JsonProperty("reboot_required")]
    public bool RebootRequired { get; set; }

    public AgentData(NuGetArtifact[]? nuGetArtifacts = null)
    {
        OperatingSystem = new OperatingSystem();
        Packages = new List<OsPackage>();
        SystemUpdates = new SystemUpdates();

        Inventory = WindowsInventory.ReadIdentity();
        Applications = WindowsApplicationInventory.Read();
        NuGet = NuGetInventory.Read(nuGetArtifacts);

        try
        {
            var updates = PackageManager.GetAllUpdates(Inventory);
            foreach (var update in updates)
            {
                Packages.Add(new OsPackage
                {
                    Name = update.Title,
                    CurrentVersion = update.CurrentVersion,
                    CandidateVersion = update.CandidateVersion,
                    Priority = update.Severity,
                    Security = update.IsSecurityUpdate,
                    Section = "Windows Update",
                    Source = "windows-update",
                    Arch = Inventory.Architecture
                });
                if (update.IsSecurityUpdate)
                    SystemUpdates.Security++;
                else
                    SystemUpdates.Regular++;
            }
            Inventory.OfferedUpdates = updates.Select(update => update.Identity).ToArray();
            Inventory.OfferedScan = "complete";
        }
        catch (Exception ex)
        {
            PackageScanFailed = true;
            Serilog.Log.Warning(ex, "Windows Update discovery failed");
        }
        var installed = PackageManager.GetInstalledUpdates();
        InstalledPackages = installed.Kbs;
        Inventory.InstalledUpdates = installed.Updates;
        Inventory.InstalledScan = installed.Scan;
        // Discovery can take several minutes while a servicing job completes.
        // Sample the reboot markers just before reporting the completed scan.
        try
        {
            Inventory.RebootRequired = PackageManager.IsRebootRequired();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Windows Update reboot state is unavailable");
        }
        RebootRequired = Inventory.RebootRequired ?? false;
    }

    [JsonProperty("windows_inventory")]
    public WindowsInventory Inventory { get; }

    [JsonProperty("windows_app_inventory")]
    public WindowsApplicationInventory Applications { get; }

    [JsonProperty("nuget_inventory", NullValueHandling = NullValueHandling.Ignore)]
    public NuGetInventory? NuGet { get; }
    [JsonProperty("package_scan_failed")]
    public bool PackageScanFailed { get; }

    [JsonProperty("installed_packages")]
    public IReadOnlyList<string> InstalledPackages { get; }

    [JsonProperty("installed_inventory")]
    public object[] InstalledInventory => InstalledPackages.Select(kb =>
        (object)new { name = kb, version = kb, source = "windows-update", arch = Inventory.Architecture }).ToArray();
}

/// <summary>
/// Represents an OS package/update for the SysWard API.
/// </summary>
internal class OsPackage
{
    [JsonProperty("name")]
    public string Name { get; set; } = "";

    [JsonProperty("current_version")]
    public string CurrentVersion { get; set; } = "";

    [JsonProperty("candidate_version")]
    public string CandidateVersion { get; set; } = "";

    [JsonProperty("priority")]
    public string Priority { get; set; } = "";

    [JsonProperty("security")]
    public bool Security { get; set; }

    [JsonProperty("source")]
    public string Source { get; set; } = "";

    [JsonProperty("arch")]
    public string Arch { get; set; } = "";
    [JsonProperty("section")]
    public string Section { get; set; } = "";
}
