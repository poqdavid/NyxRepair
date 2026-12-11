using Microsoft.Dism;

namespace NyxRepair.Core.Fixes;

/// <summary>What a run of DISM changes came to.</summary>
internal sealed record ChangeOutcome(int Done, List<string> Problems, bool RestartNeeded);

internal static class DismChanges
{
    /// <summary>
    /// Makes one DISM change per item in a single session. One that fails doesn't stop the
    /// rest, and none is cancelled part way: DISM would leave the part in the very state the
    /// fix is trying to get it out of. <paramref name="doing"/> and <paramref name="done"/> are
    /// English words for the log; <paramref name="done"/> also picks the text people see, so it
    /// is one of Removed, Installed or Finished.
    /// </summary>
    public static Task<ChangeOutcome> ApplyEachAsync<T>(
        RepairContext context,
        JournalEntry entry,
        IProgress<string> progress,
        IReadOnlyList<T> items,
        Func<T, string> describe,
        string doing,
        string done,
        Action<DismSession, T> change) =>
        OnlineImage.UseAsync(
            session =>
            {
                var count = 0;
                var problems = new List<string>();
                var restart = false;
                foreach (var item in items)
                {
                    var what = describe(item);
                    progress.Report(Strings.Fixes.Parts.Doing(done, what));
                    try
                    {
                        change(session, item);
                    }
                    catch (DismRebootRequiredException)
                    {
                        // Done, and Windows finishes it at the next restart.
                        restart = true;
                    }
                    catch (Exception ex)
                    {
                        problems.Add($"{what}: {ex.Message}");
                        context.Log.Warning(ex, "{Doing} {Part} failed", doing, what);
                        continue;
                    }

                    count++;
                    entry.Notes.Add(Strings.Fixes.Parts.Did(done, what));
                    context.Log.Success("{Done} {Part}", done, what);
                }

                return new ChangeOutcome(count, problems, restart);
            },
            CancellationToken.None);

    public static FixResult Result(ChangeOutcome outcome, int total, string done, JournalEntry entry)
    {
        var success = outcome.Problems.Count == 0;
        var message = success ? Strings.Fixes.Parts.Result.All(done, total) : Strings.Fixes.Parts.Result.Some(done, outcome.Done, total);
        return new FixResult
        {
            Success = success,
            Message = outcome.RestartNeeded ? Strings.Fixes.Parts.Result.Restart(message) : message,
            Details = outcome.Problems,
            JournalEntryId = entry.Id,
        };
    }
}

public sealed class RemoveCapabilitiesFix : FixBase
{
    public override string Id => FixIds.RemoveCapabilities;

    public override string Title => Strings.Fixes.Parts.Remove.Title;

    public override string Description => Strings.Fixes.Parts.Remove.Description;

    public override FixRisk Risk => FixRisk.Medium;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var removals = findings.Items<CapabilityRemoval>().DistinctBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (removals.Count == 0)
        {
            return Task.FromResult(Nothing(Strings.Fixes.NothingToRemove));
        }

        return Task.FromResult(Plan(
            Strings.Fixes.Parts.Remove.Summary(removals.Count),
            removals.Select(r => Strings.Fixes.Parts.Remove.Step(r.Display, r.Name)),
            [
                Strings.Fixes.Parts.Remove.NoUndo,
                Strings.Fixes.Parts.Remove.Restart,
            ],
            removals));
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var removals = StateOf<List<CapabilityRemoval>>(plan);
        var entry = context.Journal.Begin(Id, Title);
        var outcome = await DismChanges.ApplyEachAsync(
            context, entry, progress, removals, r => r.Display, "Removing", "Removed",
            (session, r) => DismApi.RemoveCapability(session, r.Name)).ConfigureAwait(false);
        context.Journal.Save(entry);
        return DismChanges.Result(outcome, removals.Count, "Removed", entry);
    }
}

public sealed class AddLanguageBasicsFix : FixBase
{
    public override string Id => FixIds.AddLanguageBasics;

    public override string Title => Strings.Fixes.Parts.Basics.Title;

    public override string Description => Strings.Fixes.Parts.Basics.Description;

    public override FixRisk Risk => FixRisk.Low;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var installs = findings.Items<CapabilityInstall>().DistinctBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (installs.Count == 0)
        {
            return Task.FromResult(Nothing(Strings.Fixes.Parts.Basics.Nothing));
        }

        return Task.FromResult(Plan(
            Strings.Fixes.Parts.Basics.Summary(installs.Count),
            installs.Select(i => Strings.Fixes.Parts.Basics.Step(i.Display, i.Name)),
            [
                Strings.Fixes.Parts.Basics.Download,
                Strings.Fixes.Parts.Basics.RemoveLater,
            ],
            installs));
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var installs = StateOf<List<CapabilityInstall>>(plan);
        var entry = context.Journal.Begin(Id, Title);
        var outcome = await DismChanges.ApplyEachAsync(
            context, entry, progress, installs, i => i.Display, "Installing", "Installed",
            (session, i) => DismApi.AddCapability(session, i.Name, limitAccess: false, sourcePaths: null)).ConfigureAwait(false);
        context.Journal.Save(entry);
        return DismChanges.Result(outcome, installs.Count, "Installed", entry);
    }
}

public sealed class FinishFeatureChangesFix : FixBase
{
    public override string Id => FixIds.FinishFeatureChanges;

    public override string Title => Strings.Fixes.Parts.Features.Title;

    public override string Description => Strings.Fixes.Parts.Features.Description;

    public override FixRisk Risk => FixRisk.Medium;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var changes = findings.Items<FeatureChange>().DistinctBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (changes.Count == 0)
        {
            return Task.FromResult(Nothing(Strings.Fixes.Parts.Features.Nothing));
        }

        return Task.FromResult(Plan(
            Strings.Fixes.Parts.Features.Summary(changes.Count),
            changes.Select(c => c.Enable
                ? Strings.Fixes.Parts.Features.Steps.Enable(c.Display, c.Name)
                : Strings.Fixes.Parts.Features.Steps.Disable(c.Display, c.Name)),
            [
                Strings.Fixes.Parts.Features.Restart,
                Strings.Fixes.Parts.Features.Download,
                Strings.Fixes.Parts.Features.OtherWay,
            ],
            changes));
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var changes = StateOf<List<FeatureChange>>(plan);
        var entry = context.Journal.Begin(Id, Title);
        var outcome = await DismChanges.ApplyEachAsync(
            context, entry, progress, changes, c => Strings.Fixes.Parts.Features.Change(c.Display, c.Enable), "Finishing", "Finished",
            (session, c) =>
            {
                if (c.Enable)
                {
                    DismApi.EnableFeature(session, c.Name, limitAccess: false, enableAll: true);
                }
                else
                {
                    // No package name: DISM then looks in the Windows Foundation package, where
                    // the optional features live.
                    DismApi.DisableFeature(session, c.Name, packageName: null!, removePayload: false);
                }
            }).ConfigureAwait(false);
        context.Journal.Save(entry);
        return DismChanges.Result(outcome, changes.Count, "Finished", entry);
    }
}

public sealed class ReregisterAppsFix : FixBase
{
    public override string Id => FixIds.ReregisterApps;

    public override string Title => Strings.Fixes.Parts.Apps.Title;

    public override string Description => Strings.Fixes.Parts.Apps.Description;

    public override FixRisk Risk => FixRisk.Low;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var apps = findings.Items<AppReregistration>().DistinctBy(a => a.PackageFullName, StringComparer.OrdinalIgnoreCase).ToList();
        if (apps.Count == 0)
        {
            return Task.FromResult(Nothing(Strings.Fixes.Parts.Apps.Nothing));
        }

        return Task.FromResult(Plan(
            Strings.Fixes.Parts.Apps.Summary(apps.Count),
            apps.Select(a => Strings.Fixes.Parts.Apps.Step(a.Display, a.ManifestPath)),
            [
                Strings.Fixes.Parts.Apps.Account,
                Strings.Fixes.Parts.Apps.Closed,
                Strings.Fixes.Parts.Apps.StillBroken,
            ],
            apps));
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var apps = StateOf<List<AppReregistration>>(plan);
        var entry = context.Journal.Begin(Id, Title);
        var problems = new List<string>();
        foreach (var app in apps)
        {
            progress.Report(Strings.Fixes.Parts.Apps.Progress.Registering(app.Display));

            // Not cancelled part way: a registration stopped half done is what this repairs.
            var result = await PowerShellRunner.RunAsync(
                context,
                $"Add-AppxPackage -DisableDevelopmentMode -ForceApplicationShutdown -Register {PowerShellRunner.Quote(app.ManifestPath)}",
                CancellationToken.None).ConfigureAwait(false);
            if (result.Succeeded)
            {
                entry.Notes.Add(Strings.Fixes.Parts.Apps.Registered(app.PackageFullName));
                context.Log.Success("Registered {App} again", app.PackageFullName);
            }
            else
            {
                problems.Add($"{app.Display}: {result.Tail(2)}");
            }
        }

        context.Journal.Save(entry);
        return problems.Count == 0
            ? Succeeded(Strings.Fixes.Parts.Apps.Done(apps.Count), entry)
            : Partly(Strings.Fixes.Parts.Apps.Partly(apps.Count - problems.Count, apps.Count), entry, problems);
    }
}
