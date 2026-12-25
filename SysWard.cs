using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using RestSharp.Serializers.NewtonsoftJson;
using Serilog;

namespace SysWard;

/// <summary>
/// Main SysWard agent class handling server communication.
/// </summary>
static class SysWard
{
    private const string CheckinEndpoint = "/api/v1/agent";
    private const string JobsEndpoint = "/api/v1/jobs";
    private const string PostbackEndpoint = "/api/v1/postback";
    private const string PingEndpoint = "/api/v1/ping";

    /// <summary>
    /// Runs a full check-in cycle: collect data, check in, get jobs.
    /// </summary>
    public static void Run(bool debugPayload = false, bool service = false, bool periodic = false)
    {
        var configuration = AgentConfiguration.Load(service);
        var (baseUrl, apiKey) = configuration;

        if (string.IsNullOrEmpty(apiKey))
        {
            var msg = "Error: SYSWARD_API_KEY environment variable is not set.";
            Console.WriteLine(msg);
            Log.Error(msg);
            return;
        }

        Log.Information("SysWard Agent check-in starting. Server: {BaseUrl}", baseUrl);
        Console.WriteLine($"SysWard Agent starting...");
        Console.WriteLine($"Server: {baseUrl}");

        // Collect agent data
        Console.WriteLine("\nCollecting system information...");
        var agentData = new AgentData(configuration.NuGetArtifacts)
        {
            CheckinKind = service ? (periodic ? "scheduled" : "startup") : "manual"
        };

        // Debug: show payload being sent
        if (debugPayload)
        {
            Console.WriteLine("\n=== DEBUG: Check-in Payload ===");
            agentData.Dump();
            Console.WriteLine("=== END DEBUG ===\n");
        }

        // Check in with server
        Console.WriteLine("\nChecking in with server...");
        var checkInResult = CheckIn(agentData, baseUrl, apiKey);

        if (checkInResult != null)
        {
            Log.Information("Check-in successful for UID {UID}", agentData.OperatingSystem.UID);
            Console.WriteLine("Check-in successful.");
            Ping(baseUrl, apiKey, agentData.OperatingSystem.UID);
            if (service)
                AgentConfiguration.RecordCheckIn();

            // Get pending jobs
            Console.WriteLine("\nFetching jobs...");
            var jobsJson = GetJobs(agentData.OperatingSystem.UID, baseUrl, apiKey);

            if (jobsJson != null)
            {
                var jobs = JobEngine.ParseJobs(jobsJson);
                if (jobs.Count > 0)
                {
                    Log.Information("Received {JobCount} job(s)", jobs.Count);
                    Console.WriteLine($"Received {jobs.Count} job(s).");
                    using var operation = new Mutex(false, @"Global\SysWardAgentOperations");
                    bool acquired;
                    try { acquired = operation.WaitOne(0); }
                    catch (AbandonedMutexException) { acquired = true; }
                    if (acquired)
                    {
                        try
                        {
                            JobEngine.RunAllJobs(jobs, baseUrl, apiKey);
                            var updated = new AgentData(configuration.NuGetArtifacts) { CheckinKind = "post-job" };
                            CheckIn(updated, baseUrl, apiKey);
                        }
                        finally
                        {
                            operation.ReleaseMutex();
                        }
                    }
                }
                else
                {
                    Console.WriteLine("No pending jobs.");
                }
            }
        }
        else
        {
            Log.Warning("Check-in failed for UID {UID}", agentData.OperatingSystem.UID);
            Console.WriteLine("Check-in failed.");
        }
    }

    /// <summary>
    /// Performs agent check-in with the SysWard server.
    /// </summary>
    private static JObject? CheckIn(AgentData agentData, string baseUrl, string apiKey)
    {
        try
        {
            using var client = CreateClient(baseUrl);
            var request = new RestRequest(CheckinEndpoint, Method.Post);
            request.AddHeader("x-sysward-api-key", apiKey);
            request.AddQueryParameter("uid", agentData.OperatingSystem.UID);
            request.AddJsonBody(agentData);

            var response = client.Execute(request);

            if (!response.IsSuccessful)
            {
                Log.Warning("Check-in failed: {StatusCode} - {Error}", response.StatusCode, response.ErrorMessage ?? response.Content);
                Console.WriteLine($"Check-in failed: {response.StatusCode}");
                Console.WriteLine($"Error: {response.ErrorMessage ?? response.Content}");
                return null;
            }

            if (string.IsNullOrEmpty(response.Content))
            {
                return new JObject();
            }

            return JObject.Parse(response.Content);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Check-in error");
            Console.WriteLine($"Check-in error: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Fetches pending jobs from the SysWard server.
    /// </summary>
    private static string? GetJobs(string uid, string baseUrl, string apiKey)
    {
        try
        {
            using var client = CreateClient(baseUrl);
            var request = new RestRequest(JobsEndpoint, Method.Get);
            request.AddHeader("x-sysward-api-key", apiKey);
            request.AddQueryParameter("uid", uid);

            var response = client.Execute(request);

            if (!response.IsSuccessful)
            {
                Log.Warning("Get jobs failed: {StatusCode}", response.StatusCode);
                Console.WriteLine($"Get jobs failed: {response.StatusCode}");
                Console.WriteLine($"Error: {response.ErrorMessage ?? response.Content}");
                return null;
            }

            return response.Content;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Get jobs error");
            Console.WriteLine($"Get jobs error: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Posts job result back to the server.
    /// </summary>
    public static bool PostJobResult(int jobId, bool success, string baseUrl, string apiKey, string? errorMessage = null)
    {
        try
        {
            using var client = CreateClient(baseUrl);
            var request = new RestRequest(PostbackEndpoint, Method.Post);
            request.AddHeader("x-sysward-api-key", apiKey);

            // Get the machine UID for the postback
            var uid = OperatingSystem.GetSerial();
            if (string.IsNullOrEmpty(uid))
            {
                uid = Environment.MachineName;
            }

            // Server expects UID in header
            request.AddHeader("x-sysward-uid", uid);

            var payload = new
            {
                job_id = jobId,
                status = success ? "success" : "failure",
                error_message = errorMessage ?? ""
            };

            Console.WriteLine($"Posting job result: job_id={jobId}, status={payload.status}, uid={uid}");
            request.AddJsonBody(payload);

            var response = client.Execute(request);

            if (!response.IsSuccessful)
            {
                Log.Warning("Job postback failed: {StatusCode}", response.StatusCode);
                Console.WriteLine($"Job postback failed: {response.StatusCode}");
                if (!string.IsNullOrEmpty(response.Content))
                {
                    Console.WriteLine($"Response: {response.Content}");
                }
                if (!string.IsNullOrEmpty(response.ErrorMessage))
                {
                    Console.WriteLine($"Error: {response.ErrorMessage}");
                }
                return false;
            }

            Console.WriteLine($"Job postback successful.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Job postback error");
            Console.WriteLine($"Job postback error: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Pings the SysWard server to check connectivity.
    /// </summary>
    private static bool Ping(string baseUrl, string apiKey, string uid)
    {
        using var client = CreateClient(baseUrl);
        var request = new RestRequest(PingEndpoint, Method.Post);
        request.AddHeader("x-sysward-api-key", apiKey);
        request.AddHeader("x-sysward-uid", uid);
        request.AddQueryParameter("version", AgentConfiguration.WireVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return client.Execute(request).IsSuccessful;
    }

    /// <summary>
    /// Creates a configured RestClient instance.
    /// </summary>
    private static RestClient CreateClient(string baseUrl)
    {
#if STAGING_PILOT
        return StagingPilot.CreateClient(baseUrl);
#else
        var options = new RestClientOptions(baseUrl)
        {
            ThrowOnAnyError = false,
            Timeout = TimeSpan.FromSeconds(30)
        };

        return new RestClient(options, configureSerialization: s => s.UseNewtonsoftJson());
#endif
    }

    /// <summary>
    /// Helper to dump object as JSON for debugging.
    /// </summary>
    public static void Dump(this object obj)
    {
        Console.WriteLine(JsonConvert.SerializeObject(obj, Formatting.Indented));
    }

    // Legacy test method - keeping for backwards compatibility during development
    public static void Test()
    {
        Run();
    }

    /// <summary>
    /// Tests server connectivity without requiring full system data collection.
    /// Uses real machine UID for proper agent registration.
    /// </summary>
    public static void TestConnection()
    {
        TestConnection(AgentConfiguration.Load(service: false));
    }

    internal static bool TestConnection(AgentConfiguration configuration)
    {
        var (baseUrl, apiKey) = configuration;

        Console.WriteLine($"Server URL: {baseUrl}");

        if (string.IsNullOrEmpty(apiKey))
        {
            Console.WriteLine("\nError: SYSWARD_API_KEY environment variable is not set.");
            return false;
        }

        // Get real machine UID
        var uid = OperatingSystem.GetSerial();
        Console.WriteLine($"Machine UID: {uid}");

        if (string.IsNullOrEmpty(uid))
        {
            Console.WriteLine("Warning: Could not retrieve machine UID, using hostname as fallback.");
            uid = Environment.MachineName;
        }

        // Test ping endpoint
        Console.WriteLine("\nTesting ping endpoint...");
        var pingResult = Ping(baseUrl, apiKey, uid);
        Console.WriteLine($"Ping: {(pingResult ? "SUCCESS" : "FAILED")}");

        bool accepted = false;
        // Test check-in with real system data (but no Windows Update query - that needs admin)
        Console.WriteLine("\nTesting check-in with system data...");
        try
        {
            using var client = CreateClient(baseUrl);
            var request = new RestRequest(CheckinEndpoint, Method.Post);
            request.AddHeader("x-sysward-api-key", apiKey);
            request.AddQueryParameter("uid", uid);

            // Real system data without Windows Updates
            var systemData = new
            {
                crypto_inventory = CryptoInventory.Read(),
                operating_system = new
                {
                    uid = uid,
                    hostname = System.Net.Dns.GetHostName(),
                    name = GetOsName(),
                    version = GetOsVersion(),
                    interfaces = GetNetworkInterfaces(),
                    cpu_information = new
                    {
                        count = Environment.ProcessorCount,
                        name = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "Unknown"
                    },
                    memory_information = new { total = GetMemoryInfo() }
                },
                packages = Array.Empty<object>(),  // Skip Windows Update query (needs admin)
                reboot_required = false
            };

            request.AddJsonBody(systemData);
            var response = client.Execute(request);
            accepted = response.IsSuccessful;

            Console.WriteLine($"Status: {response.StatusCode}");
            if (!string.IsNullOrEmpty(response.Content))
            {
                Console.WriteLine($"Response: {response.Content}");
            }
            if (!string.IsNullOrEmpty(response.ErrorMessage))
            {
                Console.WriteLine($"Error: {response.ErrorMessage}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error: {ex.Message}");
        }

        // Test jobs endpoint
        Console.WriteLine("\nTesting jobs endpoint...");
        var jobs = GetJobs(uid, baseUrl, apiKey);
        if (jobs != null)
        {
            Console.WriteLine($"Jobs response: {jobs}");
        }

        Console.WriteLine("\nConnection test complete.");
        return pingResult && accepted && jobs != null;
    }

    private static string GetOsName()
    {
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT Caption FROM Win32_OperatingSystem");
            foreach (System.Management.ManagementObject mo in searcher.Get())
            {
                return mo["Caption"]?.ToString() ?? "Windows";
            }
        }
        catch { }
        return "Windows";
    }

    private static string GetOsVersion()
    {
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT Version FROM Win32_OperatingSystem");
            foreach (System.Management.ManagementObject mo in searcher.Get())
            {
                return mo["Version"]?.ToString() ?? Environment.OSVersion.Version.ToString();
            }
        }
        catch { }
        return Environment.OSVersion.Version.ToString();
    }

    private static object[] GetNetworkInterfaces()
    {
        var interfaces = new List<object>();
        try
        {
            using var mc = new System.Management.ManagementClass("Win32_NetworkAdapterConfiguration");
            using var moc = mc.GetInstances();
            foreach (System.Management.ManagementObject mo in moc)
            {
                if (mo["IPEnabled"] is bool enabled && enabled)
                {
                    interfaces.Add(new
                    {
                        name = mo["Description"]?.ToString() ?? "Unknown",
                        ips = mo["IPAddress"] as string[] ?? Array.Empty<string>(),
                        mac = mo["MACAddress"]?.ToString() ?? ""
                    });
                }
            }
        }
        catch { }
        return interfaces.ToArray();
    }

    private static string GetMemoryInfo()
    {
        try
        {
            if (GetPhysicallyInstalledSystemMemory(out var totalMem))
            {
                return $"{totalMem} kB";
            }
        }
        catch { }
        return "Unknown";
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out long TotalMemoryInKilobytes);
}
