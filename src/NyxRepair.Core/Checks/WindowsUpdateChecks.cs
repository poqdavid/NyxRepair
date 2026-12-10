using System.Diagnostics.Eventing.Reader;

namespace NyxRepair.Core.Checks;

public sealed class UpdateServicesCheck : CheckBase
{
    // The Windows 11 defaults. Only "disabled" is treated as a problem: other start types
    // are tuned by OEM images and policies and all still let updates run.
    private static readonly (string Name, string Display, int Start, bool Delayed, Severity WhenDisabled)[] Defaults =
    [
        ("wuauserv", "Windows Update", 3, false, Severity.Error),
        ("BITS", "Background Intelligent Transfer Service", 3, false, Severity.Error),
        ("CryptSvc", "Cryptographic Services", 2, false, Severity.Error),
        ("TrustedInstaller", "Windows Modules Installer", 3, false, Severity.Error),
        ("UsoSvc", "Update Orchestrator Service", 2, true, Severity.Error),
        ("DoSvc", "Delivery Optimization", 2, true, Severity.Error),
        ("msiserver", "Windows Installer", 3, false, Severity.Warning),
    ];

    public override string Id => "wu.services";

    public override string Title => "Update services";

    public override string Description => "Checks that the services Windows Update and servicing depend on exist and aren't disabled, which tweak and debloat tools often do.";

    public override CheckCategory Category => CheckCategory.WindowsUpdate;

    public override Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var findings = new List<Finding>();
        foreach (var (name, display, start, delayed, severity) in Defaults)
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
            if (key is null)
            {
                findings.Add(Make(
                    $"{name}:missing",
                    Severity.Error,
                    $"{display} ({name}) is not installed",
                    "The service's registry key is gone, so nothing that needs it can start. A repair install of Windows (keeping files and apps) restores it."));
                continue;
            }

            var current = (int)(CbsRegistry.ReadDword(key, "Start") ?? 3);
            if (current != 4)
            {
                continue;
            }

            findings.Add(Make(
                $"{name}:disabled",
                severity,
                $"{display} ({name}) is disabled",
                $"Updates that need it fail, often with 0x80070422. Its Windows default is {ServiceDefault.StartName(start)}{(delayed ? " (delayed start)" : "")}.",
                fixId: FixIds.ServiceStart,
                fixData: new ServiceDefault(name, display, start, delayed, current)));
        }

        return Result(findings);
    }
}

public sealed class UpdateHistoryCheck : CheckBase
{
    private const string LogName = "Microsoft-Windows-WindowsUpdateClient/Operational";
    private const int Days = 30;

    public override string Id => "wu.history";

    public override string Title => "Recent update failures";

    public override string Description => $"Reads the Windows Update event log for installs that failed in the last {Days} days and haven't succeeded since, and explains the error codes.";

    public override CheckCategory Category => CheckCategory.WindowsUpdate;

    public override Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var failures = new Dictionary<string, (DateTime Last, uint? Code, int Count)>(StringComparer.OrdinalIgnoreCase);
        var successes = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        var milliseconds = (long)TimeSpan.FromDays(Days).TotalMilliseconds;
        var query = new EventLogQuery(LogName, PathType.LogName, $"*[System[(EventID=19 or EventID=20) and TimeCreated[timediff(@SystemTime) <= {milliseconds}]]]");
        try
        {
            using var reader = new EventLogReader(query);
            for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
            {
                using (record)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var when = record.TimeCreated ?? DateTime.MinValue;
                    var values = record.Properties.Select(p => p.Value).ToList();
                    var title = values.OfType<string>().FirstOrDefault(v => IsTitle(v));
                    if (string.IsNullOrWhiteSpace(title))
                    {
                        continue;
                    }

                    if (record.Id == 19)
                    {
                        if (!successes.TryGetValue(title, out var seen) || when > seen)
                        {
                            successes[title] = when;
                        }

                        continue;
                    }

                    var code = ErrorCode(values);
                    if (failures.TryGetValue(title, out var existing))
                    {
                        failures[title] = when > existing.Last ? (when, code ?? existing.Code, existing.Count + 1) : (existing.Last, existing.Code ?? code, existing.Count + 1);
                    }
                    else
                    {
                        failures[title] = (when, code, 1);
                    }
                }
            }
        }
        catch (EventLogNotFoundException)
        {
            throw new CheckSkippedException($"The {LogName} log doesn't exist on this PC.");
        }

        var findings = new List<Finding>();
        foreach (var (title, failure) in failures.OrderByDescending(f => f.Value.Last))
        {
            // An update that installed after its last failure is done; retries that failed
            // first and then worked are normal.
            if (successes.TryGetValue(title, out var succeeded) && succeeded > failure.Last)
            {
                continue;
            }

            var info = failure.Code is { } c ? ErrorCatalog.Find(c) : null;
            var details = new List<string>
            {
                $"Last failure: {failure.Last:yyyy-MM-dd HH:mm} ({failure.Count} failed attempt{(failure.Count == 1 ? "" : "s")} in {Days} days)",
            };
            if (failure.Code is { } code)
            {
                details.Add($"Error: {ErrorCatalog.Describe(code)}");
            }

            if (info?.Hint is { } hint)
            {
                details.Add($"What helps: {hint}");
            }

            findings.Add(Make(
                title,
                Severity.Warning,
                $"Failed to install: {title}",
                info is null ? "Windows Update reported this install as failed and it hasn't installed since. The component store checks below often show why." : info.Meaning,
                details));
        }

        return Result(findings);
    }

    private static bool IsTitle(string value) =>
        value.Length > 8 && !value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && !Guid.TryParse(value, out _);

    private static uint? ErrorCode(IReadOnlyList<object?> values)
    {
        foreach (var value in values)
        {
            switch (value)
            {
                case string text when ErrorCatalog.TryParse(text) is { } parsed:
                    return parsed;
                case int number when number != 0:
                    return unchecked((uint)number);
                case uint number when number != 0:
                    return number;
                case long number when number != 0:
                    return unchecked((uint)number);
            }
        }

        return null;
    }
}

public sealed class UpdatePoliciesCheck : CheckBase
{
    private const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";

    public override string Id => "wu.policies";

    public override string Title => "Update policies and pauses";

    public override string Description => "Reports group policies and settings that keep updates away from this PC: a WSUS server, blocked Windows Update access, turned off automatic updates, a pause.";

    public override CheckCategory Category => CheckCategory.WindowsUpdate;

    public override Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var findings = new List<Finding>();
        using var policies = Registry.LocalMachine.OpenSubKey(PolicyKey);
        using var au = Registry.LocalMachine.OpenSubKey(PolicyKey + @"\AU");

        if (au is not null && CbsRegistry.ReadDword(au, "UseWUServer") == 1)
        {
            var server = policies?.GetValue("WUServer") as string ?? "(no server set)";
            findings.Add(Make(
                "wsus",
                Severity.Warning,
                "Updates come from a WSUS server",
                "A policy points Windows Update at an update server instead of Microsoft. On a home PC that is usually left over from a tweak tool, and updates and optional features then fail to download.",
                [$"WUServer: {server}", $@"Policy key: HKLM\{PolicyKey}"]));
        }

        if (policies is not null && CbsRegistry.ReadDword(policies, "DoNotConnectToWindowsUpdateInternetLocations") == 1)
        {
            findings.Add(Make(
                "no-internet-locations",
                Severity.Warning,
                "Windows Update may not contact Microsoft's servers",
                "DoNotConnectToWindowsUpdateInternetLocations is set, so features, languages and repairs can't download what they need.",
                [$@"HKLM\{PolicyKey}\DoNotConnectToWindowsUpdateInternetLocations = 1"]));
        }

        if (policies is not null && CbsRegistry.ReadDword(policies, "DisableWindowsUpdateAccess") == 1)
        {
            findings.Add(Make(
                "access-disabled",
                Severity.Warning,
                "Access to Windows Update is turned off by policy",
                "DisableWindowsUpdateAccess is set, which removes Windows Update from Settings.",
                [$@"HKLM\{PolicyKey}\DisableWindowsUpdateAccess = 1"]));
        }

        if (au is not null && CbsRegistry.ReadDword(au, "NoAutoUpdate") == 1)
        {
            findings.Add(Make(
                "no-auto-update",
                Severity.Info,
                "Automatic updates are turned off by policy",
                "Updates only install when started by hand.",
                [$@"HKLM\{PolicyKey}\AU\NoAutoUpdate = 1"]));
        }

        if (policies?.GetValue("TargetReleaseVersionInfo") is string target && CbsRegistry.ReadDword(policies, "TargetReleaseVersion") == 1)
        {
            findings.Add(Make(
                "target-release",
                Severity.Info,
                $"Feature updates are held at {target}",
                "A policy keeps this PC on a chosen Windows version.",
                [$@"HKLM\{PolicyKey}\TargetReleaseVersionInfo = {target}"]));
        }

        using (var servicing = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Servicing"))
        {
            if (servicing?.GetValue("LocalSourcePath") is string source && source.Length > 0)
            {
                var direct = CbsRegistry.ReadDword(servicing, "RepairContentServerSource") == 2;
                findings.Add(Make(
                    "repair-source",
                    Severity.Info,
                    "A repair source is set by policy",
                    direct
                        ? "Repairs and optional features look in this source and then Windows Update."
                        : "Repairs and optional features look in this source. If it is gone or doesn't match this build, they fail with 0x800f081f.",
                    [$"LocalSourcePath: {source}", $"Contact Windows Update directly: {(direct ? "yes" : "no")}"]));
            }
        }

        using (var ux = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings"))
        {
            if (ux?.GetValue("PauseUpdatesExpiryTime") is string expiry
                && DateTime.TryParse(expiry, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var until)
                && until > DateTime.UtcNow)
            {
                findings.Add(Make(
                    "paused",
                    Severity.Info,
                    $"Updates are paused until {until.ToLocalTime():yyyy-MM-dd}",
                    "Nothing installs from Windows Update until then, or until updates are resumed in Settings."));
            }
        }

        return Result(findings);
    }
}
