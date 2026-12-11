using Microsoft.Dism;

namespace NyxRepair.Core.Fixes;

/// <summary>What a run of DISM changes came to.</summary>
internal sealed record ChangeOutcome(int Done, List<string> Problems, bool RestartNeeded);

internal static class DismChanges
{
    /// <summary>
    /// Makes one DISM change per item in a single session. One that fails doesn't stop the
    /// rest, and none is cancelled part way: DISM would leave the part in the very state the
    /// fix is trying to get it out of.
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
                    progress.Report($"{doing} {what}");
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
                    entry.Notes.Add($"{done} {what}.");
                    context.Log.Success("{Done} {Part}", done, what);
                }

                return new ChangeOutcome(count, problems, restart);
            },
            CancellationToken.None);

    public static FixResult Result(ChangeOutcome outcome, int total, string word, string done, JournalEntry entry)
    {
        var restart = outcome.RestartNeeded ? " Restart to finish." : "";
        var success = outcome.Problems.Count == 0;
        return new FixResult
        {
            Success = success,
            Message = success
                ? $"{done} {(total == 1 ? $"1 {word}" : $"{total} {word}s")}.{restart}"
                : $"{done} {outcome.Done} of {total}.{restart}",
            Details = outcome.Problems,
            JournalEntryId = entry.Id,
        };
    }
}

public sealed class RemoveCapabilitiesFix : FixBase
{
    public override string Id => FixIds.RemoveCapabilities;

    public override string Title => "Remove stuck or left behind features";

    public override string Description => "Removes Features on Demand, language features included, that are stuck part way or were left behind by a language that's gone. They can be added again from Settings.";

    public override FixRisk Risk => FixRisk.Medium;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var removals = findings.Items<CapabilityRemoval>().DistinctBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (removals.Count == 0)
        {
            return Task.FromResult(Nothing("There is nothing to remove."));
        }

        return Task.FromResult(Plan(
            $"{Plural(removals.Count, "feature")} will be removed.",
            removals.Select(r => $"Remove {r.Display} ({r.Name})"),
            [
                "There is no undo here. To have a feature back, add it again from Settings > System > Optional features, or for a language from Settings > Time & language > Language & region.",
                "Removing can take a few minutes, and Windows may want a restart to finish.",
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
        return DismChanges.Result(outcome, removals.Count, "feature", "Removed", entry);
    }
}

public sealed class AddLanguageBasicsFix : FixBase
{
    public override string Id => FixIds.AddLanguageBasics;

    public override string Title => "Install missing typing and spell checking";

    public override string Description => "Installs the basic features (typing and spell checking) of display languages that are missing them. Windows downloads them from Windows Update.";

    public override FixRisk Risk => FixRisk.Low;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var installs = findings.Items<CapabilityInstall>().DistinctBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (installs.Count == 0)
        {
            return Task.FromResult(Nothing("There is nothing to install."));
        }

        return Task.FromResult(Plan(
            $"{Plural(installs.Count, "feature")} will be installed.",
            installs.Select(i => $"Install {i.Display} ({i.Name})"),
            [
                "Windows downloads these from Windows Update, or from the update server your organization set, so that needs to work. It can take a few minutes.",
                "To remove them again, use Settings > Time & language > Language & region.",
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
        return DismChanges.Result(outcome, installs.Count, "feature", "Installed", entry);
    }
}

public sealed class FinishFeatureChangesFix : FixBase
{
    public override string Id => FixIds.FinishFeatureChanges;

    public override string Title => "Finish stuck optional feature changes";

    public override string Description => "Takes optional features that were left enable or disable pending the rest of the way, by enabling or disabling them again. A restart finishes the change.";

    public override FixRisk Risk => FixRisk.Medium;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var changes = findings.Items<FeatureChange>().DistinctBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (changes.Count == 0)
        {
            return Task.FromResult(Nothing("There is nothing to finish."));
        }

        return Task.FromResult(Plan(
            $"{Plural(changes.Count, "optional feature")} will be taken the rest of the way.",
            changes.Select(c => c.Enable
                ? $"Enable {c.Display} ({c.Name}), with the features it needs"
                : $"Disable {c.Display} ({c.Name})"),
            [
                "A restart finishes the change.",
                "Enabling can need files Windows doesn't keep, which it then downloads from Windows Update.",
                "To go the other way afterwards, use Turn Windows features on or off.",
            ],
            changes));
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var changes = StateOf<List<FeatureChange>>(plan);
        var entry = context.Journal.Begin(Id, Title);
        var outcome = await DismChanges.ApplyEachAsync(
            context, entry, progress, changes, c => $"{c.Display} ({(c.Enable ? "enable" : "disable")})", "Finishing", "Finished",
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
        return DismChanges.Result(outcome, changes.Count, "optional feature", "Finished", entry);
    }
}

public sealed class ReregisterAppsFix : FixBase
{
    public override string Id => FixIds.ReregisterApps;

    public override string Title => "Register broken apps again";

    public override string Description => "Registers Store and built-in apps again from their own folders, which repairs a broken registration and picks up a dependency that is on the PC but not registered.";

    public override FixRisk Risk => FixRisk.Low;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var apps = findings.Items<AppReregistration>().DistinctBy(a => a.PackageFullName, StringComparer.OrdinalIgnoreCase).ToList();
        if (apps.Count == 0)
        {
            return Task.FromResult(Nothing("There is nothing to register."));
        }

        return Task.FromResult(Plan(
            $"{Plural(apps.Count, "app")} will be registered again.",
            apps.Select(a => $"Register {a.Display} from {a.ManifestPath}"),
            [
                "This registers the apps for the account NyxRepair runs as.",
                "Any of these apps that is open is closed first.",
                "If an app is still broken afterwards, reinstall it from the Microsoft Store. The Repair the component store tool restores the files of apps that come with Windows.",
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
            progress.Report($"Registering {app.Display}");

            // Not cancelled part way: a registration stopped half done is what this repairs.
            var result = await PowerShellRunner.RunAsync(
                context,
                $"Add-AppxPackage -DisableDevelopmentMode -ForceApplicationShutdown -Register {PowerShellRunner.Quote(app.ManifestPath)}",
                CancellationToken.None).ConfigureAwait(false);
            if (result.Succeeded)
            {
                entry.Notes.Add($"Registered {app.PackageFullName} again.");
                context.Log.Success("Registered {App} again", app.PackageFullName);
            }
            else
            {
                problems.Add($"{app.Display}: {result.Tail(2)}");
            }
        }

        context.Journal.Save(entry);
        return problems.Count == 0
            ? Succeeded($"Registered {Plural(apps.Count, "app")} again.", entry)
            : Partly($"Registered {apps.Count - problems.Count} of {apps.Count} again.", entry, problems);
    }
}
