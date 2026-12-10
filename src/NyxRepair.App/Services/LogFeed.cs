using Serilog.Core;
using Serilog.Events;

namespace NyxRepair.App.Services;

/// <summary>
/// The Serilog sink behind the Log page. It keeps the most recent events, so the page shows
/// what was logged before it was first opened, and hands new ones to whoever is listening.
/// </summary>
public sealed class LogFeed : ILogEventSink
{
    public const int Capacity = 5000;

    private readonly object _gate = new();
    private readonly Queue<LogEvent> _recent = new();
    private Action<LogEvent>? _listeners;

    /// <summary>Called by Serilog on whatever thread logged.</summary>
    public void Emit(LogEvent logEvent)
    {
        Action<LogEvent>? listeners;
        lock (_gate)
        {
            _recent.Enqueue(logEvent);
            if (_recent.Count > Capacity)
            {
                _recent.Dequeue();
            }

            listeners = _listeners;
        }

        // Outside the lock, so a slow listener never holds up the code that logged.
        listeners?.Invoke(logEvent);
    }

    /// <summary>
    /// Starts sending new events to <paramref name="listener"/> and returns the ones kept so
    /// far. Both happen under one lock, so no event is missed or seen twice in between.
    /// </summary>
    public IReadOnlyList<LogEvent> Attach(Action<LogEvent> listener)
    {
        lock (_gate)
        {
            _listeners += listener;
            return _recent.ToArray();
        }
    }
}
