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

    public override string Title => Strings.Checks.Services.Title;

    public override string Description => Strings.Checks.Services.Description;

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
                    Strings.Checks.Services.Missing.Title(display, name),
                    Strings.Checks.Services.Missing.Summary));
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
                Strings.Checks.Services.Disabled.Title(display, name),
                Strings.Checks.Services.Disabled.Summary(ServiceDefault.StartText(start, delayed)),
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

    public override string Title => Strings.Checks.Failures.Title;

    public override string Description => Strings.Checks.Failures.Description(Days);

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
            throw new CheckSkippedException(Strings.Checks.Failures.NoLog(LogName));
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
                Strings.Checks.Failures.Last(failure.Last.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture), failure.Count, Days),
            };
            if (failure.Code is { } code)
            {
                details.Add(Strings.Checks.Failures.Error(ErrorCatalog.Describe(code)));
            }

            if (info?.Hint is { } hint)
            {
                details.Add(Strings.Checks.Failures.Hint(hint));
            }

            findings.Add(Make(
                title,
                Severity.Warning,
                Strings.Checks.Failures.Failed.Title(title),
                info is null ? Strings.Checks.Failures.Failed.Summary : info.Meaning,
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

    public override string Title => Strings.Checks.Policies.Title;

    public override string Description => Strings.Checks.Policies.Description;

    public override CheckCategory Category => CheckCategory.WindowsUpdate;

    public override Task<IReadOnlyList<Finding>> RunAsync(RepairContext context, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var findings = new List<Finding>();
        using var policies = Registry.LocalMachine.OpenSubKey(PolicyKey);
        using var au = Registry.LocalMachine.OpenSubKey(PolicyKey + @"\AU");

        if (au is not null && CbsRegistry.ReadDword(au, "UseWUServer") == 1)
        {
            var server = policies?.GetValue("WUServer") as string ?? Strings.Checks.Policies.Wsus.NoServer;
            findings.Add(Make(
                "wsus",
                Severity.Warning,
                Strings.Checks.Policies.Wsus.Title,
                Strings.Checks.Policies.Wsus.Summary,
                [$"WUServer: {server}", Strings.Checks.Policies.PolicyKey(PolicyKey)]));
        }

        if (policies is not null && CbsRegistry.ReadDword(policies, "DoNotConnectToWindowsUpdateInternetLocations") == 1)
        {
            findings.Add(Make(
                "no-internet-locations",
                Severity.Warning,
                Strings.Checks.Policies.NoInternet.Title,
                Strings.Checks.Policies.NoInternet.Summary,
                [$@"HKLM\{PolicyKey}\DoNotConnectToWindowsUpdateInternetLocations = 1"]));
        }

        if (policies is not null && CbsRegistry.ReadDword(policies, "DisableWindowsUpdateAccess") == 1)
        {
            findings.Add(Make(
                "access-disabled",
                Severity.Warning,
                Strings.Checks.Policies.NoAccess.Title,
                Strings.Checks.Policies.NoAccess.Summary,
                [$@"HKLM\{PolicyKey}\DisableWindowsUpdateAccess = 1"]));
        }

        if (au is not null && CbsRegistry.ReadDword(au, "NoAutoUpdate") == 1)
        {
            findings.Add(Make(
                "no-auto-update",
                Severity.Info,
                Strings.Checks.Policies.NoAutoUpdate.Title,
                Strings.Checks.Policies.NoAutoUpdate.Summary,
                [$@"HKLM\{PolicyKey}\AU\NoAutoUpdate = 1"]));
        }

        if (policies?.GetValue("TargetReleaseVersionInfo") is string target && CbsRegistry.ReadDword(policies, "TargetReleaseVersion") == 1)
        {
            findings.Add(Make(
                "target-release",
                Severity.Info,
                Strings.Checks.Policies.TargetRelease.Title(target),
                Strings.Checks.Policies.TargetRelease.Summary,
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
                    Strings.Checks.Policies.RepairSource.Title,
                    direct
                        ? Strings.Checks.Policies.RepairSource.ThenWindowsUpdate
                        : Strings.Checks.Policies.RepairSource.Only,
                    [$"LocalSourcePath: {source}", Strings.Checks.Policies.RepairSource.Direct(direct)]));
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
                    Strings.Checks.Policies.Paused.Title((until.ToLocalTime()).ToString("yyyy-MM-dd", CultureInfo.CurrentCulture)),
                    Strings.Checks.Policies.Paused.Summary));
            }
        }

        return Result(findings);
    }
}
