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
                notes.Add($"{name}: already in the store.");
                continue;
            }

            var bytes = StoreFiles.TryReadAllBytes(source);
            if (bytes is null)
            {
                notes.Add($"{name}: couldn't read {source}.");
                continue;
            }

            if (!LooksLikeManifest(bytes))
            {
                notes.Add($"{name}: {source} doesn't look like a manifest, skipped.");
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
        yield return $"Copy {stage.Items.Count} manifest{(stage.Items.Count == 1 ? "" : "s")} into WinSxS\\Manifests with backup rights (robocopy /B), so the folder's permissions stay untouched";
        yield return "Give each one the owner and permissions of a manifest CBS made, so TrustedInstaller owns it like the rest";
        foreach (var item in stage.Items.Take(40))
        {
            yield return $"  {item.Name}";
        }

        if (stage.Items.Count > 40)
        {
            yield return $"  ... and {stage.Items.Count - 40} more";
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
                entry.Notes.Add($"{item.Name} was in the store already.");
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
        progress.Report($"Copying {pending.Count} manifests into WinSxS\\Manifests");

        // Not cancelled: a copy stopped halfway leaves files the journal doesn't know about.
        await StoreFiles.CopyIntoAsync(context.Processes, context.Paths, stage.Folder, context.Paths.Manifests, ["*.manifest"], recurse: false, CancellationToken.None).ConfigureAwait(false);

        var written = 0;
        foreach (var item in pending)
        {
            var target = Path.Combine(context.Paths.Manifests, item.Name + ".manifest");
            if (!File.Exists(target))
            {
                problems.Add($"{item.Name}: the copy didn't arrive.");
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
                problems.Add($"{item.Name}: written, but the owner and permissions couldn't be copied ({ex.Message}).");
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

    public const string NoSources = "There are no sources to look in. Add a folder, a .zip, an .msu or a .wim on the Sources page, or download the update packages there.";
}

public sealed class RestoreManifestsFix : FixBase
{
    public override string Id => FixIds.RestoreManifests;

    public override string Title => "Restore missing manifests";

    public override string Description => "Copies the missing manifests from your sources (update packages, install images, folders) into WinSxS\\Manifests, with the owner and permissions CBS gives its own.";

    public override FixRisk Risk => FixRisk.Medium;

    public override async Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var needs = findings.Items<ManifestNeed>().DistinctBy(n => n.Key, StringComparer.OrdinalIgnoreCase).ToList();
        if (needs.Count == 0)
        {
            return Nothing("No missing manifests were found.");
        }

        progress.Report("Reading WinSxS\\Manifests");
        var catalog = await Task.Run(() => ManifestCatalog.Load(context.Paths, cancellationToken), cancellationToken).ConfigureAwait(false);
        var open = needs.Where(n => !IsPresent(catalog, n)).ToList();
        if (open.Count == 0)
        {
            return Nothing("All of them are in the store now.");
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
                    notes.Add($"{need.Display}: not in the sources.");
                    continue;
                }

                // Shortened names can stand for several components, so a match that isn't
                // unique is a guess, and a guessed manifest is worse than a missing one.
                if (names.Count > 1)
                {
                    notes.Add($"{need.Display}: the sources have {names.Count} different manifests that could be it ({string.Join(", ", names.Take(3))}), so none is used.");
                    continue;
                }

                picks.Add((names[0], candidates[0]));
            }

            var stage = await Task.Run(() => ManifestRestorer.Stage(context, catalog, picks, notes, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (stage.Items.Count == 0)
            {
                ManifestRestorer.TryDelete(stage.Folder);
                return Nothing("None of the missing manifests are in the sources.", notes.Concat(session.Notes));
            }

            return Plan(
                $"{stage.Items.Count} of {open.Count} missing manifests were found in the sources and are ready to copy.",
                ManifestRestorer.Steps(stage),
                notes.Append("Retry the install that failed right after: cleanup removes manifests nothing holds yet."),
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
            return Partly($"Restored {written} of {stage.Items.Count} manifests.", entry, problems);
        }

        return Succeeded($"Restored {Plural(written, "manifest")}. Retry the install that failed now.", entry);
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

    public override string Title => "Restore checkpoint manifests";

    public override string Description => "Copies the checkpoint package's manifests into WinSxS\\Manifests for components the store has only at older versions. Needs the checkpoint package as a source. Run it right before retrying the update, because cleanup removes manifests nothing holds yet.";

    public override FixRisk Risk => FixRisk.Medium;

    public override bool IsTool => true;

    public override async Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var version = context.Cbs.GetCheckpointComponentVersion();
        if (version is null || Keyform.TryVersion(version) is not { } checkpoint)
        {
            return Nothing("No checkpoint cumulative update is staged on this PC, so there is no checkpoint version to restore.");
        }

        progress.Report("Reading WinSxS\\Manifests");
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
                $"{version} manifests in the sources: {seen}",
                $"  for components not on this PC: {notInStore}",
                $"  with no older version in the store: {noOlder}",
                $"  already in the store: {already}",
            };

            if (seen == 0)
            {
                return Nothing($"The sources have no {version} manifests. Add the checkpoint package (the smaller .msu of the cumulative update, or its .wim) on the Sources page.", notes.Concat(session.Notes));
            }

            var stage = await Task.Run(() => ManifestRestorer.Stage(context, catalog, picks, notes, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (stage.Items.Count == 0)
            {
                ManifestRestorer.TryDelete(stage.Folder);
                return Nothing("The store has every checkpoint manifest it needs.", notes);
            }

            return Plan(
                $"{stage.Items.Count} {version} manifests are missing for components the store has at an older version.",
                ManifestRestorer.Steps(stage),
                notes.Append("Retry the update right after: cleanup removes manifests nothing holds yet."),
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
            return Partly($"Restored {written} of {stage.Items.Count} manifests.", entry, problems);
        }

        return Succeeded($"Restored {Plural(written, "manifest")}. Retry the update now.", entry);
    }
}
