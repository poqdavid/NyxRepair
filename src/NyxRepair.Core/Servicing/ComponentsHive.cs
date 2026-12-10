using Serilog;

namespace NyxRepair.Core.Servicing;

/// <summary>
/// Access to HKLM\COMPONENTS, where CSI keeps its records of every component and deployment.
/// The hive is only loaded while TrustedInstaller works; when it isn't, this mounts it and
/// unmounts it again on dispose.
/// </summary>
public sealed class ComponentsHive : IDisposable
{
    public const string MountName = "COMPONENTS";
    public const string DeploymentsPath = @"CanonicalData\Deployments";
    public const string ComponentsPath = @"DerivedData\Components";

    private readonly ILogger _log;
    private readonly bool _mountedHere;
    private bool _disposed;

    private ComponentsHive(RegistryKey root, bool mountedHere, bool writable, ILogger log)
    {
        Root = root;
        _mountedHere = mountedHere;
        IsWritable = writable;
        _log = log.ForContext<ComponentsHive>();
    }

    public RegistryKey Root { get; }

    public bool IsWritable { get; }

    public static string HivePath => Path.Combine(Environment.SystemDirectory, "config", "COMPONENTS");

    public static ComponentsHive OpenRead(ILogger log)
    {
        var existing = Registry.LocalMachine.OpenSubKey(MountName);
        if (existing is not null)
        {
            return new ComponentsHive(existing, mountedHere: false, writable: false, log);
        }

        Mount(log);
        var root = Registry.LocalMachine.OpenSubKey(MountName)
            ?? throw new InvalidOperationException("The COMPONENTS hive was mounted but can't be opened.");
        return new ComponentsHive(root, mountedHere: true, writable: false, log);
    }

    /// <summary>Opens the hive for writing. TiWorker must not run and TrustedInstaller must not hold it.</summary>
    public static async Task<ComponentsHive> OpenWriteAsync(ServicingActivity activity, ILogger log, CancellationToken cancellationToken)
    {
        await activity.PrepareExclusiveHiveAccessAsync(cancellationToken).ConfigureAwait(false);
        Mount(log);
        var root = Registry.LocalMachine.OpenSubKey(MountName)
            ?? throw new InvalidOperationException("The COMPONENTS hive was mounted but can't be opened.");
        return new ComponentsHive(root, mountedHere: true, writable: true, log);
    }

    public RegistryKey? OpenDeployments() => Root.OpenSubKey(DeploymentsPath);

    public RegistryKey? OpenComponents() => Root.OpenSubKey(ComponentsPath);

    /// <summary>Saves the whole hive to a file, so any change can be put back as a whole.</summary>
    public void SaveCopy(string file)
    {
        Privileges.Enable(Privileges.Backup, Privileges.Restore);
        if (File.Exists(file))
        {
            File.Delete(file);
        }

        var rc = NativeMethods.RegSaveKeyExW(Root.Handle, file, IntPtr.Zero, NativeMethods.REG_LATEST_FORMAT);
        if (rc != NativeMethods.ERROR_SUCCESS)
        {
            throw new System.ComponentModel.Win32Exception(rc, $"Could not save the COMPONENTS hive to {file}");
        }
    }

    public void SetBinary(string relativeKey, string name, byte[] data)
    {
        EnsureWritable();
        BackupRegistry.SetValue(MountName + "\\" + relativeKey, name, RegistryValueKind.Binary, data);
    }

    public bool DeleteValue(string relativeKey, string name)
    {
        EnsureWritable();
        return BackupRegistry.DeleteValue(MountName + "\\" + relativeKey, name);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Root.Dispose();
        if (!_mountedHere)
        {
            return;
        }

        // Every handle into the hive has to be closed before it can be unloaded, including
        // ones .NET has not finalized yet.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var rc = NativeMethods.RegUnLoadKeyW(NativeMethods.HKEY_LOCAL_MACHINE, MountName);
            if (rc == NativeMethods.ERROR_SUCCESS)
            {
                return;
            }

            Thread.Sleep(500);
        }

        _log.Warning("Could not unmount HKLM\\COMPONENTS. A restart unmounts it and keeps everything that was written.");
    }

    private static void Mount(ILogger log)
    {
        Privileges.Enable(Privileges.Backup, Privileges.Restore);
        var rc = NativeMethods.RegLoadKeyW(NativeMethods.HKEY_LOCAL_MACHINE, MountName, HivePath);
        if (rc != NativeMethods.ERROR_SUCCESS)
        {
            throw new System.ComponentModel.Win32Exception(rc, $"Could not mount {HivePath}");
        }

        log.ForContext<ComponentsHive>().Debug("Mounted the COMPONENTS hive from {HivePath}", HivePath);
    }

    private void EnsureWritable()
    {
        if (!IsWritable)
        {
            throw new InvalidOperationException("The COMPONENTS hive was opened read-only.");
        }
    }
}
