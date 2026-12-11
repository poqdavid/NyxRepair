namespace NyxRepair.Core.Fixes;

/// <summary>
/// Puts back p! (pinned) or s! (staged) marks on deployment records as exact copies of their
/// twin on the same record. CSI writes both with the same name after the prefix and the same
/// data, so a twin is all it takes to rebuild the other one exactly.
/// </summary>
public sealed class HoldRecordsFix : FixBase
{
    public override string Id => FixIds.HoldRecords;

    public override string Title => Strings.Fixes.Holds.Title;

    public override string Description => Strings.Fixes.Holds.Description;

    public override FixRisk Risk => FixRisk.High;

    private sealed record PlannedValue(string DeploymentKey, string Name, byte[] Data, string Reference);

    public override async Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var repairs = findings.Items<HoldRepair>().DistinctBy(r => $"{r.DeploymentKey}|{r.MissingValueName}").ToList();
        if (repairs.Count == 0)
        {
            return Nothing(Strings.Fixes.Holds.Nothing);
        }

        if (context.Activity.IsTiWorkerRunning())
        {
            return Nothing(Strings.Fixes.Servicing);
        }

        progress.Report(Strings.Fixes.Holds.Progress.Reading);
        return await Task.Run(
            () =>
            {
                using var hive = ComponentsHive.OpenRead(context.Log);
                using var deployments = hive.OpenDeployments() ?? throw new InvalidOperationException(Strings.Checks.Records.NoDeploymentsKey);
                var planned = new List<PlannedValue>();
                var problems = new List<string>();
                var already = 0;
                foreach (var repair in repairs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var key = deployments.OpenSubKey(repair.DeploymentKey);
                    if (key is null)
                    {
                        problems.Add(Strings.Fixes.Holds.Gone(repair.DeploymentKey));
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
                        problems.Add(Strings.Fixes.Holds.TwinGone(repair.DeploymentKey, repair.TwinValueName));
                        continue;
                    }

                    planned.Add(new PlannedValue(repair.DeploymentKey, repair.MissingValueName, twin, repair.Reference));
                }

                if (problems.Count > 0)
                {
                    return Nothing(Strings.Fixes.Holds.Changed, problems);
                }

                if (planned.Count == 0)
                {
                    return Nothing(Strings.Fixes.Holds.AllInPlace(already));
                }

                var steps = new List<string>
                {
                    Strings.Fixes.Holds.Steps.Idle,
                    Strings.Fixes.Holds.Steps.SaveHive,
                };
                steps.AddRange(planned.Take(40).Select(p => Strings.Fixes.Holds.Steps.Add(p.Name, p.DeploymentKey)));
                if (planned.Count > 40)
                {
                    steps.Add(Strings.Checks.MoreLines(planned.Count - 40));
                }

                steps.Add(Strings.Fixes.Holds.Steps.Verify);

                return Plan(
                    Strings.Fixes.Holds.Summary(planned.Count),
                    steps,
                    [
                        Strings.Fixes.Holds.Warning,
                        Strings.Fixes.UndoRemovesValues,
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

        progress.Report(Strings.Fixes.SoleAccess);
        using var hive = await ComponentsHive.OpenWriteAsync(context.Activity, context.Log, cancellationToken).ConfigureAwait(false);

        // From here on the work isn't cancelled: stopping halfway would leave a set of
        // records that only partly matches either the backup or the plan.
        var backup = Path.Combine(entry.BackupDirectory!, "COMPONENTS.hiv");
        progress.Report(Strings.Fixes.Holds.Progress.SavingHive);
        hive.SaveCopy(backup);
        entry.Notes.Add(Strings.Fixes.Holds.HiveSaved(backup));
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
                        entry.Notes.Add(Strings.Fixes.Holds.AlreadyThere(value.DeploymentKey, value.Name));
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
                    problems.Add(Strings.Fixes.Holds.ReadBackFailed(value.DeploymentKey, value.Name));
                }
            }
            catch (Exception ex)
            {
                problems.Add(Strings.Fixes.Holds.ValueFailed(value.DeploymentKey, value.Name, ex.Message));
            }
        }

        context.Journal.Save(entry);
        if (problems.Count > 0)
        {
            return Partly(Strings.Fixes.Holds.Partly(written, planned.Count), entry, problems.Append(Strings.Fixes.Holds.HiveBackupIs(backup)));
        }

        return Succeeded(Strings.Fixes.Holds.Done(written), entry, [Strings.Fixes.Holds.HiveBackup(backup)]);
    }
}
