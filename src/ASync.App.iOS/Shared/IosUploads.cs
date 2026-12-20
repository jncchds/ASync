using System.Text.Json;
using ASync.Client.Core.Sync;

namespace ASync.App.iOS;

/// <summary>
/// iOS's background URLSession as thin as it can be (<c>UploadSession</c> in the head): an upload task per id, which goes on while the
/// app is suspended or ended. Its answers come back through <see cref="IosUploads.Completed"/>.
/// </summary>
public interface IIosUploadSession
{
    /// <summary>Starts an upload of the body file; false when iOS refuses it.</summary>
    bool Start(string id, SystemUpload upload);

    void Cancel(string id);

    /// <summary>The ids of the tasks the session has.</summary>
    Task<IReadOnlyCollection<string>> RunningAsync();
}

/// <summary>
/// The uploads iOS carries out for ASync (AGENTS.md "iOS uploads by the system"): what is queued, kept in a file because the app may
/// have been ended meanwhile, and the bodies on disk. The disk space is bounded at every point:
/// <list type="bullet">
/// <item>at most <see cref="MaxFiles"/> uploads and <see cref="MaxBytes"/> of bodies wait, and none when the iPhone is nearly full
/// (<see cref="KeepFree"/>); the bodies are in Library/Caches, which iOS may empty and does not back up;</item>
/// <item>a body is deleted as soon as its upload ended, whichever way, or was cancelled (stopped, folder paused or removed, signed out)
/// or is older than its permission (<see cref="Expiry"/>);</item>
/// <item><see cref="SweepAsync"/> at every start deletes what nothing refers to (the app was ended while it wrote one).</item>
/// </list>
/// Plain C#, tested on Linux (IosUploadsTests).
/// </summary>
public sealed class IosUploads : ISystemUploads
{
    public const int MaxFiles = 100;
    public const long MaxBytes = 500L * 1024 * 1024;

    /// <summary>Free space left alone: below it, nothing is written for iOS to upload.</summary>
    public const long KeepFree = 1024L * 1024 * 1024;

    /// <summary>As long as the server's tickets are good.</summary>
    public static readonly TimeSpan Expiry = TimeSpan.FromDays(7);

    /// <summary>So many failures in a row, and the app does the uploads itself for <see cref="Pause"/>.</summary>
    public const int FailuresBeforePause = 3;
    public static readonly TimeSpan Pause = TimeSpan.FromHours(1);

    /// <param name="Body">The body's file name in the spool directory (its full path changes with every update of the app).</param>
    private sealed record Entry(int FolderId, string Path, long Size, long Modified, string Body, long BodySize, DateTimeOffset At, bool Done);

    private sealed record Saved(Dictionary<string, Entry> Uploads, int Failures = 0, DateTimeOffset? PausedUntil = null);

    private readonly IIosUploadSession _session;
    private readonly string _file;
    private readonly Func<long?> _freeBytes;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log;
    private readonly DateTimeOffset _started;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _uploads = new(StringComparer.Ordinal);
    private int _failures;
    private DateTimeOffset? _pausedUntil;

    /// <param name="freeBytes">The space iOS says the app may use (null: unknown).</param>
    public IosUploads(IIosUploadSession session, string file, string spoolDirectory, Func<long?> freeBytes, TimeProvider clock, Action<string> log)
    {
        (_session, _file, SpoolDirectory, _freeBytes, _clock, _log) = (session, file, spoolDirectory, freeBytes, clock, log);
        _started = clock.GetUtcNow();
        try
        {
            if (!File.Exists(file) || JsonSerializer.Deserialize<Saved>(File.ReadAllText(file)) is not { Uploads: { } uploads } saved) return;
            foreach (var (id, e) in uploads) _uploads[id] = e;
            (_failures, _pausedUntil) = (saved.Failures, saved.PausedUntil);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    public string SpoolDirectory { get; }

    /// <summary>The system finished a folder's last upload: a run records them and hands over more. Raised on any thread.</summary>
    public event Action<int>? FolderFinished;

    /// <summary>How many uploads iOS has now.</summary>
    public int Waiting
    {
        get { lock (_gate) return _uploads.Values.Count(e => !e.Done); }
    }

    /// <summary>The folders with finished uploads no run has recorded yet.</summary>
    public IReadOnlyCollection<int> FoldersToRecord
    {
        get { lock (_gate) return [.. _uploads.Values.Where(e => e.Done).Select(e => e.FolderId).Distinct().Order()]; }
    }

    public (int Files, long Bytes) Room()
    {
        lock (_gate)
        {
            if (_pausedUntil is { } until && _clock.GetUtcNow() < until) return (0, 0);
            var waiting = _uploads.Values.Where(e => !e.Done).ToList();
            var bytes = MaxBytes - waiting.Sum(e => e.BodySize);
            if (_freeBytes() is { } free) bytes = Math.Min(bytes, free - KeepFree);
            var files = MaxFiles - waiting.Count;
            return files <= 0 || bytes <= 0 ? (0, 0) : (files, bytes);
        }
    }

    public IReadOnlyCollection<HandedUpload> Of(int folderId)
    {
        lock (_gate) return [.. _uploads.Values.Where(e => e.FolderId == folderId).Select(e => new HandedUpload(e.Path, e.Size, e.Modified, e.Done))];
    }

    public bool Enqueue(SystemUpload upload)
    {
        var id = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            // Saved first: an upload iOS has and the app does not know of would leave its body behind.
            _uploads[id] = new Entry(upload.FolderId, upload.Path, upload.Size, upload.Modified, System.IO.Path.GetFileName(upload.Body), upload.BodySize,
                _clock.GetUtcNow(), Done: false);
            Save();
        }
        if (_session.Start(id, upload)) return true;
        Remove([id]);
        return false;
    }

    /// <summary>iOS's answer about an upload: the HTTP status, or its error without one.</summary>
    public void Completed(string id, int? status, string? error)
    {
        int? finished = null;
        lock (_gate)
        {
            if (!_uploads.TryGetValue(id, out var e) || e.Done) return; // cancelled, or of an earlier installation
            DeleteBody(e.Body);
            if (status is >= 200 and < 300)
            {
                _uploads[id] = e with { Done = true };
                (_failures, _pausedUntil) = (0, null);
            }
            else
            {
                // The next run decides again about the file. Failing again and again (a proxy's limit, say), the app does it itself.
                _uploads.Remove(id);
                _log($"iOS could not upload a file: {(status is { } s ? $"the server answered {s}" : error ?? "no answer")}.");
                if (++_failures >= FailuresBeforePause) _pausedUntil = _clock.GetUtcNow() + Pause;
            }
            Save();
            if (!_uploads.Values.Any(x => x.FolderId == e.FolderId && !x.Done)) finished = e.FolderId;
        }
        if (finished is { } folder) FolderFinished?.Invoke(folder);
    }

    public void Recorded(int folderId, IReadOnlyCollection<string> paths)
    {
        lock (_gate)
        {
            var known = paths.ToHashSet(StringComparer.Ordinal);
            foreach (var id in _uploads.Where(u => u.Value.Done && u.Value.FolderId == folderId && known.Contains(u.Value.Path)).Select(u => u.Key).ToList())
                _uploads.Remove(id);
            Save();
        }
    }

    public void Cancel(int? folderId)
    {
        List<string> ids;
        lock (_gate) ids = [.. _uploads.Where(u => !u.Value.Done && (folderId is null || u.Value.FolderId == folderId)).Select(u => u.Key)];
        if (ids.Count > 0) _log($"Taking back {ids.Count} upload(s) from iOS.");
        CancelIds(ids);
    }

    /// <summary>The folders that may upload now: the others' uploads (paused or removed on this iPhone) are taken back and forgotten.</summary>
    public void Keep(IReadOnlyCollection<int> folderIds)
    {
        List<string> ids;
        lock (_gate) ids = [.. _uploads.Where(u => !folderIds.Contains(u.Value.FolderId)).Select(u => u.Key)];
        CancelIds(ids);
    }

    /// <summary>Signed out: nothing of the account stays, neither queued nor on disk.</summary>
    public void Clear()
    {
        List<string> ids;
        lock (_gate) ids = [.. _uploads.Keys];
        CancelIds(ids);
        try { if (Directory.Exists(SpoolDirectory)) Directory.Delete(SpoolDirectory, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void CancelIds(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return;
        Remove(ids); // before iOS answers "cancelled", which is no failure
        foreach (var id in ids) _session.Cancel(id);
    }

    private void Remove(IReadOnlyCollection<string> ids)
    {
        lock (_gate)
        {
            foreach (var id in ids)
                if (_uploads.Remove(id, out var e)) DeleteBody(e.Body);
            Save();
        }
    }

    /// <summary>
    /// After each start: forgets uploads iOS no longer has (the app was force-quit, the body purged) and those past
    /// <see cref="Expiry"/>, cancels tasks nobody knows, and deletes every file in the spool directory nothing refers to.
    /// </summary>
    public async Task SweepAsync()
    {
        var running = (await _session.RunningAsync()).ToHashSet(StringComparer.Ordinal);
        List<string> gone, unknown;
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            gone = [.. _uploads.Where(u => now - u.Value.At > Expiry || !u.Value.Done && u.Value.At < _started && !running.Contains(u.Key)).Select(u => u.Key)];
            unknown = [.. running.Where(id => !_uploads.ContainsKey(id))];
        }
        CancelIds(gone);
        foreach (var id in unknown) _session.Cancel(id);
        if (!Directory.Exists(SpoolDirectory)) return;
        lock (_gate)
        {
            var used = _uploads.Values.Where(e => !e.Done).Select(e => e.Body).ToHashSet(StringComparer.Ordinal);
            foreach (var file in Directory.GetFiles(SpoolDirectory))
                // Younger than this process: a run is writing it now.
                if (!used.Contains(System.IO.Path.GetFileName(file)) && File.GetLastWriteTimeUtc(file) < _started.UtcDateTime) DeleteBody(System.IO.Path.GetFileName(file));
        }
    }

    private void DeleteBody(string name)
    {
        try { File.Delete(System.IO.Path.Combine(SpoolDirectory, name)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the next sweep does
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_file)!);
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new Saved(_uploads, _failures, _pausedUntil)));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log($"The list of uploads could not be saved: {e.Message}"); }
    }
}
