using Microsoft.Win32;
using System.Management;
using System.Text.RegularExpressions;

namespace SysWard;

public static partial class PackageManager
{
    private const string Available = "IsInstalled=0 and IsHidden=0 and Type='Software'";
    private const string Installed = "IsInstalled=1 and Type='Software'";
    private const string SecurityUpdates = "0fa1201d-4330-4fa8-8ae9-b877473b6441";
    private const string Upgrades = "3689bdc8-b205-4af4-8d4a-a63924c5e9d5";
    private const int Succeeded = 2;

    public static List<UpdateInfo> GetAllUpdates() => GetAllUpdates(WindowsInventory.ReadIdentity());

    internal static List<UpdateInfo> GetAllUpdates(WindowsInventory inventory)
    {
        var session = CreateComObject("Microsoft.Update.Session");
        var updates = new List<UpdateInfo>();
        foreach (dynamic update in Search(session, Available))
        {
            if (!CanInstallUnattended(update))
                continue;

            var identity = GetUpdateIdentity((object)update);
            string kb = identity.Kbs.FirstOrDefault() ?? "";
            bool security = HasCategory(update, SecurityUpdates);
            string newVersion = GetVersion(identity.Title) ?? (kb.Length > 0 ? kb : identity.Title);
            string oldVersion = "";
            if (inventory.Build is int build && inventory.Ubr is int revision &&
                newVersion.StartsWith($"{build}.", StringComparison.Ordinal))
                oldVersion = $"{build}.{revision}";
            updates.Add(new UpdateInfo(kb, identity.Title, security, (string?)update.MsrcSeverity ?? "",
                oldVersion, newVersion, (int)update.InstallationBehavior.RebootBehavior != 0)
                { Identity = identity });
        }
        return updates;
    }

    public static IReadOnlyList<string> GetInstalledKBs() => GetInstalledUpdates().Kbs;

    internal static InstalledWindowsUpdates GetInstalledUpdates()
    {
        var kbs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasCbs = false;
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT HotFixID FROM Win32_QuickFixEngineering");
            using var rows = searcher.Get();
            foreach (ManagementObject row in rows)
            {
                using (row)
                {
                    var id = row["HotFixID"]?.ToString();
                    if (id != null && KBIdentifier().IsMatch(id))
                        kbs.Add(id.ToUpperInvariant());
                }
            }
            hasCbs = true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Component Based Servicing hotfix inventory failed");
        }

        // WUA also reports installed updates outside the CBS inventory.
        var updates = new List<WindowsUpdateIdentity>();
        bool hasWua = false;
        try
        {
            var session = CreateComObject("Microsoft.Update.Session");
            foreach (var update in Search(session, Installed, online: false))
            {
                var identity = GetUpdateIdentity(update);
                updates.Add(identity);
                kbs.UnionWith(identity.Kbs);
            }
            hasWua = true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Windows Update installed inventory failed");
        }

        string scan = hasCbs && hasWua ? "complete" : hasCbs || hasWua ? "partial" : "failed";
        return new InstalledWindowsUpdates(kbs.ToArray(), updates, scan);
    }

    public static bool IsRebootRequired()
    {
        // The servicing markers can advance before a long-running WUA
        // client refreshes its reboot state.
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,
            Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32);
        using var servicing = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
        using var windowsUpdate = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
        if (servicing != null || windowsUpdate != null)
            return true;

        dynamic info = CreateComObject("Microsoft.Update.SystemInfo");
        return info.RebootRequired;
    }

    public static bool InstallUpdate(string name) => InstallUpdate(name, out _);

    public static bool InstallUpdate(string name, out string? error)
    {
        try
        {
            Install(name);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Serilog.Log.Warning(ex, "Windows Update could not install {Update}", name);
            return false;
        }
    }

    private static void Install(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("The update name is required.");

        var session = CreateComObject("Microsoft.Update.Session");
        var matches = Search(session, Available)
            .Where(update => CanInstallUnattended(update) && Matches(update, name)).ToArray();

        if (matches.Length == 0)
        {
            // A completed operation may be delivered again if its postback was lost.
            if (Search(session, Installed, online: false).Any(update => Matches(update, name)) ||
                GetInstalledKBs().Contains(name, StringComparer.OrdinalIgnoreCase))
                return;
            throw new InvalidOperationException("This update is no longer offered by Windows Update.");
        }

        if (matches.Length != 1)
            throw new InvalidOperationException("Windows Update offered multiple updates with this name.");

        dynamic update = matches[0];
        if (!(bool)update.EulaAccepted)
            update.AcceptEula();

        dynamic collection = CreateComObject("Microsoft.Update.UpdateColl");
        collection.Add(update);
        if (!(bool)update.IsDownloaded)
        {
            dynamic downloader = ((dynamic)session).CreateUpdateDownloader();
            downloader.Updates = collection;
            dynamic download = downloader.Download().GetUpdateResult(0);
            RequireSuccess("download", (int)download.ResultCode, (int)download.HResult);
        }

        dynamic installer = ((dynamic)session).CreateUpdateInstaller();
        installer.AllowSourcePrompts = false;
        installer.Updates = collection;
        dynamic result = installer.Install().GetUpdateResult(0);
        RequireSuccess("install", (int)result.ResultCode, (int)result.HResult);
    }

    private static void RequireSuccess(string operation, int result, int hresult)
    {
        if (result != Succeeded)
            throw new InvalidOperationException($"Windows Update {operation} failed (result {result}, HRESULT 0x{hresult:X8}).");
    }

    private static List<object> Search(object session, string criteria, bool online = true)
    {
        dynamic searcher = ((dynamic)session).CreateUpdateSearcher();
        searcher.Online = online;
        dynamic result = searcher.Search(criteria);
        if ((int)result.ResultCode != Succeeded)
            throw new InvalidOperationException($"Windows Update search returned result {(int)result.ResultCode}.");

        var updates = new List<object>();
        for (int i = 0; i < (int)result.Updates.Count; i++)
            updates.Add(result.Updates.Item(i));
        return updates;
    }

    private static bool CanInstallUnattended(dynamic update) =>
        !(bool)update.InstallationBehavior.CanRequestUserInput && !HasCategory(update, Upgrades);

    private static bool HasCategory(dynamic update, string id)
    {
        for (int i = 0; i < (int)update.Categories.Count; i++)
        {
            string category = update.Categories.Item(i).CategoryID;
            if (category.Equals(id, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static WindowsUpdateIdentity GetUpdateIdentity(dynamic update)
    {
        dynamic superseded = update.SupersededUpdateIDs;
        var supersedes = new List<string>();
        for (int i = 0; i < (int)superseded.Count; i++)
            supersedes.Add((string)superseded.Item(i));
        return new WindowsUpdateIdentity((string)update.Title, (string)update.Identity.UpdateID,
            (int)update.Identity.RevisionNumber, GetKBs(update), supersedes);
    }

    private static IReadOnlyList<string> GetKBs(dynamic update)
    {
        var kbs = new List<string>();
        for (int i = 0; i < (int)update.KBArticleIDs.Count; i++)
            kbs.Add($"KB{update.KBArticleIDs.Item(i)}");
        return kbs;
    }

    private static bool Matches(dynamic update, string name) =>
        string.Equals((string)update.Title, name, StringComparison.OrdinalIgnoreCase) ||
        (KBIdentifier().IsMatch(name) && GetKBs((object)update).Contains(name, StringComparer.OrdinalIgnoreCase));

    private static object CreateComObject(string name)
    {
        var type = Type.GetTypeFromProgID(name, throwOnError: true)!;
        return Activator.CreateInstance(type) ?? throw new InvalidOperationException($"Cannot create {name}.");
    }

    private static string? GetVersion(string title)
    {
        var match = VersionInTitle().Match(title);
        return match.Success ? match.Groups[1].Value : null;
    }

    public static void CheckForUpdates()
    {
        foreach (var update in GetAllUpdates())
            Console.WriteLine($"{update.Id,-12} {update.Title}");
    }

    [GeneratedRegex(@"^KB[0-9]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KBIdentifier();

    [GeneratedRegex(@"(?:\bVersion\s+|\()([0-9]+(?:\.[0-9]+)+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionInTitle();
}

public record UpdateInfo(string Id, string Title, bool IsSecurityUpdate, string Severity,
    string CurrentVersion, string CandidateVersion, bool RebootRequired)
{
    internal WindowsUpdateIdentity Identity { get; init; } = null!;
}
