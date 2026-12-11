using System.ComponentModel;
using Avalonia.Data;

namespace NyxRepair.App.Localization;

/// <summary>
/// <c>{loc:Tr Scan.Title}</c> in XAML: the text of a Strings.resx key, which follows a
/// language change while the app is open. Keys are checked against Strings.resx by a test,
/// since XAML can't use the generated class for them.
/// </summary>
public sealed class TrExtension
{
    public TrExtension()
    {
    }

    public TrExtension(string key)
    {
        Key = key;
    }

    public string Key { get; set; } = "";

    // Shaped like Avalonia's own ReflectionBindingExtension, which the XAML compiler knows how
    // to assign to a property.
    public Binding ProvideValue(IServiceProvider serviceProvider) =>
        new(nameof(LocalizedText.Value), BindingMode.OneWay) { Source = LocalizedText.For(Key) };
}

/// <summary>One key's text, telling its bindings when the language changes.</summary>
public sealed class LocalizedText : INotifyPropertyChanged
{
    // One per key, shared by every binding to it, so the subscriptions below never grow
    // past the number of keys however often views are rebuilt.
    private static readonly Dictionary<string, LocalizedText> Cache = new(StringComparer.Ordinal);

    private readonly string _key;

    private LocalizedText(string key)
    {
        _key = key;
        Localizer.LanguageChanged += () => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Value => Localizer.Get(_key);

    public static LocalizedText For(string key)
    {
        lock (Cache)
        {
            if (!Cache.TryGetValue(key, out var text))
            {
                text = new LocalizedText(key);
                Cache[key] = text;
            }

            return text;
        }
    }
}
