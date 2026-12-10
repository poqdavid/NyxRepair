using System.ComponentModel;
using Avalonia.Media;
using NyxRepair.Core.Servicing;

namespace NyxRepair.App.ViewModels;

public sealed record OverviewRow(string Label, string Value, string Glyph, IBrush Brush, bool IsFlagged);

public sealed partial class OverviewViewModel : PageViewModel
{
    // The facts people look for first get a tile; the rest go in the list below them.
    private static readonly Dictionary<string, string> TileGlyphs = new(StringComparer.Ordinal)
    {
        ["Windows"] = "\uE770",
        ["Installed cumulative update"] = "\uE895",
        ["Checkpoint (staged baseline)"] = "\uE7B8",
        ["Servicing stack"] = "\uE90F",
        ["System drive free space"] = "\uEDA2",
        ["Architecture"] = "\uE950",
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

    public override string Title => "Overview";

    public override string Glyph => "\uE80F";

    public ScanViewModel Scan { get; }

    public ObservableCollection<OverviewRow> Tiles { get; } = [];

    public ObservableCollection<OverviewRow> Details { get; } = [];

    public string HeroGlyph => !Scan.HasScanned
        ? Palette.GlyphShield
        : Scan.ErrorCount > 0 || Scan.WarningCount > 0 ? Palette.GlyphWarning : Palette.GlyphCheck;

    public string HeroTitle => !Scan.HasScanned
        ? "Ready to check this PC"
        : Scan.ErrorCount > 0
            ? $"{Scan.ErrorCount} problem{(Scan.ErrorCount == 1 ? "" : "s")} found"
            : Scan.WarningCount > 0
                ? $"{Scan.WarningCount} thing{(Scan.WarningCount == 1 ? "" : "s")} worth a look"
                : "No problems found";

    public string HeroText => !Scan.HasScanned
        ? "A scan reads the CBS logs and the component store and tells you what it finds. It changes nothing."
        : Scan.Summary;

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
                    TileGlyphs.TryGetValue(item.Label, out var glyph) ? glyph : Palette.GlyphInfo,
                    Palette.For(item.Flag),
                    item.Flag is not null);
                (TileGlyphs.ContainsKey(item.Label) ? Tiles : Details).Add(row);
            }

            Updated = $"Read at {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            _context.Log.Error(ex, "Reading the overview failed");
            Updated = $"Couldn't read everything: {ex.Message}";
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
