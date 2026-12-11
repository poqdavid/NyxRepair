using System.Text.Json;
using Serilog;

namespace NyxRepair.Core.Infrastructure;

public sealed class RepairSettings
{
    /// <summary>
    /// The language NyxRepair shows its text in, like "sv" or "pt-BR". Empty follows Windows'
    /// display language. Logs stay in English whatever this says.
    /// </summary>
    public string? Language { get; set; }

    /// <summary>Folders, .zip, .msu, .cab or .wim files to look in for manifests and component files.</summary>
    public List<string> SourcePaths { get; set; } = [];

    /// <summary>Look in what Windows Update already downloaded (and mount the WIMs there).</summary>
    public bool UseUpdateDownloadCache { get; set; } = true;

    /// <summary>Look in packages downloaded from UUP dump into the data folder.</summary>
    public bool UseDownloadedPackages { get; set; } = true;

    public string? UupId { get; set; }

    public string UupLanguage { get; set; } = "en-us";

    public string UupEdition { get; set; } = "professional";

    /// <summary>How many CbsPersist logs to read next to CBS.log. A failed install often rolls CBS.log over.</summary>
    public int PersistedLogsToRead { get; set; } = 3;
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly RepairPaths _paths;
    private readonly ILogger _log;

    public SettingsStore(RepairPaths paths, ILogger log)
    {
        _paths = paths;
        _log = log.ForContext<SettingsStore>();
        Current = Load();
    }

    public RepairSettings Current { get; private set; }

    /// <summary>
    /// The language saved in settings.json, read without a context, for the command line's
    /// help text. Looks where <see cref="RepairHost.CreateContext"/> would keep the data.
    /// </summary>
    public static string? SavedLanguage()
    {
        foreach (var root in new[] { null, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NyxRepair") })
        {
            try
            {
                var file = new RepairPaths(root).SettingsFile;
                if (File.Exists(file))
                {
                    return JsonSerializer.Deserialize<RepairSettings>(File.ReadAllText(file))?.Language;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Help in Windows' language is fine when the settings can't be read.
            }
        }

        return null;
    }

    public event Action? Changed;

    public void Update(Action<RepairSettings> change)
    {
        lock (_gate)
        {
            change(Current);
            Save();
        }

        Changed?.Invoke();
    }

    private RepairSettings Load()
    {
        try
        {
            if (File.Exists(_paths.SettingsFile))
            {
                return JsonSerializer.Deserialize<RepairSettings>(File.ReadAllText(_paths.SettingsFile)) ?? new RepairSettings();
            }
        }
        catch (Exception ex)
        {
            // A damaged settings file shouldn't stop the tool; starting from defaults is safe.
            _log.Warning(ex, "Could not read {SettingsFile}, using the defaults", _paths.SettingsFile);
        }

        return new RepairSettings();
    }

    private void Save()
    {
        try
        {
            // Written next to the old file and swapped in, so a crash or a full disk mid-write
            // leaves the previous settings rather than half a file.
            var temporary = _paths.SettingsFile + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(Current, JsonOptions));
            File.Move(temporary, _paths.SettingsFile, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not save {SettingsFile}", _paths.SettingsFile);
        }
    }
}
