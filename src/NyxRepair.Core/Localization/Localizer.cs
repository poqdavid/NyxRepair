using System.Resources;
using Jeffijoe.MessageFormat;

namespace NyxRepair.Core.Localization;

/// <summary>
/// Looks up NyxRepair's text in the language chosen for the process. Code reads text through
/// the generated <see cref="Strings"/> class, which calls this, rather than by key.
/// </summary>
public static class Localizer
{
    private static readonly ResourceManager Resources = new("NyxRepair.Core.Localization.Strings", typeof(Localizer).Assembly);
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en");

    // Explicit, so the fields above and SystemLanguage are set the moment the class is first
    // touched. Without it the runtime may set them later, and SystemLanguage could catch the
    // language Use had just switched to instead of Windows' own.
    static Localizer()
    {
        SystemLanguage = CultureInfo.CurrentUICulture;
    }

    /// <summary>Raised after <see cref="Use"/> changes the language, so open screens can redraw.</summary>
    public static event Action? LanguageChanged;

    /// <summary>Windows' display language, as it was when the process started.</summary>
    public static CultureInfo SystemLanguage { get; }

    /// <summary>The language text comes in.</summary>
    public static CultureInfo Language => CultureInfo.CurrentUICulture;

    /// <summary>
    /// The language the text really comes out in: the chosen one, or the nearest one there is a
    /// translation for (pt-BR falls back to pt), or else English. Plural rules and language
    /// names go by this, so a Japanese Windows without a Japanese translation still gets
    /// "1 change" and not "1 changes" from English text run through Japanese rules.
    /// </summary>
    public static CultureInfo TextLanguage
    {
        get
        {
            for (var culture = Language; !string.IsNullOrEmpty(culture.Name); culture = culture.Parent)
            {
                if (Available.Any(a => a.Name.Equals(culture.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    return culture;
                }
            }

            return English;
        }
    }

    /// <summary>The languages there is text for: English and every translation.</summary>
    public static IReadOnlyList<CultureInfo> Available { get; } =
        new[] { "en" }.Concat(Strings.Translations).Select(CultureInfo.GetCultureInfo).ToList();

    /// <summary>
    /// Switches the whole process to a language, like "sv" or "pt-BR"; null or empty follows
    /// Windows. Returns false, and changes nothing, for a name .NET doesn't know, so a typo in
    /// settings.json or on the command line can't stop the tool from starting.
    /// </summary>
    public static bool Use(string? language)
    {
        CultureInfo culture;
        if (string.IsNullOrWhiteSpace(language))
        {
            culture = SystemLanguage;
        }
        else
        {
            try
            {
                culture = CultureInfo.GetCultureInfo(language.Trim());
            }
            catch (CultureNotFoundException)
            {
                return false;
            }
        }

        // The default covers threads started later; the current one is the caller's, usually
        // the UI thread, and tasks it starts take its language with them.
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
        LanguageChanged?.Invoke();
        return true;
    }

    public static string Get(string key) => Resources.GetString(key, Language) ?? key;

    /// <summary>
    /// A language's name, like "Swedish (Sweden)", in the language the text is in, so an
    /// English sentence doesn't end up holding "svenska (Sverige)". Unknown names come back as
    /// they are.
    /// </summary>
    public static string LanguageName(string name)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(name);
            return TextLanguage.TwoLetterISOLanguageName == "en" ? culture.EnglishName : culture.DisplayName;
        }
        catch (CultureNotFoundException)
        {
            return name;
        }
    }

    /// <summary>
    /// Builds text in English on this thread, for files that go with the English log, then puts
    /// the language back.
    /// </summary>
    public static T InEnglish<T>(Func<T> build)
    {
        var saved = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = English;
        try
        {
            return build();
        }
        finally
        {
            CultureInfo.CurrentUICulture = saved;
        }
    }

    /// <summary>"A", "A and B" or "A, B and C", the way the language the text is in writes a list.</summary>
    public static string JoinAnd(IReadOnlyList<string> items)
    {
        if (items.Count == 0)
        {
            return "";
        }

        var text = items[0];
        for (var i = 1; i < items.Count - 1; i++)
        {
            text = Strings.Common.List.Middle(text, items[i]);
        }

        return items.Count == 1 ? text : Strings.Common.List.End(text, items[^1]);
    }

    public static string Format(string key, params (string Name, object? Value)[] arguments)
    {
        var values = new Dictionary<string, object?>(arguments.Length, StringComparer.Ordinal);
        foreach (var (name, value) in arguments)
        {
            // Counts stay numbers for the plural rules. Everything else becomes text the way
            // string interpolation makes it, in the regional format, so the English text reads
            // exactly as it did before it moved into Strings.resx.
            values[name] = value is int or long ? value : Convert.ToString(value, CultureInfo.CurrentCulture);
        }

        var pattern = Resources.GetString(key, Language) ?? key;
        try
        {
            return MessageFormatter.Format(pattern, values, TextLanguage);
        }
        catch (Exception)
        {
            // A translation with a broken pattern falls back to English instead of failing the
            // screen or the fix that wanted the text.
        }

        var english = Resources.GetString(key, English) ?? key;
        try
        {
            return MessageFormatter.Format(english, values, English);
        }
        catch (Exception)
        {
            // Only a broken English pattern gets here, and the unit tests catch those. The raw
            // pattern still says roughly what was meant.
            return english;
        }
    }
}
