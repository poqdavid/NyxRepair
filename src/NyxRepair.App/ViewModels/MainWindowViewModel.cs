using NyxRepair.Core.Native;

namespace NyxRepair.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    [ObservableProperty]
    private PageViewModel? _selectedPage;

    public MainWindowViewModel(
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
        Dialog = dialog;
        Activity = activity;
        Pages = [overview, scan, tools, sources, history, log];
        navigation.Requested += type => SelectedPage = Pages.FirstOrDefault(p => p.GetType() == type) ?? SelectedPage;
        SelectedPage = overview;
    }

    public string Title { get; } = $"NyxRepair {RepairInfo.Version}";

    public string Version { get; } = $"Version {RepairInfo.Version}";

    public string ElevationText { get; } = Privileges.IsElevated()
        ? "Running as administrator"
        : "Not running as administrator: checks are limited and fixes are off";

    public string ElevationGlyph { get; } = Privileges.IsElevated() ? Palette.GlyphAdmin : Palette.GlyphWarning;

    public Avalonia.Media.IBrush ElevationBrush { get; } = Privileges.IsElevated() ? Palette.Ok : Palette.Warning;

    public DialogViewModel Dialog { get; }

    public ActivityService Activity { get; }

    public IReadOnlyList<PageViewModel> Pages { get; }

    partial void OnSelectedPageChanged(PageViewModel? value) => value?.OnShown();
}
