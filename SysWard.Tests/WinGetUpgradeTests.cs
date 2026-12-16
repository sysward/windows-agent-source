namespace SysWard.Tests;

public class WinGetUpgradeTests
{
    private static WinGetPackage Package(string id, string? candidate = null, string registration = "registration") =>
        new(id, new string('a', 64), "26.03.00.0", registration, "x64", candidate != null) { CandidateVersion = candidate };

    [Theory]
    [InlineData("7zip.7zip", "26.06", true)]
    [InlineData("Notepad++.Notepad++", "8.9.9.1", true)]
    [InlineData("Mozilla.Firefox", "160.0.1-beta+build.2", true)]
    [InlineData("7zip.7zip", "", false)]
    [InlineData("", "26.06", false)]
    [InlineData("7zip.7zip", "26.06 --override calc.exe", false)]
    [InlineData("7zip.7zip; calc", "26.06", false)]
    [InlineData("-Force", "26.06", false)]
    [InlineData("7zip.7zip", "-Version", false)]
    [InlineData("7zip.7zip", "26.06\n", false)]
    [InlineData("7zip.7zip\n", "26.06", false)]
    [InlineData("7zip.7zip", "26.06\r\n", false)]
    [InlineData("7zip.7zip", "$(calc)", false)]
    [InlineData("..\\evil", "1.0", false)]
    [InlineData("a/b", "1.0", false)]
    public void AcceptsOnlyStrictIdsAndVersions(string id, string version, bool valid) =>
        Assert.Equal(valid, WinGetInventory.ValidIdentity(id, version));

    [Fact]
    public void RejectsOverlongAndMissingIdentity()
    {
        Assert.False(WinGetInventory.ValidIdentity(new string('a', 129), "1.0"));
        Assert.False(WinGetInventory.ValidIdentity("a", new string('1', 129)));
        Assert.True(WinGetInventory.ValidIdentity(new string('a', 128), new string('1', 128)));
        Assert.False(WinGetInventory.ValidIdentity(null, "1.0"));
        Assert.False(WinGetInventory.ValidIdentity("a", null));
    }

    [Fact]
    public void ReportsACandidateOnlyForARealUpgrade()
    {
        Assert.Equal("26.06", WinGetInventory.SelectCandidate(true, "26.06", "26.03"));
        Assert.Null(WinGetInventory.SelectCandidate(false, "26.06", "26.03"));
        Assert.Null(WinGetInventory.SelectCandidate(true, null, "26.03"));
        Assert.Null(WinGetInventory.SelectCandidate(true, "26.03", "26.03"));
        Assert.Null(WinGetInventory.SelectCandidate(true, "26.06 && calc", "26.03"));
        Assert.Null(WinGetInventory.SelectCandidate(true, "", "26.03"));
    }

    [Fact]
    public void OmitsTheCandidateFromTheCheckInWhenThereIsNone()
    {
        string without = Newtonsoft.Json.JsonConvert.SerializeObject(Package("7zip.7zip"));
        string with = Newtonsoft.Json.JsonConvert.SerializeObject(Package("7zip.7zip", "26.06"));
        Assert.DoesNotContain("candidate_version", without);
        Assert.Contains("\"candidate_version\":\"26.06\"", with);
        Assert.Contains("\"has_update\":true", with);
    }

    [Fact]
    public void FindsAPackageByIdWithoutRegardToCaseAndRefusesAnAmbiguousOne()
    {
        var packages = new[] { Package("7zip.7zip", "26.06"), Package("PuTTY.PuTTY", "0.85.0.0") };
        Assert.Equal("7zip.7zip", WinGetInventory.FindPackage(packages, "7ZIP.7zip", out var error)?.Id);
        Assert.Null(error);

        Assert.Null(WinGetInventory.FindPackage(packages, "WinSCP.WinSCP", out error));
        Assert.Equal("WinGet package is no longer installed", error);

        var twice = new[] { Package("7zip.7zip", "26.06", "one"), Package("7ZIP.7ZIP", "26.06", "two") };
        Assert.Null(WinGetInventory.FindPackage(twice, "7zip.7zip", out error));
        Assert.Equal("WinGet package is installed more than once", error);
    }

    [Fact]
    public void LinksAPackageToAMachineRegistrationByProductCode()
    {
        var putty = new WindowsApplication("PuTTY release 0.84 (64-bit)", "Simon Tatham", "0.84.0.0", "machine", "", "x64",
            "{FEE89B49-1A47-476C-864C-1D5076FC2891}", "fee89b49-1a47-476c-864c-1d5076fc2891");
        var other = new WindowsApplication("Something else", null, "0.84.0.0", "machine", "", "x64", "{11111111-1111-1111-1111-111111111111}", null);
        var perUser = putty with { Scope = "user", Owner = new string('b', 64) };
        var codes = new List<string?> { "{01bf69b2-a358-43bb-8678-f9e3da1ea55f}", "{fee89b49-1a47-476c-864c-1d5076fc2891}", null, "" };

        Assert.Equal([putty], WinGetInventory.MatchByProductCode([putty, other], codes, "0.84.0.0"));
        Assert.Empty(WinGetInventory.MatchByProductCode([putty, other], codes, "0.85.0.0"));  // another version is registered
        Assert.Empty(WinGetInventory.MatchByProductCode([perUser, other], codes, "0.84.0.0")); // a per-user installation
        Assert.Empty(WinGetInventory.MatchByProductCode([putty], [], "0.84.0.0"));
        Assert.Empty(WinGetInventory.MatchByProductCode([putty], null, "0.84.0.0"));
    }

    [Fact]
    public void ReadsTheLastJsonLineOfAScript()
    {
        var ok = WinGetInventory.ParseResult("noise from an installer\r\n{\"status\":\"Ok\",\"installer\":0}\r\n");
        Assert.Equal("Ok", ok?.Status);
        var compared = WinGetInventory.ParseResult("{\"status\":\"Compared\",\"compare\":\"Lesser\"}");
        Assert.Equal("Lesser", compared?.Compare);
        var large = WinGetInventory.ParseResult("{\"status\":\"InstallError\",\"installer\":2147944003}");
        Assert.Equal(2147944003, large?.Installer);
        Assert.Null(WinGetInventory.ParseResult(""));
        Assert.Null(WinGetInventory.ParseResult("no json here"));
        Assert.Null(WinGetInventory.ParseResult("{not json}"));
        Assert.Null(WinGetInventory.ParseResult("{\"compare\":\"Equal\"}"));
    }

    [Theory]
    [InlineData("{\"status\":\"Ok\",\"installer\":0}", null)]
    [InlineData("{\"status\":\"Compared\",\"compare\":\"Equal\"}", null)]
    [InlineData("{\"status\":\"Compared\",\"compare\":\"Greater\"}", WinGetInventory.NoLongerOffered)]
    [InlineData("{\"status\":\"Compared\",\"compare\":\"Unknown\"}", WinGetInventory.NoLongerOffered)]
    [InlineData("{\"status\":\"SourceGone\"}", "The WinGet source of this package is no longer configured")]
    [InlineData("{\"status\":\"NotInstalled\"}", "WinGet package is no longer installed")]
    [InlineData("{\"status\":\"NoApplicableUpgrade\"}", "WinGet found no applicable upgrade for the selected version")]
    [InlineData("{\"status\":\"InstallError\",\"installer\":1603}", "The package installer failed (exit code 1603)")]
    [InlineData("{\"status\":\"DownloadError\"}", "WinGet could not download the package")]
    [InlineData("{\"status\":\"BlockedByPolicy\"}", "WinGet upgrades are blocked by policy on this host")]
    [InlineData("{\"status\":\"Exception\",\"exception\":\"InvalidVersionException\"}", WinGetInventory.NoLongerOffered)]
    [InlineData("{\"status\":\"Exception\",\"exception\":\"NoPackageFoundException\"}", WinGetInventory.NoLongerOffered)]
    [InlineData("{\"status\":\"Exception\",\"exception\":\"C:\\\\Users\\\\someone\\\\secret.txt was not found\"}", "WinGet upgrade failed")]
    [InlineData("{\"status\":\"https://private.example/feed returned 401\"}", "WinGet upgrade failed")]
    public void ReportsOnlyFixedMessages(string scriptOutput, string? expected)
    {
        var result = WinGetInventory.ParseResult(scriptOutput);
        Assert.NotNull(result);
        Assert.Equal(expected, WinGetInventory.UpgradeFailure(result!));
    }

    [Theory]
    [InlineData("", "26.06")]
    [InlineData("7zip.7zip", "")]
    [InlineData("7zip.7zip; calc", "26.06")]
    [InlineData("7zip.7zip", "26.06 --override x")]
    public void RefusesAnInvalidJobBeforeTouchingTheHost(string id, string version)
    {
        Assert.False(WinGetInventory.Upgrade(id, version, new string('a', 64), out var error));
        Assert.Equal("Invalid WinGet package ID or version", error);
    }

    [Fact]
    public void RoutesAWinGetJobToTheWinGetUpgrade()
    {
        // The version is refused before WinGet, Chocolatey or Windows Update
        // is touched, with the WinGet upgrade's own text: the job took the
        // winget/ branch of the dispatch. Any other branch answers otherwise.
        var jobs = JobEngine.ParseJobs("[{\"job_id\":7,\"job_type\":\"upgrade-package\",\"package_name\":\"winget/7zip.7zip\",\"package_version\":\"26.06 --override x\"}]");
        var job = Assert.Single(jobs);
        Assert.Equal("winget/7zip.7zip", job.PackageName);

        Assert.False(JobEngine.Execute(job, out var error));
        Assert.Equal("Invalid WinGet package ID or version", error);
    }

    [Fact]
    public void ForwardsOnlyItsOwnFailureMessages()
    {
        Assert.Equal(WinGetInventory.NoLongerOffered,
            WinGetInventory.FailureMessage(new WinGetInventory.UpgradeRefused(WinGetInventory.NoLongerOffered)));
        // The runtime throws these types too, with text of its own.
        foreach (Exception ex in new Exception[]
        {
            new InvalidOperationException(@"C:\Users\someone\feed.json is in use"),
            new InvalidDataException("https://private.example/feed"),
            new TimeoutException("\\\\fileserver\\share timed out"),
            new System.ComponentModel.Win32Exception(5)
        })
            Assert.Equal("WinGet upgrade failed", WinGetInventory.FailureMessage(ex));
    }

    [Fact]
    public void DoesNotWaitForAProgramThatOutlivesTheScript()
    {
        // cmd prints a line, starts ping in the background and exits. ping
        // inherits both output pipes and keeps them open for about 20 seconds.
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            Arguments = "/d /c \"echo first& start /b ping -n 20 127.0.0.1 >nul\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = WinGetInventory.RunProcess(start, 15_000, killOnTimeout: true, drainMs: 1_000);
        clock.Stop();

        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("first", result.Output);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"waited {clock.Elapsed.TotalSeconds:F1} s for the pipes to close");
    }

    [Fact]
    public void ReadsAllOutputOfAScriptThatEndsNormally()
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            Arguments = "/d /c \"(for /l %i in (1,1,2000) do @echo line %i) & echo problem 1>&2 & exit /b 3\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        var result = WinGetInventory.RunProcess(start, 30_000, killOnTimeout: true, drainMs: 5_000);

        Assert.False(result.TimedOut);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal(2000, result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.EndsWith("line 2000", result.Output.TrimEnd());
        Assert.Contains("problem", result.Diagnostics);
        Assert.False(result.Overflowed);
    }

    // What is kept of a stream is bounded. The rest
    // is still read, so the script ends as it would have, and the result
    // says that it is not whole.
    [Fact]
    public void KeepsNoMoreOfAStreamThanTheLimitAndSaysSo()
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            Arguments = "/d /c \"(for /l %i in (1,1,2000) do @echo line %i) & exit /b 3\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        var result = WinGetInventory.RunProcess(start, 30_000, killOnTimeout: true, drainMs: 5_000, maxChars: 100);

        Assert.False(result.TimedOut);
        Assert.Equal(3, result.ExitCode);
        Assert.True(result.Overflowed);
        Assert.Equal(100, result.Output.Length);
        Assert.StartsWith("line 1", result.Output);
    }

    // The job names the source its version was
    // offered from, and the agent runs it from that source or not at all.
    [Fact]
    public void ReadsTheApprovedSourceOfAJob()
    {
        string source = new string('a', 64);
        var job = Assert.Single(JobEngine.ParseJobs(
            "[{\"job_id\":7,\"job_type\":\"upgrade-package\",\"package_name\":\"winget/7zip.7zip\",\"package_version\":\"26.06\",\"package_source\":\"" + source + "\"}]"));
        Assert.Equal(source, job.PackageSource);

        // A server from before the field sends none.
        var old = Assert.Single(JobEngine.ParseJobs(
            "[{\"job_id\":7,\"job_type\":\"upgrade-package\",\"package_name\":\"winget/7zip.7zip\",\"package_version\":\"26.06\"}]"));
        Assert.True(string.IsNullOrEmpty(old.PackageSource));
    }

    [Theory]
    [InlineData("not-a-fingerprint")]
    [InlineData("ABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABAB")]
    [InlineData("abababababababababababababababababababababababababababababababab; calc")]
    public void RefusesAnInvalidSourceBeforeTouchingTheHost(string source)
    {
        Assert.False(WinGetInventory.Upgrade("7zip.7zip", "26.06", source, out var error));
        Assert.Equal(WinGetInventory.InvalidSource, error);
    }

    [Fact]
    public void RunsAJobOnlyFromTheSourceItWasApprovedFor()
    {
        string approved = new string('a', 64), mirror = new string('b', 64);
        Assert.True(WinGetInventory.SourceApproved(approved, approved));
        Assert.False(WinGetInventory.SourceApproved(approved, mirror));
        Assert.False(WinGetInventory.SourceApproved(approved, approved.ToUpperInvariant()));
        // No source named: the job was approved for none.
        Assert.False(WinGetInventory.SourceApproved(null, mirror));
        Assert.False(WinGetInventory.SourceApproved("", mirror));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void RefusesAJobThatNamesNoSourceBeforeTouchingTheHost(string? source)
    {
        Assert.False(WinGetInventory.Upgrade("7zip.7zip", "26.06", source, out var error));
        Assert.Equal(WinGetInventory.MissingSource, error);
    }
}
