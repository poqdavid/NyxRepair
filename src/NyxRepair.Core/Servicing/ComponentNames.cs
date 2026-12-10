using System.Runtime.InteropServices;

namespace NyxRepair.Core.Servicing;

/// <summary>How CSI turns a component identity into the names it uses in WinSxS.</summary>
public static class ComponentNames
{
    public const string MicrosoftToken = "31bf3856ad364e35";

    /// <summary>
    /// WinSxS folder and manifest names keep the name part to 40 characters: a longer name
    /// becomes its first 19 characters, two dots and its last 19.
    /// </summary>
    public static string ShortName(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower.Length <= 40 ? lower : lower[..19] + ".." + lower[^19..];
    }

    /// <summary>The WinSxS architecture prefix of the Windows this runs on: amd64, arm64 or x86.</summary>
    public static string OsArch { get; } = StoreName(RuntimeInformation.OSArchitecture);

    /// <summary>
    /// The prefix of this process's own architecture. It differs from <see cref="OsArch"/> for
    /// the x64 build running under emulation on ARM64, and native DLLs must match this one.
    /// </summary>
    public static string ProcessArch { get; } = StoreName(RuntimeInformation.ProcessArchitecture);

    private static string StoreName(Architecture architecture) => architecture switch
    {
        Architecture.Arm64 => "arm64",
        Architecture.X86 => "x86",
        Architecture.Arm => "arm",
        _ => "amd64",
    };

    /// <summary>CBS logs 32-bit parts on 64-bit Windows as "Host=amd64 Guest=x86"; WinSxS calls them wow64.</summary>
    public static string StoreArch(string loggedArch) => StoreArchCandidates(loggedArch)[0];

    /// <summary>
    /// Every architecture prefix WinSxS may use for a logged architecture, most likely first.
    /// On x64 Windows a 32-bit part is wow64 and nothing else. For a guest on another host,
    /// like x86 on ARM64, the store's naming isn't pinned down here, so each form it is known
    /// to use elsewhere is tried; names are still matched exactly, so a wrong guess finds nothing.
    /// </summary>
    public static IReadOnlyList<string> StoreArchCandidates(string loggedArch)
    {
        var arch = loggedArch.Trim();
        if (!arch.StartsWith("Host=", StringComparison.OrdinalIgnoreCase))
        {
            return [arch.ToLowerInvariant()];
        }

        var parts = arch.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var host = parts[0]["Host=".Length..].ToLowerInvariant();
        var guest = parts.Length > 1 && parts[1].StartsWith("Guest=", StringComparison.OrdinalIgnoreCase)
            ? parts[1]["Guest=".Length..].ToLowerInvariant()
            : "";
        if (guest.Length == 0)
        {
            return [host];
        }

        if (host == "amd64" && guest == "x86")
        {
            return ["wow64"];
        }

        var candidates = new List<string>();
        if (guest == "x86")
        {
            candidates.Add("wow64");
        }

        candidates.Add($"{host}.{guest}");
        candidates.Add(guest);
        return candidates;
    }

    public static string StoreCulture(string culture) =>
        culture.Length == 0 || culture.Equals("neutral", StringComparison.OrdinalIgnoreCase) ? "none" : culture.ToLowerInvariant();

    /// <summary>
    /// The folders in <paramref name="parent"/> whose name starts with the prefix. Shortened
    /// names contain "..", which a search pattern may refuse, so the pattern stops before it
    /// and the whole prefix is compared here.
    /// </summary>
    public static IEnumerable<string> FoldersStartingWith(string parent, string prefix)
    {
        var cut = prefix.IndexOf("..", StringComparison.Ordinal);
        var pattern = (cut >= 0 ? prefix[..cut] : prefix) + "*";
        return Directory.EnumerateDirectories(parent, pattern)
            .Where(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Everything in a WinSxS name before the hash, which is all a logged identity gives.</summary>
    public static string KeyformPrefix(string name, string arch, string version, string culture) =>
        KeyformPrefixes(name, arch, version, culture)[0];

    /// <summary><see cref="KeyformPrefix"/> for each architecture prefix the store may use.</summary>
    public static IReadOnlyList<string> KeyformPrefixes(string name, string arch, string version, string culture) =>
        StoreArchCandidates(arch)
            .Select(a => $"{a}_{ShortName(name)}_{MicrosoftToken}_{version}_{StoreCulture(culture)}_")
            .ToList();
}
