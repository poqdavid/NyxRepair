using System.Reflection;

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

    public RepairEngine(RepairContext context, IEnumerable<ICheck> checks, IEnumerable<IFix> fixes)
    {
        Context = context;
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
            new LanguagePacksCheck(),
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

        try
        {
            var findings = await Task.Run(() => check.RunAsync(Context, progress, cancellationToken), cancellationToken).ConfigureAwait(false);

            // The same problem found twice is one finding.
            var unique = findings.GroupBy(f => f.Key, StringComparer.Ordinal).Select(g => g.First()).ToList();
            Context.Log.Debug($"Check {check.Id}: {unique.Count} finding(s) in {watch.Elapsed.TotalSeconds:0.0}s");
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
            Context.Log.Info($"Check {check.Id} skipped: {ex.Message}");
            return new CheckResult { Check = check, Status = CheckStatus.Skipped, Message = ex.Message, Duration = watch.Elapsed };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new CheckResult { Check = check, Status = CheckStatus.Cancelled, Message = "Cancelled.", Duration = watch.Elapsed };
        }
        catch (Exception ex)
        {
            Context.Log.Error($"Check {check.Id} failed", ex);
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
        Context.Log.Info($"Scan started: {selected.Count} checks{(includeSlow ? ", including the slow ones" : "")}");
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
        var found = results.Sum(r => r.Findings.Count);
        Context.Log.Info($"Scan finished: {found} finding(s)");
        return results;
    }

    public async Task<FixPlan> PlanAsync(IFix fix, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        if (RepairHost.BitnessProblem is { } bitness)
        {
            return FixPlan.Nothing(fix, bitness);
        }

        try
        {
            Context.Log.Info($"Planning {fix.Title}");
            var plan = await Task.Run(() => fix.PlanAsync(Context, findings, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
            Context.Log.Info(plan.CanApply ? $"Plan for {fix.Title}: {plan.Summary}" : $"Nothing to apply for {fix.Title}: {plan.Summary}");
            return plan;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Context.Log.Error($"Planning {fix.Id} failed", ex);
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

        try
        {
            if (fix.Risk != FixRisk.Low && Context.Activity.IsTiWorkerRunning())
            {
                return FixResult.Failed("Windows is servicing right now (TiWorker is running). Wait until it has finished.");
            }

            Context.Log.Info($"Applying {fix.Title}");
            var result = await Task.Run(() => fix.ApplyAsync(Context, plan, progress, cancellationToken), CancellationToken.None).ConfigureAwait(false);
            if (result.Success)
            {
                Context.Log.Success($"{fix.Title}: {result.Message}");
            }
            else
            {
                Context.Log.Warn($"{fix.Title}: {result.Message}");
                foreach (var detail in result.Details)
                {
                    Context.Log.Warn($"  {detail}");
                }
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Context.Log.Warn($"{fix.Title} was cancelled");
            return FixResult.Failed("Cancelled. Anything changed before that is in the history and can be undone there.");
        }
        catch (Exception ex)
        {
            Context.Log.Error($"{fix.Title} failed", ex);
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

        try
        {
            Context.Log.Info($"Undoing {entry.Title} ({entry.Id})");
            return await Task.Run(() => UndoService.UndoAsync(Context, entry, progress, cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Context.Log.Error($"Undo of {entry.Title} failed", ex);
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
                    text.AppendLine($"    Fix available: {fix.Title}");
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
