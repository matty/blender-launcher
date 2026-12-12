using System.Runtime.InteropServices;
using BlenderLauncher.App.Cli;

namespace BlenderLauncher.App.Lifetime;

/// <summary>
/// Errors that end the process before Avalonia can show a window (the log or settings cannot be opened, the running
/// launcher does not answer). The exe uses the GUI subsystem, so without this they would pass silently: they are printed
/// to the console it was started from, or else shown in a native message box, which needs nothing that may have failed.
/// </summary>
internal static partial class StartupMessage
{
    private const uint MbOk = 0x0;
    private const uint MbIconError = 0x10;
    private const uint MbIconWarning = 0x30;
    private const uint MbSetForeground = 0x10000;

    public static void Error(string title, string text) => Show(title, text, MbIconError);

    public static void Warning(string title, string text) => Show(title, text, MbIconWarning);

    private static void Show(string title, string text, uint icon)
    {
        if (CliOutput.HasConsole)
        {
            CliOutput.Error(text);
            return;
        }

        // Off-screen test runs (--window-pos) must never block on a box nobody can see.
        if (WindowPositionOverride.IsActive)
        {
            return;
        }

        _ = MessageBoxW(0, text, title, MbOk | icon | MbSetForeground);
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint owner, string text, string caption, uint type);
}
