namespace NyxRepair.Core;

public enum CheckCategory
{
    System,
    WindowsUpdate,
    ComponentStore,
    ServicingLogs,
    WindowsParts,
}

/// <summary>A read-only diagnostic. Checks never change anything on the machine.</summary>
public interface ICheck
{
    string Id { get; }

    string Title { get; }

    string Description { get; }

    CheckCategory Category { get; }

    /// <summary>Slow checks (minutes, like DISM scans) only run when asked for.</summary>
    bool IsSlow { get; }

    Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken);
}

/// <summary>
/// A change to the machine. Every fix is planned first and only applied after the plan has
/// been shown, and records what it did in the journal so it can be undone where possible.
/// </summary>
public interface IFix
{
    string Id { get; }

    string Title { get; }

    string Description { get; }

    FixRisk Risk { get; }

    /// <summary>Tools are offered on their own, without a finding.</summary>
    bool IsTool { get; }

    Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken);

    Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken);
}
