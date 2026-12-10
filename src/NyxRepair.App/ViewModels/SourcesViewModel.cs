using System.Runtime.InteropServices;
using NyxRepair.Core.Sources;

namespace NyxRepair.App.ViewModels;

public sealed partial class UupFileItem(UupFile file) : ObservableObject
{
    [ObservableProperty]
    private bool _isSelected = true;

    public UupFile File { get; } = file;

    public string Name => File.Name;

    public string SizeText => $"{File.Size / 1024d / 1024:N0} MB";
}

public sealed partial class SourcesViewModel : PageViewModel
{
    private readonly RepairContext _context;
    private readonly StorageService _storage;
    private readonly IDialogService _dialogs;
    private readonly UupDumpClient _uup;
    private bool _loading;

    [ObservableProperty]
    private string? _selectedSource;

    [ObservableProperty]
    private bool _useUpdateDownloadCache;

    [ObservableProperty]
    private bool _useDownloadedPackages;

    [ObservableProperty]
    private string _searchText = "";

    [ObservableProperty]
    private UupBuild? _selectedBuild;

    [ObservableProperty]
    private string _language = "en-us";

    [ObservableProperty]
    private string _edition = "professional";

    [ObservableProperty]
    private string _uupStatus = "Search for the build this PC runs, pick the newest cumulative update for it, and list its packages.";

    public SourcesViewModel(RepairContext context, ActivityService activity, StorageService storage, IDialogService dialogs)
    {
        _context = context;
        _storage = storage;
        _dialogs = dialogs;
        _uup = new UupDumpClient(context.Log);
        Activity = activity;

        _loading = true;
        var settings = context.Settings.Current;
        foreach (var path in settings.SourcePaths)
        {
            SourcePaths.Add(path);
        }

        UseUpdateDownloadCache = settings.UseUpdateDownloadCache;
        UseDownloadedPackages = settings.UseDownloadedPackages;
        Language = settings.UupLanguage;
        Edition = settings.UupEdition;
        using (var nt = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
        {
            SearchText = nt?.GetValue("CurrentBuild") as string ?? "";
        }

        _loading = false;
        RefreshDownloaded();
    }

    public override string Title => "Sources";

    public override string Glyph => "\uE8B7";

    public ActivityService Activity { get; }

    public string DataFolder => _context.Paths.Packages;

    public ObservableCollection<string> SourcePaths { get; } = [];

    public ObservableCollection<string> DownloadedPackages { get; } = [];

    public ObservableCollection<UupBuild> Builds { get; } = [];

    public ObservableCollection<UupFileItem> Packages { get; } = [];

    public override void OnShown() => RefreshDownloaded();

    partial void OnUseUpdateDownloadCacheChanged(bool value)
    {
        if (!_loading)
        {
            _context.Settings.Update(s => s.UseUpdateDownloadCache = value);
        }
    }

    partial void OnUseDownloadedPackagesChanged(bool value)
    {
        if (!_loading)
        {
            _context.Settings.Update(s => s.UseDownloadedPackages = value);
        }
    }

    [RelayCommand]
    private async Task AddFolderAsync()
    {
        var folder = await _storage.PickFolderAsync("Add a folder with update files or extracted packages");
        if (folder is not null)
        {
            AddSource(folder);
        }
    }

    [RelayCommand]
    private async Task AddFileAsync()
    {
        var files = await _storage.PickFilesAsync("Add update packages or images", "Packages and images", ["*.msu", "*.cab", "*.wim", "*.zip"]);
        foreach (var file in files)
        {
            AddSource(file);
        }
    }

    [RelayCommand]
    private void RemoveSource()
    {
        if (SelectedSource is { } selected)
        {
            SourcePaths.Remove(selected);
            SaveSources();
        }
    }

    [RelayCommand]
    private void OpenDataFolder() => StorageService.OpenFolder(_context.Paths.Packages);

    [RelayCommand]
    private async Task ClearExpandedAsync()
    {
        if (!await _dialogs.ConfirmAsync("Clear expanded packages", "Expanded packages are kept so repairs don't have to unpack gigabytes each time. Delete them now? The downloaded files stay.", null, "Delete", "Cancel"))
        {
            return;
        }

        using var operation = Activity.TryBegin("Deleting expanded packages", cancellable: false);
        if (operation is null)
        {
            return;
        }

        try
        {
            await Task.Run(() => _context.Sources.ClearExpandedPackages());
            operation.EndText = "Expanded packages deleted";
        }
        catch (Exception ex)
        {
            operation.EndText = "Couldn't delete everything";
            await _dialogs.ShowAsync("Couldn't delete everything", ex.Message);
        }
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        using var operation = Activity.TryBegin("Searching UUP dump");
        if (operation is null)
        {
            return;
        }

        try
        {
            var builds = await _uup.SearchAsync(SearchText.Trim(), operation.Token);

            // This PC can only use packages for its own architecture.
            var arch = RuntimeInformation.OSArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "x86",
                _ => "amd64",
            };
            var matching = builds.Where(b => b.Arch.Equals(arch, StringComparison.OrdinalIgnoreCase)).ToList();
            Builds.Clear();
            foreach (var build in matching.Count > 0 ? matching : builds.ToList())
            {
                Builds.Add(build);
            }

            UupStatus = Builds.Count == 0 ? "Nothing found. Try the build number alone, like 26100." : $"{Builds.Count} builds. Pick one and list its packages.";
            operation.EndText = "Search finished";
        }
        catch (OperationCanceledException)
        {
            operation.EndText = "Cancelled";
        }
        catch (Exception ex)
        {
            operation.EndText = "Search failed";
            UupStatus = $"Search failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ListPackagesAsync()
    {
        if (SelectedBuild is not { } build)
        {
            await _dialogs.ShowAsync("No build selected", "Pick a build from the list first.");
            return;
        }

        using var operation = Activity.TryBegin("Listing packages");
        if (operation is null)
        {
            return;
        }

        try
        {
            _context.Settings.Update(s =>
            {
                s.UupId = build.Id;
                s.UupLanguage = Language;
                s.UupEdition = Edition;
            });
            var files = await _uup.GetFilesAsync(build.Id, Language, Edition, operation.Token);
            Packages.Clear();
            foreach (var file in files.UpdatePackages)
            {
                Packages.Add(new UupFileItem(file));
            }

            UupStatus = Packages.Count == 0
                ? "This build lists no update packages (.msu). Pick a cumulative update rather than a full build."
                : $"{files.UpdateName}: {Packages.Count} package(s). The smaller one is usually the checkpoint; both are useful.";
            operation.EndText = "Packages listed";
        }
        catch (OperationCanceledException)
        {
            operation.EndText = "Cancelled";
        }
        catch (Exception ex)
        {
            operation.EndText = "Listing failed";
            UupStatus = $"Listing failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        var selected = Packages.Where(p => p.IsSelected).ToList();
        if (selected.Count == 0)
        {
            await _dialogs.ShowAsync("Nothing selected", "Tick the packages to download first.");
            return;
        }

        using var operation = Activity.TryBegin("Downloading");
        if (operation is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_context.Paths.Packages);
            foreach (var item in selected)
            {
                var progress = new Progress<DownloadProgress>(p =>
                    operation.Report($"{p.File}: {p.Received / 1024d / 1024:N0} of {p.Total / 1024d / 1024:N0} MB"));
                await _uup.DownloadAsync(item.File, Path.Combine(_context.Paths.Packages, item.Name), progress, operation.Token);
            }

            RefreshDownloaded();
            operation.EndText = "Downloads finished and verified";
        }
        catch (OperationCanceledException)
        {
            operation.EndText = "Download paused. Downloading again continues where it stopped.";
        }
        catch (Exception ex)
        {
            operation.EndText = "Download failed";
            await _dialogs.ShowAsync("Download failed", ex.Message);
        }

        RefreshDownloaded();
    }

    private void AddSource(string path)
    {
        if (!SourcePaths.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            SourcePaths.Add(path);
            SaveSources();
        }
    }

    private void SaveSources() => _context.Settings.Update(s => s.SourcePaths = SourcePaths.ToList());

    private void RefreshDownloaded()
    {
        DownloadedPackages.Clear();
        foreach (var package in _context.Sources.DownloadedPackages())
        {
            DownloadedPackages.Add($"{Path.GetFileName(package)}  ({new FileInfo(package).Length / 1024d / 1024:N0} MB)");
        }
    }
}
