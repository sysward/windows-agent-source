using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using SysWard;

if (args.Contains("--version"))
{
    Console.WriteLine(AgentConfiguration.Version);
    return;
}

// Determine run mode from arguments
bool isServiceMode = args.Contains("--service");
bool isInstallMode = args.Contains("--install");
bool isUninstallMode = args.Contains("--uninstall");
bool isTestMode = args.Contains("--test-updates") || args.Contains("--test-info") || args.Contains("--test-connection");
bool isForceMode = args.Contains("--force");
bool isDebugMode = args.Contains("--debug");

// Service installation/uninstallation
if (isInstallMode)
{
    InstallService();
    return;
}

if (isUninstallMode)
{
    UninstallService();
    return;
}

// Configure logging
var logRoot = isServiceMode && File.Exists(Path.Combine(AgentConfiguration.InstallRoot, "agent.json"))
    ? AgentConfiguration.InstallRoot
    : AppContext.BaseDirectory;
var logPath = Path.Combine(logRoot, "logs", "sysward-.log");
var logConfig = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.File(logPath,
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}");

// Add console output for non-service mode
if (!isServiceMode)
{
    logConfig.WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}");
}

Log.Logger = logConfig.CreateLogger();

try
{
    // Service mode - run as Windows Service
    if (isServiceMode)
    {
        Log.Information("Starting SysWard Agent as Windows Service...");

        var builder = Host.CreateApplicationBuilder(args);

        builder.Services.AddWindowsService(options =>
        {
            options.ServiceName = "SysWard";
        });

        builder.Services.AddSerilog();
        builder.Services.AddHostedService<SysWardWorker>();

        var host = builder.Build();
        await host.RunAsync();
        return;
    }

    // Console mode - existing functionality
    // Test modes and --force don't require admin check
    bool skipAdminCheck = isTestMode || isForceMode || isDebugMode;

    if (!skipAdminCheck && !IsUserAdministrator())
    {
        Console.WriteLine("Please run the application as an administrator.");
        RestartAsAdmin();
        return;
    }

    // Test modes
    if (args.Contains("--test-updates"))
    {
        Console.WriteLine("Testing Windows Update enumeration...\n");
        PackageManager.CheckForUpdates();
        Console.WriteLine("\nTest complete.");
        return;
    }

    if (args.Contains("--test-info"))
    {
        Console.WriteLine("Testing AgentData collection...\n");
        var agentData = new AgentData();
        Console.WriteLine("\n=== Agent Data (JSON) ===\n");
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(agentData, Newtonsoft.Json.Formatting.Indented);
        Console.WriteLine(json);
        Console.WriteLine("\nTest complete.");
        return;
    }

    if (args.Contains("--test-connection"))
    {
        Console.WriteLine("Testing server connection...\n");
        SysWard.SysWard.TestConnection();
        return;
    }

    // Normal single-run mode
    SysWard.SysWard.Run(debugPayload: isDebugMode);

    if (!isDebugMode && !isForceMode)
        Console.ReadLine();
}
catch (Exception ex)
{
    Log.Fatal(ex, "SysWard Agent terminated unexpectedly");
    Environment.ExitCode = 1;
}
finally
{
    Log.CloseAndFlush();
}

// Helper methods
static bool IsUserAdministrator()
{
    using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
    var principal = new System.Security.Principal.WindowsPrincipal(identity);
    return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
}

static void RestartAsAdmin()
{
    var startInfo = new ProcessStartInfo
    {
        FileName = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "SysWard.exe",
        UseShellExecute = true,
        Verb = "runas"
    };
    Process.Start(startInfo);
    Environment.Exit(0);
}

static void InstallService()
{
    var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
    if (string.IsNullOrEmpty(exePath))
    {
        Console.WriteLine("Error: Could not determine executable path.");
        return;
    }

    Console.WriteLine("Installing SysWard Agent service...");

    // Create the service
    var createResult = RunProcess("sc.exe", $"create \"SysWard\" binPath=\"\\\"{exePath}\\\" --service\" start=auto");
    if (createResult != 0)
    {
        Console.WriteLine("Failed to create service. Make sure you're running as Administrator.");
        return;
    }

    // Set description
    RunProcess("sc.exe", "description \"SysWard\" \"SysWard System Management Agent - monitors and manages Windows Updates\"");

    // Configure recovery options (restart on failure)
    RunProcess("sc.exe", "failure \"SysWard\" reset=86400 actions=restart/60000/restart/60000/restart/60000");

    Console.WriteLine("Service installed successfully.");
    Console.WriteLine("\nTo start the service:");
    Console.WriteLine("  sc.exe start SysWard");
    Console.WriteLine("\nOr use:");
    Console.WriteLine("  net start SysWard");
}

static void UninstallService()
{
    Console.WriteLine("Uninstalling SysWard Agent service...");

    // Stop the service first
    RunProcess("sc.exe", "stop \"SysWard\"");

    // Wait a moment for it to stop
    Thread.Sleep(2000);

    // Delete the service
    var deleteResult = RunProcess("sc.exe", "delete \"SysWard\"");
    if (deleteResult != 0)
    {
        Console.WriteLine("Failed to delete service. Make sure you're running as Administrator.");
        return;
    }

    Console.WriteLine("Service uninstalled successfully.");
}

static int RunProcess(string fileName, string arguments)
{
    try
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo);
        if (process == null) return -1;

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (!string.IsNullOrEmpty(output))
            Console.WriteLine(output);
        if (!string.IsNullOrEmpty(error))
            Console.WriteLine(error);

        return process.ExitCode;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Error running {fileName}: {ex.Message}");
        return -1;
    }
}
