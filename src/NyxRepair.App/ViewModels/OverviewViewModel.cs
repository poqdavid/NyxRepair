using Avalonia.Media;
using NyxRepair.Core.Servicing;

namespace NyxRepair.App.ViewModels;

public sealed record OverviewRow(string Label, string Value, IBrush Brush, bool IsFlagged);

public sealed partial class OverviewViewModel(RepairContext context, NavigationService navigation, ScanViewModel scan) : PageViewModel
{
    private bool _loaded;

    [ObservableProperty]
    private string _updated = "";

    public override string Title => "Overview";

    public override string Glyph => "";

    public ObservableCollection<OverviewRow> Items { get; } = [];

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
            var items = await Task.Run(() => SystemOverview.Collect(context));
            Items.Clear();
            foreach (var item in items)
            {
                Items.Add(new OverviewRow(item.Label, item.Value, Palette.For(item.Flag), item.Flag is not null));
            }

            Updated = $"Read {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            context.Log.Error("Reading the overview failed", ex);
            Updated = $"Couldn't read everything: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ScanNow()
    {
        navigation.GoTo<ScanViewModel>();
        if (scan.ScanCommand.CanExecute(null))
        {
            scan.ScanCommand.Execute(null);
        }
    }
}
