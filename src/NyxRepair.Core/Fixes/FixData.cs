namespace NyxRepair.Core.Fixes;

public static class FixIds
{
    public const string HoldRecords = "fix.hold-records";
    public const string RestoreManifests = "fix.restore-manifests";
    public const string CheckpointBase = "fix.checkpoint-base";
    public const string ClearReoffer = "fix.reoffer-clear";
    public const string ServiceStart = "fix.service-start";
    public const string RemoveLanguageExperiencePack = "fix.remove-lxp";
    public const string RemoveCapabilities = "fix.remove-capabilities";
    public const string AddLanguageBasics = "fix.add-language-basics";
    public const string FinishFeatureChanges = "fix.finish-features";
    public const string ReregisterApps = "fix.reregister-apps";

    public const string SetReoffer = "tool.reoffer-set";
    public const string CleanupMounts = "tool.cleanup-mounts";
    public const string ComponentCleanup = "tool.component-cleanup";
    public const string RestoreHealth = "tool.restore-health";
    public const string ResetUpdateCache = "tool.reset-wu-cache";
    public const string CollectLogs = "tool.collect-logs";
    public const string CheckpointManifests = "tool.checkpoint-manifests";
    public const string SystemFileCheck = "tool.sfc";
}

/// <summary>A missing p! or s! mark to add as an exact copy of its twin on the same deployment.</summary>
public sealed record HoldRepair(string DeploymentKey, string MissingValueName, string TwinValueName, string Reference);

/// <summary>
/// A manifest WinSxS should have. Known by full name, only by hash (deployment records), or
/// only by the start of its name up to the hash (what CBS logs as missing). A logged identity
/// can have more than one possible start, see <see cref="ComponentNames.StoreArchCandidates"/>.
/// </summary>
public sealed record ManifestNeed(string? Name, string? Hash, IReadOnlyList<string>? Prefixes, string Reason)
{
    public string Display => Name ?? (Hash is not null ? Strings.Fixes.Manifests.EndingIn(Hash) : $"{Prefixes?.FirstOrDefault()}*");

    /// <summary>One key per manifest, whichever way it is known.</summary>
    public string Key => Name ?? Hash ?? string.Join('|', Prefixes ?? Array.Empty<string>());
}

/// <summary>A checkpoint copy CBS needed as the starting point for a file it couldn't build.</summary>
public sealed record HydrationTarget(string CheckpointKeyform, string File);

public sealed record ServiceDefault(string Name, string DisplayName, int DefaultStart, bool DelayedAuto, int CurrentStart)
{
    /// <summary>The start= value sc.exe takes for the default.</summary>
    public string ScStartMode => DefaultStart switch
    {
        2 when DelayedAuto => "delayed-auto",
        2 => "auto",
        3 => "demand",
        4 => "disabled",
        _ => "demand",
    };

    public static string StartName(int start) => start switch
    {
        0 => "Boot",
        1 => "System",
        2 => "Automatic",
        3 => "Manual",
        4 => "Disabled",
        _ => start.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// The start type for people to read, in the language the text is in. <see cref="StartName"/>
    /// stays English for the log.
    /// </summary>
    public static string StartText(int start, bool delayed = false) =>
        delayed ? Strings.Common.StartType.Delayed(StartName(start)) : Strings.Common.StartType.Name(StartName(start));
}

public sealed record LanguagePackRemoval(string PackageFullName, string Culture);

/// <summary>A Feature on Demand (DISM capability) to remove, such as Language.Speech~~~de-DE~0.0.1.0.</summary>
public sealed record CapabilityRemoval(string Name, string Display);

/// <summary>A Feature on Demand to install, such as a display language's Language.Basic.</summary>
public sealed record CapabilityInstall(string Name, string Display);

/// <summary>An optional feature left enable or disable pending, to take the rest of the way.</summary>
public sealed record FeatureChange(string Name, string Display, bool Enable);

/// <summary>A Store or built-in app to register again from its own folder.</summary>
public sealed record AppReregistration(string PackageFullName, string Display, string ManifestPath);

public sealed record ReofferFlag(string Name);

public static class FixDataExtensions
{
    /// <summary>A finding carries one item or a list; fixes take all of them together.</summary>
    public static IEnumerable<T> Items<T>(this IEnumerable<Finding> findings) =>
        findings.SelectMany(f => f.FixData switch
        {
            T item => new[] { item },
            IEnumerable<T> list => list,
            _ => Enumerable.Empty<T>(),
        });
}
