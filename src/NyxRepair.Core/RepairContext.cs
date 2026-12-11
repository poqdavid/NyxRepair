using Serilog;
using Serilog.Core;

namespace NyxRepair.Core;

/// <summary>Everything checks and fixes share. One per process.</summary>
public sealed class RepairContext : IDisposable
{
    private readonly Logger _logger;

    public RepairContext(RepairPaths paths, Logger logger, SettingsStore settings)
    {
        Paths = paths;
        _logger = logger;
        Log = logger;
        Settings = settings;
        Processes = new ProcessRunner(logger);
        Journal = new UndoJournal(paths, logger);
        CbsLogs = new CbsLogs(paths, Processes);
        Cbs = new CbsRegistry();
        Activity = new ServicingActivity(logger);
        Sources = new SourceProvider(this);
    }

    public RepairPaths Paths { get; }

    /// <summary>
    /// The Serilog logger for checks and fixes. Lines written while a check, fix or undo runs
    /// carry its id (see <see cref="RepairLogging"/>), so helpers deep down don't need to know
    /// which one called them.
    /// </summary>
    public ILogger Log { get; }

    public SettingsStore Settings { get; }

    public ProcessRunner Processes { get; }

    public UndoJournal Journal { get; }

    public CbsLogs CbsLogs { get; }

    public CbsRegistry Cbs { get; }

    public ServicingActivity Activity { get; }

    public SourceProvider Sources { get; }

    /// <summary>The text report of the last scan, so collected logs can include it.</summary>
    public string? LastScanReport { get; set; }

    /// <summary>Flushes and closes the log files.</summary>
    public void Dispose()
    {
        // The host may have made this the static logger too; leave that silent rather than
        // pointing at a disposed one, which would drop lines without saying so.
        if (ReferenceEquals(Serilog.Log.Logger, _logger))
        {
            Serilog.Log.Logger = Logger.None;
        }

        _logger.Dispose();
    }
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
            ? Strings.App.WrongBitness
            : null;

    /// <summary>
    /// Builds the shared context and its logger. <paramref name="host"/> names the front end in
    /// the log ("app" or "cli"), <paramref name="logging"/> adds its own sinks, a
    /// <paramref name="dataRoot"/> keeps data somewhere other than ProgramData, and a
    /// <paramref name="language"/> overrides the one saved in the settings.
    /// </summary>
    public static RepairContext CreateContext(string host, Action<LoggerConfiguration>? logging = null, string? dataRoot = null, string? language = null)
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

        var logger = RepairLogging.Create(paths, host, logging);
        logger.Information(
            "NyxRepair {Version} ({Host}, {ProcessArch} build) started on {Windows} ({OsArch}), elevated: {Elevated}, data in {DataRoot}",
            RepairInfo.Version,
            host,
            ComponentNames.ProcessArch,
            DescribeWindowsSafely(),
            ComponentNames.OsArch,
            Privileges.IsElevated(),
            paths.Root);
        var settings = new SettingsStore(paths, logger);
        var chosen = language ?? settings.Current.Language;
        if (!Localizer.Use(chosen))
        {
            logger.Warning("{Language} isn't a language .NET knows; using {Fallback}", chosen, Localizer.Language.Name);
        }

        return new RepairContext(paths, logger, settings);
    }

    // The first line of every session must not be what stops the tool from starting.
    private static string DescribeWindowsSafely()
    {
        try
        {
            return SystemOverview.DescribeWindows();
        }
        catch (Exception)
        {
            return Environment.OSVersion.VersionString;
        }
    }
}
