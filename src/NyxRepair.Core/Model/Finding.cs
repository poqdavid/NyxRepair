namespace NyxRepair.Core.Model;

public enum Severity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

/// <summary>Something a check found. A finding with a <see cref="FixId"/> can be fixed.</summary>
public sealed class Finding
{
    public required string CheckId { get; init; }

    /// <summary>Identifies the finding within its check, so the same problem found twice is one finding.</summary>
    public required string Key { get; init; }

    public required Severity Severity { get; init; }

    public required string Title { get; init; }

    public string Summary { get; init; } = "";

    public IReadOnlyList<string> Details { get; init; } = [];

    public string? FixId { get; init; }

    /// <summary>What the fix needs to know about this finding. Each fix knows its own type.</summary>
    public object? FixData { get; init; }

    /// <summary>
    /// The fix is a choice rather than a repair, like removing something that may still be
    /// wanted. "fix all" and Select all fixable leave these out; picking one by hand still works.
    /// </summary>
    public bool IsOptional { get; init; }

    public bool IsFixable => FixId is not null;
}

public enum CheckStatus
{
    NotRun,
    Passed,
    Found,
    Failed,
    Skipped,
    Cancelled,
}

public sealed class CheckResult
{
    public required ICheck Check { get; init; }

    public required CheckStatus Status { get; init; }

    public IReadOnlyList<Finding> Findings { get; init; } = [];

    public string? Message { get; init; }

    public TimeSpan Duration { get; init; }
}

/// <summary>Thrown by a check that can't run here, so it is reported as skipped rather than failed.</summary>
public sealed class CheckSkippedException(string reason) : Exception(reason);
