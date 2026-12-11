using System.Reflection;
using Serilog;
using Serilog.Context;

namespace NyxRepair.Core.Engine;

public sealed record ScanProgress(int Index, int Count, string CheckTitle, string? Message);

public static class RepairInfo
{
    /// <summary>The version the build stamped, without the commit hash the SDK appends.</summary>
    public static string Version { get; } =
        (typeof(RepairInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
         ?? typeof(RepairInfo).Assembly.GetName().Version?.ToString()
         ?? "0.0.0").Split('+')[0];
}

/// <summary>Passes progress straight on, on whatever thread reports it.</summary>
public sealed class ForwardProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

/// <summary>
/// Runs checks and fixes for the app and the command line. Everything is run off the
/// caller's thread, every failure comes back as a result rather than an exception, and only
/// one change to the machine runs at a time.
/// </summary>
public sealed class RepairEngine
{
    private readonly SemaphoreSlim _changeGate = new(1, 1);
    private readonly List<ICheck> _checks;
    private readonly List<IFix> _fixes;
    private readonly ILogger _log;

    public RepairEngine(RepairContext context, IEnumerable<ICheck> checks, IEnumerable<IFix> fixes)
    {
        Context = context;
        _log = context.Log.ForContext<RepairEngine>();
        _checks = checks.ToList();
        _fixes = fixes.ToList();
    }

    public RepairContext Context { get; }

    public IReadOnlyList<ICheck> Checks => _checks;

    public IReadOnlyList<IFix> Fixes => _fixes;

    public IReadOnlyList<IFix> Tools => _fixes.Where(f => f.IsTool).ToList();

    public IFix? GetFix(string? id) => id is null ? null : _fixes.FirstOrDefault(f => f.Id == id);

    public static RepairEngine CreateDefault(RepairContext context) => new(
        context,
        [
            new PendingRestartCheck(),
            new SystemDriveSpaceCheck(),
            new EfiPartitionCheck(),
            new ImageMountsCheck(),
            new UpdateServicesCheck(),
            new UpdatePoliciesCheck(),
            new UpdateHistoryCheck(),
            new ReofferFlagsCheck(),
            new PackageStatesCheck(),
            new ComponentRecordsCheck(),
            new FailedTransactionCheck(),
            new HydrationFailuresCheck(),
            new MissingComponentsCheck(),
            new CbsErrorsCheck(),
            new WindowsPartsCheck(),
            new ScanHealthCheck(),
            new AnalyzeComponentStoreCheck(),
        ],
        [
            new HoldRecordsFix(),
            new RestoreManifestsFix(),
            new CheckpointBaseFix(),
            new ClearReofferFix(),
            new ServiceStartFix(),
            new RemoveLanguageExperiencePackFix(),
            new RemoveCapabilitiesFix(),
            new AddLanguageBasicsFix(),
            new FinishFeatureChangesFix(),
            new ReregisterAppsFix(),
            new CheckpointManifestsTool(),
            new SetReofferTool(),
            new CleanupMountsTool(),
            DismTool.ComponentCleanup(),
            DismTool.RestoreHealth(),
            new SystemFileCheckTool(),
            new ResetUpdateCacheTool(),
            new CollectLogsTool(),
        ]);

    public async Task<CheckResult> RunCheckAsync(ICheck check, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        if (RepairHost.BitnessProblem is { } bitness)
        {
            return new CheckResult { Check = check, Status = CheckStatus.Skipped, Message = bitness };
        }

        // Everything logged while the check runs, here or deep in a helper, carries its id.
        using var scope = LogContext.PushProperty(RepairLogging.CheckProperty, check.Id);
        try
        {
            var findings = await Task.Run(() => check.RunAsync(Context, progress, cancellationToken), cancellationToken).ConfigureAwait(false);

            // The same problem found twice is one finding.
            var unique = findings.GroupBy(f => f.Key, StringComparer.Ordinal).Select(g => g.First()).ToList();

            // Written out so a log sent with a bug report says what the scan saw, not just how much.
            foreach (var finding in unique)
            {
                _log.Information("{CheckTitle} found: {Finding} ({Severity})", check.Title, finding.Title, finding.Severity);
            }

            _log.Debug("{CheckTitle}: {Count} finding(s) in {Seconds:0.0}s", check.Title, unique.Count, watch.Elapsed.TotalSeconds);
            return new CheckResult
            {
                Check = check,
                Status = unique.Count == 0 ? CheckStatus.Passed : CheckStatus.Found,
                Findings = unique,
                Duration = watch.Elapsed,
            };
        }
        catch (CheckSkippedException ex)
        {
            _log.Information("{CheckTitle} skipped: {Reason}", check.Title, ex.Message);
            return new CheckResult { Check = check, Status = CheckStatus.Skipped, Message = ex.Message, Duration = watch.Elapsed };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _log.Information("{CheckTitle} cancelled", check.Title);
            return new CheckResult { Check = check, Status = CheckStatus.Cancelled, Message = "Cancelled.", Duration = watch.Elapsed };
        }
        catch (Exception ex)
        {
            _log.Error(ex, "{CheckTitle} failed", check.Title);
            return new CheckResult { Check = check, Status = CheckStatus.Failed, Message = ex.Message, Duration = watch.Elapsed };
        }
    }

    /// <summary>Runs the checks one after another, so their disk and log reads don't fight.</summary>
    public async Task<IReadOnlyList<CheckResult>> ScanAsync(
        bool includeSlow,
        IProgress<ScanProgress>? progress,
        Action<CheckResult>? onResult,
        CancellationToken cancellationToken)
    {
        var selected = _checks.Where(c => includeSlow || !c.IsSlow).ToList();
        var results = new List<CheckResult>();
        LogScanStarted(selected.Count, includeSlow);
        for (var i = 0; i < selected.Count; i++)
        {
            var check = selected[i];
            var index = i;
            CheckResult result;
            if (cancellationToken.IsCancellationRequested)
            {
                result = new CheckResult { Check = check, Status = CheckStatus.Cancelled, Message = "Cancelled." };
            }
            else
            {
                progress?.Report(new ScanProgress(index, selected.Count, check.Title, null));
                var inner = new ForwardProgress<string>(message => progress?.Report(new ScanProgress(index, selected.Count, check.Title, message)));
                result = await RunCheckAsync(check, inner, cancellationToken).ConfigureAwait(false);
            }

            results.Add(result);
            onResult?.Invoke(result);
        }

        Context.LastScanReport = ReportBuilder.Build(this, results);
        LogScanFinished(results, cancellationToken.IsCancellationRequested);
        return results;
    }

    /// <summary>
    /// For front ends that run the checks one by one themselves, like the app, whose rows follow
    /// each check, so a scan logs the same way whichever way it ran.
    /// </summary>
    public void LogScanStarted(int checks, bool includeSlow) =>
        _log.Information("Scan started: {Checks} checks, slow ones included: {IncludeSlow}", checks, includeSlow);

    /// <inheritdoc cref="LogScanStarted"/>
    public void LogScanFinished(IReadOnlyCollection<CheckResult> results, bool cancelled) =>
        _log.Information(
            "Scan {State}: {Findings} finding(s), {Failed} check(s) failed, {Skipped} skipped",
            cancelled ? "cancelled" : "finished",
            results.Sum(r => r.Findings.Count),
            results.Count(r => r.Status == CheckStatus.Failed),
            results.Count(r => r.Status == CheckStatus.Skipped));

    public async Task<FixPlan> PlanAsync(IFix fix, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        if (RepairHost.BitnessProblem is { } bitness)
        {
            return FixPlan.Nothing(fix, bitness);
        }

        using var scope = LogContext.PushProperty(RepairLogging.FixProperty, fix.Id);
        try
        {
            _log.Information("Planning {FixTitle} for {Findings} finding(s)", fix.Title, findings.Count);
            var plan = await Task.Run(() => fix.PlanAsync(Context, findings, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (plan.CanApply)
            {
                _log.Information("Plan for {FixTitle}: {Summary}", fix.Title, plan.Summary);
            }
            else
            {
                _log.Information("Nothing to apply for {FixTitle}: {Summary}", fix.Title, plan.Summary);
            }

            return plan;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _log.Information("Planning {FixTitle} cancelled", fix.Title);
            throw;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Planning {FixTitle} failed", fix.Title);
            return FixPlan.Nothing(fix, $"Working out the fix failed: {ex.Message}");
        }
    }

    public async Task<FixResult> ApplyAsync(IFix fix, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        if (RepairHost.BitnessProblem is { } bitness)
        {
            return FixResult.Failed(bitness);
        }

        if (!plan.CanApply)
        {
            return FixResult.Failed("There is nothing to apply.");
        }

        if (plan.FixId != fix.Id)
        {
            return FixResult.Failed("This plan belongs to a different fix.");
        }

        if (!Privileges.IsElevated())
        {
            return FixResult.Failed("Fixes need administrator rights. Run NyxRepair as administrator.");
        }

        if (!await _changeGate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            return FixResult.Failed("Another change is running. Wait for it to finish.");
        }

        using var scope = LogContext.PushProperty(RepairLogging.FixProperty, fix.Id);
        try
        {
            if (fix.Risk != FixRisk.Low && Context.Activity.IsTiWorkerRunning())
            {
                return FixResult.Failed("Windows is servicing right now (TiWorker is running). Wait until it has finished.");
            }

            _log.Information("Applying {FixTitle} ({Risk} risk)", fix.Title, fix.Risk);
            var result = await Task.Run(() => fix.ApplyAsync(Context, plan, progress, cancellationToken), CancellationToken.None).ConfigureAwait(false);
            if (result.Success)
            {
                _log.Success("{FixTitle}: {Result}", fix.Title, result.Message);
            }
            else
            {
                _log.Warning("{FixTitle}: {Result}", fix.Title, result.Message);
                foreach (var detail in result.Details)
                {
                    _log.Warning("  {Detail}", detail);
                }
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _log.Warning("{FixTitle} was cancelled", fix.Title);
            return FixResult.Failed("Cancelled. Anything changed before that is in the history and can be undone there.");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "{FixTitle} failed", fix.Title);
            return FixResult.Failed($"{fix.Title} failed: {ex.Message}", "Anything it changed before failing is in the history and can be undone there.");
        }
        finally
        {
            _changeGate.Release();
        }
    }

    public async Task<FixResult> UndoAsync(JournalEntry entry, IProgress<string> progress, CancellationToken cancellationToken)
    {
        if (RepairHost.BitnessProblem is { } bitness)
        {
            return FixResult.Failed(bitness);
        }

        if (!Privileges.IsElevated())
        {
            return FixResult.Failed("Undo needs administrator rights. Run NyxRepair as administrator.");
        }

        if (!await _changeGate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            return FixResult.Failed("Another change is running. Wait for it to finish.");
        }

        using var scope = LogContext.PushProperty(RepairLogging.ChangeProperty, entry.Id);
        try
        {
            _log.Information("Undoing {ChangeTitle} from {AppliedAt:yyyy-MM-dd HH:mm}", entry.Title, entry.AppliedAt);
            return await Task.Run(() => UndoService.UndoAsync(Context, entry, progress, cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Undo of {ChangeTitle} failed", entry.Title);
            return FixResult.Failed($"Undo failed: {ex.Message}");
        }
        finally
        {
            _changeGate.Release();
        }
    }
}

public static class ReportBuilder
{
    public static string Build(RepairEngine engine, IReadOnlyList<CheckResult> results)
    {
        var text = new StringBuilder();
        text.AppendLine($"NyxRepair {RepairInfo.Version} report, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        text.AppendLine();
        try
        {
            foreach (var item in SystemOverview.Collect(engine.Context))
            {
                text.AppendLine($"{item.Label}: {item.Value}");
            }
        }
        catch (Exception ex)
        {
            text.AppendLine($"System overview unavailable: {ex.Message}");
        }

        foreach (var result in results)
        {
            text.AppendLine();
            text.AppendLine($"[{StatusText(result.Status)}] {result.Check.Title} ({result.Duration.TotalSeconds:0.0}s)");
            if (!string.IsNullOrEmpty(result.Message))
            {
                text.AppendLine($"    {result.Message}");
            }

            foreach (var finding in result.Findings)
            {
                text.AppendLine($"  {SeverityText(finding.Severity)}: {finding.Title}");
                if (finding.Summary.Length > 0)
                {
                    text.AppendLine($"    {finding.Summary}");
                }

                foreach (var detail in finding.Details)
                {
                    text.AppendLine($"      {detail}");
                }

                if (engine.GetFix(finding.FixId) is { } fix)
                {
                    text.AppendLine(finding.IsOptional
                        ? $"    Optional fix available: {fix.Title} (left out of fix all)"
                        : $"    Fix available: {fix.Title}");
                }
            }
        }

        return text.ToString();
    }

    public static string StatusText(CheckStatus status) => status switch
    {
        CheckStatus.Passed => "OK",
        CheckStatus.Found => "FOUND",
        CheckStatus.Failed => "FAILED",
        CheckStatus.Skipped => "SKIPPED",
        CheckStatus.Cancelled => "CANCELLED",
        _ => "NOT RUN",
    };

    public static string SeverityText(Severity severity) => severity switch
    {
        Severity.Error => "ERROR",
        Severity.Warning => "WARNING",
        _ => "INFO",
    };
}
