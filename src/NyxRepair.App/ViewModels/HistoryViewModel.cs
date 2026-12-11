namespace NyxRepair.App.ViewModels;

public sealed partial class JournalItemViewModel(JournalEntry entry, Func<JournalItemViewModel, Task> undo) : ObservableObject
{
    public JournalEntry Entry { get; } = entry;

    public string Title => Entry.Title;

    public string When => $"{Entry.AppliedAt:yyyy-MM-dd HH:mm}";

    public bool CanUndo => Entry.CanUndo;

    public string StatusText => Entry.UndoneAt is { } undone
        ? Strings.History.UndoneAt(undone.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture))
        : Entry.Actions.Count > 0 ? Strings.History.CanUndo(Entry.Actions.Count) : Strings.History.NoUndo;

    public string StatusGlyph => Entry.UndoneAt is not null ? Palette.GlyphUndo : Entry.Actions.Count > 0 ? Palette.GlyphCheck : Palette.GlyphRepair;

    public Avalonia.Media.IBrush StatusBrush => Entry.UndoneAt is not null ? Palette.Muted : Entry.Actions.Count > 0 ? Palette.Ok : Palette.Accent;

    public Avalonia.Media.IBrush StatusSoftBrush => Entry.UndoneAt is not null ? Palette.MutedSoft : Entry.Actions.Count > 0 ? Palette.OkSoft : Palette.AccentSoft;

    public string NotesText => string.Join(Environment.NewLine, Entry.Notes);

    public bool HasNotes => Entry.Notes.Count > 0;

    public string? BackupDirectory => Entry.BackupDirectory;

    [RelayCommand]
    private Task UndoAsync() => undo(this);

    [RelayCommand]
    private void OpenBackup()
    {
        if (Entry.BackupDirectory is { } dir)
        {
            StorageService.OpenFolder(dir);
        }
    }
}

public sealed partial class HistoryViewModel : PageViewModel
{
    private readonly RepairEngine _engine;
    private readonly IDialogService _dialogs;

    [ObservableProperty]
    private bool _hasEntries;

    public HistoryViewModel(RepairEngine engine, ActivityService activity, IDialogService dialogs)
    {
        _engine = engine;
        _dialogs = dialogs;
        Activity = activity;

        // The journal is saved from worker threads while fixes run.
        engine.Context.Journal.Changed += () => Dispatcher.UIThread.Post(() => Refresh());
        Refresh();
    }

    public override string Title => Strings.History.Title;

    public override string Glyph => "\uE81C";

    public ActivityService Activity { get; }

    public ObservableCollection<JournalItemViewModel> Entries { get; } = [];

    public override void OnShown() => Refresh();

    public override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        Refresh();
    }

    [RelayCommand]
    private void Refresh()
    {
        Entries.Clear();
        foreach (var entry in _engine.Context.Journal.Load().OrderByDescending(e => e.AppliedAt))
        {
            Entries.Add(new JournalItemViewModel(entry, UndoAsync));
        }

        HasEntries = Entries.Count > 0;
    }

    [RelayCommand]
    private void OpenBackups() => StorageService.OpenFolder(_engine.Context.Paths.Backups);

    private async Task UndoAsync(JournalItemViewModel item)
    {
        var actions = string.Join(Environment.NewLine, item.Entry.Actions.Select(a => $"• {a.Kind}: {a.Path}{(a.Name is null ? "" : $" ({a.Name})")}"));
        if (!await _dialogs.ConfirmAsync(Strings.History.UndoQuestion(item.Title), Strings.History.UndoText(item.When), actions, Strings.History.UndoButton, Strings.Common.Cancel))
        {
            return;
        }

        using var operation = Activity.TryBegin(Strings.History.Undoing(item.Title), cancellable: false);
        if (operation is null)
        {
            await _dialogs.ShowAsync(Strings.Common.Busy, Strings.Common.BusyNoCancel);
            return;
        }

        try
        {
            var result = await _engine.UndoAsync(item.Entry, operation.Progress, operation.Token);
            operation.EndText = result.Message;
            await _dialogs.ShowAsync(result.Success ? Strings.History.Undone : Strings.History.UndoNotFinished, result.Message, string.Join(Environment.NewLine, result.Details));
        }
        catch (Exception ex)
        {
            operation.EndText = Strings.History.UndoFailed;
            await _dialogs.ShowAsync(Strings.History.UndoFailed, ex.Message);
        }

        Refresh();
    }
}
