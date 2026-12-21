using Avalonia;
using Avalonia.Media;

namespace QuakeO;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(new FontManagerOptions
            {
                DefaultFamilyName = "fonts:Inter#Inter",
                FontFallbacks =
                [
                    new FontFallback { FontFamily = new FontFamily("avares://QuakeO/Fonts#Noto Sans SC") },
                    new FontFallback { FontFamily = new FontFamily("avares://QuakeO/Fonts#Noto Sans JP") }
                ]
            })
            .LogToTrace();
}
