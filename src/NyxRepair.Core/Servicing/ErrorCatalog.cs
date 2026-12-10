namespace NyxRepair.Core.Servicing;

public sealed record ErrorInfo(uint Code, string Name, string Meaning, string? Hint);

/// <summary>Plain explanations for the error codes servicing and Windows Update report.</summary>
public static partial class ErrorCatalog
{
    private static readonly Dictionary<uint, ErrorInfo> Known = new ErrorInfo[]
    {
        new(0x800F0993, "PSFX_E_REBASE_HYDRATION_CANDIDATES_MISSING",
            "CBS had the delta for a new file version but no older copy of that file in WinSxS to apply it to.",
            "Run the scan: the hydration check names the files and can rebuild the missing checkpoint copies."),
        new(0x800F081F, "CBS_E_SOURCE_MISSING",
            "A package or component CBS needed couldn't be found in the store or in the download.",
            "Missing checkpoint manifests are a common cause. Add a source with the checkpoint package and use Restore checkpoint manifests."),
        new(0x800F0831, "CBS_E_STORE_CORRUPTION",
            "CBS couldn't find the manifest of a package it expected to be installed.",
            "Run DISM RestoreHealth, or restore the missing manifest from a source."),
        new(0x800F0922, "CBS_E_INSTALLERS_FAILED",
            "An installer inside the update failed, often on the system reserved partition, Secure Boot or .NET.",
            "Check free space on the EFI/system reserved partition and the CBS log around the failure."),
        new(0x800F0982, "PSFX_E_MATCHING_COMPONENT_NOT_FOUND",
            "CBS couldn't find the matching component version a delta was built against.",
            "Usually the same cause as 0x800f0993: a missing baseline copy in WinSxS."),
        new(0x800F0984, "PSFX_E_MATCHING_BINARY_MISSING",
            "The component was found, but the file a delta needs isn't in its folder.",
            "Restore the baseline copy of that file from a source."),
        new(0x800F0985, "PSFX_E_APPLY_REVERSE_DELTA_FAILED",
            "A reverse delta (r\\) couldn't be applied to get back to the baseline file.",
            "The file in WinSxS doesn't match what the delta expects; rebuild it from a source."),
        new(0x800F0986, "PSFX_E_APPLY_FORWARD_DELTA_FAILED",
            "A forward delta (f\\) couldn't be applied to the baseline file.",
            "The baseline copy is wrong or missing; rebuild it from a source."),
        new(0x80073701, "ERROR_SXS_ASSEMBLY_MISSING",
            "A component the operation refers to isn't in the component store.",
            "Look for missing manifests and broken hold records with the scan."),
        new(0x80073712, "ERROR_SXS_COMPONENT_STORE_CORRUPT",
            "The component store's records and files disagree.",
            "Run the scan (component records, manifests) and DISM ScanHealth."),
        new(0x800736B3, "ERROR_SXS_ASSEMBLY_NOT_FOUND",
            "CSI was asked to release or use a component it has no record of, for example a hold it never recorded.",
            "The failed transaction check compares the last transaction with the store records and can restore missing hold records."),
        new(0x800736CC, "ERROR_SXS_FILE_HASH_MISMATCH",
            "A file in the store doesn't have the hash its manifest says it should.",
            "Run DISM RestoreHealth with a matching source."),
        new(0x8007371B, "ERROR_SXS_TRANSACTION_CLOSURE_INCOMPLETE",
            "One or more required members of a transaction are missing.",
            "Usually a damaged or incomplete package download; reset the Windows Update cache and retry."),
        new(0x80070002, "ERROR_FILE_NOT_FOUND",
            "A file the update needed wasn't there.",
            "In CBS this is often a missing manifest; the scan looks for those in the logs."),
        new(0x80070003, "ERROR_PATH_NOT_FOUND",
            "A folder the update needed wasn't there.",
            null),
        new(0x80070005, "E_ACCESSDENIED",
            "Access was denied, often by security software or changed permissions in WinSxS.",
            null),
        new(0x8007000D, "ERROR_INVALID_DATA",
            "Data the update read was damaged.",
            "Reset the Windows Update cache and retry."),
        new(0x80070020, "ERROR_SHARING_VIOLATION",
            "A file was in use by another program.",
            "Restart and retry, and check for security software scanning the update."),
        new(0x80070070, "ERROR_DISK_FULL",
            "There isn't enough free space.",
            "Free space on the system drive."),
        new(0x80070422, "ERROR_SERVICE_DISABLED",
            "A service the update needs is disabled.",
            "The services check finds it and can set it back to its default."),
        new(0x800705B4, "ERROR_TIMEOUT",
            "An operation timed out.",
            null),
        new(0x80240034, "WU_E_DOWNLOAD_FAILED",
            "Windows Update couldn't download the update.",
            "Reset the Windows Update cache and retry."),
        new(0x8024200B, "WU_E_UH_INSTALLERFAILURE",
            "The update's installer reported a failure.",
            "The CBS log has the real error."),
        new(0x80242016, "WU_E_UH_POSTREBOOTUNEXPECTEDSTATE",
            "After the restart the update wasn't in the state it should be.",
            null),
        new(0xC1900101, "MOSETUP_E_ROLLBACK",
            "A feature update or repair install rolled back, almost always because of a driver.",
            "setupact.log and setuperr.log in C:\\$WINDOWS.~BT\\Sources\\Panther name the driver."),
        new(0xC190020E, "MOSETUP_E_INSUFFICIENT_SPACE",
            "There isn't enough space for the upgrade.",
            "Free space on the system drive."),
    }.ToDictionary(e => e.Code);

    public static ErrorInfo? Find(uint code) => Known.GetValueOrDefault(code);

    /// <summary>
    /// Finds an error by the name CSI logs, like STATUS_SXS_ASSEMBLY_NOT_FOUND, which is the
    /// kernel-style twin of ERROR_SXS_ASSEMBLY_NOT_FOUND.
    /// </summary>
    public static ErrorInfo? FindByName(string name)
    {
        var wanted = name.StartsWith("STATUS_", StringComparison.Ordinal) ? "ERROR_" + name["STATUS_".Length..] : name;
        return Known.Values.FirstOrDefault(e => e.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>"0x800F0993 (PSFX_E_...): meaning" or just the code when it isn't known.</summary>
    public static string Describe(uint code)
    {
        var info = Find(code);
        return info is null ? $"0x{code:X8}" : $"0x{code:X8} ({info.Name}): {info.Meaning}";
    }

    public static uint? TryParse(string text)
    {
        var m = HexPattern().Match(text);
        if (!m.Success)
        {
            return null;
        }

        return uint.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code) ? code : null;
    }

    [GeneratedRegex(@"0x([0-9A-Fa-f]{8})")]
    private static partial Regex HexPattern();
}
