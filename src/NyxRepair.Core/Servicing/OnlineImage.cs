using Microsoft.Dism;

namespace NyxRepair.Core.Servicing;

/// <summary>
/// The running Windows, read and changed through the DISM API (dismapi.dll) instead of
/// dism.exe or PowerShell's DISM cmdlets, which would start a process and parse text for
/// every question.
/// </summary>
public static class OnlineImage
{
    // The API allows one initialization per process, and a session holds the image while it
    // is open, so the checks and fixes take turns.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<T> UseAsync<T>(Func<DismSession, T> work, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(
                () =>
                {
                    // Errors only: DISM's own log is shared with every other DISM user on the PC.
                    DismApi.Initialize(DismLogLevel.LogErrors);
                    try
                    {
                        using var session = DismApi.OpenOnlineSession();
                        return work(session);
                    }
                    finally
                    {
                        // Shutdown refuses while a session is open; the using above has closed it.
                        DismApi.Shutdown();
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Half way states: an install or removal that started and didn't finish.</summary>
    public static bool IsHalfway(DismPackageFeatureState state) =>
        state is DismPackageFeatureState.InstallPending
            or DismPackageFeatureState.UninstallPending
            or DismPackageFeatureState.PartiallyInstalled;

    public static string StateText(DismPackageFeatureState state) => state switch
    {
        DismPackageFeatureState.InstallPending => Strings.Servicing.PartState.InstallPending,
        DismPackageFeatureState.UninstallPending => Strings.Servicing.PartState.UninstallPending,
        DismPackageFeatureState.PartiallyInstalled => Strings.Servicing.PartState.PartiallyInstalled,
        DismPackageFeatureState.Staged => Strings.Servicing.PartState.Staged,
        DismPackageFeatureState.Installed => Strings.Servicing.PartState.Installed,
        DismPackageFeatureState.Superseded => Strings.Servicing.PartState.Superseded,
        DismPackageFeatureState.Removed => Strings.Servicing.PartState.Removed,
        _ => Strings.Servicing.PartState.NotPresent,
    };
}
