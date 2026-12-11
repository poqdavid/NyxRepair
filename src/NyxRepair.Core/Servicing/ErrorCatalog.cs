namespace NyxRepair.Core.Servicing;

/// <summary>
/// A known error code. The texts are read when used, not when the catalog is built, so they
/// follow a change of language.
/// </summary>
public sealed record ErrorInfo(uint Code, string Name, Func<string> MeaningText, Func<string>? HintText)
{
    public string Meaning => MeaningText();

    public string? Hint => HintText?.Invoke();
}

/// <summary>Plain explanations for the error codes servicing and Windows Update report.</summary>
public static partial class ErrorCatalog
{
    private static readonly Dictionary<uint, ErrorInfo> Known = new ErrorInfo[]
    {
        new(0x800F0993, "PSFX_E_REBASE_HYDRATION_CANDIDATES_MISSING",
            () => Strings.Errors.PSFX_E_REBASE_HYDRATION_CANDIDATES_MISSING.Meaning,
            () => Strings.Errors.PSFX_E_REBASE_HYDRATION_CANDIDATES_MISSING.Hint),
        new(0x800F081F, "CBS_E_SOURCE_MISSING",
            () => Strings.Errors.CBS_E_SOURCE_MISSING.Meaning,
            () => Strings.Errors.CBS_E_SOURCE_MISSING.Hint),
        new(0x800F0831, "CBS_E_STORE_CORRUPTION",
            () => Strings.Errors.CBS_E_STORE_CORRUPTION.Meaning,
            () => Strings.Errors.CBS_E_STORE_CORRUPTION.Hint),
        new(0x800F0922, "CBS_E_INSTALLERS_FAILED",
            () => Strings.Errors.CBS_E_INSTALLERS_FAILED.Meaning,
            () => Strings.Errors.CBS_E_INSTALLERS_FAILED.Hint),
        new(0x800F0982, "PSFX_E_MATCHING_COMPONENT_NOT_FOUND",
            () => Strings.Errors.PSFX_E_MATCHING_COMPONENT_NOT_FOUND.Meaning,
            () => Strings.Errors.PSFX_E_MATCHING_COMPONENT_NOT_FOUND.Hint),
        new(0x800F0984, "PSFX_E_MATCHING_BINARY_MISSING",
            () => Strings.Errors.PSFX_E_MATCHING_BINARY_MISSING.Meaning,
            () => Strings.Errors.PSFX_E_MATCHING_BINARY_MISSING.Hint),
        new(0x800F0985, "PSFX_E_APPLY_REVERSE_DELTA_FAILED",
            () => Strings.Errors.PSFX_E_APPLY_REVERSE_DELTA_FAILED.Meaning,
            () => Strings.Errors.PSFX_E_APPLY_REVERSE_DELTA_FAILED.Hint),
        new(0x800F0986, "PSFX_E_APPLY_FORWARD_DELTA_FAILED",
            () => Strings.Errors.PSFX_E_APPLY_FORWARD_DELTA_FAILED.Meaning,
            () => Strings.Errors.PSFX_E_APPLY_FORWARD_DELTA_FAILED.Hint),
        new(0x80073701, "ERROR_SXS_ASSEMBLY_MISSING",
            () => Strings.Errors.ERROR_SXS_ASSEMBLY_MISSING.Meaning,
            () => Strings.Errors.ERROR_SXS_ASSEMBLY_MISSING.Hint),
        new(0x80073712, "ERROR_SXS_COMPONENT_STORE_CORRUPT",
            () => Strings.Errors.ERROR_SXS_COMPONENT_STORE_CORRUPT.Meaning,
            () => Strings.Errors.ERROR_SXS_COMPONENT_STORE_CORRUPT.Hint),
        new(0x800736B3, "ERROR_SXS_ASSEMBLY_NOT_FOUND",
            () => Strings.Errors.ERROR_SXS_ASSEMBLY_NOT_FOUND.Meaning,
            () => Strings.Errors.ERROR_SXS_ASSEMBLY_NOT_FOUND.Hint),
        new(0x800736CC, "ERROR_SXS_FILE_HASH_MISMATCH",
            () => Strings.Errors.ERROR_SXS_FILE_HASH_MISMATCH.Meaning,
            () => Strings.Errors.ERROR_SXS_FILE_HASH_MISMATCH.Hint),
        new(0x8007371B, "ERROR_SXS_TRANSACTION_CLOSURE_INCOMPLETE",
            () => Strings.Errors.ERROR_SXS_TRANSACTION_CLOSURE_INCOMPLETE.Meaning,
            () => Strings.Errors.ERROR_SXS_TRANSACTION_CLOSURE_INCOMPLETE.Hint),
        new(0x80070002, "ERROR_FILE_NOT_FOUND",
            () => Strings.Errors.ERROR_FILE_NOT_FOUND.Meaning,
            () => Strings.Errors.ERROR_FILE_NOT_FOUND.Hint),
        new(0x80070003, "ERROR_PATH_NOT_FOUND",
            () => Strings.Errors.ERROR_PATH_NOT_FOUND.Meaning,
            null),
        new(0x80070005, "E_ACCESSDENIED",
            () => Strings.Errors.E_ACCESSDENIED.Meaning,
            null),
        new(0x8007000D, "ERROR_INVALID_DATA",
            () => Strings.Errors.ERROR_INVALID_DATA.Meaning,
            () => Strings.Errors.ERROR_INVALID_DATA.Hint),
        new(0x80070020, "ERROR_SHARING_VIOLATION",
            () => Strings.Errors.ERROR_SHARING_VIOLATION.Meaning,
            () => Strings.Errors.ERROR_SHARING_VIOLATION.Hint),
        new(0x80070070, "ERROR_DISK_FULL",
            () => Strings.Errors.ERROR_DISK_FULL.Meaning,
            () => Strings.Errors.ERROR_DISK_FULL.Hint),
        new(0x80070422, "ERROR_SERVICE_DISABLED",
            () => Strings.Errors.ERROR_SERVICE_DISABLED.Meaning,
            () => Strings.Errors.ERROR_SERVICE_DISABLED.Hint),
        new(0x800705B4, "ERROR_TIMEOUT",
            () => Strings.Errors.ERROR_TIMEOUT.Meaning,
            null),
        new(0x80240034, "WU_E_DOWNLOAD_FAILED",
            () => Strings.Errors.WU_E_DOWNLOAD_FAILED.Meaning,
            () => Strings.Errors.WU_E_DOWNLOAD_FAILED.Hint),
        new(0x8024200B, "WU_E_UH_INSTALLERFAILURE",
            () => Strings.Errors.WU_E_UH_INSTALLERFAILURE.Meaning,
            () => Strings.Errors.WU_E_UH_INSTALLERFAILURE.Hint),
        new(0x80242016, "WU_E_UH_POSTREBOOTUNEXPECTEDSTATE",
            () => Strings.Errors.WU_E_UH_POSTREBOOTUNEXPECTEDSTATE.Meaning,
            null),
        new(0xC1900101, "MOSETUP_E_ROLLBACK",
            () => Strings.Errors.MOSETUP_E_ROLLBACK.Meaning,
            () => Strings.Errors.MOSETUP_E_ROLLBACK.Hint),
        new(0xC190020E, "MOSETUP_E_INSUFFICIENT_SPACE",
            () => Strings.Errors.MOSETUP_E_INSUFFICIENT_SPACE.Meaning,
            () => Strings.Errors.MOSETUP_E_INSUFFICIENT_SPACE.Hint),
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
