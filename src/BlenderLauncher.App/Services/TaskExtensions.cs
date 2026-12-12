using BlenderLauncher.App.Localisation;
using BlenderLauncher.Core.Logging;

namespace BlenderLauncher.App.Services;

/// <summary>Fire-and-forget tasks whose failures are still seen.</summary>
public static class TaskExtensions
{
    /// <summary>
    /// Lets <paramref name="task"/> run without waiting for it. When it faults, the exception is logged to
    /// <paramref name="log"/> (read when it happens: the log may arrive later) and toasted, rather than being lost as
    /// an unobserved task exception; a cancellation is ignored.
    /// </summary>
    /// <param name="what">What was running, for the log.</param>
    public static void Forget(this Task task, ToastService toasts, Func<Log?> log, string? what = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(toasts);
        ArgumentNullException.ThrowIfNull(log);
        if (task.IsCompletedSuccessfully)
        {
            return;
        }

        _ = ObserveAsync(task, toasts, log, what);
    }

    private static async Task ObserveAsync(Task task, ToastService toasts, Func<Log?> log, string? what)
    {
        try
        {
            await task.ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Cancelled on purpose.
        }
        catch (Exception e)
        {
            log()?.Error($"Unexpected failure in {what ?? "a background action"}", e);
            toasts.Show(Loc.Tr("ui.menu.toast.failed", ("error", e.Message)));
        }
    }
}
