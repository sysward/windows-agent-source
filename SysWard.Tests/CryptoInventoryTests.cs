using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SysWard.Tests;

public class CryptoInventoryTests
{
    [Fact]
    public void MissingToolsDoNotImplyMissingSupport()
    {
        Assert.Null(CryptoInventory.Parse(null, " ", "port 22"));
        var result = CryptoInventory.Parse("curve25519-sha256", null, null);
        Assert.Equal("{\"ssh_kex\":\"absent\"}", JsonConvert.SerializeObject(result));
    }

    [Fact]
    public void ReportsOnlyLabelsForExactMatches()
    {
        var report = CryptoInventory.Parse("mlkem768x25519-sha256\r\n", "ssh-mldsa44-ed25519-test",
            "hostkey private-path\r\nkexalgorithms curve25519-sha256,sntrup761x25519-sha512@openssh.com\r\n");
        var json = JObject.FromObject(report!);
        Assert.Equal(3, json.Count);
        Assert.Equal("supported", (string?)json["ssh_kex"]);
        Assert.Equal("absent", (string?)json["ssh_key"]);
        Assert.Equal("supported", (string?)json["ssh_server"]);
    }
}
