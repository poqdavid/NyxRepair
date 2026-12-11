using System.ComponentModel;
using Avalonia.Media;
using NyxRepair.Core.Servicing;

namespace NyxRepair.App.ViewModels;

public sealed record OverviewRow(string Label, string Value, string Glyph, IBrush Brush, bool IsFlagged);

public sealed partial class OverviewViewModel : PageViewModel
{
    // The facts people look for first get a tile; the rest go in the list below them. Keyed
    // by the facts' ids, which don't change with the language.
    private static readonly Dictionary<string, string> TileGlyphs = new(StringComparer.Ordinal)
    {
        ["windows"] = "\uE770",
        ["lcu"] = "\uE895",
        ["checkpoint"] = "\uE7B8",
        ["ssu"] = "\uE90F",
        ["disk"] = "\uEDA2",
        ["arch"] = "\uE950",
    };

    private readonly RepairContext _context;
    private readonly NavigationService _navigation;
    private bool _loaded;

    [ObservableProperty]
    private string _updated = "";

    public OverviewViewModel(RepairContext context, NavigationService navigation, ScanViewModel scan)
    {
        _context = context;
        _navigation = navigation;
        Scan = scan;

        // The summary card follows the scan page, so it changes the moment a scan ends.
        scan.PropertyChanged += OnScanChanged;
    }

    public override string Title => Strings.Overview.Title;

    public override string Glyph => "\uE80F";

    public ScanViewModel Scan { get; }

    public ObservableCollection<OverviewRow> Tiles { get; } = [];

    public ObservableCollection<OverviewRow> Details { get; } = [];

    public string HeroGlyph => !Scan.HasScanned
        ? Palette.GlyphShield
        : Scan.ErrorCount > 0 || Scan.WarningCount > 0 ? Palette.GlyphWarning : Palette.GlyphCheck;

    public string HeroTitle => !Scan.HasScanned
        ? Strings.Overview.Hero.Ready
        : Scan.ErrorCount > 0
            ? Strings.Overview.Hero.Problems(Scan.ErrorCount)
            : Scan.WarningCount > 0
                ? Strings.Overview.Hero.WorthALook(Scan.WarningCount)
                : Strings.Overview.Hero.AllClear;

    public string HeroText => !Scan.HasScanned
        ? Strings.Overview.Hero.Text
        : Scan.Summary;

    public override void OnLanguageChanged()
    {
        base.OnLanguageChanged();

        // The facts' labels and values come from Core in the language at the time.
        if (_loaded)
        {
            RefreshCommand.Execute(null);
        }
    }

    public override void OnShown()
    {
        if (!_loaded)
        {
            _loaded = true;
            RefreshCommand.Execute(null);
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            var items = await Task.Run(() => SystemOverview.Collect(_context));
            Tiles.Clear();
            Details.Clear();
            foreach (var item in items)
            {
                var row = new OverviewRow(
                    item.Label,
                    item.Value,
                    TileGlyphs.TryGetValue(item.Id, out var glyph) ? glyph : Palette.GlyphInfo,
                    Palette.For(item.Flag),
                    item.Flag is not null);
                (TileGlyphs.ContainsKey(item.Id) ? Tiles : Details).Add(row);
            }

            Updated = Strings.Overview.ReadAt((DateTime.Now).ToString("HH:mm:ss", CultureInfo.CurrentCulture));
        }
        catch (Exception ex)
        {
            _context.Log.Error(ex, "Reading the overview failed");
            Updated = Strings.Overview.ReadFailed(ex.Message);
        }
    }

    [RelayCommand]
    private void ScanNow()
    {
        _navigation.GoTo<ScanViewModel>();
        if (Scan.ScanCommand.CanExecute(null))
        {
            Scan.ScanCommand.Execute(null);
        }
    }

    private void OnScanChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ScanViewModel.HasScanned) or nameof(ScanViewModel.ErrorCount)
            or nameof(ScanViewModel.WarningCount) or nameof(ScanViewModel.Summary))
        {
            OnPropertyChanged(nameof(HeroGlyph));
            OnPropertyChanged(nameof(HeroTitle));
            OnPropertyChanged(nameof(HeroText));
        }
    }
}
