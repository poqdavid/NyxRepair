namespace NyxRepair.Core.Fixes;

public abstract class FixBase : IFix
{
    public abstract string Id { get; }

    public abstract string Title { get; }

    public abstract string Description { get; }

    public abstract FixRisk Risk { get; }

    public virtual bool IsTool => false;

    public abstract Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken);

    public abstract Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken);

    protected FixPlan Plan(string summary, IEnumerable<string> steps, IEnumerable<string>? warnings = null, object? state = null) => new()
    {
        FixId = Id,
        Title = Title,
        CanApply = true,
        Summary = summary,
        Steps = steps.ToList(),
        Warnings = warnings?.ToList() ?? new List<string>(),
        State = state,
    };

    protected FixPlan Nothing(string why, IEnumerable<string>? warnings = null) =>
        FixPlan.Nothing(this, why, warnings?.ToArray() ?? Array.Empty<string>());

    protected static FixResult Succeeded(string message, JournalEntry? entry = null, IEnumerable<string>? details = null) => new()
    {
        Success = true,
        Message = message,
        Details = details?.ToList() ?? new List<string>(),
        JournalEntryId = entry?.Id,
    };

    protected static FixResult Partly(string message, JournalEntry? entry, IEnumerable<string> details) => new()
    {
        Success = false,
        Message = message,
        Details = details.ToList(),
        JournalEntryId = entry?.Id,
    };

    protected T StateOf<T>(FixPlan plan)
        where T : class =>
        plan.State as T ?? throw new InvalidOperationException($"The plan doesn't belong to {Title}.");

    protected static string Plural(int count, string word) => count == 1 ? $"1 {word}" : $"{count} {word}s";
}
