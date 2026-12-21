using System.Runtime.InteropServices;

namespace QuakeO.Views;

// Native window managers can consume Alt+F4 and send only a close request.
internal static class CloseShortcut
{
    internal static bool IsAltF4Down()
    {
        if (OperatingSystem.IsWindows())
            return GetKeyState(0x12) < 0 && GetKeyState(0x73) < 0; // VK_MENU, VK_F4
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            return false;

        try
        {
            var display = XOpenDisplay(0);
            if (display == 0)
                return false;
            try
            {
                var keys = new byte[32];
                XQueryKeymap(display, keys);
                bool Down(nuint symbol)
                {
                    var code = XKeysymToKeycode(display, symbol);
                    return code != 0 && (keys[code / 8] & (1 << (code % 8))) != 0;
                }
                return Down(0xffc1) && (Down(0xffe9) || Down(0xffea)); // F4, Alt_L, Alt_R
            }
            finally
            {
                XCloseDisplay(display);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    [DllImport("libX11.so.6")]
    private static extern nint XOpenDisplay(nint name);

    [DllImport("libX11.so.6")]
    private static extern int XQueryKeymap(nint display, [Out] byte[] keys);

    [DllImport("libX11.so.6")]
    private static extern byte XKeysymToKeycode(nint display, nuint symbol);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(nint display);
}
