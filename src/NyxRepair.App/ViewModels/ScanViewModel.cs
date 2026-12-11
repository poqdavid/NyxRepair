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
    private string _summary = Strings.Scan.NotScanned;

    [ObservableProperty]
    private bool _hasFindings;

    [ObservableProperty]
    private bool _hasScanned;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ErrorChip))]
    private int _errorCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WarningChip))]
    private int _warningCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoteChip))]
    private int _noteCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FixableChip))]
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

    public override string Title => Strings.Scan.Title;

    public override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        foreach (var check in Checks)
        {
            check.Refresh();
        }

        // A summary of results stays in the language the scan ran in, like the findings.
        if (!HasScanned)
        {
            Summary = Strings.Scan.NotScanned;
        }
    }

    public override string Glyph => "\uE721";

    public ActivityService Activity { get; }

    public string ErrorChip => Strings.Scan.Chips.Errors(ErrorCount);

    public string WarningChip => Strings.Scan.Chips.Warnings(WarningCount);

    public string NoteChip => Strings.Scan.Chips.Notes(NoteCount);

    public string FixableChip => Strings.Scan.Chips.Fixable(FixableCount);

    public ObservableCollection<CheckItemViewModel> Checks { get; } = [];

    public ObservableCollection<FindingItemViewModel> Findings { get; } = [];

    [RelayCommand]
    private async Task ScanAsync()
    {
        using var operation = Activity.TryBegin(Strings.Scan.Scanning);
        if (operation is null)
        {
            await _dialogs.ShowAsync(Strings.Common.Busy, Strings.Common.BusyText);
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
                operation.Report(Strings.Scan.Progress.Checking(item.Title));
                var title = item.Title;
                var progress = new Progress<string>(message => operation.Report(Strings.Common.Step(title, message)));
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
            operation.EndText = operation.Token.IsCancellationRequested ? Strings.Scan.Cancelled : Strings.Scan.Finished;
        }
        catch (Exception ex)
        {
            _engine.Context.Log.Error(ex, "The scan failed");
            operation.EndText = Strings.Scan.Failed;
            await _dialogs.ShowAsync(Strings.Scan.FailedTitle, ex.Message);
        }
    }

    [RelayCommand]
    private async Task FixSelectedAsync()
    {
        var selected = Findings.Where(f => f.IsSelected && f.IsFixable).ToList();
        if (selected.Count == 0)
        {
            await _dialogs.ShowAsync(Strings.Scan.NothingSelected, Strings.Scan.NothingSelectedText);
            return;
        }

        using var operation = Activity.TryBegin(Strings.Scan.Fixing);
        if (operation is null)
        {
            await _dialogs.ShowAsync(Strings.Common.Busy, Strings.Common.BusyText);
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
            operation.EndText = applied > 0 ? Strings.Scan.FixesApplied : Strings.Common.NothingChanged;
        }
        catch (OperationCanceledException)
        {
            operation.EndText = Strings.Common.Cancelled;
        }
        catch (Exception ex)
        {
            _engine.Context.Log.Error(ex, "Fixing failed");
            operation.EndText = Strings.Scan.FixingFailed;
            await _dialogs.ShowAsync(Strings.Scan.FixingFailed, ex.Message);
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
                Strings.Scan.OptionalLeftOut,
                Strings.Scan.OptionalLeftOutText(optional));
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
                await _dialogs.ShowAsync(Strings.Scan.NoReport, Strings.Scan.NoReportText);
                return;
            }

            var path = await _storage.SaveFileAsync(Strings.Scan.SaveReportTitle, $"nyxrepair-report-{DateTime.Now:yyyyMMdd-HHmm}.txt");
            if (path is null)
            {
                return;
            }

            await File.WriteAllTextAsync(path, report);
            Activity.StatusText = Strings.Scan.ReportSaved(path);
        }
        catch (Exception ex)
        {
            await _dialogs.ShowAsync(Strings.Scan.ReportNotSaved, ex.Message);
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
            ? Strings.Scan.Summary.NothingFound
            : Strings.Scan.Summary.Counts(errors, warnings, infos, fixable);
        if (failed > 0)
        {
            text += " " + Strings.Scan.Summary.Failed(failed);
        }

        if (skipped > 0)
        {
            text += " " + Strings.Scan.Summary.Skipped(skipped);
        }

        return cancelled ? Strings.Scan.Summary.Cancelled(text) : text;
    }
}
