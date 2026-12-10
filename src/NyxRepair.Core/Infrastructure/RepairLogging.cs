using Serilog;
using Serilog.Core;
using Serilog.Debugging;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace NyxRepair.Core.Infrastructure;

/// <summary>
/// Builds the Serilog logger the app and the command line share, and the conventions both
/// follow. Serilog catches what its sinks throw, so a full disk or a locked log file never
/// takes a repair down with it.
/// </summary>
public static class RepairLogging
{
    /// <summary>
    /// Marks an event that reports something done, so the app can show it in green. Serilog
    /// has no success level, and an Information event with this property keeps the files and
    /// any other sink standard.
    /// </summary>
    public const string OutcomeProperty = "Outcome";

    public const string SuccessOutcome = "Success";

    /// <summary>Pushed onto the log context while a check runs.</summary>
    public const string CheckProperty = "Check";

    /// <summary>Pushed onto the log context while a fix is planned or applied.</summary>
    public const string FixProperty = "Fix";

    /// <summary>Pushed onto the log context while a change from the history is undone.</summary>
    public const string ChangeProperty = "Change";

    /// <summary>Which front end wrote a line. The app and the command line share the files.</summary>
    public const string HostProperty = "Host";

    // Messages are rendered with "l" alone: strings unquoted, everything else as its own text.
    // "lj" would write enums and booleans as JSON, which put quotes around "X64" and "Medium".
    public const string FileTemplate =
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{Host} {ProcessId}] {Source}{Scope}: {Message:l}{NewLine}{Exception}";

    public const string ConsoleTemplate = "{Timestamp:HH:mm:ss} [{Level:u3}]{Scope} {Message:l}{NewLine}{Exception}";

    // A month of daily files is enough to see when an update first started failing, and the
    // size limit keeps a runaway loop from filling the system drive the tool is meant to rescue.
    private const int RetainedFiles = 31;
    private const long FileSizeLimit = 20L * 1024 * 1024;

    private static readonly MessageTemplateTextFormatter MessageOnly = new("{Message:l}", CultureInfo.InvariantCulture);

    /// <summary>
    /// Creates the logger. <paramref name="host"/> names the front end in every line;
    /// <paramref name="configure"/> adds its own sinks, like the app's Log page or the
    /// command line's --verbose console output.
    /// </summary>
    public static Logger Create(RepairPaths paths, string host, Action<LoggerConfiguration>? configure = null)
    {
        // Serilog reports its own problems (a sink that throws, a bad template) here instead
        // of throwing, so they are at least visible to a debugger.
        SelfLog.Enable(message => Trace.WriteLine(message));

        var configuration = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.FromLogContext()
            .Enrich.WithProperty(HostProperty, host)
            .Enrich.WithProperty("ProcessId", Environment.ProcessId)
            .Enrich.With(new ReadableContextEnricher())
            .WriteTo.File(
                path: Path.Combine(paths.Logs, "nyxrepair-.log"),
                outputTemplate: FileTemplate,
                formatProvider: CultureInfo.InvariantCulture,
                fileSizeLimitBytes: FileSizeLimit,
                rollOnFileSizeLimit: true,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: RetainedFiles,
                // The app and the command line can run at the same time and write the same file.
                shared: true,
                encoding: new UTF8Encoding(false));

        configure?.Invoke(configuration);
        return configuration.CreateLogger();
    }

    /// <summary>Logs something that was done, at Information, marked so the app shows it in green.</summary>
    public static void Success(this ILogger log, string messageTemplate, params object?[] propertyValues) =>
        log.ForContext(OutcomeProperty, SuccessOutcome).Information(messageTemplate, propertyValues);

    public static bool IsSuccess(this LogEvent logEvent) =>
        logEvent.Properties.TryGetValue(OutcomeProperty, out var value)
        && value is ScalarValue { Value: SuccessOutcome };

    /// <summary>The message alone, with strings unquoted, the way the files show it.</summary>
    public static string RenderText(this LogEvent logEvent)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        MessageOnly.Format(logEvent, writer);
        return writer.ToString();
    }

    /// <summary>
    /// Adds Source (the logging class without its namespace) and Scope (the check, fix or undo
    /// that was running) as plain text, so the files read well in Notepad and in a forum post.
    /// </summary>
    private sealed class ReadableContextEnricher : ILogEventEnricher
    {
        public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
        {
            var source = Text(logEvent, Constants.SourceContextPropertyName) is { } name
                ? name[(name.LastIndexOf('.') + 1)..]
                : "NyxRepair";
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("Source", source));

            // Fix ids already say "fix." or "tool.". Change ids are GUIDs, and their first eight
            // characters are what "nyxrepair-cli history" shows and "undo" takes.
            var scope = Text(logEvent, FixProperty) is { } fix ? $" [{fix}]"
                : Text(logEvent, ChangeProperty) is { } change ? $" [undo {change[..Math.Min(8, change.Length)]}]"
                : Text(logEvent, CheckProperty) is { } check ? $" [check {check}]"
                : "";

            // Always added, even empty, so the templates never print a missing property.
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("Scope", scope));
        }

        private static string? Text(LogEvent logEvent, string property) =>
            logEvent.Properties.TryGetValue(property, out var value) && value is ScalarValue { Value: { } scalar }
                ? Convert.ToString(scalar, CultureInfo.InvariantCulture)
                : null;
    }
}
