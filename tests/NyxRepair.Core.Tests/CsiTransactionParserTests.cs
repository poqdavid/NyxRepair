namespace NyxRepair.Core.Tests;

public class CsiTransactionParserTests
{
    private const string Guid = "{d16d444c-56d8-11d5-882d-0080c847b195}";

    private static string Prefix(string time, string level = "Info") => $"2026-01-05 {time}, {level,-21} CSI    ";

    private static string Op(int index, string kind, string name, string arch, string culture, string reference)
    {
        var cultureText = culture == "neutral" ? "neutral" : $"[l:{culture.Length}]'{culture}'";
        return $"  ({index})  {kind}:  tlc: [{name}, version 10.0.1.6, arch {arch}, culture {cultureText}]) ref: ( guid: {Guid} name: [l:{reference.Length}]'{reference}')";
    }

    private const string RefA = "Contoso-Package~31bf3856ad364e35~amd64~sv-SE~10.0.1.6.Contoso-Update";

    private static List<string> FailedLog(bool failureEndsTheList)
    {
        // A wrapped operation: the log breaks long lines and repeats only the time prefix.
        var wrapped = Op(1, "MarkUnstaged", "Contoso-Feature-Deployment", "amd64", "sv-SE", RefA);
        var cut = wrapped.Length - 30;

        var lines = new List<string>
        {
            Prefix("10:00:00") + "00000010 Performing 1 operations as follows:",
            "  (0)  LockComponentPath: flags: 0 comp: {l:16 b:0011}",
            Prefix("10:00:01") + "00000011 Begin scavenge",
            Prefix("10:00:02") + "00000012 Performing 3 operations as follows:",
            Op(0, "Unpin", "Contoso-Feature-Deployment", "amd64", "sv-SE", RefA),
            wrapped[..cut],
            Prefix("10:00:02") + wrapped[cut..],
            Op(2, "Unpin", "Contoso-Wow-Deployment", "Host=amd64 Guest=x86", "neutral", RefA),
        };

        if (!failureEndsTheList)
        {
            lines.Add(Prefix("10:00:03") + "00000013 The TLC [[l:20]'contoso..deployment'] was not pinned by this installer");
        }

        lines.Add(Prefix("10:00:03", "Error") + "00000014 (F) STATUS_SXS_ASSEMBLY_NOT_FOUND #1# from CCSDirectTransaction::OperateEnding at index 2 of 3 operations, disposition 2");
        return lines;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsTheLastDeploymentListAndItsFailure(bool failureEndsTheList)
    {
        var transaction = CsiTransactionParser.ReadLast(FailedLog(failureEndsTheList), "CBS.log");

        Assert.NotNull(transaction);
        Assert.Equal(3, transaction.Expected);
        Assert.True(transaction.Complete);
        Assert.True(transaction.Failed);
        Assert.Equal(2, transaction.FailedAtIndex);
        Assert.Contains("STATUS_SXS_ASSEMBLY_NOT_FOUND", transaction.FailureLine);
        Assert.Equal(new DateTime(2026, 1, 5, 10, 0, 2), transaction.Time);
    }

    [Fact]
    public void GluesWrappedOperationsBackTogether()
    {
        var transaction = CsiTransactionParser.ReadLast(FailedLog(false), "CBS.log")!;
        var op = transaction.Operations.Single(o => o.Index == 1);

        Assert.Equal("MarkUnstaged", op.Kind);
        Assert.Equal(RefA, op.Reference);
        Assert.Equal("sv-SE", op.Culture);
    }

    [Fact]
    public void ReadsWow64ArchAndNeutralCulture()
    {
        var op = CsiTransactionParser.ReadLast(FailedLog(false), "CBS.log")!.Operations.Single(o => o.Index == 2);

        Assert.Equal("Host=amd64 Guest=x86", op.Arch);
        Assert.Equal("neutral", op.Culture);
    }

    [Fact]
    public void IgnoresListsWithoutDeployments()
    {
        var lines = new[]
        {
            Prefix("10:00:00") + "00000010 Performing 1 operations as follows:",
            "  (0)  LockComponentPath: flags: 0 comp: {l:16 b:0011}",
            Prefix("10:00:01") + "00000011 Done",
        };

        Assert.Null(CsiTransactionParser.ReadLast(lines, "CBS.log"));
    }

    [Fact]
    public void AFailureOfAnotherSizeBelongsToAnotherList()
    {
        var lines = FailedLog(false);
        lines[^1] = lines[^1].Replace("of 3 operations", "of 7 operations", StringComparison.Ordinal);

        var transaction = CsiTransactionParser.ReadLast(lines, "CBS.log")!;

        Assert.False(transaction.Failed);
    }

    [Fact]
    public void RejectsAnOperationWhoseNameLengthIsWrong()
    {
        var text = Op(0, "Unpin", "Contoso-Feature-Deployment", "amd64", "sv-SE", RefA).Replace($"[l:{RefA.Length}]", "[l:3]", StringComparison.Ordinal);

        Assert.Empty(CsiTransactionParser.ParseOperations(text));
    }
}
