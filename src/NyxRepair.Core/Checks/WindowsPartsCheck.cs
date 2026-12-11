using System.Text.Json;
using Microsoft.Dism;

namespace NyxRepair.Core.Checks;

/// <summary>
/// Parts of Windows that are only half there. Windows tends to retry an unfinished part with
/// every update, so one that can't be finished takes the updates down with it.
/// </summary>
public sealed class WindowsPartsCheck : CheckBase
{
    private const string InstallFromSettings = "It can be added again from Settings, which installs it whole.";

    public override string Id => "parts.half-installed";

    public override string Title => "Half installed Windows parts";

    public override string Description => "Finds parts of Windows that are only half there: display languages without their language pack or basic features, language features left behind, Features on Demand and optional features stuck part way, and Store or built-in apps missing their files or a package they need. Windows Update tends to retry unfinished parts with every update, and can fail on them.";

    public override CheckCategory Category => CheckCategory.WindowsParts;

    public override async Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        RequireAdmin();
        var findings = new List<Finding>();
        var restartPending = context.Cbs.HasSubKey("RebootPending");
        var languagePacks = context.Cbs
            .GetPackages(n => n.StartsWith(WindowsParts.LanguagePackPrefix, StringComparison.OrdinalIgnoreCase))
            .Where(p => p.State is PackageStates.Installed or PackageStates.Permanent)
            .Select(p => WindowsParts.LanguagePackCulture(p.Name))
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Each source is read on its own, so one that can't be read still leaves the rest.
        progress.Report("Listing Store and built-in apps");
        var apps = await TryReadAsync(context, findings, "apps", "Store and built-in apps", () => ReadAppsAsync(context, cancellationToken)).ConfigureAwait(false);
        progress.Report("Listing Features on Demand and optional features");
        var image = await TryReadAsync(context, findings, "image", "Features on Demand and optional features", () => ReadImageAsync(cancellationToken)).ConfigureAwait(false);

        if (apps is not null)
        {
            findings.AddRange(LanguageExperiencePacks(apps, languagePacks));
        }

        if (image is not null)
        {
            findings.AddRange(LanguageFeatures(image, languagePacks, apps, restartPending));
            findings.AddRange(FeaturesOnDemand(image, restartPending));
            findings.AddRange(OptionalFeatures(image, restartPending));
        }

        if (apps is not null)
        {
            progress.Report("Reading app manifests");
            findings.AddRange(await Task.Run(() => BrokenApps(apps).ToList(), cancellationToken).ConfigureAwait(false));
        }

        return findings;
    }

    /// <summary>
    /// The half done servicing packages this check reports by name, so Packages left half done
    /// can leave them out instead of listing the same thing twice by package name.
    /// </summary>
    public static Task<HashSet<string>> ExplainedPackagesAsync(IReadOnlyCollection<string> packageNames, CancellationToken cancellationToken)
    {
        if (packageNames.Count == 0)
        {
            return Task.FromResult(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        return OnlineImage.UseAsync(
            session =>
            {
                var halfway = DismApi.GetCapabilities(session)
                    .Where(c => OnlineImage.IsHalfway(c.State))
                    .Select(c => c.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var explained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in packageNames)
                {
                    try
                    {
                        var info = DismApi.GetPackageInfoExByName(session, name);
                        var capability = info.CapabilityId is { Length: > 0 } id && halfway.Contains(id);
                        if (capability || info.Features.Any(f => OnlineImage.IsHalfway(f.State)))
                        {
                            explained.Add(name);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // A package DISM can't describe stays on the other check's list.
                    }
                }

                return explained;
            },
            cancellationToken);
    }

    private async Task<T?> TryReadAsync<T>(RepairContext context, List<Finding> findings, string key, string what, Func<Task<T>> read)
        where T : class
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            context.Log.Warning(ex, "Could not read {What}", what);
            findings.Add(Make(
                $"unreadable:{key}",
                Severity.Info,
                $"Could not read {what}",
                "That part of the check was skipped; the rest ran. The log has the details.",
                [ex.Message]));
            return null;
        }
    }

    private sealed record ImagePart(string Name, DismPackageFeatureState State, string Display);

    private sealed record ImageSnapshot(IReadOnlyList<ImagePart> Capabilities, IReadOnlyList<ImagePart> Features);

    private static Task<ImageSnapshot> ReadImageAsync(CancellationToken cancellationToken) => OnlineImage.UseAsync(
        session =>
        {
            // Display names cost a call each, so only the parts that get reported ask for one.
            // Language features are named from their identity instead.
            var capabilities = DismApi.GetCapabilities(session)
                .Select(c => new ImagePart(
                    c.Name,
                    c.State,
                    OnlineImage.IsHalfway(c.State) && WindowsParts.ParseLanguageCapability(c.Name) is null
                        ? DisplayName(() => DismApi.GetCapabilityInfo(session, c.Name).DisplayName, c.Name)
                        : c.Name))
                .ToList();
            var features = DismApi.GetFeatures(session)
                .Select(f => new ImagePart(
                    f.FeatureName,
                    f.State,
                    OnlineImage.IsHalfway(f.State)
                        ? DisplayName(() => DismApi.GetFeatureInfo(session, f.FeatureName).DisplayName, f.FeatureName)
                        : f.FeatureName))
                .ToList();
            return new ImageSnapshot(capabilities, features);
        },
        cancellationToken);

    private static string DisplayName(Func<string?> read, string fallback)
    {
        try
        {
            return read() is { Length: > 0 } name ? name : fallback;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return fallback;
        }
    }

    private static async Task<List<AppPackage>> ReadAppsAsync(RepairContext context, CancellationToken cancellationToken)
    {
        // Strings and a boolean only, so ConvertTo-Json doesn't walk whole AppxPackage objects.
        var items = await PowerShellRunner.RunJsonAsync(
            context,
            "Get-AppxPackage -AllUsers | ForEach-Object { [pscustomobject]@{ " +
            "Name = $_.Name; FullName = $_.PackageFullName; Version = [string]$_.Version; " +
            "Kind = [string]$_.SignatureKind; Framework = [bool]$_.IsFramework; " +
            "Status = [string]$_.Status; Location = [string]$_.InstallLocation } }",
            cancellationToken).ConfigureAwait(false);

        return items
            .Select(item => new AppPackage(
                PowerShellRunner.Text(item, "Name") ?? "",
                PowerShellRunner.Text(item, "FullName") ?? "",
                Version.TryParse(PowerShellRunner.Text(item, "Version"), out var version) ? version : null,
                PowerShellRunner.Text(item, "Kind") ?? "",
                item.TryGetProperty("Framework", out var framework) && framework.ValueKind == JsonValueKind.True,
                PowerShellRunner.Text(item, "Status") ?? "",
                PowerShellRunner.Text(item, "Location") is { Length: > 0 } location ? location : null))
            .Where(p => p.Name.Length > 0 && p.FullName.Length > 0)
            .DistinctBy(p => p.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private IEnumerable<Finding> LanguageExperiencePacks(List<AppPackage> apps, HashSet<string> languagePacks)
    {
        // The language Windows runs in never counts, whatever its packages look like.
        var protectedCultures = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CultureInfo.InstalledUICulture.Name, CultureInfo.CurrentUICulture.Name };

        foreach (var lxp in apps.Where(a => a.Name.StartsWith(WindowsParts.LanguageExperiencePackPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            var culture = lxp.Name[WindowsParts.LanguageExperiencePackPrefix.Length..];
            if (culture.Length == 0 || languagePacks.Contains(culture) || protectedCultures.Contains(culture))
            {
                continue;
            }

            yield return Make(
                $"lxp:{culture}",
                Severity.Warning,
                $"{WindowsParts.DescribeCulture(culture)} is only half installed",
                "Its language experience pack is installed but the language pack isn't. Windows Update keeps trying to add the language pack with each update, and when that fails it takes the update down with it. Removing the experience pack stops that; the language can be added again properly from Settings.",
                [$"Package: {lxp.FullName}", "Language pack installed: no"],
                FixIds.RemoveLanguageExperiencePack,
                new LanguagePackRemoval(lxp.FullName, culture));
        }
    }

    private IEnumerable<Finding> LanguageFeatures(ImageSnapshot image, HashSet<string> languagePacks, List<AppPackage>? apps, bool restartPending)
    {
        var language = image.Capabilities
            .Select(c => (Part: c, Parsed: WindowsParts.ParseLanguageCapability(c.Name)))
            .Where(x => x.Parsed is not null)
            .Select(x => (x.Part, Parsed: x.Parsed!))
            .ToList();

        // Stuck part way: the same rule as any other Feature on Demand, grouped per language.
        foreach (var group in language.Where(x => OnlineImage.IsHalfway(x.Part.State)).GroupBy(x => x.Parsed.Culture, StringComparer.OrdinalIgnoreCase))
        {
            var items = group.ToList();
            var waitForRestart = restartPending && items.All(x => x.Part.State != DismPackageFeatureState.PartiallyInstalled);
            yield return Make(
                $"language-halfway:{group.Key}",
                waitForRestart ? Severity.Info : Severity.Warning,
                $"{WindowsParts.DescribeCulture(group.Key)}: {string.Join(", ", items.Select(x => WindowsParts.DescribeLanguageFeature(x.Parsed.Feature)))} stuck part way",
                waitForRestart
                    ? "A restart is pending and should finish these. Restart, then scan again."
                    : $"These language features started installing or uninstalling and never finished, and Windows Update tends to retry them with every update. Removing them clears that. {InstallFromSettings}",
                items.Select(x => $"{x.Parsed.Name}: {OnlineImage.StateText(x.Part.State)}"),
                waitForRestart ? null : FixIds.RemoveCapabilities,
                waitForRestart ? null : items.Select(x => new CapabilityRemoval(x.Parsed.Name, $"{WindowsParts.DescribeLanguageFeature(x.Parsed.Feature)} for {WindowsParts.DescribeCulture(x.Parsed.Culture)}")).ToList());
        }

        // Left behind needs the full list of languages in use, which includes the experience
        // packs; without the app list, keeping quiet beats a wrong guess.
        if (apps is not null)
        {
            var inUse = LanguagesInUse(languagePacks, apps);
            foreach (var group in language
                .Where(x => x.Part.State == DismPackageFeatureState.Installed && !inUse.Contains(WindowsParts.LanguageOf(x.Parsed.Culture)))
                .GroupBy(x => x.Parsed.Culture, StringComparer.OrdinalIgnoreCase))
            {
                var items = group.ToList();
                yield return Make(
                    $"language-left:{group.Key}",
                    Severity.Info,
                    $"{WindowsParts.DescribeCulture(group.Key)} features are installed without the language",
                    "No signed-in user has this language in their list and its language pack isn't installed, so these were probably left behind when the language was removed. They are updated with every cumulative update but do no harm. Remove them if nobody uses them, such as a voice for reading another language aloud. Users who aren't signed in can't be checked.",
                    items.Select(x => x.Parsed.Name),
                    FixIds.RemoveCapabilities,
                    items.Select(x => new CapabilityRemoval(x.Parsed.Name, $"{WindowsParts.DescribeLanguageFeature(x.Parsed.Feature)} for {WindowsParts.DescribeCulture(x.Parsed.Culture)}")).ToList(),
                    optional: true);
            }
        }

        // Settings calls a display language without its basic features incomplete, and
        // Windows keeps offering to finish it.
        foreach (var culture in languagePacks.Order(StringComparer.OrdinalIgnoreCase))
        {
            var basics = language
                .Where(x => x.Parsed.Feature.Equals("Basic", StringComparison.OrdinalIgnoreCase) && x.Parsed.Culture.Equals(culture, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (basics.Count == 0 || basics.Any(x => x.Part.State == DismPackageFeatureState.Installed || OnlineImage.IsHalfway(x.Part.State)))
            {
                // Nothing to offer, already there, or already reported as stuck above.
                continue;
            }

            var basic = basics[0].Parsed;
            yield return Make(
                $"language-basics:{culture}",
                Severity.Info,
                $"{WindowsParts.DescribeCulture(culture)} is missing typing and spell checking",
                "The language pack is installed but the language's basic features aren't. Settings shows the language as incomplete and Windows may keep trying to add them. Installing them downloads them from Windows Update.",
                [$"{basic.Name}: {OnlineImage.StateText(basics[0].Part.State)}"],
                FixIds.AddLanguageBasics,
                new CapabilityInstall(basic.Name, $"typing and spell checking for {WindowsParts.DescribeCulture(culture)}"));
        }
    }

    private IEnumerable<Finding> FeaturesOnDemand(ImageSnapshot image, bool restartPending)
    {
        // Language features are reported per language above; fonts for a script are ordinary
        // Features on Demand as far as this goes.
        foreach (var part in image.Capabilities.Where(c => OnlineImage.IsHalfway(c.State) && WindowsParts.ParseLanguageCapability(c.Name) is null))
        {
            var waitForRestart = restartPending && part.State != DismPackageFeatureState.PartiallyInstalled;
            yield return Make(
                $"capability:{part.Name}",
                waitForRestart ? Severity.Info : Severity.Warning,
                $"{part.Display} is {OnlineImage.StateText(part.State)}",
                waitForRestart
                    ? "A restart is pending and should finish this. Restart, then scan again."
                    : $"This Feature on Demand started installing or uninstalling and never finished, and Windows Update tends to retry it with every update. Removing it clears that. {InstallFromSettings}",
                [$"Capability: {part.Name}", $"State: {OnlineImage.StateText(part.State)}"],
                waitForRestart ? null : FixIds.RemoveCapabilities,
                waitForRestart ? null : new CapabilityRemoval(part.Name, part.Display));
        }
    }

    private IEnumerable<Finding> OptionalFeatures(ImageSnapshot image, bool restartPending)
    {
        foreach (var part in image.Features.Where(f => OnlineImage.IsHalfway(f.State)))
        {
            // A partly enabled feature is finished by enabling it, like a pending one.
            var enable = part.State != DismPackageFeatureState.UninstallPending;
            var stateText = part.State switch
            {
                DismPackageFeatureState.InstallPending => "enable pending",
                DismPackageFeatureState.UninstallPending => "disable pending",
                _ => "partly enabled",
            };
            var waitForRestart = restartPending && part.State != DismPackageFeatureState.PartiallyInstalled;
            yield return Make(
                $"feature:{part.Name}",
                waitForRestart ? Severity.Info : Severity.Warning,
                $"{part.Display} is {stateText}",
                waitForRestart
                    ? "A restart is pending and should finish this. Restart, then scan again."
                    : $"This optional feature was being {(enable ? "enabled" : "disabled")} and no restart is pending to finish it, so the change is stuck. Running the {(enable ? "enable" : "disable")} again and restarting finishes it.",
                [$"Feature: {part.Name}", $"State: {stateText}"],
                waitForRestart ? null : FixIds.FinishFeatureChanges,
                waitForRestart ? null : new FeatureChange(part.Name, part.Display, enable));
        }
    }

    private IEnumerable<Finding> BrokenApps(List<AppPackage> apps)
    {
        var broken = new List<(AppPackage App, List<string> Problems, string Manifest)>();
        var gone = new List<AppPackage>();

        // Built-in and Store apps only: a developer's own side-loaded build is theirs to keep in shape.
        foreach (var app in apps.Where(a => !a.IsFramework && a.InstallLocation is not null
            && (a.SignatureKind.Equals("System", StringComparison.OrdinalIgnoreCase) || a.SignatureKind.Equals("Store", StringComparison.OrdinalIgnoreCase))))
        {
            if (!Directory.Exists(app.InstallLocation))
            {
                gone.Add(app);
                continue;
            }

            var problems = WindowsParts.MissingPartStatuses(app.Status)
                .Select(s => s.Equals("Modified", StringComparison.OrdinalIgnoreCase) ? "files changed or missing" : "a package it needs is unusable")
                .ToList();
            var manifest = Path.Combine(app.InstallLocation!, "AppxManifest.xml");
            try
            {
                foreach (var dependency in WindowsParts.ParseDependencies(File.ReadAllText(manifest)))
                {
                    if (!WindowsParts.IsSatisfied(dependency, apps))
                    {
                        problems.Add($"needs {dependency.Name}{(dependency.MinVersion is { } v ? $" {v} or later" : "")}, which isn't installed");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                // Without a readable manifest the status above is all there is to go on.
            }

            if (problems.Count > 0)
            {
                broken.Add((app, problems, manifest));
            }
        }

        if (broken.Count > 0)
        {
            yield return Make(
                "apps:broken",
                Severity.Warning,
                $"{broken.Count} app{(broken.Count == 1 ? " is" : "s are")} missing parts",
                "These apps are registered but missing files or a package they depend on, so they may not start or update. Registering an app again from its own folder repairs a broken registration and picks up a dependency that is on the PC but not registered. If that isn't enough, reinstall the app from the Microsoft Store; the Repair the component store tool restores the files of apps that come with Windows.",
                broken.Select(b => $"{b.App.Name}: {string.Join("; ", b.Problems)}"),
                FixIds.ReregisterApps,
                broken.Select(b => new AppReregistration(b.App.FullName, b.App.Name, b.Manifest)).ToList());
        }

        if (gone.Count > 0)
        {
            yield return Make(
                "apps:gone",
                Severity.Warning,
                $"{gone.Count} app{(gone.Count == 1 ? " is" : "s are")} registered but {(gone.Count == 1 ? "its folder is" : "their folders are")} gone",
                "Windows still lists these apps but their files have been deleted, so they can't start or update. Reinstall them from the Microsoft Store; for apps that come with Windows, the Repair the component store tool restores them.",
                gone.Select(a => $"{a.Name}: {a.InstallLocation}"));
        }
    }

    private static HashSet<string> LanguagesInUse(HashSet<string> languagePacks, List<AppPackage> apps)
    {
        var cultures = new List<string>(languagePacks)
        {
            CultureInfo.InstalledUICulture.Name,
            CultureInfo.CurrentUICulture.Name,
        };
        cultures.AddRange(apps
            .Where(a => a.Name.StartsWith(WindowsParts.LanguageExperiencePackPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Name[WindowsParts.LanguageExperiencePackPrefix.Length..]));
        cultures.AddRange(UserLanguageLists());
        return cultures.Where(c => c.Length > 0).Select(WindowsParts.LanguageOf).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The language lists of every signed-in user and of the sign-in screen (.DEFAULT). Users
    /// who aren't signed in have no profile loaded, so their lists can't be read.
    /// </summary>
    private static List<string> UserLanguageLists()
    {
        var cultures = new List<string>();
        foreach (var sid in Registry.Users.GetSubKeyNames())
        {
            if (sid.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                using var key = Registry.Users.OpenSubKey($@"{sid}\Control Panel\International\User Profile");
                if (key?.GetValue("Languages") is string[] list)
                {
                    cultures.AddRange(list);
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                // A profile that can't be read is treated like one that isn't loaded.
            }
        }

        return cultures;
    }
}
