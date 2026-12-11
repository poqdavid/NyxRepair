namespace NyxRepair.Core.Fixes;

/// <summary>
/// Rebuilds checkpoint copies of files in WinSxS so the current update's deltas have
/// something to apply to (0x800f0993, PSFX_E_REBASE_HYDRATION_CANDIDATES_MISSING).
/// </summary>
/// <remarks>
/// Each checkpoint file is rebuilt from an older copy WinSxS already has plus the checkpoint
/// package's own forward delta (f\), or its delta from nothing (n\). Microsoft's deltas carry
/// a SHA-256 of the file they produce and the delta engine checks it, so a successful apply
/// proves the result. When the current update's delta is in the sources too it is applied on
/// top, which proves the result is the starting point CBS wants. Nothing that fails either
/// check is written.
/// </remarks>
public sealed class CheckpointBaseFix : FixBase
{
    private const int LayoutSample = 400;

    public override string Id => FixIds.CheckpointBase;

    public override string Title => Strings.Fixes.Checkpoint.Title;

    public override string Description => Strings.Fixes.Checkpoint.Description;

    public override FixRisk Risk => FixRisk.High;

    private sealed record Target(Keyform Keyform, string File);

    private sealed record Item(string Keyform, string TargetDir, string File, string StageDir, bool Replace, bool HasR, bool HasF, string Template, string Sha256);

    private sealed record State(IReadOnlyList<Item> Items, string StageRoot);

    private sealed record BaseCopy(string Folder, byte[] Bytes, Version Version);

    public override async Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var notes = new List<string>();
        var targets = new List<Target>();
        foreach (var wanted in findings.Items<HydrationTarget>().DistinctBy(t => $"{t.CheckpointKeyform}\\{t.File}", StringComparer.OrdinalIgnoreCase))
        {
            if (Keyform.TryParse(wanted.CheckpointKeyform) is { } keyform && wanted.File.Length > 0)
            {
                targets.Add(new Target(keyform, wanted.File));
            }
            else
            {
                notes.Add(Strings.Fixes.Checkpoint.NotAComponent(wanted.CheckpointKeyform, wanted.File));
            }
        }

        if (targets.Count == 0)
        {
            return Nothing(Strings.Fixes.Checkpoint.Nothing, notes);
        }

        var engine = DeltaEngine.Load(context.Paths, context.Log);
        if (!engine.IsAvailable)
        {
            return Nothing(Strings.Fixes.Checkpoint.NoDeltaEngine);
        }

        var stems = targets.Select(t => t.Keyform.Stem).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var session = await context.Sources.OpenAsync(new SourceOptions(), progress, cancellationToken).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            if (session.Roots.Count == 0)
            {
                return Nothing(ManifestRestorer.NoSources, session.Notes);
            }

            var index = await Task.Run(() => SourceIndex.Build(session.Roots, k => stems.Contains(k.Stem), includeManifests: false, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
            notes.Add(Strings.Fixes.Checkpoint.Searched(session.Roots.Count, index.ComponentFolderCount));
            return await Task.Run(() => Build(context, engine, targets, index, notes, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
    }

    private FixPlan Build(RepairContext context, DeltaEngine engine, List<Target> targets, SourceIndex index, List<string> notes, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var stageRoot = context.Paths.NewWorkDirectory("checkpoint");
        var layouts = new Dictionary<string, (bool KeepR, bool KeepF)>(StringComparer.Ordinal);
        var items = new List<Item>();

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var keyform = target.Keyform;
            var file = target.File;
            var checkpoint = keyform.Version;
            progress.Report(Strings.Fixes.Checkpoint.Progress.Rebuilding(file, keyform.VersionText));

            if (!layouts.TryGetValue(keyform.VersionText, out var layout))
            {
                layout = SampleLayout(context, keyform.VersionText);
                layouts[keyform.VersionText] = layout;
                notes.Add(Strings.Fixes.Checkpoint.Layout(keyform.VersionText, layout.KeepR, layout.KeepF));
            }

            var available = index.ComponentsByStem.TryGetValue(keyform.Stem, out var found) ? found : new List<SourceComponent>();
            var later = available
                .Where(c => c.Keyform.Version > checkpoint && File.Exists(Path.Combine(c.Path, "f", file)))
                .OrderByDescending(c => c.Keyform.Version)
                .ToList();
            var checkpointDirs = available.Where(c => c.Keyform.Version == checkpoint).ToList();

            var targetDir = Path.Combine(context.Paths.WinSxS, keyform.Name);
            var targetFile = Path.Combine(targetDir, file);
            var replace = false;
            if (File.Exists(targetFile))
            {
                if (later.Count == 0)
                {
                    notes.Add(Strings.Fixes.Checkpoint.InStore.NoNewerDelta(file));
                    continue;
                }

                var have = StoreFiles.TryReadAllBytes(targetFile);
                if (have is null)
                {
                    notes.Add(Strings.Fixes.Checkpoint.InStore.Unreadable(file));
                    continue;
                }

                var confirming = FindConfirming(engine, have, later, file);
                if (confirming is not null)
                {
                    notes.Add(Strings.Fixes.Checkpoint.InStore.Confirmed(file, confirming.Keyform.VersionText));
                    continue;
                }

                // CBS starts from this copy and fails the same way, so a copy that fails
                // here is in the way rather than missing.
                replace = true;
                notes.Add(Strings.Fixes.Checkpoint.InStore.Wrong(file, later[0].Keyform.VersionText));
            }

            var bases = BaseCopies(context, keyform, file);
            if (bases.Count == 0)
            {
                notes.Add(Strings.Fixes.Checkpoint.NoOlderCopy(file));
                continue;
            }

            byte[]? result = null;
            byte[]? fRaw = null;
            byte[]? rRaw = null;
            var unproven = new List<byte[]>();
            foreach (var folder in checkpointDirs)
            {
                foreach (var kind in new[] { "f", "n" })
                {
                    if (result is not null)
                    {
                        break;
                    }

                    var path = Path.Combine(folder.Path, kind, file);
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    var raw = engine.Unwrap(StoreFiles.TryReadAllBytes(path));
                    var body = raw is null ? null : DeltaEngine.DeltaBody(raw);
                    if (raw is null || body is null)
                    {
                        notes.Add(Strings.Fixes.Checkpoint.UnknownDelta(file, kind, folder.Path));
                        continue;
                    }

                    // n\ deltas start from nothing, f\ deltas from the baseline file. Every
                    // older copy is tried, lowest first, because the baseline is the oldest.
                    var starts = kind == "n" ? new List<byte[]> { Array.Empty<byte>() } : bases.Select(b => b.Bytes).ToList();
                    foreach (var start in starts)
                    {
                        var applied = engine.ApplyChecked(start, body);
                        if (applied is null)
                        {
                            continue;
                        }

                        if (!applied.Hashed)
                        {
                            unproven.Add(applied.Bytes);
                            continue;
                        }

                        result = applied.Bytes;
                        if (kind == "f")
                        {
                            fRaw = raw;
                        }

                        notes.Add(Strings.Fixes.Checkpoint.Built(file, kind, applied.Engine));
                        break;
                    }

                    if (result is null)
                    {
                        notes.Add(Strings.Fixes.Checkpoint.NoHash(file, kind, folder.Path));
                    }
                }

                var full = Path.Combine(folder.Path, file);
                if (result is null && File.Exists(full) && StoreFiles.TryReadAllBytes(full) is { } fullBytes)
                {
                    unproven.Add(fullBytes);
                }

                var reverse = Path.Combine(folder.Path, "r", file);
                if (rRaw is null && File.Exists(reverse))
                {
                    rRaw = engine.Unwrap(StoreFiles.TryReadAllBytes(reverse));
                }
            }

            if (checkpointDirs.Count == 0)
            {
                notes.Add(Strings.Fixes.Checkpoint.NoSourceFolder(file, keyform.VersionText));
                if (later.Count > 0)
                {
                    // Only a newer delta's hash can prove an older copy unchanged here.
                    unproven.AddRange(bases.Select(b => b.Bytes));
                }
            }
            else if (result is null && unproven.Count == 0)
            {
                // The checkpoint only carries deltas for files it changed. With none for this
                // file, its checkpoint copy is an older one, but that stays a guess until a
                // newer delta confirms it below.
                notes.Add(Strings.Fixes.Checkpoint.NoCheckpointDelta(file));
                unproven.AddRange(bases.Select(b => b.Bytes));
            }

            // The current update's delta must turn the copy into its new version, or writing
            // it wouldn't help CBS. Unproven candidates only count when this check passes.
            var candidates = new List<byte[]>();
            if (result is not null)
            {
                candidates.Add(result);
            }

            candidates.AddRange(unproven);
            SourceComponent? confirmed = null;
            foreach (var candidate in candidates)
            {
                confirmed = FindConfirming(engine, candidate, later, file);
                if (confirmed is not null)
                {
                    result = candidate;
                    break;
                }
            }

            if (confirmed is not null)
            {
                notes.Add(Strings.Fixes.Checkpoint.CrossChecked(file, confirmed.Keyform.VersionText));
            }
            else if (later.Count > 0 && candidates.Count > 0)
            {
                notes.Add(Strings.Fixes.Checkpoint.CrossCheckFailed(file, later[0].Keyform.VersionText));
                continue;
            }
            else if (later.Count == 0 && result is not null)
            {
                notes.Add(Strings.Fixes.Checkpoint.NoCrossCheck(file));
            }

            if (result is null)
            {
                notes.Add(Strings.Fixes.Checkpoint.NotProven(file, keyform.VersionText));
                continue;
            }

            byte[]? rStore = null;
            if (layout.KeepR && rRaw is not null)
            {
                // The package's own r\ delta is kept only if it really leads back to the baseline.
                var rBody = DeltaEngine.DeltaBody(rRaw);
                var back = rBody is null ? null : engine.ApplyChecked(result, rBody);
                var backHash = back is null ? null : DeltaEngine.Sha256(back.Bytes);
                if (backHash is not null && bases.Any(b => DeltaEngine.Sha256(b.Bytes) == backHash))
                {
                    rStore = DeltaEngine.StoreForm(rRaw);
                }
                else
                {
                    notes.Add(Strings.Fixes.Checkpoint.NoBaseCopy(file));
                }
            }

            var fStore = layout.KeepF && fRaw is not null ? DeltaEngine.StoreForm(fRaw) : null;

            var stageDir = Path.Combine(stageRoot, items.Count.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(stageDir);
            File.WriteAllBytes(Path.Combine(stageDir, file), result);
            if (rStore is not null)
            {
                Directory.CreateDirectory(Path.Combine(stageDir, "r"));
                File.WriteAllBytes(Path.Combine(stageDir, "r", file), rStore);
            }

            if (fStore is not null)
            {
                Directory.CreateDirectory(Path.Combine(stageDir, "f"));
                File.WriteAllBytes(Path.Combine(stageDir, "f", file), fStore);
            }

            var sha = DeltaEngine.Sha256(result);
            items.Add(new Item(keyform.Name, targetDir, file, stageDir, replace, rStore is not null, fStore is not null, bases[0].Folder, sha));
        }

        if (items.Count == 0)
        {
            ManifestRestorer.TryDelete(stageRoot);
            return Nothing(Strings.Fixes.Checkpoint.NoneRebuilt, notes);
        }

        var steps = new List<string> { Strings.Fixes.Checkpoint.Steps.Idle };
        foreach (var item in items)
        {
            var extras = (item.HasR ? " + r\\" : "") + (item.HasF ? " + f\\" : "");
            steps.Add(Strings.Fixes.Checkpoint.Steps.Write(item.Replace, $"{item.Keyform}\\{item.File}", extras, item.Sha256[..16]));
        }

        steps.Add(Strings.Fixes.Checkpoint.Steps.Backup);
        steps.Add(Strings.Fixes.Checkpoint.Steps.Permissions);

        notes.Insert(0, Strings.Fixes.Checkpoint.CanRebuild(items.Count, targets.Count));
        notes.Add(Strings.Fixes.Checkpoint.Retry);
        return Plan(
            Strings.Fixes.Checkpoint.Summary(items.Count),
            steps,
            notes,
            new State(items, stageRoot));
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var state = StateOf<State>(plan);
        context.Activity.EnsureIdle();
        Privileges.EnableStoreAccess();
        var entry = context.Journal.Begin(Id, Title);
        var problems = new List<string>();
        var done = 0;

        // Not cancelled once started: each item is written and journaled as a whole.
        foreach (var item in state.Items)
        {
            progress.Report(Strings.Fixes.Checkpoint.Progress.Writing(item.File));
            try
            {
                if (await WriteAsync(context, item, entry, problems).ConfigureAwait(false))
                {
                    done++;
                    context.Log.Success("Wrote {Keyform}\\{File}", item.Keyform, item.File);
                }
            }
            catch (Exception ex)
            {
                problems.Add(Strings.Fixes.FileFailed(item.File, ex.Message));
            }

            context.Journal.Save(entry);
        }

        ManifestRestorer.TryDelete(state.StageRoot);
        if (problems.Count > 0)
        {
            return Partly(Strings.Fixes.Checkpoint.Partly(done, state.Items.Count), entry, problems);
        }

        return Succeeded(Strings.Fixes.Checkpoint.Done(done), entry);
    }

    private static async Task<bool> WriteAsync(RepairContext context, Item item, JournalEntry entry, List<string> problems)
    {
        var relative = new List<string> { item.File };
        if (item.HasR)
        {
            relative.Add(Path.Combine("r", item.File));
        }

        if (item.HasF)
        {
            relative.Add(Path.Combine("f", item.File));
        }

        var newDirs = new List<string>();
        if (!Directory.Exists(item.TargetDir))
        {
            newDirs.Add(item.TargetDir);
        }

        foreach (var sub in relative.Select(r => Path.GetDirectoryName(r)).Where(d => !string.IsNullOrEmpty(d)).Distinct())
        {
            var dir = Path.Combine(item.TargetDir, sub!);
            if (!Directory.Exists(dir))
            {
                newDirs.Add(dir);
            }
        }

        // Keep the copies being replaced, so undo can put them back.
        var backups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in relative)
        {
            var existing = Path.Combine(item.TargetDir, rel);
            if (!File.Exists(existing))
            {
                continue;
            }

            var backupDir = Path.Combine(entry.BackupDirectory!, item.Keyform, Path.GetDirectoryName(rel) ?? "");
            Directory.CreateDirectory(backupDir);
            await StoreFiles.CopyIntoAsync(context.Processes, context.Paths, Path.GetDirectoryName(existing)!, backupDir, [Path.GetFileName(rel)], recurse: false, CancellationToken.None).ConfigureAwait(false);
            var backup = Path.Combine(backupDir, Path.GetFileName(rel));
            if (!File.Exists(backup))
            {
                throw new IOException(Strings.Fixes.Checkpoint.CouldNotKeep(rel));
            }

            backups[rel] = backup;
        }

        await StoreFiles.CopyIntoAsync(context.Processes, context.Paths, item.StageDir, item.TargetDir, null, recurse: true, CancellationToken.None).ConfigureAwait(false);

        foreach (var dir in newDirs.Where(d => Directory.Exists(d)))
        {
            entry.Actions.Add(new UndoAction { Kind = UndoKinds.DeleteStoreDirectory, Path = dir });
        }

        foreach (var rel in relative)
        {
            var target = Path.Combine(item.TargetDir, rel);
            if (backups.TryGetValue(rel, out var backup))
            {
                entry.Actions.Add(new UndoAction { Kind = UndoKinds.RestoreStoreFile, Path = target, BackupPath = backup });
            }
            else if (File.Exists(target))
            {
                entry.Actions.Add(new UndoAction { Kind = UndoKinds.DeleteStoreFile, Path = target });
            }
        }

        context.Journal.Save(entry);

        var written = StoreFiles.TryReadAllBytes(Path.Combine(item.TargetDir, item.File));
        if (written is null || DeltaEngine.Sha256(written) != item.Sha256)
        {
            problems.Add(Strings.Fixes.Checkpoint.Mismatch(item.File));
            return false;
        }

        // Folders first, shallowest first, so a folder's inherited entries can't overwrite
        // what the files get afterwards.
        var aclFailures = 0;
        foreach (var dir in newDirs.OrderBy(d => d.Length))
        {
            var sub = Path.GetRelativePath(item.TargetDir, dir);
            var template = sub == "." || !Directory.Exists(Path.Combine(item.Template, sub)) ? item.Template : Path.Combine(item.Template, sub);
            aclFailures += TryCopySecurity(template, dir) ? 0 : 1;
        }

        foreach (var rel in relative)
        {
            var target = Path.Combine(item.TargetDir, rel);
            if (File.Exists(target))
            {
                aclFailures += TryCopySecurity(FileTemplate(item, rel), target) ? 0 : 1;
            }
        }

        if (aclFailures > 0)
        {
            problems.Add(Strings.Fixes.Checkpoint.PermissionsFailed(item.File, aclFailures, item.Template));
        }

        return true;
    }

    private static string FileTemplate(Item item, string relative)
    {
        var same = Path.Combine(item.Template, relative);
        if (File.Exists(same))
        {
            return same;
        }

        var main = Path.Combine(item.Template, item.File);
        if (File.Exists(main))
        {
            return main;
        }

        return Directory.EnumerateFiles(item.Template).FirstOrDefault() ?? item.Template;
    }

    private static bool TryCopySecurity(string template, string target)
    {
        try
        {
            StoreSecurity.CopyFrom(template, target);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Older copies of the file in WinSxS, lowest version first.</summary>
    private static List<BaseCopy> BaseCopies(RepairContext context, Keyform keyform, string file)
    {
        var copies = new List<BaseCopy>();
        IEnumerable<string> folders;
        try
        {
            folders = ComponentNames.FoldersStartingWith(context.Paths.WinSxS, keyform.Prefix).ToList();
        }
        catch (Exception)
        {
            return copies;
        }

        foreach (var folder in folders)
        {
            var other = Keyform.TryParse(Path.GetFileName(folder));
            if (other is null
                || !other.Prefix.Equals(keyform.Prefix, StringComparison.OrdinalIgnoreCase)
                || !other.Culture.Equals(keyform.Culture, StringComparison.OrdinalIgnoreCase)
                || other.Version >= keyform.Version)
            {
                continue;
            }

            var path = Path.Combine(folder, file);
            if (File.Exists(path) && StoreFiles.TryReadAllBytes(path) is { } bytes)
            {
                copies.Add(new BaseCopy(folder, bytes, other.Version));
            }
        }

        return copies.OrderBy(c => c.Version).ToList();
    }

    /// <summary>The newer update folder whose f\ delta turns these bytes into its hashed target, or null.</summary>
    private static SourceComponent? FindConfirming(DeltaEngine engine, byte[] bytes, IReadOnlyList<SourceComponent> later, string file)
    {
        foreach (var component in later)
        {
            var raw = engine.Unwrap(StoreFiles.TryReadAllBytes(Path.Combine(component.Path, "f", file)));
            var body = raw is null ? null : DeltaEngine.DeltaBody(raw);
            if (body is null)
            {
                continue;
            }

            if (engine.ApplyChecked(bytes, body) is { Hashed: true })
            {
                return component;
            }
        }

        return null;
    }

    /// <summary>Whether this PC's own folders at that version keep r\ and f\ next to the file.</summary>
    private static (bool KeepR, bool KeepF) SampleLayout(RepairContext context, string version)
    {
        string[] folders;
        try
        {
            folders = Directory.EnumerateDirectories(context.Paths.WinSxS, $"*_{version}_*").ToArray();
        }
        catch (Exception)
        {
            return (false, false);
        }

        Random.Shared.Shuffle(folders);
        var sample = folders.Take(LayoutSample).ToList();
        if (sample.Count == 0)
        {
            return (false, false);
        }

        var withR = sample.Count(f => Directory.Exists(Path.Combine(f, "r")));
        var withF = sample.Count(f => Directory.Exists(Path.Combine(f, "f")));
        return (withR * 2 > sample.Count, withF * 2 > sample.Count);
    }
}
