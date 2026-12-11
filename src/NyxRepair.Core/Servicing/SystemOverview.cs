namespace NyxRepair.Core.Servicing;

/// <summary>
/// One fact on the overview. <paramref name="Id"/> is the same in every language, so the app
/// can tell which facts get a tile without reading the label.
/// </summary>
public sealed record OverviewItem(string Id, string Label, string Value, Severity? Flag = null);

/// <summary>The facts about this PC's servicing state that the overview page shows.</summary>
public static class SystemOverview
{
    /// <summary>
    /// Like "Windows 11 Professional 26H2, build 26320.10137", always in English: the log's
    /// first line uses it, and logs stay English.
    /// </summary>
    public static string DescribeWindows()
    {
        var (name, build) = ReadWindowsVersion();
        return $"{name}, build {build}";
    }

    private static (string Name, string Build) ReadWindowsVersion()
    {
        using var nt = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var build = nt?.GetValue("CurrentBuild") as string ?? "?";
        var ubr = nt?.GetValue("UBR") is int u ? u.ToString(CultureInfo.InvariantCulture) : "?";
        var edition = nt?.GetValue("EditionID") as string ?? "";
        var display = nt?.GetValue("DisplayVersion") as string ?? "";

        // The registry still says "Windows 10" on Windows 11, so the build decides.
        var product = int.TryParse(build, out var b) && b >= 22000 ? "Windows 11" : "Windows 10";
        return ($"{product} {edition} {display}".Replace("  ", " ").TrimEnd(), $"{build}.{ubr}");
    }

    public static IReadOnlyList<OverviewItem> Collect(RepairContext context)
    {
        var items = new List<OverviewItem>();

        void Add(string id, string label, Func<(string Text, Severity? Flag)> read)
        {
            try
            {
                var (text, flag) = read();
                items.Add(new OverviewItem(id, label, text, flag));
            }
            catch (Exception ex)
            {
                items.Add(new OverviewItem(id, label, Strings.Overview.Values.CouldNotRead(ex.Message), Severity.Warning));
            }
        }

        // Flags come from the facts themselves, never from the text, which is translated.
        static (string, Severity?) Plain(string text) => (text, null);
        static string YesNo(bool value) => value ? Strings.Overview.Values.Yes : Strings.Overview.Values.No;

        Add("windows", Strings.Overview.Rows.Windows, () =>
        {
            var (name, build) = ReadWindowsVersion();
            return Plain(Strings.Overview.Values.Windows(name, build));
        });

        Add("insider", Strings.Overview.Rows.Insider, () =>
        {
            using var selection = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsSelfHost\UI\Selection");
            using var applicability = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsSelfHost\Applicability");
            var branch = selection?.GetValue("UIBranch") as string ?? applicability?.GetValue("BranchName") as string;
            return Plain(string.IsNullOrEmpty(branch) ? Strings.Overview.Values.NotEnrolled : branch);
        });

        var rollups = context.Cbs.GetRollups();
        Add("lcu", Strings.Overview.Rows.InstalledUpdate, () => Plain(rollups.Installed?.Version ?? Strings.Overview.Values.NoneFound));
        Add("checkpoint", Strings.Overview.Rows.Checkpoint, () =>
            Plain(rollups.Checkpoints.Count == 0 ? Strings.Overview.Values.None : string.Join(", ", rollups.Checkpoints.Select(c => c.Version))));
        Add("ssu", Strings.Overview.Rows.ServicingStack, () => Plain(NewestServicingStack(context.Paths) ?? Strings.Overview.Values.Unknown));
        Add("arch", Strings.Overview.Rows.Architecture, () => ComponentNames.OsArch == ComponentNames.ProcessArch
            ? Plain(ComponentNames.OsArch)
            : (Strings.Overview.Values.MixedArchitecture(ComponentNames.OsArch, ComponentNames.ProcessArch), Severity.Warning));

        Add("lcureoffer", Strings.Overview.Rows.Reoffer, () => Flag(context.Cbs.GetFlag("LCUReoffer")));
        Add("deepreoffer", Strings.Overview.Rows.DeepReoffer, () => Flag(context.Cbs.GetFlag("DeepReoffer")));
        Add("rebootpending", Strings.Overview.Rows.RestartPending, () =>
        {
            var pending = context.Cbs.HasSubKey("RebootPending");
            return (YesNo(pending), pending ? Severity.Warning : null);
        });
        Add("tiworker", Strings.Overview.Rows.TiWorker, () => Plain(YesNo(context.Activity.IsTiWorkerRunning())));
        Add("trustedinstaller", Strings.Overview.Rows.TrustedInstaller, () => Plain(context.Activity.TrustedInstallerState()));
        Add("disk", Strings.Overview.Rows.FreeSpace, () =>
        {
            var drive = new DriveInfo(Path.GetPathRoot(context.Paths.Windows) ?? "C:\\");
            return Plain(Strings.Overview.Values.FreeSpace(
                (drive.AvailableFreeSpace / 1024d / 1024 / 1024).ToString("N1", CultureInfo.CurrentCulture),
                (drive.TotalSize / 1024d / 1024 / 1024).ToString("N1", CultureInfo.CurrentCulture)));
        });
        Add("elevated", Strings.Overview.Rows.Elevated, () =>
        {
            var elevated = Privileges.IsElevated();
            return (YesNo(elevated), elevated ? null : Severity.Error);
        });
        Add("data", Strings.Overview.Rows.DataFolder, () => Plain(context.Paths.Root));

        return items;
    }

    private static (string, Severity?) Flag(uint? value) => value switch
    {
        null => (Strings.Overview.Values.FlagNotSet, null),
        0 => (Strings.Overview.Values.FlagOff, null),
        _ => (Strings.Overview.Values.FlagSet(value), Severity.Warning),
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
