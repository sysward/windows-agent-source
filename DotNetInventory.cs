using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Newtonsoft.Json;

namespace SysWard;

internal sealed partial class DotNetInventory
{
    private const string FrameworkSetup = @"SOFTWARE\Microsoft\NET Framework Setup\NDP";
    private const string Updates = @"SOFTWARE\Microsoft\Updates";
    private static readonly (string Family, string Marker)[] RuntimeFamilies =
    [
        ("Microsoft.NETCore.App", "System.Private.CoreLib.dll"),
        ("Microsoft.AspNetCore.App", "Microsoft.AspNetCore.dll"),
        ("Microsoft.WindowsDesktop.App", "PresentationFramework.dll"),
    ];

    [JsonProperty("framework_scan")] public string FrameworkScan { get; private set; } = "failed";
    [JsonProperty("runtime_scan")] public string RuntimeScan { get; private set; } = "failed";
    [JsonProperty("hosting_scan")] public string HostingScan { get; private set; } = "failed";
    [JsonProperty("framework_release")] public int? FrameworkRelease { get; private set; }
    [JsonProperty("framework_family")] public string? FrameworkFamily => FrameworkRelease switch
    {
        >= 533320 => "4.8.1",
        >= 528040 => "4.8",
        >= 461808 => "4.7.2",
        >= 461308 => "4.7.1",
        >= 460798 => "4.7",
        >= 394802 => "4.6.2",
        >= 394254 => "4.6.1",
        >= 393295 => "4.6",
        >= 379893 => "4.5.2",
        >= 378675 => "4.5.1",
        >= 378389 => "4.5",
        _ => null,
    };
    [JsonProperty("framework_35")] public bool? Framework35 { get; private set; }
    [JsonProperty("framework_updates")] public HashSet<FrameworkUpdate> FrameworkUpdates { get; } = [];
    [JsonProperty("runtimes")] public List<DotNetRuntime> Runtimes { get; } = [];
    [JsonProperty("hosting_bundles")] public List<DotNetRuntime> HostingBundles { get; } = [];

    public static DotNetInventory Read(WindowsApplicationInventory apps)
    {
        var report = new DotNetInventory();
        var views = Environment.Is64BitOperatingSystem ? new[] { RegistryView.Registry32, RegistryView.Registry64 }
            : new[] { RegistryView.Registry32 };
        int frameworkViews = 0;
        foreach (var view in views)
        {
            if (report.ReadFramework(view))
                frameworkViews++;
        }
        report.FrameworkScan = ScanState(frameworkViews, views.Length);
        if (frameworkViews == views.Length && report.Framework35 == null)
            report.Framework35 = false;

        string architecture = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        string programFiles = Environment.GetEnvironmentVariable("ProgramW6432") ??
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var roots = new List<(string Root, string Architecture)> { (Path.Combine(programFiles, "dotnet"), architecture) };
        if (Environment.Is64BitOperatingSystem)
        {
            string x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            roots.Add((Path.Combine(x86, "dotnet"), "x86"));
        }
        if (architecture == "arm64")
            roots.Add((Path.Combine(programFiles, "dotnet", "x64"), "x64"));
        int successful = roots.Count(root => report.ReadRuntimeDirectory(root.Root, root.Architecture));
        report.RuntimeScan = ScanState(successful, roots.Count);
        report.HostingScan = apps.MachineScan;
        if (apps.MachineScan == "complete")
        {
            report.HostingBundles.AddRange(apps.Applications.Where(app => app.Scope == "machine" &&
                    app.Publisher == "Microsoft Corporation" && HostingBundle().IsMatch(app.Name) &&
                    app.Version != null && VersionNumber().IsMatch(app.Version))
                .Select(app => new DotNetRuntime("hosting-bundle", app.Architecture, app.Version!)).Distinct());
        }
        return report;
    }

    private bool ReadFramework(RegistryView view)
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var full = machine.OpenSubKey(FrameworkSetup + @"\v4\Full");
            if (full?.GetValue("Release") is int release && release > 0)
                FrameworkRelease = Math.Max(FrameworkRelease ?? 0, release);
            using var threeFive = machine.OpenSubKey(FrameworkSetup + @"\v3.5");
            if (threeFive?.GetValue("Install") is 1)
                Framework35 = true;

            using var updates = machine.OpenSubKey(Updates);
            if (updates != null)
            {
                foreach (var product in updates.GetSubKeyNames().Where(p => p.Length <= 256 && p.Contains(".NET Framework", StringComparison.OrdinalIgnoreCase)))
                {
                    using var registeredUpdates = updates.OpenSubKey(product);
                    if (registeredUpdates != null)
                        foreach (string kb in registeredUpdates.GetSubKeyNames().Where(kb => KBNumber().IsMatch(kb)))
                            FrameworkUpdates.Add(new FrameworkUpdate(product, kb));
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool ReadRuntimeDirectory(string root, string architecture)
    {
        try
        {
            foreach (var family in RuntimeFamilies)
            {
                var folder = new DirectoryInfo(Path.Combine(root, "shared", family.Family));
                try
                {
                    foreach (var version in folder.EnumerateDirectories())
                    {
                        if (VersionNumber().IsMatch(version.Name) && File.Exists(Path.Combine(version.FullName, family.Marker)))
                            Runtimes.Add(new DotNetRuntime(family.Family, architecture, version.Name));
                    }
                }
                catch (DirectoryNotFoundException) { }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ScanState(int successful, int attempted) =>
        successful == attempted ? "complete" : successful == 0 ? "failed" : "partial";

    [GeneratedRegex(@"^[0-9]+(?:\.[0-9]+){2,3}(?:-[A-Za-z0-9.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionNumber();

    [GeneratedRegex(@"^KB[0-9]{6,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex KBNumber();

    [GeneratedRegex(@"^Microsoft (?:\.NET|ASP\.NET Core).*(?:Windows Server Hosting|Hosting Bundle)(?: \(.+\))?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex HostingBundle();
}

internal sealed record DotNetRuntime(
    [property: JsonProperty("family")] string Family,
    [property: JsonProperty("architecture")] string Architecture,
    [property: JsonProperty("version")] string Version);

internal sealed record FrameworkUpdate(
    [property: JsonProperty("product")] string Product,
    [property: JsonProperty("kb")] string KB);
