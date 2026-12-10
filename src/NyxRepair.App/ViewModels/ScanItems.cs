using Avalonia.Media;

namespace NyxRepair.App.ViewModels;

public sealed partial class CheckItemViewModel(ICheck check) : ObservableObject
{
    [ObservableProperty]
    private string _statusText = "Not run";

    [ObservableProperty]
    private IBrush _statusBrush = Palette.Muted;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private bool _isRunning;

    public ICheck Check { get; } = check;

    public string Title => Check.Title;

    public string Description => Check.Description;

    public string CategoryText => Check.Category switch
    {
        CheckCategory.WindowsUpdate => "Windows Update",
        CheckCategory.ComponentStore => "Component store",
        CheckCategory.ServicingLogs => "Servicing logs",
        CheckCategory.Languages => "Languages",
        _ => "System",
    } + (Check.IsSlow ? ", slow" : "");

    public void Reset(bool willRun)
    {
        IsRunning = false;
        Message = null;
        StatusText = willRun ? "Waiting" : Check.IsSlow ? "Not run (slow)" : "Not run";
        StatusBrush = Palette.Muted;
    }

    public void SetRunning()
    {
        IsRunning = true;
        StatusText = "Checking...";
        StatusBrush = Palette.Info;
    }

    public void SetResult(CheckResult result)
    {
        IsRunning = false;
        Message = result.Message;
        var worst = result.Findings.Count == 0 ? (Severity?)null : result.Findings.Max(f => f.Severity);
        (StatusText, StatusBrush) = result.Status switch
        {
            CheckStatus.Passed => ("OK", Palette.Ok),
            CheckStatus.Found => ($"{result.Findings.Count} found", Palette.For(worst)),
            CheckStatus.Failed => ("Check failed", Palette.Error),
            CheckStatus.Skipped => ("Skipped", Palette.Muted),
            CheckStatus.Cancelled => ("Cancelled", Palette.Muted),
            _ => ("Not run", Palette.Muted),
        };
    }
}

public sealed partial class FindingItemViewModel(Finding finding, ICheck check, IFix? fix) : ObservableObject
{
    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFixable))]
    [NotifyPropertyChangedFor(nameof(FixText))]
    private bool _isFixed;

    public Finding Finding { get; } = finding;

    public IFix? Fix { get; } = fix;

    public string CheckTitle { get; } = check.Title;

    public string Title => Finding.Title;

    public string Summary => Finding.Summary;

    public bool HasSummary => Finding.Summary.Length > 0;

    public string DetailsText { get; } = string.Join(Environment.NewLine, finding.Details);

    public bool HasDetails => Finding.Details.Count > 0;

    public string SeverityText => Finding.Severity switch
    {
        Severity.Error => "Error",
        Severity.Warning => "Warning",
        _ => "Info",
    };

    public IBrush SeverityBrush => Palette.For(Finding.Severity);

    public bool IsFixable => Fix is not null && !IsFixed;

    public string FixText => IsFixed
        ? "Fixed. Scan again to confirm."
        : Fix is null ? "No automatic fix" : $"Fix: {Fix.Title} ({Fix.Risk.ToString().ToLowerInvariant()} risk)";

    public void MarkFixed()
    {
        IsFixed = true;
        IsSelected = false;
    }
}
