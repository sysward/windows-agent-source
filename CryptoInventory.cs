using System.Diagnostics;
using Newtonsoft.Json;

namespace SysWard;

// Report only exact algorithm matches. RestSharp does not expose the negotiated TLS group.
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

    internal static CryptoInventory? Read() => Parse(
        Query("ssh.exe", "-Q", "kex"), Query("ssh.exe", "-Q", "key"), Query("sshd.exe", "-T"));

    private static string? Query(string program, params string[] args)
    {
        try
        {
            // Never resolve an executable through the service's PATH or a user profile.
            var directory = Path.Combine(Environment.SystemDirectory, "OpenSSH");
            var executable = Path.Combine(directory, program);
            if (!File.Exists(executable)) return null;
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var argument in args) start.ArgumentList.Add(argument);
            var result = WinGetInventory.RunProcess(start, 1000, true, 100, 65536);
            return result.TimedOut || result.Overflowed || result.ExitCode != 0 ? null : result.Output;
        }
        catch (Exception)
        {
            // Missing tools and local policy failures cannot invalidate a check-in.
            return null;
        }
    }

    internal static CryptoInventory? Parse(string? exchange, string? keys, string? server)
    {
        const string prefix = "kexalgorithms ";
        var line = server?.Split('\n', StringSplitOptions.TrimEntries)
            .FirstOrDefault(value => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        var report = new CryptoInventory
        {
            ClientExchange = Match(exchange, Exchanges),
            SigningKey = Match(keys, ["ssh-mldsa44-ed25519", "mldsa44-ed25519"]),
            ServerExchange = Match(line?[prefix.Length..], Exchanges)
        };
        return report.ClientExchange == null && report.SigningKey == null && report.ServerExchange == null
            ? null : report;
    }

    private static string? Match(string? value, string[] names)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var tokens = value.Split(new[] { ' ', ',', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Intersect(names, StringComparer.OrdinalIgnoreCase).Any() ? "supported" : "absent";
    }
}
