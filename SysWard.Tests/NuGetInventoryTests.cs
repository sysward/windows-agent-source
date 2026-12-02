namespace SysWard.Tests;

public class NuGetInventoryTests
{
    [Fact]
    public void ReadsToolIdentitiesWithoutReportingCommandNames()
    {
        const string header = "Package Id    Version    Commands\n---------------------------------\n";
        var package = Assert.Single(NuGetInventory.ParseToolList(header + "Sample.Tool  1.2.3-preview.1  private-command\n", 1));
        Assert.Equal("Sample.Tool", package.Id);
        Assert.Equal("1.2.3-preview.1", package.Version);
        Assert.Equal("tool-path", package.Target);
        Assert.Equal("direct", package.Relationship);
        Assert.Empty(package.Dependencies);
        Assert.Empty(NuGetInventory.ParseToolList(header, 0));
        Assert.Throws<InvalidDataException>(() => NuGetInventory.ParseToolList(header + "Sample.Tool  1.2.3  command", 0));
        Assert.Throws<InvalidDataException>(() => NuGetInventory.ParseToolList("Unexpected SDK diagnostic", 1));
    }

    [Fact]
    public void ReadsSelectedArtifactGraphsAndKeepsInvalidMetadataPartial()
    {
        string root = Directory.CreateTempSubdirectory("sysward-test-").FullName;
        try
        {
            string Write(string name, string content)
            {
                string path = Path.Combine(root, name);
                File.WriteAllText(path, content);
                return path;
            }

            string locked = Write("packages.lock.json", """
                {"version":1,"dependencies":{
                  "net8.0":{"Sample.Main":{"type":"Direct","resolved":"2.0.0","dependencies":{"Sample.Child":"1.0.0"}},
                            "Sample.Child":{"type":"Transitive","resolved":"1.0.0-beta.2"}},
                  "net10.0":{"Sample.Child":{"type":"Direct","resolved":"1.1.0"}}
                }}
                """);
            string assets = Write("project.assets.json", """
                {"targets":{"net10.0/win-x64":{"Sample.Main/2.0.0":{"type":"package"},"Project.Library/1.0.0":{"type":"project"}}},
                 "project":{"frameworks":{"net10.0":{"dependencies":{"Sample.Main":{}}}}}}
                """);
            string runtime = Write("App.deps.json", """
                {"runtimeTarget":{"name":".NETCoreApp,Version=v10.0/win-x64"},
                 "targets":{".NETCoreApp,Version=v10.0/win-x64":{"App/1.0.0":{"dependencies":{"Sample.Main":"2.0.0"}},"Sample.Main/2.0.0":{"dependencies":{"Sample.Child":"1.0.0"}},"Sample.Child/1.0.0":{}}},
                 "libraries":{"App/1.0.0":{"type":"project"},"Sample.Main/2.0.0":{"type":"package"},"Sample.Child/1.0.0":{"type":"package"},"CacheOnly/1.0.0":{"type":"package"}}}
                """);
            string malformed = Write("Malformed.deps.json", "{\"targets\":true}");

            var inventory = NuGetInventory.Read([new("lock", locked), new("build", assets),
                new("deployed", runtime), new("broken", malformed)]);
            Assert.Null(NuGetInventory.Read(null));
            Assert.NotNull(inventory);
            Assert.Equal("partial", inventory.State);
            var lockPackages = inventory.Artifacts[0].Packages;
            Assert.Equal(3, lockPackages.Count);
            Assert.Contains(lockPackages, p => p.Id == "Sample.Child" && p.Version == "1.0.0-beta.2" && p.Relationship == "transitive");
            Assert.Contains(lockPackages, p => p.Id == "Sample.Main" && p.Relationship == "direct" && p.Dependencies.Single() == "Sample.Child");
            var buildPackage = Assert.Single(inventory.Artifacts[1].Packages);
            Assert.Equal("direct", buildPackage.Relationship);
            Assert.Equal("net10.0/win-x64", buildPackage.Target);
            var deployed = inventory.Artifacts[2].Packages;
            Assert.Equal(2, deployed.Count);
            Assert.Contains(deployed, p => p.Id == "Sample.Main" && p.Relationship == "direct");
            Assert.Contains(deployed, p => p.Id == "Sample.Child" && p.Relationship == "transitive");
            Assert.Equal("failed", inventory.Artifacts[3].State);
            Assert.Empty(inventory.Artifacts[3].Packages);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
