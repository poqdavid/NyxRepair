namespace NyxRepair.Core.Sources;

/// <summary>Mounts update WIMs read-only with DISM and always discards them again.</summary>
public sealed class ImageMounter(RepairContext context)
{
    public async Task<string?> MountReadOnlyAsync(string wimFile, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var mountDir = context.Paths.NewWorkDirectory("mount");
        progress?.Report($"Mounting {Path.GetFileName(wimFile)} read-only (this can take a few minutes)...");
        var result = await context.Processes.RunAsync(
            context.Paths.SystemTool("dism.exe"),
            ["/English", "/Mount-Image", $"/ImageFile:{wimFile}", "/Index:1", $"/MountDir:{mountDir}", "/ReadOnly"],
            null,
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            context.Log.Warning("Could not mount {WimFile} (DISM exit code {ExitCode}): {Output}", wimFile, result.ExitCode, result.Tail(3));
            await UnmountAsync(mountDir).ConfigureAwait(false);
            return null;
        }

        return mountDir;
    }

    /// <summary>Never cancelled: a mount left behind blocks the next one and needs a cleanup.</summary>
    public async Task UnmountAsync(string mountDir)
    {
        try
        {
            await context.Processes.RunAsync(
                context.Paths.SystemTool("dism.exe"),
                ["/English", "/Unmount-Image", $"/MountDir:{mountDir}", "/Discard"],
                null,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            context.Log.Warning(ex, "Could not unmount {MountDir}. The Clean up image mounts tool removes it", mountDir);
        }

        try
        {
            if (Directory.Exists(mountDir) && !Directory.EnumerateFileSystemEntries(mountDir).Any())
            {
                Directory.Delete(mountDir);
            }
        }
        catch (Exception)
        {
            // An empty folder left in the work directory does no harm.
        }
    }
}
