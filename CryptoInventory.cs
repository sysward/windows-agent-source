using System.Diagnostics;
using Newtonsoft.Json;

namespace SysWard;

// A listed algorithm is supported. An unlisted algorithm is absent. A failed query leaves the field empty.
internal sealed class CryptoInventory
{
    [JsonProperty("ssh_kex", NullValueHandling = NullValueHandling.Ignore)]
    public string? ClientExchange { get; init; }

    [JsonProperty("ssh_key", NullValueHandling = NullValueHandling.Ignore)]
    public string? SigningKey { get; init; }

    [JsonProperty("ssh_server", NullValueHandling = NullValueHandling.Ignore)]
    public string? ServerExchange { get; init; }

    private static readonly string[] Exchanges =
        ["mlkem768x25519-sha256", "sntrup761x25519-sha512", "sntrup761x25519-sha512@openssh.com"];

    // Collect local OpenSSH capabilities without sending command output or key material.
    internal static CryptoInventory? Read() => Read(File.Exists,
        start => WinGetInventory.RunProcess(start, 1000, true, 100, 65536));

    internal static CryptoInventory? Read(Func<string, bool> exists,
        Func<ProcessStartInfo, WinGetInventory.ScriptResult> run)
    {
        string? Query(string program, params string[] args)
        {
            try
            {
                var directory = Path.Combine(Environment.SystemDirectory, "OpenSSH");
                var executable = Path.Combine(directory, program);
                if (!exists(executable)) return null;
                var start = new ProcessStartInfo(executable)
                {
                    WorkingDirectory = directory,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                foreach (var argument in args) start.ArgumentList.Add(argument);
                var result = run(start);
                return result.TimedOut || result.Overflowed || result.ExitCode != 0 ? null : result.Output;
            }
            catch (Exception)
            {
                // Missing tools and local policy failures cannot invalidate a check-in.
                return null;
            }
        }

        return Parse(Query("ssh.exe", "-Q", "kex"), Query("ssh.exe", "-Q", "key"), Query("sshd.exe", "-T"));
    }

    internal static CryptoInventory? Parse(string? exchange, string? keys, string? server)
    {
        string? serverGroups = null;
        foreach (var line in (server ?? "").Split('\n', StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !parts[0].Equals("kexalgorithms", StringComparison.OrdinalIgnoreCase)) continue;
            serverGroups = parts[1];
            break;
        }
        var report = new CryptoInventory
        {
            ClientExchange = Match(exchange, Exchanges),
            SigningKey = Match(keys, ["ssh-mldsa44-ed25519", "mldsa44-ed25519"]),
            ServerExchange = Match(serverGroups, Exchanges)
        };
        return report.ClientExchange == null && report.SigningKey == null && report.ServerExchange == null
            ? null : report;
    }

    private static string? Match(string? value, string[] names)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var tokens = value.Split(new[] { ' ', ',', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return null;
        return tokens.Intersect(names, StringComparer.OrdinalIgnoreCase).Any() ? "supported" : "absent";
    }
}
