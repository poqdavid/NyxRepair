using Avalonia.Media;
using NyxRepair.Core.Fixes;

namespace NyxRepair.App.ViewModels;

public sealed partial class ToolItemViewModel(IFix tool, Func<ToolItemViewModel, Task> run) : ObservableObject
{
    private static readonly Dictionary<string, string> Glyphs = new(StringComparer.Ordinal)
    {
        [FixIds.CheckpointManifests] = "\uE7B8",
        [FixIds.SetReoffer] = "\uE72C",
        [FixIds.CleanupMounts] = "\uE74D",
        [FixIds.ComponentCleanup] = "\uE7C3",
        [FixIds.RestoreHealth] = "\uE90F",
        [FixIds.SystemFileCheck] = "\uEA18",
        [FixIds.ResetUpdateCache] = "\uE895",
        [FixIds.CollectLogs] = "\uE9F9",
    };

    public IFix Tool { get; } = tool;

    public string Title => Tool.Title;

    public string Description => Tool.Description;

    public string Glyph => Glyphs.TryGetValue(Tool.Id, out var glyph) ? glyph : Palette.GlyphRepair;

    public string RiskText => Strings.Scan.Finding.Risk(Tool.Risk);

    public IBrush RiskBrush => Palette.For(Tool.Risk);

    public IBrush RiskSoftBrush => Palette.SoftFor(Tool.Risk);

    /// <summary>Redoes the texts after a change of language.</summary>
    public void Refresh() => OnPropertyChanged(string.Empty);

    [RelayCommand]
    private Task RunAsync() => run(this);
}

public sealed partial class ToolsViewModel : PageViewModel
{
    private readonly FixWorkflow _workflow;
    private readonly IDialogService _dialogs;
    private readonly RepairContext _context;

    public ToolsViewModel(RepairEngine engine, ActivityService activity, FixWorkflow workflow, IDialogService dialogs)
    {
        _workflow = workflow;
        _dialogs = dialogs;
        _context = engine.Context;
        Activity = activity;
        foreach (var tool in engine.Tools)
        {
            Tools.Add(new ToolItemViewModel(tool, RunToolAsync));
        }
    }

    public override string Title => Strings.Tools.Title;

    public override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        foreach (var tool in Tools)
        {
            tool.Refresh();
        }
    }

    public override string Glyph => "\uE90F";

    public ActivityService Activity { get; }

    public ObservableCollection<ToolItemViewModel> Tools { get; } = [];

    private async Task RunToolAsync(ToolItemViewModel item)
    {
        using var operation = Activity.TryBegin(item.Title);
        if (operation is null)
        {
            await _dialogs.ShowAsync(Strings.Common.Busy, Strings.Common.BusyText);
            return;
        }

        try
        {
            var result = await _workflow.RunAsync(item.Tool, Array.Empty<Finding>(), operation);
            operation.EndText = result is null ? Strings.Common.NothingChanged : result.Message;
        }
        catch (OperationCanceledException)
        {
            operation.EndText = Strings.Common.Cancelled;
        }
        catch (Exception ex)
        {
            _context.Log.Error(ex, "{ToolTitle} failed", item.Title);
            operation.EndText = Strings.Tools.Failed(item.Title);
            await _dialogs.ShowAsync(Strings.Tools.Failed(item.Title), ex.Message);
        }
    }
}
