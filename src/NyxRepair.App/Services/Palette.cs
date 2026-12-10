using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace NyxRepair.App.Services;

/// <summary>
/// Colours for severities and states. Immutable brushes, because view models are created and
/// updated from more than one thread and mutable brushes belong to the UI thread.
/// </summary>
public static class Palette
{
    public static readonly IBrush Error = new ImmutableSolidColorBrush(Color.Parse("#D13438"));
    public static readonly IBrush Warning = new ImmutableSolidColorBrush(Color.Parse("#CA8A04"));
    public static readonly IBrush Info = new ImmutableSolidColorBrush(Color.Parse("#2B88D8"));
    public static readonly IBrush Ok = new ImmutableSolidColorBrush(Color.Parse("#2E9E44"));
    public static readonly IBrush Muted = new ImmutableSolidColorBrush(Color.Parse("#8A8A8A"));

    public static IBrush For(Severity severity) => severity switch
    {
        Severity.Error => Error,
        Severity.Warning => Warning,
        _ => Info,
    };

    public static IBrush For(Severity? severity) => severity is { } s ? For(s) : Muted;

    public static IBrush For(LogLevel level) => level switch
    {
        LogLevel.Error => Error,
        LogLevel.Warning => Warning,
        LogLevel.Success => Ok,
        LogLevel.Debug => Muted,
        _ => Info,
    };

    public static IBrush For(FixRisk risk) => risk switch
    {
        FixRisk.High => Error,
        FixRisk.Medium => Warning,
        _ => Ok,
    };
}
