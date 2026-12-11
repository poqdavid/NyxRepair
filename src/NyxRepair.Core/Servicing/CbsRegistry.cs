namespace NyxRepair.Core.Servicing;

public static class PackageStates
{
    public const int Absent = 0x0;
    public const int UninstallPending = 0x5;
    public const int Resolving = 0x10;
    public const int Resolved = 0x20;
    public const int Staging = 0x30;
    public const int Staged = 0x40;
    public const int Superseded = 0x50;
    public const int InstallPending = 0x60;
    public const int PartiallyInstalled = 0x65;
    public const int Installed = 0x70;
    public const int Permanent = 0x80;

    public static string Name(int state) => state switch
    {
        Absent => "Absent",
        UninstallPending => "Uninstall Pending",
        Resolving => "Resolving",
        Resolved => "Resolved",
        Staging => "Staging",
        Staged => "Staged",
        Superseded => "Superseded",
        InstallPending => "Install Pending",
        PartiallyInstalled => "Partially Installed",
        Installed => "Installed",
        Permanent => "Permanent",
        _ => $"0x{state:x}",
    };

    /// <summary>The state for people to read, in the language the text is in. <see cref="Name"/> is CBS's own.</summary>
    public static string Text(int state) => Strings.Servicing.PackageState(Name(state).Replace(" ", "", StringComparison.Ordinal));
}

public sealed record CbsPackage(string Name, int State, uint? LastError, string? InstallClient)
{
    public string StateName => PackageStates.Name(State);

    /// <summary>The version at the end of a package identity: "...~~26100.10022.1.1" gives "26100.10022.1.1".</summary>
    public string Version => Name[(Name.LastIndexOf('~') + 1)..];
}

/// <summary>Reads the CBS package registry and the flags CBS keeps next to it.</summary>
public sealed partial class CbsRegistry
{
    public const string RootKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing";
    public const string PackagesKey = RootKey + @"\Packages";

    public IReadOnlyList<CbsPackage> GetPackages(Func<string, bool>? nameFilter = null)
    {
        var list = new List<CbsPackage>();
        using var packages = Registry.LocalMachine.OpenSubKey(PackagesKey);
        if (packages is null)
        {
            return list;
        }

        foreach (var name in packages.GetSubKeyNames())
        {
            if (nameFilter is not null && !nameFilter(name))
            {
                continue;
            }

            using var key = packages.OpenSubKey(name);
            if (key is null)
            {
                continue;
            }

            list.Add(new CbsPackage(
                name,
                (int)(ReadDword(key, "CurrentState") ?? 0),
                ReadDword(key, "LastError"),
                key.GetValue("InstallClient") as string));
        }

        return list;
    }

    public CbsPackage? GetPackage(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey(PackagesKey + "\\" + name);
        if (key is null)
        {
            return null;
        }

        return new CbsPackage(name, (int)(ReadDword(key, "CurrentState") ?? 0), ReadDword(key, "LastError"), key.GetValue("InstallClient") as string);
    }

    public uint? GetFlag(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey(RootKey);
        return key is null ? null : ReadDword(key, name);
    }

    public bool HasSubKey(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey(RootKey + "\\" + name);
        return key is not null;
    }

    /// <summary>
    /// The installed cumulative update and the staged checkpoints, from the RollupFix
    /// packages. A checkpoint is the baseline later updates' deltas start from.
    /// </summary>
    public (CbsPackage? Installed, IReadOnlyList<CbsPackage> Checkpoints) GetRollups()
    {
        var rollups = GetPackages(n => n.StartsWith("Package_for_RollupFix~", StringComparison.OrdinalIgnoreCase));
        var installed = rollups
            .Where(p => p.State is PackageStates.Installed or PackageStates.Permanent)
            .OrderByDescending(p => Keyform.TryVersion(p.Version))
            .FirstOrDefault();
        var checkpoints = rollups
            .Where(p => p.State == PackageStates.Staged)
            .OrderByDescending(p => Keyform.TryVersion(p.Version))
            .ToList();
        return (installed, checkpoints);
    }

    /// <summary>
    /// The component version of the newest staged checkpoint, like "10.0.26100.1746", which
    /// is the version CBS needs in WinSxS for the current update's deltas.
    /// </summary>
    public string? GetCheckpointComponentVersion()
    {
        var checkpoint = GetRollups().Checkpoints.FirstOrDefault();
        if (checkpoint is null)
        {
            return null;
        }

        // RollupFix versions look like 26100.1746.1.3; components carry 10.0.26100.1746.
        var parts = checkpoint.Version.Split('.');
        return parts.Length >= 2 ? $"10.0.{parts[0]}.{parts[1]}" : null;
    }

    /// <summary>A deployment reference is the package identity, a dot and the update name.</summary>
    public static string? PackageFromReference(string reference)
    {
        var m = ReferencePattern().Match(reference);
        return m.Success ? m.Groups[1].Value : null;
    }

    public static uint? ReadDword(RegistryKey key, string name) => key.GetValue(name) switch
    {
        int i => unchecked((uint)i),
        long l => unchecked((uint)l),
        _ => null,
    };

    // The identity ends in a four-part version, which is what tells it apart from the update name.
    [GeneratedRegex(@"^(.*~[0-9]+(?:\.[0-9]+){3})\.(.+)$")]
    private static partial Regex ReferencePattern();
}
