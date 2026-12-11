using NyxRepair.Core.Native;

namespace NyxRepair.App.ViewModels;

/// <summary>A choice in the language list. No code means "follow Windows".</summary>
public sealed partial class LanguageOption(string? code) : ObservableObject
{
    public string? Code { get; } = code;

    public string Name => Code is null
        ? Strings.App.LanguageSystem(Localizer.SystemLanguage.NativeName)
        : Capitalise(CultureInfo.GetCultureInfo(Code).NativeName);

    /// <summary>The "follow Windows" entry is worded in the current language.</summary>
    public void Refresh() => OnPropertyChanged(nameof(Name));

    // Native names start in lower case in several languages ("svenska"), which looks wrong
    // as a list entry.
    private static string Capitalise(string name) =>
        name.Length == 0 ? name : char.ToUpper(name[0], CultureInfo.GetCultureInfo("en")) + name[1..];
}

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly RepairContext _context;

    // Off while the constructor shows the saved choice, which is no change to save or apply.
    private readonly bool _ready;

    [ObservableProperty]
    private PageViewModel? _selectedPage;

    [ObservableProperty]
    private LanguageOption? _selectedLanguage;

    public MainWindowViewModel(
        RepairContext context,
        DialogViewModel dialog,
        ActivityService activity,
        NavigationService navigation,
        OverviewViewModel overview,
        ScanViewModel scan,
        ToolsViewModel tools,
        SourcesViewModel sources,
        HistoryViewModel history,
        LogViewModel log)
    {
        _context = context;
        Dialog = dialog;
        Activity = activity;
        Pages = [overview, scan, tools, sources, history, log];
        navigation.Requested += type => SelectedPage = Pages.FirstOrDefault(p => p.GetType() == type) ?? SelectedPage;
        SelectedPage = overview;

        Languages = [new LanguageOption(null), .. Localizer.Available.Select(c => new LanguageOption(c.Name))];
        var saved = context.Settings.Current.Language;
        SelectedLanguage = Languages.FirstOrDefault(l => string.Equals(l.Code, saved, StringComparison.OrdinalIgnoreCase)) ?? Languages[0];
        _ready = true;
    }

    public string Title { get; } = $"NyxRepair {RepairInfo.Version}";

    public string Version => Strings.App.Version(RepairInfo.Version);

    public string ElevationText => Privileges.IsElevated()
        ? Strings.App.Elevated
        : Strings.App.NotElevated;

    public IReadOnlyList<LanguageOption> Languages { get; }

    public string ElevationGlyph { get; } = Privileges.IsElevated() ? Palette.GlyphAdmin : Palette.GlyphWarning;

    public Avalonia.Media.IBrush ElevationBrush { get; } = Privileges.IsElevated() ? Palette.Ok : Palette.Warning;

    public DialogViewModel Dialog { get; }

    public ActivityService Activity { get; }

    public IReadOnlyList<PageViewModel> Pages { get; }

    partial void OnSelectedPageChanged(PageViewModel? value) => value?.OnShown();

    partial void OnSelectedLanguageChanged(LanguageOption? value)
    {
        // The combo box can clear its selection for a moment while it is being set up.
        if (value is null || !_ready)
        {
            return;
        }

        _context.Settings.Update(s => s.Language = value.Code);
        Localizer.Use(value.Code);

        // Text in the views follows by itself; what the view models worked out is redone.
        // Scan results keep the language they were found in until the next scan.
        foreach (var option in Languages)
        {
            option.Refresh();
        }

        foreach (var page in Pages)
        {
            page.OnLanguageChanged();
        }

        Activity.OnLanguageChanged();

        OnPropertyChanged(nameof(Version));
        OnPropertyChanged(nameof(ElevationText));
    }
}
