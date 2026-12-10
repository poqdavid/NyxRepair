namespace NyxRepair.Core.Servicing;

/// <summary>
/// A file CBS could not build because it had the forward delta for the new version but no
/// older copy in WinSxS to apply it to (0x800f0993, PSFX_E_REBASE_HYDRATION_CANDIDATES_MISSING).
/// </summary>
public sealed class HydrationFailure
{
    public required string File { get; init; }

    public required string ComponentName { get; init; }

    public required string Version { get; init; }

    public required string Arch { get; init; }

    /// <summary>The component folders CBS tried as a starting point.</summary>
    public required IReadOnlyList<string> Tried { get; init; }

    public DateTime? LastSeen { get; set; }

    public string LastLog { get; set; } = "";

    public int Count { get; set; } = 1;
}

public static partial class HydrationLogParser
{
    public const string Marker = "Could not find a path to hydrate";

    /// <summary>
    /// Adds every hydration failure in the lines to <paramref name="into"/>. The same failure
    /// is logged once per attempt and the tried list order varies, so failures are keyed on
    /// the file plus the sorted list and only the newest time is kept.
    /// </summary>
    public static void Parse(IEnumerable<string> lines, string logName, IDictionary<string, HydrationFailure> into)
    {
        foreach (var line in lines)
        {
            if (!line.Contains(Marker, StringComparison.Ordinal))
            {
                continue;
            }

            var m = FailurePattern().Match(line);
            if (!m.Success)
            {
                continue;
            }

            var tried = m.Groups["tried"].Value.Trim()
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            var key = m.Groups["file"].Value + "|" + string.Join(",", tried.OrderBy(t => t, StringComparer.OrdinalIgnoreCase));
            var when = CbsLogs.LineTime(line);

            if (into.TryGetValue(key, out var existing))
            {
                existing.Count++;
                if (when > existing.LastSeen)
                {
                    existing.LastSeen = when;
                    existing.LastLog = logName;
                }

                continue;
            }

            into[key] = new HydrationFailure
            {
                File = m.Groups["file"].Value,
                ComponentName = m.Groups["name"].Value.Trim(),
                Version = m.Groups["version"].Value,
                Arch = m.Groups["arch"].Value.Trim(),
                Tried = tried,
                LastSeen = when,
                LastLog = logName,
            };
        }
    }

    [GeneratedRegex(@"Could not find a path to hydrate file (?<file>\S+) to (?<name>[^,]+), version (?<version>[\d.]+), arch (?<arch>[^,]+),.*Tried previous component\(s\): (?<tried>.+)$")]
    private static partial Regex FailurePattern();
}
