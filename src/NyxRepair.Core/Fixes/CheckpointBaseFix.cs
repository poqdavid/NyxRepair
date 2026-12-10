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

    public override string Title => "Rebuild missing checkpoint files";

    public override string Description => "Rebuilds the checkpoint copies CBS needs from an older copy in WinSxS plus the checkpoint package's own delta. A file is only written when a delta's hash proves it, and it is cross-checked with the current update's delta when the sources have it.";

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
                notes.Add($"Skipped {wanted.CheckpointKeyform}\\{wanted.File}: not a component folder name.");
            }
        }

        if (targets.Count == 0)
        {
            return Nothing("There are no checkpoint files to rebuild.", notes);
        }

        var engine = DeltaEngine.Load(context.Paths, context.Log);
        if (!engine.IsAvailable)
        {
            return Nothing("Neither UpdateCompression.dll nor msdelta.dll could be loaded, so no delta can be applied.");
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
            notes.Add($"Searched {session.Roots.Count} source location(s), {index.ComponentFolderCount} component folders.");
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
            progress.Report($"Rebuilding {file} ({keyform.VersionText})");

            if (!layouts.TryGetValue(keyform.VersionText, out var layout))
            {
                layout = SampleLayout(context, keyform.VersionText);
                layouts[keyform.VersionText] = layout;
                notes.Add($"This PC's {keyform.VersionText} folders keep {(layout.KeepR ? "r\\" : "no r\\")} and {(layout.KeepF ? "f\\" : "no f\\")} next to the file; new folders do the same.");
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
                    notes.Add($"{file}: already in WinSxS, and the sources have no newer delta to check it with.");
                    continue;
                }

                var have = StoreFiles.TryReadAllBytes(targetFile);
                if (have is null)
                {
                    notes.Add($"{file}: already in WinSxS, but it couldn't be read to check it.");
                    continue;
                }

                var confirming = FindConfirming(engine, have, later, file);
                if (confirming is not null)
                {
                    notes.Add($"{file}: already in WinSxS, and the {confirming.Keyform.VersionText} delta applies on top of it. Nothing to do.");
                    continue;
                }

                // CBS starts from this copy and fails the same way, so a copy that fails
                // here is in the way rather than missing.
                replace = true;
                notes.Add($"{file}: the copy in WinSxS doesn't take the {later[0].Keyform.VersionText} delta, so it will be rebuilt and replaced.");
            }

            var bases = BaseCopies(context, keyform, file);
            if (bases.Count == 0)
            {
                notes.Add($"{file}: WinSxS has no older copy to start from.");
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
                        notes.Add($"{file}: {kind}\\ in {folder.Path} isn't a delta this tool reads.");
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

                        notes.Add($"{file}: built from the checkpoint's {kind}\\ delta, proven by its own hash ({applied.Engine}).");
                        break;
                    }

                    if (result is null)
                    {
                        notes.Add($"{file}: {kind}\\ in {folder.Path} doesn't apply with a hash.");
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
                notes.Add($"{file}: the sources have no {keyform.VersionText} folder for this component.");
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
                notes.Add($"{file}: the checkpoint carries no delta for it, so it may be unchanged since an older version.");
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
                notes.Add($"{file}: the {confirmed.Keyform.VersionText} delta applies on top, so this is the copy CBS starts from.");
            }
            else if (later.Count > 0 && candidates.Count > 0)
            {
                notes.Add($"{file}: the {later[0].Keyform.VersionText} delta doesn't apply on top of any rebuilt copy, so none of them is what CBS needs. Nothing will be written for it.");
                continue;
            }
            else if (later.Count == 0 && result is not null)
            {
                notes.Add($"{file}: no newer delta in the sources to cross-check with; the checkpoint delta's hash alone proves it.");
            }

            if (result is null)
            {
                notes.Add($"{file}: no proven {keyform.VersionText} copy could be built. Add the checkpoint package (and the current update) as sources.");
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
                    notes.Add($"{file}: the package's r\\ delta doesn't lead back to an older copy, so it is left out.");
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
            return Nothing("None of the files could be rebuilt and proven.", notes);
        }

        var steps = new List<string> { "Make sure Windows isn't servicing" };
        foreach (var item in items)
        {
            var extras = (item.HasR ? " + r\\" : "") + (item.HasF ? " + f\\" : "");
            steps.Add($"{(item.Replace ? "Replace" : "Write")} {item.Keyform}\\{item.File}{extras} (sha256 {item.Sha256[..16]}...)");
        }

        steps.Add("Keep any copy being replaced in the backup folder");
        steps.Add("Give new folders and files the owner and permissions of the older copy CBS made");

        notes.Insert(0, $"{items.Count} of {targets.Count} files can be rebuilt.");
        notes.Add("Retry the install that failed straight after, then run DISM ScanHealth. Once it succeeds, Windows uses these copies for later updates, so undo is only for when the install still fails.");
        return Plan(
            $"{Plural(items.Count, "checkpoint file")} rebuilt and proven, ready to write into WinSxS.",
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
            progress.Report($"Writing {item.File}");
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
                problems.Add($"{item.File}: {ex.Message}");
            }

            context.Journal.Save(entry);
        }

        ManifestRestorer.TryDelete(state.StageRoot);
        if (problems.Count > 0)
        {
            return Partly($"Wrote {done} of {state.Items.Count} files.", entry, problems);
        }

        return Succeeded($"Wrote {Plural(done, "checkpoint file")}. Retry the install that failed now.", entry);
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
                throw new IOException($"Couldn't keep a copy of {rel} before replacing it, so nothing was replaced.");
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
            problems.Add($"{item.File}: what is in WinSxS now doesn't match what was built.");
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
            problems.Add($"{item.File}: written, but the owner and permissions of {aclFailures} item(s) couldn't be copied from {item.Template}.");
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
