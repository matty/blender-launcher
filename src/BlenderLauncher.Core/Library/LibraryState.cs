using System.Text.Json;
using System.Text.Json.Serialization;
using BlenderLauncher.Core.IO;
using BlenderLauncher.Core.Logging;
using BlenderLauncher.Core.Pipeline;

namespace BlenderLauncher.Core.Library;

/// <summary>
/// The extras the port keeps for one installed build beyond <c>.blinfo</c>.
/// Times are UTC.
/// </summary>
public sealed record BuildState
{
    /// <summary>An instance with nothing set.</summary>
    public static BuildState Empty { get; } = new();

    /// <summary>When the port installed the build; null for builds it did not install (see <see cref="LibraryState.GetInstalledOn"/>).</summary>
    public DateTimeOffset? InstalledOn { get; init; }

    /// <summary>When the build was last launched from the port.</summary>
    public DateTimeOffset? LastUsed { get; init; }

    /// <summary>Folder size in bytes, as last measured.</summary>
    public long? SizeBytes { get; init; }

    /// <summary>When <see cref="SizeBytes"/> was measured.</summary>
    public DateTimeOffset? SizeMeasuredAt { get; init; }

    /// <summary>The bundled Python's version, for example <c>3.11.9</c>; null when unknown.</summary>
    public string? PythonVersion { get; init; }

    /// <summary>Replace this build when a newer one of its kind is found.</summary>
    public bool ReplaceOnNewBuild { get; init; }

    /// <summary>True when nothing is set, so the entry need not be stored.</summary>
    public bool IsEmpty => this == Empty;
}

/// <summary>
/// The sidecar <c>&lt;state&gt;\library-state.json</c>: per library root, per build folder
/// relative to that root, a <see cref="BuildState"/>, plus the library's default build. Keying by root means
/// switching libraries neither loses nor mixes state. Roots and folders compare case-insensitively on Windows.
/// </summary>
/// <remarks>
/// Thread-safe. Changes are saved atomically after <see cref="SaveDelay"/> without further changes (debounced);
/// <see cref="FlushAsync"/> saves at once. A missing file loads as empty. A file that is not valid JSON is copied
/// to <c>library-state.json.corrupt</c> (or, when that exists, a timestamped name, so the first copy is never
/// overwritten) and loads as empty. A file that cannot be read (held by antivirus or a sync client after brief
/// retries) also loads as empty, but saves are held back (<see cref="SavesBlocked"/>) until a later read of the
/// file succeeds, so the good file is never overwritten with the empty state.
/// </remarks>
public sealed class LibraryState : IAsyncDisposable
{
    /// <summary>The sidecar's file name.</summary>
    public const string FileName = "library-state.json";

    /// <summary>The schema written by this version.</summary>
    public const int SchemaVersion = 1;

    /// <summary>The suffix of the copy kept of a file that did not parse.</summary>
    public const string CorruptSuffix = ".corrupt";

    // Sharing violations from antivirus, indexers or OneDrive are brief: retry for about a second and a half.
    private static readonly RetryPolicy DefaultReadRetry = new(6, TimeSpan.FromMilliseconds(250));

    private readonly object _gate = new();
    private readonly Dictionary<string, LibraryRecord> _libraries;
    private readonly TimeProvider _time;
    private readonly Log? _log;
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private readonly RetryPolicy _readRetry;
    private ITimer? _timer;
    private int _version;
    private int _savedVersion;
    private bool _savesBlocked;

    private LibraryState(string path, Dictionary<string, LibraryRecord> libraries, TimeProvider time, Log? log, RetryPolicy readRetry, bool savesBlocked)
    {
        FilePath = path;
        _libraries = libraries;
        _time = time;
        _log = log;
        _readRetry = readRetry;
        _savesBlocked = savesBlocked;
    }

    /// <summary>The sidecar file.</summary>
    public string FilePath { get; }

    /// <summary>The quiet period before a change is written.</summary>
    public TimeSpan SaveDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// True while the file could not be read: saving would overwrite it with what is in memory, so saves are held
    /// back (and logged) until a read succeeds. Each save attempt reads the file again first.
    /// </summary>
    public bool SavesBlocked
    {
        get
        {
            lock (_gate)
            {
                return _savesBlocked;
            }
        }
    }

    /// <summary>Raised on a worker thread after any change, with the library root and the build folder (null for the default pointer).</summary>
    public event EventHandler<LibraryStateChangedEventArgs>? Changed;

    /// <summary>
    /// Loads <c>&lt;stateDirectory&gt;\library-state.json</c>; empty when missing, corrupt (kept as a copy) or
    /// unreadable (then with <see cref="SavesBlocked"/> set).
    /// </summary>
    public static Task<LibraryState> LoadAsync(string stateDirectory, TimeProvider? time = null, Log? log = null, CancellationToken ct = default) =>
        LoadAsync(stateDirectory, DefaultReadRetry, time, log, ct);

    /// <summary><see cref="LoadAsync(string, TimeProvider?, Log?, CancellationToken)"/> with the read retries given (tests).</summary>
    internal static async Task<LibraryState> LoadAsync(string stateDirectory, RetryPolicy readRetry, TimeProvider? time = null, Log? log = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        ArgumentNullException.ThrowIfNull(readRetry);
        var path = Path.Combine(Path.GetFullPath(stateDirectory), FileName);
        var (libraries, readable) = await ReadFileAsync(path, readRetry, log, ct).ConfigureAwait(false);
        return new LibraryState(path, libraries ?? new Dictionary<string, LibraryRecord>(LibraryLayout.PathComparer), time ?? TimeProvider.System, log, readRetry, savesBlocked: !readable);
    }

    /// <summary>The state of <paramref name="buildFolder"/> (absolute, or relative to the root) in the library at <paramref name="libraryRoot"/>.</summary>
    public BuildState Get(string libraryRoot, string buildFolder)
    {
        var (root, folder) = Key(libraryRoot, buildFolder);
        lock (_gate)
        {
            return _libraries.TryGetValue(root, out var library) && library.Builds.TryGetValue(folder, out var state) ? state : BuildState.Empty;
        }
    }

    /// <summary>Applies <paramref name="change"/> to a build's state and schedules a save. Returns the new state.</summary>
    public BuildState Update(string libraryRoot, string buildFolder, Func<BuildState, BuildState> change)
    {
        var (root, folder) = Key(libraryRoot, buildFolder);
        BuildState next;
        lock (_gate)
        {
            var library = Library(root);
            var current = library.Builds.TryGetValue(folder, out var s) ? s : BuildState.Empty;
            next = change(current);
            if (next == current)
            {
                return current;
            }

            if (next.IsEmpty)
            {
                library.Builds.Remove(folder);
            }
            else
            {
                library.Builds[folder] = next;
            }

            Touched();
        }

        Changed?.Invoke(this, new LibraryStateChangedEventArgs(root, folder));
        return next;
    }

    /// <summary>Forgets a build (after it is removed). The default pointer is cleared when it pointed there.</summary>
    public void Remove(string libraryRoot, string buildFolder)
    {
        var (root, folder) = Key(libraryRoot, buildFolder);
        var changed = false;
        lock (_gate)
        {
            if (_libraries.TryGetValue(root, out var library))
            {
                changed = library.Builds.Remove(folder);
                if (library.DefaultBuild is { } d && LibraryLayout.PathComparer.Equals(d, folder))
                {
                    library.DefaultBuild = null;
                    changed = true;
                }

                if (changed)
                {
                    Touched();
                }
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, new LibraryStateChangedEventArgs(root, folder));
        }
    }

    /// <summary>Moves a build's state, and the default pointer, from one folder to another (after a rename).</summary>
    public void Move(string libraryRoot, string fromFolder, string toFolder)
    {
        var (root, from) = Key(libraryRoot, fromFolder);
        var (_, to) = Key(libraryRoot, toFolder);
        lock (_gate)
        {
            var library = Library(root);
            if (library.Builds.Remove(from, out var state))
            {
                library.Builds[to] = state;
            }

            if (library.DefaultBuild is { } d && LibraryLayout.PathComparer.Equals(d, from))
            {
                library.DefaultBuild = to;
            }

            Touched();
        }

        Changed?.Invoke(this, new LibraryStateChangedEventArgs(root, to));
    }

    /// <summary>The library's default build as an absolute path, or null when none is set.</summary>
    public string? GetDefaultBuild(string libraryRoot)
    {
        var root = NormaliseKeyRoot(libraryRoot);
        lock (_gate)
        {
            return _libraries.TryGetValue(root, out var library) && library.DefaultBuild is { } d
                ? Path.GetFullPath(Path.Combine(root, d.Replace('/', Path.DirectorySeparatorChar)))
                : null;
        }
    }

    /// <summary>Sets (or with null clears) the library's default build.</summary>
    public void SetDefaultBuild(string libraryRoot, string? buildFolder)
    {
        var root = NormaliseKeyRoot(libraryRoot);
        var folder = buildFolder is null ? null : Key(libraryRoot, buildFolder).Folder;
        lock (_gate)
        {
            var library = Library(root);
            if (string.Equals(library.DefaultBuild, folder, StringComparison.Ordinal))
            {
                return;
            }

            library.DefaultBuild = folder;
            Touched();
        }

        Changed?.Invoke(this, new LibraryStateChangedEventArgs(root, null));
    }

    /// <summary>
    /// When the build was installed: the sidecar value, else the folder's creation time (builds installed by
    /// upstream); null when neither is available.
    /// </summary>
    public DateTimeOffset? GetInstalledOn(string libraryRoot, string buildFolder)
    {
        if (Get(libraryRoot, buildFolder).InstalledOn is { } stored)
        {
            return stored;
        }

        try
        {
            var full = Path.GetFullPath(Path.Combine(NormaliseKeyRoot(libraryRoot), buildFolder));
            return Directory.Exists(full) ? new DateTimeOffset(Directory.GetCreationTimeUtc(full), TimeSpan.Zero) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The build folders with state in the library at <paramref name="libraryRoot"/>, relative with forward slashes.</summary>
    public IReadOnlyList<string> FoldersOf(string libraryRoot)
    {
        lock (_gate)
        {
            return _libraries.TryGetValue(NormaliseKeyRoot(libraryRoot), out var library) ? [.. library.Builds.Keys] : [];
        }
    }

    /// <summary>Writes any pending change now.</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        await _saveLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_version == _savedVersion)
                {
                    return;
                }
            }

            if (SavesBlocked && !await TryRecoverAsync(ct).ConfigureAwait(false))
            {
                return;
            }

            string json;
            int version;
            lock (_gate)
            {
                version = _version;
                json = JsonSerializer.Serialize(ToDocument(), LibraryStateJsonContext.Default.LibraryStateDocument);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            await AtomicFile.WriteAllTextAsync(FilePath, json, ct).ConfigureAwait(false);
            lock (_gate)
            {
                _savedVersion = Math.Max(_savedVersion, version);
            }
        }
        finally
        {
            _saveLock.Release();
        }
    }

    // Under _saveLock. Reads the file that could not be read at load; when that works, what it holds is merged under
    // this session's changes (a build or default set in memory wins) and saving may go ahead.
    private async Task<bool> TryRecoverAsync(CancellationToken ct)
    {
        var (fromFile, readable) = await ReadFileAsync(FilePath, _readRetry, _log, ct).ConfigureAwait(false);
        if (!readable)
        {
            _log?.Warning($"Not saving {FilePath}: it could not be read at start-up and still cannot, so saving could overwrite it");
            return false;
        }

        lock (_gate)
        {
            foreach (var (root, record) in fromFile ?? [])
            {
                var library = Library(root);
                library.DefaultBuild ??= record.DefaultBuild;
                foreach (var (folder, state) in record.Builds)
                {
                    library.Builds.TryAdd(folder, state);
                }
            }

            _savesBlocked = false;
        }

        _log?.Info($"Read {FilePath} after an earlier failure; saving is allowed again");
        return true;
    }

    // Reads the sidecar. Readable is false when it exists but could not be read, even after retrying locks, or when
    // it did not parse and no copy of it could be kept; the dictionary is null then and when the file is missing.
    private static async Task<(Dictionary<string, LibraryRecord>? Libraries, bool Readable)> ReadFileAsync(string path, RetryPolicy retry, Log? log, CancellationToken ct)
    {
        string? json;
        try
        {
            json = await FileRetry.RunAsync(() => File.Exists(path) ? File.ReadAllText(path) : null, retry, log, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Warning($"Could not read {path}; starting with empty library state and not saving until it can be read", e);
            return (null, false);
        }

        if (json is null)
        {
            return (null, true);
        }

        try
        {
            return (Parse(json), true);
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            if (KeepCorruptCopy(path, log) is { } copy)
            {
                log?.Warning($"{path} is not valid library state; starting with empty library state. A copy is kept as {Path.GetFileName(copy)}.", e);
                return (null, true);
            }

            log?.Warning($"{path} is not valid library state and no copy of it could be kept; not saving over it", e);
            return (null, false);
        }
    }

    private static Dictionary<string, LibraryRecord> Parse(string json)
    {
        var libraries = new Dictionary<string, LibraryRecord>(LibraryLayout.PathComparer);
        var document = JsonSerializer.Deserialize(json, LibraryStateJsonContext.Default.LibraryStateDocument);
        foreach (var (root, library) in document?.Libraries ?? [])
        {
            if (string.IsNullOrWhiteSpace(root) || library is null)
            {
                continue;
            }

            var record = libraries.TryGetValue(NormaliseKeyRoot(root), out var existing) ? existing : new LibraryRecord();
            libraries[NormaliseKeyRoot(root)] = record;
            record.DefaultBuild ??= library.DefaultBuild is { Length: > 0 } d ? NormaliseRelative(d) : null;
            foreach (var (folder, build) in library.Builds ?? [])
            {
                if (!string.IsNullOrWhiteSpace(folder) && build is not null)
                {
                    record.Builds.TryAdd(NormaliseRelative(folder), build.ToState());
                }
            }
        }

        return libraries;
    }

    // Copies a file that did not parse to <file>.corrupt, or to <file>.corrupt-<UTC time> when that exists, so an
    // earlier copy is never overwritten. Returns the copy's path, or null when nothing could be copied.
    private static string? KeepCorruptCopy(string path, Log? log)
    {
        var copy = path + CorruptSuffix;
        if (File.Exists(copy))
        {
            copy = $"{path}{CorruptSuffix}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}";
        }

        try
        {
            File.Copy(path, copy, overwrite: false);
            return copy;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Warning($"Could not copy {path} to {copy}", e);
            return null;
        }
    }

    /// <summary>Flushes and stops the save timer.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }

        await FlushAsync().ConfigureAwait(false);
        _saveLock.Dispose();
    }

    /// <summary>
    /// The key of a library root: absolute, normalised, no trailing separator. The dictionary compares it
    /// case-insensitively on Windows.
    /// </summary>
    public static string NormaliseKeyRoot(string libraryRoot) => LibraryLayout.NormaliseRoot(libraryRoot);

    /// <summary>
    /// The key of a build within a root: relative to the root, forward slashes. An absolute folder outside the
    /// root is kept as its absolute path.
    /// </summary>
    public static (string Root, string Folder) Key(string libraryRoot, string buildFolder)
    {
        var root = NormaliseKeyRoot(libraryRoot);
        var full = LibraryLayout.NormaliseRoot(Path.Combine(root, buildFolder));
        var relative = LibraryLayout.IsSameOrInside(full, root) ? Path.GetRelativePath(root, full) : full;
        return (root, relative.Replace('\\', '/'));
    }

    private static string NormaliseRelative(string folder) => folder.Replace('\\', '/').Trim('/');

    private LibraryRecord Library(string root)
    {
        if (!_libraries.TryGetValue(root, out var library))
        {
            library = new LibraryRecord();
            _libraries[root] = library;
        }

        return library;
    }

    // Under _gate. Bumps the version and restarts the debounce timer.
    private void Touched()
    {
        _version++;
        _timer ??= _time.CreateTimer(_ => _ = SaveFromTimerAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _timer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
    }

    private async Task SaveFromTimerAsync()
    {
        try
        {
            await FlushAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _log?.Warning($"Could not save {FilePath}", e);
        }
    }

    private LibraryStateDocument ToDocument() => new()
    {
        SchemaVersion = SchemaVersion,
        Libraries = _libraries
            .Where(l => l.Value.DefaultBuild is not null || l.Value.Builds.Count > 0)
            .ToDictionary(
                l => l.Key,
                LibraryStateLibrary? (l) => new LibraryStateLibrary
                {
                    DefaultBuild = l.Value.DefaultBuild,
                    Builds = l.Value.Builds.ToDictionary(b => b.Key, BuildStateRecord? (b) => BuildStateRecord.From(b.Value), StringComparer.Ordinal),
                },
                StringComparer.Ordinal),
    };

    private sealed class LibraryRecord
    {
        public string? DefaultBuild { get; set; }

        public Dictionary<string, BuildState> Builds { get; } = new(LibraryLayout.PathComparer);
    }
}

/// <summary>Arguments of <see cref="LibraryState.Changed"/>.</summary>
public sealed class LibraryStateChangedEventArgs(string libraryRoot, string? buildFolder) : EventArgs
{
    /// <summary>The normalised library root.</summary>
    public string LibraryRoot { get; } = libraryRoot;

    /// <summary>The relative build folder, or null when the default pointer changed.</summary>
    public string? BuildFolder { get; } = buildFolder;
}

/// <summary>On-disk shape of the sidecar.</summary>
internal sealed class LibraryStateDocument
{
    public int SchemaVersion { get; set; }

    public Dictionary<string, LibraryStateLibrary?>? Libraries { get; set; }
}

/// <summary>On-disk shape of one library in the sidecar.</summary>
internal sealed class LibraryStateLibrary
{
    public string? DefaultBuild { get; set; }

    public Dictionary<string, BuildStateRecord?>? Builds { get; set; }
}

/// <summary>On-disk shape of one build in the sidecar.</summary>
internal sealed class BuildStateRecord
{
    public DateTimeOffset? InstalledOn { get; set; }

    public DateTimeOffset? LastUsed { get; set; }

    public long? SizeBytes { get; set; }

    public DateTimeOffset? SizeMeasuredAt { get; set; }

    public string? PythonVersion { get; set; }

    public bool ReplaceOnNewBuild { get; set; }

    public static BuildStateRecord From(BuildState s) => new()
    {
        InstalledOn = s.InstalledOn,
        LastUsed = s.LastUsed,
        SizeBytes = s.SizeBytes,
        SizeMeasuredAt = s.SizeMeasuredAt,
        PythonVersion = s.PythonVersion,
        ReplaceOnNewBuild = s.ReplaceOnNewBuild,
    };

    public BuildState ToState() => new()
    {
        InstalledOn = InstalledOn,
        LastUsed = LastUsed,
        SizeBytes = SizeBytes,
        SizeMeasuredAt = SizeMeasuredAt,
        PythonVersion = PythonVersion,
        ReplaceOnNewBuild = ReplaceOnNewBuild,
    };
}

/// <summary>
/// JSON for <see cref="LibraryState"/>, kept beside it as <c>BuildSizeJsonContext</c> is beside its cache, so this
/// file set does not have to edit the shared <c>LauncherJsonContext</c>.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true,
    GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(LibraryStateDocument))]
internal sealed partial class LibraryStateJsonContext : JsonSerializerContext;
