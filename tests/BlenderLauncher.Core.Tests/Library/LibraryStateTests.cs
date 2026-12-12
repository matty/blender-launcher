using BlenderLauncher.Core.Library;
using BlenderLauncher.Core.Pipeline;

namespace BlenderLauncher.Core.Tests.Library;

public class LibraryStateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset T1 = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public async Task State_is_keyed_by_library_root_then_relative_folder()
    {
        using var temp = new TempDir();
        var libA = temp.Folder("A");
        var libB = temp.Folder("B");
        await using (var state = await LibraryState.LoadAsync(temp.Combine("state"), ct: Ct))
        {
            state.Update(libA, Path.Combine(libA, "daily", "b1"), s => s with { SizeBytes = 10, ReplaceOnNewBuild = true });
            state.Update(libB, "daily/b1", s => s with { SizeBytes = 20 });
            state.SetDefaultBuild(libA, Path.Combine(libA, "daily", "b1"));
        }

        await using var reloaded = await LibraryState.LoadAsync(temp.Combine("state"), ct: Ct);
        Assert.Equal(10, reloaded.Get(libA, "daily/b1").SizeBytes);
        Assert.True(reloaded.Get(libA, @"daily\b1").ReplaceOnNewBuild);
        Assert.Equal(20, reloaded.Get(libB, Path.Combine(libB, "daily", "b1")).SizeBytes);
        Assert.False(reloaded.Get(libB, "daily/b1").ReplaceOnNewBuild);
        Assert.Equal(Path.Combine(libA, "daily", "b1"), reloaded.GetDefaultBuild(libA));
        Assert.Null(reloaded.GetDefaultBuild(libB));

        var json = await File.ReadAllTextAsync(reloaded.FilePath, Ct);
        Assert.Contains("\"daily/b1\"", json);
        Assert.Contains("\"schemaVersion\": 1", json);
    }

    [Fact]
    public async Task Roots_compare_case_insensitively_and_ignore_trailing_separator_on_windows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDir();
        await using var state = await LibraryState.LoadAsync(temp.Path, ct: Ct);
        var lib = temp.Folder("Lib");

        state.Update(lib, "daily/Build", s => s with { PythonVersion = "3.11.9" });

        Assert.Equal("3.11.9", state.Get(lib.ToUpperInvariant() + "\\", "DAILY/build").PythonVersion);
    }

    [Fact]
    public async Task Saves_are_debounced_and_flush_writes()
    {
        using var temp = new TempDir();
        await using var state = await LibraryState.LoadAsync(temp.Path, ct: Ct);
        var lib = temp.Folder("Lib");

        state.Update(lib, "daily/a", s => s with { LastUsed = T1 });
        Assert.False(File.Exists(state.FilePath)); // not yet: the debounce delay has not passed

        await state.FlushAsync(Ct);
        Assert.True(File.Exists(state.FilePath));
        Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp"));
    }

    [Fact]
    public async Task Debounced_save_happens_after_the_delay()
    {
        using var temp = new TempDir();
        var state = await LibraryState.LoadAsync(temp.Path, ct: Ct);
        await using (state)
        {
            var lib = temp.Folder("Lib");
            state.Update(lib, "daily/a", s => s with { LastUsed = T1 });

            for (var i = 0; i < 100 && !File.Exists(state.FilePath); i++)
            {
                await Task.Delay(50, Ct);
            }

            Assert.True(File.Exists(state.FilePath));
        }
    }

    [Fact]
    public async Task Remove_clears_build_and_default_pointer()
    {
        using var temp = new TempDir();
        await using var state = await LibraryState.LoadAsync(temp.Path, ct: Ct);
        var lib = temp.Folder("Lib");
        state.Update(lib, "daily/a", s => s with { SizeBytes = 1 });
        state.SetDefaultBuild(lib, "daily/a");
        var events = new List<LibraryStateChangedEventArgs>();
        state.Changed += (_, e) => events.Add(e);

        state.Remove(lib, "daily/a");

        Assert.Equal(BuildState.Empty, state.Get(lib, "daily/a"));
        Assert.Null(state.GetDefaultBuild(lib));
        Assert.Single(events);
    }

    [Fact]
    public async Task Move_carries_state_and_default()
    {
        using var temp = new TempDir();
        await using var state = await LibraryState.LoadAsync(temp.Path, ct: Ct);
        var lib = temp.Folder("Lib");
        state.Update(lib, "daily/old", s => s with { ReplaceOnNewBuild = true });
        state.SetDefaultBuild(lib, "daily/old");

        state.Move(lib, "daily/old", "daily/new");

        Assert.True(state.Get(lib, "daily/new").ReplaceOnNewBuild);
        Assert.False(state.Get(lib, "daily/old").ReplaceOnNewBuild);
        Assert.Equal(Path.Combine(lib, "daily", "new"), state.GetDefaultBuild(lib));
    }

    [Fact]
    public async Task Installed_on_falls_back_to_folder_creation_time()
    {
        using var temp = new TempDir();
        await using var state = await LibraryState.LoadAsync(temp.Path, ct: Ct);
        var lib = temp.Folder("Lib");
        var build = temp.Folder("Lib", "daily", "a");
        var created = Directory.GetCreationTimeUtc(build);

        Assert.Equal(created, state.GetInstalledOn(lib, "daily/a")!.Value.UtcDateTime);
        Assert.Null(state.GetInstalledOn(lib, "daily/missing"));

        state.Update(lib, "daily/a", s => s with { InstalledOn = T1 });
        Assert.Equal(T1, state.GetInstalledOn(lib, "daily/a"));
    }

    [Fact]
    public async Task Corrupt_file_loads_empty_and_is_kept_as_a_copy()
    {
        using var temp = new TempDir();
        var path = Path.Combine(temp.Path, LibraryState.FileName);
        File.WriteAllText(path, "{ nope");

        await using (var state = await LibraryState.LoadAsync(temp.Path, ct: Ct))
        {
            Assert.Empty(state.FoldersOf(temp.Path));
            Assert.False(state.SavesBlocked);
        }

        Assert.Equal("{ nope", File.ReadAllText(path + LibraryState.CorruptSuffix));

        // A second corrupt file does not overwrite the first copy.
        File.WriteAllText(path, "{ again");
        await using (await LibraryState.LoadAsync(temp.Path, ct: Ct))
        {
        }

        Assert.Equal("{ nope", File.ReadAllText(path + LibraryState.CorruptSuffix));
        var second = Assert.Single(Directory.GetFiles(temp.Path, LibraryState.FileName + LibraryState.CorruptSuffix + "-*"));
        Assert.Equal("{ again", File.ReadAllText(second));
    }

    // Regression: a sharing violation at start-up (antivirus, OneDrive) loaded empty state, and the next save
    // overwrote the good file with it.
    [Fact]
    public async Task Unreadable_file_is_never_overwritten_and_is_merged_once_readable()
    {
        using var temp = new TempDir();
        var lib = temp.Folder("Lib");
        await using (var first = await LibraryState.LoadAsync(temp.Path, ct: Ct))
        {
            first.Update(lib, "daily/a", s => s with { ReplaceOnNewBuild = true });
            first.SetDefaultBuild(lib, "daily/a");
        }

        var good = File.ReadAllText(Path.Combine(temp.Path, LibraryState.FileName));
        var handle = new FileStream(Path.Combine(temp.Path, LibraryState.FileName), FileMode.Open, FileAccess.Read, FileShare.None);
        var state = await LibraryState.LoadAsync(temp.Path, new RetryPolicy(2, TimeSpan.FromMilliseconds(5)), ct: Ct);
        await using (state)
        {
            Assert.True(state.SavesBlocked);
            Assert.Empty(state.FoldersOf(lib));
            state.Update(lib, "daily/b", s => s with { SizeBytes = 5 });

            await state.FlushAsync(Ct);
            await handle.DisposeAsync();
            Assert.Equal(good, File.ReadAllText(state.FilePath));
            Assert.True(state.SavesBlocked);

            await state.FlushAsync(Ct);
            Assert.False(state.SavesBlocked);
        }

        await using var reloaded = await LibraryState.LoadAsync(temp.Path, ct: Ct);
        Assert.True(reloaded.Get(lib, "daily/a").ReplaceOnNewBuild);
        Assert.Equal(5, reloaded.Get(lib, "daily/b").SizeBytes);
        Assert.Equal(Path.Combine(lib, "daily", "a"), reloaded.GetDefaultBuild(lib));
    }

    [Fact]
    public async Task A_brief_sharing_violation_is_retried()
    {
        using var temp = new TempDir();
        var lib = temp.Folder("Lib");
        await using (var first = await LibraryState.LoadAsync(temp.Path, ct: Ct))
        {
            first.Update(lib, "daily/a", s => s with { SizeBytes = 7 });
        }

        var handle = new FileStream(Path.Combine(temp.Path, LibraryState.FileName), FileMode.Open, FileAccess.Read, FileShare.None);
        var loading = LibraryState.LoadAsync(temp.Path, new RetryPolicy(100, TimeSpan.FromMilliseconds(20)), ct: Ct);
        await Task.Delay(100, Ct);
        await handle.DisposeAsync();

        await using var state = await loading;
        Assert.False(state.SavesBlocked);
        Assert.Equal(7, state.Get(lib, "daily/a").SizeBytes);
    }

    [Fact]
    public async Task Unchanged_update_does_not_raise()
    {
        using var temp = new TempDir();
        await using var state = await LibraryState.LoadAsync(temp.Path, ct: Ct);
        var raised = 0;
        state.Changed += (_, _) => raised++;

        state.Update(temp.Path, "daily/a", s => s);

        Assert.Equal(0, raised);
        Assert.Empty(state.FoldersOf(temp.Path));
    }
}
