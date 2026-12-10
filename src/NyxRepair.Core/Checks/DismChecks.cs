namespace NyxRepair.Core.Checks;

public sealed record MountedImage(string MountDir, string ImageFile, string Status);

public sealed class ImageMountsCheck : CheckBase
{
    public override string Id => "dism.mounts";

    public override string Title => "Leftover image mounts";

    public override string Description => "Lists WIM images DISM still has mounted. A mount left broken by a crash or a restart blocks later mounts and servicing operations.";

    public override CheckCategory Category => CheckCategory.System;

    public override async Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        RequireAdmin();
        var mounts = await ReadAsync(context, cancellationToken).ConfigureAwait(false);
        var findings = new List<Finding>();

        var broken = mounts.Where(m => !m.Status.Equals("Ok", StringComparison.OrdinalIgnoreCase)).ToList();
        if (broken.Count > 0)
        {
            findings.Add(Make(
                "broken",
                Severity.Warning,
                $"{broken.Count} image mount{(broken.Count == 1 ? " is" : "s are")} broken",
                "DISM can't use these any more and they block mounting the same images again. Cleaning up discards them; nothing in them is kept.",
                Limit(broken.Select(m => $"{m.MountDir}  [{m.Status}]  {m.ImageFile}")),
                FixIds.CleanupMounts));
        }

        var ours = mounts
            .Where(m => m.Status.Equals("Ok", StringComparison.OrdinalIgnoreCase) && IsUnder(m.MountDir, context.Paths.Work))
            .ToList();
        if (ours.Count > 0)
        {
            findings.Add(Make(
                "leftover",
                Severity.Info,
                $"{ours.Count} image{(ours.Count == 1 ? "" : "s")} NyxRepair mounted {(ours.Count == 1 ? "is" : "are")} still mounted",
                "Left behind by a run that was interrupted. They are read-only and can be discarded.",
                Limit(ours.Select(m => $"{m.MountDir}  {m.ImageFile}")),
                FixIds.CleanupMounts));
        }

        return findings;
    }

    public static async Task<IReadOnlyList<MountedImage>> ReadAsync(RepairContext context, CancellationToken cancellationToken)
    {
        var result = await Dism.RunAsync(context, ["/Get-MountedImageInfo"], null, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"DISM failed with exit code {result.ExitCode}: {result.Tail(3)}");
        }

        return Parse(result.Output);
    }

    /// <summary>Each mount is a block of "Name : value" lines that starts with Mount Dir.</summary>
    internal static IReadOnlyList<MountedImage> Parse(string output)
    {
        var mounts = new List<MountedImage>();
        string? dir = null, file = null, status = null;

        void Flush()
        {
            if (dir is not null)
            {
                mounts.Add(new MountedImage(dir, file ?? "", status ?? "unknown"));
            }

            dir = file = status = null;
        }

        foreach (var raw in output.Split('\n'))
        {
            var index = raw.IndexOf(" : ", StringComparison.Ordinal);
            if (index <= 0)
            {
                continue;
            }

            var name = raw[..index].Trim();
            var value = raw[(index + 3)..].Trim();
            switch (name)
            {
                case "Mount Dir":
                    Flush();
                    dir = value;
                    break;
                case "Image File":
                    file = value;
                    break;
                case "Status":
                    status = value;
                    break;
            }
        }

        Flush();
        return mounts;
    }

    private static bool IsUnder(string path, string folder)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\') + "\\";
        var root = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class ScanHealthCheck : CheckBase
{
    public override string Id => "dism.scanhealth";

    public override string Title => "DISM ScanHealth";

    public override string Description => "Has DISM check every file and manifest in the component store against its hash. Takes several minutes.";

    public override CheckCategory Category => CheckCategory.ComponentStore;

    public override bool IsSlow => true;

    public override async Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        RequireAdmin();
        var started = DateTime.Now;
        var result = await Dism.RunAsync(context, ["/Online", "/Cleanup-Image", "/ScanHealth"], progress, cancellationToken).ConfigureAwait(false);
        var output = result.Output;
        var findings = new List<Finding>();

        if (output.Contains("No component store corruption detected", StringComparison.OrdinalIgnoreCase))
        {
            return findings;
        }

        var repairable = output.Contains("component store is repairable", StringComparison.OrdinalIgnoreCase);
        var notRepairable = output.Contains("not repairable", StringComparison.OrdinalIgnoreCase);
        if (!repairable && !notRepairable)
        {
            throw new InvalidOperationException($"DISM ScanHealth didn't finish (exit code {result.ExitCode}): {result.Tail(3)}");
        }

        var corrupt = await Task.Run(() => CorruptionLines(context, started), cancellationToken).ConfigureAwait(false);
        findings.Add(Make(
            repairable ? "repairable" : "not-repairable",
            Severity.Error,
            repairable ? "DISM found corruption it can repair" : "DISM found corruption it can't repair",
            repairable
                ? "RestoreHealth downloads good copies from Windows Update. The checks above may name a cause worth fixing first, because RestoreHealth fails on the same missing checkpoint files updates do."
                : "The store is damaged beyond what DISM repairs from Windows Update. The other checks may still fix the cause; otherwise a repair install (in-place upgrade, keeping files and apps) rebuilds it.",
            Limit(corrupt),
            repairable ? FixIds.RestoreHealth : null));
        return findings;
    }

    /// <summary>The summary CBS writes after a scan lists each problem on a line of its own.</summary>
    private static List<string> CorruptionLines(RepairContext context, DateTime since)
    {
        var lines = new List<string>();
        var path = Path.Combine(context.Paths.CbsLogDirectory, "CBS.log");
        if (!File.Exists(path))
        {
            return lines;
        }

        var reading = false;
        foreach (var line in CbsLogs.ReadLines(path))
        {
            if (!reading)
            {
                reading = CbsLogs.LineTime(line) is { } t && t >= since.AddSeconds(-5);
                continue;
            }

            if (line.StartsWith("(p)", StringComparison.Ordinal) || line.Contains("Corrupt", StringComparison.Ordinal))
            {
                lines.Add(line.Replace('\t', ' ').Trim());
            }
        }

        return lines;
    }
}

public sealed class AnalyzeComponentStoreCheck : CheckBase
{
    public override string Id => "dism.analyze";

    public override string Title => "Component store size";

    public override string Description => "Has DISM measure the component store and say whether a cleanup would free space. Takes a few minutes.";

    public override CheckCategory Category => CheckCategory.ComponentStore;

    public override bool IsSlow => true;

    public override async Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        RequireAdmin();
        var result = await Dism.RunAsync(context, ["/Online", "/Cleanup-Image", "/AnalyzeComponentStore"], progress, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"DISM failed with exit code {result.ExitCode}: {result.Tail(3)}");
        }

        var findings = new List<Finding>();
        var recommended = Dism.Field(result.Output, "Component Store Cleanup Recommended");
        if (!string.Equals(recommended, "Yes", StringComparison.OrdinalIgnoreCase))
        {
            return findings;
        }

        var details = new[]
        {
            "Windows Explorer Reported Size of Component Store",
            "Actual Size of Component Store",
            "Shared with Windows",
            "Backups and Disabled Features",
            "Cache and Temporary Data",
            "Number of Reclaimable Packages",
        }
        .Select(name => Dism.Field(result.Output, name) is { } value ? $"{name}: {value}" : null)
        .OfType<string>();

        findings.Add(Make(
            "cleanup",
            Severity.Info,
            "A component store cleanup would free space",
            "Superseded component versions can be removed. Cleanup keeps installed updates uninstallable (it doesn't reset the base).",
            details,
            FixIds.ComponentCleanup));
        return findings;
    }
}
