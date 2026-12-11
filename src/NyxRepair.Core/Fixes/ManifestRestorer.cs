namespace NyxRepair.Core.Fixes;

public sealed record StagedManifest(string Name, string StagedFile, string Source, string? Template);

public sealed record ManifestStage(string Folder, IReadOnlyList<StagedManifest> Items);

/// <summary>
/// Puts manifests from a source into WinSxS\Manifests. Shared by the fix for manifests the
/// scan found missing and the tool that restores a whole checkpoint's worth.
/// </summary>
public static class ManifestRestorer
{
    /// <summary>
    /// Store manifests are kept compressed (DCM) or as plain XML. Anything else means the
    /// source holds something other than a manifest, and CBS would choke on it.
    /// </summary>
    public static bool LooksLikeManifest(byte[] bytes)
    {
        if (bytes.Length < 5)
        {
            return false;
        }

        var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(8, bytes.Length));
        return head.StartsWith("DCM", StringComparison.Ordinal) || head.Contains("<?xm", StringComparison.Ordinal);
    }

    /// <summary>Copies the chosen manifests into a staging folder, so applying needs no source.</summary>
    public static ManifestStage Stage(
        RepairContext context,
        ManifestCatalog catalog,
        IEnumerable<(string Name, string SourcePath)> picks,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var folder = context.Paths.NewWorkDirectory("manifests");
        var items = new List<StagedManifest>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, source) in picks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(name))
            {
                continue;
            }

            if (catalog.Contains(name))
            {
                notes.Add(Strings.Fixes.Manifests.InStore(name));
                continue;
            }

            var bytes = StoreFiles.TryReadAllBytes(source);
            if (bytes is null)
            {
                notes.Add(Strings.Fixes.Manifests.Unreadable(name, source));
                continue;
            }

            if (!LooksLikeManifest(bytes))
            {
                notes.Add(Strings.Fixes.Manifests.NotAManifest(name, source));
                continue;
            }

            var staged = Path.Combine(folder, name + ".manifest");
            File.WriteAllBytes(staged, bytes);
            items.Add(new StagedManifest(name, staged, source, catalog.TemplateFor(name)));
        }

        return new ManifestStage(folder, items);
    }

    public static IEnumerable<string> Steps(ManifestStage stage)
    {
        yield return Strings.Fixes.Manifests.Steps.Copy(stage.Items.Count);
        yield return Strings.Fixes.Manifests.Steps.Permissions;
        foreach (var item in stage.Items.Take(40))
        {
            yield return $"  {item.Name}";
        }

        if (stage.Items.Count > 40)
        {
            yield return "  " + Strings.Checks.MoreLines(stage.Items.Count - 40);
        }
    }

    public static async Task<(int Written, List<string> Problems)> ApplyAsync(
        RepairContext context,
        ManifestStage stage,
        JournalEntry entry,
        IProgress<string> progress)
    {
        var problems = new List<string>();
        var pending = new List<StagedManifest>();
        foreach (var item in stage.Items)
        {
            // Anything Windows put there since the plan stays as Windows put it.
            if (File.Exists(Path.Combine(context.Paths.Manifests, item.Name + ".manifest")))
            {
                entry.Notes.Add(Strings.Fixes.Manifests.AlreadyThere(item.Name));
                File.Delete(item.StagedFile);
                continue;
            }

            pending.Add(item);
        }

        if (pending.Count == 0)
        {
            return (0, problems);
        }

        Privileges.EnableStoreAccess();
        progress.Report(Strings.Fixes.Manifests.Progress.Copying(pending.Count));

        // Not cancelled: a copy stopped halfway leaves files the journal doesn't know about.
        await StoreFiles.CopyIntoAsync(context.Processes, context.Paths, stage.Folder, context.Paths.Manifests, ["*.manifest"], recurse: false, CancellationToken.None).ConfigureAwait(false);

        var written = 0;
        foreach (var item in pending)
        {
            var target = Path.Combine(context.Paths.Manifests, item.Name + ".manifest");
            if (!File.Exists(target))
            {
                problems.Add(Strings.Fixes.Manifests.NotArrived(item.Name));
                continue;
            }

            entry.Actions.Add(new UndoAction { Kind = UndoKinds.DeleteStoreFile, Path = target });
            written++;
            if (item.Template is null)
            {
                continue;
            }

            try
            {
                StoreSecurity.CopyFrom(item.Template, target);
            }
            catch (Exception ex)
            {
                problems.Add(Strings.Fixes.Manifests.PermissionsFailed(item.Name, ex.Message));
            }
        }

        context.Journal.Save(entry);
        TryDelete(stage.Folder);
        return (written, problems);
    }

    public static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception)
        {
            // Leftovers in the work folder are harmless.
        }
    }

    /// <summary>Opens the configured sources and indexes the manifests in them.</summary>
    public static async Task<(SourceSession Session, SourceIndex Index)> OpenSourcesAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var session = await context.Sources.OpenAsync(new SourceOptions(), progress, cancellationToken).ConfigureAwait(false);
        try
        {
            var index = await Task.Run(() => SourceIndex.Build(session.Roots, _ => false, includeManifests: true, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
            return (session, index);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static string NoSources => Strings.Fixes.Manifests.NoSources;
}

public sealed class RestoreManifestsFix : FixBase
{
    public override string Id => FixIds.RestoreManifests;

    public override string Title => Strings.Fixes.Manifests.Restore.Title;

    public override string Description => Strings.Fixes.Manifests.Restore.Description;

    public override FixRisk Risk => FixRisk.Medium;

    public override async Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var needs = findings.Items<ManifestNeed>().DistinctBy(n => n.Key, StringComparer.OrdinalIgnoreCase).ToList();
        if (needs.Count == 0)
        {
            return Nothing(Strings.Fixes.Manifests.Restore.NoneMissing);
        }

        progress.Report(Strings.Checks.Records.Progress.Manifests);
        var catalog = await Task.Run(() => ManifestCatalog.Load(context.Paths, cancellationToken), cancellationToken).ConfigureAwait(false);
        var open = needs.Where(n => !IsPresent(catalog, n)).ToList();
        if (open.Count == 0)
        {
            return Nothing(Strings.Fixes.Manifests.Restore.AllThere);
        }

        var (session, index) = await ManifestRestorer.OpenSourcesAsync(context, progress, cancellationToken).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            if (session.Roots.Count == 0)
            {
                return Nothing(ManifestRestorer.NoSources, session.Notes);
            }

            var notes = new List<string>();
            var picks = new List<(string Name, string SourcePath)>();
            foreach (var need in open)
            {
                var candidates = Candidates(index, need);
                var names = candidates.Select(p => Path.GetFileNameWithoutExtension(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (names.Count == 0)
                {
                    notes.Add(Strings.Fixes.Manifests.NotInSources(need.Display));
                    continue;
                }

                // Shortened names can stand for several components, so a match that isn't
                // unique is a guess, and a guessed manifest is worse than a missing one.
                if (names.Count > 1)
                {
                    notes.Add(Strings.Fixes.Manifests.Ambiguous(need.Display, names.Count, string.Join(", ", names.Take(3))));
                    continue;
                }

                picks.Add((names[0], candidates[0]));
            }

            var stage = await Task.Run(() => ManifestRestorer.Stage(context, catalog, picks, notes, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (stage.Items.Count == 0)
            {
                ManifestRestorer.TryDelete(stage.Folder);
                return Nothing(Strings.Fixes.Manifests.Restore.NoneInSources, notes.Concat(session.Notes));
            }

            return Plan(
                Strings.Fixes.Manifests.Restore.Found(stage.Items.Count, open.Count),
                ManifestRestorer.Steps(stage),
                notes.Append(Strings.Fixes.Manifests.Restore.Retry),
                stage);
        }
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var stage = StateOf<ManifestStage>(plan);
        var entry = context.Journal.Begin(Id, Title);
        var (written, problems) = await ManifestRestorer.ApplyAsync(context, stage, entry, progress).ConfigureAwait(false);
        if (problems.Count > 0)
        {
            return Partly(Strings.Fixes.Manifests.Partly(written, stage.Items.Count), entry, problems);
        }

        return Succeeded(Strings.Fixes.Manifests.Restore.Done(written), entry);
    }

    private static bool IsPresent(ManifestCatalog catalog, ManifestNeed need)
    {
        if (need.Name is not null)
        {
            return catalog.Contains(need.Name);
        }

        if (need.Hash is not null)
        {
            return catalog.ContainsHash(need.Hash);
        }

        return need.Prefixes is not null && need.Prefixes.Any(prefix => catalog.FindByPrefix(prefix) is not null);
    }

    private static List<string> Candidates(SourceIndex index, ManifestNeed need)
    {
        if (need.Name is not null)
        {
            return index.ManifestsByName.TryGetValue(need.Name, out var byName) ? byName : new List<string>();
        }

        if (need.Hash is not null)
        {
            return index.ManifestsByHash.TryGetValue(need.Hash, out var byHash) ? byHash : new List<string>();
        }

        if (need.Prefixes is not { Count: > 0 } prefixes)
        {
            return new List<string>();
        }

        return index.ManifestsByName
            .Where(kv => prefixes.Any(prefix => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .SelectMany(kv => kv.Value)
            .ToList();
    }
}

/// <summary>
/// Restores every checkpoint manifest the store lacks for a component it has at an older
/// version. That is what CBS needs to stage the checkpoint step of an update for features
/// added after the checkpoint (0x800f081f, "Could not find ... version 10.0.26100.1746").
/// </summary>
public sealed class CheckpointManifestsTool : FixBase
{
    public override string Id => FixIds.CheckpointManifests;

    public override string Title => Strings.Fixes.Manifests.Checkpoint.Title;

    public override string Description => Strings.Fixes.Manifests.Checkpoint.Description;

    public override FixRisk Risk => FixRisk.Medium;

    public override bool IsTool => true;

    public override async Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var version = context.Cbs.GetCheckpointComponentVersion();
        if (version is null || Keyform.TryVersion(version) is not { } checkpoint)
        {
            return Nothing(Strings.Fixes.Manifests.Checkpoint.NoCheckpoint);
        }

        progress.Report(Strings.Checks.Records.Progress.Manifests);
        var catalog = await Task.Run(() => ManifestCatalog.Load(context.Paths, cancellationToken), cancellationToken).ConfigureAwait(false);

        var (session, index) = await ManifestRestorer.OpenSourcesAsync(context, progress, cancellationToken).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            if (session.Roots.Count == 0)
            {
                return Nothing(ManifestRestorer.NoSources, session.Notes);
            }

            int seen = 0, notInStore = 0, noOlder = 0, already = 0;
            var picks = new List<(string Name, string SourcePath)>();
            foreach (var (name, paths) in index.ManifestsByName)
            {
                var keyform = Keyform.TryParse(name);
                if (keyform is null || keyform.VersionText != version)
                {
                    continue;
                }

                seen++;

                // A component the store has never heard of belongs to something not on this PC.
                if (!catalog.ByStem.TryGetValue(keyform.Stem, out var have))
                {
                    notInStore++;
                    continue;
                }

                if (!have.Any(h => h.Version < checkpoint))
                {
                    noOlder++;
                    continue;
                }

                // Only the exact name settles it: a shortened name can stand for several
                // languages' components, and another one's copy says nothing about this one.
                if (catalog.Contains(name))
                {
                    already++;
                    continue;
                }

                picks.Add((name, paths[0]));
            }

            var notes = new List<string>
            {
                Strings.Fixes.Manifests.Checkpoint.Seen(version, seen),
                "  " + Strings.Fixes.Manifests.Checkpoint.NotInStore(notInStore),
                "  " + Strings.Fixes.Manifests.Checkpoint.NoOlder(noOlder),
                "  " + Strings.Fixes.Manifests.Checkpoint.Already(already),
            };

            if (seen == 0)
            {
                return Nothing(Strings.Fixes.Manifests.Checkpoint.NoneInSources(version), notes.Concat(session.Notes));
            }

            var stage = await Task.Run(() => ManifestRestorer.Stage(context, catalog, picks, notes, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (stage.Items.Count == 0)
            {
                ManifestRestorer.TryDelete(stage.Folder);
                return Nothing(Strings.Fixes.Manifests.Checkpoint.NoneMissing, notes);
            }

            return Plan(
                Strings.Fixes.Manifests.Checkpoint.Found(stage.Items.Count, version),
                ManifestRestorer.Steps(stage),
                notes.Append(Strings.Fixes.Manifests.Checkpoint.Retry),
                stage);
        }
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var stage = StateOf<ManifestStage>(plan);
        var entry = context.Journal.Begin(Id, Title);
        var (written, problems) = await ManifestRestorer.ApplyAsync(context, stage, entry, progress).ConfigureAwait(false);
        if (problems.Count > 0)
        {
            return Partly(Strings.Fixes.Manifests.Partly(written, stage.Items.Count), entry, problems);
        }

        return Succeeded(Strings.Fixes.Manifests.Checkpoint.Done(written), entry);
    }
}
