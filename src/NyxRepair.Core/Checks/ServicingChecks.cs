namespace NyxRepair.Core.Checks;

public sealed class ReofferFlagsCheck : CheckBase
{
    public override string Id => "cbs.reoffer";

    public override string Title => "Cumulative update reinstall flags";

    public override string Description => "CBS sets LCUReoffer after a feature or language is added, so the next install of the current cumulative update brings it up to date. A reinstall that keeps failing leaves the flag set and the update offered again and again.";

    public override CheckCategory Category => CheckCategory.ComponentStore;

    public override Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var findings = new List<Finding>();
        foreach (var name in new[] { "LCUReoffer", "DeepReoffer" })
        {
            var value = context.Cbs.GetFlag(name);
            if (value is null or 0)
            {
                continue;
            }

            findings.Add(Make(
                name,
                Severity.Info,
                $"{name} is set: Windows will reinstall the current cumulative update",
                "That is normal right after adding a feature or language. If the reinstall keeps failing, fix what the other checks find first; clearing the flag stops the reinstall but leaves the added parts on their base version until the next update.",
                [$@"HKLM\{CbsRegistry.RootKey}\{name} = {value}"],
                FixIds.ClearReoffer,
                new ReofferFlag(name)));
        }

        return Result(findings);
    }
}

public sealed class PackageStatesCheck : CheckBase
{
    private static readonly int[] Unfinished =
    [
        PackageStates.UninstallPending,
        PackageStates.Resolving,
        PackageStates.Staging,
        PackageStates.InstallPending,
        PackageStates.PartiallyInstalled,
    ];

    public override string Id => "cbs.packages";

    public override string Title => "Packages left half done";

    public override string Description => "Lists servicing packages stuck between states (install or uninstall pending, partially installed) and packages whose last operation failed. Packages of Features on Demand and optional features stuck part way are left to Half installed Windows parts, which names them and can fix them.";

    public override CheckCategory Category => CheckCategory.ComponentStore;

    public override async Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var findings = new List<Finding>();
        var packages = context.Cbs.GetPackages();
        var restartPending = context.Cbs.HasSubKey("RebootPending");
        var unfinished = packages.Where(p => Unfinished.Contains(p.State)).ToList();
        var explained = await ExplainedElsewhereAsync(context, unfinished, cancellationToken).ConfigureAwait(false);

        foreach (var group in unfinished.Where(p => !explained.Contains(p.Name)).GroupBy(p => p.State).OrderBy(g => g.Key))
        {
            var pending = group.Key is PackageStates.InstallPending or PackageStates.UninstallPending;
            var name = PackageStates.Name(group.Key);
            findings.Add(Make(
                name,
                pending && restartPending ? Severity.Info : Severity.Warning,
                $"{group.Count()} package{(group.Count() == 1 ? " is" : "s are")} {name.ToLowerInvariant()}",
                pending && restartPending
                    ? "A restart is pending and should finish these. Restart, then scan again."
                    : "These should have finished. A restart usually settles pending ones; partially installed ones are often what the next update trips over.",
                Limit(group.Select(p => p.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))));
        }

        var failed = packages
            .Where(p => p.LastError is { } e && e != 0 && !Unfinished.Contains(p.State))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (failed.Count > 0)
        {
            findings.Add(Make(
                "last-error",
                Severity.Info,
                $"{failed.Count} package{(failed.Count == 1 ? "" : "s")} recorded a failed last operation",
                "CBS keeps the error of the last thing it tried on each package. Many are old and later retries worked, so these are clues rather than faults.",
                Limit(failed.Select(p => $"{p.Name}  [{p.StateName}]  {ErrorCatalog.Describe(p.LastError!.Value)}"))));
        }

        return findings;
    }

    /// <summary>
    /// Packages of Features on Demand and optional features stuck part way, which Half
    /// installed Windows parts reports by their own names with a fix.
    /// </summary>
    private static async Task<HashSet<string>> ExplainedElsewhereAsync(RepairContext context, List<CbsPackage> unfinished, CancellationToken cancellationToken)
    {
        var candidates = unfinished
            .Where(p => p.State is PackageStates.InstallPending or PackageStates.UninstallPending or PackageStates.PartiallyInstalled)
            .Select(p => p.Name)
            .ToList();
        if (candidates.Count == 0 || !Privileges.IsElevated())
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var explained = await WindowsPartsCheck.ExplainedPackagesAsync(candidates, cancellationToken).ConfigureAwait(false);
            context.Log.Debug("{Count} half done package(s) left to Half installed Windows parts", explained.Count);
            return explained;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Listing a package twice beats not listing it at all.
            context.Log.Debug(ex, "Could not ask DISM which half done packages are features");
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}

public sealed partial class FailedTransactionCheck : CheckBase
{
    public override string Id => "cbs.failed-transaction";

    public override string Title => "Last component store transaction";

    public override string Description => "Reads the last list of operations CBS handed to CSI from the CBS logs. If that commit failed, every operation is compared with the component store's records to find hold records that are missing (the 0x800736b3 kind of failure).";

    public override CheckCategory Category => CheckCategory.ServicingLogs;

    public override async Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        RequireAdmin();
        RequireServicingIdle(context);
        var logs = await CbsLogFilesAsync(context, cancellationToken).ConfigureAwait(false);

        CsiTransaction? transaction = null;
        foreach (var log in logs)
        {
            progress.Report($"Reading {Path.GetFileName(log)}");
            transaction = await Task.Run(() => CsiTransactionParser.ReadLast(CbsLogs.ReadLines(log), log), cancellationToken).ConfigureAwait(false);
            if (transaction is not null)
            {
                break;
            }
        }

        var findings = new List<Finding>();
        if (transaction is null || !transaction.Failed)
        {
            return findings;
        }

        var details = Describe(transaction);
        var status = StatusPattern().Match(transaction.FailureLine ?? "");
        var error = status.Success ? ErrorCatalog.FindByName(status.Value) : null;
        if (!transaction.Complete)
        {
            findings.Add(Make(
                "incomplete",
                Severity.Warning,
                "The last component store transaction failed",
                "Its operation list couldn't be read completely, so the records can't be compared safely. Collect the logs and look at the failure line.",
                details));
            return findings;
        }

        progress.Report("Comparing the operations with the component store records");
        var analysis = await Task.Run(() => Analyze(context, transaction, cancellationToken), cancellationToken).ConfigureAwait(false);
        details.Add($"Operations checked against the records: {analysis.Checked}");

        if (analysis.Repairs.Count == 0 && analysis.Unfixable.Count == 0 && analysis.NotFound.Count == 0)
        {
            findings.Add(Make(
                "failed",
                Severity.Warning,
                "The last component store transaction failed",
                (error?.Meaning ?? "CSI refused one of the operations.") + " The hold records it works on are all in place, so the cause is elsewhere: see the other checks and the failure line.",
                details));
            return findings;
        }

        details.AddRange(analysis.Repairs.Select(r => $"Missing {r.MissingValueName} on {r.DeploymentKey}, twin {r.TwinValueName} is there ({r.Reference})"));
        details.AddRange(analysis.Unfixable.Select(u => $"Missing with nothing to copy from: {u}"));
        details.AddRange(analysis.NotFound.Select(n => $"No deployment record found: {n}"));

        var fixable = analysis.Unfixable.Count == 0 && analysis.NotFound.Count == 0;
        findings.Add(Make(
            "holds",
            Severity.Error,
            $"The last update failed on {analysis.Repairs.Count + analysis.Unfixable.Count + analysis.NotFound.Count} missing deployment record{(analysis.Repairs.Count + analysis.Unfixable.Count + analysis.NotFound.Count == 1 ? "" : "s")}",
            fixable
                ? "CSI was asked to release holds it has no record of (\"was not pinned by this installer\"). Each missing record has its twin on the same deployment, so it can be put back as an exact copy. Retry the update straight after."
                : "CSI was asked to release holds it has no record of. Some of them have nothing to rebuild them from, so restoring only the others would still leave the update failing. Nothing is offered as a fix; collect the logs.",
            Limit(details),
            fixable ? FixIds.HoldRecords : null,
            fixable ? analysis.Repairs : null));
        return findings;
    }

    private static List<string> Describe(CsiTransaction transaction)
    {
        var details = new List<string>
        {
            $"Log: {Path.GetFileName(transaction.SourceFile)}{(transaction.Time is { } t ? $", {t:yyyy-MM-dd HH:mm:ss}" : "")}",
            $"Operations read: {transaction.Operations.Count} of {transaction.Expected}",
        };
        if (transaction.FailureLine is { } line)
        {
            details.Add($"Failure: {line}");
        }

        var op = transaction.Operations.FirstOrDefault(o => o.Index == transaction.FailedAtIndex);
        if (op is not null)
        {
            details.Add($"Failed operation: ({op.Index}) {op.Kind} {op.Name} {op.Version} {op.Arch} {op.Culture} for {op.Reference}");
        }

        return details;
    }

    private sealed record Analysis(List<HoldRepair> Repairs, List<string> Unfixable, List<string> NotFound, int Checked);

    private static Analysis Analyze(RepairContext context, CsiTransaction transaction, CancellationToken cancellationToken)
    {
        using var hive = ComponentsHive.OpenRead(context.Log);
        using var deployments = hive.OpenDeployments() ?? throw new InvalidOperationException(@"The COMPONENTS hive has no CanonicalData\Deployments key.");
        var index = DeploymentMarks.IndexByIdentity(deployments, cancellationToken);

        var records = new Dictionary<string, DeploymentRecord?>(StringComparer.Ordinal);
        var repairs = new Dictionary<string, HoldRepair>(StringComparer.Ordinal);
        var unfixable = new List<string>();
        var notFound = new List<string>();
        var checkedCount = 0;

        foreach (var op in transaction.Operations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Removing staged content is an Unpin (the p! hold) and a MarkUnstaged (the s!
            // mark) per package update. Other operations create records, which may not exist yet.
            var need = op.Kind switch
            {
                "Unpin" => "p!",
                "MarkUnstaged" => "s!",
                _ => null,
            };
            if (need is null)
            {
                continue;
            }

            var what = $"({op.Index}) {op.Kind} {op.Name} {op.Version} {op.Culture} for {op.Reference}";
            var key = FindRecordKey(index, op);
            if (key is null)
            {
                notFound.Add(what);
                continue;
            }

            if (!records.TryGetValue(key, out var record))
            {
                record = DeploymentMarks.Read(deployments, key);
                records[key] = record;
            }

            if (record is null)
            {
                notFound.Add(what);
                continue;
            }

            checkedCount++;
            if (record.Find(need, op.Reference) is not null)
            {
                continue;
            }

            var twin = record.Find(need == "p!" ? "s!" : "p!", op.Reference);
            if (twin is null)
            {
                unfixable.Add($"{what}  [{key}]");
                continue;
            }

            var missing = need + twin.Suffix;
            repairs.TryAdd($"{key}|{missing}", new HoldRepair(key, missing, twin.ValueName, op.Reference));
        }

        return new Analysis(repairs.Values.ToList(), unfixable, notFound, checkedCount);
    }

    internal static string? FindRecordKey(IReadOnlyDictionary<string, string> index, CsiOperation op)
    {
        // WOW64 parts are logged as "Host=amd64 Guest=x86" and recorded as wow64. A guest on
        // another host may be recorded under another name, so every likely one is tried;
        // the identity must still match exactly, so a wrong guess finds nothing.
        var archs = GuestPattern().IsMatch(op.Arch)
            ? ComponentNames.StoreArchCandidates(op.Arch).Concat(new[] { GuestPattern().Match(op.Arch).Groups[1].Value }).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string> { op.Arch };
        foreach (var arch in archs)
        {
            if (index.TryGetValue(DeploymentIdentity.KeyOf(op.Name, op.Version, arch, op.Culture), out var key))
            {
                return key;
            }
        }

        return null;
    }

    [GeneratedRegex(@"\b(?:STATUS|ERROR)_[A-Z0-9_]+")]
    private static partial Regex StatusPattern();

    [GeneratedRegex(@"^Host=\S+ Guest=(\S+)$")]
    private static partial Regex GuestPattern();
}

public sealed class HydrationFailuresCheck : CheckBase
{
    public override string Id => "cbs.hydration";

    public override string Title => "Files CBS couldn't build (0x800f0993)";

    public override string Description => "Finds \"Could not find a path to hydrate\" failures in the CBS logs: files the update ships as a delta from the checkpoint version, where WinSxS has no checkpoint copy to apply it to.";

    public override CheckCategory Category => CheckCategory.ServicingLogs;

    public override async Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        RequireAdmin();
        var logs = await CbsLogFilesAsync(context, cancellationToken).ConfigureAwait(false);
        var failures = new Dictionary<string, HydrationFailure>(StringComparer.OrdinalIgnoreCase);
        foreach (var log in logs)
        {
            progress.Report($"Reading {Path.GetFileName(log)}");
            await Task.Run(() => HydrationLogParser.Parse(CbsLogs.ReadLines(log), Path.GetFileName(log), failures), cancellationToken).ConfigureAwait(false);
        }

        var findings = new List<Finding>();
        if (failures.Count == 0)
        {
            return findings;
        }

        var checkpoint = context.Cbs.GetCheckpointComponentVersion();
        foreach (var failure in failures.Values.OrderByDescending(f => f.LastSeen))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tried = failure.Tried.Select(t => Keyform.TryParse(t)).OfType<Keyform>().ToList();
            var details = new List<string>
            {
                $"File: {failure.File}",
                $"Building: {failure.ComponentName} {failure.Version} ({failure.Arch})",
                $"CBS tried: {string.Join(", ", failure.Tried)}",
                $"Last seen: {failure.LastSeen:yyyy-MM-dd HH:mm:ss} in {failure.LastLog} ({failure.Count} time{(failure.Count == 1 ? "" : "s")})",
            };

            if (tried.Count > 0 && IsBuiltNow(context, tried[0], failure))
            {
                continue;
            }

            // Without a staged checkpoint, the newest version CBS tried is the one it wanted.
            var target = checkpoint is not null
                ? tried.FirstOrDefault(k => k.VersionText == checkpoint)
                : tried.OrderByDescending(k => k.Version).FirstOrDefault();
            var key = $"{failure.File}|{string.Join(",", failure.Tried.Order(StringComparer.OrdinalIgnoreCase))}";

            if (target is null)
            {
                findings.Add(Make(
                    key,
                    Severity.Error,
                    $"CBS couldn't build {failure.File}",
                    checkpoint is null
                        ? "None of the versions CBS tried names the copy it needs, so there is nothing to rebuild here."
                        : $"None of the versions CBS tried is the checkpoint ({checkpoint}), so there is nothing to rebuild here.",
                    details));
                continue;
            }

            var folder = Path.Combine(context.Paths.WinSxS, target.Name);
            details.Add(Directory.Exists(folder)
                ? File.Exists(Path.Combine(folder, failure.File)) ? $"WinSxS has {target.Name}\\{failure.File}, but CBS still couldn't use it" : $"WinSxS has the folder {target.Name}, without the file"
                : $"WinSxS has no {target.Name} folder");

            findings.Add(Make(
                key,
                Severity.Error,
                $"CBS couldn't build {failure.File}",
                $"The update ships this file as a change from the {target.VersionText} copy, and WinSxS has no usable {target.VersionText} copy. It can be rebuilt from an older copy in WinSxS plus the checkpoint package's own delta, which proves the result by its hash.",
                details,
                FixIds.CheckpointBase,
                new HydrationTarget(target.Name, failure.File)));
        }

        return findings;
    }

    /// <summary>When the version CBS was building is in WinSxS with the file, a later run got there.</summary>
    private static bool IsBuiltNow(RepairContext context, Keyform tried, HydrationFailure failure)
    {
        try
        {
            return ComponentNames.FoldersStartingWith(context.Paths.WinSxS, $"{tried.Prefix}{failure.Version}_{tried.Culture}_")
                .Any(d => File.Exists(Path.Combine(d, failure.File)));
        }
        catch (Exception)
        {
            return false;
        }
    }
}

public sealed partial class MissingComponentsCheck : CheckBase
{
    public override string Id => "cbs.missing-manifests";

    public override string Title => "Components CBS couldn't find (0x800f081f)";

    public override string Description => "Finds \"Could not find ... in package\" errors in the CBS logs and checks whether WinSxS\\Manifests still lacks those components.";

    public override CheckCategory Category => CheckCategory.ServicingLogs;

    public override async Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        RequireAdmin();
        var logs = await CbsLogFilesAsync(context, cancellationToken).ConfigureAwait(false);
        var missing = new Dictionary<string, (string Identity, IReadOnlyList<string> Prefixes, DateTime? Last)>(StringComparer.OrdinalIgnoreCase);
        foreach (var log in logs)
        {
            progress.Report($"Reading {Path.GetFileName(log)}");
            await Task.Run(
                () =>
                {
                    foreach (var line in CbsLogs.ReadLines(log))
                    {
                        if (!line.Contains("Could not find ", StringComparison.Ordinal) || !line.Contains(" in package", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        var m = NotFoundPattern().Match(line);
                        if (!m.Success)
                        {
                            continue;
                        }

                        var culture = m.Groups["culture"].Success ? m.Groups["culture"].Value : "neutral";
                        var prefixes = ComponentNames.KeyformPrefixes(m.Groups["name"].Value, m.Groups["arch"].Value, m.Groups["version"].Value, culture);
                        var identity = $"{m.Groups["name"].Value} {m.Groups["version"].Value} {m.Groups["arch"].Value} {culture}";
                        var when = CbsLogs.LineTime(line);
                        if (!missing.TryGetValue(prefixes[0], out var seen) || when > seen.Last)
                        {
                            missing[prefixes[0]] = (identity, prefixes, when);
                        }
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }

        var findings = new List<Finding>();
        if (missing.Count == 0)
        {
            return findings;
        }

        progress.Report("Checking WinSxS\\Manifests");
        var catalog = await Task.Run(() => ManifestCatalog.Load(context.Paths, cancellationToken), cancellationToken).ConfigureAwait(false);
        var still = missing.Values
            .Where(m => m.Prefixes.All(prefix => catalog.FindByPrefix(prefix) is null))
            .OrderBy(m => m.Identity, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (still.Count == 0)
        {
            return findings;
        }

        var newest = still.Max(m => m.Last);
        findings.Add(Make(
            "missing",
            Severity.Warning,
            $"CBS couldn't find {still.Count} component{(still.Count == 1 ? "" : "s")} it needed, and WinSxS still lacks {(still.Count == 1 ? "it" : "them")}",
            "An update or feature install needed these manifests and found them neither in the store nor in its download (0x800f081f). They can be put back from a source that has them: the update's own package, or an install image of the same build. Do it right before retrying the install, because cleanup removes manifests nothing holds yet.",
            Limit(still.Select(m => $"{m.Identity}  ({m.Prefixes[0]}*)").Prepend($"Last logged: {newest:yyyy-MM-dd HH:mm:ss}")),
            FixIds.RestoreManifests,
            still.Select(m => new ManifestNeed(null, null, m.Prefixes, $"CBS couldn't find {m.Identity}")).ToList()));
        return findings;
    }

    [GeneratedRegex(@"Could not find (?<name>[^,]+), version (?<version>[\d.]+), arch (?<arch>[^,]+), (?:culture \[l:\d+\]'(?<culture>[^']*)', )?(?:nonSxS, )?pkt \{l:8 b:31bf3856ad364e35\} in package")]
    private static partial Regex NotFoundPattern();
}

public sealed partial class CbsErrorsCheck : CheckBase
{
    private const int Days = 7;
    private const int MaxCodes = 8;

    public override string Id => "cbs.errors";

    public override string Title => "Errors in the CBS logs";

    public override string Description => $"Counts the error codes CBS and CSI logged in the last {Days} days and explains the ones it knows.";

    public override CheckCategory Category => CheckCategory.ServicingLogs;

    public override async Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        RequireAdmin();
        var logs = await CbsLogFilesAsync(context, cancellationToken).ConfigureAwait(false);
        var since = DateTime.Now.AddDays(-Days);
        var codes = new Dictionary<uint, (int Count, DateTime Last, string Line)>();
        foreach (var log in logs)
        {
            progress.Report($"Reading {Path.GetFileName(log)}");
            await Task.Run(
                () =>
                {
                    foreach (var line in CbsLogs.ReadLines(log))
                    {
                        // The level sits right after the time, so Info lines are skipped without a regex.
                        if (line.Length < 40 || line.IndexOf(", Error ", StringComparison.Ordinal) != 19)
                        {
                            continue;
                        }

                        var when = CbsLogs.LineTime(line);
                        if (when is null || when < since)
                        {
                            continue;
                        }

                        var m = HresultPattern().Match(line);
                        if (!m.Success)
                        {
                            m = SxsCodePattern().Match(line);
                        }

                        if (!m.Success || !uint.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code) || code == 0)
                        {
                            continue;
                        }

                        codes[code] = codes.TryGetValue(code, out var seen)
                            ? (seen.Count + 1, when.Value > seen.Last ? when.Value : seen.Last, when.Value > seen.Last ? line : seen.Line)
                            : (1, when.Value, line);
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }

        var findings = new List<Finding>();
        foreach (var (code, seen) in codes.OrderByDescending(c => c.Value.Last).Take(MaxCodes))
        {
            var info = ErrorCatalog.Find(code);
            var line = seen.Line.Length > 400 ? seen.Line[..400] + "..." : seen.Line;
            var details = new List<string> { $"Last: {seen.Last:yyyy-MM-dd HH:mm:ss}", line };
            if (info?.Hint is { } hint)
            {
                details.Add($"What helps: {hint}");
            }

            findings.Add(Make(
                $"0x{code:X8}",
                Severity.Info,
                $"CBS logged {(info is null ? $"0x{code:X8}" : $"0x{code:X8} ({info.Name})")} {seen.Count} time{(seen.Count == 1 ? "" : "s")}",
                info?.Meaning ?? "Not an error this tool knows. CBS logs many errors it recovers from, so this is a clue rather than a fault.",
                details));
        }

        return findings;
    }

    // CBS writes "[HRESULT = 0x800f0993 - ...]".
    [GeneratedRegex(@"HRESULT = 0x([0-9A-Fa-f]{8})")]
    private static partial Regex HresultPattern();

    // SXS writes "...: 800f081f [Error,Facility=...".
    [GeneratedRegex(@"\b([0-9A-Fa-f]{8}) \[Error,Facility")]
    private static partial Regex SxsCodePattern();
}
