namespace NyxRepair.Core.Checks;

public abstract class CheckBase : ICheck
{
    /// <summary>How many items a finding lists by name. Counts always cover everything.</summary>
    protected const int DetailLimit = 60;

    public abstract string Id { get; }

    public abstract string Title { get; }

    public abstract string Description { get; }

    public abstract CheckCategory Category { get; }

    public virtual bool IsSlow => false;

    public abstract Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken);

    protected Finding Make(
        string key,
        Severity severity,
        string title,
        string summary,
        IEnumerable<string>? details = null,
        string? fixId = null,
        object? fixData = null,
        bool optional = false) => new()
        {
            CheckId = Id,
            Key = key,
            Severity = severity,
            Title = title,
            Summary = summary,
            Details = details?.ToList() ?? new List<string>(),
            FixId = fixId,
            FixData = fixData,
            IsOptional = optional,
        };

    protected static Task<IReadOnlyList<Finding>> Result(List<Finding> findings) => Task.FromResult<IReadOnlyList<Finding>>(findings);

    /// <summary>The first items of a list plus a line saying how many more there are.</summary>
    protected static IEnumerable<string> Limit(IEnumerable<string> items, int limit = DetailLimit)
    {
        var count = 0;
        foreach (var item in items)
        {
            if (count++ < limit)
            {
                yield return item;
            }
        }

        if (count > limit)
        {
            yield return $"... and {count - limit} more";
        }
    }

    /// <summary>Checks that read the component store need admin rights and Windows' servicing to be idle.</summary>
    protected static void RequireAdmin()
    {
        if (!Privileges.IsElevated())
        {
            throw new CheckSkippedException("Needs administrator rights.");
        }
    }

    protected static void RequireServicingIdle(RepairContext context)
    {
        // Mid-transaction the records and the files are legitimately out of step for a moment.
        if (context.Activity.IsTiWorkerRunning())
        {
            throw new CheckSkippedException("Windows is servicing right now (TiWorker is running). Run the scan again when it has finished.");
        }
    }

    protected static async Task<IReadOnlyList<string>> CbsLogFilesAsync(RepairContext context, CancellationToken cancellationToken)
    {
        var files = await context.CbsLogs.ResolveAsync(context.Settings.Current.PersistedLogsToRead, cancellationToken).ConfigureAwait(false);
        if (files.Count == 0)
        {
            throw new CheckSkippedException($"No CBS logs in {context.Paths.CbsLogDirectory}.");
        }

        return files;
    }
}
