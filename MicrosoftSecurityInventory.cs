using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Newtonsoft.Json;

namespace SysWard;

internal sealed class MicrosoftSecurityInventory
{
    private const string EdgeClients = @"SOFTWARE\Microsoft\EdgeUpdate\Clients";
    private const string EdgePolicies = @"SOFTWARE\Policies\Microsoft\EdgeUpdate";
    private const string StableProduct = "{56EB18F8-B008-4CBD-B6D2-8C97FE7E9062}";
    private static readonly (string Product, string Registration)[] EdgeProducts =
    [
        ("edge-stable", StableProduct),
        ("edge-beta", "{2CD8A007-E189-409D-A2C8-9AF4EF3C72AA}"),
        ("edge-dev", "{0D50BFEC-CD6A-4F9A-964C-C7416E3ACB10}"),
        ("edge-canary", "{65C35B14-6C1D-4122-AC46-7148CC9D6497}"),
        ("webview2", "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"),
    ];

    [JsonProperty("edge")] public List<EdgeProduct> Edge { get; } = [];
    [JsonProperty("defender")] public DefenderProduct Defender { get; private init; } = new("unknown");

    public static MicrosoftSecurityInventory Read(RegistryView[] views)
    {
        var inventory = new MicrosoftSecurityInventory { Defender = ReadDefender() };
        foreach (var (product, registration) in EdgeProducts)
        {
            var versions = new HashSet<string>(StringComparer.Ordinal);
            bool incomplete = false;
            foreach (var view in views)
            {
                try
                {
                    using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var entry = machine.OpenSubKey(EdgeClients + "\\" + registration);
                    var value = entry?.GetValue("pv", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (ReadVersion(value) is { } version)
                        versions.Add(version);
                    else if (value is not (null or "" or "0.0.0.0"))
                        incomplete = true;
                }
                catch (Exception error) when (IsRegistryError(error))
                {
                    incomplete = true;
                }
            }
            string? target = product == "edge-stable" ? ReadEdgeTargetChannel(views[0]) : null;
            inventory.Edge.Add(incomplete || versions.Count > 1
                ? new EdgeProduct(product, "unknown", null, target)
                : new EdgeProduct(product, versions.Count == 0 ? "not_installed" : "complete", versions.SingleOrDefault(), target));
        }
        return inventory;
    }

    private static string? ReadEdgeTargetChannel(RegistryView view)
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var policy = machine.OpenSubKey(EdgePolicies);
            return (policy?.GetValue("TargetChannel" + StableProduct) as string)?.ToLowerInvariant() switch
            {
                "extended" => "extended-stable",
                "stable" => "stable",
                "beta" => "beta",
                "dev" => "dev",
                _ => null
            };
        }
        catch (Exception error) when (IsRegistryError(error))
        {
            return null;
        }
    }

    private static DefenderProduct ReadDefender()
    {
        try
        {
            using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\WinDefend");
            if (service == null)
                return new DefenderProduct("not_installed");

            var timeout = TimeSpan.FromSeconds(5);
            using var searcher = new ManagementObjectSearcher(
                new ManagementScope(@"\\.\root\Microsoft\Windows\Defender", new ConnectionOptions { Timeout = timeout }),
                new ObjectQuery("SELECT AMProductVersion, AMEngineVersion, AntivirusSignatureVersion FROM MSFT_MpComputerStatus"),
                new System.Management.EnumerationOptions { Timeout = timeout, Rewindable = false, ReturnImmediately = true });
            using var results = searcher.Get();
            foreach (ManagementObject status in results)
            {
                using (status)
                {
                    string? platform = ReadVersion(status["AMProductVersion"]);
                    string? engine = ReadVersion(status["AMEngineVersion"]);
                    string? signatures = ReadVersion(status["AntivirusSignatureVersion"]);
                    return new DefenderProduct(platform != null && engine != null && signatures != null ? "complete" : "partial",
                        platform, engine, signatures);
                }
            }
        }
        catch (Exception error) when (IsRegistryError(error) || error is ManagementException or COMException)
        {
            Serilog.Log.Warning("Microsoft Defender inventory failed ({FailureType})", error.GetType().Name);
        }
        return new DefenderProduct("unknown");
    }

    private static string? ReadVersion(object? value) =>
        value is string { Length: <= 64 } text && Version.TryParse(text, out var version) &&
        version.Revision >= 0 && version > new Version(0, 0, 0, 0) ? version.ToString() : null;

    private static bool IsRegistryError(Exception error) =>
        error is UnauthorizedAccessException or SecurityException or IOException;
}

internal sealed record EdgeProduct(
    [property: JsonProperty("product")] string Product,
    [property: JsonProperty("state")] string State,
    [property: JsonProperty("version")] string? Version,
    [property: JsonProperty("target_channel")] string? TargetChannel);

internal sealed record DefenderProduct(
    [property: JsonProperty("state")] string State,
    [property: JsonProperty("platform")] string? Platform = null,
    [property: JsonProperty("engine")] string? Engine = null,
    [property: JsonProperty("signatures")] string? Signatures = null);
