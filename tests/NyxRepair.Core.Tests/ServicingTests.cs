using NyxRepair.Core.Checks;
using NyxRepair.Core.Fixes;

namespace NyxRepair.Core.Tests;

public class ServicingTests
{
    [Fact]
    public void ParsesKeyforms()
    {
        var keyform = Keyform.TryParse("amd64_contoso-widget_31bf3856ad364e35_10.0.1.50_sv-se_0123456789abcdef");

        Assert.NotNull(keyform);
        Assert.Equal("amd64_contoso-widget_31bf3856ad364e35_", keyform.Prefix);
        Assert.Equal("10.0.1.50", keyform.VersionText);
        Assert.Equal(new Version(10, 0, 1, 50), keyform.Version);
        Assert.Equal("sv-se", keyform.Culture);
        Assert.Equal("amd64_contoso-widget_31bf3856ad364e35_|sv-se", keyform.Stem);
        Assert.Null(Keyform.TryParse("not a component folder"));
    }

    [Fact]
    public void ShortenedNamesKeepTheirStem()
    {
        var a = Keyform.TryParse("wow64_contoso-w..nt-deployment_31bf3856ad364e35_10.0.1.6_none_0123456789abcdef")!;
        var b = Keyform.TryParse("wow64_contoso-w..nt-deployment_31bf3856ad364e35_10.0.1.1746_none_fedcba9876543210")!;

        Assert.Equal(a.Stem, b.Stem);
        Assert.True(b.Version > a.Version);
    }

    [Fact]
    public void FindsTheTrailingHash()
    {
        Assert.Equal("0123456789abcdef", Keyform.HashOf("contoso-w..deployment_31bf3856ad364e35_10.0.1.6_0123456789ABCDEF"));
        Assert.Null(Keyform.HashOf("no-hash-here"));
    }

    [Fact]
    public void SplitsAReferenceIntoItsPackage()
    {
        Assert.Equal(
            "Contoso-Package~31bf3856ad364e35~amd64~sv-SE~10.0.1.1746",
            CbsRegistry.PackageFromReference("Contoso-Package~31bf3856ad364e35~amd64~sv-SE~10.0.1.1746.Contoso-Update"));
        Assert.Null(CbsRegistry.PackageFromReference("not a reference"));
    }

    [Fact]
    public void ExplainsErrorCodes()
    {
        Assert.Equal("PSFX_E_REBASE_HYDRATION_CANDIDATES_MISSING", ErrorCatalog.Find(0x800F0993)!.Name);
        Assert.Equal(0x800F0993u, ErrorCatalog.TryParse("failed with error 0x800f0993: update"));
        Assert.Null(ErrorCatalog.TryParse("no code"));
        Assert.Equal(0x800736B3u, ErrorCatalog.FindByName("STATUS_SXS_ASSEMBLY_NOT_FOUND")!.Code);
        Assert.StartsWith("0x12345678", ErrorCatalog.Describe(0x12345678), StringComparison.Ordinal);
    }

    [Fact]
    public void ComputesTheStandardCrc32()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute("123456789"u8));
    }

    [Fact]
    public void RecognisesStoreDeltaForms()
    {
        var delta = new byte[] { (byte)'P', (byte)'A', (byte)'3', (byte)'0', 1, 2, 3, 4, 5 };
        var stored = DeltaEngine.StoreForm(delta);

        Assert.True(DeltaEngine.IsDelta(delta));
        Assert.True(DeltaEngine.HasCrcPrefix(stored));
        Assert.Equal(delta, DeltaEngine.DeltaBody(stored));
        Assert.Equal(stored, DeltaEngine.StoreForm(stored));
    }

    [Fact]
    public void DecodesDeploymentMarks()
    {
        const string reference = "Contoso-Package~31bf3856ad364e35~amd64~~10.0.1.6.Contoso";
        var data = BitConverter.GetBytes((long)reference.Length).Concat(System.Text.Encoding.ASCII.GetBytes(reference)).ToArray();

        Assert.Equal(reference, DeploymentMarks.DecodeReference(data));
        Assert.Null(DeploymentMarks.DecodeReference(data[..^1]));
    }

    [Fact]
    public void ParsesAppIds()
    {
        var appid = System.Text.Encoding.ASCII.GetBytes("Contoso-Feature-Deployment, Culture=sv-SE, Version=10.0.1.6, PublicKeyToken=31bf3856ad364e35, ProcessorArchitecture=amd64, versionScope=NonSxS\0");
        var identity = DeploymentMarks.ParseAppId(appid)!;

        Assert.Equal("contoso-feature-deployment|10.0.1.6|amd64|sv-se", identity.Key);

        var neutral = DeploymentMarks.ParseAppId(System.Text.Encoding.ASCII.GetBytes("Contoso-Core, Version=10.0.1.6, ProcessorArchitecture=wow64"))!;
        Assert.Equal("neutral", neutral.Culture);
    }

    [Fact]
    public void FindsWow64DeploymentRecords()
    {
        var index = new Dictionary<string, string>
        {
            [DeploymentIdentity.KeyOf("Contoso-Wow-Deployment", "10.0.1.6", "wow64", "neutral")] = "contoso-w..deployment_31bf3856ad364e35_10.0.1.6_0123456789abcdef",
        };
        var op = new CsiOperation(2, "Unpin", "Contoso-Wow-Deployment", "10.0.1.6", "Host=amd64 Guest=x86", "neutral", "ref");

        Assert.Equal("contoso-w..deployment_31bf3856ad364e35_10.0.1.6_0123456789abcdef", FailedTransactionCheck.FindRecordKey(index, op));
    }

    [Fact]
    public void FindsGuestDeploymentRecordsOnOtherHosts()
    {
        var index = new Dictionary<string, string>
        {
            [DeploymentIdentity.KeyOf("Contoso-Wow-Deployment", "10.0.1.6", "arm64.x86", "neutral")] = "contoso-w..deployment_31bf3856ad364e35_10.0.1.6_0123456789abcdef",
        };
        var op = new CsiOperation(2, "Unpin", "Contoso-Wow-Deployment", "10.0.1.6", "Host=arm64 Guest=x86", "neutral", "ref");

        Assert.Equal("contoso-w..deployment_31bf3856ad364e35_10.0.1.6_0123456789abcdef", FailedTransactionCheck.FindRecordKey(index, op));
    }

    [Fact]
    public void KeepsWow64ExactOnX64AndTriesEveryNameElsewhere()
    {
        Assert.Equal(new[] { "wow64" }, ComponentNames.StoreArchCandidates("Host=amd64 Guest=x86"));
        Assert.Equal(new[] { "wow64", "arm64.x86", "x86" }, ComponentNames.StoreArchCandidates("Host=arm64 Guest=x86"));
        Assert.Equal(new[] { "arm64.amd64", "amd64" }, ComponentNames.StoreArchCandidates("Host=arm64 Guest=amd64"));
        Assert.Equal(new[] { "arm64" }, ComponentNames.StoreArchCandidates("arm64"));
        Assert.Equal(3, ComponentNames.KeyformPrefixes("Contoso-Short", "Host=arm64 Guest=x86", "10.0.1.6", "neutral").Count);
    }

    [Fact]
    public void BuildsKeyformPrefixesFromLoggedIdentities()
    {
        var longName = new string('a', 19) + "WXYZ" + new string('b', 19);

        Assert.Equal("contoso-short", ComponentNames.ShortName("Contoso-Short"));
        Assert.Equal(new string('a', 19) + ".." + new string('b', 19), ComponentNames.ShortName(longName));
        Assert.Equal("wow64", ComponentNames.StoreArch("Host=amd64 Guest=x86"));
        Assert.Equal(
            "amd64_contoso-short_31bf3856ad364e35_10.0.1.6_en-us_",
            ComponentNames.KeyformPrefix("Contoso-Short", "amd64", "10.0.1.6", "en-US"));
        Assert.Equal(
            "amd64_contoso-short_31bf3856ad364e35_10.0.1.6_none_",
            ComponentNames.KeyformPrefix("Contoso-Short", "amd64", "10.0.1.6", "neutral"));
    }

    [Fact]
    public void TellsManifestsFromOtherFiles()
    {
        Assert.True(ManifestRestorer.LooksLikeManifest("DCM\u0001PA30xxxx"u8.ToArray()));
        Assert.True(ManifestRestorer.LooksLikeManifest("<?xml version=\"1.0\"?>"u8.ToArray()));
        Assert.True(ManifestRestorer.LooksLikeManifest([0xEF, 0xBB, 0xBF, .. "<?xml version"u8.ToArray()]));
        Assert.False(ManifestRestorer.LooksLikeManifest("MZ\u0090\u0000binary"u8.ToArray()));
    }

    [Fact]
    public void CollectsFixDataFromSingleItemsAndLists()
    {
        Finding Make(object data) => new() { CheckId = "c", Key = Guid.NewGuid().ToString(), Severity = Severity.Error, Title = "t", FixData = data };
        var findings = new[]
        {
            Make(new ReofferFlag("LCUReoffer")),
            Make(new List<ReofferFlag> { new("DeepReoffer"), new("Other") }),
            Make("unrelated"),
        };

        Assert.Equal(new[] { "LCUReoffer", "DeepReoffer", "Other" }, findings.Items<ReofferFlag>().Select(f => f.Name));
    }
}
