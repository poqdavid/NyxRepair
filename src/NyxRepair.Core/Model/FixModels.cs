namespace NyxRepair.Core.Model;

public enum FixRisk
{
    Low,
    Medium,
    High,
}

/// <summary>
/// What a fix is going to do, worked out before anything is written. Fixes do their slow or
/// uncertain work here (reading sources, building files) so applying is only the write.
/// </summary>
public sealed class FixPlan
{
    public required string FixId { get; init; }

    public required string Title { get; init; }

    public bool CanApply { get; init; }

    public string Summary { get; init; } = "";

    public IReadOnlyList<string> Steps { get; init; } = [];

    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>The fix's own data for <see cref="IFix.ApplyAsync"/>.</summary>
    public object? State { get; init; }

    public static FixPlan Nothing(IFix fix, string why, params string[] warnings) => new()
    {
        FixId = fix.Id,
        Title = fix.Title,
        CanApply = false,
        Summary = why,
        Warnings = warnings,
    };
}

public sealed class FixResult
{
    public required bool Success { get; init; }

    public required string Message { get; init; }

    public IReadOnlyList<string> Details { get; init; } = [];

    public Guid? JournalEntryId { get; init; }

    public static FixResult Failed(string message, params string[] details) => new() { Success = false, Message = message, Details = details };
}
