using System.Text.Json;
using Serilog;

namespace NyxRepair.Core.Infrastructure;

/// <summary>What a fix changed, recorded so it can be put back.</summary>
public sealed class JournalEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string FixId { get; set; } = "";

    public string Title { get; set; } = "";

    public DateTimeOffset AppliedAt { get; set; } = DateTimeOffset.Now;

    public DateTimeOffset? UndoneAt { get; set; }

    public string? BackupDirectory { get; set; }

    public List<UndoAction> Actions { get; set; } = [];

    public List<string> Notes { get; set; } = [];

    public bool CanUndo => UndoneAt is null && Actions.Count > 0;
}

public static class UndoKinds
{
    /// <summary>Delete a registry value that the fix created. Path is relative to HKLM.</summary>
    public const string DeleteRegistryValue = "DeleteRegistryValue";

    /// <summary>Put a registry value back the way it was. Data null means it didn't exist.</summary>
    public const string RestoreRegistryValue = "RestoreRegistryValue";

    public const string DeleteStoreFile = "DeleteStoreFile";

    public const string DeleteStoreDirectory = "DeleteStoreDirectory";

    /// <summary>Copy BackupPath back over Path.</summary>
    public const string RestoreStoreFile = "RestoreStoreFile";

    public const string SetServiceStart = "SetServiceStart";
}

public sealed class UndoAction
{
    public string Kind { get; set; } = "";

    public string Path { get; set; } = "";

    public string? Name { get; set; }

    public string? ValueKind { get; set; }

    public string? DataBase64 { get; set; }

    public string? BackupPath { get; set; }

    public int? Number { get; set; }
}

public sealed class UndoJournal
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly RepairPaths _paths;
    private readonly ILogger _log;

    public UndoJournal(RepairPaths paths, ILogger log)
    {
        _paths = paths;
        _log = log.ForContext<UndoJournal>();
    }

    public event Action? Changed;

    public IReadOnlyList<JournalEntry> Load()
    {
        lock (_gate)
        {
            return LoadUnlocked();
        }
    }

    public JournalEntry Begin(string fixId, string title)
    {
        var entry = new JournalEntry { FixId = fixId, Title = title };
        entry.BackupDirectory = Path.Combine(_paths.Backups, $"{DateTime.Now:yyyyMMdd-HHmmss}-{entry.Id.ToString("N")[..8]}");
        Directory.CreateDirectory(entry.BackupDirectory);
        return entry;
    }

    /// <summary>Saves the entry. Fixes call this after every step, so a crash halfway still leaves an undo trail.</summary>
    public void Save(JournalEntry entry)
    {
        lock (_gate)
        {
            var all = LoadUnlocked().ToList();
            var index = all.FindIndex(e => e.Id == entry.Id);
            if (index >= 0)
            {
                all[index] = entry;
            }
            else
            {
                all.Add(entry);
            }

            try
            {
                File.WriteAllText(_paths.JournalFile, JsonSerializer.Serialize(all, JsonOptions));
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Could not save the undo journal {JournalFile}", _paths.JournalFile);
            }
        }

        Changed?.Invoke();
    }

    private List<JournalEntry> LoadUnlocked()
    {
        try
        {
            if (File.Exists(_paths.JournalFile))
            {
                return JsonSerializer.Deserialize<List<JournalEntry>>(File.ReadAllText(_paths.JournalFile)) ?? new List<JournalEntry>();
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Could not read the undo journal {JournalFile}", _paths.JournalFile);
        }

        return [];
    }
}
