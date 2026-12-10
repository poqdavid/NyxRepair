namespace NyxRepair.Core.Servicing;

public sealed record CsiOperation(int Index, string Kind, string Name, string Version, string Arch, string Culture, string Reference);

/// <summary>One "Performing N operations as follows" list from CBS.log and how it ended.</summary>
public sealed class CsiTransaction
{
    public required string SourceFile { get; init; }

    public DateTime? Time { get; init; }

    public required int Expected { get; init; }

    public required IReadOnlyList<CsiOperation> Operations { get; init; }

    /// <summary>Set when CSI logged "... at index N of M operations" for this list.</summary>
    public int? FailedAtIndex { get; set; }

    public string? FailureLine { get; set; }

    public bool Failed => FailedAtIndex.HasValue;

    public bool Complete => Operations.Count == Expected;
}

/// <summary>
/// Reads the operation lists CSI logs before committing a transaction. When a commit fails,
/// CSI names the index of the operation that failed, and the list says what that was.
/// </summary>
public static partial class CsiTransactionParser
{
    /// <summary>The last list that names deployments, and whether it failed.</summary>
    public static CsiTransaction? ReadLast(IEnumerable<string> lines, string sourceFile)
    {
        CsiTransaction? last = null;
        StringBuilder? block = null;
        var expected = 0;
        DateTime? blockTime = null;

        void Close()
        {
            if (block is null)
            {
                return;
            }

            var text = block.ToString();
            block = null;

            // Scavenges log the same header for a single operation that names no deployment.
            if (!text.Contains("tlc: [", StringComparison.Ordinal))
            {
                return;
            }

            last = new CsiTransaction
            {
                SourceFile = sourceFile,
                Time = blockTime,
                Expected = expected,
                Operations = ParseOperations(text),
            };
        }

        // After a list, CSI reports a failed commit with the failing index and the size of
        // the list, which ties the failure to the list it belongs to. That line can also be
        // the one that ends the list.
        void CheckFailure(string line)
        {
            if (last is null || last.Failed || !line.Contains("operations", StringComparison.Ordinal))
            {
                return;
            }

            var failure = FailurePattern().Match(line);
            if (failure.Success && int.Parse(failure.Groups[2].Value, CultureInfo.InvariantCulture) == last.Expected)
            {
                last.FailedAtIndex = int.Parse(failure.Groups[1].Value, CultureInfo.InvariantCulture);
                last.FailureLine = line.Trim();
            }
        }

        foreach (var line in lines)
        {
            if (line.Contains("operations as follows:", StringComparison.Ordinal))
            {
                var header = HeaderPattern().Match(line);
                if (header.Success)
                {
                    Close();
                    block = new StringBuilder();
                    expected = int.Parse(header.Groups[1].Value, CultureInfo.InvariantCulture);
                    blockTime = CbsLogs.LineTime(line);
                    continue;
                }
            }

            if (block is null)
            {
                CheckFailure(line);
                continue;
            }

            var prefix = CsiPrefixPattern().Match(line);
            if (prefix.Success)
            {
                var rest = line[prefix.Length..];

                // A new numbered CSI message ends the list. Long operations are wrapped onto
                // lines that carry only the timestamp prefix, so those are glued back on.
                if (NewMessagePattern().IsMatch(rest))
                {
                    Close();
                    CheckFailure(line);
                    continue;
                }

                block.Append(rest);
            }
            else if (line.StartsWith("  (", StringComparison.Ordinal))
            {
                block.Append('\n').Append(line);
            }
            else if (DatePattern().IsMatch(line))
            {
                Close();
                CheckFailure(line);
            }
            else
            {
                block.Append(line);
            }
        }

        Close();
        return last;
    }

    internal static IReadOnlyList<CsiOperation> ParseOperations(string text)
    {
        var list = new List<CsiOperation>();
        foreach (Match m in OperationPattern().Matches(text))
        {
            // The log gives each name's length, which catches a line glued in the wrong place.
            var reference = m.Groups["ref"].Value;
            if (int.Parse(m.Groups["reflen"].Value, CultureInfo.InvariantCulture) != reference.Length)
            {
                continue;
            }

            list.Add(new CsiOperation(
                int.Parse(m.Groups["index"].Value, CultureInfo.InvariantCulture),
                m.Groups["kind"].Value,
                m.Groups["name"].Value,
                m.Groups["version"].Value,
                m.Groups["arch"].Value,
                NormalizeCulture(m.Groups["culture"].Value),
                reference));
        }

        return list;
    }

    /// <summary>Deployment records say "neutral" where the log may say nothing.</summary>
    internal static string NormalizeCulture(string culture) =>
        culture.Length == 0 || culture.Equals("none", StringComparison.OrdinalIgnoreCase) ? "neutral" : culture;

    [GeneratedRegex(@"Performing (\d+) operations as follows:")]
    private static partial Regex HeaderPattern();

    [GeneratedRegex(@"at index (\d+) of (\d+) operations")]
    private static partial Regex FailurePattern();

    [GeneratedRegex(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d, \w+\s+CSI    ")]
    private static partial Regex CsiPrefixPattern();

    [GeneratedRegex(@"^[0-9a-f]{8}[ @]")]
    private static partial Regex NewMessagePattern();

    [GeneratedRegex(@"^\d{4}-\d\d-\d\d")]
    private static partial Regex DatePattern();

    [GeneratedRegex(@"\((?<index>\d+)\)  (?<kind>\w+):  tlc: \[(?<name>.+?), version (?<version>[0-9.]+), arch (?<arch>[^,]+), culture (?:\[l:\d+\]')?(?<culture>[^'\]]*)'?\]\) ref: \( guid: \{[^}]+\} name: \[l:(?<reflen>\d+)\]'(?<ref>[^']*)'\)")]
    private static partial Regex OperationPattern();
}
