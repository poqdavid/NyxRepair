using NyxRepair.Core.Infrastructure;
using Serilog;
using Serilog.Context;
using Serilog.Core;
using Serilog.Events;

namespace NyxRepair.Core.Tests;

public sealed class LoggingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nyxrepair-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover folder in %TEMP% is not worth failing a test run over.
        }
    }

    [Fact]
    public void WritesDailyFileWithSourceAndScope()
    {
        var paths = new RepairPaths(_root);
        paths.EnsureCreated();
        var events = new List<LogEvent>();

        using (var logger = RepairLogging.Create(paths, "test", configuration => configuration.WriteTo.Sink(new Collector(events))))
        {
            using (LogContext.PushProperty(RepairLogging.FixProperty, "fix.restore-manifests"))
            {
                logger.ForContext<LoggingTests>().Success("Copied {File}", "a.manifest");
            }

            logger.Warning("Plain {Count}", 3);
        }

        var file = Assert.Single(Directory.GetFiles(paths.Logs));
        Assert.Matches(@"^nyxrepair-\d{8}\.log$", Path.GetFileName(file));

        var lines = File.ReadAllLines(file);
        Assert.Contains(lines, l => l.Contains("[INF] [test ") && l.EndsWith("LoggingTests [fix.restore-manifests]: Copied a.manifest"));

        // Without a source class or a running check or fix, the line still reads cleanly.
        Assert.Contains(lines, l => l.Contains("[WRN] [test ") && l.EndsWith("NyxRepair: Plain 3"));
    }

    [Fact]
    public void MarksSuccessAndRendersTextUnquoted()
    {
        var paths = new RepairPaths(_root);
        paths.EnsureCreated();
        var events = new List<LogEvent>();

        using (var logger = RepairLogging.Create(paths, "test", configuration => configuration.WriteTo.Sink(new Collector(events))))
        {
            logger.Success("Wrote {Keyform}\\{File}", "amd64_widget", "widget.dll");
            logger.Information("Checked {Count} files", 2);
            logger.Information("{Risk} risk, elevated: {Elevated}", FixRisk.Medium, true);
        }

        Assert.Equal(3, events.Count);
        Assert.True(events[0].IsSuccess());
        Assert.Equal(LogEventLevel.Information, events[0].Level);
        Assert.Equal(@"Wrote amd64_widget\widget.dll", events[0].RenderText());
        Assert.False(events[1].IsSuccess());
        Assert.Equal("Checked 2 files", events[1].RenderText());

        // Enums and booleans as plain text, not as JSON strings in quotes.
        Assert.Equal("Medium risk, elevated: True", events[2].RenderText());
    }

    private sealed class Collector(List<LogEvent> events) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => events.Add(logEvent);
    }
}
