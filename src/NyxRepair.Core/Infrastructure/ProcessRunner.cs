using Serilog;

namespace NyxRepair.Core.Infrastructure;

public sealed record ProcessResult(int ExitCode, string Output)
{
    public bool Succeeded => ExitCode == 0;

    /// <summary>The last few lines, which is where tools like DISM put their error.</summary>
    public string Tail(int lines = 8)
    {
        var all = Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(Environment.NewLine, all.TakeLast(lines));
    }
}

/// <summary>Runs Windows' own tools (DISM, robocopy, sc, expand, PowerShell) without a console window.</summary>
public sealed class ProcessRunner(ILogger log)
{
    private readonly ILogger _log = log.ForContext<ProcessRunner>();

    /// <param name="describe">
    /// What the log shows instead of the arguments, for callers whose arguments can't be read,
    /// like PowerShell's base64 encoded scripts.
    /// </param>
    public async Task<ProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        Action<string>? onLine = null,
        CancellationToken cancellationToken = default,
        Encoding? outputEncoding = null,
        string? describe = null)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        // Most tools write in the console code page, which the default handles. sfc writes
        // UTF-16 and PowerShell is told to write UTF-8, and those need saying.
        if (outputEncoding is not null)
        {
            startInfo.StandardOutputEncoding = outputEncoding;
            startInfo.StandardErrorEncoding = outputEncoding;
        }
        foreach (var argument in arguments)
        {
            // ArgumentList quotes each argument itself, so paths with spaces stay intact.
            startInfo.ArgumentList.Add(argument);
        }

        var program = Path.GetFileName(fileName);
        _log.Debug("Running {Program} {Arguments}", program, describe ?? string.Join(' ', arguments));
        var watch = Stopwatch.StartNew();

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var output = new StringBuilder();
        var gate = new object();

        void OnData(object? sender, DataReceivedEventArgs e)
        {
            if (e.Data is null)
            {
                return;
            }

            lock (gate)
            {
                output.AppendLine(e.Data);
            }

            try
            {
                onLine?.Invoke(e.Data);
            }
            catch (Exception)
            {
                // Progress reporting must not kill the tool's output pump.
            }
        }

        process.OutputDataReceived += OnData;
        process.ErrorDataReceived += OnData;

        if (!process.Start())
        {
            throw new InvalidOperationException(Strings.Common.CouldNotStart(fileName));
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // It may have exited on its own in the meantime.
            }

            _log.Debug("{Program} was stopped after {Seconds:0.0}s because the user cancelled", program, watch.Elapsed.TotalSeconds);
            throw;
        }

        // The exit event can arrive before the last redirected lines; this waits for them.
        process.WaitForExit();

        string text;
        lock (gate)
        {
            text = output.ToString();
        }

        // Slow tools show up here; the time is what tells a hang from a long job in a report.
        _log.Debug("{Program} exited with code {ExitCode} after {Seconds:0.0}s", program, process.ExitCode, watch.Elapsed.TotalSeconds);
        return new ProcessResult(process.ExitCode, text);
    }
}
