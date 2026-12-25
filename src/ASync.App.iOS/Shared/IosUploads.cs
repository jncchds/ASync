using System.Text;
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
/// <item>at most <see cref="MaxFiles"/> uploads and <see cref="MaxBytes"/> of bodies wait, and none when the iPhone is nearly full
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
    /// <summary>
    /// The same in the background as while the app is open: iOS holds an app back the more often it had to wake it for transfers, so each
    /// wake-up should leave it as much as possible. These limit the bodies waiting, never a file: large ones go in parts.
    /// </summary>
    public const int MaxFiles = 500;
    public const long MaxBytes = 2048L * 1024 * 1024;

    /// <summary>Less room than this is not worth offering files for (the size of a large file's part).</summary>
    private const long MinRoom = 32L * 1024 * 1024;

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
    /// <param name="OutageAt">When uploads last ran out of <see cref="Retries"/>.</param>
    private sealed record Saved(Dictionary<string, Entry> Uploads, int Failures = 0, DateTimeOffset? PausedUntil = null, HashSet<int>? ToRun = null,
        DateTimeOffset? OutageAt = null);

    /// <summary>A line of the file of changes since the list was last written whole: an upload as it is now (null: gone), or the rest of the state.</summary>
    private sealed record Change(string? Id = null, Entry? Entry = null, Saved? State = null);

    /// <summary>So many changes, and the list is written whole again.</summary>
    private const int MaxChanges = 1000;

    /// <summary>What iOS did for a folder since the last <see cref="Tell"/>: one line about hundreds of files instead of one each.</summary>
    private sealed class Tally
    {
        public int Files, Failed, Again;
        public long Up, Down;
        public DateTimeOffset? Since;
    }

    private readonly IIosUploadSession _session;
    private readonly string _file;
    private readonly Func<long?> _freeBytes;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log, _warn;
    private readonly DateTimeOffset _started;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _uploads = new(StringComparer.Ordinal);
    private readonly HashSet<int> _toRun = [];
    private readonly HashSet<int> _filled = [];
    private readonly Dictionary<int, Tally> _tallies = [];
    private DateTimeOffset _told;
    private int _failures;
    private DateTimeOffset? _pausedUntil, _outageAt;
    private bool _read, _unreadable, _writeWhole = true;
    private int _changes;
    private string _savedState = "";

    /// <param name="freeBytes">The space iOS says the app may use (null: unknown).</param>
    /// <param name="warn">Takes what went wrong (null: <paramref name="log"/> does).</param>
    public IosUploads(IIosUploadSession session, string file, string spoolDirectory, Func<long?> freeBytes, TimeProvider clock, Action<string> log, Action<string>? warn = null)
    {
        (_session, _file, SpoolDirectory, _freeBytes, _clock, _log, _warn) = (session, file, spoolDirectory, freeBytes, clock, log, warn ?? log);
        _started = _told = clock.GetUtcNow();
        lock (_gate) Ready();
    }

    private string ChangesFile => _file + ".changes";

    /// <summary>
    /// Whether the list is known. After a restart of the iPhone iOS may start the app before the first unlock, when its files cannot be read:
    /// that is not an empty list, for which <see cref="SweepAsync"/> would take back everything iOS is uploading. It is read again when needed;
    /// until then nothing is queued, forgotten or written. Called with the lock held.
    /// </summary>
    private bool Ready()
    {
        if (_read) return true;
        try
        {
            Saved? saved = null;
            if (File.Exists(_file))
                try { saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(_file)); }
                catch (JsonException) { } // damaged: starts afresh
            string[] changes = File.Exists(ChangesFile) ? File.ReadAllLines(ChangesFile) : [];
            foreach (var (id, e) in saved?.Uploads ?? []) _uploads[id] = e;
            foreach (var line in changes)
            {
                Change? change;
                try { change = JsonSerializer.Deserialize<Change>(line); }
                catch (JsonException) { continue; } // the app ended while it wrote the line
                if (change?.State is { } state) saved = state;
                if (change?.Id is not { } id) continue;
                if (change.Entry is { } e) _uploads[id] = e;
                else _uploads.Remove(id);
            }
            if (saved is not null) (_failures, _pausedUntil, _outageAt) = (saved.Failures, saved.PausedUntil, saved.OutageAt);
            _toRun.UnionWith(saved?.ToRun ?? []);
            return _read = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!_unreadable) _warn($"The list of uploads cannot be read yet (the iPhone was not unlocked since it started?): {e.Message}");
            _unreadable = true;
            return false;
        }
    }

    /// <summary>A folder's name for the log lines.</summary>
    public Func<int, string?>? NameOf { get; set; }

    private string Name(int folderId) => $"\"{NameOf?.Invoke(folderId) ?? $"folder {folderId}"}\"";

    public string SpoolDirectory { get; }

    /// <summary>The app is on the screen (the head tells).</summary>
    public bool AppOpen { get => _appOpen; set => _appOpen = value; }
    private volatile bool _appOpen;

    /// <summary>iOS lets the app go on after it was left (<see cref="IosContinuedSync"/>): the run downloads by itself then.</summary>
    public Func<bool>? GoesOn { get; set; }

    public bool Leaves => !_appOpen && GoesOn?.Invoke() != true;

    /// <summary>Whose transfers stay queued when the folder list comes: not those of paused folders (removed ones are not in it).</summary>
    public static bool MayTransfer(DeviceFolderDto folder) => !folder.Paused && folder.Layout == FolderLayout.Open;

    public bool HasRoom
    {
        get
        {
            lock (_gate)
            {
                var (files, bytes, most) = Free();
                // A quarter of what may wait: on a nearly full iPhone that is less than MaxBytes.
                return files >= MaxFiles / 4 && bytes >= Math.Max(MinRoom, most / 4);
            }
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
                Save([]);
            }
            return ids;
        }
    }

    public (int Files, long Bytes) Room()
    {
        lock (_gate)
        {
            var (files, bytes, _) = Free();
            return files <= 0 || bytes <= 0 ? (0, 0) : (files, bytes);
        }
    }

    /// <summary>What may be added, and how many bytes may wait altogether now. With the lock held.</summary>
    private (int Files, long Bytes, long Most) Free()
    {
        if (!Ready() || _pausedUntil is { } until && _clock.GetUtcNow() < until) return (0, 0, 0);
        var waiting = _uploads.Values.Where(e => !e.Done || e.From is not null).ToList();
        var used = waiting.Sum(e => e.BodySize);
        var most = MaxBytes;
        if (_freeBytes() is { } free) most = Math.Min(most, used + free - KeepFree);
        return (MaxFiles - waiting.Count, most - used, most);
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
            if (!Ready())
            {
                DeleteBody(System.IO.Path.GetFileName(upload.Body));
                return false;
            }
            // Saved first: an upload iOS has and the app does not know of would leave its body behind.
            _uploads[id] = new Entry(upload.FolderId, upload.Path, upload.Size, upload.Modified, System.IO.Path.GetFileName(upload.Body), upload.BodySize,
                _clock.GetUtcNow(), Done: false, upload.Url, upload.Ticket, upload.UnmeteredOnly, Part: upload.Part);
            Save([id]);
        }
        if (!_session.Start(id, upload))
        {
            Remove([id]);
            return false;
        }
        if (!HasRoom)
            lock (_gate) _filled.Add(upload.FolderId);
        return true;
    }

    public bool Enqueue(SystemDownload d)
    {
        var id = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            if (!Ready()) return false;
            _uploads[id] = new Entry(d.FolderId, d.Path, d.Size, d.Modified, id + ".piece", d.Length, _clock.GetUtcNow(), Done: false, d.Url, d.Ticket, d.UnmeteredOnly, From: d.From);
            Save([id]);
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
        var tell = false;
        lock (_gate)
        {
            if (!Ready() || !_uploads.TryGetValue(id, out var e) || e.Done) return; // cancelled, or of an earlier installation
            if (_tallies.Count == 0) _told = _clock.GetUtcNow(); // a wake-up's results come at once: one line for all of them
            if (!_tallies.TryGetValue(e.FolderId, out var tally)) _tallies[e.FolderId] = tally = new Tally();
            if (Again(id, e, status, error, tally)) return;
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
                (_failures, _pausedUntil, _outageAt) = (0, null, null);
                if (e.From is not null) tally.Down += e.BodySize;
                else
                {
                    tally.Up += e.BodySize;
                    if (e.Part is null || status == 201) tally.Files++;
                }
                if (tally.Since is not { } since || e.At < since) tally.Since = e.At;
            }
            else
            {
                // The next run decides again about the file. Failing again and again (a proxy's limit, say), the app does it itself.
                _uploads.Remove(id);
                _toRun.Add(e.FolderId);
                if (++tally.Failed <= 3) // the rest is counted in the summary
                    _warn($"{Name(e.FolderId)}: iOS could not {(e.From is null ? "upload" : "download")} {What(e)}: {Answer(status, error)}.");
                // 404 and 409: the upload was started anew, or a file came there first. Nothing is wrong with uploading.
                if (status is not (404 or 409) && Refused(status) && ++_failures >= FailuresBeforePause)
                {
                    _pausedUntil = _clock.GetUtcNow() + Pause;
                    _warn($"iOS's uploads failed {_failures} times in a row: ASync uploads by itself for {IosWords.Time(Pause)}.");
                }
            }
            Save([id]);
            if (!_uploads.Values.Any(x => x.FolderId == e.FolderId && !x.Done)) finished = e.FolderId;
            // It was filled up, so there may be more to send: not only when all of it is through.
            else if (_filled.Contains(e.FolderId) && HasRoom) finished = e.FolderId;
            if (finished is { } f) _filled.Remove(f);
            // In the background the wake-up tells (it also goes to the server's log).
            tell = _appOpen && finished is not null || _clock.GetUtcNow() - _told > TellEvery;
        }
        if (tell) Tell();
        if (finished is { } folder) FolderFinished?.Invoke(folder);
    }

    /// <summary>
    /// A server that was away for all of <see cref="Retries"/> says nothing about whether iOS's uploads work, however many files waited for
    /// it: such an outage counts once an hour, not per file. Several without a success between them do lead to the pause.
    /// </summary>
    private bool Refused(int? status)
    {
        if (!IsTransient(status)) return true;
        var now = _clock.GetUtcNow();
        if (_outageAt is { } last && now - last < TimeSpan.FromHours(1)) return false;
        _outageAt = now;
        return true;
    }

    private static readonly TimeSpan TellEvery = TimeSpan.FromMinutes(1);

    /// <summary>
    /// A line per folder about what iOS did since the last time, in the log and returned (null: nothing): <c>"Photos": iOS uploaded 43 files,
    /// 1.2 GB, within 2 h 5 min; 57 waiting</c>.
    /// </summary>
    public string? Tell()
    {
        List<string> lines = [];
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            _told = now;
            foreach (var (folder, t) in _tallies.OrderBy(t => t.Key))
            {
                List<string> parts = [];
                if (t.Up > 0 || t.Files > 0)
                    parts.Add($"iOS uploaded {(t.Files > 0 ? $"{t.Files:N0} file{(t.Files == 1 ? "" : "s")}, " : "parts of large files, ")}{IosWords.Size(t.Up)}"
                        + (t.Since is { } since ? $", within {IosWords.Time(now - since)}" : ""));
                if (t.Down > 0) parts.Add($"iOS downloaded {IosWords.Size(t.Down)}");
                if (t.Failed > 0) parts.Add($"{t.Failed:N0} failed");
                if (t.Again > 0) parts.Add($"no answer {t.Again:N0} time{(t.Again == 1 ? "" : "s")}, tried again later");
                if (parts.Count == 0) continue;
                var waiting = _uploads.Values.Where(e => e.FolderId == folder && !e.Done).ToList();
                if (waiting.Count > 0) parts.Add($"{waiting.Count:N0} waiting ({IosWords.Size(waiting.Sum(e => e.BodySize))})");
                lines.Add($"{Name(folder)}: {string.Join("; ", parts)}");
            }
            _tallies.Clear();
        }
        foreach (var line in lines) _log(line + ".");
        return lines.Count == 0 ? null : string.Join("; ", lines);
    }

    /// <summary>
    /// What iOS has as the app may be suspended, and what limits it: <c>iOS has 171 transfers (1.2 GB) to go on with; 3.4 GB free on this
    /// iPhone</c>. Without it a log cannot tell a slow network from a full queue or a full iPhone.
    /// </summary>
    public void TellQueue()
    {
        int count;
        long bytes, most;
        lock (_gate)
        {
            if (!Ready()) return;
            var waiting = _uploads.Values.Where(e => !e.Done).ToList();
            (count, bytes, most) = (waiting.Count, waiting.Sum(e => e.BodySize), Free().Most);
        }
        var line = $"iOS has {(count == 0 ? "no transfers" : $"{count:N0} transfer{(count == 1 ? "" : "s")} ({IosWords.Size(bytes)})")} to go on with";
        if (_freeBytes() is { } free) line += $"; {IosWords.Size(free)} free on this iPhone";
        if (IsPaused) line += "; paused after failures";
        else if (most < MaxBytes) line += $", so only {IosWords.Size(Math.Max(0, most))} may wait";
        _log(line + ".");
    }

    private static string What(Entry e) =>
        $"{e.Path} ({(e.Part is { } part ? $"part {part + 1}, " : e.From is { } from ? $"from {IosWords.Size(from)}, " : "")}{IosWords.Size(e.BodySize)})";

    private static string Answer(int? status, string? error) => status is { } s ? $"the server answered {s}" : error ?? "no answer";

    /// <summary>
    /// No answer, or one that says "not now": the same upload is queued again for later. False when it arrived, was refused (too large, no
    /// longer allowed, over the quota), was tried often enough, or its body is gone (iOS emptied the caches).
    /// </summary>
    private bool Again(string id, Entry e, int? status, string? error, Tally tally)
    {
        if (!IsTransient(status) || e.Tries >= Retries.Count || e.Url is not { } url || e.Ticket is not { } ticket) return false;
        var body = System.IO.Path.Combine(SpoolDirectory, e.Body);
        var at = _clock.GetUtcNow() + Retries[e.Tries];
        if (e.From is null && !File.Exists(body) || at - e.At >= Expiry) return false;
        _uploads[id] = e with { Tries = e.Tries + 1 };
        Save([id]);
        if (!(e.From is { } from
                ? _session.Start(id, new SystemDownload(e.FolderId, e.Path, e.Size, e.Modified, from, e.BodySize, url, ticket, e.UnmeteredOnly), at)
                : _session.Start(id, new SystemUpload(e.FolderId, e.Path, e.Size, e.Modified, body, e.BodySize, url, ticket, e.UnmeteredOnly, e.Part), at))) return false;
        if (++tally.Again == 1) // when the server is away it is the same for every file
            _log($"{Name(e.FolderId)}: iOS tries {What(e)} again after {IosWords.Time(Retries[e.Tries])}: {Answer(status, error)}.");
        return true;
    }

    /// <summary>No HTTP answer, or the server (or a proxy before it) cannot take it now. 507 is a full quota: it stays that way.</summary>
    private static bool IsTransient(int? status) => status is null or 408 or 425 or 429 or 500 or 502 or 503 or 504;

    public void Recorded(int folderId, IReadOnlyCollection<string> paths)
    {
        lock (_gate)
        {
            var known = paths.ToHashSet(StringComparer.Ordinal);
            var ids = _uploads.Where(u => u.Value.Done && u.Value.From is null && u.Value.FolderId == folderId && known.Contains(u.Value.Path)).Select(u => u.Key).ToList();
            foreach (var id in ids) _uploads.Remove(id);
            Save(ids);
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
        lock (_gate)
        {
            (_read, _writeWhole) = (true, true); // whatever the list says, it goes
            ids = [.. _uploads.Keys];
            _tallies.Clear();
            _filled.Clear();
        }
        CancelIds(ids);
        lock (_gate) Save([]);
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
            Save(ids);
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
            if (!Ready()) return;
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

    /// <summary>
    /// Writes what changed about these uploads. A line each at the end of a second file, not the whole list: a wake-up queues hundreds within its
    /// half minute. The whole list is written at the first change after a start and after <see cref="MaxChanges"/>. With the lock held.
    /// </summary>
    private void Save(IReadOnlyCollection<string> ids)
    {
        if (!_read) return;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_file)!);
            var state = new Saved([], _failures, _pausedUntil, _toRun, _outageAt);
            var stateNow = JsonSerializer.Serialize(state);
            if (_writeWhole || _changes + ids.Count > MaxChanges)
            {
                _writeWhole = true; // also when this fails
                var temp = _file + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(state with { Uploads = _uploads }));
                File.Move(temp, _file, overwrite: true);
                // Ended right here, the old changes are read once more: they end in what the list has.
                File.Delete(ChangesFile);
                (_writeWhole, _changes) = (false, 0);
            }
            else
            {
                var lines = new StringBuilder();
                foreach (var id in ids) lines.Append(JsonSerializer.Serialize(new Change(id, _uploads.GetValueOrDefault(id)))).Append('\n');
                if (stateNow != _savedState) lines.Append(JsonSerializer.Serialize(new Change(State: state))).Append('\n');
                if (lines.Length == 0) return;
                File.AppendAllText(ChangesFile, lines.ToString());
                _changes += ids.Count + 1;
            }
            _savedState = stateNow;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _writeWhole = true;
            _warn($"The list of uploads could not be saved: {e.Message}");
        }
    }
}
