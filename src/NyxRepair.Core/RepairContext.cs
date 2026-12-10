namespace NyxRepair.Core;

/// <summary>Everything checks and fixes share. One per process.</summary>
public sealed class RepairContext : IDisposable
{
    public RepairContext(RepairPaths paths, RepairLog log, SettingsStore settings)
    {
        Paths = paths;
        Log = log;
        Settings = settings;
        Processes = new ProcessRunner(log);
        Journal = new UndoJournal(paths, log);
        CbsLogs = new CbsLogs(paths, Processes);
        Cbs = new CbsRegistry();
        Activity = new ServicingActivity(log);
        Sources = new SourceProvider(this);
    }

    public RepairPaths Paths { get; }

    public RepairLog Log { get; }

    public SettingsStore Settings { get; }

    public ProcessRunner Processes { get; }

    public UndoJournal Journal { get; }

    public CbsLogs CbsLogs { get; }

    public CbsRegistry Cbs { get; }

    public ServicingActivity Activity { get; }

    public SourceProvider Sources { get; }

    /// <summary>The text report of the last scan, so collected logs can include it.</summary>
    public string? LastScanReport { get; set; }

    public void Dispose() => Log.Dispose();
}

public static class RepairHost
{
    /// <summary>
    /// Set when a 32-bit build runs on 64-bit Windows. Windows shows a 32-bit process its own
    /// System32 and its own HKLM\SOFTWARE, so DISM, sfc, the CBS registry and the COMPONENTS
    /// hive it reached would be the wrong ones or missing, and fixes would write beside the
    /// real store instead of into it.
    /// </summary>
    public static string? BitnessProblem =>
        Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess
            ? "This is the 32-bit build of NyxRepair and this Windows is 64-bit. Windows shows 32-bit programs a separate System32 folder and registry, so checks would read the wrong things and fixes would write to the wrong places. Use the 64-bit (x64) build on this PC."
            : null;

    /// <summary>Builds the shared context. Pass a root to keep data somewhere other than ProgramData.</summary>
    public static RepairContext CreateContext(string? dataRoot = null)
    {
        var paths = new RepairPaths(dataRoot);
        try
        {
            paths.EnsureCreated();
        }
        catch (Exception) when (dataRoot is null)
        {
            // Without admin rights ProgramData is read-only. The tool can still show what it
            // finds, so it keeps its own files in the user's profile instead.
            paths = new RepairPaths(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NyxRepair"));
            paths.EnsureCreated();
        }

        var log = new RepairLog(paths.Logs);
        var settings = new SettingsStore(paths, log);
        return new RepairContext(paths, log, settings);
    }
}
