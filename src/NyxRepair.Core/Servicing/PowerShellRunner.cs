using System.Text.Json;

namespace NyxRepair.Core.Servicing;

/// <summary>Runs Windows PowerShell for the few things only its cmdlets expose (Appx, storage).</summary>
public static class PowerShellRunner
{
    public static Task<ProcessResult> RunAsync(RepairContext context, string script, CancellationToken cancellationToken)
    {
        // The script goes in encoded, because Windows PowerShell's own command line parsing
        // mangles quotes. Its output is read as UTF-8, so the script switches to that first;
        // that switch is allowed to fail, since without it only non-ASCII names come out wrong.
        var full = "try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { } " +
                   "$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'; " + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));
        return context.Processes.RunAsync(
            context.Paths.PowerShell,
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded],
            null,
            cancellationToken,
            new UTF8Encoding(false),
            describe: script);
    }

    /// <summary>Runs a pipeline and reads what it returns through ConvertTo-Json.</summary>
    public static async Task<IReadOnlyList<JsonElement>> RunJsonAsync(RepairContext context, string pipeline, CancellationToken cancellationToken)
    {
        var result = await RunAsync(context, $"@({pipeline}) | ConvertTo-Json -Depth 4 -Compress", cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"PowerShell failed (exit code {result.ExitCode}): {result.Tail(3)}");
        }

        // Anything a cmdlet writes to stderr lands in the same output, before the JSON.
        var lines = result.Output.Split('\n');
        var start = Array.FindIndex(lines, l => l.TrimStart().StartsWith('[') || l.TrimStart().StartsWith('{'));
        if (start < 0)
        {
            return [];
        }

        var json = string.Join('\n', lines.Skip(start)).Trim();
        using var document = JsonDocument.Parse(json);

        // ConvertTo-Json writes one object without the array around it.
        var items = new List<JsonElement>();
        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            items.AddRange(document.RootElement.EnumerateArray().Select(e => e.Clone()));
        }
        else
        {
            items.Add(document.RootElement.Clone());
        }

        return items;
    }

    /// <summary>Single quotes are PowerShell's literal strings; a quote inside is doubled.</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    public static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static long? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}
