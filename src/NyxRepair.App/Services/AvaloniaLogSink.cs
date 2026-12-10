using Avalonia.Logging;
using AvaloniaLevel = Avalonia.Logging.LogEventLevel;
using SerilogLevel = Serilog.Events.LogEventLevel;

namespace NyxRepair.App.Services;

/// <summary>
/// Sends Avalonia's own warnings and errors (failed bindings, layout loops, platform
/// trouble) to the NyxRepair log. LogToTrace only shows them to an attached debugger, so a
/// user's report would never contain them. Avalonia writes Serilog-style message templates,
/// so they pass straight through with their properties.
/// </summary>
public sealed class AvaloniaLogSink(Serilog.ILogger log) : ILogSink
{
    private readonly Serilog.ILogger _log = log.ForContext("Source", "Avalonia");

    // Below Warning, Avalonia only reports on its own internals, which would bury the lines
    // that matter.
    public bool IsEnabled(AvaloniaLevel level, string area) => level >= AvaloniaLevel.Warning;

    public void Log(AvaloniaLevel level, string area, object? source, string messageTemplate) =>
        Log(level, area, source, messageTemplate, []);

    public void Log(AvaloniaLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
    {
        if (!IsEnabled(level, area))
        {
            return;
        }

        _log.ForContext("Area", area)
            .ForContext("Origin", source?.GetType().Name)
            .Write(Map(level), messageTemplate, propertyValues);
    }

    private static SerilogLevel Map(AvaloniaLevel level) => level switch
    {
        AvaloniaLevel.Verbose => SerilogLevel.Verbose,
        AvaloniaLevel.Debug => SerilogLevel.Debug,
        AvaloniaLevel.Information => SerilogLevel.Information,
        AvaloniaLevel.Warning => SerilogLevel.Warning,
        AvaloniaLevel.Error => SerilogLevel.Error,
        _ => SerilogLevel.Fatal,
    };
}
