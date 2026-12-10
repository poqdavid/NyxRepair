using Avalonia.Media;
using Avalonia.Media.Immutable;
using Serilog.Events;

namespace NyxRepair.App.Services;

/// <summary>
/// Colours and glyphs for severities and states. Immutable brushes, because view models are
/// created and updated from more than one thread and mutable brushes belong to the UI thread.
/// Each colour has a soft twin for chip and badge backgrounds, which reads on light and dark.
/// </summary>
public static class Palette
{
    public static readonly IBrush Error = Brush("#EF4444");
    public static readonly IBrush Warning = Brush("#F59E0B");
    public static readonly IBrush Info = Brush("#4C9AFF");
    public static readonly IBrush Ok = Brush("#22C55E");
    public static readonly IBrush Muted = Brush("#8E91A7");
    public static readonly IBrush Accent = Brush("#8B6CFF");

    public static readonly IBrush ErrorSoft = Brush("#2EEF4444");
    public static readonly IBrush WarningSoft = Brush("#2EF59E0B");
    public static readonly IBrush InfoSoft = Brush("#2E4C9AFF");
    public static readonly IBrush OkSoft = Brush("#2E22C55E");
    public static readonly IBrush MutedSoft = Brush("#228E91A7");
    public static readonly IBrush AccentSoft = Brush("#2E8B6CFF");

    // Segoe Fluent Icons and Segoe MDL2 Assets share these code points.
    public const string GlyphCheck = "\uE73E";
    public const string GlyphWarning = "\uE7BA";
    public const string GlyphError = "\uEA39";
    public const string GlyphInfo = "\uE946";
    public const string GlyphSync = "\uE895";
    public const string GlyphDash = "\uE738";
    public const string GlyphCancel = "\uE711";
    public const string GlyphShield = "\uEA18";
    public const string GlyphAdmin = "\uE7EF";
    public const string GlyphRepair = "\uE90F";
    public const string GlyphUndo = "\uE7A7";

    public static IBrush For(Severity severity) => severity switch
    {
        Severity.Error => Error,
        Severity.Warning => Warning,
        _ => Info,
    };

    public static IBrush For(Severity? severity) => severity is { } s ? For(s) : Muted;

    public static IBrush SoftFor(Severity severity) => severity switch
    {
        Severity.Error => ErrorSoft,
        Severity.Warning => WarningSoft,
        _ => InfoSoft,
    };

    public static string GlyphFor(Severity severity) => severity switch
    {
        Severity.Error => GlyphError,
        Severity.Warning => GlyphWarning,
        _ => GlyphInfo,
    };

    public static IBrush For(LogEvent logEvent) => logEvent.Level switch
    {
        LogEventLevel.Fatal or LogEventLevel.Error => Error,
        LogEventLevel.Warning => Warning,
        LogEventLevel.Debug or LogEventLevel.Verbose => Muted,
        _ when logEvent.IsSuccess() => Ok,
        _ => Info,
    };

    public static IBrush For(FixRisk risk) => risk switch
    {
        FixRisk.High => Error,
        FixRisk.Medium => Warning,
        _ => Ok,
    };

    public static IBrush SoftFor(FixRisk risk) => risk switch
    {
        FixRisk.High => ErrorSoft,
        FixRisk.Medium => WarningSoft,
        _ => OkSoft,
    };

    private static IBrush Brush(string color) => new ImmutableSolidColorBrush(Color.Parse(color));
}
