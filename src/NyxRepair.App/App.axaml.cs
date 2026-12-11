using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using NyxRepair.App.Views;
using Serilog;

namespace NyxRepair.App;

public partial class App : Application
{
    private ServiceProvider? _services;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // An exception in a handler on the UI thread would otherwise end the app. It is
        // logged and shown instead, and the app carries on.
        Dispatcher.UIThread.UnhandledException += OnUnhandledException;

        var services = ConfigureServices();
        _services = services;

        // One logger for everything: the static one for crash handlers that have no services
        // to ask, and Avalonia's own, which otherwise only reaches a debugger.
        var context = services.GetRequiredService<RepairContext>();
        Log.Logger = context.Log;
        Avalonia.Logging.Logger.Sink = new AvaloniaLogSink(context.Log);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // The view model first: making it makes the context, which switches to the saved
            // language, so the window's text comes up in it from the start.
            var viewModel = services.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow { DataContext = viewModel };
            services.GetRequiredService<StorageService>().Attach(window);
            desktop.MainWindow = window;
            desktop.Exit += (_, e) =>
            {
                Log.Information("NyxRepair is closing with exit code {ExitCode}", e.ApplicationExitCode);

                // Avalonia may still log while it shuts down, after the logger is closed.
                Avalonia.Logging.Logger.Sink = null;

                // Disposing the context flushes and closes the log files.
                services.Dispose();
            };

            if (RepairHost.BitnessProblem is { } bitness)
            {
                // Said as soon as the window is up; every check and fix refuses anyway, and
                // without this the user would only see a page of skipped checks.
                window.Opened += (_, _) => _ = services.GetRequiredService<IDialogService>().ShowAsync(Strings.App.WrongBuild, bitness);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<LogFeed>();
        services.AddSingleton(sp => RepairHost.CreateContext("app", logging => logging.WriteTo.Sink(sp.GetRequiredService<LogFeed>())));
        services.AddSingleton(sp => RepairEngine.CreateDefault(sp.GetRequiredService<RepairContext>()));
        services.AddSingleton<DialogViewModel>();
        services.AddSingleton<IDialogService>(sp => sp.GetRequiredService<DialogViewModel>());
        services.AddSingleton<ActivityService>();
        services.AddSingleton<StorageService>();
        services.AddSingleton<NavigationService>();
        services.AddSingleton<FixWorkflow>();
        services.AddSingleton<OverviewViewModel>();
        services.AddSingleton<ScanViewModel>();
        services.AddSingleton<ToolsViewModel>();
        services.AddSingleton<SourcesViewModel>();
        services.AddSingleton<HistoryViewModel>();
        services.AddSingleton<LogViewModel>();
        services.AddSingleton<MainWindowViewModel>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    private void OnUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        var file = CrashLog.Write("Unhandled exception on the UI thread", e.Exception);
        try
        {
            _services?.GetService<IDialogService>()?.ShowAsync(
                Strings.App.Unexpected,
                Strings.App.UnexpectedText,
                $"{e.Exception.Message}{Environment.NewLine}{file}");
        }
        catch (Exception)
        {
            // Showing the error must never be what takes the app down.
        }
    }
}
