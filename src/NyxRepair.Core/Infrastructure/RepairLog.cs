namespace NyxRepair.Core.Infrastructure;

public enum LogLevel
{
    Debug,
    Info,
    Success,
    Warning,
    Error,
}

public sealed record LogEntry(DateTimeOffset Time, LogLevel Level, string Message)
{
    public override string ToString() => $"{Time:yyyy-MM-dd HH:mm:ss} [{Level}] {Message}";
}

/// <summary>
/// Writes to a daily file and raises <see cref="EntryWritten"/> for the UI. Logging failures
/// are swallowed: a full disk or a locked file must never take a repair down with it.
/// </summary>
public sealed class RepairLog : IDisposable
{
    private readonly object _gate = new();
    private StreamWriter? _writer;

    public RepairLog(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            FilePath = Path.Combine(directory, $"nyxrepair-{DateTime.Now:yyyyMMdd}.log");
            // Shared so the app and the command line can log at the same time.
            var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception)
        {
            _writer = null;
        }
    }

    public string? FilePath { get; }

    /// <summary>Raised on whatever thread logged. UI subscribers have to marshal to their own thread.</summary>
    public event Action<LogEntry>? EntryWritten;

    public void Write(LogLevel level, string message)
    {
        var entry = new LogEntry(DateTimeOffset.Now, level, message);
        lock (_gate)
        {
            try
            {
                _writer?.WriteLine(entry.ToString());
            }
            catch (Exception)
            {
                _writer = null;
            }
        }

        try
        {
            EntryWritten?.Invoke(entry);
        }
        catch (Exception)
        {
            // A broken subscriber must not break the code that logged.
        }
    }

    public void Debug(string message) => Write(LogLevel.Debug, message);

    public void Info(string message) => Write(LogLevel.Info, message);

    public void Success(string message) => Write(LogLevel.Success, message);

    public void Warn(string message) => Write(LogLevel.Warning, message);

    public void Error(string message) => Write(LogLevel.Error, message);

    public void Error(string message, Exception exception) => Write(LogLevel.Error, $"{message}: {exception}");

    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
