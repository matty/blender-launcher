using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using BlenderLauncher.App.Cli;
using BlenderLauncher.App.Diagnostics;
using BlenderLauncher.App.Lifetime;
using BlenderLauncher.App.Localisation;
using BlenderLauncher.App.SelfTest;
using BlenderLauncher.App.Spikes;
using BlenderLauncher.App.Theme;
using BlenderLauncher.Core;
using BlenderLauncher.Platform.Windows.Ipc;

namespace BlenderLauncher.App;

public static class Program
{
    /// <summary>
    /// Entry point. Arguments that change how the process runs are handled here, before Avalonia starts.
    /// The hidden developer switches come first; then the command line (<see cref="CommandLine"/>) is parsed and
    /// dispatched.
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        // First, always: Velopack's installer, updater and uninstaller start the exe with hook arguments, and this runs
        // the hook and exits. Otherwise it records how this copy was installed (AppLocation).
        VelopackStartup.Run(args);

        if (SelfTestOptions.IsRequested(args))
        {
            return SelfTestHost.Run(args);
        }

        // Developer check of the live scrapers; prints and exits without starting Avalonia.
        if (DevScrape.IsRequested(args))
        {
            return DevScrape.Run(args);
        }

        // Developer checks of the install pipeline and launching.
        if (DevInstall.IsRequested(args))
        {
            return DevInstall.Run(args);
        }

        if (DevLaunch.IsRequested(args))
        {
            return DevLaunch.Run(args);
        }

        // Hidden: opens a spike window (or the theme gallery) for manual checking, for example `--spike titlebar`.
        if (ManualSpikes.GetRequested(args) is { } spike)
        {
            return ManualSpikes.Run(spike, args);
        }

        // The command line, before Avalonia starts.
        var cli = CommandLine.Parse(args);
        if (cli.Error is { } error)
        {
            WindowPositionOverride.Configure(args);
            return CliOutput.UsageError(args, error);
        }

        if (cli.Command == CliCommand.Help)
        {
            WindowPositionOverride.Configure(args);
            return CliOutput.Help(args);
        }

        // Test-only: redirect the shell integration's registry keys, folders and credentials to throwaway ones.
        if (TestIntegrationRoot.Configure(args) is { } rootError)
        {
            return CliOutput.UsageError(args, rootError);
        }

        ErrorHandling.InstallProcessHandlers();
        WindowPositionOverride.Configure(args);
        var sample = SampleMode.Parse(args);

        // Upstream's -set-library-folder: save the library, then continue normal startup (exit 1 if invalid, or if a
        // launcher is running: it owns the settings and would overwrite the change).
        if (sample is null && cli.SetLibraryFolder is { } libraryFolder && SetLibraryFolder.Apply(args, libraryFolder) is { } failed)
        {
            return failed;
        }

        // Commands; as upstream, they run before the single-instance check.
        switch (cli.Command)
        {
            case CliCommand.Register or CliCommand.Unregister or CliCommand.Uninstall or CliCommand.Update:
                return CliCommands.Run(args, cli);
            case CliCommand.Launch when cli.Cli:
                return CliLaunch.Run(cli);
            case CliCommand.Launch:
                return RunLaunchPicker(args, cli);
        }

        // Single instance. Sample-data runs stay out of it, so they never collide with a real run.
        InstancePipeServer? pipe = null;
        if (sample is null && !cli.Instanced)
        {
            pipe = InstancePipeServer.TryStart(InstancePipeServer.PipeNameFor(), InstanceRequestHub.HandleAsync);
            if (pipe is null && AppRestart.IsRestart(args))
            {
                // "Restart now": the old copy may still be closing; wait for it to release the pipe.
                var deadline = DateTime.UtcNow + AppRestart.PipeRetry;
                while (pipe is null && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(100);
                    pipe = InstancePipeServer.TryStart(InstancePipeServer.PipeNameFor(), InstanceRequestHub.HandleAsync);
                }
            }

            if (pipe is null)
            {
                if (SecondInstance.Run(args, new InstanceRequest(InstanceCommand.Show, AppIdentity.Version)) is { } code)
                {
                    return code;
                }

                // The pipe is owned but nobody answered: the running launcher is hung or still starting.
                StartupMessage.Warning(AppIdentity.DisplayName, Loc.Tr("ui.instance.not_responding"));
                return 1;
            }
        }

        try
        {
            App.Bootstrap = AppBootstrap.Load(args, sample, pipe, cli);
        }
        catch (Exception e)
        {
            // Nothing is on screen yet and the exe has no console of its own: say so, rather than vanish.
            return StartupFailed(e, pipe);
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>
    /// <see cref="AppBootstrap.Load"/> failed (the log or the settings could not be opened): the error is written where
    /// an unhandled one would be and shown with that file's path. Returns the exit code.
    /// </summary>
    private static int StartupFailed(Exception e, InstancePipeServer? pipe)
    {
        var file = ErrorHandling.WriteStartupFailure(e);
        try
        {
            pipe?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // Exiting anyway; the OS releases the pipe.
        }

        var text = $"{Loc.Tr("ui.error.startup_message")}{Environment.NewLine}{Environment.NewLine}{e.GetType().Name}: {e.Message}";
        if (file is not null)
        {
            text += Environment.NewLine + Environment.NewLine + Loc.Tr("ui.error.startup_log", ("file", file));
        }

        StartupMessage.Error(Loc.Tr("ui.error.startup_title"), text);
        return 1;
    }

    /// <summary>
    /// GUI <c>launch</c> and a double-clicked <c>.blend</c>. When only a file was given (the file association) and a
    /// launcher is running, the file is handed to it over the instance pipe and it opens the picker; otherwise this
    /// process shows the picker itself, without a main window, and exits once it closes.
    /// </summary>
    private static int RunLaunchPicker(string[] args, CliOptions cli)
    {
        var forward = cli is { File: { } file, VersionQuery: null, OpenLast: false, BlenderArgs.Count: 0, Instanced: false };
        if (forward && IsLauncherRunning())
        {
            var request = new InstanceRequest(InstanceCommand.Open, AppIdentity.Version, Path.GetFullPath(cli.File!));
            if (SecondInstance.Run(args, request) is { } code)
            {
                return code;
            }

            // The running launcher did not answer: show the picker here instead.
        }

        return LaunchPicker.RunStandalone(args, cli, LaunchPicker.RequestFor(cli));
    }

    /// <summary>
    /// True when a launcher (this user's) owns the single-instance pipe. Probed as a client, so the probe never holds
    /// the name itself and cannot make a launcher that starts at the same moment think it is the second instance.
    /// </summary>
    internal static bool IsLauncherRunning() => InstancePipeClient.IsServerRunning(InstancePipeServer.PipeNameFor());

    /// <summary>Also used by the XAML previewer and the headless tests.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseWin32()
            .UseSkia()
            .UseHarfBuzz()
            .ConfigureFonts(fonts => fonts.AddFontCollection(new AppFontCollection()))
            .With(AppFonts.CreateFontManagerOptions(CultureInfo.CurrentUICulture))
            .LogToTrace();
}
