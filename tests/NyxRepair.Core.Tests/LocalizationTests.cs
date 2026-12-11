using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Text.RegularExpressions;
using Jeffijoe.MessageFormat;
using NyxRepair.Core.Localization;

namespace NyxRepair.Core.Tests;

public partial class LocalizationTests
{
    private static readonly ResourceManager Resources = new("NyxRepair.Core.Localization.Strings", typeof(Localizer).Assembly);

    // Counts that land in different plural forms in the languages people are likely to add.
    private static readonly long[] Counts = [0, 1, 2, 5, 21, 101];

    [Fact]
    public void EveryTextHasAMemberAndEveryMemberAText()
    {
        // Fails when Strings.resx changed and tools/localization/generate_strings.py wasn't run.
        var keys = Texts(CultureInfo.InvariantCulture).Keys.Order(StringComparer.Ordinal).ToList();
        var members = Members().Select(m => m.Key).Order(StringComparer.Ordinal).ToList();

        Assert.NotEmpty(keys);
        Assert.Equal(keys, members);
    }

    [Fact]
    public void EveryEnglishPatternFormats()
    {
        var members = Members().ToDictionary(m => m.Key, m => m.Parameters);
        foreach (var (key, pattern) in Texts(CultureInfo.InvariantCulture))
        {
            foreach (var count in Counts)
            {
                // Throws on a pattern that doesn't parse or names an argument the member doesn't pass.
                MessageFormatter.Format(pattern, Sample(members[key], count), CultureInfo.GetCultureInfo("en"));
            }
        }
    }

    [Fact]
    public void TranslationsMatchTheEnglishText()
    {
        var members = Members().ToDictionary(m => m.Key, m => m.Parameters);
        foreach (var name in Strings.Translations)
        {
            var culture = CultureInfo.GetCultureInfo(name);
            var translated = Texts(culture);
            Assert.True(translated.Count > 0, $"There is no {name} text in the build.");
            foreach (var (key, pattern) in translated)
            {
                Assert.True(members.TryGetValue(key, out var parameters), $"{name}: {key} isn't in Strings.resx.");
                foreach (var count in Counts)
                {
                    MessageFormatter.Format(pattern, Sample(parameters, count), culture);
                }

                foreach (var parameter in parameters ?? Array.Empty<ParameterInfo>())
                {
                    Assert.True(pattern.Contains("{" + parameter.Name, StringComparison.Ordinal), $"{name}: {key} leaves out {{{parameter.Name}}}.");
                }
            }
        }
    }

    [Fact]
    public void TheTranslationListMatchesTheFiles()
    {
        var files = Directory.GetFiles(SourceFolder(Path.Combine("src", "NyxRepair.Core", "Localization")), "Strings.*.resx")
            .Select(f => Path.GetFileNameWithoutExtension(f)["Strings.".Length..])
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.Equal(files, Strings.Translations.Order(StringComparer.OrdinalIgnoreCase).ToList());
    }

    [Fact]
    public void EveryViewKeyIsAPlainText()
    {
        var members = Members().ToDictionary(m => m.Key, m => m.Parameters);
        var views = Directory.GetFiles(SourceFolder(Path.Combine("src", "NyxRepair.App")), "*.axaml", SearchOption.AllDirectories);
        Assert.NotEmpty(views);
        foreach (var view in views)
        {
            foreach (Match match in TrPattern().Matches(File.ReadAllText(view)))
            {
                var key = match.Groups[1].Value;
                Assert.True(members.TryGetValue(key, out var parameters), $"{Path.GetFileName(view)}: {key} isn't in Strings.resx.");
                Assert.True(parameters is null, $"{Path.GetFileName(view)}: {key} takes arguments, which {{loc:Tr}} can't pass.");
            }
        }
    }

    [Fact]
    public void ReadsTheEmbeddedText()
    {
        Assert.Equal("Cancel", Localizer.InEnglish(() => Strings.Common.Cancel));
        Assert.Equal("1 leftover record from removed packages", Localizer.InEnglish(() => Strings.Checks.Records.Leftovers.Title(1)));
        Assert.Equal("3 leftover records from removed packages", Localizer.InEnglish(() => Strings.Checks.Records.Leftovers.Title(3)));
        Assert.Equal("Manual", Localizer.InEnglish(() => Strings.Common.StartType.Name("Manual")));
        Assert.Equal("Automatic (delayed start)", Localizer.InEnglish(() => Strings.Common.StartType.Delayed("Automatic")));
    }

    [Fact]
    public void JoinsListsTheEnglishWay()
    {
        Assert.Equal("", Localizer.InEnglish(() => Localizer.JoinAnd([])));
        Assert.Equal("A", Localizer.InEnglish(() => Localizer.JoinAnd(["A"])));
        Assert.Equal("A and B", Localizer.InEnglish(() => Localizer.JoinAnd(["A", "B"])));
        Assert.Equal("A, B and C", Localizer.InEnglish(() => Localizer.JoinAnd(["A", "B", "C"])));
    }

    [Fact]
    public void RefusesNamesThatArentLanguages()
    {
        var before = CultureInfo.CurrentUICulture;

        Assert.False(Localizer.Use("not a language"));
        Assert.Equal(before, CultureInfo.CurrentUICulture);
    }

    private static Dictionary<string, string> Texts(CultureInfo culture)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var set = Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
        if (set is null)
        {
            return texts;
        }

        foreach (DictionaryEntry entry in set)
        {
            if (entry.Value is string value)
            {
                texts[(string)entry.Key] = value;
            }
        }

        return texts;
    }

    /// <summary>The members of the generated class by key; a property has no parameters.</summary>
    private static IEnumerable<(string Key, ParameterInfo[]? Parameters)> Members(Type? type = null, string prefix = "")
    {
        type ??= typeof(Strings);
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Static).Where(p => p.PropertyType == typeof(string)))
        {
            yield return (prefix + property.Name, null);
        }

        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName && m.ReturnType == typeof(string)))
        {
            yield return (prefix + method.Name, method.GetParameters());
        }

        foreach (var nested in type.GetNestedTypes(BindingFlags.Public))
        {
            foreach (var member in Members(nested, prefix + nested.Name + "."))
            {
                yield return member;
            }
        }
    }

    /// <summary>Counts for the plural arguments and text for the rest, the way the generated members pass them.</summary>
    private static Dictionary<string, object?> Sample(ParameterInfo[]? parameters, long count) =>
        (parameters ?? Array.Empty<ParameterInfo>()).ToDictionary(p => p.Name!, p => p.ParameterType == typeof(long) ? count : (object?)"x", StringComparer.Ordinal);

    private static string SourceFolder(string relative)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var candidate = Path.Combine(folder.FullName, relative);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException($"{relative} wasn't found above {AppContext.BaseDirectory}.");
    }

    [GeneratedRegex(@"\{loc:Tr ([\w.]+)\}")]
    private static partial Regex TrPattern();
}
