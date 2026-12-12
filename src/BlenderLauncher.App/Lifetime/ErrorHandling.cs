using System.Runtime.InteropServices;
using Avalonia.Threading;
using BlenderLauncher.App.Localisation;
using BlenderLauncher.App.Services;
using BlenderLauncher.Core;
using BlenderLauncher.Core.Logging;
using BlenderLauncher.Platform.Windows.Tray;

namespace BlenderLauncher.App.Lifetime;

/// <summary>
/// Unhandled errors. Every handler logs the exception with the version and OS. Exceptions on the UI thread are
/// marked handled and shown in an error window with "Open log folder", so the launcher carries on instead of closing
/// silently; an unobserved task exception is logged and observed; an AppDomain exception (fatal) is logged, the log
/// flushed and the tray icon removed (Explorer would otherwise keep a dead one) before the process ends.
/// </summary>
internal static class ErrorHandling
{
    private const int MaxDialogs = 3;
    private static int _dialogsShown;
    private static bool _dialogOpen;
    private static bool _processHandlersInstalled;
    private static bool _uiHandlerInstalled;

    /// <summary>The log to write to; null before it is open and after it is closed (then a temp file is used).</summary>
    public static Log? Log { get; set; }

    /// <summary>The folder "Open log folder" opens.</summary>
    public static string? LogFolder { get; set; }

    /// <summary>AppDomain and TaskScheduler handlers. Call first thing in <c>Main</c>.</summary>
    public static void InstallProcessHandlers()
    {
        if (_processHandlersInstalled)
        {
            return;
        }

        _processHandlersInstalled = true;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Write($"AppDomain, terminating={e.IsTerminating}", e.ExceptionObject as Exception);
            try
            {
                Log?.Flush();
            }
            catch (Exception)
            {
                // Nothing more can be done while the process is going down.
            }

            try
            {
                ShellTrayIcon.RemoveAllIcons();
            }
            catch (Exception)
            {
                // As above.
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Write("unobserved task", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>The UI dispatcher handler. Call once Avalonia is running.</summary>
    public static void InstallUiHandler()
    {
        if (_uiHandlerInstalled)
        {
            return;
        }

        _uiHandlerInstalled = true;
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            e.Handled = true;
            Write("UI thread", e.Exception);
            ShowDialog(e.Exception);
        };
    }

    /// <summary>The log line's header: where it came from, the version and the OS.</summary>
    public static string Header(string source) =>
        $"Unhandled exception ({source}); {AppIdentity.DisplayName} {AppIdentity.Version}; " +
        $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}; {RuntimeInformation.FrameworkDescription}";

    /// <summary>
    /// A start-up failure before Avalonia (the log or the settings could not be opened): written as an unhandled
    /// exception would be, with the log flushed. Returns the file it went to, or null when nothing could be written.
    /// </summary>
    public static string? WriteStartupFailure(Exception exception)
    {
        var file = Write("start-up", exception);
        if (Log is { } log)
        {
            try
            {
                log.Flush();
            }
            catch (Exception)
            {
                // The file named is still the best place to look.
            }
        }

        return file;
    }

    /// <summary>Writes to the log, or to a crash file in the temp folder when there is none; returns the file.</summary>
    private static string? Write(string source, Exception? exception)
    {
        var header = Header(source);
        if (Log is { } log)
        {
            log.Error(header, exception);
            return log.FilePath;
        }

        try
        {
            var file = Path.Combine(Path.GetTempPath(), AppIdentity.TechnicalId + "-crash.log");
            File.AppendAllText(file, $"{DateTimeOffset.Now:O} {header}{Environment.NewLine}{exception}{Environment.NewLine}");
            return file;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // No log and no temp folder: nothing left to write to.
            return null;
        }
    }

    private static void ShowDialog(Exception exception)
    {
        if (_dialogOpen || _dialogsShown >= MaxDialogs)
        {
            return;
        }

        _dialogsShown++;
        _dialogOpen = true;
        try
        {
            var shown = DialogService.ErrorAsync(
                Loc.Tr("ui.error.title"),
                Loc.Tr("ui.error.message"),
                details: $"{exception.GetType().FullName}: {exception.Message}{Environment.NewLine}{exception.StackTrace}",
                logFolder: LogFolder);
            shown.ContinueWith(_ => _dialogOpen = false, TaskScheduler.FromCurrentSynchronizationContext());
        }
        catch (Exception e)
        {
            _dialogOpen = false;
            Write("error dialog", e);
        }
    }
}
