using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Principal;
using BlenderLauncher.App.Lifetime;
using BlenderLauncher.Core;
using BlenderLauncher.Platform.Windows.Ipc;

namespace BlenderLauncher.App.Tests.Lifetime;

public class InstancePipeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static string UniqueName() => InstancePipeServer.PipeNameFor($"-test-{Guid.NewGuid():N}");

    [Fact]
    public void The_pipe_name_belongs_to_the_current_user()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User!.Value;
        Assert.Equal($"{AppIdentity.InstancePipeName}-{sid}", InstancePipeServer.PipeNameFor());
        Assert.Equal($"{AppIdentity.InstancePipeName}-{sid}-x", InstancePipeServer.PipeNameFor("-x"));
    }

    [Fact]
    public async Task A_second_server_on_the_same_name_is_refused()
    {
        var name = UniqueName();
        await using var first = InstancePipeServer.TryStart(name, (r, _) => Task.FromResult(r));
        Assert.NotNull(first);
        Assert.Null(InstancePipeServer.TryStart(name, (r, _) => Task.FromResult(r)));
    }

    [Fact]
    public async Task A_handler_that_throws_does_not_stop_the_server()
    {
        var name = UniqueName();
        var errors = new ConcurrentQueue<Exception>();
        await using var server = InstancePipeServer.TryStart(name, (request, _) =>
            request == "boom" ? throw new InvalidOperationException("boom") : Task.FromResult("ack:" + request));
        Assert.NotNull(server);
        server.Error = errors.Enqueue;

        Assert.Null(await InstancePipeClient.SendAsync(name, "boom", Timeout, TestContext.Current.CancellationToken));
        Assert.Equal("ack:again", await InstancePipeClient.SendAsync(name, "again", Timeout, TestContext.Current.CancellationToken));
        Assert.Contains(errors, e => e is InvalidOperationException);
    }

    [Fact]
    public async Task A_client_that_connects_and_leaves_at_once_does_not_stop_the_server()
    {
        var name = UniqueName();
        await using var server = InstancePipeServer.TryStart(name, (request, _) => Task.FromResult("ack:" + request));
        Assert.NotNull(server);

        for (var i = 0; i < 5; i++)
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal("ack:show", await InstancePipeClient.SendAsync(name, "show", Timeout, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Disposing_after_a_failure_does_not_throw()
    {
        var name = UniqueName();
        var server = InstancePipeServer.TryStart(name, static (_, _) => throw new InvalidOperationException("boom"));
        Assert.NotNull(server);
        Assert.Null(await InstancePipeClient.SendAsync(name, "x", Timeout, TestContext.Current.CancellationToken));
        await server.DisposeAsync();
        Assert.False(InstancePipeClient.IsServerRunning(name));
    }

    [Fact]
    public async Task The_probe_sees_a_running_server_without_taking_its_name()
    {
        var name = UniqueName();
        Assert.False(InstancePipeClient.IsServerRunning(name));

        var server = InstancePipeServer.TryStart(name, (request, _) => Task.FromResult("ack:" + request));
        Assert.NotNull(server);
        Assert.True(InstancePipeClient.IsServerRunning(name));

        // Probing neither connects nor consumes an instance: the server still answers.
        Assert.Equal("ack:show", await InstancePipeClient.SendAsync(name, "show", Timeout, TestContext.Current.CancellationToken));

        await server.DisposeAsync();
        Assert.False(InstancePipeClient.IsServerRunning(name));

        // And it never held the name: a new server can start straight away.
        await using var again = InstancePipeServer.TryStart(name, (r, _) => Task.FromResult(r));
        Assert.NotNull(again);
    }

    [Fact]
    public async Task A_pipe_whose_instances_are_all_busy_still_counts_as_running()
    {
        var name = UniqueName();
        await using var only = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var waiting = only.WaitForConnectionAsync(TestContext.Current.CancellationToken);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        await waiting;

        Assert.True(InstancePipeClient.IsServerRunning(name));
    }

    [Fact]
    public void Failures_back_off_up_to_a_limit()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(100), InstancePipeServer.Backoff(1));
        Assert.Equal(TimeSpan.FromMilliseconds(200), InstancePipeServer.Backoff(2));
        Assert.Equal(TimeSpan.FromSeconds(5), InstancePipeServer.Backoff(50));
    }

    [Fact]
    public void Set_library_folder_is_refused_while_a_launcher_is_running()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"bl-test-{Guid.NewGuid():N}");
        Assert.Equal(1, SetLibraryFolder.Apply(["-set-library-folder", folder], folder, static () => true));
        Assert.False(Directory.Exists(folder));
    }
}
