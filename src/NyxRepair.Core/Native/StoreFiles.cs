using System.Runtime.InteropServices;
using System.Security.AccessControl;

namespace NyxRepair.Core.Native;

/// <summary>
/// File access inside WinSxS and mounted packages, which only TrustedInstaller may change.
/// Everything here goes through backup semantics or robocopy /B, so the store's owners and
/// permissions are never altered to get in.
/// </summary>
public static class StoreFiles
{
    public static byte[]? TryReadAllBytes(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (UnauthorizedAccessException)
        {
            // Files in a mounted package can be readable by TrustedInstaller only.
        }
        catch (IOException)
        {
            return null;
        }

        try
        {
            Privileges.Enable(Privileges.Backup);
            using var handle = NativeMethods.CreateFileW(
                path,
                NativeMethods.GENERIC_READ,
                NativeMethods.FILE_SHARE_ALL,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                NativeMethods.FILE_FLAG_BACKUP_SEMANTICS,
                IntPtr.Zero);
            if (handle.IsInvalid)
            {
                return null;
            }

            using var stream = new FileStream(handle, FileAccess.Read);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Deletes a file the restore privilege lets us remove, without taking ownership first.</summary>
    public static void Delete(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        Privileges.Enable(Privileges.Backup, Privileges.Restore);
        using var handle = NativeMethods.CreateFileW(
            path,
            NativeMethods.DELETE,
            NativeMethods.FILE_SHARE_ALL,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FILE_FLAG_DELETE_ON_CLOSE | NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), Strings.Common.CouldNotDeleteFile(path));
        }
    }

    /// <summary>
    /// Deletes a folder only when it is empty, so nothing Windows put there since gets lost.
    /// Returns false when it was kept.
    /// </summary>
    public static bool DeleteDirectoryIfEmpty(string path)
    {
        if (!Directory.Exists(path))
        {
            return true;
        }

        if (Directory.EnumerateFileSystemEntries(path).Any())
        {
            return false;
        }

        Privileges.Enable(Privileges.Backup, Privileges.Restore);
        using var handle = NativeMethods.CreateFileW(
            path,
            NativeMethods.DELETE,
            NativeMethods.FILE_SHARE_ALL,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FILE_FLAG_DELETE_ON_CLOSE,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), Strings.Common.CouldNotDeleteFolder(path));
        }

        return true;
    }

    /// <summary>
    /// Copies files into a protected folder with robocopy in backup mode. Robocopy is what
    /// Windows ships for this; it creates folders and files with the restore privilege.
    /// </summary>
    public static async Task CopyIntoAsync(
        ProcessRunner processes,
        RepairPaths paths,
        string sourceDirectory,
        string targetDirectory,
        IReadOnlyList<string>? fileNames,
        bool recurse,
        CancellationToken cancellationToken)
    {
        var args = new List<string> { sourceDirectory, targetDirectory };
        if (fileNames is not null)
        {
            args.AddRange(fileNames);
        }

        if (recurse)
        {
            args.Add("/E");
        }

        // /IS replaces a file of the same size and time, which robocopy would otherwise skip
        // as unchanged even when its content differs.
        args.AddRange(["/B", "/IS", "/R:0", "/W:0", "/NJH", "/NJS", "/NDL", "/NFL", "/NP"]);
        var result = await processes.RunAsync(paths.SystemTool("robocopy.exe"), args, null, cancellationToken).ConfigureAwait(false);

        // Robocopy uses exit codes below 8 for the different kinds of success.
        if (result.ExitCode >= 8)
        {
            throw new IOException(Strings.Common.RobocopyFailed(result.ExitCode, result.Tail()));
        }
    }
}

public static class StoreSecurity
{
    private const AccessControlSections OwnerAndAccess = AccessControlSections.Owner | AccessControlSections.Access;

    /// <summary>
    /// Gives a new store item the owner and access list of an item CBS created itself, so it
    /// looks like the rest of the store to anything that checks (TrustedInstaller as owner).
    /// </summary>
    public static void CopyFrom(string template, string target)
    {
        Privileges.Enable(Privileges.Restore, Privileges.TakeOwnership);
        string sddl = Directory.Exists(template)
            ? new DirectoryInfo(template).GetAccessControl(OwnerAndAccess).GetSecurityDescriptorSddlForm(OwnerAndAccess)
            : new FileInfo(template).GetAccessControl(OwnerAndAccess).GetSecurityDescriptorSddlForm(OwnerAndAccess);

        if (Directory.Exists(target))
        {
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorSddlForm(sddl, OwnerAndAccess);
            new DirectoryInfo(target).SetAccessControl(security);
        }
        else
        {
            var security = new FileSecurity();
            security.SetSecurityDescriptorSddlForm(sddl, OwnerAndAccess);
            new FileInfo(target).SetAccessControl(security);
        }
    }

    public static string? OwnerOf(string path)
    {
        try
        {
            var owner = File.Exists(path)
                ? new FileInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(System.Security.Principal.NTAccount))
                : new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(System.Security.Principal.NTAccount));
            return owner?.Value;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
