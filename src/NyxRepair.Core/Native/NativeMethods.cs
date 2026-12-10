using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NyxRepair.Core.Native;

internal static class NativeMethods
{
    // HKEY_LOCAL_MACHINE is defined as a sign-extended LONG, so the pseudo-handle has to be
    // built the same way or 64-bit calls get a handle that matches no key.
    internal static readonly IntPtr HKEY_LOCAL_MACHINE = new(unchecked((int)0x80000002));

    internal const int ERROR_SUCCESS = 0;
    internal const int ERROR_FILE_NOT_FOUND = 2;
    internal const int REG_OPTION_BACKUP_RESTORE = 4;
    internal const int REG_LATEST_FORMAT = 2;

    internal const uint TOKEN_ADJUST_PRIVILEGES = 0x20;
    internal const uint TOKEN_QUERY = 0x8;
    internal const int SE_PRIVILEGE_ENABLED = 2;

    internal const uint GENERIC_READ = 0x80000000;
    internal const uint DELETE = 0x00010000;
    internal const uint FILE_SHARE_ALL = 0x7;
    internal const uint OPEN_EXISTING = 3;
    internal const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    internal const uint FILE_FLAG_DELETE_ON_CLOSE = 0x04000000;
    internal const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct TOKEN_PRIVILEGES
    {
        public int PrivilegeCount;
        public long Luid;
        public int Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool LookupPrivilegeValueW(string? systemName, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState,
        int bufferLength,
        IntPtr previousState,
        IntPtr returnLength);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    internal static extern int RegLoadKeyW(IntPtr key, string subKey, string file);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    internal static extern int RegUnLoadKeyW(IntPtr key, string subKey);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    internal static extern int RegSaveKeyExW(SafeRegistryHandle key, string file, IntPtr securityAttributes, int flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    internal static extern int RegCreateKeyExW(
        IntPtr key,
        string subKey,
        int reserved,
        string? keyClass,
        int options,
        int samDesired,
        IntPtr securityAttributes,
        out IntPtr result,
        out int disposition);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    internal static extern int RegSetValueExW(IntPtr key, string? valueName, int reserved, int type, byte[] data, int dataLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    internal static extern int RegDeleteValueW(IntPtr key, string valueName);

    [DllImport("advapi32.dll")]
    internal static extern int RegCloseKey(IntPtr key);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);
}
