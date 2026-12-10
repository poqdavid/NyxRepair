namespace NyxRepair.Core.Checks;

public sealed class PendingRestartCheck : CheckBase
{
    public override string Id => "system.reboot";

    public override string Title => "Pending restart";

    public override string Description => "Looks for servicing work Windows has queued for the next restart. Updates and repairs started before that restart can fail or be undone by it.";

    public override CheckCategory Category => CheckCategory.System;

    public override Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var findings = new List<Finding>();
        var signals = new List<string>();

        if (context.Cbs.HasSubKey("RebootPending"))
        {
            signals.Add("Component Based Servicing has RebootPending set.");
        }

        if (context.Cbs.HasSubKey("PackagesPending"))
        {
            signals.Add("Component Based Servicing has packages waiting for the restart (PackagesPending).");
        }

        if (File.Exists(Path.Combine(context.Paths.WinSxS, "pending.xml")))
        {
            signals.Add(@"WinSxS\pending.xml exists: file operations are queued for the restart.");
        }

        using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
        {
            if (key is not null)
            {
                signals.Add("Windows Update is waiting for a restart (RebootRequired).");
            }
        }

        if (signals.Count > 0)
        {
            findings.Add(Make(
                "pending",
                Severity.Warning,
                "A restart is pending",
                "Windows has servicing work queued for the next restart. Restart before installing updates or applying fixes here, so they start from a settled store.",
                signals));
        }

        using (var session = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager"))
        {
            if (session?.GetValue("PendingFileRenameOperations") is string[] { Length: > 0 } renames)
            {
                // Pairs of source and target; an empty target means delete.
                var count = renames.Count(r => r.Length > 0) / 2;
                findings.Add(Make(
                    "file-renames",
                    Severity.Info,
                    $"{Math.Max(1, count)} file operations are queued for the next restart",
                    "Installers and security software queue these all the time, so on their own they are normal. They are worth a restart before a large update.",
                    Limit(renames.Where(r => r.Length > 0).Select(r => r.TrimStart('\\', '?', '!')), 20)));
            }
        }

        return Result(findings);
    }
}

public sealed class SystemDriveSpaceCheck : CheckBase
{
    private const double ErrorBelowGb = 5;
    private const double WarnBelowGb = 15;

    public override string Id => "system.disk";

    public override string Title => "Free space on the system drive";

    public override string Description => "Cumulative and feature updates need several gigabytes to unpack and stage. Low space fails them with 0x80070070 or leaves them half done.";

    public override CheckCategory Category => CheckCategory.System;

    public override Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var findings = new List<Finding>();
        var drive = new DriveInfo(Path.GetPathRoot(context.Paths.Windows) ?? "C:\\");
        var freeGb = drive.AvailableFreeSpace / 1024d / 1024 / 1024;
        if (freeGb < WarnBelowGb)
        {
            findings.Add(Make(
                "low",
                freeGb < ErrorBelowGb ? Severity.Error : Severity.Warning,
                $"Only {freeGb:N1} GB free on {drive.Name}",
                "Updates need room to unpack. Clean up the component store, empty the Downloads folder and the recycle bin, or run Disk Cleanup's system files option.",
                [$"Free: {freeGb:N1} GB of {drive.TotalSize / 1024d / 1024 / 1024:N1} GB"],
                FixIds.ComponentCleanup));
        }

        return Result(findings);
    }
}

public sealed class EfiPartitionCheck : CheckBase
{
    private const long WarnBelowBytes = 15L * 1024 * 1024;

    public override string Id => "system.esp";

    public override string Title => "Free space on the EFI system partition";

    public override string Description => "Updates write boot files to the EFI system partition. When it is nearly full they fail late with 0x800f0922 and roll back.";

    public override CheckCategory Category => CheckCategory.System;

    public override async Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        RequireAdmin();
        const string esp = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";
        var volumes = await PowerShellRunner.RunJsonAsync(
            context,
            $"Get-Partition | Where-Object {{ $_.GptType -eq '{esp}' }} | ForEach-Object {{ $v = $_ | Get-Volume -ErrorAction SilentlyContinue; if ($v) {{ [pscustomobject]@{{ Disk = $_.DiskNumber; Partition = $_.PartitionNumber; Size = [long]$v.Size; Free = [long]$v.SizeRemaining }} }} }}",
            cancellationToken).ConfigureAwait(false);

        if (volumes.Count == 0)
        {
            throw new CheckSkippedException("No EFI system partition found (a BIOS/MBR install has none).");
        }

        var findings = new List<Finding>();
        foreach (var volume in volumes)
        {
            var free = PowerShellRunner.Number(volume, "Free") ?? 0;
            var size = PowerShellRunner.Number(volume, "Size") ?? 0;
            var where = $"disk {PowerShellRunner.Number(volume, "Disk")}, partition {PowerShellRunner.Number(volume, "Partition")}";
            if (free >= WarnBelowBytes)
            {
                continue;
            }

            findings.Add(Make(
                where,
                Severity.Warning,
                $"The EFI system partition has only {free / 1024d / 1024:N1} MB free",
                "Updates that write boot files fail with 0x800f0922 when this partition is nearly full. Old boot files from other systems or vendor tools are the usual cause. Cleaning it needs care, so this tool only reports it.",
                [$"{where}: {free / 1024d / 1024:N1} MB free of {size / 1024d / 1024:N0} MB"]));
        }

        return findings;
    }
}
