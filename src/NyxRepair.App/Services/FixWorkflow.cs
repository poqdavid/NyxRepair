namespace NyxRepair.App.Services;

/// <summary>Plan, show, confirm, apply, report: the same steps for a fix from a scan and for a tool.</summary>
public sealed class FixWorkflow(RepairEngine engine, IDialogService dialogs)
{
    /// <summary>Returns the result, or null when there was nothing to apply or the user said no.</summary>
    public async Task<FixResult?> RunAsync(IFix fix, IReadOnlyList<Finding> findings, ActivityService.Operation operation)
    {
        operation.Report(Strings.Fixes.Workflow.Planning(fix.Title));
        var plan = await engine.PlanAsync(fix, findings, operation.Progress, operation.Token);
        if (!plan.CanApply)
        {
            await dialogs.ShowAsync(fix.Title, plan.Summary, Bullets(plan.Warnings));
            return null;
        }

        var text = new System.Text.StringBuilder();
        text.AppendLine(Strings.Fixes.Workflow.Risk(fix.Risk));
        text.AppendLine();
        text.AppendLine(Strings.Fixes.Workflow.Steps);
        text.AppendLine(Bullets(plan.Steps));
        if (plan.Warnings.Count > 0)
        {
            text.AppendLine();
            text.AppendLine(Strings.Fixes.Workflow.Warnings);
            text.AppendLine(Bullets(plan.Warnings));
        }

        if (!await dialogs.ConfirmAsync(fix.Title, plan.Summary, text.ToString().TrimEnd(), Strings.Fixes.Workflow.Apply, Strings.Common.Cancel))
        {
            return null;
        }

        operation.Report(Strings.Fixes.Workflow.Applying(fix.Title));
        var result = await engine.ApplyAsync(fix, plan, operation.Progress, operation.Token);
        await dialogs.ShowAsync(result.Success ? Strings.Fixes.Workflow.Done(fix.Title) : Strings.Fixes.Workflow.NotFinished(fix.Title), result.Message, Bullets(result.Details));
        return result;
    }

    private static string Bullets(IEnumerable<string> lines) => string.Join(Environment.NewLine, lines.Select(l => l.StartsWith("  ", StringComparison.Ordinal) ? l : "• " + l));
}
