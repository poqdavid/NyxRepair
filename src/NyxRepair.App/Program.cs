using Avalonia;

namespace NyxRepair.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Last lines of defence: anything that gets this far is written down, so a crash can
        // be reported instead of the window just vanishing.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write("Unhandled exception", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog.Write("Unobserved task exception", e.Exception);
            e.SetObserved();
        };

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            CrashLog.Write("The app stopped", ex);
            return 1;
        }
    }

    // The designer and the previewer call this too, so it only configures.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
