using System.Globalization;
using System.Text;
using System.Text.Json;
using NyxRepair.Core;
using NyxRepair.Core.Engine;
using NyxRepair.Core.Fixes;
using NyxRepair.Core.Infrastructure;
using NyxRepair.Core.Localization;
using NyxRepair.Core.Model;
using NyxRepair.Core.Native;
using Serilog;
using Serilog.Events;

namespace NyxRepair.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            // The first Ctrl+C asks the running step to stop cleanly; a second one kills the process.
            if (!cancel.IsCancellationRequested)
            {
                e.Cancel = true;
                cancel.Cancel();
                Console.Error.WriteLine(Strings.Common.Cancelling);
            }
        };

        // The language comes first, so even a complaint about the other options is in it.
        var language = Options.FindLanguage(args);
        if (language is null || !Localizer.Use(language))
        {
            Localizer.Use(SettingsStore.SavedLanguage());
            if (language is not null)
            {
                Console.Error.WriteLine(Strings.Cli.UnknownLanguage(language, Localizer.Language.Name));
                language = null;
            }
        }

        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(Strings.Cli.RunHelp);
            return 64;
        }

        if (options.Command is null or "help" or "-h" or "--help" or "/?")
        {
            PrintHelp();
            return 0;
        }

        if (options.Command is "version" or "--version")
        {
            Console.WriteLine(RepairInfo.Version);
            return 0;
        }

        if (RepairHost.BitnessProblem is { } bitness)
        {
            Console.Error.WriteLine(bitness);
            return 1;
        }

        RepairContext context;
        try
        {
            Action<LoggerConfiguration>? logging = options.Verbose ? LogToConsole : null;
            context = RepairHost.CreateContext("cli", logging, language: language);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Strings.Cli.DataFolderFailed(ex.Message));
            return 1;
        }

        using (context)
        {
            var log = context.Log.ForContext(typeof(Program));
            log.Information("nyxrepair-cli {Arguments}", string.Join(' ', args));
            try
            {
                var commands = new Commands(RepairEngine.CreateDefault(context), options, cancel.Token);
                var exitCode = options.Command switch
                {
                    "scan" => await commands.ScanAsync(),
                    "fix" => await commands.FixAsync(),
                    "tools" => commands.ListTools(),
                    "tool" => await commands.ToolAsync(),
                    "history" => commands.History(),
                    "undo" => await commands.UndoAsync(),
                    "collect-logs" => await commands.RunToolAsync(FixIds.CollectLogs, confirm: false),
                    _ => Unknown(options.Command),
                };
                log.Information("{Command} finished with exit code {ExitCode}", options.Command, exitCode);
                return exitCode;
            }
            catch (OperationCanceledException)
            {
                log.Information("{Command} was cancelled", options.Command);
                Console.Error.WriteLine(Strings.Engine.Cancelled);
                return 130;
            }
            catch (Exception ex)
            {
                log.Error(ex, "{Command} failed", options.Command);
                Console.Error.WriteLine(Strings.Cli.Error(ex.Message));
                return 1;
            }
        }
    }

    // stderr, so --verbose never mixes log lines into what "scan --json" writes to stdout.
    private static void LogToConsole(LoggerConfiguration logging) =>
        logging.WriteTo.Console(
            outputTemplate: RepairLogging.ConsoleTemplate,
            formatProvider: CultureInfo.InvariantCulture,
            standardErrorFromLevel: LogEventLevel.Verbose);

    private static int Unknown(string command)
    {
        Console.Error.WriteLine(Strings.Cli.UnknownCommand(command));
        return 64;
    }

    private static void PrintHelp() => Console.WriteLine(Strings.Cli.Help(RepairInfo.Version));
}

internal sealed class Options
{
    public string? Command { get; private set; }

    public List<string> Arguments { get; } = [];

    public bool Slow { get; private set; }

    public bool Json { get; private set; }

    public bool Yes { get; private set; }

    public bool Verbose { get; private set; }

    public bool IncludeOptional { get; private set; }

    public string? Out { get; private set; }

    /// <summary>The value of --lang, read before everything else so errors come in that language.</summary>
    public static string? FindLanguage(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--lang", StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    public static Options Parse(string[] args)
    {
        var options = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg.ToLowerInvariant())
            {
                case "--slow":
                    options.Slow = true;
                    break;
                case "--json":
                    options.Json = true;
                    break;
                case "--yes":
                case "-y":
                    options.Yes = true;
                    break;
                case "--verbose":
                case "-v":
                    options.Verbose = true;
                    break;
                case "--include-optional":
                    options.IncludeOptional = true;
                    break;
                case "--out":
                    if (i + 1 >= args.Length)
                    {
                        throw new ArgumentException(Strings.Cli.OutNeedsFile);
                    }

                    options.Out = args[++i];
                    break;
                case "--lang":
                    if (i + 1 >= args.Length)
                    {
                        throw new ArgumentException(Strings.Cli.LangNeedsValue);
                    }

                    // Already applied by Main; skipped here so it isn't taken as the command.
                    i++;
                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal))
                    {
                        throw new ArgumentException(Strings.Cli.UnknownOption(arg));
                    }

                    if (options.Command is null)
                    {
                        options.Command = arg.ToLowerInvariant();
                    }
                    else
                    {
                        options.Arguments.Add(arg);
                    }

                    break;
            }
        }

        return options;
    }
}

internal sealed class Commands(RepairEngine engine, Options options, CancellationToken cancellationToken)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IProgress<string> _stepProgress = new ForwardProgress<string>(message => Console.Error.WriteLine($"  {message}"));

    public async Task<int> ScanAsync()
    {
        WarnIfNotElevated();
        var (results, numbers) = await RunScanAsync(quiet: options.Json).ConfigureAwait(false);

        if (options.Out is { } file)
        {
            await File.WriteAllTextAsync(file, engine.Context.LastScanReport ?? "", cancellationToken).ConfigureAwait(false);
            Console.Error.WriteLine(Strings.Cli.ReportSaved(file));
        }

        if (options.Json)
        {
            var payload = results.Select(r => new
            {
                check = r.Check.Id,
                title = r.Check.Title,
                status = r.Status.ToString(),
                message = r.Message,
                findings = r.Findings.Select(f => new
                {
                    number = numbers[f],
                    key = f.Key,
                    severity = f.Severity.ToString(),
                    title = f.Title,
                    summary = f.Summary,
                    details = f.Details,
                    fix = f.FixId,
                    optional = f.IsOptional,
                }),
            });
            Console.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
        }
        else
        {
            PrintResults(results, numbers);
        }

        return results.SelectMany(r => r.Findings).Any(f => f.Severity >= Severity.Warning) ? 2 : 0;
    }

    public async Task<int> FixAsync()
    {
        if (!RequireElevated())
        {
            return 1;
        }

        if (options.Arguments.Count == 0)
        {
            Console.Error.WriteLine(Strings.Cli.SayWhichFindings);
            return 64;
        }

        var (_, numbers) = await RunScanAsync(quiet: true).ConfigureAwait(false);
        var byNumber = numbers.ToDictionary(p => p.Value, p => p.Key);
        var chosen = new List<Finding>();
        if (options.Arguments.Any(a => a.Equals("all", StringComparison.OrdinalIgnoreCase)))
        {
            var fixable = byNumber.OrderBy(p => p.Key).Where(p => p.Value.IsFixable).ToList();
            chosen.AddRange(fixable.Where(p => options.IncludeOptional || !p.Value.IsOptional).Select(p => p.Value));

            // Said before anything runs, so it isn't lost under the plans.
            var leftOut = fixable.Where(p => p.Value.IsOptional && !options.IncludeOptional).ToList();
            if (leftOut.Count > 0)
            {
                Console.WriteLine(Strings.Cli.LeftOut(leftOut.Count));
                foreach (var (number, finding) in leftOut)
                {
                    Console.WriteLine($"  #{number} {finding.Title}");
                }

                Console.WriteLine(Strings.Cli.LeftOutHow(leftOut.Count));
            }
        }
        else
        {
            foreach (var argument in options.Arguments)
            {
                if (!int.TryParse(argument, out var number) || !byNumber.TryGetValue(number, out var finding))
                {
                    Console.Error.WriteLine(Strings.Cli.NoSuchFinding(argument));
                    return 64;
                }

                if (!finding.IsFixable)
                {
                    Console.Error.WriteLine(Strings.Cli.NoAutomaticFix(number, finding.Title));
                    continue;
                }

                chosen.Add(finding);
            }
        }

        if (chosen.Count == 0)
        {
            Console.WriteLine(Strings.Cli.NothingToFix);
            return 0;
        }

        var failures = 0;
        var order = engine.Fixes.ToList();
        foreach (var group in chosen.GroupBy(f => f.FixId!).OrderBy(g => order.FindIndex(x => x.Id == g.Key)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fix = engine.GetFix(group.Key);
            if (fix is null)
            {
                continue;
            }

            Console.WriteLine();
            Console.WriteLine(Strings.Cli.FixFor(fix.Title));
            foreach (var finding in group)
            {
                Console.WriteLine($"  #{numbers[finding]} {finding.Title}");
            }

            if (!await PlanAndApplyAsync(fix, group.ToList()).ConfigureAwait(false))
            {
                failures++;
            }
        }

        return failures == 0 ? 0 : 1;
    }

    public int ListTools()
    {
        foreach (var tool in engine.Tools)
        {
            Console.WriteLine($"{ShortId(tool.Id),-22} {Strings.Cli.ToolLine(tool.Title, tool.Risk)}");
            Console.WriteLine($"{"",-22} {tool.Description}");
            Console.WriteLine();
        }

        return 0;
    }

    public async Task<int> ToolAsync()
    {
        if (options.Arguments.Count == 0)
        {
            Console.Error.WriteLine(Strings.Cli.SayWhichTool);
            return 64;
        }

        return await RunToolAsync(options.Arguments[0], confirm: !options.Yes).ConfigureAwait(false);
    }

    public async Task<int> RunToolAsync(string id, bool confirm)
    {
        var tool = engine.Tools.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase) || ShortId(t.Id).Equals(id, StringComparison.OrdinalIgnoreCase));
        if (tool is null)
        {
            Console.Error.WriteLine(Strings.Cli.NoSuchTool(id));
            return 64;
        }

        if (!RequireElevated())
        {
            return 1;
        }

        Console.WriteLine(tool.Title);
        return await PlanAndApplyAsync(tool, Array.Empty<Finding>(), confirm).ConfigureAwait(false) ? 0 : 1;
    }

    public int History()
    {
        var entries = engine.Context.Journal.Load().OrderByDescending(e => e.AppliedAt).ToList();
        if (entries.Count == 0)
        {
            Console.WriteLine(Strings.Cli.NothingChanged);
            return 0;
        }

        foreach (var entry in entries)
        {
            var status = entry.UndoneAt is { } undone
                ? Strings.Cli.Undone(undone.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture))
                : entry.CanUndo ? Strings.History.CanUndo(entry.Actions.Count) : Strings.Cli.NoUndo;
            Console.WriteLine($"{entry.Id.ToString("N")[..8]}  {entry.AppliedAt:yyyy-MM-dd HH:mm}  {entry.Title}  [{status}]");
            foreach (var note in entry.Notes)
            {
                Console.WriteLine($"          {note}");
            }
        }

        return 0;
    }

    public async Task<int> UndoAsync()
    {
        if (options.Arguments.Count == 0)
        {
            Console.Error.WriteLine(Strings.Cli.SayWhichChange);
            return 64;
        }

        if (!RequireElevated())
        {
            return 1;
        }

        var prefix = options.Arguments[0].Replace("-", "", StringComparison.Ordinal);
        var matches = engine.Context.Journal.Load()
            .Where(e => e.Id.ToString("N").StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count != 1)
        {
            Console.Error.WriteLine(matches.Count == 0 ? Strings.Cli.NoSuchChange(prefix) : Strings.Cli.AmbiguousChange(prefix));
            return 64;
        }

        var entry = matches[0];
        Console.WriteLine(Strings.Cli.UndoHeader(entry.Title, entry.AppliedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)));
        foreach (var action in entry.Actions)
        {
            Console.WriteLine($"  {action.Kind}: {action.Path}{(action.Name is null ? "" : $" ({action.Name})")}");
        }

        if (!options.Yes && !Confirm(Strings.Cli.ConfirmUndo))
        {
            return 0;
        }

        var result = await engine.UndoAsync(entry, _stepProgress, cancellationToken).ConfigureAwait(false);
        PrintResult(result);
        return result.Success ? 0 : 1;
    }

    private async Task<(IReadOnlyList<CheckResult> Results, Dictionary<Finding, int> Numbers)> RunScanAsync(bool quiet)
    {
        var progress = new ForwardProgress<ScanProgress>(p =>
        {
            if (!quiet && p.Message is null)
            {
                Console.Error.WriteLine($"[{p.Index + 1}/{p.Count}] {p.CheckTitle}");
            }
        });
        var results = await engine.ScanAsync(options.Slow, progress, null, cancellationToken).ConfigureAwait(false);

        // Numbered in report order, so "scan" and a following "fix" agree while nothing changed.
        var numbers = new Dictionary<Finding, int>(ReferenceEqualityComparer.Instance);
        var next = 1;
        foreach (var finding in results.SelectMany(r => r.Findings))
        {
            numbers[finding] = next++;
        }

        return (results, numbers);
    }

    private async Task<bool> PlanAndApplyAsync(IFix fix, IReadOnlyList<Finding> findings, bool confirm = true)
    {
        var plan = await engine.PlanAsync(fix, findings, _stepProgress, cancellationToken).ConfigureAwait(false);
        Console.WriteLine($"  {plan.Summary}");
        if (!plan.CanApply)
        {
            foreach (var warning in plan.Warnings)
            {
                Console.WriteLine($"    {warning}");
            }

            return true;
        }

        Console.WriteLine("  " + Strings.Fixes.Workflow.Risk(fix.Risk));
        Console.WriteLine("  " + Strings.Cli.Steps);
        foreach (var step in plan.Steps)
        {
            Console.WriteLine($"    {step}");
        }

        if (plan.Warnings.Count > 0)
        {
            Console.WriteLine("  " + Strings.Fixes.Workflow.Warnings);
            foreach (var warning in plan.Warnings)
            {
                Console.WriteLine($"    {warning}");
            }
        }

        if (confirm && !options.Yes && !Confirm(Strings.Cli.ConfirmApply))
        {
            Console.WriteLine("  " + Strings.Cli.Skipped);
            return true;
        }

        var result = await engine.ApplyAsync(fix, plan, _stepProgress, cancellationToken).ConfigureAwait(false);
        PrintResult(result);
        return result.Success;
    }

    private static void PrintResults(IReadOnlyList<CheckResult> results, Dictionary<Finding, int> numbers)
    {
        Console.WriteLine();
        foreach (var result in results)
        {
            Console.WriteLine($"[{ReportBuilder.StatusText(result.Status),-9}] {result.Check.Title}{(result.Message is null ? "" : $": {result.Message}")}");
            foreach (var finding in result.Findings)
            {
                Console.WriteLine($"  #{numbers[finding],-3} {ReportBuilder.SeverityText(finding.Severity),-8} {finding.Title}");
                if (finding.Summary.Length > 0)
                {
                    Console.WriteLine($"       {finding.Summary}");
                }

                foreach (var detail in finding.Details.Take(12))
                {
                    Console.WriteLine($"         {detail}");
                }

                if (finding.Details.Count > 12)
                {
                    Console.WriteLine("         " + Strings.Cli.MoreLines(finding.Details.Count - 12));
                }

                if (finding.FixId is { } fixId)
                {
                    Console.WriteLine("       " + (finding.IsOptional
                        ? Strings.Cli.OptionalFix(numbers[finding], fixId)
                        : Strings.Cli.Fixable(numbers[finding], fixId)));
                }
            }
        }
    }

    private static void PrintResult(FixResult result)
    {
        Console.WriteLine("  " + (result.Success ? Strings.Cli.Done(result.Message) : Strings.Cli.NotFinished(result.Message)));
        foreach (var detail in result.Details)
        {
            Console.WriteLine($"    {detail}");
        }
    }

    private static bool Confirm(string question)
    {
        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine("  " + Strings.Cli.NoConsole);
            return false;
        }

        Console.Write($"  {question} {Strings.Cli.ConfirmChoices} ");
        var answer = Console.ReadLine()?.Trim();

        // English answers always count, so a script that types "y" works in any language.
        var yes = Strings.Cli.YesAnswers.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Append("y").Append("yes");
        return answer is not null && yes.Contains(answer, StringComparer.CurrentCultureIgnoreCase);
    }

    private static string ShortId(string id) => id.StartsWith("tool.", StringComparison.Ordinal) ? id["tool.".Length..] : id;

    private static void WarnIfNotElevated()
    {
        if (!Privileges.IsElevated())
        {
            Console.Error.WriteLine(Strings.Cli.NotElevated);
        }
    }

    private static bool RequireElevated()
    {
        if (Privileges.IsElevated())
        {
            return true;
        }

        Console.Error.WriteLine(Strings.Cli.NeedsElevation);
        return false;
    }
}
