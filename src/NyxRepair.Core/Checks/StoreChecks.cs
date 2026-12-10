namespace NyxRepair.Core.Checks;

/// <summary>
/// Reads the component store's own records (HKLM\COMPONENTS) and compares them with each
/// other and with WinSxS\Manifests. This is the read-only check worth running before an
/// update and after one fails.
/// </summary>
public sealed class ComponentRecordsCheck : CheckBase
{
    private const string NotRegistered = "not registered";

    private static readonly Dictionary<string, DeploymentMark> NoMarks = new(StringComparer.Ordinal);

    public override string Id => "store.records";

    public override string Title => "Component store records";

    public override string Description => "Compares the deployment and component records in HKLM\\COMPONENTS with each other and with WinSxS\\Manifests: staged marks without their hold, held deployments and component records whose manifest is gone.";

    public override CheckCategory Category => CheckCategory.ComponentStore;

    public override async Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        RequireAdmin();
        RequireServicingIdle(context);
        progress.Report("Reading WinSxS\\Manifests");
        var catalog = await Task.Run(() => ManifestCatalog.Load(context.Paths, cancellationToken), cancellationToken).ConfigureAwait(false);
        progress.Report("Reading the component store records");
        var scan = await Task.Run(() => Scan(context, catalog, cancellationToken), cancellationToken).ConfigureAwait(false);

        var findings = new List<Finding>();
        var counts = $"Deployment records: {scan.Deployments}, component records: {scan.Components}, manifests: {catalog.Count}";

        if (scan.StagedWithoutHold.Count > 0)
        {
            findings.Add(Make(
                "staged-without-hold",
                Severity.Error,
                $"{scan.StagedWithoutHold.Count} deployment{Plural(scan.StagedWithoutHold.Count)} staged without the hold that goes with it",
                "CSI refuses to release a hold it has no record of, so the next update that removes this content fails with 0x800736b3. The staged mark carries the same data the hold needs, so each hold can be put back as an exact copy.",
                Limit(scan.StagedWithoutHold.Select(r => $"{r.DeploymentKey}  {r.Reference}  [CBS: {scan.StateOf(r.Reference)}]")).Prepend(counts),
                FixIds.HoldRecords,
                scan.StagedWithoutHold));
        }

        if (scan.HeldWithoutManifest.Count > 0)
        {
            findings.Add(Make(
                "held-without-manifest",
                Severity.Error,
                $"{scan.HeldWithoutManifest.Count} held deployment{Plural(scan.HeldWithoutManifest.Count)} with no manifest",
                "Packages still hold these deployments but their manifests are gone from WinSxS\\Manifests. CSI logs them as CorruptManifest and updates that touch them fail with 0x80073712 or 0x80073701. They can be put back from a source that has them.",
                Limit(scan.HeldWithoutManifestDetails).Prepend(counts),
                FixIds.RestoreManifests,
                scan.HeldWithoutManifest));
        }

        if (scan.ComponentsWithoutManifest.Count > 0)
        {
            findings.Add(Make(
                "component-without-manifest",
                Severity.Warning,
                $"{scan.ComponentsWithoutManifest.Count} component record{Plural(scan.ComponentsWithoutManifest.Count)} with no manifest",
                "The store has a record for these components but not their manifests. They can be put back from a source that has them.",
                Limit(scan.ComponentsWithoutManifest.Select(n => n.Name!)).Prepend(counts),
                FixIds.RestoreManifests,
                scan.ComponentsWithoutManifest));
        }

        if (scan.HoldWithoutStaged.Count > 0)
        {
            var byState = scan.HoldWithoutStaged
                .GroupBy(h => h.State)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => $"Package {g.Key}: {g.Count()}");
            findings.Add(Make(
                "hold-without-staged",
                Severity.Warning,
                $"{scan.HoldWithoutStaged.Count} hold{Plural(scan.HoldWithoutStaged.Count)} without a staged or installed mark",
                "Not a known fault on its own, but worth a look when an update fails: a package CBS still has placed these holds and nothing marks the content staged or installed.",
                byState.Concat(Limit(scan.HoldWithoutStaged.Select(h => h.Line)))));
        }

        var leftovers = scan.LeftoverHolds + scan.LeftoverStaged + scan.LeftoverWithoutManifest;
        if (leftovers > 0)
        {
            findings.Add(Make(
                "leftovers",
                Severity.Info,
                $"{leftovers} leftover record{Plural(leftovers)} from removed packages",
                "Packages CBS has since removed left these behind. Nothing will ever ask to release them, so they are harmless.",
                [
                    $"Holds without a staged mark: {scan.LeftoverHolds}",
                    $"Staged marks without a hold: {scan.LeftoverStaged}",
                    $"Deployments without a manifest: {scan.LeftoverWithoutManifest}",
                ]));
        }

        return findings;
    }

    private static string Plural(int count) => count == 1 ? "" : "s";

    private sealed record HoldLine(string Line, string State);

    private sealed class ScanResult(Func<string, string> stateOf)
    {
        public int Deployments { get; set; }

        public int Components { get; set; }

        public List<HoldRepair> StagedWithoutHold { get; } = [];

        public List<ManifestNeed> HeldWithoutManifest { get; } = [];

        public List<string> HeldWithoutManifestDetails { get; } = [];

        public List<ManifestNeed> ComponentsWithoutManifest { get; } = [];

        public List<HoldLine> HoldWithoutStaged { get; } = [];

        public int LeftoverHolds { get; set; }

        public int LeftoverStaged { get; set; }

        public int LeftoverWithoutManifest { get; set; }

        public string StateOf(string reference) => stateOf(reference);
    }

    private static ScanResult Scan(RepairContext context, ManifestCatalog catalog, CancellationToken cancellationToken)
    {
        // A hold matters only while CBS still has the package that placed it. One left behind
        // by a package CBS no longer knows is never released, but nothing asks to release it either.
        var states = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string StateOf(string reference)
        {
            var package = CbsRegistry.PackageFromReference(reference);
            if (package is null)
            {
                return "unknown";
            }

            if (!states.TryGetValue(package, out var state))
            {
                state = context.Cbs.GetPackage(package)?.StateName ?? NotRegistered;
                states[package] = state;
            }

            return state;
        }

        var result = new ScanResult(StateOf);
        using var hive = ComponentsHive.OpenRead(context.Log);
        using (var deployments = hive.OpenDeployments() ?? throw new InvalidOperationException(@"The COMPONENTS hive has no CanonicalData\Deployments key."))
        {
            foreach (var name in deployments.GetSubKeyNames())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var record = DeploymentMarks.Read(deployments, name);
                if (record is null)
                {
                    continue;
                }

                result.Deployments++;
                if (record.Marks.Count == 0)
                {
                    continue;
                }

                var holds = record.Marks.GetValueOrDefault("p!") ?? NoMarks;
                var staged = record.Marks.GetValueOrDefault("s!") ?? NoMarks;
                var installed = record.Marks.GetValueOrDefault("i!") ?? NoMarks;

                foreach (var (suffix, mark) in staged)
                {
                    if (holds.ContainsKey(suffix))
                    {
                        continue;
                    }

                    if (StateOf(mark.Reference) == NotRegistered)
                    {
                        result.LeftoverStaged++;
                    }
                    else
                    {
                        result.StagedWithoutHold.Add(new HoldRepair(name, "p!" + suffix, mark.ValueName, mark.Reference));
                    }
                }

                foreach (var (suffix, mark) in holds)
                {
                    if (staged.ContainsKey(suffix) || installed.ContainsKey(suffix))
                    {
                        continue;
                    }

                    var state = StateOf(mark.Reference);
                    if (state == NotRegistered)
                    {
                        result.LeftoverHolds++;
                    }
                    else
                    {
                        result.HoldWithoutStaged.Add(new HoldLine($"{name}  {mark.Reference}  [CBS: {state}]", state));
                    }
                }

                if (Keyform.HashOf(name) is { } hash && !catalog.ContainsHash(hash))
                {
                    var first = record.AllMarks.First();
                    if (record.AllMarks.All(m => StateOf(m.Reference) == NotRegistered))
                    {
                        result.LeftoverWithoutManifest++;
                    }
                    else
                    {
                        result.HeldWithoutManifest.Add(new ManifestNeed(null, hash, null, $"deployment {name} is held but has no manifest"));
                        result.HeldWithoutManifestDetails.Add($"{name}  {record.AllMarks.Count()} marks, first: {first.Reference}  [CBS: {StateOf(first.Reference)}]");
                    }
                }
            }
        }

        using (var components = hive.OpenComponents() ?? throw new InvalidOperationException(@"The COMPONENTS hive has no DerivedData\Components key."))
        {
            foreach (var name in components.GetSubKeyNames())
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.Components++;
                if (!catalog.Contains(name))
                {
                    result.ComponentsWithoutManifest.Add(new ManifestNeed(name, null, null, "the component record has no manifest"));
                }
            }
        }

        return result;
    }
}

public sealed class LanguagePacksCheck : CheckBase
{
    private const string LxpPrefix = "Microsoft.LanguageExperiencePack";
    private const string LanguagePackPrefix = "Microsoft-Windows-Client-LanguagePack-Package~";

    public override string Id => "lang.half-installed";

    public override string Title => "Half installed display languages";

    public override string Description => "Finds language experience packs (the Store part of a display language) without the language pack itself. Windows Update then tries to finish the language with every update, which is a common way for updates to start failing.";

    public override CheckCategory Category => CheckCategory.Languages;

    public override async Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        RequireAdmin();
        progress.Report("Listing language experience packs");
        var lxps = await PowerShellRunner.RunJsonAsync(
            context,
            $"Get-AppxPackage -AllUsers -Name '{LxpPrefix}*' | Select-Object Name, PackageFullName",
            cancellationToken).ConfigureAwait(false);

        var findings = new List<Finding>();
        if (lxps.Count == 0)
        {
            return findings;
        }

        // The package identity's fourth part is the culture: ...~amd64~sv-SE~10.0.26100.1.
        var installed = context.Cbs
            .GetPackages(n => n.StartsWith(LanguagePackPrefix, StringComparison.OrdinalIgnoreCase))
            .Where(p => p.State is PackageStates.Installed or PackageStates.Permanent)
            .Select(p => p.Name.Split('~'))
            .Where(parts => parts.Length > 3)
            .Select(parts => parts[3])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The language Windows runs in never counts, whatever its packages look like.
        var protectedCultures = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CultureInfo.InstalledUICulture.Name, CultureInfo.CurrentUICulture.Name };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lxp in lxps)
        {
            var name = PowerShellRunner.Text(lxp, "Name");
            var fullName = PowerShellRunner.Text(lxp, "PackageFullName");
            if (name is null || fullName is null || !seen.Add(fullName) || name.Length <= LxpPrefix.Length)
            {
                continue;
            }

            var culture = name[LxpPrefix.Length..];
            if (installed.Contains(culture) || protectedCultures.Contains(culture))
            {
                continue;
            }

            var display = culture;
            try
            {
                display = $"{CultureInfo.GetCultureInfo(culture).EnglishName} ({culture})";
            }
            catch (CultureNotFoundException)
            {
                // The culture code alone still says which language it is.
            }

            findings.Add(Make(
                culture,
                Severity.Warning,
                $"{display} is only half installed",
                "Its language experience pack is installed but the language pack isn't. Windows Update keeps trying to add the language pack with each update, and when that fails it takes the update down with it. Removing the experience pack stops that; the language can be added again properly from Settings.",
                [$"Package: {fullName}", $"Language pack installed: no"],
                FixIds.RemoveLanguageExperiencePack,
                new LanguagePackRemoval(fullName, culture)));
        }

        return findings;
    }
}
