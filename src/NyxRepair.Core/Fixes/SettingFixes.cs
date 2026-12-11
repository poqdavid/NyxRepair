using System.ServiceProcess;

namespace NyxRepair.Core.Fixes;

/// <summary>Registry writes that record the old value, so undo can put it back exactly.</summary>
public static class RegistryChange
{
    public static void SetDword(RepairContext context, JournalEntry entry, string subKey, string name, uint value)
    {
        var before = BackupRegistry.Read(subKey, name);
        BackupRegistry.SetDword(subKey, name, value);
        entry.Actions.Add(new UndoAction
        {
            Kind = UndoKinds.RestoreRegistryValue,
            Path = subKey,
            Name = name,
            ValueKind = before?.Kind.ToString(),
            DataBase64 = before is { } b ? Convert.ToBase64String(b.Data) : null,
        });
        context.Journal.Save(entry);
        context.Log.Information("Set HKLM\\{SubKey}\\{Name} to {Value}", subKey, name, value);
    }
}

public sealed class ClearReofferFix : FixBase
{
    public override string Id => FixIds.ClearReoffer;

    public override string Title => Strings.Fixes.Flags.Title;

    public override string Description => Strings.Fixes.Flags.Description;

    public override FixRisk Risk => FixRisk.Medium;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var names = findings.Items<ReofferFlag>()
            .Select(f => f.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => context.Cbs.GetFlag(n) is { } v && v != 0)
            .ToList();
        if (names.Count == 0)
        {
            return Task.FromResult(Nothing(Strings.Fixes.Flags.AlreadyClear));
        }

        return Task.FromResult(Plan(
            Strings.Fixes.Flags.Summary(Localizer.JoinAnd(names)),
            names.Select(n => Strings.Fixes.Flags.Steps.Set(CbsRegistry.RootKey, n)),
            [Strings.Fixes.Flags.Warning],
            names));
    }

    public override Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var names = StateOf<List<string>>(plan);
        var entry = context.Journal.Begin(Id, Title);
        foreach (var name in names)
        {
            RegistryChange.SetDword(context, entry, CbsRegistry.RootKey, name, 0);
        }

        var stillSet = names.Where(n => context.Cbs.GetFlag(n) is { } v && v != 0).ToList();
        return Task.FromResult(stillSet.Count == 0
            ? Succeeded(Strings.Fixes.Flags.Done(Localizer.JoinAnd(names)), entry)
            : Partly(Strings.Fixes.Flags.NotCleared, entry, stillSet));
    }
}

public sealed class SetReofferTool : FixBase
{
    public override string Id => FixIds.SetReoffer;

    public override string Title => Strings.Fixes.Reoffer.Title;

    public override string Description => Strings.Fixes.Reoffer.Description;

    public override FixRisk Risk => FixRisk.Medium;

    public override bool IsTool => true;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        if (context.Cbs.GetFlag("LCUReoffer") == 1)
        {
            return Task.FromResult(Nothing(Strings.Fixes.Reoffer.AlreadySet));
        }

        return Task.FromResult(Plan(
            Strings.Fixes.Reoffer.Summary,
            [Strings.Fixes.Reoffer.Steps.Set(CbsRegistry.RootKey), Strings.Fixes.Reoffer.Steps.Check],
            [Strings.Fixes.Reoffer.Warning],
            new object()));
    }

    public override Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var entry = context.Journal.Begin(Id, Title);
        RegistryChange.SetDword(context, entry, CbsRegistry.RootKey, "LCUReoffer", 1);
        return Task.FromResult(context.Cbs.GetFlag("LCUReoffer") == 1
            ? Succeeded(Strings.Fixes.Reoffer.Done, entry)
            : Partly(Strings.Fixes.Reoffer.NotSet, entry, []));
    }
}

public sealed class ServiceStartFix : FixBase
{
    public override string Id => FixIds.ServiceStart;

    public override string Title => Strings.Fixes.Services.Title;

    public override string Description => Strings.Fixes.Services.Description;

    public override FixRisk Risk => FixRisk.Low;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var services = findings.Items<ServiceDefault>()
            .DistinctBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Where(s => CurrentStart(s.Name) == 4)
            .ToList();
        if (services.Count == 0)
        {
            return Task.FromResult(Nothing(Strings.Fixes.Services.NoneDisabled));
        }

        return Task.FromResult(Plan(
            Strings.Fixes.Services.Summary(services.Count),
            services.Select(s => Strings.Fixes.Services.Steps.Set(s.DisplayName, s.Name, ServiceDefault.StartText(4), ServiceDefault.StartText(s.DefaultStart, s.DelayedAuto))),
            [Strings.Fixes.Services.Warning],
            services));
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var services = StateOf<List<ServiceDefault>>(plan);
        var entry = context.Journal.Begin(Id, Title);
        var problems = new List<string>();
        foreach (var service in services)
        {
            progress.Report(Strings.Fixes.Services.Progress.Setting(service.Name, service.ScStartMode));
            var result = await context.Processes.RunAsync(context.Paths.SystemTool("sc.exe"), ["config", service.Name, "start=", service.ScStartMode], null, CancellationToken.None).ConfigureAwait(false);
            if (result.Succeeded)
            {
                entry.Actions.Add(new UndoAction { Kind = UndoKinds.SetServiceStart, Path = service.Name, Name = service.Name, Number = service.CurrentStart });
                context.Journal.Save(entry);
            }
            else
            {
                // Some services refuse configuration through the service manager even for
                // admins; their registry key takes the same change with the restore privilege.
                try
                {
                    var key = $@"SYSTEM\CurrentControlSet\Services\{service.Name}";
                    RegistryChange.SetDword(context, entry, key, "Start", (uint)service.DefaultStart);
                    if (service.DelayedAuto)
                    {
                        RegistryChange.SetDword(context, entry, key, "DelayedAutostart", 1);
                    }

                    entry.Notes.Add(Strings.Fixes.Services.ScRefused(service.Name, result.Tail(1)));
                }
                catch (Exception ex)
                {
                    problems.Add($"{service.Name}: {result.Tail(1)} / {ex.Message}");
                    continue;
                }
            }

            context.Log.Success("{Service} set to {StartType}", service.Name, ServiceDefault.StartName(service.DefaultStart));
        }

        context.Journal.Save(entry);
        return problems.Count == 0
            ? Succeeded(Strings.Fixes.Services.Done(services.Count), entry)
            : Partly(Strings.Fixes.Services.Partly(services.Count - problems.Count, services.Count), entry, problems);
    }

    internal static int CurrentStart(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
        return key is null ? -1 : (int)(CbsRegistry.ReadDword(key, "Start") ?? 3);
    }

    internal static string ScMode(int start) => start switch
    {
        2 => "auto",
        3 => "demand",
        4 => "disabled",
        _ => "demand",
    };
}

public sealed class RemoveLanguageExperiencePackFix : FixBase
{
    public override string Id => FixIds.RemoveLanguageExperiencePack;

    public override string Title => Strings.Fixes.LanguagePacks.Title;

    public override string Description => Strings.Fixes.LanguagePacks.Description;

    public override FixRisk Risk => FixRisk.Medium;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var removals = findings.Items<LanguagePackRemoval>().DistinctBy(r => r.PackageFullName, StringComparer.OrdinalIgnoreCase).ToList();
        if (removals.Count == 0)
        {
            return Task.FromResult(Nothing(Strings.Fixes.NothingToRemove));
        }

        return Task.FromResult(Plan(
            Strings.Fixes.LanguagePacks.Summary(removals.Count),
            removals.Select(r => Strings.Fixes.LanguagePacks.Steps.Remove(r.PackageFullName, r.Culture)),
            [
                Strings.Fixes.LanguagePacks.NoUndo,
                Strings.Fixes.LanguagePacks.DisplayLanguage,
            ],
            removals));
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var removals = StateOf<List<LanguagePackRemoval>>(plan);
        var entry = context.Journal.Begin(Id, Title);
        var problems = new List<string>();
        foreach (var removal in removals)
        {
            progress.Report(Strings.Fixes.LanguagePacks.Progress.Removing(removal.PackageFullName));
            var result = await PowerShellRunner.RunAsync(context, $"Remove-AppxPackage -AllUsers -Package {PowerShellRunner.Quote(removal.PackageFullName)}", CancellationToken.None).ConfigureAwait(false);
            if (result.Succeeded)
            {
                entry.Notes.Add(Strings.Fixes.LanguagePacks.Removed(removal.PackageFullName));
                context.Log.Success("Removed {Package}", removal.PackageFullName);
            }
            else
            {
                problems.Add($"{removal.PackageFullName}: {result.Tail(2)}");
            }
        }

        context.Journal.Save(entry);
        return problems.Count == 0
            ? Succeeded(Strings.Fixes.LanguagePacks.Done(removals.Count), entry)
            : Partly(Strings.Fixes.PartlyRemoved(removals.Count - problems.Count, removals.Count), entry, problems);
    }
}

public sealed class ResetUpdateCacheTool : FixBase
{
    private static readonly string[] Services = ["wuauserv", "BITS", "CryptSvc", "DoSvc"];

    public override string Id => FixIds.ResetUpdateCache;

    public override string Title => Strings.Fixes.Cache.Title;

    public override string Description => Strings.Fixes.Cache.Description;

    public override FixRisk Risk => FixRisk.Medium;

    public override bool IsTool => true;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        // An update waiting for the restart keeps what it needs in SoftwareDistribution.
        using (var required = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
        {
            if (required is not null || context.Cbs.HasSubKey("RebootPending"))
            {
                return Task.FromResult(Nothing(Strings.Fixes.Cache.RestartFirst));
            }
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var distribution = Path.Combine(context.Paths.Windows, "SoftwareDistribution");
        var catroot = Path.Combine(context.Paths.System32, "catroot2");
        return Task.FromResult(Plan(
            Strings.Fixes.Cache.Summary,
            [
                Strings.Fixes.Cache.Steps.Stop(string.Join(", ", Services)),
                Strings.Fixes.Cache.Steps.RenameDistribution(distribution, stamp),
                Strings.Fixes.Cache.Steps.RenameCatroot(catroot, stamp),
                Strings.Fixes.Cache.Steps.Start,
            ],
            [
                Strings.Fixes.Cache.SourceNote,
                Strings.Fixes.Cache.HistoryNote,
                Strings.Fixes.Cache.DeleteNote,
            ],
            stamp));
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var stamp = StateOf<string>(plan);
        context.Activity.EnsureIdle();
        var entry = context.Journal.Begin(Id, Title);
        var problems = new List<string>();
        var folders = new[]
        {
            Path.Combine(context.Paths.Windows, "SoftwareDistribution"),
            Path.Combine(context.Paths.System32, "catroot2"),
        };

        await Task.Run(
            () =>
            {
                // Triggers can start Windows Update again within seconds, so stopping and
                // renaming are retried together.
                foreach (var folder in folders)
                {
                    if (!Directory.Exists(folder))
                    {
                        continue;
                    }

                    var renamed = $"{folder}.bak-{stamp}";
                    Exception? last = null;
                    for (var attempt = 0; attempt < 4; attempt++)
                    {
                        progress.Report(Strings.Fixes.Cache.Progress.Stopping);
                        StopServices(context);
                        try
                        {
                            Directory.Move(folder, renamed);
                            entry.Notes.Add(Strings.Fixes.Cache.Renamed(folder, renamed));
                            last = null;
                            break;
                        }
                        catch (IOException ex)
                        {
                            last = ex;
                        }
                        catch (UnauthorizedAccessException ex)
                        {
                            last = ex;
                        }

                        Thread.Sleep(2000);
                    }

                    if (last is not null)
                    {
                        problems.Add(Strings.Fixes.Cache.RenameFailed(folder, last.Message));
                    }
                }

                progress.Report(Strings.Fixes.Cache.Progress.Starting);
                foreach (var name in Services)
                {
                    try
                    {
                        using var service = new ServiceController(name);
                        if (service.Status == ServiceControllerStatus.Stopped && ServiceStartFix.CurrentStart(name) != 4)
                        {
                            service.Start();
                        }
                    }
                    catch (Exception ex)
                    {
                        // They start on demand anyway; this only saves the first check some time.
                        context.Log.Debug(ex, "Could not start {Service}", name);
                    }
                }
            },
            CancellationToken.None).ConfigureAwait(false);

        context.Journal.Save(entry);
        return problems.Count == 0
            ? Succeeded(Strings.Fixes.Cache.Done, entry, entry.Notes)
            : Partly(Strings.Fixes.Cache.Partly, entry, problems);
    }

    private static void StopServices(RepairContext context)
    {
        foreach (var name in Services)
        {
            try
            {
                using var service = new ServiceController(name);
                if (service.Status != ServiceControllerStatus.Stopped)
                {
                    service.Stop();
                    service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
                }
            }
            catch (Exception ex)
            {
                context.Log.Debug(ex, "Could not stop {Service}", name);
            }
        }
    }
}
