namespace SysWard.Tests;

public class WinGetInventoryTests
{
    [Fact]
    public void ChecksRegistered7ZipPublisherProductAndVersion()
    {
        var registered = new WindowsApplication("7-Zip 26.06 (x64 edition)", "Igor Pavlov",
            "26.06.00.0", "machine", "", "x64", "registration", null);

        Assert.True(WinGetInventory.MatchesKnownRegistration("7ZIP.7ZIP", registered, "26.06"));
        Assert.False(WinGetInventory.MatchesKnownRegistration("7ZIP.7ZIP", registered, "26.05"));
        Assert.False(WinGetInventory.MatchesKnownRegistration("7ZIP.7ZIP", registered with { Publisher = "Another publisher" }, "26.06"));
        Assert.False(WinGetInventory.MatchesKnownRegistration("7ZIP.7ZIP", registered with { Name = "7-Zip Portable 26.06" }, "26.06"));
    }

    [Fact]
    public void MatchesMainstreamFirefoxRegistration()
    {
        var registered = new WindowsApplication("Mozilla Firefox (x64 en-US)", "Mozilla",
            "160.0.1", "machine", "", "x64", "registration", null);

        Assert.True(WinGetInventory.MatchesKnownRegistration("MOZILLA.FIREFOX", registered, "160.0.1"));
        Assert.False(WinGetInventory.MatchesKnownRegistration("MOZILLA.FIREFOX",
            registered with { Name = "Mozilla Firefox ESR (x64 en-US)" }, "160.0.1"));
        Assert.False(WinGetInventory.MatchesKnownRegistration("MOZILLA.FIREFOX", registered, "159.0.1"));
    }


    private static readonly string Source = new('a', 64);

    private static WinGetInventory.CatalogPackage Row(string id, string name, string version, string? candidate = null,
        params string?[] codes) =>
        new(id, name, version, Source, candidate != null, candidate, [.. codes]);

    private static WindowsApplication App(string name, string version, string registration, string scope = "machine") =>
        new(name, "Publisher", version, scope, scope == "machine" ? "" : new string('b', 64), "x64", registration, null);

    [Fact]
    public void LinksAPackageToItsRegistrationByNameAndVersion()
    {
        var packages = WinGetInventory.LinkPackages(
            [Row("PuTTY.PuTTY", "PuTTY release 0.84 (64-bit)", "0.84.0.0", "0.85.0.0")],
            [App("PuTTY release 0.84 (64-bit)", "0.84.0.0", "{putty}"), App("Something else", "1.0", "{other}")]);

        var package = Assert.Single(packages);
        Assert.Equal("PuTTY.PuTTY", package.Id);
        Assert.Equal(Source, package.SourceId);
        Assert.Equal("0.84.0.0", package.Version);
        Assert.Equal("{putty}", package.RegistrationId);
        Assert.True(package.HasUpdate);
        Assert.Equal("0.85.0.0", package.CandidateVersion);
    }

    [Fact]
    public void LinksAPackageByProductCodeWhenTheNamesDiffer()
    {
        var packages = WinGetInventory.LinkPackages(
            [Row("WinSCP.WinSCP", "WinSCP", "6.5.3", "6.5.4", "{winscp}_is1", "{not-registered}")],
            [App("WinSCP 6.5.3", "6.5.3", "{winscp}_is1"), App("WinSCP 6.5.3", "6.5.3", "{winscp-user}", "user")]);

        var package = Assert.Single(packages);
        Assert.Equal("{winscp}_is1", package.RegistrationId);
        Assert.Equal("6.5.4", package.CandidateVersion);
    }

    [Fact]
    public void ReportsNoCandidateWithoutAnUpdate()
    {
        var package = Assert.Single(WinGetInventory.LinkPackages(
            [Row("PuTTY.PuTTY", "PuTTY", "0.84.0.0")], [App("PuTTY", "0.84.0.0", "{putty}")]));

        Assert.False(package.HasUpdate);
        Assert.Null(package.CandidateVersion);
    }

    [Fact]
    public void LeavesOutAPackageItCannotLinkToExactlyOneMachineRegistration()
    {
        var applications = new[]
        {
            App("PuTTY", "0.84.0.0", "{putty-one}"), App("PuTTY", "0.84.0.0", "{putty-two}"),
            App("Per-user tool", "1.0", "{user-tool}", "user")
        };

        Assert.Empty(WinGetInventory.LinkPackages(
            [
                Row("PuTTY.PuTTY", "PuTTY", "0.84.0.0", "0.85.0.0"),               // registered twice
                Row("Vendor.UserTool", "Per-user tool", "1.0", "1.1"),             // a per-user installation
                Row("Vendor.Unregistered", "Not registered", "1.0", "1.1"),        // no registration at all
                Row("Vendor.Tool; calc", "PuTTY", "0.84.0.0"),                      // not a catalog ID
                Row("Vendor.Tool", "", "1.0"), Row("Vendor.Tool", "Tool", "")
            ],
            applications));
        Assert.Empty(WinGetInventory.LinkPackages(
            [new WinGetInventory.CatalogPackage("Vendor.Tool", "PuTTY", "0.84.0.0", "not-a-fingerprint", false, null, null)],
            [App("PuTTY", "0.84.0.0", "{putty}")]));
    }

    [Fact]
    public void ReportsARepeatedRowOnce()
    {
        var row = Row("PuTTY.PuTTY", "PuTTY", "0.84.0.0", "0.85.0.0");

        var package = Assert.Single(WinGetInventory.LinkPackages([row, row], [App("PuTTY", "0.84.0.0", "{putty}")]));
        Assert.Equal("0.85.0.0", package.CandidateVersion);
    }

    [Fact]
    public void OffersNoUpgradeForAnIdInstalledMoreThanOnce()
    {
        var packages = WinGetInventory.LinkPackages(
            [
                Row("PuTTY.PuTTY", "PuTTY release 0.83", "0.83.0.0", "0.85.0.0"),
                Row("putty.putty", "PuTTY release 0.84", "0.84.0.0", "0.85.0.0"),
                Row("WinSCP.WinSCP", "WinSCP", "6.5.3", "6.5.4")
            ],
            [App("PuTTY release 0.83", "0.83.0.0", "{putty-83}"), App("PuTTY release 0.84", "0.84.0.0", "{putty-84}"),
             App("WinSCP", "6.5.3", "{winscp}")]);

        Assert.Equal(3, packages.Count);
        Assert.All(packages.Where(package => package.Id.Equals("PuTTY.PuTTY", StringComparison.OrdinalIgnoreCase)),
            package => Assert.Null(package.CandidateVersion));
        Assert.Equal("6.5.4", packages.Single(package => package.Id == "WinSCP.WinSCP").CandidateVersion);
    }
}
