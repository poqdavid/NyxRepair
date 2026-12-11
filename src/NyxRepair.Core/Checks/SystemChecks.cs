namespace NyxRepair.Core.Checks;

public sealed class PendingRestartCheck : CheckBase
{
    public override string Id => "system.reboot";

    public override string Title => Strings.Checks.Restart.Title;

    public override string Description => Strings.Checks.Restart.Description;

    public override CheckCategory Category => CheckCategory.System;

    public override Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var findings = new List<Finding>();
        var signals = new List<string>();

        if (context.Cbs.HasSubKey("RebootPending"))
        {
            signals.Add(Strings.Checks.Restart.RebootPending);
        }

        if (context.Cbs.HasSubKey("PackagesPending"))
        {
            signals.Add(Strings.Checks.Restart.PackagesPending);
        }

        if (File.Exists(Path.Combine(context.Paths.WinSxS, "pending.xml")))
        {
            signals.Add(Strings.Checks.Restart.PendingXml);
        }

        using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
        {
            if (key is not null)
            {
                signals.Add(Strings.Checks.Restart.RebootRequired);
            }
        }

        if (signals.Count > 0)
        {
            findings.Add(Make(
                "pending",
                Severity.Warning,
                Strings.Checks.Restart.Pending.Title,
                Strings.Checks.Restart.Pending.Summary,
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
                    Strings.Checks.Restart.Renames.Title(Math.Max(1, count)),
                    Strings.Checks.Restart.Renames.Summary,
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

    public override string Title => Strings.Checks.Disk.Title;

    public override string Description => Strings.Checks.Disk.Description;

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
                Strings.Checks.Disk.Low.Title((freeGb).ToString("N1", CultureInfo.CurrentCulture), drive.Name),
                Strings.Checks.Disk.Low.Summary,
                [Strings.Checks.Disk.Low.Free((freeGb).ToString("N1", CultureInfo.CurrentCulture), (drive.TotalSize / 1024d / 1024 / 1024).ToString("N1", CultureInfo.CurrentCulture))],
                FixIds.ComponentCleanup));
        }

        return Result(findings);
    }
}

public sealed class EfiPartitionCheck : CheckBase
{
    private const long WarnBelowBytes = 15L * 1024 * 1024;

    public override string Id => "system.esp";

    public override string Title => Strings.Checks.Esp.Title;

    public override string Description => Strings.Checks.Esp.Description;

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
            throw new CheckSkippedException(Strings.Checks.Esp.None);
        }

        var findings = new List<Finding>();
        foreach (var volume in volumes)
        {
            var free = PowerShellRunner.Number(volume, "Free") ?? 0;
            var size = PowerShellRunner.Number(volume, "Size") ?? 0;
            var disk = PowerShellRunner.Number(volume, "Disk");
            var partition = PowerShellRunner.Number(volume, "Partition");

            // The finding key, so it stays the same whatever language the text is in.
            var where = $"disk {disk}, partition {partition}";
            if (free >= WarnBelowBytes)
            {
                continue;
            }

            findings.Add(Make(
                where,
                Severity.Warning,
                Strings.Checks.Esp.Low.Title((free / 1024d / 1024).ToString("N1", CultureInfo.CurrentCulture)),
                Strings.Checks.Esp.Low.Summary,
                [Strings.Checks.Esp.Low.Free(Strings.Checks.Esp.Place(disk, partition), (free / 1024d / 1024).ToString("N1", CultureInfo.CurrentCulture), (size / 1024d / 1024).ToString("N0", CultureInfo.CurrentCulture))]));
        }

        return findings;
    }
}
