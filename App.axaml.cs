using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using QuakeO.Configuration;
using QuakeO.Services;
using QuakeO.Views;

namespace QuakeO;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settings = AppSettings.Load(AppContext.BaseDirectory);
            var autoStarted = desktop.Args?.Contains(LoginStartup.Argument) == true;
            string? startupError = null;
            try
            {
                // Also honor manual TOML edits and refresh the command if the application moved.
                LoginStartup.SetEnabled(settings.AutoStart);
            }
            catch (Exception ex)
            {
                startupError = string.Format(Strings.StartupSyncError, ex.Message);
            }
            if (autoStarted && !settings.AutoStart)
            {
                // A stale login entry may launch us after the user disabled startup in TOML.
                Dispatcher.UIThread.Post(() => desktop.Shutdown());
                base.OnFrameworkInitializationCompleted();
                return;
            }
            var window = new MainWindow(settings, connectEarly: true) { StartupError = startupError };
            window.ConfigureLaunch(autoStarted);
            window.Activated += OnFirstActivation;
            desktop.MainWindow = window;
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;

            RegisterTray(window);
            desktop.Exit += (_, _) =>
            {
                TrayIcon.SetIcons(this, null);
                window.InstallUpdateOnExit();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void OnFirstActivation(object? sender, EventArgs e)
    {
        if (sender is not MainWindow window || window.WindowState == WindowState.Minimized)
            return;
        window.Activated -= OnFirstActivation;
        var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (!string.IsNullOrEmpty(data))
            window.ShowSettingsHintOnce(Path.Combine(data, "QuakeO"));
    }

    internal void RegisterTray(MainWindow window)
    {
        var open = new NativeMenuItem(Strings.TrayOpen);
        var quit = new NativeMenuItem(Strings.TrayQuit);
        open.Click += (_, _) => window.RestoreFromTray();
        quit.Click += (_, _) => window.ExitApplication();
        var tray = new TrayIcon
        {
            Icon = window.Icon,
            ToolTipText = Strings.AppTitle,
            Menu = new NativeMenu { Items = { open, new NativeMenuItemSeparator(), quit } },
            IsVisible = true
        };
        tray.Clicked += (_, _) => window.RestoreFromTray();
        // Avalonia creates the platform icon when the collection is attached.
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        window.EnableTray(tray);
    }
}
