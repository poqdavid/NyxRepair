namespace NyxRepair.Core.Servicing;

/// <summary>Runs DISM in English (so its output can be read) and turns its progress bar into progress text.</summary>
public static partial class Dism
{
    public static async Task<ProcessResult> RunAsync(RepairContext context, IReadOnlyList<string> arguments, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var args = new List<string> { "/English" };
        args.AddRange(arguments);
        var lastPercent = "";
        return await context.Processes.RunAsync(
            context.Paths.SystemTool("dism.exe"),
            args,
            line =>
            {
                var percent = PercentPattern().Match(line);
                if (percent.Success)
                {
                    // The bar redraws constantly; only report when the number changes.
                    if (percent.Groups[1].Value != lastPercent)
                    {
                        lastPercent = percent.Groups[1].Value;
                        progress?.Report(Strings.Servicing.DismProgress(lastPercent));
                    }

                    return;
                }

                var text = line.Trim();
                if (text.Length > 0 && !text.StartsWith("Deployment Image", StringComparison.Ordinal) && !text.StartsWith("Version:", StringComparison.Ordinal))
                {
                    progress?.Report(text);
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads "Name : value" lines from DISM output.</summary>
    public static string? Field(string output, string name)
    {
        foreach (var line in output.Split('\n'))
        {
            var index = line.IndexOf(':');
            if (index > 0 && line[..index].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return line[(index + 1)..].Trim();
            }
        }

        return null;
    }

    [GeneratedRegex(@"(\d+(?:\.\d+)?)%")]
    private static partial Regex PercentPattern();
}
