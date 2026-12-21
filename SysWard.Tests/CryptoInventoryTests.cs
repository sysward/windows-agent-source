using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Newtonsoft.Json.Linq;

namespace SysWard.Tests;

public class CryptoInventoryTests
{
    [Fact]
    public void MissingToolsDoNotImplyMissingSupport()
    {
        Assert.Null(CryptoInventory.Parse(null, " ", "port 22"));
        var result = CryptoInventory.Parse("curve25519-sha256", null, null);
        var json = JObject.FromObject(result!);
        Assert.Equal("absent", (string?)json["ssh_kex"]);
        Assert.Null(json["ssh_key"]);
        Assert.Null(json["ssh_server"]);
    }

    [Fact]
    public void DistinguishesExactMatchesFromSimilarNames()
    {
        var report = CryptoInventory.Parse("mlkem768x25519-sha256\r\n", "ssh-mldsa44-ed25519-test",
            "hostkey private-path\r\nkexalgorithms curve25519-sha256,sntrup761x25519-sha512@openssh.com\r\n");
        var json = JObject.FromObject(report!);
        Assert.Equal(3, json.Count);
        Assert.Equal("supported", (string?)json["ssh_kex"]);
        Assert.Equal("absent", (string?)json["ssh_key"]);
        Assert.Equal("supported", (string?)json["ssh_server"]);
    }

    [Fact]
    public void UsesOnlySystemOpenSshWithFixedArguments()
    {
        var calls = new List<string>();
        var result = CryptoInventory.Read(_ => true, start =>
        {
            Assert.False(start.UseShellExecute);
            Assert.Equal(Path.Combine(Environment.SystemDirectory, "OpenSSH"), Path.GetDirectoryName(start.FileName));
            calls.Add(Path.GetFileName(start.FileName) + " " + string.Join(" ", start.ArgumentList));
            return new WinGetInventory.ScriptResult(false, 0, "ssh-ed25519", "");
        });
        Assert.Equal(new[] { "ssh.exe -Q kex", "ssh.exe -Q key", "sshd.exe -T" }, calls);
        Assert.Equal("absent", result?.SigningKey);
    }

    [Fact]
    public void FailedQueriesLeaveNoPartialLabels()
    {
        int calls = 0;
        Assert.Null(CryptoInventory.Read(_ => false, _ => { calls++; throw new IOException(); }));
        Assert.Equal(0, calls);
        Assert.Null(CryptoInventory.Read(_ => true, _ => throw new IOException()));
        foreach (var failure in new[] {
            new WinGetInventory.ScriptResult(true, 0, "ssh-ed25519", ""),
            new WinGetInventory.ScriptResult(false, 1, "ssh-ed25519", ""),
            new WinGetInventory.ScriptResult(false, 0, "ssh-ed25519", "", true) })
            Assert.Null(CryptoInventory.Read(_ => true, _ => failure));
    }

    [Fact]
    public void MissingAndUnlistedAlgorithmsAreDistinct()
    {
        Assert.Null(CryptoInventory.Parse(null, ", ", "kexalgorithms  "));
        var report = CryptoInventory.Parse("other", "other", "kexalgorithms other");
        Assert.Equal("absent", report?.ClientExchange);
        Assert.Equal("absent", report?.SigningKey);
        Assert.Equal("absent", report?.ServerExchange);
        var mixed = CryptoInventory.Parse("a,\tMLKEM768X25519-SHA256 ", "ssh-mldsa44-ed25519",
            "KexAlgorithms\t MLKEM768X25519-SHA256\nkexalgorithms other");
        Assert.Equal("supported", mixed?.ClientExchange);
        Assert.Equal("supported", mixed?.SigningKey);
        Assert.Equal("supported", mixed?.ServerExchange);
    }

    [Fact]
    public void CheckInContractIncludesOptionalCryptoReport()
    {
        // Inspect the same Newtonsoft contract as the service without running a Windows Update scan.
        var contract = Assert.IsType<JsonObjectContract>(new DefaultContractResolver().ResolveContract(typeof(AgentData)));
        var field = Assert.Single(contract.Properties, p => p.PropertyName == "crypto_inventory");
        Assert.Equal(nameof(AgentData.Crypto), field.UnderlyingName);
        Assert.True(field.Readable);
        Assert.False(field.Ignored);
        Assert.Equal(NullValueHandling.Ignore, field.NullValueHandling);
        Assert.Equal(typeof(CryptoInventory), field.PropertyType);
    }

    [Fact]
    public void SystemOpenSshCollectionAllowsMissingComponents()
    {
        var report = CryptoInventory.Read();
        if (report == null) return;
        var json = JObject.FromObject(report);
        Assert.NotEmpty(json.Properties());
        foreach (var property in json.Properties())
        {
            Assert.Contains(property.Name, new[] { "ssh_kex", "ssh_key", "ssh_server" });
            Assert.Contains((string?)property.Value, new[] { "supported", "absent" });
        }
    }
}
