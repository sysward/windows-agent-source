using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace SysWard;

internal sealed record AgentConfiguration(string ServerUrl, string ApiKey)
{
    public NuGetArtifact[]? NuGetArtifacts { get; init; }

    internal static readonly string InstallRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SysWard");
    internal static readonly string Version = typeof(AgentConfiguration).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    internal static long WireVersion
    {
        get
        {
            var version = typeof(AgentConfiguration).Assembly.GetName().Version!;
            return ((long)version.Major << 32) | ((long)version.Minor << 16) | (long)version.Build;
        }
    }

    internal static AgentConfiguration Load(bool service)
    {
        var path = Path.Combine(InstallRoot, "agent.json");
        if (service && File.Exists(path))
            return JsonSerializer.Deserialize<AgentConfiguration>(File.ReadAllText(path))
                ?? throw new InvalidDataException("SysWard service configuration is empty.");
        return new AgentConfiguration(
            Environment.GetEnvironmentVariable("SYSWARD_URL") ??
                Environment.GetEnvironmentVariable("SYSWARD_URL", EnvironmentVariableTarget.Machine) ??
                "https://sysward.com",
            Environment.GetEnvironmentVariable("SYSWARD_API_KEY") ??
                Environment.GetEnvironmentVariable("SYSWARD_API_KEY", EnvironmentVariableTarget.Machine) ??
                "");
    }

    internal static void RecordCheckIn()
    {
        // The updater uses the process ID and version to distinguish service restarts.
        if (!File.Exists(Path.Combine(InstallRoot, "agent.json")))
            return;

        var ready = Path.Combine(InstallRoot, "ready.json");
        var pending = Path.Combine(InstallRoot, $"ready.{Environment.ProcessId}.tmp");
        using var process = Process.GetCurrentProcess();
        File.WriteAllText(pending, JsonSerializer.Serialize(new
        {
            Version,
            ProcessId = process.Id,
            CheckedInAt = DateTimeOffset.UtcNow
        }));
        File.Move(pending, ready, overwrite: true);
    }
}
