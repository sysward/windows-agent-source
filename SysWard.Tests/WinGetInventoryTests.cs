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
}
