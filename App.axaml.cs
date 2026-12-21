using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using QuakeO.Configuration;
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
            var window = new MainWindow(settings);
            desktop.MainWindow = window;
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;

            RegisterTray(window);
            desktop.Exit += (_, _) => TrayIcon.SetIcons(this, null);
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal void RegisterTray(MainWindow window)
    {
        var open = new NativeMenuItem("打开界面");
        var quit = new NativeMenuItem("退出");
        open.Click += (_, _) => window.RestoreFromTray();
        quit.Click += (_, _) => window.ExitApplication();
        var tray = new TrayIcon
        {
            Icon = window.Icon,
            ToolTipText = "QuakeO 地震预警",
            Menu = new NativeMenu { Items = { open, new NativeMenuItemSeparator(), quit } },
            IsVisible = true
        };
        tray.Clicked += (_, _) => window.RestoreFromTray();
        // Avalonia creates the platform icon when the collection is attached.
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        window.EnableTray(tray);
    }
}
