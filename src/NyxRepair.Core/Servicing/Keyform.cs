namespace NyxRepair.Core.Servicing;

/// <summary>
/// A WinSxS component name: arch_name_publickeytoken_version_culture_hash. Two versions of a
/// component share everything before the version, and the culture after it.
/// </summary>
public sealed partial class Keyform
{
    private Keyform(string name, string prefix, string versionText, string culture, string hash)
    {
        Name = name;
        Prefix = prefix;
        VersionText = versionText;
        Culture = culture;
        Hash = hash;
    }

    public string Name { get; }

    /// <summary>Everything up to and including the public key token, with its trailing underscore.</summary>
    public string Prefix { get; }

    public string VersionText { get; }

    public string Culture { get; }

    public string Hash { get; }

    public Version Version => System.Version.Parse(VersionText);

    /// <summary>Identifies the component across versions. Shortened names can stand for several
    /// components, so this is only for grouping; the full name is what proves a match.</summary>
    public string Stem => Prefix.ToLowerInvariant() + "|" + Culture.ToLowerInvariant();

    public static Keyform? TryParse(string name)
    {
        var m = KeyformPattern().Match(name);
        if (!m.Success)
        {
            return null;
        }

        return new Keyform(name, m.Groups["prefix"].Value, m.Groups["version"].Value, m.Groups["culture"].Value, m.Groups["hash"].Value);
    }

    /// <summary>The trailing hash of a manifest or deployment record name.</summary>
    public static string? HashOf(string name)
    {
        var m = HashPattern().Match(name);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <summary>Turns "10.0.26100.1746" style text into a version, or null.</summary>
    public static Version? TryVersion(string text) => System.Version.TryParse(text, out var v) ? v : null;

    public override string ToString() => Name;

    [GeneratedRegex(@"^(?<prefix>.+_31bf3856ad364e35_)(?<version>[0-9]+(?:\.[0-9]+){1,3})_(?<culture>[^_]+)_(?<hash>[0-9a-f]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyformPattern();

    [GeneratedRegex(@"_([0-9a-f]{16})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HashPattern();
}
