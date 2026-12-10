namespace NyxRepair.Core.Servicing;

/// <summary>The names of every manifest in WinSxS\Manifests, read once and searchable several ways.</summary>
public sealed class ManifestCatalog
{
    private readonly string[] _sorted;
    private readonly HashSet<string> _names;
    private readonly HashSet<string> _hashes;

    private ManifestCatalog(string directory, string[] sorted)
    {
        Folder = directory;
        _sorted = sorted;
        _names = new HashSet<string>(sorted, StringComparer.OrdinalIgnoreCase);
        _hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in sorted)
        {
            // Deployment records drop the architecture and culture from their names, so the
            // hash at the end is what ties one to its manifest file.
            if (Keyform.HashOf(name) is { } hash)
            {
                _hashes.Add(hash);
            }

            var keyform = Keyform.TryParse(name);
            if (keyform is null)
            {
                continue;
            }

            if (!ByStem.TryGetValue(keyform.Stem, out var list))
            {
                list = [];
                ByStem[keyform.Stem] = list;
            }

            list.Add(keyform);
        }
    }

    public string Folder { get; }

    public int Count => _sorted.Length;

    /// <summary>Every version of a component the store has a manifest for, by <see cref="Keyform.Stem"/>.</summary>
    public Dictionary<string, List<Keyform>> ByStem { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static ManifestCatalog Load(RepairPaths paths, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        foreach (var file in Directory.EnumerateFiles(paths.Manifests, "*.manifest"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            names.Add(Path.GetFileNameWithoutExtension(file).ToLowerInvariant());
        }

        var sorted = names.ToArray();
        Array.Sort(sorted, StringComparer.Ordinal);
        return new ManifestCatalog(paths.Manifests, sorted);
    }

    public bool Contains(string name) => _names.Contains(name);

    public bool ContainsHash(string hash) => _hashes.Contains(hash);

    public string PathOf(string name) => Path.Combine(Folder, name + ".manifest");

    /// <summary>The first manifest whose name starts with the prefix, which is how a logged identity is found.</summary>
    public string? FindByPrefix(string prefix)
    {
        var lower = prefix.ToLowerInvariant();
        var index = Array.BinarySearch(_sorted, lower, StringComparer.Ordinal);
        if (index < 0)
        {
            index = ~index;
        }

        return index < _sorted.Length && _sorted[index].StartsWith(lower, StringComparison.Ordinal) ? _sorted[index] : null;
    }

    /// <summary>A manifest CBS made, to copy owner and permissions from onto one put back.</summary>
    public string? TemplateFor(string name)
    {
        var keyform = Keyform.TryParse(name);
        if (keyform is not null && ByStem.TryGetValue(keyform.Stem, out var versions) && versions.Count > 0)
        {
            return PathOf(versions[0].Name);
        }

        return _sorted.Length > 0 ? PathOf(_sorted[0]) : null;
    }
}
