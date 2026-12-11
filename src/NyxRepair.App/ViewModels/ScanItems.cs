using Avalonia.Media;

namespace NyxRepair.App.ViewModels;

public sealed partial class CheckItemViewModel(ICheck check) : ObservableObject
{
    [ObservableProperty]
    private string _statusText = Strings.Scan.Status.NotRun;

    // Kept so a change of language can redo the status in the new one.
    private Func<string> _status = () => Strings.Scan.Status.NotRun;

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

    public string CategoryText
    {
        get
        {
            var category = Check.Category switch
            {
                CheckCategory.WindowsUpdate => Strings.Scan.Category.WindowsUpdate,
                CheckCategory.ComponentStore => Strings.Scan.Category.ComponentStore,
                CheckCategory.ServicingLogs => Strings.Scan.Category.ServicingLogs,
                CheckCategory.WindowsParts => Strings.Scan.Category.WindowsParts,
                _ => Strings.Scan.Category.System,
            };
            return Check.IsSlow ? Strings.Scan.Category.Slow(category) : category;
        }
    }

    public void Reset(bool willRun)
    {
        IsRunning = false;
        Message = null;
        Set(() => willRun ? Strings.Scan.Status.Waiting : Check.IsSlow ? Strings.Scan.Status.NotRunSlow : Strings.Scan.Status.NotRun, Palette.Muted, Palette.MutedSoft, Palette.GlyphDash);
    }

    public void SetRunning()
    {
        IsRunning = true;
        Set(() => Strings.Scan.Status.Checking, Palette.Accent, Palette.AccentSoft, Palette.GlyphSync);
    }

    public void SetResult(CheckResult result)
    {
        IsRunning = false;
        Message = result.Message;
        var worst = result.Findings.Count == 0 ? Severity.Info : result.Findings.Max(f => f.Severity);
        switch (result.Status)
        {
            case CheckStatus.Passed:
                Set(() => Strings.Scan.Status.Ok, Palette.Ok, Palette.OkSoft, Palette.GlyphCheck);
                break;
            case CheckStatus.Found:
                Set(() => Strings.Scan.Status.Found(result.Findings.Count), Palette.For(worst), Palette.SoftFor(worst), Palette.GlyphFor(worst));
                break;
            case CheckStatus.Failed:
                Set(() => Strings.Scan.Status.Failed, Palette.Error, Palette.ErrorSoft, Palette.GlyphCancel);
                break;
            case CheckStatus.Skipped:
                Set(() => Strings.Scan.Status.Skipped, Palette.Muted, Palette.MutedSoft, Palette.GlyphDash);
                break;
            default:
                Set(() => result.Status == CheckStatus.Cancelled ? Strings.Scan.Status.Cancelled : Strings.Scan.Status.NotRun, Palette.Muted, Palette.MutedSoft, Palette.GlyphDash);
                break;
        }
    }

    /// <summary>Redoes the texts after a change of language.</summary>
    public void Refresh()
    {
        StatusText = _status();
        OnPropertyChanged(string.Empty);
    }

    private void Set(Func<string> text, IBrush brush, IBrush soft, string glyph)
    {
        _status = text;
        StatusText = text();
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
        Severity.Error => Strings.Scan.Finding.Error,
        Severity.Warning => Strings.Scan.Finding.Warning,
        _ => Strings.Scan.Finding.Note,
    };

    public IBrush SeverityBrush => Palette.For(Finding.Severity);

    public IBrush SeveritySoftBrush => Palette.SoftFor(Finding.Severity);

    public string SeverityGlyph => Palette.GlyphFor(Finding.Severity);

    public bool IsFixable => Fix is not null && !IsFixed;

    public bool HasFix => Fix is not null;

    public string FixText => IsFixed
        ? Strings.Scan.Finding.Fixed
        : Fix is null ? Strings.Scan.Finding.NoFix : Fix.Title;

    public IBrush FixBrush => IsFixed ? Palette.Ok : Fix is null ? Palette.Muted : Palette.Accent;

    public IBrush FixSoftBrush => IsFixed ? Palette.OkSoft : Fix is null ? Palette.MutedSoft : Palette.AccentSoft;

    public string FixGlyph => IsFixed ? Palette.GlyphCheck : Palette.GlyphRepair;

    public string RiskText => Fix is null ? "" : Strings.Scan.Finding.Risk(Fix.Risk);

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
