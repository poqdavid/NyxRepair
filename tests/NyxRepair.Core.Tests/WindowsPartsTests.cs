namespace NyxRepair.Core.Tests;

public sealed class WindowsPartsTests
{
    [Fact]
    public void ReadsLanguageCapabilitiesAndSkipsFonts()
    {
        var speech = WindowsParts.ParseLanguageCapability("Language.Speech~~~de-DE~0.0.1.0");
        Assert.NotNull(speech);
        Assert.Equal("Speech", speech.Feature);
        Assert.Equal("de-DE", speech.Culture);

        Assert.Null(WindowsParts.ParseLanguageCapability("Language.Fonts.Jpan~~~und-JPAN~0.0.1.0"));
        Assert.Null(WindowsParts.ParseLanguageCapability("OpenSSH.Client~~~~0.0.1.0"));
    }

    [Fact]
    public void ReadsLanguagePackCulture()
    {
        Assert.Equal("sv-SE", WindowsParts.LanguagePackCulture("Microsoft-Windows-Client-LanguagePack-Package~31bf3856ad364e35~amd64~sv-SE~10.0.26100.1"));
        Assert.Null(WindowsParts.LanguagePackCulture("Microsoft-Windows-Foundation-Package~31bf3856ad364e35~amd64~~10.0.26100.1"));
    }

    [Fact]
    public void ComparesLanguagesNotCultures()
    {
        // Language lists write Chinese as zh-Hans-CN where capabilities say zh-CN.
        Assert.Equal(WindowsParts.LanguageOf("zh-Hans-CN"), WindowsParts.LanguageOf("zh-CN"));
        Assert.Equal("en", WindowsParts.LanguageOf("EN-gb"));
    }

    [Fact]
    public void CountsOnlyStatusesThatMeanMissingParts()
    {
        Assert.Empty(WindowsParts.MissingPartStatuses("Ok"));
        Assert.Empty(WindowsParts.MissingPartStatuses("Disabled, LicenseIssue"));
        Assert.Equal(new[] { "Modified" }, WindowsParts.MissingPartStatuses("Modified, Tampered"));
    }

    [Fact]
    public void ReadsManifestDependenciesAndMatchesInstalledVersions()
    {
        const string manifest = """
            <?xml version="1.0" encoding="utf-8"?>
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
              <Dependencies>
                <TargetDeviceFamily Name="Windows.Universal" MinVersion="10.0.17763.0" MaxVersionTested="10.0.22000.0" />
                <PackageDependency Name="Microsoft.VCLibs.140.00" MinVersion="14.0.30704.0" Publisher="CN=Microsoft Corporation" />
                <PackageDependency Name="Microsoft.UI.Xaml.2.8" MinVersion="8.2310.30001.0" Publisher="CN=Microsoft Corporation" />
              </Dependencies>
            </Package>
            """;

        var dependencies = WindowsParts.ParseDependencies(manifest);
        Assert.Equal(new[] { "Microsoft.VCLibs.140.00", "Microsoft.UI.Xaml.2.8" }, dependencies.Select(d => d.Name));

        AppPackage[] installed =
        [
            new("Microsoft.VCLibs.140.00", "Microsoft.VCLibs.140.00_14.0.33519.0_x64__8wekyb3d8bbwe", new Version(14, 0, 33519, 0), "Store", true, "Ok", @"C:\Program Files\WindowsApps\x"),
            new("Microsoft.UI.Xaml.2.8", "Microsoft.UI.Xaml.2.8_8.2306.22001.0_x64__8wekyb3d8bbwe", new Version(8, 2306, 22001, 0), "Store", true, "Ok", @"C:\Program Files\WindowsApps\y"),
        ];

        Assert.True(WindowsParts.IsSatisfied(dependencies[0], installed));

        // Installed, but older than the app asks for.
        Assert.False(WindowsParts.IsSatisfied(dependencies[1], installed));
    }
}
