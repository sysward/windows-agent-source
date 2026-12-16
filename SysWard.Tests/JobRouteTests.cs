namespace SysWard.Tests;

public class JobRouteTests
{
    private static Job NewJob(string type, string package = "", string version = "") =>
        new() { JobId = 7, JobType = type, PackageName = package, PackageVersion = version };

    [Theory]
    [InlineData("upgrade-package", "choco/git", nameof(JobRoute.ChocolateyUpgrade))]
    [InlineData("upgrade-package", "winget/7zip.7zip", nameof(JobRoute.WinGetUpgrade))]
    [InlineData("upgrade-package", "KB5031234", nameof(JobRoute.WindowsUpdateUpgrade))]
    [InlineData("upgrade-package", "", nameof(JobRoute.WindowsUpdateUpgrade))]
    // A prefix is matched exactly: any other spelling is a Windows Update name.
    [InlineData("upgrade-package", "CHOCO/git", nameof(JobRoute.WindowsUpdateUpgrade))]
    [InlineData("upgrade-package", "WinGet/7zip.7zip", nameof(JobRoute.WindowsUpdateUpgrade))]
    [InlineData("upgrade-package", " winget/7zip.7zip", nameof(JobRoute.WindowsUpdateUpgrade))]
    [InlineData("Upgrade-Package", "winget/7zip.7zip", nameof(JobRoute.WinGetUpgrade))]
    [InlineData("hold-package", "KB5031234", nameof(JobRoute.Hold))]
    [InlineData("unhold-package", "KB5031234", nameof(JobRoute.Unhold))]
    [InlineData("install-all-updates", "", nameof(JobRoute.InstallAllUpdates))]
    [InlineData("install-security-updates", "", nameof(JobRoute.InstallSecurityUpdates))]
    [InlineData("reboot", "", nameof(JobRoute.Reboot))]
    [InlineData("REBOOT", "", nameof(JobRoute.Reboot))]
    // Only an upgrade reads the package name.
    [InlineData("hold-package", "winget/7zip.7zip", nameof(JobRoute.Hold))]
    [InlineData("reboot", "choco/git", nameof(JobRoute.Reboot))]
    [InlineData("", "", nameof(JobRoute.Unknown))]
    [InlineData("run-script", "winget/7zip.7zip", nameof(JobRoute.Unknown))]
    [InlineData("upgrade-packages", "choco/git", nameof(JobRoute.Unknown))]
    public void NamesWhatAJobAsksFor(string type, string package, string expected) =>
        Assert.Equal(expected, JobEngine.Route(NewJob(type, package)).ToString());

    [Fact]
    public void RefusesAnUnknownJobTypeWithoutTouchingTheHost()
    {
        Assert.False(JobEngine.Execute(NewJob("run-script", "winget/7zip.7zip", "26.06"), out var error));
        Assert.Equal("Unknown job type: run-script", error);
    }

    [Fact]
    public void RoutesAChocolateyJobToTheChocolateyUpgrade()
    {
        // The version is refused before Chocolatey is touched, with the
        // Chocolatey upgrade's own text. Any other branch answers otherwise.
        Assert.False(JobEngine.Execute(NewJob("upgrade-package", "choco/git", "2.50.0 --force"), out var error));
        Assert.Equal("Invalid Chocolatey package ID or version", error);
    }
}
