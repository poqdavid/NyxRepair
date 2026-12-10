namespace NyxRepair.Core.Tests;

public class LogParserTests
{
    private const string Older = "amd64_contoso-tools_31bf3856ad364e35_10.0.1.50_none_0123456789abcdef";
    private const string Base = "amd64_contoso-tools_31bf3856ad364e35_10.0.1.6_none_fedcba9876543210";

    private static string Line(string time, string tried) =>
        $"2026-01-05 {time}, Error                 CBS    Hydration: Could not find a path to hydrate file perf_test.dll to Contoso-Tools, version 10.0.1.100, arch amd64, versionScope: 1, Tried previous component(s): {tried}";

    [Fact]
    public void ParsesAHydrationFailure()
    {
        var failures = new Dictionary<string, HydrationFailure>();
        HydrationLogParser.Parse([Line("11:00:00", $"{Older}, {Base}")], "CBS.log", failures);

        var failure = Assert.Single(failures.Values);
        Assert.Equal("perf_test.dll", failure.File);
        Assert.Equal("Contoso-Tools", failure.ComponentName);
        Assert.Equal("10.0.1.100", failure.Version);
        Assert.Equal("amd64", failure.Arch);
        Assert.Equal(new[] { Older, Base }, failure.Tried);
    }

    [Fact]
    public void CountsRepeatsOnceAndKeepsTheNewestTime()
    {
        var failures = new Dictionary<string, HydrationFailure>();
        HydrationLogParser.Parse([Line("11:00:00", $"{Older}, {Base}"), Line("12:30:00", $"{Base}, {Older}")], "CBS.log", failures);

        var failure = Assert.Single(failures.Values);
        Assert.Equal(2, failure.Count);
        Assert.Equal(new DateTime(2026, 1, 5, 12, 30, 0), failure.LastSeen);
    }

    [Fact]
    public void ReadsTheLineTime()
    {
        Assert.Equal(new DateTime(2026, 12, 1, 2, 29, 23), CbsLogs.LineTime("2026-12-01 02:29:23, Info    CBS    text"));
        Assert.Null(CbsLogs.LineTime("  (0)  Unpin:"));
    }

    [Fact]
    public void ParsesDismFields()
    {
        const string output = "Component Store Cleanup Recommended : Yes\r\nNumber of Reclaimable Packages : 3\r\n";

        Assert.Equal("Yes", Dism.Field(output, "Component Store Cleanup Recommended"));
        Assert.Equal("3", Dism.Field(output, "number of reclaimable packages"));
        Assert.Null(Dism.Field(output, "Missing"));
    }

    [Fact]
    public void ParsesMountedImages()
    {
        const string output = """
            Mounted images:

            Mount Dir : C:\ProgramData\NyxRepair\work\mount-1
            Image File : C:\x\a.wim
            Image Index : 1
            Mounted Read/Write : No
            Status : Ok

            Mount Dir : C:\mnt\b
            Image File : C:\x\b.wim
            Image Index : 1
            Mounted Read/Write : Yes
            Status : Needs Remount

            The operation completed successfully.
            """;

        var mounts = Checks.ImageMountsCheck.Parse(output);

        Assert.Equal(2, mounts.Count);
        Assert.Equal(@"C:\ProgramData\NyxRepair\work\mount-1", mounts[0].MountDir);
        Assert.Equal("Ok", mounts[0].Status);
        Assert.Equal("Needs Remount", mounts[1].Status);
        Assert.Equal(@"C:\x\b.wim", mounts[1].ImageFile);
    }
}
