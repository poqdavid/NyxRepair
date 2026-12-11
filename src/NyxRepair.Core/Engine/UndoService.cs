namespace NyxRepair.Core.Engine;

/// <summary>Puts back what a journal entry recorded. Every action is safe to run twice, so a partial undo can be retried.</summary>
public static class UndoService
{
    public static async Task<FixResult> UndoAsync(RepairContext context, JournalEntry entry, IProgress<string> progress, CancellationToken cancellationToken)
    {
        if (!entry.CanUndo)
        {
            return FixResult.Failed(Strings.Undo.NoUndo);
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
                progress.Report(Strings.Undo.Progress.SoleAccess);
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
                progress.Report(Strings.Undo.Progress.Undoing(Describe(action)));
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
            entry.Notes.Add(Strings.Undo.PartlyNote(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture), problems.Count));
            context.Log.Warning("Undo of {ChangeTitle} left {Problems} problem(s)", entry.Title, problems.Count);
        }

        context.Journal.Save(entry);
        return problems.Count == 0
            ? new FixResult { Success = true, Message = Strings.Undo.Done(entry.Title), JournalEntryId = entry.Id }
            : new FixResult { Success = false, Message = Strings.Undo.Partly, Details = problems, JournalEntryId = entry.Id };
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
                    entry.Notes.Add(Strings.Undo.KeptFolder(action.Path));
                }

                break;

            case UndoKinds.RestoreStoreFile:
                if (action.BackupPath is null || !File.Exists(action.BackupPath))
                {
                    throw new FileNotFoundException(Strings.Undo.BackupGone, action.BackupPath);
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
        name ?? throw new InvalidOperationException(Strings.Undo.NoValueName);

    private static string Describe(UndoAction action) => action.Kind switch
    {
        UndoKinds.DeleteRegistryValue => Strings.Undo.Action.RemoveValue($"{action.Path}\\{action.Name}"),
        UndoKinds.RestoreRegistryValue => Strings.Undo.Action.RestoreValue($"{action.Path}\\{action.Name}"),
        UndoKinds.DeleteStoreFile => Strings.Undo.Action.RemoveFile(action.Path),
        UndoKinds.DeleteStoreDirectory => Strings.Undo.Action.RemoveFolder(action.Path),
        UndoKinds.RestoreStoreFile => Strings.Undo.Action.RestoreFile(action.Path),
        UndoKinds.SetServiceStart => Strings.Undo.Action.SetServiceStart(action.Name, ServiceDefault.StartText(action.Number ?? 4)),
        _ => action.Kind,
    };
}
