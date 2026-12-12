using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using BlenderLauncher.Core;

namespace BlenderLauncher.Platform.Windows.Ipc;

/// <summary>
/// Single-instance pipe. The first instance owns the pipe and answers one-line UTF-8 requests (for
/// example "show" or a command line); later instances send their request and exit. The pipe is
/// restricted to the current user (<see cref="PipeOptions.CurrentUserOnly"/>), and its name carries the user's SID
/// (<see cref="PipeNameFor"/>), so each Windows user signed in at once (fast user switching, Remote Desktop) has their
/// own launcher and no other user can take the name first.
/// </summary>
public sealed class InstancePipeServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly Func<string, CancellationToken, Task<string>> _handler;
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(5);
    private static readonly Lazy<string> UserSuffix = new(CurrentUserSuffix);
    private readonly CancellationTokenSource _cts = new();
    private NamedPipeServerStream? _listening;
    private Task? _loop;

    private InstancePipeServer(string pipeName, Func<string, CancellationToken, Task<string>> handler, NamedPipeServerStream first)
    {
        _pipeName = pipeName;
        _handler = handler;
        _listening = first;
    }

    /// <summary>
    /// Called (on a thread-pool thread) when serving fails; the server carries on listening. Set it once a log is
    /// open: the pipe starts before the log does.
    /// </summary>
    public Action<Exception>? Error { get; set; }

    /// <summary>
    /// The production pipe name for the current Windows user (<see cref="AppIdentity.InstancePipeName"/>, then the
    /// user's SID), plus an optional suffix for tests. Every process that starts, probes or sends to the launcher's
    /// pipe uses this, so they all agree on the name.
    /// </summary>
    public static string PipeNameFor(string suffix = "") => AppIdentity.InstancePipeName + UserSuffix.Value + suffix;

    private static string CurrentUserSuffix()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User is { } sid ? "-" + sid.Value : "";
    }

    /// <summary>
    /// Creates the first pipe instance and starts serving. Returns null when another process already
    /// owns the pipe, which means this process is the second instance.
    /// </summary>
    /// <param name="handler">Called on a thread-pool thread with each request; returns the reply line.</param>
    public static InstancePipeServer? TryStart(string pipeName, Func<string, CancellationToken, Task<string>> handler)
    {
        NamedPipeServerStream first;
        try
        {
            first = CreateInstance(pipeName, firstInstance: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // FILE_FLAG_FIRST_PIPE_INSTANCE fails with access denied when the pipe already exists.
            return null;
        }

        var server = new InstancePipeServer(pipeName, handler, first);
        server._loop = Task.Run(server.ServeAsync);
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                // Shutdown must carry on (the caller still flushes its log), whatever the loop ended with.
                Report(ex);
            }
        }

        try
        {
            _listening?.Dispose();
        }
        catch (Exception ex)
        {
            Report(ex);
        }

        _cts.Dispose();
    }

    private static NamedPipeServerStream CreateInstance(string pipeName, bool firstInstance)
    {
        var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        if (firstInstance)
        {
            options |= PipeOptions.FirstPipeInstance;
        }

        return new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, options);
    }

    /// <summary>
    /// Serves one connection after another until disposed. A failure (a client that connects and goes away before
    /// the connection completes, a handler that throws) is reported to <see cref="Error"/> and the loop carries on with
    /// a fresh instance after a short, growing pause, so the name stays owned and later launches still get an answer.
    /// </summary>
    private async Task ServeAsync()
    {
        var ct = _cts.Token;
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? connected = null;
            try
            {
                var current = _listening ??= CreateInstance(_pipeName, firstInstance: false);
                await current.WaitForConnectionAsync(ct).ConfigureAwait(false);
                connected = current;
                _listening = null;

                // Open the next instance before serving this one, so the pipe name never disappears and a
                // third process cannot mistake itself for the first instance.
                _listening = CreateInstance(_pipeName, firstInstance: false);
                await ServeOneAsync(connected, ct).ConfigureAwait(false);
                failures = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Report(ex);
                if (connected is null)
                {
                    ReplaceBrokenListener();
                }

                failures++;
                try
                {
                    await Task.Delay(Backoff(failures), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                if (connected is not null)
                {
                    await DisposeQuietlyAsync(connected).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>The pause after <paramref name="failures"/> failures in a row: 100 ms, doubling, at most 5 s.</summary>
    internal static TimeSpan Backoff(int failures) =>
        TimeSpan.FromMilliseconds(Math.Min(MaxBackoff.TotalMilliseconds, 100 * Math.Pow(2, Math.Clamp(failures - 1, 0, 16))));

    /// <summary>
    /// Swaps the listening instance that failed for a new one. The new one is created first, so the name is never
    /// released while it is swapped; if that fails too, the next turn of the loop tries again.
    /// </summary>
    private void ReplaceBrokenListener()
    {
        var broken = _listening;
        _listening = null;
        try
        {
            _listening = CreateInstance(_pipeName, firstInstance: false);
        }
        catch (Exception ex)
        {
            Report(ex);
        }

        try
        {
            broken?.Dispose();
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    private async Task DisposeQuietlyAsync(NamedPipeServerStream pipe)
    {
        try
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    private void Report(Exception ex)
    {
        try
        {
            Error?.Invoke(ex);
        }
        catch (Exception)
        {
            // A failing logger must not stop the pipe.
        }
    }

    private async Task ServeOneAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var request = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (request is null)
            {
                return;
            }

            var reply = await _handler(request, ct).ConfigureAwait(false);
            var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true);
            await writer.WriteLineAsync(reply.AsMemory(), timeout.Token).ConfigureAwait(false);
            await writer.FlushAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // A client that disconnects early or stalls must not stop the server.
        }
    }
}

/// <summary>Client side of <see cref="InstancePipeServer"/>.</summary>
public static partial class InstancePipeClient
{
    private const int ErrorFileNotFound = 2;

    /// <summary>
    /// True when a server owns <paramref name="pipeName"/>. Probes with <c>WaitNamedPipeW</c>, which neither creates
    /// the pipe (so it cannot race a launcher that is starting) nor connects to it (so it costs the server nothing).
    /// A pipe whose instances are all busy still counts: only "no such pipe" means no server.
    /// </summary>
    public static bool IsServerRunning(string pipeName)
    {
        if (WaitNamedPipeW(@"\\.\pipe\" + pipeName, 1))
        {
            return true;
        }

        return Marshal.GetLastPInvokeError() != ErrorFileNotFound;
    }

    /// <summary>Sends one line and returns the reply, or null when no server answered in time.</summary>
    public static async Task<string?> SendAsync(string pipeName, string request, TimeSpan timeout, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using (client.ConfigureAwait(false))
        {
            try
            {
                await client.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
                var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true);
                await writer.WriteLineAsync(request.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                await writer.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                return await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WaitNamedPipeW(string name, uint timeout);
}
