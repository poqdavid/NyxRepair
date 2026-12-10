namespace NyxRepair.Core.Fixes;

/// <summary>
/// Puts back p! (pinned) or s! (staged) marks on deployment records as exact copies of their
/// twin on the same record. CSI writes both with the same name after the prefix and the same
/// data, so a twin is all it takes to rebuild the other one exactly.
/// </summary>
public sealed class HoldRecordsFix : FixBase
{
    public override string Id => FixIds.HoldRecords;

    public override string Title => "Restore missing hold records";

    public override string Description => "Adds missing p! or s! marks to deployment records in HKLM\\COMPONENTS, each an exact copy of its twin on the same record. The whole hive is saved first.";

    public override FixRisk Risk => FixRisk.High;

    private sealed record PlannedValue(string DeploymentKey, string Name, byte[] Data, string Reference);

    public override async Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var repairs = findings.Items<HoldRepair>().DistinctBy(r => $"{r.DeploymentKey}|{r.MissingValueName}").ToList();
        if (repairs.Count == 0)
        {
            return Nothing("There are no missing hold records to restore.");
        }

        if (context.Activity.IsTiWorkerRunning())
        {
            return Nothing("Windows is servicing right now (TiWorker is running). Wait until it has finished and scan again.");
        }

        progress.Report("Reading the deployment records again");
        return await Task.Run(
            () =>
            {
                using var hive = ComponentsHive.OpenRead(context.Log);
                using var deployments = hive.OpenDeployments() ?? throw new InvalidOperationException(@"The COMPONENTS hive has no CanonicalData\Deployments key.");
                var planned = new List<PlannedValue>();
                var problems = new List<string>();
                var already = 0;
                foreach (var repair in repairs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var key = deployments.OpenSubKey(repair.DeploymentKey);
                    if (key is null)
                    {
                        problems.Add($"{repair.DeploymentKey} no longer exists.");
                        continue;
                    }

                    if (key.GetValue(repair.MissingValueName) is not null)
                    {
                        already++;
                        continue;
                    }

                    // The twin is read again here rather than trusted from the scan, because
                    // what gets written is exactly what is on the record now.
                    if (key.GetValue(repair.TwinValueName) is not byte[] twin || DeploymentMarks.DecodeReference(twin) != repair.Reference)
                    {
                        problems.Add($"{repair.DeploymentKey}: the twin {repair.TwinValueName} isn't there any more.");
                        continue;
                    }

                    planned.Add(new PlannedValue(repair.DeploymentKey, repair.MissingValueName, twin, repair.Reference));
                }

                if (problems.Count > 0)
                {
                    return Nothing("The records changed since the scan, so nothing will be written. Scan again.", problems);
                }

                if (planned.Count == 0)
                {
                    return Nothing($"All {already} records are in place already.");
                }

                var steps = new List<string>
                {
                    "Make sure Windows isn't servicing, and stop the Windows Modules Installer service if it holds the component store",
                    "Save the whole COMPONENTS hive to the backup folder",
                };
                steps.AddRange(planned.Take(40).Select(p => $"Add {p.Name} to {p.DeploymentKey}"));
                if (planned.Count > 40)
                {
                    steps.Add($"... and {planned.Count - 40} more");
                }

                steps.Add("Read every value back and compare it with what was written");

                return Plan(
                    $"{Plural(planned.Count, "value")} will be added, each an exact copy of its twin on the same record.",
                    steps,
                    [
                        "This changes Windows' own component store records. Retry the failed update straight after, and keep the backup until it has installed.",
                        "Undo removes exactly these values again.",
                    ],
                    planned);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var planned = StateOf<List<PlannedValue>>(plan);
        context.Activity.EnsureIdle();
        var entry = context.Journal.Begin(Id, Title);

        progress.Report("Getting sole access to the component store");
        using var hive = await ComponentsHive.OpenWriteAsync(context.Activity, context.Log, cancellationToken).ConfigureAwait(false);

        // From here on the work isn't cancelled: stopping halfway would leave a set of
        // records that only partly matches either the backup or the plan.
        var backup = Path.Combine(entry.BackupDirectory!, "COMPONENTS.hiv");
        progress.Report("Saving the COMPONENTS hive");
        hive.SaveCopy(backup);
        entry.Notes.Add($"Saved the COMPONENTS hive to {backup} before writing.");
        context.Journal.Save(entry);

        var written = 0;
        var problems = new List<string>();
        foreach (var value in planned)
        {
            var relative = ComponentsHive.DeploymentsPath + "\\" + value.DeploymentKey;
            try
            {
                using (var key = hive.Root.OpenSubKey(relative))
                {
                    if (key?.GetValue(value.Name) is not null)
                    {
                        entry.Notes.Add($"{value.DeploymentKey} {value.Name} was already there.");
                        continue;
                    }
                }

                hive.SetBinary(relative, value.Name, value.Data);
                entry.Actions.Add(new UndoAction
                {
                    Kind = UndoKinds.DeleteRegistryValue,
                    Path = ComponentsHive.MountName + "\\" + relative,
                    Name = value.Name,
                });
                context.Journal.Save(entry);

                using var check = hive.Root.OpenSubKey(relative);
                if (check?.GetValue(value.Name) is byte[] back && back.AsSpan().SequenceEqual(value.Data))
                {
                    written++;
                    context.Log.Success("Added {Mark} to {DeploymentKey}", value.Name, value.DeploymentKey);
                }
                else
                {
                    problems.Add($"{value.DeploymentKey} {value.Name} doesn't read back as written.");
                }
            }
            catch (Exception ex)
            {
                problems.Add($"{value.DeploymentKey} {value.Name}: {ex.Message}");
            }
        }

        context.Journal.Save(entry);
        if (problems.Count > 0)
        {
            return Partly($"Added {written} of {planned.Count} values.", entry, problems.Append($"The hive backup is {backup}."));
        }

        return Succeeded($"Added {Plural(written, "value")}. Retry the update that failed now.", entry, [$"Hive backup: {backup}"]);
    }
}
