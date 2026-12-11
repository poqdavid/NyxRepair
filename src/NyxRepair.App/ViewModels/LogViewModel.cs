using Avalonia.Media;
using Serilog.Events;

namespace NyxRepair.App.ViewModels;

public sealed record LogRow(string Text, IBrush Brush, bool IsDebug);

public sealed partial class LogViewModel : PageViewModel
{
    private const int Show = 2000;

    private readonly RepairContext _context;
    private readonly List<LogRow> _all = [];

    [ObservableProperty]
    private bool _showDebug;

    public LogViewModel(RepairContext context, LogFeed feed)
    {
        _context = context;

        // Events arrive on whatever thread logged them. What was logged before this page
        // existed (startup, the first scan) comes back from the feed first.
        foreach (var logEvent in feed.Attach(e => Dispatcher.UIThread.Post(() => Add(e))))
        {
            Add(logEvent);
        }
    }

    public override string Title => Strings.Log.Title;

    public override string Glyph => "";

    public string LogFolder => _context.Paths.Logs;

    public ObservableCollection<LogRow> Entries { get; } = [];

    partial void OnShowDebugChanged(bool value)
    {
        Entries.Clear();
        foreach (var row in _all.Where(r => value || !r.IsDebug).TakeLast(Show))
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

    private void Add(LogEvent logEvent)
    {
        var text = $"{logEvent.Timestamp.ToLocalTime():HH:mm:ss}  {logEvent.RenderText()}";

        // The file has the whole stack trace; a line on screen only needs to say what went wrong.
        if (logEvent.Exception is { } exception)
        {
            text += $" ({exception.GetType().Name}: {exception.Message})";
        }

        var row = new LogRow(text, Palette.For(logEvent), logEvent.Level <= LogEventLevel.Debug);
        _all.Add(row);
        if (_all.Count > LogFeed.Capacity)
        {
            _all.RemoveRange(0, _all.Count - LogFeed.Capacity);
        }

        if (!ShowDebug && row.IsDebug)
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
