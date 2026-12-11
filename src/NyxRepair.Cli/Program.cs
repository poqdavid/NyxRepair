using System.Text;
using System.Text.Json;
using NyxRepair.Core;
using NyxRepair.Core.Engine;
using NyxRepair.Core.Fixes;
using NyxRepair.Core.Infrastructure;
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
                Console.Error.WriteLine("Cancelling, finishing the current step...");
            }
        };

        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine("Run \"nyxrepair-cli help\" for the commands.");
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
            context = RepairHost.CreateContext("cli", logging);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: could not set up NyxRepair's data folder: {ex.Message}");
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
                Console.Error.WriteLine("Cancelled.");
                return 130;
            }
            catch (Exception ex)
            {
                log.Error(ex, "{Command} failed", options.Command);
                Console.Error.WriteLine($"Error: {ex.Message}");
                return 1;
            }
        }
    }

    // stderr, so --verbose never mixes log lines into what "scan --json" writes to stdout.
    private static void LogToConsole(LoggerConfiguration logging) =>
        logging.WriteTo.Console(
            outputTemplate: RepairLogging.ConsoleTemplate,
            formatProvider: System.Globalization.CultureInfo.InvariantCulture,
            standardErrorFromLevel: LogEventLevel.Verbose);

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"Unknown command \"{command}\". Run \"nyxrepair-cli help\" for the commands.");
        return 64;
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"""
            NyxRepair {RepairInfo.Version}: finds and fixes what breaks Windows updates.

            Usage: nyxrepair-cli <command> [options]

              scan [--slow] [--json] [--out <file>]
                  Runs the checks. --slow adds the DISM checks (several minutes).
                  Findings are numbered for "fix". Exit code 2 means errors or warnings.
              fix <number...|all> [--slow] [--yes] [--include-optional]
                  Scans, then fixes the numbered findings (or all fixable ones). Each fix
                  shows its plan and asks first, unless --yes is given. "all" leaves out
                  optional fixes, which remove things that may still be wanted, unless
                  --include-optional is given.
              tools
                  Lists the tools (things to run on purpose, not tied to a finding).
              tool <id> [--yes]
                  Runs a tool, like "tool component-cleanup".
              history
                  Lists the changes made so far.
              undo <id> [--yes]
                  Undoes a change from the history (the first characters of its id are enough).
              collect-logs
                  Zips the servicing logs to the desktop.
              version

            Add --verbose (-v) to any command to see the log as it is written, on stderr.
            The log is also kept in %ProgramData%\NyxRepair\logs, one file a day.

            Most commands need an elevated (administrator) prompt.
            """);
    }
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
                        throw new ArgumentException("--out needs a file name.");
                    }

                    options.Out = args[++i];
                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal))
                    {
                        throw new ArgumentException($"Unknown option {arg}.");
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
            Console.Error.WriteLine($"Report saved to {file}");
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
            Console.Error.WriteLine("Say which findings to fix: \"nyxrepair-cli fix 2 5\" or \"nyxrepair-cli fix all\". \"nyxrepair-cli scan\" numbers them.");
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
                Console.WriteLine($"Left out {(leftOut.Count == 1 ? "1 optional fix" : $"{leftOut.Count} optional fixes")}, which remove things that may still be wanted:");
                foreach (var (number, finding) in leftOut)
                {
                    Console.WriteLine($"  #{number} {finding.Title}");
                }

                Console.WriteLine($"To fix {(leftOut.Count == 1 ? "it" : "them")} too, add --include-optional, or give {(leftOut.Count == 1 ? "its number" : "their numbers")}.");
            }
        }
        else
        {
            foreach (var argument in options.Arguments)
            {
                if (!int.TryParse(argument, out var number) || !byNumber.TryGetValue(number, out var finding))
                {
                    Console.Error.WriteLine($"There is no finding {argument}. Run \"nyxrepair-cli scan\" to see the numbers.");
                    return 64;
                }

                if (!finding.IsFixable)
                {
                    Console.Error.WriteLine($"#{number} ({finding.Title}) has no automatic fix.");
                    continue;
                }

                chosen.Add(finding);
            }
        }

        if (chosen.Count == 0)
        {
            Console.WriteLine("Nothing to fix.");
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
            Console.WriteLine($"{fix.Title}, for:");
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
            Console.WriteLine($"{ShortId(tool.Id),-22} {tool.Title} ({tool.Risk.ToString().ToLowerInvariant()} risk)");
            Console.WriteLine($"{"",-22} {tool.Description}");
            Console.WriteLine();
        }

        return 0;
    }

    public async Task<int> ToolAsync()
    {
        if (options.Arguments.Count == 0)
        {
            Console.Error.WriteLine("Say which tool: \"nyxrepair-cli tools\" lists them.");
            return 64;
        }

        return await RunToolAsync(options.Arguments[0], confirm: !options.Yes).ConfigureAwait(false);
    }

    public async Task<int> RunToolAsync(string id, bool confirm)
    {
        var tool = engine.Tools.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase) || ShortId(t.Id).Equals(id, StringComparison.OrdinalIgnoreCase));
        if (tool is null)
        {
            Console.Error.WriteLine($"There is no tool \"{id}\". \"nyxrepair-cli tools\" lists them.");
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
            Console.WriteLine("Nothing has been changed yet.");
            return 0;
        }

        foreach (var entry in entries)
        {
            var status = entry.UndoneAt is { } undone ? $"undone {undone:yyyy-MM-dd HH:mm}" : entry.CanUndo ? $"{entry.Actions.Count} change(s), can be undone" : "no undo";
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
            Console.Error.WriteLine("Say which change: \"nyxrepair-cli history\" lists them with their ids.");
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
            Console.Error.WriteLine(matches.Count == 0 ? $"No change has an id starting with {prefix}." : $"More than one change has an id starting with {prefix}; give more of it.");
            return 64;
        }

        var entry = matches[0];
        Console.WriteLine($"Undo {entry.Title} from {entry.AppliedAt:yyyy-MM-dd HH:mm}:");
        foreach (var action in entry.Actions)
        {
            Console.WriteLine($"  {action.Kind}: {action.Path}{(action.Name is null ? "" : $" ({action.Name})")}");
        }

        if (!options.Yes && !Confirm("Undo this?"))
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

        Console.WriteLine($"  Risk: {fix.Risk}");
        Console.WriteLine("  Steps:");
        foreach (var step in plan.Steps)
        {
            Console.WriteLine($"    {step}");
        }

        if (plan.Warnings.Count > 0)
        {
            Console.WriteLine("  Good to know:");
            foreach (var warning in plan.Warnings)
            {
                Console.WriteLine($"    {warning}");
            }
        }

        if (confirm && !options.Yes && !Confirm("Apply?"))
        {
            Console.WriteLine("  Skipped.");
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
                    Console.WriteLine($"         ... {finding.Details.Count - 12} more lines in the report (--out)");
                }

                if (finding.FixId is { } fixId)
                {
                    Console.WriteLine(finding.IsOptional
                        ? $"       Optional fix: nyxrepair-cli fix {numbers[finding]}   ({fixId}). \"fix all\" leaves it out without --include-optional."
                        : $"       Fixable: nyxrepair-cli fix {numbers[finding]}   ({fixId})");
                }
            }
        }
    }

    private static void PrintResult(FixResult result)
    {
        Console.WriteLine(result.Success ? $"  Done: {result.Message}" : $"  Not finished: {result.Message}");
        foreach (var detail in result.Details)
        {
            Console.WriteLine($"    {detail}");
        }
    }

    private static bool Confirm(string question)
    {
        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine("  No console to ask on; add --yes to apply without asking.");
            return false;
        }

        Console.Write($"  {question} [y/N] ");
        var answer = Console.ReadLine();
        return answer is not null && (answer.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) || answer.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase));
    }

    private static string ShortId(string id) => id.StartsWith("tool.", StringComparison.Ordinal) ? id["tool.".Length..] : id;

    private static void WarnIfNotElevated()
    {
        if (!Privileges.IsElevated())
        {
            Console.Error.WriteLine("Not running as administrator: most checks will be skipped. Run from an elevated prompt.");
        }
    }

    private static bool RequireElevated()
    {
        if (Privileges.IsElevated())
        {
            return true;
        }

        Console.Error.WriteLine("This needs an elevated (administrator) prompt.");
        return false;
    }
}
