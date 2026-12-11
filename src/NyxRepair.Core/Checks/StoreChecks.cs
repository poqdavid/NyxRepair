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

    public override string Title => Strings.Checks.Records.Title;

    public override string Description => Strings.Checks.Records.Description;

    public override CheckCategory Category => CheckCategory.ComponentStore;

    public override async Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        RequireAdmin();
        RequireServicingIdle(context);
        progress.Report(Strings.Checks.Records.Progress.Manifests);
        var catalog = await Task.Run(() => ManifestCatalog.Load(context.Paths, cancellationToken), cancellationToken).ConfigureAwait(false);
        progress.Report(Strings.Checks.Records.Progress.Records);
        var scan = await Task.Run(() => Scan(context, catalog, cancellationToken), cancellationToken).ConfigureAwait(false);

        var findings = new List<Finding>();
        var counts = Strings.Checks.Records.Counts(scan.Deployments, scan.Components, catalog.Count);

        if (scan.StagedWithoutHold.Count > 0)
        {
            findings.Add(Make(
                "staged-without-hold",
                Severity.Error,
                Strings.Checks.Records.StagedWithoutHold.Title(scan.StagedWithoutHold.Count),
                Strings.Checks.Records.StagedWithoutHold.Summary,
                Limit(scan.StagedWithoutHold.Select(r => $"{r.DeploymentKey}  {r.Reference}  [CBS: {scan.StateOf(r.Reference)}]")).Prepend(counts),
                FixIds.HoldRecords,
                scan.StagedWithoutHold));
        }

        if (scan.HeldWithoutManifest.Count > 0)
        {
            findings.Add(Make(
                "held-without-manifest",
                Severity.Error,
                Strings.Checks.Records.HeldWithoutManifest.Title(scan.HeldWithoutManifest.Count),
                Strings.Checks.Records.HeldWithoutManifest.Summary,
                Limit(scan.HeldWithoutManifestDetails).Prepend(counts),
                FixIds.RestoreManifests,
                scan.HeldWithoutManifest));
        }

        if (scan.ComponentsWithoutManifest.Count > 0)
        {
            findings.Add(Make(
                "component-without-manifest",
                Severity.Warning,
                Strings.Checks.Records.ComponentWithoutManifest.Title(scan.ComponentsWithoutManifest.Count),
                Strings.Checks.Records.ComponentWithoutManifest.Summary,
                Limit(scan.ComponentsWithoutManifest.Select(n => n.Name!)).Prepend(counts),
                FixIds.RestoreManifests,
                scan.ComponentsWithoutManifest));
        }

        if (scan.HoldWithoutStaged.Count > 0)
        {
            var byState = scan.HoldWithoutStaged
                .GroupBy(h => h.State)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => Strings.Checks.Records.HoldWithoutStaged.ByState(g.Key, g.Count()));
            findings.Add(Make(
                "hold-without-staged",
                Severity.Warning,
                Strings.Checks.Records.HoldWithoutStaged.Title(scan.HoldWithoutStaged.Count),
                Strings.Checks.Records.HoldWithoutStaged.Summary,
                byState.Concat(Limit(scan.HoldWithoutStaged.Select(h => h.Line)))));
        }

        var leftovers = scan.LeftoverHolds + scan.LeftoverStaged + scan.LeftoverWithoutManifest;
        if (leftovers > 0)
        {
            findings.Add(Make(
                "leftovers",
                Severity.Info,
                Strings.Checks.Records.Leftovers.Title(leftovers),
                Strings.Checks.Records.Leftovers.Summary,
                [
                    Strings.Checks.Records.Leftovers.Holds(scan.LeftoverHolds),
                    Strings.Checks.Records.Leftovers.Staged(scan.LeftoverStaged),
                    Strings.Checks.Records.Leftovers.Manifests(scan.LeftoverWithoutManifest),
                ]));
        }

        return findings;
    }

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
        using (var deployments = hive.OpenDeployments() ?? throw new InvalidOperationException(Strings.Checks.Records.NoDeploymentsKey))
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
                        result.HeldWithoutManifestDetails.Add(Strings.Checks.Records.HeldWithoutManifest.Line(name, record.AllMarks.Count(), first.Reference, StateOf(first.Reference)));
                    }
                }
            }
        }

        using (var components = hive.OpenComponents() ?? throw new InvalidOperationException(Strings.Checks.Records.NoComponentsKey))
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
