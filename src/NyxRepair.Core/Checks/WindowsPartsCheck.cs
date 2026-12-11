using System.Text.Json;
using Microsoft.Dism;

namespace NyxRepair.Core.Checks;

/// <summary>
/// Parts of Windows that are only half there. Windows tends to retry an unfinished part with
/// every update, so one that can't be finished takes the updates down with it.
/// </summary>
public sealed class WindowsPartsCheck : CheckBase
{
    private static string InstallFromSettings => Strings.Checks.Parts.InstallFromSettings;

    public override string Id => "parts.half-installed";

    public override string Title => Strings.Checks.Parts.Title;

    public override string Description => Strings.Checks.Parts.Description;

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
        progress.Report(Strings.Checks.Parts.Progress.Apps);
        var apps = await TryReadAsync(context, findings, "apps", Strings.Sources.Apps, () => ReadAppsAsync(context, cancellationToken)).ConfigureAwait(false);
        progress.Report(Strings.Checks.Parts.Progress.Image);
        var image = await TryReadAsync(context, findings, "image", Strings.Sources.Image, () => ReadImageAsync(cancellationToken)).ConfigureAwait(false);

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
            progress.Report(Strings.Checks.Parts.Progress.Manifests);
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
                Strings.Checks.Parts.Unreadable.Title(what),
                Strings.Checks.Parts.Unreadable.Summary,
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
                Strings.Checks.Parts.HalfLanguage.Title(WindowsParts.DescribeCulture(culture)),
                Strings.Checks.Parts.HalfLanguage.Summary,
                [Strings.Checks.Parts.HalfLanguage.Package(lxp.FullName), Strings.Checks.Parts.HalfLanguage.NoLanguagePack],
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
                Strings.Checks.Parts.StuckLanguageFeatures.Title(WindowsParts.DescribeCulture(group.Key), string.Join(", ", items.Select(x => WindowsParts.DescribeLanguageFeature(x.Parsed.Feature)))),
                waitForRestart
                    ? Strings.Checks.Parts.RestartPending.Many
                    : Strings.Checks.Parts.StuckLanguageFeatures.Summary(InstallFromSettings),
                items.Select(x => Strings.Checks.Parts.PartState(x.Parsed.Name, OnlineImage.StateText(x.Part.State))),
                waitForRestart ? null : FixIds.RemoveCapabilities,
                waitForRestart ? null : items.Select(x => new CapabilityRemoval(x.Parsed.Name, Strings.Checks.Parts.LanguageFeatureFor(WindowsParts.DescribeLanguageFeature(x.Parsed.Feature), WindowsParts.DescribeCulture(x.Parsed.Culture)))).ToList());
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
                    Strings.Checks.Parts.LeftoverLanguageFeatures.Title(WindowsParts.DescribeCulture(group.Key)),
                    Strings.Checks.Parts.LeftoverLanguageFeatures.Summary,
                    items.Select(x => x.Parsed.Name),
                    FixIds.RemoveCapabilities,
                    items.Select(x => new CapabilityRemoval(x.Parsed.Name, Strings.Checks.Parts.LanguageFeatureFor(WindowsParts.DescribeLanguageFeature(x.Parsed.Feature), WindowsParts.DescribeCulture(x.Parsed.Culture)))).ToList(),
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
                Strings.Checks.Parts.MissingBasics.Title(WindowsParts.DescribeCulture(culture)),
                Strings.Checks.Parts.MissingBasics.Summary,
                [Strings.Checks.Parts.PartState(basic.Name, OnlineImage.StateText(basics[0].Part.State))],
                FixIds.AddLanguageBasics,
                new CapabilityInstall(basic.Name, Strings.Checks.Parts.MissingBasics.Install(WindowsParts.DescribeCulture(culture))));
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
                Strings.Checks.Parts.PartIs(part.Display, OnlineImage.StateText(part.State)),
                waitForRestart
                    ? Strings.Checks.Parts.RestartPending.One
                    : Strings.Checks.Parts.StuckCapability.Summary(InstallFromSettings),
                [Strings.Checks.Parts.Capability(part.Name), Strings.Checks.Parts.State(OnlineImage.StateText(part.State))],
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
                DismPackageFeatureState.InstallPending => Strings.Checks.Parts.FeatureState.EnablePending,
                DismPackageFeatureState.UninstallPending => Strings.Checks.Parts.FeatureState.DisablePending,
                _ => Strings.Checks.Parts.FeatureState.PartlyEnabled,
            };
            var waitForRestart = restartPending && part.State != DismPackageFeatureState.PartiallyInstalled;
            yield return Make(
                $"feature:{part.Name}",
                waitForRestart ? Severity.Info : Severity.Warning,
                Strings.Checks.Parts.PartIs(part.Display, stateText),
                waitForRestart
                    ? Strings.Checks.Parts.RestartPending.One
                    : Strings.Checks.Parts.StuckFeature.Summary(enable),
                [Strings.Checks.Parts.Feature(part.Name), Strings.Checks.Parts.State(stateText)],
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
                .Select(s => s.Equals("Modified", StringComparison.OrdinalIgnoreCase) ? Strings.Checks.Parts.Apps.Modified : Strings.Checks.Parts.Apps.DependencyUnusable)
                .ToList();
            var manifest = Path.Combine(app.InstallLocation!, "AppxManifest.xml");
            try
            {
                foreach (var dependency in WindowsParts.ParseDependencies(File.ReadAllText(manifest)))
                {
                    if (!WindowsParts.IsSatisfied(dependency, apps))
                    {
                        problems.Add(dependency.MinVersion is { } v
                            ? Strings.Checks.Parts.Apps.NeedsVersion(dependency.Name, v)
                            : Strings.Checks.Parts.Apps.Needs(dependency.Name));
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
                Strings.Checks.Parts.Apps.Broken.Title(broken.Count),
                Strings.Checks.Parts.Apps.Broken.Summary,
                broken.Select(b => $"{b.App.Name}: {string.Join("; ", b.Problems)}"),
                FixIds.ReregisterApps,
                broken.Select(b => new AppReregistration(b.App.FullName, b.App.Name, b.Manifest)).ToList());
        }

        if (gone.Count > 0)
        {
            yield return Make(
                "apps:gone",
                Severity.Warning,
                Strings.Checks.Parts.Apps.Gone.Title(gone.Count),
                Strings.Checks.Parts.Apps.Gone.Summary,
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
