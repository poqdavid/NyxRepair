using System.Xml.Linq;

namespace NyxRepair.Core.Servicing;

/// <summary>A language Feature on Demand, such as Language.Speech~~~de-DE~0.0.1.0.</summary>
public sealed record LanguageCapability(string Name, string Feature, string Culture);

/// <summary>An app package as Get-AppxPackage lists it.</summary>
public sealed record AppPackage(
    string Name,
    string FullName,
    Version? Version,
    string SignatureKind,
    bool IsFramework,
    string Status,
    string? InstallLocation);

/// <summary>A package an app's manifest says it needs.</summary>
public sealed record AppDependency(string Name, Version? MinVersion);

/// <summary>The parsing behind the Half installed Windows parts check, kept apart so it can be tested.</summary>
public static class WindowsParts
{
    public const string LanguageExperiencePackPrefix = "Microsoft.LanguageExperiencePack";
    public const string LanguagePackPrefix = "Microsoft-Windows-Client-LanguagePack-Package~";
    private const string LanguageCapabilityPrefix = "Language.";

    /// <summary>
    /// Reads a language capability's name. Fonts (Language.Fonts.Jpan~~~und-JPAN) belong to a
    /// script rather than a language and are not reported.
    /// </summary>
    public static LanguageCapability? ParseLanguageCapability(string name)
    {
        if (!name.StartsWith(LanguageCapabilityPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Language.Speech~~~de-DE~0.0.1.0: the name, two empty parts, the culture, the version.
        var parts = name.Split('~');
        if (parts.Length < 4 || parts[3].Length == 0 || parts[3].StartsWith("und-", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new LanguageCapability(name, parts[0][LanguageCapabilityPrefix.Length..], parts[3]);
    }

    /// <summary>The culture of a language pack package: ...~amd64~sv-SE~10.0.26100.1 gives sv-SE.</summary>
    public static string? LanguagePackCulture(string packageName)
    {
        if (!packageName.StartsWith(LanguagePackPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = packageName.Split('~');
        return parts.Length > 3 && parts[3].Length > 0 ? parts[3] : null;
    }

    /// <summary>
    /// The language part of a culture, lower case: zh-Hans-CN and zh-CN both give zh. Language
    /// lists and capabilities write some cultures differently, so "is this language in use"
    /// compares languages, never whole cultures. That errs towards keeping things.
    /// </summary>
    public static string LanguageOf(string culture)
    {
        var dash = culture.IndexOf('-', StringComparison.Ordinal);
        return (dash < 0 ? culture : culture[..dash]).ToLowerInvariant();
    }

    public static string DescribeCulture(string culture)
    {
        var name = Localizer.LanguageName(culture);
        return name.Equals(culture, StringComparison.OrdinalIgnoreCase) ? culture : $"{name} ({culture})";
    }

    public static string DescribeLanguageFeature(string feature) => feature.ToLowerInvariant() switch
    {
        "basic" => Strings.Servicing.LanguageFeature.Basic,
        "handwriting" => Strings.Servicing.LanguageFeature.Handwriting,
        "ocr" => Strings.Servicing.LanguageFeature.Ocr,
        "speech" => Strings.Servicing.LanguageFeature.Speech,
        "texttospeech" => Strings.Servicing.LanguageFeature.TextToSpeech,
        _ => feature,
    };

    /// <summary>
    /// The problems in a package status as Get-AppxPackage writes it, like "Ok" or
    /// "Modified, Tampered". Only the ones that mean missing parts count: an app an
    /// administrator disabled, or one with a licence problem, is whole.
    /// </summary>
    public static IReadOnlyList<string> MissingPartStatuses(string status) =>
        status.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s.Equals("Modified", StringComparison.OrdinalIgnoreCase)
                || s.Equals("DependencyIssue", StringComparison.OrdinalIgnoreCase))
            .ToList();

    /// <summary>The PackageDependency elements of an AppxManifest.xml, whatever schema version it uses.</summary>
    public static IReadOnlyList<AppDependency> ParseDependencies(string manifestXml)
    {
        var document = XDocument.Parse(manifestXml);
        return document.Descendants()
            .Where(e => e.Name.LocalName == "PackageDependency")
            .Select(e => new AppDependency(
                (string?)e.Attribute("Name") ?? "",
                Version.TryParse((string?)e.Attribute("MinVersion"), out var version) ? version : null))
            .Where(d => d.Name.Length > 0)
            .ToList();
    }

    /// <summary>
    /// Whether some installed package satisfies a dependency. Any architecture counts, the way
    /// a neutral app can use either copy of a framework; that errs towards not reporting.
    /// </summary>
    public static bool IsSatisfied(AppDependency dependency, IEnumerable<AppPackage> installed) =>
        installed.Any(p => p.Name.Equals(dependency.Name, StringComparison.OrdinalIgnoreCase)
            && (dependency.MinVersion is null || p.Version is null || p.Version >= dependency.MinVersion));
}
