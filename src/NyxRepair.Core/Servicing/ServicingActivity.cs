using System.ServiceProcess;
using Serilog;

namespace NyxRepair.Core.Servicing;

public sealed class ServicingBusyException()
    : Exception("Windows is servicing right now (TiWorker is running). Wait until it has finished and try again.");

/// <summary>
/// Knows whether Windows' own servicing is busy. A running TiWorker keeps its own copy of the
/// component store records and writes it back, so nothing here may write while it runs.
/// </summary>
public sealed class ServicingActivity(ILogger log)
{
    private readonly ILogger _log = log.ForContext<ServicingActivity>();

    public bool IsTiWorkerRunning()
    {
        var processes = Process.GetProcessesByName("TiWorker");
        var running = processes.Length > 0;
        foreach (var p in processes)
        {
            p.Dispose();
        }

        return running;
    }

    public bool IsComponentsHiveLoaded()
    {
        using var key = Registry.LocalMachine.OpenSubKey("COMPONENTS");
        return key is not null;
    }

    public string TrustedInstallerState()
    {
        try
        {
            using var service = new ServiceController("TrustedInstaller");
            return service.Status.ToString();
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    public void EnsureIdle()
    {
        if (IsTiWorkerRunning())
        {
            throw new ServicingBusyException();
        }
    }

    /// <summary>
    /// Makes sure TrustedInstaller isn't holding the COMPONENTS hive, so this process can mount
    /// it alone. TrustedInstaller keeps it loaded for a while after it finishes, and writing
    /// under it would leave its cached copy and ours disagreeing.
    /// </summary>
    public async Task PrepareExclusiveHiveAccessAsync(CancellationToken cancellationToken)
    {
        EnsureIdle();
        if (!IsComponentsHiveLoaded())
        {
            return;
        }

        _log.Information("The component store is loaded by TrustedInstaller, stopping the service");
        await Task.Run(() =>
        {
            using var service = new ServiceController("TrustedInstaller");
            if (service.Status != ServiceControllerStatus.Stopped)
            {
                service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
            }
        }, cancellationToken).ConfigureAwait(false);

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (IsComponentsHiveLoaded())
        {
            // With TrustedInstaller and TiWorker stopped, a hive still loaded is one this
            // process failed to unload earlier, and unloading it is safe.
            if (TrustedInstallerState() == nameof(ServiceControllerStatus.Stopped) && !IsTiWorkerRunning())
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (Privileges.TryEnable(Privileges.Restore))
                {
                    NativeMethods.RegUnLoadKeyW(NativeMethods.HKEY_LOCAL_MACHINE, ComponentsHive.MountName);
                }
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new InvalidOperationException("The component store stayed loaded after stopping TrustedInstaller. Restart Windows and try again before anything else runs.");
            }

            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        }

        EnsureIdle();
    }
}
