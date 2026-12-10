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

    public override string Title => "Clear the reinstall flag";

    public override string Description => "Sets LCUReoffer or DeepReoffer back to 0, so Windows Update stops offering the current cumulative update again. Undo puts the old value back.";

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
            return Task.FromResult(Nothing("The flags are already clear."));
        }

        return Task.FromResult(Plan(
            $"{string.Join(" and ", names)} will be set to 0.",
            names.Select(n => $@"Set HKLM\{CbsRegistry.RootKey}\{n} to 0 (written with the restore privilege, because only TrustedInstaller may write there)"),
            ["Parts added since the last cumulative update stay on their base version until the next one installs."],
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
            ? Succeeded($"Cleared {string.Join(" and ", names)}.", entry)
            : Partly("Some flags didn't read back as 0.", entry, stillSet));
    }
}

public sealed class SetReofferTool : FixBase
{
    public override string Id => FixIds.SetReoffer;

    public override string Title => "Reinstall the current cumulative update";

    public override string Description => "Sets LCUReoffer, the flag CBS sets itself after a feature or language is added, so the next install of the current cumulative update is a reinstall. Use it when added parts stayed on their base version and Windows Update says everything is up to date.";

    public override FixRisk Risk => FixRisk.Medium;

    public override bool IsTool => true;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        if (context.Cbs.GetFlag("LCUReoffer") == 1)
        {
            return Task.FromResult(Nothing("LCUReoffer is already set."));
        }

        return Task.FromResult(Plan(
            "LCUReoffer will be set to 1. Windows Update (or DISM given the update's .msu) then plans the checkpoint and the current update again instead of skipping them as installed.",
            [$@"Set HKLM\{CbsRegistry.RootKey}\LCUReoffer to 1", "Check for updates in Settings afterwards"],
            ["CBS clears the flag itself after the reinstall. If the reinstall fails, scan again: the failure is usually one the other checks find."],
            new object()));
    }

    public override Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var entry = context.Journal.Begin(Id, Title);
        RegistryChange.SetDword(context, entry, CbsRegistry.RootKey, "LCUReoffer", 1);
        return Task.FromResult(context.Cbs.GetFlag("LCUReoffer") == 1
            ? Succeeded("LCUReoffer is set. Check for updates in Settings now.", entry)
            : Partly("LCUReoffer didn't read back as 1.", entry, []));
    }
}

public sealed class ServiceStartFix : FixBase
{
    public override string Id => FixIds.ServiceStart;

    public override string Title => "Re-enable update services";

    public override string Description => "Sets disabled update services back to their Windows default start type. Undo disables them again.";

    public override FixRisk Risk => FixRisk.Low;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var services = findings.Items<ServiceDefault>()
            .DistinctBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Where(s => CurrentStart(s.Name) == 4)
            .ToList();
        if (services.Count == 0)
        {
            return Task.FromResult(Nothing("None of these services is disabled any more."));
        }

        return Task.FromResult(Plan(
            $"{Plural(services.Count, "service")} will be set back to the Windows default.",
            services.Select(s => $"{s.DisplayName} ({s.Name}): Disabled to {ServiceDefault.StartName(s.DefaultStart)}{(s.DelayedAuto ? " (delayed start)" : "")}"),
            ["If a tweak tool or a policy disabled them, it may do so again."],
            services));
    }

    public override async Task<FixResult> ApplyAsync(RepairContext context, FixPlan plan, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var services = StateOf<List<ServiceDefault>>(plan);
        var entry = context.Journal.Begin(Id, Title);
        var problems = new List<string>();
        foreach (var service in services)
        {
            progress.Report($"Setting {service.Name} to {service.ScStartMode}");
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

                    entry.Notes.Add($"{service.Name}: sc.exe refused ({result.Tail(1)}), so the registry was changed instead. It takes effect after a restart.");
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
            ? Succeeded($"Re-enabled {Plural(services.Count, "service")}.", entry)
            : Partly($"Re-enabled {services.Count - problems.Count} of {services.Count} services.", entry, problems);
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

    public override string Title => "Remove half installed language experience packs";

    public override string Description => "Removes the Store part of a display language whose language pack isn't installed, for all users, so Windows Update stops trying to finish that language with every update.";

    public override FixRisk Risk => FixRisk.Medium;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var removals = findings.Items<LanguagePackRemoval>().DistinctBy(r => r.PackageFullName, StringComparer.OrdinalIgnoreCase).ToList();
        if (removals.Count == 0)
        {
            return Task.FromResult(Nothing("There is nothing to remove."));
        }

        return Task.FromResult(Plan(
            $"{Plural(removals.Count, "language experience pack")} will be removed for all users.",
            removals.Select(r => $"Remove {r.PackageFullName} ({r.Culture})"),
            [
                "There is no undo here. To have the language, add it again from Settings > Time & language > Language & region, which installs both parts.",
                "A user who has it as display language goes back to the default language.",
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
            progress.Report($"Removing {removal.PackageFullName}");
            var result = await PowerShellRunner.RunAsync(context, $"Remove-AppxPackage -AllUsers -Package {PowerShellRunner.Quote(removal.PackageFullName)}", CancellationToken.None).ConfigureAwait(false);
            if (result.Succeeded)
            {
                entry.Notes.Add($"Removed {removal.PackageFullName}.");
                context.Log.Success("Removed {Package}", removal.PackageFullName);
            }
            else
            {
                problems.Add($"{removal.PackageFullName}: {result.Tail(2)}");
            }
        }

        context.Journal.Save(entry);
        return problems.Count == 0
            ? Succeeded($"Removed {Plural(removals.Count, "language experience pack")}.", entry)
            : Partly($"Removed {removals.Count - problems.Count} of {removals.Count}.", entry, problems);
    }
}

public sealed class ResetUpdateCacheTool : FixBase
{
    private static readonly string[] Services = ["wuauserv", "BITS", "CryptSvc", "DoSvc"];

    public override string Id => FixIds.ResetUpdateCache;

    public override string Title => "Reset the Windows Update cache";

    public override string Description => "Stops the update services, renames SoftwareDistribution and catroot2 so Windows builds them fresh, and starts the services again. Helps with damaged downloads and updates stuck at the same percentage.";

    public override FixRisk Risk => FixRisk.Medium;

    public override bool IsTool => true;

    public override Task<FixPlan> PlanAsync(RepairContext context, IReadOnlyList<Finding> findings, IProgress<string> progress, CancellationToken cancellationToken)
    {
        // An update waiting for the restart keeps what it needs in SoftwareDistribution.
        using (var required = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
        {
            if (required is not null || context.Cbs.HasSubKey("RebootPending"))
            {
                return Task.FromResult(Nothing("An update is waiting for a restart. Restart first, or the reset would lose it."));
            }
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var distribution = Path.Combine(context.Paths.Windows, "SoftwareDistribution");
        var catroot = Path.Combine(context.Paths.System32, "catroot2");
        return Task.FromResult(Plan(
            "The update services are stopped, the two cache folders renamed, and the services started again.",
            [
                $"Stop {string.Join(", ", Services)}",
                $"Rename {distribution} to SoftwareDistribution.bak-{stamp}",
                $"Rename {catroot} to catroot2.bak-{stamp}",
                "Start the services again",
            ],
            [
                "The download cache is also a source for repairs here. Reset after repairs, not before.",
                "The update history list in Settings starts over; installed updates are unaffected.",
                "Delete the .bak folders once updates work again.",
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
                        progress.Report("Stopping the update services");
                        StopServices(context);
                        try
                        {
                            Directory.Move(folder, renamed);
                            entry.Notes.Add($"Renamed {folder} to {renamed}. Delete it once updates work again.");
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
                        problems.Add($"Couldn't rename {folder}: {last.Message}");
                    }
                }

                progress.Report("Starting the update services");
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
            ? Succeeded("The Windows Update cache was reset. Check for updates in Settings.", entry, entry.Notes)
            : Partly("The cache was only partly reset.", entry, problems);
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
