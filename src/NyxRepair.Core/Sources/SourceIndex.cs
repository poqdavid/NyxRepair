namespace NyxRepair.Core.Sources;

public sealed record SourceComponent(string Path, Keyform Keyform);

/// <summary>Where manifests and component folders are in a set of source roots.</summary>
public sealed class SourceIndex
{
    public Dictionary<string, List<string>> ManifestsByName { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, List<string>> ManifestsByHash { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Component folders by <see cref="Keyform.Stem"/>.</summary>
    public Dictionary<string, List<SourceComponent>> ComponentsByStem { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int ComponentFolderCount { get; private set; }

    /// <summary>
    /// One walk over every root. Component folders are not walked into, because below them
    /// there are only f\ r\ n\ folders and mounted packages hold tens of thousands of them.
    /// </summary>
    public static SourceIndex Build(
        IEnumerable<string> roots,
        Func<Keyform, bool>? componentFilter,
        bool includeManifests,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var index = new SourceIndex();
        foreach (var root in roots)
        {
            progress?.Report(Strings.Sources.Progress.Indexing(root));
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dir = stack.Pop();

                if (includeManifests)
                {
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(dir, "*.manifest"))
                        {
                            var name = System.IO.Path.GetFileNameWithoutExtension(file);
                            Add(index.ManifestsByName, name, file);
                            if (Keyform.HashOf(name) is { } hash)
                            {
                                Add(index.ManifestsByHash, hash, file);
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // Unreadable folders in a mounted package are skipped, not fatal.
                    }
                }

                string[] subdirectories;
                try
                {
                    subdirectories = Directory.GetDirectories(dir);
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (var sub in subdirectories)
                {
                    var keyform = Keyform.TryParse(System.IO.Path.GetFileName(sub));
                    if (keyform is null)
                    {
                        stack.Push(sub);
                        continue;
                    }

                    index.ComponentFolderCount++;
                    if (componentFilter is null || componentFilter(keyform))
                    {
                        Add(index.ComponentsByStem, keyform.Stem, new SourceComponent(sub, keyform));
                    }
                }
            }
        }

        return index;
    }

    public string? FindManifest(string name) =>
        ManifestsByName.TryGetValue(name, out var list) ? list[0] : null;

    private static void Add<T>(Dictionary<string, List<T>> map, string key, T value)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }

        list.Add(value);
    }
}
