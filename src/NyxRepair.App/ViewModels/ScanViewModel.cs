namespace NyxRepair.App.ViewModels;

public sealed partial class ScanViewModel : PageViewModel
{
    private readonly RepairEngine _engine;
    private readonly FixWorkflow _workflow;
    private readonly IDialogService _dialogs;
    private readonly StorageService _storage;

    [ObservableProperty]
    private bool _includeSlow;

    [ObservableProperty]
    private string _summary = "Not scanned yet. The quick checks take under a minute; the slow ones run DISM and take several minutes more.";

    [ObservableProperty]
    private bool _hasFindings;

    [ObservableProperty]
    private bool _hasScanned;

    [ObservableProperty]
    private int _errorCount;

    [ObservableProperty]
    private int _warningCount;

    [ObservableProperty]
    private int _noteCount;

    [ObservableProperty]
    private int _fixableCount;

    public ScanViewModel(RepairEngine engine, ActivityService activity, FixWorkflow workflow, IDialogService dialogs, StorageService storage)
    {
        _engine = engine;
        _workflow = workflow;
        _dialogs = dialogs;
        _storage = storage;
        Activity = activity;
        foreach (var check in engine.Checks)
        {
            var item = new CheckItemViewModel(check);
            item.Reset(willRun: false);
            Checks.Add(item);
        }
    }

    public override string Title => "Scan";

    public override string Glyph => "\uE721";

    public ActivityService Activity { get; }

    public ObservableCollection<CheckItemViewModel> Checks { get; } = [];

    public ObservableCollection<FindingItemViewModel> Findings { get; } = [];

    [RelayCommand]
    private async Task ScanAsync()
    {
        using var operation = Activity.TryBegin("Scanning");
        if (operation is null)
        {
            await _dialogs.ShowAsync("Busy", "Something else is running. Wait for it to finish, or cancel it in the status bar.");
            return;
        }

        try
        {
            Findings.Clear();
            HasFindings = false;
            var results = new List<CheckResult>();
            foreach (var item in Checks)
            {
                item.Reset(willRun: IncludeSlow || !item.Check.IsSlow);
            }

            var found = new List<FindingItemViewModel>();
            var toRun = Checks.Where(c => IncludeSlow || !c.Check.IsSlow).ToList();
            _engine.LogScanStarted(toRun.Count, IncludeSlow);
            foreach (var item in toRun)
            {
                if (operation.Token.IsCancellationRequested)
                {
                    item.SetResult(new CheckResult { Check = item.Check, Status = CheckStatus.Cancelled });
                    continue;
                }

                item.SetRunning();
                operation.Report($"Checking: {item.Title}");
                var title = item.Title;
                var progress = new Progress<string>(message => operation.Report($"{title}: {message}"));
                var result = await _engine.RunCheckAsync(item.Check, progress, operation.Token);
                item.SetResult(result);
                results.Add(result);

                foreach (var finding in result.Findings)
                {
                    var row = new FindingItemViewModel(finding, item.Check, _engine.GetFix(finding.FixId));
                    found.Add(row);
                    Findings.Add(row);
                }

                HasFindings = Findings.Count > 0;
            }

            // Worst first once everything is in; while scanning they appear as they come.
            Findings.Clear();
            foreach (var row in found.OrderByDescending(f => f.Finding.Severity))
            {
                Findings.Add(row);
            }

            HasFindings = Findings.Count > 0;
            HasScanned = true;
            UpdateCounts();
            _engine.Context.LastScanReport = await Task.Run(() => ReportBuilder.Build(_engine, results));
            _engine.LogScanFinished(results, operation.Token.IsCancellationRequested);
            Summary = Summarise(found, results, operation.Token.IsCancellationRequested);
            operation.EndText = operation.Token.IsCancellationRequested ? "Scan cancelled" : "Scan finished";
        }
        catch (Exception ex)
        {
            _engine.Context.Log.Error(ex, "The scan failed");
            operation.EndText = "Scan failed";
            await _dialogs.ShowAsync("The scan failed", ex.Message);
        }
    }

    [RelayCommand]
    private async Task FixSelectedAsync()
    {
        var selected = Findings.Where(f => f.IsSelected && f.IsFixable).ToList();
        if (selected.Count == 0)
        {
            await _dialogs.ShowAsync("Nothing selected", "Tick the findings to fix first. Only findings with a fix can be ticked.");
            return;
        }

        using var operation = Activity.TryBegin("Fixing");
        if (operation is null)
        {
            await _dialogs.ShowAsync("Busy", "Something else is running. Wait for it to finish, or cancel it in the status bar.");
            return;
        }

        try
        {
            var applied = 0;
            var order = _engine.Fixes.ToList();

            // One plan per fix, covering every finding it was ticked for.
            foreach (var group in selected.GroupBy(f => f.Fix!).OrderBy(g => order.IndexOf(g.Key)))
            {
                if (operation.Token.IsCancellationRequested)
                {
                    break;
                }

                var result = await _workflow.RunAsync(group.Key, group.Select(f => f.Finding).ToList(), operation);
                if (result?.Success == true)
                {
                    applied++;
                    foreach (var row in group)
                    {
                        row.MarkFixed();
                    }
                }
            }

            UpdateCounts();
            operation.EndText = applied > 0 ? "Fixes applied. Scan again to confirm." : "Nothing was changed";
        }
        catch (OperationCanceledException)
        {
            operation.EndText = "Cancelled";
        }
        catch (Exception ex)
        {
            _engine.Context.Log.Error(ex, "Fixing failed");
            operation.EndText = "Fixing failed";
            await _dialogs.ShowAsync("Fixing failed", ex.Message);
        }
    }

    [RelayCommand]
    private async Task SelectAllFixableAsync()
    {
        foreach (var row in Findings)
        {
            row.IsSelected = row.IsFixable && !row.IsOptional;
        }

        var optional = Findings.Count(r => r.IsFixable && r.IsOptional && !r.IsSelected);
        if (optional > 0)
        {
            await _dialogs.ShowAsync(
                "Optional fixes left unticked",
                $"{(optional == 1 ? "1 finding has" : $"{optional} findings have")} a fix that removes something that may still be wanted, like language features nobody seems to use. They are marked Optional. Tick them yourself if you want them fixed too.");
        }
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var row in Findings)
        {
            row.IsSelected = false;
        }
    }

    [RelayCommand]
    private async Task SaveReportAsync()
    {
        try
        {
            var report = _engine.Context.LastScanReport;
            if (report is null)
            {
                await _dialogs.ShowAsync("No report yet", "Run a scan first.");
                return;
            }

            var path = await _storage.SaveFileAsync("Save the scan report", $"nyxrepair-report-{DateTime.Now:yyyyMMdd-HHmm}.txt");
            if (path is null)
            {
                return;
            }

            await File.WriteAllTextAsync(path, report);
            Activity.StatusText = $"Saved the report to {path}";
        }
        catch (Exception ex)
        {
            await _dialogs.ShowAsync("Couldn't save the report", ex.Message);
        }
    }

    private void UpdateCounts()
    {
        ErrorCount = Findings.Count(f => f.Finding.Severity == Severity.Error);
        WarningCount = Findings.Count(f => f.Finding.Severity == Severity.Warning);
        NoteCount = Findings.Count(f => f.Finding.Severity == Severity.Info);
        FixableCount = Findings.Count(f => f.IsFixable);
    }

    private static string Summarise(List<FindingItemViewModel> found, List<CheckResult> results, bool cancelled)
    {
        var errors = found.Count(f => f.Finding.Severity == Severity.Error);
        var warnings = found.Count(f => f.Finding.Severity == Severity.Warning);
        var infos = found.Count(f => f.Finding.Severity == Severity.Info);
        var fixable = found.Count(f => f.IsFixable);
        var failed = results.Count(r => r.Status == CheckStatus.Failed);
        var skipped = results.Count(r => r.Status == CheckStatus.Skipped);

        var text = found.Count == 0
            ? "Nothing found."
            : $"{errors} error{(errors == 1 ? "" : "s")}, {warnings} warning{(warnings == 1 ? "" : "s")}, {infos} note{(infos == 1 ? "" : "s")}. {fixable} can be fixed here.";
        if (failed > 0)
        {
            text += $" {failed} check{(failed == 1 ? "" : "s")} couldn't run; see the Log page.";
        }

        if (skipped > 0)
        {
            text += $" {skipped} skipped.";
        }

        return cancelled ? "Cancelled. " + text : text;
    }
}
