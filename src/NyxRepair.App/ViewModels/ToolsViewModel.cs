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

    public string RiskText => $"{Tool.Risk} risk";

    public IBrush RiskBrush => Palette.For(Tool.Risk);

    public IBrush RiskSoftBrush => Palette.SoftFor(Tool.Risk);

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

    public override string Title => "Tools";

    public override string Glyph => "\uE90F";

    public ActivityService Activity { get; }

    public ObservableCollection<ToolItemViewModel> Tools { get; } = [];

    private async Task RunToolAsync(ToolItemViewModel item)
    {
        using var operation = Activity.TryBegin(item.Title);
        if (operation is null)
        {
            await _dialogs.ShowAsync("Busy", "Something else is running. Wait for it to finish, or cancel it in the status bar.");
            return;
        }

        try
        {
            var result = await _workflow.RunAsync(item.Tool, Array.Empty<Finding>(), operation);
            operation.EndText = result is null ? "Nothing was changed" : result.Message;
        }
        catch (OperationCanceledException)
        {
            operation.EndText = "Cancelled";
        }
        catch (Exception ex)
        {
            _context.Log.Error(ex, "{ToolTitle} failed", item.Title);
            operation.EndText = $"{item.Title} failed";
            await _dialogs.ShowAsync($"{item.Title} failed", ex.Message);
        }
    }
}
