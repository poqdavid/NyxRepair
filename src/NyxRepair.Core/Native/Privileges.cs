using System.Runtime.InteropServices;
using System.Security.Principal;

namespace NyxRepair.Core.Native;

/// <summary>
/// Turns on privileges an administrator holds but has switched off. Backup and restore are
/// what let an admin read and write the component store without changing its permissions.
/// </summary>
public static class Privileges
{
    public const string Backup = "SeBackupPrivilege";
    public const string Restore = "SeRestorePrivilege";
    public const string TakeOwnership = "SeTakeOwnershipPrivilege";

    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool TryEnable(string name)
    {
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), NativeMethods.TOKEN_ADJUST_PRIVILEGES | NativeMethods.TOKEN_QUERY, out var token))
        {
            return false;
        }

        try
        {
            var state = new NativeMethods.TOKEN_PRIVILEGES { PrivilegeCount = 1, Attributes = NativeMethods.SE_PRIVILEGE_ENABLED };
            if (!NativeMethods.LookupPrivilegeValueW(null, name, out state.Luid))
            {
                return false;
            }

            if (!NativeMethods.AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero))
            {
                return false;
            }

            // The call succeeds with ERROR_NOT_ALL_ASSIGNED when the token doesn't hold the
            // privilege at all, so the last error is the real answer.
            return Marshal.GetLastWin32Error() == 0;
        }
        finally
        {
            NativeMethods.CloseHandle(token);
        }
    }

    public static void Enable(params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryEnable(name))
            {
                throw new UnauthorizedAccessException($"Could not enable {name}. Run NyxRepair as administrator.");
            }
        }
    }

    public static void EnableStoreAccess() => Enable(Backup, Restore, TakeOwnership);
}
