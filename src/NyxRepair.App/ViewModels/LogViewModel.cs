using Avalonia.Media;

namespace NyxRepair.App.ViewModels;

public sealed record LogRow(string Text, IBrush Brush, LogLevel Level);

public sealed partial class LogViewModel : PageViewModel
{
    private const int Keep = 5000;
    private const int Show = 2000;

    private readonly RepairContext _context;
    private readonly List<LogRow> _all = [];

    [ObservableProperty]
    private bool _showDebug;

    public LogViewModel(RepairContext context)
    {
        _context = context;
        CrashLog.Log = context.Log;

        // Entries are written from whatever thread logs them.
        context.Log.EntryWritten += entry => Dispatcher.UIThread.Post(() => Add(entry));
    }

    public override string Title => "Log";

    public override string Glyph => "\uE9F9";

    public string LogFile => _context.Log.FilePath ?? "(not writable)";

    public ObservableCollection<LogRow> Entries { get; } = [];

    partial void OnShowDebugChanged(bool value)
    {
        Entries.Clear();
        foreach (var row in _all.Where(r => value || r.Level != LogLevel.Debug).TakeLast(Show))
        {
            Entries.Add(row);
        }
    }

    [RelayCommand]
    private void OpenLogFolder() => StorageService.OpenFolder(_context.Paths.Logs);

    [RelayCommand]
    private void Clear()
    {
        _all.Clear();
        Entries.Clear();
    }

    private void Add(LogEntry entry)
    {
        var row = new LogRow($"{entry.Time:HH:mm:ss}  {entry.Message}", Palette.For(entry.Level), entry.Level);
        _all.Add(row);
        if (_all.Count > Keep)
        {
            _all.RemoveRange(0, _all.Count - Keep);
        }

        if (!ShowDebug && entry.Level == LogLevel.Debug)
        {
            return;
        }

        Entries.Add(row);
        while (Entries.Count > Show)
        {
            Entries.RemoveAt(0);
        }
    }
}
