namespace NyxRepair.Core.Infrastructure;

public sealed class RepairPaths
{
    public RepairPaths(string? root = null)
    {
        Root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NyxRepair");
    }

    public string Root { get; }

    public string Logs => Path.Combine(Root, "logs");

    public string Backups => Path.Combine(Root, "backups");

    public string Work => Path.Combine(Root, "work");

    public string Packages => Path.Combine(Root, "packages");

    public string SettingsFile => Path.Combine(Root, "settings.json");

    public string JournalFile => Path.Combine(Root, "journal.json");

    public string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public string System32 => Environment.SystemDirectory;

    public string WinSxS => Path.Combine(Windows, "WinSxS");

    public string Manifests => Path.Combine(WinSxS, "Manifests");

    public string CbsLogDirectory => Path.Combine(Windows, "Logs", "CBS");

    public string DismLog => Path.Combine(Windows, "Logs", "DISM", "dism.log");

    public string UpdateDownloads => Path.Combine(Windows, "SoftwareDistribution", "Download");

    public string Desktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    public string SystemTool(string exe) => Path.Combine(System32, exe);

    public string PowerShell => Path.Combine(System32, "WindowsPowerShell", "v1.0", "powershell.exe");

    public void EnsureCreated()
    {
        foreach (var dir in new[] { Root, Logs, Backups, Work, Packages })
        {
            Directory.CreateDirectory(dir);
        }
    }

    /// <summary>A fresh folder under the work directory, so parallel or repeated runs never share files.</summary>
    public string NewWorkDirectory(string prefix)
    {
        var dir = Path.Combine(Work, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
