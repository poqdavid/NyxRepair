using Avalonia.Media;

namespace NyxRepair.App.ViewModels;

public sealed partial class CheckItemViewModel(ICheck check) : ObservableObject
{
    [ObservableProperty]
    private string _statusText = "Not run";

    [ObservableProperty]
    private IBrush _statusBrush = Palette.Muted;

    [ObservableProperty]
    private IBrush _statusSoftBrush = Palette.MutedSoft;

    [ObservableProperty]
    private string _statusGlyph = Palette.GlyphDash;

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
        CheckCategory.WindowsParts => "Windows parts",
        _ => "System",
    } + (Check.IsSlow ? " · slow" : "");

    public void Reset(bool willRun)
    {
        IsRunning = false;
        Message = null;
        Set(willRun ? "Waiting" : Check.IsSlow ? "Not run (slow)" : "Not run", Palette.Muted, Palette.MutedSoft, Palette.GlyphDash);
    }

    public void SetRunning()
    {
        IsRunning = true;
        Set("Checking", Palette.Accent, Palette.AccentSoft, Palette.GlyphSync);
    }

    public void SetResult(CheckResult result)
    {
        IsRunning = false;
        Message = result.Message;
        var worst = result.Findings.Count == 0 ? Severity.Info : result.Findings.Max(f => f.Severity);
        switch (result.Status)
        {
            case CheckStatus.Passed:
                Set("OK", Palette.Ok, Palette.OkSoft, Palette.GlyphCheck);
                break;
            case CheckStatus.Found:
                Set($"{result.Findings.Count} found", Palette.For(worst), Palette.SoftFor(worst), Palette.GlyphFor(worst));
                break;
            case CheckStatus.Failed:
                Set("Check failed", Palette.Error, Palette.ErrorSoft, Palette.GlyphCancel);
                break;
            case CheckStatus.Skipped:
                Set("Skipped", Palette.Muted, Palette.MutedSoft, Palette.GlyphDash);
                break;
            default:
                Set(result.Status == CheckStatus.Cancelled ? "Cancelled" : "Not run", Palette.Muted, Palette.MutedSoft, Palette.GlyphDash);
                break;
        }
    }

    private void Set(string text, IBrush brush, IBrush soft, string glyph)
    {
        StatusText = text;
        StatusBrush = brush;
        StatusSoftBrush = soft;
        StatusGlyph = glyph;
    }
}

public sealed partial class FindingItemViewModel(Finding finding, ICheck check, IFix? fix) : ObservableObject
{
    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFixable))]
    [NotifyPropertyChangedFor(nameof(FixText))]
    [NotifyPropertyChangedFor(nameof(FixBrush))]
    [NotifyPropertyChangedFor(nameof(FixSoftBrush))]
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
        _ => "Note",
    };

    public IBrush SeverityBrush => Palette.For(Finding.Severity);

    public IBrush SeveritySoftBrush => Palette.SoftFor(Finding.Severity);

    public string SeverityGlyph => Palette.GlyphFor(Finding.Severity);

    public bool IsFixable => Fix is not null && !IsFixed;

    public bool HasFix => Fix is not null;

    public string FixText => IsFixed
        ? "Fixed. Scan again to confirm."
        : Fix is null ? "No automatic fix" : Fix.Title;

    public IBrush FixBrush => IsFixed ? Palette.Ok : Fix is null ? Palette.Muted : Palette.Accent;

    public IBrush FixSoftBrush => IsFixed ? Palette.OkSoft : Fix is null ? Palette.MutedSoft : Palette.AccentSoft;

    public string FixGlyph => IsFixed ? Palette.GlyphCheck : Palette.GlyphRepair;

    public string RiskText => Fix is null ? "" : $"{Fix.Risk} risk";

    public IBrush RiskBrush => Fix is null ? Palette.Muted : Palette.For(Fix.Risk);

    public IBrush RiskSoftBrush => Fix is null ? Palette.MutedSoft : Palette.SoftFor(Fix.Risk);

    public bool ShowRisk => Fix is not null && !IsFixed;

    /// <summary>A fix that is a choice rather than a repair; Select all fixable leaves it unticked.</summary>
    public bool IsOptional => Finding.IsOptional;

    public bool ShowOptional => IsOptional && Fix is not null && !IsFixed;

    public void MarkFixed()
    {
        IsFixed = true;
        IsSelected = false;
        OnPropertyChanged(nameof(FixGlyph));
        OnPropertyChanged(nameof(ShowRisk));
        OnPropertyChanged(nameof(ShowOptional));
    }
}
