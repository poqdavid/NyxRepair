namespace NyxRepair.Core.Servicing;

public sealed record OverviewItem(string Label, string Value, Severity? Flag = null);

/// <summary>The facts about this PC's servicing state that the overview page shows.</summary>
public static class SystemOverview
{
    /// <summary>Like "Windows 11 Professional 26H2, build 26320.10137".</summary>
    public static string DescribeWindows()
    {
        using var nt = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var build = nt?.GetValue("CurrentBuild") as string ?? "?";
        var ubr = nt?.GetValue("UBR") is int u ? u.ToString(CultureInfo.InvariantCulture) : "?";
        var edition = nt?.GetValue("EditionID") as string ?? "";
        var display = nt?.GetValue("DisplayVersion") as string ?? "";

        // The registry still says "Windows 10" on Windows 11, so the build decides.
        var product = int.TryParse(build, out var b) && b >= 22000 ? "Windows 11" : "Windows 10";
        return $"{product} {edition} {display}, build {build}.{ubr}".Replace("  ", " ");
    }

    public static IReadOnlyList<OverviewItem> Collect(RepairContext context)
    {
        var items = new List<OverviewItem>();

        void Add(string label, Func<string> value, Func<string, Severity?>? flag = null)
        {
            try
            {
                var text = value();
                items.Add(new OverviewItem(label, text, flag?.Invoke(text)));
            }
            catch (Exception ex)
            {
                items.Add(new OverviewItem(label, $"could not read: {ex.Message}", Severity.Warning));
            }
        }

        Add("Windows", DescribeWindows);

        Add("Insider channel", () =>
        {
            using var selection = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsSelfHost\UI\Selection");
            using var applicability = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsSelfHost\Applicability");
            var branch = selection?.GetValue("UIBranch") as string ?? applicability?.GetValue("BranchName") as string;
            return string.IsNullOrEmpty(branch) ? "not enrolled" : branch;
        });

        var rollups = context.Cbs.GetRollups();
        Add("Installed cumulative update", () => rollups.Installed?.Version ?? "none found");
        Add("Checkpoint (staged baseline)", () =>
            rollups.Checkpoints.Count == 0 ? "none" : string.Join(", ", rollups.Checkpoints.Select(c => c.Version)));
        Add("Servicing stack", () => NewestServicingStack(context.Paths) ?? "unknown");
        Add("Architecture", () => ComponentNames.OsArch == ComponentNames.ProcessArch
                ? ComponentNames.OsArch
                : $"{ComponentNames.OsArch} Windows, {ComponentNames.ProcessArch} build",
            v => v.Contains("build", StringComparison.Ordinal) ? Severity.Warning : null);

        Add("Reinstall flag (LCUReoffer)", () => FlagText(context.Cbs.GetFlag("LCUReoffer")), v => v.StartsWith("set", StringComparison.Ordinal) ? Severity.Warning : null);
        Add("Repair reinstall flag (DeepReoffer)", () => FlagText(context.Cbs.GetFlag("DeepReoffer")), v => v.StartsWith("set", StringComparison.Ordinal) ? Severity.Warning : null);
        Add("Restart pending for servicing", () => context.Cbs.HasSubKey("RebootPending") ? "yes" : "no", v => v == "yes" ? Severity.Warning : null);
        Add("TiWorker (servicing) running", () => context.Activity.IsTiWorkerRunning() ? "yes" : "no");
        Add("TrustedInstaller service", () => context.Activity.TrustedInstallerState());
        Add("System drive free space", () =>
        {
            var drive = new DriveInfo(Path.GetPathRoot(context.Paths.Windows) ?? "C:\\");
            return $"{drive.AvailableFreeSpace / 1024d / 1024 / 1024:N1} GB of {drive.TotalSize / 1024d / 1024 / 1024:N1} GB";
        });
        Add("Running as administrator", () => Privileges.IsElevated() ? "yes" : "no", v => v == "no" ? Severity.Error : null);
        Add("Data folder", () => context.Paths.Root);

        return items;
    }

    private static string FlagText(uint? value) => value switch
    {
        null => "not set",
        0 => "0 (off)",
        _ => $"set ({value})",
    };

    public static string? NewestServicingStack(RepairPaths paths)
    {
        if (!Directory.Exists(paths.WinSxS))
        {
            return null;
        }

        // The stack built for this Windows is the one that services it; wow64 copies trail it.
        var native = $"{ComponentNames.OsArch}_microsoft-windows-servicingstack_31bf3856ad364e35_*";
        var folders = Directory.EnumerateDirectories(paths.WinSxS, native).ToList();
        if (folders.Count == 0)
        {
            folders = Directory.EnumerateDirectories(paths.WinSxS, "*_microsoft-windows-servicingstack_31bf3856ad364e35_*").ToList();
        }

        return folders
            .Select(d => Keyform.TryParse(Path.GetFileName(d)))
            .Where(k => k is not null)
            .Select(k => k!.VersionText)
            .OrderByDescending(v => Keyform.TryVersion(v))
            .FirstOrDefault();
    }
}
