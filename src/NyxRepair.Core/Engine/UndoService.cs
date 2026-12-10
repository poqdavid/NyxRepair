namespace NyxRepair.Core.Engine;

/// <summary>Puts back what a journal entry recorded. Every action is safe to run twice, so a partial undo can be retried.</summary>
public static class UndoService
{
    public static async Task<FixResult> UndoAsync(RepairContext context, JournalEntry entry, IProgress<string> progress, CancellationToken cancellationToken)
    {
        if (!entry.CanUndo)
        {
            return FixResult.Failed("This change has no undo, or it was undone already.");
        }

        context.Activity.EnsureIdle();
        Privileges.EnableStoreAccess();
        var problems = new List<string>();

        // Writes under HKLM\COMPONENTS need the hive to ourselves, the same as the fix had.
        var needsHive = entry.Actions.Any(a => IsComponentsPath(a.Path) && a.Kind is UndoKinds.DeleteRegistryValue or UndoKinds.RestoreRegistryValue);
        ComponentsHive? hive = null;
        try
        {
            if (needsHive)
            {
                progress.Report("Getting sole access to the component store");
                hive = await ComponentsHive.OpenWriteAsync(context.Activity, context.Log, cancellationToken).ConfigureAwait(false);
            }

            // Newest first, the way they were done. Folders go last, deepest first, so the
            // files in them are gone before they are tried.
            var ordered = entry.Actions.AsEnumerable().Reverse()
                .Where(a => a.Kind != UndoKinds.DeleteStoreDirectory)
                .Concat(entry.Actions.Where(a => a.Kind == UndoKinds.DeleteStoreDirectory).OrderByDescending(a => a.Path.Length))
                .ToList();

            foreach (var action in ordered)
            {
                progress.Report($"Undoing: {Describe(action)}");
                try
                {
                    await UndoOneAsync(context, action, entry).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    problems.Add($"{Describe(action)}: {ex.Message}");
                }
            }
        }
        finally
        {
            hive?.Dispose();
        }

        if (problems.Count == 0)
        {
            entry.UndoneAt = DateTimeOffset.Now;
            context.Log.Success("Undid {ChangeTitle}", entry.Title);
        }
        else
        {
            entry.Notes.Add($"Undo on {DateTimeOffset.Now:yyyy-MM-dd HH:mm} left {problems.Count} problem(s); it can be run again.");
            context.Log.Warning("Undo of {ChangeTitle} left {Problems} problem(s)", entry.Title, problems.Count);
        }

        context.Journal.Save(entry);
        return problems.Count == 0
            ? new FixResult { Success = true, Message = $"Undid {entry.Title}.", JournalEntryId = entry.Id }
            : new FixResult { Success = false, Message = "Undo was only partly done. It can be run again.", Details = problems, JournalEntryId = entry.Id };
    }

    private static async Task UndoOneAsync(RepairContext context, UndoAction action, JournalEntry entry)
    {
        switch (action.Kind)
        {
            case UndoKinds.DeleteRegistryValue:
                BackupRegistry.DeleteValue(action.Path, Required(action.Name));
                break;

            case UndoKinds.RestoreRegistryValue:
                if (action.DataBase64 is null)
                {
                    BackupRegistry.DeleteValue(action.Path, Required(action.Name));
                }
                else
                {
                    var kind = Enum.TryParse<RegistryValueKind>(action.ValueKind, out var parsed) ? parsed : RegistryValueKind.Binary;
                    BackupRegistry.SetValue(action.Path, Required(action.Name), kind, Convert.FromBase64String(action.DataBase64));
                }

                break;

            case UndoKinds.DeleteStoreFile:
                StoreFiles.Delete(action.Path);
                break;

            case UndoKinds.DeleteStoreDirectory:
                if (!StoreFiles.DeleteDirectoryIfEmpty(action.Path))
                {
                    entry.Notes.Add($"Kept {action.Path}: it holds other files now.");
                }

                break;

            case UndoKinds.RestoreStoreFile:
                if (action.BackupPath is null || !File.Exists(action.BackupPath))
                {
                    throw new FileNotFoundException("The copy kept before the change is gone.", action.BackupPath);
                }

                // The kept copy has the same name as the file it goes back over.
                await StoreFiles.CopyIntoAsync(
                    context.Processes,
                    context.Paths,
                    Path.GetDirectoryName(action.BackupPath)!,
                    Path.GetDirectoryName(action.Path)!,
                    [Path.GetFileName(action.Path)],
                    recurse: false,
                    CancellationToken.None).ConfigureAwait(false);
                break;

            case UndoKinds.SetServiceStart:
            {
                var name = action.Name ?? action.Path;
                var result = await context.Processes.RunAsync(
                    context.Paths.SystemTool("sc.exe"),
                    ["config", name, "start=", ServiceStartFix.ScMode(action.Number ?? 4)],
                    null,
                    CancellationToken.None).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    throw new InvalidOperationException(result.Tail(1));
                }

                break;
            }

            default:
                throw new NotSupportedException($"Unknown undo action {action.Kind}.");
        }
    }

    private static bool IsComponentsPath(string path) =>
        path.StartsWith(ComponentsHive.MountName + "\\", StringComparison.OrdinalIgnoreCase);

    private static string Required(string? name) =>
        name ?? throw new InvalidOperationException("The journal entry has no value name.");

    private static string Describe(UndoAction action) => action.Kind switch
    {
        UndoKinds.DeleteRegistryValue => $"remove {action.Path}\\{action.Name}",
        UndoKinds.RestoreRegistryValue => $"put back {action.Path}\\{action.Name}",
        UndoKinds.DeleteStoreFile => $"remove {action.Path}",
        UndoKinds.DeleteStoreDirectory => $"remove folder {action.Path}",
        UndoKinds.RestoreStoreFile => $"put back {action.Path}",
        UndoKinds.SetServiceStart => $"set {action.Name} back to {ServiceDefault.StartName(action.Number ?? 4)}",
        _ => action.Kind,
    };
}
