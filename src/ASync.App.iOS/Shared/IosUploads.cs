using System.Text.Json;
using ASync.Client.Core.Sync;
using ASync.Contracts;

namespace ASync.App.iOS;

/// <summary>
/// iOS's background URLSession as thin as it can be (<c>UploadSession</c> in the head): an upload task per id, which goes on while the
/// app is suspended or ended. Its answers come back through <see cref="IosUploads.Completed"/>.
/// </summary>
public interface IIosUploadSession
{
    /// <summary>Starts an upload of the body file, not before <paramref name="notBefore"/> (null: now); false when iOS refuses it.</summary>
    bool Start(string id, SystemUpload upload, DateTimeOffset? notBefore = null);

    /// <summary>Starts fetching a range; what arrives goes to <see cref="IosUploads.FetchedTo"/>.</summary>
    bool Start(string id, SystemDownload download, DateTimeOffset? notBefore = null);

    void Cancel(string id);

    /// <summary>The ids of the tasks the session has.</summary>
    Task<IReadOnlyCollection<string>> RunningAsync();
}

/// <summary>
/// The uploads iOS carries out for ASync (AGENTS.md "iOS uploads by the system"): what is queued, kept in a file because the app may
/// have been ended meanwhile, and the bodies on disk. The disk space is bounded at every point:
/// <list type="bullet">
/// <item>at most <see cref="MaxFiles"/> uploads and <see cref="MaxBytes"/> of bodies wait (more while the app is open), and none when the iPhone is nearly full
/// (<see cref="KeepFree"/>); the bodies are in Library/Caches, which iOS may empty and does not back up;</item>
/// <item>a body is deleted as soon as its upload ended, whichever way, or was cancelled (stopped, folder paused or removed, signed out)
/// or is older than its permission (<see cref="Expiry"/>);</item>
/// <item><see cref="SweepAsync"/> at every start deletes what nothing refers to (the app was ended while it wrote one).</item>
/// </list>
/// Downloads are queued here too, as ranges of large files; one that arrived keeps its file, and counts for the space, until a run took it.
/// Plain C#, tested on Linux (IosUploadsTests).
/// </summary>
public sealed class IosUploads : ISystemUploads, ISystemDownloads
{
    public const int MaxFiles = 100;
    public const long MaxBytes = 500L * 1024 * 1024;

    /// <summary>
    /// While the app is open: what is queued then starts at once and gets iOS's full attention, while uploads queued in the background wait
    /// until iOS finds it convenient. These limit the bodies waiting, never a file: large ones go in parts.
    /// </summary>
    public const int MaxFilesOpen = 300;
    public const long MaxBytesOpen = 2048L * 1024 * 1024;

    /// <summary>Free space left alone: below it, nothing is written for iOS to upload.</summary>
    public const long KeepFree = 1024L * 1024 * 1024;

    /// <summary>As long as the server's tickets are good.</summary>
    public static readonly TimeSpan Expiry = TimeSpan.FromDays(7);

    /// <summary>
    /// Waits before an upload that met no server, or one that could not answer (restarting, a proxy's 502), goes again: iOS does it by
    /// itself (the task's earliest begin), also while the app is suspended. After the last one it counts as failed.
    /// </summary>
    public static readonly IReadOnlyList<TimeSpan> Retries =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(3), TimeSpan.FromHours(6)];

    /// <summary>So many refusals in a row, and the app does the uploads itself for <see cref="Pause"/>.</summary>
    public const int FailuresBeforePause = 3;
    public static readonly TimeSpan Pause = TimeSpan.FromHours(1);

    /// <param name="From">A download: the range from here, <paramref name="BodySize"/> long, fetched into <paramref name="Body"/>.</param>
    /// <param name="Body">The body's file name in the spool directory (its full path changes with every update of the app).</param>
    private sealed record Entry(int FolderId, string Path, long Size, long Modified, string Body, long BodySize, DateTimeOffset At, bool Done,
        Uri? Url = null, string? Ticket = null, bool UnmeteredOnly = false, int Tries = 0, int? Part = null, long? From = null);

    /// <param name="ToRun">Folders with uploads that failed for good, or with parts that arrived: a run decides what goes next.</param>
    private sealed record Saved(Dictionary<string, Entry> Uploads, int Failures = 0, DateTimeOffset? PausedUntil = null, HashSet<int>? ToRun = null);

    private readonly IIosUploadSession _session;
    private readonly string _file;
    private readonly Func<long?> _freeBytes;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log;
    private readonly DateTimeOffset _started;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _uploads = new(StringComparer.Ordinal);
    private readonly HashSet<int> _toRun = [];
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
            _toRun.UnionWith(saved.ToRun ?? []);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    public string SpoolDirectory { get; }

    /// <summary>The app is on the screen (the head tells).</summary>
    public bool AppOpen { get => _appOpen; set => _appOpen = value; }
    private volatile bool _appOpen;

    /// <summary>iOS lets the app go on after it was left (<see cref="IosContinuedSync"/>): the run downloads by itself then.</summary>
    public Func<bool>? GoesOn { get; set; }

    public bool Leaves => !_appOpen && GoesOn?.Invoke() != true;

    /// <summary>Whose transfers stay queued when the folder list comes: not those of paused folders (removed ones are not in it).</summary>
    public static bool MayTransfer(DeviceFolderDto folder) => !folder.Paused && folder.Layout == FolderLayout.Open;

    private (int Files, long Bytes) Limits => _appOpen ? (MaxFilesOpen, MaxBytesOpen) : (MaxFiles, MaxBytes);

    public bool HasRoom
    {
        get
        {
            var (files, bytes) = Room();
            var limits = Limits;
            return files >= limits.Files / 4 && bytes >= limits.Bytes / 4;
        }
    }

    public bool IsBusy => Waiting > 0;

    public bool IsPaused
    {
        get { lock (_gate) return _pausedUntil is { } until && _clock.GetUtcNow() < until; }
    }

    public IReadOnlyCollection<int> PartsOf(int folderId, OfferedUpload file)
    {
        lock (_gate)
            return [.. _uploads.Values.Where(e => !e.Done && e.FolderId == folderId && e.Path == file.Path && e.Size == file.Size && e.Modified == file.Modified)
                .Select(e => e.Part).OfType<int>()];
    }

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

    /// <summary>
    /// The folders to run after iOS told its results: with finished uploads to record, or (named once) with failed ones and arrived parts,
    /// so that a batch that failed as a whole, or a video of many parts, goes on.
    /// </summary>
    public IReadOnlyCollection<int> TakeFoldersToRun()
    {
        lock (_gate)
        {
            int[] ids = [.. FoldersToRecord.Union(_toRun).Order()];
            if (_toRun.Count > 0)
            {
                _toRun.Clear();
                Save();
            }
            return ids;
        }
    }

    public (int Files, long Bytes) Room()
    {
        lock (_gate)
        {
            if (_pausedUntil is { } until && _clock.GetUtcNow() < until) return (0, 0);
            var waiting = _uploads.Values.Where(e => !e.Done || e.From is not null).ToList();
            var limits = Limits;
            var bytes = limits.Bytes - waiting.Sum(e => e.BodySize);
            if (_freeBytes() is { } free) bytes = Math.Min(bytes, free - KeepFree);
            var files = limits.Files - waiting.Count;
            return files <= 0 || bytes <= 0 ? (0, 0) : (files, bytes);
        }
    }

    public IReadOnlyCollection<HandedUpload> Of(int folderId)
    {
        // A file in parts is one upload here: done when the server put it in place, not when the parts of the moment are.
        lock (_gate)
            return [.. _uploads.Values.Where(e => e.FolderId == folderId && e.From is null).GroupBy(e => (e.Path, e.Size, e.Modified))
                .Select(g => new HandedUpload(g.Key.Path, g.Key.Size, g.Key.Modified, g.Any(e => e.Done), g.Any(e => e.Part is not null)))];
    }

    public bool Enqueue(SystemUpload upload)
    {
        var id = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            // Saved first: an upload iOS has and the app does not know of would leave its body behind.
            _uploads[id] = new Entry(upload.FolderId, upload.Path, upload.Size, upload.Modified, System.IO.Path.GetFileName(upload.Body), upload.BodySize,
                _clock.GetUtcNow(), Done: false, upload.Url, upload.Ticket, upload.UnmeteredOnly, Part: upload.Part);
            Save();
        }
        if (_session.Start(id, upload)) return true;
        Remove([id]);
        return false;
    }

    public bool Enqueue(SystemDownload d)
    {
        var id = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            _uploads[id] = new Entry(d.FolderId, d.Path, d.Size, d.Modified, id + ".piece", d.Length, _clock.GetUtcNow(), Done: false, d.Url, d.Ticket, d.UnmeteredOnly, From: d.From);
            Save();
        }
        if (_session.Start(id, d)) return true;
        Remove([id]);
        return false;
    }

    public IReadOnlyCollection<FetchedPiece> PiecesOf(int folderId)
    {
        lock (_gate)
            return [.. _uploads.Where(u => u.Value.FolderId == folderId && u.Value.From is not null).Select(u => new FetchedPiece(u.Key, u.Value.Path, u.Value.Size,
                u.Value.Modified, u.Value.From!.Value, u.Value.BodySize, u.Value.Done ? System.IO.Path.Combine(SpoolDirectory, u.Value.Body) : null))];
    }

    public void Release(IReadOnlyCollection<string> ids) => CancelIds(ids);

    /// <summary>Where the session puts what it fetched, before it tells <see cref="Completed"/>; null when nobody wants it any more.</summary>
    public string? FetchedTo(string id)
    {
        lock (_gate)
        {
            if (!_uploads.TryGetValue(id, out var e) || e is not { From: not null, Done: false }) return null;
            Directory.CreateDirectory(SpoolDirectory);
            return System.IO.Path.Combine(SpoolDirectory, e.Body);
        }
    }

    /// <summary>iOS's answer about an upload or a download: the HTTP status, or its error without one.</summary>
    public void Completed(string id, int? status, string? error)
    {
        int? finished = null;
        lock (_gate)
        {
            if (!_uploads.TryGetValue(id, out var e) || e.Done) return; // cancelled, or of an earlier installation
            if (Again(id, e, status, error)) return;
            var arrived = status is >= 200 and < 300;
            if (e.From is not null) arrived &= new FileInfo(System.IO.Path.Combine(SpoolDirectory, e.Body)) is { Exists: true } file && file.Length == e.BodySize;
            if (e.From is null || !arrived) DeleteBody(e.Body);
            if (arrived)
            {
                // A part that arrived needs no record: the server knows it. The last one brings the file (201 Created).
                if (e.Part is null || status == 201) _uploads[id] = e with { Done = true, Url = null, Ticket = null };
                else
                {
                    _uploads.Remove(id);
                    _toRun.Add(e.FolderId);
                }
                (_failures, _pausedUntil) = (0, null);
            }
            else
            {
                // The next run decides again about the file. Failing again and again (a proxy's limit, say), the app does it itself.
                _uploads.Remove(id);
                _toRun.Add(e.FolderId);
                _log($"iOS could not {(e.From is null ? "upload" : "download")} a file: {(status is { } s ? $"the server answered {s}" : error ?? "no answer")}.");
                // 404 and 409: the upload was started anew, or a file came there first. Nothing is wrong with uploading.
                if (status is not (404 or 409) && ++_failures >= FailuresBeforePause) _pausedUntil = _clock.GetUtcNow() + Pause;
            }
            Save();
            if (!_uploads.Values.Any(x => x.FolderId == e.FolderId && !x.Done)) finished = e.FolderId;
        }
        if (finished is { } folder) FolderFinished?.Invoke(folder);
    }

    /// <summary>
    /// No answer, or one that says "not now": the same upload is queued again for later. False when it arrived, was refused (too large, no
    /// longer allowed, over the quota), was tried often enough, or its body is gone (iOS emptied the caches).
    /// </summary>
    private bool Again(string id, Entry e, int? status, string? error)
    {
        if (!IsTransient(status) || e.Tries >= Retries.Count || e.Url is not { } url || e.Ticket is not { } ticket) return false;
        var body = System.IO.Path.Combine(SpoolDirectory, e.Body);
        var at = _clock.GetUtcNow() + Retries[e.Tries];
        if (e.From is null && !File.Exists(body) || at - e.At >= Expiry) return false;
        _uploads[id] = e with { Tries = e.Tries + 1 };
        Save();
        if (!(e.From is { } from
                ? _session.Start(id, new SystemDownload(e.FolderId, e.Path, e.Size, e.Modified, from, e.BodySize, url, ticket, e.UnmeteredOnly), at)
                : _session.Start(id, new SystemUpload(e.FolderId, e.Path, e.Size, e.Modified, body, e.BodySize, url, ticket, e.UnmeteredOnly, e.Part), at))) return false;
        _log($"iOS tries {(e.From is null ? "an upload" : "a download")} again after {Retries[e.Tries].TotalMinutes:0} min: {(status is { } s ? $"the server answered {s}" : error ?? "no answer")}.");
        return true;
    }

    /// <summary>No HTTP answer, or the server (or a proxy before it) cannot take it now. 507 is a full quota: it stays that way.</summary>
    private static bool IsTransient(int? status) => status is null or 408 or 425 or 429 or 500 or 502 or 503 or 504;

    public void Recorded(int folderId, IReadOnlyCollection<string> paths)
    {
        lock (_gate)
        {
            var known = paths.ToHashSet(StringComparer.Ordinal);
            foreach (var id in _uploads.Where(u => u.Value.Done && u.Value.From is null && u.Value.FolderId == folderId && known.Contains(u.Value.Path)).Select(u => u.Key).ToList())
                _uploads.Remove(id);
            Save();
        }
    }

    public void Cancel(int? folderId)
    {
        List<string> ids;
        lock (_gate) ids = [.. _uploads.Where(u => !u.Value.Done && (folderId is null || u.Value.FolderId == folderId)).Select(u => u.Key)];
        if (ids.Count > 0) _log($"Taking back {ids.Count} transfer(s) from iOS.");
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
            var used = _uploads.Values.Where(e => !e.Done || e.From is not null).Select(e => e.Body).ToHashSet(StringComparer.Ordinal);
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
            File.WriteAllText(temp, JsonSerializer.Serialize(new Saved(_uploads, _failures, _pausedUntil, _toRun)));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log($"The list of uploads could not be saved: {e.Message}"); }
    }
}
