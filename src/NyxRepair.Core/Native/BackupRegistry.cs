namespace NyxRepair.Core.Native;

/// <summary>
/// Writes registry values under HKLM in keys whose permissions only let TrustedInstaller
/// write (the CBS key, the COMPONENTS hive). Opening with REG_OPTION_BACKUP_RESTORE uses the
/// restore privilege instead of the key's access list, so no permission is ever changed.
/// </summary>
public static class BackupRegistry
{
    public static void SetValue(string subKey, string name, RegistryValueKind kind, byte[] data)
    {
        var key = Open(subKey);
        try
        {
            var rc = NativeMethods.RegSetValueExW(key, name, 0, (int)kind, data, data.Length);
            if (rc != NativeMethods.ERROR_SUCCESS)
            {
                throw new System.ComponentModel.Win32Exception(rc, Strings.Common.Registry.CouldNotWrite(name, subKey));
            }
        }
        finally
        {
            NativeMethods.RegCloseKey(key);
        }
    }

    public static void SetDword(string subKey, string name, uint value) =>
        SetValue(subKey, name, RegistryValueKind.DWord, BitConverter.GetBytes(value));

    /// <summary>Returns false when the value wasn't there.</summary>
    public static bool DeleteValue(string subKey, string name)
    {
        var key = Open(subKey);
        try
        {
            var rc = NativeMethods.RegDeleteValueW(key, name);
            if (rc == NativeMethods.ERROR_FILE_NOT_FOUND)
            {
                return false;
            }

            if (rc != NativeMethods.ERROR_SUCCESS)
            {
                throw new System.ComponentModel.Win32Exception(rc, Strings.Common.Registry.CouldNotDelete(name, subKey));
            }

            return true;
        }
        finally
        {
            NativeMethods.RegCloseKey(key);
        }
    }

    /// <summary>Reads a value back as raw bytes, the way it would be written again.</summary>
    public static (RegistryValueKind Kind, byte[] Data)? Read(string subKey, string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey(subKey);
        if (key is null || key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not { } value)
        {
            return null;
        }

        var kind = key.GetValueKind(name);
        byte[] data = value switch
        {
            byte[] bytes => bytes,
            int number => BitConverter.GetBytes(number),
            long number => BitConverter.GetBytes(number),
            string text => Encoding.Unicode.GetBytes(text + "\0"),
            string[] lines => Encoding.Unicode.GetBytes(string.Join("\0", lines) + "\0\0"),
            _ => throw new NotSupportedException($"Unsupported value type {value.GetType().Name}"),
        };
        return (kind, data);
    }

    private static IntPtr Open(string subKey)
    {
        // The backup-restore open creates missing keys, so a typo would silently make one.
        using (var existing = Registry.LocalMachine.OpenSubKey(subKey))
        {
            if (existing is null)
            {
                throw new InvalidOperationException(Strings.Common.Registry.Missing(subKey));
            }
        }

        Privileges.Enable(Privileges.Backup, Privileges.Restore);
        var rc = NativeMethods.RegCreateKeyExW(
            NativeMethods.HKEY_LOCAL_MACHINE,
            subKey,
            0,
            null,
            NativeMethods.REG_OPTION_BACKUP_RESTORE,
            0,
            IntPtr.Zero,
            out var key,
            out _);
        if (rc != NativeMethods.ERROR_SUCCESS)
        {
            throw new System.ComponentModel.Win32Exception(rc, Strings.Common.Registry.CouldNotOpen(subKey));
        }

        return key;
    }
}
