using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BlenderLauncher.App.DesignData;
using BlenderLauncher.App.Services;
using BlenderLauncher.App.ViewModels;
using BlenderLauncher.App.ViewModels.Detail;
using BlenderLauncher.App.ViewModels.Rows;
using BlenderLauncher.App.Views;

namespace BlenderLauncher.App.Tests.Detail;

/// <summary>
/// Actions that must not pretend: no simulation in a live app whose services are missing, no removal racing a launch,
/// option check boxes that show what happened, and failures that reach the user.
/// </summary>
public class ActionSafetyTests
{
    private const string StillStarting = "The launcher is still starting. Try again in a moment.";

    // ------------------------------------------------------------------ sample mode versus services not attached

    [AvaloniaFact]
    public void Sample_data_is_sample_mode_and_a_bare_shell_is_not()
    {
        Assert.True(SampleData.CreateMainWindowViewModel().IsSampleMode);
        Assert.False(new MainWindowViewModel().IsSampleMode);
    }

    [AvaloniaFact]
    public async Task Check_for_builds_without_services_says_still_starting_instead_of_up_to_date()
    {
        var shell = new MainWindowViewModel();

        await shell.CheckForBuildsAsync(forced: false);

        Assert.False(shell.IsChecking);
        Assert.Equal(StillStarting, shell.Toasts.Text);
    }

    [AvaloniaFact]
    public void Actions_without_services_in_a_live_app_are_not_simulated()
    {
        var shell = new MainWindowViewModel();
        var row = SampleRow(r => !r.IsRunning && !r.IsFavourite);

        shell.Actions.Launch(row);
        Assert.False(row.IsStarting);
        Assert.Equal(0, row.RunningCount);
        Assert.Equal(StillStarting, shell.Toasts.Text);

        shell.Toasts.Clear();
        _ = shell.Actions.SetFavouriteAsync(row, true);
        Assert.False(row.IsFavourite);
        Assert.Equal(StillStarting, shell.Toasts.Text);
    }

    [AvaloniaFact]
    public async Task Services_failure_stays_in_the_status_bar_and_is_what_actions_show()
    {
        var shell = new MainWindowViewModel();

        shell.ServicesFailed("The services could not start.");
        Assert.Equal("The services could not start.", shell.ServicesError);
        Assert.Equal("The services could not start.", shell.StatusBar.StatusText);

        shell.Toasts.Clear();
        await shell.CheckForBuildsAsync(forced: false);
        Assert.Equal("The services could not start.", shell.Toasts.Text);
    }

    // ------------------------------------------------------------------ removal

    [AvaloniaFact]
    public async Task A_build_started_while_the_question_was_open_is_not_removed()
    {
        var shell = SampleData.CreateMainWindowViewModel();
        var row = shell.Catalog.Installed.First(r => !r.IsRunning);
        // The tray or a hotkey starts the build while the confirmation is on screen.
        shell.Actions.Ui = new DelegateUi(() => row.RunningCount = 1);

        await shell.Actions.RemoveAsync(row);

        Assert.Contains(row, shell.Catalog.Installed);
        Assert.False(row.IsRemoving);
        Assert.Equal("Quit running instances before removing this build", shell.Toasts.Text);
    }

    [AvaloniaFact]
    public async Task A_build_being_removed_is_not_removed_twice_nor_launched()
    {
        var shell = SampleData.CreateMainWindowViewModel();
        var ui = new DetailPanelTests.ScriptedUi { Answer = 0 };
        shell.Actions.Ui = ui;
        var row = shell.Catalog.Installed.First(r => !r.IsRunning);
        row.IsRemoving = true;

        await shell.Actions.RemoveAsync(row);
        Assert.Null(ui.LastTitle); // no second question
        Assert.Contains(row, shell.Catalog.Installed);

        shell.Actions.Launch(row);
        Assert.False(row.IsStarting);

        var menu = new BuildContextMenuViewModel(shell, row);
        Assert.False(menu.Find(BuildMenuIds.Remove)!.IsEnabled);
        Assert.False(menu.Find(BuildMenuIds.Launch)!.IsEnabled);

        shell.SelectedInstalled = row;
        var detail = Assert.IsType<InstalledDetailViewModel>(shell.Detail.Current);
        Assert.False(detail.LaunchCommand.CanExecute(null));
        Assert.False(detail.RemoveCommand.CanExecute(null));
        row.IsRemoving = false;
        Assert.True(detail.LaunchCommand.CanExecute(null));
        Assert.True(detail.RemoveCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task Declining_the_removal_leaves_the_row_usable()
    {
        var shell = SampleData.CreateMainWindowViewModel();
        shell.Actions.Ui = new DetailPanelTests.ScriptedUi { Answer = 1 };
        var row = shell.Catalog.Installed.First(r => !r.IsRunning);

        await shell.Actions.RemoveAsync(row);

        Assert.Contains(row, shell.Catalog.Installed);
        Assert.False(row.IsRemoving);
    }

    // ------------------------------------------------------------------ option check boxes

    [AvaloniaFact]
    public void Portable_is_refused_while_the_build_runs_and_the_check_box_is_told_to_read_back()
    {
        var shell = SampleData.CreateMainWindowViewModel();
        var running = shell.Catalog.Installed.First(r => r.IsRunning && r.IsRecognised);
        shell.SelectedInstalled = running;
        var detail = Assert.IsType<InstalledDetailViewModel>(shell.Detail.Current);
        var before = running.IsPortable;
        var notified = 0;
        detail.PropertyChanged += (_, e) => notified += e.PropertyName == nameof(InstalledDetailViewModel.IsPortable) ? 1 : 0;

        detail.IsPortable = !before;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(before, running.IsPortable);
        Assert.Equal(before, detail.IsPortable);
        Assert.True(notified > 0);
        Assert.Equal("Quit running instances of this build first", shell.Toasts.Text);
    }

    // ------------------------------------------------------------------ fire and forget

    [AvaloniaFact]
    public void A_forgotten_task_that_fails_is_toasted()
    {
        var toasts = new ToastService();

        Task.FromException(new IOException("disk on fire")).Forget(toasts, () => null, "test");
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("That did not work: disk on fire", toasts.Text);
    }

    [AvaloniaFact]
    public void A_forgotten_task_that_is_cancelled_is_silent()
    {
        var toasts = new ToastService();

        Task.FromCanceled(new CancellationToken(canceled: true)).Forget(toasts, () => null, "test");
        Dispatcher.UIThread.RunJobs();

        Assert.Null(toasts.Text);
    }

    // ------------------------------------------------------------------ accessibility

    [AvaloniaFact]
    public void Icon_and_row_buttons_have_accessible_names()
    {
        var window = new MainWindow(SampleData.CreateMainWindowViewModel()) { Width = 1400, Height = 820 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var buttons = window.GetVisualDescendants().OfType<Button>().ToList();
        var settings = Assert.Single(buttons, b => b.Name == "SettingsButton");
        Assert.Equal("Settings", AutomationProperties.GetName(settings));

        var navigation = buttons.Where(b => b.Classes.Contains("nav-item") && b.Name != "SettingsButton").ToList();
        Assert.NotEmpty(navigation);
        Assert.All(navigation, b => Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(b))));

        var launch = buttons.Where(b => b.Classes.Contains("launch") && b.IsVisible).ToList();
        Assert.NotEmpty(launch);
        Assert.All(launch, b => Assert.Equal("Launch", AutomationProperties.GetName(b)));
        window.Close();
    }

    private static InstalledBuildRowViewModel SampleRow(Func<InstalledBuildRowViewModel, bool> where) =>
        SampleData.CreateMainWindowViewModel().Catalog.Installed.First(where);

    // Answers "Yes" to every question, running a side effect first.
    private sealed class DelegateUi(Action whileAsking) : IBuildActionsUi
    {
        public Task<int> AskAsync(string title, string message, IReadOnlyList<PromptButton> buttons)
        {
            whileAsking();
            return Task.FromResult(0);
        }

        public Task<string?> AskTextAsync(string title, string message, string initial, string confirmText) => Task.FromResult<string?>(null);

        public Task<bool> SetClipboardTextAsync(string text) => Task.FromResult(true);

        public Task<string?> PickSaveFileAsync(string title, string suggestedName, string extension, string? startFolder) => Task.FromResult<string?>(null);

        public void OpenWithShell(string target)
        {
        }
    }
}
