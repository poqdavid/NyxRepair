using System.IO.Compression;

namespace NyxRepair.Core.Sources;

public sealed class SourceOptions
{
    /// <summary>Mount WIMs (from packages and the update cache). Slow, but that is where the files are.</summary>
    public bool MountImages { get; init; } = true;
}

/// <summary>
/// The open set of places to look for manifests and component files. Disposing it unmounts
/// every image it mounted and removes temporary extractions.
/// </summary>
public sealed class SourceSession : IAsyncDisposable
{
    private readonly ImageMounter _mounter;
    private readonly List<string> _mounts = [];
    private readonly List<string> _temporary = [];
    private readonly List<string> _roots = [];
    private readonly List<string> _notes = [];

    internal SourceSession(ImageMounter mounter)
    {
        _mounter = mounter;
    }

    public IReadOnlyList<string> Roots => _roots;

    /// <summary>What was used and what was skipped, for plans and logs.</summary>
    public IReadOnlyList<string> Notes => _notes;

    internal void AddRoot(string root, string note)
    {
        if (!_roots.Contains(root, StringComparer.OrdinalIgnoreCase))
        {
            _roots.Add(root);
            _notes.Add(note);
        }
    }

    internal void AddNote(string note) => _notes.Add(note);

    internal void TrackMount(string mountDir) => _mounts.Add(mountDir);

    internal void TrackTemporary(string dir) => _temporary.Add(dir);

    public async ValueTask DisposeAsync()
    {
        foreach (var mount in _mounts)
        {
            await _mounter.UnmountAsync(mount).ConfigureAwait(false);
        }

        foreach (var dir in _temporary)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception)
            {
                // Leftovers in the work folder are harmless and cleared with it.
            }
        }
    }
}

public sealed class SourceProvider(RepairContext context)
{
    private readonly ImageMounter _mounter = new(context);

    public string ExpandedPackages => Path.Combine(context.Paths.Packages, "expanded");

    /// <summary>The sources the current settings point at, for display.</summary>
    public IReadOnlyList<string> Describe()
    {
        var settings = context.Settings.Current;
        var list = new List<string>(settings.SourcePaths);
        if (settings.UseDownloadedPackages)
        {
            list.AddRange(DownloadedPackages().Select(p => Strings.Sources.Describe.Downloaded(p)));
        }

        if (settings.UseUpdateDownloadCache)
        {
            list.Add(Strings.Sources.Describe.DownloadCache(context.Paths.UpdateDownloads));
        }

        return list;
    }

    public IReadOnlyList<string> DownloadedPackages()
    {
        if (!Directory.Exists(context.Paths.Packages))
        {
            return [];
        }

        return Directory.GetFiles(context.Paths.Packages, "*.msu").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<SourceSession> OpenAsync(SourceOptions options, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var settings = context.Settings.Current;
        var session = new SourceSession(_mounter);
        try
        {
            foreach (var path in settings.SourcePaths)
            {
                await AddPathAsync(session, path, options, progress, cancellationToken).ConfigureAwait(false);
            }

            if (settings.UseDownloadedPackages)
            {
                foreach (var package in DownloadedPackages())
                {
                    await AddPathAsync(session, package, options, progress, cancellationToken).ConfigureAwait(false);
                }
            }

            if (settings.UseUpdateDownloadCache && Directory.Exists(context.Paths.UpdateDownloads))
            {
                // Windows Update unpacks the current update's deltas here, which is what proves
                // a rebuilt checkpoint file is the starting point CBS wants.
                session.AddRoot(context.Paths.UpdateDownloads, Strings.Sources.Notes.DownloadCache);
                if (options.MountImages)
                {
                    await MountUpdateCacheImagesAsync(session, progress, cancellationToken).ConfigureAwait(false);
                }
            }

            if (session.Roots.Count == 0)
            {
                session.AddNote(Strings.Sources.Notes.None);
            }

            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task AddPathAsync(SourceSession session, string path, SourceOptions options, IProgress<string> progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Directory.Exists(path))
        {
            session.AddRoot(path, Strings.Sources.Notes.Folder(path));
            return;
        }

        if (!File.Exists(path))
        {
            session.AddNote(Strings.Sources.Notes.NotFound(path));
            return;
        }

        var extension = Path.GetExtension(path).ToLowerInvariant();
        switch (extension)
        {
            case ".zip":
            {
                var target = context.Paths.NewWorkDirectory("zip");
                progress.Report(Strings.Sources.Progress.Extracting(Path.GetFileName(path)));
                await Task.Run(() => ZipFile.ExtractToDirectory(path, target, overwriteFiles: true), cancellationToken).ConfigureAwait(false);
                session.TrackTemporary(target);
                session.AddRoot(target, Strings.Sources.Notes.Zip(path));
                break;
            }

            case ".msu":
            case ".cab":
            {
                var expanded = await ExpandPackageAsync(path, progress, cancellationToken).ConfigureAwait(false);
                if (expanded is null)
                {
                    session.AddNote(Strings.Sources.Notes.NotExpanded(path));
                    return;
                }

                session.AddRoot(expanded, Strings.Sources.Notes.Package(Path.GetFileName(path)));
                if (options.MountImages)
                {
                    foreach (var wim in Directory.EnumerateFiles(expanded, "*.wim", SearchOption.AllDirectories))
                    {
                        await MountAsync(session, wim, progress, cancellationToken).ConfigureAwait(false);
                    }
                }

                break;
            }

            case ".wim":
                if (options.MountImages)
                {
                    await MountAsync(session, path, progress, cancellationToken).ConfigureAwait(false);
                }

                break;

            default:
                session.AddNote(Strings.Sources.Notes.Skipped(path));
                break;
        }
    }

    private async Task MountAsync(SourceSession session, string wim, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var mount = await _mounter.MountReadOnlyAsync(wim, progress, cancellationToken).ConfigureAwait(false);
        if (mount is null)
        {
            session.AddNote(Strings.Sources.Notes.NotMounted(wim));
            return;
        }

        session.TrackMount(mount);
        session.AddRoot(mount, Strings.Sources.Notes.Image(Path.GetFileName(wim)));
    }

    private async Task MountUpdateCacheImagesAsync(SourceSession session, IProgress<string> progress, CancellationToken cancellationToken)
    {
        // Every attempt downloads the same WIM into a folder of its own; one mount per name
        // and size is enough.
        var wims = new DirectoryInfo(context.Paths.UpdateDownloads)
            .EnumerateDirectories()
            .SelectMany(d =>
            {
                try
                {
                    return d.EnumerateFiles("*.wim").ToList();
                }
                catch (Exception)
                {
                    return new List<FileInfo>();
                }
            })
            .GroupBy(f => $"{f.Name}|{f.Length}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(f => f.LastWriteTimeUtc).First())
            .ToList();

        foreach (var wim in wims)
        {
            await MountAsync(session, wim.FullName, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Expands an .msu or .cab once and keeps the result, because an update package is
    /// gigabytes and expanding it again for every fix would take minutes each time.
    /// </summary>
    public async Task<string?> ExpandPackageAsync(string package, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var info = new FileInfo(package);
        var target = Path.Combine(ExpandedPackages, $"{Path.GetFileNameWithoutExtension(package)}-{info.Length}");
        var marker = Path.Combine(target, ".expanded");
        if (File.Exists(marker))
        {
            return target;
        }

        if (Directory.Exists(target))
        {
            Directory.Delete(target, recursive: true);
        }

        Directory.CreateDirectory(target);
        progress.Report(Strings.Sources.Progress.Expanding(info.Name));
        var result = await context.Processes.RunAsync(
            context.Paths.SystemTool("expand.exe"),
            ["-F:*", package, target],
            null,
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            context.Log.Warning("expand.exe failed on {Package} (exit code {ExitCode}): {Output}", package, result.ExitCode, result.Tail(3));
            return null;
        }

        await File.WriteAllTextAsync(marker, DateTime.Now.ToString("O", CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        return target;
    }

    public void ClearExpandedPackages()
    {
        if (Directory.Exists(ExpandedPackages))
        {
            Directory.Delete(ExpandedPackages, recursive: true);
        }
    }
}
