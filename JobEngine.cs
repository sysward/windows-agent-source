using Newtonsoft.Json;

namespace SysWard;

/// <summary>
/// Represents a job received from the SysWard server.
/// </summary>
public class Job
{
    [JsonProperty("job_id")]
    public int JobId { get; set; }

    [JsonProperty("job_type")]
    public string JobType { get; set; } = "";

    [JsonProperty("package_name")]
    public string PackageName { get; set; } = "";

    [JsonProperty("package_version")]
    public string PackageVersion { get; set; } = "";

    // The WinGet source the server saw the version offered from when the job
    // was queued: the fingerprint this agent reported. A server from before
    // the field sends none.
    [JsonProperty("package_source")]
    public string? PackageSource { get; set; }
}

/// <summary>
/// What a job asks the agent to do.
/// </summary>
internal enum JobRoute
{
    ChocolateyUpgrade,
    WinGetUpgrade,
    WindowsUpdateUpgrade,
    Hold,
    Unhold,
    InstallAllUpdates,
    InstallSecurityUpdates,
    Reboot,
    Unknown
}

/// <summary>
/// Handles execution of jobs received from the SysWard server.
/// </summary>
public static class JobEngine
{
    /// <summary>
    /// Parses jobs from JSON response.
    /// </summary>
    public static List<Job> ParseJobs(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return new List<Job>();

        try
        {
            var jobs = JsonConvert.DeserializeObject<List<Job>>(json);
            return jobs ?? new List<Job>();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error parsing jobs: {ex.Message}");
            return new List<Job>();
        }
    }

    /// <summary>
    /// Executes all pending jobs.
    /// </summary>
    public static void RunAllJobs(List<Job> jobs, string baseUrl, string apiKey)
    {
        if (jobs.Count == 0)
        {
            Console.WriteLine("No jobs to execute.");
            return;
        }

        Console.WriteLine($"Executing {jobs.Count} job(s)...");

        foreach (var job in jobs)
        {
            Console.WriteLine($"\n--- Job {job.JobId}: {job.JobType} ---");
            RunJob(job, baseUrl, apiKey);
        }
    }

    private const string ChocolateyPrefix = "choco/";
    private const string WinGetPrefix = "winget/";

    /// <summary>
    /// Names what a job asks this agent to do, from its type and, for an
    /// upgrade, the prefix of its package name. Touches nothing on the host.
    /// </summary>
    internal static JobRoute Route(Job job) => job.JobType.ToLowerInvariant() switch
    {
        "upgrade-package" when job.PackageName.StartsWith(ChocolateyPrefix, StringComparison.Ordinal) => JobRoute.ChocolateyUpgrade,
        "upgrade-package" when job.PackageName.StartsWith(WinGetPrefix, StringComparison.Ordinal) => JobRoute.WinGetUpgrade,
        "upgrade-package" => JobRoute.WindowsUpdateUpgrade,
        "hold-package" => JobRoute.Hold,
        "unhold-package" => JobRoute.Unhold,
        "install-all-updates" => JobRoute.InstallAllUpdates,
        "install-security-updates" => JobRoute.InstallSecurityUpdates,
        "reboot" => JobRoute.Reboot,
        _ => JobRoute.Unknown
    };

    /// <summary>
    /// Runs the job on this host and returns whether it succeeded. Posts
    /// nothing: RunJob reports the result.
    /// </summary>
    internal static bool Execute(Job job, out string? errorMessage)
    {
        errorMessage = null;
        switch (Route(job))
        {
            case JobRoute.ChocolateyUpgrade:
                return ChocolateyInventory.Upgrade(job.PackageName[ChocolateyPrefix.Length..], job.PackageVersion, out errorMessage);
            case JobRoute.WinGetUpgrade:
                return WinGetInventory.Upgrade(job.PackageName[WinGetPrefix.Length..], job.PackageVersion, job.PackageSource, out errorMessage);
            case JobRoute.WindowsUpdateUpgrade:
                return UpgradePackage(job.PackageName, out errorMessage);
            case JobRoute.Hold:
                return HoldPackage(job.PackageName, out errorMessage);
            case JobRoute.Unhold:
                return UnholdPackage(job.PackageName, out errorMessage);
            case JobRoute.InstallAllUpdates:
                return InstallAllUpdates(out errorMessage);
            case JobRoute.InstallSecurityUpdates:
                return InstallSecurityUpdates(out errorMessage);
            case JobRoute.Reboot:
                return RebootSystem(out errorMessage);
            default:
                errorMessage = $"Unknown job type: {job.JobType}";
                Console.WriteLine(errorMessage);
                return false;
        }
    }

    /// <summary>
    /// Executes a single job.
    /// </summary>
    public static void RunJob(Job job, string baseUrl, string apiKey)
    {
        try
        {
            bool success = Execute(job, out string? errorMessage);

            // Post result back to server
            if (success)
            {
                Console.WriteLine($"Job {job.JobId} completed successfully.");
                SysWard.PostJobResult(job.JobId, true, baseUrl, apiKey);
            }
            else
            {
                Console.WriteLine($"Job {job.JobId} failed: {errorMessage}");
                SysWard.PostJobResult(job.JobId, false, baseUrl, apiKey, errorMessage);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Job {job.JobId} error: {ex.Message}");
            SysWard.PostJobResult(job.JobId, false, baseUrl, apiKey, ex.Message);
        }
    }

    /// <summary>
    /// Installs a specific update by package name (KB ID or title match).
    /// </summary>
    private static bool UpgradePackage(string packageName, out string? errorMessage)
    {
        errorMessage = null;
        Console.WriteLine($"Installing update: {packageName}");

        return PackageManager.InstallUpdate(packageName, out errorMessage);
    }

    /// <summary>
    /// Hides a Windows Update (equivalent to hold on Linux).
    /// </summary>
    private static bool HoldPackage(string packageName, out string? errorMessage)
    {
        errorMessage = null;
        Console.WriteLine($"Hiding update: {packageName}");

        try
        {
            return HideUpdate(packageName, hide: true, out errorMessage);
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Unhides a Windows Update (equivalent to unhold on Linux).
    /// </summary>
    private static bool UnholdPackage(string packageName, out string? errorMessage)
    {
        errorMessage = null;
        Console.WriteLine($"Unhiding update: {packageName}");

        try
        {
            return HideUpdate(packageName, hide: false, out errorMessage);
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Hides or unhides a Windows Update.
    /// </summary>
    private static bool HideUpdate(string packageName, bool hide, out string? errorMessage)
    {
        errorMessage = null;

        try
        {
            var updateSessionType = Type.GetTypeFromProgID("Microsoft.Update.Session");
            if (updateSessionType == null)
            {
                errorMessage = "Windows Update API not available";
                return false;
            }

            dynamic updateSession = Activator.CreateInstance(updateSessionType)!;
            dynamic updateSearcher = updateSession.CreateUpdateSearcher();

            // Search for all updates (including hidden if unhiding)
            string searchQuery = hide ? "IsInstalled=0 AND IsHidden=0" : "IsInstalled=0 AND IsHidden=1";
            dynamic searchResult = updateSearcher.Search(searchQuery);

            for (int i = 0; i < searchResult.Updates.Count; i++)
            {
                dynamic update = searchResult.Updates.Item(i);
                string title = update.Title ?? "";

                // Match by KB ID or title
                bool matches = false;
                try
                {
                    for (int j = 0; j < update.KBArticleIDs.Count; j++)
                    {
                        string kbId = update.KBArticleIDs.Item(j);
                        if (packageName.Replace("KB", "").Equals(kbId, StringComparison.OrdinalIgnoreCase))
                        {
                            matches = true;
                            break;
                        }
                    }
                }
                catch { }

                if (!matches && title.Contains(packageName, StringComparison.OrdinalIgnoreCase))
                {
                    matches = true;
                }

                if (matches)
                {
                    update.IsHidden = hide;
                    Console.WriteLine($"Update '{title}' {(hide ? "hidden" : "unhidden")} successfully.");
                    return true;
                }
            }

            errorMessage = $"Update not found: {packageName}";
            return false;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Installs all available updates.
    /// </summary>
    private static bool InstallAllUpdates(out string? errorMessage)
    {
        errorMessage = null;
        Console.WriteLine("Installing all available updates...");

        try
        {
            var updates = PackageManager.GetAllUpdates();
            if (updates.Count == 0)
            {
                Console.WriteLine("No updates available.");
                return true;
            }

            int successCount = 0;
            int failCount = 0;

            foreach (var update in updates)
            {
                Console.WriteLine($"Installing: {update.Title}");
                if (PackageManager.InstallUpdate(update.Title))
                {
                    successCount++;
                }
                else
                {
                    failCount++;
                }
            }

            Console.WriteLine($"Installed {successCount} update(s), {failCount} failed.");

            if (failCount > 0)
            {
                errorMessage = $"{failCount} update(s) failed to install";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Installs only security updates.
    /// </summary>
    private static bool InstallSecurityUpdates(out string? errorMessage)
    {
        errorMessage = null;
        Console.WriteLine("Installing security updates...");

        try
        {
            var updates = PackageManager.GetAllUpdates();
            var securityUpdates = updates.Where(u => u.IsSecurityUpdate).ToList();

            if (securityUpdates.Count == 0)
            {
                Console.WriteLine("No security updates available.");
                return true;
            }

            int successCount = 0;
            int failCount = 0;

            foreach (var update in securityUpdates)
            {
                Console.WriteLine($"Installing: {update.Title}");
                if (PackageManager.InstallUpdate(update.Title))
                {
                    successCount++;
                }
                else
                {
                    failCount++;
                }
            }

            Console.WriteLine($"Installed {successCount} security update(s), {failCount} failed.");

            if (failCount > 0)
            {
                errorMessage = $"{failCount} security update(s) failed to install";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Reboots the system.
    /// </summary>
    private static bool RebootSystem(out string? errorMessage)
    {
        errorMessage = null;
        Console.WriteLine("Initiating system reboot...");

        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "shutdown",
                Arguments = "/r /t 60 /c \"SysWard agent initiated reboot\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };

            System.Diagnostics.Process.Start(startInfo);
            Console.WriteLine("System will reboot in 60 seconds.");
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }
}
