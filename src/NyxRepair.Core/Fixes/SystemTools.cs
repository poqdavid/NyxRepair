using System.IO.Compression;

namespace NyxRepair.Core.Fixes;

/// <summary>A DISM command offered as a tool. These change Windows but have no undo.</summary>
public sealed class DismTool(
    string id,
    string title,
    string description,
    FixRisk risk,
    string[] arguments,
    string[] steps,
    string[] warnings,
    bool cancellable) : FixBase
{
    public override string Id => id;

    public override string Title => title;

    public override string Description => description;

    public override FixRisk Risk => risk;

    public override bool IsTool => true;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var allWarnings = warnings.ToList();
        if (!cancellable)
        {
            allWarnings.Add("Once started this can't be cancelled, because stopping DISM halfway can leave the store worse off.");
        }

        return Task.FromResult(Plan(description, steps.Append($"dism {string.Join(' ', arguments)}"), allWarnings, arguments));
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var args = StateOf<string[]>(plan);
        var entry = context.Journal.Begin(Id, Title);
        var result = await Dism.RunAsync(context, args, progress, cancellable ? cancellationToken : CancellationToken.None).ConfigureAwait(false);
        entry.Notes.Add($"dism {string.Join(' ', args)} exited with {result.ExitCode}.");
        context.Journal.Save(entry);

        // 3010 is "succeeded, restart needed".
        if (result.ExitCode is 0 or 3010)
        {
            var restart = result.ExitCode == 3010 ? " Restart Windows to finish." : "";
            return Succeeded($"{Title} finished.{restart}", entry, [result.Tail(4)]);
        }

        return Partly($"DISM failed with exit code {result.ExitCode} ({ErrorCatalog.Describe(unchecked((uint)result.ExitCode))}).", entry, [result.Tail(6)]);
    }

    public static DismTool ComponentCleanup() => new(
        FixIds.ComponentCleanup,
        "Clean up the component store",
        "Removes superseded component versions with DISM StartComponentCleanup. Installed updates stay uninstallable, because the base isn't reset.",
        FixRisk.Low,
        ["/Online", "/Cleanup-Image", "/StartComponentCleanup"],
        ["Run DISM's component cleanup (without /ResetBase)"],
        ["Don't run it between restoring checkpoint files or manifests and retrying the update: cleanup removes copies nothing holds yet."],
        cancellable: false);

    public static DismTool RestoreHealth() => new(
        FixIds.RestoreHealth,
        "Repair the component store (DISM RestoreHealth)",
        "Has DISM replace damaged files in the component store with good copies from Windows Update.",
        FixRisk.Low,
        ["/Online", "/Cleanup-Image", "/RestoreHealth"],
        ["Run DISM RestoreHealth, which downloads what it needs from Windows Update"],
        ["Takes 10 to 30 minutes. If it fails with 0x800f081f, the source it needs is missing: the scan's other checks usually say which."],
        cancellable: false);
}

public sealed class CleanupMountsTool : FixBase
{
    public override string Id => FixIds.CleanupMounts;

    public override string Title => "Clean up image mounts";

    public override string Description => "Discards images NyxRepair left mounted and has DISM clean up broken mount points.";

    public override FixRisk Risk => FixRisk.Low;

    public override bool IsTool => true;

    public override async Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var mounts = await ImageMountsCheck.ReadAsync(context, cancellationToken).ConfigureAwait(false);
        var ours = mounts.Where(m => IsOurs(context, m)).Select(m => m.MountDir).ToList();
        var steps = ours.Select(d => $"Discard the image mounted at {d}").ToList();
        steps.Add("Run DISM /Cleanup-Mountpoints");
        return Plan(
            ours.Count == 0 ? "DISM cleans up broken mount points." : $"{Plural(ours.Count, "leftover mount")} will be discarded and DISM cleans up broken mount points.",
            steps,
            ["Images mounted read-write by other tools are left alone, apart from broken ones."],
            ours);
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var ours = StateOf<List<string>>(plan);
        var entry = context.Journal.Begin(Id, Title);
        var problems = new List<string>();
        foreach (var dir in ours)
        {
            var unmount = await Dism.RunAsync(context, ["/Unmount-Image", $"/MountDir:{dir}", "/Discard"], progress, CancellationToken.None).ConfigureAwait(false);
            if (!unmount.Succeeded)
            {
                problems.Add($"{dir}: {unmount.Tail(2)}");
            }
        }

        var cleanup = await Dism.RunAsync(context, ["/Cleanup-Mountpoints"], progress, CancellationToken.None).ConfigureAwait(false);
        if (!cleanup.Succeeded)
        {
            problems.Add($"Cleanup-Mountpoints: {cleanup.Tail(2)}");
        }

        entry.Notes.Add($"Discarded {ours.Count} mount(s) and cleaned up mount points.");
        context.Journal.Save(entry);
        return problems.Count == 0 ? Succeeded("Image mounts are cleaned up.", entry) : Partly("Some mounts couldn't be cleaned up. A restart and running this again usually helps.", entry, problems);
    }

    private static bool IsOurs(RepairContext context, MountedImage mount)
    {
        var dir = Path.GetFullPath(mount.MountDir).TrimEnd('\\') + "\\";
        var work = Path.GetFullPath(context.Paths.Work).TrimEnd('\\') + "\\";
        return dir.StartsWith(work, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed partial class SystemFileCheckTool : FixBase
{
    public override string Id => FixIds.SystemFileCheck;

    public override string Title => "Check system files (sfc /scannow)";

    public override string Description => "Has System File Checker compare the protected Windows files with the component store and repair the ones that differ. Run it after the component store is healthy, since that is where it takes its copies from.";

    public override FixRisk Risk => FixRisk.Low;

    public override bool IsTool => true;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken) =>
        Task.FromResult(Plan(
            "System File Checker scans every protected file. It takes 10 to 20 minutes.",
            ["Run sfc /scannow", "Details go to CBS.log, marked [SR]"],
            ["Once started this can't be cancelled, because stopping it halfway can leave a repair unfinished."],
            new object()));

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var entry = context.Journal.Begin(Id, Title);
        var lastPercent = "";

        // sfc writes UTF-16 when its output is redirected.
        var result = await context.Processes.RunAsync(
            context.Paths.SystemTool("sfc.exe"),
            ["/scannow"],
            line =>
            {
                var percent = PercentPattern().Match(line);
                if (percent.Success && percent.Value != lastPercent)
                {
                    lastPercent = percent.Value;
                    progress.Report($"sfc {lastPercent}");
                }
            },
            CancellationToken.None,
            Encoding.Unicode).ConfigureAwait(false);

        var summary = result.Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.StartsWith("Windows Resource Protection", StringComparison.OrdinalIgnoreCase))
            .LastOrDefault() ?? result.Tail(2);
        entry.Notes.Add(summary);
        context.Journal.Save(entry);
        return result.Succeeded ? Succeeded(summary, entry) : Partly(summary, entry, [result.Tail(4)]);
    }

    [GeneratedRegex(@"\d+%")]
    private static partial Regex PercentPattern();
}

/// <summary>Zips the logs that explain a failed update, for a forum post or a bug report.</summary>
public sealed class CollectLogsTool : FixBase
{
    private const long MaxFileBytes = 300L * 1024 * 1024;

    private static readonly (string Log, string File)[] EventLogs =
    [
        ("System", "System.evtx"),
        ("Application", "Application.evtx"),
        ("Setup", "Setup.evtx"),
        ("Microsoft-Windows-WindowsUpdateClient/Operational", "WindowsUpdateClient.evtx"),
    ];

    public override string Id => FixIds.CollectLogs;

    public override string Title => "Collect logs";

    public override string Description => "Zips CBS and DISM logs, setup logs, the update event logs, the last scan report and a summary of the servicing state to the desktop. Changes nothing.";

    public override FixRisk Risk => FixRisk.Low;

    public override bool IsTool => true;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var zip = Path.Combine(context.Paths.Desktop, $"NyxRepair-logs-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        return Task.FromResult(Plan(
            $"Everything goes into {zip}.",
            [
                "CBS.log and the newest rolled over CBS logs",
                "dism.log, Panther and MoSetup setup logs",
                "System, Application, Setup and Windows Update event logs",
                "NyxRepair's own log, undo journal and last scan report",
                "A summary of the CBS flags, rollups and package states",
            ],
            ["The logs name your PC, its updates and installed features. Look through them before posting them publicly."],
            zip));
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var zipPath = StateOf<string>(plan);
        var errors = new List<string>();
        try
        {
            await CollectAsync(context, zipPath, errors, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(zipPath);
            throw;
        }

        return Succeeded($"Saved {zipPath}", details: errors.Prepend(zipPath));
    }

    private static async Task CollectAsync(RepairContext context, string zipPath, List<string> errors, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var temp = context.Paths.NewWorkDirectory("logs");
        try
        {
            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);

            progress.Report("Adding CBS logs");
            foreach (var log in await context.CbsLogs.ResolveAsync(5, cancellationToken).ConfigureAwait(false))
            {
                AddFile(zip, log, "cbs/" + Path.GetFileName(log), errors);
            }

            AddFile(zip, context.Paths.DismLog, "dism/dism.log", errors);

            progress.Report("Adding setup logs");
            var systemDrive = Path.GetPathRoot(context.Paths.Windows) ?? "C:\\";
            foreach (var (folder, name) in new[]
            {
                (Path.Combine(context.Paths.Windows, "Panther"), "panther"),
                (Path.Combine(systemDrive, "$WINDOWS.~BT", "Sources", "Panther"), "panther-bt"),
                (Path.Combine(context.Paths.Windows, "Logs", "MoSetup"), "mosetup"),
            })
            {
                if (!Directory.Exists(folder))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(folder, "*.log"))
                {
                    AddFile(zip, file, $"{name}/{Path.GetFileName(file)}", errors);
                }
            }

            progress.Report("Adding NyxRepair's own files");

            // The newest week of logs covers the failure being reported; all 31 kept files
            // could make the zip too big to attach to a forum post.
            var logs = new DirectoryInfo(context.Paths.Logs);
            foreach (var file in logs.EnumerateFiles("nyxrepair-*.log").OrderByDescending(f => f.LastWriteTimeUtc).Take(7))
            {
                AddFile(zip, file.FullName, "nyxrepair/" + file.Name, errors);
            }

            foreach (var file in logs.EnumerateFiles("crash-*.txt"))
            {
                AddFile(zip, file.FullName, "nyxrepair/" + file.Name, errors);
            }

            AddFile(zip, context.Paths.JournalFile, "nyxrepair/journal.json", errors);
            AddText(zip, "scan-report.txt", context.LastScanReport ?? "No scan was run in this session.");
            AddText(zip, "servicing-state.txt", ServicingState(context));

            foreach (var (log, file) in EventLogs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress.Report($"Exporting the {log} event log");
                var target = Path.Combine(temp, file);
                var result = await context.Processes.RunAsync(context.Paths.SystemTool("wevtutil.exe"), ["epl", log, target, "/ow:true"], null, cancellationToken).ConfigureAwait(false);
                if (result.Succeeded && File.Exists(target))
                {
                    AddFile(zip, target, "events/" + file, errors);
                }
                else
                {
                    errors.Add($"Event log {log}: {result.Tail(1)}");
                }
            }

            if (errors.Count > 0)
            {
                AddText(zip, "errors.txt", string.Join(Environment.NewLine, errors));
            }
        }
        finally
        {
            ManifestRestorer.TryDelete(temp);
        }
    }

    private static string ServicingState(RepairContext context)
    {
        var text = new StringBuilder();
        text.AppendLine($"Collected {DateTime.Now:yyyy-MM-dd HH:mm:ss} by NyxRepair {typeof(CollectLogsTool).Assembly.GetName().Version}");
        text.AppendLine();
        foreach (var item in SystemOverview.Collect(context))
        {
            text.AppendLine($"{item.Label}: {item.Value}");
        }

        text.AppendLine();
        text.AppendLine("CBS packages (name, state, last error):");
        foreach (var package in context.Cbs.GetPackages().OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            var error = package.LastError is { } e && e != 0 ? $"  0x{e:X8}" : "";
            text.AppendLine($"{package.Name}  [{package.StateName}]{error}");
        }

        return text.ToString();
    }

    private static void AddFile(ZipArchive zip, string path, string entryName, List<string> errors)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            if (new FileInfo(path).Length > MaxFileBytes)
            {
                errors.Add($"{path}: larger than {MaxFileBytes / 1024 / 1024} MB, left out.");
                return;
            }

            // Logs that services keep open for writing need full sharing to be read at all.
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var output = entry.Open();
            input.CopyTo(output);
        }
        catch (Exception ex)
        {
            errors.Add($"{path}: {ex.Message}");
        }
    }

    private static void AddText(ZipArchive zip, string entryName, string text)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // A half written zip on the desktop is easy to spot and delete by hand.
        }
    }
}
